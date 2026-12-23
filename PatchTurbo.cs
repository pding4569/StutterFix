using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

namespace StutterFix
{
    // 패치를 한꺼번에 걸고 푸는 동안만 켜는 지름길 둘. 끝나면 푼다(PatchBatch).
    // 1. Harmony 가 껍데기를 만들 때 MonoMod 은 함수·필드·형식을 자기 형식(Cecil)으로 바꿔 적었다가, 마지막에 이름으로 다시 찾는다
    //    (_ResolveReflection: 형식의 모든 함수를 하나씩 비교, 모드 켜기 중 1.2초). 바꿀 때 짝을 적어 두고 그대로 돌려준다.
    // 2. ILGeneratorShimExt.DynEmit 은 명령어마다 리플렉션으로 Emit 을 부른다(0.6초). 자주 나오는 값은 같은 Emit 을 바로 부른다.
    // 3. 패치한 함수와 껍데기가 2GB 보다 멀면 MonoMod 은 함수 가까이에 8바이트 칸을 둔다. 이미 만든 4KB 칸을 찾는 반복문이 아래쪽에 칸이 없으면 돌지 않고
    //    아래로 갈 자리에서 위로 간다(i++). 새 칸을 잡을 때는 빈 곳의 첫 주소를 그대로 요청하는데, 윈도우는 64KB 배수에서만 주므로 거의 다 실패하고
    //    그때마다 앞뒤 2GB 를 끝까지 훑었다(하나 약 4ms, 모드 끄고 켜기 7.9초 중 2.8초). 같은 검사(TryAllocWithPage)로 가까운 칸부터 찾고, 없으면 64KB 배수인 빈자리를 골라 준다.
    internal static class PatchTurbo
    {
        private const string Id = "StutterFix.patchturbo";
        private sealed class Same : IEqualityComparer<object>
        {
            bool IEqualityComparer<object>.Equals(object a, object b) => ReferenceEquals(a, b);
            int IEqualityComparer<object>.GetHashCode(object o) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(o);
        }
        internal static bool Enabled = true, Verify;
        private static bool on;
        [ThreadStatic] private static Dictionary<object, MemberInfo> pairs;   // 묶는 스레드에서만. 다른 스레드의 패치는 원래대로
        private static Dictionary<Type, MethodInfo> emitters, shimEmitters;
        private static readonly List<MethodBase> hooked = new List<MethodBase>();
        private static readonly HashSet<Type> direct = new HashSet<Type>();   // 바로 불러도 되는 Emit 의 인자 형식
        private static long known, unknown, emitted, wrong;
        internal static string Status => Enabled ? ", 다시 찾지 않은 것 " + known + "·찾은 것 " + unknown + ", 바로 쓴 명령 " + emitted + Cells + (Verify ? ", 다름 " + wrong : "") : ", 지름길 끔";

        internal static string Cells => ", 다시 쓴 점프 칸 " + reused + "·새로 찾은 것 " + scanned + "(" + scanMs.ToString("F1") + "ms)";

