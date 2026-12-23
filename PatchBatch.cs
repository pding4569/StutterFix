using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using HarmonyLib;

namespace StutterFix
{
    // 모드를 켜고 끌 때의 패치를 함수마다 한 번에 건다.
    // Harmony.Patch 는 부를 때마다 그 함수의 껍데기를 처음부터 다시 만들고 컴파일한다. 이 모드는 함수 409개에 패치 822개를 걸어 껍데기를 두 배로 만들고 있었다
    // (2026-12-24 표본: 모드 켜기 11.0초 중 4.3초).
    // 묶는 동안에는 등록 정보(HarmonySharedState.state)만 원래 순서대로 써 두고 껍데기는 End 에서 함수마다 한 번 만든다.
    // 등록 정보는 늘 최신이라 중간에 GetPatchInfo 로 물어도, 다른 곳에서 같은 함수를 Harmony 로 직접 패치하거나 풀어도 맞는 결과가 나온다.
    // 트랜스파일러는 결과(바꾼 곳 수)를 바로 확인하는 기능이 많아 미루지 않는다. 하나라도 실패하면 End 가 false: 부른 쪽이 모두 풀고 원래 방식으로 다시 건다.
    internal static class PatchBatch
    {
        private static bool looked, usable, active;
        private static object locker;
        private static Dictionary<MethodBase, byte[]> state;
        private static Func<MethodBase, PatchInfo> read;
        private static Func<PatchInfo, byte[]> pack;
        private static Func<MethodBase, PatchInfo, MethodInfo> build;
        private static Action<MethodBase, MethodInfo, PatchInfo> store;
        private static Action<PatchInfo, string, HarmonyMethod[]> pre, post, trans, fin;
        private static AccessTools.FieldRef<Patch, MethodInfo> found;
        private static readonly List<MethodBase> order = new List<MethodBase>();
        private static readonly HashSet<MethodBase> dirty = new HashSet<MethodBase>();
        private static int held, direct;
        private static bool broken;   // 묶는 중에 하나라도 실패함(그 기능은 스스로 껐을 수 있다)
        internal static bool Enabled = true;
        internal static string Status = "안 씀";

        private static bool Look()
        {
            if (looked) return usable;
            looked = true;
            try
            {
                const BindingFlags all = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
                var asm = typeof(Harmony).Assembly; var shared = asm.GetType("HarmonyLib.HarmonySharedState", true); var info = typeof(PatchInfo);
                T Make<T>(Type t, string name, params Type[] args) where T : class
                {
                    var m = t.GetMethod(name, all, null, args, null); if (m == null) throw new MissingMethodException(t.Name, name);
                    return (T)(object)Delegate.CreateDelegate(typeof(T), m);
                }
                read = Make<Func<MethodBase, PatchInfo>>(shared, "GetPatchInfo", typeof(MethodBase));
                store = Make<Action<MethodBase, MethodInfo, PatchInfo>>(shared, "UpdatePatchInfo", typeof(MethodBase), typeof(MethodInfo), info);
                pack = Make<Func<PatchInfo, byte[]>>(asm.GetType("HarmonyLib.PatchInfoSerialization", true), "Serialize", info);
                build = Make<Func<MethodBase, PatchInfo, MethodInfo>>(asm.GetType("HarmonyLib.PatchFunctions", true), "UpdateWrapper", typeof(MethodBase), info);
                pre = Make<Action<PatchInfo, string, HarmonyMethod[]>>(info, "AddPrefixes", typeof(string), typeof(HarmonyMethod[]));
                post = Make<Action<PatchInfo, string, HarmonyMethod[]>>(info, "AddPostfixes", typeof(string), typeof(HarmonyMethod[]));
                trans = Make<Action<PatchInfo, string, HarmonyMethod[]>>(info, "AddTranspilers", typeof(string), typeof(HarmonyMethod[]));
                found = AccessTools.FieldRefAccess<Patch, MethodInfo>("patchMethod");
                fin = Make<Action<PatchInfo, string, HarmonyMethod[]>>(info, "AddFinalizers", typeof(string), typeof(HarmonyMethod[]));
                state = shared.GetField("state", all)?.GetValue(null) as Dictionary<MethodBase, byte[]>;
                locker = typeof(PatchProcessor).GetField("locker", all)?.GetValue(null);
                usable = state != null && locker != null;
                if (!usable) Status = "이 Harmony 판과 달라 쉼";
            }
            catch (Exception ex) { usable = false; Status = "이 Harmony 판과 달라 쉼: " + ex.Message; }
            return usable;
        }

        internal static void Begin()
        {
            if (active || !Enabled || !Look()) return;
            order.Clear(); dirty.Clear(); held = direct = 0; broken = false; active = true; PatchTurbo.On();
        }

