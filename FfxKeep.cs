using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using ADOFAI;
using HarmonyLib;

namespace StutterFix
{
    // 다시 재생할 때 바뀌지 않은 효과는 되돌리기·Awake·Decode 를 건너뛴다 (2026-12-21).
    // 되돌려 쓰는 효과마다 필드를 전부 지우고 생성자·Awake 를 다시 돌린 뒤 이벤트 글자에서 값을 다시 풀었다(DD 12만 개, 재생 준비마다 약 0.2초).
    // 장식 이동·타일 색·타일 이동은 커스텀 맵에서 재생돼도 풀어 둔 값이 그대로다(게임 코드에서 쓰는 곳 전부 확인: 바깥에서 바뀌는 것은
    // triggered·runManually·conditionalInfo·시작 시각뿐, 안에서는 끝 타일이 앞이면 시작·끝을 서로 바꾸는 것뿐).
    // 건너뛰는 조건: 같은 이벤트 물체 + 그 값 사전·끔 사전이 같은 물체이고 바뀐 횟수도 같음 + 타일 번호·박자 길이 같음 + 타일 목록·장식 관리자·
    // 카메라·지휘자 등 장면 조건 같음 + 다른 모드가 그 함수들을 건드리지 않음. 하나라도 다르면 원래대로 한다.
    internal static partial class FfxReuse
    {
        internal static bool KeepDecode = true;
        internal static int KeptDecode, KeepStale, KeepBad;
        internal static int MoveDecoFresh;   // 장식 이동 효과의 값을 이벤트에서 새로 푼 횟수 (GPU 장식이 지난 표를 다시 써도 되는지 본다)
        private static class KeepType<T> { internal static readonly bool Yes = typeof(T) == typeof(ffxMoveDecorationsPlus) || typeof(T) == typeof(ffxRecolorFloorPlus) || typeof(T) == typeof(ffxMoveFloorPlus); }

        private struct Stamp { internal LevelEvent Event; internal Dictionary<string, object> Data; internal Dictionary<string, bool> Off; internal int DataVersion, OffVersion, Floor, At; internal bool Active; }
        private static Stamp[] stamps; private static int stampCount;
        private static object[] scene;   // 지난 붙이기의 장면 조건
        private static float sceneTile; private static int sceneFloors;
        private static HashSet<LevelEvent> stale;   // 지난 붙이기 뒤에 바뀌었거나 새로 생긴 이벤트
        private static readonly HashSet<ffxPlusBase> swapped = new HashSet<ffxPlusBase>(RefEq<ffxPlusBase>.I);   // 끝 타일이 시작보다 앞인 효과(재생하면 서로 바뀐다)
        private static bool keepOn;
        private static ffxPlusBase lazy; private static Info lazyInfo; private static int lazyFloor; private static float lazyCrotchet;

        private static bool keepTried;
        private static AccessTools.FieldRef<LevelEvent, Dictionary<string, object>> eventData;
        private static AccessTools.FieldRef<Dictionary<string, object>, int> dataVersion;
        private static AccessTools.FieldRef<Dictionary<string, bool>, int> offVersion;
        private static MethodBase[] keepMethods;

        internal static void ForgetKept()
        {
            stamps = null; stampCount = 0; scene = null; stale = null; keepOn = false; lazy = null; lazyInfo = null; swapped.Clear(); ForgetLoop();
        }

        private static bool Moves<V>(AccessTools.FieldRef<Dictionary<string, V>, int> version, V a, V b)
        {
            var d = new Dictionary<string, V> { { "a", a } }; int v = version(d);
            d["a"] = b; if (version(d) == v) return false; v = version(d);
            d["b"] = a; if (version(d) == v) return false; v = version(d);
            d.Remove("b"); if (version(d) == v) return false; v = version(d);
            d.Clear(); return version(d) != v;
        }

