using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using ADOFAI;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    // 바뀐 것이 없는 다시 재생은 이벤트 붙이기 반복을 되풀이하지 않고 지난 재생의 결과를 되살린다 (2026-12-29).
    // ApplyEventsToFloors 의 뒷부분은 이벤트마다 태그를 나누고, 되풀이·조건 표를 찾고, 효과를 찾아 붙이고, 시작 시각을 계산한다
    // (DD 재생마다 약 330ms, Arche 190ms, HELLO 90ms, Lost 100ms). 되돌려 쓰는 효과(FfxReuse·FfxKeep)는 값이 이미 그대로라서
    // 지난번에 어떤 이벤트가 어떤 효과를 어느 타일에 어떤 순서로 붙였는지만 알면 같은 상태를 바로 만들 수 있다.
    // 되살리는 조건: 이벤트 목록 전체가 지난 재생과 같은 물체·같은 순서·같은 값(사전의 바뀐 횟수)·같은 타일·같은 켜짐, 타일마다 시작 시각·박자·속도가
    // 비트까지 같음, 빠르기·음 높이·장면 물체가 같음, 다른 모드가 ApplyEvent 를 건드리지 않음. 하나라도 다르면 원래 반복을 돌리며 새로 적어 둔다.
    //   그대로: 장식 이동·타일 색·타일 이동 (재생이 바꾸는 값만 되돌림)
    //   다시 풂: 그 밖의 되돌려 쓰는 효과 (되돌리기 + Awake + Decode, 원래 순서로)
    //   새로: 되돌려 쓸 수 없는 효과 (게임의 ApplyEvent 를 그대로 부름)
    // 정지할 때의 붙이기(편집 화면)는 효과를 붙이지 않으므로 이벤트 비교와 순서표 다시 만들기를 하지 않고, 이미 다 치운 타일은 다시 훑지 않는다.
    internal static partial class FfxReuse
    {
        internal static bool LoopKeep = true;
        internal static int LoopRuns, LoopSame, LoopAgain, LoopFresh, LoopEdited; internal static string LoopWhy = "";
        private struct Call
        {
            internal LevelEvent Event; internal ffxPlusBase Fx; internal double Start; internal float Offset, Degree, Crotchet;
            internal int Floor, Id, Index;   // Id: 게임이 넘긴 타일 번호(-1 이면 안 넘김), Index: 타일 안 붙인 순서
            internal byte Kind; internal bool Hosted;
        }
        private const byte AsIs = 0, Again = 2, Fresh_ = 3;
        private sealed class LoopRecord
        {
            internal Call[] Calls = new Call[1024]; internal int Count, Tiles, LogicalVersion; internal bool Valid, Split; internal float Bpm, Pitch; internal Call Camera;
            internal List<scrFloor> Floors; internal scrFloor[] Tile = new scrFloor[0]; internal double[] Entry = new double[0], Beat = new double[0]; internal float[] Speed = new float[0];
            internal readonly List<int> CondFloors = new List<int>(), RepeatFloors = new List<int>();
            internal readonly Dictionary<LevelEvent, string> Tags = new Dictionary<LevelEvent, string>(RefEq<LevelEvent>.I);   // 되풀이·조건이 있는 타일의 이벤트 태그(이것이 바뀌면 붙이기가 달라진다)
            internal readonly List<KeyValuePair<int, bool[]>> Conds = new List<KeyValuePair<int, bool[]>>();
        }
        private static LoopRecord loop;
        private static bool loopReady, loopEqual, loopOdd, passPaused, planned, recording, replayed;
        private static int findAt, logicalVersion;
        private static int addIndex; private static bool addHosted, addKept;   // 마지막 Add 가 붙인 자리
        private static List<scrFloor> passFloors; private static LevelData passLevel; private static List<LevelEvent> passEvents;
        private static HashSet<LevelEvent> loopChanged;   // 자리는 그대로이고 값이 바뀐 이벤트
        private static Stamp[] others; private static int otherCount;   // 장식 이동·타일 색·타일 이동이 아닌 이벤트
        private static readonly List<LevelEvent> noEvents = new List<LevelEvent>(0);
        private static readonly ffxPlusBase[] noEffects = new ffxPlusBase[0];
        private static readonly HashSet<GameObject> clean = new HashSet<GameObject>(RefEq<GameObject>.I);   // 붙어 있는 효과가 모두 이미 남겨 둔 것인 타일

        private static void ForgetLoop()
        {
            loop = null; loopChanged = null; others = null; otherCount = 0; loopEqual = false; clean.Clear(); lists.Clear(); passFloors = null; passLevel = null; passEvents = null; planned = recording = replayed = passPaused = false;
        }

        // ── 끼워 넣기 ──
        // 편집 화면이면 돌아가는 곳 뒤의 네 자리: events.FindAll(되풀이), events.FindAll(조건), foreach (events), ApplyEvent + 첫 카메라 효과
        // 타일마다 이벤트를 훑는 반복은 이벤트 하나하나에서 "justThisTile" 을 사전에서 찾지만(DD 78,000개, 20ms), 그 값을 읽는 것은 두 종류뿐이다.
        internal static bool JustOn = true;
        private static IEnumerable<CodeInstruction> JustIl(IEnumerable<CodeInstruction> source)
        {
            var code = new List<CodeInstruction>(source); if (!GameShape.Split) return code;
            int at = -1, n = 0;
            for (int i = 2; i < code.Count; i++)
                if (code[i].operand is MethodInfo m && m.Name == "TryGet" && m.DeclaringType == typeof(LevelEvent) && m.IsGenericMethod && m.GetGenericArguments()[0] == typeof(bool)
                    && code[i - 2].opcode == OpCodes.Ldstr && (string)code[i - 2].operand == "justThisTile") { at = i; n++; }
            if (n == 1) Put(code[at], nameof(JustThisTile)); else Lg.I("[이벤트 값] 자리 " + n + "개 - 원래대로");
            return code;
        }
        public static bool JustThisTile(LevelEvent e, string key, out bool value)
        {
            var t = e.eventType;
            if (JustOn && t != LevelEventType.ColorTrack && t != LevelEventType.PositionTrack) { value = false; return false; }
            return e.TryGet<bool>(key, out value);
        }
        private static IEnumerable<CodeInstruction> LoopIl(IEnumerable<CodeInstruction> source)
        {
            var code = new List<CodeInstruction>(source); loopReady = false;
            var list = typeof(List<LevelEvent>); MethodInfo find = AccessTools.Method(list, "FindAll"), each = AccessTools.Method(list, "GetEnumerator");
            var apply = AccessTools.Method(typeof(scnGame), "ApplyEvent", new[] { typeof(LevelEvent), typeof(float), typeof(float), typeof(List<scrFloor>), typeof(float), typeof(int?) });
            var camera = goAdd.MakeGenericMethod(typeof(ffxCameraPlus));
            var f = new List<int>(); int a = -1, c = -1, e = -1, an = 0, cn = 0;
            for (int i = 0; i < code.Count; i++)
            {
                if (!(code[i].operand is MethodInfo m)) continue;
                if (m == find) f.Add(i); else if (m == apply) { a = i; an++; } else if (m == camera) { c = i; cn++; }
            }
            if (a >= 0) for (int i = a; i >= 0; i--) if (code[i].operand is MethodInfo m && m == each) { e = i; break; }
            if (f.Count != 2 || an != 1 || cn != 1 || e <= f[1] + 1 || c < a) { Lg.I("[효과 되살리기] 게임 코드 모양이 달라 쓰지 않음"); return code; }
            Put(code[f[0]], nameof(LoopFind)); Put(code[f[1]], nameof(LoopFind)); Put(code[e], nameof(LoopEach)); Put(code[a], nameof(ApplyOne)); Put(code[c], nameof(LoopCamera));
            loopReady = true;
            return code;
        }
        private static void Put(CodeInstruction at, string method) { at.opcode = OpCodes.Call; at.operand = AccessTools.Method(typeof(FfxReuse), method); }

        // ── 어떤 종류를 어떻게 되살리나 ──
        private static byte[] loopKinds; private static readonly Dictionary<Type, bool> loopTypes = new Dictionary<Type, bool>(); private static Type lastLoopType; private static bool lastLoopYes;
        private static byte KindFor(LevelEventType t)
        {
            if (loopKinds == null)
            {
                int most = 0; foreach (int v in Enum.GetValues(typeof(LevelEventType))) if (v > most) most = v;
                var k = new byte[most + 1]; for (int i = 0; i < k.Length; i++) k[i] = Fresh_;
                foreach (var kv in PrepMap())
                    if (GetInfo(kv.Value).ok) { k[(int)kv.Key] = kv.Value == typeof(ffxMoveDecorationsPlus) || kv.Value == typeof(ffxRecolorFloorPlus) || kv.Value == typeof(ffxMoveFloorPlus) ? AsIs : Again; loopTypes[kv.Value] = true; }
                loopKinds = k;
            }
            return (uint)(int)t < (uint)loopKinds.Length ? loopKinds[(int)t] : Fresh_;
        }
        private static bool LoopType(Type t)
        {
            if (ReferenceEquals(t, lastLoopType)) return lastLoopYes;
            if (loopKinds == null) KindFor(LevelEventType.MoveDecorations);
            lastLoopType = t; return lastLoopYes = loopTypes.ContainsKey(t);
        }

        private static bool LoopForeign()
        {
            var m = AccessTools.Method(typeof(scnGame), "ApplyEvent", new[] { typeof(LevelEvent), typeof(float), typeof(float), typeof(List<scrFloor>), typeof(float), typeof(int?) });
            var p = Harmony.GetPatchInfo(m);
            if (p != null) foreach (var o in p.Owners) if (!Foreign.Ours(o) && Foreign.Yield("효과 되살리기", m, o)) return true;
            return false;
        }

        // PassPrefix 에서: 이번 붙이기를 어떻게 할지. BeginKeep 이 이벤트를 비교한 뒤에 부른다
        private static void LoopPlan(List<scrFloor> floors)
        {
            planned = recording = replayed = false; findAt = 0;
            if (passPaused) return;
            if (!LoopKeep || !loopReady || !inPass || stamps == null || floors == null || scnGame.instance == null) { loop = null; LoopWhy = "끔"; return; }
            LoopWhy = loopOdd ? "임의 코드를 부르는 이벤트" : LoopForeign() ? "다른 모드" : "";
            if (LoopWhy.Length > 0) { loop = null; return; }
            var l = loop;
            LoopWhy = l == null ? "처음" : !l.Valid ? "기록이 끝나지 않음" : !loopEqual ? "이벤트나 장면이 바뀜" : !ReferenceEquals(l.Floors, floors) || l.Tiles != floors.Count ? "타일 목록이 바뀜" : l.Split != splitPass ? "나눠 붙이기 설정" : "";
            LoopEdited = loopChanged == null ? 0 : loopChanged.Count;
            if (LoopWhy.Length == 0 && loopChanged != null && l.CondFloors.Count + l.RepeatFloors.Count > 0)
                foreach (var e in loopChanged) if ((l.CondFloors.Contains(e.floor) || l.RepeatFloors.Contains(e.floor)) && (!l.Tags.TryGetValue(e, out var was) || was != TagOf(e))) { LoopWhy = "되풀이·조건이 있는 타일의 태그가 바뀜"; break; }
            planned = LoopWhy.Length == 0; recording = !planned;
        }

        // ── 게임이 부르는 자리 ──
        public static List<LevelEvent> LoopFind(List<LevelEvent> events, Predicate<LevelEvent> match)
        {
            if (verifying || !inPass) return events.FindAll(match);
            int at = findAt++;
            if (at == 0)
            {
                if (passPaused) { passPaused = false; FillQueues(); }
                if (planned)
                {
                    LoopWhy = LoopTiles();
                    if (LoopWhy.Length == 0) { LoopReplay(); replayed = true; }
                    else { planned = false; recording = true; FillQueues(); }
                }
                if (recording) LoopBegin();
            }
            if (replayed) return noEvents;
            var r = events.FindAll(match);
            if (recording) foreach (var e in r) if (e.active) (at == 0 ? loop.RepeatFloors : loop.CondFloors).Add(e.floor);
            return r;
        }
        public static List<LevelEvent>.Enumerator LoopEach(List<LevelEvent> events) { return (replayed && !verifying ? noEvents : events).GetEnumerator(); }
        public static ffxPlusBase ApplyOne(LevelEvent e, float bpm, float pitch, List<scrFloor> floors, float offset, int? id)
        {
            if (!recording || verifying) return scnGame.ApplyEvent(e, bpm, pitch, floors, offset, id);
            addIndex = -1;
            var r = scnGame.ApplyEvent(e, bpm, pitch, floors, offset, id);
            if (ReferenceEquals(r, null)) return r;
            var l = loop;
            if (l.Count == 0) { l.Bpm = bpm; l.Pitch = pitch; }
            if (l.Count == l.Calls.Length) Array.Resize(ref l.Calls, l.Count * 2);
            ref var c = ref l.Calls[l.Count++];
            c.Event = e; c.Offset = offset; c.Id = id ?? -1;
            Note(ref c, r);
            return r;
        }
        private static void Note(ref Call c, ffxPlusBase r)
        {
            c.Fx = r; c.Start = r.startTime; c.Degree = r.degreeOffset; c.Crotchet = r.crotchet; c.Floor = r.floorID; c.Index = addIndex; c.Hosted = addHosted;
            byte k = addIndex < 0 || !addKept ? Fresh_ : KindFor(c.Event.eventType);
            if (k == AsIs && swapped.Count != 0 && swapped.Contains(r)) k = Again;   // 재생이 시작·끝 타일을 맞바꾼 것
            c.Kind = k;
        }
        public static ffxCameraPlus LoopCamera(GameObject go)
        {
            if (verifying || !(recording || replayed)) return Add<ffxCameraPlus>(go);
            var l = loop; ffxCameraPlus r = null;
            if (replayed && l.Camera.Kind == Again)
            {
                var s = SlotOf(go);
                if (s.active && Take(ref l.Camera, s, go))
                {
                    Touch(go, s); var e = l.Camera.Fx; GetInfo(typeof(ffxCameraPlus)).reset(e); if (!e.enabled) e.enabled = true; e.Awake(); Line(ref l.Camera, s); Reused++;
                    r = (ffxCameraPlus)e;
                }
            }
            if (ReferenceEquals(r, null))
            {
                addIndex = -1; r = Add<ffxCameraPlus>(go);
                l.Camera = new Call { Fx = r, Index = addIndex, Hosted = addHosted, Kind = addIndex >= 0 && addKept && GetInfo(typeof(ffxCameraPlus)).ok ? Again : Fresh_ };
            }
            if (recording) LoopEnd();
            recording = false; l.LogicalVersion = logicalVersion; l.Valid = true;
            return r;
        }

        // ── 적어 두기 ──
        private static void LoopBegin()
        {
            var l = loop ?? (loop = new LoopRecord());
            l.Valid = false; Array.Clear(l.Calls, 0, l.Count); l.Count = 0; l.CondFloors.Clear(); l.RepeatFloors.Clear(); l.Tags.Clear(); l.Conds.Clear(); l.Split = splitPass; l.Floors = passFloors; l.Camera = default(Call);
            int n = passFloors.Count; l.Tiles = n;
            if (l.Tile.Length < n) { l.Tile = new scrFloor[n]; l.Entry = new double[n]; l.Beat = new double[n]; l.Speed = new float[n]; }
            for (int i = 0; i < n; i++) { var f = passFloors[i]; l.Tile[i] = f; l.Entry[i] = f.entryTime; l.Beat[i] = f.entryBeat; l.Speed[i] = f.speed; }
            for (int i = n; i < l.Tile.Length; i++) l.Tile[i] = null;
        }
        private static void LoopEnd()
        {
            var l = loop; if (l.CondFloors.Count + l.RepeatFloors.Count == 0) return;
            var on = new HashSet<int>(l.CondFloors); on.UnionWith(l.RepeatFloors);
            foreach (var e in passEvents) if (e != null && on.Contains(e.floor)) l.Tags[e] = TagOf(e);
            if (l.CondFloors.Count == 0) return;
            on = new HashSet<int>(l.CondFloors);
            for (int i = 0; i < l.Count; i++) { ref var c = ref l.Calls[i]; if (on.Contains(c.Event.floor) && c.Fx.conditionalInfo != null && c.Fx.conditionalInfo.Length == 9) l.Conds.Add(new KeyValuePair<int, bool[]>(i, c.Fx.conditionalInfo)); }
        }
        private static string TagOf(LevelEvent e) { return e.TryGet<string>("eventTag", out var t) ? t ?? "" : ""; }
        private static string LoopTiles()
        {
            var l = loop; var floors = passFloors;
            float bpm = passLevel.bpm, pitch = scrConductor.instance.song.pitch;
            if (GCS.speedTrialMode && GCS.editorQuickPitchedPlaying) pitch *= GCS.currentSpeedTrial;
            if (l.Count > 0 && (bpm != l.Bpm || pitch != l.Pitch)) return "빠르기가 바뀜";
            for (int i = 0; i < l.Tiles; i++)
            {
                var f = floors[i];
                if (!ReferenceEquals(f, l.Tile[i])) return "타일이 바뀜";
                if (BitConverter.DoubleToInt64Bits(f.entryTime) != BitConverter.DoubleToInt64Bits(l.Entry[i]) || BitConverter.DoubleToInt64Bits(f.entryBeat) != BitConverter.DoubleToInt64Bits(l.Beat[i]) || f.speed != l.Speed[i]) return "타일 시각이 바뀜";
            }
            return "";
        }

        // ── 되살리기 ──
#if AUTOTEST
        internal static bool LoopBend;   // (시험) 일부러 틀리게: 200개에 하나의 시작 시각을 민다
#endif
        private static unsafe void LoopReplay()
        {
            AdvBegin(); var l = loop; l.Valid = false; LoopRuns++; int same = 0, again = 0, fresh = 0;
            var floors = passFloors; float bpm = l.Bpm, pitch = l.Pitch;
            for (int i = 0; i < l.CondFloors.Count; i++) floors[l.CondFloors[i]].hasConditionalChange = true;
            var manager = scrDecorationManager.instance; bool none = manager == null, tags = none || manager.hitboxEventTagDecorations.Count > 0;
            var calls = l.Calls; var changed = loopChanged; int n = l.Count, cond = 0, conds = l.Conds.Count, at = -1;
            Slot s = null; GameObject go = null; List<ffxPlusBase> plus = null;
            bool ahead = PrepLean.Ready(); long* near = stackalloc long[32];
            for (int i = 0; i < n; i++)
            {
                if ((i & 31) == 0 && ahead) { int m = 0; for (int k = i + 48; k < i + 80 && k < n; k++) { var x = calls[k].Fx; near[m++] = ReferenceEquals(x, null) ? 0 : TileRest.Address(x); } PrepLean.Some(near, m); }
                ref var c = ref calls[i]; bool[] info = null;
                if (cond < conds && l.Conds[cond].Key == i) info = l.Conds[cond++].Value;
                if (c.Kind != Fresh_)
                {
                    if (c.Floor != at) { at = c.Floor; var f = floors[at]; go = f.gameObject; s = SlotOf(go); plus = f.plusEffects; }
                    if (s.active && Take(ref c, s, go))
                    {
                        var e = c.Fx; Touch(go, s); bool edited = changed != null && changed.Contains(c.Event);
                        if (c.Kind == AsIs && !edited && ReferenceEquals(e.sourceLevelEvent, c.Event) && e.floorID == c.Floor && e.crotchet == c.Crotchet)
                        {
                            e.triggered = false; e.runManually = false; e.startEffectOffset = 0.0;
                            if (e.conditionalInfo == null || e.conditionalInfo.Length != 8) e.conditionalInfo = new bool[8];
                            if (c.Event.eventType == LevelEventType.RecolorTrack && !e.enabled) e.enabled = true;   // 타일 색은 쓰이면 스스로 꺼진다
                            same++; KeptDecode++;
                        }
                        else if (advQuick && !edited && e is ffxSetFilterAdvancedPlus adv && ReferenceEquals(e.sourceLevelEvent, c.Event) && e.floorID == c.Floor && e.crotchet == c.Crotchet) { AdvAgain(adv); same++; }
                        else
                        {
                            GetInfo(e.GetType()).reset(e); if (!e.enabled) e.enabled = true; e.Awake();
                            e.floorID = c.Floor; e.floors = floors; e.crotchet = c.Crotchet;
                            DecodeMeasured(e, c.Event); e.sourceLevelEvent = c.Event;
                            again++;
                        }
                        Line(ref c, s); plus.Add(e);
                        if (edited)
                        {
                            c.Event.TryGet<float>("angleOffset", out var angle); e.SetStartTime(bpm, angle + c.Offset);
                            c.Start = e.startTime; c.Degree = e.degreeOffset; c.Kind = KindFor(c.Event.eventType) == AsIs && !swapped.Contains(e) ? AsIs : Again;
                        }
                        else { e.startTime = c.Start; e.degreeOffset = c.Degree; }
#if AUTOTEST
                        if (LoopBend && i % 200 == 7) e.startTime += 0.001;
#endif
                        if (tags) Tags(e, c.Event, manager, none);
                        if (info != null) e.conditionalInfo = info;
                        Reused++;
                        continue;
                    }
                }
                addIndex = -1; fresh++;
                var r = scnGame.ApplyEvent(c.Event, bpm, pitch, floors, c.Offset, c.Id < 0 ? null : (int?)c.Id);
                if (ReferenceEquals(r, null)) { c.Fx = null; c.Kind = Fresh_; continue; }
                Note(ref c, r);
                if (info != null) r.conditionalInfo = info;
            }
            LoopSame = same; LoopAgain = again; LoopFresh = fresh;
        }

        // 남겨 둔 것에서 꺼낸다. false 면 없어진 것이라 게임의 ApplyEvent 로 새로 붙인다
        private static EffectQueue takeQueue; private static SplitFloor takeFloor; private static LevelEventType takeType;
        private static bool Take(ref Call c, Slot s, GameObject go)
        {
            var e = c.Fx; if (EngineRead.Ptr(e) == 0) return false;
            if (!c.Hosted) { if (!pending.Remove(e)) return false; if (age.Count != 0) age.Remove(e); return true; }
            var f = s.split ?? OpenSplit(go, s); if (f == null || f.Queue == null) return false;
            var type = c.Event != null ? c.Event.eventType : LevelEventType.MoveCamera;
            if (!ReferenceEquals(f, takeFloor) || type != takeType || takeQueue == null) { if (!f.Queue.ByType.TryGetValue(e.GetType(), out takeQueue)) { takeQueue = null; return false; } takeFloor = f; takeType = type; }
            var q = takeQueue; int k = q.Used;
            if (k >= q.Effects.Count) return false;
            if (!ReferenceEquals(q.Effects[k], e))
            {
                int j = q.Effects.IndexOf(e, k); if (j < 0) return false;
                q.Effects[j] = q.Effects[k]; q.Effects[k] = e;
            }
            q.Used = k + 1; f.Kept.Add(e); splitAdded++; SplitRevived++;
            return true;
        }
        private static void Line(ref Call c, Slot s)
        {
            int i = s.logical.Count;
            if (i != c.Index || loop.LogicalVersion != logicalVersion) { logicalIndex[c.Fx] = i; c.Index = i; }
            s.logical.Add(c.Fx);
        }
        // scnGame.ApplyEvent 의 끝부분과 같다
        private static void Tags(ffxPlusBase e, LevelEvent evnt, scrDecorationManager manager, bool none)
        {
            evnt.TryGet<string>("eventTag", out var tag); if (string.IsNullOrEmpty(tag)) return;
            foreach (var key in tag.Split(" "))
            {
                if (!none)
                {
                    if (!manager.hitboxEventTagDecorations.TryGetValue(key, out var list)) continue;
                    foreach (var d in list) d.hitboxEvents.Add(e);
                }
                e.runManually = true;
            }
        }

        // 건너뛴 타일의 남겨 둔 효과를 종류별 줄에 넣는다(원래 반복으로 돌아갈 때)
        private static void FillQueues()
        {
            foreach (var fl in passFloors)
            {
                if (fl == null) continue;
                var go = fl.gameObject;
                foreach (var f in go.GetComponents<ffxPlusBase>())
                {
                    var t = f.GetType(); if (!LoopType(t) || !pending.Contains(f) || !ours.Contains(f)) continue;
                    var s = SlotOf(go); Touch(go, s);
                    if (!s.byType.TryGetValue(t, out var q)) s.byType[t] = q = new EffectQueue();
                    q.Effects.Add(f);
                }
            }
        }

        // ── 치우기 줄이기 ──
        private static bool Skimming => LoopKeep && loopReady && Enabled && !ForceOff && !verifying && (!inPass || passPaused || planned);
        private static ffxPlusBase[] CleanupList(GameObject go)
        {
            if (!Skimming) { if (clean.Count != 0) clean.Remove(go); return go.GetComponents<ffxPlusBase>(); }
            if (clean.Contains(go)) return noEffects;
            long at = ListsOn && EngineRead.ListOk ? EngineRead.Ptr(go) : 0; if (at != 0 && lists.TryGetValue(go, out var was) && SameList(at, was)) { if (was.All) clean.Add(go); else clean.Remove(go); ListHits++;
#if AUTOTEST
                if (ListVerify) { var now = go.GetComponents<ffxPlusBase>(); bool eq = now.Length == was.Effects.Length; for (int i = 0; eq && i < now.Length; i++) eq = ReferenceEquals(now[i], was.Effects[i]); if (!eq) ListOdd++; }
#endif
                return was.Effects; }
            var a = go.GetComponents<ffxPlusBase>(); bool all = true;
            for (int i = 0; i < a.Length; i++) { var t = a[i].GetType(); if (!LoopType(t) && t != typeof(ffxFloorAppearPlus) && t != typeof(ffxFloorDisappearPlus)) { all = false; break; } }
            if (all) clean.Add(go); else clean.Remove(go);
            // 맨 뒤 컴포넌트가 이 목록의 마지막 효과일 때만 기억한다: 새로 붙는 것은 늘 맨 뒤에 오므로, 개수와 맨 뒤가 그대로이고 효과가 모두 살아 있으면 목록도 그대로다
            if (at != 0 && a.Length != 0) { int n = EngineRead.ComponentCountOf(at); long last = EngineRead.Component(at, n - 1); if (last == EngineRead.Ptr(a[a.Length - 1])) lists[go] = new Listed { Effects = a, Count = n, Last = last, All = all }; else lists.Remove(go); }
            return a;
        }
        private struct Listed { internal ffxPlusBase[] Effects; internal int Count; internal long Last; internal bool All; }
        private static readonly Dictionary<GameObject, Listed> lists = new Dictionary<GameObject, Listed>(RefEq<GameObject>.I); internal static bool ListsOn = true; internal static long ListHits;
#if AUTOTEST
        internal static bool ListVerify; internal static long ListOdd;
#endif
        private static bool SameList(long go, Listed l)
        {
            if (EngineRead.ComponentCountOf(go) != l.Count || EngineRead.Component(go, l.Count - 1) != l.Last) return false;
            for (int i = 0; i < l.Effects.Length; i++) if (EngineRead.Ptr(l.Effects[i]) == 0) return false; return true;
        }
#if AUTOTEST
        internal static string LoopState()
        {
            var l = loop; int a = 0, b = 0, c = 0, h = 0; if (l != null) for (int i = 0; i < l.Count; i++) { if (l.Calls[i].Kind == AsIs) a++; else if (l.Calls[i].Kind == Again) b++; else c++; if (l.Calls[i].Hosted) h++; }
            return "켬 " + LoopKeep + ", 끼움 " + loopReady + ", 되살린 재생 " + LoopRuns + "번, 지난번: 값 바뀐 이벤트 " + LoopEdited + " 그대로 " + LoopSame + " 다시 풂 " + LoopAgain + " 새로 " + LoopFresh + " | 기록 " + (l == null ? "없음" : (l.Valid ? "됨 " : "안 됨 ") + l.Count + "개(그대로 " + a + ", 다시 " + b + ", 새로 " + c + ", 나눔 " + h + "), 조건 " + l.Conds.Count) + " | 이유: " + LoopWhy + " | 다 치운 타일 " + clean.Count + ", 남겨 둔 것 " + pending.Count + "+" + parked.Count + "타일";
        }
#endif
    }
}
