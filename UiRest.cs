using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace StutterFix
{
    // 재생 중 화면 위 UI 의 되풀이 계산 줄이기 (2026-12-27, 편집기 재생 가벼운 구간 12개 맵 평균 프레임당 약 1,270us 중 UI 약 170us).
    //   위치 확인(Rects): 엔진이 UI 요소 값을 읽을 때마다 아래 요소를 모두 훑는 것. native/sfnative/uirect.cpp
    //   글자 확인(Texts): TMP 가 등록된 글자마다 크기 비율이 달라졌는지 본다. 캔버스가 꺼져 있는 글자(재생 중 편집기 패널)는 켜질 때까지 볼 필요가 없다.
    //     다시 켜지면 그 프레임의 같은 자리에서 보므로 그려지는 것은 같다.
    //   스크롤 상자(Scroll): 캔버스가 꺼진 스크롤 상자는 30ms 마다만.
    //   화면 크기 맞춤(Scaler): 화면 크기와 설정값이 그대로면 결과도 같다. 30ms 마다는 원래대로 다시 계산한다.
    //   마우스·키 이벤트(Events): 마우스가 그대로이고 버튼·휠이 없고, 골라 둔 UI 가 없거나 눌린 키가 없으면 할 일이 없다. 30ms 마다만.
    //   편집기 갱신(Editor): scnEditor.Update 는 안내 글자·자동 플레이 그림·판정 막대 보임을 같은 값으로 다시 쓴다. 입력이 없고 그 값을 정하는 상태가 그대로면 30ms 마다만.
    // 일시정지, 설정 창이 열려 있을 때, 곡 밖에서는 모두 원래대로 매 프레임 돈다(FrameTax.Active). 위치 확인만은 늘 켜져 있다(결과가 같고 편집기 화면·맵 열기에도 든다).
    internal static unsafe class UiRest
    {
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern int sf_rect_mode(long module, int how);
        internal static bool Enabled, Rects = true, Texts = true, Scroll = true, Scaler = true, Events = true, Editor = true;   // 하나씩 끄는 것은 시험용
        internal static long TextRun, TextSkip, ScrollRun, ScrollSkip, ScalerRun, ScalerSkip, EventRun, EventSkip, EditorRun, EditorSkip, Checked, Wrong; internal static bool Verify; internal static int RectState = 1;
        private const float Gap = 0.03f; private static Harmony harmony; private static bool want;

        internal static void SetEnabled(bool on)
        {
            want = on; if (!on) { Enabled = false; Clear(); RectMode(0); return; } Enabled = true; Install(); if (SfNative.Available) RectMode(1);
        }
        internal static void Ready() { if (want) RectMode(1); }
        internal static void RectMode(int how)
        {
            if (how == 0 && RectState != 0) return; if (how != 0 && (!Rects || EngineRead.Module == 0 || !SfNative.Available)) return;
            RectState = sf_rect_mode(EngineRead.Module, how); if (RectState != 0) { Lg.I("[UI 쉬기] 위치 확인 쓰지 않음: " + RectState); if (how != 0) RectState = -1; } else if (how == 0) RectState = 1;
        }
        internal static void Shutdown() { want = Enabled = false; RectMode(0); Clear(); if (harmony != null) { harmony.Unhook(harmony.Id); harmony = null; } }
        internal static void Clear() { scalers.Clear(); scrolls.Clear(); if (textAt != null && SfNative.Available) sf_text_clear(); eventAt = editorAt = -1f; selected = null; }

        private static void Install()
        {
            if (harmony != null) return; harmony = new Harmony("StutterFix.uirest"); Type me = typeof(UiRest);
            Try("글자", () =>
            {
                var internalUpdate = AccessTools.Method(typeof(TMP_Text), "InternalUpdate"); TextPlaces(); textUpdate = (Action<TMP_Text>)Delegate.CreateDelegate(typeof(Action<TMP_Text>), internalUpdate);
                sites = 0; harmony.Hook(AccessTools.DeclaredMethod(typeof(TMP_UpdateManager), "DoRebuilds"), transpiler: new HarmonyMethod(me, nameof(FirstLoop))); if (sites != 1) throw new InvalidOperationException("코드 모양이 다름");
            });
            Try("스크롤", () => harmony.Hook(AccessTools.DeclaredMethod(typeof(ScrollRect), "LateUpdate"), prefix: new HarmonyMethod(me, nameof(ScrollBefore))));
            Try("크기", () => harmony.Hook(AccessTools.DeclaredMethod(typeof(CanvasScaler), "Handle"), prefix: new HarmonyMethod(me, nameof(ScalerBefore)), postfix: new HarmonyMethod(me, nameof(ScalerAfter))));
            Try("이벤트", () =>
            {
                overrideRef = AccessTools.FieldRefAccess<BaseInputModule, BaseInput>("m_InputOverride"); modules = AccessTools.FieldRefAccess<EventSystem, List<BaseInputModule>>("m_SystemInputModules");
                harmony.Hook(AccessTools.DeclaredMethod(typeof(EventSystem), "Update"), prefix: new HarmonyMethod(me, nameof(EventBefore)));
            });
            Try("편집기", () =>
            {
                floorChange = (Action<scnEditor>)Delegate.CreateDelegate(typeof(Action<scnEditor>), AccessTools.DeclaredMethod(typeof(scnEditor), "UpdateSelectedFloor"));
                bgs = AccessTools.FieldRefAccess<scnEditor, bool>("refreshBgSprites"); decos = AccessTools.FieldRefAccess<scnEditor, bool>("refreshDecSprites"); blinking = AccessTools.FieldRefAccess<scnEditor, bool>("isOttoBlinking");
                backup = AccessTools.FieldRefAccess<scnEditor, float>("backupTimer"); image = AccessTools.FieldRefAccess<scnEditor, Image>("autoImage"); editorOk = true;
                harmony.Hook(AccessTools.DeclaredMethod(typeof(scnEditor), "Update"), prefix: new HarmonyMethod(me, nameof(EditorBefore)), postfix: new HarmonyMethod(me, nameof(EditorAfter)));
            });
        }
        private static void Try(string what, Action act) { try { act(); } catch (Exception e) { Lg.I("[UI 쉬기] " + what + ": " + e.Message); } }
        private static bool Resting { get { return Enabled && FrameTax.Active(); } }

        // ---------- 글자: DoRebuilds 첫 반복문의 시작 번호를 "여기서 처리한 수"로 바꾼다 ----------
        private static int sites; private static Action<TMP_Text> textUpdate;
        private static int[] textAt, textRun = new int[64]; private static long textKind; private static AccessTools.FieldRef<List<TMP_Text>, TMP_Text[]> textList;
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern int sf_text_look(long list, int n, long kind, int* off, int* run);
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern void sf_text_note(long text, int i, long kind, int* off);
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern void sf_text_clear();
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] internal static extern void sf_text_ahead(int on);   // 시험: 글자 확인의 미리 부르기 끄고 켜기
        private static void TextPlaces()
        {
            Func<Type, string, Type, int> at = (t, name, want) => { var f = AccessTools.Field(t, name); if (f == null || f.IsStatic || (want.IsValueType ? f.FieldType != want : f.FieldType.IsValueType)) throw new MissingFieldException(name); return Unity.Collections.LowLevel.Unsafe.UnsafeUtility.GetFieldOffset(f); };
            var array = AccessTools.Field(typeof(TMP_Text), "m_TextProcessingArray"); var one = array.FieldType.GetElementType(); int word = at(one, "unicode", typeof(uint)); if (word < 0 || word > 4) throw new InvalidOperationException("첫 글자 자리 " + word);   // 앞 8바이트만 견준다
            textKind = *(long*)TileRest.Address(System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(TextMeshProUGUI))); textList = AccessTools.FieldRefAccess<List<TMP_Text>, TMP_Text[]>("_items");
            textAt = new[] { at(typeof(UnityEngine.Object), "m_CachedPtr", typeof(IntPtr)), at(typeof(TMP_Text), "m_rectTransform", typeof(object)), at(typeof(TMP_Text), "m_havePropertiesChanged", typeof(bool)), at(typeof(TMP_Text), "m_isUsingLegacyAnimationComponent", typeof(bool)),
                at(typeof(TMP_Text), "m_hasEnvMapProperty", typeof(bool)), at(typeof(TextMeshProUGUI), "m_previousLossyScaleY", typeof(float)), at(typeof(TMP_Text), "m_TextProcessingArray", typeof(object)) };
        }
        private static IEnumerable<CodeInstruction> FirstLoop(IEnumerable<CodeInstruction> code)
        {
            var l = new List<CodeInstruction>(code); var queue = AccessTools.Field(typeof(TMP_UpdateManager), "m_InternalUpdateQueue"); var update = AccessTools.Method(typeof(TMP_Text), "InternalUpdate");
            bool shape = queue != null && queue.FieldType == typeof(List<TMP_Text>) && l.Count > 8 && l[0].opcode == OpCodes.Ldc_I4_0 && l[1].opcode == OpCodes.Stloc_0; int calls = 0; for (int i = 0; i < l.Count; i++) if (l[i].Calls(update)) calls++;
            if (!shape || calls != 1) return l; sites = 1;
            l[0].opcode = OpCodes.Ldarg_0; l.Insert(1, new CodeInstruction(OpCodes.Ldfld, queue)); l.Insert(2, new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(UiRest), nameof(First)))); return l;
        }
        private static int First(List<TMP_Text> l)
        {
            if (!Texts || !Enabled || textAt == null || !EngineRead.LocalOk || !SfNative.Available) return 0; int n = l.Count, left; if (n > textRun.Length) textRun = new int[n * 2];
            var a = textList(l); if (a == null || a.Length < n) return 0;
            fixed (int* off = textAt) fixed (int* run = textRun)
            {
                left = sf_text_look(TileRest.Address(a) + 0x20, n, textKind, off, run); if (left < 0) return 0; TextSkip += n - left; TextRun += left;
                if (Verify) { int k = 0; for (int i = 0; i < n; i++) if (k < left && run[k] == i) k++; else { Checked++; if (Acts(l[i])) Wrong++; } }
                for (int k = 0; k < left; k++) { if (run[k] >= l.Count) break; var t = l[run[k]]; textUpdate(t); sf_text_note(TileRest.Address(t), run[k], textKind, off); if (l.Count != n) return run[k] + 1; }   // 줄이 바뀌면 나머지는 원래 반복문이
            }
            return n;
        }
        // 대조: 쉬게 둔 글자의 원래 함수가 무엇이든 했을까
        private static readonly FieldInfo scaleField = AccessTools.Field(typeof(TextMeshProUGUI), "m_previousLossyScaleY"), changedField = AccessTools.Field(typeof(TMP_Text), "m_havePropertiesChanged"), legacyField = AccessTools.Field(typeof(TMP_Text), "m_isUsingLegacyAnimationComponent"), envField = AccessTools.Field(typeof(TMP_Text), "m_hasEnvMapProperty");
        private static bool Acts(TMP_Text t)
        {
            if (!(t is TextMeshProUGUI) || (bool)legacyField.GetValue(t) || (bool)envField.GetValue(t)) return true; if ((bool)changedField.GetValue(t)) return false;
            float y = t.rectTransform.lossyScale.y, was = (float)scaleField.GetValue(t), num = y / was; return y != was && (num < 0.8f || num > 1.25f) && t.textInfo.characterCount > 0;
        }

        // ---------- 스크롤 상자 ----------
        private sealed class ScrollSeen { internal Canvas Root; internal float At = -1f; internal bool Hidden; }
        private static readonly Dictionary<ScrollRect, ScrollSeen> scrolls = new Dictionary<ScrollRect, ScrollSeen>(FfxReuse.RefEq<ScrollRect>.I);
        private static bool ScrollBefore(ScrollRect __instance)
        {
            if (!Scroll || !Resting) return true; float now = Time.unscaledTime;
            if (!scrolls.TryGetValue(__instance, out var s)) { var c = __instance.GetComponentInParent<Canvas>(); scrolls[__instance] = s = new ScrollSeen { Root = c ? c.rootCanvas : null }; }
            if (s.Hidden && now - s.At < Gap) { ScrollSkip++; return false; }
            s.At = now; s.Hidden = s.Root && !s.Root.isActiveAndEnabled; ScrollRun++; return true;
        }

        // ---------- 화면 크기 맞춤 ----------
        private sealed class ScalerSeen
        {
            internal float At = -1f, Match, Scale, Ppu, Dyn; internal int Width, Height; internal Vector2 Ref; internal CanvasScaler.ScaleMode Mode; internal CanvasScaler.ScreenMatchMode Fit; internal Canvas Root; internal bool Steady;
            internal bool Same(CanvasScaler c) { return Match == c.matchWidthOrHeight && Scale == c.scaleFactor && Ppu == c.referencePixelsPerUnit && Dyn == c.dynamicPixelsPerUnit && Ref == c.referenceResolution && Mode == c.uiScaleMode && Fit == c.screenMatchMode; }
            internal void Keep(CanvasScaler c) { Match = c.matchWidthOrHeight; Scale = c.scaleFactor; Ppu = c.referencePixelsPerUnit; Dyn = c.dynamicPixelsPerUnit; Ref = c.referenceResolution; Mode = c.uiScaleMode; Fit = c.screenMatchMode; }
        }
        private static readonly Dictionary<CanvasScaler, ScalerSeen> scalers = new Dictionary<CanvasScaler, ScalerSeen>(FfxReuse.RefEq<CanvasScaler>.I); private static int sizeFrame = -1, width, height; private static float sizeTime;
        private static bool ScalerBefore(CanvasScaler __instance, out ScalerSeen __state)
        {
            __state = null; if (!Scaler || !Resting) return true;
            int f = Time.frameCount; if (f != sizeFrame) { sizeFrame = f; width = Screen.width; height = Screen.height; sizeTime = Time.unscaledTime; }
            if (!scalers.TryGetValue(__instance, out var s)) scalers[__instance] = s = new ScalerSeen { Root = __instance.GetComponent<Canvas>() };
            if (s.Steady && s.At >= 0f && sizeTime - s.At < Gap && s.Width == width && s.Height == height && s.Same(__instance))
            {
                ScalerSkip++; if (!Verify) return false; s.Ppu = s.Root.scaleFactor; __state = s; return true;
            }
            s.At = sizeTime; s.Width = width; s.Height = height; s.Steady = s.Root && s.Root.renderMode != RenderMode.ScreenSpaceCamera; s.Keep(__instance); ScalerRun++; return true;
        }
        private static void ScalerAfter(CanvasScaler __instance, ScalerSeen __state)
        {
            if (__state == null) return; Checked++; if (__state.Root.scaleFactor != __state.Ppu) Bad("크기 맞춤 " + __instance.name); __state.Ppu = __instance.referencePixelsPerUnit;
        }

        // ---------- 마우스·키 이벤트 ----------
        private static AccessTools.FieldRef<BaseInputModule, BaseInput> overrideRef; private static AccessTools.FieldRef<EventSystem, List<BaseInputModule>> modules; private static float eventAt = -1f; private static Vector3 eventMouse; private static GameObject selected; private static bool selectedListens;
        private static bool Still(Vector3 last, Vector3 now)
        {
            return now == last && !Input.GetMouseButton(0) && !Input.GetMouseButton(1) && !Input.GetMouseButton(2) && !Input.GetMouseButtonUp(0) && !Input.GetMouseButtonUp(1) && !Input.GetMouseButtonUp(2) && Input.mouseScrollDelta == Vector2.zero;
        }
        private static bool EventBefore(EventSystem __instance)
        {
            if (!Events || !Resting) return true; float now = Time.unscaledTime; var p = Input.mousePosition; bool rest = eventAt >= 0f && now - eventAt < Gap && ReferenceEquals(EventSystem.current, __instance) && Still(eventMouse, p) && Input.touchCount == 0;
            if (rest)
            {
                var m = __instance.currentInputModule; rest = (object)m != null && m.GetType() is var t && (t == typeof(StandaloneInputModule) || t == typeof(CustomStandaloneInputModule)) && modules(__instance).Count == 1 && (object)overrideRef(m) == null;
                var g = __instance.currentSelectedGameObject;
                if (rest && (object)g != null && g)
                {   // 골라 둔 UI 가 있으면 방향·확인 키가 그것에 간다. 입력 칸처럼 매 프레임 갱신을 받는 것도 있다
                    if (!ReferenceEquals(g, selected)) { selected = g; selectedListens = g.GetComponent<IUpdateSelectedHandler>() != null; }
                    rest = !selectedListens && FrameTax.NoPads && !Input.anyKey && !Input.anyKeyDown;
                }
            }
            if (rest) { EventSkip++; return false; } eventAt = now; eventMouse = p; EventRun++; return true;
        }

        // ---------- 편집기 갱신 ----------
        private static Action<scnEditor> floorChange; private static AccessTools.FieldRef<scnEditor, bool> bgs, decos, blinking; private static AccessTools.FieldRef<scnEditor, float> backup; private static AccessTools.FieldRef<scnEditor, Image> image;
        private static bool editorOk, sawAuto, sawFailed, sawBlink, sawPick; private static float editorAt = -1f; private static Vector3 editorMouse; private static Sprite sawSprite; private static Color sawColor;
        private static bool EditorBefore(scnEditor __instance, out bool __state)
        {
            __state = false; if (!Editor || !editorOk || !Resting) return true; var ed = __instance; float now = Time.unscaledTime; var p = Input.mousePosition; var im = image(ed);
            if (editorAt >= 0f && now - editorAt < Gap && ed.playMode && !ed.pausedInPlayMode && !Input.anyKeyDown && Still(editorMouse, p) && !bgs(ed) && !decos(ed) && now <= backup(ed) + ed.backupInterval && RDC.auto == sawAuto && ed.autoFailed == sawFailed
                && blinking(ed) == sawBlink && scnEditor.selectingFloorID == sawPick && ReferenceEquals(im.sprite, sawSprite) && im.color == sawColor)
            {
                EditorSkip++; if (Verify) { __state = true; return true; } floorChange(ed); return false;
            }
            editorAt = now; editorMouse = p; EditorRun++; return true;
        }
        private static void EditorAfter(scnEditor __instance, bool __state)
        {
            if (!editorOk || editorAt < 0f) return; var im = image(__instance); if ((object)im == null) return;
            if (__state) { Checked++; if (!ReferenceEquals(im.sprite, sawSprite) || im.color != sawColor || RDC.auto != sawAuto) Bad("편집기 갱신"); return; }
            if (Resting) { sawAuto = RDC.auto; sawFailed = __instance.autoFailed; sawBlink = blinking(__instance); sawPick = scnEditor.selectingFloorID; sawSprite = im.sprite; sawColor = im.color; }
        }
        private static void Bad(string what) { if (Wrong++ < 5) Lg.I("[UI 쉬기] 다름: " + what); }

