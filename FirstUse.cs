using System;

namespace StutterFix
{
    /// <summary>
    /// 모드가 "처음 쓸 때 한 번" 하는 확인들을 재생 준비로 옮긴다. 첫 타일을 밟는 프레임(13~19ms)에 여러 개가 몰려 있었다(2026-12-23 표본):
    /// 엔진 자리 확인과 반올림 확인(AnimStep), 다른 모드의 훅이 있는지 묻기(Harmony 가 패치 정보를 매번 직렬화에서 푼다), 목록 버전 읽기 함수 만들기.
    /// 모두 결과를 기억하는 확인이라 언제 하든 답이 같다. 그 뒤에 훅이 바뀌면 PatchInfoCache 가 알아서 다시 읽는다.
    /// </summary>
    internal static class FirstUse
    {
        internal static bool Enabled = true;
        internal static void Warm()
        {
            if (!Enabled) return;
            One(AnimStep.Warm); One(FastMove.Warm); One(RecolorDefer.WarmChecks); One(BeatFix.WarmChecks); One(HitSoundBatch.WarmChecks);
        }
        private static void One(Action a) { try { a(); } catch (Exception e) { Lg.I("[첫 사용] " + e.Message); } }
    }
}
