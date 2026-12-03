#if AUTOTEST
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;

namespace StutterFix
{
    // 자동 시험 전용. 지금 화면에 그려지는 겹(렌더러)을 모두 적어 둔다: 정렬 순서, 셰이더, 화면 위 삼각형,
    // 텍스처에서 투명하지 않은 비율. 연속한 겹을 한 번에 합치면 블렌딩 픽셀이 얼마나 줄지 오프라인에서 계산한다.
    internal static class LayerCensus
    {
        private static readonly AccessTools.FieldRef<scrCamera, RenderTexture> camRTRef =
            AccessTools.FieldRefAccess<scrCamera, RenderTexture>("camRT");
        private static readonly Dictionary<int, float> coverage = new Dictionary<int, float>();

        private static readonly List<Renderer> hidden = new List<Renderer>();

        // 상한 재기: 알파가 문턱보다 작은(0 초과) 보이는 스프라이트를 꺼 본다. "hidefaint 0" 이면 되돌린다.
        private static string HideFaint(float below)
        {
            foreach (var r in hidden) if (r != null) r.forceRenderingOff = false;
            hidden.Clear();
            if (below <= 0f) return "되돌림";
            foreach (var r in Resources.FindObjectsOfTypeAll<SpriteRenderer>())
                if (r.gameObject.activeInHierarchy && r.enabled && !r.forceRenderingOff && r.isVisible && r.color.a > 0f && r.color.a < below)
                { r.forceRenderingOff = true; hidden.Add(r); }
            return "알파 " + below.ToString(CultureInfo.InvariantCulture) + " 미만 " + hidden.Count + "장 숨김";
        }

        // 어느 종류가 비싼지 가리기: 셰이더 이름에 글자가 들어간 렌더러를 끈다. "hideshader -" 는 되돌림.
        private static string HideShader(string name)
        {
            HideFaint(0f);
            if (name == "-") return "되돌림";
            foreach (var r in Resources.FindObjectsOfTypeAll<Renderer>())
                if (r.gameObject.activeInHierarchy && r.enabled && !r.forceRenderingOff && r.isVisible && r.sharedMaterial != null
                    && (r.sharedMaterial.shader.name + " " + r.GetType().Name).Contains(name))
                { r.forceRenderingOff = true; hidden.Add(r); }
            return name + " " + hidden.Count + "개 숨김";
        }

        // 보이는 타일 재질에서 서로 다른 속성이 무엇인지, 속성마다 값 종류가 몇 개인지.
        private static string FloorProps()
        {
            var values = new Dictionary<string, HashSet<string>>();
            var inv = CultureInfo.InvariantCulture;
            int n = 0, colors = 0;
            var kinds = new HashSet<string>();
            var meshes = new HashSet<int>();
            Mesh sample = null;
            foreach (var r in Resources.FindObjectsOfTypeAll<MeshRenderer>())
            {
                if (!r.gameObject.activeInHierarchy || !r.enabled || !r.isVisible || r.sharedMaterial == null || r.sharedMaterial.shader.name != "ADOFAI/FloorMesh") continue;
                n++;
                var m = r.sharedMaterial;
                var s = m.shader;
                var all = new StringBuilder();
                for (int i = 0; i < s.GetPropertyCount(); i++)
                {
                    var name = s.GetPropertyName(i);
                    string v;
                    switch (s.GetPropertyType(i))
                    {
                        case ShaderPropertyType.Color: v = m.GetColor(name).ToString("F3"); break;
                        case ShaderPropertyType.Vector: v = m.GetVector(name).ToString("F3"); break;
                        case ShaderPropertyType.Texture: { var t = m.GetTexture(name); v = t != null ? t.name + t.GetInstanceID() : "-"; v += m.GetTextureScale(name) + "" + m.GetTextureOffset(name); break; }
                        default: v = m.GetFloat(name).ToString("F3", inv); break;
                    }
                    if (!values.TryGetValue(name, out var set)) values[name] = set = new HashSet<string>();
                    set.Add(v);
                    all.Append(name).Append('=').Append(v).Append(';');
                }
                all.Append(string.Join(",", m.shaderKeywords));
                kinds.Add(all.ToString());
                var mf = r.GetComponent<MeshFilter>();
                if (mf != null && mf.sharedMesh != null) { meshes.Add(mf.sharedMesh.GetInstanceID()); if (sample == null) sample = mf.sharedMesh; }
                if (r.HasPropertyBlock()) colors++;
            }
            var sb = new StringBuilder("보이는 타일 " + n + ", 재질 내용 " + kinds.Count + "종, 메시 " + meshes.Count + "종, MPB " + colors);
            foreach (var kv in values) if (kv.Value.Count > 1) sb.Append("\n    ").Append(kv.Key).Append(": ").Append(kv.Value.Count).Append("종 예 ").Append(string.Join(" | ", new List<string>(kv.Value).GetRange(0, 2)));
            if (sample != null)
            {
                var attrs = new List<string>();
                foreach (var a in sample.GetVertexAttributes()) attrs.Add(a.attribute + " " + a.format + "x" + a.dimension);
                sb.Append("\n    메시 표본: 정점 ").Append(sample.vertexCount).Append(", ").Append(string.Join(", ", attrs)).Append(", 읽기 ").Append(sample.isReadable);
                if (sample.isReadable) { var c = sample.colors32; if (c.Length > 0) sb.Append(", 정점색 ").Append(c[0]).Append(' ').Append(c[c.Length - 1]); }
            }
            return sb.ToString();
        }