        internal static bool CountsChanges(AccessTools.FieldRef<Dictionary<string, object>, int> dv, AccessTools.FieldRef<Dictionary<string, bool>, int> ov) { return Moves<object>(dv, 1, 2) && Moves(ov, false, true); }
        private static bool KeepReady()
        {
            if (!keepTried)
            {
                keepTried = true;
                try
                {
                    var ed = AccessTools.FieldRefAccess<LevelEvent, Dictionary<string, object>>("data");
                    var dv = AccessTools.FieldRefAccess<Dictionary<string, object>, int>("_version");
                    var ov = AccessTools.FieldRefAccess<Dictionary<string, bool>, int>("_version");
                    if (!Moves<object>(dv, 1, 2) || !Moves(ov, false, true)) throw new InvalidOperationException("사전의 바뀐 횟수가 예상과 다름");
                    keepMethods = new MethodBase[]
                    {
                        AccessTools.DeclaredMethod(typeof(ffxPlusBase), "Awake"),
                        AccessTools.DeclaredMethod(typeof(ffxMoveDecorationsPlus), "Awake"), AccessTools.DeclaredMethod(typeof(ffxMoveDecorationsPlus), "Decode"),
                        AccessTools.DeclaredMethod(typeof(ffxRecolorFloorPlus), "Awake"), AccessTools.DeclaredMethod(typeof(ffxRecolorFloorPlus), "Decode"),
                        AccessTools.DeclaredMethod(typeof(ffxMoveFloorPlus), "Awake"), AccessTools.DeclaredMethod(typeof(ffxMoveFloorPlus), "Decode"),
                    };
                    foreach (var m in keepMethods) if (m == null) throw new InvalidOperationException("효과 함수를 못 찾음");
                    eventData = ed; dataVersion = dv; offVersion = ov;
                }
                catch (Exception ex) { eventData = null; Lg.I("[효과 재사용] 풀어 둔 값 남기기 안 씀: " + ex.Message); }
            }
            if (eventData == null || splitHarmony == null) return false;
            foreach (var m in keepMethods)
            {
                var p = Harmony.GetPatchInfo(m);
                if (p != null) foreach (var o in p.Owners) if (o != splitHarmony.Id && (Foreign.Ours(o) || Foreign.Yield("효과 재사용", m, o))) return false;
            }
            return true;
        }

        private static bool IsKeepEvent(LevelEvent e)
        {
            var t = e.eventType;
            return t == LevelEventType.MoveDecorations || t == LevelEventType.RecolorTrack || t == LevelEventType.MoveTrack;
        }

        // 붙이기 시작: 지난번과 장면 조건이 같은지, 어떤 이벤트가 바뀌었는지 본다
        private static void BeginKeep(List<scrFloor> floors, List<LevelEvent> events)
        {
            KeptDecode = KeepStale = 0; keepOn = false; stale = null; lazy = null; loopEqual = loopOdd = false; loopChanged = null;
            if (!KeepDecode || !inPass || !splitReady || floors == null || events == null || ADOBase.customLevel == null || ADOBase.controller == null || !KeepReady()) { stamps = null; stampCount = 0; scene = null; others = null; otherCount = 0; return; }
            var now = new object[] { floors, scnGame.suitableDecManager, scrCamera.instance, scrController.instance, scrConductor.instance, scrVfxPlus.instance, ADOBase.lm, ADOBase.customLevel };
            float tile = ADOBase.controller.tileSize;
            bool same = scene != null && stamps != null && sceneTile == tile && sceneFloors == floors.Count;
            if (same) for (int i = 0; i < now.Length; i++) if (!ReferenceEquals(now[i], scene[i])) { same = false; break; }
            scene = now; sceneTile = tile; sceneFloors = floors.Count;

            var old = stamps; int oldCount = stampCount, n = 0;
            if (old == null || old.Length < events.Count) stamps = new Stamp[events.Count];
            bool lined = same; Dictionary<LevelEvent, Stamp> byEvent = null; Stamp[] kept = old;
            bool all = same; int on = 0, otherOld = otherCount; if (others == null) { others = new Stamp[256]; all = false; }   // 이벤트 전부가 지난번과 같은가 (효과 되살리기)
            for (int i = 0; i < events.Count; i++)
            {
                if ((i & 31) == 0) PrepLean.Events(events, i + 48);
                var e = events[i];
                if (e == null) { all = false; continue; }
                var s = new Stamp { Event = e, Data = eventData(e), Off = e.disabled, Floor = e.floor, At = i, Active = e.active };
                if (s.Data != null) s.DataVersion = dataVersion(s.Data);
                if (s.Off != null) s.OffVersion = offVersion(s.Off);
                if (!IsKeepEvent(e))
                {
                    if (e.active && (e.eventType == LevelEventType.CallMethod || e.eventType == LevelEventType.AddComponent)) loopOdd = true;
                    if (all && (on >= otherOld || !SamePlace(ref others[on], ref s))) all = false;
                    if (on == others.Length) Array.Resize(ref others, on * 2);
                    others[on++] = s; continue;
                }
                if (same)
                {
                    if (lined && (n >= oldCount || !ReferenceEquals(kept[n].Event, e)))
                    {
                        // 이벤트를 넣거나 지웠다: 여기서부터는 이벤트로 찾아 비교한다
                        lined = false; byEvent = new Dictionary<LevelEvent, Stamp>(RefEq<LevelEvent>.I);
                        for (int k = n; k < oldCount; k++) byEvent[kept[k].Event] = kept[k];
                        if (ReferenceEquals(stamps, old)) { stamps = new Stamp[old.Length]; Array.Copy(old, stamps, n); }
                    }
                    Stamp o = default(Stamp);
                    bool ok = lined ? Same(ref kept[n], ref s) : byEvent.TryGetValue(e, out o) && Same(ref o, ref s);
                    if (all && (!lined || !SamePlace(ref kept[n], ref s))) all = false;
                    if (!ok || s.Data == null || s.Off == null) { (stale ?? (stale = new HashSet<LevelEvent>(RefEq<LevelEvent>.I))).Add(e); KeepStale++; }
                }
                stamps[n++] = s;
            }
            for (int k = n; k < oldCount && k < stamps.Length; k++) stamps[k] = default(Stamp);
            for (int k = on; k < otherOld; k++) others[k] = default(Stamp);
            otherCount = on; loopEqual = all && n == oldCount && on == otherOld;
            stampCount = n; keepOn = same; PrepLean.Compared(events, loopEqual, loopChanged);
        }
        // 같은 이벤트가 같은 자리에 있나. 값만 바뀐 것은 따로 모아 그 이벤트만 다시 푼다 (정지하면 편집기가 멈춘 타일의 속성 창을 열며 같은 값을 다시 써서 바뀐 횟수가 늘기도 한다: HELLO).
        // 되풀이·조건 이벤트는 다른 이벤트의 붙이기를 바꾸므로 값이 바뀌면 처음부터 한다
        private static bool SamePlace(ref Stamp a, ref Stamp b)
        {
            if (!ReferenceEquals(a.Event, b.Event) || a.At != b.At || a.Floor != b.Floor || a.Active != b.Active) return false;
            if (Same(ref a, ref b)) return true;
            var t = b.Event.eventType; if (b.Data == null || b.Off == null || t == LevelEventType.RepeatEvents || t == LevelEventType.SetConditionalEvents) return false;
            (loopChanged ?? (loopChanged = new HashSet<LevelEvent>(RefEq<LevelEvent>.I))).Add(b.Event);
            return true;
        }
        private static bool Same(ref Stamp a, ref Stamp b)
        {
            return ReferenceEquals(a.Data, b.Data) && ReferenceEquals(a.Off, b.Off) && a.DataVersion == b.DataVersion && a.OffVersion == b.OffVersion;
        }

