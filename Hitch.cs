using System;
using System.Collections.Generic;
using System.Diagnostics;
using UnityEngine;

namespace StutterFix
{
    // 끊긴 프레임을 하나하나 기록한다.
    //
    // 평균 프레임은 GC를 멈춰서 올렸지만 "중간중간 확 끊기는" 현상은 남아 있었다.
    // 끊긴 순간에 무슨 일이 있었는지를 같이 적어 두고, 곡이 끝나면 한 번에 정리해서 보여준다.
    //
    //   힙 증가     -> C# 객체를 그 순간 왕창 잡았다
    //   힙 감소     -> GC가 돌았다 (한계에 닿아 우리가 강제로 돌린 것 포함)
    //   네이티브 증가 -> 텍스처, 오디오 같은 리소스를 그 순간 새로 불러왔다
    //   둘 다 아님   -> 엔진/드라이버 쪽 (셰이더 컴파일, 화면 전환 등)
    //
    // 프레임 시간은 Time.deltaTime 을 쓰지 않는다. 그 값은 0.333초에서 잘려서
    // 1초를 멈춰도 333ms로 보인다. 실제로 첫 기록에 333ms가 세 번 찍혔는데 전부 잘린 값이었다.
    public static class Hitch
    {
        internal static bool AllocProbeOn;   // (개발자용) AllocProbe 곡 시작/끝
        internal static bool TimeProbeOn;    // (개발자용) TimeProbe 곡 시작/끝
        internal static bool Enabled = true;
        // 164Hz 화면에서는 한 프레임이 6ms다. 20ms만 돼도 눈에 띄므로 기준을 낮게 잡는다.
        // 30ms로 두었을 때 사용자가 느낀 28~30초 구간이 기록에 아예 안 남았다.
        internal static float ThresholdMs = 16f;
        internal static string Summary = "(아직 기록 없음)";

        private struct Rec
        {
            public int Floor;
            public float Ms;
            public long HeapDelta;      // MB
            public long NativeDelta;    // MB
            public int Collects;
        }

        private static readonly List<Rec> recs = new List<Rec>(512);
        private static long lastHeap, lastNative, lastGfx;
        private static int lastCollects;
        private static bool wasPlaying, reported;
        private static long lastStamp;

        private static float songTime;
        private static float rateTimer;
        private static long rateHeapMark;
        internal static float AllocMBPerSec;
        internal static float PeakAllocMBPerSec;
        internal static float LastFrameMs;

        // DOTween 의 정리 함수는 살아 있는 애니메이션 목록 전체를 훑는다.
        // 목록이 길면 정리 한 번이 통째로 비싸지므로 그 길이를 같이 본다.
        private static string ActiveTweens()
        {
            try { return DG.Tweening.DOTween.TotalActiveTweens() + "개(재생중 " + DG.Tweening.DOTween.TotalPlayingTweens() + ")"; }
            catch { return "?" ; }
        }

        private static long NativeMB()
        {
            try { return UnityEngine.Profiling.Profiler.GetTotalAllocatedMemoryLong() / 1048576; }
            catch { return 0; }
        }

        // 같은 작업량(필터 11개, 버퍼 35개)인데 어떤 프레임은 7ms, 어떤 프레임은 76ms다.
        // 계산이 느린 것이 아니라 그 순간 그래픽 카드 쪽에 뭔가를 새로 잡는다는 뜻이다.
        // 3440x1440 버퍼 하나가 20MB라, 새로 잡으면 이 숫자가 그만큼 뛴다.
        private static long GfxMB()
        {
            try { return UnityEngine.Profiling.Profiler.GetAllocatedMemoryForGraphicsDriver() / 1048576; }
            catch { return 0; }
        }

