using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using HarmonyLib;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.Rendering;
using UnityEngine.UI;

namespace StutterFix
{
    internal static class EnginePatch
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr GetModuleHandleW(string lpModuleName);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool VirtualProtect(IntPtr lpAddress, UIntPtr dwSize, uint flNewProtect, out uint lpflOldProtect);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool FlushInstructionCache(IntPtr hProcess, IntPtr lpBaseAddress, UIntPtr dwSize);

        private const uint PAGE_EXECUTE_READWRITE = 0x40;
        private const string ExpectedUnityVersion = "6000.3.25f1";

        // ── 1) SpriteMask 렌더 노드 배열 2배 확장 패치 (Unity 6000.3.25f1 정확한 RVA 0x1148649) ──
        private const int MaskGrowRva = 0x1148649;
        private static readonly byte[] MaskGrowGuard    = { 0x48, 0x3B, 0xD8, 0x76, 0x0B }; // cmp rbx,rax / jbe
        private static readonly byte[] MaskGrowOriginal = { 0x48, 0x8B, 0xD3, 0x49, 0x8B, 0xCF };
        private static readonly byte[] MaskGrowPatched  = { 0x49, 0x8B, 0xCF, 0x8D, 0x14, 0x1B };
        private static bool maskApplied;

        // WaitSkip v6 (D3D11 only): keep the original TimeUpdate condition and
        // pair each skipped wait with OnAfterPresent, without blocking or trampolines.
        // 19-byte inline replacement falls through to Unity's existing wall clock path.
        private const int WaitInlineRva = 0x5D0A64;
        private static readonly byte[] WaitInlineBefore = {
            0xE8,0xE7,0x05,0x13,0x00, 0x48,0x8B,0xC8, 0x48,0x8B,0x10,
            0xFF,0x92,0x98,0x06,0x00,0x00, 0xEB,0x34 };
        private static readonly byte[] WaitInlineAfter = {
            0x48,0x8B,0x05,0x55,0x2C,0xCA,0x01, // mov rax,[UnityPlayer+0x22736C0]
            0xF0,0x48,0xFF,0x80,0x68,0x5E,0x00,0x00, // lock inc [rax+0x5E68]
            0x90,0x90,0x90,0x90 };
        private const string WaitUnitySha256 = "7e362b4c6ecee6fb493b1872cda5a5a0caf44f3b131b3c4bad132f0d1309f436";
        private static bool waitApplied;

        // ── 3) 스크립트 호출마다 부르는 MonoBehaviour::IsStateMachineBehaviour 의 원자 연산 4번(약한 참조 잠그기/풀기)을 일반 읽기로 ──
        // 메인 스레드에서만 부르는 곳이라 결과가 같다: 제어 블록 없음 -> false, 사용 수 0 -> false, 스크립트 정보 없음 -> false, 아니면 [info+0x38].
        private const int SmbRva = 0x778E60;
        private static readonly byte[] SmbOriginal = { 0x48,0x89,0x5C,0x24,0x08,0x48,0x89,0x74,0x24,0x10,0x57,0x48,0x83,0xEC,0x20,0x33,0xDB,0xBE,0xFF,0xFF,0xFF,0xFF,0x48,0x39,0x99,0xE8,0x00,0x00,0x00,0x74,0x57,0x4C,0x8B,0x89,0xE0,0x00,0x00,0x00 };
        private static readonly byte[] SmbPatched = { 0x48,0x8B,0x81,0xE8,0,0,0, 0x48,0x85,0xC0, 0x74,0x17, 0x83,0x78,0x08,0x00, 0x74,0x11, 0x48,0x8B,0x81,0xE0,0,0,0, 0x48,0x85,0xC0, 0x74,0x05, 0x0F,0xB6,0x40,0x38, 0xC3, 0x31,0xC0, 0xC3 };
        private static bool smbApplied;
        internal static string SmbFast(bool on)
        {
            if (on == smbApplied) return "already " + on;
            if (Application.unityVersion != ExpectedUnityVersion) return "unity version " + Application.unityVersion;
            IntPtr module = GetModuleHandleW("UnityPlayer.dll");
            if (module == IntPtr.Zero) return "no module";
            IntPtr target = (IntPtr)(module.ToInt64() + SmbRva);
            byte[] want = on ? SmbOriginal : SmbPatched, put = on ? SmbPatched : SmbOriginal;
            if (!MatchBytes(target, want)) return "byte mismatch";
            if (!WriteBytes(target, put)) return "write failed";
            smbApplied = on; Lg.I("[엔진 패치] 스크립트 호출 검사 가볍게(0x778E60) " + (on ? "켬" : "끔"));
            return "ok " + on;
        }

