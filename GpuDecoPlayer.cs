using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.IO;
using System.Text;
using System.Diagnostics;
using System.Security.Cryptography;
using ADOFAI;
using DG.Tweening;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;

namespace StutterFix
{
    // The small entry point must stay independent of DecoBake's static storage.
    internal static class GpuDecoPlayer
    {
        internal static bool RuntimeInitialized { get; private set; }
        internal static bool Product { get; private set; }
        internal static bool Available => Product && RuntimeInitialized || Edition.Dev || Edition.AutoTest;
        internal static bool Active => Available && DecoBake.GpuLiveActive;
        internal static bool Preparing { get; private set; }
        static GpuDecoPlayerLifetime lifetime;
        static bool reported, orderReported, cleanupPending;
        static Harmony hooks;
        const string Owner = "StutterFix.GpuDeco.Player";

        internal static void Configure()
        {
            if (Main.Config.GpuDeco != 1) { if (Product) Shutdown(); return; }
            if (Product) return;
            Product = true; lifetime.NewRound(); reported=false; GpuDecoGpu.AlphaEarlyOut = 1;
            // 맵을 연 채로 켜면(또는 껐다 켜면) 처음 Setup 기록이 비어 있다. 안 바뀐 장식을 가볍게 되돌리는 길은 Setup 을 부르지 않아 기록이 다시 차지 않으므로,
            // 다음 재생 한 번만 장식 전체를 게임 원래 길(Setup)로 되돌리게 한다. 안 그러면 맵을 다시 열 때까지 '초기 Setup 누락' 으로 GPU 장식이 켜지지 않는다.
            ExitFix.Forget();
            try
            {
                if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D11 || !SystemInfo.supportsComputeShaders)
                    throw new NotSupportedException("D3D11 컴퓨트 셰이더를 사용할 수 없음");
                // Resolve before applying patches. With the option off no method lookup,
                // event subscription, DecoBake initializer or GPU allocation occurs.
                var setup = AccessTools.Method(typeof(scrDecoration), "Setup", new[] { typeof(LevelEvent), typeof(bool).MakeByRefType(), typeof(bool) });
                var prep = AccessTools.Method(typeof(scnGame), "PrepVfx", new[] { typeof(List<scrFloor>), typeof(int), typeof(List<LevelEvent>), typeof(bool) });
                var update = AccessTools.Method(typeof(scrController), "Update");
                if (setup == null || prep == null || update == null) throw new MissingMethodException("재생 준비 후크 없음");
                RuntimeInitialized = true;
                DecoBake.EnablePlayer();
                hooks = new Harmony(Owner);
                hooks.Hook(setup, postfix: new HarmonyMethod(typeof(DecoBake), "SetupPostfix"));
                hooks.Hook(prep, postfix: new HarmonyMethod(typeof(GpuDecoPlayer), nameof(Prepared)) { priority = Priority.Last });
                hooks.Hook(update, prefix: new HarmonyMethod(typeof(GpuDecoPlayer), nameof(BeforeControllerUpdate)) { priority = Priority.First });
                var udo = AccessTools.Method(typeof(scnGame), "UpdateDecorationObjects", new[] { typeof(bool) });
                if (udo != null) hooks.Hook(udo, prefix: new HarmonyMethod(typeof(GpuDecoPlayer), nameof(BeforeDecorations)) { priority = Priority.First },
                    finalizer: new HarmonyMethod(typeof(GpuDecoPlayer), nameof(AfterDecorations)));
                var depth = AccessTools.Method(typeof(scrVisualDecoration), "SetDepth");
                if (depth != null) hooks.Hook(depth, postfix: new HarmonyMethod(typeof(GpuDecoPlayer), nameof(DepthChanged)));
                // These hooks own the product lifetime independently of other modules.
                foreach (var pair in new[] {
                    (typeof(scrController), "FailAction"), (typeof(scrController), "Fail2Action"),
                    (typeof(scrController), "OnLandOnPortal"), (typeof(scrController), "Restart"),
                    (typeof(scrController), "ResetCustomLevel"), (typeof(scrController), "QuitToMainMenu"),
                    (typeof(scnEditor), "SwitchToEditMode"), (typeof(scnEditor), "QuitToMenu"),
                    (typeof(scnEditor), "Play"), (typeof(scnGame), "ResetScene") })
                {
                    var method = AccessTools.Method(pair.Item1, pair.Item2);
                    if (method == null) throw new MissingMethodException(pair.Item1.Name + "." + pair.Item2);
                    hooks.Hook(method, prefix: new HarmonyMethod(typeof(GpuDecoPlayer), nameof(Ending)) { priority = Priority.First });
                }
                var ready = AccessTools.Method(typeof(scrCountdown), "ShowGetReady");
                if (ready != null) hooks.Hook(ready, prefix: new HarmonyMethod(typeof(GpuDecoPlayer), nameof(StartKey)) { priority = Priority.First });
                else WaitSlices = false;
                UnityEngine.SceneManagement.SceneManager.activeSceneChanged += SceneChanged;
            }
            catch (Exception e) { Skip(e.Message); Shutdown(); }
        }

        // 12-16: 장식 만들기 전에 이미 GPU 장식 준비(Prepared)가 거절될 것이 확실하면 장식마다 초기값 모으기(DecoBake.SetupPostfix)를 건너뛴다.
        // 아래 조건은 Prepared 의 첫 검사들과 같고 맵 열기 한 번 안에서 바뀌지 않는다(Arche: Quartz setter 패치로 거절, 모으기 약 0.4초를 버렸다).
        // 장식 만들기(UpdateDecorationObjects) 안에서만 건너뛰고, 에디터는 건드리지 않는다.
        static void BeforeDecorations(scnGame __instance)
        {
            DecoBake.CaptureSkip = null;
            if (!Main.Config.LoadBSkipUselessCapture || scnEditor.instance) return;
            try
            {
                string level = __instance ? __instance.levelPath : null;
                if (Main.Config.LoadBEarlyGpuCheck && ImagePrefetch.GpuMapState(level) == -1) DecoBake.CaptureSkip = "맵의 GPU 장식 상태 -1";
                else if (!FastMove.Installed || !FastMove.Enabled || !DecoAnim.Active || !ZeroTween.CanEase) DecoBake.CaptureSkip = "장식 이동 최적화가 꺼져 있음";
                else if (DecoBake.ForeignSetter()) DecoBake.CaptureSkip = "다른 모드의 장식 처리와 겹침";
            }
            catch { DecoBake.CaptureSkip = null; }
        }
        static Exception AfterDecorations(Exception __exception)
        {
            if (DecoBake.CaptureSkip != null) { DecoBake.CaptureSkipped++; Lg.I("[GPU 장식] 준비가 거절될 열기라 장식 초기값 모으기 건너뜀: " + DecoBake.CaptureSkip); DecoBake.CaptureSkip = null; }
            return __exception;
        }

        static void DepthChanged(scrVisualDecoration __instance)
        { if (Product) { DecoBake.GpuDepthChanged(__instance); DecoBake.GpuOwnedDepthChanged(__instance); } }
        static void SceneChanged(UnityEngine.SceneManagement.Scene oldScene, UnityEngine.SceneManagement.Scene newScene) => End("화면 전환");
        static void Ending(MethodBase __originalMethod) => End(__originalMethod.Name);