        internal static void Tick(float dt, bool playing)
        {
#if DEV || AUTOTEST
            WasteProbe.Tick(playing);
            PatchHot.Tick(playing);
#endif
            // 곡 시작/끝에 해야 하는 실제 일(효과 나누기 초기화, 셰이더 준비)은 기록을 끄거나
            // 플레이어용이어도 해야 한다. 측정과 로그는 개발자용에서 기록이 켜져 있을 때만.
            if (!Edition.Dev || !Enabled)
            {
                if (playing && !wasPlaying) SongStarted();
                if (!playing && wasPlaying) { StoppedByPause = PausedNow(); SongEnded(); StoppedAt = Time.realtimeSinceStartup; }
                wasPlaying = playing;
                EffectScan.ResetFrame();
                ModCost.ResetFrame();
                return;
            }

            long stamp = Stopwatch.GetTimestamp();
            float realMs = lastStamp == 0 ? dt * 1000f : (stamp - lastStamp) * 1000f / Stopwatch.Frequency;
            lastStamp = stamp;
            LastFrameMs = realMs;

            long heap = GC.GetTotalMemory(false) / 1048576;
            long native = NativeMB();
            long gfx = GfxMB();
            int collects = GC.CollectionCount(0);

            if (playing && !wasPlaying) Begin(heap);
            if (!playing && wasPlaying) { StoppedByPause = PausedNow(); Report(); StoppedAt = Time.realtimeSinceStartup; }
            wasPlaying = playing;

            if (playing)
            {
                songTime += realMs / 1000f;

                // 초당 몇 MB를 새로 잡는지. GC가 멈춰 있으니 힙 증가량이 곧 할당량이다.
                rateTimer += realMs / 1000f;
                if (rateTimer >= 1f)
                {
                    long grown = heap - rateHeapMark;
                    if (grown > 0)
                    {
                        AllocMBPerSec = grown / rateTimer;
                        if (AllocMBPerSec > PeakAllocMBPerSec) PeakAllocMBPerSec = AllocMBPerSec;
                    }
                    rateHeapMark = heap;
                    rateTimer = 0f;
                }

                if (realMs >= ThresholdMs && recs.Count < 2000)
                {
                    var r = new Rec
                    {
                        Floor = GcControl.CurrentFloor(),
                        Ms = realMs,
                        HeapDelta = heap - lastHeap,
                        NativeDelta = native - lastNative,
                        Collects = collects - lastCollects,
                    };
                    recs.Add(r);
                    Lg.I(string.Format(
                        "[끊김] {9} 타일 #{0}, {1:F1}초 | 프레임 {2:F0}ms | 힙 {3:+#;-#;0}MB | 네이티브 {4:+#;-#;0}MB | 그래픽 {8:+#;-#;0}MB | 정리 {5}회 | 할당 {6:F0}MB/s | 모드 {7}",
                        r.Floor, songTime, r.Ms, r.HeapDelta, r.NativeDelta, r.Collects, AllocMBPerSec, ModWatch.Top, gfx - lastGfx,
                        DateTime.Now.ToString("HH:mm:ss.fff")));   // 바깥 측정(PerfView)과 맞춰 보려면 실제 시각이 필요하다
#if DEV || AUTOTEST
                    Lg.I("[끊김]    직전 프레임 단계: " + PhaseWatch.TopOfLastFrame(3));
                    Lg.I("[끊김]    그리기: " + RenderWatch.Info());
#endif

#if DEV || AUTOTEST
Lg.I("[끊김]    그리기 콜백: " + RenderCallbackScan.Top(5) + " | " + FrameRateScreenWatch.Info());
#endif


#if DEV || AUTOTEST
Lg.I("[끊김]    파티클/글자: " + ParticleTextWatch.Info());
#endif

#if DEV || AUTOTEST
                    Lg.I("[끊김]    느린 함수: " + SlowScan.Top(5) + " | " + EffectScan.FrameSummary() + ZeroTween.FrameSummary() + InstantMove.FrameSummary() + " | 살아있는 애니메이션 " + ActiveTweens());
#endif
                }
            }

            lastHeap = heap;
            lastNative = native;
            lastGfx = gfx;
            lastCollects = collects;
#if DEV || AUTOTEST
            RenderWatch.EndFrame();
#endif

#if DEV || AUTOTEST
RenderCallbackScan.Reset();
#endif


#if DEV || AUTOTEST
FrameRateScreenWatch.Reset();
#endif


#if DEV || AUTOTEST
ParticleTextWatch.Tick();
#endif

#if DEV || AUTOTEST
            SlowScan.Reset();   // 다음 프레임 몫만 모으도록 매번 비운다
#endif
            ZeroTween.ResetFrame();
            MoveProf.EndFrame();
            InstantMove.ResetFrame();
            EffectScan.ResetFrame();
            ModCost.ResetFrame();
        }

