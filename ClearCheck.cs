using System;
using HarmonyLib;

namespace StutterFix
{
    // 곡을 깨는 순간의 "모두 완벽" 확인(scrMarginTracker.IsAllPurePerfect).
    //
    // 원래: hitMargins.All(h => h.IsPerfect()) 이고 IsPerfect 는 배열에서 Linq Contains 로 찾는다. 친 타일 수만큼 되풀이되고
    // 깨는 프레임에 여러 번(판정 관리·등불·자세한 결과) 불려, HELLO (BPM) 2026 은 한 프레임에 10.5ms 였다(모두 완벽일 때 가장 길다).
    // 판정 종류마다 IsPerfect 를 한 번씩만 물어 두고 목록을 훑는다. 종류마다 묻는 것은 부를 때마다 다시 하므로(약 12번)
    // 다른 모드가 IsPerfect 를 바꿔도 그 답을 따른다. 앞의 두 조건(중간 저장에서 시작, 실패한 타일)과 순서는 원래와 같다.
    internal static class ClearCheck
    {
        internal static bool Enabled = true;

        internal static void Install(Harmony h)
        {
            var m = AccessTools.Method(typeof(scrMarginTracker), "IsAllPurePerfect", Type.EmptyTypes);
            if (m == null || m.ReturnType != typeof(bool)) { Lg.I("[곡 끝] IsAllPurePerfect 없음 - 원래대로"); return; }
            h.Patch(m, prefix: new HarmonyMethod(typeof(ClearCheck), nameof(Prefix)));
        }

        public static bool Prefix(scrMarginTracker __instance, ref bool __result)
        {
            if (!Enabled) return true;
            var list = __instance.hitMargins;
            var controller = ADOBase.controller;
            int kinds = __instance.hitMarginsCount != null ? __instance.hitMarginsCount.Length : 0;
            if (list == null || kinds == 0 || kinds > 64 || !controller) return true;
            if (controller.startedFromCheckpoint || __instance.GetHits(HitMargin.FailedFloor) > 0) { __result = false; return false; }
            ulong known = 0, perfect = 0;
            for (int i = 0; i < list.Count; i++)
            {
                int k = (int)list[i];
                if ((uint)k >= 64u) return true;   // 모르는 값: 원래 코드로
                ulong bit = 1UL << k;
                if ((known & bit) == 0) { known |= bit; if (HitMarginHelper.IsPerfect(list[i])) perfect |= bit; }
                if ((perfect & bit) == 0) { __result = false; return false; }
            }
            __result = true;
            return false;
        }

#if AUTOTEST
        // 지금 판정 목록과 값 하나씩 바꾼 목록들에서 원래 코드와 답을 비교한다
        internal static string Verify()
        {
            var t = scrMistakesManager.marginTrackers[0];
            var saved = t.hitMargins; var counts = (int[])t.hitMarginsCount.Clone();
            int cases = 0, different = 0, yes = 0; bool was = Enabled; double original = 0, mine = 0;
            try
            {
                foreach (HitMargin odd in Enum.GetValues(typeof(HitMargin)))
                    foreach (int at in new[] { -1, 0, 5000, 9999 })
                        foreach (int size in new[] { 0, 1, 10000 })
                        {
                            var list = new System.Collections.Generic.List<HitMargin>();
                            Array.Clear(t.hitMarginsCount, 0, t.hitMarginsCount.Length);
                            for (int i = 0; i < size; i++) { var v = i == at ? odd : HitMargin.XPerfect; list.Add(v); t.hitMarginsCount[(int)v]++; }
                            t.hitMargins = list;
                            var sw = System.Diagnostics.Stopwatch.StartNew(); Enabled = false; bool a = t.IsAllPurePerfect(); original += sw.Elapsed.TotalMilliseconds;
                            sw.Restart(); Enabled = true; bool b = t.IsAllPurePerfect(); mine += sw.Elapsed.TotalMilliseconds;
                            cases++; if (a != b) different++; if (a) yes++;
                        }
            }
            finally { Enabled = was; t.hitMargins = saved; Array.Copy(counts, t.hitMarginsCount, counts.Length); }
            return "CLEAR_VERIFY cases=" + cases + " all_perfect=" + yes + " different=" + different + " original_ms=" + original.ToString("F1") + " fast_ms=" + mine.ToString("F1");
        }
#endif
    }
}