        internal static string Write(string path)
        {
            if (path == "floorprops") return FloorProps();
            if (path.StartsWith("hideshader ")) return HideShader(path.Substring(11));
            if (path.StartsWith("hidefaint ")) return HideFaint(float.Parse(path.Substring(10), CultureInfo.InvariantCulture));
            if (path.StartsWith("layer ")) return Layer(int.Parse(path.Substring(6)));
            var sc = scrCamera.instance;
            var rt = sc != null ? camRTRef(sc) : null;
            if (rt == null) return "camRT 없음";
            var inv = CultureInfo.InvariantCulture;
            var sb = new StringBuilder("size\t" + rt.width + "\t" + rt.height + "\n");
            // 숨김(DontSave) 객체까지 찾는다. 프리팹 원본은 activeInHierarchy 가 거짓이라 아래에서 걸러진다.
            var renderers = Resources.FindObjectsOfTypeAll<Renderer>();
            int n = 0;
            foreach (var cam in Camera.allCameras)
            {
                if (cam.targetTexture != rt) continue;
                foreach (var r in renderers)
                {
                    if (!r.enabled || !r.gameObject.activeInHierarchy) continue;
                    // 모드(RunLod 등)가 레이어를 옮기거나 꺼 둔 겹도 적고 표시만 한다.
                    bool drawn = !r.forceRenderingOff && (cam.cullingMask & (1 << r.gameObject.layer)) != 0;
                    // 게임은 카메라와 장식이 같은 z 라 3D 절두체 판정이 틀린다. 화면 위 사각형이 겹치는지만 본다.
                    Vector3 lo = cam.WorldToScreenPoint(r.bounds.min), hi = cam.WorldToScreenPoint(r.bounds.max);
                    if (Mathf.Max(lo.x, hi.x) <= 0 || Mathf.Max(lo.y, hi.y) <= 0 || Mathf.Min(lo.x, hi.x) >= cam.pixelWidth || Mathf.Min(lo.y, hi.y) >= cam.pixelHeight) continue;
                    var m = r.sharedMaterial;
                    if (m == null) continue;
                    var sr = r as SpriteRenderer;
                    Texture tex = null;
                    float alpha = 1f;
                    var pts = new List<Vector2>();
                    var tris = new StringBuilder();
                    if (sr != null)
                    {
                        var s = sr.sprite;
                        if (s == null) continue;
                        tex = s.texture;
                        alpha = sr.color.a;
                        var tr = r.transform;
                        foreach (var v in s.vertices)
                        {
                            var q = new Vector3(sr.flipX ? -v.x : v.x, sr.flipY ? -v.y : v.y, 0f);
                            var p = cam.WorldToScreenPoint(tr.TransformPoint(q));
                            pts.Add(new Vector2(p.x, p.y));
                        }
                        if (sr.drawMode == SpriteDrawMode.Simple)
                            foreach (var i in s.triangles) tris.Append(i).Append(',');
                        else pts.Clear();
                    }
                    else if (m.HasProperty("_MainTex")) tex = m.mainTexture;
                    if (pts.Count == 0)
                    {
                        var b = r.bounds;
                        Vector3 a = cam.WorldToScreenPoint(b.min), c = cam.WorldToScreenPoint(b.max);
                        pts.Add(new Vector2(a.x, a.y)); pts.Add(new Vector2(c.x, a.y));
                        pts.Add(new Vector2(c.x, c.y)); pts.Add(new Vector2(a.x, c.y));
                        tris.Length = 0; tris.Append("0,1,2,0,2,3,");
                    }
                    sb.Append(cam.name).Append('\t').Append(cam.depth.ToString(inv)).Append('\t')
                      .Append(SortingLayer.GetLayerValueFromID(r.sortingLayerID)).Append('\t').Append(r.sortingOrder).Append('\t')
                      .Append(m.renderQueue).Append('\t').Append(cam.WorldToViewportPoint(r.bounds.center).z.ToString("F4", inv)).Append('\t')
                      .Append(m.shader.name).Append('\t').Append(m.GetInstanceID()).Append('\t')
                      .Append(tex != null ? tex.GetInstanceID() : 0).Append('\t')
                      .Append(tex != null ? tex.width : 0).Append('\t').Append(tex != null ? tex.height : 0).Append('\t')
                      .Append(alpha.ToString("F3", inv)).Append('\t').Append(Coverage(tex).ToString("F3", inv)).Append('\t')
                      .Append(r.GetType().Name).Append('\t');
                    foreach (var p in pts) sb.Append(p.x.ToString("F1", inv)).Append(',').Append(p.y.ToString("F1", inv)).Append(';');
                    sb.Append('\t').Append(tris).Append('\t').Append(drawn ? 1 : 0).Append('\t').Append(r.gameObject.layer)
                      .Append('\t').Append(m.passCount).Append('\t').Append(sr != null ? sr.drawMode.ToString() : "-")
                      .Append('\t').Append(r.sharedMaterials.Length).Append('\n');
                    n++;
                    var ps = r is ParticleSystemRenderer ? r.GetComponent<ParticleSystem>() : null;
                    if (ps != null) n += Particles(sb, cam, ps, (ParticleSystemRenderer)r, m, drawn);
                }
            }
            File.WriteAllText(path, sb.ToString());
            return "겹 " + n + "개 -> " + path;
        }