        private static void Begin(long heap)
        {
            recs.Clear();
            songTime = 0f;
            AllocMBPerSec = 0f;
            PeakAllocMBPerSec = 0f;
            rateHeapMark = heap;
            rateTimer = 0f;
            reported = false;
            SongStarted();

#if DEV || AUTOTEST
ParticleTextWatch.Refresh();
#endif

#if DEV || AUTOTEST
            SlowScan.InstallOnce();
            SlowScan.ResetSong();
            PhaseWatch.ResetSong();
#endif
            if (AllocProbeOn) {
#if DEV || AUTOTEST
AllocProbe.ResetSong();
#endif
}
            if (TimeProbeOn) {
#if DEV || AUTOTEST
TimeProbe.ResetSong();
#endif
}

#if DEV || AUTOTEST
UiProf.ResetSong();
#endif

            if (Main.Config != null && Main.Config.ExpFullscreen == 1) Main.ApplyFullscreen();   // 게임 설정에서 화면을 바꿨으면 다시 독점 전체 화면으로
            TileCull.SongBegin();
            Lg.I("[끊김] 기록 시작");
        }

        private static void SongStarted()
        {
            endLogged = false;
            if (GcControl.RestartAt != 0)
            {
                double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - GcControl.RestartAt) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                GcControl.RestartAt = 0;
                if (ms < 30000) Lg.I(string.Format("[재시작 시간] {0} → 곡 시작까지 {1:F0}ms (프레임 {3}개, 가장 긴 프레임 {4:F0}ms){5}{2}",
                    GcControl.RestartWhy, ms, LoadFix.Summary(), UnityEngine.Time.frameCount - GcControl.RestartFrame, GcControl.RestartMaxMs, GcControl.RestartParts(ms)));
                LoadFix.ResetStats();
            }
            RestartAdvisor.SongStarted();
            InvisibleSkip.ResetPeak();
            PerfOverlay.BeginStartPhase();   // 첫 타일 전(최대 5초)의 시작 연출 멈춤은 끊김으로 세지 않는다
            // 밀린 효과를 여기서 비우면 안 된다. 곡 중 일시정지(ESC) 뒤 다시 할 때도 "곡 시작" 으로 들어와서,
            // 효과 몰림 직후에 멈췄다 풀면 아직 못 돈 화면 효과·타일 색 조각이 버려져 원래와 다른 화면으로 남았다.
            // 비우는 것은 진짜 새로 시작하는 곳(재시작·재생 훅, 장면 정리, 씬 전환, 맵 불러오기)에서 한다.
            // 일시정지(ESC)에서 재개한 것이면 따라잡기 재생 창(InReplay)은 열지 않는다: 그 4프레임 동안 장식 이동이 원래 코드로
            // 돌아 GpuDeco 가 원래 방식으로 복귀했다(2026-12-01 Arche 254초 일시정지→재개마다 FastMoveOriginal). 효과 나누기 유예는 그대로.
            EffectBudget.Suspend(3f, StoppedByPause);
            StoppedByPause = false;
            ShaderWarm.MaybeRun();
            if (Edition.Dev) {
#if DEV || AUTOTEST
BlendProbe.Report();
#endif
}
            AfterSong = false; LazySprite.FlushAll(); LowEnd.SongStarted(); PhysicsPause.SongStarted(); LowEnd.LogRenderOnce(); Compat.Refresh(); Resilience.Phase("플레이 중");
            RunLod.SongStarted();
            if (Main.Config != null && Main.Config.PlayTurbo) { try { EnginePatch.TurboCommand("lite"); } catch (System.Exception e) { Lg.I("[turbo] 실패: " + e.Message); } }
        }

        // 곡이 끝났다고 밀린 효과를 버리면 안 된다. 마지막 타일은 효과가 한꺼번에 몰려 나눠 두는 곳이라,
        // 예전에는 여기서 비워서 완주 연출이 이상하게 보였다. 남은 것은 다음 프레임들에서 마저 실행된다
        // (사라진 효과는 실행할 때 건너뛴다). 비우는 것은 재시작과 곡 시작 때만 한다.
        // 곡이 끝나면 장식 이동 최적화가 실제로 무엇을 얼마나 줄였는지 한 줄 남긴다(플레이어용 로그로도 확인할 수 있게).
        private static bool endLogged;

