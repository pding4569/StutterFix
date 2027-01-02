using System;

using System.Collections.Generic;

using System.Reflection;

using System.Reflection.Emit;

using DG.Tweening;

using HarmonyLib;

using UnityEngine;

using UnityModManagerNet;



namespace StutterFix

{

    // 얼불춤 고사양 맵의 프레임 문제를 줄이는 모드.

    //

    // 실제로 효과가 확인된 기능만 남겼다. 측정 근거는 README 참고.

    //   1) 곡 중 GC 멈춤        : 평균 106 -> 124fps (A/B 125쌍)

    //   2) DOTween 용량 확보    : 하위 1% 67 -> 96fps

    //   3) 맵 로딩 시 에셋 정리 건너뛰기 : 게임 코드가 부르는 200ms 정리 2건 제거

    //

    // 효과가 없어 제거한 것: 화면 밖 타일 색칠 미루기, 짧은 색 애니메이션 생략,

    // 이벤트 분산, 스프라이트/메시 컬링. 전부 A/B에서 오차 범위였다.

    public static class Main

    {

        // 측정용 플레이어 빌드 표시: 켜면 플레이어용에서도 엔진 단계별 시간을 잰다(곡 요약의 무거운 프레임 5개에 붙음). 배포 전에 false.

        internal const bool MeasureBuild = false;

#if AUTOTEST

        internal const bool AutoTestBuild = true;    // 측정용 플레이어 빌드(-p:AutoTestBuild=1): 진단 도구를 파일로 켤 수 있다

#else

        internal const bool AutoTestBuild = false;

#endif

        internal static UnityModManager.ModEntry Entry;

        internal static Settings Config;



        private static bool capacityApplied;

        private static float elapsed;

        private static int skippedUnloads;



        public static bool Load(UnityModManager.ModEntry modEntry)

        {

            Entry = modEntry;
#if AUTOTEST
            // 다른 언어의 윈도우 흉내(culture-tr-TR.txt): 작업 스레드는 윈도우 언어를 따르고, 메인 스레드는 게임이 en-US 로 바꾼다(ADOStartup.SetLocale)
            foreach (var cf in System.IO.Directory.GetFiles(modEntry.Path, "culture-*.txt")) try
            {
                var ci = new System.Globalization.CultureInfo(System.IO.Path.GetFileNameWithoutExtension(cf).Substring(8)); string was = System.Globalization.CultureInfo.CurrentCulture.Name;
                System.Globalization.CultureInfo.DefaultThreadCurrentCulture = ci; System.Globalization.CultureInfo.DefaultThreadCurrentUICulture = ci; if (was != "en-US") System.Globalization.CultureInfo.CurrentCulture = ci;
                string seen = ""; var ct = new System.Threading.Thread(() => seen = 1.5f.ToString()); ct.Start(); ct.Join();
                UnityEngine.Debug.Log("[StutterFix] [자동 시험] 언어 흉내 " + ci.Name + ": 메인 " + was + " -> " + System.Globalization.CultureInfo.CurrentCulture.Name + ", 작업 스레드의 1.5 = " + seen);
            }
            catch (Exception ex) { UnityEngine.Debug.Log("[StutterFix] [자동 시험] 언어 흉내 실패 " + ex.Message); }
            bool startProf = System.IO.File.Exists(System.IO.Path.Combine(modEntry.Path, "startprof.txt"));   // 모드가 켜지는 동안의 표본(시험)
            if (startProf) try { UnityEngine.Debug.Log("[StutterFix] [startprof] " + ProfSamp.Begin("1000 native full max=60000")); } catch (Exception ex) { UnityEngine.Debug.Log("[StutterFix] [startprof] " + ex); }
#endif

            // 이 모드는 윈도우 전용이다(user32/kernel32/D3D11 직접 호출 수백 곳). 리눅스·맥의 원래(네이티브) 유니티에서는 EntryPointNotFoundException 으로 불러오기가 죽으므로

            // 아무것도 설치하지 않고 이유만 알려 준다. (Wine/Proton 에서는 Application.platform 이 WindowsPlayer 라 그대로 동작)

            if (Application.platform != RuntimePlatform.WindowsPlayer && Application.platform != RuntimePlatform.WindowsEditor)

            {

                Lg.W("StutterFix 는 Windows 전용입니다. 이 운영체제(" + Application.platform + ")에서는 아무것도 설치하지 않고 꺼 둡니다. / StutterFix is Windows-only; disabled on this OS (" + Application.platform + ").");

                modEntry.OnGUI = e => GUILayout.Label("StutterFix 는 Windows 전용이라 이 운영체제(" + Application.platform + ")에서는 꺼져 있습니다. / StutterFix is Windows-only and is disabled on this OS.");

                return true;

            }

            Lg.Start();
            // 7th Beat Games 모딩 가이드라인: 로그에 개조된 게임임을 남긴다.

            Lg.I("This game is modded (StutterFix " + modEntry.Info.Version + ")");

            WindowGhost.MainThread = Environment.CurrentManagedThreadId; EnginePatch.HashAhead(); GameShape.Say = Lg.I;
#if AUTOTEST
            GameShape.Force = System.IO.File.Exists(System.IO.Path.Combine(modEntry.Path, "gameshape-force.txt"));
#endif

            Config = UnityModManager.ModSettings.Load<Settings>(modEntry); SettingsStore.Install();
            Lg.Verbose = Edition.Dev || Edition.AutoTest || Config.VerboseLog;
            int genAtLoad = Config.DefaultsGen;   // 2.8.x 줄은 세대 번호를 1~3 으로 따로 썼다(아래 12세대)

            if (Config.DefaultsGen < 1)

            {

                // 2026-10-20: 히트음 예약 묶기와 화면 밖 파티클 멈추기를 기본 켬으로 (예전 설정 파일에는 false 가 적혀 있어 한 번만 덮어쓴다. 설정창에서 끄면 그대로 유지)

                Config.HitSoundBatch = true; Config.LowPauseParticles = true; Config.DefaultsGen = 1;

                try { Config.Save(modEntry); } catch { }

            }
            if (Config.DefaultsGen < 2)
            {
                // 2026-11-08: 화면 출력 대기 없애기를 기본 켬으로 (3440 효과 켬 ABBA: 앞서 준비 프레임 4 단독 +12~16%, 화면 대기 건너뛰기 단독 +14%, 서로 겹침)
                Config.MaxQueuedFrames = 4; Config.EngineWaitSkip = true; Config.DefaultsGen = 2;
                try { Config.Save(modEntry); } catch { }
            }
            // 3세대: 확대 장식 묶어 그리기(묶음 LOD)를 켰다가, 4세대(11-13 사용자 결정)에서 저사양 기능(기본 꺼짐)으로 되돌림. 손실 있음(PSNR 약 50dB).
            if (Config.DefaultsGen < 4) { Config.RunLod = false; Config.DefaultsGen = 4; try { Config.Save(modEntry); } catch { } }
            // 5세대(11-13 사용자 결정): GPU 장식 처리를 기본 켬으로. 장식이 아주 많은 맵(Arche +100% 이상, DD +29%)에서만 켜지고, 지원 안 되는 맵·환경은 스스로 꺼진다.
            if (Config.DefaultsGen < 5) { Config.GpuDeco = 1; Config.DefaultsGen = 5; try { Config.Save(modEntry); } catch { } }
            // 6세대(2.8.2 에서 가져옴): 화면 밖 파티클 멈추기 기본 꺼짐(eLadia 에서 화면 안 파티클을 멈춰 검은 효과가 사라짐) + 타이머 정밀도 0.5ms 요청 기본 켬.
            if (Config.DefaultsGen < 6) { Config.LowPauseParticles = false; Config.TimerHalfMs = true; Config.DefaultsGen = 6; try { Config.Save(modEntry); } catch { } }

            // 7세대(2026-11-22): 히트박스 질의 건너뛰기 기본 켬. 결과가 같은 무손실 수정(히트박스 장식이 없는 프레임의 빈 질의만 건너뜀). ABBA 40초: HELLO +3.0%, Exit +1.3%, DD +3.2%, Windflower +0.4%.
            if (Config.DefaultsGen < 7) { Config.HitboxQuerySkip = true; Config.DefaultsGen = 7; try { Config.Save(modEntry); } catch { } }

            // 8세대(2026-11-23): 엔진 마스크 배열 확장 패치 기본 켬. 화면 그대로(배열 크기 늘리는 방식만 바꿈), 게임 버전이 다르면 바이트 확인에서 스스로 건너뜀. ABBA 40초: Exit +2.3%, HELLO +3.8%, Windflower +4.0%.
            if (Config.DefaultsGen < 8) { Config.EngineMaskGrow = true; Config.DefaultsGen = 8; try { Config.Save(modEntry); } catch { } }
            if (Config.DefaultsGen < 9) { Config.HitMeterShaderAlpha = true; Config.DefaultsGen = 9; try { Config.Save(modEntry); } catch { } }
            if (Config.DefaultsGen < 10) { if (Config.GpuDecoMinDecorations == 15000) Config.GpuDecoMinDecorations = 0; Config.DefaultsGen = 10; try { Config.Save(modEntry); } catch { } }
            // 11세대(2026-12-02 사용자 요청 "너무 무거운 맵이면 해상도 낮춰서"): 자동 해상도 기본 켬, 목표 = 모니터 주사율. 목표 FPS 아래로 떨어진 GPU 한계 구간에서만 움직인다.
            if (Config.DefaultsGen < 11) { Config.LowAutoRes = true; if (Config.LowAutoFps == 60) Config.LowAutoFps = 0; Config.DefaultsGen = 11; try { Config.Save(modEntry); } catch { } }
            // 12세대(2026-12-08): 2.8.x 에서 올라온 설정 파일은 세대가 이미 1~3(2.8 줄 번호)이라 이 줄의 2세대(앞서 준비 프레임 4)를 건너뛰어
            // MaxQueuedFrames 가 0(게임 값) 그대로 남는다. 2.8 에서는 설정 창에 없던 값이라 사용자가 고른 것이 아니다. 새로 깐 3.0 과 같게 한 번만 맞춘다.
            if (Config.DefaultsGen < 12) { if (genAtLoad >= 1 && genAtLoad <= 3 && Config.MaxQueuedFrames == 0) Config.MaxQueuedFrames = 4; Config.DefaultsGen = 12; try { Config.Save(modEntry); } catch { } }

            // 13세대(2026-12-10 사용자 결정 "켜도 될듯"): 타일 모양 장식 묶어 그리기 기본 켬. 화면 같음(Lost·COFFEE RUN 여러 시점 0바이트, 곡 전체 감사 불일치 0),
            // Lost 8~62초 ABBA 끔 대비 +38%, 묶을 장식이 없는 맵 +0.1%. 동점 순서가 갈릴 수 있는 프레임·지원 안 되는 장식은 스스로 원래 렌더러로 돌린다.
            if (Config.DefaultsGen < 13) { Config.ObjFloorBatch = true; Config.DefaultsGen = 13; try { Config.Save(modEntry); } catch { } }
            // 14: VRAM 압축(보이는 픽셀 45dB 이상만, 12맵 FPS 같거나 높음·PLUM 끊김 77 -> 4)과 다 쓴 그림 내리기를 기본으로(12-13 사용자 결정)
            if (Config.DefaultsGen < 14) { Config.ImageFitBc7 = Config.ImageBc7All = Config.ImageBc1Opaque = Config.ImageFitResolution = true; Config.ImageOffload = true; Config.DefaultsGen = 14; try { Config.Save(modEntry); } catch { } }
            // 15: 맵 파일 JSON 해석 문자열·숫자 재사용 켬(12-14 jsonbench 결과 같음, Arche 1318->1114ms·할당 312->122MB)
            if (Config.DefaultsGen < 15) { Config.JsonStringPool = true; Config.JsonNumberPool = true; Config.DefaultsGen = 15; try { Config.Save(modEntry); } catch { } }
            // 16: GPU 장식은 장식이 아주 많이 보이는 맵에서만(2027-01-03, 아래 GpuDecoMinWorkPeak)
            if (Config.DefaultsGen < 16) { if (Config.GpuDecoMinWorkPeak == 350) Config.GpuDecoMinWorkPeak = 1200; Config.DefaultsGen = 16; try { Config.Save(modEntry); } catch { } }

            Resilience.Init();   // 비정상 종료 감지 (안전 모드면 이번 실행 동안 일부 기능을 끔)



            modEntry.OnGUI = OnGUI;

            modEntry.OnSaveGUI = OnSaveGUI;

            modEntry.OnUpdate = OnUpdate;

            modEntry.OnToggle = OnToggle;

            modEntry.OnUnload = Unload;   // 이것이 있어야 UMM이 게임을 켠 채로 새 DLL을 다시 불러온다



            if (Edition.Dev) LogLoadedCopies();

            InstallBatched();

            if (Config.FlipModel < 0) { Config.FlipModel = BootConfig.FlipNow() ? 1 : 0; try { Config.Save(modEntry); } catch { } }   // 처음: 지금 boot.config 상태를 따른다

            BootConfig.Apply(Config.LegacyGfxJobs, Config.FlipModel == 1, false);

            Lg.I(BootConfig.Describe());

            WindowGhost.MainThread = Environment.CurrentManagedThreadId;

            WindowGhost.MainNativeThread = WindowGhost.GetCurrentThreadId();

            WindowGhost.KeepResponsive = Config.NoGhosting;

            if (Config.NoGhosting) WindowGhost.Disable();   // 첫 판 FPS 떨어짐 막기 (WindowGhost.cs)

            if (Edition.Dev) WindowGhost.StartWatch();   // 윈도우의 멈춘 창 판정 기록

            // (개발자용 시험) 모드 폴더의 파일로 멈춘 동안 화면 다시 내보내기를 바꾼다: present-keepalive 켬(효과 없어 기본은 끔), present-flip 보통 Present, present-screen-check 화면 비교

            if (Edition.Dev || Edition.AutoTest) DevPresentFlags(modEntry.Path);

            AfterInstall(modEntry.Path);

            if (Edition.AutoTest) {

#if DEV || AUTOTEST

bool atFail = false; try { AutoTest.Init(modEntry.Path); } catch (Exception ex) { atFail = true; Lg.E("자동 시험 준비 실패: " + ex.Message); }
            // 자동 시험 판에서 설치가 깨졌으면(다른 모드가 Harmony 를 깨뜨린 실행) 재지 않고 바로 끈다. 측정 스크립트가 다시 켠다.
            if ((installFailed || atFail) && (System.IO.File.Exists(System.IO.Path.Combine(modEntry.Path, "autotest-steps.json")) || System.IO.File.Exists(System.IO.Path.Combine(modEntry.Path, "autotest.txt")))) { Lg.E("[자동 시험] 설치 실패한 실행이라 바로 끕니다"); Application.Quit(); }

#endif

}   // 모드 폴더에 autotest.txt 가 있으면 자동 시험 (AutoTest.cs)

            PerfOverlay.FrameStatsOff = !Config.FrameStats;

            // (개발자용 시험) 모드 폴더에 frame-stats-off 파일이 있으면 설정과 상관없이 끈다 - 설정을 건드리지 않고 켜고 끄며 비교하려고

            if (Edition.Dev && System.IO.File.Exists(System.IO.Path.Combine(modEntry.Path, "frame-stats-off"))) { PerfOverlay.FrameStatsOff = true; Lg.I("[프레임 통계] frame-stats-off 파일이 있어 이번 실행은 끔"); }

            try { Lg.I("[프레임 통계] 게임 기본: " + (FrameTimingManager.IsFeatureEnabled() ? "켜짐" : "꺼짐") + ", 이 모드: " + (Config.FrameStats ? "켬(GPU 시간 측정)" : "안 켬") + (PerfOverlay.FrameStatsOff ? " -> 이번 실행 꺼짐" : "")); } catch { }

            if (LaunchWarning.Length > 0) Lg.I(LaunchWarning.Trim());
            justLoaded = true;
#if AUTOTEST
            if (startProf) try { Lg.I("[startprof] " + ProfSamp.End(modEntry.Path)); Lg.I("[startprof] " + HarmonyPageGuard.State()); Lg.I("[startprof] 전체 훑기로 찾던 이름: " + string.Join(", ", TypeNames.Scanned)); } catch (Exception ex) { Lg.E("[startprof] " + ex); }
#endif

            return true;

        }



        // 설치한 뒤에 켜는 것들. 시작할 때와 모드를 다시 켤 때 모두 부른다: 예전에는 시작할 때만 불러, 껐다 켜면 꺼진 채로 남았다.
        private static void AfterInstall(string path)
        {
            GcMark.Ready(); DrawJoin.Ready(); GrabSplit.Ready(); GrabCut.Ready(); UiRest.Ready(); FrameTax.Ready(); StuckReport.Start();
            TightLate.Enabled = !System.IO.File.Exists(System.IO.Path.Combine(path, "tightlate-off"));

            TightLate.EulerMemo = !System.IO.File.Exists(System.IO.Path.Combine(path, "eulermemo-off"));   // 기본 켬(2026-10-19: LateUpdate 1.25→1.18ms, 비트 동일)

#if DEV || AUTOTEST

            TightLate.SkipSame = System.IO.File.Exists(System.IO.Path.Combine(path, "tightskip-on"));   // 2026-10-19: 건너뛴 비율 위치 1%·회전 9%·크기 34% 로 이득이 작아 기본 끔

#else

            TightLate.SkipSame = false;

#endif

            PosFast.Configure(path);

            ColorFast.Configure(path);
        }

        private static void DevPresentFlags(string dir)

