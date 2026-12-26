using System;
using System.Runtime.InteropServices;
using UnityEngine;

namespace StutterFix
{
    // 내용이 같은 재질끼리 다시 묶어 그리기. 설명과 안전 근거는 native/sfnative/drawjoin.cpp
    internal static class DrawJoin
    {
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern int sf_join_hook(long module, int on);
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern void sf_join_mode(int mode);
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern void sf_join_status([Out] long[] r, int clear);
        internal static int Code = int.MinValue; internal static bool Hooked { get { return Code == 0; } }
        private static readonly long[] R = new long[16];

        // 제품: 곡 안팎에 상관없이 켜 두고, 묶이는 것이 적으면 네이티브가 스스로 쉰다
        private static bool want;
        internal static void SetEnabled(bool on) { want = on; if (SfNative.Available) SetMode(on ? 3 : 0); }   // 네이티브를 꺼내기 전(처음 설정 적용)이면 Ready 가 켠다
        internal static void Ready() { SetEnabled(want); }

        internal static void SetMode(int mode)
        {
            if (mode != 0 && Code == int.MinValue)
            {
                if (!SfNative.Available || EngineRead.Module == 0) return;
                try { Code = sf_join_hook(EngineRead.Module, 1); } catch (Exception ex) { Code = -100; Lg.I("[재질 묶기] 쓰지 않음: " + ex.Message); }
                Lg.I("[재질 묶기] 준비 " + Code);
            }
            if (Hooked) sf_join_mode(mode);
        }
        internal static void Shutdown() { if (Hooked) { sf_join_mode(0); sf_join_hook(0, 0); Code = int.MinValue; } }

#if AUTOTEST
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern int sf_join_trace(int on, [Out] long[] r, int max);
        private static int frame0; private static readonly System.Collections.Generic.List<string> marks = new System.Collections.Generic.List<string>(8192); private static bool tracing;
        private static void Mark(string what) { if (tracing && marks.Count < 8000) marks.Add(System.Diagnostics.Stopwatch.GetTimestamp() + "," + Time.frameCount + "," + what); }
        private static readonly Camera.CameraCallback PreCull = c => Mark("precull " + c.name), PreRender = c => Mark("prerender " + c.name), PostRender = c => Mark("postrender " + c.name);
        internal static void Tick() { if (tracing) Mark("update"); }
        [DllImport("kernel32.dll")] private static extern bool QueryPerformanceCounter(out long t); [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
        private static string Trace(bool on, string file)
        {
            if (on) { SetMode(DrawJoinMode); if (!Hooked) { SetMode(1); SetMode(0); } marks.Clear(); tracing = true; Camera.onPreCull += PreCull; Camera.onPreRender += PreRender; Camera.onPostRender += PostRender; sf_join_trace(1, null, 0); return "시간표 시작"; }
            var r = new long[8192 * 6]; int n = sf_join_trace(0, r, 8192); tracing = false; Camera.onPreCull -= PreCull; Camera.onPreRender -= PreRender; Camera.onPostRender -= PostRender;
            long q; QueryPerformanceCounter(out q); long sw = System.Diagnostics.Stopwatch.GetTimestamp();
            using (var w = new System.IO.StreamWriter(System.IO.Path.Combine(Main.Entry.Path, "drawjoin-trace-" + file + ".csv")))
            {
                w.WriteLine("shift," + (q - sw) + "," + System.Diagnostics.Stopwatch.Frequency + "," + GetCurrentThreadId()); foreach (var m in marks) w.WriteLine("mark," + m);
                for (int i = 0; i < n; i++) w.WriteLine("job," + r[i * 6] + "," + r[i * 6 + 1] + "," + r[i * 6 + 2] + "," + r[i * 6 + 3] + "," + r[i * 6 + 4] + "," + r[i * 6 + 5]);
            }
            return "시간표 작업 " + n + " 표시 " + marks.Count;
        }
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern void sf_join_math(int kind);
        private static int DrawJoinMode;
        internal static string Command(string arg)
        {
            var a = arg.Trim();
            if (a == "count") { SetMode(1); if (Hooked) sf_join_status(R, 1); frame0 = Time.frameCount; return "세기 시작 코드 " + Code + " 방식 " + SystemInfo.renderingThreadingMode; }
            if (a == "trace on") return Trace(true, null); if (a.StartsWith("trace end")) return Trace(false, a.Substring(9).Trim());
            if (a.StartsWith("math ")) { sf_join_math(int.Parse(a.Substring(5))); return "계산 " + a.Substring(5); }
            if (a == "on" || a == "onfull") { DrawJoinMode = a == "on" ? 3 : 4; SetMode(DrawJoinMode); if (Hooked) sf_join_status(R, 1); frame0 = Time.frameCount; return "켬 코드 " + Code; }
            if (a == "off") { DrawJoinMode = 0; SetMode(0); return "끔"; }
            if (!Hooked) return "연결 안 됨 " + Code;
            sf_join_status(R, 1); var f = Math.Max(1, Time.frameCount - frame0); frame0 = Time.frameCount; Func<int, string> v = i => (R[i] / (double)f).ToString("0.0");
            return "프레임 " + f + " 그리기 " + v(10) + " 작업 " + v(9) + " | 앞과 이미 같음 " + v(1) + " · 패스 다름 " + v(2) + " · 종류 다름 " + v(3) + " · 그림 다름 " + v(4) + " · 셰이더 " + v(5) + " · 구성 " + v(6) + " · 값 다름 " + v(7)
                + " · 묶을 수 있음 " + v(8) + " | 스프라이트 " + v(12) + " 쉰 작업 " + v(13) + " | " + (R[11] * 1e6 / System.Diagnostics.Stopwatch.Frequency / f).ToString("0.0") + "us";
        }
#endif
    }
}
