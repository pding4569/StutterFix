using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

namespace StutterFix
{
    // 장식 이미지 이름이 "prefab:" 으로 시작하는지 보는 곳(scrDecoration.Setup 두 곳, scrDecorationManager.CreateDecoration,
    // scnGame.UpdateDecorationObjects)이 모두 현재 문화권 비교(CurrentCultureIgnoreCase)라 한 번에 약 1.7us(Mono SimpleCollator).
    // Arche 장식 2만 8천 개를 열 때 약 60ms. 첫 글자가 p/P 가 아닌 ASCII 영문·숫자면 문화권 비교로도 접두어가 될 수 없으므로
    // 바로 false, 나머지(빈 문자열, p 로 시작, ASCII 밖 글자)는 원래 비교를 그대로 부른다.
    internal static class PrefabCheck
    {
        internal static bool Enabled = true;
        internal static int Sites, Fast, Slow;
#if AUTOTEST
        internal static bool Verify = false; internal static int VerifyDiff;   // 시험 빌드 대조(다름 0 확인됨). 켜 두면 시험 빌드의 열기 시간을 부풀려(DD 약 0.4초) 기본 끔, sfield 로 켬
#endif
        private static readonly MethodInfo startsWith = AccessTools.Method(typeof(string), nameof(string.StartsWith), new[] { typeof(string), typeof(StringComparison) });

        internal static void Install(Harmony h)
        {
            if (!Enabled || startsWith == null) return;
            var targets = new List<MethodBase>();
            void add(Type t, string name) { foreach (var m in t.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)) if (m.Name == name && !m.IsAbstract) targets.Add(m); }
            add(typeof(scrDecoration), "Setup"); add(typeof(scrDecorationManager), "CreateDecoration"); add(typeof(scnGame), "UpdateDecorationObjects");
            var tr = new HarmonyMethod(typeof(PrefabCheck), nameof(Transpiler));
            foreach (var m in targets) try { h.Patch(m, transpiler: tr); } catch (Exception e) { Lg.I("[prefab 비교] " + m.DeclaringType.Name + "." + m.Name + " 실패: " + e.Message); }
            Lg.I("[prefab 비교] 바꾼 곳 " + Sites + "개 (" + targets.Count + "개 함수)");
        }

        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
        {
            var list = new List<CodeInstruction>(code);
            var helper = AccessTools.Method(typeof(PrefabCheck), nameof(StartsWith));
            for (int i = 2; i < list.Count; i++)
            {
                if (!list[i].Calls(startsWith)) continue;
                if (!(list[i - 2].opcode == OpCodes.Ldstr && (string)list[i - 2].operand == "prefab:")) continue;
                var c = list[i - 1]; if (!(c.opcode == OpCodes.Ldc_I4_1 || (c.opcode == OpCodes.Ldc_I4 || c.opcode == OpCodes.Ldc_I4_S) && Convert.ToInt32(c.operand) == 1)) continue;
                list[i].opcode = OpCodes.Call; list[i].operand = helper; Sites++;
            }
            return list;
        }

        public static bool StartsWith(string s, string prefix, StringComparison c)
        {
            if (s == null) throw new NullReferenceException();
            if (s.Length > 0)
            {
                char ch = s[0];
                if (ch != 'p' && ch != 'P' && (ch >= 'a' && ch <= 'z' || ch >= 'A' && ch <= 'Z' || ch >= '0' && ch <= '9'))
                {
                    Fast++;
#if AUTOTEST
                    if (Verify && s.StartsWith(prefix, c)) VerifyDiff++;
#endif
                    return false;
                }
            }
            Slow++;
            return s.StartsWith(prefix, c);
        }
    }
}
