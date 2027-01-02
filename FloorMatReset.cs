using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;

namespace StutterFix
{
    // 타일 초기화의 재질 되돌리기. scrLevelMaker.ResetFloor 는 편집기 재생·나가기마다 모든 타일에 CopyPropertiesFromMaterial 을 부른다
    // (하나 약 8.7us, Lost Requiem 타일 1만 5천 개에 131ms 씩 두 번). 게임이 타일 재질에 쓰는 속성은 아래 이름뿐이므로, 한 번 원래대로
    // 복사한 재질은 이 속성만 원본 값으로 되돌려도 같다.
    //
    // 처음 보는 재질(새 타일, 재질이 바뀐 타일)은 원래 복사. 다른 모드가 다른 속성을 바꿨을 수 있으므로 매번 시작할 때 타일 표본에서
    // 목록 밖의 속성·키워드·그리기 순서를 원본과 비교하고, 하나라도 다르면 이 실행에서는 원래 복사만 쓴다.
    internal static class FloorMatReset
    {
        internal static bool Enabled = true;
        internal static long Fast, Orig, Probed; internal static string Off = "";
        private static readonly string[] written = { "_Color", "_Alpha", "_UV2Offset", "_IconTex", "_IconOutlineTex", "_IconFlipped", "_IconColor", "_IconAngle", "_IconScale", "_CommentColor",
            "_MainTex", "_TileTex", "_TileScale", "_TextureRatio", "_PerlinTex", "_ShadowTune", "_ShadowColor", "_Sprite", "_Flash", "_FlashColor" };
        private sealed class RefEq : IEqualityComparer<Material>
        {
            public bool Equals(Material a, Material b) { return ReferenceEquals(a, b); }
            public int GetHashCode(Material o) { return RuntimeHelpers.GetHashCode(o); }
        }
        private static readonly HashSet<Material> seeded = new HashSet<Material>(new RefEq());
        private static readonly List<Material> order = new List<Material>();
        private static bool installed, ready;
        private static Material source; private static Shader shader;
        private static int[] fId, vId, tId; private static float[] fVal; private static Vector4[] vVal; private static Texture[] tVal;
        private static int[] oF, oV, oT;   // 목록 밖 속성

        internal static void Install(Harmony h)
        {
            installed = false;
            try
            {
                var reset = AccessTools.Method(typeof(scrLevelMaker), "ResetFloor"); var loop = AccessTools.Method(typeof(scrLevelMaker), "InstantiateFloatFloors");
                if (reset == null || loop == null) { Lg.I("[타일 재질] 대상 함수 없음 - 원래대로"); return; }
                h.Hook(reset, transpiler: new HarmonyMethod(typeof(FloorMatReset), nameof(Il)));
                h.Hook(loop, prefix: new HarmonyMethod(typeof(FloorMatReset), nameof(Pass)));
                Lg.I("[타일 재질] 되돌리기 " + (installed ? "설치" : "모양이 달라 원래대로"));
            }
            catch (Exception ex) { Lg.I("[타일 재질] 설치 실패, 원래대로: " + ex.Message); }
        }
        public static IEnumerable<CodeInstruction> Il(IEnumerable<CodeInstruction> ins)
        {
            var code = new List<CodeInstruction>(ins); var copy = AccessTools.Method(typeof(Material), "CopyPropertiesFromMaterial", new[] { typeof(Material) });
            int at = -1, n = 0; for (int i = 0; i < code.Count; i++) if (code[i].Calls(copy)) { at = i; n++; }
            if (n == 1) { code[at].opcode = System.Reflection.Emit.OpCodes.Call; code[at].operand = AccessTools.Method(typeof(FloorMatReset), nameof(Copy)); installed = true; }
            return code;
        }

        // 타일 전체를 다시 만들기 시작할 때: 다음 복사에서 원본 값을 새로 읽는다
        public static void Pass() { ready = false; source = null; }
        internal static void Forget() { seeded.Clear(); order.Clear(); ready = false; source = null; tVal = null; seedFloors = null; }

