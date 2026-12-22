using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace StutterFix
{
    // 다음에 이 맵을 열 때 읽을 파일을 윈도우 파일 캐시에 미리 올려 두기(2026-12-23).
    //   컴퓨터를 켜고 처음 여는 맵은 이미지 캐시 파일이 메모리에 없어 디스크에서 읽는다(캐시 드라이브 364MB/s, 메모리에 있으면 2,750MB/s).
    //   그런데 메인 스레드는 그 동안 이미지를 기다린다(PLUM 1.1초, Exit 0.9초).
    //   맵을 한 번 열면 그때 쓴 파일 목록을 이미지 순서대로 적어 두고, 다음에 그 맵이 목록 화면에 보이거나(1초 뒤) 열기가 시작되면
    //   장면을 바꾸고 맵 파일을 푸는 동안 뒤에서 그 파일들을 읽는다. 읽은 내용은 버린다. 게임이 쓰는 값에는 영향이 없고, 이미지 작업 스레드가
    //   나중에 똑같이 읽을 때 메모리에서 나올 뿐이다. 이미지 작업 스레드가 이미 지나간 것은 건너뛴다.
    internal static unsafe class WarmFiles
    {
        internal static bool On = true; internal static int Threads = 3;
        internal static string Last = "";
        private const string Head = "SFW1";
        private sealed class Run
        {
            internal string Level; internal string[] Lines; internal int Next, Left, Files, Skipped; internal long Bytes, Limit, Start, FirstImage; internal double Ms; internal volatile bool Stop; internal string Root;
        }
        private static Run current; private static string opened;   // 이번 실행에서 마지막으로 다 연 맵: 다시 하기 때는 읽지 않는다

        private static string ListPath(string root, string level)
        {
            string s = Path.GetFullPath(level).ToUpperInvariant(); ulong a = 0x9E3779B97F4A7C15UL, c = 0xC2B2AE3D27D4EB4FUL;
            foreach (char ch in s) { a = (a ^ ch) * 0xFF51AFD7ED558CCDUL; a ^= a >> 32; c = (c + ch) * 0x9FB21C651E98DF25UL; c ^= c >> 28; }
            return Path.Combine(root, "w" + a.ToString("x16") + c.ToString("x16") + ".lst");
        }

        // 맵 열기 요청(메뉴에서 보이는 중이어도). 아무 스레드에서나, 바로 돌아온다
        internal static void Begin(string level)
        {
            string root = AssetDiskCache.Store?.Root; if (!On || root == null || string.IsNullOrEmpty(level)) return;
            if (string.Equals(opened, level, StringComparison.OrdinalIgnoreCase)) return;
            var old = current;
            if (old != null && !old.Stop && old.Root == root && string.Equals(old.Level, level, StringComparison.OrdinalIgnoreCase)
                && (System.Diagnostics.Stopwatch.GetTimestamp() - old.Start) / System.Diagnostics.Stopwatch.Frequency < 300) return;
            Cancel();
            var run = current = new Run { Level = level, Root = root, Start = System.Diagnostics.Stopwatch.GetTimestamp() };
            var t = new Thread(() => Open(run)) { IsBackground = true, Name = "StutterFix.Warm", Priority = ThreadPriority.BelowNormal }; t.Start();
        }
        internal static void Cancel() { var r = current; current = null; if (r != null) r.Stop = true; }
        // 이미지가 다 올라갔다: 더 읽을 것이 없다
        internal static void Finished(string level)
        {
            try { opened = Path.GetFullPath(level); } catch { opened = null; }
            var r = current; if (r == null) { Last = ""; return; }
            Last = string.Format("{0}개 {1}MB 미리 읽음({2}, 지나가서 건너뜀 {3}개{4})", r.Files, r.Bytes >> 20, r.Ms > 0 ? r.Ms.ToString("F0") + "ms 에 끝" : "읽는 중에 끝남", r.Skipped,
                r.FirstImage != 0 ? ", 이미지 시작보다 " + ((r.FirstImage - r.Start) * 1000 / System.Diagnostics.Stopwatch.Frequency) + "ms 앞서 시작" : "");
            Cancel();
        }
        internal static void ImagesStart() { var r = current; if (r != null) r.FirstImage = System.Diagnostics.Stopwatch.GetTimestamp(); }

        private static void Open(Run run)
        {
            try
            {
                string f = ListPath(run.Root, run.Level); if (!File.Exists(f)) return;
                var lines = File.ReadAllLines(f, Encoding.UTF8); if (lines.Length < 2 || lines[0] != Head || run.Stop) return;
                // 빈 메모리에서 3GB 는 남긴다. 모자라면 앞쪽부터 그만큼만
                if (MemoryBudget.Available(out double phys, out _)) run.Limit = (long)((phys - 3072) * 1048576); else run.Limit = 1L << 30;
                if (run.Limit < 64L << 20) return;
                run.Lines = lines; run.Next = 1;
                int n = SlowDisk(run.Root) ? 1 : Math.Max(1, Math.Min(Threads, Environment.ProcessorCount / 2)); run.Left = n;
                for (int i = 1; i < n; i++) new Thread(() => Read(run)) { IsBackground = true, Name = "StutterFix.Warm" + i, Priority = ThreadPriority.BelowNormal }.Start();
                Read(run);
            }
            catch { }
        }
        private static void Read(Run run)
        {
            const int Size = 1 << 20; IntPtr buf = Marshal.AllocHGlobal(Size);
            try
            {
                byte* info = stackalloc byte[40];
                while (!run.Stop)
                {
                    int i = Interlocked.Increment(ref run.Next) - 1; if (i >= run.Lines.Length) break;
                    if (Interlocked.Read(ref run.Bytes) > run.Limit) break;
                    string s = run.Lines[i]; int bar = s.IndexOf('|'); if (bar < 1) continue;
                    if (ImagePrefetch.PassedIndex >= i - 1) { Interlocked.Increment(ref run.Skipped); continue; }
                    string path = s.Substring(bar + 1);
                    GetFileAttributesExW(path, 0, info);   // 이미지가 바뀌었는지 볼 때 묻는 파일 정보
                    if (bar > 64) ReadOne(run, Path.Combine(run.Root, s.Substring(1, 64) + ".sfc"), buf, Size);
                    if (s[0] == 'F') ReadOne(run, path, buf, Size);
                }
            }
            catch { }
            finally
            {
                Marshal.FreeHGlobal(buf);
                if (Interlocked.Decrement(ref run.Left) == 0 && !run.Stop) run.Ms = (System.Diagnostics.Stopwatch.GetTimestamp() - run.Start) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            }
        }
        private static void ReadOne(Run run, string file, IntPtr buf, int size)
        {
            IntPtr h = CreateFileW(file, 0x80000000, 7, IntPtr.Zero, 3, 0x08000000, IntPtr.Zero); if (h == new IntPtr(-1)) return;   // 읽기, 모두 함께 쓰기, 차례대로
            try { while (!run.Stop && ReadFile(h, buf, size, out int got, IntPtr.Zero) && got > 0) { Interlocked.Add(ref run.Bytes, got); if (got < size) break; } Interlocked.Increment(ref run.Files); }
            finally { CloseHandle(h); }
        }

        // 맵을 다 열었을 때(메인 스레드, 신원 기억이 살아 있는 동안): 다음에 읽을 파일을 순서대로 적는다. 키 만들기와 쓰기는 뒤에서
        internal static void Save(string level, List<string> paths, string variant)
        {
            string root = AssetDiskCache.Store?.Root; if (!On || root == null || paths.Count == 0) return;
            var ids = new string[paths.Count]; for (int i = 0; i < ids.Length; i++) ids[i] = PersistentBlobCache.IdentOf(paths[i]);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    var list = PersistentBlobCache.Folder(root); var b = new StringBuilder(paths.Count * 120).Append(Head).Append('\n');
                    for (int i = 0; i < ids.Length; i++)
                    {
                        if (ids[i] == null) { b.Append("-|\n"); continue; }   // 없는 파일도 한 줄(순서를 맞추려고)
                        string key = PersistentBlobCache.KeyOf(ids[i], variant); CacheWriter.Settle(key); bool have = false, blocks = false;
                        if (list != null && list.TryGet(key, out var e)) { have = true; blocks = e.Length >= 256; }
                        b.Append(blocks ? 'B' : 'F'); if (have) b.Append(key); b.Append('|').Append(paths[i]).Append('\n');
                    }
                    string f = ListPath(root, level), text = b.ToString();
                    if (File.Exists(f) && File.ReadAllText(f, Encoding.UTF8) == text) return;
                    string tmp = f + ".tmp"; File.WriteAllText(tmp, text, new UTF8Encoding(false));
                    if (File.Exists(f)) File.Replace(tmp, f, null); else File.Move(tmp, f);
                    var all = new DirectoryInfo(root).GetFiles("w*.lst");   // 오래 안 연 맵의 목록은 300개까지만 남긴다
                    if (all.Length > 300) { Array.Sort(all, (x, y) => x.LastWriteTimeUtc.CompareTo(y.LastWriteTimeUtc)); for (int i = 0; i < all.Length - 300; i++) all[i].Delete(); }
                }
                catch { }
            });
        }

        // 자리를 옮기는 데 시간이 드는 디스크(HDD)면 한 스레드로 차례대로 읽는다. 모르면 SSD 로 본다
        private static string slowFor; private static bool slow;
        private static bool SlowDisk(string root)
        {
            string d = Path.GetPathRoot(root); if (d == slowFor) return slow; bool r = false;
            try
            {
                IntPtr h = CreateFileW(@"\\.\" + d.TrimEnd('\\'), 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
                if (h != new IntPtr(-1))
                {
                    int* q = stackalloc int[3]; q[0] = 7; q[1] = 0; q[2] = 0; byte* o = stackalloc byte[12];   // StorageDeviceSeekPenaltyProperty
                    if (DeviceIoControl(h, 0x2D1400, q, 12, o, 12, out int got, IntPtr.Zero) && got >= 9) r = o[8] != 0;
                    CloseHandle(h);
                }
            }
            catch { }
            slow = r; slowFor = d; return r;
        }
        [DllImport("kernel32", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern IntPtr CreateFileW(string name, uint access, int share, IntPtr sec, int mode, int flags, IntPtr t);
        [DllImport("kernel32", ExactSpelling = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ReadFile(IntPtr h, IntPtr buf, int n, out int got, IntPtr o);
        [DllImport("kernel32", ExactSpelling = true)] private static extern int CloseHandle(IntPtr h);
        [DllImport("kernel32", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern int GetFileAttributesExW(string name, int level, byte* info);
        [DllImport("kernel32", ExactSpelling = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DeviceIoControl(IntPtr h, int code, void* i, int ni, void* o, int no, out int got, IntPtr ov);
#if DEV || AUTOTEST
        // 시험: 폴더 안 파일을 윈도우 파일 캐시에서 내보낸다(버퍼 없이 한 번 열었다 닫음). 켜고 처음 여는 상황을 만든다
        internal static int Evict(string folder)
        {
            int n = 0; if (!Directory.Exists(folder)) return -1;
            foreach (var f in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            { IntPtr h = CreateFileW(f, 0x80000000, 7, IntPtr.Zero, 3, 0x20000000, IntPtr.Zero); if (h != new IntPtr(-1)) { CloseHandle(h); n++; } }
            return n;
        }
#endif
    }
}
