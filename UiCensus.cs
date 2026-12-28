#if DEV || AUTOTEST
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEngine;
using UnityEngine.UI;

namespace StutterFix
{
    // 진단(자동 시험 uicensus): 지금 켜져 있어 매 프레임 비용을 내는 UI 를 센다. 아무것도 바꾸지 않는다.
    internal static class UiCensus
    {
        private static string PathOf(Transform t)
        {
            var names = new List<string>();
            for (; t; t = t.parent) names.Add(t.name);
            names.Reverse();
            return names.Count <= 5 ? string.Join("/", names) : string.Join("/", names.Take(2)) + "/../" + string.Join("/", names.Skip(names.Count - 3));
        }
        private static float GroupAlpha(Transform t)
        {
            float a = 1f;
            for (; t; t = t.parent) { var g = t.GetComponent<CanvasGroup>(); if (g && g.enabled) { a *= g.alpha; if (g.ignoreParentGroups) break; } }
            return a;
        }
        private static int Count(object o, string field)
        {
            var f = o.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic);
            var v = f?.GetValue(o); if (v == null) return -1;
            var p = v.GetType().GetProperty("Count"); return p == null ? -1 : (int)p.GetValue(v);
        }
        private static bool OnScreen(RectTransform r, Canvas c)
        {
            if (!r) return true;
            var w = new Vector3[4]; r.GetWorldCorners(w);
            var cam = c && c.renderMode != RenderMode.ScreenSpaceOverlay ? c.worldCamera : null;
            float x0 = float.MaxValue, y0 = x0, x1 = float.MinValue, y1 = x1;
            foreach (var p in w) { var s = RectTransformUtility.WorldToScreenPoint(cam, p); x0 = Mathf.Min(x0, s.x); x1 = Mathf.Max(x1, s.x); y0 = Mathf.Min(y0, s.y); y1 = Mathf.Max(y1, s.y); }
            return x1 > 0 && y1 > 0 && x0 < Screen.width && y0 < Screen.height;
        }
        // 마스크 대상마다 지금 자르기 상태(잘림, 범위, 유효)를 모아 해시: 쉬기 켬/끔 뒤 상태가 같은지 비교
        private static void Panel()
        {
            var f0 = typeof(RectMask2D).GetField("m_MaskableTargets", BindingFlags.Instance | BindingFlags.NonPublic);
            var f1 = typeof(RectMask2D).GetField("m_LastClipRectCanvasSpace", BindingFlags.Instance | BindingFlags.NonPublic);
            var rows = new List<string>(); int culled = 0;
            foreach (var m in UnityEngine.Object.FindObjectsByType<RectMask2D>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
            {
                var last = (Rect)f1.GetValue(m);
                foreach (MaskableGraphic g in (IEnumerable)f0.GetValue(m))
                {
                    if (!g) continue; var r = g.canvasRenderer; if (r.cull) culled++;
                    rows.Add(PathOf(m.transform) + "|" + m.transform.position.ToString("R") + "|" + g.name + "|" + last.ToString("R") + "|" + r.cull + "|" + r.hasRectClipping + "|" + r.absoluteDepth);
                }
            }
            rows.Sort(StringComparer.Ordinal); ulong h = 14695981039346656037UL;
            foreach (var s in rows) foreach (char ch in s) h = (h ^ ch) * 1099511628211UL;
            Lg.I("[uicensus] 자르기 상태 대상 " + rows.Count + " 잘림 " + culled + " 해시 " + h.ToString("X16") + " | 쉰 횟수 " + UiMaskRest.Skipped);
        }
        private static readonly Dictionary<string, int> seen = new Dictionary<string, int>(); private static int seenFrames;
        private static HarmonyLib.Harmony hook;
        private static void Made(Graphic __instance) { var i = __instance as Image; string k = "만듦 " + __instance.GetType().Name + " " + PathOf(__instance.transform) + (i ? " " + i.type + " " + (i.sprite ? i.sprite.name : "-") + " " + i.rectTransform.rect.size.ToString("F0") : ""); if (i && i.type == Image.Type.Sliced) k = k.Substring(0, k.LastIndexOf(" (")); seen.TryGetValue(k, out int n); seen[k] = n + 1; }
        private static void Dirty()
        {
            seenFrames++; const BindingFlags F = BindingFlags.Instance | BindingFlags.NonPublic;
            foreach (var name in new[] { "m_LayoutRebuildQueue", "m_GraphicRebuildQueue" })
            {
                var q = typeof(CanvasUpdateRegistry).GetField(name, F).GetValue(CanvasUpdateRegistry.instance); var l = (IEnumerable)q.GetType().GetField("m_List", F).GetValue(q);
                foreach (var x in l)
                {
                    if (!(x is ICanvasElement e) || !e.transform) continue; string k = name[2] + " " + x.GetType().Name + " " + PathOf(e.transform);
                    if (x is Graphic g) { k += " 꼭짓점 " + typeof(Graphic).GetField("m_VertsDirty", F).GetValue(g) + " 재질 " + typeof(Graphic).GetField("m_MaterialDirty", F).GetValue(g); if (g is Image i) k += " " + i.type + " " + (i.sprite ? i.sprite.name : "-"); }
                    seen.TryGetValue(k, out int n); seen[k] = n + 1;
                }
            }
        }
        internal static void Log(string tag)
        {
            if (tag == "panel") { Panel(); return; }
            if (tag == "dirty") { Canvas.preWillRenderCanvases -= Dirty; Canvas.preWillRenderCanvases += Dirty; seen.Clear(); seenFrames = 0; hook = new HarmonyLib.Harmony("StutterFix.uicensus"); hook.Patch(HarmonyLib.AccessTools.Method(typeof(Graphic), "DoMeshGeneration"), prefix: new HarmonyLib.HarmonyMethod(typeof(UiCensus), nameof(Made))); return; }
            if (tag == "dirtyend")
            {
                Canvas.preWillRenderCanvases -= Dirty; hook?.UnpatchAll("StutterFix.uicensus"); Lg.I("[uicensus] 다시 만든 그림: 프레임 " + seenFrames);
                foreach (var k in seen.OrderByDescending(x => x.Value).Take(24)) Lg.I("[uicensus]   " + ((float)k.Value / Math.Max(1, seenFrames)).ToString("F2") + "/프레임 " + k.Key);
                return;
            }
            Lg.I("[uicensus] " + tag + " 편집기 " + ADOBase.isLevelEditor + " 재생 " + Hitch.Playing);
            foreach (var m in UnityEngine.Object.FindObjectsByType<RectMask2D>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
            {
                var c = m.GetComponentInParent<Canvas>();
                Lg.I("[uicensus] 마스크 " + PathOf(m.transform) + " 켬 " + m.isActiveAndEnabled + " 캔버스 켬 " + (c && c.isActiveAndEnabled) + " 화면 안 " + OnScreen(m.rectTransform, c)
                    + " 투명도 " + GroupAlpha(m.transform).ToString("F2") + " 대상 " + Count(m, "m_MaskableTargets") + "+" + Count(m, "m_ClipTargets"));
            }
            foreach (var c in UnityEngine.Object.FindObjectsByType<Canvas>(FindObjectsInactive.Exclude, FindObjectsSortMode.None).Where(x => x.enabled))
            {
                var rs = c.GetComponentsInChildren<CanvasRenderer>(false);
                if (rs.Length == 0) continue;
                Lg.I("[uicensus] 캔버스 " + PathOf(c.transform) + " 루트 " + c.isRootCanvas + " " + c.renderMode + " 그림 " + rs.Length + " (잘림 " + rs.Count(r => r.cull) + ", 투명 " + rs.Count(r => r.GetInheritedAlpha() * r.GetAlpha() <= 0f)
                    + ") 묶음 투명도 " + GroupAlpha(c.transform).ToString("F2") + " 화면 안 " + OnScreen(c.transform as RectTransform, c));
            }
            foreach (var r in UnityEngine.Object.FindObjectsByType<GraphicRaycaster>(FindObjectsInactive.Exclude, FindObjectsSortMode.None).Where(x => x.isActiveAndEnabled))
            {
                var c = r.GetComponent<Canvas>(); IList<Graphic> g = c ? GraphicRegistry.GetRaycastableGraphicsForCanvas(c) : null;
                Lg.I("[uicensus] 마우스 검사 " + PathOf(r.transform) + " 대상 " + (g == null ? 0 : g.Count));
            }
            var gui = UnityEngine.Object.FindObjectsByType<MonoBehaviour>(FindObjectsInactive.Exclude, FindObjectsSortMode.None).Where(b => b && b.isActiveAndEnabled)
                .GroupBy(b => b.GetType()).Where(k => HasOnGui(k.Key)).Select(k => k.Key.FullName + " x" + k.Count());
            Lg.I("[uicensus] OnGUI: " + string.Join(", ", gui));
        }
        private static bool HasOnGui(Type t)
        {
            for (; t != null && t != typeof(MonoBehaviour); t = t.BaseType)
                if (t.GetMethod("OnGUI", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly) != null) return true;
            return false;
        }
    }
}
#endif