        static void Prepared(List<scrFloor> __0)
        {
            if (!Product || Main.Config.GpuDeco != 1) return;
            // A new PrepVfx is the sole retry boundary. Nothing may prepare during play.
            CancelPending("새 준비");
            if (!lifetime.TryPrepare()) return;
            reported = orderReported = cleanupPending = false;
            Preparing = true;
#if AUTOTEST
            bool ready = false;
            DecoBake.BeginPlayerPrepTiming(Main.Config.GpuDecoFastPrepare);
            long prepStart = Stopwatch.GetTimestamp();
#endif
            try
            {
                string level = ADOBase.customLevel ? ADOBase.customLevel.levelPath : null;
                if (Main.Config.LoadBEarlyGpuCheck && !scnEditor.instance && ImagePrefetch.GpuMapState(level) == -1)
                {
                    Skip("맵의 GPU 장식 상태 -1");
                    DecoBake.ReleasePlayerLevel();
                    cleanupPending = false;
                    return;
                }
                if (!FastMove.Installed || !FastMove.Enabled || !DecoAnim.Active || !ZeroTween.CanEase)
                    throw new InvalidOperationException("장식 이동 최적화가 꺼져 있음");
                // Quartz 최적화 모듈은 파티클·히트음·텍스처·카메라만 고친다(장식 setter 0곳, 2026-11-01 Arche 로그). 실제 겹침은 setter 패치 검사로 본다.
                if (DecoBake.ForeignSetter()) throw new InvalidOperationException("다른 모드의 장식 처리와 겹침");
                if (Screen.width <= 0 || Screen.height <= 0) throw new InvalidOperationException("화면 크기를 확인할 수 없음");
                {
                    int decoTotal = scrDecorationManager.instance ? scrDecorationManager.instance.allDecorations.Count : 0;
                    if (decoTotal < Main.Config.GpuDecoMinDecorations)
                        throw new InvalidOperationException("장식 " + decoTotal + "개 < 기준 " + Main.Config.GpuDecoMinDecorations + "개: 이 맵에서는 이득이 없어 원래 경로 사용");
                }
                var camera = GpuDecoScene.FindMain();
                if (!camera.orthographic || camera.stereoEnabled || camera.rect != new Rect(0, 0, 1, 1))
                    throw new InvalidOperationException("지원하지 않는 카메라 설정 (직교 "+camera.orthographic+", 렌더 텍스처 "+(camera.targetTexture?camera.targetTexture.name:"없음")+", VR "+camera.stereoEnabled+", 영역 "+camera.rect+")");
                if (UnityEngine.Object.FindObjectsByType<SortingGroup>(FindObjectsInactive.Include, FindObjectsSortMode.None).Any(g => g.isActiveAndEnabled))
                    throw new InvalidOperationException("정렬 그룹 사용 중");
                if (!DrawCollapsePolicy.PartialMaskAdmit && UnityEngine.Object.FindObjectsByType<SpriteMask>(FindObjectsInactive.Include, FindObjectsSortMode.None).Any(m => m.enabled && m.gameObject.activeInHierarchy))
                    throw new InvalidOperationException("스프라이트 마스크 사용 중");
#if AUTOTEST
                long heap0 = GC.GetTotalMemory(false) / 1048576;
#endif
                long heapBeforePrep = GC.GetTotalMemory(false) >> 20;
                // 맵 내용으로 정해지는 거절(G2)은 같은 맵·같은 이미지 한도에서 다시 해도 같다. HELLO 2026·Windflower 는 텍스처 배열을
                // 다 만든 뒤 마지막 검사(직접 텍스처 81 > 한도 48)에서 거절돼 다시 하기마다 1.5초 + 0.6초 프레임이 생겼다.
                // 편집기(12-24): 재생할 때마다 끝까지 모으고 거절했다(DD 0.4~0.6초, HELLO 0.07초). 저장된 그대로면 파일 기록으로, 고치는 중이면 장식·이벤트 수가 같은 동안만 기억한다.
                // 거절은 원래 경로로 도는 것이라 잘못 기억해도 화면은 같고, 저장하거나 수가 바뀌면 다시 해 본다.
                bool editor = scnEditor.instance != null, unsaved = editor && Unsaved(scnEditor.instance);
                string failKey = editor && !EditorFailMemo ? null : (editor ? "ed|" + (unsaved ? EventCount() + "|" : "") : "") + ADOBase.levelPath + "|" + (scrDecorationManager.instance ? scrDecorationManager.instance.allDecorations.Count : 0)
                    + "|" + Main.Config.ImageMaxSide + "|" + VramGuard.CurrentCap + "|" + Screen.width + "x" + Screen.height
                    + "|" + Main.Config.GpuDecoImages + "|" + ImagePrefetch.FitActive + "|" + Main.Config.LoadBEarlyGpuCheck
                    + "|" + Main.Config.GpuDecoMinWorkPeak + "|" + Main.Config.GpuDecoMinOwnedPercent;
                if (failKey != null && failKey == lastFailKey) throw new InvalidOperationException(lastFailReason + " (같은 맵 다시: 준비 건너뜀)");
                string diskKey = failKey != null && !unsaved ? DiskFailKey(failKey) : null;
                string diskReason = diskKey != null ? DiskFailGet(diskKey) : null;
                if (diskReason != null) { lastFailKey = failKey; lastFailReason = diskReason; throw new InvalidOperationException(diskReason + " (지난 실행에서 같은 맵·같은 설정 거절: 준비 건너뜀)"); }
                if (CanSlice(level, failKey, editor))
                {
                    pending = DecoBake.PreparePlayerSteps(__0); pendingKey = failKey; pendingHeap = heapBeforePrep; pendingFrames = 0; pendingWorst = 0;
#if AUTOTEST
                    pendingFrom = prepStart;
#endif
                    Lg.I("[GPU 장식] 준비를 시작 키 화면 뒤에서 나눠 함");
                    return;
                }
                try { DecoBake.PreparePlayer(__0); }
                catch (Exception pe) when (failKey != null && pe.Message.Contains("G2:")) { lastFailKey = failKey; lastFailReason = pe.Message; DiskFailPut(diskKey, pe.Message); throw; }
                lastFailKey = null;
#if AUTOTEST
                {
                    long heap1 = GC.GetTotalMemory(false) / 1048576;
#if AUTOTEST
                GcControl.Trace("GPU 장식 준비 끝");
#endif
                    Lg.I("[GPU 장식] 준비로 늘어난 관리 힙: " + heap0 + "MB -> " + heap1 + "MB (+" + (heap1 - heap0) + "MB) | 단계별: " + DecoBake.hpSb);
                }
#endif
                Finished(heapBeforePrep);
#if AUTOTEST
                ready = lifetime.Prepared && !lifetime.Blocked;
                Lg.I("[GPU 장식] 준비 완료 (막힘 " + lifetime.Blocked + ", 준비됨 " + lifetime.Prepared + ")");
#endif
            }
            catch (Exception e)
            {
                DecoBake.PrepStage("failure_cleanup");
#if AUTOTEST
                Lg.I("[GPU 장식] 준비 예외: " + e);
#endif
                Skip(e.Message); DecoBake.ReleasePlayerLevel(); cleanupPending=false;
            }
            finally
            {
                Preparing = false;
#if AUTOTEST
                if (pending == null) DecoBake.EndPlayerPrepTiming(ready); else DecoBake.PausePlayerPrepTiming();
                if (pending == null)
                Lg.I(FormattableString.Invariant($"LOADB_GPU fit={ImagePrefetch.FitActive} ready={lifetime.Prepared} blocked={lifetime.Blocked} ms={(Stopwatch.GetTimestamp() - prepStart) * 1000.0 / Stopwatch.Frequency:F3}"));
#endif
            }
        }

        static void Finished(long heapBefore)
        {
            DecoBake.PrepStage("post_prepare_gc");
            long grown = (GC.GetTotalMemory(false) >> 20) - heapBefore;
            lifetime.Ready();
            GcControl.CleanAfterPrepare(grown);
            DecoBake.PrepStage("adoption_hook");
            DecoBake.EnsureNativeAdoptionHook();
        }

        // ── 준비를 시작 키 화면 뒤에서 나눠 하기 (2026-12-26) ──
        // 게임 화면에서는 이 준비(Arche 2.3초, Exit 0.6초)가 끝나야 "아무 키나 누르기" 화면이 나왔다. 준비가 하는 일은 맵 내용과 장식의 처음 상태를
        // 읽어 표와 버퍼를 만드는 것이라, 화면을 먼저 보여 주고 키를 기다리는 동안 프레임마다 조금씩 한다. 키를 먼저 누르면 남은 것을 그 자리에서
        // 끝내고(곡 시계가 시작되기 전) 바로 켠다: 지금보다 늦어지는 경우는 없다. 지난번에 끝까지 준비된 맵만 나눈다(처음 보는 맵은 거절될 수 있고
        // 거절은 기록해야 하므로 원래대로 한 번에).
        internal static bool WaitSlices = true; internal static float WaitSliceMs = 20f;
        static IEnumerator pending; static string pendingKey, sliceFailedKey; static long pendingHeap; static int pendingFrames; static double pendingWorst; static bool stepping;
#if AUTOTEST
        static long pendingFrom;
#endif
        internal static bool Pending => pending != null;
        static bool CanSlice(string level, string failKey, bool editor)
        {
            if (!WaitSlices || editor || scnEditor.instance || !ADOBase.isScnGame || failKey == null || failKey == sliceFailedKey || DecoBake.PlayerPrepLikelyKept || !DrawCollapsePolicy.PreStartActivate) return false;
            var c = ADOBase.controller; var song = scrConductor.instance;
            return c && c.gameworld && song && !song.hasSongStarted && ImagePrefetch.GpuMapState(level) == 1;
        }
        static void CancelPending(string why)
        {
            if (pending == null) return;
            var p = pending; pending = null;
            try { (p as IDisposable)?.Dispose(); } catch { }
            DecoBake.PrepSliced = false;
#if AUTOTEST
            DecoBake.EndPlayerPrepTiming(false);
#endif
            Lg.I("[GPU 장식] 나눠 하던 준비 취소: " + why);
            try { DecoBake.ReleasePlayerLevel(); } catch (Exception e) { Skip("준비 취소: " + e.Message); }
        }
        // 한 프레임 몫. whole 이면 끝까지
        static void StepPending(bool whole)
        {
            if (pending == null) return;
            long from = Stopwatch.GetTimestamp(); bool done = false;
            Preparing = stepping = true;
#if AUTOTEST
            DecoBake.ResumePlayerPrepTiming();
#endif
            try
            {
                DecoBake.PrepSliced = !whole; DecoBake.PrepSliceEnd = from + (long)(WaitSliceMs * Stopwatch.Frequency / 1000);
                bool more = pending.MoveNext();
                while (whole && more) more = pending.MoveNext();
                if (lifetime.Blocked) throw new InvalidOperationException("준비하는 동안 제외됨");
                if (!more) { pending = null; done = true; Finished(pendingHeap); }
            }
            catch (Exception e)
            {
                pending = null; sliceFailedKey = pendingKey;   // 다음에는 한 번에 한다: 맵 때문에 거절된 것이면 그때 기록된다
                DecoBake.PrepStage("failure_cleanup");
#if AUTOTEST
                Lg.I("[GPU 장식] 준비 예외: " + e);
#endif
                Skip(e.Message); DecoBake.ReleasePlayerLevel(); cleanupPending = false;
            }
            finally { Preparing = stepping = false; DecoBake.PrepSliced = false; }
            pendingFrames++; pendingWorst = Math.Max(pendingWorst, (Stopwatch.GetTimestamp() - from) * 1000.0 / Stopwatch.Frequency);
#if AUTOTEST
            if (pending != null) { DecoBake.PausePlayerPrepTiming(); return; }
            DecoBake.EndPlayerPrepTiming(done && lifetime.Prepared && !lifetime.Blocked);
            Lg.I(FormattableString.Invariant($"[GPU 장식] 나눠 한 준비 끝: {pendingFrames}프레임, 한 번에 가장 오래 {pendingWorst:F0}ms, 시작부터 {(Stopwatch.GetTimestamp() - pendingFrom) * 1000.0 / Stopwatch.Frequency:F0}ms, 키로 끝냄 {whole}, 준비됨 {lifetime.Prepared} 막힘 {lifetime.Blocked}"));
#endif
        }
        // 시작 키가 눌렸다(scrCountdown.ShowGetReady: 곡 시계를 다시 맞추기 직전). 남은 준비를 끝내고 곡 전에 켠다
        static void StartKey()
        {
            if (pending == null) return;
            try { StepPending(true); TryStart(); }
            catch (Exception e) { Skip("시작 키: " + e.Message); }
        }

