using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    // 편집기 들어가기: scnEditor.SetupHelpMenu 가 단축키 도움말 탭마다 Canvas.ForceUpdateCanvases() 를 불러 편집기 UI 전체 레이아웃을 탭 수만큼 다시 계산했다
    // (12-15 Arche 편집기 들어가기 표본 약 1.9초). 반복문 안에서 크기·위치를 읽는 코드가 없으므로 마지막 탭에서 한 번만 부른다(뒤의 SetActive(false) 전, 원래 마지막 호출과 같은 자리).
    internal static class HelpMenuFix
    {
        internal static bool Enabled = true;
        private static int calls, total;
        private static FieldInfo dictField;
        internal static void Install(Harmony h)
        {
            var m = AccessTools.Method(typeof(scnEditor), "SetupHelpMenu");
            dictField = AccessTools.Field(typeof(scnEditor), "shortcutsDictionary");
            if (m == null || dictField == null) { Lg.I("[편집기] 도움말 메뉴: 게임 코드 모양이 달라 끔"); return; }
            h.Patch(m, prefix: new HarmonyMethod(typeof(HelpMenuFix), nameof(Prefix)), transpiler: new HarmonyMethod(typeof(HelpMenuFix), nameof(Transpiler)));
        }
        public static void Prefix(scnEditor __instance)
        {
            calls = 0;
            try { total = (dictField.GetValue(__instance) as ICollection)?.Count ?? -1; } catch { total = -1; }
        }
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> ins)
        {
            var force = AccessTools.Method(typeof(Canvas), nameof(Canvas.ForceUpdateCanvases));
            int n = 0;
            foreach (var c in ins)
            {
                if (c.opcode == OpCodes.Call && ReferenceEquals(c.operand, force)) { c.operand = AccessTools.Method(typeof(HelpMenuFix), nameof(ForceOnLast)); n++; }
                yield return c;
            }
            if (n != 1) Lg.I("[편집기] 도움말 메뉴: ForceUpdateCanvases 호출 " + n + "곳(예상 1)");
        }
        public static void ForceOnLast()
        {
            calls++;
            if (!Enabled || total <= 0 || calls >= total) Canvas.ForceUpdateCanvases();
        }
#if AUTOTEST
        // 자동 시험 helpdump: 도움말 탭·내용의 변환·크기·글자 해시
        internal static string Dump()
        {
            var ed = scnEditor.instance; if (ed == null) return "편집기 없음";
            var sb = new StringBuilder();
            foreach (var root in new[] { ed.shortcutTabsContainer, ed.shortcutContentContainer })
                foreach (var rt in root.GetComponentsInChildren<RectTransform>(true))
                {
                    sb.Append(rt.name).Append('|').Append(rt.gameObject.activeSelf).Append('|').Append(rt.anchoredPosition.ToString("F3")).Append('|').Append(rt.sizeDelta.ToString("F3")).Append('|').Append(rt.rect.ToString("F3"));
                    var t = rt.GetComponent<TMPro.TMP_Text>();
                    if (t != null) sb.Append('|').Append(t.text).Append('|').Append(t.textInfo?.characterCount ?? -1).Append('|').Append(t.preferredHeight.ToString("F3"));
                    sb.Append('\n');
                }
            try { System.IO.File.WriteAllText(System.IO.Path.Combine("D:/SteamLibrary/steamapps/common/A Dance of Fire and Ice/Mods/StutterFix", "helpdump-" + (Enabled ? "on" : "off") + ".txt"), sb.ToString()); } catch { }
            using (var sha = System.Security.Cryptography.SHA256.Create())
                return "rows=" + sb.ToString().Split('\n').Length + " sha256=" + BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString()))).Replace("-", "").Substring(0, 16);
        }
#endif
    }
}