        // harmony.Patch 대신 부른다. 하는 일은 PatchProcessor.Patch 와 같고, 묶는 중이면 껍데기 만들기만 미룬다
        internal static MethodInfo Hook(this Harmony harmony, MethodBase original, HarmonyMethod prefix = null, HarmonyMethod postfix = null, HarmonyMethod transpiler = null, HarmonyMethod finalizer = null)
        {
            // 못 거는 대상(없음, 물려받은 함수)은 Harmony 가 원래대로 예외를 던지게 한다
            if (!Enabled || original == null || original.DeclaringType != original.ReflectedType || Environment.CurrentManagedThreadId != WindowGhost.MainThread || !Look())
                return harmony.Patch(original, prefix, postfix, transpiler, finalizer);
            bool later = active && transpiler == null; MethodInfo made = null;
            try { lock (locker)
            {
                var info = read(original) ?? new PatchInfo();
                pre(info, harmony.Id, new[] { prefix }); post(info, harmony.Id, new[] { postfix }); trans(info, harmony.Id, new[] { transpiler }); fin(info, harmony.Id, new[] { finalizer });
                if (later) { var bytes = pack(info); lock (state) state[original] = bytes; }
                else { Fill(info); made = build(original, info); store(original, made, info); }
            } } catch { broken = true; throw; }
            if (later) { held++; if (dirty.Add(original)) order.Add(original); }
            else if (active) { direct++; dirty.Remove(original); }   // 미뤄 둔 것까지 합쳐 만들어졌다
            return made;
        }

        // 저장된 정보를 풀면 패치 함수가 비어 있고, Harmony 는 하나마다 모든 어셈블리 이름을 비교해 다시 찾는다(HarmonyResolve.cs). 아는 것을 미리 채운다
        private static void Fill(PatchInfo info) { Fill(info.prefixes); Fill(info.postfixes); Fill(info.transpilers); Fill(info.finalizers); }
        private static void Fill(Patch[] list)
        {
            foreach (var p in list) { ref MethodInfo m = ref found(p); if (m == null) m = HarmonyResolve.Known(p); }
        }

        // 미뤄 둔 껍데기를 만든다. false 면 어떤 함수에서 실패한 것이라 모두 풀고 묶지 않고 다시 걸어야 한다
        internal static bool End()
        {
            if (!active) return true;
            active = false; long t = Stopwatch.GetTimestamp(); int made = 0; bool ok = !broken;
            if (broken) { Enabled = false; Lg.I("[패치 묶기] 설치 중에 실패한 패치가 있어 모두 풀고 하나씩 다시 겁니다"); order.Clear(); }
            foreach (var original in order)
            {
                if (!dirty.Contains(original)) continue;
                try { Rebuild(original); made++; dirty.Remove(original); }
                catch (Exception ex)
                {
                    ok = false; Enabled = false;
                    Lg.I("[패치 묶기] " + original.DeclaringType?.Name + "." + original.Name + " 실패: 하나씩 다시 겁니다 - " + (ex.InnerException ?? ex).Message); break;
                }
            }
            Status = "미룬 패치 " + held + "개 -> 껍데기 " + made + "개 " + ((Stopwatch.GetTimestamp() - t) * 1000 / Stopwatch.Frequency) + "ms, 바로 건 것 " + direct + "개" + (ok ? "" : ", 실패");
            order.Clear(); dirty.Clear(); PatchTurbo.Off();
            return ok;
        }

        private static void Rebuild(MethodBase original)
        {
            lock (locker) { var info = read(original) ?? new PatchInfo(); Fill(info); store(original, build(original, info), info); }
        }

        // harmony.UnpatchAll(id) 대신 부른다. 남는 패치는 같다. Harmony 는 ID 하나를 풀 때마다 패치된 함수 전부의 정보를 다시 풀어 읽고 패치 함수를 하나씩 다시 찾는다
        internal static void Unhook(this Harmony harmony, string id)
        {
            if (id == null || active || !Enabled || Environment.CurrentManagedThreadId != WindowGhost.MainThread || !Look()) { harmony.UnpatchAll(id); return; }
            int methods, removed; if (!Remove(new[] { id }, true, out methods, out removed)) harmony.UnpatchAll(id);
        }