        static string lastFailKey, lastFailReason;
        internal static bool EditorFailMemo = true;
        static AccessTools.FieldRef<scnEditor, bool> unsavedRef;
        static bool Unsaved(scnEditor e)
        {
            try { if (unsavedRef == null) unsavedRef = AccessTools.FieldRefAccess<scnEditor, bool>("_unsavedChanges"); return unsavedRef(e); } catch { return true; }
        }
        static int EventCount() { try { return ADOBase.customLevel.levelData.levelEvents.Count; } catch { return -1; } }
        // 맵 내용으로 정해지는 거절(G2)을 실행 사이에도 기억한다(12-14: 새로 켠 게임에서 처음 열 때마다 끝까지 준비하고 거절 - Arche 2.5초, DD 1.3초,
        // HELLO 0.75초). 키 = 위 failKey + 맵 파일 크기·수정 시각 + 모드 빌드(MVID). 맵을 고치거나 모드가 바뀌면 다시 해 본다.
        internal static bool DiskFailMemo = true;
        static Dictionary<string, string> diskFails;
        static string DiskFailPath { get { return System.IO.Path.Combine(Main.Entry.Path, "gpudeco-skip.txt"); } }
        static string DiskFailKey(string failKey)
        {
            if (!DiskFailMemo) return null;
            try
            {
                var fi = new System.IO.FileInfo(ADOBase.levelPath);
                if (!fi.Exists) return null;
                return failKey + "|" + fi.Length + "|" + fi.LastWriteTimeUtc.Ticks + "|" + typeof(GpuDecoPlayer).Module.ModuleVersionId;
            }
            catch { return null; }
        }
        static void DiskFailLoad()
        {
            if (diskFails != null) return;
            diskFails = new Dictionary<string, string>(StringComparer.Ordinal);
            try
            {
                if (!System.IO.File.Exists(DiskFailPath)) return;
                foreach (var line in System.IO.File.ReadAllLines(DiskFailPath, System.Text.Encoding.UTF8))
                {
                    int t = line.IndexOf('\t'); if (t <= 0) continue;
                    diskFails[line.Substring(0, t)] = line.Substring(t + 1);
                }
            }
            catch { }
        }
        static string DiskFailGet(string key)
        {
            if (key == null) return null;
            DiskFailLoad();
            return diskFails.TryGetValue(key, out var r) ? r : null;
        }
        static void DiskFailPut(string key, string reason)
        {
            if (key == null || reason == null) return;
            try
            {
                DiskFailLoad();
                string mvid = "|" + typeof(GpuDecoPlayer).Module.ModuleVersionId;
                var keep = new List<string>();
                foreach (var kv in diskFails) if (kv.Key.EndsWith(mvid, StringComparison.Ordinal) && kv.Key != key) keep.Add(kv.Key + "\t" + kv.Value);   // 지난 빌드 기록은 버림
                if (keep.Count > 300) keep.RemoveRange(0, keep.Count - 300);
                string one = reason.Replace('\n', ' ').Replace('\r', ' ').Replace('\t', ' ');
                diskFails[key] = one;
                keep.Add(key + "\t" + one);
                System.IO.File.WriteAllLines(DiskFailPath, keep, new System.Text.UTF8Encoding(false));
            }
            catch { }
        }
        static AccessTools.FieldRef<scrController, States> stateRef;
        static States CurrentState(scrController c)
        {
            if (stateRef == null) stateRef = AccessTools.FieldRefAccess<scrController, States>("currentState");
            return stateRef(c);
        }
        static void BeforeControllerUpdate() => TryStart();
        // 에디터 재생에서는 scrController.Update 앞 후크가 불리지 않아 Tick 에서도 같은 시도를 한다(한 번만 켜진다).
        // 편집기 재생을 첫 타일부터 시작할 때: 준비가 끝난 바로 그 프레임의 LateUpdate 뒤(그리기 전)에 켠다(2026-12-29).
        // 예전에는 곡 시계가 시작된 뒤(두 프레임쯤 뒤) 켜서, 화면이 한 번 나온 다음 0.13초(Arche) 더 멈췄다. 첫 켜기에는 셰이더를 만들며
        // 렌더 스레드를 기다리는 0.16초가 더 붙었다. 게임 화면이 시작 키 전에 켜는 것(preStart)과 같은 길이다. 중간 타일부터면 따라잡기가 있어 예전대로.
        internal static bool EditorEarly = true; internal static int EditorEarlyStarts; static bool editorReady; internal static bool EditorReadyNow { get { return editorReady; } }
        internal static void EditorReady()
        {
            if (!EditorEarly || !Product || !RuntimeInitialized || pending != null || lifetime.Blocked || !lifetime.Prepared || lifetime.Attempted) return;
            var e = scnEditor.instance; if (!e || !e.playMode || GCS.checkpointNum != 0) return;
            editorReady = true;
            try { TryStart(); if (lifetime.Attempted && !lifetime.Blocked && DecoBake.GpuLiveActive) EditorEarlyStarts++; }
            finally { editorReady = false; }
        }
        static void TryStart()
        {
            if (!Product || lifetime.Blocked || !lifetime.Prepared) return;
            var c = ADOBase.controller; var song = scrConductor.instance;
            bool preStart = DrawCollapsePolicy.PreStartActivate && c && c.gameworld && !c.paused && (editorReady || !(scnEditor.instance) && CurrentState(c) == States.Start); // 시작 키 전에는 따라잡을 효과가 없다(InCatchUp 은 다시 하기 뒤 몇 초 켜져 있어 활성화가 키를 누른 뒤로 밀렸다)
#if AUTOTEST
            if (c && song && !song.hasSongStarted && lifetime.Prepared && !lifetime.Attempted && (Time.frameCount % 240) == 0)
                Lg.I("[GPU 장식] 시작 전 대기 점검: preStart " + preStart + " gameworld " + c.gameworld + " paused " + c.paused + " 상태 " + CurrentState(c) + " 따라잡기 " + EffectBudget.InCatchUp + " 에디터 " + (bool)scnEditor.instance + " 오디오정지 " + AudioListener.pause + " timeScale " + Time.timeScale);
#endif
            if (!c || !song || (!song.hasSongStarted && !preStart) || !c.gameworld || c.paused || AudioListener.pause || Time.timeScale <= 0) return;
            if (scnEditor.instance && !scnEditor.instance.playMode) return;
            // 시작 직후 60프레임(따라잡기)에는 효과가 원본 경로로 도는 순간이 있어, 그때 켜면 곧바로 원본으로 복귀한다(편집기 중간 시작).
            // 이어받기가 켜져 있으면 따라잡는 중에 만들어진 네이티브 트윈도 GPU 가 받으므로 기다리지 않는다(로딩으로 멈춘 첫 프레임 바로 뒤에 켜서, 곡 0.6초의 190ms 끊김을 로딩에 붙인다).
            if (!editorReady && song.songposition_minusi > 0.5 && (DrawCollapsePolicy.AdoptNativeTweens && DrawCollapsePolicy.ActivateInCatchUp ? EffectBudget.InReplay : EffectBudget.InCatchUp)) return;
            if (!lifetime.TryActivate()) return;
            // 첫 타일을 치기 전이면(현재 타일 0) 이 프레임의 켜기 비용은 곡 시작 처리로 본다.
            try { var fl = c.currFloor; if (fl != null && fl.seqID == 0) PerfOverlay.GraceForGpuDecoStart(); } catch { }
            try { DecoBake.StartPlayer(); }
            catch (DecoBake.GpuActivationDeferredException) { lifetime.Retry(); }
            catch (Exception e)
            {
#if AUTOTEST
                Lg.I("[GPU 장식] 켜기 예외: " + e);
#endif
                Skip(e.Message); DecoBake.ReleasePlayerLevel(); cleanupPending=false;
            }
        }

