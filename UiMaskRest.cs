using System;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;

namespace StutterFix
{
    // 재생 중 꺼진 캔버스의 글자·그림 자르기 계산 쉬기 (2026-12-22)
    //   편집기에서 재생하면 설정 창(settingsPanel)의 캔버스는 꺼져 아무것도 그리지 않는데, 그 안의 RectMask2D 8개가
    //   매 프레임 자르기 범위를 다시 계산했다(프로파일: Timeline 38us, HELLO 53us, Windflower 51us). 게임 화면에는 이런 마스크가 없다.
    //   PerformClipping 의 결과는 그 순간의 위치·크기·대상 목록으로만 정해진다(지난 범위는 바뀐 것만 다시 넣는 데 쓴다).
    //   캔버스가 다시 켜진 프레임에는 그리기 전에 원래 함수가 돌므로 그려지는 것은 같다.
    //   쉬는 조건: 곡 재생 중 + 마스크 위의 캔버스가 하나뿐 + 그 캔버스가 꺼져 있음. 부모가 바뀌어 다시 계산해야 하면 원래대로 돈다.
    internal static class UiMaskRest
    {
        internal static bool Enabled = true;
        internal static long Skipped;
        private static readonly ConditionalWeakTable<RectMask2D, Canvas> nearest = new ConditionalWeakTable<RectMask2D, Canvas>();
        private static AccessTools.FieldRef<RectMask2D, Canvas> canvasOf;
        private static AccessTools.FieldRef<RectMask2D, bool> recalc;

        internal static void Install(Harmony h)
        {
            var m = AccessTools.DeclaredMethod(typeof(RectMask2D), "PerformClipping");
            if (m == null || AccessTools.Field(typeof(RectMask2D), "m_Canvas")?.FieldType != typeof(Canvas)
                || AccessTools.Field(typeof(RectMask2D), "m_ShouldRecalculateClipRects")?.FieldType != typeof(bool)) { Lg.I("[꺼진 UI 쉬기] 엔진 코드 모양이 달라 끔"); return; }
            canvasOf = AccessTools.FieldRefAccess<RectMask2D, Canvas>("m_Canvas");
            recalc = AccessTools.FieldRefAccess<RectMask2D, bool>("m_ShouldRecalculateClipRects");
            h.Patch(m, prefix: new HarmonyMethod(typeof(UiMaskRest), nameof(Prefix)));
            Lg.I("[꺼진 UI 쉬기] 설치");
        }

        public static bool Prefix(RectMask2D __instance)
        {
            if (!Enabled || !Hitch.Playing) return true;
            var c = canvasOf(__instance);
            if ((object)c == null) return true;
            if (recalc(__instance)) { nearest.Remove(__instance); return true; }
            if (!c || c.enabled) return true;
            Canvas n;
            if (!nearest.TryGetValue(__instance, out n))
            {
                n = __instance.GetComponentInParent<Canvas>(true);
                if ((object)n == null) return true;
                nearest.Add(__instance, n);
            }
            if (!ReferenceEquals(n, c)) return true;   // 사이에 다른 캔버스가 있으면 따로 그려질 수 있다
            Skipped++;
            return false;
        }
    }
}
