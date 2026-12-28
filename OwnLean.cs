using System.Diagnostics;

namespace StutterFix
{
    // 이 모드 자신의 매 프레임 관리 일 줄이기 (2026-12-29).
    // 88개 구간 기록(편집기 재생): 가벼운 구간 프레임 960us 가운데 상태만 살피는 우리 일이 약 70us 였다.
    // 설정·창·스레드 순위처럼 상태만 살피는 일은 곡 중 4ms 에 한 번이면 된다: 250 FPS 로 플레이하는 사람에게는 원래 그 간격이다.
    // 프레임마다 결과가 달라지는 일(효과 나누기, 그리기 전 확인, 프레임 시간 재기)은 여기에 넣지 않는다.
    internal static class Own
    {
        internal static bool Lean = true;   // 끄는 것은 시험용: 이번에 줄인 것 모두(관리 일 간격, 카메라 바로 읽기, 신호 보내기)
        internal static long Full, Rested;
        private static long at; private static bool play; private static readonly long Gap = Stopwatch.Frequency / 250;
        internal static bool Due()
        {
            bool p = Hitch.Playing;
            if (Lean && p && play && !SettingsWindow.Open) { long now = Stopwatch.GetTimestamp(); if (now - at < Gap) { Rested++; return false; } at = now; Full++; return true; }
            play = p; at = 0; Full++; return true;
        }
        internal static string State() { return (Lean ? "켬" : "끔") + ", 다 돈 프레임 " + Full + ", 쉰 프레임 " + Rested; }
    }
}