        internal static void Tick()
        {
            if (!Product || !RuntimeInitialized) return;
            if (cleanupPending) { cleanupPending=false; DecoBake.ReleasePlayerLevel(); }
            if (lifetime.Blocked) return;
            if (pending != null)
            {
                var song = scrConductor.instance;
                if (!song || !song.hasSongStarted) { StepPending(false); return; }
                CancelPending("곡이 이미 시작됨");   // 곡 중에는 준비하지 않는다(시작 키를 거치지 않은 경우)
            }
            TryStart();
            if (lifetime.Blocked) return;
            if (lifetime.Attempted && !DecoBake.GpuLiveActive) { Skip("원본 장식 처리로 복귀함"); DecoBake.ReleasePlayerLevel(); return; }
            if (lifetime.Prepared) DecoBake.Tick();
        }
        internal static void Skip(string reason)
        {
            if (pending != null && !stepping) CancelPending(reason);   // 나눠 하는 중에 제외로 정해지면 StepPending 이 마무리한다
            lifetime.Fail();
            cleanupPending = RuntimeInitialized;
            if (reported) return;
            reported = true;
            try
            {
                if (ADOBase.customLevel && !scnEditor.instance)
                    ImagePrefetch.NoteGpuDecoSkip(ADOBase.customLevel.levelPath, reason.Contains("texture coverage") || reason.Contains("직접 텍스처"));
            }
            catch { }
            Lg.I("[GPU 장식] 건너뜀: " + reason.Replace('\r', ' ').Replace('\n', ' '));
        }
        internal static void OrderViolation(string reason)
        {
            if (orderReported) return;
            orderReported = true;
            Lg.I("[GPU 장식] 순서 점검: " + reason);
        }
        internal static void End(string reason)
        {
            if (!Product || !RuntimeInitialized) return;
#if AUTOTEST
            Lg.I("[GPU 장식] 종료 후크: " + reason + " | 준비됨 " + lifetime.Prepared + " 시도함 " + lifetime.Attempted + " 막힘 " + lifetime.Blocked + " 준비중 " + Preparing);
#endif
            // 죽음·완주 순간에는 되돌리지 않는다: 켜 둔 채 결과 화면을 그리고, 다시 하기·나가기·편집기 복귀 같은 전환(어차피 멈추는 순간)에서 되돌린다.
            // 마지막 타일·죽는 프레임의 약 40~55ms 복원 멈춤이 없어진다.
            if (DrawCollapsePolicy.DeferEndOnResult && DecoBake.GpuLiveActive && lifetime.Attempted
                && (reason == "FailAction" || reason == "Fail2Action" || reason == "OnLandOnPortal"))
            {
#if AUTOTEST
                Lg.I("[GPU 장식] 종료를 전환 때로 미룸: " + reason);
#endif
                return;
            }
            CancelPending(reason);
            lifetime.NewRound();
            cleanupPending=false;
            // 맵을 벗어나거나 새로 불러올 때만 준비 결과를 버린다. 다시 하기·죽음·편집기 정지 등은 원본으로 되돌리기만 하고 GPU 준비를 남긴다.
            bool full = reason == "화면 전환" || reason == "ForgetLevel" || reason == "QuitToMainMenu" || reason == "QuitToMenu";
            try { if (full) DecoBake.ReleasePlayerLevel(); else DecoBake.EndRoundPlayerKeep(); }
            catch (Exception e) { Skip("종료 복원: " + e.Message); }
        }
        internal static void Shutdown()
        {
            lastFailKey = null;
#if AUTOTEST
            DecoBake.ResetMapUploadExperiment();
            DecoBake.LoadBGpuCoverageShadow = false;
#endif
            DrawCollapsePolicy.ImageArrayReuse=false;
            DrawCollapsePolicy.ImageArrayGpuOnly=false;
            if (!Product)
            {
#if AUTOTEST
                DecoBake.ResetSingleArrayExperiment();
#endif
                return;
            }
            UnityEngine.SceneManagement.SceneManager.activeSceneChanged -= SceneChanged;
            hooks?.Unhook(Owner); hooks = null;
            CancelPending("끄기");
            try { if (RuntimeInitialized) { DecoBake.ReleasePlayerLevel(); DecoBake.Shutdown(); } }
            finally
            {
#if AUTOTEST
                DecoBake.ResetSingleArrayExperiment();
#endif
                Product = false; GpuDecoGpu.AlphaEarlyOut = 0; lifetime.Fail(); cleanupPending = false;
            }
        }
    }

    internal static partial class DecoBake
    {
        // Prevent beforefieldinit from allocating tables at a guarded call site.
        static DecoBake() { }
        private static string TableFingerprint()
        {
            using (var hash = SHA256.Create())
            using (var sink = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write))
            using (var writer = new BinaryWriter(sink, Encoding.UTF8, true))
            {
                writer.Write(table.Pitch); writer.Write(table.TweenScale);
                for (int d = 0; d < table.Decorations.Length; d++)
                {
                    writer.Write(table.Decorations[d].Reasons.Count == 0);
                    foreach (float v in table.Decorations[d].Initial) writer.Write(v);
                    for (int c = 0; c < 16; c++)
                    {
                        var track = table.Tracks[d*16+c]; writer.Write(track.Length);
                        foreach (var s in track)
                        { writer.Write(s.T0); writer.Write(s.Duration); writer.Write(s.Start); writer.Write(s.End);
                          writer.Write(s.Target); writer.Write(s.Ease); writer.Write(s.Over); writer.Write(s.Period); }
                    }
                }
                writer.Flush(); sink.FlushFinalBlock();
                return BitConverter.ToString(hash.Hash).Replace("-", "");
            }
        }
        internal static bool ForeignSetter()
        {
            return new[] { typeof(scrDecoration), typeof(scrVisualDecoration), typeof(scrParallax), typeof(ffxMoveDecorationsPlus) }
                .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                .Where(m => m.Name.StartsWith("Set", StringComparison.Ordinal) || m.Name == "Setup" || m.Name == "UpdatePosition" || m.Name == "StartEffect")
                .Any(m => Foreign.Blocks("GPU 장식", m));
        }
        internal static bool CpuAdopting
        {
            get
            {
#if DEV || AUTOTEST
                return Adopting;
#else
                return false;
#endif
            }
        }
        internal static bool SkipGpuOrAdopt(ffxMoveDecorationsPlus fx,scrDecoration d,int keys)
        {
#if DEV || AUTOTEST
            return SkipAdopt(fx,d,keys);
#else
            return GpuLiveSkip(fx,d,keys);
#endif
        }
        internal static void EnablePlayer()
        {
            enabled = true;
            gpuImageCandidate = Main.Config.GpuDecoImages == 1;
            gpuImageOwn = true;
        }
        // 라운드 사이에 남겨 두는 GPU 준비 결과의 식별값과, 통합 구간 계획의 준비 시점 상태.
        static ulong gpuPreparedHash;
        // 편집기: 위 해시에는 깊이·합성 방식·고정 그림·타일 반복처럼 GPU 에 올린 내용만 바꾸는 설정이 들어 있지 않다. 장식 이벤트 전체의 지문과
        // 이미지 목록의 바뀐 횟수(파일을 고쳐 다시 읽은 것)까지 지난 준비와 같을 때만 그 준비를 다시 쓴다. 게임 화면에서는 고칠 수 없어 보지 않는다.
        static long gpuPreparedDeco; internal static bool DecoSigOn = true;
        static long EditorDecoSig()
        {
            if (!DecoSigOn || !scnEditor.instance) return 0;
            unchecked { return LoadFix.DecorationFingerprint() * 1099511628211L ^ FastMove.SpriteListVersion(); }
        }
        static bool[] gpuCollapseIncludedPrepared;
        static bool gpuReusedRound;
        static readonly List<int> gpuFallbackExcludedItems=new List<int>();
        static readonly List<GpuLiveRow> gpuFallbackBarrierRows=new List<GpuLiveRow>();

        // 표·이벤트·이미지 예약의 내용 해시(검증용 SHA256 은 5초라 가벼운 FNV-1a). 같으면 GPU 준비 결과를 재사용할 수 있다.
        static ulong PlayerSetupHash()
        {
            unchecked
            {
                ulong h = 14695981039346656037UL;
                void M(ulong v) { h ^= v; h *= 1099511628211UL; }
                void F(float v) => M((uint)BitConverter.SingleToInt32Bits(v));
                M((ulong)table.Decorations.Length); M((ulong)table.Supported); M((ulong)table.Events); M((ulong)table.Segments); F(table.Pitch); F(table.TweenScale);
                for (int d = 0; d < table.Decorations.Length; d++)
                {
                    var dec = table.Decorations[d];
                    M((ulong)dec.Id); M((ulong)dec.Reasons.Count);
                    foreach (float v in dec.Initial) F(v);
                    F(dec.OriginalX); F(dec.OriginalY); F(dec.GlobalX); F(dec.GlobalY); F(dec.ScaleUnitsX); F(dec.ScaleUnitsY);
                    for (int c = 0; c < 16; c++)
                    {
                        var track = table.Tracks[d * 16 + c]; M((ulong)track.Length);
                        for (int k = 0; k < track.Length; k++)
                        {
                            var sg = track[k];
                            M((ulong)BitConverter.DoubleToInt64Bits(sg.T0)); F(sg.Duration); F(sg.Start); F(sg.End); F(sg.Target); F(sg.Over); F(sg.Period);
                            M((ulong)sg.Ease); M((ulong)sg.Source); M(sg.Replacement ? 1UL : 0UL);
                        }
                    }
                }
                if (baselineEvents != null)
                    for (int i = 0; i < baselineEvents.Length; i++)
                    {
                        var e = baselineEvents[i];
                        M((ulong)BitConverter.DoubleToInt64Bits(e.T0)); F(e.Duration); M((ulong)e.Ease); M((ulong)e.Source);
                        M(e.RelativePosition ? 1UL : 0UL); M(e.ResetGlobalOrigin ? 1UL : 0UL);
                        if (e.Targets != null) { M((ulong)e.Targets.Length); foreach (int t in e.Targets) M((ulong)t); }
                        if (e.Values != null) foreach (float v in e.Values) F(v);
                    }
                if (baselineVisualFlags != null) for (int i = 0; i < baselineVisualFlags.Length; i++) M((ulong)baselineVisualFlags[i]);
                if (baselineImageSelectors != null)
                    for (int i = 0; i < baselineImageSelectors.Length; i++)
                    {
                        var sel = baselineImageSelectors[i];
                        if (sel == null) { M(0); continue; }
                        M((ulong)sel.Length); for (int k = 0; k < sel.Length; k++) M(sel[k]);
                    }
                return h == 0 ? 1UL : h;
            }
        }
        static bool SameBaselineObjects(IList<scrDecoration> a, IList<scrDecoration> b)
        {
            if (a == null || b == null || a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++) if (!a[i] || !b[i] || !ReferenceEquals(a[i], b[i])) return false;
            return true;
        }
        static bool playerPrepReuseEnabled = true, playerPrepKept;
        static scnGame playerPrepGame;
        static LevelData playerPrepLevel;
        static ulong playerPrepFingerprint;
