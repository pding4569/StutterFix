using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.EventSystems;

namespace StutterFix
{
    // 곡 중 매 프레임 고정으로 드는 비용 줄이기. 맵과 상관없이 모든 프레임에서 나가는 것들이다(2026-12-22 측정, HELLO/DD 메인 스레드).
    //   Rewired 갱신 58~68us: 게임은 Rewired 를 조이스틱에만 쓴다(RDInputType_Joystick, PlayerSelect). 게임이 ReassignControllers 에서
    //     ClearAllControllers 로 플레이어의 키보드·마우스까지 떼므로, 이어진 조이스틱이 0개면 갱신과 상관없이 모든 답이 "안 눌림"이다.
    //     그동안은 30ms 마다만 갱신해 새로 꽂은 조이스틱을 찾는다. 조이스틱이 하나라도 있으면 원래대로 매 프레임.
    //   마우스 UI 검사 40us: 마우스가 그대로이고 버튼·휠도 없으면 같은 자리에 같은 검사를 되풀이한다. 그동안은 30ms 마다만.
    //   AsyncInputManager.OnGUI 의 배치(Layout) 단계: 디버그 글자를 정해진 사각형에 그릴 뿐이라 GUILayout 을 쓰지 않는다.
    //   PlanetSprite.LateUpdate: 행성마다(장식 행성 포함, HELLO 24개 43us) 재질의 _Frame 을 이름으로 찾아 넣는다. 꺼진 렌더러는 넣지 않고(켜지면 그 프레임의
    //     LateUpdate 가 넣는다), 켜진 것은 번호로 넣는다. 넣는 값은 같다.
    // 일시정지, 설정 창이 열려 있을 때, 곡 밖에서는 전부 원래대로 매 프레임 돈다.
    internal static class FrameTax
    {
        internal static bool Enabled; internal static long RewiredRun, RewiredSkip, MouseRun, MouseSkip;
        private const float Gap = 0.03f; private static Harmony harmony; private static bool noPads, foreign, wasPlaying; private static float rewiredAt, mouseAt; private static Vector3 mouse;
        private static Func<int> joysticks; private static AsyncInputManager gui;
        private static readonly FieldInfo inputOverride = AccessTools.Field(typeof(BaseInputModule), "m_InputOverride"); private static AccessTools.FieldRef<BaseInputModule, BaseInput> overrideRef;

        internal static void SetEnabled(bool on)
        {
            Enabled = on; if (!on) { RestoreGui(); return; } if (harmony != null) return;
            harmony = new Harmony("StutterFix.frametax");
            try
            {
                var type = AccessTools.TypeByName("Rewired.InputManager_Base"); var reinput = AccessTools.TypeByName("Rewired.ReInput");
                var update = type == null ? null : AccessTools.DeclaredMethod(type, "Update"); var controllers = reinput == null ? null : AccessTools.PropertyGetter(reinput, "controllers"); var ready = reinput == null ? null : AccessTools.PropertyGetter(reinput, "isReady");
                var count = controllers == null ? null : AccessTools.PropertyGetter(controllers.ReturnType, "joystickCount");
                if (update != null && count != null && ready != null)
                {
                    joysticks = () => (bool)ready.Invoke(null, null) ? (int)count.Invoke(controllers.Invoke(null, null), null) : -1;   // 30ms 에 한 번만 부른다
                    harmony.Patch(update, prefix: new HarmonyMethod(typeof(FrameTax), nameof(RewiredBefore)), postfix: new HarmonyMethod(typeof(FrameTax), nameof(RewiredAfter)));
                }
                else Lg.I("[고정 비용] Rewired 모양이 달라 원래대로");
            }
            catch (Exception e) { joysticks = null; Lg.I("[고정 비용] Rewired: " + e.Message); }
            try
            {
                if (inputOverride == null) throw new MissingFieldException("m_InputOverride"); overrideRef = AccessTools.FieldRefAccess<BaseInputModule, BaseInput>(inputOverride);
                harmony.Patch(AccessTools.DeclaredMethod(typeof(StandaloneInputModule), "ProcessMouseEvent", new[] { typeof(int) }), prefix: new HarmonyMethod(typeof(FrameTax), nameof(MouseBefore)));
            }
            catch (Exception e) { Lg.I("[고정 비용] 마우스: " + e.Message); }
            try { harmony.Patch(AccessTools.DeclaredMethod(typeof(PlanetSprite), "LateUpdate"), prefix: new HarmonyMethod(typeof(FrameTax), nameof(PlanetBefore))); }
            catch (Exception e) { Lg.I("[고정 비용] 행성: " + e.Message); }
        }
        internal static void Shutdown() { Enabled = false; RestoreGui(); if (harmony != null) { harmony.UnpatchAll(harmony.Id); harmony = null; } joysticks = null; noPads = wasPlaying = false; }
        private static void RestoreGui() { if (gui) gui.useGUILayout = true; gui = null; }
        internal static string State() { return "enabled=" + Enabled + " noPads=" + noPads + " foreign=" + foreign + " rewired=" + RewiredRun + "/" + RewiredSkip + " mouse=" + MouseRun + "/" + MouseSkip + " planet=" + PlanetOn + "/" + PlanetOff + " gui=" + (gui ? "nolayout" : "-"); }

