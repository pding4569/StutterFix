using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using MonsterLove.StateMachine;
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
    //     행성 셰이더(ADOFAI/Frames)의 픽셀 코드 네 개는 모두 floor(_Frame) 만 쓴다(DXBC 확인). 11장짜리를 초당 12장 넘기므로 정수 부분이 그대로인 동안은
    //     넣지 않는다(2026-12-23, 12개 구간 평균 13us -> 약 3us). 재질이 바뀌면 바로 넣고, 다른 셰이더면 원래대로 매 프레임.
    //   키 검사(RDInputType_Keyboard.CountSpecialInput)의 ADOBase.sceneName.StartsWith("scnTaroMenu"): 활성 장면이 그대로면 답도 같다(약 10us, 글자 할당도 없어짐).
    //     키를 읽는 코드는 그대로다. 로딩 장면이 활성일 때는 게임이 다른 장면 이름을 보므로 그때는 기억하지 않는다.
    //   scrController.GetDestinationState: 리플렉션으로 읽던 필드를 바로 읽는다(약 2us).
    //   Amplitude.LateUpdate(지휘자에 붙은 음악 세기 재기, 12~15us): 매 프레임 주파수 분석을 한다. 그 값(sample, average)을 읽는 곳은 게임 전체에서 막대 배경(scrBgbar)뿐이다
    //     (게임 코드 확인, 2026-12-27). 막대가 하나도 없으면 쉰다. 막대가 깨어나면 바로 원래대로. 곡 밖에서는 늘 원래대로.
    // 일시정지, 설정 창이 열려 있을 때, 곡 밖에서는 전부 원래대로 매 프레임 돈다.
    internal static class FrameTax
    {
        internal static bool Enabled; internal static long RewiredRun, RewiredSkip, MouseRun, MouseSkip;
        private const float Gap = 0.03f; private static Harmony harmony; private static bool noPads, foreign, wasPlaying; private static float rewiredAt, mouseAt; private static Vector3 mouse;
        private static Func<int> joysticks; private static AsyncInputManager gui;
        private static readonly FieldInfo inputOverride = AccessTools.Field(typeof(BaseInputModule), "m_InputOverride"); private static AccessTools.FieldRef<BaseInputModule, BaseInput> overrideRef;

        // 소리 엔진 갱신: native/sfnative/audiorest.cpp. 3ms 보다 자주 돌지 않는다(시작을 기다리는 소리가 있으면 바로)
        internal static int AudioGap = 3000, AudioState = 1; [System.Runtime.InteropServices.DllImport("sfnative", CallingConvention = System.Runtime.InteropServices.CallingConvention.StdCall)] private static extern int sf_audio_rest(long module, int microseconds);
        [System.Runtime.InteropServices.DllImport("sfnative", CallingConvention = System.Runtime.InteropServices.CallingConvention.StdCall)] private static extern unsafe void sf_audio_status(long* o, int clear);
        internal static void AudioMode(int gap)
        {
            if (gap <= 0 && AudioState != 0) return; if (!SfNative.Available || gap > 0 && EngineRead.Module == 0) return;
            AudioState = sf_audio_rest(EngineRead.Module, gap); if (AudioState != 0) { Lg.I("[고정 비용] 소리 갱신은 원래대로: " + AudioState); if (gap > 0) AudioState = -1; } else if (gap <= 0) AudioState = 1;
        }
        internal static void Ready() { if (!Enabled) return; AudioMode(AudioGap); AheadMode(1); }
        // 움직인 스프라이트의 상자를 다시 구하는 엔진 일에서 읽을 메모리를 미리 부른다(native/sfnative/spriteahead.cpp). 계산은 엔진 원래 함수가 한다
        internal static int AheadState; [System.Runtime.InteropServices.DllImport("sfnative", CallingConvention = System.Runtime.InteropServices.CallingConvention.StdCall)] private static extern int sf_sprite_ahead(long module, int how);
        [System.Runtime.InteropServices.DllImport("sfnative", CallingConvention = System.Runtime.InteropServices.CallingConvention.StdCall)] private static extern unsafe void sf_sprite_ahead_status(long* o, int clear);
        internal static void AheadMode(int how) { if (!SfNative.Available || (how & 3) == 0 && AheadState <= 0 || EngineRead.Module == 0) return; AheadState = sf_sprite_ahead(EngineRead.Module, how); if (AheadState < 0) Lg.I("[고정 비용] 스프라이트 미리 부르기는 안 씀: " + AheadState); }
        internal static unsafe string AheadText(bool clear) { if (!SfNative.Available) return "-"; long* o = stackalloc long[9]; sf_sprite_ahead_status(o, clear ? 1 : 0); var t = "상태 " + AheadState + " 부름 " + o[0]; for (int k = 0; k < 3; k++) t += (k == 0 ? " 스프라이트 " : k == 1 ? " 메시 " : " 마스크 ") + o[1 + 2 * k] + "개 " + (o[1 + 2 * k] > 0 ? (o[2 + 2 * k] * 1e9 / System.Diagnostics.Stopwatch.Frequency / o[1 + 2 * k]).ToString("0") : "-") + "ns"; return t + " | 견줌 " + o[7] + " 다름 " + o[8]; }
        internal static unsafe string AudioText(bool clear) { if (!SfNative.Available) return "-"; long* o = stackalloc long[3]; sf_audio_status(o, clear ? 1 : 0); return "상태 " + AudioState + " 간격 " + AudioGap + "us 돎 " + o[0] + " 쉼 " + o[1] + " 기다리는 소리로 바로 " + o[2]; }

        internal static void SetEnabled(bool on)
        {
            Enabled = on; if (!on) { RestoreGui(); AudioMode(0); AheadMode(0); return; } Ready(); if (harmony != null) return;
            harmony = new Harmony("StutterFix.frametax");
            try
            {
                var type = TypeNames.Find("Rewired.InputManager_Base"); var reinput = TypeNames.Find("Rewired.ReInput");
                var update = type == null ? null : AccessTools.DeclaredMethod(type, "Update"); var controllers = reinput == null ? null : AccessTools.PropertyGetter(reinput, "controllers"); var ready = reinput == null ? null : AccessTools.PropertyGetter(reinput, "isReady");
                var count = controllers == null ? null : AccessTools.PropertyGetter(controllers.ReturnType, "joystickCount");
                if (update != null && count != null && ready != null)
                {
                    joysticks = () => (bool)ready.Invoke(null, null) ? (int)count.Invoke(controllers.Invoke(null, null), null) : -1;   // 30ms 에 한 번만 부른다
                    harmony.Hook(update, prefix: new HarmonyMethod(typeof(FrameTax), nameof(RewiredBefore)), postfix: new HarmonyMethod(typeof(FrameTax), nameof(RewiredAfter)));
                }
                else Lg.I("[고정 비용] Rewired 모양이 달라 원래대로");
            }
            catch (Exception e) { joysticks = null; Lg.I("[고정 비용] Rewired: " + e.Message); }
            try
            {
                if (inputOverride == null) throw new MissingFieldException("m_InputOverride"); overrideRef = AccessTools.FieldRefAccess<BaseInputModule, BaseInput>(inputOverride);
                harmony.Hook(AccessTools.DeclaredMethod(typeof(StandaloneInputModule), "ProcessMouseEvent", new[] { typeof(int) }), prefix: new HarmonyMethod(typeof(FrameTax), nameof(MouseBefore)));
            }
            catch (Exception e) { Lg.I("[고정 비용] 마우스: " + e.Message); }
            try { harmony.Hook(AccessTools.DeclaredMethod(typeof(PlanetSprite), "LateUpdate"), prefix: new HarmonyMethod(typeof(FrameTax), nameof(PlanetBefore))); }
            catch (Exception e) { Lg.I("[고정 비용] 행성: " + e.Message); }
            try { harmony.Hook(AccessTools.DeclaredMethod(typeof(RDInputType_Keyboard), "CountSpecialInput"), transpiler: new HarmonyMethod(typeof(FrameTax), nameof(SceneOnce))); if (sceneSites != 1) Lg.I("[고정 비용] 키 검사 모양이 다름: " + sceneSites); }
            catch (Exception e) { Lg.I("[고정 비용] 키 검사: " + e.Message); }
            try
            {
                destination = AccessTools.FieldRefAccess<StateEngine, StateMapping>("destinationState"); var get = AccessTools.DeclaredMethod(typeof(scrController), "GetDestinationState");
                if (get != null && get.IsStatic && get.ReturnType == typeof(States)) harmony.Hook(get, prefix: new HarmonyMethod(typeof(FrameTax), nameof(StateBefore)));
            }
            catch (Exception e) { Lg.I("[고정 비용] 상태 읽기: " + e.Message); }
            HookAmplitude();
        }
        // 음악 세기 재기
        internal static bool AmplitudeRest = true; internal static long AmpRun, AmpSkip; private static readonly List<scrBgbar> bars = new List<scrBgbar>(); private static bool ampOk;
        private static void HookAmplitude()
        {
            ampOk = false; bars.Clear();
            try
            {
                var late = AccessTools.DeclaredMethod(typeof(CrazyMinnow.AmplitudeWebGL.Amplitude), "LateUpdate"); var awake = AccessTools.DeclaredMethod(typeof(scrBgbar), "Awake"); if (late == null || awake == null) throw new MissingMethodException("Amplitude/scrBgbar");
                harmony.Hook(awake, postfix: new HarmonyMethod(typeof(FrameTax), nameof(BarAwake)));
                foreach (var b in Resources.FindObjectsOfTypeAll<scrBgbar>()) if (b && b.gameObject.scene.IsValid()) bars.Add(b);   // 모드를 켜기 전에 깨어난 막대. 켤 때 한 번뿐이다
                harmony.Hook(late, prefix: new HarmonyMethod(typeof(FrameTax), nameof(AmplitudeBefore))); ampOk = true;
            }
            catch (Exception e) { Lg.I("[고정 비용] 음악 세기: " + e.Message); }
        }
        private static void BarAwake(scrBgbar __instance) { bars.Add(__instance); }
        private static bool AmplitudeBefore()
        {
            if (!ampOk || !AmplitudeRest || !Enabled || !Hitch.Playing || bars.Count != 0) { AmpRun++; return true; }
            AmpSkip++; return false;
        }
        internal static void Shutdown() { Enabled = false; AudioMode(0); AheadMode(0); ampOk = false; bars.Clear(); RestoreGui(); if (harmony != null) { harmony.Unhook(harmony.Id); harmony = null; } joysticks = null; noPads = wasPlaying = known = false; shown.Clear(); }
        private static void RestoreGui() { if (gui) gui.useGUILayout = true; gui = null; }
        internal static string State() { return "enabled=" + Enabled + " amplitude=" + AmpRun + "/" + AmpSkip + " bars=" + bars.Count + " noPads=" + noPads + " foreign=" + foreign + " rewired=" + RewiredRun + "/" + RewiredSkip + " mouse=" + MouseRun + "/" + MouseSkip + " planetSame=" + PlanetSame + " wrong=" + Wrong + "/" + Checked + " planet=" + PlanetOn + "/" + PlanetOff + " gui=" + (gui ? "nolayout" : "-"); }

        // FindFirstObjectByType 은 모든 스크립트를 훑어 DD 에서 80~95ms 다(곡 첫머리). 게임이 가진 참조를 읽는다
        private static readonly FieldInfo inputField = AccessTools.Field(typeof(AsyncInputManager), "_instance");
        internal static AsyncInputManager InputManager { get { return inputField == null ? null : inputField.GetValue(null) as AsyncInputManager; } }
        // 곡이 시작될 때 한 번: Rewired 를 직접 쓰는 다른 모드가 있으면 그 모드는 키보드도 물을 수 있으므로 손대지 않는다
        private static void Started()
        {
            noPads = false; foreign = false; bars.RemoveAll(b => !b); UiRest.Clear();
            foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
            {
                string n = a.GetName().Name; if (a.IsDynamic || n == "Assembly-CSharp" || n.StartsWith("Rewired")) continue;
                foreach (var r in a.GetReferencedAssemblies()) if (r.Name == "Rewired_Core") { if (!foreign) Lg.I("[고정 비용] " + n + " 이 Rewired 를 써서 Rewired 는 원래대로"); foreign = true; }
            }
            if (!gui) { gui = InputManager; if (gui) gui.useGUILayout = false; }
        }
        internal static bool NoPads { get { return noPads && !foreign; } }
        internal static bool Active()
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
        internal static bool PlanetStep = true, SceneCache = true, StateRead = true;   // 시험에서 따로 끄고 켠다
        internal static long PlanetSame, Wrong, Checked; internal static bool Verify;
        private sealed class Shown { internal int Material, Frame; internal bool Floors; }
        private static readonly Dictionary<PlanetSprite, Shown> shown = new Dictionary<PlanetSprite, Shown>();
        // 정수 부분만 쓰는 셰이더에서 정수 부분과 재질이 그대로면 넣을 필요가 없다. 0: 원래대로
        private static bool SameFrame(PlanetSprite planet, SpriteRenderer r, float value)
        {
            if (!PlanetStep || !EngineRead.MoreOk) return false; int id = EngineRead.MaterialId(EngineRead.Ptr(r)); if (id == 0) return false;
            if (!shown.TryGetValue(planet, out var s)) { if (shown.Count > 4096) shown.Clear(); shown[planet] = s = new Shown(); }
            int f = (int)value;   // 0 이상 11 미만이라 버림 = 내림
            if (s.Material == id && s.Floors && s.Frame == f) { PlanetSame++; if (Verify) Check(r, f); return true; }
            var m = r.material; id = EngineRead.MaterialId(EngineRead.Ptr(r));   // .material 이 처음이면 사본을 만들어 번호가 바뀐다
            if (s.Material != id) { s.Material = id; var sh = m.shader; s.Floors = sh && sh.name == "ADOFAI/Frames"; }
            m.SetFloat(frameId, value); s.Frame = f; return true;
        }
        private static void Check(SpriteRenderer r, int f) { Checked++; var m = r.sharedMaterial; if (!m || m.shader.name != "ADOFAI/Frames" || Mathf.FloorToInt(m.GetFloat(frameId)) != f) { if (Wrong++ < 5) Lg.I("[고정 비용] 행성 그림 번호 다름: " + (m ? m.GetFloat(frameId) : -1f) + " / " + f); } }

        private static int sceneSites; private static UnityEngine.SceneManagement.Scene seen; private static bool known, taro;
        private static IEnumerable<CodeInstruction> SceneOnce(IEnumerable<CodeInstruction> code)
        {
            var l = new List<CodeInstruction>(code); var name = AccessTools.PropertyGetter(typeof(ADOBase), "sceneName"); var starts = AccessTools.Method(typeof(string), "StartsWith", new[] { typeof(string) }); sceneSites = 0;
            for (int i = 0; i + 2 < l.Count; i++)
                if (l[i].Calls(name) && l[i + 1].opcode == OpCodes.Ldstr && (string)l[i + 1].operand == "scnTaroMenu" && l[i + 2].Calls(starts))
                { l[i].operand = AccessTools.Method(typeof(FrameTax), nameof(TaroMenu)); l[i + 1].opcode = OpCodes.Nop; l[i + 1].operand = null; l[i + 2].opcode = OpCodes.Nop; l[i + 2].operand = null; sceneSites++; }
            return l;
        }
        private static bool TaroMenu()
        {
            if (!SceneCache || !Enabled) return ADOBase.sceneName.StartsWith("scnTaroMenu");
            var now = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
            if (known && now == seen) { if (Verify) { Checked++; if (taro != ADOBase.sceneName.StartsWith("scnTaroMenu")) Wrong++; } return taro; }
            bool answer = ADOBase.sceneName.StartsWith("scnTaroMenu"); known = now.IsValid() && now.name != "scnLoading"; seen = now; taro = answer; return answer;
        }
        private static AccessTools.FieldRef<StateEngine, StateMapping> destination;
        private static bool StateBefore(StateEngine stateMachine, ref States __result)
        {
            if (!StateRead || !Enabled) return true; var map = destination(stateMachine); if (map == null || map.state == null) return true;
            __result = (States)(object)map.state; return false;
        }

        private static bool PlanetBefore(PlanetSprite __instance)
        {
            var r = __instance.meshRenderer; if (!Enabled || !Hitch.Playing || (object)r == null) return true;
            if (PlanetStep && EngineRead.MoreOk)
            {
                long p = EngineRead.Ptr(r); if (p == 0) return true;   // 지워진 것: 원래 함수가 원래대로 예외
                if (EngineRead.RendererOk(p))
                {
                    if (!EngineRead.RendererEnabled(p)) { PlanetOff++; return false; } PlanetOn++;
                    float v = Time.unscaledTime * 12f % 11f; if (SameFrame(__instance, r, v)) return false; r.material.SetFloat(frameId, v); return false;
                }
            }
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