        {

            Func<string, bool> has = n => System.IO.File.Exists(System.IO.Path.Combine(dir, n));

            if (has("present-keepalive")) { WindowGhost.KeepPresent = true; Lg.I("[첫 판 FPS] present-keepalive 파일이 있어 멈춘 동안 화면 다시 내보내기 켬"); }

            if (has("present-flip")) { WindowGhost.PresentMode = 0; Lg.I("[첫 판 FPS] present-flip 파일이 있어 보통 Present(0,0) 로 내보냄"); }

            if (has("present-screen-check")) { WindowGhost.ScreenCheck = true; Lg.I("[첫 판 FPS] present-screen-check 파일이 있어 멈춘 동안 화면을 비교함"); }

            if (has("beat-verify")) { BeatFix.Verify = true; Lg.I("[박자 알림 검증] beat-verify 파일이 있어 건너뛴 타일을 가끔 원래대로 불러 봄"); }

            if (has("time-probe")) { Hitch.TimeProbeOn = true;

#if DEV || AUTOTEST

TimeProbe.Install(new HarmonyLib.Harmony("StutterFix.timeprobe"));

#endif

 }

            if (has("alloc-probe")) { Hitch.AllocProbeOn = true;

#if DEV || AUTOTEST

AllocProbe.Install(new HarmonyLib.Harmony("StutterFix.allocprobe"));

#endif

 }

#if DEV || AUTOTEST

            if (has("matprobe")) { MatProbe.Install(new HarmonyLib.Harmony("StutterFix.matprobe")); Lg.I("[재질 만들기] matprobe 파일이 있어 곡 중 재질 만들기를 잼"); }

#endif

            if (has("late-verify")) { MoveApply.VerifyLate = true; Lg.I("[장식 이동] late-verify 파일이 있어 LateUpdate 에 맡긴 장식을 32개 중 1개 대조"); }

            if (has("pairxy-off")) { DecoAnim.PairXY = false; Lg.I("[장식 애니메이션] pairxy-off 파일이 있어 위치 X·Y 합치기 끔"); }

            if (has("rotscale-off")) { MoveApply.DeferRotScale = false; Lg.I("[장식 이동] rotscale-off 파일이 있어 회전·크기 맡기기 끔"); }

            if (has("lazysprite-off")) { LazySprite.Enabled = false; Lg.I("[투명 장식] lazysprite-off 파일이 있어 이미지 미루기 끔"); }

            if (has("floorlate-off")) { FloorLateFix.Enabled = false; Lg.I("[타일 LateUpdate] floorlate-off 파일이 있어 위치·크기 읽기를 원래대로 함"); }

            if (has("tc-no-glow")) { TileCull.CullGlow = false; Lg.I("[화면 밖 타일] tc-no-glow 파일이 있어 타일 발광은 끄지 않음"); }

            if (has("tc-old-pin")) { TileCull.PinOnScript = true; Lg.I("[화면 밖 타일] tc-old-pin 파일이 있어 타일 스크립트가 돌면 예전처럼 관리에서 뺌"); }

            if (has("fastopa-off")) { global::StutterFix.FloorAnim.FastOpa = false; Lg.I("[타일 이동] fastopa-off 파일이 있어 불투명도 전용 빠른 경로를 끔"); }

            if (has("deco-split-probe")) { FastMove.Probe = true; Lg.I("[장식 이동 쪼개 보기] deco-split-probe 파일이 있어 큰 효과를 단계별로 잼"); }

            if (has("tilecull-verify.txt")) { TileCull.Verify = true; TileCull.VerifyInstall(); Lg.I("[화면 밖 타일 검증] tilecull-verify.txt 파일이 있어 그리기마다 검사함"); }

            if (has("tilecull-min.txt")) { try { TileCull.MinFloors = int.Parse(System.IO.File.ReadAllText(System.IO.Path.Combine(dir, "tilecull-min.txt")).Trim()); Lg.I("[화면 밖 타일] 최소 타일 수 " + TileCull.MinFloors); } catch { } }

            if (has("ffx-verify.txt")) { FfxReuse.Verify = true; Lg.I("[효과 재사용 검증] ffx-verify.txt 파일이 있어 효과 붙이기마다 원래 방식과 비교함"); }

#if DEV || AUTOTEST

            if (has("alloc-phase")) { PhaseWatch.AllocPhases = true; Lg.I("[할당 단계] alloc-phase 파일이 있어 곡 중 단계별 힙 증가를 잼"); }

#endif

            if (has("freeze-test")) { PresentWatch.FreezeTest = true; Lg.I("[첫 판 FPS 시험] freeze-test 파일이 있어 곡 중 6초 멈춤 시험을 함"); }

            try { var gm = System.IO.Path.Combine(dir, "gc-mode.txt"); if (System.IO.File.Exists(gm)) { GcControl.PauseMode = System.IO.File.ReadAllText(gm).Trim().ToLowerInvariant(); Lg.I("[GC] (시험) 곡 중 멈추는 방식: " + GcControl.PauseMode); } } catch { }

            // (시험) 곡 중 힙 한계를 낮춰 긴 곡의 "한계 뒤 조금씩 치우기" 를 빨리 재현 / 조각 치우기 방식

            try { var gl = System.IO.Path.Combine(dir, "gc-limit.txt"); if (System.IO.File.Exists(gl)) { GcControl.HardLimitMB = int.Parse(System.IO.File.ReadAllText(gl).Trim()); Lg.I("[GC] (시험) 곡 중 힙 한계 " + GcControl.HardLimitMB + "MB"); } } catch { }

            try { var gg = System.IO.Path.Combine(dir, "gc-garbage.txt"); if (System.IO.File.Exists(gg)) { GcControl.GarbageMBps = float.Parse(System.IO.File.ReadAllText(gg).Trim(), System.Globalization.CultureInfo.InvariantCulture); Lg.I("[GC] (시험) 곡 중 쓰레기 초당 " + GcControl.GarbageMBps + "MB 만듦"); } } catch { }

            try { var gs = System.IO.Path.Combine(dir, "gc-slice.txt"); if (System.IO.File.Exists(gs)) { GcControl.SliceStyle = System.IO.File.ReadAllText(gs).Trim().ToLowerInvariant(); Lg.I("[GC] (시험) 조각 치우기 방식: " + GcControl.SliceStyle); } } catch { }

        }



        // UMM에서 모드를 끄고 켤 때 불린다.

        // 예전에는 true 만 돌려주고 아무것도 안 해서, 꺼도 패치와 GC 멈춤이 그대로 살아 있었다.

        // 이제 끄면 다시 불러오기 때와 똑같이 전부 풀고, 켜면 다시 건다.

        private static bool justLoaded;   // UMM 은 Load 바로 뒤에 OnToggle(true) 를 부른다. 방금 다 한 일이라 한 번은 건너뛴다

        private static bool OnToggle(UnityModManager.ModEntry modEntry, bool value)

        {
            bool again = value && justLoaded; justLoaded = false;
#if AUTOTEST
            if (again && System.IO.File.Exists(System.IO.Path.Combine(modEntry.Path, "toggle-full.txt"))) again = false;
#endif
            if (again) return true;
#if AUTOTEST
            if (!value && !FfxReuse.CanUninstallSplit()) return false;
            if (!value) ScriptPath.Stop();
            if (!value) EngineKnob.Stop();
            if (!value) PresentPath.Stop();
#endif
#if DEV || AUTOTEST
            if (!value) TileRender.Shutdown();
#endif

            if (value) { Resilience.Init(); InstallBatched(); AfterInstall(modEntry.Path); } else UninstallAll();   // 시작할 때(Load)와 같은 순서

            // 모드를 끄면 게임 파일도 원래대로 돌려놓는다(다음 실행부터 원래 방식).

            // 다시 불러오기도 내부에서 끄기 -> 켜기를 거치므로 그때는 건드리지 않는다

            // (중간에 실패하면 legacy 줄이 빠진 채로 남았다).

            if (!reloading) BootConfig.Apply(value && Config.LegacyGfxJobs, value && Config.FlipModel == 1);

            if (!reloading && !value) { try { RestoreFullscreen(); } catch { } }   // 모드를 끄면 독점 전체 화면도 원래대로

            return true;

        }



        private static bool installed;



        // Steam 실행 옵션 -force-d3d12 / -force-gfx-jobs 가 28~40초 박자 끊김(60~80ms)의 원인이었다.

        // PerfView로 엔진 안쪽을 보니 끊긴 60ms 동안 게임 전체가 거의 쉬고 있었고(GPU도 대기),

        // VRAM이 8GB 한도에 걸려 600MB가 시스템 램으로 밀려난 상태였다. D3D12가 그것을 옮기는 동안 다 같이 멈춘다.

        // 옵션을 빼고 D3D11로 돌리자 그 구간 끊김이 사라졌다. 모드로는 고칠 수 없는 자리라 켜져 있으면 알린다.

        private static string launchWarning;



        internal static string LaunchWarning

        {

            get

            {

                if (launchWarning != null) return launchWarning;

                launchWarning = "";

                try

                {

                    string args = string.Join(" ", Environment.GetCommandLineArgs()).ToLowerInvariant();

                    var found = new List<string>();

                    // 문제였던 것은 D3D12 위의 native 그래픽 작업이다. legacy/split 은 따로 시험 중이라 경고하지 않는다.

                    if (args.Contains("-force-gfx-jobs native")) found.Add("-force-gfx-jobs native");

                    if (found.Count > 0)

                        launchWarning = "  ⚠ Steam 실행 옵션에 " + string.Join(", ", found.ToArray()) +

                                        " 가 있습니다. 곡 중 그래픽 메모리를 새로 잡다가 60~80ms씩 멈춥니다. 빼는 것을 권합니다.";

                }

                catch { }

                return launchWarning;

            }

        }



        // 2026-11-11~12: 다른 모드 라이브러리 JALib 은 켜질 때 스레드 풀에서 Harmony 내부(UpdateWrapper 등)를 패치하는데, 그 초기화(JAPatcher 정적 생성자)가
        // 가끔 예외로 끝난다(어제 코드로도 10번 중 4번: 이 모드의 변경 탓이 아님). 그러면 그 실행 내내 모든 모드의 Harmony.Patch 가 실패하고,
        // 이 모드는 그 순간 이후의 패치를 못 깐다. 시도해 본 것: 다시 시도(120번 모두 실패), JALib 기다리기(효과 없음),
        // Harmony 잠금을 잡고 먼저 다 깔기(이 모드는 항상 다 깔리지만 JALib 이 14번 중 13번 실패해서 버림). 지금은 알리기만 한다.
        // 설정 적용과 설치를 함께: 같은 함수에 거는 패치를 모아 한 번에 건다. 모아 걸기가 실패하면 모두 풀고 하나씩 건다(PatchBatch.cs)
        private static void InstallBatched()
        {
            bool ok;
#if AUTOTEST
            if (System.IO.File.Exists(System.IO.Path.Combine(Entry.Path, "patchbatch-off.txt"))) PatchBatch.Enabled = false;
            if (System.IO.File.Exists(System.IO.Path.Combine(Entry.Path, "patchturbo-off.txt"))) PatchTurbo.Enabled = false;
            if (System.IO.File.Exists(System.IO.Path.Combine(Entry.Path, "patchturbo-verify.txt"))) PatchTurbo.Verify = true;
#endif
            PatchBatch.Begin();
            try { ApplyConfig(); InstallAll(); } finally { ok = PatchBatch.End(); TypeNames.Forget(); }
            Lg.I("[패치 묶기] " + PatchBatch.Status + PatchTurbo.Status);
            if (!ok) { UninstallAll(); ApplyConfig(); InstallAll(); }
        }

        private static void InstallAll()
        {
            if (InstallAllOnce()) return;
            Lg.E("패치 설치가 중간에 실패해 일부 기능만 켜졌습니다. 다른 모드가 Harmony 를 깨뜨린 실행일 수 있습니다(로그의 harmony patch failed 참고). 게임을 껐다 켜 주세요.");
        }
        private static bool installFailed;
        private static bool InstallAllOnce()

        {

            if (installed) return true;
            HarmonyPageGuard.Hold();   // 패치를 걸고 풀기 전에 (Harmony 의 페이지 정리 버그로 꺼지지 않게)
            installFailed = false;

            installed = true;

            capacityApplied = false;   // 모드별 감시, 단계 표시 같은 늦은 설치도 다시 하게 한다

            elapsed = 0f;

            try

            {

                var harmony = new Harmony(Entry.Info.Id);

                SettingsWindow.InstallInputGuard(harmony);

                // 실제 수정 (두 버전 공통)

                PatchUnloadCallers(harmony);

                TextFix.Install(harmony);

                EffectScan.Install(harmony);   // 효과 나누기가 이 패치를 통해 돈다

                RecolorSplit.Install(harmony);

                RecolorDefer.Install(harmony);

                ZeroTween.Install(harmony);
                DecoDetach.Install(harmony);

                InstantMove.Install(harmony);

                MoveProf.Install(harmony);

                FastMove.Install(harmony);
                SameSet.Install(harmony);

                if(TagIndex.Enabled)OptimizationModules.Install(TagIndexModule.Instance);

                if(MapProfiles.Enabled)OptimizationModules.Install(MapProfilesModule.Instance);

                if(HitchHeatmap.Enabled)OptimizationModules.Install(HitchHeatmapModule.Instance);

                if(FrameQueueDelay.Enabled)OptimizationModules.Install(FrameQueueDelay.Instance);

                Try(MaterialPropertyIds.Warm);

                Precheck.Install(harmony);

                DecoAnim.Install(harmony);

                FloorAnim.Install(harmony);   // 길이 있는 타일 이동 애니메이션을 모드가 직접 (FloorAnim.cs)

                LowEnd.Install(harmony);

                ParticleFix.Install(harmony);

                LeakGuard.Install(harmony);

                LoadFix.Install(harmony);

                LoadFix.InstallDoubleReset(harmony);

                LoadFix.InstallRetryColliders(harmony);

                LoadFix.InstallTextureDict(harmony);

                MaskCacheFix.Enabled = Config.LoadBMaskCacheFast;
                MaskCacheFix.Install(harmony);

                FastJson.TitleScan = Config.LoadBTitleScan;
                FastJson.Install(harmony);

                DecodeFix.Install(harmony);

                ParallelDecode.Install(harmony);

                DecoBatch.Install(harmony);
                Try(() => UndoCopySkip.Install(harmony)); Try(() => UndoShare.Install(harmony)); Try(() => HelpMenuFix.Install(harmony)); Try(() => { SetupCfpFix.PathMemo = Config.LoadBSetupPathMemo; SetupCfpFix.Install(harmony); });
                Try(ConfigureLoadW);
                Try(() => DecoLoadBlend.Install(harmony));
#if AUTOTEST
                Try(() => DecoLoadAudit.Install(harmony));
#endif

                HitTextFade.Install(harmony);
                Try(() => HitTextPool.Install(harmony));
#if AUTOTEST
                Try(() => HitTextPoolAudit.Install(harmony));
#endif

                HitMeterFade.Install(harmony); HitMeterNap.Install(harmony);

                HitMeterShaderAlpha.Enabled = Config.HitMeterShaderAlpha;


                PlayTweaks.Install(harmony);

                TexCompress.Install(harmony);

                HalfRender.Install(harmony);



#if DEV || AUTOTEST

RenderVerify.Install(harmony);

#endif



                FrameParts.Install(harmony);



#if DEV || AUTOTEST

UiProf.Install(harmony);

#endif



                MoveApply.Install(harmony);

                TightLate.Install(harmony);

                Dormancy.Install(harmony);

                ImagePrefetch.Install(harmony);
                Compat.InstallQuartzPreloadGuard();
                Foreign.PreferOurs = Config.PreferOurs; Foreign.RestOverlaps();
                ImageOffload.Configure(Config.ImageOffload && !Resilience.SafeMode);

#if DEV || AUTOTEST

                DecoDiag.Install(harmony);

#endif

                FastBlend.Install(harmony);

                HoldFix.Install(harmony);

                HitboxQuery.Install(harmony);
#if AUTOTEST

                DisplayPace.Install(harmony);

#else

                if (Config.DisplayPace) DisplayPace.Install(harmony);

#endif

                InvisibleSkip.Install(harmony);

                QuartzTitleFix.Install(harmony);

                TweenFix.Install(harmony);

                SceneReset.Install(harmony);

                TransitionFix.Install(harmony);

                Try(() => ExitFix.Install(harmony));   // 편집으로 나가기 멈춤 (ExitFix.cs)
                Try(() => BoxLater.Install(harmony));   // 편집기 클릭 상자 켜는 때 (BoxLater.cs)
                Try(() => LoadAAPlay.Install(harmony));

                Try(() => { FfxReuse.Install(harmony); FfxReuse.InstallMakeLevel(harmony); FfxReuse.InstallTrack(harmony); });   // 효과 컴포넌트 다시 쓰기 (FfxReuse.cs)
                Try(() => MoveDecoPreDecode.Install(harmony));

                GcControl.Install();

                SettingsWindow.Create();

                RestartAdvisor.Init();

                RestartAdvisor.StartReopen();

                PerfOverlay.Create();

                Try(() => PerfOverlay.Install(harmony));

                Try(() => FloorMatReset.Install(harmony));   // 타일 재질 되돌리기 (FloorMatReset.cs)
                Try(() => WindowGhost.Install(harmony));   // 긴 전환 중 윈도우 멈춘 창 판정 막기 자리 더하기

                Try(() => BigLevel.Install(harmony));   // 타일이 아주 많은 맵 불러오기 (BigLevel.cs)

                Try(() => AllocFix.Install(harmony));   // 곡 중 쓰레기 줄이기 (AllocFix.cs)

                Try(() => ThumbCam.Install(harmony));   // 아무도 안 보는 썸네일 카메라 끄기 (ThumbCam.cs)

                Try(() => TileCull.Install(harmony, Entry.Path));

                Try(() => FloorLateFix.Install(harmony));   // 화면 밖 타일 끄기 (TileCull.cs)

                Try(() => BeatFix.Install(harmony));   // 박자 알림에서 아무것도 안 하는 타일 건너뛰기 (BeatFix.cs)

                Try(() => MatReuse.Install(harmony));   // 타일 머티리얼 누수 막기 (MatReuse.cs)

                Try(() => EditorPick.Install(harmony));   // 큰 맵 편집 화면 클릭 끊김 (EditorPick.cs)

                Try(() => FilterIdentity.Install(harmony));

                Try(() => PrepLean.Install(harmony));   // 재생 준비에서 쓰이지 않는 목록·표를 만들지 않음 (PrepLean.cs)
                Try(() => FfxSort.Install(harmony));   // 재생 준비 끝의 효과 정렬을 빠르게 (FfxSort)
                Try(() => ControllerLookup.Install(harmony));   // 장면 전환 때 지워진 컨트롤러를 타일마다 장면 전체에서 찾지 않게 (ControllerLookup)
                Try(() => FloorEvents.Install(harmony));   // 편집기에서 타일을 고를 때 이벤트를 종류마다 다시 훑지 않기 (FloorEvents.cs)
                Try(() => GlowReuse.Install(harmony));   // 타일 초기화 때 위 발광을 지우고 새로 만들지 않고 되돌려 쓰기 (GlowReuse.cs)
                Try(() => TileKeep.Install(harmony));   // 편집기 재생 때 안 바뀐 타일을 처음부터 다시 놓지 않기 (TileKeep.cs)
                Try(() => TileSheet.Install(harmony));   // 타일 재질 쓰기를 모아 다른 것만 (TileSheet.cs)
                Try(() => ScrubFix.Install(harmony));   // 곡 중간부터 재생: 지나간 효과를 한 번에 지우기 (ScrubFix.cs)
                Try(() => TypeCache.Install(harmony));
                Try(() => PrefabCheck.Install(harmony));
                Try(() => MoveImageOnce.Install(harmony));   // 장식 이동 이미지 같은 이름 다시 묻지 않기 (MoveImageOnce.cs)   // 장식 이미지 "prefab:" 문화권 비교 앞에 빠른 판정 (PrefabCheck.cs)
                Try(() => TilePrep.Install(harmony));   // 타일·필터 준비의 되풀이 (TilePrep.cs)
                Try(() => FontFeat.Install(harmony));   // 새 글자의 합자·자간 표 (FontFeat.cs)
                Try(EditorPanelLazy.Install);   // 편집기 이벤트 속성 패널을 처음 보일 때 만들기 (EditorPanelLazy.cs)
                Try(() => UiMaskRest.Install(harmony));     // 재생 중 꺼진 캔버스의 자르기 계산 쉬기 (UiMaskRest.cs)
                Try(() => EditPhysRest.Install(harmony));   // 편집 상태에서 2D 물리 시뮬레이션 쉬기 (EditPhysRest.cs)
                Try(() => DecoTrim.Install(harmony));   // 타일 모양 장식은 행성 부분 없이 복제 (DecoTrim.cs)
                FloorIds.Enabled = Config == null || Config.FloorIds;
                Try(() => FloorIds.Install(harmony));     // 타일 재질 값을 이름 대신 번호로 (FloorIds.cs)
                Try(() => ClearCheck.Install(harmony));   // 곡을 깨는 순간의 "모두 완벽" 확인 (ClearCheck.cs)
                Try(() => ShakeFast.Install(harmony));   // 화면 흔들기 시작 끊김 (ShakeFast.cs)
                Try(() => GameMemo.Install(harmony));   // 게임 읽기 전용 속성 기억 (GameMemo.cs)
                Try(GameMemo.InstallGuiGate);   // UMM 창이 닫혀 있을 때 GUILayout 준비 건너뛰기 (GameMemo.cs)   // 고급 필터 형식 찾기 기억 (TypeCache.cs)

                Try(() => ShapeReuse.Install(harmony));   // 움직이는 타일 모양 장식의 메시 다시 쓰기 (ShapeReuse.cs)
                Try(() => MeshWarm.Install(harmony));   // 색 바꾸기가 곡 중에 만들 타일 메시 미리 만들기 (MeshWarm.cs)

                Try(() => SoundWarm.Install(harmony));   // 곡 중에 처음 쓰는 효과음 미리 불러오기 (SoundWarm.cs)
                Try(() => JitWarm.Install(harmony));
                Try(() => TwoScale.Install(harmony));

                Try(() => RunLod.Install(harmony));   // 묶음 LOD: 재생 준비 때 한 번 모으기 (RunLod.cs)
                Try(HitSoundBatch.Install);

                if (Edition.Dev || MeasureBuild || AutoTestBuild) {

#if DEV || AUTOTEST

Try(() => ScriptProbe.Install(harmony));

#endif

}   // (진단) scriptprobe.txt 가 있으면 스크립트별 시간

                if (Edition.Dev && System.IO.File.Exists(System.IO.Path.Combine(Entry.Path, "floorprof.txt"))) {

#if DEV || AUTOTEST

Try(() => FloorProf.Install(harmony));

#endif

}   // (측정) floorprof.txt 가 있으면 타일 이동 안 DOTween 몫



#if AUTOTEST

                // 측정용 플레이어 빌드: startprobe-cold.txt 가 있으면 맵 열기·재생 시작 단계 시간 (자주 불리는 함수는 감싸지 않음)

                if (!Edition.Dev && (System.IO.File.Exists(System.IO.Path.Combine(Entry.Path, "startprobe-cold.txt")) || System.IO.File.Exists(System.IO.Path.Combine(Entry.Path, "startprobe-hot.txt")))) Try(() => StartProbe.Install(harmony));

#endif

                // 측정 (개발자용만)

                if (Edition.Dev)

                {



#if DEV || AUTOTEST

StartProbe.Install(harmony);

#endif





#if DEV || AUTOTEST

Try(() => FilterTrace.Install(harmony));

#endif





#if DEV || AUTOTEST

Try(() => MergeProbe.Install(harmony));

#endif





#if DEV || AUTOTEST

                    RenderWatch.Install(harmony);

#endif



#if DEV || AUTOTEST

RenderCallbackScan.Install(harmony);

#endif





#if DEV || AUTOTEST

FrameRateScreenWatch.Install(harmony);

#endif





#if DEV || AUTOTEST

ParticleTextWatch.Install(harmony);

#endif



                }

                GpuDecoPlayer.Configure();

                Try(JitWarm.Initialize);

                Lg.I("켜짐: 패치 설치 완료 (" + Edition.Name + ")");

            }

            catch (Exception ex)

            {

                Lg.E("harmony patch failed: " + ex);
                installFailed = true;

            }

            if (Edition.Dev && !installFailed) VerifyPatches();
            return !installFailed;

        }



