using System;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace StutterFix
{
    // 모드 함수를 게임을 켤 때 미리 컴파일(JIT)해 둔다.
    //
    // 측정 (HELLO 2026 곡 시작 5.1초, 개발자용): 처음 쓰는 장식 이동 효과 하나(장식 1개)가 8ms(대상 찾기 3.6ms), 처음 쓰는 타일 이동 효과 하나(타일 1개)가 6ms.
    // Mono 는 함수를 처음 부를 때 컴파일하므로, 효과가 처음 나오는 곡 초반 프레임이 그 값을 낸다. 모드 어셈블리의 일반(제네릭이 아닌) 함수를
    // 모드를 켤 때 MethodHandle.GetFunctionPointer 로 컴파일해 둔다. 하는 일은 같고 컴파일 시점만 앞당긴다.
    internal static class JitWarm
    {
        internal static void Run()
        {
            var sw = Stopwatch.StartNew();
            int ok = 0, fail = 0;
            const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            Type[] types;
            try { types = typeof(JitWarm).Assembly.GetTypes(); }
            catch (ReflectionTypeLoadException e) { types = e.Types; }
            foreach (var t in types)
            {
                if (t == null || t.ContainsGenericParameters) continue;
                // Mono GetFunctionPointer also initializes this experimental type.
                // Keep its FieldRefs/buffers lazy while the feature is OFF.
                if (t == typeof(FrameGenRuntime) || t.DeclaringType == typeof(FrameGenRuntime)) continue;
                var owner = t;
                while (owner.DeclaringType != null) owner = owner.DeclaringType;
                if (owner == typeof(DecoBake) || owner.Name.StartsWith("GpuDeco", StringComparison.Ordinal)
                    || owner.Name.StartsWith("DrawCollapse", StringComparison.Ordinal) || owner.Name.StartsWith("LiveDeco", StringComparison.Ordinal)) continue;
                MethodInfo[] ms;
                try { ms = t.GetMethods(All); } catch { continue; }
                foreach (var m in ms)
                {
                    if (m.IsAbstract || m.ContainsGenericParameters || (m.MethodImplementationFlags & MethodImplAttributes.InternalCall) != 0 || m.GetMethodBody() == null) continue;
                    try { m.MethodHandle.GetFunctionPointer(); ok++; } catch { fail++; }   // Mono 는 PrepareMethod 가 아무것도 안 했다(1843개 23ms, 첫 효과 비용 그대로). 함수 포인터를 얻으면 컴파일한다
                }
            }
            long modMs = sw.ElapsedMilliseconds;
            // 게임 쪽: 곡 중에 처음 불리는 효과(ffx*)·장식·타일·행성·지휘자 함수. 컴파일만 하고 실행하지 않는다.
            int gok = 0;
            try
            {
                bool hitPath = Main.Config == null || Main.Config.JitWarmPlay;
                Type[] gt;
                try { gt = typeof(scrFloor).Assembly.GetTypes(); } catch (ReflectionTypeLoadException e) { gt = e.Types; }
                foreach (var t in gt)
                {
                    if (t == null || t.ContainsGenericParameters) continue;
                    string n = t.Name;
                    bool want = typeof(ffxPlusBase).IsAssignableFrom(t) || n.StartsWith("ffx") || n.StartsWith("scrDecoration") || n.EndsWith("Decoration") || n == "scrFloor" || n == "scrPlanet"
                        || n == "scrConductor" || n == "scrController" || n == "scrVfxPlus" || n == "scnGame" || n == "FloorMesh" || n == "FloorRenderer" || n == "scrHitTextMesh" || n == "scrHitTextManager" || n == "scrCamera"
                        // 첫 판정 프레임(곡 1~1.5초, 12-13 PLUM 35~60ms·HELLO 18~31ms·Arche 22~26ms)에서 처음 컴파일되던 판정 경로
                        || hitPath && (n == "scrPlayer" || n == "scrMarginTracker" || n == "HitMarginHelper" || n == "scrHitErrorMeter" || n == "scrMistakesManager")
                        || (t.DeclaringType != null && (typeof(ffxPlusBase).IsAssignableFrom(t.DeclaringType) || t.DeclaringType.Name == "scrFloor" || t.DeclaringType.Name == "scrPlanet" || t.DeclaringType.Name == "scrController"));
                    if (!want) continue;
                    MethodInfo[] ms;
                    try { ms = t.GetMethods(All); } catch { continue; }
                    foreach (var m in ms)
                    {
                        if (m.IsAbstract || m.ContainsGenericParameters || (m.MethodImplementationFlags & MethodImplAttributes.InternalCall) != 0 || m.GetMethodBody() == null) continue;
                        try { m.MethodHandle.GetFunctionPointer(); gok++; } catch { fail++; }
                    }
                }
            }
            catch (Exception ex) { Lg.I("[미리 컴파일] 게임 함수 실패: " + ex.Message); }
            Lg.I("[미리 컴파일] 모드 함수 " + ok + "개 " + modMs + "ms, 게임 함수(효과·장식·타일·행성·지휘자) " + gok + "개 " + (sw.ElapsedMilliseconds - modMs) + "ms" + (fail > 0 ? ", 실패 " + fail : ""));
        }

        // 곡 준비(ApplyEventsToFloors 뒤) 때: 다른 모드가 게임 함수에 건 Harmony prefix/postfix 와 그 형식의 함수를 컴파일만 해 둔다.
        // 켤 때는 다른 모드가 아직 패치를 다 걸지 않았을 수 있어 곡 준비 때 한다. 한 번 한 함수는 다시 하지 않는다.
        internal static bool PlayEnabled = true;
        private static readonly System.Collections.Generic.HashSet<Type> playDone = new System.Collections.Generic.HashSet<Type>();
        internal static void PlayPostfix()
        {
            if (!PlayEnabled) return;
            try
            {
                var sw = Stopwatch.StartNew(); int n = 0, fail = 0, types = 0;
                const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
                var mine = typeof(JitWarm).Assembly;
                foreach (var target in HarmonyLib.Harmony.GetAllPatchedMethods())
                {
                    var info = HarmonyLib.Harmony.GetPatchInfo(target); if (info == null) continue;
                    foreach (var list in new[] { info.Prefixes, info.Postfixes, info.Finalizers })
                        foreach (var p in list)
                        {
                            var t = p.PatchMethod != null ? p.PatchMethod.DeclaringType : null;
                            for (; t != null; t = t.DeclaringType)
                            {
                                if (t.Assembly == mine || t.ContainsGenericParameters || !playDone.Add(t)) continue;
                                types++;
                                MethodInfo[] ms; try { ms = t.GetMethods(All); } catch { continue; }
                                foreach (var m in ms)
                                {
                                    if (m.IsAbstract || m.ContainsGenericParameters || (m.MethodImplementationFlags & MethodImplAttributes.InternalCall) != 0 || m.GetMethodBody() == null) continue;
                                    try { m.MethodHandle.GetFunctionPointer(); n++; } catch { fail++; }
                                }
                            }
                        }
                }
                if (types > 0) Lg.I("[미리 컴파일] 곡 준비: 다른 모드 패치 형식 " + types + "개 함수 " + n + "개 " + sw.ElapsedMilliseconds + "ms" + (fail > 0 ? ", 실패 " + fail : ""));
            }
            catch (Exception ex) { Lg.I("[미리 컴파일] 곡 준비 실패: " + ex.Message); }
        }
    }
}
