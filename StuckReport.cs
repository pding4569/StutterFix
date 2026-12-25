using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using UnityEngine;

namespace StutterFix
{
    // 멈춤 기록 (2026-12-25): 한 프레임이 40초 넘게 끝나지 않으면 모든 스레드가 지금 어디에 있는지 로그에 남긴다(실행마다 두 번까지).
    // Exit 를 여는 중에 게임이 한 번 영원히 멈췄는데(약 1,500판에 한 번) 어느 스레드가 무엇을 기다렸는지 알 길이 없었다.
    // 평소 비용: 프레임마다 변수 하나, 5초마다 한 번 깨는 스레드 하나. 창이 뒤에 있을 때는 보지 않는다(게임이 스스로 쉬는 것일 수 있다).
    internal static unsafe class StuckReport
    {
        [DllImport("sfnative")] private static extern int sf_threads_where(ulong* o, int cap, uint first, int depth);
        [DllImport("sfnative", CharSet = CharSet.Unicode)] private static extern int sf_where_name(ulong pc, char* name, int cap, out ulong offset);
        [DllImport("mono-2.0-bdwgc.dll")] private static extern IntPtr mono_pmip(IntPtr ip);
        [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
        private const int EverySec = 5, StuckSec = 40, MaxReports = 2, Depth = 26;
        private static volatile int beat; private static uint main; private static volatile bool stop = true; private static int reports; private static Thread thread;

        internal static void Beat() { beat++; Focus = Application.isFocused; }
        internal static void Start()
        {
            main = GetCurrentThreadId(); if (!stop || !SfNative.Available) return;
            stop = false; thread = new Thread(Loop) { IsBackground = true, Name = "StutterFix 멈춤 기록" }; thread.Start();
        }
        internal static void Stop() { stop = true; try { thread?.Interrupt(); } catch { } thread = null; }

        private static void Loop()
        {
            int seen = beat, still = 0; bool told = false;
            try
            {
                while (!stop && reports < MaxReports)
                {
                    Thread.Sleep(EverySec * 1000); int now = beat; if (now != seen || !Focus) { if (told) { told = false; Lg.W("[멈춤 기록] 다시 움직임"); } seen = now; still = 0; continue; }
                    if ((still += EverySec) < StuckSec || told) continue;
                    told = true; reports++; try { Lg.W("[멈춤 기록] " + still + "초 넘게 같은 프레임" + Text()); } catch (Exception e) { Lg.W("[멈춤 기록] 읽지 못함: " + e.Message); }
                }
            }
            catch (ThreadInterruptedException) { }
        }
        internal static volatile bool Focus = true;   // 마지막으로 끝난 프레임에 창이 앞에 있었나

        internal static string Text()
        {
            const int Cap = 65536; IntPtr mem = Marshal.AllocHGlobal(Cap * 8);
            try
            {
                var o = (ulong*)mem; int n = sf_threads_where(o, Cap, main, Depth); var names = new Dictionary<ulong, string>(); var same = new Dictionary<string, int>(); var order = new List<string>(); string mainText = null;
                for (int i = 0; i + 2 <= n;)
                {
                    uint tid = (uint)o[i]; int k = (int)o[i + 1]; var sb = new StringBuilder(); for (int j = 0; j < k; j++) { if (j > 0) sb.Append(" < "); sb.Append(Name(o[i + 2 + j], names)); }
                    string s = sb.ToString(); i += 2 + k; if (tid == main && mainText == null) { mainText = s; continue; }
                    int c; if (same.TryGetValue(s, out c)) same[s] = c + 1; else { same[s] = 1; order.Add(s); }
                }
                var all = new StringBuilder("\n  메인: ").Append(mainText); foreach (var s in order) all.Append("\n  스레드 ").Append(same[s]).Append("개: ").Append(s);
                return all.ToString();
            }
            finally { Marshal.FreeHGlobal(mem); }
        }
        private static string Name(ulong pc, Dictionary<ulong, string> names)
        {
            string s; if (names.TryGetValue(pc, out s)) return s;
            char* c = stackalloc char[128]; ulong at;
            if (sf_where_name(pc, c, 128, out at) > 0) { s = new string(c); if (s.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) s = s.Substring(0, s.Length - 4); s += "+" + at.ToString("x"); }
            else { try { IntPtr p = mono_pmip((IntPtr)(long)pc); s = p == IntPtr.Zero ? null : Marshal.PtrToStringAnsi(p); } catch { s = null; } s = s == null ? "?" + pc.ToString("x") : Short(s); }
            return names[pc] = s;
        }
        // " StutterFix.ImagePrefetch:LoadImageCore (..) [{0x..} + 0x12]  (0x.. 0x..) [0x.. - Unity Child Domain]" -> 이름만
        private static string Short(string s) { s = s.Trim(); int a = s.IndexOf(" (", StringComparison.Ordinal); if (s.StartsWith("(wrapper", StringComparison.Ordinal)) { int b = s.IndexOf(") ", StringComparison.Ordinal); if (b > 0) { s = s.Substring(b + 2); a = s.IndexOf(" (", StringComparison.Ordinal); } } return a > 0 ? s.Substring(0, a) : s; }
    }
}
