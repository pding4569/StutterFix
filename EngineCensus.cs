#if DEV || AUTOTEST
using System.Collections.Generic;
using System.Linq;
using System.Text;
using UnityEngine;

namespace StutterFix
{
    // 진단 전용(enginecensus): 엔진이 매 프레임 훑는 것들(2D 충돌체·스프라이트 마스크·오디오 소스)의 수를 센다.
    // HELLO 프로파일(2026-11-22)에서 PhysicsManager2D::SyncTransforms 3%, SpriteMaskPrepareRendererNodes 3.7%, AudioManager::Update 6.1% 였다.
    internal static class EngineCensus
    {
        static string Owner(Component c)
        {
            if (c.GetComponentInParent<scrFloor>() != null) return "floor";
            if (c.GetComponentInParent<scrDecoration>() != null) return "deco";
            if (c.GetComponentInParent<scrPlanet>() != null) return "planet";
            return "other:" + c.transform.root.name;
        }
        static string Top(Dictionary<string, int> d, int n) => string.Join(", ", d.OrderByDescending(kv => kv.Value).Take(n).Select(kv => kv.Key + "=" + kv.Value));
        static void Add(Dictionary<string, int> d, string k) { d.TryGetValue(k, out int v); d[k] = v + 1; }

        // 진단: 변환 계층(같은 뿌리 아래 전부)의 크기. 엔진은 계층 안에서 하나만 움직여도 그 계층 전체를 훑는다(TransformChangeDispatch)
        // 시험: hierfit on = 용량을 실제 수에 맞춤(조금 여유), off = 원래 용량으로 되돌림(칸 순서는 채운 순서 그대로)
        private static readonly Dictionary<Transform, int> fitted = new Dictionary<Transform, int>();
        internal static string HierFit(bool on)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew(); int n = 0; long a = 0, b = 0;
            if (on)
            {
                foreach (var t in Object.FindObjectsByType<Transform>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                {
                    if (t.parent != null) continue; int cap = t.hierarchyCapacity, c = t.hierarchyCount; if (cap < 512) continue;
                    int want = c + System.Math.Max(64, c / 64); if (!fitted.ContainsKey(t)) fitted[t] = cap; if (want >= cap) continue;
                    t.hierarchyCapacity = want; n++; a += cap; b += t.hierarchyCapacity;
                }
            }
            else { foreach (var kv in fitted) if (kv.Key) { a += kv.Key.hierarchyCapacity; kv.Key.hierarchyCapacity = kv.Value; b += kv.Value; n++; } fitted.Clear(); }
            return (on ? "맞춤 " : "되돌림 ") + n + "개, 용량 합 " + a + " -> " + b + " (" + sw.Elapsed.TotalMilliseconds.ToString("F1") + "ms)";
        }
        internal static string Hierarchies()
        {
            var all = new List<Transform>(); foreach (var t in Object.FindObjectsByType<Transform>(FindObjectsInactive.Include, FindObjectsSortMode.None)) if (t.parent == null) all.Add(t);
            long sum = 0; foreach (var t in all) sum += t.hierarchyCount; all.Sort((a, b) => b.hierarchyCount.CompareTo(a.hierarchyCount));
            return "뿌리 " + all.Count + " 변환 " + sum + " | " + string.Join(", ", all.Take(10).Select(t => t.name + "=" + t.hierarchyCount + "(용량 " + t.hierarchyCapacity + ", 자식 " + t.childCount + (t.gameObject.scene.name == "DontDestroyOnLoad" ? ", 상주" : "") + ")"));
        }

