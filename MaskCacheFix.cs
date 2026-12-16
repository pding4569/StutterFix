using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    // 알파 마스크 캐시 다시 만들기(SpriteAlphaMaskUtils.RefreshMaskCache)에서 장면 전체 훑기 건너뛰기.
    //
    // 장식 Setup 이 doRefreshMaskCache 를 켜면 다음 scrDecorationManager.LateUpdate 가
    // Object.FindObjectsByType<SpriteAlphaMask>(Include) 로 장면 전체를 훑는다. 맵 열기 첫 프레임에
    // Arche 97ms, DD 85ms(2026-12-16 loadtl late). 결과로 남는 것은 targetTag 가 "NO TAG" 가 아닌 마스크를
    // 태그별로 모은 taggedAlphaMaskCache 뿐이다(alphaMaskCache 목록은 이 함수 안에서만 쓰인다).
    // 게임에서 targetTag 를 쓰는 곳은 scrVisualDecoration.SetMaskingTarget 하나이고, 맵의 maskingTarget 이 비어 있으면 "NO TAG" 다.
    //
    // 빠른 길: 지금 장식 목록의 모든 시각 장식 마스크와, SetMaskingTarget 으로 "NO TAG" 아닌 값을 받은 적이 있는 살아 있는
    // 마스크가 모두 "NO TAG" 이면 원래 결과는 빈 사전이다 → 사전·목록 비우기와 lastCache/doRefreshMaskCache 쓰기만 한다.
    // 하나라도 태그가 있으면 원래 함수(순서가 원래 훑기 순서에 달려 있으므로).
    // 자동 시험 `maskcheck`: 다음 빠른 길 직후 원래 훑기로 다시 만들어 사전이 같은지(빈지) 비교한다.
    internal static class MaskCacheFix
    {
        internal static bool Enabled = true;
        internal static int FastRuns, SlowRuns, CheckRuns, CheckDiffs;
        internal static bool CheckNext;
        private static bool inCheck;
        private const string NoTag = "NO TAG";
        private static readonly List<SpriteAlphaMask> tagged = new List<SpriteAlphaMask>();
        private static AccessTools.FieldRef<int> lastCache;
        private static AccessTools.FieldRef<Dictionary<string, List<SpriteAlphaMask>>> taggedCache;
        private static AccessTools.FieldRef<List<SpriteAlphaMask>> allCache;

        internal static void Install(Harmony h)
        {
            try
            {
                var refresh = AccessTools.Method(typeof(SpriteAlphaMaskUtils), "RefreshMaskCache");
                var setTarget = AccessTools.Method(typeof(scrVisualDecoration), "SetMaskingTarget");
                if (refresh == null || setTarget == null) { Lg.I("[마스크 캐시] 함수 없음 - 원래대로"); return; }
                lastCache = AccessTools.StaticFieldRefAccess<int>(AccessTools.Field(typeof(SpriteAlphaMaskUtils), "lastCache"));
                taggedCache = AccessTools.StaticFieldRefAccess<Dictionary<string, List<SpriteAlphaMask>>>(AccessTools.Field(typeof(SpriteAlphaMaskUtils), "taggedAlphaMaskCache"));
                allCache = AccessTools.StaticFieldRefAccess<List<SpriteAlphaMask>>(AccessTools.Field(typeof(SpriteAlphaMaskUtils), "alphaMaskCache"));
                h.Patch(setTarget, postfix: new HarmonyMethod(typeof(MaskCacheFix), nameof(SetTargetPostfix)));
                h.Patch(refresh, prefix: new HarmonyMethod(typeof(MaskCacheFix), nameof(RefreshPrefix)));
            }
            catch (Exception ex) { Enabled = false; Lg.I("[마스크 캐시] 설치 실패: " + ex.Message); }
        }

        public static void SetTargetPostfix(scrVisualDecoration __instance)
        {
            try
            {
                var m = __instance.spriteAlphaMask;
                if (m != null && m.targetTag != NoTag && !tagged.Contains(m)) tagged.Add(m);
            }
            catch { }
        }

        public static bool RefreshPrefix()
        {
            if (!Enabled || lastCache == null || inCheck) return true;
            try
            {
                if (lastCache() >= Time.frameCount) return true;   // 원래 함수가 바로 돌아감
                if (!AllNoTag()) { SlowRuns++; return true; }
                bool check = CheckNext; CheckNext = false;
                taggedCache().Clear();
                allCache().Clear();
                lastCache() = Time.frameCount;
                SpriteAlphaMaskUtils.doRefreshMaskCache = false;
                FastRuns++;
                if (check) Check();
                return false;
            }
            catch (Exception ex) { Enabled = false; Lg.I("[마스크 캐시] 오류 - 끔: " + ex.Message); return true; }
        }

        private static bool AllNoTag()
        {
            for (int i = tagged.Count - 1; i >= 0; i--)
            {
                var m = tagged[i];
                if (m == null) { tagged.RemoveAt(i); continue; }
                if (m.targetTag != NoTag) return false;
            }
            var mgr = scrDecorationManager.instance;
            if (mgr == null) return false;
            var all = mgr.allDecorations;
            for (int i = 0, n = all.Count; i < n; i++)
            {
                var v = all[i] as scrVisualDecoration;
                if (ReferenceEquals(v, null) || v == null) continue;
                var m = v.spriteAlphaMask;
                if (m != null && m.targetTag != NoTag) return false;
            }
            return true;
        }

        // 원래 훑기를 그대로 다시 해서 결과가 빈 사전인지 본다(원래 함수가 lastCache 로 막히지 않게 한 프레임 앞으로 돌림).
        private static void Check()
        {
            CheckRuns++;
            int saved = lastCache();
            lastCache() = saved - 1;
            inCheck = true;
            try { SpriteAlphaMaskUtils.RefreshMaskCache(); }
            finally { inCheck = false; }
            var d = taggedCache();
            int masks = allCache().Count, tags = d.Count, entries = 0;
            foreach (var kv in d) entries += kv.Value.Count;
            Lg.I("[마스크 캐시] 대조 " + (tags == 0 ? "같음" : "다름") + ": 원래 훑기 마스크 " + masks + "개, 태그 " + tags + "개(항목 " + entries + ")");
            if (tags != 0) { CheckDiffs++; return; }   // 다르면 원래 결과를 그대로 둔다
            allCache().Clear();
        }
    }
}