        // ── 다시 불러오기가 엉뚱한 함수를 건 경우 ─────────────────────────

        // Harmony 는 걸어 둔 패치 함수를 "모듈 ID + 번호"로 기억했다가, 같은 원본을 다시 패치할 때 그 둘로 찾는다.

        // Ctrl+F5 로 코드가 바뀐 DLL을 불러오자, 새 TextFix.SetTextPrefix 자리가 RenderWatch.OnPreCull(Camera c)로

        // 풀렸다. 이전에 불러온 어셈블리의 같은 번호를 잡은 것이다. 그 결과 글자/애니메이션/색 패치가 전부 실패하고,

        // 엉뚱하게 이어진 패치가 매 프레임 끊김 기록을 새로 시작시켜 파티클 검색이 10만 번 돌았다.

        // 걸린 패치가 전부 지금 어셈블리의 함수인지 확인하고, 하나라도 아니면 전부 풀고 재시작을 요청한다.

        internal static string ReloadProblem = "";



        // 다시 불러오기가 왜 이전 DLL을 잡는지 보려고, 메모리에 올라온 이 모드의 사본과 모듈 ID를 남긴다.

        private static void LogLoadedCopies()

        {

            try

            {

                foreach (var a in AppDomain.CurrentDomain.GetAssemblies())

                {

                    string n = a.GetName().Name;

                    if (!n.StartsWith("StutterFix", StringComparison.Ordinal)) continue;

                    Lg.I("[사본] " + n + " 모듈 " + a.ManifestModule.Name + " ID " + a.ManifestModule.ModuleVersionId +

                        (a == typeof(Main).Assembly ? " (지금 것)" : ""));

                }

            }

            catch (Exception ex) { Lg.E("[사본] " + ex.Message); }

        }



        private static void VerifyPatches()

        {

            try

            {

                var mine = typeof(Main).Assembly;

                var ids = new HashSet<string>(HarmonyIds);

                int ok = 0;

                var bad = new List<string>();

                foreach (var original in Harmony.GetAllPatchedMethods())

                {

                    var info = Harmony.GetPatchInfo(original);

                    if (info == null) continue;

                    var all = new List<Patch>();

                    all.AddRange(info.Prefixes); all.AddRange(info.Postfixes);

                    all.AddRange(info.Transpilers); all.AddRange(info.Finalizers);

                    foreach (var p in all)

                    {

                        if (!ids.Contains(p.owner)) continue;

                        MethodInfo pm = null;

                        try { pm = p.PatchMethod; } catch { }

                        if (pm != null && pm.DeclaringType != null && pm.DeclaringType.Assembly == mine) ok++;

                        else if (bad.Count < 5) bad.Add(original.DeclaringType?.Name + "." + original.Name + " -> " +

                            (pm == null ? "?" : pm.DeclaringType?.Assembly.GetName().Name + ":" + pm.DeclaringType?.Name + "." + pm.Name));

                        else bad.Add("");

                    }

                }



                if (bad.Count == 0) { ReloadProblem = ""; return; }



                ReloadProblem = "다시 불러오기가 깨졌습니다 (패치 " + bad.Count + "개가 이전 DLL을 가리킴). 모드를 전부 껐습니다. 게임을 껐다 켜 주세요.";

                Lg.E(ReloadProblem + " 정상 " + ok + "개");

                foreach (var b in bad) if (b.Length > 0) Lg.E("  " + b);

                UninstallAll();

            }

            catch (Exception ex) { Lg.E("패치 확인 실패: " + ex.Message); }

        }



        // Resources.UnloadUnusedAssets 를 부르는 곳은 게임 전체에서 딱 세 군데다.

        // (IL 스캔으로 확인: scnGame.Awake, scnGame.LoadLevel, scnEditor.SwitchToEditMode)

        // 세 곳 모두 반환값을 바로 버리므로(call 다음 바이트가 pop) 건너뛰어도 로직에 영향이 없다.

        //

        // 특히 scnEditor.SwitchToEditMode 는 플레이를 멈추고 편집으로 돌아올 때마다 불린다.

        // 로그에서 이 호출 하나가 매번 120ms씩 화면을 세웠다(정리된 에셋은 1~2개뿐이었다).

        private static void PatchUnloadCallers(Harmony harmony)

        {

            var transpiler = new HarmonyMethod(typeof(Main), nameof(UnloadTranspiler));



            var targets = new[]

            {

                // scnGame.LoadLevel 은 뺐다(2.2.0): 에디터에서 맵을 새로 열 때 이전 맵의 머티리얼 인스턴스가 이 정리로만 풀리는데, 건너뛰면

                // 맵을 열 때마다 쌓였다(측정: 맵 A 뒤 4,781개 → 맵 B 뒤 11,601개 = 4,781 + 맵 B 의 6,820). 맵 열기는 어차피 몇 초 걸리는 순간이라 원래대로 둔다.

                new[] { "scnGame", "Awake" },

                new[] { "scnEditor", "SwitchToEditMode" },

            };



            foreach (var t in targets)

            {

                var type = TypeNames.Find(t[0]);

                if (type == null) continue;

                var m = AccessTools.Method(type, t[1]);

                if (m == null) continue;

                try

                {

                    harmony.Hook(m, transpiler: transpiler);

                    Lg.I("patched " + t[0] + "." + t[1]);

                }

                catch (Exception ex)

                {

                    Lg.E("patch failed " + t[0] + "." + t[1] + ": " + ex.Message);

                }

            }

            // scnGame.LoadLevel 은 목록에서 연 맵(게임 화면, 단일 장면 전환 직후)일 때만 건너뛴다(LoadBSkipGameLoadUnload).
            // 장면 전환(LoadSceneMode.Single)이 바로 앞에서 같은 정리를 이미 했고(로그 "Unloading 240 unused Assets"),
            // 이 요청은 맵을 다 만든 프레임 끝에 객체 136만 개를 훑으며 실행돼 Arche 445ms 였다(정리된 것 3개).
            // 편집기 경로(추가 장면)는 이전 맵 머티리얼이 이 정리로만 풀려서 그대로 둔다.
            try
            {
                var ll = AccessTools.Method(typeof(scnGame), "LoadLevel");
                if (ll != null) { harmony.Hook(ll, transpiler: new HarmonyMethod(typeof(Main), nameof(LoadLevelUnloadTranspiler))); Lg.I("patched scnGame.LoadLevel (목록 열기 에셋 정리)"); }
            }
            catch (Exception ex) { Lg.E("patch failed scnGame.LoadLevel: " + ex.Message); }

        }

        internal static int skippedLoadUnloads;
        static AccessTools.FieldRef<scnGame, int> gameStartFrame;

        public static IEnumerable<CodeInstruction> LoadLevelUnloadTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            var original = AccessTools.Method(typeof(Resources), nameof(Resources.UnloadUnusedAssets), new Type[0]);
            var replacement = AccessTools.Method(typeof(Main), nameof(MaybeUnloadAtLoadLevel));
            foreach (var ins in instructions)
            {
                if (ins.opcode == OpCodes.Call && ReferenceEquals(ins.operand, original)) ins.operand = replacement;
                yield return ins;
            }
        }

        public static AsyncOperation MaybeUnloadAtLoadLevel()
        {
            try
            {
                if (Config != null && Config.LoadBSkipGameLoadUnload && !ADOBase.isLevelEditor && scnEditor.instance == null
                    && UnityEngine.SceneManagement.SceneManager.sceneCount == 1 && scnGame.instance != null)
                {
                    if (gameStartFrame == null) gameStartFrame = AccessTools.FieldRefAccess<scnGame, int>("startFrame");
                    int age = Time.frameCount - gameStartFrame(scnGame.instance);
                    if (age >= 0 && age <= 10)
                    {
                        skippedLoadUnloads++;
                        Lg.I("[에셋 정리] 목록에서 연 맵: 장면 전환 정리 직후라 맵 열기 정리 건너뜀 (" + age + "프레임 뒤, " + skippedLoadUnloads + "번째)");
                        return null;   // 호출부(scnGame.LoadLevel)가 바로 버리는 값
                    }
                }
            }
            catch { }
            try
            {
                // 편집기: 새 편집기 장면(단일 장면 전환으로 새로 만들어진 scnEditor)의 첫 맵 열기. 장면 전환이 바로 앞에서 같은 정리를 했고
                // (Arche 게임 화면 -> 편집기 731ms, 107개), 이전 맵은 그 전환으로 이미 없어졌다. 이 정리는 객체 137만 개를 훑어 1018ms, 정리한 것 16개.
                // 같은 편집기에서 두 번째 맵부터는 이전 맵 머티리얼이 이 정리로만 풀리므로 원래대로 한다. (인스턴스 번호만 기억, 옛 편집기를 붙잡지 않음)
                if (EditorFirstOpenSkip && ADOBase.isLevelEditor && scnEditor.instance != null)
                {
                    int id = scnEditor.instance.GetInstanceID();
                    if (id != lastEditorUnloadId)
                    {
                        lastEditorUnloadId = id;
                        skippedLoadUnloads++;
                        Lg.I("[에셋 정리] 새 편집기의 첫 맵 열기: 장면 전환 정리 뒤라 맵 열기 정리 건너뜀 (" + skippedLoadUnloads + "번째)");
                        return null;   // 호출부(scnGame.LoadLevel)가 바로 버리는 값
                    }
                }
            }
            catch { }
            return Resources.UnloadUnusedAssets();
        }
        internal static bool EditorFirstOpenSkip = true;
        private static int lastEditorUnloadId;



        public static IEnumerable<CodeInstruction> UnloadTranspiler(IEnumerable<CodeInstruction> instructions)

        {

            var original = AccessTools.Method(typeof(Resources), nameof(Resources.UnloadUnusedAssets), new Type[0]);

            var replacement = AccessTools.Method(typeof(Main), nameof(MaybeUnloadUnusedAssets));



            foreach (var ins in instructions)

            {

                // 라벨과 예외 블록을 유지하려고 명령어를 새로 만들지 않고 피연산자만 바꾼다.

                if (ins.opcode == OpCodes.Call && ReferenceEquals(ins.operand, original))

                    ins.operand = replacement;

                yield return ins;

            }

        }



        public static AsyncOperation MaybeUnloadUnusedAssets()

        {

            if (Config != null && Config.SkipAssetUnload)

            {

                skippedUnloads++;

                return null;   // 호출부에서 바로 버리는 값이라 null이어도 안전하다

            }

            return Resources.UnloadUnusedAssets();

        }



        // ── 게임을 켠 채로 다시 불러오기 ──────────────────────────────

        // 고칠 때마다 게임을 껐다 켜고 맵을 다시 여는 것이 너무 느렸다.

        // UMM은 모드가 OnUnload 를 주면 새 DLL을 다시 불러올 수 있다.

        // 단, 내려가면서 게임에 걸어 둔 것을 전부 되돌려야 한다. 안 그러면 옛 코드가 계속 돈다.

        //   - Harmony 패치 (이 모드가 쓰는 ID 전부. ID 없이 UnpatchAll 하면 남의 모드까지 지운다)

        //   - GC 멈춤 상태, 씬/카메라 이벤트, PlayerLoop 표시, 다른 모드 갱신 함수 감싸기

        private static readonly string[] HarmonyIds =

        {

            "StutterFix", "StutterFix.GcControl", "StutterFix.AllocScan", "StutterFix.SlowScan", "StutterFix.Profiler",

            "StutterFix.matprobe", "StutterFix.fuseprobe", "StutterFix.cpubreak",
            "StutterFix.ImageOffload", Compat.QuartzPreloadId, HiddenHit.Id, BlurLean.Id, FilterLean.Id, BarCut.Id,

        };



        private static bool Unload(UnityModManager.ModEntry modEntry)

        {
            if (!FfxReuse.CanUninstallSplit()) return false;

            Lg.I("내리는 중 (다시 불러오기)"); SettingsStore.Uninstall();

            UninstallAll();
            Lg.Stop();

            return true;

        }



#if AUTOTEST
        internal static bool UninstallForBaseline()
        {
            if (!FfxReuse.CanUninstallSplit()) return false;
            UninstallAll();
            SystemMonitor.Keep = true;
            SystemMonitor.Start();
            return true;
        }
#endif

        private static void UninstallAll()

