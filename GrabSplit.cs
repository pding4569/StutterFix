using System;
using System.Runtime.InteropServices;
using UnityEngine;

namespace StutterFix
{
    // 화면을 읽는 패스(혼합 모드 장식)가 있는 그리기 목록도 여러 작업으로 나누기. 설명과 안전 근거는 native/sfnative/grabsplit.cpp
    internal static class GrabSplit
    {
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern int sf_split_hook(long module, int on);
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern void sf_split_mode(int mode);
        internal static int Code = int.MinValue; internal static bool Hooked { get { return Code == 0; } }

        private static bool want;
        internal static void SetEnabled(bool on) { want = on; if (SfNative.Available) SetMode(on ? 2 : 0); }   // 네이티브를 꺼내기 전(처음 설정 적용)이면 Ready 가 켠다
        internal static void Ready() { SetEnabled(want); }

        // 메인 스레드에서만 부른다(고치는 코드가 메인 스레드만 지나가는 곳이라 겹치지 않는다)
        internal static void SetMode(int mode)
        {
            if (mode != 0) Hook();
            if (Hooked) sf_split_mode(mode);
        }
        internal static bool Hook()
        {
            if (Code == int.MinValue && EngineRead.Module != 0)
            {
                try { Code = sf_split_hook(EngineRead.Module, 1); } catch (Exception ex) { Code = -100; Lg.I("[그리기 나누기] 쓰지 않음: " + ex.Message); }
                Lg.I("[그리기 나누기] 준비 " + Code);
            }
            return Hooked;
        }
        internal static void Shutdown() { if (Hooked) { sf_split_mode(0); sf_split_hook(0, 0); Code = int.MinValue; } }

#if AUTOTEST
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern void sf_split_status([Out] long[] r, int clear);
        private static readonly long[] R = new long[16]; private static int frame0;
        internal static string Command(string arg)
        {
            var a = arg.Trim(); int mode = a == "on" ? 2 : a == "count" ? 1 : a == "off" ? 0 : -1;
            if (mode >= 0) SetMode(mode);
            if (!Hooked) return "연결 안 됨 " + Code;
            sf_split_status(R, 1); int f = Math.Max(1, Time.frameCount - frame0); frame0 = Time.frameCount; double lists = Math.Max(1, R[0]);
            return (mode >= 0 ? "방식 " + mode + " | 앞 구간: " : "") + "프레임 " + f + " 화면 읽기 있는 목록 " + R[0] + " = 나눔 " + R[1] + " 이름 있음 " + R[2] + " 추가 노드 " + R[3] + " 짧음 " + R[4]
                + " | 목록마다 항목 " + (R[6] / lists).ToString("0") + " | 작업 " + R[5] + " 자리 없음 " + R[7] + " 그림 넣음 " + R[8] + " 다르게 나뉨 " + R[9];
        }
#endif
    }
}
