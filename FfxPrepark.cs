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
        // 맵이 열린 뒤 기다리는 시간. 예전 1초는 그대로 버려졌다(DD 는 붙이는 데 1.3초쯤 걸려 1초 뒤에 재생하면 절반만 돼 있었다, 2026-12-25)
        internal static float PreparkWait = 0.2f;
        // 지금 열린 맵의 미리 붙이기가 아직 남았나(GcControl 이 그동안 자동 GC 를 막아 둔다)
        internal static bool PrepPending
        {
            get
            {
                if (!Prepark || !installed || !Enabled || ForceOff || !PrepEditing()) return false;
                var p = prep; var floors = ADOBase.lm != null ? ADOBase.lm.listFloors : null;
                return p != null && ReferenceEquals(p.Floors, floors) ? !p.Done : planJob != null;
            }
        }
        internal static long PreparkDirect, PreparkHosted;
        private static int passCount;

        private sealed class PrepState
        {
            public List<scrFloor> Floors; public int FloorCount; public string Path; public int Pass;
            public Type[][] Plan; public LevelEvent[][] Ev; public bool Split; public float Bpm, Pitch; public int Decoded, Track, Planned, SkipInactive, SkipNull;
            public int Floor, Pos; public GameObject Host; public int HostUsed; public Parked P;
            public float Since; public int Frames; public double Ms; public bool Done, Logged;
            public List<Component> Old; public List<GameObject> OldTiles; public int Dropped;   // 지난 맵이 타일에 남긴 것
            public readonly List<ffxRecolorFloorPlus> Recolors = new List<ffxRecolorFloorPlus>();
        }
        private static PrepState prep;
        // 남겨 둔 효과가 어느 맵의 것인가. 편집기 안에서 다른 맵을 열면(Ctrl+O) 타일 물체가 다시 쓰여 지난 맵의 효과가 그대로 붙어 있는데,
        // 예전에는 '남겨 둔 것이 있다 = 이 맵을 한 번 재생했다'로 보고 미리 붙이기를 건너뛰어 첫 재생이 전부 새로 붙였다
        // (DD 19만 4천 개, Arche 10만 2천 개, 2026-12-29). 다른 맵의 것이면 쉬는 프레임에 조금씩 지우고 새로 연 맵처럼 미리 붙인다.
        private static string leftPath;
        internal static bool ClearLeft = true;
        internal static int ClearedLeft;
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
                if (pending.Count > 0 || parked.Count > 0)
                {
                    if (!ClearLeft || leftPath == path) { p.Done = p.Logged = true; return; }
                    p.Old = new List<Component>(pending); p.OldTiles = new List<GameObject>(parked.Keys);
                }
            }
#if AUTOTEST
            PrepTrace.Tick(p);
#endif
            if (Time.unscaledTime - p.Since < PreparkWait || Time.unscaledDeltaTime > 0.1f) return;   // 맵 열기 바로 뒤·무거운 프레임은 건너뜀
            if (p.Old != null) { DropLeft(p); return; }
            if (p.Plan == null) { int r = PrepPlan(p, game, false); if (r == 0) return; if (r < 0) { p.Done = p.Logged = true; return; } }
            PrepRun(p);
#if AUTOTEST
            PrepTrace.Ran();