        {

            if (installed) { HarmonyPageGuard.Hold(); PatchTurbo.On(); }   // 끄는 것은 PatchBatch.UnpatchAll
            // Restore before the shared best-effort cleanup or any Harmony removal.
            // A failed native reclaim must keep its use guards installed.
            ImageOffload.Shutdown();

            if (!installed) return;
            HarmonyPageGuard.Hold();
            installed = false;

            Try(BeatFix.Shutdown);
            Try(DecoBatch.Stop);
            Try(DecoTrim.FillAll);
            Try(FloorBatch.DropTrim);

            EndDisplayTransition();

            Try(GpuDecoPlayer.Shutdown);
            Try(RunLod.Unload);

#if DEV || AUTOTEST
            Try(LoadTl.Uninstall);
#endif
#if AUTOTEST

            Try(DecoLoadAudit.Stop);
            Try(FloorLoadAudit.Stop);
            Try(LoadYProfile.Stop);
            Try(LightProbe.Uninstall);
            Try(ScriptPath.Stop);
            Try(GpuExactCensus.Stop);
            Try(EngineKnob.Stop);
            Try(PresentPath.Stop);

#endif
            FfxReuse.UninstallSplit(); try { FfxSort.ForgetLevel(); } catch { }
            MoveDecoPreDecode.Forget();
            Try(LoadAAPlay.Uninstall);

            Try(DirectDeco.Uninstall);
            Try(ExtTex.Unload);

#if DEV || AUTOTEST

            Try(DirectRenderer.Stop);
            Try(DrProbe.Stop);
            Try(FreeFpsProbe.Restore);

            Try(TileSim.Shutdown);

            Try(DecoBake.Shutdown);

            Try(DecoSim.Shutdown);

            Try(TileCost.Shutdown);
            Try(TileRender.Shutdown);
            Try(CamCensus.Unhook);

            Try(DecoGpu.Stop);

            Try(DecoRender.Stop);

            Try(FilterGpuProbe.Stop);
#if AUTOTEST
            Try(FilterChainProbe.Stop);
#endif

            Try(GpuHide.Stop);
            Try(DecoDetach.FinishReattach);
            Try(LogFile.Shutdown); Try(FlashSkip.Shutdown); Try(FrameTax.Shutdown); Try(SongWait.Shutdown); Try(UiRest.Shutdown); Try(GcMark.Shutdown); Try(GrabCut.Shutdown); Try(GrabSplit.Shutdown); Try(DrawJoin.Shutdown); Try(ScriptRest.Shutdown); Try(TileRest.Shutdown); Try(SpriteMaskRest.Shutdown);
            Try(TrackFloorBatch.Shutdown);
            Try(TileGhost.Shutdown);
            Try(ObjFloorBatch.Shutdown);
            Try(GameMemo.UninstallGuiGate);
            Try(PlayWorkers.Shutdown); Try(FinalView.Shutdown); Try(BgCamSkip.Shutdown);
            Try(MouseSkip.Shutdown);
            Try(GpuPriority.Restore);

            Try(Occlude.Stop);
            Try(ZCull.Stop);
            Try(FillCensus.Stop);
            Try(GpuSplit.Stop);

#if DEV || AUTOTEST

            Try(FrameCompare.Unload);

            Try(MatShare.Stop);

            Try(LiveDecoGate2.RestoreProfile);

            Try(LiveDeco.Stop);

#endif

            Try(GpuCensus.Stop);

            Try(OffscreenProbe.Stop);

            Try(DecoJobShadow.Stop);

            Try(UpdateCostProbe.Stop);

            Try(DecoBatchShadow.Stop);

            Try(GpuProbe.Stop);

            Try(ArcheGpuResearch.Stop);

            Try(FilterHalfProbe.Stop);

            Try(FilterHalfPerf.Stop);

#endif

            Try(FrameGen.Shutdown);

            Try(HitSoundBatch.Shutdown); Try(HitSoundBatch.ClearWarm);
            Try(HitTextPool.Unload);
#if AUTOTEST
            Try(HitTextPoolAudit.Unload);
#endif
            Try(HitTextFade.Unload);

            Try(HitMeterFade.Shutdown);

            Try(HitMeterShaderAlpha.Shutdown);


            Try(MemoryBudget.Reset);

            Try(NativeMotion.Reset);

            Try(OptimizationModules.Shutdown);

            Try(ThreadScheduling.Shutdown);

            Try(RenderThreadScheduling.Shutdown);

            Try(TagIndex.Shutdown);

            Try(UploadBudget.Restore);

            Try(Updater.Shutdown);

            Try(() => { AssetDiskCache.Stopping=true; AssetDiskCache.Store=null; });

            Try(ScreenEffects.Shutdown);

            Try(ShaderWarm.Shutdown);

            Try(FilterIdentity.Shutdown);

            Try(GcControl.Shutdown);

            Try(GameScreenButton.Remove);

            Try(LowEnd.Shutdown);

            Try(PhysicsPause.Shutdown);
            Try(BoxLater.Shut); Try(ExitFix.KeepForget); Try(EditPhysRest.Shutdown);

            Try(TileCull.Shutdown);

            Try(RecolorDefer.Shutdown);
            Try(FloorMatReset.Forget); Try(TileKeep.Forget); Try(TileSheet.Shut);

            Try(HalfRender.Shutdown);
            Try(TwoScale.Shutdown);
            Try(CutDraw.Shutdown);
            Try(BlurLean.Shutdown);
            Try(FilterFuse.Shutdown);
            Try(FilterLean.Shutdown);
            Try(BarCut.Shutdown);
            Try(FilterRest.Shutdown);

            Try(ParticleFix.Shutdown);

            Try(StuckReport.Stop); Try(Resilience.Shutdown);

            Try(Fsr.Shutdown);

#if DEV || AUTOTEST

            Try(RenderWatch.Shutdown);

            Try(PhaseWatch.Uninstall);

            Try(LoopProfiler.Shutdown);

            Try(AllocScan.Shutdown);

#endif

            Try(Profiler.Stop);

            Try(ModWatch.Shutdown);

#if DEV || AUTOTEST

            Try(SamplerWatch.Shutdown);

#endif

            // 곡 중에 내리면 원래 게임이 이미 끝냈을 일을 마저 한다: 밀린 효과·타일 색 조각 실행, 모드 애니메이션은 끝값으로(Kill(true) 와 같음)

            if (Hitch.Playing) Try(EffectBudget.FlushAll);

            Try(global::StutterFix.DecoAnim.FinishAll);

            Try(global::StutterFix.DecoEngine.Uninstall);

            Try(global::StutterFix.DecoAnim.BatchUninstall);

            Try(global::StutterFix.FloorAnim.FinishAll);

            Try(RestoreQueued);

            Try(EffectBudget.Reset);       // 색 나누기 대기열도 같이 비운다

            Try(FastJson.ForgetHandOff);
            Try(FastJson.StopPrefetch);
            Try(JitWarm.Shutdown);
            Try(AnimPool.Release);
#if AUTOTEST
            Try(StartProbe.ResetLoadB);
#endif
            Try(ImagePrefetch.StopEarly);
            Try(ImagePrefetch.Stop);       // 이미지 작업 스레드와 풀어 둔 메모리
            Try(ImagePrefetch.BgStop);     // 뒤에서 BC7 캐시 만드는 스레드

#if DEV || AUTOTEST

            Try(TightSpriteProbe.Stop);
            Try(SpriteDiscardResearch.Stop);
            Try(SpriteChannelResearch.Stop);
            Try(CpuWindowProbe.Stop);
            Try(LeafProbe.Stop);
            Try(DecoBake.StopClockMemo);
            Try(DecoBake.StopClockCohorts);

#endif

            Try(() => SystemMonitor.Keep = false);

            Try(DisplayPace.Uninstall);

            Try(() => EnginePatch.MaskGrow(false));

            Try(() => EnginePatch.WaitSkip(false));

            Try(EnginePatch.DisableTurbo);

            Try(FastBlend.Uninstall);      // 바꿔 끼운 블렌드 장식 재질을 원래대로

#if DEV || AUTOTEST

            Try(HiddenDecoSynergy.Reset);

#endif

            Try(InvisibleSkip.Uninstall);   // 그리기에서 뺀 투명 장식을 되돌린다

            Try(SettingsWindow.Destroy);

            Try(global::StutterFix.MeshWarm.Release);   // 미리 만들기용 숨긴 물체

            Try(PerfOverlay.Destroy);



#if DEV || AUTOTEST

Try(ParticleTextWatch.Shutdown);

#endif





#if DEV || AUTOTEST

Try(RenderCallbackScan.Shutdown);

#endif



#if DEV || AUTOTEST

            Try(SlowScan.Shutdown);

#endif

#if DEV || AUTOTEST

            Try(WasteProbe.Off);

            Try(PatchHot.Off);

#endif

            Try(WindowGhost.StopWatch);
            Try(LoadWSetupFast.Uninstall);
            Try(LoadWBlendLazy.Uninstall);
            Try(DecoMeshMat.Uninstall);
            Try(EditorPanelLazy.Uninstall);
#if AUTOTEST
            EditorPanelLazyDump.Reset();
#endif

#if AUTOTEST
            Try(SetupBench.Stop);
            Try(BlendBench.Stop);
#endif


            PatchBatch.UnpatchAll(HarmonyIds); Lg.I("[패치 묶기] " + PatchBatch.Status);
            // 패치를 풀었으니 "이미 설치함" 표시도 지운다. 남겨 두면 다시 켤 때 설치를 건너뛴다(2026-12-20: 255개가 안 돌아왔다).
            LowEnd.ForgetInstall(); UndoCopySkip.ForgetInstall(); UndoShare.ForgetInstall(); ImagePrefetch.ForgetInstall();



            Try(Compat.UninstallQuartzPreloadGuard);
            Try(Foreign.Uninstall);
            Try(TightLate.Uninstall);

            Try(PosFast.Uninstall);

            Try(ColorFast.Uninstall);



            Lg.I("꺼짐: 패치와 감시를 모두 풀었음");

        }



        private static void Try(Action a)

        {

            try { a(); }

            catch (Exception ex) { Lg.E("내리는 중 오류: " + ex.Message); }

        }



        internal static void RequestReload()

        {
            if (!FfxReuse.CanUninstallSplit()) return;

            try

            {

                var type = typeof(UnityModManager.ModEntry);

                var canReload = AccessTools.Property(type, "CanReload");

                if (canReload != null && !(bool)canReload.GetValue(Entry, null))

                    canReload.SetValue(Entry, true, null);



                var reload = AccessTools.Method(type, "Reload");

                if (reload == null) { Lg.E("UMM에 Reload가 없음"); return; }

                reloading = true;

                reload.Invoke(Entry, null);

            }

            catch (Exception ex)

            {

                Lg.E("다시 불러오기 실패: " + ex);

            }

            finally { reloading = false; }

        }



        private static bool reloading;



        internal static long UpdateTicks;   // (개발자용 측정) 이 모드 OnUpdate 에 쓴 시간

        internal static readonly long[] TickCost = new long[17];

        internal static readonly string[] TickName = { "GcControl", "RestartAdvisor", "EffectBudget", "RecolorSplit", "FastBlend", "MoveApply", "VramGuard", "ImagePrefetch", "RenderWatch(개발)", "ModWatch(개발)", "AllocScan(개발)", "AbTest(개발)", "LoopProfiler(개발)", "Profiler(개발)", "InvisibleSkip.DevTick(개발)", "BlendProbe(개발)", "그중 Hitch.Tick(GcControl 안, 개발자용 측정 대부분)" };

        private static void Tk(int i, ref long q) { long n = System.Diagnostics.Stopwatch.GetTimestamp(); TickCost[i] += n - q; q = n; }

        private static void OnUpdate(UnityModManager.ModEntry modEntry, float dt)

        {

            long t0 = System.Diagnostics.Stopwatch.GetTimestamp(); StuckReport.Beat();

            OnUpdateBody(modEntry, dt);

            UpdateTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;

        }



        private static void OnUpdateBody(UnityModManager.ModEntry modEntry, float dt)

        {
            bool all = Own.Due();   // 거짓이면 상태만 살피는 일은 쉰다(곡 중 4ms 간격, OwnLean.cs). 차례는 원래 그대로다
            if (all) { EditorPanelLazy.Tick(); PlayWorkers.Tick(); }
            DecoDetach.Pump(); BoxLater.Tick(); if (all) { EditPhysRest.Tick(); FfxReuse.PreparkTick(); FloorMatReset.IdleTick(); ExitFix.OpenShownTick(); ExtTex.Tick(); } TileRest.Tick(); ScriptRest.Tick(); if (all) { MeshWarm.GameTick(); LoadFix.FpWarmTick(); }
            LazySprite.DrainStep(); HitSoundBatch.LateResolve(); if (all) { Compat.PumpQuartzPreloadGuard(); Compat.WarmQuartzXPerfect(); Foreign.Tick(); }


            // Ctrl+F5: 게임을 켠 채로 새 DLL을 불러온다. 옛 코드는 여기서 바로 빠져나가야 한다.

            if (Edition.Dev && !SettingsWindow.EditingText && (Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl)) && Input.GetKeyDown(KeyCode.F5))

            {

                RequestReload();

                return;

            }



#if DEV || AUTOTEST

if (Edition.AutoTest && AutoTest.ReloadNow) { AutoTest.ReloadNow = false; RequestReload(); return; }

#endif





            #if AUTOTEST
            // 자동 시험의 'vanilla'(모드 해제 기준 측정): 해제돼 있어도 시험 단계만 계속 진행한다
            if (!installed && AutoTest.Vanilla) { AutoTest.Tick(); return; }
#endif
            if (!installed) return;   // 꺼져 있으면 아무 일도 하지 않는다




            long q = System.Diagnostics.Stopwatch.GetTimestamp();

            GcControl.Tick(dt); Tk(0, ref q); if (!all && !Hitch.Playing) all = true;   // 방금 곡이 끝났다

            if (all) RestartAdvisor.Tick(); if (Edition.AutoTest) {

#if DEV || AUTOTEST

AutoTest.Tick();

#endif

} if (all) SettingsStore.Tick(); if (all || Config.FrameGenOutside >= 2) FrameGen.Tick(); if (all || Config.TwoScale) TwoScale.Tick(); CutDraw.Tick(); if (all) { BlurLean.Tick(); FilterLean.Tick(); FilterFuse.Tick(); FilterRest.Tick(); BarCut.Tick(); PcTune.Tick(); ThreadScheduling.Tick(); RenderThreadScheduling.Tick(); } if(FrameQueueDelay.Enabled)FrameQueueDelay.Tick(); if (all) LowEnd.PriorityTick(); LowEnd.AutoTick(); if (all) { LowEnd.MenuCapTick(); Updater.Tick(); } TileCull.Tick(); HarmonyPageGuard.Hold(); if (all) { LeakGuard.Tick(); Resilience.Tick(); } if (all && Hitch.Settled && Time.realtimeSinceStartup > 30f) Compat.LogSharedPatches(); Tk(1, ref q);

#if DEV || AUTOTEST

            if (!GpuDecoPlayer.Product && DecoBake.Enabled) DecoBake.Tick();

#endif

            if (all) { FastJson.PrefetchTick(); JitWarm.Tick(); }
            AnimPool.Tick();
            TagIndex.Tick();
            GpuDecoPlayer.Tick();

            EffectBudget.Tick(); Tk(2, ref q);

            if (!TileCull.PaintsThisFrame) RecolorSplit.Tick(); Tk(3, ref q);

            FastBlend.Tick(); Tk(4, ref q);

            MoveApply.Tick(); Tk(5, ref q);

            if (all) VramGuard.Tick(); Tk(6, ref q);

            if (all) { ImagePrefetch.LogAfterLoad(); ImagePrefetch.TickEarly(); ImagePrefetch.BgTick(); GameScreenButton.Tick(); } Tk(7, ref q);



            if (Edition.Dev)

            {

#if DEV || AUTOTEST

                RenderWatch.Tick(dt); SlowScan.Tick(); Tk(8, ref q);

                ModWatch.Tick(dt); Tk(9, ref q);

                AllocScan.Tick(dt); Tk(10, ref q);

                AbTest.Tick(dt); Tk(11, ref q);

                LoopProfiler.Tick(dt); Tk(12, ref q);

                Profiler.Tick(dt); Tk(13, ref q);



                if (Input.GetKeyDown(KeyCode.F7)) LoopProfiler.Toggle();

                if (Input.GetKeyDown(KeyCode.F8)) AbTest.Toggle();

                if (Input.GetKeyDown(KeyCode.F9)) AllocScan.Toggle();

                if (Input.GetKeyDown(KeyCode.F6)) TextureCensus.Run();



#if DEV || AUTOTEST

BlendProbe.Tick();

#endif

 Tk(15, ref q);

                InvisibleSkip.DevTick(); Tk(14, ref q);

#endif

            }



            if (capacityApplied) return;



            // DOTween 초기화 이후에 적용해야 해서 잠시 기다린다.

            elapsed += dt;

            if (elapsed < 3f) return;

