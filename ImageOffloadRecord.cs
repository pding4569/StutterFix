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
#if AUTOTEST
        internal bool ExternalTexture;
#endif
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
        internal static unsafe ulong Compute(IntPtr data, int length)
        {
            if (length < 0 || (data == IntPtr.Zero && length != 0)) throw new ArgumentException("pixel buffer");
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