        // 곡이 끝난 뒤 결과 화면(게임 화면, 편집기 아님): 다음 전환(다시 하기·편집·나가기·곡 시작) 전까지 true. FloorAnim 이 결과 화면 타일 이동 효과를 맡는다.
        internal static bool AfterSong;
        private static void SongEnded()
        {
            try { AfterSong = !ADOBase.isLevelEditor && ADOBase.controller != null; } catch { AfterSong = false; }
            DecoEngine.DropLevel();
            DecoAnim.BatchForget();
            TightLate.Forget();
            try
            {
                Resilience.Phase("메뉴·편집");
                PhysicsPause.SongEnded();
                if (Main.Config != null && Main.Config.PlayTurbo) EnginePatch.DisableTurbo();
                RunLod.SongEnded();
                PerfOverlay.AbortStartPhase();
                InvisibleSkip.ApplyAllLazy(true);   // 곡이 끝나면 미뤄 둔 투명 장식 위치를 모두 반영한다 (편집기로 돌아갈 때 대비)
                // 곡이 끝난 뒤(결과 화면 등) 재생 상태가 프레임마다 켜졌다 꺼졌다 해서 이 줄이 수백 번 찍혔다.
                // 한 일이 없으면 남기지 않는다.
                // 곡이 끝난 뒤에도 결과 화면에서 장식이 조금씩 움직여 이 요약이 수십 번 찍혔다. 곡마다 한 번만 남긴다.
                // 장식이 없는 맵(논이펙)은 위 값이 0 이라 곡 요약이 안 남았다. 곡 프레임이 충분하면 남긴다.
                if (!endLogged && (ZeroTween.Fast > 100 || MoveApply.PosWrites > 1000 || PerfOverlay.SongFrames >= 600))
                {
                    endLogged = true;
                    string perf = PerfOverlay.SongSummary();
                    if (perf != null) Lg.I("[곡] " + perf + " | 같은 그림자 색 건너뛰기 " + TextFix.SkippedSameShadow + "회" + ParticleFix.Summary() + LeakGuard.Summary() + TypeCache.Summary() + LowEnd.Summary() + (HitTextFade.Fast + HitTextFade.Slow > 0 ? " | " + HitTextFade.Summary() : "") + (HitMeterFade.Fast + HitMeterFade.Slow > 0 ? " | " + HitMeterFade.Summary() : "")
                        + (PlayTweaks.Skipped + PlayTweaks.HiddenJudge + PlayTweaks.BlockedZoom + PlayTweaks.FilterOffs + PlayTweaks.DecoNotMade + PlayTweaks.DecoHidden > 0 ? string.Format(" | 연출 끄기{6}: 효과 {0}개 건너뜀, 필터 {3}번 끔, 장식 안 만듦 {4}개·숨김 {5}개, 판정 글자 {1}개 숨김, 휠 확대 {2}번 막음", PlayTweaks.Skipped, PlayTweaks.HiddenJudge, PlayTweaks.BlockedZoom, PlayTweaks.FilterOffs, PlayTweaks.DecoNotMade, PlayTweaks.DecoHidden, PlayTweaks.NoFx ? "(노이펙)" : "") : ""));
                    PlayTweaks.Skipped = PlayTweaks.HiddenJudge = PlayTweaks.BlockedZoom = 0; PlayTweaks.FilterOffs = 0; PlayTweaks.DecoHidden = 0;
                    Lg.I("[장식 이동] " + ZeroTween.Summary() + " | " + MoveApply.Summary() + EffectBudget.Summary());
                    { var mp = MoveProf.SongSummary(); if (mp.Length > 0) Lg.I(mp); }
                    EffectBudget.ResetLate();
                    if (InvisibleSkip.Enabled) Lg.I("[투명 장식] " + InvisibleSkip.Summary());
                }
                ZeroTween.Reset(); MoveApply.Reset();
            }
            catch { }
        }

        internal static bool Playing { get { return wasPlaying; } }
        // 마지막 멈춤이 게임 일시정지 때문이었는지(재개를 새 시작과 구분)
        internal static bool StoppedByPause;
        static bool PausedNow() { try { var c = ADOBase.controller; return c != null && c.paused; } catch { return false; } }
        // 곡이 끝난 뒤 3초: 결과 화면·다시 하기 전환 프레임에 모드의 한 번짜리 일(업데이트 확인, 겹침 기록)을 얹지 않는다.
        // PLUM MEGAMIX 곡 끝 41·30ms 프레임에 Updater.Check(웹 요청)와 LogSharedPatches 첫 호출이 게임 결과 화면과 겹쳤다.
        internal static float StoppedAt = -100f;
        // 곡이 막 끝난 순간(골인·결과 연출, 죽는 연출)이 아닌, 잠깐 멈춰도 안 보이는 때: 일시정지, 편집 화면, 또는 곡이 끝나고 3초 뒤.
        internal static bool Calm { get { return !wasPlaying && (StoppedByPause || Settled || ADOBase.isLevelEditor && ADOBase.editor != null && !ADOBase.editor.playMode); } }
        internal static bool Settled { get { return !wasPlaying && Time.realtimeSinceStartup - StoppedAt > 3f; } }   // 실시간 모니터가 곡 단위 통계를 낼 때 쓴다