#endif
        }

        // ── 계획(어느 타일에 어떤 효과를 어떤 순서로 붙일지) ──
        // 이벤트 목록만 읽는 계산이라 맵 파일을 읽은 직후 작업 스레드에서 해 둔다. 예전에는 맵이 열린 뒤 메인 스레드에서 해서 DD 는 0.15초 멈췄다(2026-12-25).
        // 이벤트 목록이나 타일 수가 그 뒤 달라졌으면 다시 세운다. 계획이 틀려도 결과는 같다(모자란 것은 재생 때 새로 붙인다).
        private sealed class PlanJob
        {
            public List<LevelEvent> Source; public LevelEvent[] Events; public int SourceCount, FloorCount; public Type[] Kind; public bool[] Solo;
            public Type[][] Plan; public LevelEvent[][] Ev; public int Planned; public bool Custom; public string Error; public System.Threading.Tasks.Task Task; public double Ms;
        }
        private static PlanJob planJob;
        internal static bool PlanWorker = true; internal static int PlanAheadUsed, PlanMade, PlanWaits;

        // scnGame.LoadLevel 이 끝난 직후(메인 스레드)
        internal static void PlanAhead(scnGame game, bool loaded)
        {
            planJob = null;
            if (!loaded || !PlanWorker || !Prepark || !installed || !Enabled || ForceOff || game == null || game.levelData == null || game.levelData.levelEvents == null) return;
            try
            {
                var data = game.levelData; int tiles = Math.Max(data.pathData != null ? data.pathData.Length : 0, data.angleData != null ? data.angleData.Count : 0) + 1;
                planJob = PlanStart(data.levelEvents, tiles);
            }
            catch (Exception e) { planJob = null; Lg.I("[효과 미리 붙이기] 계획을 미리 세우지 않음: " + e.Message); }
        }
        private static PlanJob PlanMake(List<LevelEvent> events, int floorCount)
        {
            var map = PrepMap(); int max = 0; foreach (var k in map.Keys) max = Math.Max(max, (int)k);
            var j = new PlanJob { Source = events, SourceCount = events.Count, Events = events.ToArray(), FloorCount = floorCount, Kind = new Type[max + 1], Solo = new bool[max + 1] };
            foreach (var kv in map) if (GetInfo(kv.Value).ok && !GetInfo(kv.Value).Leave) { j.Kind[(int)kv.Key] = kv.Value; j.Solo[(int)kv.Key] = EditorConstants.soloTypes.Contains(kv.Key); }
            return j;
        }
        private static PlanJob PlanStart(List<LevelEvent> events, int floorCount)
        {
            var j = PlanMake(events, floorCount);
            j.Task = System.Threading.Tasks.Task.Run(() => { try { PlanBuild(j); } catch (Exception e) { j.Error = e.GetType().Name + " " + e.Message; } });
            return j;
        }
        private static void PlanBuild(PlanJob j)
        {
            var sw = Stopwatch.StartNew(); var events = j.Events; int fc = j.FloorCount, n = 0;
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
            var count = new int[fc]; var at = new int[events.Length + 16]; var who = new int[events.Length + 16];
            for (int x = 0; x < events.Length; x++)
            {
                var e = events[x];
                if (e == null || !e.active) continue;
                int kind = (int)e.eventType;
                if (e.eventType == LevelEventType.CallMethod || e.eventType == LevelEventType.AddComponent) j.Custom = true;   // FfxReuse 도 이때는 나눠 붙이지 않는다
                if ((uint)kind >= (uint)j.Kind.Length || j.Kind[kind] == null || e.floor < 0 || e.floor >= fc) continue;
                int reps = 0, gap = 1; float interval = 0f; bool cur = false;
                if (rep != null && rep.TryGetValue(e.floor, out var d) && e.TryGet<string>("eventTag", out var et) && et != null)
                    foreach (var key in et.Split(' ')) if (d.TryGetValue(key, out var v)) { reps = v.reps; interval = v.interval; cur = v.cur; gap = v.gap; break; }
                for (int i = 0; i <= reps; i++)
                {
                    int to = e.floor + (interval > 0f ? 0 : i * gap);
                    if (to >= fc) break;
                    if (n == at.Length) { Array.Resize(ref at, n * 2); Array.Resize(ref who, n * 2); }
                    int target = cur ? to : e.floor; at[n] = target; who[n++] = x; count[target]++;
                    if (j.Solo[kind]) break;
                }
            }
            var plan = new Type[fc][]; var ev = new LevelEvent[fc][];
            for (int f = 0; f < fc; f++) if (count[f] > 0) { plan[f] = new Type[count[f]]; ev[f] = new LevelEvent[count[f]]; count[f] = 0; }
            for (int i = 0; i < n; i++) { int f = at[i], k = count[f]++; var e = events[who[i]]; plan[f][k] = j.Kind[(int)e.eventType]; ev[f][k] = e; }
            j.Plan = plan; j.Ev = ev; j.Planned = n; j.Events = null; j.Ms = sw.Elapsed.TotalMilliseconds;
        }

        // 1 = 계획이 섰다, 0 = 작업 스레드가 아직 세우는 중, -1 = 할 일이 없다
        private static int PrepPlan(PrepState p, scnGame game, bool now)
        {
            var events = game.levelData.levelEvents; if (events == null) return -1;
            var j = planJob; bool ahead = j != null;
            if (j == null || !ReferenceEquals(j.Source, events) || j.FloorCount != p.FloorCount || j.SourceCount != events.Count)
            { ahead = false; planJob = j = PlanWorker && !now ? PlanStart(events, p.FloorCount) : PlanMake(events, p.FloorCount); PlanMade++; }
            if (j.Task != null && !j.Task.IsCompleted) { if (!now) { PlanWaits++; return 0; } j.Task.Wait(); }
            planJob = null;
            if (j.Plan == null)
            {
                if (j.Error != null) { Lg.I("[효과 미리 붙이기] 계획 다시: " + j.Error); j = PlanMake(events, p.FloorCount); }
                try { PlanBuild(j); } catch (Exception e) { Lg.I("[효과 미리 붙이기] 계획 못 세움: " + e.Message); return -1; }
            }
            else if (ahead) PlanAheadUsed++;
            if (j.Planned == 0) return -1;
            p.Planned = j.Planned; p.Plan = j.Plan; p.Ev = j.Ev; p.Bpm = game.levelData.bpm;
            p.Pitch = scrConductor.instance != null && scrConductor.instance.song != null ? scrConductor.instance.song.pitch : 1f;
            if (GCS.speedTrialMode && GCS.editorQuickPitchedPlaying) p.Pitch *= GCS.currentSpeedTrial;
            p.Split = splitReady && Main.Config.SplitFloorEffects && KeepSplit && StayOff && !j.Custom;
#if AUTOTEST
            Lg.I(string.Format("[효과 미리 붙이기] 계획 {0}개 {1:F0}ms ({2}, 기다린 프레임 {3})", j.Planned, j.Ms, j.Task == null ? "메인 스레드" : ahead ? "맵 읽은 뒤 작업 스레드" : "작업 스레드", PlanWaits)); PlanWaits = 0;
#endif
            return 1;
        }

        private static readonly Stopwatch prepSw = new Stopwatch();
        // 지난 맵이 남긴 효과를 한 프레임 몫만큼 지운다. 그 사이 다시 쓰였거나(pending 에서 빠짐) 지워진 것은 건너뛴다
        private static void DropLeft(PrepState p)
        {
            prepSw.Restart();
            long budget = (long)(PreparkBudgetMs * Stopwatch.Frequency / 1000.0);
            while (prepSw.ElapsedTicks < budget)
            {
                int n = p.OldTiles.Count;
                if (n > 0)
                {
                    var go = p.OldTiles[n - 1]; p.OldTiles.RemoveAt(n - 1);
                    if (parked.TryGetValue(go, out var q)) { parked.Remove(go); foreach (var t in q.ByType.Values) p.Dropped += t.Effects.Count; DestroyParked(q); }
                    continue;
                }
                n = p.Old.Count;
                if (n == 0) { p.Old = null; p.OldTiles = null; ClearedLeft += p.Dropped; break; }
                var c = p.Old[n - 1]; p.Old.RemoveAt(n - 1);
                if (!pending.Remove(c)) continue;
                if (trackOurs.Remove(c)) { var go = c != null ? c.gameObject : null; if (!ReferenceEquals(go, null)) trackParked.Remove(go); }
                age.Remove(c); ours.Remove(c);
                if (c != null) { UnityEngine.Object.DestroyImmediate(c); p.Dropped++; }
            }
            p.Frames++; p.Ms += prepSw.Elapsed.TotalMilliseconds;
#if AUTOTEST
            if (p.Old == null) Lg.I(string.Format("[효과 미리 붙이기] 지난 맵이 남긴 효과 {0}개 지움, {1}프레임 {2:F0}ms", p.Dropped, p.Frames, p.Ms));
#endif
        }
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
                if (PrepPlan(p, game, true) < 0) { p.Done = p.Logged = true; return false; }
            }
            if (p.Done) return false;
            if (p.Plan == null && PrepPlan(p, game, true) < 0) { p.Done = p.Logged = true; return false; }
            var sw = Stopwatch.StartNew();
            float keep = PreparkBudgetMs; PreparkBudgetMs = (float)budgetMs;
            try { PrepRun(p); } finally { PreparkBudgetMs = keep; }
            GameWaitSteps++; GameWaitMs += sw.Elapsed.TotalMilliseconds;
            return !p.Done;
        }

        private static void PrepRun(PrepState p)
        {
            prepSw.Restart(); leftPath = p.Path;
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
            if (c is ffxMoveDecorationsPlus) MoveDecoFresh++;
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
#if AUTOTEST
            PrepTrace.Dump();
#endif
            PreparkDirect = PreparkHosted = 0;
        }

