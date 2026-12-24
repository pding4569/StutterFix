using System;
using System.Collections.Generic;
using System.Diagnostics;
using ADOFAI;
using UnityEngine;

namespace StutterFix
{
    // 편집기 첫 재생의 효과 붙이기를 편집 화면의 쉬는 프레임에 미리 (2026-12-21).
    // 첫 재생은 효과 컴포넌트를 전부 새로 붙인다(Arche 11만 개·DD 20만 8천 개, AddComponent 하나 약 4us -> 재생 준비 0.5~0.9초).
    // 두 번째 재생부터는 FfxReuse 가 남겨 둔 것을 되돌려 쓴다. ApplyEvent 는 이벤트 종류마다 정해진 효과 하나를 그 이벤트의 타일에 붙이므로,
    // 맵을 연 뒤 편집 화면에서 프레임마다 조금씩(기본 3ms) 같은 종류를 붙여 "지난 재생에서 남겨 둔 것"으로 넣어 둔다.
    // 첫 재생은 그것을 두 번째 재생과 같은 길(Revive: 처음 상태로 되돌리기 + Awake)로 쓴다. 예측이 틀리면 모자란 것은 새로 붙이고
    // 남는 것은 FfxReuse 가 정해진 횟수 뒤 지운다(결과는 같고 시간만 다르다). 나눠 붙이는 타일(FfxSplit)은 같은 모양의 꺼진 자식 물체에 넣는다.
    internal static partial class FfxReuse
    {
        internal static bool Prepark = true;
        internal static float PreparkBudgetMs = 3f;
        internal static long PreparkDirect, PreparkHosted;
        private static int passCount;

        private sealed class PrepState
        {
            public List<scrFloor> Floors; public int FloorCount; public string Path; public int Pass;
            public Type[][] Plan; public LevelEvent[][] Ev; public bool Split; public float Bpm, Pitch; public int Decoded, Track, Planned, SkipInactive, SkipNull;
            public int Floor, Pos; public GameObject Host; public int HostUsed; public Parked P;
            public float Since; public int Frames; public double Ms; public bool Done, Logged;
            public readonly List<ffxRecolorFloorPlus> Recolors = new List<ffxRecolorFloorPlus>();
        }
        private static PrepState prep;
        private static Dictionary<LevelEventType, Type> prepMap;

        private static Dictionary<LevelEventType, Type> PrepMap()
        {
            if (prepMap != null) return prepMap;
            // scnGame.ApplyEvent 의 switch 와 같음 (Checkpoint 는 붙이지 않고 찾기만 한다)
            prepMap = new Dictionary<LevelEventType, Type>
            {
                { LevelEventType.SetHitsound, typeof(ffxSetHitsound) }, { LevelEventType.SetHoldSound, typeof(ffxSetHoldsound) },
                { LevelEventType.CustomBackground, typeof(ffxCustomBackgroundPlus) }, { LevelEventType.MoveCamera, typeof(ffxCameraPlus) },
                { LevelEventType.Flash, typeof(ffxFlashPlus) }, { LevelEventType.RecolorTrack, typeof(ffxRecolorFloorPlus) },
                { LevelEventType.MoveTrack, typeof(ffxMoveFloorPlus) }, { LevelEventType.MoveDecorations, typeof(ffxMoveDecorationsPlus) },
                { LevelEventType.SetParticle, typeof(ADOFAI.FloorFX.ffxSetParticlePlus) }, { LevelEventType.EmitParticle, typeof(ADOFAI.FloorFX.ffxEmitParticlePlus) },
                { LevelEventType.SetText, typeof(ffxSetTextPlus) }, { LevelEventType.SetObject, typeof(ffxSetObjectPlus) },
                { LevelEventType.SetDefaultText, typeof(ffxSetDefaultText) }, { LevelEventType.SetFilter, typeof(ffxSetFilterPlus) },
                { LevelEventType.SetFilterAdvanced, typeof(ffxSetFilterAdvancedPlus) }, { LevelEventType.HallOfMirrors, typeof(ffxHallOfMirrorsPlus) },
                { LevelEventType.ShakeScreen, typeof(ffxShakeScreenPlus) }, { LevelEventType.Bloom, typeof(ffxBloomPlus) },
                { LevelEventType.ScreenTile, typeof(ffxScreenTilePlus) }, { LevelEventType.ScreenScroll, typeof(ffxScreenScrollPlus) },
                { LevelEventType.ScalePlanets, typeof(ffxScalePlanetsPlus) }, { LevelEventType.SetFrameRate, typeof(ffxSetFrameRatePlus) },
                { LevelEventType.SetInputEvent, typeof(ffxSetInputEventPlus) },
                // CallMethod·AddComponent·KillPlayer·PlaySound 는 넣지 않는다(맵마다 드물고, 앞의 둘은 임의 코드를 부른다)
            };
            return prepMap;
        }

