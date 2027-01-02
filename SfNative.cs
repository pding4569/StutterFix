using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace StutterFix
{
    // sfnative.dll (이 모드가 직접 쓴 C 코드, native/sfnative/sfnative.c): PNG 필터 되돌리기와 DXT 압축을 네이티브로 한다.
    //
    // Arche 이미지 불러오기에서 작업 스레드 시간(합계)의 대부분이 필터 되돌리기 16초와 DXT 압축 34초였다(유니티 Mono 는 C# 을 느리게 돈다).
    // 같은 계산을 C 로 옮겼다. 결과 검증(2026-09-26):
    //   필터 되돌리기: 맵 폴더 PNG 전부의 모든 줄에서 C# 결과와 바이트 비교
    //   DXT: Arche 이미지 251장, 블록 6,280만 개 전부 C# 과 같음, 원본 대비 오차 같음
    // DXT 압축은 ISPC(인텔 SPMD 컴파일러)로 같은 계산을 블록 여러 개씩 동시에 한다(native/sfnative/sfdxt.ispc, CPU 에 따라 SSE2/SSE4.1/AVX2).
    //   2026-09-27: Arche 이미지 251장 블록 6,280만 개가 세 경로 모두 C# 과 전부 같음. 10억 픽셀 11.9초 -> AVX2 3.5초(SSE4.1 5.9, SSE2 8.4).
    // 개발자용은 곡 불러오기 중 일부 호출을 C# 으로도 해서 계속 비교한다(다르면 로그).
    // DLL 을 못 불러오면 Ready 가 false 로 남고 C# 길을 쓴다.
    internal static unsafe class SfNative
    {
        internal static bool Ready;
        internal static bool Enabled = true;
        internal static string Status = "안 불러옴";
        internal static long UnfilterRows, DxtRows, DevChecks, DevMismatch;
        internal static string FirstMismatch = "";

        [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)] private static extern IntPtr LoadLibraryW(string path);
        [DllImport("kernel32", CharSet = CharSet.Ansi)] private static extern IntPtr GetProcAddress(IntPtr mod, string name);
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)] private static extern int sf_version();
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)] private static extern void sf_dxt_init();
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)] private static extern int sf_unfilter_to(byte* d, byte* s, byte* p, int n, int bpp, int filter);
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)] private static extern int sf_unfilter_inplace(byte* c, byte* p, int n, int bpp, int filter);
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)] private static extern void sf_dxt_encode_rows(byte* src, int w, int h, int layout, int dxt5, byte* dst, int by0, int by1);
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)] private static extern int sf_downscale(byte* s, int w, int h, int bpp, byte* d, int nw, int nh);
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)] private static extern int sf_unfilter_downscale(byte* raw, int w, int h, int bpp, byte* d, int nw, int nh);
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)] private static extern int sf_png_shrink(byte* zlib, int zlen, int w, int h, int bpp, byte* d, int nw, int nh);
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)] private static extern void sf_set_swapchain(IntPtr sc);
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr sf_present_event_ptr();
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)] private static extern int sf_present_count();
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)] private static extern int sf_present_fail_count();
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)] private static extern int sf_present_last_hr();
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)] private static extern int sf_present_rebind_count();
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)] private static extern long sf_bc7_encode_rows3(byte* src, int w, int h, int layout, byte* dst, int by0, int by1);
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr sf_shape_begin(int w, int h, int ao, int fg, int margin);
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)] private static extern void sf_shape_rows(IntPtr ctx, byte* px, int y0, int y1);
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)] private static extern void sf_shape_end(IntPtr ctx, ulong* fine);
        // 형태 칸을 줄 단위로(그림을 푸는 동안 줄이 캐시에 있을 때). 2026-12-21
        internal static bool BatchReady;  // 타일 묶음의 가만히 있는 것 거르기(ObjFloorBatch.cs)
        internal static bool TileReady;   // 타일 쉬기(TileRest.cs)
        internal static bool StepReady;  // 애니메이션 한 번에(AnimStep.cs)
        internal static bool WalkReady; // 타일 앞당겨 부르기(TileAhead.cs)
        internal static bool AheadReady; // 앞당겨 부르기(PrepLean.cs)
        internal static bool SheetReady; // 타일 재질 묶음(TileSheet.cs)
        internal static bool KeepReady;  // 장식 되돌리기 비교(DecoKeep.cs)
        internal static bool LateReady;  // 장식 위치 한 번에(LateBatch.cs)
        internal static bool BehReady;   // 할 일 없는 스크립트 쉬기(ScriptRest.cs)
        internal static bool RenderersOnReady;   // 켜진 렌더러 골라내기(SpriteMaskRest.cs)
        internal static bool DecoPrefetchReady;   // 장식 위치 미리 당기기(TightLate.cs)
        internal static bool ShapeRowsReady;
        internal static IntPtr ShapeBegin(int w, int h, int ao, int fg, int margin) { return Use && ShapeRowsReady ? sf_shape_begin(w, h, ao, fg, margin) : IntPtr.Zero; }
        internal static void ShapeRows(IntPtr ctx, byte* px, int y0, int y1) { sf_shape_rows(ctx, px, y0, y1); }
        internal static void ShapeEnd(IntPtr ctx, ulong* fine) { sf_shape_end(ctx, fine); }
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)] private static extern int sf_shape_scan(byte* px, int w, int h, int ao, int fg, int margin, ulong* fine);
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)] private static extern int sf_res_probe100(byte* px, int w, int h, int bpp, int k, int step);
        // 화면 흔들기 준비(ShakeFast.cs). 같은 DLL 부터 이미지를 있던 텍스처에 바로 올리는 작업(offer.cpp op 4)도 있다.
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)] private static extern int sf_shake(float duration, float strength, int n, float randomness, int fade, uint* state, float* until, float* angle, float* turn, float* size, float* scale);
        internal static bool ShakeReady;
        internal static bool Shake(float duration, float strength, int n, float randomness, bool fade, uint* state, float* until, float* angle, float* turn, float* size, out float scale)
        { float k = 0f; bool ok = Use && ShakeReady && sf_shake(duration, strength, n, randomness, fade ? 1 : 0, state, until, angle, turn, size, &k) == 0; scale = k; return ok; }
        internal static bool ResProbeReady;
        internal static double ResProbe(byte* px, int w, int h, int bpp, int k, int step) { return sf_res_probe100(px, w, h, bpp, k, step) / 100.0; }   // 표본 없으면 -0.01
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)] private static extern int sf_upsample_psnr100(byte* o, int w, int h, int bpp, byte* s, int sw, int sh, int rowStep);
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)] private static extern long sf_bc7_encode_rows2_c(byte* src, int w, int h, int layout, byte* dst, int by0, int by1);
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)] private static extern void sf_bc7_decode(byte* src, int w, int h, byte* dst);
        internal static long Bc7EncodeRowsRef(byte* src, int w, int h, int layout, byte* dst, int by0, int by1) { return sf_bc7_encode_rows2_c(src, w, h, layout, dst, by0, by1); }   // 시험용 C 판
        internal static void Bc7Decode(byte* src, int w, int h, byte* dst) { sf_bc7_decode(src, w, h, dst); }   // 시험용 해독(모드 1·3·4·5·6·7)
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)] private static extern long sf_alpha_count(byte* px, int w, int h, int ao);
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)] private static extern int sf_alpha_min(byte* px, int w, int h, int ao);
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)] private static extern int sf_dxt1_psnr100(byte* src, int w, int h, int layout, byte* blocks);
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)] private static extern int sf_bc7_psnr100(byte* src, int w, int h, int layout, byte* blocks);
        // BC7 압축(VRAM 맞춤 압축, 2026-12-10). 예전 DLL 이 올라와 있으면 없다.
        internal static bool Bc7Ready;
        internal static bool ResReady;   // 해상도 고르기: 줄였다 늘린 화질
        internal static double UpsamplePsnr(byte* o, int w, int h, int bpp, byte* s, int sw, int sh, int rowStep) { return sf_upsample_psnr100(o, w, h, bpp, s, sw, sh, rowStep) / 100.0; }
        internal static bool Bc1Ready;   // VRAM 맞춤 압축의 BC1(불투명 이미지): 불투명 확인·BC1 화질
        internal static bool Bc1 { get { return Use && Bc1Ready; } }
        internal static int AlphaMin(byte* px, int w, int h, int ao) { return sf_alpha_min(px, w, h, ao); }
        internal static bool AlphaCountReady;
        internal static long AlphaCount(byte* px, int w, int h, int ao) { return sf_alpha_count(px, w, h, ao); }
        internal static double Dxt1Psnr(byte* src, int w, int h, int layout, byte* blocks) { return sf_dxt1_psnr100(src, w, h, layout, blocks) / 100.0; }
        internal static bool ShapeReady;   // 형태 칸 픽셀 훑기(ShapeCellsCpu)
        internal static bool ShapeScan(byte* px, int w, int h, int ao, int fg, int margin, ulong* fine) { return Use && ShapeReady && sf_shape_scan(px, w, h, ao, fg, margin, fine) == 0; }
        internal static bool Bc7 { get { return Use && Bc7Ready; } }
        // 돌려주는 값: 보이는 오차 제곱합(알파를 곱한 RGB + 알파, 255^2 배 단위)
        internal static long Bc7EncodeRows(byte* src, int w, int h, int layout, byte* dst, int by0, int by1) { return sf_bc7_encode_rows3(src, w, h, layout, dst, by0, by1); }
        // 2영역 모드(1·3·7)까지 해 보는 압축(2026-12-21). 첫 압축이 기준 바로 아래(1dB 안)로 떨어진 그림만 다시 한다
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)] private static extern long sf_bc7_encode_rows_ex(byte* src, int w, int h, int layout, byte* dst, int by0, int by1, int candidates);
        internal static bool Bc7PartReady;
        internal static long Bc7EncodeRowsPart(byte* src, int w, int h, int layout, byte* dst, int by0, int by1) { return sf_bc7_encode_rows_ex(src, w, h, layout, dst, by0, by1, 4); }
        internal static double Bc7Psnr(byte* src, int w, int h, int layout, byte* blocks) { return sf_bc7_psnr100(src, w, h, layout, blocks) / 100.0; }

        // 긴 멈춤 동안 화면 다시 내보내기(WindowGhost.KeepPresenting): 그래픽 스레드에서 부를 함수 주소와 스왑체인, 결과 개수
        internal static bool PresentReady;
        internal static bool FrameGenReady;
        internal static bool TwoScaleReady;
        internal static bool CutReady;
        internal static bool JoinReady, BlurReady, BarReady, PollReady, FxReady;
        internal static IntPtr PresentEvent(IntPtr swapChain) { if (!Ready || !PresentReady) return IntPtr.Zero; sf_set_swapchain(swapChain); return sf_present_event_ptr(); }
        internal static int PresentCount { get { return Ready && PresentReady ? sf_present_count() : 0; } }
        internal static int PresentFails { get { return Ready && PresentReady ? sf_present_fail_count() : 0; } }
        internal static int PresentLastHr { get { return Ready && PresentReady ? sf_present_last_hr() : 0; } }
        internal static int PresentRebinds { get { return Ready && PresentReady ? sf_present_rebind_count() : 0; } }

        // 전체 경로로 먼저 올려 두면 DllImport("sfnative") 가 이미 올라온 것을 쓴다(libdeflate 와 같은 방식).
        internal static void Init(string path)
        {
            if (Ready) return;
            try
            {
                if (!File.Exists(path)) { Status = "DLL 없음"; return; }
                IntPtr mod = LoadLibraryW(path);
                if (mod == IntPtr.Zero) { Status = "DLL 불러오기 실패 (" + Marshal.GetLastWin32Error() + ")"; return; }
                // 화면 다시 내보내기 함수는 2.3.2 에 들어왔다. 게임이 예전 DLL 을 이미 올려 둔 채 모드만 다시 불러오면 없다.
                PresentReady = GetProcAddress(mod, "sf_present_rebind_count") != IntPtr.Zero;
                FrameGenReady = GetProcAddress(mod, "sf_framegen_setup") != IntPtr.Zero;
                TwoScaleReady = GetProcAddress(mod, "sf_ts_event") != IntPtr.Zero && GetProcAddress(mod, "sf_ts_config") != IntPtr.Zero && GetProcAddress(mod, "sf_ts_status") != IntPtr.Zero && GetProcAddress(mod, "sf_ts_texture") != IntPtr.Zero && GetProcAddress(mod, "sf_ts_prepare_texture") != IntPtr.Zero;
                RenderersOnReady = GetProcAddress(mod, "sf_renderers_on") != IntPtr.Zero;
                DecoPrefetchReady = GetProcAddress(mod, "sf_prefetch_decos") != IntPtr.Zero && GetProcAddress(mod, "sf_prefetch_recs") != IntPtr.Zero && GetProcAddress(mod, "sf_prefetch_floors") != IntPtr.Zero && GetProcAddress(mod, "sf_prefetch_floorrecs") != IntPtr.Zero;
                FxReady = GetProcAddress(mod, "sf_fx_map") != IntPtr.Zero && GetProcAddress(mod, "sf_fx_set") != IntPtr.Zero;
                StepReady = GetProcAddress(mod, "sf_step_init") != IntPtr.Zero && GetProcAddress(mod, "sf_step_tiles") != IntPtr.Zero && GetProcAddress(mod, "sf_step_unseen") != IntPtr.Zero;
                KeepReady = GetProcAddress(mod, "sf_keep_decos") != IntPtr.Zero;
                WalkReady = GetProcAddress(mod, "sf_walk") != IntPtr.Zero;
                AheadReady = GetProcAddress(mod, "sf_ahead") != IntPtr.Zero;
                SheetReady = GetProcAddress(mod, "sf_sheet_init") != IntPtr.Zero && GetProcAddress(mod, "sf_sheet_texture") != IntPtr.Zero && GetProcAddress(mod, "sf_sheet_differ") != IntPtr.Zero;
                LateReady = GetProcAddress(mod, "sf_late_init") != IntPtr.Zero && GetProcAddress(mod, "sf_late_decos") != IntPtr.Zero;
                BehReady = GetProcAddress(mod, "sf_beh_init") != IntPtr.Zero && GetProcAddress(mod, "sf_beh_move_before") != IntPtr.Zero && GetProcAddress(mod, "sf_beh_listed") != IntPtr.Zero && GetProcAddress(mod, "sf_beh_on_after") != IntPtr.Zero;
                BatchReady = GetProcAddress(mod, "sf_batch_quiet") != IntPtr.Zero;
                TileReady = GetProcAddress(mod, "sf_tile_poll") != IntPtr.Zero && GetProcAddress(mod, "sf_prefetch_materials") != IntPtr.Zero;
                JoinReady = GetProcAddress(mod, "sf_fuse_event") != IntPtr.Zero && GetProcAddress(mod, "sf_fuse_status") != IntPtr.Zero;
                BlurReady = GetProcAddress(mod, "sf_blur_event") != IntPtr.Zero && GetProcAddress(mod, "sf_blur_status") != IntPtr.Zero && GetProcAddress(mod, "sf_filter_status") != IntPtr.Zero;
                PollReady = GetProcAddress(mod, "sf_filter_poll") != IntPtr.Zero; BarReady = GetProcAddress(mod, "sf_bar_event") != IntPtr.Zero && GetProcAddress(mod, "sf_bar_set") != IntPtr.Zero && GetProcAddress(mod, "sf_bar_size") != IntPtr.Zero && GetProcAddress(mod, "sf_bar_status") != IntPtr.Zero;
                CutReady = GetProcAddress(mod, "sf_cut_event") != IntPtr.Zero && GetProcAddress(mod, "sf_cut_config") != IntPtr.Zero && GetProcAddress(mod, "sf_cut_status") != IntPtr.Zero;
                DownscaleReady = GetProcAddress(mod, "sf_downscale") != IntPtr.Zero;   // 2.5.1 (예전 DLL 이 올라와 있으면 C# 으로)
                FuseReady = GetProcAddress(mod, "sf_unfilter_downscale") != IntPtr.Zero;
                StreamReady = GetProcAddress(mod, "sf_png_shrink") != IntPtr.Zero;
                RowsReady = GetProcAddress(mod, "sf_png_rows") != IntPtr.Zero && GetProcAddress(mod, "sf_png_rows_ready") != IntPtr.Zero && sf_png_rows_ready() != 0;
                HashReady = GetProcAddress(mod, "sf_xxh64") != IntPtr.Zero;
                Utf8Ready = GetProcAddress(mod, "sf_utf8_decode") != IntPtr.Zero;
                BlobReady = GetProcAddress(mod, "sf_unrle") != IntPtr.Zero && GetProcAddress(mod, "sf_cache_read") != IntPtr.Zero;
                ShapeReady = GetProcAddress(mod, "sf_shape_scan") != IntPtr.Zero;
                ShapeRowsReady = GetProcAddress(mod, "sf_shape_begin") != IntPtr.Zero && GetProcAddress(mod, "sf_shape_rows") != IntPtr.Zero && GetProcAddress(mod, "sf_shape_end") != IntPtr.Zero;
                ResReady = GetProcAddress(mod, "sf_upsample_psnr100") != IntPtr.Zero;
                ResProbeReady = GetProcAddress(mod, "sf_res_probe100") != IntPtr.Zero;
                ShakeReady = GetProcAddress(mod, "sf_shake") != IntPtr.Zero;
                AlphaCountReady = GetProcAddress(mod, "sf_alpha_count") != IntPtr.Zero;
                Bc1Ready = GetProcAddress(mod, "sf_alpha_min") != IntPtr.Zero && GetProcAddress(mod, "sf_dxt1_psnr100") != IntPtr.Zero;
                Bc7Ready = GetProcAddress(mod, "sf_bc7_encode_rows3") != IntPtr.Zero && GetProcAddress(mod, "sf_bc7_psnr100") != IntPtr.Zero; Bc7PartReady = Bc7Ready && GetProcAddress(mod, "sf_bc7_encode_rows_ex") != IntPtr.Zero && GetProcAddress(mod, "sf_bc7_set_partition_gate") != IntPtr.Zero;
                int v = sf_version();
                if (v != 1) { Status = "버전이 다름 (" + v + ")"; return; }
                sf_dxt_init();
                Ready = true; Status = "사용 중";
            }
            catch (Exception ex) { Ready = false; Status = "실패: " + ex.Message; }
        }

        private static bool Use { get { return Ready && Enabled; } }
        private static int dxtCounter, rowCounter;
        [ThreadStatic] private static byte[] devA, devB;

        internal static void EncodeRows(byte* src, int w, int h, int layout, bool dxt5, byte* dst, int by0, int by1)
        {
            if (!Use) { DxtEncoder.EncodeRows(src, w, h, layout, dxt5, dst, by0, by1); return; }
            sf_dxt_encode_rows(src, w, h, layout, dxt5 ? 1 : 0, dst, by0, by1);
            Interlocked.Add(ref DxtRows, by1 - by0);
            // 개발자용: 16번에 한 번은 같은 줄 묶음을 C# 으로도 압축해 비교
            if (Edition.Dev && Interlocked.Increment(ref dxtCounter) % 16 == 0)
            {
                int bw = w / 4, bs = dxt5 ? 16 : 8;
                long off = (long)by0 * bw * bs, len = (long)(by1 - by0) * bw * bs;
                if (len <= 0 || len > 64L << 20) return;
                if (devA == null || devA.Length < len) devA = new byte[len];
                fixed (byte* t = devA)
                {
                    // C# 은 dst 전체 기준 오프셋에 쓰므로 by0 만큼 앞으로 당긴 주소를 준다
                    DxtEncoder.EncodeRows(src, w, h, layout, dxt5, t - off, by0, by1);
                    Check(dst + off, t, len, "DXT " + w + "x" + h + " 줄 " + by0 + "~" + by1);
                }
            }
        }

        // PngDecoder.UnfilterTo 와 같은 약속: d = 결과 줄, s = 원본 줄, p = 결과의 윗줄
        internal static bool UnfilterTo(byte* d, byte* s, byte* p, int n, int bpp, int filter)
        {
            int r = sf_unfilter_to(d, s, p, n, bpp, filter);
            Interlocked.Increment(ref UnfilterRows);
            if (r != 0 && Edition.Dev && Interlocked.Increment(ref rowCounter) % 256 == 0) DevRow(d, s, p, n, bpp, filter);
            return r != 0;
        }

        // PngDecoder.UnfilterPtr 와 같은 약속: c = 이번 줄(제자리), p = 윗줄
        internal static bool UnfilterInPlace(byte* c, byte* p, int n, int bpp, int filter)
        {
            byte[] keep = null;
            bool dev = Edition.Dev && Interlocked.Increment(ref rowCounter) % 256 == 0;
            if (dev) { keep = new byte[n]; Marshal.Copy((IntPtr)c, keep, 0, n); }
            int r = sf_unfilter_inplace(c, p, n, bpp, filter);
            Interlocked.Increment(ref UnfilterRows);
            if (dev && r != 0) fixed (byte* k = keep) DevRow(c, k, p, n, bpp, filter);
            return r != 0;
        }

        internal static bool Available { get { return Use; } }

        // 큰 이미지 줄이기 (PngDecoder.Downscale 와 같은 상자·반올림). 개발자용은 C# 결과와 비교한다(PngDecoder 쪽).
        internal static bool DownscaleReady;
        internal static bool CanDownscale { get { return Use && DownscaleReady; } }
        internal static bool FuseReady;
        internal static bool CanFuse { get { return Use && FuseReady; } }
        // PNG 압축 데이터(IDAT) -> 압축 풀기(libdeflate 를 고쳐 흘려 쓰는 것) -> 필터 되돌리기 -> 줄이기. 풀린 원본 줄도 메모리에 쓰지 않는다.
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)] private static extern int sf_png_rows(byte* zlib, int zlen, int w, int h, byte* d, IntPtr shape);
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)] private static extern int sf_png_rows_ready();
        private static bool RowsReady;
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)] private static extern ulong sf_xxh64(byte* p, long n);
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)] internal static extern long sf_utf8_units(byte* p, long n);
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)] internal static extern long sf_utf8_decode(byte* p, long n, char* d, long cap);
        private static bool Utf8Ready; internal static bool CanUtf8 { get { return Use && Utf8Ready; } }
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)] internal static extern long sf_cache_read([MarshalAs(UnmanagedType.LPWStr)] string path, byte* key, ref byte* buf, ref long cap, long maximum);
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)] internal static extern void sf_cache_free(byte* buf);
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)] internal static extern int sf_unrle(byte* s, long len, byte* d, long count, int bs);
        private static bool BlobReady; internal static bool CanBlob { get { return Use && BlobReady; } }
        private static bool HashReady; internal static bool CanHash { get { return Use && HashReady; } }
        internal static ulong Hash64(byte* p, long n) { return sf_xxh64(p, n); }
        internal static bool CanRows { get { return Use && RowsReady; } }
        internal static bool PngRows(byte* zlib, int zlen, int w, int h, byte* d, IntPtr shape) { return sf_png_rows(zlib, zlen, w, h, d, shape) != 0; }
        internal static bool StreamReady;
        internal static bool CanStream { get { return Use && StreamReady; } }
        internal static bool PngShrink(byte* zlib, int zlen, int w, int h, int bpp, byte* d, int nw, int nh) { return sf_png_shrink(zlib, zlen, w, h, bpp, d, nw, nh) != 0; }
        internal static bool Downscale(byte* s, int w, int h, int bpp, byte* d, int nw, int nh) { return sf_downscale(s, w, h, bpp, d, nw, nh) != 0; }
        // PNG 원본 줄(필터 바이트 + 줄, 위 줄부터) -> 필터 되돌리기 -> 줄이기를 한 줄씩. 원본 크기 그림을 만들지 않는다.
        internal static bool UnfilterDownscale(byte* raw, int w, int h, int bpp, byte* d, int nw, int nh) { return sf_unfilter_downscale(raw, w, h, bpp, d, nw, nh) != 0; }
        internal static void DevCompare(byte* a, byte* b, long n, string what) { Check(a, b, n, what); }

        // 개발자용: 원본 줄 s 를 C# 규칙으로 되돌려 네이티브 결과 d 와 비교
        private static void DevRow(byte* d, byte* s, byte* p, int n, int bpp, int filter)
        {
            if (devB == null || devB.Length < n) devB = new byte[Math.Max(n, 4096)];
            fixed (byte* t = devB)
            {
                Buffer.MemoryCopy(s, t, n, n);
                PngDecoder.ManagedUnfilter(t, p, n, bpp, filter);
                Check(d, t, n, "필터 " + filter + " bpp " + bpp + " 길이 " + n);
            }
        }

        private static void Check(byte* a, byte* b, long n, string what)
        {
            Interlocked.Increment(ref DevChecks);
            for (long i = 0; i < n; i++)
                if (a[i] != b[i])
                {
                    if (Interlocked.Increment(ref DevMismatch) == 1) FirstMismatch = what + " 위치 " + i;
                    return;
                }
        }

        internal static string Summary()
        {
            if (!Ready) return " | 네이티브(sfnative): " + Status;
            return string.Format(" | 네이티브(sfnative): 필터 되돌린 줄 {0}, DXT 압축 줄 묶음 {1}{2}", UnfilterRows, DxtRows,
                Edition.Dev ? string.Format(", C# 과 대조 {0}번 중 다름 {1}{2}", DevChecks, DevMismatch, DevMismatch > 0 ? " (처음: " + FirstMismatch + ")" : "") : "");
        }
        internal static void ResetStats() { UnfilterRows = DxtRows = DevChecks = DevMismatch = 0; FirstMismatch = ""; }
    }
}