        // 목록에서 빠진 그리기 가리기: 그 레이어의 렌더러·캔버스를 거르지 않고 상태별로 센다.
        internal static string Layer(int layer)
        {
            var counts = new Dictionary<string, int>();
            void Add(string k) { counts.TryGetValue(k, out int v); counts[k] = v + 1; }
            foreach (var r in Resources.FindObjectsOfTypeAll<Renderer>())
                if (r.gameObject.layer == layer && r.gameObject.activeInHierarchy)
                    Add(r.GetType().Name + (r.enabled ? "" : " 꺼짐") + (r.forceRenderingOff ? " 강제꺼짐" : "") + (r.isVisible ? " 보임" : "")
                        + " " + (r.sharedMaterial != null ? r.sharedMaterial.shader.name : "재질없음") + " " + r.hideFlags);
            foreach (var r in Resources.FindObjectsOfTypeAll<CanvasRenderer>())
                if (r.gameObject.layer == layer && r.gameObject.activeInHierarchy) Add("CanvasRenderer");
            foreach (var c in Resources.FindObjectsOfTypeAll<Canvas>())
                if (c.isActiveAndEnabled) Add("Canvas " + c.renderMode + " cam=" + (c.worldCamera != null ? c.worldCamera.name : "-") + " layer " + c.gameObject.layer);
            foreach (var c in Camera.allCameras)
            {
                var names = new List<string>();
                foreach (CameraEvent e in System.Enum.GetValues(typeof(CameraEvent)))
                    foreach (var b in c.GetCommandBuffers(e)) names.Add(e + ":" + b.name);
                Add("Camera " + c.name + " target=" + (c.targetTexture != null ? c.targetTexture.name + " " + c.targetTexture.width : "화면") + " cb[" + string.Join(" ", names) + "]");
            }
            var sc = scrCamera.instance;
            var rt = sc != null ? camRTRef(sc) : null;
            int shown = 0;
            foreach (var r in Resources.FindObjectsOfTypeAll<MeshRenderer>())
            {
                if (r.gameObject.layer != layer || !r.gameObject.activeInHierarchy || !r.isVisible || shown >= 3) continue;
                shown++;
                foreach (var c in Camera.allCameras)
                    if (c.targetTexture != null)
                        Add("표본 " + r.name + " bounds " + r.bounds.center.ToString("F2") + " " + r.bounds.size.ToString("F2") + " | " + c.name
                            + " camRT같음=" + (c.targetTexture == rt) + " planes=" + GeometryUtility.TestPlanesAABB(GeometryUtility.CalculateFrustumPlanes(c), r.bounds)
                            + " pos " + c.transform.position.ToString("F1") + " ortho " + c.orthographic + " size " + c.orthographicSize.ToString("F2")
                            + " near " + c.nearClipPlane + " far " + c.farClipPlane + " vp " + c.WorldToViewportPoint(r.bounds.center).ToString("F2"));
            }
            var sb = new StringBuilder("레이어 " + layer);
            foreach (var kv in counts) sb.Append("\n    ").Append(kv.Value).Append("  ").Append(kv.Key);
            return sb.ToString();
        }

