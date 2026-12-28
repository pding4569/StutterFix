using System;
using Unity.Jobs.LowLevel.Unsafe;

namespace StutterFix
{
    // 곡 중에는 엔진 작업 스레드를 줄인다 (2026-12-28).
    // 유니티는 코어 수 - 1 개의 작업 스레드를 둔다. 곡 중에는 메인·렌더·드라이버 스레드도 쉬지 않고 돌아 코어가 적은 PC 에서는 서로 자리를 뺏고,
    // 이 게임의 엔진 작업은 대부분 수십 개짜리로 잘게 나뉘어 스레드를 깨우는 값이 더 든다(가벼운 구간 한 프레임에 약 24us).
    // i5-9400F(6코어, 기본 5개)에서 3개: 편집기 재생 가벼운 구간 평균 +2.2%, 무거운 구간 평균 +1.5%. 2개는 무거운 구간(PLUM 566초, Wind 265초)이 6% 느려졌다.
    // 코어가 8개보다 많은 PC 에서는 재 보지 못해 그대로 둔다. 곡이 끝나면 원래 수로 돌린다(불러오기는 스레드가 많을수록 빠르다).
    internal static class PlayWorkers
    {
        internal static bool Enabled = true;
        internal static int Room = 3;   // 메인·렌더·드라이버 스레드 몫으로 남기는 코어
        private static bool on; private static int before, ours; private static long times;

        // 매 프레임(비교 하나)
        internal static void Tick() { bool want = Enabled && Hitch.Playing; if (want != on) Turn(want); }
        private static void Turn(bool want)
        {
            on = want;
            try
            {
                if (want)
                {
                    int cores = Environment.ProcessorCount; before = JobsUtility.JobWorkerCount; ours = Math.Max(2, cores - Room);
                    if (cores > 8 || before <= ours) { ours = 0; return; }
                    JobsUtility.JobWorkerCount = ours; times++;
                }
                else if (ours > 0) { if (JobsUtility.JobWorkerCount == ours) JobsUtility.JobWorkerCount = before; ours = 0; }   // 그사이 다른 곳이 바꿨으면 둔다
            }
            catch (Exception x) { Enabled = false; ours = 0; Lg.I("[작업 스레드] 안 씀: " + x.GetType().Name + " " + x.Message); }
        }
        internal static void Shutdown() { if (on) Turn(false); }
        internal static string State() { return "켬 " + Enabled + ", 지금 " + JobsUtility.JobWorkerCount + "개 (원래 " + before + ", 곡 중 " + ours + ", 코어 " + Environment.ProcessorCount + "), 바꾼 판 " + times; }
    }
}