        internal static void On()
        {
            if (on || !Enabled) return;
            try
            {
                const BindingFlags all = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
                var asm = typeof(Harmony).Assembly; known = unknown = emitted = wrong = reused = scanned = 0; scanMs = 0; fullLow = fullHigh = 0;
                var cecil = asm.GetType("MonoMod.Utils.Cil.CecilILGenerator", true); var ext = asm.GetType("MonoMod.Utils.Cil.ILGeneratorShimExt", true); var helper = asm.GetType("MonoMod.Utils.ReflectionHelper", true);
                var targets = new List<MethodInfo>();
                foreach (var arg in new[] { typeof(Type), typeof(FieldInfo), typeof(MethodBase) }) targets.Add(cecil.GetMethod("_", all, null, new[] { arg }, null));
                MethodInfo resolve = null; foreach (var m in helper.GetMethods(all)) if (m.Name == "_ResolveReflection") resolve = m;
                var emit = ext.GetMethod("DynEmit", all, null, new[] { typeof(ILGenerator), typeof(object[]) }, null);
                emitters = ext.GetField("_Emitters", all)?.GetValue(null) as Dictionary<Type, MethodInfo>; shimEmitters = ext.GetField("_EmittersShim", all)?.GetValue(null) as Dictionary<Type, MethodInfo>;
                if (targets.Contains(null) || resolve == null || resolve.GetParameters().Length != 2 || emit == null || emitters == null || shimEmitters == null) throw new MissingMethodException("MonoMod 함수가 다름");
                // Harmony 가 쓰는 것은 ILGenerator 를 상속한 껍데기라, 가상 함수인 Emit 만 실제 대상으로 넘어간다(Emit(sbyte) 는 Mono 에서 가상이 아니라 예외)
                direct.Clear();
                foreach (var k in new[] { typeof(MethodInfo), typeof(FieldInfo), typeof(LocalBuilder), typeof(Type), typeof(string), typeof(Label), typeof(ConstructorInfo), typeof(int), typeof(float) })
                { var m = typeof(ILGenerator).GetMethod("Emit", new[] { typeof(OpCode), k }); if (m != null && m.IsVirtual && !m.IsFinal && m.GetParameters()[1].ParameterType == k) direct.Add(k); }
                var h = new Harmony(Id); on = true;
                foreach (var t in targets) { hooked.Add(t); h.Patch(t, postfix: new HarmonyMethod(typeof(PatchTurbo), nameof(Import))); }
                hooked.Add(resolve); h.Patch(resolve, prefix: new HarmonyMethod(typeof(PatchTurbo), nameof(Resolve)), postfix: Verify ? new HarmonyMethod(typeof(PatchTurbo), nameof(ResolveCheck)) : null);
                hooked.Add(emit); h.Patch(emit, prefix: new HarmonyMethod(typeof(PatchTurbo), nameof(Emit)));
                Pages(h, asm);
                pairs = new Dictionary<object, MemberInfo>(4096, new Same());
            }
            catch (Exception ex) { Enabled = false; Lg.I("[패치 묶기] 지름길 쉼: " + (ex.InnerException ?? ex).Message); on = true; Off(); }
        }

        internal static void Off()
        {
            if (!on) return;
            on = false; pairs = null;
            var h = new Harmony(Id);
            foreach (var m in hooked) try { h.Unpatch(m, HarmonyPatchType.All, Id); } catch (Exception ex) { Lg.I("[패치 묶기] 지름길 풀기 실패: " + ex.Message); }
            hooked.Clear();
        }