        // 편집 화면의 쉬는 프레임에 미리 (2026-12-21): 첫 재생은 모든 타일 재질을 원래대로 복사했다(Lost 140ms, 두 번째 재생 31ms).
        // 타일 재질의 목록 밖 속성이 지금 원본과 같으면(Outside, 표본 검사와 같은 비교) 이미 복사한 것과 같으므로 표시만 해 둔다.
        // 재질은 읽기만 한다. 재생 때는 지금처럼 시작마다 표본 검사를 하고, 하나라도 다르면 이 실행에서는 원래 복사만 쓴다.
        internal static bool IdleSeed = true; internal static long IdleSeeded, IdleRejected;
        private static List<scrFloor> seedFloors; private static int seedCount, seedIdx; private static float seedSince;
        private static readonly System.Diagnostics.Stopwatch seedSw = new System.Diagnostics.Stopwatch();
        internal static void IdleTick()
        {
            if (!IdleSeed || !installed || !Enabled || Off != "" || !ADOBase.isLevelEditor) return;
            var ed = scnEditor.instance; if (ed == null || ed.playMode || ADOBase.controller == null) return;
            var floors = ADOBase.lm != null ? ADOBase.lm.listFloors : null; if (floors == null) return;
            if (!ReferenceEquals(floors, seedFloors) || floors.Count != seedCount) { seedFloors = floors; seedCount = floors.Count; seedIdx = 0; seedSince = Time.unscaledTime; return; }
            if (seedIdx >= floors.Count || Time.unscaledTime - seedSince < 1.5f || Time.unscaledDeltaTime > 0.1f) return;
            var data = RDConstants.data; if (data == null) return;
            seedSw.Restart();
            try
            {
                while (seedIdx < floors.Count)
                {
                    var fl = floors[seedIdx++];
                    if (ReferenceEquals(fl, null) || fl == null) continue;
                    var fr = fl.floorRenderer; var m = fr != null ? fr.material : null;
                    if (m == null || seeded.Contains(m)) continue;
                    var src = fr is FloorMeshRenderer ? data.floorMeshDefault : data.floorSpriteDefault;
                    if (src == null) continue;
                    if (!ReferenceEquals(src.shader, shader) || fId == null) { if (!Read(src)) { seedIdx = floors.Count; return; } }
                    if (Outside(m, src) == null) { if (seeded.Add(m)) order.Add(m); IdleSeeded++; } else IdleRejected++;
                    if ((seedIdx & 15) == 0 && seedSw.Elapsed.TotalMilliseconds > 2.0) break;
                }
            }
            finally { source = null; }   // 다음 복사에서 원본 값을 새로 읽게
            if (seedIdx >= floors.Count && Edition.Dev) Lg.I("[타일 재질] 미리 표시 " + IdleSeeded + "개, 다름 " + IdleRejected + "개");
        }

        public static void Copy(Material m, Material src)
        {
            if (!ReferenceEquals(source, src)) { source = src; ready = false; try { ready = Enabled && Off == "" && Read(src) && Probe(src); } catch (Exception ex) { Off = ex.Message; Lg.I("[타일 재질] 끔: " + ex.Message); } }
            if (!ready || !seeded.Contains(m))
            {
                TileSheet.Drop(m); m.CopyPropertiesFromMaterial(src); Orig++;
                if (Enabled && Off == "" && seeded.Add(m)) order.Add(m);
                return;
            }
            if (TileSheet.IsOpen && TileSheet.Defaults(m, fId, fVal, vId, vVal, tId, tVal)) { Fast++; return; }   // 모아서 쓰는 중 (TileSheet)
            for (int i = 0; i < fId.Length; i++) m.SetFloat(fId[i], fVal[i]);
            for (int i = 0; i < vId.Length; i++) m.SetVector(vId[i], vVal[i]);
            for (int i = 0; i < tId.Length; i++) m.SetTexture(tId[i], tVal[i]);
            Fast++;
#if AUTOTEST
            if (Verify) Check(m, src);
#endif
        }

        // Copy 와 같되, 게임이 바로 이어서 쓰는 세 값(타일마다 다른 무늬 자리, 잠깐 넣는 포탈 아이콘과 그 크기)은 처음부터 그 값으로 (TileKeep)
        private static readonly int uvId = Shader.PropertyToID("_UV2Offset"), iconId = Shader.PropertyToID("_IconTex"), iconScaleId = Shader.PropertyToID("_IconScale");
        internal static void CopyTile(Material m, Material src, Vector4 uv, Texture icon, float iconScale)
        {
            if (!ReferenceEquals(source, src) || !ready || !seeded.Contains(m)) 
            {
                Copy(m, src);
                if (TileSheet.IsOpen) { TileSheet.Moved(m, uv, icon, iconScale); return; }   // 모아서 쓰는 중에 재질에 바로 쓰면 창을 닫을 때 기본값으로 덮인다(첫 타일의 무늬 자리)
                m.SetVector(uvId, uv); m.SetTexture(iconId, icon); m.SetFloat(iconScaleId, iconScale); return;
            }
            if (TileSheet.IsOpen && TileSheet.Defaults(m, fId, fVal, vId, vVal, tId, tVal)) { TileSheet.Moved(m, uv, icon, iconScale); Fast++; return; }
            for (int i = 0; i < fId.Length; i++) m.SetFloat(fId[i], fId[i] == iconScaleId ? iconScale : fVal[i]);
            for (int i = 0; i < vId.Length; i++) m.SetVector(vId[i], vId[i] == uvId ? uv : vVal[i]);
            for (int i = 0; i < tId.Length; i++) m.SetTexture(tId[i], tId[i] == iconId ? icon : tVal[i]);
            Fast++;
        }

