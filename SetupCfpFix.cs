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
            Lg.I("[장식 설정] 카메라 필터 목록 만들기 가볍게 (바꾼 곳 " + replaced + ", 경로 기억 " + pathReplaced + ")");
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
            // 12-16: 이미지·스프라이트 장식마다 Path.Combine(Path.GetDirectoryName(ADOBase.levelPath), 이름) 을 새로 계산한다
            // (Arche 맵 열기 표본: Setup 안 GetDirectoryName 5.4% + Combine 1.9%). 같은 입력이면 결과도 같으므로 기억한 값을 돌려준다.
            if (PathMemo)
            {
                var dirName = AccessTools.Method(typeof(System.IO.Path), nameof(System.IO.Path.GetDirectoryName), new[] { typeof(string) });
                var combine = AccessTools.Method(typeof(System.IO.Path), nameof(System.IO.Path.Combine), new[] { typeof(string), typeof(string) });
                for (int i = 0; i < list.Count; i++)
                {
                    if (list[i].opcode != OpCodes.Call) continue;
                    if (Equals(list[i].operand, dirName)) { list[i].operand = AccessTools.Method(typeof(SetupCfpFix), nameof(DirName)); pathReplaced++; }
                    else if (Equals(list[i].operand, combine)) { list[i].operand = AccessTools.Method(typeof(SetupCfpFix), nameof(Combine)); pathReplaced++; }
                }
            }
            return list;
        }
        internal static bool PathMemo = true; private static int pathReplaced;
        private static string dnIn, dnOut;
        public static string DirName(string p)
        {
            if (p != null && dnIn != null && string.Equals(p, dnIn, StringComparison.Ordinal)) return dnOut;
            string r = System.IO.Path.GetDirectoryName(p);   // 예외는 원래와 같이
            if (p != null) { dnIn = p; dnOut = r; }
            return r;
        }
        private static string cbDir; private static readonly Dictionary<string, string> cb = new Dictionary<string, string>(StringComparer.Ordinal);
        public static string Combine(string a, string b)
        {
            if (a == null || b == null) return System.IO.Path.Combine(a, b);
            if (cbDir == null || !string.Equals(a, cbDir, StringComparison.Ordinal)) { cb.Clear(); cbDir = a; }
            string r;
            if (cb.TryGetValue(b, out r)) return r;
            r = System.IO.Path.Combine(a, b);
            if (cb.Count < 200000) cb[b] = r;
            return r;
        }
        private static readonly FieldInfo labelsField = AccessTools.Field(typeof(CodeInstruction), "labels");
        internal static System.Collections.IList Labels(CodeInstruction c) => (System.Collections.IList)labelsField.GetValue(c);
        private static readonly Dictionary<Type, bool> isCfp = new Dictionary<Type, bool>();
        private static readonly List<MonoBehaviour> tmp = new List<MonoBehaviour>();
        [ThreadStatic] private static List<MonoBehaviour> components;

        internal static void ClearComponentBuffer() => components = null;

        public static MonoBehaviour[] Cfp(Component d)
        {
            if (!LoadWSetupFast.Use(LoadWSetupFast.Parts.Filters))
            {
                var all = d.GetComponents<MonoBehaviour>();
                tmp.Clear();
                foreach (var c in all)
                    if (IsCameraFilter(c)) tmp.Add(c);
                return tmp.ToArray();
            }
            var buffer = components ?? new List<MonoBehaviour>();
            components = null;
            try
            {
                d.GetComponents(buffer);
                int count = 0;
                for (int i = 0; i < buffer.Count; i++)
                {
                    var c = buffer[i];
                    if (IsCameraFilter(c)) buffer[count++] = c;
                }
                buffer.RemoveRange(count, buffer.Count - count);
                var result = buffer.ToArray();
#if AUTOTEST
                LoadWSetupFast.FilterLists++;
#endif
                return result;
            }
            finally
            {
                buffer.Clear();
                if (LoadWSetupFast.Use(LoadWSetupFast.Parts.Filters)) components = buffer;
            }
        }

        private static bool IsCameraFilter(MonoBehaviour component)
        {
            var t = component.GetType();   // 원래와 같이 빠진 스크립트(null)면 여기서 예외
            if (!isCfp.TryGetValue(t, out bool yes)) isCfp[t] = yes = t.Name.StartsWith("CameraFilterPack_");
            return yes;
        }
    }
}