        private static bool PrepEditing()
        {
            if (!ADOBase.isLevelEditor) return false;
            var editor = scnEditor.instance;
            return editor != null && ADOBase.controller != null && !editor.playMode;
        }

        // StutterFix.OnUpdateBody 에서 매 프레임
        internal static void PreparkTick()
        {
            if (!Prepark || !installed || !Enabled || ForceOff || verifying || inPass) return;
            var p = prep;
            bool editing = PrepEditing();
            if (p != null && editing)
            {
                // 다른 맵을 열었으면(타일 목록이 바뀜) 처음부터
                var lf = ADOBase.lm != null ? ADOBase.lm.listFloors : null;
                if (lf != null && (!ReferenceEquals(p.Floors, lf) || p.FloorCount != lf.Count || p.Path != (ADOBase.levelPath ?? ""))) { if (!p.Logged) PrepLog(p); prep = p = null; }
            }
            if (p != null && p.Done)
            {
                if (!p.Logged) PrepLog(p);
                if (editing) MeshWarm.IdleStep(2.0); else if (!MeshWarm.GamePending) MeshWarm.IdleCancel();   // 재생이 시작되면 재생의 미리 만들기가 한다(게임 화면의 열린 뒤 미리 만들기는 그대로)
                return;
            }
            if (p != null && p.Pass != passCount)
            {
                // 편집 화면의 붙이기(맵을 연 뒤·편집할 때)는 남겨 둔 것을 그대로 두므로 이어서 한다. 재생의 붙이기가 지나갔으면 끝.
                if (!editing) { p.Done = true; PrepLog(p); return; }
                p.Pass = passCount; p.Host = null; p.HostUsed = 0; p.P = null;
                if (p.Plan == null) p.Since = Time.unscaledTime;
            }
            if (!editing) return;
            var lm = ADOBase.lm; var game = scnGame.instance;
            var floors = lm != null ? lm.listFloors : null;
            if (floors == null || floors.Count == 0 || game == null || game.levelData == null) return;
            string path = ADOBase.levelPath ?? "";
            if (p == null || !ReferenceEquals(p.Floors, floors) || p.FloorCount != floors.Count || p.Path != path)
            {
                // 새로 연 맵: 이미 남겨 둔 것이 있으면(재생을 한 번 했다) 할 일이 없다
                if (p != null && !p.Logged && p.Plan != null) PrepLog(p);
                prep = p = new PrepState { Floors = floors, FloorCount = floors.Count, Path = path, Pass = passCount, Since = Time.unscaledTime };
                Prune();   // 지난 맵의 것(지워진 물체)은 빼고 본다
                if (pending.Count > 0 || parked.Count > 0) { p.Done = p.Logged = true; return; }
            }
            if (Time.unscaledTime - p.Since < 1f || Time.unscaledDeltaTime > 0.1f) return;   // 맵 열기 바로 뒤·무거운 프레임은 건너뜀
            if (p.Plan == null && !PrepPlan(p, game)) { p.Done = p.Logged = true; return; }
            PrepRun(p);
        }

