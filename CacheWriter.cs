using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace StutterFix
{
    // 디스크 캐시 쓰기 전담 스레드 (2026-12-23).
    // 처음 여는 맵은 이미지 수천 장의 압축 결과를 캐시에 쓴다. 예전에는 압축하던 작업 스레드가 쓰기 잠금 하나를 두고 줄을 서서
    // 한 장씩 줄여 쓰고(RLE) 파일로 옮겼고, 그동안 나머지 스레드는 놀았다. 여기로 넘기면 작업 스레드는 바로 다음 이미지로 간다.
    // 저장되는 파일은 같다. 줄에 너무 많이 쌓이면(MaxQueued) 받지 않고, 부른 쪽이 예전처럼 직접 쓴다.
    // 곡이 움직이는 동안에는 쉰다. 아직 못 쓴 것을 누가 읽으려 하면 그것부터 쓰고 기다려 준다(Settle).
    internal static unsafe class CacheWriter
    {
        private sealed class Job
        {
            internal PersistentBlobCache Cache; internal string Key; internal byte[] Ready; internal IntPtr Data; internal int Size;
            internal int W, H, Format, LogicalW, LogicalH; internal float Factor; internal bool ResChecked, Dxt; internal bool Finished;
        }
        internal static bool On = true;
        private const long MaxQueued = 256L * 1048576;
        private static readonly object gate = new object();
        private static readonly LinkedList<Job> queue = new LinkedList<Job>();
        private static readonly Dictionary<string, Job> pending = new Dictionary<string, Job>();
        private static long queued; private static int waiters; private static Thread thread; private static bool stopping;
        private static byte[] buffer;
        internal static long Written, Inline, Ticks, SettleTicks, PeakBytes; internal static int Settled;
#if AUTOTEST
        internal static long Checked, Differ;
#endif

        // 압축 결과(네이티브 메모리, 여기서 복사해 간다). false 면 부른 쪽이 직접 쓴다
        internal static bool Blocks(PersistentBlobCache cache, string key, IntPtr data, long size, int w, int h, int format, float factor, bool resChecked, int logicalW, int logicalH)
        {
            if (!On || size <= 0 || size > 64L * 1048576) return false;
            lock (gate) { if (stopping || queued + size > MaxQueued) { Inline++; return false; } queued += size; if (queued > PeakBytes) PeakBytes = queued; }
            IntPtr copy = IntPtr.Zero;
            try { copy = PixelPool.Alloc((IntPtr)size); Buffer.MemoryCopy((void*)data, (void*)copy, size, size); }
            catch { if (copy != IntPtr.Zero) PixelPool.Free(copy); lock (gate) { queued -= size; Inline++; } return false; }
            Add(new Job { Cache = cache, Key = key, Data = copy, Size = (int)size, W = w, H = h, Format = format, Factor = factor, ResChecked = resChecked, LogicalW = logicalW, LogicalH = logicalH });
            return true;
        }
        // 이미 만들어 둔 작은 파일(화질 미달 표시 등)
        internal static bool Bytes(PersistentBlobCache cache, string key, byte[] bytes)
        {
            if (!On || bytes == null) return false;
            lock (gate) { if (stopping || queued + bytes.Length > MaxQueued) { Inline++; return false; } queued += bytes.Length; }
            Add(new Job { Cache = cache, Key = key, Ready = bytes, Size = bytes.Length }); return true;
        }
        private static void Add(Job job)
        {
            lock (gate)
            {
                queue.AddLast(job); pending[job.Key] = job;   // 같은 키가 또 오면 나중 것이 이긴다(파일도 나중에 쓴 것이 남는다)
                if (thread == null || !thread.IsAlive) { thread = new Thread(Loop) { IsBackground = true, Name = "StutterFix 캐시 쓰기" }; thread.Start(); }
                Monitor.PulseAll(gate);
            }
        }
        // 줄은 비어 있어도 '마지막으로 쓴 때' 적기가 남았으면 스레드를 깨운다
        internal static void Wake()
        {
            lock (gate) { if (stopping) return; if (thread == null || !thread.IsAlive) { thread = new Thread(Loop) { IsBackground = true, Name = "StutterFix 캐시 쓰기" }; thread.Start(); } Monitor.PulseAll(gate); }
        }
        // 이 키를 아직 쓰는 중이면 끝날 때까지(앞으로 당겨서) 기다린다. 읽기·길이 확인 전에 부른다
        internal static void Settle(string key)
        {
            if (pending.Count == 0) return;   // 잠그지 않고 먼저 본다: 빗나가도 캐시가 없는 것으로 볼 뿐이다
            lock (gate)
            {
                Job job; if (key == null || !pending.TryGetValue(key, out job)) return;
                long t0 = System.Diagnostics.Stopwatch.GetTimestamp(); Settled++; waiters++;
                if (queue.Remove(job)) queue.AddFirst(job);
                Monitor.PulseAll(gate);
                for (int i = 0; i < 40 && !job.Finished; i++) Monitor.Wait(gate, 50);   // 최대 2초: 넘으면 캐시 없음으로 본다
                waiters--; SettleTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
            }
        }
        private static void Loop()
        {
            while (true)
            {
                Job job = null;
                lock (gate)
                {
                    int idle = 0;
                    while (queue.Count == 0 || waiters == 0 && !stopping && ImagePrefetch.SongMoving)
                    {
                        bool touch = PersistentBlobCache.TouchPending;
                        if (queue.Count == 0 && (stopping || !touch && ++idle > 25)) { buffer = null; thread = null; return; }   // 5초 동안 할 일이 없으면 끝(버퍼도 놓는다)
                        if (queue.Count == 0 && touch && !ImagePrefetch.SongMoving) break;
                        Monitor.Wait(gate, 200);
                    }
                    if (queue.Count > 0) { job = queue.First.Value; queue.RemoveFirst(); }
                }
                if (job == null) { PersistentBlobCache.TouchSome(16); continue; }   // 쓸 것이 없을 때만: 쓰인 파일에 '마지막으로 쓴 때'를 적는다
                long t0 = System.Diagnostics.Stopwatch.GetTimestamp(); bool ok = false;
                try
                {
                    if (job.Ready != null) ok = job.Cache.Write(job.Key, job.Ready);
                    else
                    {
                        int n = AssetDiskCache.PackBc7Into(ref buffer, job.W, job.H, job.Format, job.Factor, job.ResChecked, job.LogicalW, job.LogicalH, (byte*)job.Data, job.Size);
#if AUTOTEST
                        if (Checked < 200) { var data = new byte[job.Size]; Marshal.Copy(job.Data, data, 0, job.Size); var want = AssetDiskCache.PackBc7(job.W, job.H, job.Format, job.Factor, job.ResChecked, job.LogicalW, job.LogicalH, data); bool same = want.Length == n; for (int i = 0; same && i < n; i++) same = want[i] == buffer[i]; Checked++; if (!same) Differ++; }
#endif
                        ok = job.Cache.Write(job.Key, buffer, n);
                    }
                }
                catch { }
                if (job.Data != IntPtr.Zero) { PixelPool.Free(job.Data); job.Data = IntPtr.Zero; }
                if (ok) { Interlocked.Increment(ref AssetDiskCache.Bc7Writes); Written++; }
                Ticks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
                lock (gate)
                {
                    queued -= job.Size; job.Finished = true; Job now; if (pending.TryGetValue(job.Key, out now) && now == job) pending.Remove(job.Key);
                    Monitor.PulseAll(gate);
                }
            }
        }
        internal static string State()
        {
            string room = PersistentBlobCache.Rooms + PersistentBlobCache.Touched == 0 ? "" : string.Format(", 자리 내기 {0}번 {1}개 {2:F0}ms(못 낸 맵 {3}), 쓴 때 적기 {4}", PersistentBlobCache.Rooms, PersistentBlobCache.Evicted, PersistentBlobCache.RoomMs, PersistentBlobCache.Refused, PersistentBlobCache.Touched);
            lock (gate) return string.Format("뒤에서 쓰기 {0}장 {1:F1}초(남음 {2}장 {3}MB, 최대 {4}MB, 직접 쓴 것 {5}, 기다려 준 것 {6}번 {7:F0}ms)", Written, Ticks / (double)System.Diagnostics.Stopwatch.Frequency, queue.Count, queued >> 20, PeakBytes >> 20, Inline, Settled, SettleTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency) + room
#if AUTOTEST
                + ", 형식 대조 " + Checked + "장 다름 " + Differ
#endif
                ;
        }
        // 모드를 끄거나 다시 불러올 때, 게임을 끌 때: 남은 것을 쓰고 끝낸다(못 쓴 것은 다음에 열 때 다시 압축할 뿐이다)
        internal static void Stop(int waitMs)
        {
            Thread t; lock (gate) { stopping = true; t = thread; Monitor.PulseAll(gate); }
            try { if (t != null) t.Join(waitMs); } catch { }
        }
        internal static void Start() { lock (gate) stopping = false; }
    }
}
