using System;
using System.Reflection;
using HarmonyLib;

namespace StutterFix
{
    // 맵 중간 끊김의 진짜 원인.
    //
    // 측정 (138초 지점, 한 프레임 435ms):
    //   TweenManager.AddActiveTween        384ms (5143회)
    //   TweenManager.ReorganizeActiveTweens 382ms (4981회)   <- 위 함수 안에서 불린다
    //
    // ffxRecolorFloorPlus 는 타일마다 옛 애니메이션을 죽이고 새로 만든다.
    // DOTween 은 애니메이션을 죽이면 목록에 구멍을 내고, 새로 만들 때 그 구멍을 메우려고
    // 목록 전체를 훑는다. 타일 4815개면 4815 x 4815 / 2 = 약 1160만 번이다.
    //
    //   AddActiveTween:  if (_requiresActiveReorganization) ReorganizeActiveTweens();
    //                    _activeTweens[totActiveTweens] = t;   <- 빈자리가 앞에서부터 차 있어야 한다
    //
    // 그런데 DOTween 은 자기 갱신 도중에 죽는 애니메이션을 위해 이미 답을 갖고 있다.
    //
    //   Kill:  if (TweenManager.isUpdateLoop) t.active = false;   // 목록은 그대로 둔다
    //          else TweenManager.Despawn(t);                      // 구멍을 낸다
    //
    // 그래서 효과가 도는 동안만 isUpdateLoop 를 켜 둔다.
    // 죽은 애니메이션은 목록에 남아 표시만 되고, DOTween 이 다음 갱신에서 한 번에 치운다.
    // 구멍이 없으니 재정렬도 없다. 1160만 번이 0번이 된다.
    public static class TweenFix
    {
        internal static bool Enabled = true;
        internal static long Guarded;

        private static FieldInfo isUpdateLoopField;
        private static AccessTools.FieldRef<bool> loop, despawn;   // 효과가 있든 없든 매 프레임 읽고 쓴다: 리플렉션(평균 5us) 대신 바로
        private static bool ready;

        internal static void Install(Harmony harmony)
        {
            try
            {
                var tweenManager = AccessTools.TypeByName("DG.Tweening.Core.TweenManager");
                if (tweenManager == null) { Lg.E("TweenManager 없음"); return; }

                isUpdateLoopField = AccessTools.Field(tweenManager, "isUpdateLoop");
                if (isUpdateLoopField == null) { Lg.E("isUpdateLoop 없음"); return; }
                loop = AccessTools.StaticFieldRefAccess<bool>(isUpdateLoopField);

                var vfx = AccessTools.TypeByName("scrVfxPlus");
                if (vfx == null) { Lg.E("scrVfxPlus 없음"); return; }

                var update = AccessTools.Method(vfx, "Update");
                if (update == null) { Lg.E("scrVfxPlus.Update 없음"); return; }

                // 예외가 나도 반드시 원래대로 돌려놓아야 한다. 켜진 채로 남으면 DOTween 이 망가진다.
                harmony.Patch(update,
                    prefix: new HarmonyMethod(typeof(TweenFix), nameof(Before)),
                    finalizer: new HarmonyMethod(typeof(TweenFix), nameof(After)));

                ready = true;
                Lg.I("tween fix installed");
            }
            catch (Exception ex)
            {
                Lg.E("tween fix 실패: " + ex.Message);
            }
        }

        // 밀어둔 효과를 다시 실행할 때도 같은 보호가 필요하다.
        // DOTween.KillAll 이 isUpdateLoop 가 켜진 동안 불리면 DespawnAll 이 "_despawnAllCalledFromUpdateLoopCallback = true" 를 남기고,
        // DOTween 의 다음 갱신이 그 표시를 보고 그 프레임의 정리(DespawnActiveTweens)를 한 번 건너뛴다(DOTween.dll IL 확인).
        // 원래 게임에서는 효과 도중 isUpdateLoop 가 꺼져 있어 이 표시가 생기지 않으므로, 보호를 풀 때 우리가 만든 표시를 지운다.
        private static FieldInfo despawnFlagField;
        private static bool despawnFlagLooked;

        internal static bool Begin()
        {
            if (!ready || !Enabled) return false;
            try
            {
                if (loop()) return false;   // 이미 켜져 있으면 건드리지 않는다
                loop() = true;
                Guarded++;
                return true;
            }
            catch { return false; }
        }

        internal static void End(bool entered)
        {
            if (!entered) return;
            try { loop() = false; }
            catch { }
            try
            {
                if (!despawnFlagLooked) { despawnFlagLooked = true; despawnFlagField = AccessTools.Field(AccessTools.TypeByName("DG.Tweening.Core.TweenManager"), "_despawnAllCalledFromUpdateLoopCallback"); }
                if (despawnFlagField != null) { if (despawn == null) despawn = AccessTools.StaticFieldRefAccess<bool>(despawnFlagField); if (despawn()) despawn() = false; }
            }
            catch { }
        }

        public static void Before(out bool __state)
        {
            __state = Begin();
        }

        public static void After(bool __state)
        {
            End(__state);
        }
    }
}