        private static long reused, scanned; private static double scanMs;
        private static AccessTools.FieldRef<object, object> pageList, pageLock;
        private static AccessTools.FieldRef<object, int> pageCount;
        private static AccessTools.FieldRef<object, IntPtr> pageBase;
        private static MethodInfo tryPage, newPage;
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct Region { internal long Base, AllocBase; internal int AllocProtect, Partition; internal long Size; internal int State, Protect, Type, Pad; }
        [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern IntPtr VirtualQuery(IntPtr address, out Region region, IntPtr size);

        // 이번 묶음에서 다 훑어 빈자리가 없던 범위. 함수들이 모여 있어 다음 함수의 앞뒤 2GB 도 거의 같은 곳이다
        private static long fullLow, fullHigh;

        // [low, high) 안에서 target 에 가장 가까운, 64KB 배수이면서 비어 있는 주소. 없으면 0
        private static long Free(long target, long low, long high)
        {
            const long Unit = 65536, Free = 0x10000; long up = 0, at = target, from = low; Region r; var size = (IntPtr)48;
            while (at < high)
            {
                if (at >= fullLow && at < fullHigh) { at = fullHigh; continue; }
                if (VirtualQuery((IntPtr)at, out r, size) == IntPtr.Zero || r.Size <= 0) break;
                long end = r.Base + r.Size, p = (Math.Max(at, r.Base) + Unit - 1) & ~(Unit - 1);
                if (r.State == Free && p + 4096 <= end && p + 4096 <= high) { up = p; break; }
                at = end;
            }
            if (up != 0) low = Math.Max(low, target - (up - target)); at = target;
            // 아래로는 64KB 배수 자리만 묻는다. Base 는 영역의 시작이 아니라 물은 주소의 페이지라, 쓰는 곳이면 잡은 시작(AllocBase) 앞으로 건너뛴다
            while (true)
            {
                long p = at & ~(Unit - 1); if (p >= fullLow && p < fullHigh) { at = fullLow - 1; continue; }
                if (p < low || p <= 0 || VirtualQuery((IntPtr)p, out r, size) == IntPtr.Zero) break;
                if (r.State == Free) return p;
                at = r.AllocBase - 1;
            }
            if (up == 0) { if (fullHigh == 0 || from > fullHigh || high < fullLow) { fullLow = from; fullHigh = high; } else { fullLow = Math.Min(fullLow, from); fullHigh = Math.Max(fullHigh, high); } }
            return up;
        }
        private static FieldInfo wantTarget, wantLow, wantHigh;

        private static void Pages(Harmony h, Assembly asm)
        {
            try
            {
                const BindingFlags all = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
                var t = asm.GetType("MonoMod.Core.Platforms.Memory.PagedMemoryAllocator", true); var page = t.GetNestedType("Page", all); var want = asm.GetType("MonoMod.Core.Platforms.PositionedAllocationRequest", true);
                var range = t.GetMethod("TryAllocateInRange", all); tryPage = t.GetMethod("TryAllocWithPage", all); newPage = t.GetMethod("TryAllocateNewPage", all, null, new[] { want, typeof(IntPtr), typeof(IntPtr), typeof(IntPtr), asm.GetType("MonoMod.Core.Platforms.IAllocatedMemory", true).MakeByRefType() }, null);
                wantTarget = want.GetField("<Target>k__BackingField", all); wantLow = want.GetField("<LowBound>k__BackingField", all); wantHigh = want.GetField("<HighBound>k__BackingField", all);
                if (range == null || range.GetParameters().Length != 2 || tryPage == null || newPage == null || tryPage.GetParameters().Length != 3 || wantTarget == null || wantLow == null || wantHigh == null) throw new MissingMemberException("점프 칸 함수가 다름");
                if (pageList == null)
                {
                    pageLock = AccessTools.FieldRefAccess<object, object>(t.GetField("sync", all)); pageCount = AccessTools.FieldRefAccess<object, int>(t.GetField("pageCount", all));
                    pageBase = AccessTools.FieldRefAccess<object, IntPtr>(page.GetField("<BaseAddr>k__BackingField", all)); pageList = AccessTools.FieldRefAccess<object, object>(t.GetField("allocationList", all));
                }
                hooked.Add(range); h.Patch(range, prefix: new HarmonyMethod(typeof(PatchTurbo), nameof(Reuse)));
            }
            catch (Exception ex) { Lg.I("[패치 묶기] 점프 칸은 원래대로: " + (ex.InnerException ?? ex).Message); }
        }

        private static bool Reuse(object __instance, object __0, ref object __1, ref bool __result)
        {
            if (pairs == null) return true;
            long target = ((IntPtr)wantTarget.GetValue(__0)).ToInt64(), low = ((IntPtr)wantLow.GetValue(__0)).ToInt64(), high = ((IntPtr)wantHigh.GetValue(__0)).ToInt64();
            lock (pageLock(__instance))
            {
                var pages = (object[])pageList(__instance); int count = pageCount(__instance), up = 0;
                while (up < count && pageBase(pages[up]).ToInt64() < target) up++;
                int down = up - 1; object[] args = null;
                while (true)
                {
                    long a = down >= 0 ? pageBase(pages[down]).ToInt64() : long.MinValue, b = up < count ? pageBase(pages[up]).ToInt64() : long.MaxValue;
                    bool useDown = down >= 0 && a >= low, useUp = up < count && b < high; if (!useDown && !useUp) break;
                    object page = useDown && (!useUp || target - a <= b - target) ? pages[down--] : pages[up++];
                    if (args == null) args = new object[3]; args[0] = page; args[1] = __0; args[2] = null;
                    if ((bool)tryPage.Invoke(null, args)) { __1 = args[2]; __result = true; reused++; return false; }
                }
                scanned++; long t = System.Diagnostics.Stopwatch.GetTimestamp(), free = Free(target, low, high); scanMs += (System.Diagnostics.Stopwatch.GetTimestamp() - t) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                if (free == 0) { __1 = null; __result = false; return false; }   // 원래 함수도 끝까지 훑고 실패한다(그러면 14바이트 점프를 쓴다)
                args = new[] { __0, (IntPtr)free, (IntPtr)free, (IntPtr)(free + 65536), null };
                if (!(bool)newPage.Invoke(__instance, args)) return true;
                __1 = args[4]; __result = true; return false;
            }
        }

        private static void Import(MemberInfo __0, object __result)
        {
            // 형식 인자(T)와 동적 함수는 원래 길이 따로 다룬다
            if (pairs == null || __result == null || __0 is Type t && t.IsGenericParameter || __0 is DynamicMethod) return;
            pairs[__result] = __0;
        }

        private static bool Resolve(object __0, ref MemberInfo __result, out MemberInfo __state)
        {
            __state = null; MemberInfo m;
            if (pairs == null || __0 == null) return true;
            if (!pairs.TryGetValue(__0, out m)) { unknown++; return true; }
            known++; if (Verify) { __state = m; return true; }
            __result = m; return false;
        }
        private static void ResolveCheck(MemberInfo __state, MemberInfo __result)
        {
            if (__state != null && !__state.Equals(__result) && !(__state is MethodBase a && __result is MethodBase b && a.MethodHandle == b.MethodHandle) && !(__state is FieldInfo c && __result is FieldInfo d && c.FieldHandle == d.FieldHandle))
            { wrong++; if (wrong <= 10) Lg.I("[패치 묶기] 다름: " + __state.DeclaringType + "." + __state + " / " + __result?.DeclaringType + "." + __result); }
        }

        private static bool Emit(ILGenerator il, object[] emitArgs, ref object __result)
        {
            if (pairs == null || il == null || emitArgs == null || emitArgs.Length != 2 || !(emitArgs[0] is OpCode)) return true;
            var op = (OpCode)emitArgs[0]; object x = emitArgs[1];
            Type kind = x is MethodInfo ? typeof(MethodInfo) : x is FieldInfo ? typeof(FieldInfo) : x is LocalBuilder ? typeof(LocalBuilder) : x is Type ? typeof(Type) : x is string ? typeof(string) : x is Label ? typeof(Label)
                : x is ConstructorInfo ? typeof(ConstructorInfo) : x is int ? typeof(int) : x is float ? typeof(float) : null;
            if (kind == null || !direct.Contains(kind)) return true;
            if (Verify && (Pick(emitters, x) != kind || Pick(shimEmitters, x) != kind)) wrong++;
            emitted++;
            if (kind == typeof(MethodInfo)) il.Emit(op, (MethodInfo)x); else if (kind == typeof(FieldInfo)) il.Emit(op, (FieldInfo)x); else if (kind == typeof(LocalBuilder)) il.Emit(op, (LocalBuilder)x);
            else if (kind == typeof(Type)) il.Emit(op, (Type)x); else if (kind == typeof(string)) il.Emit(op, (string)x); else if (kind == typeof(Label)) il.Emit(op, (Label)x);
            else if (kind == typeof(ConstructorInfo)) il.Emit(op, (ConstructorInfo)x); else if (kind == typeof(int)) il.Emit(op, (int)x); else il.Emit(op, (float)x);
            __result = null; return false;
        }

        // 원래 함수가 고르는 Emit 의 인자 형식
        private static Type Pick(Dictionary<Type, MethodInfo> table, object x)
        {
            MethodInfo m; if (!table.TryGetValue(x.GetType(), out m)) foreach (var kv in table) if (kv.Key.IsAssignableFrom(x.GetType())) { m = kv.Value; break; }
            return m?.GetParameters()[1].ParameterType;
        }
    }
}
