using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    // 외부 텍스처 (2026-12-21): 미리 푼 그림(BC7·BC1·RGBA32)을 D3D11 텍스처로 바로 만들고 Texture2D.CreateExternalTexture 로 쓴다.
    //   예전 길(TexPut): Texture2D.Reinitialize 로 잡은 새 메모리에 복사 -> 게임이 Apply(false, true) 로 올리고 그 메모리를 버림.
    //   새 메모리에 처음 쓰는 페이지 폴트가 비용의 대부분이었다(HELLO 넣기 0.8초, 복사를 빼면 그 폴트가 Apply 로 옮겨 감).
    //   유니티는 이 텍스처를 소유하지 않는다: 게임이 Destroy 한 것을 Tick 이 보고 몇 프레임 뒤에 놓는다(렌더 스레드가 앞선 그리기를 끝낸 뒤).
    //   만드는 텍스처의 형식·묶기는 유니티가 같은 TextureFormat 으로 만든 작은 텍스처에서 그대로 읽어 쓴다.
    internal static unsafe class ExtTex
    {
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)] static extern int sf_ext_probe(IntPtr res, int* outDesc);
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)] static extern IntPtr sf_ext_create(int w, int h, int format, int bind, int misc, byte* data, int pitch);
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)] static extern void sf_ext_release(IntPtr t);
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)] static extern int sf_ext_refs(IntPtr t);
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)] static extern void sf_ext_queue(IntPtr t, int batch);
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)] static extern IntPtr sf_ext_release_func();
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)] static extern int sf_ext_released_count();
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)] static extern int sf_ext_zero_count();
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)] static extern IntPtr sf_ext_tiled_prepare(int w, int h, int format, int bind, int misc, byte* data, int pitch, int blockBytes, int minSave, int* o);
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)] static extern IntPtr sf_ext_tiled_func();
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)] static extern int sf_ext_tiled_pending();
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)] static extern int sf_ext_tiled_count(int failed);
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)] static extern IntPtr sf_ext_tiled_take(IntPtr job, int waitMs, int* state);
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)] static extern int sf_ext_tiled_state(IntPtr job);
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)] static extern int sf_ext_tiled_probe();   // 이 그래픽 카드에서 자체 시험: 0 아직, 1 맞음, -1 다름(보통 텍스처로)
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)] static extern void sf_ext_tiled_drop(IntPtr job);
        // 똑같은 64KB 칸 함께 쓰기 (2026-12-22): 압축 그림에서 내용이 같은 칸(대부분 완전히 투명한 곳)을 메모리 한 곳에 잇는다.
        // 읽히는 값은 비트까지 같고 VRAM 과 GPU 가 읽는 메모리만 준다. 줄어드는 칸이 MergeMin 보다 적으면 보통 텍스처로 만든다.
        // 작업 스레드는 같은 칸을 찾아 내용만 모으고(PrepareMerged), D3D 텍스처는 렌더 스레드 이벤트가 만든다(드라이버 교착 때문, sfextex.cpp).
        internal static bool Merge = true; internal static int MergeMin = 16;   // 16칸 = 1MB
        internal static long MergedMade, MergedTiles, MergedUnique, MergedLate; internal static double MergeMs, MergeWaitMs; static IntPtr tiledFunc;
        internal static bool MergeRgba = true; internal static long MergedRgba;   // 압축하지 않은 그림도(픽셀당 4바이트라 줄어드는 양이 더 크다)
        // blockBytes: BC7 16, BC1 8, RGBA32 4
        internal static IntPtr PrepareMerged(int w, int h, int bb, IntPtr src, long size)
        {
            bool raw = bb == 4; var d = raw ? rgbaDesc : bb == 8 ? bc1Desc : bc7Desc; int pitch = raw ? w * 4 : w / 4 * bb;
            if (!Merge || raw && !MergeRgba || d == null || src == IntPtr.Zero || !raw && ((w & 3) != 0 || (h & 3) != 0) || (long)pitch * (raw ? h : h / 4) != size) return IntPtr.Zero;
            // 내려놓기(ImageOffload)가 켜져 있으면, 절반 넘게 줄 때만 합친다(합친 그림은 내려놓지 못한다)
            int min = raw && ImageOffload.RecordingEnabled ? Math.Max(MergeMin, ((w + 127) / 128) * ((h + 127) / 128) / 2) : MergeMin;
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp(); int* o = stackalloc int[2]; o[0] = o[1] = 0;
            IntPtr job = sf_ext_tiled_prepare(w, h, d.Format, d.Bind, d.Misc, (byte*)src, pitch, bb, min, o);
            lock (descs)
            {
                MergeMs += (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                if (job != IntPtr.Zero) { MergedMade++; if (raw) MergedRgba++; MergedTiles += o[0]; MergedUnique += o[1]; }
            }
            return job;
        }
        // 메인 스레드: 기다리는 일이 있으면 렌더 스레드에 맡긴다(그림을 하나 받을 때마다 불러 미리 만들게 한다)
        internal static void PumpMerged()
        {
            if (MergedMade == 0 || sf_ext_tiled_pending() == 0) return;
            if (tiledFunc == IntPtr.Zero) tiledFunc = sf_ext_tiled_func();
            GL.IssuePluginEvent(tiledFunc, 0);
        }
        // 메인 스레드: 만들어진 텍스처. 아직이면 렌더 스레드를 잠깐 기다린다. 실패하면 0(호출한 쪽이 원래 길로)
        internal static bool WorkInWait = true; internal static int WaitSteps; internal static double WaitWorkMs;
        internal static IntPtr TakeMerged(IntPtr job)
        {
            int st = sf_ext_tiled_state(job);
            if (st == 0) { PumpMerged(); GL.Flush(); }
            // 렌더 스레드가 만드는 동안 자지 않고 뒤에 할 효과 붙이기를 당겨 한다(게임 화면으로 들어갈 때만, DD 0.23초를 기다렸다)
            if (st == 0 && WorkInWait)
            {
                long w0 = System.Diagnostics.Stopwatch.GetTimestamp(), end = w0 + System.Diagnostics.Stopwatch.Frequency * 4;
                while (System.Diagnostics.Stopwatch.GetTimestamp() < end && FfxReuse.GameWaitStep(0.3)) { WaitSteps++; if (sf_ext_tiled_state(job) != 0) break; }
                WaitWorkMs += (System.Diagnostics.Stopwatch.GetTimestamp() - w0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            }
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
#if AUTOTEST
            LoadTrace.At("칸 합친 것 받기", st);
#endif
            IntPtr n = sf_ext_tiled_take(job, 5000, &st);
            MergeWaitMs += (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            if (st == 0) { MergedLate++; Merge = false; Lg.E("[이미지] 같은 칸 합치기: 렌더 스레드가 5초 안에 만들지 못해 이번 실행에서는 끔"); }
#if AUTOTEST
            if (Verify && n != IntPtr.Zero) merged.Add(n);
#endif
            return n;
        }
        internal static void DropMerged(IntPtr job) { if (job != IntPtr.Zero) sf_ext_tiled_drop(job); }
        internal static string MergeState() => MergedMade == 0 ? "" : ", 같은 칸 합침 " + MergedMade + "장(원본 " + MergedRgba + ") " + (MergedTiles / 16) + "->" + (MergedUnique / 16) + "MB(찾기 " + MergeMs.ToString("F0") + "ms, 기다림 " + MergeWaitMs.ToString("F0") + "ms, 기다리며 효과 붙이기 " + WaitSteps + "번 " + WaitWorkMs.ToString("F0") + "ms, 만듦 " + sf_ext_tiled_count(0) + ", 실패 " + sf_ext_tiled_count(1) + ", 자체 시험 " + (sf_ext_tiled_probe() > 0 ? "맞음" : sf_ext_tiled_probe() < 0 ? "다름(안 씀)" : "아직") + ")";
        // 유니티에 넘기기: 감싼 직후 렌더 스레드 이벤트로 우리 참조를 놓는다. 유니티가 렌더 스레드에서 그 텍스처의 뷰(SRV)를 만들며 참조를 잡으므로
        // (참조 수 1 -> 2 확인) 그 뒤로는 유니티가 지울 때 원래 텍스처처럼 바로 풀린다. 맵을 바꿀 때 앞 맵 텍스처가 열기 프레임 동안 남는 일이 없다.
        // 놓을 때 참조가 0 이 되면(유니티가 잡지 않음) 그 텍스처는 이미 풀린 것이라 위험하다: 개수를 세어 로그에 남긴다(0 이어야 함)
        internal static bool HandOff = true; static long handed;
        static void HandToUnity(IntPtr n)
        {
            if (releaseFunc == IntPtr.Zero) releaseFunc = sf_ext_release_func();
            sf_ext_queue(n, batch); GL.IssuePluginEvent(releaseFunc, batch); batch++; handed++;
        }
        static void Track(Texture2D tex, IntPtr n)
        {
            if (ids.Count > 200000) ids.Clear();
            ids.Add(tex.GetInstanceID());
            if (HandOff) { HandToUnity(n); return; }
            var l = new Live { Tex = tex, Native = n, Id = tex.GetInstanceID() }; live.Add(l); byId[l.Id] = l;
        }
        internal static int RefLog, RefSweeps; static IntPtr refSample; static Texture2D refTex;

        internal static bool Enabled = true;
        internal static long Made, Failed, Released; internal static double MakeMs;
        static int state;   // 0 아직, 1 씀, -1 못 씀
        sealed class Desc { internal int Format, Bind, Misc; }
        static readonly Dictionary<TextureFormat, Desc> descs = new Dictionary<TextureFormat, Desc>();
        static readonly HashSet<int> ids = new HashSet<int>();   // 이 실행에서 외부 텍스처로 만든 것(인스턴스 번호는 다시 쓰이지 않음)
        internal static bool Owns(Texture2D t) => (object)t != null && ids.Contains(t.GetInstanceID());
        sealed class Live { internal Texture2D Tex; internal IntPtr Native; internal int DeadAt, Id; }
        static readonly List<Live> live = new List<Live>();
        static int nextSweep;

        static Desc DescFor(TextureFormat f)
        {
            if (descs.TryGetValue(f, out var d)) return d;
            d = null;
            try
            {
                var t = new Texture2D(4, 4, f, false);
                t.Apply(false, true);
                IntPtr p = t.GetNativeTexturePtr(); int* o = stackalloc int[6];
                int flags = p != IntPtr.Zero ? sf_ext_probe(p, o) : -1;
                UnityEngine.Object.DestroyImmediate(t);
                // 장치가 한 스레드 전용(D3D11_CREATE_DEVICE_SINGLETHREADED = 1)이면 쓰지 않는다. 밉 1개·기본 쓰임새만
                if (flags >= 0 && (flags & 1) == 0 && o[1] == 0 && o[3] == 0 && o[5] == 1) d = new Desc { Format = o[0], Bind = o[2], Misc = o[4] };
                Lg.I("[이미지] 외부 텍스처 " + f + ": " + (d != null ? "형식 " + o[0] + " 묶기 " + o[2] + " 기타 " + o[4] : "안 씀(장치 " + flags + ", 쓰임새 " + o[1] + ", 밉 " + o[5] + ")"));
            }
            catch (Exception e) { Lg.I("[이미지] 외부 텍스처 확인 실패: " + e.Message); d = null; }
            descs[f] = d; return d;
        }

        // 작업 스레드용: 메인 스레드에서 Prepare 로 형식을 읽어 둔 BC7/BC1 만
        static Desc bc7Desc, bc1Desc, rgbaDesc; internal static long WorkerMade, WorkerFailed, Wrapped; internal static double WorkerMs, WrapMs;
        internal static bool Prepare()
        {
            if (!Ready()) return false;
            bc7Desc = DescFor(TextureFormat.BC7); bc1Desc = DescFor(TextureFormat.DXT1); rgbaDesc = Rgba ? DescFor(TextureFormat.RGBA32) : null;
            return bc7Desc != null && bc1Desc != null;
        }
        internal static bool Rgba = true;   // 화질 미달로 원본(RGBA32)을 넣는 그림도
        internal static bool RgbaReady => rgbaDesc != null;
        internal static IntPtr CreateNativeRgba(int w, int h, IntPtr src, long size)
        {
            var d = rgbaDesc;
            if (d == null || src == IntPtr.Zero || w <= 0 || h <= 0 || (long)w * 4 * h != size) return IntPtr.Zero;
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            IntPtr n = sf_ext_create(w, h, d.Format, d.Bind, d.Misc, (byte*)src, w * 4);
            System.Threading.Interlocked.Increment(ref n != IntPtr.Zero ? ref WorkerMade : ref WorkerFailed);
            if (n != IntPtr.Zero) System.Threading.Interlocked.Increment(ref WorkerRgba);
            lock (descs) WorkerMs += (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            return n;
        }
        internal static long WorkerRgba;
        internal static IntPtr CreateNative(int w, int h, bool bc1, IntPtr src, long size)
        {
            var d = bc1 ? bc1Desc : bc7Desc;
            if (d == null || src == IntPtr.Zero || (w & 3) != 0 || (h & 3) != 0) return IntPtr.Zero;
            int pitch = w / 4 * (bc1 ? 8 : 16);
            if ((long)pitch * (h / 4) != size) return IntPtr.Zero;
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            IntPtr n = sf_ext_create(w, h, d.Format, d.Bind, d.Misc, (byte*)src, pitch);
            System.Threading.Interlocked.Increment(ref n != IntPtr.Zero ? ref WorkerMade : ref WorkerFailed);
            lock (descs) WorkerMs += (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            return n;
        }
        static void ReleaseOnRender(IntPtr n) { if (releaseFunc == IntPtr.Zero) releaseFunc = sf_ext_release_func(); sf_ext_queue(n, batch); GL.IssuePluginEvent(releaseFunc, batch); batch++; }
        internal static void ReleaseNative(IntPtr n) { if (n != IntPtr.Zero) sf_ext_release(n); }
        // 메인 스레드: 작업 스레드가 만든 것을 유니티 텍스처로 감싼다. 실패하면 null(만든 것은 놓음)
        internal static IntPtr wrapSrc; internal static long wrapSize;   // 자동 시험 대조용 원본 바이트
        internal static Texture2D Wrap(int w, int h, TextureFormat f, IntPtr n)
        {
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            Texture2D tex = null;
            int r0 = RefLog > 0 ? sf_ext_refs(n) : 0;
#if AUTOTEST
            LoadTrace.At("감싸기", w);
#endif
            try { tex = Texture2D.CreateExternalTexture(w, h, f, false, false, n); } catch { tex = null; }
#if AUTOTEST
            LoadTrace.At("감쌈", w);
#endif
            if (RefLog > 0 && tex != null) { RefLog--;  if (refSample == IntPtr.Zero) { refSample = n; refTex = tex; } Lg.I("[이미지] 외부 텍스처 참조 수: 만들기 전 " + r0 + ", 감싼 뒤 " + sf_ext_refs(n) + ", 유니티 포인터 같음 " + (tex.GetNativeTexturePtr() == n)); }
            if (tex == null) { ReleaseOnRender(n); Failed++; return null; }
#if AUTOTEST
            if (Verify && Checked < VerifyMax && wrapSrc != IntPtr.Zero) Check(tex, w, h, f, wrapSrc, wrapSize);
#endif
            Track(tex, n);
            Wrapped++; WrapMs += (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            return tex;
        }

        internal static bool Ready()
        {
            if (state == 0) state = Enabled && SfNative.Available && SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Direct3D11 ? 1 : -1;
            return state > 0 && Enabled;
        }

        // 바이트는 유니티 LoadRawTextureData 에 넘길 것과 같다. 만들지 못하면 null(원래 길로)
        internal static Texture2D Make(int w, int h, TextureFormat f, IntPtr src, long size)
        {
            if (!Ready() || src == IntPtr.Zero) return null;
            int pitch; long need;
            if (f == TextureFormat.BC7 || f == TextureFormat.DXT5) { if ((w & 3) != 0 || (h & 3) != 0) return null; pitch = w / 4 * 16; need = (long)pitch * (h / 4); }
            else if (f == TextureFormat.DXT1) { if ((w & 3) != 0 || (h & 3) != 0) return null; pitch = w / 4 * 8; need = (long)pitch * (h / 4); }
            else if (f == TextureFormat.RGBA32) { pitch = w * 4; need = (long)pitch * h; }
            else return null;
            if (need != size) return null;
            var d = DescFor(f); if (d == null) return null;
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            IntPtr n = sf_ext_create(w, h, d.Format, d.Bind, d.Misc, (byte*)src, pitch);
            if (n == IntPtr.Zero) { Failed++; return null; }
            Texture2D tex;
            try { tex = Texture2D.CreateExternalTexture(w, h, f, false, false, n); }
            catch { sf_ext_release(n); Failed++; return null; }
            if (tex == null) { sf_ext_release(n); Failed++; return null; }
#if AUTOTEST
            if (Verify && Checked < VerifyMax) Check(tex, w, h, f, src, size);
#endif
            Track(tex, n);
            Made++; MakeMs += (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            return tex;
        }

        // (HandOff 를 끈 시험용) 우리가 들고 있다가 유니티 텍스처가 지워지면(== null) 렌더 스레드 이벤트로 놓는다.
        // 이 방식은 장면 전환 정리로 지워진 앞 맵 텍스처를 다음 맵 열기 프레임까지 들고 있어 VRAM 이 2GB 남았다(편집기 열기 전 2.08GB, 넘기기 0.45GB).
        static readonly Dictionary<int, Live> byId = new Dictionary<int, Live>();
        static int pendingDead, batch = 1; static IntPtr releaseFunc;
        internal static void Tick()
        {
            if (live.Count == 0) return;
            int f = Time.frameCount;
            // 곡 중이 아니면 매 프레임(장면 전환 정리로 지워진 것을 원래처럼 바로 놓는다), 곡 중에는 30프레임마다
            if (f >= nextSweep || !Hitch.Playing)
            {
                nextSweep = f + 30;
                if (refSample != IntPtr.Zero && RefSweeps < 40 && (RefSweeps++ % 4) == 0) Lg.I("[이미지] 외부 텍스처 참조 수(표본): " + sf_ext_refs(refSample) + ", 유니티 텍스처 살아 있음 " + (refTex != null));
                MarkDestroyed(f);
            }
            if (pendingDead > 0) Flush(f);
        }
        // 이미 지워진 것(== null): 유니티가 지우면서 렌더 스레드 삭제 명령을 이미 넣었으므로 이번 프레임에 넣어도 그 뒤에 실행된다.
        // 장면 전환 정리(UnloadUnusedAssets)로 지워진 텍스처는 Dispose 를 거치지 않는다(Windflower -> 편집기 Arche 열기 때 2GB 남음)
        static void MarkDestroyed(int f)
        {
            for (int i = 0; i < live.Count; i++) { var l = live[i]; if (l.DeadAt == 0 && l.Tex == null) { l.DeadAt = f - 1; pendingDead++; } }
        }
        // Dispose 로 안 것은 지운 프레임보다 뒤의 프레임에서만 넣는다(Destroy 는 그 프레임 끝에 실제로 지운다)
        internal static void Flush()
        {
            int f = Time.frameCount; if (live.Count == 0) return;
            int before = live.Count, viaDispose = pendingDead; MarkDestroyed(f); int viaNull = pendingDead - viaDispose;
            int wait = 0; for (int i = 0; i < live.Count; i++) if (live[i].DeadAt >= f) wait++;
            if (pendingDead > 0) Flush(f);
            Lg.I("[이미지] 외부 텍스처 맵 열기 전: " + before + "장 중 지운 것 " + (viaDispose + viaNull) + "장(앞서 표시 " + viaDispose + ", 이미 지워짐 " + viaNull + "), 이번 프레임에 지워 다음에 놓을 것 " + wait + "장, 남음 " + live.Count + "장");
        }
        static void Flush(int f)
        {
            if (releaseFunc == IntPtr.Zero) releaseFunc = sf_ext_release_func();
            int queued = 0;
            for (int i = live.Count - 1; i >= 0; i--)
            {
                var l = live[i];
                if (l.DeadAt == 0 || l.DeadAt >= f) continue;
                sf_ext_queue(l.Native, batch); queued++; pendingDead--; Released++;
                byId.Remove(l.Id);
                live[i] = live[live.Count - 1]; live.RemoveAt(live.Count - 1);
            }
            if (queued > 0) { GL.IssuePluginEvent(releaseFunc, batch); batch++; }
        }

        // 모드를 내릴 때: 아직 유니티가 쓰는 텍스처는 놓지 않는다(놓으면 그 장식이 깨진다). 지워진 것만 놓는다
        internal static void Unload()
        {
            MarkDestroyed(Time.frameCount);
            if (pendingDead > 0) Flush(Time.frameCount);
        }
#if AUTOTEST
        // 자동 시험: 같은 바이트를 유니티 원래 길(LoadRawTextureData + Apply)로 만든 텍스처와 RT 에 그려 픽셀 비교 (sfield ExtTex.Verify true)
        internal static bool Verify; internal static int VerifyMax = 400; internal static long Checked, Different, DiffPixels, NonBlank, MergedChecked; static readonly HashSet<IntPtr> merged = new HashSet<IntPtr>();
        static void Check(Texture2D ext, int w, int h, TextureFormat f, IntPtr src, long size)
        {
            Texture2D r = null; RenderTexture a = null, b = null; Texture2D ra = null, rb = null;
            try
            {
                r = new Texture2D(w, h, f, false); r.LoadRawTextureData(src, (int)size); r.Apply(false, true);
                a = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32); b = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32);
                ext.filterMode = FilterMode.Point; r.filterMode = FilterMode.Point;
                Graphics.Blit(ext, a); Graphics.Blit(r, b);
                ext.filterMode = FilterMode.Bilinear;
                var prev = RenderTexture.active;
                ra = new Texture2D(w, h, TextureFormat.RGBA32, false); rb = new Texture2D(w, h, TextureFormat.RGBA32, false);
                RenderTexture.active = a; ra.ReadPixels(new Rect(0, 0, w, h), 0, 0, false);
                RenderTexture.active = b; rb.ReadPixels(new Rect(0, 0, w, h), 0, 0, false);
                RenderTexture.active = prev;
                var pa = ra.GetRawTextureData<byte>(); var pb = rb.GetRawTextureData<byte>(); long diff = 0; uint seen = 0;
                // 통째로 비교하고, 다를 때만 몇 픽셀인지 센다(하나씩 비교하면 4,600만 픽셀 그림 한 장에 몇 초가 걸려 맵 열기가 끝나지 않았다)
                uint* qa = (uint*)Unity.Collections.LowLevel.Unsafe.NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(pa), qb = (uint*)Unity.Collections.LowLevel.Unsafe.NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(pb);
                if (pa.Length != pb.Length) diff = -1;
                else if (Unity.Collections.LowLevel.Unsafe.UnsafeUtility.MemCmp(qa, qb, pa.Length) != 0) for (int i = 0, m = pa.Length / 4; i < m; i++) if (qa[i] != qb[i]) diff++;
                for (int i = 0, m = pa.Length / 4; i < m && seen == 0; i += 97) seen = qa[i];
                if (seen != 0) NonBlank++;
                Checked++; if (merged.Contains(ext.GetNativeTexturePtr())) MergedChecked++; if (diff > 0) { Different++; DiffPixels += diff; if (Different <= 5) Lg.I("[이미지] 외부 텍스처 대조 다름 " + w + "x" + h + " " + f + " 픽셀 " + diff); }
            }
            catch (Exception e) { Lg.I("[이미지] 외부 텍스처 대조 실패: " + e.Message); }
            finally
            {
                if (r != null) UnityEngine.Object.DestroyImmediate(r); if (ra != null) UnityEngine.Object.DestroyImmediate(ra); if (rb != null) UnityEngine.Object.DestroyImmediate(rb);
                if (a != null) RenderTexture.ReleaseTemporary(a); if (b != null) RenderTexture.ReleaseTemporary(b);
            }
        }
#endif
        internal static string State() { return "외부 텍스처" +
#if AUTOTEST
            (Checked > 0 ? "(대조 " + Checked + "장 다름 " + Different + ", 픽셀 " + DiffPixels + ", 칸 합친 것 " + MergedChecked + "장, 빈 그림 아님 " + NonBlank + ")" : "") +
#endif
            (Wrapped > 0 ? " 작업 스레드 " + WorkerMade + "장(원본 " + WorkerRgba + "장, " + WorkerMs.ToString("F0") + "ms, 실패 " + WorkerFailed + ") 감싸기 " + Wrapped + "장(" + WrapMs.ToString("F0") + "ms)" : "") +
            (Made > 0 ? " 메인 " + Made + "장(" + MakeMs.ToString("F0") + "ms)" : "") + MergeState() + ", 실패 " + Failed + ", 놓음 " + Released + "(렌더 스레드에서 " + sf_ext_released_count() + ", 유니티에 넘김 " + handed + ", 놓을 때 0 " + sf_ext_zero_count() + ")" + ", 살아 있음 " + live.Count; }
    }
}