        // FindFirstObjectByType 은 모든 스크립트를 훑어 DD 에서 80~95ms 다(곡 첫머리). 게임이 가진 참조를 읽는다
        private static readonly FieldInfo inputField = AccessTools.Field(typeof(AsyncInputManager), "_instance");
        internal static AsyncInputManager InputManager { get { return inputField == null ? null : inputField.GetValue(null) as AsyncInputManager; } }
        // 곡이 시작될 때 한 번: Rewired 를 직접 쓰는 다른 모드가 있으면 그 모드는 키보드도 물을 수 있으므로 손대지 않는다
        private static void Started()
        {
            noPads = false; foreign = false;
            foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
            {
                string n = a.GetName().Name; if (a.IsDynamic || n == "Assembly-CSharp" || n.StartsWith("Rewired")) continue;
                foreach (var r in a.GetReferencedAssemblies()) if (r.Name == "Rewired_Core") { if (!foreign) Lg.I("[고정 비용] " + n + " 이 Rewired 를 써서 Rewired 는 원래대로"); foreign = true; }
            }
            if (!gui) { gui = InputManager; if (gui) gui.useGUILayout = false; }
        }
        private static bool Active()
        {
            if (!Enabled || !Hitch.Playing) { wasPlaying = false; return false; } if (!wasPlaying) { wasPlaying = true; Started(); }
            var c = scrController.instance; return (object)c != null && !c.paused && !SettingsWindow.Open;
        }
        private static bool RewiredBefore(out bool __state)
        {
            __state = true; if (!Active() || foreign || !noPads) { RewiredRun++; return true; } float now = Time.unscaledTime;
            if (now - rewiredAt < Gap) { __state = false; RewiredSkip++; return false; } rewiredAt = now; RewiredRun++; return true;
        }
        private static void RewiredAfter(bool __state) { if (!__state || !Enabled || joysticks == null || !wasPlaying) return; try { noPads = joysticks() == 0; } catch { noPads = false; joysticks = null; } }
        private static readonly int frameId = Shader.PropertyToID("_Frame"); internal static long PlanetOff, PlanetOn;
        private static bool PlanetBefore(PlanetSprite __instance)
        {
            var r = __instance.meshRenderer; if (!Enabled || !Hitch.Playing || (object)r == null) return true;
            if (r.enabled) { PlanetOn++; r.material.SetFloat(frameId, Time.unscaledTime * 12f % 11f); } else PlanetOff++;
            return false;
        }
        private static bool MouseBefore(StandaloneInputModule __instance)
        {
            if (!Active() || (object)overrideRef(__instance) != null) { MouseRun++; return true; } float now = Time.unscaledTime; var p = Input.mousePosition;
            if (now - mouseAt < Gap && p == mouse && !Input.GetMouseButton(0) && !Input.GetMouseButton(1) && !Input.GetMouseButton(2) && !Input.GetMouseButtonUp(0) && !Input.GetMouseButtonUp(1) && !Input.GetMouseButtonUp(2) && Input.mouseScrollDelta == Vector2.zero) { MouseSkip++; return false; }
            mouse = p; mouseAt = now; MouseRun++; return true;
        }
    }
}