        private static bool Read(Material src)
        {
            var sh = src.shader;
            if (!ReferenceEquals(sh, shader) || fId == null)
            {
                var names = new HashSet<string>(written); var f = new List<int>(); var v = new List<int>(); var t = new List<int>(); var of = new List<int>(); var ov = new List<int>(); var ot = new List<int>();
                for (int i = 0; i < sh.GetPropertyCount(); i++)
                {
                    int id = sh.GetPropertyNameId(i); bool w = names.Contains(sh.GetPropertyName(i));
                    switch (sh.GetPropertyType(i))
                    {
                        case ShaderPropertyType.Float: case ShaderPropertyType.Range: (w ? f : of).Add(id); break;
                        case ShaderPropertyType.Color: case ShaderPropertyType.Vector: (w ? v : ov).Add(id); break;
                        case ShaderPropertyType.Texture: (w ? t : ot).Add(id); break;
                        default: Off = "모르는 속성 종류"; Lg.I("[타일 재질] 모르는 속성 종류가 있어 원래 복사"); return false;
                    }
                }
                fId = f.ToArray(); vId = v.ToArray(); tId = t.ToArray(); oF = of.ToArray(); oV = ov.ToArray(); oT = ot.ToArray();
                fVal = new float[fId.Length]; vVal = new Vector4[vId.Length]; shader = sh;
            }
            tVal = new Texture[tId.Length];
            for (int i = 0; i < fId.Length; i++) fVal[i] = src.GetFloat(fId[i]);
            for (int i = 0; i < vId.Length; i++) vVal[i] = src.GetVector(vId[i]);
            for (int i = 0; i < tId.Length; i++) tVal[i] = src.GetTexture(tId[i]);
            return true;
        }
        private static bool Probe(Material src)
        {
            int n = order.Count; if (n == 0) return true;
            int step = Math.Max(1, n / 48);
            for (int i = 0; i < n; i += step)
            {
                var m = order[i]; if (m == null) continue;   // 지워진 타일
                string d = Outside(m, src); Probed++;
                if (d != null) { Off = d; Lg.I("[타일 재질] 게임이 쓰지 않는 속성이 바뀌어 있음(" + d + ") - 원래 복사만 씀"); return false; }
            }
            return true;
        }
        private static bool Eq(Vector4 a, Vector4 b) { return a.x.Equals(b.x) && a.y.Equals(b.y) && a.z.Equals(b.z) && a.w.Equals(b.w); }
        private static string Outside(Material m, Material src)
        {
            if (!ReferenceEquals(m.shader, src.shader)) return "셰이더";
            if (m.renderQueue != src.renderQueue) return "그리기 순서";
            foreach (int id in oF) if (!m.GetFloat(id).Equals(src.GetFloat(id))) return "숫자 " + id;
            foreach (int id in oV) if (!Eq(m.GetVector(id), src.GetVector(id))) return "벡터 " + id;
            foreach (int id in oT) if (!ReferenceEquals(m.GetTexture(id), src.GetTexture(id)) || m.GetTextureOffset(id) != src.GetTextureOffset(id) || m.GetTextureScale(id) != src.GetTextureScale(id)) return "그림 " + id;
            foreach (int id in tId) if (m.GetTextureOffset(id) != src.GetTextureOffset(id) || m.GetTextureScale(id) != src.GetTextureScale(id)) return "그림 자리 " + id;
            var a = m.shaderKeywords; var b = src.shaderKeywords; if (a.Length != b.Length) return "키워드";
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return "키워드";
            return null;
        }
#if AUTOTEST
        // 검증: 되돌린 재질의 모든 속성을, 원래 함수로 복사한 재질과 비교
        internal static bool Verify; internal static long Checked, Diff; internal static string First = "";
        private static Material want;
        private static void Check(Material m, Material src)
        {
            if (want == null) want = new Material(src); if (Checked++ % 1000 == 0) want.CopyPropertiesFromMaterial(src);
            string d = Outside(m, want);
            if (d == null) foreach (int id in fId) if (!m.GetFloat(id).Equals(want.GetFloat(id))) d = "쓴 숫자 " + id;
            if (d == null) foreach (int id in vId) if (!Eq(m.GetVector(id), want.GetVector(id))) d = "쓴 벡터 " + id;
            if (d == null) foreach (int id in tId) if (!ReferenceEquals(m.GetTexture(id), want.GetTexture(id))) d = "쓴 그림 " + id;
            if (d != null) { Diff++; if (First == "") First = " 첫 다름 " + d; }
        }
        internal static string State() { return "켬 " + Enabled + " 속성 " + (fId == null ? "-" : fId.Length + "+" + vId.Length + "+" + tId.Length + " 목록 밖 " + oF.Length + "+" + oV.Length + "+" + oT.Length) + " 빠르게 " + Fast + " 원래 " + Orig + " 표본 " + Probed + " 대조 " + Checked + " 다름 " + Diff + First + (Off == "" ? "" : " 꺼짐: " + Off); }
#endif
    }
}
