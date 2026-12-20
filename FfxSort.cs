using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using HarmonyLib;

namespace StutterFix
{
    // 재생 준비 끝의 효과 정렬 (2026-12-20).
    // scnGame.PrepVfx 는 효과 전부를 LINQ 로 (startTime - startEffectOffset, floor.seqID) 순서로 정렬한다(안정 정렬. DD 20만 개: 표본 약 80ms).
    // 같은 키를 한 번만 뽑아 두고, 이미 순서가 맞는 구간을 찾아 합치는 안정 정렬로 바꾼다. 결과 목록은 원래와 같다.
    // NaN·예외·예상 밖 상태면 원래 식을 그대로 쓴다.
    internal static class FfxSort
    {
        internal static bool Enabled = true, Verify;
        internal static int Sorted, Fallback, Checked, Different;
        internal static double LastMs, LastOrigMs;

        internal static void Install(Harmony h)
        {
            try
            {
                var m = AccessTools.Method(typeof(scnGame), "PrepVfx", new[] { typeof(List<scrFloor>), typeof(int), typeof(List<ADOFAI.LevelEvent>), typeof(bool) });
                h.Patch(m, transpiler: new HarmonyMethod(typeof(FfxSort), nameof(Transpiler)));
            }
            catch (Exception e) { Lg.I("[효과 정렬] 적용 안 함: " + (e.InnerException ?? e).Message); }
        }

        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
        {
            var list = new List<CodeInstruction>(code);
            var toList = AccessTools.Method(typeof(Enumerable), "ToList").MakeGenericMethod(typeof(ffxPlusBase));
            int order = 0, then = 0, at = -1, n = 0;
            for (int i = 0; i < list.Count; i++)
            {
                var mi = list[i].operand as System.Reflection.MethodInfo;
                if (mi == null || mi.DeclaringType != typeof(Enumerable)) continue;
                if (mi.Name.StartsWith("OrderBy")) order++;
                if (mi.Name.StartsWith("ThenBy")) then++;
                if (mi == toList) { n++; at = i; }
            }
            if (order != 1 || then != 1 || n != 1) throw new InvalidOperationException("PrepVfx 정렬 모양이 다름 " + order + "/" + then + "/" + n);
            list[at].opcode = OpCodes.Call; list[at].operand = AccessTools.Method(typeof(FfxSort), nameof(ToList));
            return list;
        }

        public static List<ffxPlusBase> ToList(IEnumerable<ffxPlusBase> ordered)
        {
            if (!Enabled) return ordered.ToList();
            List<ffxPlusBase> mine = null; long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            try { mine = Sort(scrVfxPlus.instance.effects); } catch { }
            LastMs = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            if (mine == null) { Fallback++; return ordered.ToList(); }
            Sorted++;
            if (Verify)
            {
                t0 = System.Diagnostics.Stopwatch.GetTimestamp(); var orig = ordered.ToList();
                LastOrigMs = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                int bad = orig.Count == mine.Count ? 0 : 1; for (int i = 0; i < orig.Count && i < mine.Count; i++) if (!ReferenceEquals(orig[i], mine[i])) bad++;
                Checked++; Different += bad;
                Lg.I(string.Format("[효과 정렬 검증] {0}개 중 다른 자리 {1} | 새 방식 {2:F1}ms, 원래 {3:F1}ms", orig.Count, bad, LastMs, LastOrigMs));
                return orig;
            }
            return mine;
        }

        private static List<ffxPlusBase> Sort(List<ffxPlusBase> src)
        {
            int n = src.Count; var key = new double[n]; var seq = new int[n];
            for (int i = 0; i < n; i++)
            {
                var f = src[i]; double k = f.startTime - f.startEffectOffset;
                if (double.IsNaN(k)) return null;
                key[i] = k; seq[i] = f.floor.seqID;
            }
            var a = new int[n]; var b = new int[n]; var runs = new List<int>();
            for (int i = 0; i < n; i++)
            {
                a[i] = i;
                if (i == 0 || key[i] < key[i - 1] || (key[i] == key[i - 1] && seq[i] < seq[i - 1])) runs.Add(i);
            }
            runs.Add(n);
            while (runs.Count > 2)
            {
                var next = new List<int>(runs.Count / 2 + 2);
                for (int r = 0; r + 1 < runs.Count; r += 2)
                {
                    int lo = runs[r], mid = runs[r + 1], hi = r + 2 < runs.Count ? runs[r + 2] : mid;
                    next.Add(lo); int x = lo, y = mid, o = lo;
                    while (x < mid && y < hi)
                    {
                        int p = a[x], q = a[y];
                        // 같으면 앞의 것 먼저 (안정)
                        if (key[q] < key[p] || (key[q] == key[p] && seq[q] < seq[p])) { b[o++] = q; y++; } else { b[o++] = p; x++; }
                    }
                    while (x < mid) b[o++] = a[x++];
                    while (y < hi) b[o++] = a[y++];
                }
                next.Add(n); runs = next; var t = a; a = b; b = t;
            }
            var res = new List<ffxPlusBase>(n);
            for (int i = 0; i < n; i++) res.Add(src[a[i]]);
            return res;
        }
    }
}
