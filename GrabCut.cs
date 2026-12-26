using System;
using System.Runtime.InteropServices;
using UnityEngine;

namespace StutterFix
{
    // 혼합 모드 장식이 화면을 읽을 때 화면 전체 대신 필요한 자리만 복사하기. 설명과 안전 근거는 native/sfnative/grabcut.cpp
    internal static class GrabCut
    {
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern IntPtr sf_grab_event(long module);
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern int sf_grab_mode(int mode);
        private static bool asked;
        internal static int State;

        internal static void SetMode(int mode)
        {
            if (mode != 0 && !asked) { if (EngineRead.Module == 0) return; asked = true; GL.IssuePluginEvent(sf_grab_event(EngineRead.Module), 0); }   // 연결은 렌더 스레드에서
            if (asked) State = sf_grab_mode(mode);
        }

#if AUTOTEST
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern void sf_grab_status([Out] long[] r, int clear);
        private static readonly long[] R = new long[16]; private static int frame0;
        internal static string Command(string arg)
        {
            var a = arg.Trim(); int mode = a == "off" ? 0 : a == "count" ? 1 : a == "skip" ? 2 : -1; if (mode >= 0) SetMode(mode); if (!asked) return "연결 안 됨";
            State = sf_grab_mode(mode >= 0 ? mode : modeNow); if (mode >= 0) modeNow = mode;
            sf_grab_status(R, 1); double f = Math.Max(1, Time.frameCount - frame0); frame0 = Time.frameCount; double screen = Math.Max(1.0, (double)Screen.width * Screen.height);
            return "연결 " + State + " 방식 " + modeNow + " | 프레임마다 복사 " + (R[0] / f).ToString("0.0") + "번, 화면 " + (R[1] / f / screen).ToString("0.00") + "장, 안 함 " + (R[2] / f).ToString("0.0") + " | 코드 " + R[3].ToString("X16");
        }
        private static int modeNow;
#endif
    }
}
