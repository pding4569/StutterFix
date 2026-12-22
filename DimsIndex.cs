using System;
using System.Collections.Generic;
using System.IO;

namespace StutterFix
{
    // 이미지 가로·세로 색인(2026-12-23).
    //   맵을 열 때 해상도를 정하려면 모든 이미지의 크기를 알아야 해서, 열 때마다 파일을 전부 열어 머리 24바이트만 읽고 닫았다.
    //   파일 하나를 여닫는 값이 읽는 값보다 훨씬 커서(실시간 감시 포함) Windflower 1,080장 653ms, HELLO 354ms, Exit 288ms 를 메인 스레드가 기다렸다.
    //   한 번 읽은 크기를 파일의 신원(전체 경로·길이·수정 시각)과 함께 캐시 폴더의 파일 하나에 적어 두고, 신원이 같으면 다시 열지 않는다.
    //   신원은 크기를 읽기 "전"에 물은 값이라, 그 사이 바뀐 파일의 크기를 새 신원으로 적는 일은 없다. 못 읽은 파일은 적지 않는다(늘 원래대로 다시 읽음).
    internal static unsafe class DimsIndex
    {
        internal static bool On = true;
        internal static int Hits, Added, Loaded; internal static double LoadMs;
        private const int Magic = 0x31444653, Max = 200000, Entry = 24;   // "SFD1"
        private struct Row { internal ulong Check; internal long Size; internal bool Used; }
        private static readonly object gate = new object();
        private static Dictionary<ulong, Row> rows; private static string file; private static int dirty; private static bool saving;

        internal static void Open()
        {
            string root = AssetDiskCache.Store?.Root;
            lock (gate)
            {
                Hits = Added = 0;
                string f = root == null ? null : Path.Combine(root, "dims.idx");
                if (rows != null && f == file) return;
                long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                file = f; rows = null; dirty = 0; Loaded = 0;
                if (f == null) return;
                rows = new Dictionary<ulong, Row>();
                try { if (File.Exists(f)) Parse(File.ReadAllBytes(f)); } catch { rows.Clear(); }
                Loaded = rows.Count; LoadMs = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            }
        }
        private static void Parse(byte[] b)
        {
            if (b.Length < 16 || BitConverter.ToInt32(b, 0) != Magic) return;
            int n = BitConverter.ToInt32(b, 4); if (n < 0 || n > Max || b.Length != 8 + (long)n * Entry + 8) return;
            if (Sum(b, b.Length - 8) != BitConverter.ToUInt64(b, b.Length - 8)) return;   // 잘리거나 깨진 파일은 통째로 버린다
            rows = new Dictionary<ulong, Row>(n);
            for (int i = 0, o = 8; i < n; i++, o += Entry)
                rows[BitConverter.ToUInt64(b, o)] = new Row { Check = BitConverter.ToUInt64(b, o + 8), Size = BitConverter.ToInt64(b, o + 16) };
        }
        internal static bool TryGet(string id, out long size)
        {
            size = 0; if (!On || id == null) return false;
            Hash(id, out ulong a, out ulong c);
            lock (gate)
            {
                if (rows == null || !rows.TryGetValue(a, out var r) || r.Check != c) return false;
                size = r.Size; if (!r.Used) { r.Used = true; rows[a] = r; }
                Hits++; return true;
            }
        }
        internal static void Add(string id, long size)
        {
            if (!On || id == null || size <= 0) return;
            Hash(id, out ulong a, out ulong c);
            lock (gate) { if (rows == null) return; rows[a] = new Row { Check = c, Size = size, Used = true }; dirty++; Added++; }
        }
        // 새로 안 것이 있으면 뒤에서 적는다. 다른 파일에 다 쓴 뒤 바꿔치기하므로 도중에 꺼져도 옛 파일이 남는다.
        internal static void SaveLater()
        {
            lock (gate) { if (rows == null || dirty == 0 || saving) return; saving = true; }
            System.Threading.ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    byte[] b; string f;
                    lock (gate)
                    {
                        f = file; dirty = 0; if (rows == null) return;
                        if (rows.Count > Max)   // 너무 많으면 이번 실행에서 쓰지 않은 것부터 버린다
                        {
                            var keep = new Dictionary<ulong, Row>(); foreach (var kv in rows) if (kv.Value.Used && keep.Count < Max) keep[kv.Key] = kv.Value;
                            foreach (var kv in rows) if (!kv.Value.Used && keep.Count < Max / 2) keep[kv.Key] = kv.Value;
                            rows = keep;
                        }
                        b = new byte[8 + rows.Count * Entry + 8]; int o = 8;
                        fixed (byte* p = b)
                        {
                            *(int*)p = Magic; *(int*)(p + 4) = rows.Count;
                            foreach (var kv in rows) { *(ulong*)(p + o) = kv.Key; *(ulong*)(p + o + 8) = kv.Value.Check; *(long*)(p + o + 16) = kv.Value.Size; o += Entry; }
                        }
                        ulong s = Sum(b, o); fixed (byte* p = b) *(ulong*)(p + o) = s;
                    }
                    Directory.CreateDirectory(Path.GetDirectoryName(f));
                    string tmp = f + ".tmp"; File.WriteAllBytes(tmp, b);
                    if (File.Exists(f)) File.Replace(tmp, f, null); else File.Move(tmp, f);
                }
                catch { }
                finally { lock (gate) saving = false; }
            });
        }
        private static ulong Sum(byte[] b, int n)
        {
            ulong h = 0x9E3779B97F4A7C15UL ^ (ulong)n; int i = 0;
            fixed (byte* p = b)
            {
                for (; i + 8 <= n; i += 8) { h = (h ^ *(ulong*)(p + i)) * 0xFF51AFD7ED558CCDUL; h ^= h >> 29; }
                for (; i < n; i++) h = (h ^ p[i]) * 0x100000001B3UL;
            }
            h ^= h >> 32; h *= 0xC4CEB9FE1A85EC53UL; return h ^ h >> 29;
        }
        // 서로 다른 두 식으로 128비트. 둘 다 같아야 같은 파일로 본다
        private static void Hash(string s, out ulong a, out ulong c)
        {
            a = 0x9E3779B97F4A7C15UL ^ (ulong)s.Length; c = 0xC2B2AE3D27D4EB4FUL + (ulong)s.Length;
            fixed (char* p = s)
                for (int i = 0; i < s.Length; i++)
                {
                    a = (a ^ p[i]) * 0xFF51AFD7ED558CCDUL; a ^= a >> 32;
                    c = (c + p[i]) * 0x9FB21C651E98DF25UL; c ^= c >> 28;
                }
            a *= 0xC4CEB9FE1A85EC53UL; a ^= a >> 33; c *= 0xD6E8FEB86659FD93UL; c ^= c >> 32;
        }
    }
}