        private static bool PrepPlan(PrepState p, scnGame game)
        {
            var events = game.levelData.levelEvents;
            if (events == null) return false;
            var map = PrepMap();
            var lists = new List<Type>[p.FloorCount];
            var evs = new List<LevelEvent>[p.FloorCount];
            bool split = splitReady && Main.Config.SplitFloorEffects && KeepSplit && StayOff;
            int n = 0;
            // 되풀이(RepeatEvents): ApplyEventsToFloors 와 같이 타일마다 태그 -> (횟수, 간격, 지금 타일에서, 건너뜀)
            Dictionary<int, Dictionary<string, (int reps, float interval, bool cur, int gap)>> rep = null;
            foreach (var e in events)
            {
                if (e == null || !e.active || e.eventType != LevelEventType.RepeatEvents) continue;
                bool beat = (RepeatType)e["repeatType"] == RepeatType.Beat;
                var v = ((int)e[beat ? "repetitions" : "floorCount"], beat ? e.GetFloat("interval") : -1f, e.GetBool("executeOnCurrentFloor"), e.GetInt("gapLength"));
                if (rep == null) rep = new Dictionary<int, Dictionary<string, (int, float, bool, int)>>();
                if (!rep.TryGetValue(e.floor, out var d)) rep[e.floor] = d = new Dictionary<string, (int, float, bool, int)>();
                foreach (var tag in (e.GetString("tag") ?? "").Split(' ')) d[tag] = v;
            }
            foreach (var e in events)
            {
                if (e == null || !e.active) continue;
                if (e.eventType == LevelEventType.CallMethod || e.eventType == LevelEventType.AddComponent) split = false;   // FfxReuse 도 이때는 나눠 붙이지 않는다
                if (!map.TryGetValue(e.eventType, out var t) || e.floor < 0 || e.floor >= p.FloorCount) continue;
                if (!GetInfo(t).ok) continue;
                int reps = 0, gap = 1; float interval = 0f; bool cur = false;
                if (rep != null && rep.TryGetValue(e.floor, out var d) && e.TryGet<string>("eventTag", out var et) && et != null)
                    foreach (var key in et.Split(' ')) if (d.TryGetValue(key, out var v)) { reps = v.reps; interval = v.interval; cur = v.cur; gap = v.gap; break; }
                bool solo = EditorConstants.soloTypes.Contains(e.eventType);
                for (int i = 0; i <= reps; i++)
                {
                    int at = e.floor + (interval > 0f ? 0 : i * gap);
                    if (at >= p.FloorCount) break;
                    int target = cur ? at : e.floor;
                    (lists[target] ?? (lists[target] = new List<Type>())).Add(t);
                    (evs[target] ?? (evs[target] = new List<LevelEvent>())).Add(e);
                    n++;
                    if (solo) break;
                }
            }
            if (n == 0) return false;
            p.Planned = n;
            p.Plan = new Type[p.FloorCount][]; p.Ev = new LevelEvent[p.FloorCount][];
            for (int i = 0; i < lists.Length; i++) if (lists[i] != null) { p.Plan[i] = lists[i].ToArray(); p.Ev[i] = evs[i].ToArray(); }
            p.Bpm = game.levelData.bpm;
            p.Pitch = scrConductor.instance != null && scrConductor.instance.song != null ? scrConductor.instance.song.pitch : 1f;
            if (GCS.speedTrialMode && GCS.editorQuickPitchedPlaying) p.Pitch *= GCS.currentSpeedTrial;
            p.Split = split;
            return true;
        }

        private static readonly Stopwatch prepSw = new Stopwatch();
        // 게임 화면(목록에서 연 맵): 맵 열기 프레임 안, 장식 복제를 기다리는 동안(DecoBatch) 미리 붙인다.
        // 타일은 RemakePath 에서 이미 만들어졌고 이벤트도 풀려 있다. 붙인 것은 ApplyEventsToFloors 가 편집기 첫 재생과 같은 길(Revive)로 쓴다.
        internal static bool GameWait = true;
        internal static int GameWaitSteps, GameWaitReady; internal static double GameWaitMs;
        internal static bool GameWaitStep(double budgetMs)
        {
            if (!GameWait || !DecoBatch.Active || !Prepark || !installed || !Enabled || ForceOff || verifying || inPass || ADOBase.isLevelEditor) return false;
            var p = prep;
            var lm = ADOBase.lm; var game = scnGame.instance;
            var floors = lm != null ? lm.listFloors : null;
            if (floors == null || floors.Count == 0 || game == null || game.levelData == null) return false;
            string path = ADOBase.levelPath ?? "";
            if (p == null || !ReferenceEquals(p.Floors, floors) || p.FloorCount != floors.Count || p.Path != path || p.Pass != passCount)
            {
                if (p != null && !p.Logged && p.Plan != null) PrepLog(p);
                prep = p = new PrepState { Floors = floors, FloorCount = floors.Count, Path = path, Pass = passCount, Since = Time.unscaledTime };
                Prune();
                if (pending.Count > 0 || parked.Count > 0) { p.Done = p.Logged = true; return false; }
                if (!PrepPlan(p, game)) { p.Done = p.Logged = true; return false; }
            }
            if (p.Done) return false;
            var sw = Stopwatch.StartNew();
            float keep = PreparkBudgetMs; PreparkBudgetMs = (float)budgetMs;
            try { PrepRun(p); } finally { PreparkBudgetMs = keep; }
            GameWaitSteps++; GameWaitMs += sw.Elapsed.TotalMilliseconds;
            return !p.Done;
        }