#if AUTOTEST
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern void sf_rect_status([Out] long[] r, int clear);
        private static readonly long[] R = new long[7]; private static int frame0;
        internal static string Command(string arg)
        {
            var a = arg.Trim(); if (a == "on") SetEnabled(true); else if (a == "off") SetEnabled(false); else if (a == "verify") { Verify = true; RectMode(2); } else if (a == "noverify") { Verify = false; RectMode(1); }
            if (SfNative.Available) sf_rect_status(R, 1); double f = Math.Max(1, Time.frameCount - frame0); frame0 = Time.frameCount; Func<long, string> n = v => (v / f).ToString("0.0");
            string s = "켬 " + Enabled + " 위치 " + RectState + " | 프레임마다 위치 확인 " + n(R[0]) + "번: 표시 없음 " + n(R[1]) + ", 한 번에 봄 " + n(R[2]) + ", 원래대로 " + n(R[3]) + "(훑은 요소 " + n(R[4]) + ") 다름 " + R[5] + "/" + R[6]
                + " | 글자 " + n(TextRun) + " 쉼 " + n(TextSkip) + " | 스크롤 " + n(ScrollRun) + " 쉼 " + n(ScrollSkip) + " | 크기 " + n(ScalerRun) + " 쉼 " + n(ScalerSkip) + " | 이벤트 " + n(EventRun) + " 쉼 " + n(EventSkip) + " | 편집기 " + n(EditorRun) + " 쉼 " + n(EditorSkip) + " | 대조 다름 " + Wrong + "/" + Checked;
            TextRun = TextSkip = ScrollRun = ScrollSkip = ScalerRun = ScalerSkip = EventRun = EventSkip = EditorRun = EditorSkip = 0; return s;
        }
#endif
    }
}