#if AUTOTEST
        // 시험 전용: 미리 붙이기가 언제 얼마나 돌았는지 0.1초 단위로. 다른 스레드 몫 = 프로세스 전체 사이클 - 메인 스레드 사이클(이 스레드의 사이클/시간으로 ms 환산)
        private static class PrepTrace
        {
            [System.Runtime.InteropServices.DllImport("kernel32")] private static extern bool QueryProcessCycleTime(IntPtr h, out ulong c);
            [System.Runtime.InteropServices.DllImport("kernel32")] private static extern bool QueryThreadCycleTime(IntPtr h, out ulong c);
            private struct F { public long T; public ulong Proc, Main; public double Run; public long Made, Heap; public int Gc, Mode; }
            private static readonly List<F> list = new List<F>(4096); private static PrepState owner;
            internal static void Tick(PrepState p)
            {
                if (!ReferenceEquals(owner, p)) { owner = p; list.Clear(); }
                if (list.Count >= 4000) return;
                var f = new F { T = Stopwatch.GetTimestamp(), Made = PreparkDirect + PreparkHosted, Heap = GC.GetTotalMemory(false), Gc = GC.CollectionCount(0), Mode = (int)UnityEngine.Scripting.GarbageCollector.GCMode };
                QueryProcessCycleTime(new IntPtr(-1), out f.Proc); QueryThreadCycleTime(new IntPtr(-2), out f.Main); list.Add(f);
            }
            internal static void Ran() { if (list.Count == 0) return; var f = list[list.Count - 1]; f.Run = (Stopwatch.GetTimestamp() - f.T) * 1000.0 / Stopwatch.Frequency; list[list.Count - 1] = f; }
            internal static void Dump()
            {
                if (list.Count < 3) return;
                double q = 1000.0 / Stopwatch.Frequency; int a = 0; var sb = new System.Text.StringBuilder(); double ghz = 0;
                for (int i = 1; i < list.Count; i++) { double d = (list[i].T - list[i - 1].T) * q; if (d > 0) ghz = Math.Max(ghz, (list[i].Main - list[i - 1].Main) / d); }
                int firstRun = list.FindIndex(x => x.Run > 0);
                sb.Append("[미리 붙이기 흐름] 첫 틱부터 첫 붙이기까지 ").Append(firstRun < 0 ? "없음" : ((list[firstRun].T - list[0].T) * q).ToString("F0") + "ms(" + firstRun + "프레임)").Append(" | 0.1초마다 프레임/만든 수/붙이기ms/긴프레임ms/다른스레드ms:");
                while (a < list.Count - 1 && sb.Length < 3000)
                {
                    int b = a; double run = 0, big = 0;
                    while (b < list.Count - 1 && (list[b].T - list[a].T) * q < 100) { run += list[b].Run; big = Math.Max(big, (list[b + 1].T - list[b].T) * q); b++; }
                    double other = ghz > 0 ? ((list[b].Proc - list[a].Proc) - (double)(list[b].Main - list[a].Main)) / ghz : 0;
                    sb.Append(" [").Append(((list[a].T - list[0].T) * q).ToString("F0")).Append("] ").Append(b - a).Append('/').Append(list[b].Made - list[a].Made).Append('/').Append(run.ToString("F0")).Append('/').Append(big.ToString("F0")).Append('/').Append(other.ToString("F0"));
                    a = b;
                }
                sb.Append(" | 20ms 넘은 프레임:");
                for (int i = Math.Max(1, firstRun); i < list.Count; i++)
                {
                    double d = (list[i].T - list[i - 1].T) * q; if (d < 20) continue;
                    sb.Append(string.Format(" {0:F0}ms 자리 {1:F0}ms(붙이기 {2:F0}ms) GC {3}->{4}번 힙 {5}->{6}MB 방식 {7}->{8};", (list[i - 1].T - list[0].T) * q, d, list[i - 1].Run, list[i - 1].Gc, list[i].Gc, list[i - 1].Heap >> 20, list[i].Heap >> 20, list[i - 1].Mode, list[i].Mode));
                }
                int e = list.Count - 1; sb.Append(string.Format(" | 처음 GC {0}번 힙 {1}MB 방식 {2}, 끝 GC {3}번 힙 {4}MB 방식 {5}", list[0].Gc, list[0].Heap >> 20, list[0].Mode, list[e].Gc, list[e].Heap >> 20, list[e].Mode));
                Lg.W(sb.ToString()); list.Clear(); owner = null;
            }
        }
#endif
        // 맵의 장면이 지워진 뒤: 지난 맵 효과의 준비 상태(풀어 둔 값 포함)와 순서 기록을 놓는다
        internal static void LeaveLevel() { PreparkStop(); Prune(); CleanLogical(); if (logicalIndex.Count == 0) logicalIndex.TrimExcess(); }
        private static void PreparkStop() { prep = null; PreparkDirect = PreparkHosted = 0; MeshWarm.IdleCancel(); }
    }
}
