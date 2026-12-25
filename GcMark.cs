using System;
using System.Runtime.InteropServices;

namespace StutterFix
{
    // GC 쓰기 장벽: 이미 "바뀜"으로 표시된 쪽에는 잠금 명령을 다시 쓰지 않는다 (2026-12-25). 설명과 안전 근거는 native/sfnative/gcmark.cpp.
    // 표의 내용은 원래와 언제나 같다. mono 코드가 확인한 것과 한 바이트라도 다르면 아무것도 바꾸지 않는다.
    internal static class GcMark
    {
        [DllImport("sfnative")] private static extern int sf_gcmark(int on);
        internal static bool Active; internal static int Last = int.MinValue; private static bool want;
        internal static void SetEnabled(bool on)
        {
            want = on; if (on == Active || !SfNative.Available) return;   // 네이티브를 꺼내기 전(처음 설정 적용)이면 Ready 가 켠다
            try { Last = sf_gcmark(on ? 1 : 0); }
            catch (Exception ex) { Last = -100; Lg.I("[GC 표시] 쓰지 않음: " + ex.Message); return; }
            if (Last >= 0) Active = on;
            Lg.I("[GC 표시] 이미 표시된 쪽 다시 쓰지 않기 " + (Last >= 0 ? (on ? "켬" : "끔") : "안 함(" + Last + ")"));
        }
        internal static void Ready() { SetEnabled(want); }
        internal static void Shutdown() { SetEnabled(false); }

#if AUTOTEST
        private sealed class Node { public int Id, Check; public Node Next; public object Pad; }
        // gcmark stress <초>: 스레드 5개가 오래된 물체에 새 물체를 끼우는 동안 증분 GC 를 계속 돌리고, 끼운 물체가 살아 있는지 번호로 본다.
        // 장벽이 빠지면 GC 가 새 물체를 못 보고 치워 번호가 달라진다(대조: gcmark broken 뒤에 돌리면 반드시 달라지거나 죽어야 한다).
        internal static string Stress(int seconds)
        {
            const int threads = 5, n = 30000; long stores = 0, checks = 0, bad = 0; string first = ""; bool stop = false; var ts = new System.Threading.Thread[threads];
            var ready = new System.Threading.CountdownEvent(threads);
            for (int t = 0; t < threads; t++)
            {
                int me = t;
                ts[t] = new System.Threading.Thread(() =>
                {
                    var old = new Node[n]; var want = new int[n]; for (int i = 0; i < n; i++) old[i] = new Node { Id = i, Check = ~i };
                    ready.Signal(); uint r = (uint)(me * 7919 + 1); int id = me << 26; long st = 0, ck = 0;
                    try
                    {
                        while (!System.Threading.Volatile.Read(ref stop))
                        {
                            for (int k = 0; k < 512; k++)
                            {
                                r = r * 1664525u + 1013904223u; int i = (int)((r >> 8) % n); id++;
                                Put(old, i, id); want[i] = id; st++;
                                r = r * 1664525u + 1013904223u; int j = (int)((r >> 8) % n); if (want[j] == 0) continue;
                                var x = old[j].Next; var y = x?.Next; ck++;
                                if (x == null || x.Id != want[j] || x.Check != ~want[j] || y == null || y.Id != want[j] || y.Check != want[j] * 3)
                                { if (System.Threading.Interlocked.Increment(ref bad) == 1) first = "원래 " + want[j] + " 지금 " + (x == null ? "없음" : x.Id + "/" + (y == null ? "없음" : y.Id.ToString())); want[j] = 0; }
                            }
                        }
                    }
                    catch (Exception ex) { System.Threading.Interlocked.Increment(ref bad); first += " 예외 " + ex.GetType().Name; }
                    System.Threading.Interlocked.Add(ref stores, st); System.Threading.Interlocked.Add(ref checks, ck);
                }) { IsBackground = true };
                ts[t].Start();
            }
            ready.Wait(); GC.Collect(); int g0 = GC.CollectionCount(0); var mode = UnityEngine.Scripting.GarbageCollector.GCMode; UnityEngine.Scripting.GarbageCollector.GCMode = UnityEngine.Scripting.GarbageCollector.Mode.Enabled;
            var w = System.Diagnostics.Stopwatch.StartNew(); long steps = 0;
            while (w.Elapsed.TotalSeconds < seconds) { UnityEngine.Scripting.GarbageCollector.CollectIncremental(2000000UL); steps++; System.Threading.Thread.Sleep(0); }
            System.Threading.Volatile.Write(ref stop, true); foreach (var t in ts) t.Join(); UnityEngine.Scripting.GarbageCollector.GCMode = mode;
            return (Active ? "켬" : "끔") + " 저장 " + stores + " 대조 " + checks + " 다름 " + bad + " | GC " + (GC.CollectionCount(0) - g0) + "번, 나눠 치우기 " + steps + "번, 증분 " + UnityEngine.Scripting.GarbageCollector.isIncremental + (first == "" ? "" : " | 처음: " + first);
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static void Put(Node[] old, int i, int id)
        {
            var b = new Node { Id = id, Check = id * 3, Pad = new byte[40] }; var a = new Node { Id = id, Check = ~id }; old[i].Next = a; a.Next = b;   // 이미 매달린 뒤에 다시 매단다
        }
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandleW(string name);
        [DllImport("kernel32.dll")] private static extern bool VirtualProtect(IntPtr a, UIntPtr n, uint p, out uint old);
        // (대조군) 표시를 아예 안 하게 망가뜨린다. 되돌리지 않으므로 이 판은 여기서 끝낸다
        internal static string Break()
        {
            if (Active) SetEnabled(false); var a = (IntPtr)(GetModuleHandleW("mono-2.0-bdwgc.dll").ToInt64() + 0x4D6410);
            if (Marshal.ReadByte(a) != 0x41 || Marshal.ReadByte(a, 1) != 0x0F) return "자리 다름";
            VirtualProtect(a, (UIntPtr)8, 0x40, out _); Marshal.WriteByte(a, 0xC3); return "장벽을 일부러 망가뜨림";
        }
        private sealed class Cell { public object A, B, C, D; }
        // gcmark bench: 참조 저장 하나의 시간. 스레드마다 자기 물체 4만 개에 번갈아 쓴다(이미 표시된 쪽)
        internal static string Bench(int threads)
        {
            const int n = 40000, rounds = 60; var done = new double[threads]; var go = new System.Threading.ManualResetEvent(false); var ts = new System.Threading.Thread[threads];
            for (int t = 0; t < threads; t++)
            {
                int me = t;
                ts[t] = new System.Threading.Thread(() =>
                {
                    var cells = new Cell[n]; for (int i = 0; i < n; i++) cells[i] = new Cell();
                    object x = cells[0], y = cells[1]; go.WaitOne(); long a = System.Diagnostics.Stopwatch.GetTimestamp();
                    for (int r = 0; r < rounds; r++) { var o = (r & 1) == 0 ? x : y; for (int i = 0; i < cells.Length; i++) { var c = cells[i]; c.A = o; c.B = o; c.C = o; c.D = o; } }
                    done[me] = (System.Diagnostics.Stopwatch.GetTimestamp() - a) * 1e9 / System.Diagnostics.Stopwatch.Frequency / ((double)n * rounds * 4);
                }) { IsBackground = true };
                ts[t].Start();
            }
            System.Threading.Thread.Sleep(300); go.Set(); foreach (var t in ts) t.Join();
            double s = 0; foreach (var d in done) s += d; return "스레드 " + threads + "개: 저장 하나 " + (s / threads).ToString("F2") + "ns (" + (Active ? "켬" : "끔") + ")";
        }
#endif
    }
}
