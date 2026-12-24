using System;
using HarmonyLib;

namespace StutterFix
{
    // 게임의 값비싼 "읽기 전용" 속성을 입력이 같을 때 기억해 둔 결과로 돌려준다(2026-12-10).
    //
    // GCS.isDev = Application.isEditor || GCS.devList(long[]).Contains(DiscordController.currentUserID)(LINQ, 부를 때마다 할당)
    //             || GCS.steamBranchName == "...".
    // scrVfxPlus.Update -> Persistence.forceVisualSettings 가 프레임마다 부른다. PLUM MEGAMIX 40초: 메인 스레드 2.7%
    // (곡 중에는 GC 가 멈춰 할당이 새 힙 블록 0 채우기·빈 목록 만들기로 이어져 비싸다). 다른 맵 0.03~0.18%.
    // 입력(사용자 ID 값, 브랜치 문자열 참조, 목록 배열 참조)이 지난번과 같으면 지난 결과를 쓴다. 다르면 원래 함수가 계산한다.
    internal static class GameMemo
    {
        internal static bool Enabled = true;
        internal static long Hits, Misses;
        static AccessTools.FieldRef<long> userId; static AccessTools.FieldRef<string> branch; static AccessTools.FieldRef<long[]> devList;
        static bool has, val; static long kId; static string kBranch; static long[] kList;

        // ---- 화면 필터가 매 프레임 묻는 "이 그래픽 카드가 이 렌더 텍스처 형식을 지원하나" ----
        // PostEffectsBase.CheckSupport(두 번)·CameraMotionBlur.OnRenderImage(한 번)이 프레임마다 SystemInfo.SupportsRenderTextureFormat 을 부른다.
        // 안에서 Enum.IsDefined(할당)로 이름 목록을 뒤지고 엔진에 묻는다. 답은 그래픽 장치에 달려 있어 게임이 켜져 있는 동안 같다.
        // Timeline 프레임 1.25ms 중 0.011ms (12-24).
        static readonly byte[] rtKnown = new byte[64]; internal static long RtHits; static int rtSwapped;
        public static bool SupportsRt(UnityEngine.RenderTextureFormat f)
        {
            int i = (int)f; if (!Enabled || (uint)i >= 64u) return UnityEngine.SystemInfo.SupportsRenderTextureFormat(f);
            byte v = rtKnown[i]; if (v == 0) rtKnown[i] = v = (byte)(UnityEngine.SystemInfo.SupportsRenderTextureFormat(f) ? 1 : 2); else RtHits++;
            return v == 1;
        }
        public static System.Collections.Generic.IEnumerable<CodeInstruction> RtTranspiler(System.Collections.Generic.IEnumerable<CodeInstruction> code)
        {
            var ask = AccessTools.Method(typeof(UnityEngine.SystemInfo), "SupportsRenderTextureFormat"); var mine = AccessTools.Method(typeof(GameMemo), nameof(SupportsRt));
            foreach (var c in code) { if (ask != null && c.Calls(ask)) { c.opcode = System.Reflection.Emit.OpCodes.Call; c.operand = mine; rtSwapped++; } yield return c; }
        }
        static void InstallRt(Harmony h)
        {
            try
            {
                var b = TypeNames.Find("UnityStandardAssets.ImageEffects.PostEffectsBase"); var m = TypeNames.Find("UnityStandardAssets.ImageEffects.CameraMotionBlur"); rtSwapped = 0;
                var one = b == null ? null : AccessTools.DeclaredMethod(b, "CheckSupport", new[] { typeof(bool) }); var two = m == null ? null : AccessTools.DeclaredMethod(m, "OnRenderImage");
                var t = new HarmonyMethod(typeof(GameMemo), nameof(RtTranspiler)); if (one != null) h.Hook(one, transpiler: t); if (two != null) h.Hook(two, transpiler: t);
                Lg.I("[값 기억] 렌더 텍스처 형식 지원 묻기 " + rtSwapped + "곳");
            }
            catch (Exception e) { Lg.I("[값 기억] 형식 지원 기억 설치 실패, 원래대로: " + e.Message); }
        }

        internal static void Install(Harmony h)
        {
            InstallRt(h);
            var getter = AccessTools.PropertyGetter(typeof(GCS), "isDev");
            var fId = AccessTools.Field(typeof(DiscordController), "currentUserID");
            var fBr = AccessTools.Field(typeof(GCS), "steamBranchName");
            var fList = AccessTools.Field(typeof(GCS), "devList");
            if (getter == null || fId == null || fBr == null || fList == null || fId.FieldType != typeof(long) || fBr.FieldType != typeof(string) || fList.FieldType != typeof(long[]))
            { Lg.I("[값 기억] GCS.isDev 입력을 못 찾음 - 원래대로"); return; }
            userId = AccessTools.StaticFieldRefAccess<long>(fId); branch = AccessTools.StaticFieldRefAccess<string>(fBr); devList = AccessTools.StaticFieldRefAccess<long[]>(fList);
            has = false;
            h.Hook(getter, prefix: new HarmonyMethod(typeof(GameMemo), nameof(IsDevPrefix)), postfix: new HarmonyMethod(typeof(GameMemo), nameof(IsDevPostfix)));
        }

