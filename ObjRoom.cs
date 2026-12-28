using System;
using System.Runtime.InteropServices;

namespace StutterFix
{
    // 엔진의 물체 표가 곡 중에 다시 만들어지지 않게 미리 넓힌다 (2026-12-28, 자세한 것은 objroom.cpp).
    internal static class ObjRoom
    {
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern int sf_object_room(IntPtr module, int want, [Out] long[] info);
        internal static bool Enabled = true;
        private static readonly long[] info = new long[5]; private static int code; private static string last = "아직";

        // 맵을 연 뒤와 재생 준비 끝에. 곡 한 판이 새로 만드는 물체 수는 지금 있는 수의 일부다
        internal static void Check(string when) { if (Enabled) Look(when, -1); }
        internal static string Look(string when, int want)
        {
            try
            {
                if (!SfNative.Ready || EngineRead.Module == 0 || code < 0) return "안 씀 " + code + ", " + last;
                code = sf_object_room((IntPtr)EngineRead.Module, 0, info); if (code < 0) { Lg.I("[물체 표] 안 씀: " + code); return "안 씀 " + code; }
                if (want < 0) want = (int)Math.Min(250000, Math.Max(60000, info[1] / 3));
                if (want > 0 && info[2] < want) code = sf_object_room((IntPtr)EngineRead.Module, want, info);
                last = when + ": 칸 " + info[0] + ", 물체 " + info[1] + ", 빈칸 " + info[2] + (code == 1 ? " -> " + info[3] + ", " + (info[4] / 1000.0).ToString("F1") + "ms" : "");
                if (code == 1) Lg.I("[물체 표] 미리 넓힘 " + last); return last;
            }
            catch (Exception x) { code = -100; Lg.I("[물체 표] 안 씀: " + x.GetType().Name); return "오류"; }
        }
    }
}
