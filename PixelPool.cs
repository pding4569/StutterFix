using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace StutterFix
{
    // 이미지 픽셀·압축 블록용 큰 메모리 돌려쓰기 (2026-12-23).
    // 1MB 넘는 메모리는 잡을 때마다 윈도우가 새 페이지를 0 으로 채워 하나씩 붙이고(페이지 폴트), 놓으면 다시 떼어 낸다.
    // 맵 하나를 처음 열 때 풀린 픽셀이 14~28GB 라 이 비용이 푸는 계산만큼 컸다(DD 묶음 0.53초 중 0.22초). 여는 동안만 놓은 것을 모아 두었다 다시 쓴다.
    // 크기는 놓을 때 윈도우에 물어(GlobalSize) 실제 잡힌 크기로 센다. 그래서 다른 곳에서 그냥 놓거나 잡은 메모리가 섞여도 안전하다.
    internal static class PixelPool
    {
        [DllImport("kernel32.dll")] private static extern UIntPtr GlobalSize(IntPtr p);
        internal static bool On = true;
        private const long Min = 1L << 20, MaxBytes = 384L << 20; private const int MaxCount = 64;
        private struct Block { internal IntPtr P; internal long Cap; }
        private static readonly List<Block> free = new List<Block>();
        private static readonly object gate = new object();
        private static long held; private static bool active; private static int usable = -1;
        internal static long Reused, ReusedBytes, Fresh;

        internal static void Begin()
        {
            if (usable < 0)
            {
                usable = 0;
                try { IntPtr p = Marshal.AllocHGlobal((IntPtr)(2L << 20)); long n = (long)GlobalSize(p); Marshal.FreeHGlobal(p); if (n >= 2L << 20 && n < (2L << 20) + 65536) usable = 1; } catch { }
            }
            lock (gate) { active = On && usable == 1; Reused = ReusedBytes = Fresh = 0; }
        }
        // 다 열었으면 모두 돌려준다
        internal static void End()
        {
            Block[] all; lock (gate) { active = false; all = free.ToArray(); free.Clear(); held = 0; }
            foreach (var b in all) Marshal.FreeHGlobal(b.P);
        }
        internal static IntPtr Alloc(long size)
        {
            if (active && size >= Min)
                lock (gate)
                {
                    int best = -1; long cap = Math.Max(size * 2, 8L << 20);   // 너무 큰 것을 작은 그림에 쓰지 않는다
                    for (int i = 0; i < free.Count; i++) { long c = free[i].Cap; if (c >= size && c <= cap && (best < 0 || c < free[best].Cap)) best = i; }
                    if (best >= 0) { var b = free[best]; free[best] = free[free.Count - 1]; free.RemoveAt(free.Count - 1); held -= b.Cap; Reused++; ReusedBytes += size; return b.P; }
                    Fresh++;
                }
            return Marshal.AllocHGlobal((IntPtr)size);
        }
        internal static IntPtr Alloc(IntPtr size) { return Alloc((long)size); }
        internal static void Free(IntPtr p)
        {
            if (p == IntPtr.Zero) return;
            if (active)
            {
                long n = (long)GlobalSize(p); IntPtr drop = p;
                if (n >= Min && n <= MaxBytes / 2)
                    lock (gate)
                        if (active)
                        {
                            free.Add(new Block { P = p, Cap = n }); held += n; drop = IntPtr.Zero;
                            // 가득 차면 가장 오래 안 쓴 것부터 놓는다(잠금 안에서 하나만)
                            if (held > MaxBytes || free.Count > MaxCount) { drop = free[0].P; held -= free[0].Cap; free.RemoveAt(0); }
                        }
                if (drop == IntPtr.Zero) return; p = drop;
            }
            Marshal.FreeHGlobal(p);
        }
        internal static string State() { return string.Format("픽셀 메모리 돌려쓰기 {0}번 {1:F1}GB(새로 {2}번)", Reused, ReusedBytes / 1e9, Fresh); }
    }
}
