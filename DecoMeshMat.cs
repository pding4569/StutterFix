using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    // 장식마다 새로 만들던 메시용 재질을 하나로 같이 쓴다.
    //
    // 게임 scrVisualDecoration.SetBlendMode(None) 은 장식마다 new Material(visualDecoShader) 를 만들어 meshRenderer 에 끼운다(Arche 2만 8,828개, 약 165ms).
    // 이 재질은 만든 뒤 아무도 고치지 않는다: 쓰는 곳(UpdateShader)은 모두 meshRenderer.material 이고, 유니티는 그때 이 재질을 베껴
    // 그 렌더러만의 복사본을 만든다. 블렌드 효과(RendererExtension)도 sharedMaterials 를 갈아 끼우기만 하고 자기 blendMaterial 만 고친다.
    // 메시가 켜지는 곳(EnableMeshRenderer(true))도 .material 을 쓴 바로 뒤라, 원본이 그대로 그려지는 일이 없다(그리기 순서의 재질 번호도 복사본 것).
    // 그래서 원본은 하나면 된다. 지난 맵의 재질을 지우는 일(LeakGuard)도 그만큼 줄어든다.
    // 확인: 시험 명령 decomeshmat (원본이 새 재질과 같은 값인지, 원본을 그대로 그리는 렌더러가 있는지).
    internal static class DecoMeshMat
    {
        private const string Owner = "StutterFix.decomeshmat", Slot = "StutterFix.DecoMeshMat";
        internal static bool Enabled = true;
        internal static long Given, Fresh;
        private static Material one;
        private static Shader oneShader;
        private static Harmony harmony;
        private static int sites;

        internal static bool IsShared(Material m) => (object)m != null && (object)m == (object)one;

        internal static void Configure(bool on)
        {
            if (on == (harmony != null)) return;
            if (!on) { Uninstall(); return; }
            var h = new Harmony(Owner);
            try
            {
                var target = AccessTools.DeclaredMethod(typeof(scrVisualDecoration), nameof(scrVisualDecoration.SetBlendMode), new[] { typeof(DecorationBlendMode) });
                if (target == null) throw new MissingMethodException("SetBlendMode");
                sites = 0;
                h.Hook(target, transpiler: new HarmonyMethod(typeof(DecoMeshMat), nameof(Transpile)));
                if (sites != 1) throw new InvalidOperationException("SetBlendMode 의 새 재질 자리 " + sites + "곳");
                harmony = h;
                // 모드를 다시 불러와도(Ctrl+F5) 이미 장식들이 쓰고 있는 것을 이어서 쓴다: 새로 만들면 옛것을 장식마다의 재질로 보고 지우게 된다
                one = AppDomain.CurrentDomain.GetData(Slot) as Material; oneShader = one ? one.shader : null;
            }
            catch (Exception ex) { try { h.Unhook(Owner); } catch { } harmony = null; Lg.I("[메시 재질] 설치 안 함: " + ex.Message); }
        }

        // 재질은 지우지 않는다: 살아 있는 장식들이 계속 쓴다
        internal static void Uninstall() { var h = harmony; harmony = null; h?.Unhook(Owner); }

        private static IEnumerable<CodeInstruction> Transpile(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var make = AccessTools.Constructor(typeof(Material), new[] { typeof(Shader) });
            foreach (var i in code)
                if (i.opcode == OpCodes.Newobj && Equals(i.operand, make)) { i.opcode = OpCodes.Call; i.operand = AccessTools.DeclaredMethod(typeof(DecoMeshMat), nameof(Make)); sites++; }
            return code;
        }

        public static Material Make(Shader shader)
        {
            if (!Enabled || !shader) { Fresh++; return new Material(shader); }
            if (!one)
            {
                one = new Material(shader) { hideFlags = HideFlags.HideAndDontSave }; oneShader = shader;
                AppDomain.CurrentDomain.SetData(Slot, one);
            }
            if ((object)shader != (object)oneShader) { Fresh++; return new Material(shader); }
            Given++;
            return one;
        }

#if AUTOTEST
        private static readonly AccessTools.FieldRef<scrVisualDecoration, Material> field = AccessTools.FieldRefAccess<scrVisualDecoration, Material>("meshRendererMat");
        // 원본을 끼고 있고 메시가 꺼진 장식
        private static scrVisualDecoration Pick(int skip)
        {
            foreach (var v in Resources.FindObjectsOfTypeAll<scrVisualDecoration>())
                if (v && v.gameObject.scene.IsValid() && v.meshRenderer && ReferenceEquals(v.meshRenderer.sharedMaterial, one) && !v.meshRenderer.gameObject.activeInHierarchy && skip-- == 0) return v;
            return null;
        }
        internal static string Command()
        {
            int all = 0, shared = 0, own = 0, none = 0, copied = 0, live = 0, liveRaw = 0;
            foreach (var v in Resources.FindObjectsOfTypeAll<scrVisualDecoration>())
            {
                if (!v || !v.gameObject.scene.IsValid()) continue;
                all++;
                var f = field(v); if ((object)f == null) none++; else if (IsShared(f)) shared++; else own++;
                var r = v.meshRenderer; if (!r) continue;
                var now = r.sharedMaterial; bool on = r.enabled && r.gameObject.activeInHierarchy;
                if (now && !ReferenceEquals(now, f)) copied++;
                if (on) { live++; if (now && ReferenceEquals(now, f)) liveRaw++; }
            }
            string same = "없음";
            if (one)
            {
                var fresh = new Material(oneShader) { hideFlags = HideFlags.HideAndDontSave };
                bool ok = fresh.ComputeCRC() == one.ComputeCRC() && fresh.renderQueue == one.renderQueue && fresh.shader == one.shader && fresh.shaderKeywords.Length == one.shaderKeywords.Length && !one.mainTexture;
                same = ok ? "같음" : "다름";
                // 메시가 켜지는 경로(UpdateShader)가 하는 일을 직접 해 본다: .material 은 복사본이어야 하고, 고쳐도 원본과 다른 장식은 그대로여야 한다
                var a = Pick(0); var c = Pick(1);
                if (a && c)
                {
                    int before = one.ComputeCRC(); var ra = a.meshRenderer; var rc = c.meshRenderer;
                    var m = ra.material; m.mainTexture = Texture2D.whiteTexture; m.SetColor(scrDecorationManager.ShaderProperty_Color, new Color(.3f, .6f, .1f, .5f)); m.SetFloat(scrDecorationManager.ShaderProperty_Opacity, .25f);
                    bool own1 = !ReferenceEquals(m, one) && ReferenceEquals(ra.material, m), kept = one.ComputeCRC() == before && !one.mainTexture, other = ReferenceEquals(rc.sharedMaterial, one);
                    bool changed = m.ComputeCRC() != before;
                    ra.material = one; bool back = ReferenceEquals(ra.sharedMaterial, one); UnityEngine.Object.DestroyImmediate(m);
                    same += " | 복사본 검사: 따로 생김 " + own1 + ", 복사본 바뀜 " + changed + ", 원본 그대로 " + kept + ", 다른 장식 그대로 " + other + ", 되돌림 " + back;
                }
                UnityEngine.Object.DestroyImmediate(fresh);
            }
            return "장식 " + all + " | 같이 쓰는 원본 " + shared + " 따로 만든 것 " + own + " 아직 없음 " + none + " | 원본 아닌 재질을 낀 메시 " + copied + " | 켜진 메시 " + live + " 그중 원본을 그대로 그리는 것 " + liveRaw
                + " | 원본과 새 재질 " + same + " | 준 횟수 " + Given + " 새로 만든 횟수 " + Fresh + " | " + Order();
        }

        // 그리기 순서 지문: 장식 차례대로 그림 재질 번호의 등수를 모은다(번호 자체는 판마다 다르다). 재질을 덜 만들어도 등수가 같아야 한다
        private static string Order()
        {
            var ids = new List<int>(); var names = new List<int>();
            var mgr = scrDecorationManager.instance; if (!mgr) return "순서 지문 없음";
            foreach (var d in mgr.allDecorations)
            {
                var v = d as scrVisualDecoration; var m = v && v.spriteRenderer ? v.spriteRenderer.sharedMaterial : null;
                ids.Add(m ? m.GetInstanceID() : 0); names.Add(m && m.shader ? Animator.StringToHash(m.shader.name) : 0);
            }
            var rank = new Dictionary<int, int>(); foreach (var id in ids.Distinct().OrderBy(x => x)) rank[id] = rank.Count;
            ulong h = 1469598103934665603UL; for (int i = 0; i < ids.Count; i++) { h = (h ^ (uint)rank[ids[i]]) * 1099511628211UL; h = (h ^ (uint)names[i]) * 1099511628211UL; }
            return "순서 지문 " + h.ToString("X16") + " (장식 " + ids.Count + ", 재질 " + rank.Count + "종)";
        }
#endif
    }
}
