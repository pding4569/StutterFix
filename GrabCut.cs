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

        private static bool want;
        internal static void SetEnabled(bool on) { want = on; if (SfNative.Available) SetMode(on ? 3 : 0); }   // 네이티브를 꺼내기 전(처음 설정 적용)이면 Ready 가 켠다
        internal static void Ready() { SetEnabled(want); }

        // 자리 계산은 그리기 나누기(GrabSplit)의 고리에서 하므로 그쪽이 연결되지 않으면 아무 일도 하지 않는다(화면 전체를 복사한다)
        internal static void SetMode(int mode)
        {
            if (mode != 0 && !asked) { if (EngineRead.Module == 0 || !GrabSplit.Hook()) return; asked = true; GL.IssuePluginEvent(sf_grab_event(EngineRead.Module), 0); }   // 연결은 렌더 스레드에서
            if (asked) { if (mode != 0) GrabSplit.Hook(); State = sf_grab_mode(mode); }
        }
        internal static void Shutdown() { if (asked) sf_grab_mode(0); }

#if AUTOTEST
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern void sf_grab_status([Out] long[] r, int clear);
        private static readonly long[] R = new long[17]; private static int frame0;
        internal static string Command(string arg)
        {
            var a = arg.Trim(); int mode = a == "off" ? 0 : a == "count" ? 1 : a == "skip" ? 2 : a == "on" ? 3 : a == "check" ? 4 : a == "wrong" ? 5 : -1; if (mode >= 0) { SetMode(mode); modeNow = mode; } if (!asked) return "연결 안 됨";
            State = sf_grab_mode(modeNow); sf_grab_status(R, 1); double f = Math.Max(1, Time.frameCount - frame0); frame0 = Time.frameCount; double n = Math.Max(1, R[0]);
            return "연결 " + State + " 방식 " + modeNow + " | 프레임마다 복사 " + (R[0] / f).ToString("0.0") + "번, 남은 픽셀 " + (100.0 * R[2] / Math.Max(1, R[1])).ToString("0.0") + "% | 쓰는 물체 없음 " + (R[3] / f).ToString("0.0") + " 화면 전체 " + (R[4] / f).ToString("0.0")
                + " | 목록 " + R[5] + " 이름 있음 " + R[6] + " 쓰는 물체 " + (R[10] / f).ToString("0.0") + " 스프라이트 아님 " + R[7] + " 모르는 셰이더 " + R[8] + " 수 안 맞음 " + R[9] + " (" + R[13] + "/" + R[14] + ") 그려서 옮긴 목록 " + R[11] + " 자리 없는 복사 " + R[12] + " 합친 읽기 " + R[15] + " 일부만 읽음 " + R[16] + Trail();
        }
        private static int modeNow;
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern int sf_grab_trail([Out] int[] r, int clear);
        private static string Trail() { var t = new int[512]; int n = sf_grab_trail(t, 1); var s = new System.Text.StringBuilder(" | 넘김/복사"); for (int i = 0; i < n && i < 40; i++) s.Append(' ').Append(t[i * 2]).Append('/').Append(t[i * 2 + 1]); return s.ToString(); }
#endif
    }
}
