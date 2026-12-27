using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using UnityEngine.LowLevel;

namespace StutterFix
{
    // 움직인 렌더러의 행렬·상자 계산을 LateUpdate 바로 뒤에 다른 코어로 맡겨, 메인 스레드가 나중에 기다리지 않게 한다(native/sfnative/earlybounds.cpp).
    // 플레이어 루프에는 네이티브 함수 주소를 바로 넣는다(C# 호출 없음). 엔진 판이 다르거나 넣지 못하면 원래대로 둔다.
    internal static class EarlyBounds
    {
        internal static bool Enabled; internal static int State; private static bool inLoop; private sealed class EarlyBoundsStep { }
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern int sf_early_bounds(long module, int how);
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern IntPtr sf_early_entry();
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern unsafe void sf_early_status(long* to, int clear);

        internal static void Mode(int how)
        {
            Enabled = how != 0; if (!SfNative.Available || EngineRead.Module == 0 || how == 0 && State <= 0) { if (how == 0) Loop(false); return; }
            if (how == 0) { Loop(false); State = sf_early_bounds(EngineRead.Module, 0); return; }
            State = sf_early_bounds(EngineRead.Module, how); if (State < 0) { Loop(false); Lg.I("[고정 비용] 렌더러 상자 앞당기기는 안 씀: " + State); return; }
            if (!Loop(true)) { sf_early_bounds(EngineRead.Module, 0); State = -50; Lg.I("[고정 비용] 렌더러 상자 앞당기기는 안 씀: 플레이어 루프에 넣지 못함"); }
        }
        internal static void Shutdown() { if (Enabled || State > 0) Mode(0); }

        // 맡기는 자리: PostLateUpdate 앞쪽의 우리 단계(화면 밖 타일, 배경 카메라) 바로 뒤. 전에는 PreLateUpdate 맨 끝이라, 맡기자마자 다음 단계인 타일 숨기기가
        // 카메라 위치를 읽느라 맡긴 일이 다 끝날 때까지 기다렸다(DD 281초 241us, scam 140초 102us, 2026-12-28). 두 단계는 늘 맨 앞에 끼어들므로 나중에 붙어도 이 뒤가 된다
        internal static bool AfterOurs = true;
        private static bool Loop(bool on)
        {
            if (on == inLoop) return true; var root = PlayerLoop.GetCurrentPlayerLoop(); var subs = root.subSystemList; bool put = false; if (subs == null) return false;
            for (int i = 0; i < subs.Length; i++)
            {
                bool late = subs[i].type == typeof(UnityEngine.PlayerLoop.PostLateUpdate); if (!late && subs[i].type != typeof(UnityEngine.PlayerLoop.PreLateUpdate)) continue; var list = new List<PlayerLoopSystem>(subs[i].subSystemList ?? new PlayerLoopSystem[0]); list.RemoveAll(s => s.type == typeof(EarlyBoundsStep));
                if (on && late == AfterOurs) { int at = late ? 0 : list.Count; while (late && at < list.Count && list[at].type != null && list[at].type.Assembly == typeof(EarlyBounds).Assembly) at++; list.Insert(at, new PlayerLoopSystem { type = typeof(EarlyBoundsStep), updateFunction = sf_early_entry() }); put = true; } subs[i].subSystemList = list.ToArray();
            }
            if (on && !put) return false; root.subSystemList = subs; PlayerLoop.SetPlayerLoop(root); inLoop = on; return true;
        }

        internal static unsafe string Text(bool clear)
        {
            if (!SfNative.Available) return "-"; long* o = stackalloc long[9]; sf_early_status(o, clear ? 1 : 0); double us = 1e6 / System.Diagnostics.Stopwatch.Frequency; long n = Math.Max(1, o[1]);
            return "상태 " + State + " 루프 " + inLoop + " 프레임 " + o[0] + " 맡김 " + o[1] + " | 제자리에서 끝냄 " + o[2] + " 먼저 끝냄 " + o[3] + " | 맡기기 " + (o[4] * us / n).ToString("F1") + "us 겹친 시간 " + (o[8] * us / n).ToString("F1") + "us 마무리 " + (o[5] * us / n).ToString("F1") + "us | 대조 " + o[6] + " 다름 " + o[7];
        }
    }
}
