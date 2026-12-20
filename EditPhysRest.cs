using System;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    // 편집기(재생 중이 아닐 때) 2D 물리 시뮬레이션 쉬기 (2026-12-21)
    //   편집기에서는 장식마다 클릭용 editorCollider(BoxCollider2D 트리거)가 켜진다(scrDecoration.Setup, SwitchToEditMode).
    //   켜진 직후 첫 FixedUpdate 의 Box2D 넓은 단계가 겹친 쌍을 모두 모아 정렬한다: Arche(2만 8,828개) 열기 프레임 끝에 3.2초
    //   (PhysicsManager2D::FixedUpdate > b2BroadPhase::UpdatePairs > std::sort). 같은 몸(정적) 끼리라 접촉은 하나도 안 생긴다.
    //   게임은 Rigidbody2D 가 없고 OnTrigger*/OnCollision* 콜백도 없다(디컴파일 확인). 편집기는 클릭 때 RaycastAll 질의만 쓰며
    //   질의는 시뮬레이션 없이 되고 autoSyncTransforms 가 켜져 있으면 질의 전에 변환을 맞춘다.
    //   그래서 편집 상태에서만 simulationMode 를 Script 로 두고, 재생(Play) 직전과 편집기를 떠날 때 원래(FixedUpdate)로 되돌린다.
    //   검증: Arche 열기 장식 위치 3,204곳의 편집기 질의 결과(맞은 장식 순번 70만 개) 해시가 켬/끔 같음.
    //   우리가 FixedUpdate → Script 로 바꾼 것만 기억해 되돌린다(다른 코드가 이미 Script 로 두었으면 손대지 않음).
    internal static class EditPhysRest
    {
        internal static bool Enabled = true;
        private static bool owned, playing;
        internal static int Applied, Restored;
        internal static string State => "enabled=" + Enabled + " owned=" + owned + " playing=" + playing + " mode=" + Physics2D.simulationMode + " applied=" + Applied + " restored=" + Restored;

        internal static void Install(Harmony h)
        {
            var play = AccessTools.Method(typeof(scnEditor), "Play");
            var edit = AccessTools.Method(typeof(scnEditor), "SwitchToEditMode");
            var open = AccessTools.Method(typeof(scnEditor), "OpenLevel");
            owned = playing = false;
            if (play == null || edit == null) { Lg.I("[편집기 물리 쉬기] 게임 코드 모양이 달라 끔"); Enabled = false; return; }
            Enabled = true;   // 모드를 껐다 켜면(Shutdown 이 끈 값) 다시 켠다
            h.Patch(play, prefix: new HarmonyMethod(typeof(EditPhysRest), nameof(PlayPrefix)) { priority = Priority.First });
            h.Patch(edit, postfix: new HarmonyMethod(typeof(EditPhysRest), nameof(EditPostfix)));
            if (open != null) h.Patch(open, prefix: new HarmonyMethod(typeof(EditPhysRest), nameof(OpenPrefix)));
        }

        public static void PlayPrefix() { playing = true; Restore(); }
        public static void EditPostfix() { playing = false; TryApply(); }
        public static void OpenPrefix() { if (!playing) TryApply(); }

        private static bool Editing()
        {
            if (!ADOBase.isLevelEditor) return false;
            var editor = scnEditor.instance;
            if (editor == null || ADOBase.controller == null) return false;
            return !editor.playMode;
        }

        private static void TryApply()
        {
            if (!Enabled || owned || !Editing()) return;
            if (Physics2D.simulationMode != SimulationMode2D.FixedUpdate || !Physics2D.autoSyncTransforms) return;
            Physics2D.simulationMode = SimulationMode2D.Script;
            owned = true; Applied++;
        }

        internal static void Restore()
        {
            if (!owned) return;
            owned = false; Restored++;
            if (Physics2D.simulationMode == SimulationMode2D.Script) Physics2D.simulationMode = SimulationMode2D.FixedUpdate;
        }

        // 매 프레임: 편집기를 떠났거나 재생 중이면 되돌리고, 처음 편집기에 들어온 것은 여기서 건다.
        internal static void Tick()
        {
            if (owned)
            {
                if (!Enabled || !Editing()) Restore();
                return;
            }
            if (!Enabled) return;
            if (!ADOBase.isLevelEditor) { playing = false; return; }
            if (!playing) TryApply();
        }

        internal static void Shutdown() { Enabled = false; Restore(); }
    }
}
