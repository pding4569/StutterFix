// 이미지 저장 공간(PersistentBlobCache)이 꽉 찼을 때의 동작을 게임 없이 확인한다. 임시 폴더만 쓴다.
using System; using System.Diagnostics; using System.IO; using System.Linq; using System.Security.Cryptography; using System.Text;
namespace StutterFix
{
    static class CacheWriter { internal static void Settle(string k) { } internal static void Wake() { } }
    static unsafe class SfNative { internal static long sf_cache_read(string p, byte* k, ref byte* b, ref long c, long m) => -1; }
    static class Program
    {
        static int bad; static void Check(bool ok, string what) { Console.WriteLine((ok ? "  맞음 " : "  틀림 ") + what); if (!ok) bad++; }
        static string K(string map, int i) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(map + i))).ToLowerInvariant();
        static byte[] data = new byte[100_000];
        static int Has(string root, string map, int n) => Enumerable.Range(0, n).Count(i => File.Exists(Path.Combine(root, K(map, i) + ".sfc")));
        static void Age(string root, string map, int n, double days) { var t = DateTime.UtcNow.AddDays(-days); for (int i = 0; i < n; i++) { var f = Path.Combine(root, K(map, i) + ".sfc"); if (File.Exists(f)) { File.SetLastWriteTimeUtc(f, t); File.SetLastAccessTimeUtc(f, t); } } }
        static void Fill(PersistentBlobCache c, string map, int n) { for (int i = 0; i < n; i++) c.Write(K(map, i), data); }
        static int Read(PersistentBlobCache c, string map, int n) => Enumerable.Range(0, n).Count(i => c.TryRead(K(map, i), out _));
        static void Reset(string root) => PersistentBlobCache.Folder(root + "\\..");   // 다른 폴더를 한 번 읽어 기억을 버린다(= 게임을 새로 켬)
        static int Main(string[] a)
        {
            string root = Path.Combine(Path.GetTempPath(), "sf-cachecheck-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root); new Random(1).NextBytes(data);
            try
            {
                long quota = 100L * (data.Length + 104) + 50_000;   // 100개 들어가는 크기
                Console.WriteLine("1. 자주 쓰는 맵 A(먼저 저장), B, 그리고 새 맵 C");
                var c = new PersistentBlobCache(root, quota); PersistentBlobCache.Folder(root); PersistentBlobCache.IdentBegin(); Fill(c, "A", 40); Fill(c, "B", 50); PersistentBlobCache.IdentEnd();
                Age(root, "A", 40, 20); Age(root, "B", 50, 10); Reset(root); PersistentBlobCache.Folder(root); c = new PersistentBlobCache(root, quota);
                var ticks = File.GetLastWriteTimeUtc(Path.Combine(root, K("A", 0) + ".sfc"));
                PersistentBlobCache.IdentBegin(); int hit = Read(c, "A", 40); PersistentBlobCache.IdentEnd(); Check(hit == 40, "A 40개를 다시 읽음: " + hit);
#if !OLD
                PersistentBlobCache.TouchSome(1000); Check(PersistentBlobCache.Touched == 40, "디스크에 쓴 때를 적은 파일 " + PersistentBlobCache.Touched);
                Check(File.GetLastWriteTimeUtc(Path.Combine(root, K("A", 0) + ".sfc")) == ticks, "수정 시각은 그대로");
#endif
                Reset(root); PersistentBlobCache.Folder(root); c = new PersistentBlobCache(root, quota);   // 게임을 새로 켬
                System.Threading.Thread.Sleep(20); PersistentBlobCache.IdentBegin(); Fill(c, "C", 30); PersistentBlobCache.IdentEnd();
                int A = Has(root, "A", 40), B = Has(root, "B", 50), C = Has(root, "C", 30); Check(A == 40 && C == 30, $"어제 한 A 는 남고 오래된 B 부터 지움: A {A}/40, B {B}/50, C {C}/30");
                Check(Directory.GetFiles(root, "*.sfc").Sum(f => new FileInfo(f).Length) <= quota, "상한 안");
                Console.WriteLine("2. 저장 공간보다 큰 맵 D(130개)");
                System.Threading.Thread.Sleep(20); PersistentBlobCache.IdentBegin(); Fill(c, "D", 130); PersistentBlobCache.IdentEnd(); int D = Has(root, "D", 130);
                int first = Enumerable.Range(0, 130).TakeWhile(i => File.Exists(Path.Combine(root, K("D", i) + ".sfc"))).Count(); Check(D >= 95 && first == D, $"앞에서부터 들어간 만큼 남음: {D}개(앞에서 이어진 것 {first})");
                System.Threading.Thread.Sleep(20); PersistentBlobCache.IdentBegin(); hit = Read(c, "D", 130); PersistentBlobCache.IdentEnd(); Check(hit == D, "다시 열면 그만큼 그대로 씀: " + hit);
                Console.WriteLine("3. 줄이기(Trim)와 비우기");
                Age(root, "D", 130, 5); System.Threading.Thread.Sleep(20); PersistentBlobCache.IdentBegin(); PersistentBlobCache.IdentEnd(); c.Trim(quota / 2, () => false); long left = Directory.GetFiles(root, "*.sfc").Sum(f => new FileInfo(f).Length); Check(left <= quota / 2 && left > quota / 3, "절반으로: " + left / 1000 + "KB / " + quota / 1000 + "KB");
                File.WriteAllText(Path.Combine(root, "남의것.txt"), "x"); File.WriteAllText(Path.Combine(root, "zz.sfc"), "x"); c.Trim(0, () => false); Check(Directory.GetFiles(root).Length == 2, "우리 것만 비움: 남은 파일 " + Directory.GetFiles(root).Length);
                Console.WriteLine("4. 꽉 찬 상태에서 쓰기 비용");
                int many = a.Length > 0 ? int.Parse(a[0]) : 8000, add = 1000; var small = new byte[2000]; long q2 = (long)many * (small.Length + 104);
                PersistentBlobCache.IdentBegin(); c = new PersistentBlobCache(root, q2); for (int i = 0; i < many; i++) c.Write(K("E", i), small); PersistentBlobCache.IdentEnd(); Age(root, "E", many, 3); Reset(root); PersistentBlobCache.Folder(root); c = new PersistentBlobCache(root, q2);
                PersistentBlobCache.IdentBegin(); var sw = Stopwatch.StartNew(); int wrote = 0; for (int i = 0; i < add; i++) if (c.Write(K("F", i), small)) wrote++; sw.Stop(); PersistentBlobCache.IdentEnd();
                Console.WriteLine($"  파일 {many}개로 꽉 찬 폴더에 {wrote}/{add}개 쓰기: {sw.ElapsedMilliseconds}ms");
            }
            finally { foreach (var f in Directory.GetFiles(root)) File.Delete(f); Directory.Delete(root); }
            Console.WriteLine(bad == 0 ? "모두 맞음" : "틀림 " + bad + "개"); return bad;
        }
    }
}
