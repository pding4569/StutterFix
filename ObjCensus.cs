#if DEV || AUTOTEST
using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace StutterFix
{
    // 진단 전용(자동 시험 objcensus). 오브젝트 장식(AddObject: 타일·행성 모양)의 켜진 렌더러를 종류별로 센다.
    // 켜짐(enabled && activeInHierarchy) / 보임(isVisible: 지난 프레임 어떤 카메라에 걸림) / 재질 알파 0 / 재질 수.
    // 한 번 부르고 끝낸다(곡 중 할당이 있으니 성능 판과 섞지 않는다).
    internal static class ObjCensus
    {
        static Dictionary<int, Matrix4x4> lastPose = new Dictionary<int, Matrix4x4>();
        static string lastKeys = "";
        // 매 프레임 확인 비용 재기: 타일 장식 재질 ComputeCRC / 속성 4개 읽기 / 행렬 / 켜짐 상태 (각 5회 반복 평균, 개당 ns)
        internal static string Bench()
        {
            var rs = new List<MeshRenderer>(); var buf = new List<MeshRenderer>();
            foreach (var d in Object.FindObjectsByType<scrObjectDecoration>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
            { buf.Clear(); d.GetComponentsInChildren(false, buf); foreach (var r in buf) if (r && r.enabled && r.sharedMaterial) rs.Add(r); }
            int n = rs.Count; if (n == 0) return "none";
            var mats = new Material[n]; var gos = new GameObject[n]; for (int i = 0; i < n; i++) { mats[i] = rs[i].sharedMaterial; gos[i] = rs[i].gameObject; }
            int idC = Shader.PropertyToID("_Color"), idI = Shader.PropertyToID("_IconColor"), idU = Shader.PropertyToID("_UV2Offset"), idA = Shader.PropertyToID("_Alpha");
            var sw = new System.Diagnostics.Stopwatch(); double f = 1e9 / System.Diagnostics.Stopwatch.Frequency / (5.0 * n);
            uint acc = 0; float facc = 0; bool bacc = false;
            sw.Restart(); for (int k = 0; k < 5; k++) for (int i = 0; i < n; i++) acc ^= (uint)mats[i].ComputeCRC(); double crc = sw.ElapsedTicks * f;
            sw.Restart(); for (int k = 0; k < 5; k++) for (int i = 0; i < n; i++) { var m = mats[i]; facc += m.GetColor(idC).r + m.GetColor(idI).g + m.GetVector(idU).x + m.GetFloat(idA); } double props = sw.ElapsedTicks * f;
            sw.Restart(); for (int k = 0; k < 5; k++) for (int i = 0; i < n; i++) facc += rs[i].localToWorldMatrix.m03; double mtx = sw.ElapsedTicks * f;
            sw.Restart(); for (int k = 0; k < 5; k++) for (int i = 0; i < n; i++) bacc ^= rs[i].enabled && gos[i].activeInHierarchy; double act = sw.ElapsedTicks * f;
            sw.Restart(); for (int k = 0; k < 5; k++) for (int i = 0; i < n; i++) acc ^= (uint)(rs[i].sortingOrder ^ rs[i].sortingLayerID ^ gos[i].layer); double sort = sw.ElapsedTicks * f;
            return "n=" + n + " ns/each: crc=" + crc.ToString("F0") + " props4=" + props.ToString("F0") + " matrix=" + mtx.ToString("F0") + " active=" + act.ToString("F0") + " sort=" + sort.ToString("F0")
                + " total_ms_all=" + ((crc + mtx + act + sort) * n / 1e6).ToString("F3") + " (" + acc + facc + bacc + ")";
        }
        // 트랙 타일(오브젝트 장식이 아닌 scrFloor)의 FloorMesh 렌더러: 보이는 수, 정렬 순서 종류, 메시·상수 종류,
        // 그 순서 범위 안에 끼어드는 다른(타일 아닌) 보이는 렌더러 수.
        // 진단: 보이는 장식 중 매 프레임 UpdatePosition 으로 위치가 카메라를 따라 바뀌는 것(시차 배율 != 0)을 배율별로 센다.
        // 같은 배율끼리 공통 부모 하나만 움직이는 방법의 상한을 보려는 것.
        internal static string Parallax()
        {
            var mgr = scrDecorationManager.instance; if (!mgr || mgr.allDecorations == null) return "no manager";
            int total = 0, visible = 0, withPar = 0, nonzero = 0, clamp = 0, dontAlter = 0, follow = 0, stick = 0;
            var groups = new Dictionary<string, int>();
            foreach (var d in mgr.allDecorations)
            {
                if (!d) continue; total++;
                bool vis; try { vis = d.GetVisible(); } catch { continue; }
                if (!vis) continue; visible++;
                if (d.followPlanet) follow++;
                if (d.stickToFloor) stick++;
                var p = d.parallax; if (!p) continue; withPar++;
                var m = p.multiplier; if (m == Vector2.zero) continue; nonzero++;
                if (p.clampToScreen) clamp++;
                if (p.dontAlterX || p.dontAlterY) dontAlter++;
                string k = m.x.ToString("R") + "," + m.y.ToString("R"); int c; groups.TryGetValue(k, out c); groups[k] = c + 1;
            }
            var l = new List<KeyValuePair<string, int>>(groups); l.Sort((a, b) => b.Value.CompareTo(a.Value));
            var sb = new StringBuilder("decos=" + total + " visible=" + visible + " parallaxComp=" + withPar + " nonzeroMult=" + nonzero + " clamp=" + clamp + " dontAlter=" + dontAlter + " followPlanet=" + follow + " stickToFloor=" + stick + " groups=" + l.Count + " top:");
            for (int i = 0; i < l.Count && i < 10; i++) sb.Append(" (").Append(l[i].Key).Append(")=").Append(l[i].Value);
            return sb.ToString();
        }
        // 진단(상한, 화면 정확성 아님): 트랙 타일 scrFloor 스크립트를 모두 끈다(objbatchdbg blockvis 와 함께: 보임 알림이 다시 켜지 않게)
        internal static string FloorScriptsOff()
        {
            var lm = scrLevelMaker.instance; if (!lm || lm.listFloors == null) return "no level";
            int n = 0; foreach (var f in lm.listFloors) if (f && f.enabled) { f.enabled = false; n++; }
            return "floorscriptsoff " + n;
        }
        internal static string Floors()
        {
            var lm = scrLevelMaker.instance; if (lm == null || lm.listFloors == null) return "no level";
            var vis = new List<MeshRenderer>(); var orders = new HashSet<int>(); var meshes = new HashSet<int>(); var consts = new HashSet<int>();
            int total = 0, enabled = 0; int layer = 0; bool layerSet = false; int lo = int.MaxValue, hi = int.MinValue; var ids = new HashSet<int>();
            foreach (var f in lm.listFloors)
            {
                if (!f) continue; total++;
                var fr = f.floorRenderer; var r = fr ? fr.renderer as MeshRenderer : null;
                if (!r || !r.enabled || !r.gameObject.activeInHierarchy || r.forceRenderingOff) continue; enabled++;
                if (!r.isVisible) continue;
                vis.Add(r); ids.Add(r.GetInstanceID()); orders.Add(r.sortingOrder); if (r.sortingOrder < lo) lo = r.sortingOrder; if (r.sortingOrder > hi) hi = r.sortingOrder;
                if (!layerSet) { layer = r.sortingLayerID; layerSet = true; }
                var mf = r.GetComponent<MeshFilter>(); if (mf && mf.sharedMesh) meshes.Add(mf.sharedMesh.GetInstanceID());
                var m = r.sharedMaterial; if (m) { int h = m.renderQueue * 31 + m.shaderKeywords.Length; consts.Add(h ^ (m.GetTexture("_TileTex") ? m.GetTexture("_TileTex").GetInstanceID() : 0)); }
            }
            // 끼어드는 렌더러가 실제로 픽셀을 내는지: SpriteRenderer 색 알파·재질 _Color 알파·sprite 유무
            int zeroOut = 0, nonZeroOut = 0; var nzKinds = new Dictionary<string, int>();
            foreach (var o in Object.FindObjectsByType<SpriteRenderer>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
            {
                if (!o || !o.enabled || o.forceRenderingOff || o.sortingLayerID != layer || o.sortingOrder < lo || o.sortingOrder > hi || !o.isVisible) continue;
                var m = o.sharedMaterial; float ma = m && m.HasProperty("_Color") ? m.color.a : 1f;
                bool zero = !o.sprite || o.color.a <= 0f || ma <= 0f;
                if (zero) zeroOut++; else { nonZeroOut++; string k = o.gameObject.name + "|a=" + o.color.a.ToString("F2"); if (k.Length > 30) k = k.Substring(0, 30); int c; nzKinds.TryGetValue(k, out c); nzKinds[k] = c + 1; }
            }
            int inter = 0, interVis = 0; var interKinds = new Dictionary<string, int>();
            if (vis.Count > 0)
                foreach (var o in Object.FindObjectsByType<Renderer>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
                {
                    if (!o || !o.enabled || o.forceRenderingOff || ids.Contains(o.GetInstanceID()) || o.sortingLayerID != layer || o.sortingOrder < lo || o.sortingOrder > hi) continue;
                    inter++; if (!o.isVisible) continue; interVis++;
                    string k = o.GetType().Name + ":" + o.gameObject.name; if (k.Length > 30) k = k.Substring(0, 30); int c; interKinds.TryGetValue(k, out c); interKinds[k] = c + 1;
                }
            var sb = new StringBuilder();
            sb.Append("floors=").Append(total).Append(" enabled=").Append(enabled).Append(" visible=").Append(vis.Count).Append(" layer=").Append(SortingLayer.IDToName(layer))
              .Append(" orders=").Append(orders.Count).Append(" range=").Append(lo).Append("..").Append(hi).Append(" meshes=").Append(meshes.Count).Append(" constKinds~=").Append(consts.Count)
              .Append(" interleaved=").Append(inter).Append(" interleavedVisible=").Append(interVis).Append(" :");
            var l2 = new List<KeyValuePair<string, int>>(interKinds); l2.Sort((a, b) => b.Value.CompareTo(a.Value));
            for (int i = 0; i < l2.Count && i < 8; i++) sb.Append(' ').Append(l2[i].Key).Append('=').Append(l2[i].Value);
            sb.Append(" | sprites zeroOut=").Append(zeroOut).Append(" nonZero=").Append(nonZeroOut).Append(':');
            var l3 = new List<KeyValuePair<string, int>>(nzKinds); l3.Sort((a, b) => b.Value.CompareTo(a.Value));
            for (int i = 0; i < l3.Count && i < 8; i++) sb.Append(' ').Append(l3[i].Key).Append('=').Append(l3[i].Value);
            return sb.ToString();
        }
        // 진단(묶음 끔 상태에서): 타일 모양 장식 렌더러를 모두 끄고 거꾸로 다시 켠다. 유니티 동점 그리기 순서가 켠 순서(내부 목록)에 따르는지 본다.
        internal static string ReEnableReverse()
        {
            var mgr = scrDecorationManager.instance; if (mgr == null) return "no mgr";
            var rs = new List<Renderer>();
            foreach (var o0 in mgr.allDecorations)
            {
                var d = o0 as scrObjectDecoration; if (!d || d.objectType.ToString() != "Floor") continue;
                var fl = d.floor; var fr = fl ? fl.floorRenderer : null; var r = fr ? fr.renderer : null;
                if (r && r.enabled) rs.Add(r);
            }
            foreach (var r in rs) r.enabled = false;
            for (int i = rs.Count - 1; i >= 0; i--) rs[i].enabled = true;
            return "re-enabled reverse " + rs.Count;
        }
        internal static string FloorInfo(int i)
        {
            var lm = scrLevelMaker.instance; if (lm == null || i >= lm.listFloors.Count) return "none";
            var f = lm.listFloors[i]; var fr = f.floorRenderer; var r = fr ? fr.renderer : null;
            var sb = new StringBuilder("floor " + i + " go=" + f.gameObject.name + " fr=" + (fr ? fr.GetType().Name + "@" + fr.gameObject.name : "null") + " r=" + (r ? r.GetType().Name + "@" + r.gameObject.name + " en=" + r.enabled : "null"));
            if (r) { var mf = r.GetComponent<MeshFilter>(); sb.Append(" mf=").Append(mf ? "yes mesh=" + (mf.sharedMesh ? mf.sharedMesh.name + " v=" + mf.sharedMesh.vertexCount + " readable=" + mf.sharedMesh.isReadable : "null") : "no");
                sb.Append(" comps:"); foreach (var c in r.GetComponents<Component>()) sb.Append(' ').Append(c.GetType().Name); }
            var g = f.topGlow; if (g) { sb.Append(" | glow ").Append(g.GetType().Name).Append(" mpb=").Append(g.HasPropertyBlock()); var mpb = new MaterialPropertyBlock(); g.GetPropertyBlock(mpb); sb.Append(" mpbEmpty=").Append(mpb.isEmpty);
                var tex = mpb.GetTexture("_MainTex"); sb.Append(" mpbMainTex=").Append(tex ? tex.name : "null").Append(" mpbColor=").Append(mpb.GetColor("_RendererColor")).Append(" flip=").Append(mpb.GetVector("_Flip")); }
            return sb.ToString();
        }
        internal static string Run()
        {
            var decos = Object.FindObjectsByType<scrObjectDecoration>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            int decoActive = 0, decoFloor = 0, decoPlanet = 0;
            var byType = new Dictionary<string, int[]>();   // 켜짐, 보임, 알파0, 보임&알파0
            var mats = new HashSet<int>(); var shaders = new Dictionary<string, int>();
            var buf = new List<Renderer>();
            foreach (var d in decos)
            {
                if (!d || !d.gameObject.activeInHierarchy) continue;
                decoActive++;
                if (d.objectType.ToString() == "Floor") decoFloor++; else decoPlanet++;
                buf.Clear(); d.GetComponentsInChildren(false, buf);
                foreach (var r in buf)
                {
                    if (!r || !r.enabled || r.forceRenderingOff) continue;
                    string k = r.GetType().Name + ":" + r.gameObject.name;
                    if (k.Length > 40) k = k.Substring(0, 40);
                    int[] c; if (!byType.TryGetValue(k, out c)) byType[k] = c = new int[4];
                    c[0]++;
                    bool vis = r.isVisible; if (vis) c[1]++;
                    var m = r.sharedMaterial;
                    bool a0 = false;
                    if (m)
                    {
                        mats.Add(m.GetInstanceID());
                        string sn = m.shader ? m.shader.name : "?"; int sc; shaders.TryGetValue(sn, out sc); shaders[sn] = sc + 1;
                        if (m.HasProperty("_Color") && m.color.a <= 0f) a0 = true;
                    }
                    var sr = r as SpriteRenderer; if (sr && sr.color.a <= 0f) a0 = true;
                    if (a0) { c[2]++; if (vis) c[3]++; }
                }
            }
            // 보이는 타일 장식의 재질 값 종류·메시 종류·지난 호출 뒤 움직임
            var propKeys = new Dictionary<string, int>(); var meshes = new HashSet<int>(); int moved = 0, seenVis = 0;
            var propVals = new Dictionary<string, HashSet<string>>(); var sortKeys = new HashSet<string>();
            var nowPose = new Dictionary<int, Matrix4x4>();
            foreach (var d in decos)
            {
                if (!d || !d.gameObject.activeInHierarchy) continue;
                buf.Clear(); d.GetComponentsInChildren(false, buf);
                foreach (var r in buf)
                {
                    var mr = r as MeshRenderer; if (!mr || !mr.enabled || !mr.isVisible) continue;
                    seenVis++;
                    var mf = mr.GetComponent<MeshFilter>(); if (mf && mf.sharedMesh) meshes.Add(mf.sharedMesh.GetInstanceID());
                    var m = mr.sharedMaterial;
                    if (m && m.shader)
                    {
                        var ks = new StringBuilder(); var sh = m.shader;
                        for (int i = 0; i < sh.GetPropertyCount(); i++)
                        {
                            var n = sh.GetPropertyNameId(i);
                            switch (sh.GetPropertyType(i))
                            {
                                case UnityEngine.Rendering.ShaderPropertyType.Color: ks.Append(m.GetColor(n)).Append(';'); break;
                                case UnityEngine.Rendering.ShaderPropertyType.Vector: ks.Append(m.GetVector(n)).Append(';'); break;
                                case UnityEngine.Rendering.ShaderPropertyType.Float:
                                case UnityEngine.Rendering.ShaderPropertyType.Range: ks.Append(m.GetFloat(n).ToString("R")).Append(';'); break;
                                case UnityEngine.Rendering.ShaderPropertyType.Texture: var t = m.GetTexture(n); ks.Append(t ? t.GetInstanceID() : 0).Append(';'); break;
                            }
                        }
                        ks.Append(string.Join(",", m.shaderKeywords)).Append('|').Append(m.renderQueue);
                        // 속성별 서로 다른 값 수
                        var parts = ks.ToString().Split(';');
                        for (int i = 0; i < parts.Length; i++)
                        {
                            string pn = i < sh.GetPropertyCount() ? sh.GetPropertyName(i) : "kw|queue";
                            HashSet<string> vs; if (!propVals.TryGetValue(pn, out vs)) propVals[pn] = vs = new HashSet<string>();
                            if (vs.Count < 2000) vs.Add(parts[i]);
                        }
                        sortKeys.Add(mr.sortingLayerID + "/" + mr.sortingOrder);
                        string key = ks.ToString(); int c; propKeys.TryGetValue(key, out c); propKeys[key] = c + 1;
                    }
                    int id = mr.GetInstanceID(); var l2w = mr.localToWorldMatrix; nowPose[id] = l2w;
                    Matrix4x4 old; if (lastPose.TryGetValue(id, out old) && old != l2w) moved++;
                }
            }
            lastPose = nowPose;
            // 같은 정렬 키(층·순서)를 쓰는 다른 렌더러(트랙 타일 등)와 거리(z) 종류
            var memberKeys = new Dictionary<string, int>(); var memberZ = new HashSet<float>(); var memberIds = new HashSet<int>();
            foreach (var d in decos)
            {
                if (!d || !d.gameObject.activeInHierarchy) continue;
                buf.Clear(); d.GetComponentsInChildren(false, buf);
                foreach (var r in buf) { if (!(r is MeshRenderer) || !r.enabled) continue; memberIds.Add(r.GetInstanceID()); string k = SortingLayer.IDToName(r.sortingLayerID) + "/" + r.sortingOrder; int c; memberKeys.TryGetValue(k, out c); memberKeys[k] = c + 1; memberZ.Add(r.bounds.center.z); }
            }
            var otherSame = new Dictionary<string, int>(); var otherVis = new Dictionary<string, int>();
            foreach (var r in Object.FindObjectsByType<Renderer>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
            {
                if (!r || !r.enabled || memberIds.Contains(r.GetInstanceID())) continue;
                string k = SortingLayer.IDToName(r.sortingLayerID) + "/" + r.sortingOrder;
                if (!memberKeys.ContainsKey(k)) continue;
                int c; otherSame.TryGetValue(k, out c); otherSame[k] = c + 1;
                if (r.isVisible) { otherVis.TryGetValue(k, out c); otherVis[k] = c + 1; }
            }
            var sbk = new StringBuilder(" keys:");
            foreach (var kv in memberKeys) { int o, ov; otherSame.TryGetValue(kv.Key, out o); otherVis.TryGetValue(kv.Key, out ov); sbk.Append(' ').Append(kv.Key).Append(" members=").Append(kv.Value).Append(" others=").Append(o).Append(" othersVisible=").Append(ov); }
            sbk.Append(" memberZkinds=").Append(memberZ.Count);
            lastKeys = sbk.ToString();
            var sb = new StringBuilder();
            var top = new List<int>(propKeys.Values); top.Sort((a, b) => b.CompareTo(a));
            sb.Append("visibleMesh=").Append(seenVis).Append(" materialValueKinds=").Append(propKeys.Count).Append(" top=").Append(string.Join(",", top.GetRange(0, Mathf.Min(8, top.Count))))
              .Append(" meshKinds=").Append(meshes.Count).Append(" movedSinceLast=").Append(moved).Append(" sortKeys=").Append(sortKeys.Count).Append(" varying:");
            foreach (var kv in propVals) if (kv.Value.Count > 1) { sb.Append(' ').Append(kv.Key).Append('=').Append(kv.Value.Count); }
            sb.Append(" const:");
            foreach (var kv in propVals) if (kv.Value.Count == 1) { foreach (var v in kv.Value) sb.Append(' ').Append(kv.Key).Append('=').Append(v.Length > 40 ? v.Substring(0, 40) : v); }
            sb.Append(lastKeys).Append(" | ");
            sb.Append("decos=").Append(decos.Length).Append(" active=").Append(decoActive).Append(" floor=").Append(decoFloor).Append(" other=").Append(decoPlanet)
              .Append(" materials=").Append(mats.Count).Append(" | renderer[켜짐/보임/알파0/보임알파0]:");
            var list = new List<KeyValuePair<string, int[]>>(byType); list.Sort((a, b) => b.Value[0].CompareTo(a.Value[0]));
            for (int i = 0; i < list.Count && i < 16; i++) sb.Append(' ').Append(list[i].Key).Append('=').Append(list[i].Value[0]).Append('/').Append(list[i].Value[1]).Append('/').Append(list[i].Value[2]).Append('/').Append(list[i].Value[3]);
            sb.Append(" | shaders:");
            foreach (var kv in shaders) sb.Append(' ').Append(kv.Key).Append('=').Append(kv.Value);
            return sb.ToString();
        }
    }
}
#endif
