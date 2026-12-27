using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    // 저사양 모드: 다른 기능과 달리 "완전히 똑같이" 가 원칙이 아니다. 약한 컴퓨터에서 한 프레임이라도 더 짜내려고
    // 게임 밖 설정(우선순위, 절전)이나 거의 안 보이는 차이를 감수하는 기능을 모아 둔다. 전부 기본 꺼짐.
    internal static class LowEnd
    {
        internal static bool Priority, PlayPriority, NoThrottle, NoFft, HalfMsTimer;
        private static bool priorityOn, throttleOn, installed;
        private static readonly TimerPeriodLease timer=new TimerPeriodLease(1,BeginTimerPeriod,EndTimerPeriod);
        private static bool timerOn=>timer.Owned;
        // NtSetTimerResolution 0.5ms: 우리가 올린 요청만 소유하고 같은 값으로 내린다. 다른 프로세스가 올린 전역 해상도는 건드리지 않는다.
        [DllImport("ntdll.dll",ExactSpelling=true)]private static extern int NtSetTimerResolution(uint desired,bool set,out uint current);
        private static bool ntOwned;
        internal static bool NtTimerOwned=>ntOwned;
        private static void ApplyNtTimer()
        {
            if(HalfMsTimer==ntOwned)return;
            try
            {
                uint cur;int st=NtSetTimerResolution(5000,HalfMsTimer,out cur);
                if(st>=0){ntOwned=HalfMsTimer;Lg.I("[저사양] 타이머 0.5ms 요청 "+(ntOwned?"켬":"해제")+" (현재 "+cur+"x100ns)");}
                else Lg.I("[저사양] 타이머 0.5ms 요청 실패 status="+st+" (소유 상태 유지, 다시 시도)");
            }
            catch(Exception ex){Lg.I("[저사양] 타이머 0.5ms 요청 오류: "+ex.Message);}
        }
#if DEV || AUTOTEST
        internal static bool TimerOwnedForFixture=>timer.Owned;
#endif
        private const uint HighClass = 0x80, RealtimeClass = 0x100;
        [DllImport("kernel32.dll", SetLastError = true)] private static extern uint GetPriorityClass(IntPtr process);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetPriorityClass(IntPtr process, uint value);
        private static uint priorityBefore;   // 우리가 바꾼 동안만 0 이 아님
        private static bool prioritySaid;

        // ── 1. 게임 우선순위 ──
        // 백그라운드 프로그램(브라우저, 방송 프로그램, 업데이트)이 CPU 를 가져갈 때 게임이 먼저 돌게 한다.
        // "높음" 까지만 쓴다(실시간은 소리·입력 드라이버까지 밀어내 위험).
        // PlayPriority(기본 켬)는 곡 중에만. 메인·렌더 스레드는 ThreadScheduling 이 이미 맨 앞에 두지만, 유니티 작업 스레드와 그래픽 드라이버 스레드는
        // 보통이라 브라우저·메신저가 순간 CPU 를 쓰면 밀려나고 메인이 그 일을 기다린다. 스레드 몇 개만 올리면 서로의 차례가 뒤집혀 나빠졌으므로(docs/optimization-36.md)
        // 게임 안 차례는 그대로 두고 프로세스째 올린다. 측정(4 스레드가 0.4초마다 50ms 씩 쓰는 부하, 네 판): 1분에 10ms 넘는 프레임 HELLO 209·243 -> 48·69, DD 92·108 -> 7·6.
        internal static void PriorityTick() { if ((Priority || PlayPriority && Hitch.Playing) != priorityOn) ApplyPriority(); }
        private static void ApplyPriority()
        {
            bool want = Priority || PlayPriority && Hitch.Playing;
            if (want == priorityOn) return;
            priorityOn = want;   // 실패해도 매 프레임 다시 하지 않는다
            try
            {
                // 끌 때는 "보통" 이 아니라 켜기 전 값으로 되돌린다. 이미 높거나 그사이 다른 쪽(Quartz 의 '프로세스 우선순위 높이기', 작업 관리자)이 바꿨으면 건드리지 않는다.
                IntPtr me = GetCurrentProcess(); uint now = GetPriorityClass(me); bool ok = true;
                if (want) { if (now != 0 && now != HighClass && now != RealtimeClass) { ok = SetPriorityClass(me, HighClass); if (ok) priorityBefore = now; } }
                else if (priorityBefore != 0) { if (now == HighClass) ok = SetPriorityClass(me, priorityBefore); priorityBefore = 0; }
                if (!ok || !prioritySaid) Lg.I("[우선순위] 게임 " + (want ? "높음" : "원래대로") + (ok ? "" : " 실패 (윈도우 오류 " + Marshal.GetLastWin32Error() + ")") + " (이전 0x" + now.ToString("X") + ", " + (Priority ? "항상" : "곡 중에만") + ")");
                if (!want) prioritySaid = true;
            }
            catch (Exception ex) { Lg.I("[우선순위] 바꾸기 실패: " + ex.Message); }
        }

        // ── 2. 윈도우 절전 제한 끄기 + 타이머 1ms ──
        // 윈도우 11 은 창이 뒤에 있거나 절전 모드일 때 프로세스를 "효율 모드"(EcoQoS)로 느린 코어·낮은 클럭에 몰아넣는다.
        // 노트북에서 프레임 간격이 들쭉날쭉해지는 원인. 이 게임 프로세스만 제한에서 뺀다. 타이머 정밀도 1ms 는 프레임 대기가 덜 튀게 한다.
        [StructLayout(LayoutKind.Sequential)]
        private struct PowerThrottling { public uint Version, ControlMask, StateMask; }
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetProcessInformation(IntPtr process, int infoClass, ref PowerThrottling info, int size);
        [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
        [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint ms);
        [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint ms);
        private static uint BeginTimerPeriod(uint ms)=>timeBeginPeriod(ms);
        private static uint EndTimerPeriod(uint ms)=>timeEndPeriod(ms);
        private const int ProcessPowerThrottlingClass = 4;   // PROCESS_INFORMATION_CLASS.ProcessPowerThrottling
        private const uint ExecutionSpeed = 1;               // PROCESS_POWER_THROTTLING_EXECUTION_SPEED

        private static void ApplyThrottle()
        {
            ApplyNtTimer();
            if (NoThrottle == throttleOn && timerOn == NoThrottle) return;
            // Timer release must still run if the independent power API fails.
            bool timerOk=timer.Apply(NoThrottle);
            try
            {
                // 켤 때: 제한을 끈다고 명시(ControlMask 에 넣고 StateMask 는 0). 끌 때: 윈도우가 알아서 하게(ControlMask 0).
                var p = new PowerThrottling { Version = 1, ControlMask = NoThrottle ? ExecutionSpeed : 0u, StateMask = 0u };
                bool ok = SetProcessInformation(GetCurrentProcess(), ProcessPowerThrottlingClass, ref p, Marshal.SizeOf(typeof(PowerThrottling)));
                throttleOn = NoThrottle;
                Lg.I("[저사양] 윈도우 절전 제한 " + (NoThrottle ? "끔" : "윈도우에 맡김") + (ok ? "" : " (절전 제한 설정 실패, 윈도우 10 이전일 수 있음)") + ", 타이머 1ms " + (timerOn ? "켬" : "끔")+(timerOk?"":" (요청 실패, 이전 소유 상태 유지)"));
            }
            catch (Exception ex) { Lg.I("[저사양] 절전 제한 바꾸기 실패: " + ex.Message); }
        }

        // ── 3. 음악 반응 계산(FFT) 끄기 ──
        // 게임은 매 프레임 음악 주파수 분석(scrVolumeTrackerFloat.Update, GetSpectrumData)을 한다. 이 값을 읽는 곳은 게임 전체에서
        // scrFloor.Update 의 "Volume" 타일 색 방식뿐이다(IL 확인). 그 방식을 쓰는 타일이 없으면 통째로 건너뛴다.
        // 곡 도중 타일이 Volume 으로 바뀌면(ColorFloor) 바로 다시 켜고, 그 밖의 경로를 위해 30프레임마다 타일을 훑는다.
        // 차이: 타일이 Volume 으로 바뀌는 첫 프레임 하나만 이전 값으로 칠해질 수 있다.
        private static bool volumeSeen;
        private static int scanFrame = -1000;
        internal static long FftSkipped, FftRun;

        public static bool TrackerPrefix()
        {
            if (!NoFft || asking) return true;
            if (lazyFft) { FftSkipped++; return false; }   // 읽는 자리(VolumeNow)가 필요할 때 부른다
            if (Time.frameCount - scanFrame >= 30) { scanFrame = Time.frameCount; if (!volumeSeen) volumeSeen = AnyVolumeFloor(); }
            if (volumeSeen) { FftRun++; return true; }
            FftSkipped++;
            return false;
        }
        // 맵에 Volume 타일이 있어도(DD) 화면에 있을 때만 값이 쓰인다: 읽는 자리를 바꿔, 그 프레임에 처음 읽는 타일이 한 번 계산하게 한다
        private static bool lazyFft, asking; private static int volumeFrame = -1; private static Action<scrVolumeTrackerFloat> track;
        internal static bool VolumeBlocks = true; internal static long FftSame; private static double volumeAt = -1; private static scrVolumeTrackerFloat volumeOf;
#if DEV || AUTOTEST
        internal static bool VolumeCheck; internal static long VolumeChecks, VolumeWrong, VolumeMoved;
        internal static string VolumeText() { return "계산 " + FftRun + " 같은 소리라 다시 씀 " + FftSame + " | 대조 " + VolumeChecks + " 다름 " + VolumeWrong + " (재는 사이 소리가 바뀜 " + VolumeMoved + ")"; }
#endif
        public static float VolumeNow(scrVolumeTrackerFloat t)
        {
            if (!NoFft || volumeFrame == Time.frameCount) return t.output; volumeFrame = Time.frameCount;
            // 분석할 소리는 섞는 스레드가 한 덩어리(1024 표본, 21ms)를 끝낼 때만 바뀐다. 소리 시계가 지난번 그대로면 같은 소리라 답도 같다
            double at = AudioSettings.dspTime; bool same = VolumeBlocks && at == volumeAt && (object)t == volumeOf; volumeAt = at; volumeOf = t;
#if DEV || AUTOTEST
            if (same && VolumeCheck) { float had = t.output; asking = true; try { track(t); } finally { asking = false; } VolumeChecks++; if (!had.Equals(t.output)) { if (AudioSettings.dspTime != at) VolumeMoved++; else VolumeWrong++; } FftSame++; return t.output; }
#endif
            if (same) { FftSame++; return t.output; }
            FftRun++; asking = true; try { track(t); } finally { asking = false; }
            return t.output;
        }
        public static IEnumerable<CodeInstruction> VolumeTranspiler(IEnumerable<CodeInstruction> code)
        {
            var from = AccessTools.Field(typeof(scrVolumeTrackerFloat), "output"); int n = 0;
            foreach (var c in code) { if (c.opcode == System.Reflection.Emit.OpCodes.Ldfld && Equals(c.operand, from)) { c.opcode = System.Reflection.Emit.OpCodes.Call; c.operand = AccessTools.Method(typeof(LowEnd), nameof(VolumeNow)); n++; } yield return c; }
            lazyFft = n == 1; if (n != 1) Lg.I("[저사양] 음악 반응 값을 읽는 자리 " + n + "곳: 타일을 훑는 방식으로");
        }
        public static void ColorFloorPrefix(TrackColorType __0) { if (__0 == TrackColorType.Volume) volumeSeen = true; }
        internal static void SongStarted() { volumeSeen = false; scanFrame = -1000; EnsureSharpen(); }   // 맵마다 새로 본다

        private static readonly AccessTools.FieldRef<scrFloor, TrackColorType> colorTypeRef = AccessTools.FieldRefAccess<scrFloor, TrackColorType>("specialColorType");
        private static bool AnyVolumeFloor()
        {
            try
            {
                var lm = scrLevelMaker.instance;
                var list = lm == null ? null : lm.listFloors;
                if (list == null) return true;   // 모르면 켜 둔다
                for (int i = 0; i < list.Count; i++) { var f = list[i]; if ((object)f != null && colorTypeRef(f) == TrackColorType.Volume) return true; }
                return false;
            }
            catch { return true; }
        }

        // ── 4. 게임 화면 해상도 낮추기 ──
        // 플레이 중 게임은 카메라 3개(정적 배경, 움직이는 배경, 본 화면)를 화면 크기 텍스처(scrCamera.camRT) 한 장에 그린 뒤
        // 사각형(quad)에 붙여 화면에 낸다(scnGame.Play 가 항상 SetupRTCam(true), IL 확인). 이 텍스처를 배율만큼 작게 만들면
        // 게임 화면만 낮은 해상도로 그리고 늘려서 보여 준다. UI(HUD, 설정 창)는 화면에 직접 그려지므로 선명하게 남는다.
        // 게임 코드: Update 가 camRTNeedsRecreation(크기가 Screen 과 다르면 true)일 때 new RenderTexture(Screen.width, Screen.height, 24).
        // 두 곳에서 Screen 크기 대신 배율을 곱한 크기를 쓰게 한다. 배율 100% 면 원래와 똑같다.
        internal static int RenderScalePct = 100;
        private static readonly AccessTools.FieldRef<scrCamera, RenderTexture> camRTRef = AccessTools.FieldRefAccess<scrCamera, RenderTexture>("camRT");
#if DEV || AUTOTEST
        internal static int DiagRtW, DiagRtH;   // 진단 전용: 게임 화면 버퍼 크기를 직접 지정(창보다 크게 그려 실제 해상도의 GPU 작업량을 흉내). 자동 시험 rtsize <w> <h>
#endif
        public static int RTWidth() {
#if DEV || AUTOTEST
            if (DiagRtW > 0) return DiagRtW;
#endif
            int p = EffectivePct; return p >= 100 ? Screen.width : Mathf.Max(64, Mathf.RoundToInt(Screen.width * p / 100f)); }
        public static int RTHeight() {
#if DEV || AUTOTEST
            if (DiagRtH > 0) return DiagRtH;
#endif
            int p = EffectivePct; return p >= 100 ? Screen.height : Mathf.Max(64, Mathf.RoundToInt(Screen.height * p / 100f)); }
        public static bool NeedsRecreationPrefix(scrCamera __instance, ref bool __result)
        {
            var rt = camRTRef(__instance);
            __result = rt == null || rt.width != RTWidth() || rt.height != RTHeight();
            return false;
        }
        // Update 안 new RenderTexture(Screen.width, Screen.height, 24) 의 두 크기만 바꾼다 (quad 비율 계산에 쓰는 Screen 크기는 그대로)
        public static System.Collections.Generic.IEnumerable<CodeInstruction> CamUpdateTranspiler(System.Collections.Generic.IEnumerable<CodeInstruction> ins)
        {
            var list = new System.Collections.Generic.List<CodeInstruction>(ins);
            var gw = AccessTools.PropertyGetter(typeof(Screen), "width");
            var gh = AccessTools.PropertyGetter(typeof(Screen), "height");
            var ctor = AccessTools.Constructor(typeof(RenderTexture), new[] { typeof(int), typeof(int), typeof(int) });
            var at = new System.Collections.Generic.List<int>();
            for (int i = 0; i + 3 < list.Count; i++)
                if (list[i].Calls(gw) && list[i + 1].Calls(gh) && list[i + 3].opcode == System.Reflection.Emit.OpCodes.Newobj && Equals(list[i + 3].operand, ctor)) at.Add(i);
            int done = at.Count;
            if (done == 1)   // 정확히 한 곳일 때만 바꾼다 (모양이 다르면 아무것도 안 건드림)
            {
                list[at[0]].operand = AccessTools.Method(typeof(LowEnd), nameof(RTWidth));
                list[at[0] + 1].operand = AccessTools.Method(typeof(LowEnd), nameof(RTHeight));
            }
            RenderScaleReady = done == 1;
            if (done != 1) Lg.I("[저사양] 게임 화면 해상도: 게임 코드 모양이 예상과 달라 적용하지 않음 (찾은 곳 " + done + ")");
            return list;
        }
        internal static bool RenderScaleReady;

        // ── 동적 해상도 (자동 해상도) ──
        // 목표 FPS 를 못 맞출 만큼 그래픽카드가 바쁠 때만 게임 화면 해상도를 낮추고, 여유가 생기면 다시 올린다.
        // 2026-12-02 다시 만듦: 이 게임은 GPU 시간이 0 으로 읽혀(FrameTimingManager·ProfilerRecorder 둘 다) 예전 방식은 한 번도 움직이지 않았다.
        // 이제 프레임 시간만 쓴다. 0.3초 창의 FPS 가 목표 아래면, GPU 시간의 약 80% 가 픽셀 수에 비례한다는 측정(12-01 Arche,
        // 2560x1600 311 FPS / 1920x1200 512 FPS)으로 목표를 맞출 배율을 계산해 한 번에 내리고, 다음 창에서 실제로 빨라졌는지 본다.
        // 안 빨라졌으면(CPU 가 한계) 되돌리고 한동안(8초부터 두 배씩 최대 16초) 내리지 않는다. 올릴 때는 프레임 전체가 픽셀 수에
        // 비례한다고 가장 나쁘게 잡아 올린 뒤에도 목표의 1.15배가 나올 때만 올린다(오르내림 반복 방지).
        // 곡 중 배율 바꾸기 비용: Arche 236~246초 실측 최대 프레임 6.2ms(끊김 아님). 75% 에서 370→600 FPS.
        // 텍스처 일부에만 그리는 방식은 유니티 필터가 카메라 영역을 무시해 필터 많은 맵에서 깨질 수 있어 쓰지 않는다.
        // 슬라이더 값이 최대, AutoMinPct 가 최소. AutoTargetFps 0 = 모니터 주사율.
        internal static bool AutoRes;
        internal static int AutoTargetFps = 0, AutoMinPct = 50, AutoPct = 100;
        internal static long AutoDown, AutoUp, AutoRevert;
        private static float lastDownOk = -100f, revertLowFps, lastT, winStart, winMs, winMax, pendingFps, downBlockUntil, downBlockLen = 8f, upBlockUntil, lastUpAt = -100f, upWait = 1f;
        private static float pendingUpFps;
        private static int pendingUpFrom = -1;
        private static int winN, pendingFrom = -1, skipWin = 2;
        private static bool autoActive;
        internal static float LastWinFps, LastTarget;
        internal static string AutoGpuState { get { return "enabled=" + AutoRes + " pct=" + EffectivePct + " fps=" + LastWinFps.ToString("F0") + " target=" + LastTarget.ToString("F0") + " down=" + AutoDown + " up=" + AutoUp + " revert=" + AutoRevert + " block=" + Mathf.Max(0f, downBlockUntil - Time.realtimeSinceStartup).ToString("F1"); } }
        internal static int EffectivePct { get { return AutoRes ? Math.Min(AutoPct, RenderScalePct) : RenderScalePct; } }
        private static float K(int p) { float s = p / 100f; return 0.2f + 0.8f * s * s; }
        internal static float AutoTarget()
        {
            float hz = 0f; try { hz = (float)Screen.currentResolution.refreshRateRatio.value; } catch { }
            if (!(hz >= 30f)) hz = 60f;
            float t = AutoTargetFps > 0 ? AutoTargetFps : hz;
            int vs = QualitySettings.vSyncCount; if (vs > 0) t = Mathf.Min(t, hz / vs);
            int cap = Application.targetFrameRate; if (cap > 0) t = Mathf.Min(t, cap);
            return Mathf.Max(30f, t);
        }
        internal static void AutoTick()
        {
            float now = Time.realtimeSinceStartup;
            float dt = (now - lastT) * 1000f; lastT = now;
            if (!AutoRes || !Hitch.Playing || !RenderScaleReady) { if (autoActive) { autoActive = false; ResetAuto(); } else AutoPct = RenderScalePct; return; }
            autoActive = true;
            // GPU 장식 준비를 키 화면 뒤에서 나눠 하는 동안은 준비 때문에 느린 것이지 화면이 무거운 것이 아니다. 이때 재면 Arche 가 85% 로 내려갔다가 곡 시작 무렵 되돌아왔다.
            if (GpuDecoPlayer.Pending) { winN = 0; winMs = winMax = 0f; if (skipWin < 1) skipWin = 1; return; }
            if (!(dt > 0f) || dt > 250f) return;   // 일시정지·불러오기 틈
            if (winN == 0) winStart = now;
            winMs += dt; winN++; if (dt > winMax) winMax = dt;
            if (now - winStart < 0.3f || winN < 20) return;
            float fps = winN * 1000f / winMs; bool hitch = winMax > Math.Max(40f, 4f * winMs / winN);
            winN = 0; winMs = winMax = 0f;
            if (skipWin > 0) { skipWin--; return; }   // 배율을 바꾼 직후 창(텍스처 다시 만들기)은 버린다
            if (hitch) return;                          // 끊김 하나가 섞인 창으로는 판단하지 않는다
            LastWinFps = fps;
            float target = LastTarget = AutoTarget();
            int max = RenderScalePct, min = Math.Min(AutoMinPct, max);
            if (AutoPct > max) AutoPct = max;
            if (revertLowFps > 0f)
            {
                // 되돌린 뒤 원래 배율이 낮춘 배율보다도 느리면 그동안 장면이 무거워진 것이었다: 되돌림 판단을 취소하고 다시 내릴 수 있게 한다
                float low = revertLowFps; revertLowFps = 0f;
                if (fps < low * 0.9f) { downBlockUntil = 0f; downBlockLen = 8f; if (Lg.Verbose) Lg.I(string.Format("[자동 해상도] 되돌림 취소 ({0:F0} < 낮춘 배율 {1:F0} FPS) 곡 {2:F1}초", fps, low, SongT())); }
            }
            if (pendingUpFrom >= 0)
            {
                // CPU 한계라 올려 본 것: 5% 넘게 느려졌으면 되돌리고 다음 올림을 더 기다린다
                int from = pendingUpFrom; pendingUpFrom = -1;
                if (fps < pendingUpFps * 0.95f)
                {
                    if (Lg.Verbose) Lg.I(string.Format("[자동 해상도] 올림 되돌림 {0}%→{1}% ({2:F0}→{3:F0} FPS) 곡 {4:F1}초", AutoPct, from, pendingUpFps, fps, SongT()));
                    AutoPct = from; skipWin = 1; upWait = Math.Min(30f, upWait * 2f); upBlockUntil = now + upWait; EnsureSharpen(); return;
                }
            }
            if (pendingFrom >= 0)
            {
                // 지난번 내림 확인: 8% 도(작은 단계면 모델 기대 이득의 30% 도) 안 빨라졌으면 GPU 가 한계가 아니었다. DD(VRAM 넘침)는 기대보다 덜해도 +27~36% 라 성공으로 친다
                int from = pendingFrom; pendingFrom = -1;
                float expect = K(from) / K(AutoPct);
                if (fps < pendingFps * Math.Min(1.08f, 1f + 0.3f * (expect - 1f)))
                {
                    if (Lg.Verbose) Lg.I(string.Format("[자동 해상도] 되돌림 {0}%→{1}% ({2:F0}→{3:F0} FPS, 기대 {4:F2}배) 곡 {5:F1}초", AutoPct, from, pendingFps, fps, expect, SongT()));
                    AutoPct = from; AutoRevert++; skipWin = 1; revertLowFps = fps;
                    downBlockUntil = now + downBlockLen; downBlockLen = Math.Min(16f, downBlockLen * 2f);
                    EnsureSharpen(); return;
                }
                downBlockLen = 8f; lastDownOk = now;
            }
            if (fps < target * 0.97f && AutoPct > min && now >= downBlockUntil)
            {
                float need = K(AutoPct) * fps / (target * 1.05f);   // 목표의 1.05배를 낼 GPU 일의 양
                int np = need <= 0.2f ? min : (int)(Math.Sqrt((need - 0.2f) / 0.8f) * 100.0) / 5 * 5;
                np = Mathf.Clamp(np, min, AutoPct - 10);
                if (now - lastDownOk > 3f) np = Math.Max(np, AutoPct - 15);   // 효과가 확인 안 된 첫 시도는 15% 까지만(CPU 한계 맵에서 크게 흐려졌다 돌아오는 것을 줄임)
                if (np < min) np = min;
                if (np >= AutoPct) return;
                if (now - lastUpAt < 3f) upWait = Math.Min(30f, upWait * 2f);   // 올렸다가 곧 다시 내리면 다음 올림을 더 기다린다
                if (Lg.Verbose) Lg.I(string.Format("[자동 해상도] 내림 {0}%→{1}% ({2:F0} FPS, 목표 {3:F0}) 곡 {4:F1}초", AutoPct, np, fps, target, SongT()));
                pendingFrom = AutoPct; pendingFps = fps; AutoPct = np; AutoDown++; skipWin = 1; upBlockUntil = now + upWait;
                EnsureSharpen(); return;
            }
            if (AutoPct < max && now >= upBlockUntil && fps < target && now < downBlockUntil)
            {
                // 내려도 안 빨라지는(CPU 한계) 구간인데 배율이 낮게 남아 있으면 올려 보고 다음 창에서 확인한다
                int np = Math.Min(max, AutoPct + 15);
                if (Lg.Verbose) Lg.I(string.Format("[자동 해상도] 올려 보기 {0}%→{1}% ({2:F0} FPS, CPU 한계) 곡 {3:F1}초", AutoPct, np, fps, SongT()));
                pendingUpFrom = AutoPct; pendingUpFps = fps; AutoPct = np; AutoUp++; lastUpAt = now; skipWin = 1; upBlockUntil = now + 1f; EnsureSharpen(); return;
            }
            if (AutoPct < max && now >= upBlockUntil && fps >= target)
            {
                int np = AutoPct; float cur = AutoPct / 100f;
                for (int p = max; p > AutoPct; p -= 5) { float s = p / 100f; if (fps * cur * cur / (s * s) >= target * 1.15f) { np = p; break; } }
                if (np > AutoPct && Lg.Verbose) Lg.I(string.Format("[자동 해상도] 올림 {0}%→{1}% ({2:F0} FPS, 목표 {3:F0}) 곡 {4:F1}초", AutoPct, np, fps, target, SongT()));
                if (np > AutoPct) { AutoPct = np; AutoUp++; lastUpAt = now; skipWin = 1; upBlockUntil = now + 1f; EnsureSharpen(); }
                else if (now - lastUpAt > 20f) upWait = 1f;
            }
        }
        private static float SongT() { try { var c = scrConductor.instance; return c != null ? (float)c.songposition_minusi : -1f; } catch { return -1f; } }
        private static void ResetAuto()
        {
            AutoPct = RenderScalePct; pendingFrom = -1; pendingUpFrom = -1; lastDownOk = -100f; skipWin = 2; revertLowFps = 0f; winN = 0; winMs = winMax = 0f;
            downBlockUntil = upBlockUntil = 0f; downBlockLen = 8f; upWait = 1f;
        }
        private static void StopAutoGpu() { ResetAuto(); }


        // 게임 화면을 작게 그렸을 때 늘리는 방식: 부드럽게(기본, Bilinear) / 선명하게(도트처럼, Point). 배율 100% 면 건드리지 않는다.
        internal static bool SharpUpscale;
        public static void CamUpdatePostfix(scrCamera __instance)
        {
            if (EffectivePct >= 100) return;
            var rt = camRTRef(__instance);
            if (rt == null) return;
            var fm = SharpUpscale ? FilterMode.Point : FilterMode.Bilinear;
            if (rt.filterMode != fm) rt.filterMode = fm;
        }
        // 장식 이미지 최대 크기 (저사양): 켜면 "맵 불러오기" 페이지 설정보다 작은 쪽을 쓴다
        internal static int ImageCap;
        internal static int CombinedMaxSide(int pageSetting)
        {
            if (ImageCap <= 0) return pageSetting;
            return pageSetting > 0 ? Math.Min(pageSetting, ImageCap) : ImageCap;
        }


        // ── 실험: 늘린 화면 선명도 보정 ──
        // FSR 1 은 "가장자리를 살려 늘리기(EASU) + 선명도 보정(RCAS)" 두 단계다. 새 셰이더는 유니티 에디터로 번들을 만들어야 해서,
        // 게임에 이미 들어 있는 Sharpen 필터 셰이더(CameraFilterPack/Sharpen_Sharpen, SetFilter 의 Sharpen)를 빌려
        // 늘린 뒤의 화면(OverlayCam 출력)에 한 번 건다. UI 는 카메라 뒤에 그려지므로 영향이 없다.
        // 셰이더 값: _Value(필터 기본 4), _Value2(기본 1), _ScreenResolution(가로, 세로). 필터 컴포넌트 코드(IL)와 같은 값을 넣는다.
        internal static bool Sharpen;
        internal static float SharpenValue = 1f;   // _Value (0.5~4)
        internal static bool SharpenReady;
        internal static Material SharpenMat;
        private static bool sharpenTried;
        private static readonly AccessTools.FieldRef<scrCamera, Camera> overlayRef = AccessTools.FieldRefAccess<scrCamera, Camera>("Overlaycam");
        internal static void EnsureSharpen()
        {
            try
            {
                if (!sharpenTried)
                {
                    sharpenTried = true;
                    var sh = Shader.Find("CameraFilterPack/Sharpen_Sharpen");
                    if (sh != null) { SharpenMat = new Material(sh) { hideFlags = HideFlags.HideAndDontSave }; SharpenReady = true; }
                    Lg.I("[저사양] 선명도 보정 셰이더 " + (SharpenReady ? "찾음" : "없음 (사용 불가)"));
                }
                var cam = scrCamera.instance;
                var oc = cam == null ? null : overlayRef(cam);
                if (oc == null) return;
                var comp = oc.GetComponent<UpscaleSharpen>();
                bool want = Sharpen && SharpenReady && EffectivePct < 100 && !Fsr.Enabled;   // FSR 은 선명도 보정(RCAS)을 이미 한다
                if (comp == null) { if (!want) return; comp = oc.gameObject.AddComponent<UpscaleSharpen>(); }
                if (comp.enabled != want) comp.enabled = want;
            }
            catch (Exception ex) { Lg.I("[저사양] 선명도 보정 붙이기 실패: " + ex.Message); }
        }
        internal static long SharpenFrames;

        internal static void ForgetInstall() { installed = lazyFft = false; }
        internal static void Install(Harmony h)
        {
            if (installed) return;
            installed = true;
            try
            {
                var tu = AccessTools.Method(typeof(scrVolumeTrackerFloat), "Update");
                if (tu != null)
                {
                    h.Hook(tu, prefix: new HarmonyMethod(typeof(LowEnd), nameof(TrackerPrefix)));
                    track = (Action<scrVolumeTrackerFloat>)Delegate.CreateDelegate(typeof(Action<scrVolumeTrackerFloat>), tu); var fu = AccessTools.DeclaredMethod(typeof(scrFloor), "Update");
                    if (fu != null) h.Hook(fu, transpiler: new HarmonyMethod(typeof(LowEnd), nameof(VolumeTranspiler)));
                }
                foreach (var m in typeof(scrFloor).GetMethods(AccessTools.all))
                    if (m.Name == "ColorFloor" && m.GetParameters().Length > 0 && m.GetParameters()[0].ParameterType == typeof(TrackColorType))
                        h.Hook(m, prefix: new HarmonyMethod(typeof(LowEnd), nameof(ColorFloorPrefix)));
                var cu = AccessTools.Method(typeof(scrCamera), "Update");
                if (cu != null) h.Hook(cu, transpiler: new HarmonyMethod(typeof(LowEnd), nameof(CamUpdateTranspiler)), postfix: new HarmonyMethod(typeof(LowEnd), nameof(CamUpdatePostfix)));
                var nr = AccessTools.PropertyGetter(typeof(scrCamera), "camRTNeedsRecreation");
                if (nr != null && RenderScaleReady) h.Hook(nr, prefix: new HarmonyMethod(typeof(LowEnd), nameof(NeedsRecreationPrefix)));
                var gf = AccessTools.PropertyGetter(typeof(RDUtils), "targetFrameRate");
                if (gf != null) h.Hook(gf, postfix: new HarmonyMethod(typeof(LowEnd), nameof(GameFpsPostfix)));
                Lg.I("[저사양] 설치 (게임 화면 해상도 " + (RenderScaleReady ? "사용 가능" : "사용 불가") + ")");
            }
            catch (Exception ex) { Lg.I("[저사양] 설치 실패: " + ex.Message); }
        }

        internal static void Apply()
        {
            ApplyPriority();
            ApplyThrottle();
            EnsureSharpen();
        }

        // ── 메뉴·에디터 FPS 제한 ──
        // 플레이 중이 아닐 때(메뉴, 에디터 편집, 맵 고르기) Application.targetFrameRate 를 이 값으로 묶는다. 노트북 발열과 전기를 줄여
        // 플레이할 때 열 때문에 느려지는 것(쓰로틀링)을 덜어 준다. 게임은 이 값을 켤 때와 설정 메뉴에서만 바꾼다(RDUtils.targetFrameRate, IL 확인).
        // 게임이 읽는 값(RDUtils.targetFrameRate)은 묶기 전 값을 돌려줘 설정 메뉴가 원래 값을 보이고 저장하게 한다.
        // 맵을 불러오는 중(장면이 바뀐 뒤 3초, 이미지 미리 풀기 중)에는 묶지 않는다. 수직동기가 켜져 있으면 유니티가 이 값을 쓰지 않는다.
        internal static int MenuFps;          // 0 = 끔
        private static bool fpsCapped;
        private static int savedFps;
        private static int lastScene = -1;
        private static float sceneAt;
        internal static void MenuCapTick()
        {
            if (MenuFps <= 0 && !fpsCapped) return;
            try
            {
                int sc = UnityEngine.SceneManagement.SceneManager.GetActiveScene().handle;
                float now = Time.realtimeSinceStartup;
                if (sc != lastScene) { lastScene = sc; sceneAt = now; }
                bool want = MenuFps > 0 && !Hitch.Playing && !ImagePrefetch.Running && now - sceneAt > 3f;
                if (want)
                {
                    int cur = Application.targetFrameRate;
                    if (!fpsCapped) { savedFps = cur; fpsCapped = true; }
                    else if (cur != MenuFps) savedFps = cur;   // 그사이 게임(설정 메뉴)이 바꿨다
                    bool lower = savedFps > 0 && savedFps <= MenuFps;   // 원래 더 낮으면 그대로 둔다
                    int target = lower ? savedFps : MenuFps;
                    if (cur != target) Application.targetFrameRate = target;
                }
                else if (fpsCapped)
                {
                    fpsCapped = false;
                    if (Application.targetFrameRate != savedFps) Application.targetFrameRate = savedFps;
                }
            }
            catch { }
        }
        public static void GameFpsPostfix(ref int __result) { if (fpsCapped) __result = savedFps; }

        // 모드를 끄거나 다시 불러올 때 원래대로
        internal static void Shutdown()
        {
            StopAutoGpu();
            if (fpsCapped) { fpsCapped = false; try { Application.targetFrameRate = savedFps; } catch { } }
            bool p = Priority, pp = PlayPriority, t = NoThrottle, s = Sharpen, h = HalfMsTimer;
            Sharpen = false; EnsureSharpen(); Sharpen = s;
            Priority = false; PlayPriority = false; NoThrottle = false; HalfMsTimer = false;
            ApplyPriority(); ApplyThrottle();
            Priority = p; PlayPriority = pp; NoThrottle = t; HalfMsTimer = h;
        }

        // ── 그래픽 설정 기록 (다음 저사양 옵션을 고르는 근거) ──
        private static bool renderLogged;
        internal static void LogRenderOnce()
        {
            if (renderLogged) return;
            renderLogged = true;
            try
            {
                var sb = new System.Text.StringBuilder("[저사양] 그래픽 설정: ");
                sb.AppendFormat("품질 단계 {0}, 안티에일리어싱 {1}x, 수직동기 {2}, 그림자 {3}, 텍스처 {4}, 이방성 {5}, 파티클 레이캐스트 {6}, 소프트 파티클 {7}",
                    QualitySettings.names[QualitySettings.GetQualityLevel()], QualitySettings.antiAliasing, QualitySettings.vSyncCount,
                    QualitySettings.shadows, QualitySettings.globalTextureMipmapLimit, QualitySettings.anisotropicFiltering, QualitySettings.particleRaycastBudget, QualitySettings.softParticles);
                foreach (var c in Camera.allCameras)
                    sb.AppendFormat(" | 카메라 {0}: MSAA {1}, HDR {2}, 경로 {3}, 대상 {4}, 깊이 {5}, 컬링 {6:X}",
                        c.name, c.allowMSAA, c.allowHDR, c.actualRenderingPath, c.targetTexture != null ? c.targetTexture.width + "x" + c.targetTexture.height : "화면", c.depth, c.cullingMask);
                sb.AppendFormat(" | 화면 {0}x{1} {2}, 그래픽카드 {3}", Screen.width, Screen.height, Screen.fullScreenMode, SystemInfo.graphicsDeviceName);
                Lg.I(sb.ToString());
            }
            catch (Exception ex) { Lg.I("[저사양] 그래픽 설정 기록 실패: " + ex.Message); }
        }

        internal static string Summary()
        {
            if (!NoFft && !Priority && !NoThrottle && RenderScalePct >= 100 && !HalfRender.Enabled && !AutoRes) return "";
            string rt = ""; try { var cam = scrCamera.instance; var t = cam == null ? null : camRTRef(cam); if (t != null) rt = ", 게임 화면 " + t.width + "x" + t.height; } catch { }
            string renderVerification="";
#if DEV || AUTOTEST
            renderVerification=RenderVerify.Summary();
#endif
            return string.Format(" | 저사양: 우선순위 {0}, 절전 제한 끔 {1}, 음악 반응 계산 건너뜀 {2}번 (돈 것 {3}번), 해상도 배율 {4}%{5}, 선명도 보정 {6}프레임",
                priorityOn ? "높음" : "보통", throttleOn, FftSkipped, FftRun, RenderScalePct, rt, SharpenFrames) + (AutoRes ? string.Format(", 자동 해상도: 목표 {0:F0} FPS, 내림 {1}번(되돌림 {4}번), 올림 {2}번, 끝났을 때 {3}%", LastTarget, AutoDown, AutoUp, AutoPct, AutoRevert) : "") + Fsr.Summary() + HalfRender.Summary() + renderVerification;
        }
    }
}

namespace StutterFix
{
    // OverlayCam(낮은 해상도 게임 화면을 늘려 그리는 카메라)에 붙는 선명도 보정. 켜져 있을 때만 enabled.
    internal class UpscaleSharpen : MonoBehaviour
    {
        private void OnRenderImage(RenderTexture src, RenderTexture dst)
        {
            var m = LowEnd.SharpenMat;
            if (m == null) { Graphics.Blit(src, dst); return; }
            m.SetFloat(MaterialPropertyIds.P_TimeX, 1f);
            m.SetVector(MaterialPropertyIds.P_ScreenResolution, new Vector4(src.width, src.height, 0f, 0f));
            m.SetFloat(MaterialPropertyIds.P_Value, LowEnd.SharpenValue);
            m.SetFloat(MaterialPropertyIds.P_Value2, 1f);
            Graphics.Blit(src, dst, m);
            LowEnd.SharpenFrames++;
        }
    }
}