            ApplyCapacity();

        }



        internal static void ApplyCapacity()

        {

            capacityApplied = true;

#if DEV || AUTOTEST

            if (Edition.Dev)

            {

                ModWatch.Install();   // 다른 모드들이 다 올라온 뒤에 감싼다

                SamplerWatch.Install();

                PhaseWatch.Install();  // 끊긴 프레임의 범인을 단계 단위로 지목하려면 항상 켜져 있어야 한다

            }

            else if (MeasureBuild || System.IO.File.Exists(System.IO.Path.Combine(Entry.Path, "phasewatch")))

            {

                PhaseWatch.Install();  // 측정용 플레이어 빌드: 무거운 프레임의 엔진 단계를 곡 요약에 남긴다

            }

#endif

            try

            {

                DOTween.Init();

                DOTween.SetTweensCapacity(Config.TweenerCapacity, Config.SequenceCapacity);

                Lg.I($"tween capacity set to {Config.TweenerCapacity}/{Config.SequenceCapacity}");

            }

            catch (Exception ex)

            {

                Lg.E("failed to set tween capacity: " + ex.Message);

            }

        }



        // 설정 파일에 저장된 켜기/끄기를 각 기능에 반영한다.

        private static void ConfigureLoadW()
        {
            bool enabled = Config.LoadWSetupFast && !Resilience.SafeMode;
            var parts = LoadWSetupFast.Parts.None;
            if (enabled)
            {
                if (Config.LoadWSetupNames) parts |= LoadWSetupFast.Parts.Names;
                if (Config.LoadWSetupFileTimes) parts |= LoadWSetupFast.Parts.FileTimes;
                if (Config.LoadWSetupMaskDepth) parts |= LoadWSetupFast.Parts.MaskDepth;
                if (Config.LoadWSetupFilterList) parts |= LoadWSetupFast.Parts.Filters;
                if (Config.LoadWSetupBlendDisable) parts |= LoadWSetupFast.Parts.BlendDisable;
                if (Config.LoadWSetupBlendEnum) parts |= LoadWSetupFast.Parts.BlendEnum;
            }
            LoadWSetupFast.Configure(enabled && Config.LoadWSetupTags, enabled && Config.LoadWSetupSpriteHits, parts);
        }

        internal static void ApplyConfig()

        {
            Lg.Verbose = Edition.Dev || Edition.AutoTest || Config.VerboseLog;
            Foreign.Set(Config.PreferOurs);
            if (!Config.PreDecodeMoveDeco) MoveDecoPreDecode.Forget();

            if (Config.ShowOverlay) { Config.ShowOverlay = false; Config.OverlayMode = 1; }   // 예전 "모니터 켜짐" 은 아이콘으로

            if (Config.ImageAutoVer < 1) { if (Config.ImageMaxSide == 0) Config.ImageMaxSide = ImagePrefetch.Auto; Config.ImageAutoVer = 1; }   // 1.2.2: 기본을 자동으로
            // 설정 창에 없는 한도(예: 1536)가 남아 있으면 창에는 "2048" 로 보이면서 실제로는 더 흐리게 줄였다(2026-11-29 사용자 설정에서 발견,
            // 측정 판이 남긴 값으로 보임). 창에서 고를 수 있는 값이 아니면 자동으로 되돌린다.
            if (Config.ImageAutoVer < 2)
            {
                if (Config.ImageMaxSide > 0 && Config.ImageMaxSide != 4096 && Config.ImageMaxSide != 2048) Config.ImageMaxSide = ImagePrefetch.Auto;
                Config.ImageAutoVer = 2;
            }

            ApplyToggles();

        }



        // (실험, 설정 창에 없음) 앞서 준비하는 프레임 수. 0 이면 게임 값 그대로. 바꿨으면 모드를 내릴 때 되돌린다.

        private static int origQueued = -1;

        private static void ApplyQueued()

        {

            try

            {

                int want = Config.MaxQueuedFrames;

                if (want > 0)

                {

                    if (origQueued < 0) origQueued = QualitySettings.maxQueuedFrames;

                    if (QualitySettings.maxQueuedFrames != want) { QualitySettings.maxQueuedFrames = want; Lg.I("[화면 출력 실험] 앞서 준비하는 프레임 " + origQueued + " -> " + want); }

                }

                else if (origQueued >= 0) { QualitySettings.maxQueuedFrames = origQueued; origQueued = -1; }

            }

            catch (Exception ex) { Lg.I("[화면 출력 실험] 실패: " + ex.Message); }

        }

        private static void RestoreQueued() { if (origQueued >= 0) { QualitySettings.maxQueuedFrames = origQueued; origQueued = -1; } }

        // (실험 옵션, 설정 창 그래픽) 전체 화면일 때 독점 전체 화면(ExclusiveFullScreen). 창 모드면 건드리지 않는다.

        // 유니티는 끌 때 전체 화면 방식을 기억하므로, 모드가 바꿨다는 표시(ExpFsChanged)를 저장해 두고 옵션을 끄면 다음 실행에서도 전체 화면 창으로 되돌린다.

        private static bool displayPending,displayApplied;

        private static DisplayTransitionRunner displayRunner;

        private static FullScreenMode displayTarget,displayIssuedTarget,displayObserved;

        private static int displayFrame;

        private static float displaySince,displayStableSince;

        internal static string DescribeDisplay() => "mode="+Screen.fullScreenMode+" pending="+displayPending+" applied="+displayApplied+" window="+Screen.width+"x"+Screen.height;

        internal static void ApplyFullscreen()

        {

            bool want=Config.ExpFullscreen==1;

            if(want && Screen.fullScreen && (displayPending || Screen.fullScreenMode!=FullScreenMode.ExclusiveFullScreen))

                RequestDisplay(FullScreenMode.ExclusiveFullScreen);

            else if(!want) RestoreFullscreen();

            else if(Screen.fullScreenMode==FullScreenMode.ExclusiveFullScreen && !Config.ExpFsChanged) {

                Config.ExpFsChanged=true; try { Config.Save(Entry); } catch { }

            }

        }

        private static void RequestDisplay(FullScreenMode target)

        {

            if(displayPending) { displayTarget=target; return; }

            // SetResolution is asynchronous. Quiesce the worker and release all

            // backbuffer references BEFORE Unity starts its DXGI mode transition.

            FrameGen.BeginDisplayChange();

            displayPending=true;displayApplied=false;displayTarget=target;

            displaySince=Time.realtimeSinceStartup;

            var go=new GameObject("StutterFix.DisplayTransition") {hideFlags=HideFlags.HideAndDontSave};

            UnityEngine.Object.DontDestroyOnLoad(go);displayRunner=go.AddComponent<DisplayTransitionRunner>();

        }

        private static void EndDisplayTransition()

        {

            displayPending=displayApplied=false;FrameGen.EndDisplayChange();

            if(displayRunner!=null) {UnityEngine.Object.Destroy(displayRunner.gameObject);displayRunner=null;}

        }

        private sealed class DisplayTransitionRunner:MonoBehaviour

        {

            // A restore requested by OnToggle(false) must finish even when UMM

            // stops calling this disabled mod's OnUpdate. Unload removes us.

            private void Update() {TickFullscreen();}

        }

        private static void TickFullscreen()

        {

            if(!displayPending) return;

            try {

                float now=Time.realtimeSinceStartup;

                if(!displayApplied) {

                    if(!FrameGen.DisplayChangeReady) {

                        if(now-displaySince>5) {

                            Lg.I("[화면 출력] 생성 출력 해제 확인 시간 초과; 화면 전환 취소");

                            EndDisplayTransition();

                        }

                        return;

                    }

                    var r=Screen.currentResolution;

                    Lg.I("[화면 출력] 생성 출력 해제 확인; "+Screen.fullScreenMode+" -> "+displayTarget+" "+r.width+"x"+r.height);

                    displayIssuedTarget=displayTarget;

                    Screen.SetResolution(r.width,r.height,displayIssuedTarget,r.refreshRateRatio);

                    Config.ExpFsChanged=displayTarget==FullScreenMode.ExclusiveFullScreen;

                    try { Config.Save(Entry); } catch { }

                    displayApplied=true;displayFrame=Time.frameCount;displaySince=now;

                    displayObserved=Screen.fullScreenMode;displayStableSince=now;

                    return;

                }

                if(displayObserved!=Screen.fullScreenMode) {displayObserved=Screen.fullScreenMode;displayStableSince=now;}

                // Allow Unity's render thread/window mode hand-off to settle;

                // do not install a new Present connection in that same frame.

                if(Time.frameCount-displayFrame<8 || now-displayStableSince<.25f) return;

                if(displayObserved!=displayIssuedTarget && now-displaySince<1f) return;

                Lg.I("[화면 출력] 전환 완료: 요청="+displayIssuedTarget+" 실제="+displayObserved);

                if(displayTarget!=displayIssuedTarget) {displayApplied=false;displaySince=now;return;}

                EndDisplayTransition();

            } catch(Exception ex) {

                EndDisplayTransition();

                Lg.I("[화면 출력] 전환 실패: "+ex.Message);

            }

        }

        private static void RestoreFullscreen()

        {

            if(!Config.ExpFsChanged && !displayPending) return;

            if(Screen.fullScreenMode==FullScreenMode.ExclusiveFullScreen || displayPending)

                RequestDisplay(FullScreenMode.FullScreenWindow);

            else {Config.ExpFsChanged=false;try {Config.Save(Entry);}catch {}}

        }

        private static void ApplyExperimentalOptions()

        {

            if(Config==null)return;

            if(installed)GpuDecoPlayer.Configure();

            Func<string,bool,bool> effective=Resilience.Eff;

            MemoryBudget.Enabled=Config.GcDynamicBudget;

            UploadBudget.Configure(Config.AsyncUploadBudget);

            FastJsonParser.PoolStrings=Config.JsonStringPool;
            FastJsonParser.NumberCache=Config.JsonNumberPool;
            FastJson.Snapshot=Config.JsonSnapshot;
            FastJson.Prefetch=Config.LevelPrefetch;
            HelpMenuFix.Enabled=Config.EditorHelpMenuFast;

            DecoAnim.FastCompact=Config.DecoFastCompact;

            // 맵 하나의 결과가 1~3GB 라 3GB 로는 서로 밀어낸다(12-11: PLUM·DD 뒤 Windflower·HELLO 캐시 0장). 크기는 설정 창에서 고른다(4·8·16GB)
            AssetDiskCache.Configure(Config.AssetDiskCache,Math.Max(1,Config.ImageCacheGB)*1024,Config.AssetDiskCachePath);

            MoveApply.EpsilonSkip=effective("MoveEpsilon",Config.MoveEpsilon);

            NativeMotion.Configure(effective("NativeMotion",Config.NativeMotion),Config.NativeMotionArena,Config.NativeMotionPinArena);

            TagIndex.Configure(effective("TagIndex",Config.TagIndex),Config.TagIndexNativePlans);

            MapProfiles.Configure(effective("MapProfiles",Config.MapProfilesEnabled));

            ThreadScheduling.Configure(Config.ThreadSchedulingMode,Config.ThreadPerformanceCores,Config.ThreadAvoidLogicalZero);

            RenderThreadScheduling.Configure(Config.ThreadRenderScheduling,Config.ThreadSchedulingMode,Config.ThreadPerformanceCores,Config.ThreadAvoidLogicalZero);

            FrameQueueDelay.Enabled=effective("FrameQueueDelay",Config.FrameQueueDelay);

            HitchHeatmap.Enabled=effective("HitchHeatmap",Config.HitchHeatmap);

            PhysicsPause.Enabled=Config.PhysicsPause;if(!PhysicsPause.Enabled)PhysicsPause.SongEnded();

            ParticleFix.CatchupOffscreen=effective("ParticleCatchup",Config.ParticleCatchup);

            if(installed)

            {

                if(TagIndex.Enabled)OptimizationModules.Install(TagIndexModule.Instance);

                else OptimizationModules.Uninstall("tags");

                if(MapProfiles.Enabled)OptimizationModules.Install(MapProfilesModule.Instance);

                else OptimizationModules.Uninstall("profiles");

                if(HitchHeatmap.Enabled)OptimizationModules.Install(HitchHeatmapModule.Instance);

                else OptimizationModules.Uninstall("heatmap");

                if(FrameQueueDelay.Enabled)OptimizationModules.Install(FrameQueueDelay.Instance);

                else OptimizationModules.Uninstall("input-frame-delay");

            }

        }

#if DEV || AUTOTEST

        internal static string LifecycleFixture()

        {

            if(Hitch.Playing)throw new InvalidOperationException("Lifecycle fixture is menu-only");

            bool tagBefore=Config.TagIndex,nativeBefore=Config.NativeMotion;

            var method=AccessTools.Method(typeof(scnGame),"FinishCustomLevelLoading",new[]{typeof(int),typeof(bool)});

            int Owners(){int n=0;var info=Harmony.GetPatchInfo(method);if(info!=null)foreach(var owner in info.Owners)if(owner=="StutterFix.optimization.tags")n++;return n;}

            int expected=OptimizationModules.Count+(Owners()==0?1:0);

            try

            {

                Config.TagIndex=Config.NativeMotion=true;ApplyExperimentalOptions();

                if(OptimizationModules.Count!=expected||Owners()!=1)throw new Exception("Module install mismatch");

                OnToggle(Entry,false);

                if(OptimizationModules.Count!=0||Owners()!=0||NativeMotion.Enabled)throw new Exception("Module uninstall mismatch");

                OnToggle(Entry,true);

                if(OptimizationModules.Count!=expected||Owners()!=1||!NativeMotion.Enabled||!TagIndex.Enabled)throw new Exception("Module re-enable mismatch");

                return "checks=3 mismatch=0 owners=1/0/1 native_enabled=True/False/True";

            }

            finally

            {

                Config.TagIndex=tagBefore;Config.NativeMotion=nativeBefore;

                if(!installed)OnToggle(Entry,true);

                ApplyConfig();

            }

        }

#endif

        private static void ApplyToggles()

        {

            ApplyQueued();

            ApplyFullscreen();

            // 설정 값에 "이번 실행 동안 끔"(오류 자동 차단, 안전 모드)을 겹친다 (Resilience)

            Func<string, bool, bool> E = Resilience.Eff;

            bool low = !Resilience.Off("LowEnd");   // 저사양 그래픽 기능 묶음

            GcControl.Enabled = E("GcPause", Config.GcPause); GcControl.LoadHold = Config.LoadGcHold; GcControl.QuickClean = Config.GcQuickClean; LoadFix.EarlyToggle = Config.PlayCollidersEarly;

            ApplyExperimentalOptions();

            EffectBudget.Enabled = E("EffectSplit", Config.EffectSplit);

            RecolorSplit.Enabled = E("RecolorSplit", Config.RecolorSplit);

            RecolorDefer.Enabled = E("RecolorDefer", Config.RecolorDefer);
            TileCull.PaintAfter = Config.RecolorAfterCull;

            if (!RecolorDefer.Enabled) RecolorDefer.FlushAll();

            TweenFix.Enabled = E("TweenGuard", Config.TweenGuard);

            HitTextFade.Enabled = E("HitTextFade", Config.HitTextFade);
            HitTextPool.Configure(E("HitTextPoolReuse", Config.HitTextPoolReuse));

            HitMeterFade.Enabled = E("HitMeterFade", Config.HitMeterFade);

            HitMeterShaderAlpha.Enabled = E("HitMeterShaderAlpha", Config.HitMeterShaderAlpha);


            HitMeterFade.HitMeterDirectKill = E("HitMeterDirectKill", Config.HitMeterDirectKill);

            {

                var off = new HashSet<string>((Config.EffectsOff ?? "").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries));

                foreach (var k in PlayTweaks.Kinds) k.Off = off.Contains(k.Event);

                PlayTweaks.FiltersOff.Clear();

                foreach (var f in (Config.FiltersOff ?? "").Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries)) PlayTweaks.FiltersOff.Add(f);

                PlayTweaks.NoFx = Config.NoFx;

                PlayTweaks.AheadSec = Mathf.Clamp(Config.NoFxAheadSec, 0.3f, 10f);

                GameScreenButton.Enabled = Config.GameScreenButton;

                PlayTweaks.HideJudgeAll = Config.HideJudgeAll; PlayTweaks.HideJudgePerfect = Config.HideJudgePerfect; PlayTweaks.NoPlayZoom = Config.NoPlayZoom;

            }

            ZeroTween.Enabled = E("ZeroTween", Config.ZeroTween);

            ZeroTween.SkipUpdate = ZeroTween.Enabled;

            InstantMove.Enabled = E("InstantDirect", Config.InstantDirect);

            InstantMove.SkipSame = E("InstantDirect", Config.SkipSame);

            FastMove.Enabled = E("FastLoop", Config.FastLoop);

            Precheck.Enabled = E("Precheck", Config.Precheck); Precheck.ResetAll();   // 설정이 바뀌면 확인해 둔 것을 모두 버린다

            bool deco = E("DecoAnim", Config.DecoAnim);

            if (!deco && global::StutterFix.DecoAnim.Enabled) global::StutterFix.DecoAnim.FinishAll();   // 끄면 진행 중인 것은 끝값으로 (Kill(true) 와 같음)

            global::StutterFix.DecoAnim.Enabled = deco;

            bool floorAnim = E("FloorAnim", Config.FloorAnim);

            if (!floorAnim && global::StutterFix.FloorAnim.Enabled) global::StutterFix.FloorAnim.FinishAll();

            global::StutterFix.FloorAnim.Enabled = floorAnim;

            LowEnd.Priority = Config.LowPriority; LowEnd.PlayPriority = Config.PlayPriority; LowEnd.NoThrottle = Config.LowNoThrottle; LowEnd.HalfMsTimer = Config.TimerHalfMs; LowEnd.NoFft = Config.LowNoFft; LowEnd.RenderScalePct = low ? Mathf.Clamp(Config.LowRenderScale, 10, 100) : 100; LowEnd.SharpUpscale = Config.LowSharpUpscale; LowEnd.ImageCap = Config.LowImageCap; LowEnd.Sharpen = low && Config.LowSharpen; LowEnd.SharpenValue = Mathf.Clamp(Config.LowSharpenValue, 0.25f, 4f); HalfRender.Enabled = low && E("LowHalfRender", Config.LowHalfRender); LowEnd.AutoRes = low && Config.LowAutoRes; LowEnd.AutoTargetFps = Config.LowAutoFps; LowEnd.AutoMinPct = Mathf.Clamp(Config.LowAutoMin, 10, 100); LowEnd.MenuFps = Config.LowMenuFps; Fsr.Enabled = low && E("LowFsr", Config.LowFsr) && !Config.LowSharpUpscale;

            EffectBudget.BudgetMs = Config.LowSplit >= 2 ? 3f : Config.LowSplit == 1 ? 5f : 10f; EffectBudget.Smart = Config.LowSplit == 0;

            RecolorSplit.ChunkTiles = Config.LowSplit >= 2 ? 120 : Config.LowSplit == 1 ? 200 : 400;

            bool fsplit = low && E("LowFloorSplit", Config.LowFloorSplit);

            if (!fsplit && global::StutterFix.FloorAnim.Split) global::StutterFix.FloorAnim.Flush();

            global::StutterFix.FloorAnim.Split = fsplit;

            global::StutterFix.FloorAnim.SplitBudgetMs = Config.LowSplit >= 2 ? 1.5f : Config.LowSplit == 1 ? 2.5f : 4f;

            ScreenEffects.Apply();

            Fsr.Sharpness=Mathf.Clamp(Config.FxRcasSharpness,0,2);

            Fsr.Apply();

            LowEnd.Apply();

            MoveApply.Enabled = E("MoveFinish", Config.MoveFinish);

            ParticleFix.SkipIdle = E("SkipIdleParticles", Config.SkipIdleParticles); ParticleFix.PauseOffscreen = E("LowPauseParticles", Config.LowPauseParticles); LeakGuard.Enabled = E("LeakFix", Config.LeakFix); MatReuse.Enabled = LeakGuard.Enabled;

            bool lc = E("LoadCache", Config.LoadCache); LoadFix.CacheFileTimes = lc; LoadFix.SkipDoubleReset = lc; LoadFix.ReverseToggle = lc; LoadFix.RetryColliders = lc; LoadFix.FastTextureDict = lc; FastJson.Enabled = lc; DecodeFix.Enabled = lc; TransitionFix.KeepImages = TransitionFix.SkipRestartReset = lc; BigLevel.Enabled = lc; ExitFix.Enabled = lc; FfxReuse.Enabled = lc; AllocFix.Enabled = E("GcPause", Config.GcPause);
            if (installed) Try(ConfigureLoadW);

            TexCompress.OwnOption = E("ImagePrefetch", Config.LowCompressImages) && !Resilience.SafeMode;   // 안전 모드: 미리 풀기는 줄이기에만 쓰고 저사양 압축은 끈다

            MoveApply.LogicSkip = Dormancy.Enabled = E("DormantSkip", Config.DormantSkip);

            BeatFix.Enabled = Dormancy.Enabled; EditorPick.Enabled = Dormancy.Enabled;

            BeatFix.SetSkipNoChange(Config.BeatSkipNoChange);

            TextFix.SkipSameText = E("SkipSameText", Config.SkipSameText);

            TypeCache.Enabled = E("FilterTypeCache", Config.FilterTypeCache);
            ShakeFast.Enabled = E("ShakeFast", Config.ShakeFast);
            ClearCheck.Enabled = E("ClearCheck", Config.ClearCheck);

            FilterIdentity.Enabled = E("FilterIdentity", Config.FilterIdentity);

            global::StutterFix.MeshWarm.Enabled = E("MeshWarm", Config.MeshWarm);

            global::StutterFix.SoundWarm.Enabled = E("SoundWarm", Config.SoundWarm);
            global::StutterFix.JitWarm.PlayEnabled = E("JitWarmPlay", Config.JitWarmPlay);

            global::StutterFix.HitSoundBatch.Enabled = E("HitSoundBatch", Config.HitSoundBatch);

            ImagePrefetch.Enabled = E("ImagePrefetch", Config.ImagePrefetch);
            KeyIntern.Enabled = E("InternEventKeys", Config.InternEventKeys);
            UndoCopySkip.Enabled = E("UndoCopySkip", Config.UndoCopySkip);
            DecoBatch.Enabled = E("DecoBatch", Config.DecoBatch);
            DecoBatch.PipelineEnabled = E("DecoLoadPipeline", Config.DecoLoadPipeline);
            DecoLoadBlend.Enabled = E("DecoLoadBlend", Config.DecoLoadBlend);
            if (installed) ImageOffload.Configure(Config.ImageOffload && !Resilience.SafeMode);

            ShaderWarm.Enabled = E("ShaderWarm", Config.ShaderWarm);

            FastBlend.Enabled = E("FastBlend", Config.FastBlend);
            LoadWBlendLazy.Configure(E("LoadWBlendLazy", Config.LoadWBlendLazy));
            DecoMeshMat.Configure(!Resilience.SafeMode && !Resilience.Off("DecoMeshMat"));

            JitOpt.Apply(Config.JitInline);

            HoldFix.Enabled = Config.HoldSkip;

            HitboxQuery.Enabled = Config.HitboxQuerySkip;
            DisplayPace.Enabled = Config.DisplayPace;

            EnginePatch.MaskGrow(Config.EngineMaskGrow);

            EnginePatch.WaitSkip(Config.EngineWaitSkip);
            InvisibleSkip.Enabled = E("SkipInvisible", Config.SkipInvisible);
            DecoDetach.Enabled = E("GpuDecoDetach", Config.GpuDecoDetach);
