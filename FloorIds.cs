using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    // 게임의 타일(scrFloor) 함수가 재질 값을 글자 이름으로 쓰는 것을 번호로 쓰게 한다.
    //
    // material.SetTexture("_MainTex", t) 는 유니티 안에서 SetTexture(Shader.PropertyToID("_MainTex"), t) 다. 이름마다 글자를 엔진에 넘겨
    // 번호를 찾는다. SetTrackStyle 은 타일 하나에 여덟 번 부르고, 곡 중 색 바꾸기가 타일 수천 개를 칠한다.
    // 번호는 게임을 켠 동안 바뀌지 않으므로, 설치할 때 한 번 찾아 같은 함수의 번호 판을 부르게 바꾼다(결과는 같은 호출).
    // 함수 안의 재질 호출이 하나라도 "글자 상수 + 값" 모양이 아니면 그 함수는 건드리지 않는다.
    internal static class FloorIds
    {
        internal static bool Enabled = true;
        internal static int Methods, Calls;

        internal static void Install(Harmony h)
        {
            Methods = Calls = 0;
            if (!Enabled) return;
            // 직접 부르면 ILGenerator 형식을 못 찾아 컴파일이 안 된다(netstandard 참조) -> 리플렉션으로
            var read = Array.Find(typeof(PatchProcessor).GetMethods(), x => { var q = x.GetParameters(); return x.Name == "GetOriginalInstructions" && q.Length == 2 && !q[1].IsOut; });
            if (read == null) { Lg.I("[타일 재질] 코드 읽기 함수 없음 - 원래대로"); return; }
            foreach (var m in typeof(scrFloor).GetMethods(AccessTools.allDeclared))
            {
                if (m.IsAbstract || m.IsGenericMethod || m.GetMethodBody() == null) continue;
                try
                {
                    if (Plan((List<CodeInstruction>)read.Invoke(null, new object[] { m, null })) == null) continue;
                    h.Patch(m, transpiler: new HarmonyMethod(typeof(FloorIds), nameof(Transpiler)));
                }
                catch (Exception ex) { Lg.I("[타일 재질] " + m.Name + " 원래대로: " + ex.Message); }
            }
            Lg.I("[타일 재질] 이름 대신 번호로 부름: 함수 " + Methods + "개, 호출 " + Calls + "곳");
        }

        private static MethodInfo ById(MethodInfo m)
        {
            if (m == null || m.DeclaringType != typeof(Material) || m.IsStatic || !m.Name.StartsWith("Set")) return null;
            var p = m.GetParameters();
            if (p.Length != 2 || p[0].ParameterType != typeof(string)) return null;
            return AccessTools.Method(typeof(Material), m.Name, new[] { typeof(int), p[1].ParameterType });
        }

        // 바꿀 자리들 (글자 위치, 호출 위치). 짝이 안 맞으면 null.
        private static List<(int Name, int Call, MethodInfo Target)> Plan(List<CodeInstruction> code)
        {
            var found = new List<(int, int, MethodInfo)>(); int name = -1;
            for (int i = 0; i < code.Count; i++)
            {
                if (code[i].opcode == OpCodes.Ldstr) { name = ((string)code[i].operand).StartsWith("_") ? i : -1; continue; }
                var m = code[i].operand as MethodInfo;
                if ((code[i].opcode != OpCodes.Callvirt && code[i].opcode != OpCodes.Call) || m == null || m.DeclaringType != typeof(Material)) continue;
                var ps = m.GetParameters();
                if (ps.Length == 0 || ps[0].ParameterType != typeof(string)) continue;
                var to = ById(m);
                if (to == null || name < 0) return null;
                found.Add((name, i, to)); name = -1;
            }
            return found.Count > 0 ? found : null;
        }

        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> ins)
        {
            var code = new List<CodeInstruction>(ins);
            var plan = Plan(code);
            if (plan == null) return code;
            foreach (var p in plan)
            {
                code[p.Name].operand = Shader.PropertyToID((string)code[p.Name].operand);
                code[p.Name].opcode = OpCodes.Ldc_I4;
                code[p.Call].operand = p.Target;
            }
            Methods++; Calls += plan.Count;
            return code;
        }

#if AUTOTEST
        // 타일 앞쪽 2,000개에 스타일 다섯 가지를 차례로 입히는 시간. 끝나면 처음 스타일로 돌려 놓는다.
        internal static string Bench()
        {
            var list = ADOBase.lm.listFloors; int n = Math.Min(2000, list.Count); var sw = new System.Diagnostics.Stopwatch(); ulong sum = 14695981039346656037UL; int calls = 0;
            string[] names = { "_TileScale", "_TextureRatio", "_ShadowTune" };
            for (int round = 0; round < 3; round++)
                foreach (TrackStyle style in Enum.GetValues(typeof(TrackStyle)))
                {
                    sw.Start(); for (int i = 0; i < n; i++) list[i].SetTrackStyle(style); sw.Stop(); calls += n;
                    if (round > 0) continue;
                    for (int i = 0; i < n; i++)
                    {
                        var r = list[i].floorRenderer as FloorMeshRenderer; if (r == null) continue; var mat = r.material;
                        foreach (var x in names) sum = (sum ^ (uint)BitConverter.ToInt32(BitConverter.GetBytes(mat.GetFloat(x)), 0)) * 1099511628211UL;
                        sum = (sum ^ (uint)mat.GetColor("_ShadowColor").GetHashCode() ^ (ulong)(uint)mat.GetInt("_Sprite")) * 1099511628211UL;
                        foreach (var x in new[] { "_MainTex", "_TileTex", "_PerlinTex" }) foreach (char c in mat.GetTexture(x) ? mat.GetTexture(x).name : "-") sum = (sum ^ c) * 1099511628211UL;
                    }
                }
            for (int i = 0; i < n; i++) list[i].SetTrackStyle(list[i].initialTrackStyle);
            return "STYLE_BENCH methods=" + Methods + " calls=" + Calls + " tiles=" + n + " us_per_tile=" + (sw.Elapsed.TotalMilliseconds * 1000 / calls).ToString("F2") + " values=" + sum.ToString("X16");
        }
#endif
    }
}