        // 붙이기 끝: 이번에 쓰이지 않고 남은 것 중 조건이 바뀐 것은 다음에 건너뛰지 못하게 이벤트 연결을 끊는다(게임에는 없는 것으로 보이는 효과들이다)
        private static void EndKeep()
        {
            FinishLazy();
            if (!keepOn || stale != null)
            {
                foreach (var c in pending) Unkeep(c as ffxPlusBase);
                foreach (var p in parked.Values) foreach (var q in p.ByType.Values) foreach (var c in q.Effects) Unkeep(c);
            }
            keepOn = false; stale = null;
        }
        private static void Unkeep(ffxPlusBase c)
        {
            if (ReferenceEquals(c, null) || ReferenceEquals(c.sourceLevelEvent, null)) return;
            if (!keepOn || stale.Contains(c.sourceLevelEvent)) c.sourceLevelEvent = null;
        }

        // 되돌려 쓰기: 남길 수 있는 종류는 되돌리기와 Awake 를 Decode 때까지 미룬다 (게임은 그 사이 floorID·floors·crotchet 만 쓴다)
        private static void Revive<T>(ffxPlusBase c, Info info)
        {
            if (keepOn && KeepType<T>.Yes)
            {
                if (!c.enabled) c.enabled = true;
                lazyFloor = c.floorID; lazyCrotchet = c.crotchet; lazyInfo = info; lazy = c;
                return;
            }
            info.reset(c);
            if (!c.enabled) c.enabled = true;
            c.Awake();
        }
        private static void FinishLazy()
        {
            var c = lazy; if (ReferenceEquals(c, null)) return;
            lazy = null;
            int id = c.floorID; var floors = c.floors; float crotchet = c.crotchet;
            lazyInfo.reset(c); c.Awake();
            c.floorID = id; c.floors = floors; c.crotchet = crotchet;
        }

