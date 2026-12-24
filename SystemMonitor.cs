using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace StutterFix
{
    // 실시간 모니터가 보여 줄 CPU / GPU / VRAM / RAM 사용량을 모은다.
    //
    // 측정 자체가 끊김을 만들면 안 되므로 전부 작업 스레드에서 1초에 한 번 읽고, 메인 스레드는 값만 가져간다.
    //   CPU  : GetSystemTimes(전체), GetProcessTimes(게임)
    //   RAM  : GlobalMemoryStatusEx(전체), K32GetProcessMemoryInfo(게임)
    //   GPU  : 작업 관리자와 같은 성능 카운터(PDH) "GPU Engine" 의 3D 엔진 사용률
    //   VRAM : PDH "GPU Adapter Memory" (전체), "GPU Process Memory" (게임, 전용/공유)
    //          게임의 공유 메모리가 크면 VRAM 이 넘쳐 시스템 램으로 밀려난 것이다(곡 중 멈춤의 원인이었다).
    // 창이 꺼져 있으면 스레드도 멈춘다.
    internal static class SystemMonitor
    {
        // 결과 (작업 스레드가 쓰고 메인 스레드가 읽는다. 값 하나씩이라 잠금 없이 둔다)
        internal static volatile float CpuTotal = -1, CpuGame = -1, Gpu3D = -1, GpuGame = -1;
        internal static volatile float VramUsedMB = -1, VramGameMB = -1, SharedGameMB = -1;
        internal static volatile float RamLoad = -1, RamTotalMB = -1, RamGameMB = -1;
        internal static volatile bool GpuAvailable;

        private static Thread thread;
        private static volatile bool running;
        internal static volatile bool Keep;   // 모니터를 숨겨도 계속 읽는다 (큰 이미지 줄이기 자동이 VRAM 을 볼 때)
        // GPU 사용률(GPU Engine(*))은 시스템의 모든 엔진 인스턴스를 훑어 비싸다. 화면에 보일 때만 읽는다.
        // 맡기기 Ahead·이미지 한도는 메모리 카운터만 쓴다(2026-11-30: Ahead 켬, 맡긴 것 0인 맵에서 HELLO -1.5%, Arche -1.3%, 7777 -0.9%).
        internal static volatile bool EngineWanted;

#if AUTOTEST
        // 시험: 성능 카운터 읽는 간격(ms). -1 = 원래대로 1초, 0 = 그래픽 카운터를 안 읽음. 읽은 구간은 프레임 기록(DropScan)과 같은 시계로 남긴다.
        internal static volatile int TestInterval = -1;
        private const int TestCap = 65536;
        private static readonly long[] testA = new long[TestCap], testB = new long[TestCap];
        private static int testN;
        internal static string TestCommand(string arg, string dir)
        {
            if (arg != "end") { TestInterval = int.Parse(arg); testN = 0; return "간격 " + TestInterval + "ms, 도는 중 " + running; }
            int n = Math.Min(Volatile.Read(ref testN), TestCap); double f = System.Diagnostics.Stopwatch.Frequency, max = 0, sum = 0;
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            using (var w = new System.IO.StreamWriter(System.IO.Path.Combine(dir, "sysmon.csv"), false))
            {
                w.WriteLine("start_s,end_s");
                for (int i = 0; i < n; i++)
                {
                    double ms = (testB[i] - testA[i]) * 1000 / f; sum += ms; if (ms > max) max = ms;
                    w.WriteLine((testA[i] / f).ToString("R", inv) + "," + (testB[i] / f).ToString("R", inv));
                }
            }
            return string.Format("간격 {0}ms, 읽기 {1}번, 평균 {2:0.00}ms, 최대 {3:0.00}ms", TestInterval, n, n > 0 ? sum / n : 0, max);
        }
#endif

#if AUTOTEST
        // 맵을 바꿀 때 비디오 메모리가 언제 비워지는지 (sfield SystemMonitor.Trace true -> vramtrace)
        internal static volatile bool Trace; private static readonly List<KeyValuePair<long, string>> trace = new List<KeyValuePair<long, string>>();
        internal static void Mark(string name) { if (Trace) lock (trace) trace.Add(new KeyValuePair<long, string>(System.Diagnostics.Stopwatch.GetTimestamp(), "m " + name)); }
        internal static string TraceDump()
        {
            var sb = new System.Text.StringBuilder(); double f = System.Diagnostics.Stopwatch.Frequency / 1000.0; long zero = 0; float last = -9999; string held = null;
            lock (trace)
            {
                foreach (var kv in trace)
                {
                    bool mark = kv.Value[0] == 'm'; if (mark && (kv.Value == "m leave" || zero == 0)) { zero = kv.Key; sb.Append("\n   "); }
                    string at = ((kv.Key - zero) / f).ToString("F0") + "ms ";
                    if (mark) { if (held != null) { sb.Append(" ").Append(held); held = null; } sb.Append(" [").Append(kv.Value.Substring(2)).Append(" ").Append(at.Trim()).Append("]"); last = -9999; continue; }
                    float g = float.Parse(kv.Value.Split(' ')[2], System.Globalization.CultureInfo.InvariantCulture); if (Math.Abs(g - last) < 60) { held = at + g; continue; }
                    last = g; held = null; sb.Append(" ").Append(at).Append(g).Append(";");
                }
                trace.Clear();
            }
            return sb.ToString();
        }
#endif

        // 값은 1초마다 읽는다. 맵을 바꾼 직후에는 지난 맵이 올라와 있던 때의 값이 남아 있어 비어 있는 VRAM 을 3~4GB 적게 봤다.
        // Poke 로 곧바로 다시 읽게 하고, 값을 쓸 자리에서 WaitFresh 로 그 결과를 기다린다 (읽기 한 번 몇 ms, 못 기다리면 있던 값 그대로)
        private static readonly AutoResetEvent wake = new AutoResetEvent(false);
        private static volatile bool poked; private static int begun, done;
        internal static int Poke()
        {
            if (thread == null || !running) return 0;
            int want = Volatile.Read(ref begun) + 1; poked = true; wake.Set(); return want;
        }
        internal static bool WaitFresh(int want, int maxMs)
        {
            if (want == 0) return false;
            long end = System.Diagnostics.Stopwatch.GetTimestamp() + maxMs * System.Diagnostics.Stopwatch.Frequency / 1000;
            while (Volatile.Read(ref done) - want < 0)
            {
                if (System.Diagnostics.Stopwatch.GetTimestamp() > end) return false;
                Thread.Sleep(1);
            }
            return true;
        }

        internal static void Start()
        {
            if (running) return;
            running = true;
            thread = new Thread(Loop) { IsBackground = true, Name = "StutterFix.Monitor", Priority = ThreadPriority.BelowNormal };
            thread.Start();
        }

        internal static void Stop()
        {
            running = false;
            var t = thread;
            thread = null;
            if (t != null) { try { t.Join(2000); } catch { } }
        }

        private static void Loop()
        {
            var pdh = new Pdh();
            try
            {
                long pid = System.Diagnostics.Process.GetCurrentProcess().Id;
                string tag = "pid_" + pid + "_";
                ulong lastIdle = 0, lastKernel = 0, lastUser = 0, lastProc = 0;
                long lastTicks = 0;
                bool gpuOk = pdh.Open();

                while (running)
                {
                    // CPU
                    bool quick = poked; poked = false; int turn = Interlocked.Increment(ref begun);   // 재촉받은 읽기는 메모리만 (사용률은 1초 간격의 차이로 잰다)
                    ulong idle, kernel, user;
                    if (!quick && GetSystemTimes(out idle, out kernel, out user))
                    {
                        ulong di = idle - lastIdle, dk = kernel - lastKernel, du = user - lastUser;
                        if (lastKernel != 0 && dk + du > 0) CpuTotal = Clamp100(100.0 * (dk + du - di) / (dk + du));
                        lastIdle = idle; lastKernel = kernel; lastUser = user;
                    }
                    ulong c, e, pk, pu;
                    long now = DateTime.UtcNow.Ticks;
                    if (!quick && GetProcessTimes(GetCurrentProcess(), out c, out e, out pk, out pu))
                    {
                        ulong proc = pk + pu;
                        if (lastTicks != 0 && now > lastTicks)
                            CpuGame = Clamp100(100.0 * (proc - lastProc) / ((now - lastTicks) * (double)Environment.ProcessorCount));
                        lastProc = proc; lastTicks = now;
                    }

                    // RAM
                    var ms = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX)) };
                    if (GlobalMemoryStatusEx(ref ms)) { RamLoad = ms.dwMemoryLoad; RamTotalMB = ms.ullTotalPhys / 1048576f; }
                    var pmc = new PROCESS_MEMORY_COUNTERS { cb = (uint)Marshal.SizeOf(typeof(PROCESS_MEMORY_COUNTERS)) };
                    if (K32GetProcessMemoryInfo(GetCurrentProcess(), ref pmc, pmc.cb)) RamGameMB = pmc.WorkingSetSize.ToUInt64() / 1048576f;

                    // GPU / VRAM (PDH). 사용률은 두 번 읽은 차이라 첫 값은 버린다.
#if AUTOTEST
                    long testStart = System.Diagnostics.Stopwatch.GetTimestamp();
                    if (TestInterval != 0)
#endif
                    if (gpuOk && pdh.Collect())
                    {
                        if (!quick && EngineWanted && pdh.CollectEngine())
                        {
                            double total3d = 0, game3d = 0;
                            pdh.ForEach(pdh.Engine, (name, v) =>
                            {
                                if (name.IndexOf("engtype_3D", StringComparison.OrdinalIgnoreCase) < 0) return;
                                total3d += v;
                                if (name.StartsWith(tag, StringComparison.Ordinal)) game3d += v;
                            });
                            Gpu3D = Clamp100(total3d);
                            GpuGame = Clamp100(game3d);
                        }

                        double adapter = 0;
                        pdh.ForEach(pdh.AdapterDedicated, (name, v) => { if (v > adapter) adapter = v; });
                        VramUsedMB = (float)(adapter / 1048576.0);

                        double gded = 0, gsh = 0;
                        pdh.ForEach(pdh.ProcDedicated, (name, v) => { if (name.StartsWith(tag, StringComparison.Ordinal)) gded += v; });
                        pdh.ForEach(pdh.ProcShared, (name, v) => { if (name.StartsWith(tag, StringComparison.Ordinal)) gsh += v; });
                        VramGameMB = (float)(gded / 1048576.0);
                        SharedGameMB = (float)(gsh / 1048576.0);
                        GpuAvailable = true;
                    }
                    Volatile.Write(ref done, turn);

#if AUTOTEST
                    if (TestInterval != 0 && testN < TestCap) { testA[testN] = testStart; testB[testN] = System.Diagnostics.Stopwatch.GetTimestamp(); Volatile.Write(ref testN, testN + 1); }
                    if (TestInterval > 0) { Thread.Sleep(TestInterval); continue; }
#endif
#if AUTOTEST
                    if (Trace) { lock (trace) trace.Add(new KeyValuePair<long, string>(System.Diagnostics.Stopwatch.GetTimestamp(), "v " + VramUsedMB.ToString("F0") + " " + VramGameMB.ToString("F0"))); Thread.Sleep(5); continue; }
#endif
                    for (int i = 0; i < 10 && running; i++) if (wake.WaitOne(100)) break;
                }
            }
            catch { }
            finally { pdh.Close(); }
        }

        private static float Clamp100(double v) { return (float)Math.Max(0, Math.Min(100, v)); }

        // ── PDH (성능 카운터) ──────────────────────────────────────────
        internal class Pdh
        {
            private IntPtr query, engineQuery;
            internal IntPtr Engine, AdapterDedicated, ProcDedicated, ProcShared;
            private IntPtr buffer = IntPtr.Zero;
            private uint bufferSize;

            internal bool Open()
            {
                if (IntPtr.Size != 8) return false;   // 항목 구조를 64비트 기준으로 읽는다
                try
                {
                    if (PdhOpenQuery(null, IntPtr.Zero, out query) != 0) return false;
                    PdhAddEnglishCounter(query, @"\GPU Adapter Memory(*)\Dedicated Usage", IntPtr.Zero, out AdapterDedicated);
                    PdhAddEnglishCounter(query, @"\GPU Process Memory(*)\Dedicated Usage", IntPtr.Zero, out ProcDedicated);
                    PdhAddEnglishCounter(query, @"\GPU Process Memory(*)\Shared Usage", IntPtr.Zero, out ProcShared);
                    PdhCollectQueryData(query);
                    return ProcShared != IntPtr.Zero;
                }
                catch { return false; }   // pdh.dll 이 없거나 카운터가 없는 환경
            }

            internal bool Collect() { return query != IntPtr.Zero && PdhCollectQueryData(query) == 0; }
            // 사용률은 두 번 읽은 차이라 처음 연 직후 값은 버린다(다음 번부터 쓴다).
            internal bool CollectEngine()
            {
                if (engineQuery == IntPtr.Zero)
                {
                    if (PdhOpenQuery(null, IntPtr.Zero, out engineQuery) != 0) { engineQuery = IntPtr.Zero; return false; }
                    PdhAddEnglishCounter(engineQuery, @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out Engine);
                    PdhCollectQueryData(engineQuery);
                    return false;
                }
                return PdhCollectQueryData(engineQuery) == 0;
            }

            // 카운터의 인스턴스마다 (이름, 값)을 넘긴다
            internal void ForEach(IntPtr counter, Action<string, double> each)
            {
                if (counter == IntPtr.Zero) return;
                uint size = 0, count;
                int r = PdhGetFormattedCounterArray(counter, PDH_FMT_DOUBLE | PDH_FMT_NOCAP100, ref size, out count, IntPtr.Zero);
                if (r != PDH_MORE_DATA || size == 0) return;
                if (size > bufferSize)
                {
                    if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
                    bufferSize = size * 2;
                    buffer = Marshal.AllocHGlobal((int)bufferSize);
                }
                size = bufferSize;
                if (PdhGetFormattedCounterArray(counter, PDH_FMT_DOUBLE | PDH_FMT_NOCAP100, ref size, out count, buffer) != 0) return;
                // PDH_FMT_COUNTERVALUE_ITEM_W (64비트): 이름 포인터 8 + 상태 4 + 채움 4 + double 8 = 24 바이트
                for (int i = 0; i < count; i++)
                {
                    IntPtr item = new IntPtr(buffer.ToInt64() + i * 24L);
                    uint status = (uint)Marshal.ReadInt32(item, 8);
                    if (status != 0 && status != 1) continue;   // PDH_CSTATUS_VALID_DATA / NEW_DATA
                    string name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(item, 0)) ?? "";
                    double v = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(item, 16));
                    each(name, v);
                }
            }

            internal void Close()
            {
                try { if (query != IntPtr.Zero) PdhCloseQuery(query); } catch { }
                try { if (engineQuery != IntPtr.Zero) PdhCloseQuery(engineQuery); } catch { }
                query = engineQuery = IntPtr.Zero; Engine = IntPtr.Zero;
                if (buffer != IntPtr.Zero) { Marshal.FreeHGlobal(buffer); buffer = IntPtr.Zero; bufferSize = 0; }
            }
        }

        private const uint PDH_FMT_DOUBLE = 0x00000200, PDH_FMT_NOCAP100 = 0x00008000;
        private const int PDH_MORE_DATA = unchecked((int)0x800007D2);

        [DllImport("pdh.dll", EntryPoint = "PdhOpenQueryW", CharSet = CharSet.Unicode)]
        private static extern int PdhOpenQuery(string dataSource, IntPtr userData, out IntPtr query);
        [DllImport("pdh.dll", EntryPoint = "PdhAddEnglishCounterW", CharSet = CharSet.Unicode)]
        private static extern int PdhAddEnglishCounter(IntPtr query, string path, IntPtr userData, out IntPtr counter);
        [DllImport("pdh.dll")]
        private static extern int PdhCollectQueryData(IntPtr query);
        [DllImport("pdh.dll", EntryPoint = "PdhGetFormattedCounterArrayW", CharSet = CharSet.Unicode)]
        private static extern int PdhGetFormattedCounterArray(IntPtr counter, uint format, ref uint bufferSize, out uint itemCount, IntPtr itemBuffer);
        [DllImport("pdh.dll")]
        private static extern int PdhCloseQuery(IntPtr query);

        [DllImport("kernel32.dll")]
        private static extern bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);
        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll")]
        private static extern bool GetProcessTimes(IntPtr process, out ulong creation, out ulong exit, out ulong kernel, out ulong user);

        [StructLayout(LayoutKind.Sequential)]
        private struct MEMORYSTATUSEX
        {
            public uint dwLength, dwMemoryLoad;
            public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
        }
        [DllImport("kernel32.dll")]
        private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX status);

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_MEMORY_COUNTERS
        {
            public uint cb, PageFaultCount;
            public UIntPtr PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage,
                QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage;
        }
        [DllImport("kernel32.dll")]
        private static extern bool K32GetProcessMemoryInfo(IntPtr process, ref PROCESS_MEMORY_COUNTERS counters, uint size);
    }
}
