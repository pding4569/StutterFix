using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using StutterFix;

static class Program
{
    static int checks;
    internal static void Check(bool value, string name) { if (!value) throw new Exception(name); checks++; }
    static void Reject(Action action, string name)
    { try { action(); } catch (InvalidDataException) { checks++; return; } throw new Exception(name); }
    static void Main(string[] args)
    {
        Check(!ImageOffloadPolicy.Due(10, 20), "10s boundary is strict");
        Check(ImageOffloadPolicy.Due(10, 20.001), "past grace");
        Check(!ImageOffloadPolicy.Due(100, 50), "future use");
        foreach (double bad in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity })
        { Check(!ImageOffloadPolicy.Due(bad, 50), "bad last"); Check(!ImageOffloadPolicy.Due(0, bad), "bad song"); }
        Check(!ImageOffloadPolicy.Pressure(0, 0) && !ImageOffloadPolicy.Pressure(10, 10) && ImageOffloadPolicy.Pressure(11, 10), "budget gate");
        for (int flags = 0; flags < 32; flags++)
        {
            bool ordered = ImageOffloadPolicy.Ordered((flags & 1) != 0, (flags & 2) != 0, (flags & 4) != 0, (flags & 8) != 0, (flags & 16) != 0 ? "input repeat collision" : "");
            Check(ordered == (flags == 1), "execution route exclusion " + flags);
        }
        byte[] encoded = Png(64, 48, 4, out var expected);
        var managed = ImageOffloadPngReplay.Decode(encoded, true, 64, 64, 48);
        Check(managed.SequenceEqual(expected), "all PNG filters and vertical orientation");
        var payload = ImageOffloadPngReplay.DecodePixels(encoded, true, 64, 64, 48);
        Check(payload.Pixels != IntPtr.Zero && payload.Length == expected.Length, "unmanaged replay ownership");
        payload.Dispose(); payload.Dispose(); Check(payload.Pixels == IntPtr.Zero, "idempotent payload release");
        var small = ImageOffloadPngReplay.Decode(encoded, true, 16, 16, 12);
        Reject(() => ImageOffloadPngReplay.Decode(encoded, true, 16, 17, 12), "descriptor mismatch");
        Reject(() => ImageOffloadPngReplay.Decode(new byte[60], true, 16, 16, 12), "corrupt PNG");
        var rgb = Png(64, 48, 3, out _);
        Reject(() => ImageOffloadPngReplay.Decode(rgb, true, 64, 64, 48), "unproved RGB format");
        string path = Path.Combine(Path.GetTempPath(), "sf-offload-" + Guid.NewGuid() + ".png");
        try
        {
            File.WriteAllBytes(path, encoded); var frozen = File.ReadAllBytes(path); File.WriteAllBytes(path, new byte[60]);
            Reject(() => ImageOffloadPngReplay.Decode(File.ReadAllBytes(path), true, 64, 64, 48), "changed file fails");
            File.Delete(path);
            Check(Task.Run(() => ImageOffloadPngReplay.Decode(frozen, true, 64, 64, 48)).Result.SequenceEqual(expected), "frozen source restores after deletion on worker");
        }
        finally { if (File.Exists(path)) File.Delete(path); }
        string root = Path.GetFullPath(args.Length > 0 ? args[0] : ".");
        NativeInflate.Init(Path.Combine(root, "native/libdeflate.dll")); SfNative.Init(Path.Combine(root, "native/sfnative.dll"));
        Check(NativeInflate.Ready && SfNative.Ready, "workspace native decoder loads");
        Check(ImageOffloadPngReplay.Decode(encoded, true, 64, 64, 48).SequenceEqual(managed), "native full decode matches managed");
        Check(ImageOffloadPngReplay.Decode(encoded, true, 16, 16, 12).SequenceEqual(small), "native streamed shrink matches managed");
        // DXGI calls moved to native render-thread events; checked in game.
        Console.WriteLine("PASS " + checks + " checks; native PNG replay and mock COM only; no Unity/game execution");
    }
    static byte[] Png(int w, int h, int bpp, out byte[] bottomUp)
    {
        var raw = new byte[h * (1 + w * bpp)]; var rows = new byte[h * w * bpp]; bottomUp = new byte[rows.Length];
        for (int y = 0; y < h; y++) for (int x = 0; x < w * bpp; x++) rows[y * w * bpp + x] = (byte)((x * 17 + y * 31 + x * y) % 256);
        for (int y = 0; y < h; y++)
        {
            Buffer.BlockCopy(rows, y * w * bpp, bottomUp, (h - y - 1) * w * bpp, w * bpp);
            int filter = y % 5; raw[y * (1 + w * bpp)] = (byte)filter;
            for (int x = 0; x < w * bpp; x++)
            {
                int p = y * w * bpp + x, a = x < bpp ? 0 : rows[p - bpp], b = y == 0 ? 0 : rows[p - w * bpp], c = y == 0 || x < bpp ? 0 : rows[p - w * bpp - bpp];
                int paeth = a + b - c, da = Math.Abs(paeth - a), db = Math.Abs(paeth - b), dc = Math.Abs(paeth - c);
                int predictor = filter == 0 ? 0 : filter == 1 ? a : filter == 2 ? b : filter == 3 ? (a + b) / 2 : da <= db && da <= dc ? a : db <= dc ? b : c;
                raw[y * (1 + w * bpp) + 1 + x] = unchecked((byte)(rows[p] - predictor));
            }
        }
        using var z = new MemoryStream(); using (var zs = new ZLibStream(z, CompressionLevel.Optimal, true)) zs.Write(raw);
        using var output = new MemoryStream(); output.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        var header = new byte[13]; Put(header, 0, (uint)w); Put(header, 4, (uint)h); header[8] = 8; header[9] = (byte)(bpp == 4 ? 6 : 2);
        Chunk(output, "IHDR", header); Chunk(output, "IDAT", z.ToArray()); Chunk(output, "IEND", Array.Empty<byte>()); return output.ToArray();
    }
    static void Put(byte[] data, int at, uint n) { for (int i = 0; i < 4; i++) data[at + i] = (byte)(n >> (24 - i * 8)); }
    static void Chunk(Stream stream, string name, byte[] bytes)
    {
        var length = new byte[4]; Put(length, 0, (uint)bytes.Length); stream.Write(length);
        var data = System.Text.Encoding.ASCII.GetBytes(name).Concat(bytes).ToArray(); stream.Write(data);
        uint crc = 0xffffffff; foreach (byte b in data) { crc ^= b; for (int i = 0; i < 8; i++) crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xedb88320u : 0); }
        Put(length, 0, ~crc); stream.Write(length);
    }
}