        internal static void MaskGrow(bool on)
        {
            if (on == maskApplied) return;
            if (Application.unityVersion != ExpectedUnityVersion) return;
            IntPtr module = GetModuleHandleW("UnityPlayer.dll");
            if (module == IntPtr.Zero) return;
            IntPtr target = (IntPtr)(module.ToInt64() + MaskGrowRva);
            for (int i = 0; i < MaskGrowGuard.Length; i++)
                if (Marshal.ReadByte(target, i - MaskGrowGuard.Length) != MaskGrowGuard[i])
                {
                    Lg.I("[엔진 패치] 건너뜀: MaskGrow guard mismatch");
                    return;
                }
            byte[] want = on ? MaskGrowOriginal : MaskGrowPatched;
            byte[] put  = on ? MaskGrowPatched  : MaskGrowOriginal;
            if (!MatchBytes(target, want))
            {
                Lg.I("[엔진 패치] 건너뜀: MaskGrow byte mismatch");
                return;
            }
            if (WriteBytes(target, put))
            {
                maskApplied = on;
                Lg.I("[엔진 패치] 마스크 노드 배열 늘리기(0x1148649) " + (on ? "켬" : "끔"));
            }
        }

        // 엔진 파일 지문(약 0.2초)은 모드가 켜지는 동안 다른 스레드에서 구해 둔다
        private static System.Threading.Tasks.Task<string> engineHash;
        internal static void HashAhead()
        {
            string path = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Application.dataPath), "UnityPlayer.dll");
            engineHash = System.Threading.Tasks.Task.Run(() => { using (var file = System.IO.File.OpenRead(path)) return NativeHash.Sha256(file); });
        }
        private static string EngineHash(string path)
        {
            var ahead = engineHash; if (ahead != null) try { return ahead.Result; } catch { engineHash = null; }   // 켜져 있는 동안 바뀔 수 없는 파일이라 계속 쓴다
            using (var file = System.IO.File.OpenRead(path)) return NativeHash.Sha256(file);
        }

        internal static void WaitSkip(bool on)
        {
            if (on == waitApplied) return;
            if (Application.unityVersion != ExpectedUnityVersion) return;
            IntPtr mod = GetModuleHandleW("UnityPlayer.dll");
            if (mod == IntPtr.Zero) return;
            IntPtr target = IntPtr.Add(mod, WaitInlineRva);
            if (on)
            {
                if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D11) return;
                // Same-version custom players must not receive this fixed-RVA patch.
                try
                {
                    string path = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Application.dataPath), "UnityPlayer.dll");
                    if (EngineHash(path) != WaitUnitySha256)
                        { Lg.I("[엔진 패치] 건너뜀: WaitSkip v6 UnityPlayer SHA256 불일치"); return; }
                }
                catch (Exception e)
                { Lg.I("[엔진 패치] 건너뜀: WaitSkip v6 identity " + e.Message); return; }
                // JE must remain original (also rejects a still-loaded v5 patch).
                // Verify the real device, original atomic increment, and resize guard.
                if (!MatchBytes(IntPtr.Add(mod, 0x5D0A62), new byte[] {0x74,0x13}) ||
                    !MatchBytes(target, WaitInlineBefore) || !WaitCounterGuards(mod))
                { Lg.I("[엔진 패치] 건너뜀: WaitSkip v6 바이트 불일치; v5 사용 중이면 게임 재시작 필요"); return; }
                long device = ReadWaitInt64(IntPtr.Add(mod, 0x22736C0));
                long table = device == 0 ? 0 : ReadWaitInt64((IntPtr)device);
                if (table == 0 || ReadWaitInt64((IntPtr)(table + 0x698)) != mod.ToInt64() + 0x9306F0)
                { Lg.I("[엔진 패치] 건너뜀: WaitSkip v6 D3D11 device 불일치"); return; }
            }
            if (!MatchBytes(target, on ? WaitInlineBefore : WaitInlineAfter))
            { Lg.I("[엔진 패치] WaitSkip v6 원복/적용 중단: 바이트 불일치"); return; }
            // One contiguous write: no multi-site partially applied state.
            if (WriteBytes(target, on ? WaitInlineAfter : WaitInlineBefore))
            {
                waitApplied = on;
                Lg.I("[엔진 패치] 화면 대기 건너뛰기(WaitSkip v6 D3D11 paired counter) " + (on ? "켬" : "끔"));
            }
        }

        private static bool WaitCounterGuards(IntPtr mod)
        {
            return MatchBytes(IntPtr.Add(mod, 0x930810), new byte[] {0xF0,0x48,0xFF,0x83,0x68,0x5E,0,0}) &&
                MatchBytes(IntPtr.Add(mod, 0x930E45), new byte[] {0xF0,0x48,0xFF,0x83,0x70,0x5E,0,0}) &&
                MatchBytes(IntPtr.Add(mod, 0x947BB6), new byte[] {0x48,0x8B,0x05,0x03,0xBB,0x92,0x01}) &&
                MatchBytes(IntPtr.Add(mod, 0x947BCD), new byte[] {0x4C,0x3B,0xD0,0x0F,0x85,0xE0,0x01,0,0});
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ReadProcessMemory(IntPtr process, IntPtr address, byte[] bytes, IntPtr size, out IntPtr read);

        private static long ReadWaitInt64(IntPtr address)
        {
            byte[] bytes = new byte[8]; IntPtr read;
            if (address == IntPtr.Zero || !ReadProcessMemory(GetCurrentProcess(), address, bytes, (IntPtr)8, out read) || read.ToInt64() != 8)
                return 0;
            return BitConverter.ToInt64(bytes, 0);
        }

#if AUTOTEST
        internal static void WaitSkipState()
        {
            IntPtr mod = GetModuleHandleW("UnityPlayer.dll");
            if (mod == IntPtr.Zero || Application.unityVersion != ExpectedUnityVersion ||
                SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D11 || !WaitCounterGuards(mod))
            { Lg.I("[waitskip] state unavailable: Unity/D3D11/byte guard mismatch"); return; }
            long device = ReadWaitInt64(IntPtr.Add(mod, 0x22736C0));
            if (device == 0) { Lg.I("[waitskip] state unavailable: no device"); return; }
            // Read-only sample, not a render-thread barrier; Present may advance between reads.
            long a = ReadWaitInt64((IntPtr)(device + 0x5E68));
            long b = ReadWaitInt64((IntPtr)(device + 0x5E70));
            Lg.I("[waitskip] applied=" + waitApplied + " inlineOriginal=" + MatchBytes(IntPtr.Add(mod, WaitInlineRva), WaitInlineBefore) +
                " inlinePatched=" + MatchBytes(IntPtr.Add(mod, WaitInlineRva), WaitInlineAfter) +
                " adjGuardA=" + a + " adjGuardB=" + b + " delta=" + (a-b) + " sampled=true");
        }
#endif

        // 확인된 엔진 빌드에서만: 그 자리가 want 와 같은지 / 같으면 put 으로 바꾸기
        internal static bool Same(int rva, byte[] want) { IntPtr m; return Application.unityVersion == ExpectedUnityVersion && (m = GetModuleHandleW("UnityPlayer.dll")) != IntPtr.Zero && MatchBytes((IntPtr)(m.ToInt64() + rva), want); }
        internal static bool Swap(int rva, byte[] want, byte[] put) { IntPtr a = (IntPtr)(GetModuleHandleW("UnityPlayer.dll").ToInt64() + rva); return MatchBytes(a, want) && WriteBytes(a, put); }
        private static bool MatchBytes(IntPtr addr, byte[] expected)
        {
            for (int i = 0; i < expected.Length; i++)
                if (Marshal.ReadByte(addr, i) != expected[i]) return false;
            return true;
        }

        private static bool WriteBytes(IntPtr addr, byte[] bytes)
        {
            uint oldProtect;
            UIntPtr size = (UIntPtr)bytes.Length;
            if (!VirtualProtect(addr, size, PAGE_EXECUTE_READWRITE, out oldProtect)) return false;
            try
            {
                Marshal.Copy(bytes, 0, addr, bytes.Length);
                FlushInstructionCache(GetCurrentProcess(), addr, size);
                return true;
            }
            finally
            {
                uint dummy;
                VirtualProtect(addr, size, oldProtect, out dummy);
            }
        }

        // ── 3) 무손실 CPU + GPU 가속 (TightLate.SkipSame + UpdateEvalMemo + ClipperSkip + EventSystem/SendMouseEvents 유휴 생략 + Flash 투명 쿼드 컬링) ──
        private static bool turboActive;
        private static Harmony turboHarmony;
        private static readonly List<Camera> disabledIdleCams = new List<Camera>();
        private static readonly List<(Camera cam, DepthTextureMode mode, bool occ)> savedCamModes = new List<(Camera, DepthTextureMode, bool)>();
        private static readonly List<Renderer> flashRenderers = new List<Renderer>();
        private static readonly List<Material> flashMaterials = new List<Material>();
        private static bool prevGpuListCaching, prevTightSkipSame, prevEvalMemo;
        private static long mouseSkippedFrames, flashCulledFrames, clipperSkippedFrames, eventSysSkippedFrames;

        internal static void TurboCommand(string arg)
        {
            string cmd = (arg ?? "").Trim().ToLowerInvariant();
            if (cmd == "off")
            {
                DisableTurbo();
                Lg.I("[turbo] 꺼짐");
                return;
            }
            if (cmd == "state")
            {
                Lg.I($"[turbo] active={turboActive} gpuLateCache={TightLate.GpuListCaching} tightSkipSame={TightLate.SkipSame} evalMemo={UpdateEvalMemo.Enabled} mouseSkips={mouseSkippedFrames} eventSysSkips={eventSysSkippedFrames} flashCulled={flashCulledFrames} clipperSkips={clipperSkippedFrames}");
                return;
            }
            DisableTurbo();
            bool exactOnly = cmd == "safe" || cmd == "safe2" || cmd == "lite"; bool keepDepth = cmd == "safe2" || cmd == "lite"; bool scanRenderers = cmd != "lite";   // lite: 곡 시작 끊김을 피하려고 모든 렌더러 훑기를 하지 않는다   // UI 마스크 잘라내기 건너뛰기와 거의 투명한 플래시 판 숨기기를 뺀다(결과가 정확히 같다고 확인되지 않음)
            turboActive = true;
            mouseSkippedFrames = 0;
            flashCulledFrames = 0;
            clipperSkippedFrames = 0;
            eventSysSkippedFrames = 0;

            prevGpuListCaching = TightLate.GpuListCaching;
            prevTightSkipSame = TightLate.SkipSame;
            prevEvalMemo = UpdateEvalMemo.Enabled;

            TightLate.GpuListCaching = true;
            TightLate.SkipSame = true;
            UpdateEvalMemo.Enabled = true;

            int depthCleared = 0;
            foreach (var c in Resources.FindObjectsOfTypeAll<Camera>())
            {
                if (!c || !c.gameObject.scene.IsValid()) continue;
                if (c.name == "PausePlanets" && c.enabled)
                {
                    c.enabled = false;
                    disabledIdleCams.Add(c);
                }
                if (!keepDepth && (c.depthTextureMode != DepthTextureMode.None || c.useOcclusionCulling))
                {
                    savedCamModes.Add((c, c.depthTextureMode, c.useOcclusionCulling));
                    c.depthTextureMode = DepthTextureMode.None;
                    c.useOcclusionCulling = false;
                    depthCleared++;
                }
            }

            int rflagsCount = 0;
            if (scanRenderers) foreach (var r in Resources.FindObjectsOfTypeAll<Renderer>())
            {
                if (!r || !r.gameObject.scene.IsValid()) continue;
                r.shadowCastingMode = ShadowCastingMode.Off;
                r.receiveShadows = false;
                r.lightProbeUsage = LightProbeUsage.Off;
                r.reflectionProbeUsage = ReflectionProbeUsage.Off;
                r.motionVectorGenerationMode = MotionVectorGenerationMode.ForceNoMotion;
                r.allowOcclusionWhenDynamic = false;
                rflagsCount++;

                string rn = r.name ?? "";
                if (!exactOnly && (rn == "Flash" || rn == "FlashPlusBackground" || rn == "FlashPlusForeground" || rn == "FlashEndscreen"))
                {
                    var mat = r.sharedMaterial;
                    if (mat != null && mat.HasProperty("_Color"))
                    {
                        flashRenderers.Add(r);
                        flashMaterials.Add(mat);
                    }
                }
            }

            Camera.onPreCull -= OnPreCullFlashSkip;
            Camera.onPreCull += OnPreCullFlashSkip;

            turboHarmony = new Harmony("StutterFix.CleanTurbo");
            var smeType = TypeNames.Find("UnityEngine.SendMouseEvents");
            var sme = smeType != null ? AccessTools.Method(smeType, "DoSendMouseEvents") : null;
            if (sme != null)
                turboHarmony.Hook(sme, prefix: new HarmonyMethod(typeof(EnginePatch), nameof(SendMouseEventsPrefix)));

            var esUpdate = AccessTools.Method(typeof(EventSystem), "Update");
            if (esUpdate != null)
                turboHarmony.Hook(esUpdate, prefix: new HarmonyMethod(typeof(EnginePatch), nameof(EventSystemUpdatePrefix)));

            var cullMethod = AccessTools.Method(typeof(ClipperRegistry), "Cull");
            if (cullMethod != null && !exactOnly)
                turboHarmony.Hook(cullMethod, prefix: new HarmonyMethod(typeof(EnginePatch), nameof(ClipperCullPrefix)));

            Lg.I($"[turbo] 켜짐 mode=clean_lossless_v14 idleCamsDisabled={disabledIdleCams.Count} depthCleared={depthCleared} rflags={rflagsCount} flashQuads={flashRenderers.Count}");
        }

        private static void OnPreCullFlashSkip(Camera cam)
        {
            if (!turboActive || flashRenderers.Count == 0) return;
            for (int i = 0; i < flashRenderers.Count; i++)
            {
                var r = flashRenderers[i];
                var m = flashMaterials[i];
                if (!r || !m) continue;
                bool transparent = m.color.a <= 1e-4f;
                if (r.forceRenderingOff != transparent)
                    r.forceRenderingOff = transparent;
                if (transparent) flashCulledFrames++;
            }
        }

        public static bool ClipperCullPrefix()
        {
            if (!turboActive || !Hitch.Playing) return true;
            var ctrl = ADOBase.controller;
            if (ctrl == null || ctrl.paused) return true;
            if (scnEditor.instance != null && !scnEditor.instance.playMode) return true;
            if ((Time.frameCount & 31) == 0) return true;
            clipperSkippedFrames++;
            return false;
        }

        public static bool EventSystemUpdatePrefix()
        {
            if (!turboActive || !Hitch.Playing) return true;
            var ctrl = ADOBase.controller;
            if (ctrl == null || ctrl.paused) return true;
            if (scnEditor.instance != null && !scnEditor.instance.playMode) return true;
            if (Input.anyKey || Input.anyKeyDown || Input.GetMouseButton(0) || Input.GetMouseButton(1)) return true;
            eventSysSkippedFrames++;
            return false;
        }

        internal static void DisableTurbo()
        {
            Camera.onPreCull -= OnPreCullFlashSkip;
            for (int i = 0; i < flashRenderers.Count; i++)
                if (flashRenderers[i]) flashRenderers[i].forceRenderingOff = false;
            flashRenderers.Clear();
            flashMaterials.Clear();

            for (int i = 0; i < savedCamModes.Count; i++)
            {
                var entry = savedCamModes[i];
                if (entry.cam)
                {
                    entry.cam.depthTextureMode = entry.mode;
                    entry.cam.useOcclusionCulling = entry.occ;
                }
            }
            savedCamModes.Clear();

            if (turboHarmony != null)
            {
                try { turboHarmony.Unhook("StutterFix.CleanTurbo"); } catch { }
                turboHarmony = null;
            }
            foreach (var c in disabledIdleCams) if (c) c.enabled = true;
            disabledIdleCams.Clear();
            if (turboActive)
            {
                TightLate.GpuListCaching = prevGpuListCaching;
                TightLate.SkipSame = prevTightSkipSame;
                UpdateEvalMemo.Enabled = prevEvalMemo;
            }
            turboActive = false;
        }

        public static bool SendMouseEventsPrefix()
        {
            if (!turboActive || !Hitch.Playing) return true;
            var ctrl = ADOBase.controller;
            if (ctrl == null || ctrl.paused) return true;
            if (scnEditor.instance != null && !scnEditor.instance.playMode) return true;
            if (Input.GetMouseButton(0) || Input.GetMouseButton(1) || Input.GetMouseButtonDown(0) || Input.GetMouseButtonUp(0)) return true;
            mouseSkippedFrames++;
            return false;
        }

        // ── 4) 비관리자 DwmGetCompositionTimingInfo 지연 측정기 (292B 구조체) ──
        [DllImport("dwmapi.dll")] private static extern int DwmGetCompositionTimingInfo(IntPtr hwnd, IntPtr pTimingInfo);
        private static readonly uint[] DwmSizes = { 292u, 296u, 288u, 284u, 304u };
        private static uint workingDwmSize;
        private static IntPtr dwmBuf;
        private static bool latActive;
        private static long latSamples, latSumOut, latMaxOut, latSumPending, latMaxPending, latSumLate;
        private static double latSumMs, latMaxMs;

        internal static void LatencyCommand(string arg)
        {
            string cmd = (arg ?? "").Trim().ToLowerInvariant();
            if (cmd == "on" || cmd == "reset")
            {
                if (dwmBuf == IntPtr.Zero) dwmBuf = Marshal.AllocHGlobal(512);
                latSamples = latSumOut = latMaxOut = latSumPending = latMaxPending = latSumLate = 0;
                latSumMs = latMaxMs = 0;
                latActive = true;
            }
            else if (cmd == "off") { latActive = false; }
            else if (cmd == "state")
            {
                if (latSamples <= 0) { Lg.I("[latprobe] 표본 없음"); return; }
                Lg.I(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "[latprobe] samples={0} maxQueued={1} waitSkip={2} outstanding_avg={3:F2} outstanding_max={4} pending_avg={5:F2} pending_max={6} late_frames={7} queue_latency_avg_ms={8:F2} queue_latency_max_ms={9:F2}",
                    latSamples, QualitySettings.maxQueuedFrames, waitApplied,
                    (double)latSumOut / latSamples, latMaxOut,
                    (double)latSumPending / latSamples, latMaxPending,
                    latSumLate, latSumMs / latSamples, latMaxMs));
            }
        }

        internal static void LatencySampleFrame()
        {
            if (!latActive || dwmBuf == IntPtr.Zero) return;
            try
            {
                int hr = -1;
                if (workingDwmSize != 0)
                {
                    for (int k = 0; k < 512; k += 8) Marshal.WriteInt64(dwmBuf, k, 0L);
                    Marshal.WriteInt32(dwmBuf, 0, (int)workingDwmSize);
                    hr = DwmGetCompositionTimingInfo(IntPtr.Zero, dwmBuf);
                }
                else
                {
                    foreach (uint sz in DwmSizes)
                    {
                        for (int k = 0; k < 512; k += 8) Marshal.WriteInt64(dwmBuf, k, 0L);
                        Marshal.WriteInt32(dwmBuf, 0, (int)sz);
                        hr = DwmGetCompositionTimingInfo(IntPtr.Zero, dwmBuf);
                        if (hr >= 0) { workingDwmSize = sz; break; }
                    }
                }
                if (hr < 0) return;

                ulong cFrameSubmitted = (ulong)Marshal.ReadInt64(dwmBuf, 148);
                uint cFramesPending = (uint)Marshal.ReadInt32(dwmBuf, 180);
                uint cFramesMissed = (uint)Marshal.ReadInt32(dwmBuf, 192);
                ulong cFramesComplete = (ulong)Marshal.ReadInt64(dwmBuf, 212);

                long outFrames = 0;
                if (cFrameSubmitted >= cFramesComplete)
                {
                    ulong diff = cFrameSubmitted - cFramesComplete;
                    if (diff < 64UL) outFrames = (long)diff;
                }
                if (outFrames == 0 && cFramesPending > 0 && cFramesPending < 64u)
                    outFrames = cFramesPending;

                double refreshHz = Screen.currentResolution.refreshRate > 0 ? Screen.currentResolution.refreshRate : 165.0;
                double framePeriodMs = 1000.0 / refreshHz;
                double estQueueMs = Math.Max(1L, outFrames) * framePeriodMs;

                latSamples++;
                latSumOut += Math.Max(1L, outFrames);
                if (outFrames > latMaxOut) latMaxOut = outFrames;
                latSumPending += Math.Max(1u, cFramesPending);
                if (cFramesPending > latMaxPending) latMaxPending = cFramesPending;
                if (cFramesMissed > 0) latSumLate++;
                latSumMs += estQueueMs;
                if (estQueueMs > latMaxMs) latMaxMs = estQueueMs;
            }
            catch { }
        }
    }
}
