using System;
using System.IO;
using System.Runtime.InteropServices;

namespace StutterFix
{
    internal static class ImageOffloadPngReplay
    {
        internal sealed class Payload : IDisposable
        {
            internal IntPtr Pixels;
            internal readonly int Length;
            internal Payload(IntPtr pixels, int length) { Pixels = pixels; Length = length; }
            internal static unsafe Payload Copy(IntPtr source, int length)
            {
                IntPtr p = Marshal.AllocHGlobal(length);
                try { Buffer.MemoryCopy(source.ToPointer(), p.ToPointer(), length, length); return new Payload(p, length); }
                catch { Marshal.FreeHGlobal(p); throw; }
            }
            internal Payload Detach() { var p = new Payload(Pixels, Length); Pixels = IntPtr.Zero; return p; }
            public void Dispose() { if (Pixels != IntPtr.Zero) { Marshal.FreeHGlobal(Pixels); Pixels = IntPtr.Zero; } }
        }
        // Same decoder/downscale entry points as ImagePrefetch.WorkLoop.
        internal static byte[] Decode(byte[] encoded, bool extraFormats, int side, int expectedWidth, int expectedHeight)
        {
            using (var data = DecodePixels(encoded, extraFormats, side, expectedWidth, expectedHeight))
            { var bytes = new byte[data.Length]; Marshal.Copy(data.Pixels, bytes, 0, bytes.Length); return bytes; }
        }
        internal static Payload DecodePixels(byte[] encoded, bool extraFormats, int side, int expectedWidth, int expectedHeight)
        {
            IntPtr pixels = IntPtr.Zero;
            try
            {
                if (!PngDecoder.TryDecode(encoded, encoded.Length, extraFormats, side,
                    out int w, out int h, out int format, out pixels, out long size,
                    out bool extra, out float factor, out int ow, out int oh))
                    throw new InvalidDataException("PNG replay unsupported");
                if (factor >= 1f && side > 0)
                    PngDecoder.Downscale(ref pixels, ref w, ref h, format, ref size, side, out factor);
                if (format != PngDecoder.FormatRGBA32 || w != expectedWidth || h != expectedHeight || size != (long)w * h * 4)
                    throw new InvalidDataException("PNG replay descriptor differs");
                var payload = new Payload(pixels, checked((int)size)); pixels = IntPtr.Zero; return payload;
            }
            finally { if (pixels != IntPtr.Zero) Marshal.FreeHGlobal(pixels); NativeInflate.FreeThread(); }
        }
    }
}