        // 파티클은 입자마다 사각형 하나로 (직교 카메라 어림, 회전 무시). 종류 이름은 Particle.
        private static int Particles(StringBuilder sb, Camera cam, ParticleSystem ps, ParticleSystemRenderer r, Material m, bool drawn)
        {
            var inv = CultureInfo.InvariantCulture;
            var list = new ParticleSystem.Particle[ps.particleCount];
            int count = ps.GetParticles(list);
            var main = ps.main;
            float scale = Mathf.Abs(main.scalingMode == ParticleSystemScalingMode.Hierarchy ? ps.transform.lossyScale.x : ps.transform.localScale.x);
            float ppu = cam.pixelHeight / (2f * cam.orthographicSize);
            float max = r.maxParticleSize * cam.pixelHeight * (cam.aspect > 1f ? cam.aspect : 1f);
            var tex = m.HasProperty("_MainTex") ? m.mainTexture : null;
            float cov = Coverage(tex);
            for (int i = 0; i < count; i++)
            {
                var p = list[i];
                Vector3 world = main.simulationSpace == ParticleSystemSimulationSpace.World ? p.position : ps.transform.TransformPoint(p.position);
                var c = cam.WorldToScreenPoint(world);
                var size = p.GetCurrentSize3D(ps);
                float w = Mathf.Min(Mathf.Abs(size.x) * scale * ppu, max), h = Mathf.Min(Mathf.Abs(size.y) * scale * ppu, max);
                float x0 = c.x - w / 2, x1 = c.x + w / 2, y0 = c.y - h / 2, y1 = c.y + h / 2;
                if (x1 <= 0 || y1 <= 0 || x0 >= cam.pixelWidth || y0 >= cam.pixelHeight) continue;
                sb.Append(cam.name).Append('\t').Append(cam.depth.ToString(inv)).Append('\t')
                  .Append(SortingLayer.GetLayerValueFromID(r.sortingLayerID)).Append('\t').Append(r.sortingOrder).Append('\t')
                  .Append(m.renderQueue).Append('\t').Append(cam.WorldToViewportPoint(r.bounds.center).z.ToString("F4", inv)).Append('\t')
                  .Append(m.shader.name).Append('\t').Append(m.GetInstanceID()).Append('\t')
                  .Append(tex != null ? tex.GetInstanceID() : 0).Append('\t').Append(tex != null ? tex.width : 0).Append('\t')
                  .Append(tex != null ? tex.height : 0).Append('\t').Append((p.GetCurrentColor(ps).a / 255f).ToString("F3", inv)).Append('\t')
                  .Append(cov.ToString("F3", inv)).Append("\tParticle\t")
                  .Append(x0.ToString("F1", inv)).Append(',').Append(y0.ToString("F1", inv)).Append(';')
                  .Append(x1.ToString("F1", inv)).Append(',').Append(y0.ToString("F1", inv)).Append(';')
                  .Append(x1.ToString("F1", inv)).Append(',').Append(y1.ToString("F1", inv)).Append(';')
                  .Append(x0.ToString("F1", inv)).Append(',').Append(y1.ToString("F1", inv)).Append(";\t0,1,2,0,2,3,\t")
                  .Append(drawn ? 1 : 0).Append('\t').Append(r.gameObject.layer).Append("\t1\t-\t1\n");
            }
            return count;
        }

        // 텍스처를 64x64 로 줄여 읽어 알파가 0 이 아닌 칸의 비율 (대략).
        private static float Coverage(Texture tex)
        {
            if (tex == null) return 1f;
            int id = tex.GetInstanceID();
            if (coverage.TryGetValue(id, out float f)) return f;
            var small = RenderTexture.GetTemporary(64, 64, 0, RenderTextureFormat.ARGB32);
            var prev = RenderTexture.active;
            Graphics.Blit(tex, small);
            RenderTexture.active = small;
            var read = new Texture2D(64, 64, TextureFormat.RGBA32, false);
            read.ReadPixels(new Rect(0, 0, 64, 64), 0, 0);
            RenderTexture.active = prev;
            RenderTexture.ReleaseTemporary(small);
            int nonZero = 0;
            foreach (var c in read.GetPixels32()) if (c.a != 0) nonZero++;
            Object.Destroy(read);
            f = nonZero / 4096f;
            coverage[id] = f;
            return f;
        }
    }
}
#endif
