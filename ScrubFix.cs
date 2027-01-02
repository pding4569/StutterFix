using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;

namespace StutterFix
{
    // 곡 중간부터 재생할 때 지나간 효과를 목록에서 한 번에 지우기.
    //
    // scrVfxPlus.ScrubToTime 은 이미 지나간 효과를 실행한 뒤 effects.Remove(효과) 로 하나씩 지운다.
    // 하나 지울 때마다 처음부터 찾고 뒤를 전부 당겨서 효과 수의 제곱으로 늘어난다.
    // DD 391.8초부터 재생(편집기): 시작 프레임 19.3초 중 11.8초가 이것이었다(2026-12-20, 표본 27,022개).
    //
    // Remove 호출만 "나중에 지울 것"으로 모으고, 함수가 끝날 때(예외여도) 한 번에 지운다. 지우는 동안 목록을 읽는 코드는 없다.
    // 지운 뒤 남는 효과와 순서는 같다. 같은 효과가 목록에 두 번 있으면 원래도 두 번 다 지운다(두 번 다 모이므로).
    internal static partial class ScrubFix
    {
        internal static bool Enabled = true;
        internal static long Runs, Removed;
        internal static double LastMs;
        private static int replaced;
        private static readonly HashSet<ffxPlusBase> pending = new HashSet<ffxPlusBase>(new ByRef());
        private static readonly List<ffxPlusBase> order = new List<ffxPlusBase>();
        private static List<ffxPlusBase> target;
        private struct Range { internal int Start, End; }
        private static readonly List<Range> ranges = new List<Range>();
        private static List<ffxPlusBase>.Enumerator versionGuard;
        private static int nextSearch;
        private static bool ordered;

        private sealed class ByRef : IEqualityComparer<ffxPlusBase>
        {
            public bool Equals(ffxPlusBase a, ffxPlusBase b) { return ReferenceEquals(a, b); }
            public int GetHashCode(ffxPlusBase o) { return RuntimeHelpers.GetHashCode(o); }
        }

        internal static void Install(Harmony h)
        {
            replaced = 0;
            var m = AccessTools.Method(typeof(scrVfxPlus), "ScrubToTime");
            if (m == null) { Lg.I("[중간부터 재생] ScrubToTime 없음 - 원래대로"); return; }
            h.Hook(m, transpiler: new HarmonyMethod(typeof(ScrubFix), nameof(Transpiler)), finalizer: new HarmonyMethod(typeof(ScrubFix), nameof(Finish)));
            if (replaced != 1) Lg.I("[중간부터 재생] 목록에서 지우는 곳 " + replaced + "곳 (예상 1)");
            InstallLists(h);
#if AUTOTEST
            h.Hook(m, prefix: new HarmonyMethod(typeof(ScrubFix), nameof(SeedRandom)));
            var late = AccessTools.Method(typeof(scrDecorationManager), "LateUpdate");
            if (late != null) h.Hook(late, postfix: new HarmonyMethod(typeof(ScrubFix), nameof(ShootLate)) { priority = Priority.Last });
#endif
        }

        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> ins)
        {
            var orig = AccessTools.Method(typeof(List<ffxPlusBase>), "Remove", new[] { typeof(ffxPlusBase) });
            var mine = AccessTools.Method(typeof(ScrubFix), nameof(RemoveLater));
            replaced = 0;   // 같은 함수를 다시 패치하면(다른 모드 포함) 이 함수도 다시 불린다
            foreach (var c in ins)
            {
                if ((c.opcode == OpCodes.Callvirt || c.opcode == OpCodes.Call) && orig != null && Equals(c.operand, orig)) { c.opcode = OpCodes.Call; c.operand = mine; replaced++; }
                yield return c;
            }
        }

        public static bool RemoveLater(List<ffxPlusBase> list, ffxPlusBase e)
        {
            if (!Enabled) return list.Remove(e);
            if (target != null && !ReferenceEquals(target, list)) Flush();
            if (target == null)
            {
                target = list; versionGuard = list.GetEnumerator(); nextSearch = 0; ordered = true;
            }
            order.Add(e);
            // 게임은 effects를 앞에서부터 훑어 모은 제거 목록을 그대로 전달한다.
            // 이 탐색은 호출마다 이어 가므로 전부 합쳐 O(n), 해시 조회 없이 지울 구간을 기록한다.
            if (ordered)
            {
                int i = nextSearch;
                while (i < list.Count && !ReferenceEquals(list[i], e)) i++;
                if (i == list.Count) ordered = false;
                else
                {
                    int last = ranges.Count - 1;
                    if (last >= 0 && ranges[last].End == i) { var r = ranges[last]; r.End = i + 1; ranges[last] = r; }
                    else ranges.Add(new Range { Start = i, End = i + 1 });
                    nextSearch = i + 1;
                }
            }
            return true;
        }

        public static void Finish() { if (target != null) Flush(); EndLists(); }

        private static void Flush()
        {
            var list = target; target = null;
            try
            {
#if AUTOTEST
                List<ffxPlusBase> want = null;
                if (Verify) { want = new List<ffxPlusBase>(list); foreach (var e in order) want.Remove(e); }
#endif
                long t0 = Stopwatch.GetTimestamp();
                // 같은 개수로 항목을 바꾼 경우도 Enumerator의 버전 검사로 잡는다.
                if (ordered) try { versionGuard.MoveNext(); } catch (InvalidOperationException) { ordered = false; }
                int n;
                if (ordered) n = Compact(list);
                else
                {
                    foreach (var e in order) pending.Add(e);
                    n = list.RemoveAll(e => pending.Contains(e));   // 순서 밖 요청/목록 변경은 기존 방식
                }
                LastMs = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency; Runs++; Removed += n;
#if AUTOTEST
                if (want != null)
                {
                    int diff = Math.Abs(want.Count - list.Count);
                    for (int i = 0; i < want.Count && i < list.Count; i++) if (!ReferenceEquals(want[i], list[i])) diff++;
                    Checks++; Different += diff;
                }
#endif
            }
            finally { pending.Clear(); order.Clear(); ranges.Clear(); versionGuard.Dispose(); versionGuard = default(List<ffxPlusBase>.Enumerator); }
        }

        private static int Compact(List<ffxPlusBase> list)
        {
            if (ranges.Count == 0) return 0;
            int count = list.Count, write = ranges[0].Start; var items = PrepLean.Items(list);
            // 지울 구간은 읽지도 않고 건너뛰고, 남는 구간만 앞으로 복사한다. 뒤는 한 번만 비운다.
            for (int r = 0; r < ranges.Count; r++)
            {
                int end = r + 1 < ranges.Count ? ranges[r + 1].Start : count;
                int from = ranges[r].End, many = end - from; if (many <= 0) continue;
                if (items != null) { System.Array.Copy(items, from, items, write, many); write += many; }
                else for (int read = from; read < end; read++) list[write++] = list[read];
            }
            list.RemoveRange(write, count - write);
            return count - write;
        }

#if AUTOTEST
        internal static bool Verify;
        internal static long Checks, Different;
        internal static string State()
        {
            return (Enabled ? "켬" : "끔") + " 바꾼 곳 " + replaced + " | 실행 " + Runs + "번, 지운 효과 " + Removed + "개, 마지막 " + LastMs.ToString("F1") + "ms | 원래 방식과 대조 " + Checks + "번 다름 " + Different
                + " | " + ListState() + " | 남은 효과 " + (scrVfxPlus.instance != null && scrVfxPlus.instance.effects != null ? scrVfxPlus.instance.effects.Count : -1);
        }
#endif
    }
}