        private static void PrepRun(PrepState p)
        {
            prepSw.Restart();
            long budget = (long)(PreparkBudgetMs * Stopwatch.Frequency / 1000.0);
            int k = 0;
            while (p.Floor < p.FloorCount)
            {
                var plan = p.Plan[p.Floor];
                var fl = p.Floors[p.Floor];
                if (plan == null || p.Pos >= plan.Length || ReferenceEquals(fl, null) || fl == null || !fl.gameObject.activeInHierarchy)
                {
                    if (plan != null && p.Pos < plan.Length) { if (ReferenceEquals(fl, null) || fl == null) p.SkipNull += plan.Length - p.Pos; else p.SkipInactive += plan.Length - p.Pos; }
                    if (!ReferenceEquals(fl, null) && fl != null && fl.gameObject.activeInHierarchy) PrepTrack(p, fl);
                    PrepEndFloor(p);
                    if ((++k & 7) == 0 && prepSw.ElapsedTicks > budget) break;
                    continue;
                }
                var go = fl.gameObject;
                var t = plan[p.Pos];
                if (!p.Split || p.Pos < SplitThreshold || !CanSplit(t))
                {
                    var c = (ffxPlusBase)go.AddComponent(t);
                    pending.Add(c); ours.Add(c); touched.Add(go);
                    PreparkDirect++;
                    PrepDecode(p, c, fl, false);
                }
                else
                {
                    if (p.P == null)
                    {
                        if (!parked.TryGetValue(go, out p.P)) { p.P = new Parked { Hosts = new List<GameObject>() }; parked[go] = p.P; }
                    }
                    if (p.Host == null || p.HostUsed == SplitCapacity)
                    {
                        // 꺼진 채로 만든다: 꺼진 물체의 효과는 게임의 찾기(GetComponentsInChildren)에 안 보인다. Awake 는 되돌려 쓸 때 부른다(Revive)
                        p.Host = new GameObject("StutterFix effects");
                        p.Host.SetActive(false);
                        p.Host.transform.SetParent(go.transform, false);
                        p.P.Hosts.Add(p.Host); p.HostUsed = 0;
                    }
                    var c = (ffxPlusBase)p.Host.AddComponent(t);
                    p.HostUsed++;
                    if (!p.P.ByType.TryGetValue(t, out var q)) p.P.ByType[t] = q = new EffectQueue();
                    q.Effects.Add(c);
                    PreparkHosted++;
                    PrepDecode(p, c, fl, true);
                }
                p.Pos++;
                if (p.Pos >= plan.Length) PrepTrack(p, fl);   // 이 타일의 효과 다음(원래도 맨 뒤)
                if ((++k & 7) == 0 && prepSw.ElapsedTicks > budget) break;
            }
            p.Frames++; p.Ms += prepSw.Elapsed.TotalMilliseconds;
            if (p.Floor >= p.FloorCount) { p.Done = true; PrepLog(p); MeshWarm.IdleStart(p.Floors, p.Recolors); }
        }

