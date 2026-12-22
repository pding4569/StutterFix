using System;
using System.IO;

namespace StutterFix
{
    // Immutable provenance of the final worker pixels, never encoded PNG storage.
    internal sealed class ImageOffloadRecord
    {
        internal string Path;
        internal long FileLength, WriteTicks;
        internal ulong Hash;
        internal int Width, Height, Side;
        internal bool ExtraFormats;
        internal bool MatchesFile()
        {
            var f = new FileInfo(Path);
            return f.Exists && f.Length == FileLength && f.LastWriteTimeUtc.Ticks == WriteTicks;
        }
        internal static ImageOffloadRecord Capture(string path, long length, long ticks, IntPtr pixels,
            int bytes, int width, int height, int side, bool extraFormats)
        {
            var record = new ImageOffloadRecord { Path = path, FileLength = length, WriteTicks = ticks,
                Width = width, Height = height, Side = side, ExtraFormats = extraFormats };
            if (!record.MatchesFile()) return null;
            record.Hash = ImageOffloadHash.Compute(pixels, bytes);
            return record;
        }
    }

    // xxHash64, seed 0. No managed pixel copy, allocation, or cryptographic hash.
    internal static class ImageOffloadHash
    {
        const ulong P1 = 11400714785074694791UL, P2 = 14029467366897019727UL,
            P3 = 1609587929392839161UL, P4 = 9650029242287828579UL, P5 = 2870177450012600261UL;
        static ulong Rol(ulong x, int n) => (x << n) | (x >> (64 - n));
        static ulong Round(ulong v, ulong x) => unchecked(Rol(v + x * P2, 31) * P1);
        static ulong Merge(ulong h, ulong v) => unchecked((h ^ Round(0, v)) * P1 + P4);
        // 그림 전체를 읽는 해시라 C# 으로는 첫 열기 작업 스레드 시간의 8% 였다. 같은 값을 내는 네이티브 판을 쓴다.
        internal static unsafe ulong Compute(IntPtr data, int length)
        {
            if (length < 0 || (data == IntPtr.Zero && length != 0)) throw new ArgumentException("pixel buffer");
            return SfNative.CanHash ? SfNative.Hash64((byte*)data, length) : Managed(data, length);
        }
#if AUTOTEST
        // 네이티브와 C# 판 대조: 길이 0~300 과 큰 것 몇 개, 어긋난 시작 자리 포함
        internal static unsafe string Check()
        {
            var a = new byte[70000]; uint s = 1; for (int i = 0; i < a.Length; i++) { s ^= s << 13; s ^= s >> 17; s ^= s << 5; a[i] = (byte)(s >> 9); }
            int n = 0, bad = 0; fixed (byte* p = a) for (int off = 0; off < 9; off += 4) for (int len = 0; len < 69000; len += len < 300 ? 1 : 6871) { n++; if (SfNative.Hash64(p + off, len) != Managed((IntPtr)(p + off), len)) bad++; }
            return "해시 대조 " + n + "개 다름 " + bad + " (네이티브 " + SfNative.CanHash + ")";
        }
#endif
        private static unsafe ulong Managed(IntPtr data, int length)
        {
            unchecked
            {
                byte* p = (byte*)data, end = p + length;
                ulong h;
                if (length >= 32)
                {
                    ulong a = P1 + P2, b = P2, c = 0, d = 0 - P1;
                    byte* limit = end - 32;
                    do { a = Round(a, *(ulong*)p); b = Round(b, *(ulong*)(p + 8));
                        c = Round(c, *(ulong*)(p + 16)); d = Round(d, *(ulong*)(p + 24)); p += 32; } while (p <= limit);
                    h = Rol(a, 1) + Rol(b, 7) + Rol(c, 12) + Rol(d, 18);
                    h = Merge(Merge(Merge(Merge(h, a), b), c), d);
                }
                else h = P5;
                h += (ulong)length;
                while (end - p >= 8) { h ^= Round(0, *(ulong*)p); h = Rol(h, 27) * P1 + P4; p += 8; }
                if (end - p >= 4) { h ^= *(uint*)p * P1; h = Rol(h, 23) * P2 + P3; p += 4; }
                while (p < end) { h ^= *p++ * P5; h = Rol(h, 11) * P1; }
                h ^= h >> 33; h *= P2; h ^= h >> 29; h *= P3; return h ^ (h >> 32);
            }
        }
    }
}