        public static bool IsDevPrefix(ref bool __result)
        {
            if (!Enabled || !has) return true;
            if (userId() != kId || !ReferenceEquals(branch(), kBranch) || !ReferenceEquals(devList(), kList)) { has = false; return true; }
            Hits++; __result = val; return false;
        }
        public static void IsDevPostfix(bool __result)
        {
            if (!Enabled || has) return;
            Misses++; val = __result; kId = userId(); kBranch = branch(); kList = devList(); has = true;
        }
        internal static string State() { return "enabled=" + Enabled + " isDev hits=" + Hits + " misses=" + Misses + " value=" + val + " rtHits=" + RtHits + " | guiGate=" + GuiGate + " gated=" + gated + " gatedFrames=" + GatedFrames; }

        // ---- UMM 창이 닫혀 있을 때 유니티의 GUILayout 준비 건너뛰기 ----
        // UMM UI 컴포넌트에 OnGUI 가 있어 유니티가 프레임마다(Layout·Repaint 등 이벤트마다) GUILayoutUtility.Begin 으로 레이아웃 캐시를 만든다(할당).
        // UMM 창·팝업·모드 창(Window_GUI)이 모두 닫혀 있으면 OnGUI 는 아무것도 그리지 않는다. 곡 재생 중 그때만 useGUILayout=false 로 두고,
        // 하나라도 열리면 카메라 렌더 직전(= 그 프레임 OnGUI 전, UMM 단축키는 Update 에서 바뀜)에 되돌린다.
        // PLUM MEGAMIX 40초: GUILayoutUtility.Begin 4.5%(할당이 비싼 구간), 다른 맵 0.2~0.4%.
        internal static bool GuiGate = true; internal static long GatedFrames;
        static bool gateHooked, gated; static int gateFrame = -1;
        static UnityEngine.MonoBehaviour ummUi; static System.Reflection.FieldInfo fPopups, fWindows; static AccessTools.FieldRef<object> popups, windows; static System.Reflection.PropertyInfo pWinOpened, pPopOpened; static bool gateBroken;
        internal static void InstallGuiGate()
        {
            if (gateHooked) return;
            try
            {
                var uiT = typeof(UnityModManagerNet.UnityModManager.UI);
                fPopups = AccessTools.Field(uiT, "mPopupList");
                var winT = AccessTools.Inner(uiT, "Window_GUI"); var popT = AccessTools.Inner(uiT, "PopupWindow");
                fWindows = winT != null ? AccessTools.Field(winT, "mList") : null;
                pWinOpened = winT != null ? AccessTools.Property(winT, "Opened") : null; pPopOpened = popT != null ? AccessTools.Property(popT, "Opened") : null;
                if (fPopups == null || fWindows == null || pWinOpened == null || pPopOpened == null) { Lg.I("[GUI 준비 건너뛰기] UMM 구조가 달라 끔"); return; }
                popups = AccessTools.StaticFieldRefAccess<object>(fPopups); windows = AccessTools.StaticFieldRefAccess<object>(fWindows);
                UnityEngine.Camera.onPreCull += GatePreCull; gateHooked = true;
            }
            catch (Exception e) { Lg.I("[GUI 준비 건너뛰기] 설치 실패: " + e.Message); }
        }
        internal static void UninstallGuiGate()
        {
            if (gateHooked) { UnityEngine.Camera.onPreCull -= GatePreCull; gateHooked = false; }
            SetGated(false);
        }
        static void SetGated(bool on)
        {
            if (gated == on) return;
            try { if (ummUi) { ummUi.useGUILayout = !on; ScriptRest.UmmGui(ummUi, on); } gated = on; } catch { gated = false; }
        }
        static bool AnyOpen(System.Collections.IList list, System.Reflection.PropertyInfo opened)
        {
            if (list == null) return false;
            for (int i = 0; i < list.Count; i++) { var o = list[i]; if (o != null && (bool)opened.GetValue(o)) return true; }
            return false;
        }
        // UMM 의 OnGUI 는 창이 닫혀 있어도 다른 모드의 OnFixedGUI 를 부른다. 그런 모드가 하나라도 있으면 손대지 않는다
        static bool FixedGui() { var l = UnityModManagerNet.UnityModManager.modEntries; for (int i = 0; i < l.Count; i++) if (l[i].OnFixedGUI != null && l[i].Active) return true; return false; }
        static void GatePreCull(UnityEngine.Camera c)
        {
            int fc = UnityEngine.Time.frameCount; if (fc == gateFrame) return; gateFrame = fc;
            if (gateBroken) return;
            try
            {
                if (!ummUi) { ummUi = UnityModManagerNet.UnityModManager.UI.Instance; if (!ummUi) return; }
                var ctl = scrController.instance;
                bool want = GuiGate && Hitch.Playing && ctl && !ctl.paused && !FixedGui() && !UnityModManagerNet.UnityModManager.UI.Instance.Opened
                    && !AnyOpen(popups() as System.Collections.IList, pPopOpened) && !AnyOpen(windows() as System.Collections.IList, pWinOpened);
                SetGated(want); if (gated) { GatedFrames++; ScriptRest.UmmGui(ummUi, true); }
            }
            catch (Exception e) { gateBroken = true; SetGated(false); Lg.I("[GUI 준비 건너뛰기] 오류로 끔: " + e.Message); }
        }
    }
}