        // 여러 ID 의 패치를 함수마다 한 번에 푼다. Harmony.UnpatchAll(id) 를 ID 마다 부른 것과 남는 패치·순서가 같다
        internal static void UnpatchAll(ICollection<string> ids)
        {
            if (active) End();
            int methods = 0, removed = 0; long t = Stopwatch.GetTimestamp(); bool ok = Enabled && Look();
            if (ok) { PatchTurbo.On(); ok = Remove(ids, false, out methods, out removed); }
            PatchTurbo.Off();
            if (!ok)
                foreach (var id in ids)
                    try { new Harmony(id).UnpatchAll(id); } catch (Exception ex) { Lg.E("해제 실패 " + id + ": " + ex.Message); }
            Status = "푼 패치 " + removed + "개, 함수 " + methods + "개 " + ((Stopwatch.GetTimestamp() - t) * 1000 / Stopwatch.Frequency) + "ms" + (ok ? "" : ", 원래 방식 포함") + PatchTurbo.Cells;
        }

        private static bool Remove(ICollection<string> ids, bool few, out int methods, out int removed)
        {
            methods = removed = 0; bool ok = true;
                foreach (var original in new List<MethodBase>(Harmony.GetAllPatchedMethods()))
                {
                    try
                    {
                        if (few) { var now = PatchInfoCache.Get(original); if (now == null || !Has(now, ids)) continue; }   // 풀어 읽은 결과를 기억해 두는 쪽으로 먼저 거른다
                        lock (locker)
                        {
                            var info = read(original); if (info == null) continue;
                            bool body = original.HasMethodBody();   // Harmony 도 몸이 없는 함수에서는 트랜스파일러만 푼다
                            int n = Drop(ref info.transpilers, ids); if (body) n += Drop(ref info.prefixes, ids) + Drop(ref info.postfixes, ids) + Drop(ref info.finalizers, ids);
                            if (n == 0) continue;
                            Fill(info); store(original, build(original, info), info); methods++; removed += n;
                        }
                    }
                    catch (Exception ex) { ok = false; Lg.I("[패치 묶기] " + original.DeclaringType?.Name + "." + original.Name + " 풀기 실패: 원래 방식으로 풉니다 - " + (ex.InnerException ?? ex).Message); }
                }
            return ok;
        }

        private static bool Has(Patches info, ICollection<string> ids)
        {
            foreach (var p in info.Prefixes) if (ids.Contains(p.owner)) return true; foreach (var p in info.Postfixes) if (ids.Contains(p.owner)) return true;
            foreach (var p in info.Transpilers) if (ids.Contains(p.owner)) return true; foreach (var p in info.Finalizers) if (ids.Contains(p.owner)) return true;
            return false;
        }

        private static int Drop(ref Patch[] list, ICollection<string> ids)
        {
            int n = 0; foreach (var p in list) if (ids.Contains(p.owner)) n++;
            if (n == 0) return 0;
            var keep = new Patch[list.Length - n]; int k = 0; foreach (var p in list) if (!ids.Contains(p.owner)) keep[k++] = p;
            list = keep; return n;
        }

#if AUTOTEST
        // 걸린 패치 전부와 이 모드의 단순한 정적 값 전부를 정렬해 쓴다(설치 방식 두 가지의 결과 비교용)
        internal static string Dump(string dir)
        {
            var lines = new List<string>();
            foreach (var m in Harmony.GetAllPatchedMethods())
            {
                var info = Harmony.GetPatchInfo(m); if (info == null) continue; string name = m.DeclaringType + "." + m;
                void Add(string kind, IEnumerable<Patch> list) { foreach (var p in list) lines.Add("P " + name + " | " + kind + " " + p.index + " " + p.priority + " " + p.owner + " " + p.PatchMethod?.DeclaringType + "." + p.PatchMethod?.Name + " <" + string.Join(",", p.before ?? new string[0]) + ">" + string.Join(",", p.after ?? new string[0])); }
                Add("pre", info.Prefixes); Add("post", info.Postfixes); Add("trans", info.Transpilers); Add("fin", info.Finalizers);
            }
            int patches = lines.Count;
            foreach (var t in AccessTools.GetTypesFromAssembly(typeof(PatchBatch).Assembly))
            {
                if (t.ContainsGenericParameters || t.Name.StartsWith("<")) continue;
                foreach (var f in t.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (f.IsLiteral || !(f.FieldType.IsPrimitive || f.FieldType.IsEnum || f.FieldType == typeof(string))) continue;
                    try { lines.Add("S " + t.FullName + "." + f.Name + " = " + Convert.ToString(f.GetValue(null), System.Globalization.CultureInfo.InvariantCulture)); } catch (Exception ex) { lines.Add("S " + t.FullName + "." + f.Name + " ! " + (ex.InnerException ?? ex).GetType().Name); }
                }
            }
            lines.Sort(StringComparer.Ordinal); System.IO.File.WriteAllLines(System.IO.Path.Combine(dir, "statedump.txt"), lines.ToArray());
            return "패치 " + patches + "개, 상태값 " + (lines.Count - patches) + "개";
        }
#endif
    }
}
