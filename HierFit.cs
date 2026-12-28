using System;
using UnityEngine;

namespace StutterFix
{
    // 물체 묶음(같은 뿌리 아래 변환 전부)의 용량을 실제 수에 맞춘다 (2026-12-28).
    // 엔진은 묶음 안에서 하나만 움직여도, 그림·충돌·파티클·글자판마다 그 묶음의 "용량" 전체를 한 칸씩 훑는다(TransformChangeDispatch::ScanAndHandleChangesJob).
    // 용량은 모자랄 때 늘기만 하고 줄지 않는다. 편집기 안에서 맵을 바꿔 열면 장식 묶음의 뿌리(Decoration Container)는 그대로라, 앞의 큰 맵 때 늘어난 용량이
    // 다음 맵에도 남는다: DD(58,384칸) 다음에 연 eLadia 는 1,241칸만 쓰면서 가벼운 구간 1390 -> 1186 FPS, 7777 은 1058 -> 907 FPS 였다.
    internal static class HierFit
    {
        internal static bool Enabled = true; internal static long Fits; private static string last = "아직";
        internal static string State() { return (Enabled ? "켬" : "끔") + ", 맞춘 묶음 " + Fits + ", 마지막 " + last; }

        // 편집기가 장식을 전부 지운 직후: 남은 것은 뿌리뿐이라 거의 공짜다
        internal static void AfterClear(scrDecorationManager mgr) { if (Enabled && mgr) try { One(mgr.transform, 0); } catch (Exception x) { Off(x); } }

        // 맵을 연 뒤와 재생 준비 끝(곡이 시작되기 전)에
        internal static void Check(string when)
        {
            if (!Enabled) return;
            try
            {
                long t0 = System.Diagnostics.Stopwatch.GetTimestamp(), before = Fits; string s = "";
                var mgr = scrDecorationManager.instance; if (mgr && !DecoDetach.DetachActive) s += One(mgr.transform, 64);   // 장식을 떼어 둔 동안은 곧 다시 붙는다
                var ed = scnEditor.instance; if (ed) s += One(ed.transform.root, 1500);   // 화면 부품은 편집하는 동안 몇백 개씩 는다. 빠듯하면 엔진이 두 배로 키운다
                var lm = ADOBase.lm; if (lm && lm.listFloors != null && lm.listFloors.Count > 0 && lm.listFloors[0]) s += One(lm.listFloors[0].transform.root, 64);
                var hits = HitTexts(); if (hits) s += One(hits.root, 64);
                if (Fits == before) return;
                last = when + ":" + s + " (" + ((System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency).ToString("F1") + "ms)"; Lg.I("[묶음 용량] " + last);
            }
            catch (Exception x) { Off(x); }
        }
        private static Transform HitTexts() { var p = ADOBase.playerManager; var m = p ? p.hitTextManager : null; var g = m != null ? m.hitTextContainer : null; return g ? g.transform : null; }
        private static string One(Transform t, int room)
        {
            int cap = t.hierarchyCapacity; if (cap < 1500) return ""; int n = t.hierarchyCount, want = room > 0 ? n + Math.Max(room, n / 64) : n;
            if (cap - want < Math.Max(1000, room)) return ""; t.hierarchyCapacity = want; Fits++; return " " + t.name + " " + cap + " -> " + t.hierarchyCapacity;
        }
        private static void Off(Exception x) { Enabled = false; Lg.W("[묶음 용량] 안 함: " + x.GetType().Name + " " + x.Message); }
    }
}
