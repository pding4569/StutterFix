using System;
using System.Collections.Generic;
using ADOFAI;
using HarmonyLib;

namespace StutterFix
{
    // 편집기에서 타일을 고를 때 이벤트 찾기.
    //
    // InspectorPanel.ShowTabsForFloor 는 이벤트 종류 탭마다 scnEditor.GetFloorEvents 를 부르고, 그 함수는 매번 맵의 모든 이벤트를 훑는다.
    // DD(효과 20만 개)에서 편집으로 나갈 때(타일을 다시 고름) 153ms 였고, 타일을 누를 때마다 든다(2026-12-20 표본).
    // ShowTabsForFloor 가 도는 동안만, 처음 한 번 훑으며 그 타일의 이벤트를 종류별로 모아 두고 같은 순서의 새 목록으로 돌려준다.
    // 목록(List 의 변경 번호까지)이나 타일 번호가 바뀌면 다시 훑는다.
    // ShowPanel(탭 누르기, 되돌리기)도 모든 탭에서 InspectorTab.SetSelected → GetSelectedFloorEvents 를 부른다: 되돌리기 한 번에 DD 96ms, Arche 59ms(2026-12-29 표본). 같은 방법으로.
    internal static class FloorEvents
    {
        internal static bool Enabled = true, PanelOn = true;
        internal static long Scans, Answers, Checked, Wrong;
#if AUTOTEST
        internal static bool Verify;
#endif
        private static int depth, floor = -1, version;
        private static List<LevelEvent> source;
        private static readonly Dictionary<LevelEventType, List<LevelEvent>> byType = new Dictionary<LevelEventType, List<LevelEvent>>();
        private static AccessTools.FieldRef<List<LevelEvent>, int> versionRef;

        internal static void Install(Harmony h)
        {
            var show = AccessTools.Method(typeof(InspectorPanel), "ShowTabsForFloor", new[] { typeof(int) });
            var get = AccessTools.Method(typeof(scnEditor), "GetFloorEvents", new[] { typeof(int), typeof(LevelEventType) });
            if (show == null || get == null || AccessTools.Field(typeof(List<LevelEvent>), "_version") == null) { Lg.I("[타일 이벤트 찾기] 대상 없음 - 원래대로"); return; }
            versionRef = AccessTools.FieldRefAccess<List<LevelEvent>, int>("_version");
            h.Hook(show, prefix: new HarmonyMethod(typeof(FloorEvents), nameof(Enter)), finalizer: new HarmonyMethod(typeof(FloorEvents), nameof(Leave)));
            int panels = 0;
            foreach (var m in typeof(InspectorPanel).GetMethods(AccessTools.all))
                if (m.Name == "ShowPanel" && m.DeclaringType == typeof(InspectorPanel) && !m.IsAbstract) { h.Hook(m, prefix: new HarmonyMethod(typeof(FloorEvents), nameof(EnterPanel)), finalizer: new HarmonyMethod(typeof(FloorEvents), nameof(LeavePanel))); panels++; }
            if (panels == 0) Lg.I("[타일 이벤트 찾기] ShowPanel 없음");
            h.Hook(get, prefix: new HarmonyMethod(typeof(FloorEvents), nameof(Find)));
        }

        public static void Enter() { depth++; }
        public static Exception Leave(Exception __exception)
        {
            if (depth > 0) depth--;
            if (depth == 0) { source = null; floor = -1; byType.Clear(); }
            return __exception;
        }

        public static void EnterPanel(ref bool __state) { __state = PanelOn; if (__state) depth++; }
        public static Exception LeavePanel(Exception __exception, bool __state) { return __state ? Leave(__exception) : __exception; }

        public static bool Find(scnEditor __instance, int floorID, LevelEventType eventType, ref List<LevelEvent> __result)
        {
            if (!Enabled || depth == 0 || eventType.IsSetting()) return true;
            List<LevelEvent> all = __instance.events;
            if (all == null) return true;
            if (!ReferenceEquals(all, source) || floor != floorID || version != versionRef(all))
            {
                source = null; byType.Clear();
                for (int i = 0; i < all.Count; i++)
                {
                    var e = all[i];
                    if (e == null) return true;   // 원래 코드처럼 예외가 나게
                    if (e.floor != floorID) continue;
                    if (!byType.TryGetValue(e.eventType, out var l)) byType[e.eventType] = l = new List<LevelEvent>();
                    l.Add(e);
                }
                source = all; floor = floorID; version = versionRef(all); Scans++;
            }
            var r = new List<LevelEvent>();
            if (byType.TryGetValue(eventType, out var found)) r.AddRange(found);
            Answers++;
#if AUTOTEST
            if (Verify)
            {
                Checked++; int n = 0; bool bad = false;
                foreach (var e in all) if (floorID == e.floor && e.eventType == eventType) { if (n >= r.Count || !ReferenceEquals(r[n], e)) bad = true; n++; }
                if (bad || n != r.Count) Wrong++;
            }
#endif
            __result = r;
            return false;
        }
    }
}