        // 진단: 지금 보이는 렌더러를 종류·주인별로 세고, 저마다 다른 재질을 몇 개나 쓰는지 센다(그리기 준비는 재질마다 메모리를 새로 읽는다)
        internal static string VisibleMaterials()
        {
            var n = new Dictionary<string, int>(); var mats = new Dictionary<string, HashSet<Material>>(); int all = 0, scene = 0; var every = new HashSet<Material>(); var inScene = new Dictionary<string, int>();
            foreach (var r in Object.FindObjectsByType<Renderer>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
            {
                if (!r.enabled) continue; scene++; Add(inScene, r.GetType().Name + "/" + r.name.Split('(')[0]); if (!r.isVisible || r.forceRenderingOff) continue; all++; var k = r.GetType().Name + "/" + Owner(r) + (r.GetComponentInParent<scrFloor>() ? "/" + r.name.Split('(')[0] : ""); Add(n, k);
                if (!mats.TryGetValue(k, out var s)) mats[k] = s = new HashSet<Material>(); foreach (var m in r.sharedMaterials) if (m) { s.Add(m); every.Add(m); }
            }
            return "장면에 있는 렌더러 " + scene + " [" + Top(inScene, 8) + "] 보임 " + all + " 재질 " + every.Count + " | " + string.Join(", ", n.OrderByDescending(kv => kv.Value).Take(14).Select(kv => kv.Key + "=" + kv.Value + "/재질" + mats[kv.Key].Count));
        }

        private static readonly List<AudioSource> disabled = new List<AudioSource>();
        // 진단: 이름에 key 가 들어간 루트 아래의 켜져 있지만 재생 중이 아닌 AudioSource 를 끈다(on 으로 되돌림). 측정 전용.
        internal static string AudioOff(string arg)
        {
            var a = (arg ?? "").Trim();
            if (a == "on") { int n0 = 0; foreach (var s in disabled) if (s) { s.enabled = true; n0++; } disabled.Clear(); return "restored " + n0; }
            int n = 0; bool all = a.StartsWith("all ");   // "all <이름>": 재생 중인 것까지 끈다(측정 전용, 소리가 빠진다)
            if (all) a = a.Substring(4).Trim();
            foreach (var s in Object.FindObjectsByType<AudioSource>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
                if (s.enabled && (all || !s.isPlaying) && s.transform.root.name.Contains(a)) { s.enabled = false; disabled.Add(s); n++; }
            return "disabled " + n + " idle sources under '" + a + "'";
        }

        // 진단: 켜진 최상위 캔버스 목록(그림 수·보이는 그림 수). canvasoff <이름 일부>|on 으로 측정용 끄기.
        internal static string CanvasList()
        {
            var sb = new StringBuilder(); int n = 0;
            foreach (var c in Object.FindObjectsByType<Canvas>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
            {
                if (!c.enabled || !c.isRootCanvas) continue;
                int g = 0, vis = 0, sub = 0;
                foreach (var gr in c.GetComponentsInChildren<UnityEngine.UI.Graphic>(false))
                {
                    if (!gr.enabled) continue; g++;
                    if (gr.color.a * gr.canvasRenderer.GetAlpha() > 0f) vis++;
                }
                foreach (var sc in c.GetComponentsInChildren<Canvas>(false)) if (sc != c && sc.enabled) sub++;
                if (g == 0) continue;
                n++;
                sb.Append(" | ").Append(c.name).Append("<").Append(c.transform.root.name).Append("> mode=").Append(c.renderMode)
                  .Append(" g=").Append(g).Append(" vis=").Append(vis).Append(" sub=").Append(sub);
            }
            return "roots=" + n + sb;
        }
        // 진단: canvasmove begin|end. 프레임마다 위치가 바뀐(hasChanged) 캔버스와 그 아래 그림 transform 수를 센다.
        // GPU 장식 켬에서 TransformChangeDispatch → Canvas::UpdateCanvasInvMatrixIfRequired 가 늘어난 원인 찾기(2026-11-24 DD).
        private static readonly List<Canvas> mvCanvas = new List<Canvas>();
        private static readonly List<Transform[]> mvKids = new List<Transform[]>();
        private static int[] mvRoot = new int[0], mvKid = new int[0];
        private static int mvFrames, mvLast = -1;
        internal static string CanvasMove(string arg)
        {
            if ((arg ?? "").Trim() == "begin")
            {
                Camera.onPostRender -= MvTick; mvCanvas.Clear(); mvKids.Clear();
                foreach (var c in Object.FindObjectsByType<Canvas>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
                {
                    if (!c.enabled) continue; mvCanvas.Add(c);
                    var ks = c.GetComponentsInChildren<CanvasRenderer>(false).Select(r => r.transform).ToArray(); mvKids.Add(ks);
                    c.transform.hasChanged = false; foreach (var k in ks) k.hasChanged = false;
                }
                mvRoot = new int[mvCanvas.Count]; mvKid = new int[mvCanvas.Count]; mvFrames = 0; mvLast = -1;
                Camera.onPostRender += MvTick;
                return "begin canvases=" + mvCanvas.Count;
            }
            Camera.onPostRender -= MvTick;
            var sb = new StringBuilder("frames=" + mvFrames);
            var order = Enumerable.Range(0, mvCanvas.Count).OrderByDescending(i => mvRoot[i] * 1000 + mvKid[i] / Mathf.Max(1, mvFrames)).Take(15);
            foreach (int i in order)
            {
                var c = mvCanvas[i]; if (!c) continue;
                if (mvRoot[i] == 0 && mvKid[i] == 0) continue;
                string path = c.name; var p = c.transform.parent; int depth = 0;
                while (p != null && depth++ < 4) { path = p.name + "/" + path; p = p.parent; }
                sb.Append(" | ").Append(path).Append(" root=").Append(c.isRootCanvas).Append(" mode=").Append(c.renderMode)
                  .Append(" moved=").Append(mvRoot[i]).Append(" kidsChanged/frame=").Append(((double)mvKid[i] / Mathf.Max(1, mvFrames)).ToString("F1")).Append("/").Append(mvKids[i].Length);
            }
            return sb.ToString();
        }
        private static void MvTick(Camera cam)
        {
            int f = Time.frameCount; if (f == mvLast) return; mvLast = f; mvFrames++;
            for (int i = 0; i < mvCanvas.Count; i++)
            {
                var c = mvCanvas[i]; if (!c) continue;
                var t = c.transform; if (t.hasChanged) { mvRoot[i]++; t.hasChanged = false; }
                foreach (var k in mvKids[i]) if (k && k.hasChanged) { mvKid[i]++; k.hasChanged = false; }
            }
        }
        private static readonly List<Canvas> offCanvases = new List<Canvas>();
        internal static string CanvasOff(string arg)
        {
            var a = (arg ?? "").Trim();
            if (a == "on") { int r = 0; foreach (var c in offCanvases) if (c) { c.enabled = true; r++; } offCanvases.Clear(); return "restored " + r; }
            bool except = a.StartsWith("except ");   // except <이름>: 그 이름이 아닌 최상위 캔버스를 모두 끈다
            if (except) a = a.Substring(7).Trim();
            int n = 0; var names = new List<string>();
            foreach (var c in Object.FindObjectsByType<Canvas>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
            {
                if (!c.enabled || !c.isRootCanvas) continue;
                bool match = c.name.Contains(a) || c.transform.root.name.Contains(a);
                if (except ? match : !match) continue;
                c.enabled = false; offCanvases.Add(c); n++; if (names.Count < 12) names.Add(c.name);
            }
            return "disabled " + n + " [" + string.Join(", ", names) + "]";
        }

        // 진단: 유니티가 매 프레임 하나씩 부르는 Update/LateUpdate 대상 수(켜진 MonoBehaviour, 종류별).
        internal static string BehaviourCensus()
        {
            var upd = new Dictionary<string, int>(); var late = new Dictionary<string, int>();
            var hasU = new Dictionary<System.Type, int>();
            int total = 0, u = 0, l = 0;
            const System.Reflection.BindingFlags F = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
            foreach (var b in Object.FindObjectsByType<MonoBehaviour>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
            {
                if (!b.isActiveAndEnabled) continue;
                total++;
                var t = b.GetType();
                if (!hasU.TryGetValue(t, out int bits))
                {
                    bits = 0;
                    for (var x = t; x != null && x != typeof(MonoBehaviour); x = x.BaseType)
                    {
                        if (x.GetMethod("Update", F | System.Reflection.BindingFlags.DeclaredOnly, null, System.Type.EmptyTypes, null) != null) bits |= 1;
                        if (x.GetMethod("LateUpdate", F | System.Reflection.BindingFlags.DeclaredOnly, null, System.Type.EmptyTypes, null) != null) bits |= 2;
                    }
                    hasU[t] = bits;
                }
                if ((bits & 1) != 0) { u++; Add(upd, t.Name); }
                if ((bits & 2) != 0) { l++; Add(late, t.Name); }
            }
            return "enabled=" + total + " update=" + u + " [" + Top(upd, 12) + "] late=" + l + " [" + Top(late, 10) + "]";
        }

        // 진단(픽셀 검증용): 일시정지(controller.paused)가 숨긴 판정 오차 막대를 다시 켠다. resume 때 게임이 다시 정한다.
        internal static string MeterShow()
        {
            int n = 0;
            foreach (var m in Object.FindObjectsByType<scrHitErrorMeter>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                if (!m.gameObject.activeSelf) { m.gameObject.SetActive(true); n++; }
            return "shown " + n;
        }

        // 진단: 판정 오차 막대가 실제로 화면에 보이는지(캔버스·그룹 투명도·화면 위치·보이는 그림 수).
        internal static string MeterInfo()
        {
            var sb = new StringBuilder();
            foreach (var m in Object.FindObjectsByType<scrHitErrorMeter>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                sb.Append("meter '").Append(m.name).Append("' active=").Append(m.gameObject.activeInHierarchy).Append(" enabled=").Append(m.enabled);
                foreach (var c in m.GetComponentsInChildren<Canvas>(true))
                    sb.Append(" | canvas ").Append(c.name).Append(" en=").Append(c.enabled).Append(" act=").Append(c.gameObject.activeInHierarchy)
                      .Append(" mode=").Append(c.renderMode).Append(" order=").Append(c.sortingOrder).Append(" scale=").Append(c.scaleFactor.ToString("F3"));
                for (var t = m.transform; t != null; t = t.parent)
                    foreach (var g in t.GetComponents<CanvasGroup>()) sb.Append(" | group ").Append(t.name).Append(" a=").Append(g.alpha.ToString("F3")).Append(" en=").Append(g.enabled);
                foreach (var g in m.GetComponentsInChildren<CanvasGroup>(true)) sb.Append(" | childgroup ").Append(g.name).Append(" a=").Append(g.alpha.ToString("F3")).Append(" en=").Append(g.enabled);
                var corners = new Vector3[4];
                var rt = m.transform as RectTransform;
                if (rt != null)
                {
                    rt.GetWorldCorners(corners);
                    sb.Append(" | rect ").Append(corners[0].ToString("F0")).Append("..").Append(corners[2].ToString("F0")).Append(" lossy=").Append(rt.lossyScale.ToString("F3"));
                }
                int gTotal = 0, gEnabled = 0, gVisible = 0; var vis = new Dictionary<string, int>();
                foreach (var g in m.GetComponentsInChildren<UnityEngine.UI.Graphic>(true))
                {
                    gTotal++;
                    if (!g.enabled || !g.gameObject.activeInHierarchy) continue;
                    gEnabled++;
                    float a = g.color.a * g.canvasRenderer.GetAlpha() * g.canvasRenderer.GetInheritedAlpha();
                    if (a > 0f && !g.canvasRenderer.cull) { gVisible++; Add(vis, g.name); }
                    if (g.name == "StraightMeter" || g.name == "Hand" || (g.name == "Body" && gEnabled < 6))
                    {
                        g.rectTransform.GetWorldCorners(corners);
                        sb.Append(" | ").Append(g.name).Append(" ").Append(corners[0].ToString("F0")).Append("..").Append(corners[2].ToString("F0"))
                          .Append(" a=").Append(g.color.a.ToString("F2")).Append("/").Append(g.canvasRenderer.GetAlpha().ToString("F2"))
                          .Append(" sprite=").Append(g is UnityEngine.UI.Image im && im.sprite != null ? im.sprite.name : "-");
                    }
                }
                sb.Append(" | graphics total=").Append(gTotal).Append(" enabled=").Append(gEnabled).Append(" visible=").Append(gVisible).Append(" [").Append(Top(vis, 6)).Append("]");
                sb.Append(" | screen=").Append(Screen.width).Append("x").Append(Screen.height).Append("\n");
            }
            return sb.Length == 0 ? "no meter" : sb.ToString();
        }

        internal static string Run()
        {
            var sb = new StringBuilder();
            var cols = Object.FindObjectsByType<Collider2D>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            int active = 0; var byLayer = new Dictionary<string, int>(); var byOwner = new Dictionary<string, int>(); var byType = new Dictionary<string, int>();
            foreach (var c in cols)
            {
                if (!c.enabled || !c.gameObject.activeInHierarchy) continue;
                active++;
                Add(byLayer, c.gameObject.layer.ToString());
                Add(byOwner, Owner(c));
                Add(byType, c.GetType().Name + (c.isTrigger ? "(trigger)" : ""));
            }
            int bodies = Object.FindObjectsByType<Rigidbody2D>(FindObjectsInactive.Exclude, FindObjectsSortMode.None).Length;
            sb.Append("collider2d total=").Append(cols.Length).Append(" active=").Append(active)
              .Append(" layers[").Append(Top(byLayer, 8)).Append("] owners[").Append(Top(byOwner, 6)).Append("] types[").Append(Top(byType, 6)).Append("]")
              .Append(" rigidbody2d=").Append(bodies)
              .Append(" autoSync=").Append(Physics2D.autoSyncTransforms).Append(" simMode=").Append(Physics2D.simulationMode);

            var masks = Object.FindObjectsByType<SpriteMask>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            int mActive = 0; var mOwner = new Dictionary<string, int>();
            foreach (var m in masks) if (m.enabled && m.gameObject.activeInHierarchy) { mActive++; Add(mOwner, Owner(m)); }
            int interacting = 0;
            foreach (var r in Object.FindObjectsByType<SpriteRenderer>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
                if (r.enabled && r.maskInteraction != SpriteMaskInteraction.None) interacting++;
            sb.Append(" | spritemask total=").Append(masks.Length).Append(" active=").Append(mActive).Append(" owners[").Append(Top(mOwner, 4))
              .Append("] renderers_with_mask_interaction=").Append(interacting);

            var srcs = Object.FindObjectsByType<AudioSource>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            int sActive = 0, playing = 0; var sOwner = new Dictionary<string, int>();
            foreach (var s in srcs)
            {
                if (!s.enabled || !s.gameObject.activeInHierarchy) continue;
                sActive++; if (s.isPlaying) playing++;
                Add(sOwner, s.transform.root.name);
            }
            sb.Append(" | audiosource total=").Append(srcs.Length).Append(" active=").Append(sActive).Append(" playing=").Append(playing)
              .Append(" roots[").Append(Top(sOwner, 6)).Append("] listenerVol=").Append(AudioListener.volume.ToString("F3"));
            return sb.ToString();
        }
    }
}
#endif