        // 값 풀기도 미리 (FfxKeep 이 남겨 두는 세 종류만): 재생의 ApplyEvent 와 같은 순서(Awake -> floorID·floors·crotchet -> Decode).
        // 재생 때 TryKeep 이 같은 이벤트·타일·박자 길이이고 그 뒤 이벤트가 바뀌지 않았으면 다시 풀지 않는다. 아니면 처음 상태로 되돌려 다시 푼다.
        internal static bool PreparkDecode = true;
        private static void PrepDecode(PrepState p, ffxPlusBase c, scrFloor fl, bool inactive)
        {
            if (!PreparkDecode || !KeepDecode || !(c is ffxMoveDecorationsPlus || c is ffxRecolorFloorPlus || c is ffxMoveFloorPlus)) return;
            var e = p.Ev[p.Floor][p.Pos];
            float speed = fl.speed;
            if (!(speed > 0f) || !(p.Bpm > 0f) || !(p.Pitch > 0f)) return;
            // 나눠 붙인 물체의 효과는 Awake·Decode 의 타일 찾기가 splitHosts 로 주인 타일을 찾는다(재생 때는 SplitHost 가 넣어 둔다). 그동안만 넣는다.
            var host = inactive ? c.gameObject : null;
            bool reg = host != null && !splitHosts.ContainsKey(host);
            if (reg) splitHosts.Add(host, fl);
            try
            {
                if (inactive) c.Awake();   // 꺼진 물체에 붙인 것은 유니티가 Awake 를 부르지 않았다
                c.floorID = p.Floor; c.floors = p.Floors; c.crotchet = 60f / (p.Bpm * p.Pitch * speed);
                c.Decode(e);
            }
            finally { if (reg) splitHosts.Remove(host); }
            NoteDecoded(c);
            c.sourceLevelEvent = e;
            p.Decoded++;
            if (c is ffxRecolorFloorPlus rc) p.Recolors.Add(rc);
        }

        // 타일 등장·사라짐 효과(ffxChangeTrack.PrepFloor 가 재생 준비 때 타일마다 붙임, FfxTrack 이 남겨 두는 것)도 같은 순서(등장, 사라짐)로.
        // 어느 것을 붙일지는 편집 화면의 붙이기가 타일에 넣어 둔 changeTrack 의 종류로 본다(재생 때 같은 계산).
        internal static bool PreparkTrack = true;
        private static void PrepTrack(PrepState p, scrFloor fl)
        {
            if (!PreparkTrack || !KeepTrack) return;
            var ct = fl.changeTrack; if (ct == null) return;
            var go = fl.gameObject;
            if (trackParked.ContainsKey(go)) return;
            TrackPair pair = default(TrackPair);
            if (ct.animationType != TrackAnimationType.None) { var a = go.AddComponent<ffxFloorAppearPlus>(); trackOurs.Add(a); pending.Add(a); pair.Appear = a; p.Track++; }
            if (ct.animationType2 != TrackAnimationType2.None) { var d = go.AddComponent<ffxFloorDisappearPlus>(); trackOurs.Add(d); pending.Add(d); pair.Disappear = d; p.Track++; }
            if (!(pair.Appear is null) || !(pair.Disappear is null)) { trackParked[go] = pair; touched.Add(go); }
        }

        private static void PrepEndFloor(PrepState p)
        {
            p.Floor++; p.Pos = 0; p.Host = null; p.HostUsed = 0; p.P = null;
        }

        private static void PrepLog(PrepState p)
        {
            p.Logged = true;
            if (p.Plan == null) return;
            if (GameWaitSteps > 0) { Lg.I(string.Format("[효과 미리 붙이기] 게임 화면 장식 복제 기다리는 동안 {0}번 {1:F0}ms, 기다릴 것 없이 복제 끝남 {2}번, 그중 이미지 기다림 {6}번 (계획 {3}개, 꺼진 타일이라 건너뜀 {4}개, 없는 타일 {5}개)", GameWaitSteps, GameWaitMs, GameWaitReady, p.Planned, p.SkipInactive, p.SkipNull, ImagePrefetch.WaitWorkSteps)); ImagePrefetch.WaitWorkSteps = 0; GameWaitSteps = GameWaitReady = 0; GameWaitMs = 0; }
            Lg.I("[효과 미리 붙이기] " + (p.Done ? "끝" : "재생이 먼저 시작됨") + ": 타일에 " + PreparkDirect + "개, 나눠 " + PreparkHosted + "개,  값 풀기 " + p.Decoded + "개, 등장·사라짐 " + p.Track + "개, " + p.Frames + "프레임 " + p.Ms.ToString("F0") + "ms");
            PreparkDirect = PreparkHosted = 0;
        }

        // 맵의 장면이 지워진 뒤: 지난 맵 효과의 준비 상태(풀어 둔 값 포함)와 순서 기록을 놓는다
        internal static void LeaveLevel() { PreparkStop(); Prune(); CleanLogical(); if (logicalIndex.Count == 0) logicalIndex.TrimExcess(); }
        private static void PreparkStop() { prep = null; PreparkDirect = PreparkHosted = 0; MeshWarm.IdleCancel(); }
    }
}