#if AUTOTEST
        static bool playerPrepVerify;
#endif
        // Only a game-screen retry may retain a CPU snapshot. This is a cheap
        // change detector, not a deep hash of every mutable LevelEvent field.
        static ulong PlayerPrepFingerprint(List<scrFloor> floors)
        {
            var game = ADOBase.customLevel;
            var data = game ? game.levelData : null;
            if (!game || data == null || floors == null
                || data.levelEvents == null || data.decorations == null || !ADOBase.controller
                || scrConductor.instance?.song == null || !scrVfxPlus.instance) return 0;
            unchecked
            {
                ulong h = 14695981039346656037UL;
                void M(ulong v) { h ^= v; h *= 1099511628211UL; }
                void F(float v) => M((uint)BitConverter.SingleToInt32Bits(v));
                void R(object v) => M(v == null ? 0UL : (uint)System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(v));
                void Events(List<LevelEvent> events)
                {
                    R(events); M((ulong)events.Count);
                    // At most 16 evenly spaced events, including both ends.
                    int n = Math.Min(16, events.Count);
                    for (int s = 0; s < n; s++)
                    {
                        var e = events[n == 1 ? 0 : (int)((long)s * (events.Count - 1) / (n - 1))];
                        R(e); if (e == null) continue;
                        M((uint)e.floor); M((uint)e.eventType); R(e.disabled);
                        M(e.disabled == null ? 0UL : (ulong)e.disabled.Count);
                        F(e.Get<float>("angleOffset")); F(e.Get<float>("duration"));
                    }
                }
                R(game); R(data); Events(data.levelEvents); Events(data.decorations);
                F(data.camZoom); F(ADOBase.controller.tileSize);
                M((uint)ADOBase.controller.visualQuality); M(ADOBase.isOfficialLevel ? 1UL : 0UL); M(ADOBase.levelIsMikoSkip ? 1UL : 0UL);
                F(scrConductor.instance.song.pitch); F(DOTween.timeScale);
                F(DOTween.defaultEaseOvershootOrAmplitude); F(DOTween.defaultEasePeriod);
                M((uint)Main.Config.GpuDecoImages); M((ulong)floors.Count);
                for (int i = 0; i < floors.Count; i++)
                {
                    var floor = floors[i];
                    if (!floor || floor.plusEffects == null) return 0;
                    R(floor); M((uint)floor.seqID); M((ulong)BitConverter.DoubleToInt64Bits(floor.entryTime));
                    M((ulong)floor.plusEffects.Count);
                }
                M((ulong)scrVfxPlus.instance.effects.Count);
                return h == 0 ? 1UL : h;
            }
        }
        static void ForgetPlayerPrepIdentity()
        {
            playerPrepKept = false; playerPrepFingerprint = 0;
            playerPrepGame = null; playerPrepLevel = null;
        }
        // Do not clear the retained GPU image plan here: the existing setup hash
        // still decides whether the freshly collected data can use GPU resources.
        static void ClearPlayerPrepSnapshot()
        {
            ForgetPlayerPrepIdentity();
            baselineObjects = null; baselineIds = null; baselineDecorations = null; baselineEvents = null;
            baselineVisualFlags = null; baselineImageSelectors = null; editorSnap = null;
            baselineSupported = -1; baselineSortedCount = 0;
            table = null; effectList = null; prepEffectSnapshot = null; prepFloors = null;
        }
        static bool TryReusePlayerPreparation(List<scrFloor> floors, long decoSig)
        {
            bool editor = scnEditor.instance; EditorWhy = editor ? "준비 결과 없음" : "";
            if (!playerPrepReuseEnabled || !playerPrepKept || editor && !EditorReuse || gpuRecoveryBlocked || !gpuLastRestoreComplete
                || status.StartsWith("중단:", StringComparison.Ordinal) || collector != null || job != null
                || !ReferenceEquals(playerPrepGame, ADOBase.customLevel) || !playerPrepGame
                || !ReferenceEquals(playerPrepLevel, playerPrepGame.levelData) || playerPrepFingerprint == 0
                || table == null || baselineIds == null || baselineDecorations == null || baselineEvents == null
                || baselineVisualFlags == null || baselineImageSelectors == null || prepEffectSnapshot == null
                || !manager || !ReferenceEquals(manager, scrDecorationManager.instance) || initial.Count == 0
                || !SameBaselineObjects(baselineObjects, manager.allDecorations)
                || !SameBaselineObjects(gpuLiveBaseline, baselineObjects)) return false;
            try
            {
                EditorWhy = "타일 시각이나 설정";
                if (PlayerPrepFingerprint(floors) != playerPrepFingerprint) return false;
                if (editor && (EditorWhy = EditorDifference(floors, decoSig)) != null) return false;
                ValidateBaseline();
                var effects = scrVfxPlus.instance.effects;
                if (editor) prepEffectSnapshot = DecoBakeCore.CaptureSchedule(effects, MaxEvents);   // 장식 효과의 순서는 위에서 견줬고, 필터처럼 새로 만든 것만 다르다
                else
                {
                    if (effects.Count != prepEffectSnapshot.Length) return false;
                    for (int i = 0; i < effects.Count; i++)
                        if (!effects[i] || !ReferenceEquals(effects[i], prepEffectSnapshot[i])) return false;
                }
                // New generation/clock, same immutable table. Bind the current
                // live list; PrepVfx may have replaced its List wrapper.
                CancelBuild(true);
                effectList = effects; prepFloors = floors; ready = true;
                status = "준비됨 (수집·표 재사용)"; if (editor) EditorReused++;
                playerPrepKept = false;
                return true;
            }
            catch { return false; } // An uncertain identity always takes full collection.
        }
#if AUTOTEST
        static ulong PlayerPrepInitialHash()
        {
            unchecked
            {
                ulong h = 14695981039346656037UL;
                foreach (var d in table.Decorations) foreach (float v in d.Initial)
                    h = (h ^ (uint)BitConverter.SingleToInt32Bits(v)) * 1099511628211UL;
                return h;
            }
        }
        static bool VerifyPlayerPreparation(List<scrFloor> floors)
        {
            // Clear baseline too: Collect's baseline branch only recompiles the
            // old snapshot and would not independently verify collection.
            ulong expected = PlayerSetupHash(), expectedInitial = PlayerPrepInitialHash();
            var expectedObjects = baselineObjects;
            var saved = (Ids: baselineIds, Decorations: baselineDecorations, Events: baselineEvents,
                Flags: baselineVisualFlags, Selectors: baselineImageSelectors, Table: table,
                Schedule: prepEffectSnapshot, Sorted: baselineSortedCount, Supported: baselineSupported);
            int expectedCount = table.Decorations.Length; var savedSnap = editorSnap; ulong savedPrint = playerPrepFingerprint;
            ClearPlayerPrepSnapshot();
            BeginPrepCollection(floors, true);
            while (collector != null) { if (!collector.MoveNext()) collector = null; }
            if (job != null) job.GetAwaiter().GetResult();
            Tick();
            RequireLive(ready && table != null, status);
            int differences = 0;
            if (PlayerSetupHash() != expected) differences++;
            if (!SameBaselineObjects(expectedObjects, baselineObjects)) differences++;
            if (table.Decorations.Length != expectedCount) differences++;
            if (PlayerPrepInitialHash() != expectedInitial) differences++;
            Lg.I("[GPU 장식] 준비 재사용 검증: " + (differences == 0 ? "같음" : "다름") + " " + differences);
            if (differences != 0)
            {
                playerPrepReuseEnabled = playerPrepVerify = false;
                // The current table is already the independently collected
                // fallback. Force rebuilding GPU resources from it as well.
                return false;
            }
            // Agreement verifies the retained path itself: continue with the
            // original table/arrays, not the throwaway verification result.
            baselineObjects = expectedObjects; baselineIds = saved.Ids;
            baselineDecorations = saved.Decorations; baselineEvents = saved.Events;
            baselineVisualFlags = saved.Flags; baselineImageSelectors = saved.Selectors;
            table = saved.Table; prepEffectSnapshot = saved.Schedule;
            baselineSortedCount = saved.Sorted; baselineSupported = saved.Supported;
            editorSnap = savedSnap; playerPrepFingerprint = savedPrint;
            return true;
        }