#if DEV || AUTOTEST || GPUDECO
            DrawCollapsePolicy.Lean = Config.GpuDecoLean;
#endif
            DecoDetach.CpuEnabled = E("DecoDetachCpu", Config.DecoDetachCpu);
            FlashSkip.SetEnabled(E("SkipClearFlash", Config.SkipClearFlash));
            LogFile.SetEnabled(E("LogThread", Config.LogThread)); FrameTax.SetEnabled(E("FrameTax", Config.FrameTax)); SongWait.SetEnabled(E("SongWait", Config.SongWait)); UiRest.SetEnabled(E("UiRest", Config.UiRest)); GcMark.SetEnabled(E("GcMarkFast", Config.GcMarkFast)); DrawJoin.SetEnabled(E("DrawJoin", Config.DrawJoin)); GrabSplit.SetEnabled(E("GrabSplit", Config.GrabSplit)); GrabCut.SetEnabled(E("GrabCut", Config.GrabCut)); TileRest.SetEnabled(E("TileRest", Config.TileRest)); ScriptRest.SetEnabled(E("ScriptRest", Config.ScriptRest)); HiddenHit.Enabled = E("HiddenHit", Config.HiddenHit);
            ObjFloorBatch.SetEnabled(E("ObjFloorBatch", Config.ObjFloorBatch));
            TrackFloorBatch.SetEnabled(E("TrackFloorBatch", Config.TrackFloorBatch));
            TileGhost.SetEnabled(E("TileGhost", Config.TileGhost)); SpriteMaskRest.SetEnabled(E("SpriteMaskRest", Config.SpriteMaskRest));
            PlayWorkers.Enabled = E("PlayWorkers", Config.PlayWorkers); FinalView.Enabled = E("FinalView", Config.FinalView); BgCamSkip.SetEnabled(E("BgCamSkip", Config.BgCamSkip));
            MouseSkip.Enabled = E("MouseEventsSkip", Config.MouseEventsSkip);

            ThumbCam.Enabled = InvisibleSkip.Enabled; ThumbCam.Apply();

            TileCull.Enabled = InvisibleSkip.Enabled;

            InvisibleSkip.LazyMove = E("SkipInvisible", Config.LazyHidden);

            if (!InvisibleSkip.Enabled) InvisibleSkip.RestoreAll();

            else if (!InvisibleSkip.LazyMove) InvisibleSkip.ApplyAllLazy();

            ImagePrefetch.MaxSide = LowEnd.CombinedMaxSide(Config.ImageMaxSide);

        }



        private static void OnGUI(UnityModManager.ModEntry modEntry)

        {

            if (Edition.Dev) DevGUI(); else PlayerGUI();

        }



        // 플레이어용 UMM 화면: 소개와 설정 창 열기 버튼만. 설정은 따로 뜨는 창(SettingsWindow)에서 한다.

        private static void PlayerGUI()

        {

            GUILayout.Label("<b>Stutter Fix</b>  v" + Entry.Info.Version + "  ·  made by <b>naro</b> & <b>Claude</b>");

            GUILayout.Label(SettingsWindow.T("고사양 커스텀 맵에서 플레이 중 순간적으로 멈추는 현상과 맵 로딩 시간을 줄입니다. 연출과 판정은 바꾸지 않습니다.",

                "Reduces hitches during play and loading times on heavy custom levels. Visuals and judgement are unchanged."));

            if (LaunchWarning.Length > 0) GUILayout.Label(LaunchWarning);

            GUILayout.Space(8);

            WindowButton();

        }



        private static void WindowButton()

        {

            GUILayout.BeginHorizontal();

            if (GUILayout.Button(SettingsWindow.T("설정 창 열기", "Open settings"), GUILayout.Width(160), GUILayout.Height(30))) SettingsWindow.Toggle();

            GUILayout.Label(SettingsWindow.T("   게임 중 언제든 <b>" + Hotkey.Name(Config.WindowKey, Config.WindowMods) + "</b> 키로 열고 닫을 수 있습니다.",

                "   Press <b>" + Hotkey.Name(Config.WindowKey, Config.WindowMods) + "</b> at any time in game to open or close it."), GUILayout.Height(30));

            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();

            if (GUILayout.Button(SettingsWindow.T("문제 보고용 로그 만들기", "Create bug-report log"), GUILayout.Width(160), GUILayout.Height(30)))

            {

                if (LogExport.Export() != null) LogExport.Reveal();

            }

            string lr = LogExport.LastError.Length > 0 ? SettingsWindow.T("   만들지 못했습니다: ", "   Failed: ") + LogExport.LastError

                : LogExport.LastPath.Length > 0 ? SettingsWindow.T("   바탕화면에 만들었습니다: ", "   Saved to desktop: ") + System.IO.Path.GetFileName(LogExport.LastPath)

                : SettingsWindow.T("   끊김이나 오류가 있었다면 눌러서 생긴 zip 파일을 모드 디스코드 서버에 올리거나 <b>narooh</b> 에게 DM 으로 보내 주세요.", "   After a stutter or error, press it and post the zip file on the mod's Discord server or send it to <b>narooh</b> (DM).");

            GUILayout.Label(lr, GUILayout.Height(30));

            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();

            if (GUILayout.Button(SettingsWindow.T("디스코드 서버 열기", "Open Discord server"), GUILayout.Width(160), GUILayout.Height(30))) Application.OpenURL(SettingsWindow.DiscordUrl);

            GUILayout.Label(SettingsWindow.T("   버그 제보, 기능 아이디어, 질문: ", "   Bug reports, feature ideas, questions: ") + "discord.gg/csys9ZAeD6", GUILayout.Height(30));

            GUILayout.EndHorizontal();

        }



        private static void DevGUI()

        {

#if DEV || AUTOTEST

            GUILayout.Label("고사양 맵의 프레임 문제를 줄입니다. 효과가 측정된 기능만 들어 있습니다. (" + Edition.Name + ")");

            if (LaunchWarning.Length > 0) GUILayout.Label(LaunchWarning);

            if (ReloadProblem.Length > 0) GUILayout.Label("  ⚠ " + ReloadProblem);

            WindowButton();

            GUILayout.BeginHorizontal();

            if (GUILayout.Button("모드 다시 불러오기 (Ctrl+F5)", GUILayout.Width(220))) RequestReload();

            GUILayout.Label("  게임을 켠 채로 새로 빌드한 DLL을 적용합니다. 설정 슬라이더는 기본값으로 돌아갑니다.");

            GUILayout.EndHorizontal();



            GUILayout.Space(10);

            GUILayout.Label("── 그래픽 작업 분산 ──");

            bool legacy = GUILayout.Toggle(Config.LegacyGfxJobs, "  그리기 명령을 여러 스레드로 만든다 (legacy 그래픽 작업, 게임 재시작 후 적용)");

            if (legacy != Config.LegacyGfxJobs) { Config.LegacyGfxJobs = legacy; BootConfig.Apply(legacy, Config.FlipModel == 1); Config.Save(Entry); }

            GUILayout.Label("    " + (BootConfig.Status.Length > 0 ? BootConfig.Status : BootConfig.Describe()));

            GUILayout.Label("    측정: D3D11 프레임 140 -> 160, 곡 전체 끊김 150번대 -> 93번 (-force-gfx-jobs legacy 와 같은 효과)");

            bool fs = GUILayout.Toggle(Config.FrameStats, "  프레임 시간 통계를 켠다 (GPU 시간 측정, 게임 재시작 후 적용. 끄면 모니터의 CPU/GPU 시간·화면 대기 줄이 빈다)");

            if (fs != Config.FrameStats) { Config.FrameStats = fs; Config.Save(Entry); }

            GUILayout.Label("    조사 중: 판마다 곡 내내 화면 대기 1.7ms 가 붙는 상태(약 200 FPS)와 없는 상태(약 320 FPS)로 갈린다. 원래 게임은 이 통계가 꺼져 있다.");



            GUILayout.Space(10);

            GUILayout.Label("── 곡 중 GC 멈춤 (핵심) ──");

            GcControl.Enabled = GUILayout.Toggle(GcControl.Enabled, "  곡을 플레이하는 동안 GC를 멈춘다");

            GcControl.NoCollectDuringSong = GUILayout.Toggle(GcControl.NoCollectDuringSong,

                "  곡 중에는 아예 치우지 않고 쌓아두기만 한다 (권장)");

            GUILayout.Label("    측정: 평균 106 -> 124fps (A-B 125쌍)");

            GUILayout.Label("    " + GcControl.Status);

            GUILayout.BeginHorizontal();

            GUILayout.Label("한계 " + GcControl.HardLimitMB + "MB에서 한 번 정리", GUILayout.Width(200));

            GcControl.HardLimitMB = (int)GUILayout.HorizontalSlider(GcControl.HardLimitMB, 1000f, 12000f, GUILayout.Width(200));

            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();

            GUILayout.Label("곡 끝나고 " + GcControl.EndDelaySeconds.ToString("F0") + "초 뒤 정리", GUILayout.Width(200));

            GcControl.EndDelaySeconds = (int)GUILayout.HorizontalSlider(GcControl.EndDelaySeconds, 0f, 15f, GUILayout.Width(200));

            GUILayout.EndHorizontal();

            GUILayout.Label("    (완주 연출이 도는 중에 정리하면 연출이 끊깁니다)");



            GUILayout.Space(10);

            GUILayout.Label("── 끊김 기록 ──");

            Hitch.Enabled = GUILayout.Toggle(Hitch.Enabled, "  끊긴 프레임을 기록한다 (곡이 끝나면 정리해서 보여줌)");

            GUILayout.BeginHorizontal();

            GUILayout.Label("기준 " + (int)Hitch.ThresholdMs + "ms", GUILayout.Width(200));

            Hitch.ThresholdMs = (int)GUILayout.HorizontalSlider(Hitch.ThresholdMs, 8f, 100f, GUILayout.Width(200));

            GUILayout.EndHorizontal();

            GUILayout.Label("    " + Hitch.Summary);

            GUILayout.Label("    모드별 사용량: " + ModWatch.Summary);

            SlowScan.Enabled = GUILayout.Toggle(SlowScan.Enabled,

                "  끊길 때 어느 게임 함수가 느렸는지도 찍는다 (곡 시작이 4초 느려지고, 곡 중 5초마다 멈춥니다)");

            InvisibleSkip.PixelCompare = GUILayout.Toggle(InvisibleSkip.PixelCompare,

                "  20초마다 투명 장식을 빼고/넣고 화면을 두 번 그려 픽셀을 비교한다 (그때마다 200ms 멈추고, 시간으로 움직이는 필터가 한 번 튄다)");



            GUILayout.Space(10);

            GUILayout.Label("── 애니메이션 목록 재정렬 막기 (핵심) ──");

            TweenFix.Enabled = GUILayout.Toggle(TweenFix.Enabled,

                "  효과가 도는 동안 DOTween 목록을 건드리지 않는다  (지금까지 " + TweenFix.Guarded + "회)");

            GUILayout.Label("    측정: 한 프레임 435ms 중 382ms가 목록 재정렬 4981회였다");



            GUILayout.Space(10);

            GUILayout.Label("── 효과 몰림 나누기 ──");

            EffectBudget.Enabled = GUILayout.Toggle(EffectBudget.Enabled,

                "  한 프레임에 몰린 효과를 나눠서 시작한다");

            GUILayout.BeginHorizontal();

            GUILayout.Label("한 프레임에 " + (int)EffectBudget.BudgetMs + "ms까지", GUILayout.Width(200));

            EffectBudget.BudgetMs = (int)GUILayout.HorizontalSlider(EffectBudget.BudgetMs, 3f, 60f, GUILayout.Width(200));

            GUILayout.EndHorizontal();

            GUILayout.Label("    지금까지 " + EffectBudget.DeferredTotal + "개 미룸, 대기 " + EffectBudget.QueueLength + "개");

            RecolorSplit.Enabled = GUILayout.Toggle(RecolorSplit.Enabled,

                "  타일 색 바꾸기를 " + RecolorSplit.ChunkTiles + "칸씩 나눠 칠한다" + (RecolorSplit.Patched ? "" : " (적용 안 됨)"));

            GUILayout.Label("    지금까지 " + RecolorSplit.SplitEffects + "번 나눔, 타일 " + RecolorSplit.DeferredTiles + "칸 미룸, 순서 맞추려 먼저 칠함 " + RecolorSplit.FlushedForOrder + "번, 대기 " + RecolorSplit.Pending + "조각");

            ShaderWarm.Enabled = GUILayout.Toggle(ShaderWarm.Enabled, "  곡 시작 때 셰이더를 미리 준비한다 (" + ShaderWarm.Last + ")");

            Main.Config.FastBlend = FastBlend.Enabled = GUILayout.Toggle(FastBlend.Enabled, "  블렌드 장식을 화면 복사 없이 그린다 (지금 " + FastBlend.Count + "개)");



            GUILayout.Space(10);

            GUILayout.Label("── 글자 장식 ──");

            GUILayout.Label("    TextGenerator 재사용: 바꾼 자리 " + TextFix.Replaced + "곳, 지금까지 " + TextFix.Reused + "회 재사용");

            TextFix.SkipSameText = GUILayout.Toggle(TextFix.SkipSameText,

                "  같은 글자를 다시 넣으면 건너뛴다 (지금까지 " + TextFix.SkippedSameText + "회)");

            GUILayout.Label("    (PACL2 모드가 매 프레임 글자 장식 34개를 같은 내용으로 다시 넣습니다)");

            GUILayout.Label("    (원래는 초당 3891번 새로 만들어 96MB/s를 잡아먹던 자리)");



            GUILayout.Space(10);

            GUILayout.Label("── 맵 로딩 ──");

            Config.SkipAssetUnload = GUILayout.Toggle(Config.SkipAssetUnload,

                $"  로딩 시 에셋 정리 건너뛰기 (지금까지 {skippedUnloads}회)");

            ImagePrefetch.Enabled = GUILayout.Toggle(ImagePrefetch.Enabled, "  장식 이미지를 여러 코어에서 미리 푼다");

            GUILayout.Label("    " + ImagePrefetch.Last);



            GUILayout.Space(10);

            GUILayout.Label("── DOTween 용량 ──");

            GUILayout.BeginHorizontal();

            GUILayout.Label("Tweener", GUILayout.Width(80));

            Config.TweenerCapacity = IntField(Config.TweenerCapacity, 500, 500000);

            GUILayout.Label("Sequence", GUILayout.Width(80));

            Config.SequenceCapacity = IntField(Config.SequenceCapacity, 50, 200000);

            GUILayout.EndHorizontal();

            if (GUILayout.Button("지금 적용", GUILayout.Width(120))) ApplyCapacity();



            GUILayout.Space(10);

            GUILayout.Label("── 진단 도구 ──");

            GUILayout.Label("    F6: VRAM을 무엇이 쓰는지 센다 (편집 화면에서 맵을 연 상태로 누를 것)");

            GUILayout.Label("    " + TextureCensus.LastReport);

            GUILayout.Label("    F9: 누가 메모리를 잡는지 15초 추적 (곡 재생 중에 누를 것)");

            GUILayout.Label("    " + AllocScan.LastReport);

            GUILayout.Label("    F7: 엔진 단계 + 함수별 측정 20초,  F8: GC 기능 A-B 테스트");

            GUILayout.Label("    " + LoopProfiler.LastReport);

            GUILayout.Label("    A-B: " + AbTest.Summary);

#endif

        }



        private static int IntField(int value, int min, int max)

        {

            string text = GUILayout.TextField(value.ToString(), GUILayout.Width(90));

            int parsed;

            if (int.TryParse(text, out parsed)) value = Mathf.Clamp(parsed, min, max);

            return value;

        }



        private static void OnSaveGUI(UnityModManager.ModEntry modEntry)

        {

            Config.Save(modEntry);

        }

    }



    public class Settings : UnityModManager.ModSettings

    {

#if DEV || AUTOTEST

        // 연구 세션 명령으로만 켬. 저장 값만으로 패치를 설치하지 않는다.

        public bool ArcheGpuResearch = false;

#endif

        // 로그에서 확인된 최대치(19530 tweener / 12187 sequence)보다 넉넉하게 잡는다.

        public int TweenerCapacity = 40000;

        public int SequenceCapacity = 25000;

        public bool SkipAssetUnload = true;

        public bool BeatSkipNoChange = true;  // dontChangeMySprite인 빛난 타일의 빈 OnBeat 호출 제외 (결과 동일 검증됨; 고BPM 맵 +33~42%)

        public bool SkipIdleParticles = true;  // 파티클 장식이 매 프레임 같은 크기·속도를 다시 넣는 것 건너뛰기

        public bool LeakFix = true;            // 게임 메모리 누수 막기 (사용자 지정 FPS 화면 버퍼)

        public bool LoadCache = true;          // 맵 열기·재생 시작 때 이미지 파일 수정 시각을 한 프레임에 한 번만 읽기
        public bool PreDecodeMoveDeco = true;   // 장식 이동 효과 값 읽기를 맵 읽기 뒤 작업 스레드에서 미리(12-14 DD 효과 붙이기 3.67->3.02초, Arche 2.68->2.28초, 6맵 효과 비교 다름 0)
        public bool SplitFloorEffects = true;  // 효과가 128개 넘게 몰린 타일의 새 타일·장식 이동/타일 색 효과를 자식 오브젝트에 50개씩(12-14 Lost 열기 17.6->14.0초, DD 25.1->21.0초, 효과 비교 다름 0)

        public bool LegacyGfxJobs = true;   // boot.config 로 그래픽 작업 분산(legacy)을 켠다

        public bool NoGhosting = true;      // 이 게임에서만 "응답 없음" 고스트 창을 끈다 (첫 판 FPS 떨어짐 막기, WindowGhost.cs). 끄면 다음 실행부터

        public bool FrameStats = true;      // 프레임 시간 통계(FrameTimingManager, GPU 시간) 켜기. 원래 게임은 꺼져 있다. 시작할 때만 읽는다

        public int FlipModel = -1;         // 화면 출력 최신 방식(Flip, 실험): 1 켬, 0 끔, -1 아직 안 정함(처음에 지금 boot.config 상태를 따름)



        // 기능별 켜기/끄기 (플레이어용 설정 화면에서 바꾸고 저장된다)

        public bool CheckUpdates = true;    // 게임을 켜면 GitHub 에서 새 버전이 있는지 한 번 확인

        public bool VerboseLog = false;    // 자세한 진단 로그. 끄면 필수 줄만 남긴다
        public bool GcPause = true;

        public bool GcDynamicBudget = false;

        public bool MoveEpsilon = false;

        public bool NativeMotion = false;

        public bool NativeMotionArena = false;

        public bool NativeMotionPinArena = false;

        public bool DecoFastCompact = false;

        public bool TagIndex = false;

        public bool TagIndexNativePlans = false;

        public bool ParticleCatchup = false;

        public bool MapProfilesEnabled = false;

        public bool HitchHeatmap = false;

        public int ThreadSchedulingMode = 1;   // 기본 켬(우선순위): HELLO 전곡 30ms 초과 프레임 12·20개 -> 렌더 스레드와 함께 0·1개, Arche 11 -> 3개

        public bool ThreadRenderScheduling = true;

        public bool PlayPriority = true;   // 곡 중에만 게임 전체 우선순위 높음 (LowEnd.PriorityTick)

        public bool FrameQueueDelay = false;

        public bool ThreadPerformanceCores = false;

        public bool ThreadAvoidLogicalZero = false;

        public string MapProfilesPath = "";

        public bool AsyncUploadBudget = false;

        public bool JsonStringPool = true;
        public bool UndoCopySkip = true;      // 에디터 되돌리기 상태 저장에서 버려질 맵 복사 건너뛰기(타일 선택마다 맵 전체 복사)
        public bool InternEventKeys = true;   // 이벤트 사전 키를 글자 상수와 같은 문자열로(사전 조회가 글자 비교 없이 끝남)
        public bool JsonNumberPool = true;     // 같은 숫자 글자열의 TryParse·상자 다시 쓰기 (12-14 결과 같음)
        public bool DecoBatch = true;
        public bool DecoLoadBlend = false;     // 셰이더 찾기 재사용: 결과 같지만 Arche 시간 차이 없음(7.43/7.48초) -> 끔
        public bool DecoLoadPipeline = true;   // 장식 묶음 복제를 2048개씩 나눠 다음 묶음을 미리 요청(12-14 Arche 장식 8.21->7.44초, 10맵 장식 상태 해시 같음)

        public bool EditorHelpMenuFast = true;  // 편집기 들어갈 때 단축키 도움말 탭마다 하던 캔버스 강제 갱신을 마지막 한 번만(약 1.7초 줄임, 도움말 글자 폭이 1px 미만 다를 수 있음)
        public bool LevelPrefetch = true;      // 큰 로컬 맵의 읽기·JSON 해석·이벤트 준비를 맵을 열기 전에 시작
        public bool JsonSnapshot = false;      // JSON 해석 결과 디스크 캐시. 12-14 jsonbench: 읽기가 해석보다 느림(HELLO 209/127ms)·지문 두 번(Arche 1.15초씩)·64MB 넘는 맵은 만들다 실패 -> 끔

        public bool AssetDiskCache = true;  // 기본 켬(내장 드라이브 C: 의 LocalAppData). 두 번째 열기부터 Windflower 11.8 -> 9.7초, HELLO 12.9 -> 11.6초. 첫 열기는 +0.1~1.2초(쓰기). 빈 공간이 모자라면 저절로 꺼진다

        public int ImageCacheGB = 16;   // 이미지 저장 공간 최대 크기(설정 창: 4·8·16). 예전 AssetDiskCacheMB 는 압축이 켜져 있으면 무시되고 늘 16GB 였다
        public int AssetDiskCacheMB = 3072;   // 무거운 맵 하나(Windflower)가 1.6GB. 512MB 는 계속 밀어내서 적중 40%였다

        public string AssetDiskCachePath = "";

        public bool EffectSplit = true;

        public bool RecolorSplit = true;

        public bool RecolorDefer = true;    // 화면 밖 타일의 색 바꾸기 엔진 호출을 타일이 다시 켜질 때로 미룸. HELLO 12ms+ 프레임 102 -> 66~77, Arche 358 -> 288, 곡 끝 타일 상태 대조 차이 0

        public bool TweenGuard = true;

        public bool ZeroTween = true;       // 길이 0 인 즉시 이동을 애니메이션 없이 처리

        public bool SkipSameText = true;

        public bool PreferOurs = true;        // 다른 모드가 같은 게임 함수를 고쳐도 이 모드의 빠른 길을 끄지 않는다(Foreign.cs)
        public bool ImagePrefetch = true;
        public bool ImageOffload = true;
        public bool ImageOffloadAhead = false;   // 실험: 한동안(60초 넘게) 안 쓸 그림도 맡기고 쓰기 30초 전에 돌려받음, 맵을 열 때부터 한도를 넘는 맵에도
        public bool LoadROffload = true;     // 같은 PrepVfx 안에서 전역 기반 타입 검색을 공유. AUTOTEST 순서 대조 뒤 켠다.
        public bool LoadXOffloadPrepFast = true;
        public bool LoadRSceneRenderers = true; // 열기 끝에 배경 카메라와 타일 장식이 같은 Renderer 검색을 공유
        public bool LoadRObjCensus = true;    // 타일 장식 열거/집계 중 같은 셰이더 정보 재사용
        public bool LoadRDecoSetup = true;    // 초기 배치 판정에서 enum 문자열 변환 생략
        public bool LoadRPredict = true;      // 헤더 버퍼 재사용 및 BC7 캐시 유무/미달을 한 번에 확인
        public bool LoadREarlyDims = false;   // 기존 이미지 선행 작업의 헤더 결과를 파일 길이·수정 시각이 같을 때 재사용

        public bool ShaderWarm = true;

        public bool JitInline = true;       // JIT 공격적 인라인: 곡 전체 +2~5.6%

        public bool HoldSkip = true;        // 입력이 같으면 홀드 갱신 건너뛰기: Exit +4.7%, 값 대조 235만 번 다름 0

        public bool HitboxQuerySkip = true;  // 7세대부터 기본 켬. 히트박스 장식이 없을 때 공의 히트박스 물리 질의 건너뛰기(결과 같음)
        public bool PlayTurbo = false;        // 곡 중에만: 일시정지 공 카메라 끄기, 입력 없을 때 UI 이벤트·마우스 처리 건너뛰기, 장식 LateUpdate 같은 값 건너뛰기 등(turbo lite)
        public bool MouseEventsSkip = true;   // 곡 중 SendMouseEvents 단계를 뺀다(프레임당 0.04~0.13ms). MouseSkip.cs
        public bool PlayWorkers = true;      // 곡 중 엔진 작업 스레드를 줄임(코어 8개 이하). PlayWorkers.cs
        public bool FinalView = true;        // 완성된 그림을 화면에 붙이는 카메라 대신 그 사각형만 그림. FinalView.cs
        public bool BgCamSkip = true;        // 그릴 것이 없는 배경 카메라 두 대(Bgcamstatic·BGcam)를 끄고 지우기만 대신 함. BgCamSkip.cs
        public bool ObjFloorBatch = true;     // 타일 모양 오브젝트 장식(같은 메시·같은 상수)을 운반 렌더러 하나로 그리기(2026-12-09, Lost 41~62초 5.2ms 중 약 3ms). ObjFloorBatch.cs
        public bool BarCut = true;           // 검은 띠가 덮을 자리는 처음부터 그리지 않음. 화면은 그대로
        public bool FilterRest = true;       // 켜져 있지만 화면을 바꾸지 않는 필터(세기 0 등)를 그리는 동안 쉬게 함. 화면은 그대로
        public bool FilterFuse = true;       // 연달아 놓인 화면 필터를 셰이더 하나로 이어 그림. 화면은 그대로
        public bool FilterLean = true;       // 무거운 화면 필터의 픽셀 셰이더를 같은 결과의 가벼운 것으로 바꿈(SuperComputer, BlurHole). 화면은 그대로
        public bool BlurLean = true;         // 움직임 흐림 필터에서 결과에 영향 없는 깊이 읽기를 뺌(깊이 그림이 비어 있음을 확인한 프레임만). 화면은 그대로. BlurLean.cs
        public bool CutDraw = true;          // 필요한 칸만 그리기: 스프라이트의 투명한 자리를 GPU 가 칠하지 않게(2026-12-22). GPU 가 한계일 때만. 화면은 그대로. docs/cut-draw-20261222.md
        public bool TileGhost = true;        // 안 보이는 타일(투명도 0)과 꺼진 발광(알파 0)의 그리기 빼기(2026-12-22). 화면은 그대로
        public bool TrackFloorBatch = false;  // 트랙 타일과 topGlow를 원래 순서로 묶기. 게임 안 threshold 0 검증 전 기본 끔.
        public bool HiddenHit = true;   // Quartz 가 숨기는 판정 글자는 만들지 않는다. HiddenHit.cs
        public bool SpriteMaskRest = true;   // 아무도 확인하지 않는 마스크 장식을 그리지 않음(2026-12-25). 화면은 그대로. SpriteMaskRest.cs
        public bool ScriptRest = true;   // 할 일이 없는 스크립트(섞기 효과, 파티클 장식, 옛 GUI)를 엔진이 매 프레임 부르지 않게. ScriptRest.cs
        public bool TileRest = true;   // 보이는 타일의 Update/LateUpdate 를 엔진 대신 모드가, 할 일이 있는 타일만 부른다. TileRest.cs
        public bool LogThread = true;   // 곡 중 UMM 로그 파일 쓰기를 다른 스레드에서. LogFile.cs
        public bool DrawJoin = true;   // 내용이 같은 재질을 쓰는 이웃 스프라이트를 한 번에 그리기(그리는 순서와 결과는 그대로). DrawJoin.cs, native/sfnative/drawjoin.cpp
        public bool GrabSplit = true;   // 화면을 읽는 장식(혼합 모드)이 있을 때도 그리기 준비를 여러 코어로 나누기. GrabSplit.cs, native/sfnative/grabsplit.cpp
        public bool UiRest = true;    // 재생 중 화면 위 UI 의 되풀이 계산 줄이기. UiRest.cs, native/sfnative/uirect.cpp
        public bool GrabCut = true;   // 화면을 읽는 장식(혼합 모드)이 화면 전체 대신 덮는 자리만 복사하기. GrabCut.cs, native/sfnative/grabcut.cpp
        public bool GcMarkFast = true;   // GC 쓰기 장벽: 이미 표시된 쪽에는 잠금 명령을 다시 쓰지 않기(결과 같음). GcMark.cs
        public bool FrameTax = true;   // 곡 중 매 프레임 고정 비용(조이스틱 없을 때 Rewired, 가만히 있는 마우스의 UI 검사) 줄이기. FrameTax.cs
        public bool SongWait = true;   // 노래를 걸 때 소리 엔진이 읽기를 기다리는 간격 10 -> 1ms. SongWait.cs
        public bool SkipClearFlash = true;    // 번쩍임 사각형(전체 화면 두 장)을 재질 알파 0 이하인 프레임에는 안 그린다. FlashSkip.cs
        public bool GpuDecoLean = false;      // GPU 장식 가벼운 셰이더(SF_LEAN, 같은 그림). 2026-12-09 Arche 250~274초 ABBA 8구간 모두 -1.28%(느림) -> 기본 끔
        public bool GpuDecoDetach = true;     // GPU 장식이 켜져 있는 동안 장식 루트를 관리자에서 뗀다(Transform 계층 훑기 줄임, Arche 메인 -0.2~0.3ms). DecoDetach.cs
        public bool DecoDetachCpu = true;     // GPU 장식이 꺼진 맵에서 장식이 3,000개 넘으면 장식 루트를 관리자에서 뗀다(Windflower +4.5%, Exit +3.0%, 비트 동일 검증). DecoDetach.cs
        public bool RunLod = false;           // 곡 중에만: 그리기 순서에서 연속된 크게 확대된 이미지 장식을 1/4 해상도로 모아 그려 한 번에 합치기(GPU 병목일 때만 켜짐, 저사양 기능·손실 있음)
        public bool DisplayPace = false;    // 화면에 나갈 프레임만 그리기: 곡 전체 2~2.5배 (재시작 후 적용)

        public bool EngineMaskGrow = true;  // 8세대부터 기본 켬. 엔진 코드 6바이트 패치: 마스크 많은 맵 Exit +11.8%

        public bool EngineWaitSkip = true; // 엔진 코드 패치: 지난 화면 출력을 기다리지 않음. 2026-11-08 기본 켬(DefaultsGen 2), 화면 지연 미측정
        public bool FastBlend = true;       // 더하기 블렌드 장식을 화면 복사 없이 그리기

        public bool SkipInvisible = true;   // 투명도 0 인 이미지 장식은 그리지 않기

        public bool LazyHidden = true;     // 투명한 장식은 위치·회전·크기를 보일 때 반영 (SkipInvisible 필요)

        public bool InstantDirect = true;  // 길이 0 장식 이동을 게임 코드의 애니메이션 만들기 없이 처리

        public bool SkipSame = true;       // 즉시 이동 값이 이미 그대로면(투명 장식) 설정 함수를 부르지 않음

        public bool FastLoop = true;       // 길이 0 장식 이동 효과를 게임 코드 대신 모드 루프로

        public bool Precheck = true;       // 곧 발동할 무거운 장식 이동이 아무것도 안 바꾸는지 미리 확인해 두고 건너뛰기

        public bool FloorAnim = true;      // 길이 있는 타일 이동(MoveTrack)의 애니메이션을 DOTween 대신 모드가 돌림

        public bool HitTextFade = true;    // 판정 글자가 투명해질 때 메시 전체 대신 정점 색만 바꾸기
        public bool HitTextPoolReuse = true; // 다음 장면에서 사용하지 않은 판정 글자 슬롯 재사용 (12-15 풀 상태 대조 다름 0, 457->10ms)

        public bool HitMeterFade = true;   // 판정 오차 막대 눈금이 사라질 때 그림을 다시 만들지 않고 렌더러 투명도만 바꾸기

        public bool HitMeterShaderAlpha = true;  // 판정 오차 막대 눈금 투명도를 셰이더 배열로 (켤 때 0.2초 탐침이 엔진과 바이트까지 같아야 적용; HELLO +1.9%)


        public bool HitMeterDirectKill = true;   // 판정 오차 막대 눈금·손의 트윈을 문자열 검색 대신 핸들로 종료 (원래 DOTween 과 비트 차이 0; 고BPM 맵 +11~13%)

        // 연출 끄기 (기본 꺼짐: 켜면 화면이 달라진다)

        public string EffectsOff = "";     // 끌 효과 이벤트 이름들 (쉼표로)

        public bool GameScreenButton = true;   // 에디터 재생 단추 옆 "게임 화면으로 플레이" 단추

        public float NoFxAheadSec = 1.5f;  // 노이펙: 앞 타일이 보이기 시작하는 시간(초)

        public bool NoFx = false;          // 노이펙 모드: 맵 효과 전부 + 장식 끄기 (히트박스 장식은 그대로)

        public string FiltersOff = "";     // 하나씩 끈 필터 ("SetFilter:이름" / "SetFilterAdvanced:클래스", | 로)

        public bool HideJudgeAll = false;

        public bool HideJudgePerfect = false;

        public bool NoPlayZoom = false;    // 에디터 재생 중 마우스 휠로 화면 크기 바꾸기 막기

        public bool DecoAnim = true;       // 길이 있는 장식 이동의 애니메이션을 DOTween 대신 모드가 돌림

        public bool FilterIdentity = false; // (실험) 픽셀 대조를 통과한 효과 없는 필터만 건너뛰기. HELLO 2026 에서 이득이 프레임당 0.03ms 이하라 기본 끔

        public bool FloorIds = true;       // 타일 재질 값을 이름 대신 번호로 쓰기 (게임을 다시 켜야 바뀜)
        public bool RecolorAfterCull = true;   // 타일 색 나눠 칠하기를 화면 밖 타일 정리 뒤로 옮기고, 타일을 많이 켠 프레임에는 쉬기
        public bool ClearCheck = true;     // 곡을 깨는 순간 "모두 완벽"을 세는 방법 (HELLO 10.5ms)
        public bool ShakeFast = true;      // 화면 흔들기 위치를 시작할 때 전부 계산하지 않고 쓸 때 계산 (한 프레임 16~20ms)
        public bool FilterTypeCache = true; // 고급 필터의 형식 찾기(Type.GetType, 한 번 약 0.7ms) 결과를 기억

        public bool MeshWarm = true;        // 색 바꾸기가 곡 중에 만들 타일 메시를 재생 준비 때 미리 만들기

        public bool SoundWarm = true;

        public bool HitSoundBatch = true;   // 2026-10-20: 기본 켬 (Arche 전곡 +6.6%, 막히면 자동으로 원래 방식). 저사양 페이지에 있다

        public int DefaultsGen = 0;         // 기본값을 바꿔 한 번 덮어쓴 세대 (1 = 히트음 묶기·화면 밖 파티클 멈추기 켬, 2 = 앞서 준비 프레임 4·화면 대기 건너뛰기 켬, 3 = 확대 장식 묶어 그리기 켬, 4 = 그것을 저사양 기능으로 되돌려 끔, 5 = GPU 장식 처리 켬, 6 = 화면 밖 파티클 멈추기 끔·타이머 0.5ms 켬, 7 = 히트박스 질의 건너뛰기 켬, 8 = 엔진 마스크 패치 켬, 9 = 막대 셰이더 알파 켬, 10 = GPU 장식을 장식 수 대신 맡는 비율 50%로, 11 = 자동 해상도 켬·목표 주사율, 12 = 2.8.x 에서 올라온 설정의 앞서 준비 프레임 4, 13 = 타일 모양 장식 묶기 켬, 14 = VRAM 압축·다 쓴 그림 내리기 켬, 15 = JSON 문자열·숫자 재사용 켬)

        public bool JitWarmPlay = true;     // 곡 준비 때 다른 모드가 건 패치 함수도 미리 컴파일 (첫 판정 프레임)
        public float JitWarmBudgetMs = 2f;  // 메뉴 프레임 예산. 0이면 기존 동기 시점.
        public bool LoadBEarlyImages = true;
        public bool LoadBEarlyGpuCheck = true;
        public bool LoadBSkipUselessCapture = true;   // 12-16: GPU 장식이 거절될 것이 확실한 열기에서는 장식 초기값 모으기 건너뛰기
        public bool LoadBImageNamesOnce = true;   // 12-16: 이미지 계획에서 장식 이미지 이름을 한 번만 모으기
        public bool LoadBSetupPathMemo = true;    // 12-16: 장식 Setup 의 맵 폴더 경로 계산(GetDirectoryName·Combine) 결과 기억
        public bool LoadWSetupFast = false;       // 장식 Setup 후보의 실기 대조가 끝날 때까지 기본 끔
        public bool LoadWBlendLazy = true;        // 장식 복제 때 블렌드 효과 초기화를 Setup 까지 미룸(블렌드 없는 장식은 원래 끝 상태만 만듦). 12-16: 3맵 decoload 같음·행성 숨긴 픽셀 0·곡 중 블렌드 켜기 같음, Arche 장식 단계 5.88→5.40초
        public bool LoadAAPlayDecorations = true;  // 12-18: 에디터에서 맵을 연 뒤 첫 Play 의 장식 전체 다시 설정을 열기 때 기준으로 가볍게(편집하면 원래대로). Arche 2.74->2.11초, DD 2.76->2.68, 4맵 상태·픽셀 같음
        public bool LoadWSetupTags = true;
        public bool LoadWSetupSpriteHits = true;
        public bool LoadWSetupNames = true;
        public bool LoadWSetupFileTimes = true;
        public bool LoadWSetupMaskDepth = true;
        public bool LoadWSetupFilterList = true;
        public bool LoadWSetupBlendDisable = true;
        public bool LoadWSetupBlendEnum = true;
        public bool LoadBSkipGameLoadUnload = true;   // 12-16: 목록에서 연 맵의 scnGame.LoadLevel 에셋 정리 건너뛰기(장면 전환이 직전에 함, Arche 445ms)
        public bool LoadBTitleScan = true;   // 12-16: 일시정지 메뉴 곡 이름을 맨 위 settings 만 읽어 계산(맵 전체 해석 기다리지 않음)
        public bool LoadBMaskCacheFast = true;   // 12-16: 알파 마스크 캐시 다시 만들기에서 태그 있는 마스크가 없으면 장면 전체 훑기 건너뛰기(MaskCacheFix.cs)
        public bool PlayCollidersEarly = true;   // 12-18: 에디터 재생 때 장식 클릭용 충돌 상자를 타일 다시 만들기 전에 먼저 끔
        public bool GcQuickClean = true;   // 12-18: 곡 사이 메모리 정리를 한 번으로(지난 수준으로 돌아오면 끝), 편집으로 나갈 때는 충분히 쌓였을 때만
        public bool LoadGcHold = true;   // 12-17: 맵 파일 읽기 뒤에도 열기 프레임 끝(재생 준비)까지 자동 GC 막고, 600MB 넘게 늘었으면 한 번 정리. ABBA 3쌍 Arche 12.6->12.1초, DD 15.7->15.4, HELLO 9.5->9.3, Lost 10.8->10.5, 곡 시작 끊김 0
        public bool JitWarm = true;         // 모드·게임 효과 함수를 켤 때 미리 컴파일 (곡 초반 첫 효과의 JIT)       // 곡 중에 처음 쓰는 효과음(박자 소리 등)을 재생 준비 때 미리 불러오기

        // 저사양 (화면·동작이 아주 조금 달라질 수 있어 기본 꺼짐)

        public bool LowPriority = false;    // 게임 우선순위 높음

        public bool PhysicsPause = false;   // 곡 중 물리 시뮬레이션 중지(Script 모드), 기본 끔

        public bool TimerHalfMs = true;     // 타이머 0.5ms 요청(NtSetTimerResolution), 2.8.2/DefaultsGen 6 부터 기본 켬

        public bool LowNoThrottle = false;  // 윈도우 절전 제한 끄기 + 타이머 1ms

        public int LowMenuFps = 0;          // 플레이 중이 아닐 때(메뉴·에디터) FPS 제한 (0 끔, 30, 60)

        public int CrashStreak = 0;         // 연속 비정상 종료 횟수 (2 이상이면 안전 모드)

        public bool LowNoFft = true;        // Volume 타일이 없으면 음악 주파수 분석 건너뛰기 (프레임당 0.073ms, HELLO 2026 곡 11,322프레임 중 4번만 돎. 새 설치부터 기본 켬)

        public bool LowFloorSplit = false;    // (저사양) 타일이 많은 타일 이동 효과를 여러 프레임에 나눠 처리

        public bool LowPauseParticles = false; // 화면 밖 파티클 장식 시뮬레이션 멈추기 (2026-10-20 기본 켬 → 2.8.2/DefaultsGen 6 에서 꺼짐: 화면 안 파티클을 멈추는 맵이 있음)

        public bool ImageBc7All = true;     // (실험) 넘치지 않아도 조건에 맞는 이미지를 모두 BC7 로(VRAM 을 더 아낌). Windflower 게임 VRAM 6.1 -> 4.8GB, FPS 같음
        public string GpuDecoMaps = "";   // GPU 장식이 켜진 맵(줄마다 경로). 이 맵에서는 VRAM 압축을 하지 않는다(형식·크기가 갈려 GPU 장식 배열이 깨짐, 12-11 Arche)
        public bool ImageFitResolution = true;   // (실험) 압축할 이미지마다 1/4, 1/2 로 줄여도 화질(ImagePrefetch.FitDownPsnr)이 같으면 줄인 뒤 BC7. 원래 흐린 그림(빛 번짐 등)
        public bool ImageBc1Opaque = true;  // (실험) 압축할 이미지 중 불투명한 것은 BC1(BC7 의 절반). 화질 검사(ImagePrefetch.Bc1MinPsnr) 미달이면 BC7
        public bool ImageFitBc7 = true;     // (실험) 이미지가 VRAM 을 넘을 맵에서 줄이기 대신 큰 이미지부터 BC7 압축으로(원본 해상도, 1/4). ImagePrefetch.Predict
        public bool LowCompressImages = false; // (저사양) 장식 이미지를 DXT 로 압축해서 올리기 (그래픽 메모리 1/4, 여러 코어로 미리 압축)

        public int LowRenderScale = 100;    // 게임 화면(카메라) 해상도 배율 % (10~100), 100 = 원래대로

        public bool LowSharpUpscale = false; // 작게 그린 게임 화면을 선명하게(도트처럼) 늘리기

        public bool LowFsr = false;         // 작게 그린 게임 화면을 AMD FSR 1 로 늘리기 (가장자리 살리기 + 선명도 보정)

        public int LowImageCap = 0;         // 장식 이미지 최대 크기 (0 = 맵 불러오기 설정 그대로, 1024, 512)

        public bool LowSharpen = false;     // (실험) 늘린 게임 화면에 선명도 보정

        public float LowSharpenValue = 1f;  // (실험) 선명도 보정 세기 (셰이더 _Value)

        public bool LowHalfRender = false;  // (실험) 두 프레임에 한 번만 그리고 사이 프레임은 카메라만 옮기기
        public bool TwoScale = false;       // 두 배율 그리기: 이득이 없는 장면에서는 쉰다
        public int TwoScaleQuality = 0;     // 0 화질 우선, 1 속도 우선

        public int FrameGenOutside = 0;     // (실험) 0=끔, 2..8=출력 배율. 입력·판정은 원래 속도.

        public int FrameGenMultiplier = 2;  // 마지막으로 선택한 배율

        public bool FrameGenRefresh = true; // 새 설정의 첫 추천. 기능 전체는 FrameGenOutside=0으로 기본 꺼짐.

        public bool FrameGenRefreshRest = true; // 옛 XML 호환용. 주사율 맞춤은 이 값과 무관하게 마감+저장 휴식 사용.

        public bool FrameGenConstantRing = false;

        public int FrameGenPace = 700;       // 마감 생성 간격: 한 칸의 천분율. 1000 이면 정확히 한 칸 뒤라 조금만 늦어도 칸이 비므로 700 (500~1000)

        public int FrameGenLead = 600;      // 화면 시각 맞추기: 출력이 모니터 갱신 시각에서 이만큼(마이크로초) 앞서 들어가야 그 칸에 뜬다고 보고 그림 시각을 그 칸에 맞춘다. 0 이면 끔(옛 방식)

        public bool FrameGenDense = true;       // 조밀한 다단계 광학 흐름(1/4 해상도, 4px마다 벡터 하나). 끄면 옛 8x8 블록 매칭

        public bool FrameGenQueue = false;      // (실험) 무거운 구간에서 출력을 수직동기 대기열로. 꺼 둠: 꽉 찬 대기열에서 진짜 Present 가 35~40ms 막혀 HELLO 2026 54~61초 "게임 바깥" 끊김 44번(끔 4번)

        public bool FrameGenDecoHints = false;  // (연구) 모드가 돌리는 장식의 화면 변환을 움직임 후보로 넘김 (DLSS 의 게임 모션 벡터 역할)

        public bool FrameGenDebugMarks = false; // (진단) 공 위치 표시 고리를 그린다

        public bool FrameGenBallMove = true;   // 공을 두 진짜 프레임 사이 위치(피벗 둘레 호)로 옮겨 그린다. 끄면 공은 진짜 프레임 속도로만 움직인다

        public int FrameGenBlur = 0;         // 움직임 흐림(모션 블러): 0 끔, 1 약(진짜 프레임 간격의 30%), 2 중(60%), 3 강(100%). 카메라·흐름으로 움직이는 내용만, 화면 고정 UI·공은 선명

        public int FrameGenBlend = 1;        // 못 믿는 곳의 겹침: 0 끔(가까운 진짜 그림), 1 공 둘레만 섞기, 2 전체 섞기 (움직임이 고름)

        public int FxPreset = 0;

        public List<FxSlot> FxSlots = new List<FxSlot>();

        public string FxLastOn = "";

        public bool FxColor=false, FxSharp=false, FxAA=false, FxGlow=false, FxVignette=false, FxLut=false, FxLight=false;

        public bool FxGlowStack=false, FxToneMap=false, FxRays=false, FxStreak=false, FxFlare=false;

        public bool FxChromatic=false, FxGrain=false, FxCrt=false, FxPixel=false, FxPosterize=false, FxBlur=false;

        public bool FxHdr=false, FxFilmic=false;   // HDR 느낌(국소 대비+그림자 살리기+밝은 곳 누르기), 필름 톤(ACES)

        public float FxHdrAmount=.6f, FxFilmicExposure=1.2f;

        // 더 많은 효과 (FxExtras.cs 표). 색 조정 / 디테일 / 렌즈·왜곡. 전부 기본 꺼짐.

        public bool FxSepia=false, FxDuotone=false, FxTealOrange=false, FxInvert=false, FxMono=false, FxNight=false, FxThermal=false, FxHue=false;

        public float FxSepiaAmount=.8f, FxDuotoneAmount=.8f, FxDuotoneHue=.6f, FxTealOrangeAmount=.8f, FxInvertAmount=1f, FxMonoAmount=1f, FxNightAmount=.85f, FxThermalAmount=.9f, FxHueShift=30f;

        public bool FxOutline=false, FxEmboss=false, FxHalftone=false, FxTiltShift=false, FxSoftFocus=false;

        public float FxOutlineAmount=.8f, FxEmbossAmount=.7f, FxHalftoneSize=8f, FxHalftoneAmount=.9f, FxTiltShiftAmount=.8f, FxSoftFocusAmount=.5f;

        public bool FxBarrel=false, FxRipple=false, FxGlitch=false, FxZoomBlur=false, FxMirror=false, FxKaleido=false, FxLetterbox=false;

        public float FxBarrelAmount=.3f, FxRippleAmount=.6f, FxGlitchAmount=.5f, FxZoomBlurAmount=.5f, FxKaleidoSegments=6f, FxLetterboxAspect=2.39f;

        public float FxCeiling=.97f, FxRaysAmount=.8f, FxRaysX=.5f, FxRaysY=.25f, FxRaysLength=.8f;

        public float FxStreakAmount=.5f, FxFlareAmount=.35f, FxChromaticAmount=2, FxGrainAmount=.045f;

        public float FxCrtAmount=.5f, FxPixelSize=6, FxPosterizeLevels=8, FxBlurRadius=2;

        public float FxVibrance=.2f, FxContrast=1.08f, FxBrightness=0, FxTemperature=0;

        public float FxSharpAmount=.4f, FxGlowThreshold=.75f, FxGlowAmount=.25f, FxVignetteAmount=.15f, FxLightAmount=.2f;

        public int FxLightQuality=3;

        public string FxLutPath="";

        public float FxRcasSharpness=.2f;

        public bool LowAutoRes = true;      // 자동 해상도: 목표 FPS 를 못 맞출 만큼 GPU 가 바쁠 때만 게임 화면 해상도를 낮춤 (DefaultsGen 11 부터 기본 켬)

        public int LowAutoFps = 0;          // 자동 해상도 목표 FPS (0 = 모니터 주사율)

        public int LowAutoMin = 50;         // 자동 해상도 최소 배율 %

        public bool ExpFsChanged = false;   // 모드가 독점 전체 화면으로 바꿔 둠 (옵션을 끄면 되돌린다)

        public int GpuDeco = 1;             // GPU 장식 처리: 기본 켬(3.0.0, DefaultsGen 5). 장식이 아주 많은 맵에서만 실제로 켜진다

        public int GpuDecoMinDecorations = 0;     // (옛 기준) 장식 수. 2026-11-23 부터 맡는 비율(GpuDecoMinOwnedPercent)로 정한다
        public int GpuDecoMinWorkPeak = 1200;  // 매 프레임 훑는 장식(렌더러 켜짐·투명도 0 아님)이 가장 많은 10% 구간에서 이보다 적으면 GPU 장식을 쓰지 않는다 (GpuDecoWorkload.cs)
                                               // 350 은 2026-12-22 값. 그 뒤 원래 경로가 빨라져 2027-01-03 편집기 재생 24개 구간을 다시 쟀다(켬 - 끔): Arche(1,531개) 262초 4,739 -> 2,872us, 나머지 -66~+157us.
                                               // Exit(1,047개) 장식이 많은 두 구간 -320·-101us, 나머지 여섯 +42~+164us. Timeline(490개) 여덟 구간 모두 +54~+426us(그리기 명령 183 -> 311개).
                                               // 적은 구간에서 약 100us 손해, 많은 구간에서 하나에 0.4~0.85us 이득 -> 무거운 10% 가 약 1,060~2,200개를 넘어야 곡 전체로 이득이다.
        public int GpuDecoMinOwnedPercent = 50;   // GPU 장식이 맡는 장식이 전체의 이 % 미만이면 원래 경로(11맵 켬/끔 비교, GpuDecoPreparation.cs)
        public int GpuDecoImages = 1;       // GPU 장식 처리 사용 시 이미지 소유: 기본 켬
        public bool GpuDecoFastPrepare = true;  // 준비 할당과 반복 등록 절감. 12-14 Arche 2판씩: PrepVfx 9.30·9.44 -> 8.15·8.25초, PREP_DIGEST table·layout 같음

        public int ExpFullscreen = 0;       // (실험, 설정 창 그래픽) 1 = 전체 화면일 때 독점 전체 화면 (화면 지연 절반, FPS 약 -10%, 찢어짐)

        public int MaxQueuedFrames = 4;     // (실험) 앞서 준비하는 프레임 수, 0 = 게임 값 그대로

        public int LowSplit = 0;            // 효과 몰림 나누기 세기: 0 기본(주사율에 맞춰 4~10ms, 400칸), 1 잘게(5ms, 200칸), 2 아주 잘게(3ms, 120칸)

        public string ReopenLevel = "";     // 재시작 버튼으로 껐을 때 다시 켠 뒤 에디터로 열 맵 (한 번 쓰고 비움)

        public string LastEditorLevel = ""; // 에디터에서 마지막으로 연 맵 (메인 메뉴에서도 "마지막 맵으로 재시작" 하려고)

        public int TuneVer = 0;              // PC 맞춤 자동 설정을 한 버전 (PcTune.Version 보다 작으면 메뉴에서 한 번 재고 적용)

        public string TuneBackup = "";       // PC 맞춤으로 바꾸기 전 값 ("키=값;..."), 되돌리기용

        public string TuneNotice = "";       // 처음 자동으로 바꾼 것 이름들 (홈 화면 알림, 닫으면 비움)

        public string TuneLast = "";         // 마지막 PC 맞춤 측정 요약 (설정 창 표시용)

        public bool MoveFinish = true;     // 장식 위치 계산 줄이기 (마무리 묶기, 같은 값 건너뛰기, 편집기 작업 건너뛰기, LateUpdate 에 맡기기)

        public bool DormantSkip = true;    // 매 프레임 장식 순회에서 바뀔 일 없는 장식과 히트박스 없는 장식 빼기

        public int ImageMaxSide = -1;       // 큰 이미지 줄이기: 0 끔, -1 자동(VRAM 이 모자랄 때만), 4096, 2048 (긴 변 기준)

        public int ImageAutoVer = 0;        // 1.2.2 에서 "끔" 이던 설정을 한 번 "자동" 으로 옮겼는지

        public string VramCaps = "";        // 자동: VRAM 부족으로 끊긴 맵과 다음부터 쓸 한도 ("경로 탭 한도" 줄들)

        public string Language = "";   // "" = 윈도우 언어를 따름, "ko", "en"

        public KeyCode WindowKey = KeyCode.Insert;     // 설정 창 열기/닫기

        public int WindowMods = 0;                     // Hotkey.Shift/Ctrl/Alt 조합

        public KeyCode OverlayKey = KeyCode.Insert;    // 실시간 모니터 표시 방식 바꾸기

        public int OverlayMods = Hotkey.Shift;

        public bool ShowOverlay = false;   // 예전 설정 (켜져 있었으면 아이콘 모드로 옮긴다)



        // 실시간 모니터: 0 끔, 1 아이콘(화면 끝의 작은 탭), 2 미니(한 줄), 3 상세(패널). Shift+키로 차례로 바꾼다.

        public int OverlayMode = 1;

        public float HitSoundLookaheadSec = 2f;   // 히트음 묶기가 몇 초 앞까지 예약할지 (1~6). 6→2: 예약된 소스 28→12개, HELLO +2.1%, WF +1.7%

        public bool OverlayRedrawCap = true;   // 실시간 모니터를 모니터 주사율보다 자주 다시 그리지 않기 (HELLO/WF +2% 상한)

        public int OverlayFpsSource = -1;   // -1 자동(생성 켬: 출력, 끔: 원본), 0 원본, 1 출력, 2 둘 다. 통계·끊김은 항상 원본.

        public bool OverlayRight = false;   // 왼쪽 끝 / 오른쪽 끝

        public float OverlayY = 0.5f;       // 세로 위치 (0 위 ~ 1 아래)

        public float OverlayOpacity = 0.75f;

        public float OverlayScale = 1f;

        public bool OvCpu = true, OvGpu = true, OvVram = true, OvRam = true, OvGc = true, OvGraph = true, OvHitchList = true;

        public bool OvSession = true;       // 상세: 이번 곡 통계

        // 아이콘/미니에 FPS 말고 더 보여 줄 것

        public bool CmMs = true, CmLow = false, CmCpu = false, CmGpu = true, CmVram = true, CmRam = false;

        public float AlertMs = 33f;         // 이보다 긴 프레임만 알린다 (2프레임 이상 밀린 것)

        public bool AlertDetailed = false;  // 알림: 간단(한 줄) / 자세히(설명 포함 카드)

        public int AlertPos = 0;            // 알림 위치: 0 모니터 옆, 1 화면 위 가운데, 2 화면 아래 가운데

        public bool HitchAlerts = true;    // 끊기면 원인 알림   // 따로 뜨는 설정 창 (F10 은 윈도우 창 메뉴 키라 피한다)



        public override void Save(UnityModManager.ModEntry modEntry) { MapProfiles.Save(this,()=>SettingsStore.Write(this, modEntry)); }

    }

}

