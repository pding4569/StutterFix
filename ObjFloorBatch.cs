using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using UnityEngine;
using HarmonyLib;
using UnityEngine.Rendering;

namespace StutterFix
{
    // 타일 모양 오브젝트 장식(AddObject objectType=Floor) 한 번에 그리기 (2026-12-09, 설정 ObjFloorBatch).
    // Lost Requiem 41~62초: 같은 메시·같은 셰이더(ADOFAI/FloorMesh)의 타일 장식 957개가 재질 사본마다 따로 그려져 프레임 5.2ms
    // (숨기면 2.0ms). 재질 값 중 장식마다 다른 것은 _Color _IconColor _UV2Offset _Alpha 뿐이었다(objdeco 진단).
    // 같은 메시·같은 정렬 키·같은 상수 값인 장식들을 "운반용" MeshRenderer 하나(정렬 층·순서 같음)로 그린다. 운반 메시는 타일 메시를
    // 장식 수만큼 이어 붙이고 정점 uv3.x 에 장식 칸 번호를 넣는다. 셰이더 StutterFix/FloorMeshCarrier 는 게임 원본 DXBC 를 그대로 따른
    // 계산(tools/floorinst, 실험실 957개 20조건 0바이트 차이)이고, 장식 칸의 행렬·네 값을 버퍼에서 읽는다.
    // 원래 렌더러는 forceRenderingOff. 매 프레임(첫 카메라 컬링 전) 장식마다 행렬·켜짐·정렬 키·재질 해시를 확인해 바뀐 칸만 고친다.
    // 같은 정렬 키의 다른 렌더러와의 순서: 원래 타일 장식은 (층,순서,거리) 동점에서 셰이더 ID 로 한 덩어리였다. 운반 렌더러를 거리 ±2e-4
    // 로 같은 쪽에 세운다(동점 규칙 memory unity-tie-sort-rule). 다른 렌더러가 같은 타일 셰이더를 쓰거나 양쪽에 섞이면 묶지 않는다.
    // 상수 값·정렬 키가 바뀌거나 장식이 사라지면 그 묶음을 풀어 원래대로 그린다(곡 끝까지).
    internal static class ObjFloorBatch
    {
        internal static bool Enabled;
        internal static int MinMembers = 64;
        internal static int ActivateAt = 48, ParkBelow = 24;
        internal static long Parks;
        internal static int OrderMode;   // 진단: 0 재질ID 오름(기본) 1 재질ID 내림 2 렌더러ID 오름 3 렌더러ID 내림
        internal static bool NoCull, NoPark, HoldPark, BlockAllVis;   // 진단: 화면 안/밖 판정 끄기, 주차 끄기, 주차 고정(설정 적용 없이 원래 렌더러로)
        // 진단: 주차(원래 렌더러) 뒤 한 프레임 지나 유니티의 실제 보임(isVisible)과 묶음이 흉내 낸 보임(WouldVis)을 대조한다.
        internal static string DebugVisCompare()
        {
            var sb = new StringBuilder();
            foreach (var g in groups)
            {
                int both = 0, onlyUnity = 0, onlyOurs = 0, none = 0; string ex = "";
                foreach (var m in g.Ms)
                {
                    if (m.Out || !m.R) continue; bool u = m.R.isVisible, o = m.WouldVis;
                    if (u && o) both++; else if (u) { onlyUnity++; if (ex.Length < 300) { var b = m.R.bounds; ex += " U(" + b.center.x.ToString("F2") + "," + b.center.y.ToString("F2") + " ext " + b.extents.x.ToString("F2") + "," + b.extents.y.ToString("F2") + " en=" + m.R.enabled + " act=" + m.Go.activeInHierarchy + " inView=" + m.InView + ")"; } }
                    else if (o) onlyOurs++; else none++;
                }
                sb.Append("both=").Append(both).Append(" onlyUnity=").Append(onlyUnity).Append(" onlyOurs=").Append(onlyOurs).Append(" none=").Append(none).Append(ex).Append(" | ");
            }
            return sb.ToString();
        }
        // 진단: 화면 점(아래-왼쪽 기준 픽셀)을 덮는 렌더러를 정렬 순서대로 나열
        internal static string DebugAt(float px, float py)
        {
            Camera cam = null; foreach (var g in groups) if (g.Cam) { cam = g.Cam; break; } if (!cam) cam = Camera.main; if (!cam) return "no cam";
            var rt = cam.targetTexture; float W = rt ? rt.width : Screen.width, H = rt ? rt.height : Screen.height;
            var wp = cam.ViewportToWorldPoint(new Vector3(px / W, py / H, 0)); var p2 = new Vector2(wp.x, wp.y);
            var list = new List<KeyValuePair<string, Renderer>>();
            foreach (var o in UnityEngine.Object.FindObjectsByType<Renderer>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
            {
                if (!o || !o.enabled) continue; var b = o.bounds; if (p2.x < b.min.x || p2.x > b.max.x || p2.y < b.min.y || p2.y > b.max.y) continue;
                if ((cam.cullingMask & (1 << o.gameObject.layer)) == 0) continue;
                Member mm; bool mem = byId.TryGetValue(o.GetInstanceID(), out mm) && !mm.Out;
                var om = o.sharedMaterial; string sh = om && om.shader ? om.shader.name : "?";
                string key = SortingLayer.GetLayerValueFromID(o.sortingLayerID).ToString("D4") + "/" + (o.sortingOrder + 100000).ToString("D7") + "/" + (-b.center.z).ToString("F6");
                list.Add(new KeyValuePair<string, Renderer>(key + " " + o.gameObject.name + "[" + SortingLayer.IDToName(o.sortingLayerID) + "/" + o.sortingOrder + " z=" + b.center.z.ToString("R") + " sh=" + sh + "#" + (om && om.shader ? om.shader.GetInstanceID() : 0) + " mat=" + (om ? om.GetInstanceID() : 0) + " q=" + (om ? om.renderQueue : 0) + " off=" + o.forceRenderingOff + " vis=" + o.isVisible + (mem ? " MEMBER" + MemberInfo(mm) : "") + "]", o));
            }
            list.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
            var sb = new StringBuilder("at " + px + "," + py + " world " + p2 + " n=" + list.Count + ":");
            foreach (var kv in list) sb.Append(" || ").Append(kv.Key.Substring(kv.Key.IndexOf(' ') + 1));
            return sb.ToString();
        }
        static string MemberInfo(Member m)
        {
            var M = m.M; if (!M) return " nomat";
            return " slot=" + m.Slot + " vis=" + m.Vis + " inView=" + m.InView + " onCache=" + m.OnCache + " en=" + m.R.enabled + " act=" + m.Go.activeInHierarchy
                + " C=" + m.C + "/" + M.GetColor(idC) + " IC=" + m.IC + "/" + M.GetColor(idI) + " U=" + m.U + "/" + M.GetVector(idU)
                + " A=" + m.A.ToString("R") + "/" + M.GetFloat(idA).ToString("R") + " F=" + M.GetFloat(idF).ToString("R") + " poseSame=" + (m.R.localToWorldMatrix == m.L2W) + " crcSame=" + (M.ComputeCRC() == m.Crc);
        }
        static string Comps(Group g)
        {
            var kinds = new Dictionary<string, int>();
            foreach (var m in g.Ms) { if (!m.Go) continue; foreach (var c in m.Go.GetComponents<Component>()) { if (!c) continue; string n = c.GetType().Name; int k; kinds.TryGetValue(n, out k); kinds[n] = k + 1; } }
            var sb = new StringBuilder(); foreach (var kv in kinds) sb.Append(kv.Key).Append('=').Append(kv.Value).Append(',');
            return sb.ToString();
        }
        // 진단: 화면 점을 덮는 묶음 장식만 남기고(운반 버퍼·원래 렌더러 모두) 나머지를 숨긴다. solo 상태에서 a(묶음) / park 후 b(원래) 비교.
        static readonly HashSet<Member> Solo = new HashSet<Member>();
        internal static string DebugSolo(float px, float py, int pick)
        {
            Solo.Clear(); Camera cam = null; foreach (var g in groups) if (g.Cam) { cam = g.Cam; break; } if (!cam) return "no cam";
            var rt = cam.targetTexture; float W = rt ? rt.width : Screen.width, H = rt ? rt.height : Screen.height;
            var wp = cam.ViewportToWorldPoint(new Vector3(px / W, py / H, 0));
            var hits = new List<Member>();
            foreach (var g in groups) foreach (var m in g.Ms) { if (m.Out || !m.R) continue; var b = m.R.bounds; if (wp.x >= b.min.x && wp.x <= b.max.x && wp.y >= b.min.y && wp.y <= b.max.y) hits.Add(m); }
            for (int i = 0; i < hits.Count; i++) if (pick < 0 || i == pick) Solo.Add(hits[i]);
            foreach (var g in groups)
            {
                foreach (var m in g.Ms)
                {
                    if (m.Out) continue; int o = m.Slot * 16;
                    if (!Solo.Contains(m)) for (int q = 0; q < 16; q++) g.MData[o + q] = 0f; else Write(g, m);
                }
                g.MBuf.SetData(g.MData); g.PBuf.SetData(g.PData);
            }
            var sb = new StringBuilder("solo hits=" + hits.Count + ":");
            foreach (var m in hits) sb.Append(" [" + m.Go.name + " mat=" + m.M.GetInstanceID() + " r=" + m.R.GetInstanceID() + " a=" + m.M.GetFloat(idA) + " c=" + m.M.GetColor(idC) + " solo=" + Solo.Contains(m) + "]");
            return sb.ToString();
        }
        internal static void DebugSoloPark()
        {
            HoldPark = true;
            foreach (var g in groups) { foreach (var m in g.Ms) if (m.R && !m.Out) m.R.forceRenderingOff = !Solo.Contains(m); if (g.CR) g.CR.enabled = false; g.Active = false; }
        }
        static string CamDist(Group g)
        {
            var cam = g.Cam; if (!cam) return " cam=null";
            var t = cam.transform; var f = t.forward; var p = t.position;
            var ds = new HashSet<float>(); int n = 0;
            foreach (var m in g.Ms) { if (m.Out || !m.R || !m.InView) continue; var c = m.R.bounds.center; ds.Add(Vector3.Dot(c - p, f)); n++; }
            return " cam fwd=(" + f.x.ToString("R") + "," + f.y.ToString("R") + "," + f.z.ToString("R") + ") rot=" + t.eulerAngles.ToString("F3") + " ortho=" + cam.orthographic + " sortMode=" + cam.transparencySortMode + " global=" + UnityEngine.Rendering.GraphicsSettings.transparencySortMode + " axis=" + UnityEngine.Rendering.GraphicsSettings.transparencySortAxis + " camPos=" + t.position.ToString("F3") + " inViewDistKinds=" + ds.Count + "/" + n;
        }
        // 진단: 지금 운반 버퍼 값과 원래 렌더러 상태를 장식마다 대조하고, 같은 정렬 키의 보이는 묶음 밖 렌더러를 센다.
        internal static string DebugCheck()
        {
            var sb = new StringBuilder();
            foreach (var g in groups)
            {
                int visMis = 0, alphaMis = 0, poseMis = 0, colMis = 0, outN = 0, inView = 0, shown = 0; string ex = "";
                int mpb = 0, kwMis = 0, meshRef = 0, meshVc = 0, fullPose = 0, constMis = 0, multiMat = 0; string kw0 = string.Join(",", g.Ms[0].M.shaderKeywords); int baseVc = g.Base ? g.Base.vertexCount : -1;
                var bvNow = g.Base ? g.Base.vertices : null; var cvNow = g.Mesh ? g.Mesh.vertices : null; bool baseChanged = bvNow == null || cvNow == null || cvNow.Length < bvNow.Length;
                if (!baseChanged) for (int q = 0; q < bvNow.Length; q++) if (bvNow[q] != cvNow[q]) { baseChanged = true; break; }
                var bcNow = g.Base ? g.Base.colors : null; var ccNow = g.Mesh ? g.Mesh.colors : null; bool colChanged = false;
                if (bcNow != null && ccNow != null) for (int q = 0; q < bcNow.Length && q < ccNow.Length; q++) if (bcNow[q] != ccNow[q]) { colChanged = true; break; }
                var buNow = g.Base ? g.Base.uv : null; var cuNow = g.Mesh ? g.Mesh.uv : null; bool uvChanged = false;
                if (buNow != null && cuNow != null) for (int q = 0; q < buNow.Length && q < cuNow.Length; q++) if (buNow[q] != cuNow[q]) { uvChanged = true; break; }
                foreach (var m in g.Ms)
                {
                    if (m.Out) { outN++; continue; }
                    if (!m.R) continue;
                    bool vis = m.R.enabled && m.Go.activeInHierarchy; if (vis) shown++;
                    if (m.InView) inView++;
                    int o = m.Slot * 16; bool bufVis = g.MData[o + 15] != 0f;
                    if (vis != bufVis) { visMis++; if (ex.Length < 200) ex += " vis(" + m.Go.name + " real=" + vis + " buf=" + bufVis + " inView=" + m.InView + ")"; }
                    if (vis && !Same(m.M.GetFloat(idA), g.PData[o + 12])) { alphaMis++; if (ex.Length < 400) ex += " a(" + m.M.GetFloat(idA) + "/" + g.PData[o + 12] + " inView=" + m.InView + ")"; }
                    if (vis) { var l = m.R.localToWorldMatrix; if (!Same(l.m03, g.MData[o + 12]) || !Same(l.m13, g.MData[o + 13])) { poseMis++; if (ex.Length < 600) ex += " pose(inView=" + m.InView + ")"; } }
                    if (vis && !Same(m.M.GetColor(idC).r, g.PData[o])) colMis++;
                    if (vis)
                    {
                        if (m.R.HasPropertyBlock()) mpb++;
                        if (string.Join(",", m.M.shaderKeywords) != kw0) kwMis++;
                        var mf = m.R.GetComponent<MeshFilter>(); if (!mf || !ReferenceEquals(mf.sharedMesh, g.Base)) meshRef++;
                        else if (mf.sharedMesh.vertexCount != baseVc) meshVc++;
                        var l = m.R.localToWorldMatrix; for (int q = 0; q < 16; q++) if (!Same(l[q % 4, q / 4], g.MData[o + q])) { fullPose++; break; }
                        if (ConstKeyFast(m.M) != g.Key) constMis++;
                        if (m.R.sharedMaterials.Length != 1) multiMat++;
                    }
                }
                int others = 0, othersVis = 0; string oex = "";
                var ids = new HashSet<int>(); foreach (var m in g.Ms) if (m.R && !m.Out) ids.Add(m.R.GetInstanceID());
                foreach (var o in UnityEngine.Object.FindObjectsByType<Renderer>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
                {
                    if (!o || ids.Contains(o.GetInstanceID()) || o == g.CR || o.sortingLayerID != g.SortLayer || o.sortingOrder != g.SortOrder) continue;
                    others++; if (o.enabled && !o.forceRenderingOff && o.isVisible) { othersVis++; if (oex.Length < 300) oex += " " + o.gameObject.name + "(" + (o.sharedMaterial && o.sharedMaterial.shader ? o.sharedMaterial.shader.name : "?") + ")"; }
                }
                sb.Append("group n=").Append(g.Ms.Length).Append(" active=").Append(g.Active).Append(" out=").Append(outN).Append(" shown=").Append(shown).Append(" inView=").Append(inView)
                  .Append(" mismatch vis/alpha/pose/color=").Append(visMis).Append('/').Append(alphaMis).Append('/').Append(poseMis).Append('/').Append(colMis).Append(ex)
                  .Append(" mpb=").Append(mpb).Append(" kw=").Append(kwMis).Append(" meshRef=").Append(meshRef).Append(" meshVc=").Append(meshVc).Append(" fullPose=").Append(fullPose).Append(" const=").Append(constMis).Append(" multiMat=").Append(multiMat).Append(" baseVertsChanged=").Append(baseChanged).Append(" baseColorsChanged=").Append(colChanged).Append(" baseUvChanged=").Append(uvChanged)
                  .Append(CamDist(g)).Append(" comps=").Append(Comps(g))
                  .Append(" | others same key=").Append(others).Append(" visible=").Append(othersVis).Append(oex).Append(" side=").Append(g.Side).Append(" | ");
            }
            return sb.ToString();
        }
#if DEV || AUTOTEST
        // 진단: 원래 렌더러(주차 상태)에서 겹치는 묶음 장식 쌍마다 실제 그리기 순서를 잰다.
        // 한쪽 sortingOrder 를 +1 로 올려 그린 그림이 원래와 같으면 그쪽이 원래도 위(나중에 그림)다. 두 장식만 겹치는 칸만 본다.
        // 그다음 여러 후보 규칙(재질/렌더러/GO/장식 ID, 순번, 형제 순서, 위치)이 이 순서를 얼마나 맞히는지 센다.
        internal static bool StrictMask;
        static Color32[] tieCap;
        internal static string TieCap()
        {
            Group g = null; foreach (var x in groups) if (x.Cam && x.Active) { g = x; break; }
            if (g == null) return "no active group";
            var cam = g.Cam; int W = cam.pixelWidth, H = cam.pixelHeight;
            var rt = RenderTexture.GetTemporary(W, H, 24, RenderTextureFormat.ARGB32); var tex = new Texture2D(W, H, TextureFormat.RGBA32, false);
            var prevTarget = cam.targetTexture; var prevClear = cam.clearFlags; var prevBg = cam.backgroundColor; var prevActive = RenderTexture.active;
            try
            {
                cam.targetTexture = rt; cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = Color.black; cam.Render();
                RenderTexture.active = rt; tex.ReadPixels(new Rect(0, 0, W, H), 0, 0); tex.Apply(false); tieCap = tex.GetPixels32();
            }
            finally { cam.targetTexture = prevTarget; cam.clearFlags = prevClear; cam.backgroundColor = prevBg; RenderTexture.active = prevActive; RenderTexture.ReleaseTemporary(rt); UnityEngine.Object.Destroy(tex); }
            return "tiecap " + W + "x" + H + " active group n=" + g.Ms.Length;
        }
        internal static string TieProbe(int maxPairs)
        {
            Group g = null; foreach (var x in groups) if (x.Cam && !x.Active) { g = x; break; }
            if (g == null) return "no parked group with camera (objbatchdbg park first)";
            var cam = g.Cam; int W = cam.pixelWidth, H = cam.pixelHeight;
            var rt = RenderTexture.GetTemporary(W, H, 24, RenderTextureFormat.ARGB32);
            var tex = new Texture2D(W, H, TextureFormat.RGBA32, false);
            var prevTarget = cam.targetTexture; var prevClear = cam.clearFlags; var prevBg = cam.backgroundColor; var prevActive = RenderTexture.active;
            Func<Color32[]> render = () =>
            {
                cam.targetTexture = rt; cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = Color.black; cam.Render();
                RenderTexture.active = rt; tex.ReadPixels(new Rect(0, 0, W, H), 0, 0); tex.Apply(false); return tex.GetPixels32();
            };
            var sb = new StringBuilder();
            try
            {
                var c0 = render();
                var vis = new List<Member>(); var rects = new List<RectInt>();
                foreach (var m in g.Ms)
                {
                    if (m.Out || !m.R || !m.R.enabled || !m.Go.activeInHierarchy) continue;
                    var b = m.R.bounds; float x0 = float.MaxValue, y0 = float.MaxValue, x1 = float.MinValue, y1 = float.MinValue;
                    for (int k = 0; k < 4; k++)
                    {
                        var p = cam.WorldToScreenPoint(new Vector3((k & 1) == 0 ? b.min.x : b.max.x, (k & 2) == 0 ? b.min.y : b.max.y, b.center.z));
                        x0 = Math.Min(x0, p.x); y0 = Math.Min(y0, p.y); x1 = Math.Max(x1, p.x); y1 = Math.Max(y1, p.y);
                    }
                    int ix0 = Math.Max(0, (int)Math.Floor(x0) - 1), iy0 = Math.Max(0, (int)Math.Floor(y0) - 1), ix1 = Math.Min(W, (int)Math.Ceiling(x1) + 1), iy1 = Math.Min(H, (int)Math.Ceiling(y1) + 1);
                    if (ix1 <= ix0 || iy1 <= iy0) continue;
                    vis.Add(m); rects.Add(new RectInt(ix0, iy0, ix1 - ix0, iy1 - iy0));
                }
                foreach (var m in vis) m.R.forceRenderingOff = true;
                var cHide = render();
                foreach (var m in vis) m.R.forceRenderingOff = false;
                int memberPx = 0; for (int p = 0; p < c0.Length; p++) if (!Eq(c0[p], cHide[p])) memberPx++;
                sb.Append("cam=").Append(cam.name).Append(" ").Append(W).Append("x").Append(H).Append(" memberPixels=").Append(memberPx).Append(' ');
                // 운반 렌더러로 그린 그림(켜진 상태에서 tiecap 으로 잡아 둠)과 원래 그림이 다른 픽셀(이음매)을 덮는 쌍만 잰다.
                var cCar = tieCap;
                if (cCar == null || cCar.Length != c0.Length) return "no tiecap (run objbatchdbg tiecap while active)";
                var seam = new List<Vector2Int>(); for (int p = 0; p < c0.Length; p++) if (!Eq(c0[p], cCar[p])) seam.Add(new Vector2Int(p % W, p / W));
                sb.Append("seamPixels=").Append(seam.Count).Append(' ');
                var seamPairs = new HashSet<long>();
                foreach (var sp in seam)
                {
                    var cover = new List<int>(); for (int k = 0; k < rects.Count; k++) if (rects[k].Contains(sp)) cover.Add(k);
                    for (int u = 0; u < cover.Count; u++) for (int v = u + 1; v < cover.Count; v++) seamPairs.Add(((long)cover[u] << 32) | (uint)cover[v]);
                }
                sb.Append("seamPairs=").Append(seamPairs.Count).Append(' ');
                for (int q = 0; q < seam.Count && q < 1000; q += Math.Max(1, seam.Count / 4))
                {
                    var sp = seam[q]; int pi = sp.y * W + sp.x;
                    sb.Append(" ##SEAM ").Append(sp).Append(" orig=").Append(c0[pi]).Append(" car=").Append(cCar[pi]).Append(' ').Append(DebugAt(sp.x + 0.5f, sp.y + 0.5f));
                }
                // 쌍 순서 재기 2: 두 장식만 남기고 원래 렌더러로 한 번(P), 운반 렌더러(두 칸만)로 한 번(C). 같으면 운반 순서(칸 오름) = 원래 순서.
                var pairs2 = new List<int[]>(); int same2 = 0, rev2 = 0, und2 = 0;
                var hideSave = new bool[vis.Count]; for (int k = 0; k < vis.Count; k++) hideSave[k] = vis[k].R.forceRenderingOff;
                var mdBack = (float[])g.MData.Clone(); var zeroM = new float[g.MData.Length];
                foreach (var key in seamPairs)
                {
                    if (pairs2.Count + und2 >= Math.Max(maxPairs, 40)) break;
                    int i = (int)(key >> 32), j = (int)(key & 0xffffffff); var A = vis[i]; var B = vis[j];
                    var ri = rects[i]; var rj = rects[j];
                    int ax0 = Math.Max(ri.xMin, rj.xMin), ay0 = Math.Max(ri.yMin, rj.yMin), ax1 = Math.Min(ri.xMax, rj.xMax), ay1 = Math.Min(ri.yMax, rj.yMax);
                    foreach (var m in vis) m.R.forceRenderingOff = true;
                    A.R.forceRenderingOff = false; B.R.forceRenderingOff = false;
                    var P = render();
                    A.R.forceRenderingOff = true; B.R.forceRenderingOff = true;
                    Array.Clear(zeroM, 0, zeroM.Length); Array.Copy(mdBack, A.Slot * 16, zeroM, A.Slot * 16, 16); Array.Copy(mdBack, B.Slot * 16, zeroM, B.Slot * 16, 16);
                    g.MBuf.SetData(zeroM); g.CR.enabled = true;
                    var C = render();
                    g.CR.enabled = false;
                    // 반대 순서: 두 칸을 맞바꿔(행렬·속성) 그린다
                    int diff = 0, area = 0;
                    for (int y = ay0; y < ay1; y++) for (int x = ax0; x < ax1; x++) { int p = y * W + x; area++; if (!Eq(P[p], C[p])) diff++; }
                    if (diff == 0) { same2++; pairs2.Add(new[] { i, j, A.Slot > B.Slot ? 1 : 2 }); }
                    else
                    {
                        // 원래 순서가 운반과 반대인지: 운반에서 두 칸 자리를 맞바꿔 다시 그린다
                        var swapM = new float[g.MData.Length]; Array.Copy(mdBack, A.Slot * 16, swapM, B.Slot * 16, 16); Array.Copy(mdBack, B.Slot * 16, swapM, A.Slot * 16, 16);
                        var pBack = (float[])g.PData.Clone(); var swapP = (float[])pBack.Clone();
                        Array.Copy(pBack, A.Slot * 16, swapP, B.Slot * 16, 16); Array.Copy(pBack, B.Slot * 16, swapP, A.Slot * 16, 16);
                        g.MBuf.SetData(swapM); g.PBuf.SetData(swapP); g.CR.enabled = true;
                        var C2 = render();
                        g.CR.enabled = false; g.PBuf.SetData(pBack);
                        int diff2 = 0; for (int y = ay0; y < ay1; y++) for (int x = ax0; x < ax1; x++) { int p = y * W + x; if (!Eq(P[p], C2[p])) diff2++; }
                        if (diff2 == 0) { rev2++; pairs2.Add(new[] { i, j, A.Slot > B.Slot ? 2 : 1 }); } else { und2++; sb.Append(" und(d=").Append(diff).Append('/').Append(diff2).Append('/').Append(area).Append(')'); }
                    }
                }
                g.MBuf.SetData(mdBack);
                for (int k = 0; k < vis.Count; k++) vis[k].R.forceRenderingOff = hideSave[k];
                sb.Append(" pair2 same=").Append(same2).Append(" reversed=").Append(rev2).Append(" undecided=").Append(und2).Append(' ');
                var pairs = pairs2; // 아래 규칙 대조는 이 결과로
                int tested = 0, noDiff = 0, ambiguous = 0;
                foreach (var key in new long[0])
                {
                    if (tested >= maxPairs) break;
                    int i = (int)(key >> 32), j = (int)(key & 0xffffffff);
                    {
                        var ri = rects[i]; var rj = rects[j];
                        int ax0 = Math.Max(ri.xMin, rj.xMin), ay0 = Math.Max(ri.yMin, rj.yMin), ax1 = Math.Min(ri.xMax, rj.xMax), ay1 = Math.Min(ri.yMax, rj.yMax);
                        if (ax1 <= ax0 || ay1 <= ay0) continue;
                        tested++;
                        var a = vis[i]; var bm = vis[j];
                        int oa = a.R.sortingOrder; a.R.sortingOrder = oa + 1; var ca = render(); a.R.sortingOrder = oa;
                        int ob = bm.R.sortingOrder; bm.R.sortingOrder = ob + 1; var cb = render(); bm.R.sortingOrder = ob;
                        int da = 0, db = 0;
                        for (int y = ay0; y < ay1; y++)
                            for (int x = ax0; x < ax1; x++)
                            {
                                if (StrictMask)
                                {
                                    bool other = false;
                                    for (int k = 0; k < rects.Count && !other; k++) if (k != i && k != j && rects[k].Contains(new Vector2Int(x, y))) other = true;
                                    if (other) continue;
                                }
                                int p = y * W + x;
                                if (!Eq(ca[p], c0[p])) da++;
                                if (!Eq(cb[p], c0[p])) db++;
                            }
                        if (da == 0 && db == 0) { noDiff++; continue; }
                        if (da == 0) pairs.Add(new[] { i, j, 1 }); else if (db == 0) pairs.Add(new[] { i, j, 2 }); else ambiguous++;
                    }
                }
                sb.Append("tieprobe group n=").Append(g.Ms.Length).Append(" visible=").Append(vis.Count).Append(" pairsTested=").Append(tested)
                  .Append(" decided=").Append(pairs.Count).Append(" noDiff=").Append(noDiff).Append(" ambiguous=").Append(ambiguous);
                var rules = new List<KeyValuePair<string, Func<Member, double>>>
                {
                    new KeyValuePair<string, Func<Member, double>>("matId", m => m.M.GetInstanceID()),
                    new KeyValuePair<string, Func<Member, double>>("rendId", m => m.R.GetInstanceID()),
                    new KeyValuePair<string, Func<Member, double>>("goId", m => m.Go.GetInstanceID()),
                    new KeyValuePair<string, Func<Member, double>>("decoId", m => m.D ? m.D.GetInstanceID() : 0),
                    new KeyValuePair<string, Func<Member, double>>("meshId", m => { var f = m.R.GetComponent<MeshFilter>(); return f && f.sharedMesh ? f.sharedMesh.GetInstanceID() : 0; }),
                    new KeyValuePair<string, Func<Member, double>>("seq", m => m.Seq),
                    new KeyValuePair<string, Func<Member, double>>("sibling", m => m.T.GetSiblingIndex()),
                    new KeyValuePair<string, Func<Member, double>>("rootSibling", m => m.T.root.GetSiblingIndex()),
                    new KeyValuePair<string, Func<Member, double>>("x", m => m.R.bounds.center.x),
                    new KeyValuePair<string, Func<Member, double>>("y", m => m.R.bounds.center.y),
                    new KeyValuePair<string, Func<Member, double>>("camDist", m => (m.R.bounds.center - cam.transform.position).sqrMagnitude),
                    new KeyValuePair<string, Func<Member, double>>("viewZ", m => cam.worldToCameraMatrix.MultiplyPoint(m.R.bounds.center).z),
                    new KeyValuePair<string, Func<Member, double>>("extent", m => m.R.bounds.extents.sqrMagnitude),
                };
                foreach (var rule in rules)
                {
                    int up = 0, down = 0, tie = 0;
                    foreach (var p in pairs)
                    {
                        double ka = rule.Value(vis[p[0]]), kb = rule.Value(vis[p[1]]);
                        if (ka == kb) { tie++; continue; }
                        bool aTop = p[2] == 1; bool aLater = ka > kb;
                        if (aTop == aLater) up++; else down++;
                    }
                    sb.Append(" | ").Append(rule.Key).Append(" asc=").Append(up).Append(" desc=").Append(down).Append(" tie=").Append(tie);
                }
                int shown = 0;
                foreach (var p in pairs)
                {
                    if (shown++ >= 12) break;
                    var a = vis[p[0]]; var b2 = vis[p[1]]; var top = p[2] == 1 ? a : b2; var bot = p[2] == 1 ? b2 : a;
                    sb.Append(" || top mat=").Append(top.M.GetInstanceID()).Append(" r=").Append(top.R.GetInstanceID()).Append(" seq=").Append(top.Seq).Append(" c=").Append(top.R.bounds.center.ToString("R"))
                      .Append(" / bottom mat=").Append(bot.M.GetInstanceID()).Append(" r=").Append(bot.R.GetInstanceID()).Append(" seq=").Append(bot.Seq).Append(" c=").Append(bot.R.bounds.center.ToString("R"));
                }
            }
            finally
            {
                cam.targetTexture = prevTarget; cam.clearFlags = prevClear; cam.backgroundColor = prevBg; RenderTexture.active = prevActive;
                RenderTexture.ReleaseTemporary(rt); UnityEngine.Object.Destroy(tex);
            }
            return sb.ToString();
        }
        static bool Eq(Color32 a, Color32 b) { return a.r == b.r && a.g == b.g && a.b == b.b && a.a == b.a; }
#endif
        internal static void DebugParkAll() { HoldPark = true; foreach (var g in groups) Park(g); }
        internal static long Builds, Dissolves, SlotWrites, CrcChecks;
        internal static string LastBuild = "";

        static AssetBundle bundle; static Shader shader; static bool shaderTried;
        static bool hooked; static int lastFrame = -1; static bool triedThisSong, dissolved, started; static object songOwner;
        static readonly List<Group> groups = new List<Group>();
        const int MaxSlots = 1023;
        static readonly int idF = Shader.PropertyToID("_Flash");
        static readonly int idC = Shader.PropertyToID("_Color"), idI = Shader.PropertyToID("_IconColor"), idU = Shader.PropertyToID("_UV2Offset"), idA = Shader.PropertyToID("_Alpha");

        sealed class Member
        {
            internal MeshRenderer R; internal GameObject Go; internal Material M; internal int Slot;
            internal Matrix4x4 L2W; internal bool Vis; internal int Crc; internal Transform T; internal bool Touched;
            internal scrObjectDecoration D; internal scrFloor Fl; internal FloorRenderer FR; internal bool PropDirty; internal bool Out; internal int Seq; internal bool InView; internal float Cx, Cy, Rad; internal bool WouldVis; internal bool OnCache;
            internal Color C, IC; internal Vector4 U; internal float A, F; internal bool AlphaDirty = true, FlashWatch; internal byte[] Marks;   // 묶음의 Quiet 배열(Slot 번째가 내 것)
            internal long PT, PR, PG; internal bool NOk;   // 엔진 객체 주소(EngineRead 로 바로 읽기), 쓸 수 있으면 NOk
        }
        sealed class Group
        {
            internal Member[] Ms; internal int Layer, SortLayer, SortOrder, Queue; internal Mesh Base; internal string Key;
            internal GameObject Go; internal MeshRenderer CR; internal Mesh Mesh; internal Material Mat; internal GraphicsBuffer MBuf, PBuf; internal float[] MData, PData;
            internal int Lo = int.MaxValue, Hi = -1; internal float Flash; internal int AuditPos; internal bool Active; internal float Z, ZT; internal Camera Cam; internal Vector3 LocalCenter; internal float LocalRad; internal int LowFrames, InViewCount; internal int Side; internal int FloorShader; internal float MinGap; internal bool ConflictDirty = true; internal int ConflictUntil; internal int SortLayerRaw;
            // 가만히 있는 장식 거르기(QuietPass): 할 일 없이 지나간 장식의 주소와 원. Quiet 가 0 이 아닌 칸만 맞는 값이다(1 화면 밖, 2 화면 안)
            internal long[] QLook, QNative, QTrans, QGo; internal float[] QX, QY, QRad; internal byte[] Quiet; internal int[] Todo;
        }

        internal static void SetEnabled(bool on)
        {
            Enabled = on;
            if (on && !hooked) { Camera.onPreCull += PreCull; hooked = true; InstallTouch(); }
            if (!on) TeardownAll("off");
        }
        internal static void Shutdown()
        {
            if (hooked) { Camera.onPreCull -= PreCull; hooked = false; }
            if (touchHarmony != null) { try { touchHarmony.Unhook("StutterFix.objfloorbatch"); } catch { } touchHarmony = null; }
            Enabled = false; TeardownAll("shutdown");
            triedThisSong = false; dissolved = started = false; songOwner = null; census = null; lastFrame = -1;   // 다시 켜면 같은 맵에서도 새로 묶게 (남아 있으면 안 묶어 Lost 298 -> 193 FPS)
            if (bundle) { try { bundle.Unload(true); } catch { } bundle = null; shader = null; shaderTried = false; }
        }
        internal static void ForgetLevel() { TeardownAll("level"); triedThisSong = false; census = null; }
#if DEV || AUTOTEST
        static string NatState() { return " natChecks=" + NatChecks + " natMismatch=" + NatMismatch + (NatFirst.Length > 0 ? " natFirst=" + NatFirst : ""); }
#else
        static string NatState() { return ""; }
#endif
        static string Per(long v) { return SyncFrames > 0 ? (v / (double)SyncFrames).ToString("F1") : "0"; }
        internal static string State()
        {
            int members = 0, act = 0; foreach (var g in groups) { members += g.Ms.Length; if (g.Active) act++; }
            return "enabled=" + Enabled + " groups=" + groups.Count + " activeNow=" + act + " members=" + members + " builds=" + Builds + " dissolves=" + Dissolves + " rekeys=" + Rekeys + " ejects=" + Ejects + " parks=" + Parks + " activations=" + Activations + " intrude=" + IntrudeCalls + " most=" + IntrudeMost + "/" + IntrudeUnique + " visCalls=" + VisCalls + " visBlocked=" + VisBlocked + " intrudeCalls=" + IntrudeCalls + " intrudeMs=" + (IntrudeTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency).ToString("F1") + " exact=" + ExactTests + " deep=" + DeepHits + " syncFrames=" + SyncFrames + " singleCam=" + SingleCamFrames + " slotWrites=" + SlotWrites + " crcAudits=" + CrcChecks + " auditMiss=" + AuditMiss + " alphaHooked=" + alphaHooked + " alphaSets=" + AlphaSets + " conflicts=" + Conflicts + "/" + ConflictChecks + " nat=" + EngineRead.Why + " natFallback=" + EngineRead.Fallbacks + NatState() + " perSync(members=" + Per(MembersN) + " hasChanged=" + Per(HasChangedHits) + " poseDirty=" + Per(PoseDirtyN) + " near=" + Per(NearN) + " inView=" + Per(InViewN) + ") | " + LastBuild;
        }

        static Shader LoadShader()
        {
            if (shaderTried) return shader;
            shaderTried = true;
            try
            {
                using (var s = typeof(ObjFloorBatch).Assembly.GetManifestResourceStream("StutterFix.floorinst"))
                {
                    if (s == null) { Lg.I("[타일 장식 묶기] 셰이더 묶음 없음"); return null; }
                    var ms = new MemoryStream(); s.CopyTo(ms);
                    bundle = AssetBundle.LoadFromMemory(ms.ToArray());
                }
                shader = bundle ? bundle.LoadAsset<Shader>("Assets/Shaders/FloorMeshCarrier.shader") : null;
                if (shader && !shader.isSupported) shader = null;
                if (!shader) Lg.I("[타일 장식 묶기] 셰이더 불러오기 실패");
            }
            catch (Exception e) { Lg.I("[타일 장식 묶기] 셰이더 오류: " + e.Message); shader = null; }
            return shader;
        }

        // 두 운반기는 같은 번들을 공유한다. AssetBundle을 중복 LoadFromMemory 하지 않는다.
        internal static Shader LoadTrackShader()
        {
            LoadShader();
            return bundle ? bundle.LoadAsset<Shader>("Assets/Shaders/FloorGlowCarrier.shader") : null;
        }
        internal static void EnsureTouch() { InstallTouch(); }

        static void PreCull(Camera c)
        {
            if (!Enabled) return;
            int fc = Time.frameCount;
            if (fc == lastFrame) return;
            lastFrame = fc;
            try
            {
                var ctl = scrController.instance;
                bool playing = Hitch.Playing;
                bool paused = ctl && ctl.paused;
                if (!ReferenceEquals(songOwner, ctl)) { TeardownAll("scene"); songOwner = ctl; triedThisSong = false; }
                var ed = scnEditor.instance; bool editing = ed && !ed.playMode;
#if AUTOTEST
                if (FrameCompare.Paused) editing = false;   // 그림 대조용 멈춤: 게임의 playMode 가 false 로 바뀌어, 끈 그림끼리 대조하고 있었다(lo4, 2026-12-27)
#endif
                // 편집 화면: 재생을 멈춘 직후에는 장식 값이 잠깐 서로 달라 묶음을 풀어 버리고, 맵을 다시 열 때까지 다시 묶지 않았다(Lost 342초: 두 번째 재생부터 840 -> 612 FPS, 2026-12-27).
                // 편집 중에는 원래 렌더러가 그리고, 값은 재생이 시작된 뒤 화면에 들어올 때 다시 읽는다. 곡 중에 풀렸으면 다음 재생 시작 때 다시 묶는다.
                if (editing || (!playing && !paused)) { for (int i = 0; i < groups.Count; i++) Park(groups[i]); if (!editing && TileCull.ReadyNow && groups.Count > 0) CheckIntruders(); if (editing && dissolved && groups.Count == 0) triedThisSong = false; started = true; return; }
                if (playing && !triedThisSong) { triedThisSong = true; dissolved = false; if (groups.Count == 0) Build(); }
                bool first = started; started = false;
                CheckIntruders();
                for (int i = groups.Count - 1; i >= 0; i--)
                {
                    var g = groups[i];
                    if (!g.Active)
                    {
                        // 주차 중: 원래 렌더러가 그린다. 15프레임마다 유니티가 실제로 그린 수를 보고 많으면 다시 켠다.
                        if (HoldPark || (!first && fc % 15 != 0) || fc < g.ConflictUntil || VisibleOriginals(g) < ActivateAt) continue;
                        if (!Activate(g, i)) continue;
                    }
                    if (i >= groups.Count || !ReferenceEquals(groups[i], g)) continue;
                    Sync(g, i);
                    if (i < groups.Count && ReferenceEquals(groups[i], g) && g.Active && !NoConflictPark && g.ConflictDirty)
                    {
                        // 겹치는 동점 장식의 생김새가 다르면 이 프레임은 원래 렌더러로(유니티 순서를 따라 할 수 없다)
                        g.ConflictDirty = false;
                        if (ConflictCount(g, true, true) > 0) { Park(g); Conflicts++; g.ConflictUntil = fc + 30; continue; }
                    }
                    if (i < groups.Count && ReferenceEquals(groups[i], g) && g.Active)
                    {
                        // 화면 안 장식이 적으면(원래 방식이 컬링으로 더 싸다) 주차
                        if (!NoPark && g.InViewCount < ParkBelow) { if (++g.LowFrames > 30) { Park(g); Parks++; } } else g.LowFrames = 0;
                    }
                }
            }
            catch (Exception e) { Lg.I("[타일 장식 묶기] 오류로 끔: " + e.Message); TeardownAll("error"); Enabled = false; }
        }

        // ---------- 묶음 만들기 ----------
        static string ConstKey(Material m)
        {
            var sh = m.shader; var sb = new StringBuilder();
            sb.Append(sh.GetInstanceID()).Append('|').Append(m.renderQueue).Append('|').Append(string.Join(",", m.shaderKeywords)).Append('|');
            for (int i = 0; i < sh.GetPropertyCount(); i++)
            {
                int n = sh.GetPropertyNameId(i);
                if (n == idC || n == idI || n == idU || n == idA) continue;
                switch (sh.GetPropertyType(i))
                {
                    case ShaderPropertyType.Color: { var v = m.GetColor(n); sb.Append(Bits(v.r)).Append(',').Append(Bits(v.g)).Append(',').Append(Bits(v.b)).Append(',').Append(Bits(v.a)); break; }
                    case ShaderPropertyType.Vector: { var v = m.GetVector(n); sb.Append(Bits(v.x)).Append(',').Append(Bits(v.y)).Append(',').Append(Bits(v.z)).Append(',').Append(Bits(v.w)); break; }
                    case ShaderPropertyType.Float: case ShaderPropertyType.Range: sb.Append(Bits(m.GetFloat(n))); break;
                    case ShaderPropertyType.Int: sb.Append(m.GetInteger(n)); break;
                    case ShaderPropertyType.Texture:
                        { var t = m.GetTexture(n); sb.Append(t ? t.GetInstanceID() : 0); var st = m.GetTextureScale(n); var so = m.GetTextureOffset(n); sb.Append('/').Append(Bits(st.x)).Append(',').Append(Bits(st.y)).Append(',').Append(Bits(so.x)).Append(',').Append(Bits(so.y)); break; }
                }
                sb.Append(';');
            }
            return sb.ToString();
        }
        static int Bits(float f) => BitConverter.SingleToInt32Bits(f);

        // 맵을 연 끝(ImagePrefetch.End)에서 부른다. 곡 시작 프레임에서 만들면 Lost 241ms 끊김이었다.
        internal static void BuildNow(Renderer[] sceneRenderers)
        {
            if (!Enabled) return;
            try
            {
                // The BG scan ran before teardown. Use a fresh query if teardown can affect the scene.
                if (groups.Count != 0) sceneRenderers = null;
                TeardownAll("level"); songOwner = scrController.instance; census = null; triedThisSong = false;
                // 표(Census)는 묶을 후보(타일 모양 장식 MinMembers 개 이상)가 있을 때만 Build 가 쓴다. 후보가 될 수 없는 맵은 모든 렌더러 훑기를 건너뛴다
                // (12-14 Arche 열기 표본: TakeCensus 0.3초, 타일 모양 장식 없음). 후보 수는 열기 뒤에 늘지 않는다.
                bool fast = Main.Config?.LoadRObjCensus == true;
                int count = FloorDecoCount(fast);
#if AUTOTEST
                if (LoadRAudit.Check)
                {
                    var decorations = scrDecorationManager.instance?.allDecorations;
                    if (decorations != null)
                    {
                        var objects = decorations.OfType<scrObjectDecoration>().Where(d => d);
                        LoadRAudit.Objects("objfloor.floor-members", objects.Where(d => IsFloor(d, false)).ToArray(),
                            objects.Where(d => IsFloor(d, true)).ToArray());
                    }
                }
#endif
                if (count >= MinMembers) TakeCensus(sceneRenderers); else CensusSkips++;
            }
            catch (Exception e) { Lg.I("[타일 장식 묶기] 열기 끝 만들기 실패: " + e.Message); TeardownAll("error"); }
        }
        static double Ms(long a, long b) => (b - a) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        static void Build()
        {
            if (!LoadShader()) return;
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            // 1) 타일 모양 장식의 FloorMesh 렌더러를 빠른 열쇠(메시·정렬 키·층)로 모은다
            var pre = new Dictionary<string, List<Member>>();
            int nDeco = 0, nFloor = 0, rejNoRenderer = 0, rejHidden = 0, rejShader = 0, rejMats = 0, rejMesh = 0;
            // 장식 관리자 목록에서(FindObjectsByType 는 Lost 에서 모든 오브젝트를 훑어 113ms 였다)
            var mgr = scrDecorationManager.instance;
            System.Collections.IEnumerable src = mgr != null && mgr.allDecorations != null ? (System.Collections.IEnumerable)mgr.allDecorations : UnityEngine.Object.FindObjectsByType<scrObjectDecoration>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            bool fast = Main.Config?.LoadRObjCensus == true;
            foreach (var o0 in src)
            {
                var d = o0 as scrObjectDecoration;
                if (!d) continue; nDeco++;
                if (!IsFloor(d, fast)) continue; nFloor++;
                var fl = d.floor; var fr = fl ? fl.floorRenderer : null; var r = fr ? fr.renderer as MeshRenderer : null;
                if (!r) { rejNoRenderer++; continue; }
                if (r.forceRenderingOff) { rejHidden++; continue; }
                var m = r.sharedMaterial; if (!m || !m.shader || m.shader.name != "ADOFAI/FloorMesh") { rejShader++; continue; }
                if (r.sharedMaterials.Length != 1 || r.HasPropertyBlock()) { rejMats++; continue; }
                var mf = r.GetComponent<MeshFilter>(); if (!mf || !mf.sharedMesh || mf.sharedMesh.subMeshCount != 1) { rejMesh++; continue; }
                string key = mf.sharedMesh.GetInstanceID() + "|" + r.sortingLayerID + "|" + r.sortingOrder + "|" + r.gameObject.layer + "|" + m.shader.GetInstanceID();
                List<Member> l; if (!pre.TryGetValue(key, out l)) pre[key] = l = new List<Member>();
                l.Add(new Member { R = r, Go = r.gameObject, M = m, D = d, Fl = fl, FR = fr, Seq = nDeco });
            }
            long t1 = System.Diagnostics.Stopwatch.GetTimestamp();
            // 2) 충분히 큰 것만 상수 열쇠로 다시 나눈다
            var cands = new List<List<Member>>();
            foreach (var kv in pre)
            {
                if (kv.Value.Count < MinMembers) continue;
                var sub = new Dictionary<string, List<Member>>();
                foreach (var m in kv.Value) { string k = ConstKeyFast(m.M); List<Member> l; if (!sub.TryGetValue(k, out l)) sub[k] = l = new List<Member>(); l.Add(m); }
                foreach (var l in sub.Values) if (l.Count >= MinMembers) cands.Add(l);
            }
            long t2 = System.Diagnostics.Stopwatch.GetTimestamp();
            var log = new StringBuilder();
            if (cands.Count > 0)
            {
                // 3) 같은 정렬 키를 쓰는 다른 렌더러: 맵 열기 끝에 센 표(Census)에서 이 묶음 후보를 뺀다
                if (census == null) TakeCensus();
                long t3 = System.Diagnostics.Stopwatch.GetTimestamp();
                foreach (var list in cands)
                {
                    if (list.Count > MaxSlots) { log.Append(" skip(n=").Append(list.Count).Append(" >1023)"); continue; }
                    var r0 = list[0].R; int below, above, same; float minGap;
                    var allIds = new HashSet<int>(); foreach (var l2 in cands) foreach (var m2 in l2) allIds.Add(m2.R.GetInstanceID());
                    Others(allIds, r0.sortingLayerID, r0.sortingOrder, r0.sharedMaterial.shader.GetInstanceID(), r0.bounds.center.z, out below, out above, out same, out minGap);
                    // 같은 열쇠의 다른 묶음 후보(같은 셰이더)도 섞여 그려졌으므로 same
                    foreach (var other in cands) if (!ReferenceEquals(other, list) && other[0].R.sortingLayerID == r0.sortingLayerID && other[0].R.sortingOrder == r0.sortingOrder && other[0].R.bounds.center.z == r0.bounds.center.z) same += other.Count;
                    float z0 = r0.bounds.center.z; bool zOk = true;
                    foreach (var m in list) if (m.R.bounds.center.z != z0) { zOk = false; break; }
                    if (!zOk || same > 0 || (below > 0 && above > 0))
                    { log.Append(" skip(n=").Append(list.Count).Append(" z=").Append(zOk).Append(" same=").Append(same).Append(" below=").Append(below).Append(" above=").Append(above).Append(')'); continue; }
                    // 동점(셰이더 같음) 안에서는 재질 인스턴스 ID 오름차순으로 그린다
                    switch (OrderMode)
                    {
                        case 1: list.Sort((a, b) => b.M.GetInstanceID().CompareTo(a.M.GetInstanceID())); break;
                        case 2: list.Sort((a, b) => a.R.GetInstanceID().CompareTo(b.R.GetInstanceID())); break;
                        case 3: list.Sort((a, b) => b.R.GetInstanceID().CompareTo(a.R.GetInstanceID())); break;
                        case 4: list.Sort((a, b) => a.Go.GetInstanceID().CompareTo(b.Go.GetInstanceID())); break;
                        case 5: list.Sort((a, b) => b.Go.GetInstanceID().CompareTo(a.Go.GetInstanceID())); break;
                        case 6: list.Sort((a, b) => a.Seq.CompareTo(b.Seq)); break;
                        case 7: list.Sort((a, b) => b.Seq.CompareTo(a.Seq)); break;
                        case 8: list.Sort((a, b) => a.D.GetInstanceID().CompareTo(b.D.GetInstanceID())); break;
                        case 9: list.Sort((a, b) => b.D.GetInstanceID().CompareTo(a.D.GetInstanceID())); break;
                        default: list.Sort((a, b) => a.M.GetInstanceID().CompareTo(b.M.GetInstanceID())); break;
                    }
                    var g = MakeGroup(list, below > 0 ? +1 : (above > 0 ? -1 : 0), z0, minGap);
                    if (g != null) { groups.Add(g); log.Append(" group(n=").Append(list.Count).Append(" below=").Append(below).Append(" above=").Append(above).Append(" minGap=").Append(minGap.ToString("R")).Append(')'); }
                }
                log.Append(" | 다른 렌더러 훑기 ").Append(Ms(t2, t3).ToString("F1")).Append("ms");
            }
            long t4 = System.Diagnostics.Stopwatch.GetTimestamp();
            Builds++;
            LastBuild = "build " + Ms(t0, t4).ToString("F1") + "ms deco=" + nDeco + " floor=" + nFloor + " 거절(렌더러 " + rejNoRenderer + " 숨김 " + rejHidden + " 셰이더 " + rejShader + " 재질 " + rejMats + " 메시 " + rejMesh + ") (모으기 " + Ms(t0, t1).ToString("F1") + " 상수 " + Ms(t1, t2).ToString("F1") + ") candidates=" + cands.Count + log;
            if (nFloor > 0) Lg.I("[타일 장식 묶기] " + LastBuild);
        }

        // ---------- 원래 렌더러의 보임 알림 흉내 ----------
        // 원래 타일은 OnBecameInvisible 에서 scrFloor 를 끄고(글로우도 안 보일 때) OnBecameVisible 에서 켠다. 렌더러를 숨기면 유니티가 "안 보임"을
        // 보내 장식의 알파·색 갱신이 멈췄다(Lost 290초 화면 차이). 숨긴 동안 유니티 알림은 막고, 원래 렌더러가 보였을지(경계 상자 대 카메라 절두체)
        // 를 직접 판단해 바뀌는 순간 게임 원래 함수를 부른다(컬링 직전, 유니티가 부르는 단계와 같은 프레임).
        static bool ourCall;
        static readonly Camera[] camBuf = new Camera[16];
        static readonly List<Plane[]> camPlanes = new List<Plane[]>(); static readonly List<int> camMasks = new List<int>();
        static int planesFrame = -1; static readonly List<Plane[]> planePool = new List<Plane[]>();
        static void PreparePlanes()
        {
            if (planesFrame == Time.frameCount) return; planesFrame = Time.frameCount;
            camPlanes.Clear(); camMasks.Clear();
            int n = Camera.GetAllCameras(camBuf);
            for (int i = 0; i < n; i++)
            {
                var c = camBuf[i]; if (!c || !c.enabled) continue;
                // 카메라마다 평면 배열을 다시 쓴다(매 프레임 새 배열 할당 없음; 곡 중에는 GC 가 멈춰 할당이 곧 비용)
                while (planePool.Count <= camPlanes.Count) planePool.Add(new Plane[6]);
                var pl = planePool[camPlanes.Count]; GeometryUtility.CalculateFrustumPlanes(c, pl); camPlanes.Add(pl); camMasks.Add(c.cullingMask);
            }
        }
        // 이 묶음의 층을 그리는 켜진 카메라가 주 카메라 하나뿐인지(그래야 화면 사각형 판정만으로 보임을 정할 수 있다)
        static bool SingleCamFor(Group g)
        {
            if (!g.Cam || g.Ms.Length == 0 || !g.Ms[0].Go) return false;
            int bit = 1 << g.Layer, n = 0; bool main = false;
            int cnt = Camera.GetAllCameras(camBuf);
            for (int i = 0; i < cnt; i++) { var c = camBuf[i]; if (!c || !c.enabled || (c.cullingMask & bit) == 0) continue; n++; if (c == g.Cam) main = true; }
            return n == 1 && main;
        }
        static bool WouldBeVisible(Member m, int layerBit)
        {
            var b = m.R.bounds;
            for (int i = 0; i < camPlanes.Count; i++) if ((camMasks[i] & layerBit) != 0 && GeometryUtility.TestPlanesAABB(camPlanes[i], b)) return true;
            return false;
        }
        static System.Reflection.MethodInfo becameVis, becameInvis;
        // 진단(상한, 화면 정확성 아님): 묶음 장식의 scrFloor 스크립트를 꺼 Update/LateUpdate 비용을 뺀다
        internal static bool ScriptsOffDiag;
        internal static int DebugScriptsOff() { ScriptsOffDiag = true; int n = 0; foreach (var g in groups) foreach (var m in g.Ms) if (m.Fl && m.Fl.enabled) { m.Fl.enabled = false; n++; } return n; }
        static void CallVis(Member m, bool vis)
        {
            if (!m.Fl || ScriptsOffDiag) return;
            ourCall = true;
            try { (vis ? becameVis : becameInvis)?.Invoke(m.Fl, null); } catch (Exception e) { Lg.I("[타일 장식 묶기] 보임 알림 오류: " + e.Message); }
            finally { ourCall = false; }
            VisCalls++;
        }
        internal static long VisCalls, VisBlocked, ExactTests, DeepHits, SyncFrames, SingleCamFrames;
        public static bool BlockVis(scrFloor __instance)
        {
            if (!TrackFloorBatch.BlockVis(__instance)) return false;
            if (BlockAllVis && !ourCall) { VisBlocked++; return false; }   // 진단: 정직한 숨김 상한(스크립트는 그대로 돌게)
            if (ourCall || groups.Count == 0 || (object)__instance == null) return true;
            Member m; if (!byId.TryGetValue(__instance.GetInstanceID(), out m) || m.Out) return true;
            foreach (var g in groups) if ((g.Active || HoldPark) && Array.IndexOf(g.Ms, m) >= 0) { VisBlocked++; return false; }
            return true;
        }

        static int VisibleOriginals(Group g) { int n = 0; foreach (var m in g.Ms) if (!m.Out && m.R && m.R.isVisible) n++; return n; }
        static void UpdateCircle(Group g, Member m)
        {
            var l = m.L2W; var c = l.MultiplyPoint3x4(g.LocalCenter);
            float sx = new Vector3(l.m00, l.m10, l.m20).magnitude, sy = new Vector3(l.m01, l.m11, l.m21).magnitude, sz = new Vector3(l.m02, l.m12, l.m22).magnitude;
            m.Cx = c.x; m.Cy = c.y; m.Rad = g.LocalRad * Mathf.Max(sx, Mathf.Max(sy, sz)) * 1.05f + 0.01f;
        }

        // ---------- 겹침 동점 충돌 ----------
        // 2026-12-09 Lost 290초 측정: 같은 정렬 키(층·순서·셰이더)의 장식끼리 유니티가 그리는 순서는 둘만 남기면 재질 ID 오름차순(43/43)이지만
        // 전체 장면에서는 같은 쌍이 반대로 그려진다(정렬이 안정적이지 않다: 다른 렌더러 수에 따라 바뀜). 고정 순서로는 따라 할 수 없다.
        // 그래서 화면 안에서 겹치고(경계 원) 생김새(색·아이콘 색·알파[·노이즈 위치])가 다른 쌍이 있는 프레임은 원래 렌더러로 그린다.
        static readonly Dictionary<long, List<Member>> conflictGrid = new Dictionary<long, List<Member>>();
        static readonly Stack<List<Member>> gridPool = new Stack<List<Member>>();
        internal static long Conflicts, ConflictChecks;
        internal static bool ConflictUseU, NoConflictPark;
        // 알파 0(_Alpha 0 또는 색 알파 0)인 장식은 그려도 픽셀을 안 바꾼다(One OneMinusSrcAlpha, 셰이더가 알파를 곱함): 순서와 무관.
        static bool Shows(Member m) { return !m.Out && m.InView && m.Vis && m.A > 0f && m.C.a > 0f; }
        static bool Differ(Member a, Member b, bool withU) { return a.C != b.C || a.IC != b.IC || a.A != b.A || (withU && a.U != b.U); }
        static int ConflictCount(Group g, bool withU, bool stopAtFirst)
        {
            ConflictChecks++;
            float cell = 0; foreach (var m in g.Ms) if (Shows(m) && m.Rad * 2 > cell) cell = m.Rad * 2;
            if (cell <= 0) return 0;
            foreach (var l in conflictGrid.Values) { l.Clear(); gridPool.Push(l); }
            conflictGrid.Clear();
            float inv = 1f / cell;
            foreach (var m in g.Ms)
            {
                if (!Shows(m)) continue;
                long k = ((long)Mathf.FloorToInt(m.Cx * inv) << 32) ^ (uint)Mathf.FloorToInt(m.Cy * inv);
                List<Member> l; if (!conflictGrid.TryGetValue(k, out l)) { l = gridPool.Count > 0 ? gridPool.Pop() : new List<Member>(); conflictGrid[k] = l; }
                l.Add(m);
            }
            int n = 0;
            foreach (var m in g.Ms)
            {
                if (!Shows(m)) continue;
                int cx = Mathf.FloorToInt(m.Cx * inv), cy = Mathf.FloorToInt(m.Cy * inv);
                for (int dx = -1; dx <= 1; dx++) for (int dy = -1; dy <= 1; dy++)
                {
                    List<Member> l; if (!conflictGrid.TryGetValue(((long)(cx + dx) << 32) ^ (uint)(cy + dy), out l)) continue;
                    foreach (var o in l)
                    {
                        if (o.Slot <= m.Slot) continue;
                        float ddx = o.Cx - m.Cx, ddy = o.Cy - m.Cy, rr = o.Rad + m.Rad;
                        if (ddx * ddx + ddy * ddy >= rr * rr) continue;
                        if (!Differ(m, o, withU)) continue;
                        n++; if (stopAtFirst) return n;
                    }
                }
            }
            return n;
        }
        internal static string DebugConflicts()
        {
            var sb = new StringBuilder("conflicts");
            foreach (var g in groups) sb.Append(" | n=").Append(g.Ms.Length).Append(" active=").Append(g.Active).Append(" inView=").Append(g.InViewCount)
                .Append(" CIA=").Append(ConflictCount(g, false, false)).Append(" CIAU=").Append(ConflictCount(g, true, false));
            return sb.ToString();
        }
        // 곡이 멈추면(편집기 등) 원래 렌더러로 그리고 운반 렌더러를 끈다. 재생이 다시 시작되면 Activate 가 확인 뒤 켠다.
        static void Park(Group g)
        {
            if (!g.Active) return;
            foreach (var m in g.Ms) if (m.R && !m.Out) m.R.forceRenderingOff = false;
            if (g.CR) g.CR.enabled = false;
            g.Active = false;
        }
        // 다시 켜기: 원래 렌더러만 숨기고 각 장식은 "화면 밖"으로 표시해 둔다. Sync 가 화면 안 장식만 들어오는 순간 모두 다시 읽는다
        // (예전: 957개 모두 재질 해시·값을 다시 읽어 약 3ms, Lost 280~300초 주차/켜기 반복에서 손해).
        static bool Activate(Group g, int index)
        {
            if (g.Quiet != null) Array.Clear(g.Quiet, 0, g.Quiet.Length);
            foreach (var m in g.Ms)
            {
                if (m.Out) continue;
                if (!m.R || !m.Go) { Dissolve(index, "gone"); return false; }
                // 위치는 모두 새로 읽는다(주차 중 부모가 움직이면 hasChanged 가 안 켜질 수 있다: 290초 화면 차이). 재질 값은 들어올 때.
                var l = m.R.localToWorldMatrix; if (!Same(l.m23, g.ZT)) { Dissolve(index, "z"); return false; }
                if (l != m.L2W) { m.L2W = l; UpdateCircle(g, m); Write(g, m); } m.T.hasChanged = false;
                m.WouldVis = m.R.isVisible;   // 숨기기 전 유니티가 아는 보임 상태
                m.InView = false; m.R.forceRenderingOff = true;
            }
            if (g.Hi >= g.Lo) { int a = g.Lo * 16, cnt = (g.Hi - g.Lo + 1) * 16; g.MBuf.SetData(g.MData, a, a, cnt); g.PBuf.SetData(g.PData, a, a, cnt); g.Lo = int.MaxValue; g.Hi = -1; }
            if (g.CR) g.CR.enabled = true;
            g.Active = true; g.LowFrames = 0; Activations++;
            return true;
        }
        internal static long Activations;

        // 맵 열기 끝(BuildNow)에서 한 번: 렌더러를 (정렬 층, 순서) -> (셰이더 ID -> 수) 표로. 묶음을 만들 때 다른 렌더러와의 순서를 판단한다.
        // 이 표 뒤에 새로 생긴 렌더러는 모른다(매 곡 시작에 다시 세지 않는 이유: Lost 모든 렌더러 훑기 95ms).
        struct CensusRow { public int Rid, Sid; public float Z; }
        static Dictionary<long, List<CensusRow>> census;
        static readonly Dictionary<int, long> censusKeyOf = new Dictionary<int, long>();
        internal static int CensusSkips;
        static bool IsFloor(scrObjectDecoration decoration, bool fast)
            => fast ? decoration.objectType == ObjectDecorationType.Floor : decoration.objectType.ToString() == "Floor";

        static int FloorDecoCount(bool fast)
        {
            var mgr = scrDecorationManager.instance; int n = 0;
            if (mgr == null || mgr.allDecorations == null) return int.MaxValue;   // 모르면 원래대로 센다
            foreach (var o0 in mgr.allDecorations) if (o0 is scrObjectDecoration d && d && IsFloor(d, fast)) n++;
            return n;
        }
        static Renderer[] SceneRenderers() => UnityEngine.Object.FindObjectsByType<Renderer>(FindObjectsInactive.Include, FindObjectsSortMode.None);

        static void TakeCensus(Renderer[] shared = null)
        {
#if AUTOTEST
            long start = LoadRAudit.Start();
#endif
            bool useShared = shared != null && Main.Config?.LoadRSceneRenderers == true;
            var source = useShared ? shared : SceneRenderers();
            bool fast = Main.Config?.LoadRObjCensus == true;
            census = new Dictionary<long, List<CensusRow>>();
            censusKeyOf.Clear();
            FillCensus(source, fast, census, censusKeyOf);
#if AUTOTEST
            if (LoadRAudit.Check)
            {
                var original = useShared ? SceneRenderers() : source;
                if (shared != null) LoadRAudit.Objects("bgcam.shared-renderers", original, shared);
                var rows = new Dictionary<long, List<CensusRow>>();
                var keys = new Dictionary<int, long>();
                FillCensus(original, !fast, rows, keys);
                int mismatches = 0;
                foreach (var pair in rows)
                {
                    if (!census.TryGetValue(pair.Key, out var actual) || pair.Value.Count != actual.Count) { mismatches++; continue; }
                    for (int i = 0; i < actual.Count; i++)
                    {
                        var a = actual[i]; var b = pair.Value[i];
                        if (a.Rid != b.Rid || a.Sid != b.Sid || Bits(a.Z) != Bits(b.Z)) mismatches++;
                    }
                }
                mismatches += census.Count - rows.Keys.Count(census.ContainsKey);
                foreach (var pair in keys)
                    if (!censusKeyOf.TryGetValue(pair.Key, out long key) || key != pair.Value) mismatches++;
                mismatches += censusKeyOf.Count - keys.Keys.Count(censusKeyOf.ContainsKey);
                LoadRAudit.Result("objfloor.census", source.Length, mismatches, "shared=" + useShared);
                if (mismatches != 0 && (useShared || fast))
                {
                    census.Clear(); censusKeyOf.Clear();
                    FillCensus(original, false, census, censusKeyOf);
                }
            }
            LoadRAudit.End("objfloor.census", start);
#endif
        }
        static void FillCensus(Renderer[] source, bool fast, Dictionary<long, List<CensusRow>> rows, Dictionary<int, long> keys)
        {
            var floorShaders = fast ? new Dictionary<int, bool>() : null;
            foreach (var o in source)
            {
                if (!o) continue;
                long k = ((long)o.sortingLayerID << 32) ^ (uint)o.sortingOrder;
                var om = o.sharedMaterial;
                int rid = o.GetInstanceID();
                var shader = om ? om.shader : null;
                int sid = shader ? shader.GetInstanceID() : 0;
                bool floor = false;
                if (shader && (!fast || !floorShaders.TryGetValue(sid, out floor)))
                {
                    floor = shader.name == "ADOFAI/FloorMesh";
                    if (fast) floorShaders.Add(sid, floor);
                }
                if (floor) keys[rid] = k;
                if (!rows.TryGetValue(k, out var bucket)) rows[k] = bucket = new List<CensusRow>();
                bucket.Add(new CensusRow { Rid = rid, Sid = sid, Z = o.bounds.center.z });
            }
        }
        // (층, 순서) 의 다른 렌더러를 셰이더 ID 로 센다: 열기 끝 표에서, 그때 그 키에 있던 후보 타일 장식 자신은 뺀다.
        // (층, 순서) 의 다른 렌더러: 거리(경계 중심 z)가 정확히 같은 것만 동점(셰이더 ID -> 재질 ID 순)이다. 거리가 다르면 거리 순이므로
        // 운반 렌더러를 미는 거리는 가장 가까운 다른 거리 차의 절반보다 작게(Lost 290초: 2e-4 밀기가 가까운 다른 거리의 타일과 순서를 뒤집어 이음매 1px).
        static void Others(HashSet<int> memberIds, int layer, int order, int floorShader, float z0, out int below, out int above, out int same, out float minGap)
        {
            below = above = same = 0; minGap = float.PositiveInfinity;
            long key = ((long)layer << 32) ^ (uint)order;
            List<CensusRow> rows;
            if (!census.TryGetValue(key, out rows)) return;
            foreach (var row in rows)
            {
                if (memberIds.Contains(row.Rid)) continue;
                if (row.Z != z0) { float gap = Math.Abs(row.Z - z0); if (gap < minGap) minGap = gap; continue; }
                if (row.Sid == floorShader) same++; else if (row.Sid < floorShader) below++; else above++;
            }
        }
        static float ShiftFor(int side, float minGap)
        {
            if (side == 0) return 0f;
            float mag = Math.Min(2e-4f, float.IsInfinity(minGap) ? 2e-4f : minGap * 0.5f);
            float dz = side > 0 ? -mag : mag; var cam = Camera.main; if (cam && cam.transform.forward.z < 0) dz = -dz;
            return dz;
        }
        static int CountKey(List<List<Member>> cands, int layer, int order) { int n = 0; foreach (var l in cands) foreach (var m in l) if (m.R.sortingLayerID == layer && m.R.sortingOrder == order) n++; return n; }
        // 문자열 없이 상수 값을 비교하기 위한 열쇠(같은 셰이더 안에서만 쓴다): 값 비트를 64비트 해시 두 개로.
        static readonly int idIconTexK = Shader.PropertyToID("_IconTex"), idIconAngleK = Shader.PropertyToID("_IconAngle"),
            idIconScaleK = Shader.PropertyToID("_IconScale"), idIconFlipK = Shader.PropertyToID("_IconFlipped");
        // skipIcons: 트랙 묶기(TrackFloorBatch)는 아이콘 텍스처·각도·크기·뒤집기를 칸별 값으로 넣는다.
        internal static string ConstKeyFast(Material m, bool skipIcons = false)
        {
            var sh = m.shader; ulong h1 = 1469598103934665603UL, h2 = 0x9E3779B97F4A7C15UL;
            void Mix(int v) { unchecked { h1 = (h1 ^ (uint)v) * 1099511628211UL; h2 = (h2 + (uint)v) * 0xBF58476D1CE4E5B9UL; h2 ^= h2 >> 31; } }
            Mix(sh.GetInstanceID()); Mix(m.renderQueue); foreach (var kw in m.shaderKeywords) Mix(kw.GetHashCode());
            for (int i = 0; i < sh.GetPropertyCount(); i++)
            {
                int n = sh.GetPropertyNameId(i);
                if (n == idC || n == idI || n == idU || n == idA) continue;
                if (skipIcons && (n == idIconTexK || n == idIconAngleK || n == idIconScaleK || n == idIconFlipK)) continue;
                Mix(n);
                switch (sh.GetPropertyType(i))
                {
                    case ShaderPropertyType.Color: { var v = m.GetColor(n); Mix(Bits(v.r)); Mix(Bits(v.g)); Mix(Bits(v.b)); Mix(Bits(v.a)); break; }
                    case ShaderPropertyType.Vector: { var v = m.GetVector(n); Mix(Bits(v.x)); Mix(Bits(v.y)); Mix(Bits(v.z)); Mix(Bits(v.w)); break; }
                    case ShaderPropertyType.Float: case ShaderPropertyType.Range:
                        // 아이콘 각도 -0 은 0 과 같다(돌리기의 사인·코사인이 같다). 효과가 끝나며 -0 을 남긴 장식 9개 때문에 957개 묶음이 풀리고, 다시 묶이지도 않았다(Lost 60초, 2026-12-27)
                        { float v = m.GetFloat(n); Mix(n == idIconAngleK && v == 0f ? 0 : Bits(v)); break; }
                    case ShaderPropertyType.Int: Mix(m.GetInteger(n)); break;
                    case ShaderPropertyType.Texture: { var t = m.GetTexture(n); Mix(t ? t.GetInstanceID() : 0); var st = m.GetTextureScale(n); var so = m.GetTextureOffset(n); Mix(Bits(st.x)); Mix(Bits(st.y)); Mix(Bits(so.x)); Mix(Bits(so.y)); break; }
                }
            }
            return h1.ToString("X16") + h2.ToString("X16");
        }

        // side: +1 = 다른 렌더러(셰이더 ID 작음)보다 뒤에 그림 -> 더 가깝게(거리 감소), -1 = 앞에 그림 -> 더 멀게, 0 = 다른 렌더러 없음
        static Group MakeGroup(List<Member> list, int side, float z0, float minGap)
        {
            var r0 = list[0].R; var mf0 = r0.GetComponent<MeshFilter>(); var b = mf0.sharedMesh;
            float zt = r0.localToWorldMatrix.m23; foreach (var mm in list) if (!Same(mm.R.localToWorldMatrix.m23, zt)) return null;   // 거리 정렬이 같아야 한다
            var bv = b.vertices; var bc = b.colors; var bu = b.uv; var bu2 = b.uv2; var bt = b.triangles;
            if (bv.Length == 0 || bc.Length != bv.Length || bu.Length != bv.Length || bu2.Length != bv.Length) return null;
            int n = list.Count, nv = bv.Length, nt = bt.Length;
            var v = new Vector3[n * nv]; var col = new Color[n * nv]; var uv = new Vector2[n * nv]; var uv2 = new Vector2[n * nv]; var uv3 = new Vector2[n * nv]; var tri = new int[n * nt];
            for (int i = 0; i < n; i++)
            {
                Array.Copy(bv, 0, v, i * nv, nv); Array.Copy(bc, 0, col, i * nv, nv); Array.Copy(bu, 0, uv, i * nv, nv); Array.Copy(bu2, 0, uv2, i * nv, nv);
                for (int k = 0; k < nv; k++) uv3[i * nv + k] = new Vector2(i, 0);
                for (int k = 0; k < nt; k++) tri[i * nt + k] = bt[k] + i * nv;
            }
            var mesh = new Mesh { name = "SF ObjFloorBatch", indexFormat = n * nv > 65535 ? IndexFormat.UInt32 : IndexFormat.UInt16, hideFlags = HideFlags.HideAndDontSave };
            mesh.vertices = v; mesh.colors = col; mesh.uv = uv; mesh.uv2 = uv2; mesh.uv3 = uv3; mesh.triangles = tri;
            // 거리 정렬은 경계 중심 z 로: 원래 장식과 같은 z, 다른 렌더러와 순서를 맞출 때만 2e-4 밀기. 가로세로는 넉넉히.
            float dz = ShiftFor(side, minGap);
            mesh.bounds = new Bounds(new Vector3(0, 0, z0 + dz), new Vector3(1e6f, 1e6f, 0f));
            var mat = new Material(shader) { name = "SF ObjFloorBatch", hideFlags = HideFlags.HideAndDontSave };
            mat.CopyPropertiesFromMaterial(list[0].M);
            mat.shaderKeywords = list[0].M.shaderKeywords; mat.renderQueue = list[0].M.renderQueue;
            var go = new GameObject("SF ObjFloorBatch") { layer = r0.gameObject.layer, hideFlags = HideFlags.HideAndDontSave };
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            var cr = go.AddComponent<MeshRenderer>();
            cr.sharedMaterial = mat; cr.sortingLayerID = r0.sortingLayerID; cr.sortingOrder = r0.sortingOrder;
            cr.shadowCastingMode = ShadowCastingMode.Off; cr.receiveShadows = false; cr.lightProbeUsage = LightProbeUsage.Off; cr.reflectionProbeUsage = ReflectionProbeUsage.Off;
            cr.motionVectorGenerationMode = MotionVectorGenerationMode.ForceNoMotion; cr.allowOcclusionWhenDynamic = false;
            var g = new Group { Ms = list.ToArray(), Layer = r0.gameObject.layer, SortLayer = r0.sortingLayerID, SortOrder = r0.sortingOrder, Queue = list[0].M.renderQueue, Base = b, Go = go, CR = cr, Mesh = mesh, Mat = mat,
                MBuf = new GraphicsBuffer(GraphicsBuffer.Target.Constant, MaxSlots * 4, 16), PBuf = new GraphicsBuffer(GraphicsBuffer.Target.Constant, MaxSlots * 4, 16),
                MData = new float[MaxSlots * 16], PData = new float[MaxSlots * 16], Key = ConstKeyFast(list[0].M) };
            mat.SetConstantBuffer("FloorMatrices", g.MBuf, 0, MaxSlots * 64);
            mat.SetConstantBuffer("FloorProps", g.PBuf, 0, MaxSlots * 64);
            g.Flash = list[0].M.GetFloat(idF); g.Z = z0; g.ZT = zt; g.Side = side; g.FloorShader = list[0].M.shader.GetInstanceID(); g.MinGap = minGap;
            var lb = b.bounds; g.LocalCenter = lb.center; g.LocalRad = lb.extents.magnitude;
            g.Cam = scrCamera.instance ? scrCamera.instance.GetComponent<Camera>() : null; if (!g.Cam) g.Cam = Camera.main;
            for (int i = 0; i < n; i++)
            {
                var m = g.Ms[i]; m.Slot = i; m.T = m.R.transform; m.Vis = m.R.enabled && m.Go.activeInHierarchy; m.L2W = m.R.localToWorldMatrix; m.T.hasChanged = false; m.Crc = m.M.ComputeCRC();
                BindNative(m);
                ReadProps(m); Write(g, m); UpdateCircle(g, m);
                Register(m);
            }
            g.SortLayerRaw = g.Ms[0].NOk ? EngineRead.SortLayerRaw(g.Ms[0].PR) : int.MinValue;
            if (g.SortLayerRaw == int.MinValue) foreach (var mm in g.Ms) mm.NOk = false;
            cr.enabled = false;   // 주차 상태로 시작: 재생이 시작되면 Activate
            g.MBuf.SetData(g.MData); g.PBuf.SetData(g.PData); g.Lo = int.MaxValue; g.Hi = -1;
            TrackFloorBatch.Intrude(cr);
            return g;
        }

        // 칸: 행렬 열 4개(원래 unity_ObjectToWorld 와 같은 값), _Color, _IconColor, _UV2Offset, (_Alpha,0,0,0). 꺼진 장식은 행렬 0(그리는 픽셀 없음).
        static void Write(Group g, Member m)
        {
            g.ConflictDirty = true;
            int o = m.Slot * 16; var d = g.MData; var p = g.PData;
            if (m.Vis)
            {
                var x = m.L2W;
                d[o] = x.m00; d[o + 1] = x.m10; d[o + 2] = x.m20; d[o + 3] = x.m30;
                d[o + 4] = x.m01; d[o + 5] = x.m11; d[o + 6] = x.m21; d[o + 7] = x.m31;
                d[o + 8] = x.m02; d[o + 9] = x.m12; d[o + 10] = x.m22; d[o + 11] = x.m32;
                d[o + 12] = x.m03; d[o + 13] = x.m13; d[o + 14] = x.m23; d[o + 15] = x.m33;
            }
            else for (int k = 0; k < 16; k++) d[o + k] = 0f;
            var c = m.C; p[o] = c.r; p[o + 1] = c.g; p[o + 2] = c.b; p[o + 3] = c.a;
            var ic = m.IC; p[o + 4] = ic.r; p[o + 5] = ic.g; p[o + 6] = ic.b; p[o + 7] = ic.a;
            var u = m.U; p[o + 8] = u.x; p[o + 9] = u.y; p[o + 10] = u.z; p[o + 11] = u.w;
            p[o + 12] = m.A; p[o + 13] = 0; p[o + 14] = 0; p[o + 15] = 0;
            if (m.Slot < g.Lo) g.Lo = m.Slot; if (m.Slot > g.Hi) g.Hi = m.Slot;
            SlotWrites++;
        }

        // ---------- 매 프레임 ----------
        static bool alphaHooked;
        // 안 보이는 타일 빼기(TileGhost)가 같이 쓴다
        internal static bool AlphaHooked { get { return alphaHooked; } }
        internal static bool Owns(scrFloor f) { return groups.Count > 0 && byId.ContainsKey(f.GetInstanceID()); }
        internal static bool WouldBeVisible(Renderer r)
        {
            PreparePlanes(); int bit = 1 << r.gameObject.layer; var b = r.bounds;
            for (int i = 0; i < camPlanes.Count; i++) if ((camMasks[i] & bit) != 0 && GeometryUtility.TestPlanesAABB(camPlanes[i], b)) return true;
            return false;
        }
        internal static void DebugAlphaPoll() { alphaHooked = false; }
        internal static long AlphaSets;
        public static IEnumerable<HarmonyLib.CodeInstruction> AlphaTranspiler(IEnumerable<HarmonyLib.CodeInstruction> instructions)
        {
            var list = new List<HarmonyLib.CodeInstruction>(instructions);
            var setFloat = AccessTools.Method(typeof(Material), "SetFloat", new[] { typeof(int), typeof(float) });
            var alphaField = AccessTools.Field(typeof(scrFloor), "ShaderProperty_Alpha");
            int found = 0;
            for (int i = 0; i < list.Count; i++)
            {
                if (!list[i].Calls(setFloat)) continue;
                bool alpha = false; for (int k = Math.Max(0, i - 6); k < i; k++) if (list[k].LoadsField(alphaField)) alpha = true;
                if (!alpha) continue;
                list.Insert(i + 1, new HarmonyLib.CodeInstruction(System.Reflection.Emit.OpCodes.Ldarg_0));
                list.Insert(i + 2, new HarmonyLib.CodeInstruction(System.Reflection.Emit.OpCodes.Call, AccessTools.Method(typeof(ObjFloorBatch), nameof(AlphaSet))));
                found++; i += 2;
            }
            alphaHooked = found == 1;
            if (found != 1) Lg.I("[타일 장식 묶기] scrFloor.LateUpdate 의 _Alpha 쓰기 " + found + "곳(1곳이어야 함) -> 매 프레임 읽기");
            return list;
        }
        public static void AlphaSet(scrFloor f)
        {
            TileGhost.AlphaSet(f);
            if (groups.Count == 0 || (object)f == null) return;
            AlphaSets++;
            Member m; if (byId.TryGetValue(f.GetInstanceID(), out m)) { m.AlphaDirty = true; Wake(m); }
        }
        public static void FlashTouch(FloorRenderer __instance)
        {
            if (groups.Count == 0 || (object)__instance == null) return;
            Member m; if (byId.TryGetValue(__instance.GetInstanceID(), out m)) { m.FlashWatch = true; Wake(m); }
        }
        static void ReadProps(Member m)
        {
            var M = m.M; m.C = M.GetColor(idC); m.IC = M.GetColor(idI); m.U = M.GetVector(idU); m.A = M.GetFloat(idA); m.F = M.GetFloat(idF);
        }
        static bool Same(float a, float b) => BitConverter.SingleToInt32Bits(a) == BitConverter.SingleToInt32Bits(b);
        static bool Same(Color a, Color b) => Same(a.r, b.r) && Same(a.g, b.g) && Same(a.b, b.b) && Same(a.a, b.a);
        static bool Same(Vector4 a, Vector4 b) => Same(a.x, b.x) && Same(a.y, b.y) && Same(a.z, b.z) && Same(a.w, b.w);
        // 매 프레임: 켜짐(활성), 정렬 키, 변환 바뀜 표시(hasChanged: 게임·다른 모드는 안 씀, 확인함), 장식마다 다른 값 4개 + _Flash.
        // 그 밖의 상수(스타일·아이콘·텍스처·키워드·메시·재질 교체)는 그 값을 바꾸는 게임 함수에 건 후처리(Touch)가 표시하면 상수 열쇠를 다시 비교한다.
        internal static bool NatOff;   // 진단: 바로 읽기 끄기(objbatchdbg natoff)
        static void BindNative(Member m)
        {
            m.NOk = false;
            if (!EngineRead.Ok) return;
            m.PT = EngineRead.Ptr(m.T); m.PR = EngineRead.Ptr(m.R); m.PG = EngineRead.Ptr(m.Go);
            m.NOk = m.PT != 0 && m.PR != 0 && m.PG != 0 && EngineRead.RendererOk(m.PR);
        }
        // r.enabled && go.activeInHierarchy 와 같은 값(짧은 평가 순서도 같게)
        static bool RenderOn(Member m, MeshRenderer r, bool nat)
        {
            if (!nat) return r.enabled && m.Go.activeInHierarchy;
            if (!EngineRead.RendererEnabled(m.PR)) return false;
            int a = EngineRead.ActiveInHierarchy(m.PG);
            return a == 1 || (a == -1 && m.Go.activeInHierarchy);
        }
#if DEV || AUTOTEST
        internal static long NatChecks, NatMismatch; internal static string NatFirst = "";
        // 진단: 모든 장식에 대해 바로 읽은 값과 원래 API 값을 대조한다(비용 큼, 측정 판에서는 쓰지 않는다)
        internal static bool NatVerify;
        static void VerifyNative(Group g)
        {
            foreach (var m in g.Ms)
            {
                if (m.Out || !m.NOk || !m.R || !m.Go) continue;
                NatChecks++;
                int hc = EngineRead.HasChanged(m.PT); int a = EngineRead.ActiveInHierarchy(m.PG);
                string bad = null;
                if (hc != -1 && (hc == 1) != m.T.hasChanged) bad = "hasChanged";
                else if (EngineRead.RendererEnabled(m.PR) != m.R.enabled) bad = "enabled";
                else if (a != -1 && (a == 1) != m.Go.activeInHierarchy) bad = "active";
                else if (EngineRead.ForceOff(m.PR) != m.R.forceRenderingOff) bad = "forceOff";
                else if (EngineRead.SortOrder(m.PR) != m.R.sortingOrder) bad = "sortOrder";
                else if ((EngineRead.SortLayerRaw(m.PR) == g.SortLayerRaw) != (m.R.sortingLayerID == g.SortLayer)) bad = "sortLayer";
                if (bad != null) { NatMismatch++; if (NatFirst.Length == 0) NatFirst = bad + "@" + Time.frameCount; }
            }
        }
#endif
        // 지난번에 살펴본 뒤로 달라진 것이 없는 장식은 아래 반복문이 확인만 하고 지나간다(Lost Requiem 957개, 프레임당 0.2ms, 대부분 메모리 기다림).
        // 반복문을 끝까지 지나며 남은 일이 없던 장식에 표시를 해 두고(Rest), 네이티브가 같은 확인을 한꺼번에 해서 볼 것만 차례대로 돌려준다. 조건은 tilerest.cpp 의 sf_batch_quiet.
        // 엔진 메모리로 알 수 없는 바뀜(색·투명도·스타일·번쩍임)은 그것을 알리는 후처리가 표시를 지운다(Wake).
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        struct BatchView { internal float Cx, Cy, Cs, Sn, Hw, Hh, Hw0, Hh0; internal int Cached, Bit, Order, Layer; }
        [System.Runtime.InteropServices.DllImport("sfnative", CallingConvention = System.Runtime.InteropServices.CallingConvention.StdCall)]
        static extern unsafe int sf_batch_quiet(long* look, long* native, long* trans, long* go, float* x, float* y, float* rad, byte* mark, int n, BatchView* view, int* outIndex, int* inside);
        internal static bool QuietOn = true; static int cachedAt = -1; internal static long QuietSkipped, QuietInside, QuietSeen;
        static int CountInside(Group g, int upTo) { int n = 0; for (int i = 0; i < upTo; i++) if (g.Ms[i].InView && !g.Ms[i].Out) n++; return n; }
        static void Wake(Member m) { var q = m.Marks; if (q != null) q[m.Slot] = 0; }
        static void Rest(Group g, Member m, MeshRenderer r, int i, byte kind)
        {
            if (g.Quiet == null) return;
            g.QLook[i] = TileRest.Address(r); g.QNative[i] = m.PR; g.QTrans[i] = m.PT; g.QGo[i] = m.PG; g.QX[i] = m.Cx; g.QY[i] = m.Cy; g.QRad[i] = m.Rad; g.Quiet[i] = kind;
        }
        static unsafe int QuietPass(Group g, BatchView v, out int inside)
        {
            int n = g.Ms.Length;
            if (g.Quiet == null)
            {
                g.QLook = new long[n]; g.QNative = new long[n]; g.QTrans = new long[n]; g.QGo = new long[n]; g.QX = new float[n]; g.QY = new float[n]; g.QRad = new float[n]; g.Todo = new int[n]; g.Quiet = new byte[n];
                for (int i = 0; i < n; i++) { if (g.Ms[i].Slot != i) throw new InvalidOperationException("칸 번호"); g.Ms[i].Marks = g.Quiet; }
            }
            if (cachedAt < 0) cachedAt = Unity.Collections.LowLevel.Unsafe.UnsafeUtility.GetFieldOffset(AccessTools.Field(typeof(UnityEngine.Object), "m_CachedPtr"));
            v.Cached = cachedAt; v.Bit = EngineRead.ChangedBit; v.Order = g.SortOrder; v.Layer = g.SortLayerRaw; int todo, got;
            fixed (long* a = g.QLook, b = g.QNative, c = g.QTrans, d = g.QGo) fixed (float* x = g.QX, y = g.QY, r = g.QRad) fixed (byte* q = g.Quiet) fixed (int* o = g.Todo)
                todo = sf_batch_quiet(a, b, c, d, x, y, r, q, n, &v, o, &got);
            inside = got; QuietSkipped += n - todo; QuietInside += got; QuietSeen += todo;
#if DEV || AUTOTEST
            if (QuietVerify) QuietCheck(g, v, todo, got);
#endif
            return todo;
        }
#if DEV || AUTOTEST
        internal static bool QuietVerify; internal static long QuietChecks, QuietWrong; static string quietFirst = "";
        // 거른 장식마다 원래 API 로 다시 확인: 반복문이 보는 것이 정말 하나도 안 바뀌었나 (비용 큼, 측정 판에서는 쓰지 않는다)
        static void QuietCheck(Group g, BatchView v, int todo, int inside)
        {
            int at = 0, seen = 0;
            for (int i = 0; i < g.Ms.Length; i++)
            {
                if (at < todo && g.Todo[at] == i) { at++; continue; }
                var m = g.Ms[i]; float dx = m.Cx - v.Cx, dy = m.Cy - v.Cy, lx = dx * v.Cs + dy * v.Sn, ly = -dx * v.Sn + dy * v.Cs; QuietChecks++; string bad = null;
                if (m.Out || !m.NOk || !m.R || !m.Go || m.T.hasChanged || EngineRead.Ptr(m.T) != m.PT || EngineRead.Ptr(m.R) != m.PR || EngineRead.Ptr(m.Go) != m.PG) bad = "객체";
                else if (m.R.localToWorldMatrix != m.L2W) bad = "위치";
                else if (g.Quiet[i] == 1) { if (m.InView || m.WouldVis || !(lx > v.Hw + m.Rad || lx < -v.Hw - m.Rad || ly > v.Hh + m.Rad || ly < -v.Hh - m.Rad)) bad = "화면 밖"; }
                else
                {
                    seen++; var M = m.M;
                    if (!m.InView || !m.Vis || !m.WouldVis || m.Touched || m.AlphaDirty || m.PropDirty || m.FlashWatch) bad = "표시";
                    else if (!m.R.enabled || !m.Go.activeInHierarchy || !m.R.forceRenderingOff || m.R.sortingOrder != g.SortOrder || m.R.sortingLayerID != g.SortLayer) bad = "렌더러";
                    else if (!WouldBeVisible(m, 1 << m.Go.layer)) bad = "보임";
                    else if (!Same(M.GetFloat(idF), g.Flash) || !Same(M.GetFloat(idA), m.A) || !Same(M.GetColor(idC), m.C) || !Same(M.GetColor(idI), m.IC) || !Same(M.GetVector(idU), m.U)) bad = "재질";
                }
                if (bad != null) { QuietWrong++; if (quietFirst == "") quietFirst = bad + " " + i + "@" + Time.frameCount; }
            }
            if (at != todo || seen != inside) { QuietWrong++; if (quietFirst == "") quietFirst = "개수"; }
        }
        internal static string QuietState() { string s = "켬 " + QuietOn + " 준비 " + SfNative.BatchReady + " 묶음 " + groups.Count + " 건너뜀 " + QuietSkipped + " (화면 안 " + QuietInside + ") 살펴봄 " + QuietSeen + " | 대조 " + QuietChecks + " 다름 " + QuietWrong + " " + quietFirst; QuietSkipped = QuietInside = QuietSeen = 0; return s; }
#endif
        static void Sync(Group g, int index)
        {
            if (Solo.Count > 0) return;   // 진단 중에는 버퍼를 건드리지 않는다
            var ms = g.Ms; int inView = 0; PreparePlanes();
            var cam = g.Cam; bool haveCam = !NoCull && cam && cam.orthographic; float cx = 0, cy = 0, hw = 0, hh = 0, cs = 1, sn = 0, hw0 = 0, hh0 = 0;
            bool singleCam = SingleCamFor(g);
            SyncFrames++; if (singleCam) SingleCamFrames++;
            if (haveCam)
            {
                var ct = cam.transform; var cp = ct.position; cx = cp.x; cy = cp.y;
                float rz = ct.eulerAngles.z * Mathf.Deg2Rad; cs = Mathf.Cos(rz); sn = Mathf.Sin(rz);
                hh = cam.orthographicSize * 1.1f + 0.5f; hw = cam.orthographicSize * cam.aspect * 1.1f + 0.5f;
                hh0 = cam.orthographicSize * 0.98f; hw0 = cam.orthographicSize * cam.aspect * 0.98f;   // 깊숙이 안(2% 여유)
            }
            int poseCount = 0;
#if DEV || AUTOTEST
            if (NatVerify) VerifyNative(g);
#endif
            bool few = haveCam && QuietOn && !NatOff && alphaHooked && g.SortLayerRaw != int.MinValue && SfNative.BatchReady && EngineRead.Ok; int todo = ms.Length;
            if (few) { int inside; todo = QuietPass(g, new BatchView { Cx = cx, Cy = cy, Cs = cs, Sn = sn, Hw = hw, Hh = hh, Hw0 = singleCam ? hw0 : -1f, Hh0 = singleCam ? hh0 : -1f }, out inside); inView = inside; }
            for (int q = 0; q < todo; q++)
            {
                int i = few ? g.Todo[q] : q; if (g.Quiet != null) g.Quiet[i] = 0;
                var m = ms[i]; var r = m.R;
                if (m.Out)
                {
                    // 떠났던 장식이 묶음의 정렬 키로 돌아오면: 상수가 같으면 다시 넣고(재질 ID 순서 그대로), 다르면 섞여 그려지므로 묶음을 푼다
                    if (!r || r.sortingOrder != g.SortOrder || r.sortingLayerID != g.SortLayer) continue;
                    if (ConstKeyFast(m.M) != g.Key || !ReferenceEquals(r.sharedMaterial, m.M)) { Dissolve(index, "returned"); return; }
                    if (!Same(r.localToWorldMatrix.m23, g.ZT)) { Dissolve(index, "returned-z"); return; }
                    TileGhost.Forget(m.Fl); m.Out = false; epoch++; byId[r.GetInstanceID()] = m; r.forceRenderingOff = true; BindNative(m); if (g.SortLayerRaw == int.MinValue) m.NOk = false;
                    m.Vis = r.enabled && m.Go.activeInHierarchy; m.L2W = r.localToWorldMatrix; m.T.hasChanged = false; ReadProps(m); Write(g, m);
                    continue;
                }
                bool nat = m.NOk && !NatOff;
                // 파괴 확인은 렌더러 하나로: 게임오브젝트가 파괴되면 그 렌더러·변환도 함께 파괴되어 렌더러의 m_CachedPtr 가 0 이 된다(변환만 따로 파괴할 수 없다).
                if (nat ? EngineRead.Ptr(r) != m.PR : (!r || !m.Go)) { if (!r || !m.Go) { Dissolve(index, "gone"); return; } m.NOk = false; nat = false; }
                // 위치(바뀐 표시만 확인, 화면 안/밖 판단에 필요)
                bool poseDirty = false, deepIn = false;
                int hc = nat ? EngineRead.HasChanged(m.PT) : -1;
                if (hc == 1 || (hc == -1 && m.T.hasChanged))
                {
                    m.T.hasChanged = false; var l = r.localToWorldMatrix;
                    HasChangedHits++; if (l != m.L2W) { if (!Same(l.m23, g.ZT)) { Dissolve(index, "z"); return; } m.L2W = l; poseDirty = true; poseCount++; UpdateCircle(g, m); }
                }
                // 원래 렌더러가 보였을지: 화면 근처(넉넉한 원 판정)만 정확히 계산, 멀리 밖은 안 보임
                {
                    // 판정 줄이기: 이 층을 그리는 카메라가 주 카메라 하나뿐이면, 원이 화면 안쪽 깊숙이 있으면 보임, 넉넉한 사각형 밖이면 안 보임으로 바로 정한다.
                    // 가장자리에 걸친 것만 경계 상자 대 절두체로 정확히(전에는 모두 정확히 해서 Lost 0~60초 이득이 +55% -> +15%).
                    bool near = true, deep = false;
                    if (haveCam)
                    {
                        float dx0 = m.Cx - cx, dy0 = m.Cy - cy; float lx0 = dx0 * cs + dy0 * sn, ly0 = -dx0 * sn + dy0 * cs;
                        near = !(lx0 > hw + m.Rad || lx0 < -hw - m.Rad || ly0 > hh + m.Rad || ly0 < -hh - m.Rad);
                        deep = singleCam && Math.Abs(lx0) + m.Rad < hw0 && Math.Abs(ly0) + m.Rad < hh0;
                    }
                    if (near) NearN++; bool on = near && RenderOn(m, r, nat); m.OnCache = on;
                    deepIn = deep; if (on && !deep) ExactTests++; else if (deep) DeepHits++;
                    bool wv = on && (deep || WouldBeVisible(m, 1 << m.Go.layer));
                    if (wv != m.WouldVis) { m.WouldVis = wv; CallVis(m, wv); if (few) { few = false; inView = CountInside(g, i); todo = ms.Length; q = i; } }   // 게임 함수를 불렀으면 뒤의 장식은 거르지 않고 모두 본다
                }
                // 화면 밖 장식: 운반 렌더러가 그려도 픽셀이 없다(잘림). 들어올 때 모두 다시 읽는다.
                if (haveCam)
                {
                    float dx = m.Cx - cx, dy = m.Cy - cy; float lx = dx * cs + dy * sn, ly = -dx * sn + dy * cs;
                    if (lx > hw + m.Rad || lx < -hw - m.Rad || ly > hh + m.Rad || ly < -hh - m.Rad) 
                    {
                        if (m.InView) { m.InView = false; g.ConflictDirty = true; } if (poseDirty) Write(g, m);
                        if (nat && !m.WouldVis) Rest(g, m, r, i, 1);
                        continue;
                    }
                }
                inView++;
                bool entering = !m.InView; m.InView = true;
                if (entering && !poseDirty) { var l2 = r.localToWorldMatrix; if (l2 != m.L2W) { if (!Same(l2.m23, g.ZT)) { Dissolve(index, "z"); return; } m.L2W = l2; UpdateCircle(g, m); } }
                if (nat ? (EngineRead.SortOrder(m.PR) != g.SortOrder || EngineRead.SortLayerRaw(m.PR) != g.SortLayerRaw) : (r.sortingOrder != g.SortOrder || r.sortingLayerID != g.SortLayer))
                {
                    // 이 장식만 다른 정렬 키로 떠났으면 그것만 원래 렌더러로 돌려보낸다(묶음의 동점 묶음에서 빠졌으므로 순서가 같다)
                    if (LeftAlone(g, m)) { Eject(g, m); continue; }
                    if (!Rekey(g, index)) return;
                }
                if (m.Touched)
                {
                    m.Touched = false;
                    if (r.sortingLayerID != g.SortLayer || m.Go.layer != g.Layer || !ReferenceEquals(r.sharedMaterial, m.M) || m.M.renderQueue != g.Queue
                        || ConstKeyFast(m.M) != g.Key) { Lg.I("[타일 장식 묶기] 달라진 값: " + Changed(g, m)); Dissolve(index, "const"); return; }
                    var mf = r.GetComponent<MeshFilter>(); if (!mf || !ReferenceEquals(mf.sharedMesh, g.Base)) { Dissolve(index, "mesh"); return; }
                }
                if (nat ? !EngineRead.ForceOff(m.PR) : !r.forceRenderingOff) r.forceRenderingOff = true;
                bool vis = m.OnCache || RenderOn(m, r, nat);
                bool dirty = vis != m.Vis || poseDirty || entering; m.Vis = vis;
                if (entering) m.PropDirty = true;
                if (vis)
                {
                    // 매 프레임: 알파(scrFloor.LateUpdate 가 씀)와 번쩍임(DOTween 이 재질에 직접 씀). 색·아이콘 색·노이즈 위치는 바꾸는 함수의 후처리(PropDirty)로.
                    // 알파: scrFloor.LateUpdate 의 SetFloat(_Alpha) 뒤에 넣은 알림(AlphaSet)이 있을 때만 읽는다(게임에서 _Alpha 를 쓰는 곳은 그 한 곳).
                    // 번쩍임: FloorRenderer.SetFlash/TweenFlash(편집기 FlashTile 만 부름)가 불린 장식만 매 프레임 본다. 그 밖은 감사가 확인.
                    var M = m.M;
                    if (m.FlashWatch || !alphaHooked) { float f = M.GetFloat(idF); if (!Same(f, g.Flash)) { Dissolve(index, "flash"); return; } }
                    if (m.AlphaDirty || entering || !alphaHooked) { m.AlphaDirty = false; float a = M.GetFloat(idA); if (!Same(a, m.A)) { m.A = a; dirty = true; } }
                    if (m.PropDirty || dirty) { m.PropDirty = false; var c = M.GetColor(idC); var ic = M.GetColor(idI); var u = M.GetVector(idU); if (!Same(c, m.C) || !Same(ic, m.IC) || !Same(u, m.U)) { m.C = c; m.IC = ic; m.U = u; dirty = true; } }
                }
                else if (dirty) ReadProps(m);
                if (dirty) Write(g, m);
                if (nat && vis && deepIn && m.WouldVis && alphaHooked && !m.FlashWatch && !m.Touched && !m.AlphaDirty && !m.PropDirty) Rest(g, m, r, i, 2);
            }
#if DEV || AUTOTEST
            // 감사: 매 프레임 몇 개씩 재질 해시를 확인해, 위에서 놓친 상수 변경 경로가 있으면 기록한다(제품 빌드에는 없음).
            for (int k = 0; k < 8 && ms.Length > 0; k++)
            {
                var m = ms[g.AuditPos++ % ms.Length]; if (m.Out || !m.InView) continue; int crc = m.M.ComputeCRC(); CrcChecks++;
                if (m.Vis && m.R.localToWorldMatrix != m.L2W) { AuditMiss++; Lg.I("[타일 장식 묶기] 감사: hasChanged 없이 위치가 바뀜 -> 묶음 풀기"); Dissolve(index, "audit-pose"); return; }
                if (m.Vis && !m.AlphaDirty && (!Same(m.M.GetFloat(idA), m.A) || !Same(m.M.GetFloat(idF), g.Flash))) { AuditMiss++; Lg.I("[타일 장식 묶기] 감사: 알림 없이 알파/번쩍임이 바뀜 -> 묶음 풀기"); Dissolve(index, "audit-alpha"); return; }
                if (m.Vis && !m.PropDirty && (!Same(m.M.GetColor(idC), m.C) || !Same(m.M.GetColor(idI), m.IC) || !Same(m.M.GetVector(idU), m.U))) { AuditMiss++; Lg.I("[타일 장식 묶기] 감사: 후처리 없이 색/아이콘 색/노이즈 위치가 바뀜 -> 묶음 풀기"); Dissolve(index, "audit-prop"); return; }
                if (crc != m.Crc)
                {
                    m.Crc = crc;
                    if (ConstKeyFast(m.M) != g.Key) { AuditMiss++; Lg.I("[타일 장식 묶기] 감사: 후처리 없이 상수가 바뀜 -> 묶음 풀기"); Dissolve(index, "audit"); return; }
                }
            }
#endif
            if (g.Hi >= g.Lo) { int a = g.Lo * 16, cnt = (g.Hi - g.Lo + 1) * 16; g.MBuf.SetData(g.MData, a, a, cnt); g.PBuf.SetData(g.PData, a, a, cnt); g.Lo = int.MaxValue; g.Hi = -1; }
            g.InViewCount = inView; InViewN += inView; MembersN += ms.Length; PoseDirtyN += poseCount;
        }
        internal static long AuditMiss, HasChangedHits, NearN, InViewN, MembersN, PoseDirtyN;

        // ---------- 상수 변경 후처리 ----------
        static readonly Dictionary<int, Member> byId = new Dictionary<int, Member>();
        static void Register(Member m)
        {
            epoch++; TileGhost.Forget(m.Fl); byId[m.R.GetInstanceID()] = m; byId[m.Go.GetInstanceID()] = m;
            if (m.Fl) byId[m.Fl.GetInstanceID()] = m;
            if (m.FR) byId[m.FR.GetInstanceID()] = m;
            if (m.D) byId[m.D.GetInstanceID()] = m;
            var fmr = m.FR as FloorMeshRenderer; if (fmr && fmr.floorMesh) byId[fmr.floorMesh.GetInstanceID()] = m;
        }
        public static void Touch(UnityEngine.Object __instance)
        {
            TrackFloorBatch.Touch(__instance);
            if (groups.Count == 0 || (object)__instance == null) return;
            Member m; if (byId.TryGetValue(__instance.GetInstanceID(), out m)) { m.Touched = true; m.PropDirty = true; Wake(m); }
        }
        static HarmonyLib.Harmony touchHarmony;
        static void InstallTouch()
        {
            if (touchHarmony != null) return;
            touchHarmony = new HarmonyLib.Harmony("StutterFix.objfloorbatch");
            var post = new HarmonyLib.HarmonyMethod(typeof(ObjFloorBatch), nameof(Touch));
            int n = 0;
            foreach (var spec in new[] {
                (typeof(scrFloor), "SetTrackStyle"), (typeof(scrFloor), "SetIconSprite"), (typeof(scrFloor), "SetIconOutlineSprite"), (typeof(scrFloor), "SetIconAngle"),
                (typeof(scrFloor), "SetIconScale"), (typeof(scrFloor), "SetIconFlipped"), (typeof(scrFloor), "UpdateCommentGlow"), (typeof(scrFloor), "UpdateMultitapTexture"),
                (typeof(scrFloor), "SetSortingOrder"), (typeof(scrFloor), "LightUp"), (typeof(scrFloor), "Start"),
                (typeof(FloorRenderer), "SetMaterial"), (typeof(FloorRenderer), "set_sortingOrder"),
                (typeof(scrObjectDecoration), "SetDepth"), (typeof(scrObjectDecoration), "SetType"), (typeof(scrObjectDecoration), "SetFloorStyle"), (typeof(scrObjectDecoration), "SetFloorIcon"),
                (typeof(scrObjectDecoration), "ReloadFloorIcon"), (typeof(scrObjectDecoration), "SetFloorIconAngle"), (typeof(scrObjectDecoration), "SetFloorIconFlipped"), (typeof(scrObjectDecoration), "SetFloorIconOutlines"),
                (typeof(scrObjectDecoration), "SetFloorAngle"), (typeof(scrObjectDecoration), "SetFloorMidspin"), (typeof(scrObjectDecoration), "SetFloorRedSwirl"), (typeof(scrObjectDecoration), "SetFloorGlowEnabled"),
                (typeof(scrObjectDecoration), "SetScale"), (typeof(FloorMesh), "UpdateMesh") })
            {
                foreach (var mi in spec.Item1.GetMethods(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly))
                {
                    if (mi.Name != spec.Item2 || mi.IsAbstract || mi.ContainsGenericParameters) continue;
                    try { touchHarmony.Hook(mi, postfix: post); n++; } catch (Exception e) { Lg.I("[타일 장식 묶기] 후처리 실패 " + spec.Item1.Name + "." + spec.Item2 + ": " + e.Message); }
                }
            }
            becameVis = typeof(scrFloor).GetMethod("OnBecameVisible", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
            becameInvis = typeof(scrFloor).GetMethod("OnBecameInvisible", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
            var block = new HarmonyLib.HarmonyMethod(typeof(ObjFloorBatch), nameof(BlockVis)) { priority = HarmonyLib.Priority.First };
            foreach (var mi in new[] { becameVis, becameInvis }) if (mi != null) { try { touchHarmony.Hook(mi, prefix: block); n++; } catch (Exception e) { Lg.I("[타일 장식 묶기] 보임 알림 막기 실패: " + e.Message); } }
            var intr = new HarmonyLib.HarmonyMethod(typeof(ObjFloorBatch), nameof(Intrude));
            foreach (var t in typeof(scrDecoration).Assembly.GetTypes())
            {
                if (!typeof(scrDecoration).IsAssignableFrom(t) && t != typeof(scrFloor)) continue;
                foreach (var mi in t.GetMethods(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly))
                {
                    if (mi.IsAbstract || mi.ContainsGenericParameters) continue;
                    if (!(mi.Name == "SetDepth" || (t == typeof(scrFloor) && (mi.Name == "SetSortingOrder" || mi.Name == "LightUp")))) continue;
                    try { touchHarmony.Hook(mi, postfix: intr); n++; } catch (Exception e) { Lg.I("[타일 장식 묶기] 끼어들기 후처리 실패 " + t.Name + "." + mi.Name + ": " + e.Message); }
                }
            }
            var prop = new HarmonyLib.HarmonyMethod(typeof(ObjFloorBatch), nameof(PropTouch));
            foreach (var spec in new[] { (typeof(FloorMeshRenderer), "set_color"), (typeof(scrFloor), "SetIconColor") })
                foreach (var mi in spec.Item1.GetMethods(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly))
                {
                    if (mi.Name != spec.Item2 || mi.IsAbstract) continue;
                    try { touchHarmony.Hook(mi, postfix: prop); n++; } catch (Exception e) { Lg.I("[타일 장식 묶기] 후처리 실패 " + spec.Item1.Name + "." + spec.Item2 + ": " + e.Message); }
                }
            // 알파 쓰기 알림: scrFloor.LateUpdate 안 SetFloat(_Alpha, opacity) 바로 뒤에 AlphaSet(this)
            try { touchHarmony.Hook(AccessTools.Method(typeof(scrFloor), "LateUpdate"), transpiler: new HarmonyLib.HarmonyMethod(typeof(ObjFloorBatch), nameof(AlphaTranspiler))); n++; }
            catch (Exception e) { Lg.I("[타일 장식 묶기] 알파 알림 실패(매 프레임 읽기로): " + e.Message); alphaHooked = false; }
            var flash = new HarmonyLib.HarmonyMethod(typeof(ObjFloorBatch), nameof(FlashTouch));
            foreach (var name in new[] { "SetFlash", "TweenFlash" })
                foreach (var mi in typeof(FloorRenderer).GetMethods(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly))
                    if (mi.Name == name && !mi.IsAbstract) { try { touchHarmony.Hook(mi, prefix: flash); n++; } catch (Exception e) { Lg.I("[타일 장식 묶기] 번쩍임 알림 실패: " + e.Message); alphaHooked = false; } }
            Lg.I("[타일 장식 묶기] 상수 변경 후처리 " + n + "곳 (알파 알림 " + alphaHooked + ")");
        }

        static bool LeftAlone(Group g, Member m)
        {
            int stay = 0; foreach (var x in g.Ms) if (!x.Out && x.R && x.R.sortingOrder == g.SortOrder && x.R.sortingLayerID == g.SortLayer) stay++;
            return stay > 0 && stay >= (g.Ms.Length - Ejected(g)) / 2;   // 대부분 그대로면 떠난 쪽만 뺀다(모두 같이 옮겼으면 Rekey)
        }
        static int Ejected(Group g) { int n = 0; foreach (var x in g.Ms) if (x.Out) n++; return n; }
        static void Eject(Group g, Member m)
        {
            m.Out = true; m.Vis = false;
            int o = m.Slot * 16; for (int k = 0; k < 16; k++) g.MData[o + k] = 0f;   // 그 칸은 그리지 않음
            if (m.Slot < g.Lo) g.Lo = m.Slot; if (m.Slot > g.Hi) g.Hi = m.Slot;
            if (m.R) { m.R.forceRenderingOff = false; epoch++; byId.Remove(m.R.GetInstanceID()); }
            Ejects++;
            Lg.I("[타일 장식 묶기] 장식 하나가 정렬 키를 떠나 원래대로 그림 (순서 " + (m.R ? m.R.sortingOrder : 0) + ")");
        }
        internal static long Ejects;
        // 정렬 순서가 바뀜: 모든 장식이 같은 새 순서로 옮겨졌으면 묶음째 옮긴다(다른 렌더러와의 순서를 새 키로 다시 판단). 아니면 풀기.
        static bool Rekey(Group g, int index)
        {
            int order = int.MinValue; foreach (var m0 in g.Ms) if (!m0.Out && m0.R) { order = m0.R.sortingOrder; break; }
            var dist = new Dictionary<int, int>(); bool layerOk = true;
            foreach (var m in g.Ms) { if (m.Out) continue; if (!m.R) { Dissolve(index, "gone"); return false; } int o = m.R.sortingOrder; int c; dist.TryGetValue(o, out c); dist[o] = c + 1; if (m.R.sortingLayerID != g.SortLayer) layerOk = false; }
            if (dist.Count != 1 || !layerOk)
            {
                var sb = new StringBuilder(); foreach (var kv in dist) sb.Append(' ').Append(kv.Key).Append('=').Append(kv.Value);
                Lg.I("[타일 장식 묶기] 정렬 순서가 장식마다 다름(층 같음 " + layerOk + "):" + sb); Dissolve(index, "order-mixed"); return false;
            }
            if (census == null) { Dissolve(index, "order"); return false; }
            int below, above, same; float minGap;
            var ids = new HashSet<int>(); foreach (var m in g.Ms) if (m.R) ids.Add(m.R.GetInstanceID());
            Others(ids, g.SortLayer, order, g.FloorShader, g.Z, out below, out above, out same, out minGap);
            foreach (var other in groups) if (!ReferenceEquals(other, g) && other.SortLayer == g.SortLayer && other.SortOrder == order) same += other.Ms.Length;
            if (same > 0 || (below > 0 && above > 0)) { Lg.I("[타일 장식 묶기] 새 순서 " + order + " 에 다른 렌더러가 섞임(same=" + same + " below=" + below + " above=" + above + ")"); Dissolve(index, "order-others"); return false; }
            int side = below > 0 ? +1 : (above > 0 ? -1 : 0); g.Side = side; g.MinGap = minGap;
            float dz = ShiftFor(side, minGap);
            g.Mesh.bounds = new Bounds(new Vector3(0, 0, g.Z + dz), new Vector3(1e6f, 1e6f, 0f));
            g.SortOrder = order; g.CR.sortingOrder = order;
            Rekeys++;
            Lg.I("[타일 장식 묶기] 정렬 순서 옮김 -> " + order + " (below=" + below + " above=" + above + ")");
            return true;
        }
        internal static long Rekeys;
        // 묶음 밖 렌더러가 깊이·정렬 순서를 바꿔 묶음의 정렬 키로 들어오는지(Lost 290초: 상수가 다른 타일 장식이 같은 키로 와서 섞여 그려져야 했다).
        // 같은 셰이더면 재질 ID 순서로 섞이므로 묶음을 푼다. 다른 셰이더면 그쪽에 운반 렌더러를 세우고, 양쪽에 생기면 푼다.
        public static void Intrude(Component __instance)
        {
            TrackFloorBatch.Intrude(__instance);
            if (groups.Count == 0 || (object)__instance == null || !__instance) return;
            Member mm; if (byId.TryGetValue(__instance.GetInstanceID(), out mm)) return;   // 묶음 장식 자신은 Sync 가 본다
            pendingIntruders.Add(__instance); IntrudeCalls++;
        }
        static readonly List<Component> pendingIntruders = new List<Component>();
        static readonly HashSet<int> intrSeen = new HashSet<int>(); internal static int IntrudeMost, IntrudeUnique;
        static readonly List<Renderer> intrBuf = new List<Renderer>();
        internal static long IntrudeCalls, IntrudeTicks;
        static void CheckIntruders()
        {
            if (pendingIntruders.Count == 0) return;
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            try { CheckIntrudersCore(); } finally { IntrudeTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0; }
        }
        static void CheckIntrudersCore()
        {
            bool many = pendingIntruders.Count > 64; if (many) intrSeen.Clear();   // 재생 준비는 타일 1만 5천 개를 여러 번 알린다(Lost 첫 프레임 33ms): 하나는 한 번만
            foreach (var c in pendingIntruders)
            {
                if (!c || many && !intrSeen.Add(c.GetInstanceID())) continue;
                intrBuf.Clear(); c.GetComponentsInChildren(true, intrBuf);
                foreach (var o in intrBuf)
                {
                    if (!o) continue; Member mm; if (byId.TryGetValue(o.GetInstanceID(), out mm)) continue;
                    for (int i = groups.Count - 1; i >= 0; i--)
                    {
                        var g = groups[i];
                        if (o.sortingLayerID != g.SortLayer || o.sortingOrder != g.SortOrder) continue;
                        float oz = o.bounds.center.z;
                        if (oz != g.Z)
                        {
                            // 거리 다름: 순서는 거리로 정해진다. 미는 거리가 이 차이를 넘으면 순서가 뒤집히므로 줄인다.
                            float gap = Math.Abs(oz - g.Z); if (gap < g.MinGap) { g.MinGap = gap; g.Mesh.bounds = new Bounds(new Vector3(0, 0, g.Z + ShiftFor(g.Side, g.MinGap)), new Vector3(1e6f, 1e6f, 0f)); }
                            continue;
                        }
                        var om = o.sharedMaterial; int sid = om && om.shader ? om.shader.GetInstanceID() : 0;
                        int want = sid == g.FloorShader ? 99 : (sid < g.FloorShader ? +1 : -1);
                        if (want == 99 || (g.Side != 0 && g.Side != want)) { Lg.I("[타일 장식 묶기] 다른 렌더러가 같은 정렬 키로 들어옴(" + o.gameObject.name + ", 같은 셰이더 " + (want == 99) + ") -> 묶음 풀기"); Dissolve(i, "intruder"); continue; }
                        if (g.Side == 0)
                        {
                            g.Side = want;
                            g.Mesh.bounds = new Bounds(new Vector3(0, 0, g.Z + ShiftFor(g.Side, g.MinGap)), new Vector3(1e6f, 1e6f, 0f));
                        }
                    }
                }
            }
            if (many && pendingIntruders.Count > IntrudeMost) { IntrudeMost = pendingIntruders.Count; IntrudeUnique = intrSeen.Count; }
            pendingIntruders.Clear();
        }

        internal static bool Grouped { get { return groups.Count > 0; } }
        // 색이 매 프레임 바뀌는 타일의 묶음 자리를 기억한다(번호로 찾기 대신). byId 가 바뀌면 epoch 이 올라 다시 찾는다
        internal struct Tag { internal FloorRenderer Look; internal object M; internal int At; }
        private static int epoch = 1;
        internal static void TouchTag(FloorRenderer look, ref Tag tag)
        {
            if (TrackFloorBatch.Enabled) TrackFloorBatch.PropTouch(look);
            if (groups.Count == 0 || (object)look == null) return;
            if (tag.At != epoch || !ReferenceEquals(tag.Look, look)) { Member f; byId.TryGetValue(look.GetInstanceID(), out f); tag.At = epoch; tag.Look = look; tag.M = f; }
            var m = (Member)tag.M;
#if DEV || AUTOTEST
            Member real; byId.TryGetValue(look.GetInstanceID(), out real); TagChecks++; if (real != null) TagHits++; if (!ReferenceEquals(real, m)) TagWrong++;
#endif
            if (m != null) { m.PropDirty = true; Wake(m); }
        }
#if DEV || AUTOTEST
        internal static long TagChecks, TagHits, TagWrong;
#endif
        public static void PropTouch(UnityEngine.Object __instance)
        {
            TrackFloorBatch.PropTouch(__instance);
            if (groups.Count == 0 || (object)__instance == null) return;
            Member m; if (byId.TryGetValue(__instance.GetInstanceID(), out m)) { m.PropDirty = true; Wake(m); }
        }

        static void Dissolve(int index, string why)
        {
            var g = groups[index]; groups.RemoveAt(index); epoch++;
            foreach (var m in g.Ms) { if (m.R) m.R.forceRenderingOff = false; if (m.R) byId.Remove(m.R.GetInstanceID()); }
            if (groups.Count == 0) byId.Clear();
            if (g.Go) UnityEngine.Object.Destroy(g.Go);
            if (g.Mesh) UnityEngine.Object.Destroy(g.Mesh);
            if (g.Mat) UnityEngine.Object.Destroy(g.Mat);
            g.MBuf?.Release(); g.PBuf?.Release();
            Dissolves++;
            if (why != "stop" && why != "scene" && why != "level" && why != "off") { dissolved = true; Lg.I("[타일 장식 묶기] 묶음 풀기(" + why + "): " + g.Ms.Length + "개"); }
        }
        // 풀릴 때만: 이 장식의 무엇이 다른 장식과 다른가
        static string Changed(Group g, Member m)
        {
            var r = m.R; string s = "몇 번째 " + Array.IndexOf(g.Ms, m) + " 층 " + (r.sortingLayerID == g.SortLayer) + " 물체 층 " + (m.Go.layer == g.Layer) + " 같은 재질 " + ReferenceEquals(r.sharedMaterial, m.M) + " 순번 " + (m.M.renderQueue == g.Queue); int off = 0; Material a = null;
            foreach (var x in g.Ms) if (!x.Out && x.M) { if (ConstKeyFast(x.M) != g.Key) off++; else if (!a) a = x.M; }
            s += " 다른 장식 수 " + off; if (!a) return s; var sh = a.shader; if (m.M.shader != sh) return s + " 셰이더 " + m.M.shader.name;
            for (int i = 0; i < sh.GetPropertyCount(); i++)
            {
                int n = sh.GetPropertyNameId(i); if (n == idC || n == idI || n == idU || n == idA) continue; string name = sh.GetPropertyName(i), x = null, y = null;
                switch (sh.GetPropertyType(i))
                {
                    case ShaderPropertyType.Color: x = a.GetColor(n).ToString("R"); y = m.M.GetColor(n).ToString("R"); break;
                    case ShaderPropertyType.Vector: x = a.GetVector(n).ToString("R"); y = m.M.GetVector(n).ToString("R"); break;
                    case ShaderPropertyType.Float: case ShaderPropertyType.Range: x = a.GetFloat(n).ToString("R") + "/" + Bits(a.GetFloat(n)).ToString("X8"); y = m.M.GetFloat(n).ToString("R") + "/" + Bits(m.M.GetFloat(n)).ToString("X8"); break;
                    case ShaderPropertyType.Int: x = a.GetInteger(n).ToString(); y = m.M.GetInteger(n).ToString(); break;
                    case ShaderPropertyType.Texture: { var t = a.GetTexture(n); var u = m.M.GetTexture(n); x = t ? t.name : "없음"; y = u ? u.name : "없음"; if (x == y && !ReferenceEquals(t, u)) y += "(다른 그림)"; x += a.GetTextureScale(n).ToString("R") + a.GetTextureOffset(n).ToString("R"); y += m.M.GetTextureScale(n).ToString("R") + m.M.GetTextureOffset(n).ToString("R"); break; }
                }
                if (x != y) s += " | " + name + " " + x + " -> " + y;
            }
            return s + " | 낱말 " + string.Join(",", a.shaderKeywords) + " / " + string.Join(",", m.M.shaderKeywords);
        }
        static void TeardownAll(string why) { for (int i = groups.Count - 1; i >= 0; i--) Dissolve(i, why); }
    }
}