#endif
#if AUTOTEST
        static long hpMark, prepMarkTicks;
        internal static readonly System.Text.StringBuilder hpSb = new System.Text.StringBuilder();
        static void HpMark(string n)
        {
            long now = Stopwatch.GetTimestamp(), heap = GC.GetTotalMemory(false) >> 20;
            hpSb.Append(FormattableString.Invariant($"{n} {(now - prepMarkTicks) * 1000.0 / Stopwatch.Frequency:F1}ms/{heap - hpMark}MB | "));
            hpMark = heap; prepMarkTicks = now;
        }
#else
        static void HpMark(string n){}
#endif
        internal static void PreparePlayer(List<scrFloor> floors) { var steps = PreparePlayerSteps(floors); while (steps.MoveNext()) { } }
        // 다시 하기처럼 앞 준비를 그대로 쓰는 경우인가(그러면 나눌 것이 없다)
        internal static bool PlayerPrepLikelyKept => gpuLivePrepared;
        internal static IEnumerator PreparePlayerSteps(List<scrFloor> floors)
        {
            PrepStage("prep_reuse_check");
            long p0 = Stopwatch.GetTimestamp();
#if AUTOTEST
            hpSb.Clear(); hpMark = GC.GetTotalMemory(false) >> 20; prepMarkTicks = p0;
#endif
            // 파괴된 장식(맵을 다시 불러온 경우) 항목은 정리한다. 살아 있는 것은 처음 Setup 기록을 그대로 쓴다.
            int deadCount = 0;
            if (initial.Count > 0) { var dead = initial.Keys.Where(k => !k).ToArray(); deadCount = dead.Length; foreach (var k in dead) initial.Remove(k); }
            RefreshEdited();
            bool cacheCandidate = gpuLivePrepared && !gpuRecoveryBlocked && gpuLastRestoreComplete && gpuLiveSlices.Count > 0 && gpuScope != null && gpuScope.WholeSong
                && gpuLivePreparedFast == Main.Config.GpuDecoFastPrepare
                && gpuPreparedHash != 0 && gpuLiveManager == manager && manager == scrDecorationManager.instance && CollapseArraysAlive();
            if (!cacheCandidate) { if (gpuLivePrepared || gpuLiveSlices.Count > 0) DisposeBeforePrepare(); gpuScope = GpuDecoScopePlan.Song(); gpuPreparedHash = 0; }
#if AUTOTEST
            Lg.I("[GPU 장식] 메모리: 관리 힙 " + (GC.GetTotalMemory(false) >> 20) + "MB, 프로세스 개인 " + (System.Diagnostics.Process.GetCurrentProcess().PrivateMemorySize64 >> 20)
                + "MB, 유니티 할당 " + (UnityEngine.Profiling.Profiler.GetTotalAllocatedMemoryLong() >> 20) + "MB, 그래픽 드라이버 " + (UnityEngine.Profiling.Profiler.GetAllocatedMemoryForGraphicsDriver() >> 20) + "MB");
#if AUTOTEST
                GcControl.Trace("GPU 장식 준비 시작");
#endif
            Lg.I("[GPU 장식] 준비 시작: 처음 Setup 기록 " + initial.Count + "개 (파괴된 것 " + deadCount + "개 정리), 장식 " + (scrDecorationManager.instance ? scrDecorationManager.instance.allDecorations.Count : -1) + "개, enabled " + enabled + ", 관리자 같음 " + (manager == scrDecorationManager.instance) + ", 준비 결과 재사용 후보 " + cacheCandidate);
#endif
            gpuImageCandidate = Main.Config.GpuDecoImages == 1;
            gpuImageOwn = true;
            GpuDecoNativeBatch.Enabled = true;
            GpuDecoCopy.Enabled = true; GpuDecoCopy.EightUavEnabled = true; GpuDecoCopy.MaskedEnabled = true; // 연구 계획의 nativecopy on8masked 와 같다
            gpuCollapsePrepare = true;
            long decoSig = EditorDecoSig();
            bool prepReuse = cacheCandidate && TryReusePlayerPreparation(floors, decoSig);
#if AUTOTEST
            Lg.I("[GPU 장식] 편집기 표 재사용 " + EditorReused + "번, 이번: " + (prepReuse ? "재사용" : cacheCandidate ? "다시 모음 - " + EditorWhy : "다시 모음 - 지난 준비 없음") + ", 새로 적은 처음 상태 " + ReRecorded);
#endif
            if (!prepReuse)
            {
                PrepStage("collect");
                ClearPlayerPrepSnapshot();
                BeginPrepCollection(floors, true);
                CollectWhole = true;
                try { while (collector != null) { if (!collector.MoveNext()) collector = null; else yield return null; } } finally { CollectWhole = false; tagTargets.Clear(); }
            }
            long p1 = Stopwatch.GetTimestamp();HpMark("수집");
            if (!prepReuse)
            {
                PrepStage("early_trim_submit"); StartEarlyTrim();
                PrepStage("bake_wait_publish");
                while (PrepSliced && job != null && !job.IsCompleted) yield return null;   // 나눠 할 때는 작업 스레드를 기다리지 않고 화면을 돌린다
                if (job != null) job.GetAwaiter().GetResult();
                Tick();
            }
#if AUTOTEST
            if (prepReuse && playerPrepVerify && !VerifyPlayerPreparation(floors))
            {
                prepReuse = cacheCandidate = false;
                DisposeBeforePrepare(); ClearGpuImagePlan(); gpuScope = GpuDecoScopePlan.Song(); gpuPreparedHash = 0;
            }
#endif
            PrepStage("table_checks");
            HpMark("표 만들기");
            long p2 = Stopwatch.GetTimestamp();
            RequireLive(ready && table != null, status);
#if AUTOTEST
            if (!prepReuse) Lg.I("[GPU 장식] PREP_BAKE worker_compile_ms=" + table.CompileMs.ToString("F1", Inv));
            {
                var total = new Dictionary<string, int>(); var only = new Dictionary<string, int>();
                foreach (var row in table.Decorations)
                {
                    foreach (var why in row.Reasons) { total.TryGetValue(why, out int n); total[why] = n + 1; }
                    if (row.Reasons.Count == 1) foreach (var why in row.Reasons) { only.TryGetValue(why, out int n); only[why] = n + 1; }
                }
                Lg.I("[GPU 장식] 표 거부 사유: 장식 " + table.Decorations.Length + "개, 지원 " + table.Supported + "개 | "
                    + string.Join(", ", total.OrderByDescending(kv => kv.Value).Select(kv => kv.Key + " " + kv.Value + "/단독 " + (only.TryGetValue(kv.Key, out int o) ? o : 0))));
            }
#endif
            RequireLive(table.Supported >= GpuDecoPlayerPolicy.MinimumOwned, "지원되는 장식이 적음 (64개 미만)");
            // 지원 비율이 이미 기준 미만이면 맡는 비율도 기준 미만이다. 이미지 계획·GPU 준비 전에 건너뛴다(2026-11-23 DD: 준비 뒤 건너뛰어도 끔보다 4% 느렸다).
            {
                int pct = Main.Config == null ? 0 : Main.Config.GpuDecoMinOwnedPercent;
                int n = table.Decorations.Length;
                RequireLive(n <= 0 || (long)table.Supported * 100 >= (long)n * pct,
                    "지원 장식 " + table.Supported + "/" + n + "개 = " + (n > 0 ? 100L * table.Supported / n : 0) + "% < 기준 " + pct + "%: 맡는 장식이 적어 원래 경로 사용");
            }
            // 매 프레임 훑는 장식이 적은 맵은 텍스처 준비 전에 물러난다. 거절은 G2 라 맵마다 기억되어 다음부터는 표도 만들지 않는다.
            {
                double songEnd = floors.Max(f => f.entryTime);
                var work = prepReuse && WorkCacheOn && ReferenceEquals(workTable, table) && workEnd == songEnd ? workLast : EstimateWork(songEnd);   // 표를 그대로 다시 쓰면 답도 같다
                workTable = table; workEnd = songEnd; workLast = work; workLast.Ms = 0;
                int minPeak = Main.Config == null ? 0 : Main.Config.GpuDecoMinWorkPeak;
                Lg.I("[GPU 장식] 매 프레임 훑는 장식 추정: 평균 " + work.Mean.ToString("F0", Inv) + "개, 가장 많은 10% 구간 " + work.Peak.ToString("F0", Inv) + "개" + (work.Known ? "" : " (모름)") + " (" + work.Ms.ToString("F1", Inv) + "ms)");
#if AUTOTEST
                Lg.I("[GPU 장식] 훑는 장식 구간별(" + (songEnd / work.At.Length).ToString("F2", Inv) + "초씩): " + string.Join(",", work.At));
#endif
                if (work.Known && work.Peak < minPeak) ImagePrefetch.NoteGpuDecoUseless(ADOBase.customLevel ? ADOBase.customLevel.levelPath : null);
                RequireLive(!work.Known || work.Peak >= minPeak, "매 프레임 훑는 장식이 적음: 가장 많은 구간 " + work.Peak.ToString("F0", Inv) + "개 < " + minPeak + "개: 원래 경로와 차이가 없음");
            }
            bool reuse = false;
            if (cacheCandidate)
            {
                reuse = prepReuse || (decoSig == gpuPreparedDeco && SameBaselineObjects(gpuLiveBaseline, baselineObjects) && PlayerSetupHash() == gpuPreparedHash);
                if (reuse) gpuLiveBaseline = baselineObjects; // 같은 객체·같은 순서라 새 배열로 바꿔 끼운다
                else { DisposeBeforePrepare(); ClearGpuImagePlan(); gpuScope = GpuDecoScopePlan.Song(); gpuPreparedHash = 0; }
            }
            if (PrepDue()) yield return null;
            PrepStage("image_timeline");
            if (!reuse && gpuImageCandidate) CompilePlayerImages(); // 재사용이면 남겨 둔 이미지 계획(같은 내용)을 그대로 쓴다
            long p3 = Stopwatch.GetTimestamp();HpMark("이미지계획");
            {
                if (!reuse) DecoDetach.BeforePrepare();
                var live = PrepareGpuLiveSteps();
                try
                {
                    while (true)
                    {
                        bool more;
                        try { more = live.MoveNext(); } catch { DisposeGpuLive(); throw; }
                        if (!more) break;
                        yield return null;
                    }
                }
                finally { (live as IDisposable)?.Dispose(); }   // 도중에 취소되면 안쪽 마무리도 돌게
            }
            HpMark("GPU준비");   // 재사용이면 준비 결과가 그대로라 바로 돌아온다
            if (PrepDue()) yield return null;
            PrepStage("workload_and_save_state");
            // 시험 빌드에서만 늘 돌던 계산이라 준비 시간을 부풀렸다(Arche 약 0.43초). 연구 명령으로 켰을 때만 한다(12-22). 켤지 말지는 EstimateWork 가 정한다.
            if(gpuWorkloadGate)
            {
                bool admit=CheckGpuWorkload(floors.Max(f=>f.entryTime));
                RequireLive(!gpuWorkloadGate || admit,"workload below measured beneficial calibration");
            }
            if (!reuse)
            {
                gpuPreparedHash = PlayerSetupHash(); gpuPreparedDeco = decoSig;
                gpuCollapseIncludedPrepared = gpuCollapseIncludedSaved != null ? (bool[])gpuCollapseIncludedSaved.Clone() : (gpuCollapseIncluded != null ? (bool[])gpuCollapseIncluded.Clone() : null);
                if (gpuCollapseIncludedSaved == null) SaveCollapseBaseState();
                gpuFallbackExcludedItems.Clear(); gpuFallbackBarrierRows.Clear();
            }
            HpMark("재사용 기록");
            if (PrepDue()) yield return null;
            gpuReusedRound = reuse;
            // 구간 계획 재구성(약 200ms)과 전수 검증(약 35~150ms)은 곡 시작 순간의 장식 상태와 상관없는 장면 구조 계산이라 로딩 때 미리 해 둔다.
            // 곡 중간 시작·CPU 처리 장식·동적 제외 흔적이 있으면 StartPlayer 가 다시 한다. 미리 하다 실패해도 시작 때 하는 길로 간다.
            gpuPlanPreBuilt = false;
            if (gpuCollapseTexture != null && !gpuRecoveryBlocked)
            {
                gpuPrePlan = true;
                try
                {
                    if (reuse)
                    {
                        PrepStage("retry_replan");
                        UndoCpuFallbackExclusion(); RestoreCollapseBaseState(); gpuCollapsePlannedFallback = 0;
                        foreach (var sl in gpuLiveSlices) foreach (var rr in sl.Renderers) if (rr && rr.enabled) rr.enabled = false;
                        RebuildDrawCollapse();
                    }
                    PrepStage("preplan_validate");
                    HpMark("재구성");ValidateDrawCollapse();HpMark("검증");
                    gpuPlanPreBuilt = true;
                }
                catch (Exception e)
                {
                    gpuPlanPreBuilt = false;
#if AUTOTEST
                    string st = e.StackTrace ?? "";
                    Lg.I("[GPU 장식] 계획 사전 구성 실패(시작 때 한다): " + e.GetType().Name + " " + e.Message + " @ " + st.Substring(0, Math.Min(200, st.Length)).Replace((char)10, ' ').Replace((char)13, ' '));
#endif
                }
                finally { gpuPrePlan = false; }
            }
            PrepStage("prep_identity");
            RequireLive(gpuLiveOwnedIndices.Length >= GpuDecoPlayerPolicy.MinimumOwned, "GPU 소유가 가능한 장식이 적음 (64개 미만)");
            // Remember only a successfully completed preparation. Release and
            // every full collection invalidate this identity before doing work.
            playerPrepGame = ADOBase.customLevel;
            playerPrepLevel = playerPrepGame ? playerPrepGame.levelData : null;
            try { if (!prepReuse) { playerPrepFingerprint = PlayerPrepFingerprint(floors); CaptureEditor(floors, decoSig); } }
            catch { ForgetPlayerPrepIdentity(); }
            long p4 = Stopwatch.GetTimestamp();
            double f = 1000.0 / Stopwatch.Frequency;
            Lg.I("[GPU 장식] 준비 " + ((p4 - p0) * f).ToString("F0") + "ms" + (prepReuse ? " (수집·표 재사용)" : reuse ? " (이전 준비 결과 재사용)" : "") + ": 수집 " + ((p1 - p0) * f).ToString("F0") + ", 표 만들기 대기 " + ((p2 - p1) * f).ToString("F0")
                + ", 이미지 계획 " + ((p3 - p2) * f).ToString("F0") + ", GPU 준비 " + ((p4 - p3) * f).ToString("F0"));
        }
        // 정상 종료한 판의 CPU 준비 결과도 보존한다. 편집기는 다음 재생에서 아무것도 바뀌지 않았을 때만 쓴다(DecoBake.EditorKeep.cs).
        internal static void EndRoundPlayerKeep()
        {
            gpuPlanPreBuilt = false;
            if (!gpuLivePrepared || gpuRecoveryBlocked || !gpuLastRestoreComplete || gpuPreparedHash == 0
                || status.StartsWith("중단:", StringComparison.Ordinal)) { ReleasePlayerLevel(); return; }
            try { StopGpuLive("round_end"); }
            catch { ReleasePlayerLevel(); return; }
            if (!gpuLastRestoreComplete || gpuRecoveryBlocked) { ReleasePlayerLevel(); return; }
            CancelBuild();
            playerPrepKept = playerPrepReuseEnabled && (!scnEditor.instance || EditorReuse && editorSnap != null) && playerPrepFingerprint != 0 && table != null;
            if (!playerPrepKept) ClearPlayerPrepSnapshot();
#if !DEV && !AUTOTEST
            DecoAnim.ClearGpuRecordMetadata();
#endif
        }
        // 통합 구간 계획을 준비 시점 상태로 되돌린다(이전 라운드의 CPU 처리 장식 제외를 취소).
        static bool gpuPlanPreBuilt;
        static void UndoCpuFallbackExclusion()
        {
            if (gpuCollapseIncluded != null) foreach (int i in gpuFallbackExcludedItems) if ((uint)i < (uint)gpuCollapseIncluded.Length) gpuCollapseIncluded[i] = true;
            if (gpuFallbackBarrierRows.Count > 0) gpuCollapseBarriers.RemoveAll(b => gpuFallbackBarrierRows.Contains(b));
            gpuFallbackExcludedItems.Clear(); gpuFallbackBarrierRows.Clear();
        }
        static void CompilePlayerImages()
        {
            ClearGpuImagePlan();
            RequireLive(baselineEvents != null && baselineVisualFlags != null && baselineImageSelectors != null, "이미지 예약 정보 없음");
            var input = new GpuDecoImageTimeline.Input[baselineEvents.Length];
            for (int i = 0; i < input.Length; i++)
            {
                var e = baselineEvents[i];
                input[i] = new GpuDecoImageTimeline.Input(i, e.Source, e.T0, baselineVisualFlags[i], baselineImageSelectors[i], e.Targets);
            }
            gpuImageTimeline = GpuDecoImageTimeline.Compile(baselineObjects.Length, input);
            gpuImageVariants = new GpuDecoImageVariant[gpuImageTimeline.SelectorCount];
            for (int i = 0; i < gpuImageVariants.Length; i++) gpuImageVariants[i] = GpuDecoImageVariant.Capture(gpuImageTimeline.Selector(i));
        }
        internal static void StartPlayer()
        {
            RequireLive(gpuLivePrepared && !gpuRecoveryBlocked, "곡 준비가 취소됨");
            long t0 = Stopwatch.GetTimestamp();
            StartGpuLive();
            long t1 = Stopwatch.GetTimestamp();ActMark("(StartGpuLive 끝)");
            // 그리기 통합 없이 소유만 쓰면 독립 렌더러 수만 개를 그려 오히려 훨씬 느리다(Arche 에디터 중간 시작: 101 -> 17 FPS). 통합을 못 켜면 원본을 유지한다.
            if (gpuCollapseTexture == null)
                throw new InvalidOperationException("그리기 통합을 쓸 수 없어 원본 유지");
            bool prebuilt = gpuPlanPreBuilt; gpuPlanPreBuilt = false;
            UndoCpuFallbackExclusion();ActMark("폴백해제");
            bool hadDynamic = gpuDynExcludedItems.Count > 0;
            // 준비 때 미리 만든 계획(다시 하기 판은 기준 상태 복원 + 재계획으로 만든다)을 그대로 쓸 수 있으면 포함 배열을 기준으로 되돌리지 않는다:
            // 그 계획이 동점으로 뺀 장식을 다시 넣으면 어느 구간에도 없고 독립 렌더러도 꺼진 채라 보이지 않는다.
            if (prebuilt && !hadDynamic && gpuLiveCpuFallbackCount == 0) ClearCollapseDynamicState();
            else RestoreCollapseBaseState();
            gpuCollapsePlannedFallback = 0;
            if (gpuLiveCpuFallbackCount != 0) ExcludeCpuFallbackFromCollapse();
            var songNow = scrConductor.instance;
            bool midSong = songNow != null && songNow.hasSongStarted && songNow.songposition_minusi > 0.5; // 시작 키 전(Start 상태)의 곡 위치는 지난 판의 값이라 믿지 않는다
            // 재사용 라운드·CPU 처리 장식·동적 제외 흔적·곡 중간 시작(장벽 상태가 달라짐)이면 통합을 다시 계획한다
            // 형태 칸이 준비 뒤에 도착했으면 기록을 올리고 다시 계획한다(켜는 시점은 멈춘 시작 화면)
            ActMark("기준복원");
            bool shapeRebuild = ApplyShapesIfReady();
            ActMark("형태칸");
            bool otherRebuild = (gpuReusedRound && !prebuilt) || gpuLiveCpuFallbackCount != 0 || hadDynamic || shapeRebuild;
            bool reuseTry = DrawCollapsePolicy.MidReusePlan && midSong && prebuilt && !otherRebuild;
            bool needRebuild = otherRebuild || (midSong && !reuseTry);
            if (needRebuild)
            {
                // StartGpuLive 가 독립 렌더러(GpuDeco.Live run)를 켜 둔 채로 계획하면 그것들이 "켜진 장벽"으로 잡혀 동점 장식이 수천 개로 불어난다
                // (에디터에서 같은 맵을 여러 번 재생하면 독립 렌더러 1,500개, FPS 143). 첫 라운드는 계획이 준비 때 렌더러가 꺼진 채 이뤄진다.
                foreach (var sl in gpuLiveSlices) foreach (var rr in sl.Renderers) if (rr && rr.enabled) rr.enabled = false;
                ActMark("독립렌더러끄기");
                RebuildDrawCollapse();
            }
            ActMark("계획(재구성)");
            {
                if (reuseTry)
                {
                    try { ValidateDrawCollapse(); ActMark("전수검증(계획 재사용)"); }
                    catch (Exception e)
                    {
                        // 중간 시작 상태가 준비 때 계획과 어긋남: 순수 기준 상태를 복원하고 다시 계획한다.
                        Lg.I("[GPU 장식] 중간 시작: 준비 때 계획이 맞지 않아 다시 계획함 (" + e.GetType().Name + ")");
                        RestoreCollapseBaseState();
                        foreach (var sl in gpuLiveSlices) foreach (var rr in sl.Renderers) if (rr && rr.enabled) rr.enabled = false;
                        RebuildDrawCollapse();ActMark("계획(재구성)");
                        ValidateDrawCollapse();ActMark("전수검증");
                    }
                }
                else
                {
                    if (needRebuild || !prebuilt) ValidateDrawCollapse();
                    ActMark(needRebuild || !prebuilt ? "전수검증" : "전수검증(사전 완료)");
                }
                gpuCollapseOn = true;
                foreach (var slice in gpuLiveSlices) slice.RefreshAlpha();ActMark("알파갱신");
                DispatchGpuLiveSlice(BakeTime);ActMark("통합디스패치");
            }
            ActEnd();
            gpuActivationDeferred = 0;
            long t2 = Stopwatch.GetTimestamp();
            try { ImagePrefetch.NoteGpuDecoMap(VramGuard.Level); } catch { }
            Lg.I("[GPU 장식] 켜짐: 소유 " + GpuLiveOwned + "개, 그리기 통합 " + (gpuCollapseOn ? "켬" : "끔") + ", 이미지 " + (gpuImageCandidate ? "켬" : "끔") + ", CPU 처리 장식 " + gpuLiveCpuFallbackCount + "개"
                + " | 시작 " + ((t1 - t0) * 1000.0 / Stopwatch.Frequency).ToString("F1") + "ms, 통합 켜기 " + ((t2 - t1) * 1000.0 / Stopwatch.Frequency).ToString("F1") + "ms");
        }
        internal static void ReleasePlayerLevel()
        {
#if AUTOTEST
            if (gpuLiveActive && gpuCostFrames > 0) LogGpuLiveCost("product_release");
#endif
            ForgetPlayerPrepIdentity();
            gpuPlanPreBuilt = false; DisposeGpuLive(); gpuPreparedHash = 0; gpuCollapseIncludedPrepared = null; gpuFallbackExcludedItems.Clear(); gpuFallbackBarrierRows.Clear();
            CancelBuild(); ClearBaseline(); table = null; // initial(처음 Setup 기록)은 남긴다: 다시 하기는 장식을 새로 Setup 하지 않을 수 있다
            effectList = null; prepEffectSnapshot = null; prepFloors = null;
            DropEarlyTrim(); gpuImageBlock.Clear(); ForgetShapes(); shownStart = null; shownLater = null; workTable = null;
#if !DEV && !AUTOTEST
            DecoAnim.ClearGpuRecordMetadata();
#endif
        }

        static int playerOwnedCursor; static long playerCheckAt;
        static void CheckPlayerFrame()
        {
            if (!GpuDecoPlayer.Product) return;
            // 다른 곳에서 바꿨는지 살피는 일이라 4ms 에 한 번, 장식 하나씩이면 된다(전에는 네 프레임마다 네 개: 매 프레임 약 11us)
            if (Own.Lean) { long now = System.Diagnostics.Stopwatch.GetTimestamp(); if (now - playerCheckAt < System.Diagnostics.Stopwatch.Frequency / 250) return; playerCheckAt = now; }
            else if ((Time.frameCount & 3) != 0) return;
            RequireLive(manager && manager==scrDecorationManager.instance && gpuLiveCamera && gpuLiveCamera.orthographic
                && gpuLiveCamera.rect==new Rect(0,0,1,1)
                && Mathf.Abs(gpuLiveCamera.transform.forward.z)>.999999f
                && ADOBase.controller && ADOBase.controller.camy, "카메라 또는 장식 관리자 변경");
            RequireLive(FastMove.Enabled && DecoAnim.Active, "장식 이동 처리 중단");
            RequireLive(GpuDecoCopy.ReadTotals().Errors==0, "GPU 버퍼 복사 오류");
            var slice=gpuLiveSlices[0];
            for(int n=0;n<Math.Min(Own.Lean?1:4,gpuLiveOwnedIndices.Length);n++)
            {
                int master=playerOwnedCursor++%gpuLiveOwnedIndices.Length;
                if(GpuCpuFallback(master))continue;
                var original=gpuLiveOwnedRenderers[master];
                int item=gpuLiveMasterToSliceItem[master][0];
                var sprite=original?original.sprite:null;
                var texture=sprite?sprite.texture:null;
                RequireLive(original && (texture || G1ExpectedEmpty(master)) && item>=0 && (slice.Renderers[item] || slice.SpareRows!=null && !DrawCollapseTextureFallback(item)), "소유 장식 또는 GPU 렌더러 소실");
                RequireLive(original.enabled==(DrawCollapsePolicy.DisableOwnedRenderers?false:!G1DrawHidden(master))
                    && original.gameObject.activeInHierarchy && original.forceRenderingOff, "다른 처리에서 소유 렌더러 상태 변경");
                RequireLive(original.maskInteraction==SpriteMaskInteraction.None && !original.GetComponentInParent<SortingGroup>(), "소유 장식 마스크 또는 정렬 그룹 변경");
                var material=original.sharedMaterial;
                var shader=material?material.shader:null;
                RequireLive(material && shader && ((shader.name=="Sprites/Tile" && material.passCount==1) || GpuDecoBlend.ShaderFits(shader,slice.Data.Items[item].BlendMode))
                    // 혼합 장식은 에셋이 재질을 새로 만들거나 FastBlend 가 더하기 재질로 바꿔 끼울 수 있다: 모드가 그대로면 같은 그림이다
                    && (material.GetInstanceID()==slice.Data.Items[item].MaterialId || (slice.Data.Items[item].BlendMode>0 && GpuDecoBlend.Id(original.GetComponentInParent<scrVisualDecoration>())==slice.Data.Items[item].BlendMode)), "소유 장식 재질 변경: " + original.name + " shader=" + (shader?shader.name:"null") + " item_blend=" + slice.Data.Items[item].BlendMode + " now_blend=" + GpuDecoBlend.Id(original.GetComponentInParent<scrVisualDecoration>()) + " mat_same=" + (material && material.GetInstanceID()==slice.Data.Items[item].MaterialId));
                if(!GpuImageActor(gpuLiveOwnedIndices[master]))
                    RequireLive(texture.GetInstanceID()==slice.Data.Items[item].TextureId, "준비하지 않은 텍스처 변경");
            }
            if(gpuLiveOwnedIndices.Length>0)playerOwnedCursor%=gpuLiveOwnedIndices.Length;
        }
    }

    internal static class GpuPlaybackState
    {
        internal static bool Paused
        {
            get
            {
#if DEV || AUTOTEST
                if (!GpuDecoPlayer.Product) return FrameCompare.Paused;
#endif
                return ADOBase.controller && ADOBase.controller.paused;
            }
        }
        internal static bool PlaybackContinuity
        {
            get
            {
#if DEV || AUTOTEST
                if (!GpuDecoPlayer.Product) return FrameCompare.PlaybackContinuity;
#endif
                return scrConductor.instance && scrConductor.instance.hasSongStarted;
            }
        }
        internal static bool PreservesBakeTweenScale(float scale)
        {
#if DEV || AUTOTEST
            if (!GpuDecoPlayer.Product) return FrameCompare.PreservesBakeTweenScale(scale);
#endif
            return Paused && DOTween.timeScale == 0;
        }
    }
}
