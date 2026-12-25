using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;

namespace StutterFix
{
    // 미리 푼 그림을 텍스처에 넣기 (2026-12-21, UnityPlayer 6000.3.25f1 기계어 확인)
    //   Texture2D.Reinitialize 시간의 98% 는 새 메모리를 0xCD 로 채우는 memset 하나다(HELLO 1.1초, Arche 0.9초). 바로 뒤에 그 자리를 모두 덮어쓰므로 헛일이다.
    //     Texture2D::InitTexture 가 SharedTextureData 생성자에 넘기는 '채우기' 인자를 만드는 0x48A6F6 and dil,1 의 1 을, 우리가 곧 전부 쓰는 호출 동안만 0 으로 바꾼다.
    //     (바로 옆 [rsp+50h] 인자는 '메모리 잡기'다. 그것을 0 으로 하면 텍스처 데이터가 0바이트가 된다.)
    //   Texture2D.LoadRawTextureData 는 크기 확인 뒤 memmove 하나다. 크기가 정확히 같을 때 같은 자리에 여러 스레드가 나눠 복사한다.
    //   다 넣은 원본 메모리 풀기(큰 덩어리는 운영체제에 돌려주느라 느리다)는 다른 스레드에서 한다.
    internal static unsafe class TexPut
    {
        internal static bool Enabled = true, Verify;
        internal static long Fast, Slow, Checked, Wrong, Bytes; internal static double InitMs, CopyMs;
        private const int Rva = 0x48A6F9, Piece = 1 << 20, Small = 64 * 1024;
        private static readonly byte[] fill = { 0x01 }, noFill = { 0x00 };
        private static readonly byte[] guard = { 0xC1, 0xEF, 0x02 }, guard2 = { 0x40, 0xF6, 0xD7, 0x41, 0xC1, 0xED, 0x07, 0x40, 0x80, 0xE7, 0x01, 0x66 }, guard3 = { 0xC6, 0x44, 0x24, 0x50, 0x01, 0x40, 0x88, 0x7C, 0x24, 0x48 };   // shr edi,2 / not dil; shr r13d,7; and dil,1 / 넘기는 자리
        private static int state;   // 0 아직, 1 쓸 수 있음, -1 엔진이 달라 안 씀

        [DllImport("msvcrt.dll", CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr memcpy(byte* d, byte* s, UIntPtr n);
        [DllImport("msvcrt.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int memcmp(byte* a, byte* b, UIntPtr n);

        private static bool Ready()
        {
            if (state == 0)
            {
                state = EnginePatch.Same(0x48A6E7, guard) && EnginePatch.Same(0x48A6EF, guard2) && EnginePatch.Same(0x48A762, guard3) ? 1 : -1;
                Lg.I("[이미지] 텍스처에 넣기: " + (state > 0 ? "헛 채우기 빼고 여러 코어로 복사" : "엔진이 달라 원래대로"));
            }
            return state > 0;
        }

        // tex.Reinitialize(w, h, f, false); tex.LoadRawTextureData(src, size); 와 같은 결과
        internal static void Put(Texture2D tex, int w, int h, TextureFormat f, IntPtr src, long size)
        {
            if (!Enabled || size < Small || !Ready()) { Slow++; tex.Reinitialize(w, h, f, false); tex.LoadRawTextureData(src, (int)size); return; }
#if AUTOTEST
            LoadTrace.At("빠른 넣기: 잡기", w);
#endif
            long t0 = Stopwatch.GetTimestamp(); bool ok, off = EnginePatch.Swap(Rva, fill, noFill);
            try { ok = tex.Reinitialize(w, h, f, false); } finally { if (off && !EnginePatch.Swap(Rva, noFill, fill)) { state = -1; Lg.E("[이미지] 채우기 되돌리기 실패"); } }
            long t1 = Stopwatch.GetTimestamp(); InitMs += (t1 - t0) * 1000.0 / Stopwatch.Frequency;
            var raw = tex.GetRawTextureData<byte>();
            if (!ok || raw.Length != size) { if (Slow++ < 3) Lg.I("[이미지] 빠른 길을 못 씀: 다시 잡기 " + ok + " " + w + "x" + h + " " + f + " 텍스처 " + raw.Length + " 데이터 " + size + " 형식 " + tex.format + " " + tex.width + "x" + tex.height); if (off && raw.Length > 0) UnsafeUtility.MemSet(raw.GetUnsafePtr(), 0xCD, raw.Length); tex.LoadRawTextureData(src, (int)size); return; }
#if AUTOTEST
            LoadTrace.At("빠른 넣기: 복사", w);
#endif
            byte* d = (byte*)raw.GetUnsafePtr(); Copy(d, (byte*)src, size);
#if AUTOTEST
            LoadTrace.At("빠른 넣기: 끝", w);
#endif
            Fast++; Bytes += size; CopyMs += (Stopwatch.GetTimestamp() - t1) * 1000.0 / Stopwatch.Frequency;
            if (Verify || Edition.Dev && Fast % 64 == 1) { Checked++; if (memcmp(d, (byte*)src, (UIntPtr)(ulong)size) != 0 || tex.width != w || tex.height != h || tex.format != f) { Wrong++; Lg.I("[이미지] 넣은 값이 다름 " + tex.name + " " + w + "x" + h + " " + f); } }
        }

        private sealed class Job
        {
            internal byte* Dst, Src; internal long Size; internal int Count, Next, Done;
            internal void Run()
            {
                int i;
                while ((i = Interlocked.Increment(ref Next) - 1) < Count)
                {
                    long at = (long)i * Piece; memcpy(Dst + at, Src + at, (UIntPtr)(ulong)Math.Min(Piece, Size - at)); Interlocked.Increment(ref Done);
                }
            }
        }
        private static readonly WaitCallback run = o => ((Job)o).Run(), free = o => Marshal.FreeHGlobal((IntPtr)o);
        private static readonly int helpers = Math.Max(0, Math.Min(3, Environment.ProcessorCount - 2));
        private static void Copy(byte* d, byte* s, long size)
        {
            int n = (int)((size + Piece - 1) / Piece); if (n < 2 || helpers == 0) { memcpy(d, s, (UIntPtr)(ulong)size); return; }
            var j = new Job { Dst = d, Src = s, Size = size, Count = n };
            for (int i = Math.Min(helpers, n - 1); i > 0; i--) ThreadPool.UnsafeQueueUserWorkItem(run, j);
            j.Run(); var w = new SpinWait(); while (Volatile.Read(ref j.Done) < n) w.SpinOnce();   // 남이 집어 간 조각만 기다린다. 늦게 온 도우미는 할 일이 없어 바로 끝난다
        }

        internal static void Free(IntPtr p, long size)
        {
            if (p == IntPtr.Zero) return;
            if (Enabled && size >= 256 * 1024) ThreadPool.UnsafeQueueUserWorkItem(free, p); else Marshal.FreeHGlobal(p);
        }
        internal static string State() { return "켬 " + Enabled + " 빠른 길 " + Fast + "장 " + (Bytes >> 20) + "MB 원래 길 " + Slow + " | 잡기 " + InitMs.ToString("F0") + "ms 복사 " + CopyMs.ToString("F0") + "ms | 대조 " + Checked + " 다름 " + Wrong; }
    }
}
