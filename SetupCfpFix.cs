using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    // scrDecoration.Setup 끝의 cfpCache = GetComponents<MonoBehaviour>().Where(형식 이름이 "CameraFilterPack_" 로 시작).ToArray() 를
    // 같은 순서·같은 비교(string.StartsWith(string))로, 형식마다 비교 결과만 기억하는 함수로 바꾼다(LINQ 반복자·대리자 없음).
    // 12-15 Arche 맵 열기 표본: 장식 2만 8천 개 Setup 중 약 0.11초.
    internal static class SetupCfpFix
    {
        internal static bool Enabled = true;
        private static int replaced;
        internal static void Install(Harmony h)
        {
            var m = AccessTools.Method(typeof(scrDecoration), "Setup");
            if (m == null) return;
            h.Patch(m, transpiler: new HarmonyMethod(typeof(SetupCfpFix), nameof(Transpiler)));
            Lg.I("[장식 설정] 카메라 필터 목록 만들기 가볍게 (바꾼 곳 " + replaced + ")");
        }
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> ins)
        {
            var list = new List<CodeInstruction>(ins);
            if (!Enabled) return list;
            var getComps = AccessTools.Method(typeof(Component), nameof(Component.GetComponents), Type.EmptyTypes).MakeGenericMethod(typeof(MonoBehaviour));
            var toArray = AccessTools.Method(typeof(System.Linq.Enumerable), nameof(System.Linq.Enumerable.ToArray)).MakeGenericMethod(typeof(MonoBehaviour));
            var field = AccessTools.Field(typeof(scrDecoration), "cfpCache");
            for (int i = 0; i < list.Count; i++)
            {
                if (!(list[i].opcode == OpCodes.Call || list[i].opcode == OpCodes.Callvirt) || !Equals(list[i].operand, getComps)) continue;
                int j = i + 1;
                while (j < list.Count && j < i + 16 && !((list[j].opcode == OpCodes.Call) && Equals(list[j].operand, toArray))) j++;
                if (j >= list.Count || j >= i + 16 || j + 1 >= list.Count || list[j + 1].opcode != OpCodes.Stfld || !Equals(list[j + 1].operand, field)) continue;
                // 범위 밖에서 범위 안으로 뛰어드는 곳이 없어야 한다
                var inside = new HashSet<object>(); for (int k = i + 1; k <= j; k++) foreach (object l in Labels(list[k])) inside.Add(l);
                bool jumpIn = false;
                for (int k = 0; k < list.Count && !jumpIn; k++)
                {
                    if (k > i && k <= j) continue;
                    object op = list[k].operand;
                    if (op == null) continue;
                    if (inside.Contains(op)) jumpIn = true;
                    else if (op is Array arr) foreach (object x in arr) if (inside.Contains(x)) jumpIn = true;
                }
                if (jumpIn) continue;
                list[i].opcode = OpCodes.Call; list[i].operand = AccessTools.Method(typeof(SetupCfpFix), nameof(Cfp));
                for (int k = i + 1; k <= j; k++) { list[k].opcode = OpCodes.Nop; list[k].operand = null; Labels(list[k]).Clear(); }
                replaced++;
                break;
            }
            return list;
        }
        private static readonly FieldInfo labelsField = AccessTools.Field(typeof(CodeInstruction), "labels");
        private static System.Collections.IList Labels(CodeInstruction c) => (System.Collections.IList)labelsField.GetValue(c);
        private static readonly Dictionary<Type, bool> isCfp = new Dictionary<Type, bool>();
        private static readonly List<MonoBehaviour> tmp = new List<MonoBehaviour>();
        public static MonoBehaviour[] Cfp(Component d)
        {
            var all = d.GetComponents<MonoBehaviour>();
            tmp.Clear();
            for (int k = 0; k < all.Length; k++)
            {
                var c = all[k];
                var t = c.GetType();   // 원래와 같이 빠진 스크립트(null)면 여기서 예외
                bool yes;
                if (!isCfp.TryGetValue(t, out yes)) { yes = t.Name.StartsWith("CameraFilterPack_"); isCfp[t] = yes; }
                if (yes) tmp.Add(c);
            }
            return tmp.ToArray();
        }
    }
}
