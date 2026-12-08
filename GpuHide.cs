#if DEV || AUTOTEST
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using UnityEngine;

namespace StutterFix
{
    // Explicit destructive-to-picture diagnostic, not an optimization. No object or callback off.
    internal sealed class GpuHide : MonoBehaviour
    {
        static GpuHide instance;
        internal static bool Busy => instance != null;
        struct Saved { internal Renderer Renderer; internal bool Off; }
        readonly List<Saved> saved = new List<Saved>();
        bool restored;
        long enforceTicks, enforceCalls, overwrites;
        int enforceFrame = -1;
        string group;
        float seconds;
        int initiallyOn, candidates;
        internal static void Command(string arg)
        {
            if (arg.Trim() == "off") { Stop(); return; }
            if (Busy || GpuCensus.Busy || GpuSplit.Busy || Occlude.Busy) throw new InvalidOperationException("gpuhide/census/gpusplit/occlude already active");
            int space = arg.LastIndexOf(' ');
            if (space < 1 || !float.TryParse(arg.Substring(space+1), NumberStyles.Float, CultureInfo.InvariantCulture, out float duration)
                || float.IsNaN(duration) || float.IsInfinity(duration) || duration < 1 || duration > 30)
                throw new ArgumentException("gpuhide <deco|deco-even|layer:NAME|shader:NAME|size:MIN-MAX|tiles|planets-particles> <1..30 realtime seconds per phase>; gpuhide off");
            string selector = arg.Substring(0, space).Trim();
            // Parse/validate before creating a session. No implicit probe installation during playback.
            Select(selector, null, 0);
            if (!GpuProbe.Active) throw new InvalidOperationException("gpuprobe on required BEFORE press");
            var go = new GameObject("StutterFix.GpuHide"); DontDestroyOnLoad(go);
            var p = go.AddComponent<GpuHide>(); instance = p;
            p.group = selector; p.seconds = duration;
            try { p.StartCoroutine(p.Run()); }
            catch { Stop(); throw; }
        }
        // 진단: probe 없이 한 묶음의 forceRenderingOff 를 직접 켜고 끈다(PresentMon 으로 GPU 시간 비교용). 화면이 틀려진다.
        static readonly List<Saved> toggled = new List<Saved>();
        static readonly List<KeyValuePair<Camera, bool>> toggledCams = new List<KeyValuePair<Camera, bool>>();
        static readonly List<KeyValuePair<Canvas, bool>> toggledCanvases = new List<KeyValuePair<Canvas, bool>>();
        static readonly List<GameObject> toggledGos = new List<GameObject>();
        static readonly List<KeyValuePair<Renderer, bool>> toggledEnabled = new List<KeyValuePair<Renderer, bool>>();
        static readonly List<KeyValuePair<SpriteRenderer, Texture>> toggledTex = new List<KeyValuePair<SpriteRenderer, Texture>>();
        static readonly List<KeyValuePair<SpriteRenderer, Sprite>> toggledSprites = new List<KeyValuePair<SpriteRenderer, Sprite>>();
        static Camera directMain; static RenderTexture directMainRt;
        static readonly Dictionary<Texture, RenderTexture> decoCopies = new Dictionary<Texture, RenderTexture>();
        internal static int DecoTexMin = 2048;
        internal static string Toggle(string group, bool on)
        {
            // 렌더러가 아닌 것(카메라·캔버스)은 따로 되돌린다.
            if (!on && group != "cam:direct" && group != "tiletex1x1" && group != "tile1d:trimy" && (toggledCams.Count > 0 || toggledCanvases.Count > 0))
            {
                foreach (var c in toggledCams) if (c.Key) c.Key.enabled = c.Value;
                foreach (var c in toggledCanvases) if (c.Key) c.Key.enabled = c.Value;
                int m = toggledCams.Count + toggledCanvases.Count; toggledCams.Clear(); toggledCanvases.Clear(); return "restored=" + m;
            }
            if (on && group.StartsWith("cam:", StringComparison.Ordinal) && group != "cam:direct")
            {
                string want = group.Substring(4);
                foreach (var c in Resources.FindObjectsOfTypeAll<Camera>())
                    if (c.gameObject.scene.IsValid() && (want == "*" ? c.name != "Camera" && c.name != "OverlayCam" : c.name == want) && c.enabled) { toggledCams.Add(new KeyValuePair<Camera, bool>(c, c.enabled)); c.enabled = false; }
                return "cams_off=" + toggledCams.Count;
            }
            // 진단(GPU 병목 가르기): 타일 장식의 텍스처만 4x4 흰 텍스처로 바꿔 캐시 미스 비용을 분리한다.
            // 진단(GPU 병목 가르기): 보이는 큰 장식 그림(긴 변 >= decoTexMin)을 밉맵 붙인 사본(decomip) 또는 반 해상도 사본(decohalf)으로
            // 바꿔 축소 샘플링 비용을 잰다. 그림이 조금 바뀐다(밉맵: 축소 때 부드러워짐, 반: 해상도 절반).
            if (group == "decomip" || group == "decohalf" || group == "decoquarter")
            {
                if (!on)
                {
                    foreach (var kv in toggledTex) if (kv.Key) { var mpb0 = new MaterialPropertyBlock(); kv.Key.GetPropertyBlock(mpb0); if (kv.Value) mpb0.SetTexture("_MainTex", kv.Value); kv.Key.SetPropertyBlock(mpb0); }
                    int m0 = toggledTex.Count; toggledTex.Clear();
                    foreach (var rt0 in decoCopies.Values) if (rt0) { rt0.Release(); UnityEngine.Object.Destroy(rt0); }
                    int c0 = decoCopies.Count; decoCopies.Clear(); return "tex_restored=" + m0 + " copies_freed=" + c0;
                }
                if (toggledTex.Count > 0) throw new InvalidOperationException("already swapped");
                int div = group == "decohalf" ? 2 : group == "decoquarter" ? 4 : 1; bool mip = group == "decomip";
                long bytes = 0; int skippedMip = 0;
                var mpb = new MaterialPropertyBlock();
                foreach (var sr in Resources.FindObjectsOfTypeAll<SpriteRenderer>())
                {
                    if (!sr || !sr.gameObject.scene.IsValid() || !sr.enabled || !sr.gameObject.activeInHierarchy || sr.forceRenderingOff || !sr.sprite) continue;
                    if (!GpuCensus.IsDecoration(sr)) continue;
                    var tex = sr.sprite.texture; if (!tex || Math.Max(tex.width, tex.height) < DecoTexMin) continue;
                    if (mip && tex.mipmapCount > 1) { skippedMip++; continue; }
                    if (!decoCopies.TryGetValue(tex, out var rt))
                    {
                        int w = Math.Max(1, tex.width / div), h = Math.Max(1, tex.height / div);
                        rt = new RenderTexture(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Default) { useMipMap = mip, autoGenerateMips = false, name = "sf-" + group };
                        rt.filterMode = mip ? FilterMode.Trilinear : tex.filterMode; rt.wrapModeU = tex.wrapModeU; rt.wrapModeV = tex.wrapModeV; rt.anisoLevel = 0;
                        rt.Create(); Graphics.Blit(tex, rt); if (mip) rt.GenerateMips();
                        bytes += (long)w * h * 4 * (mip ? 4 : 3) / 3; decoCopies[tex] = rt;
                    }
                    toggledTex.Add(new KeyValuePair<SpriteRenderer, Texture>(sr, tex));
                    sr.GetPropertyBlock(mpb); mpb.SetTexture("_MainTex", rt); sr.SetPropertyBlock(mpb);
                }
                return group + " swapped=" + toggledTex.Count + " copies=" + decoCopies.Count + " MB=" + (bytes >> 20) + " min=" + DecoTexMin + " already_mipped=" + skippedMip;
            }
            if (group == "tiletex1x1")
            {
                if (!on) { foreach (var kv in toggledTex) if (kv.Key) { var mpb0 = new MaterialPropertyBlock(); kv.Key.GetPropertyBlock(mpb0); if (kv.Value) mpb0.SetTexture("_MainTex", kv.Value); kv.Key.SetPropertyBlock(mpb0); } int m0 = toggledTex.Count; toggledTex.Clear(); return "tex_restored=" + m0; }
                var mpb = new MaterialPropertyBlock();
                foreach (var sr in Resources.FindObjectsOfTypeAll<SpriteRenderer>())
                {
                    if (!sr || !sr.gameObject.scene.IsValid() || !sr.enabled || !sr.gameObject.activeInHierarchy || sr.forceRenderingOff || !sr.sprite) continue;
                    var vd = sr.GetComponentInParent<scrVisualDecoration>(); if (!vd || (vd.repeatX == 1 && vd.repeatY == 1)) continue;
                    toggledTex.Add(new KeyValuePair<SpriteRenderer, Texture>(sr, sr.sprite.texture));
                    sr.GetPropertyBlock(mpb); mpb.SetTexture("_MainTex", Texture2D.whiteTexture); sr.SetPropertyBlock(mpb);
                }
                return "tex_white=" + toggledTex.Count;
            }
            // 진단: repeatY==1 인 1D 타일 장식의 스프라이트를 불투명 Y 범위로 잘라낸 서브 스프라이트로 바꿔 래스터 면적을 줄인다.
            if (group == "tile1d:trimy")
            {
                if (!on) { foreach (var kv in toggledSprites) if (kv.Key) kv.Key.sprite = kv.Value; int m1 = toggledSprites.Count; toggledSprites.Clear(); return "sprites_restored=" + m1; }
                int skipped = 0;
                foreach (var sr in Resources.FindObjectsOfTypeAll<SpriteRenderer>())
                {
                    if (!sr || !sr.gameObject.scene.IsValid() || !sr.enabled || !sr.gameObject.activeInHierarchy || sr.forceRenderingOff || !sr.sprite) continue;
                    var vd = sr.GetComponentInParent<scrVisualDecoration>(); if (!vd || vd.repeatX == 1 || vd.repeatY != 1) continue;
                    var sp = sr.sprite; var tex = sp.texture;
                    if (!tex) { skipped++; continue; }
                    var one = new Dictionary<int, Texture2D> { { tex.GetInstanceID(), tex } };
                    DecoBake.TrimBoundsFor(one);
                    if (!DecoBake.TryGetTrimBounds(tex, out var tb)) { skipped++; continue; }
                    Rect rc = sp.rect;
                    float yMin = Mathf.Floor(tb.y * rc.height), yMax = Mathf.Ceil(tb.w * rc.height), newH = Mathf.Max(2f, yMax - yMin);
                    if (rc.x != 0f || rc.y != 0f || newH >= rc.height - 2f) { skipped++; continue; }
                    var pivotNorm = new Vector2(sp.pivot.x / rc.width, (sp.pivot.y - yMin) / newH);
                    var ns = Sprite.Create(tex, new Rect(0f, yMin, rc.width, newH), pivotNorm, sp.pixelsPerUnit, 0, SpriteMeshType.FullRect);
                    toggledSprites.Add(new KeyValuePair<SpriteRenderer, Sprite>(sr, sp)); sr.sprite = ns;
                }
                return "sprites_trimmed=" + toggledSprites.Count + " skipped=" + skipped;
            }
            // 진단: 카메라 중간 렌더 타깃(camRT)을 거치지 않고 백버퍼에 직접 그린다(필터가 없는 구간 전용, 화면 확인용).
            if (group == "cam:direct")
            {
                if (!on)
                {
                    foreach (var kv in toggledCams) if (kv.Key) kv.Key.enabled = kv.Value;
                    toggledCams.Clear();
                    if (directMain) { directMain.targetTexture = directMainRt; } directMain = null; directMainRt = null;
                    return "direct_restored";
                }
                foreach (var c in Resources.FindObjectsOfTypeAll<Camera>())
                {
                    if (!c || !c.gameObject.scene.IsValid()) continue;
                    if (c.name == "Camera") { directMain = c; directMainRt = c.targetTexture; }
                    else if (c.name == "OverlayCam" || c.name == "BGStaticCam" || c.name == "BGMovingCam") { if (c.enabled) { toggledCams.Add(new KeyValuePair<Camera, bool>(c, c.enabled)); c.enabled = false; } }
                }
                if (directMain) directMain.targetTexture = null;
                return "direct main=" + (directMain ? "yes" : "no") + " others_off=" + toggledCams.Count;
            }
            // 진단(최종 검증): 배리어 없는 연속 타일 그룹(A~F, 28개)에서 그룹당 1개만 남기고 숨겨, 28->6 합성 패스의 GPU 절감 상한을 잰다.
            if (on && group == "tile:merge22")
            {
                if (toggled.Count > 0) throw new InvalidOperationException("already hidden");
                var kept = new HashSet<int>();
                foreach (var sr in Resources.FindObjectsOfTypeAll<SpriteRenderer>())
                {
                    if (!sr || !sr.gameObject.scene.IsValid() || !sr.enabled || !sr.gameObject.activeInHierarchy || sr.forceRenderingOff) continue;
                    var vd = sr.GetComponentInParent<scrVisualDecoration>();
                    if (!vd || (vd.repeatX == 1 && vd.repeatY == 1)) continue;
                    string ln = sr.sortingLayerName; int ord = sr.sortingOrder;
                    int gid = (ln == "Bg" || ln == "Background")
                        ? (ord == -950 ? 1 : (ord == -6 || ord == -5) ? 2 : ord == 0 ? 3 : 0)
                        : (ln == "Default")
                        ? ((ord >= 45 && ord <= 48) ? 4 : (ord >= 97 && ord <= 100) ? 5 : (ord == 601 || ord == 602) ? 6 : 0)
                        : 0;
                    if (gid == 0) continue;
                    if (kept.Add(gid)) continue;
                    toggled.Add(new Saved { Renderer = sr, Off = sr.forceRenderingOff }); sr.forceRenderingOff = true;
                }
                return "merged_hidden=" + toggled.Count + " groups_kept=" + kept.Count;
            }
            // 진단: 장식 렌더러를 forceRenderingOff 가 아니라 enabled=false 로 씬 렌더러 목록에서 빼 본다(컬링·변환 처리 비용 측정).
            if (group == "deco:hold") { InvisibleSkip.HoldHidden = on; return "hold=" + on; }
            // 진단: 그리기 순서(정렬층, 순서)가 아래쪽인 장식부터, 화면 넓이 합의 P% 만큼 숨긴다. 위에 겹친 층에 가려 안 보이는 아래층이 얼마나 되는지 본다.
            if (on && group.StartsWith("deco-bottom:", StringComparison.Ordinal))
            {
                if (toggled.Count > 0) throw new InvalidOperationException("already hidden");
                float pct = float.Parse(group.Substring(12), CultureInfo.InvariantCulture);
                var cam0 = Camera.allCameras.FirstOrDefault(c => c.name == "Camera");
                if (!cam0) return "no camera";
                var vp0 = cam0.projectionMatrix * cam0.worldToCameraMatrix;
                var list = new List<(Renderer r, long key, double area)>(); double total = 0;
                foreach (var r in Resources.FindObjectsOfTypeAll<Renderer>())
                {
                    if (!r || !r.gameObject.scene.IsValid() || !r.enabled || !r.gameObject.activeInHierarchy || r.forceRenderingOff || !r.isVisible || !GpuCensus.IsDecoration(r) || r is SpriteMask) continue;
                    // 화면에 걸친 경계 상자 넓이(화면 장 수). z 는 보지 않는다(직교 카메라)
                    var bb = r.bounds; float bx0 = 1e9f, by0 = 1e9f, bx1 = -1e9f, by1 = -1e9f;
                    for (int ci = 0; ci < 4; ci++) { var np = vp0.MultiplyPoint(new Vector3((ci & 1) == 0 ? bb.min.x : bb.max.x, (ci & 2) == 0 ? bb.min.y : bb.max.y, bb.center.z)); float sx = np.x * .5f + .5f, sy = np.y * .5f + .5f; bx0 = Mathf.Min(bx0, sx); bx1 = Mathf.Max(bx1, sx); by0 = Mathf.Min(by0, sy); by1 = Mathf.Max(by1, sy); }
                    double ar = Mathf.Max(0, Mathf.Min(1, bx1) - Mathf.Max(0, bx0)) * Mathf.Max(0, Mathf.Min(1, by1) - Mathf.Max(0, by0));
                    long key = ((long)(SortingLayer.GetLayerValueFromID(r.sortingLayerID) + 100000) << 32) | (uint)(r.sortingOrder + 1000000000);
                    list.Add((r, key, ar)); total += ar;
                }
                list.Sort((x, y) => x.key.CompareTo(y.key));
                double acc = 0; int n = 0; long lastKey = long.MinValue;
                foreach (var it in list)
                {
                    // 같은 (층, 순서) 묶음은 끊지 않는다
                    if (acc >= total * pct / 100.0 && it.key != lastKey) break;
                    toggled.Add(new Saved { Renderer = it.r, Off = it.r.forceRenderingOff }); it.r.forceRenderingOff = true; acc += it.area; n++; lastKey = it.key;
                }
                return "deco-bottom " + pct + "% hidden=" + n + " of " + list.Count + " area_screens=" + acc.ToString("F1", CultureInfo.InvariantCulture) + " of " + total.ToString("F1", CultureInfo.InvariantCulture)
                    + " up_to_layer=" + (n > 0 ? ((int)(lastKey >> 32) - 100000) + "/order=" + ((long)(uint)lastKey - 1000000000) : "-");
            }
            if (group == "deco:disable")
            {
                if (!on) { foreach (var kv in toggledEnabled) if (kv.Key) kv.Key.enabled = kv.Value; int m2 = toggledEnabled.Count; toggledEnabled.Clear(); return "enabled_restored=" + m2; }
                foreach (var r in Resources.FindObjectsOfTypeAll<Renderer>())
                    if (r && r.gameObject.scene.IsValid() && r.enabled && r.forceRenderingOff && GpuCensus.IsDecoration(r)) { toggledEnabled.Add(new KeyValuePair<Renderer, bool>(r, r.enabled)); r.enabled = false; }
                return "disabled=" + toggledEnabled.Count;
            }
            // 진단: 타일 번호 캔버스(editorNum, 월드 스페이스 4천여 개)의 오브젝트를 꺼서 UI 갱신 비용을 잰다.
            if (group == "editornum")
            {
                if (!on) { foreach (var go in toggledGos) if (go) go.SetActive(true); int m3 = toggledGos.Count; toggledGos.Clear(); return "editornum_restored=" + m3; }
                foreach (var c in Resources.FindObjectsOfTypeAll<Canvas>())
                    if (c && c.gameObject.scene.IsValid() && c.gameObject.name == "editorNum" && c.gameObject.activeSelf) { toggledGos.Add(c.gameObject); c.gameObject.SetActive(false); }
                return "editornum_off=" + toggledGos.Count;
            }
            if (group == "canvascensus")
            {
                var all = Resources.FindObjectsOfTypeAll<Canvas>().Where(c => c && c.gameObject.scene.IsValid()).ToArray();
                var byRoot = all.GroupBy(c => c.transform.root ? c.transform.root.name : "-").OrderByDescending(g => g.Count()).Take(12).Select(g => g.Key + ":" + g.Count());
                var byMode = all.GroupBy(c => c.renderMode + (c.isRootCanvas ? "/root" : "/nested") + (c.enabled ? "/on" : "/off")).Select(g => g.Key + ":" + g.Count());
                Lg.I("[canvascensus] total=" + all.Length + " by_root=[" + string.Join(", ", byRoot) + "] by_mode=[" + string.Join(", ", byMode) + "]");
                var names = all.GroupBy(c => c.gameObject.name).OrderByDescending(g => g.Count()).Take(12).Select(g => g.Key + ":" + g.Count());
                Lg.I("[canvascensus] by_name=[" + string.Join(", ", names) + "]");
                return "ok";
            }
            if (on && group == "canvas")
            {
                foreach (var c in Resources.FindObjectsOfTypeAll<Canvas>())
                    if (c.gameObject.scene.IsValid() && c.enabled) { toggledCanvases.Add(new KeyValuePair<Canvas, bool>(c, c.enabled)); c.enabled = false; }
                return "canvases_off=" + toggledCanvases.Count;
            }
            if (!on) { foreach (var t in toggled) if (t.Renderer) t.Renderer.forceRenderingOff = t.Off; int n = toggled.Count; toggled.Clear(); return "restored=" + n; }
            if (toggled.Count > 0) throw new InvalidOperationException("already hidden");
            var rs = Resources.FindObjectsOfTypeAll<Renderer>().Where(r => r.gameObject.scene.IsValid());
            foreach (var r in rs)
            {
                bool pick;
                if (group == "all") pick = r && r.enabled && r.gameObject.activeInHierarchy;
                else if (group == "tiles") pick = r && r.GetComponentInParent<scrFloor>() != null && !GpuCensus.IsDecoration(r);
                else if (group == "planets-particles") pick = r && (r is ParticleSystemRenderer || r.GetComponentInParent<scrPlanet>() != null) && !GpuCensus.IsDecoration(r);
                else if (group == "deco") pick = r && GpuCensus.IsDecoration(r);
                else if (group == "decoobject") pick = r && r.GetComponentInParent<scrObjectDecoration>() != null;   // 타일·행성 모양 오브젝트 장식(AddObject)
                else if (group == "deconotobject") pick = r && GpuCensus.IsDecoration(r) && r.GetComponentInParent<scrObjectDecoration>() == null;
                else if (group == "unowned") pick = r && GpuCensus.IsDecoration(r) && !r.forceRenderingOff && r.enabled && r.gameObject.activeInHierarchy;
                else if (group.StartsWith("unowned-order:", StringComparison.Ordinal))
                {
                    var q = group.Substring(14).Split(',');
                    int lo = int.Parse(q[0]), hi = int.Parse(q[1]);
                    pick = r && GpuCensus.IsDecoration(r) && !r.forceRenderingOff && r.enabled && r.gameObject.activeInHierarchy && r.sortingOrder >= lo && r.sortingOrder <= hi;
                }
                else if (group == "tile2d")
                {
                    var vd = r ? r.GetComponentInParent<scrVisualDecoration>() : null;
                    pick = vd && !r.forceRenderingOff && r.enabled && r.gameObject.activeInHierarchy && vd.repeatX >= 50 && vd.repeatY >= 50;
                }
                else if (group == "tile1d")
                {
                    var vd = r ? r.GetComponentInParent<scrVisualDecoration>() : null;
                    pick = vd && !r.forceRenderingOff && r.enabled && r.gameObject.activeInHierarchy && (vd.repeatX != 1 || vd.repeatY != 1) && !(vd.repeatX >= 50 && vd.repeatY >= 50);
                }
                else if (group.StartsWith("name:", StringComparison.Ordinal))
                {
                    var sr = r as SpriteRenderer; string want = group.Substring(5);
                    pick = sr && sr.sprite && !r.forceRenderingOff && r.enabled && r.gameObject.activeInHierarchy && sr.sprite.name.IndexOf(want, StringComparison.OrdinalIgnoreCase) >= 0;
                }
                else if (group == "decomesh")
                {
                    // 필터가 켜진 장식의 MeshRenderer(UpdateShader 경로). 숨기면 isVisible=false 라 필터 Blit 도 멈춘다.
                    var vd = r ? r.GetComponentInParent<scrVisualDecoration>() : null;
                    pick = vd && r == vd.meshRenderer && r.enabled && r.gameObject.activeInHierarchy && !r.forceRenderingOff
                        && vd.cfpCache != null && vd.cfpCache.Any(c => c && c.enabled);
                }
                else if (group.StartsWith("tex:", StringComparison.Ordinal))
                {
                    var sr = r as SpriteRenderer; string want = group.Substring(4);
                    pick = sr && sr.sprite && sr.sprite.texture && !r.forceRenderingOff && r.enabled && r.gameObject.activeInHierarchy && sr.sprite.texture.name.IndexOf(want, StringComparison.OrdinalIgnoreCase) >= 0;
                }
                else if (group == "unowned-big") pick = r && GpuCensus.IsDecoration(r) && !r.forceRenderingOff && r.enabled && r.gameObject.activeInHierarchy && (r.bounds.size.x > 25f || r.bounds.size.y > 25f);
                else pick = Select(group, r, 0);
                if (!pick) continue;
                toggled.Add(new Saved { Renderer = r, Off = r.forceRenderingOff }); r.forceRenderingOff = true;
            }
            if (group.StartsWith("unowned", StringComparison.Ordinal) || group == "tile2d" || group == "tile1d")
            {
                foreach (var t in toggled.Take(60))
                {
                    var r = t.Renderer; if (!r) continue;
                    var d = r.GetComponentInParent<scrDecoration>();
                    if (group.StartsWith("tile", StringComparison.Ordinal))
                    {
                        var vd2 = d as scrVisualDecoration; var sr2 = r as SpriteRenderer; var tx = sr2 && sr2.sprite ? sr2.sprite.texture : null;
                        var mm = r.sharedMaterial;
                        Lg.I("[hidegroup] tileitem tex=" + (tx ? tx.name + " " + tx.width + "x" + tx.height + " fmt=" + tx.format + " wrap=" + tx.wrapMode + " filt=" + tx.filterMode : "-")
                            + " repeat=" + (vd2 ? vd2.repeatX + "x" + vd2.repeatY : "-") + " srColorA=" + (sr2 ? sr2.color.a.ToString("F3") : "-")
                            + " matColorA=" + (mm && mm.HasProperty("_Color") ? mm.color.a.ToString("F3") : "-") + " visible=" + r.isVisible
                            + " bounds=" + r.bounds.size.x.ToString("F0") + "x" + r.bounds.size.y.ToString("F0") + " kw=" + (mm ? string.Join("+", mm.shaderKeywords) : "-")
                            + " order=" + r.sortingLayerName + "/" + r.sortingOrder + " verts=" + (sr2 && sr2.sprite ? sr2.sprite.vertices.Length : 0));
                        continue;
                    }
                    Lg.I("[hidegroup] item name=" + r.name + " type=" + r.GetType().Name + " deco=" + (d ? d.GetType().Name + "#" + d.GetInstanceID() : "-")
                        + " bounds=" + r.bounds.size.x.ToString("F1") + "x" + r.bounds.size.y.ToString("F1") + " shader=" + (r.sharedMaterial && r.sharedMaterial.shader ? r.sharedMaterial.shader.name : "-")
                        + " layer=" + r.sortingLayerName + " order=" + r.sortingOrder + " queue=" + (r.sharedMaterial ? r.sharedMaterial.renderQueue : 0));
                }
            }
            var mc = Camera.main;
            return "hidden=" + toggled.Count + (mc ? " camOrtho=" + mc.orthographicSize.ToString("F2") + " camRot=" + mc.transform.eulerAngles.z.ToString("F1") : "");
        }
        static bool Select(string group, Renderer r, int decorationIndex)
        {
            if (group == "deco") return r && GpuCensus.IsDecoration(r);
            if (group == "deco-even") return r && GpuCensus.IsDecoration(r) && (decorationIndex & 1) == 0;
            if (group == "tiles") return r && r.GetComponentInParent<scrFloor>() != null && !GpuCensus.IsDecoration(r);
            if (group == "planets-particles") return r && (r is ParticleSystemRenderer || r.GetComponentInParent<scrPlanet>() != null) && !GpuCensus.IsDecoration(r);
            if (group.StartsWith("layer:", StringComparison.Ordinal))
            {
                string name = group.Substring(6);
                if (!SortingLayer.layers.Any(l => l.name == name)) throw new ArgumentException("unknown sorting layer: " + name);
                return r && GpuCensus.IsDecoration(r) && r.sortingLayerName == name;
            }
            if (group.StartsWith("shader:", StringComparison.Ordinal))
            {
                string name = group.Substring(7);
                if (name.Length == 0) throw new ArgumentException("empty shader");
                return r && GpuCensus.IsDecoration(r) && r.sharedMaterials.Any(m => m && m.shader && m.shader.name == name);
            }
            if (group.StartsWith("size:", StringComparison.Ordinal))
            {
                var range = group.Substring(5).Split('-');
                if (range.Length != 2 || !int.TryParse(range[0], out int min) || !int.TryParse(range[1], out int max) || min < 0 || max < min)
                    throw new ArgumentException("size:MIN-MAX inclusive longest side in pixels");
                if (!r || !GpuCensus.IsDecoration(r)) return false;
                var sr = r as SpriteRenderer;
                Texture t = sr && sr.sprite ? sr.sprite.texture : r.sharedMaterial ? r.sharedMaterial.mainTexture : null;
                return t && Math.Max(t.width, t.height) >= min && Math.Max(t.width, t.height) <= max;
            }
            throw new ArgumentException("unknown gpuhide group: " + group);
        }
        IEnumerator Run()
        {
            try
            {
                // One scan per command; decoration identity, not renderer order, defines the even half.
                var rs = Resources.FindObjectsOfTypeAll<Renderer>().Where(r => r.gameObject.scene.IsValid()).OrderBy(r => r.GetInstanceID()).ToArray();
                var ids = rs.Select(r => r.GetComponentInParent<scrDecoration>()).Where(d => d).Select(d => d.GetInstanceID()).Distinct().OrderBy(id => id).Select((id, index) => new { id, index }).ToDictionary(x => x.id, x => x.index);
                foreach (var r in rs)
                {
                    var d = r.GetComponentInParent<scrDecoration>();
                    if (!Select(group, r, d ? ids[d.GetInstanceID()] : 0)) continue;
                    saved.Add(new Saved { Renderer = r, Off = r.forceRenderingOff });
                }
                Lg.I("[gpuhide] group=" + group + " selected=" + saved.Count + " duration_per_phase=" + seconds + "; scan/warmup excluded; fixed cohort; realtime windows drift in song time");
                yield return new WaitForSecondsRealtime(0.5f);
                GpuProbe.Window before = null, hidden = null, after = null;
                yield return Measure("before", w => before = w);
                if (!GpuProbe.Active) yield break;
                var camera = Resources.FindObjectsOfTypeAll<Camera>().FirstOrDefault(c => c.name == "Camera" && c.gameObject.activeInHierarchy);
                var planes = camera ? GeometryUtility.CalculateFrustumPlanes(camera.cullingMatrix) : null;
                hiding = true;
                Camera.onPreCull += Enforce;
                foreach (var item in saved)
                {
                    var r = item.Renderer;
                    if (!r) continue;
                    if (!r.forceRenderingOff && r.enabled && r.gameObject.activeInHierarchy)
                    {
                        initiallyOn++;
                        if (planes != null && (camera.cullingMask & (1 << r.gameObject.layer)) != 0 && GeometryUtility.TestPlanesAABB(planes, r.bounds)) candidates++;
                    }
                    r.forceRenderingOff = true;
                }
                Lg.I("[gpuhide] hidden originally_renderable=" + initiallyOn + " main_camera_frustum_candidates_at_hide=" + candidates + "; candidates are not actual draws");
                yield return new WaitForSecondsRealtime(0.5f);
                yield return Measure("hidden", w => hidden = w);
                if (!GpuProbe.Active) yield break;
                Restore();
                yield return new WaitForSecondsRealtime(0.5f);
                yield return Measure("after", w => after = w);
                if (before != null && hidden != null && after != null && before.Completed > 0 && hidden.Completed > 0 && after.Completed > 0)
                {
                    double baseline = (before.Frame + after.Frame) / 2;
                    Lg.I(FormattableString.Invariant($"[gpuhide] group={group} selected={saved.Count} changed_renderable={initiallyOn} main_candidates={candidates} completed={before.Completed}/{hidden.Completed}/{after.Completed} frame_delta_ms_est={baseline-hidden.Frame:F4} control_drift_ms={after.Frame-before.Frame:F4} ms_per_candidate_est={(candidates == 0 ? double.NaN : (baseline-hidden.Frame)/candidates):F6}; time-varying content, not causal proof"));
                    foreach (var key in before.Means.Keys.Where(k => k.StartsWith("camera:", StringComparison.Ordinal)))
                    {
                        double b = before.Means[key], h = hidden.Means.TryGetValue(key, out double hv) ? hv : 0, a = after.Means.TryGetValue(key, out double av) ? av : 0;
                        Lg.I(FormattableString.Invariant($"[gpuhide] {key} before_ms={b:F4} hidden_ms={h:F4} after_ms={a:F4} delta_ms_est={(b+a)/2-h:F4} control_drift_ms={a-b:F4} ms_per_main_candidate_est={(candidates == 0 ? double.NaN : ((b+a)/2-h)/candidates):F6}"));
                    }
                }
                else Lg.I("[gpuhide] insufficient completed snapshots; no delta");
            }
            finally { Restore(); if (instance == this) instance = null; Destroy(gameObject); }
        }
        IEnumerator Measure(string phase, Action<GpuProbe.Window> receive)
        {
            if (!GpuProbe.Active) { Lg.I("[gpuhide] probe stopped; abort phase"); yield break; }
            GpuProbe.Command("reset");
            float start = Time.realtimeSinceStartup;
            Lg.I("[gpuhide] phase=" + phase + " start_realtime=" + start + " frame=" + Time.frameCount);
            yield return new WaitForSecondsRealtime(seconds);
            GpuProbe.Window w = null;
            for (int retry = 0; retry < 8; retry++) { w = GpuProbe.Snapshot(); if (w != null) break; yield return null; }
            receive(w);
            Lg.I("[gpuhide] phase=" + phase + " end_realtime=" + Time.realtimeSinceStartup + " frame=" + Time.frameCount);
            GpuProbe.Report();
        }
        // Enforce only the selected cohort while the hidden phase is active. Other diagnostics/game
        // code can also write this property (InvisibleSkip); restore the exact command-start value.
        bool hiding;
        void Enforce(Camera camera)
        {
            if (!hiding || enforceFrame == Time.frameCount) return;
            enforceFrame = Time.frameCount;
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            foreach (var item in saved)
                if (item.Renderer && !item.Renderer.forceRenderingOff) { item.Renderer.forceRenderingOff = true; overwrites++; }
            enforceTicks += System.Diagnostics.Stopwatch.GetTimestamp() - start; enforceCalls++;
        }
        void Restore()
        {
            hiding = false;
            Camera.onPreCull -= Enforce;
            if (restored) return;
            restored = true;
            foreach (var item in saved) if (item.Renderer) item.Renderer.forceRenderingOff = item.Off;
            Lg.I(FormattableString.Invariant($"[gpuhide] enforcement_frames={enforceCalls} external_unhide_writes={overwrites} mean_cpu_ms={(enforceCalls == 0 ? 0 : enforceTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency / enforceCalls):F4}; hidden-only CPU work may bias elapsed timestamps; if external_unhide_writes>0 after-control flags may be stale, reject causal estimate"));
        }
        void OnDisable() { if (instance == this) Stop(); else Restore(); }
        void OnDestroy() { Restore(); if (instance == this) instance = null; }
        internal static void Stop()
        {
            var p = instance; if (!p) return;
            instance = null; p.Restore(); p.StopAllCoroutines(); Destroy(p.gameObject);
            Lg.I("[gpuhide] cancelled; renderer flags restored");
        }
    }
}
#endif