        // Decode 자리. true 면 풀어 둔 값을 그대로 쓴다
        private static bool TryKeep(ffxPlusBase e, LevelEvent evnt)
        {
            if (ReferenceEquals(lazy, null)) return false;
            if (!ReferenceEquals(lazy, e) || !ReferenceEquals(e.sourceLevelEvent, evnt) || lazyFloor != e.floorID || lazyCrotchet != e.crotchet
                || stale != null && stale.Contains(evnt) || swapped.Count != 0 && swapped.Contains(e)) { FinishLazy(); return false; }
            e.triggered = false; e.runManually = false; e.startEffectOffset = 0.0;
            if (e.conditionalInfo == null || e.conditionalInfo.Length != 8) e.conditionalInfo = new bool[8];
            KeptDecode++;
            if (Edition.Dev && (KeptDecode & 63) == 1) { CheckKept(e, evnt); return true; }
            lazy = null;
            return true;
        }
        private static void NoteDecoded(ffxPlusBase e)
        {
            bool turn = e is ffxRecolorFloorPlus r ? r.end < r.start : e is ffxMoveFloorPlus m && m.end < m.start;
            if (turn) swapped.Add(e); else if (swapped.Count != 0) swapped.Remove(e);
        }

        // (개발자용) 64개에 하나는 원래대로도 해 보고 모든 필드를 견준다
        private static void CheckKept(ffxPlusBase e, LevelEvent evnt)
        {
            var fields = lazyInfo.fields; var was = new object[fields.Length];
            for (int i = 0; i < fields.Length; i++) was[i] = fields[i].GetValue(e);
            FinishLazy(); e.Decode(evnt);
            for (int i = 0; i < fields.Length; i++)
            {
                string n = fields[i].Name;
                if (n == "startTime" || n == "degreeOffset" || n == "sourceLevelEvent") continue;   // 바로 뒤에서 게임이 다시 쓴다
                object b = fields[i].GetValue(e);
                if (KeptEqual(was[i], b)) continue;
                if (++KeepBad <= 10) Lg.I("[효과 재사용] 남긴 값이 다름: " + e.GetType().Name + "." + n + " " + was[i] + " / " + b);
            }
        }
        private static bool KeptEqual(object a, object b)
        {
            if (ReferenceEquals(a, b) || Equals(a, b)) return true;
            if (a is UnityEngine.Vector2 v && b is UnityEngine.Vector2 w) return v.x.Equals(w.x) && v.y.Equals(w.y);   // Vector2.Equals 는 NaN 끼리 다르다고 한다
            if (a is System.Collections.IList x && b is System.Collections.IList y)
            {
                if (x.Count != y.Count) return false;
                for (int i = 0; i < x.Count; i++) if (!Equals(x[i], y[i])) return false;
                return true;
            }
            return false;
        }

#if AUTOTEST
        // (시험) 편집 흉내: 이벤트 일부의 길이·끔 표시를 바꾸고, 가운데 이벤트 둘을 맞바꾸고, 하나를 빼서 맨 뒤로 옮긴다
        // step 이 음수면 자리는 그대로 두고 값만 바꾼다(모든 종류, 시작 각도와 길이)
        internal static string EditSome(int step)
        {
            var all = ADOBase.customLevel.levelData.levelEvents; int changed = 0, seen = 0;
            if (step < 0)
            {
                foreach (var e in all)
                {
                    if (++seen % -step != 0 || e.eventType == LevelEventType.RepeatEvents || e.eventType == LevelEventType.SetConditionalEvents || e.eventType == LevelEventType.SetSpeed) continue;   // 빠르기를 바꾸면 타일 시각이 바뀌어 되살리지 않는다
                    if (e.TryGet<float>("angleOffset", out var a0)) { e["angleOffset"] = a0 + 15f; changed++; }
                    if (e.TryGet<float>("duration", out var d0) && e.eventType != LevelEventType.Pause && e.eventType != LevelEventType.Hold && e.eventType != LevelEventType.FreeRoam) { e["duration"] = d0 + 0.5f; changed++; }
                }
                return "이벤트 " + all.Count + "개 중 값만 바꿈 " + changed;
            }
            foreach (var e in all)
            {
                if (!IsKeepEvent(e) || ++seen % step != 0) continue;
                if (changed % 2 == 0) e["duration"] = e.GetFloat("duration") + 0.25f;
                else { string k = e.eventType == LevelEventType.RecolorTrack ? "trackStyle" : "positionOffset"; e.disabled[k] = !e.disabled[k]; }
                changed++;
            }
            int mid = all.Count / 2; var a = all[mid]; all[mid] = all[mid + 1]; all[mid + 1] = a;
            int third = all.Count / 3; var b = all[third]; all.RemoveAt(third); all.Add(b);
            return "이벤트 " + all.Count + "개 중 값 바꿈 " + changed + ", 자리 바꿈 2, 옮김 1";
        }
        internal static string KeepState() { return "남김 " + KeptDecode + ", 바뀐 이벤트 " + KeepStale + ", 자리바꿈 효과 " + swapped.Count + ", 남긴 값 다름 " + KeepBad; }
#endif
    }
}