        internal static void Report()
        {
            if (!Edition.Dev || !Enabled) { SongEnded(); return; }
            if (songTime < 1f || reported) return;   // 곡이 끝나면 여러 경로에서 불릴 수 있다
            reported = true;
            SongEnded();
#if DEV || AUTOTEST
            SlowScan.ReportSong();
            PhaseWatch.ReportSong();
#endif
            if (AllocProbeOn) {
#if DEV || AUTOTEST
AllocProbe.Report();
#endif
}
            if (TimeProbeOn) {
#if DEV || AUTOTEST
TimeProbe.Report();
#endif
}
            if (BeatFix.Skipped + BeatFix.Called > 0) Lg.I("[박자 알림] 타일 OnBeat 건너뜀 " + BeatFix.Skipped + "번, 부름 " + BeatFix.Called + "번 (빠른 길 " + BeatFix.Fast + "번, 원래 반복 " + BeatFix.Slow + "번)" + (BeatFix.Verify ? " | 검증 " + BeatFix.Checks / 64 + "번, 목록 틀림 " + BeatFix.Mismatch : ""));
            if (AllocFix.VerifyInput) Lg.I(AllocFix.VerifySummary());

#if DEV || AUTOTEST
UiProf.ReportSong();
#endif

            ModWatch.Report();
            Lg.I("[끊김] 같은 글자 건너뛰기 누적 " + TextFix.SkippedSameText + "회, 같은 그림자 색 건너뛰기 " + TextFix.SkippedSameShadow + "회");
            Lg.I("[끊김] 색 바꾸기 나눔 " + RecolorSplit.SplitEffects + "번, 미룬 타일 " + RecolorSplit.DeferredTiles + "칸, 순서 맞추려 먼저 칠함 " + RecolorSplit.FlushedForOrder + "번" + (RecolorSplit.Patched ? "" : " (적용 안 됨)"));
            if (Edition.Dev) {
#if DEV || AUTOTEST
Lg.I("[끊김] 덮어쓰기 측정: " + MergeProbe.Summary());
#endif

#if DEV || AUTOTEST
MergeProbe.Reset();
#endif
 }

            if (recs.Count == 0)
            {
                Summary = string.Format("{0:F0}초 동안 {1}ms 넘는 끊김 없음 (할당 최고 {2:F0}MB/s)",
                    songTime, ThresholdMs, PeakAllocMBPerSec);
                Lg.I("[끊김] " + Summary);
                return;
            }

            float total = 0f, worst = 0f;
            int gcSide = 0, nativeSide = 0, unknown = 0;
            foreach (var r in recs)
            {
                total += r.Ms;
                if (r.Ms > worst) worst = r.Ms;
                if (r.Collects > 0 || r.HeapDelta > 20 || r.HeapDelta < -20) gcSide++;
                else if (r.NativeDelta > 2) nativeSide++;
                else unknown++;
            }

            // 같은 지점에서 반복되는지 보려고 심한 순서대로 남긴다.
            recs.Sort((a, b) => b.Ms.CompareTo(a.Ms));
            var worstList = new System.Text.StringBuilder();
            for (int i = 0; i < recs.Count && i < 10; i++)
            {
                if (i > 0) worstList.Append(", ");
                worstList.Append(recs[i].Ms.ToString("F0")).Append("ms");
            }

            Summary = string.Format(
                "{0:F0}초 중 {1}회 끊김, 합계 {2:F0}ms, 최악 {3:F0}ms | 원인: GC {4}회, 리소스 {5}회, 불명 {6}회 | 할당 최고 {7:F0}MB/s",
                songTime, recs.Count, total, worst, gcSide, nativeSide, unknown, PeakAllocMBPerSec);

            Lg.I("[끊김] " + Summary);
            Lg.I("[끊김] 심한 순서: " + worstList);
        }
    }
}
