using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using HarmonyLib;

namespace StutterFix
{
    // 곡 시작(3.6초 멈춤)과 맵 불러오기가 어디서 시간을 쓰는지 잰다.
    //
    // 곡 시작 멈춤은 한 프레임의 Update 3611ms 였고, 그 프레임에 장식 켜기/끄기 5062번,
    // 효과 걸러내기 5만 번, GC 2번이 있었다. 에디터에서 재생을 누르면 scnEditor.Play 가
    //   RemakePath(타일 경로 다시 만들기) -> ReloadAssets(장식/배경/곡) -> scnGame.Play(되감기, 효과 준비)
    // 를 한 프레임 안에 다 한다. IL 로 본 호출 순서대로 굵직한 함수들에 시간을 달아 둔다.
    // 이 함수들은 재생 시작/맵 로딩 때만 불리므로 평소 플레이에는 비용이 없다.
    // 가장 바깥 호출이 끝날 때 불린 순서대로 들여쓰기해서 한꺼번에 찍는다.
    public static class StartProbe
    {
        internal static float LogOverMs = 5f;

#if AUTOTEST
        static bool loadBArmed, loadBHook;
        static long loadBPressed, loadBConsumed, loadBRetry;
        static scrController loadBController;
        static scnGame loadBRetryGame;
        static bool loadBResetSeen;
        static string loadBStartResult = "no_sample";
        static double LoadBMs(long start) => (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
        internal static string LoadBStart(string command)
        {
            switch (command)
            {
                case "on":
                    if (!loadBHook)
                    {
                        var hit = AccessTools.Method(typeof(scrPlayer), nameof(scrPlayer.Hit), new[] { typeof(long?), typeof(bool) });
                        if (hit == null) throw new MissingMethodException("scrPlayer.Hit");
                        var reset = AccessTools.Method(typeof(scnGame), nameof(scnGame.ResetScene), new[] { typeof(bool) });
                        if (reset == null) throw new MissingMethodException("scnGame.ResetScene");
                        var h = new Harmony(Main.Entry.Info.Id);
                        h.Patch(hit, postfix: new HarmonyMethod(typeof(StartProbe), nameof(LoadBFirstHit)));
                        h.Patch(reset, postfix: new HarmonyMethod(typeof(StartProbe), nameof(LoadBResetScene)));
                        loadBHook = true;
                    }
                    loadBArmed = true;
                    loadBPressed = loadBConsumed = loadBRetry = 0;
                    loadBRetryGame = null; loadBResetSeen = false;
                    loadBStartResult = "pending";
                    break;
                case "off":
                    loadBArmed = false;
                    loadBController = null;
                    loadBRetryGame = null;
                    break;
                case "status": break;
                default: throw new ArgumentException("loadb start on|off|status");
            }
            return loadBStartResult;
        }
        internal static void LoadBRetry()
        {
            if (!loadBArmed) return;
            loadBRetry = Stopwatch.GetTimestamp();
            loadBRetryGame = ADOBase.customLevel;
            loadBResetSeen = false;
            loadBPressed = loadBConsumed = 0;
            loadBStartResult = "waiting_for_press";
        }
        internal static void LoadBPress()
        {
            if (!loadBArmed) return;
            loadBPressed = Stopwatch.GetTimestamp(); loadBConsumed = 0;
            loadBController = ADOBase.controller;
            loadBStartResult = "waiting_for_input";
        }
        static void LoadBResetScene(scnGame __instance)
        {
            if (loadBArmed && __instance == loadBRetryGame && loadBRetry != 0) loadBResetSeen = true;
        }
        internal static bool LoadBRetryReady()
        {
            if (!loadBArmed || loadBRetry == 0 || !loadBRetryGame || !ADOBase.isScnGame)
                throw new InvalidOperationException("loadb start on + retry required in scnGame");
            if (!loadBResetSeen || loadBRetryGame.isLoading) return false;
            Lg.I(FormattableString.Invariant($"LOADB_RETRY retry_to_ready_ms={LoadBMs(loadBRetry):F3}"));
            loadBRetry = 0; loadBRetryGame = null;
            return true;
        }
        internal static void LoadBInputConsumed()
        {
            if (!loadBArmed || loadBPressed == 0 || loadBController != ADOBase.controller) return;
            loadBConsumed = Stopwatch.GetTimestamp();
            loadBStartResult = "waiting_for_hit";
        }
        static void LoadBFirstHit(scrPlayer __instance, bool __result)
        {
            if (!loadBArmed || loadBConsumed == 0 || !__result || loadBController != ADOBase.controller
                || !ADOBase.isScnGame || !scrConductor.instance || !scrConductor.instance.hasSongStarted) return;
            var floor = __instance.currFloor;
            loadBStartResult = FormattableString.Invariant($"first_hit_floor={(floor ? floor.seqID : -1)} song_time={scrConductor.instance.songposition_minusi:F6} press_to_hit_ms={LoadBMs(loadBPressed):F3} consumed_to_hit_ms={LoadBMs(loadBConsumed):F3}");
            loadBArmed = false; loadBController = null;
            Lg.I("LOADB_START " + loadBStartResult);
        }
        internal static void ResetLoadB()
        {
            loadBHook = loadBArmed = false;
            loadBController = null;
            loadBRetryGame = null; loadBResetSeen = false;
            loadBPressed = loadBConsumed = loadBRetry = 0;
            loadBStartResult = "no_sample";
        }
#endif

        private static readonly string[][] Targets =
        {
            new[] { "scnEditor", "Play" }, new[] { "scnEditor", "RemakePath" }, new[] { "scnEditor", "DrawFloorOffsetLines" },
            new[] { "scnEditor", "DrawHolds" }, new[] { "scnEditor", "DrawFloorNums" }, new[] { "scnEditor", "DrawMultiPlanet" },
            new[] { "scnEditor", "ClearFloorGlows" }, new[] { "scnEditor", "DeselectFloors" }, new[] { "scnEditor", "DeselectAllDecorations" },
            // scnEditor.ResetScene 은 감싸지 않는다: 빈 패치만 걸어도 나간 뒤 일시정지가 안 되고 재생 중으로 남는다(Quartz 가 TogglePauseGame 에 건 패치와 얽힘, 12-18 wrapempty 로 확인)
            new[] { "scnEditor", "SwitchToEditMode" }, new[] { "scnEditor", "OpenLevel" }, new[] { "scnEditor", "OpenLevelCo" },
            // 맵을 연 뒤 처음 타일을 누를 때 60ms 멈춤 (편집 화면)
            new[] { "scnEditor", "SelectFloor" }, new[] { "scnEditor", "OnSelectedFloorChange" }, new[] { "InspectorPanel", "ShowTabsForFloor" },
            new[] { "scnEditor", "ShowEventIndicators" }, new[] { "scnEditor", "ShowEventPicker" }, new[] { "scnEditor", "UpdateFloorDirectionButtons" },
            new[] { "scnEditor", "DeselectAllFloors" }, new[] { "scnEditor", "DoCameraJump" }, new[] { "scnEditor", "SelectFloorInfo" },
            new[] { "scnGame", "RemakePath" }, new[] { "scnGame", "ApplyEventsToFloors" }, new[] { "scnGame", "ReloadAssets" },
            new[] { "scnGame", "ReloadSong" }, new[] { "scnGame", "UpdateBackgroundSprites" }, new[] { "scnGame", "UpdateDecorationObjects" },
            new[] { "scnGame", "UpdateFloorSprites" }, new[] { "scnGame", "SetBackground" }, new[] { "scnGame", "UpdateVideo" },
            new[] { "scnGame", "ReloadCustomSounds" }, new[] { "scnGame", "Play" }, new[] { "scnGame", "FinishCustomLevelLoading" },
            new[] { "scnGame", "PrepVfx" }, new[] { "scnGame", "LoadLevel" }, new[] { "scnGame", "ResetScene" }, new[] { "scnGame", "DisableFilters" },
            new[] { "scnGame", "SetStartingBG" }, new[] { "scrVfxPlus", "Reset" }, new[] { "scnEditor", "UpdateSongAndLevelSettings" },
            new[] { "ADOBase", "FlushUnusedMemory" },
            new[] { "LevelData", "LoadLevel" }, new[] { "LevelData", "Decode" }, new[] { "RDFile", "ReadAllText" },
            new[] { "scrUIController", "LevelFinishedLoading" },
            new[] { "TextureManager", "Unload" }, new[] { "TextureManager", "MarkAllUnused" },
            new[] { "scrDecorationManager", "ResetDecorations" }, new[] { "scrDecorationManager", "ResetDecorationHitboxEvents" },
            new[] { "scrDecorationManager", "ShowEmptyDecorations" }, new[] { "scrDecorationManager", "ToggleClickableBoxColliderForLevelEditor" },
            new[] { "scrLevelMaker", "MakeLevel" }, new[] { "scrLevelMaker", "DrawHolds" }, new[] { "scrLevelMaker", "DrawMultiPlanet" },
            new[] { "scrLevelMaker", "CalculateFloorEntryTimes" }, new[] { "scrLevelMaker", "CalculateFloorAngleLengths" },
            new[] { "scrConductor", "SetupConductorWithLevelData" }, new[] { "scrConductor", "Rewind" }, new[] { "scrConductor", "Start" },
            new[] { "scrConductor", "StartMusic" },
            new[] { "scrController", "Awake_Rewind" }, new[] { "scrController", "Start_Rewind" }, new[] { "scrController", "ResetInputEventFfx" },
            new[] { "scrCamera", "Rewind" }, new[] { "scrCamera", "SetupRTCam" },
            new[] { "scrPlayer", "Rewind" }, new[] { "scrPlanet", "FirstFloorAngleSetup" }, new[] { "PlanetarySystem", "LoadPlanetColors" },
            new[] { "ffxSetDefaultText", "UpdateHudTexts" }, new[] { "AudioManager", "StopAllSounds" },
            new[] { "scrMistakesManager", "RevertToLastCheckpoint" },
            new[] { "DG.Tweening.DOTween", "KillAll" },
            // 재시작(scrController.ResetCustomLevel 코루틴 -> scnGame.ResetScene -> scnGame.Play). Arche 한 판 뒤 재시작 9초(2026-09-26)
            new[] { "scnGame", "ResetScene" }, new[] { "scnGame", "DisableFilters" }, new[] { "scnGame", "SetStartingBG" }, new[] { "scnGame", "ResetPlanetsPosition" },
            new[] { "scrController", "TogglePauseGame" }, new[] { "scrController", "EnableHallOfMirrors" }, new[] { "scrCamera", "SetCustomFrameRate" },
            new[] { "scrLivesCounter", "Reset" }, new[] { "scrUIController", "WipeToBlack" }, new[] { "scrCountdown", "CancelGo" },
            new[] { "scrPlayerManager", "SetAllPlayerResponsive" }, new[] { "scrController", "WaitForStartCo" }, new[] { "scnGame", "UpdateVideo" },
        };

        // 장식 수만큼(23만 번) 불리는 함수들. 한 번씩 기록하면 목록이 터지므로 이름별 합계만 센다.
        private static readonly string[][] HotTargets =
        {
            new[] { "scrDecorationManager", "CreateDecoration" }, new[] { "TextureManager", "GetOrAddSprite" },
            new[] { "TextureManager", "LoadTexture" }, new[] { "scnEditor", "UpdateImageLoadResult" },
            new[] { "scrDecoration", "Setup" }, new[] { "scrDecoration", "UpdateHitbox" },
            new[] { "scrDecorationManager", "TryAddDecorationToDictionary" }, new[] { "scnGame", "ApplyEvent" },
            new[] { "scrFloor", "SetTrackStyle" }, new[] { "scrFloor", "UpdateAngle" },
            new[] { "UnityEngine.Texture2D", "Apply" }, new[] { "DG.Tweening.TweenExtensions", "Kill" },
            // 맵 파일 읽기 안쪽 (LevelData.Decode 3.9초의 나눔)
            new[] { "LevelEvent", "Decode" }, new[] { "LevelEvent", "FixDefaultValues" }, new[] { "System.Enum", "Parse" }, new[] { "System.Enum", "ToObject" },
            new[] { "RDEditorUtils", "DecodeModsArray" }, new[] { "RDEditorUtils", "DecodeFloatArray" }, new[] { "GDMiniJSON.Json", "Deserialize" },
            // 타일 다시 만들기(MakeLevel)·이벤트 걸기(ApplyEventsToFloors) 안쪽: 타일마다 부르는 것들
            new[] { "scrLevelMaker", "ResetFloor" }, new[] { "scrLevelMaker", "CalculateSingleFloorAngleLength" },
            new[] { "scrLevelMaker", "MakeFreeroamGrid" }, new[] { "scrLevelMaker", "ClearFreeroam" },
            new[] { "scrFloor", "SetColor" }, new[] { "scrFloor", "SetOpacity" }, new[] { "scrFloor", "SetRotation" },
            new[] { "scrFloor", "UpdateIconSprite" }, new[] { "scrFloor", "SetIconSprite" }, new[] { "scrFloor", "SetTileColor" },
            new[] { "scrFloor", "SetSortingOrder" }, new[] { "scrFloor", "SpawnPortalParticles" }, new[] { "scrFloor", "ResetToLevelStart" },
            new[] { "scnGame", "ApplyCoreEventsToFloors" }, new[] { "ffxChangeTrack", "PrepFloor" },
            new[] { "scrFloor", "SetTrackColor" }, new[] { "scrFloor", "UpdateCommittedColors" }, new[] { "scrFloor", "SetFloorIcon" },
            new[] { "scrFloor", "UpdateTrackColor" }, new[] { "scrFloor", "SetTrackAnimation" }, new[] { "scrFloor", "SetIcon" },
            new[] { "scrFloor", "SetIconOutline" }, new[] { "scrFloor", "Awake" }, new[] { "scrFloor", "Start" },
            new[] { "scrFloor", "UpdateCommentGlow" }, new[] { "scrLevelMaker", "UpdatePlayerHitFloors" }, new[] { "scrFloor", "SetIconFlipped" },
        };
        // 효과 컴포넌트(ffxPlusBase 자식)마다 따로 정의된 것: 이름을 합쳐 센다 (ApplyEvent 에서 AddComponent -> Awake, Decode, SetStartTime)
        private static readonly string[] FfxHot = { "Awake", "Decode", "SetStartTime" };

        private class Hot { public int Count; public double Ms; }
        private static readonly Dictionary<string, Hot> hot = new Dictionary<string, Hot>();

        public static void HotPre(out long __state) { __state = Stopwatch.GetTimestamp(); }

        public static void HotPost(MethodBase __originalMethod, long __state)
        {
            if (depth == 0 || ParallelDecode.OnWorker) return;   // 재생/로딩 밖에서 불린 것은 세지 않는다 (작업 스레드에서 부른 것도: 여러 코어로 이벤트 만들기)
            string name;
            if (!names.TryGetValue(__originalMethod, out name)) return;
            Hot h;
            if (!hot.TryGetValue(name, out h)) { h = new Hot(); hot[name] = h; }
            h.Count++;
            h.Ms += (Stopwatch.GetTimestamp() - __state) * 1000.0 / Stopwatch.Frequency;
        }

        private class Entry { public string Name; public int Depth; public double Ms; }
        private static readonly List<Entry> entries = new List<Entry>();
        private static int depth;
        private static readonly List<string> phase = new List<string>();   // 자동 시험 메모리 기록에 붙이는 지금 단계
        private static readonly Dictionary<MethodBase, string> names = new Dictionary<MethodBase, string>();

        internal static void Install(Harmony harmony)
        {
            int n = 0;
            var pre = new HarmonyMethod(typeof(StartProbe), nameof(Pre));
            var post = new HarmonyMethod(typeof(StartProbe), nameof(Post));
            foreach (var t in Targets)
            {
                var type = AccessTools.TypeByName(t[0]);
                if (type == null) continue;
                foreach (var m in type.GetMethods(AccessTools.all))
                {
                    if (m.Name != t[1] || m.DeclaringType != type || m.IsAbstract || m.ContainsGenericParameters) continue;
                    try
                    {
                        harmony.Patch(m, prefix: pre, finalizer: post);
                        names[m] = type.Name + "." + m.Name;
                        n++;
                    }
                    catch { }
                }
            }
            // 재시작 코루틴 본체 (이름 끝 번호는 게임 빌드마다 다를 수 있어 이름으로 찾는다)
            var ctl = AccessTools.TypeByName("scrController");
            if (ctl != null)
                foreach (var nt in ctl.GetNestedTypes(AccessTools.all))
                {
                    if (!nt.Name.StartsWith("<ResetCustomLevel>", StringComparison.Ordinal)) continue;
                    var mn = AccessTools.Method(nt, "MoveNext");
                    if (mn == null) continue;
                    try { harmony.Patch(mn, prefix: pre, finalizer: post); names[mn] = "scrController.ResetCustomLevel(코루틴)"; n++; } catch { }
                }
            // 모드 폴더에 startprobe-cold.txt 가 있으면 자주 불리는 함수(수만~수십만 번)는 감싸지 않는다.
            // 감싸는 비용(호출마다 1~3us)이 굵직한 단계 시간을 부풀려서, 단계 나눔만 볼 때는 이쪽이 정확하다(2026-10-03).
            if (System.IO.File.Exists(System.IO.Path.Combine(Main.Entry.Path, "startprobe-cold.txt")))
            {
                Lg.I("[시작시간] 함수 " + n + "개 감쌈 (자주 불리는 함수는 뺌: startprobe-cold.txt)");
                return;
            }
            var hpre = new HarmonyMethod(typeof(StartProbe), nameof(HotPre));
            var hpost = new HarmonyMethod(typeof(StartProbe), nameof(HotPost));
            int h = 0;
            foreach (var t in HotTargets)
            {
                var type = AccessTools.TypeByName(t[0]);
                if (type == null) continue;
                foreach (var m in type.GetMethods(AccessTools.all))
                {
                    if (m.Name != t[1] || m.DeclaringType != type || m.IsAbstract || m.ContainsGenericParameters) continue;
                    try
                    {
                        harmony.Patch(m, prefix: hpre, postfix: hpost);
                        names[m] = type.Name + "." + m.Name;
                        h++;
                    }
                    catch { }
                }
            }
            var ffxBase = AccessTools.TypeByName("ffxPlusBase");
            if (ffxBase != null)
                foreach (var type in AccessTools.GetTypesFromAssembly(ffxBase.Assembly))
                {
                    if (type == null || !ffxBase.IsAssignableFrom(type)) continue;
                    foreach (var m in type.GetMethods(AccessTools.all))
                    {
                        if (m.DeclaringType != type || m.IsAbstract || m.ContainsGenericParameters || Array.IndexOf(FfxHot, m.Name) < 0) continue;
                        try { harmony.Patch(m, prefix: hpre, postfix: hpost); names[m] = "ffx(효과 컴포넌트)." + m.Name; h++; }
                        catch { }
                    }
                }
            Lg.I("[시작시간] 함수 " + n + "개, 자주 불리는 함수 " + h + "개 감쌈");
        }

        public static void Pre(MethodBase __originalMethod, out object __state)
        {
            string name;
            names.TryGetValue(__originalMethod, out name);
            var e = new Entry { Name = name ?? __originalMethod.Name, Depth = depth };
            entries.Add(e);
            depth++;
            if (Edition.AutoTest) { phase.Add(e.Name); AutoTest.Phase = string.Join(" > ", phase.ToArray()); }
            // 시작 시각과 그 순간까지의 GC 횟수를 같이 들고 간다
            __state = new long[] { Stopwatch.GetTimestamp(), GC.CollectionCount(0), entries.Count - 1 };
        }

        public static Exception Post(object __state, Exception __exception)
        {
            try
            {
                var s = (long[])__state;
                depth = Math.Max(0, depth - 1);
                if (Edition.AutoTest && phase.Count > 0) { phase.RemoveAt(phase.Count - 1); AutoTest.Phase = string.Join(" > ", phase.ToArray()); }
                var e = entries[(int)s[2]];
                e.Ms = (Stopwatch.GetTimestamp() - s[0]) * 1000.0 / Stopwatch.Frequency;
                long gcNow = GC.CollectionCount(0);
                if (gcNow != s[1]) e.Name += " (GC " + (gcNow - s[1]) + "번)";
                if (depth == 0) Flush();
            }
            catch { }
            return __exception;
        }

        private static void Flush()
        {
            if (entries.Count > 0 && entries[0].Ms >= LogOverMs)
            {
                var log = Main.Entry.Logger;
                foreach (var e in entries)
                {
                    if (e.Ms < LogOverMs) continue;
                    log.Log("[시작시간] " + new string(' ', e.Depth * 2) + e.Name + " " + e.Ms.ToString("F0") + "ms");
                }
                foreach (var kv in hot)
                    if (kv.Value.Ms >= LogOverMs)
                        log.Log("[시작시간]   (합계) " + kv.Key + " " + kv.Value.Count + "번 " + kv.Value.Ms.ToString("F0") + "ms");
            }
            entries.Clear();
            hot.Clear();
        }
    }
}
