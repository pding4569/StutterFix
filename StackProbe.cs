#if AUTOTEST
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Rendering;

namespace StutterFix
{
    // 자동 시험 전용. 같은 텍스처·같은 순서 자리의 옅은 스프라이트 묶음을 끄고, 표시용 스프라이트 한 장의
    // 그리기를 네이티브에서 가로채 합치기 셰이더로 바꾼다 (tools/vrsprobe/stackblend.inl).
    // 겹이 움직이지 않는 정지 화면 증명용이다. 위치는 켤 때 한 번만 올린다.
    internal static class StackProbe
    {
        [DllImport("vrsprobe")] private static extern unsafe void stack_upload(float* layers, int layerCount, uint* tiles, int tileCount,
            uint* indices, int indexCount, float tileSize, IntPtr sprite, int filter, int aniso, float mipBias, int flags);
        [DllImport("vrsprobe")] private static extern void stack_status(out int replaced, out int status);
        [DllImport("vrsprobe")] private static extern void stack_counts(int[] out8);

        private const int Tile = 32;
        private static readonly List<SpriteRenderer> hidden = new List<SpriteRenderer>();
        private static GameObject proxy;
        private static Texture2D marker;
        private static Material material;

        internal static string Command(string arg)
        {
            var a = arg.Split(' ');
            if (a[0] == "off") { Off(); return "끔"; }
            if (a[0] == "status") { stack_status(out int n, out int s); var o = new int[9]; stack_counts(o); return "대신 그린 횟수 " + n + ", 상태 " + s + " | 그리기 호출 " + o[0] + "/" + o[1] + "/" + o[2] + "/" + o[3] + " 중 표시 " + o[4] + "/" + o[5] + "/" + o[6] + "/" + o[7] + " 다시 걸기 " + o[8] + " (프레임 " + Time.frameCount + ")" + (proxy != null ? " 대리 보임 " + proxy.GetComponent<SpriteRenderer>().isVisible : ""); }
            Off();
            return On(int.Parse(a[1]), a.Length > 2 ? float.Parse(a[2], CultureInfo.InvariantCulture) : 0.02f);
        }

        private static unsafe string On(int flags, float below)
        {
            var groups = new Dictionary<string, List<SpriteRenderer>>();
            foreach (var r in Resources.FindObjectsOfTypeAll<SpriteRenderer>())
            {
                if (!r.gameObject.activeInHierarchy || !r.enabled || r.forceRenderingOff || !r.isVisible || r.sprite == null) continue;
                if (!(r.color.a > 0f && r.color.a < below)) continue;
                var k = r.sprite.texture.GetInstanceID() + "/" + r.sortingLayerID + "/" + r.sortingOrder + "/" + r.gameObject.layer;
                if (!groups.TryGetValue(k, out var l)) groups[k] = l = new List<SpriteRenderer>();
                l.Add(r);
            }
            List<SpriteRenderer> run = null;
            foreach (var l in groups.Values) if (run == null || l.Count > run.Count) run = l;
            if (run == null) return "묶음 없음";
            // 유니티의 동점 순서: 같은 셰이더면 재질 번호 순
            run.Sort((x, y) => x.sharedMaterial.GetInstanceID().CompareTo(y.sharedMaterial.GetInstanceID()));
            if ((flags & 4) != 0) run.Reverse();

            Camera cam = null;
            foreach (var c in Camera.allCameras)
                if (c.targetTexture != null && (c.cullingMask & (1 << run[0].gameObject.layer)) != 0 && (cam == null || c.name == "Camera")) cam = c;
            if (cam == null) return "카메라 없음";
            int w = cam.pixelWidth, h = cam.pixelHeight, tx = (w + Tile - 1) / Tile, ty = (h + Tile - 1) / Tile;

            var layers = new List<float>();
            var bins = new List<uint>[tx * ty];
            var first = run[0];
            var tex = first.sprite.texture;
            string info = "";
            for (int i = 0; i < run.Count; i++)
            {
                var r = run[i];
                var s = r.sprite;
                var v = s.vertices;
                var uv = s.uv;
                var p = new Vector2[v.Length];
                float x0 = float.MaxValue, y0 = float.MaxValue, x1 = float.MinValue, y1 = float.MinValue;
                for (int k = 0; k < v.Length; k++)
                {
                    var q = new Vector3(r.flipX ? -v[k].x : v[k].x, r.flipY ? -v[k].y : v[k].y, 0f);
                    var sp = cam.WorldToScreenPoint(r.transform.TransformPoint(q));
                    p[k] = new Vector2(sp.x, sp.y);
                    x0 = Mathf.Min(x0, sp.x); y0 = Mathf.Min(y0, sp.y); x1 = Mathf.Max(x1, sp.x); y1 = Mathf.Max(y1, sp.y);
                }
                // 화면 좌표 -> uv 아핀 변환 (정점 셋)
                var t = s.triangles;
                Vector2 a = p[t[0]], e1 = p[t[1]] - a, e2 = p[t[2]] - a, d1 = uv[t[1]] - uv[t[0]], d2 = uv[t[2]] - uv[t[0]];
                float det = e1.x * e2.y - e1.y * e2.x;
                float ux = (d1.x * e2.y - d2.x * e1.y) / det, uy = (d2.x * e1.x - d1.x * e2.x) / det;
                float vx = (d1.y * e2.y - d2.y * e1.y) / det, vy = (d2.y * e1.x - d1.y * e2.x) / det;
                float u0 = uv[t[0]].x - ux * a.x - uy * a.y, v0 = uv[t[0]].y - vx * a.x - vy * a.y;
                var color = r.color;
                var m = r.sharedMaterial;
                if (m.HasProperty("_Color")) color *= m.GetColor("_Color");
                layers.AddRange(new[] { ux, uy, u0, 0f, vx, vy, v0, 0f, color.r, color.g, color.b, color.a });
                int bx0 = Mathf.Max(0, (int)(x0 / Tile)), bx1 = Mathf.Min(tx - 1, (int)(x1 / Tile));
                int by0 = Mathf.Max(0, (int)(y0 / Tile)), by1 = Mathf.Min(ty - 1, (int)(y1 / Tile));
                for (int y = by0; y <= by1; y++)
                    for (int x = bx0; x <= bx1; x++)
                        (bins[y * tx + x] ?? (bins[y * tx + x] = new List<uint>())).Add((uint)i);
                if (i == 0)
                    info = string.Format(CultureInfo.InvariantCulture, "텍스처 {0}x{1} 밉 {2} 필터 {3} 이방성 {4} 치우침 {5}, 셰이더 {6}, 정점 {7}, 색 {8:F4}, ST {9} {10}, 반복 {11}/{12}",
                        tex.width, tex.height, tex.mipmapCount, tex.filterMode, tex.anisoLevel, tex.mipMapBias, m.shader.name, v.Length, color,
                        m.mainTextureScale, m.mainTextureOffset, m.HasProperty("RepeatX") ? m.GetFloat("RepeatX") : -1, m.HasProperty("RepeatY") ? m.GetFloat("RepeatY") : -1);
            }
            var tiles = new List<uint>();
            var indices = new List<uint>();
            for (int y = 0; y < ty; y++)
                for (int x = 0; x < tx; x++)
                {
                    var l = bins[y * tx + x];
                    if (l == null) continue;
                    tiles.Add((uint)(x * Tile)); tiles.Add((uint)(y * Tile)); tiles.Add((uint)indices.Count); tiles.Add((uint)l.Count);
                    indices.AddRange(l);
                }
            var la = layers.ToArray();
            var ta = tiles.ToArray();
            var ia = indices.ToArray();
            int aniso = QualitySettings.anisotropicFiltering == AnisotropicFiltering.ForceEnable ? Mathf.Max(9, tex.anisoLevel)
                : QualitySettings.anisotropicFiltering == AnisotropicFiltering.Enable ? tex.anisoLevel : 1;
            fixed (float* lp = la)
            fixed (uint* tp = ta)
            fixed (uint* ip = ia)
                stack_upload(lp, run.Count, tp, ta.Length / 4, ip, ia.Length, Tile, tex.GetNativeTexturePtr(), (int)tex.filterMode, aniso, tex.mipMapBias, flags & 3);

            // 표시용 스프라이트: 원본과 같은 셰이더·정렬 자리, 화면을 덮는 크기
            marker = new Texture2D(4, 4, TextureFormat.RGBA32, false) { filterMode = FilterMode.Point, name = "SF.stackmarker" };
            var px = new Color32[16];
            marker.SetPixels32(px);
            marker.Apply();
            material = new Material(first.sharedMaterial.shader) { hideFlags = HideFlags.HideAndDontSave };
            material.renderQueue = first.sharedMaterial.renderQueue;
            if (material.HasProperty("RepeatX")) { material.SetFloat("RepeatX", 1); material.SetFloat("RepeatY", 1); material.SetFloat("PixelSnap", 0); }
            proxy = new GameObject("SF.stackproxy") { hideFlags = HideFlags.HideAndDontSave, layer = first.gameObject.layer };
            var pr = proxy.AddComponent<SpriteRenderer>();
            pr.sprite = Sprite.Create(marker, new Rect(0, 0, 4, 4), new Vector2(0.5f, 0.5f), 4f);
            pr.sharedMaterial = material;
            pr.sortingLayerID = first.sortingLayerID;
            pr.sortingOrder = first.sortingOrder;
            proxy.transform.position = new Vector3(cam.transform.position.x, cam.transform.position.y, first.transform.position.z);
            float size = cam.orthographicSize * 4f * Mathf.Max(1f, cam.aspect);
            proxy.transform.localScale = new Vector3(size, size, 1f);

            var cb = new CommandBuffer();
            VrsProbe.Event(cb, 300, marker.GetNativeTexturePtr());
            Graphics.ExecuteCommandBuffer(cb);
            cb.Release();
            foreach (var r in run) { r.forceRenderingOff = true; hidden.Add(r); }
            return "겹 " + run.Count + "장, 칸 " + (ta.Length / 4) + ", 칸-겹 " + ia.Length + " (칸당 " + (ia.Length * 4f / Mathf.Max(1, ta.Length)).ToString("F0") + "), 변종 " + flags + " | " + info;
        }

        internal static void Off()
        {
            foreach (var r in hidden) if (r != null) r.forceRenderingOff = false;
            hidden.Clear();
            if (marker != null)
            {
                var cb = new CommandBuffer();
                VrsProbe.Event(cb, 301, marker.GetNativeTexturePtr());
                Graphics.ExecuteCommandBuffer(cb);
                cb.Release();
            }
            if (proxy != null) UnityEngine.Object.Destroy(proxy);
            if (material != null) UnityEngine.Object.Destroy(material);
            if (marker != null) UnityEngine.Object.Destroy(marker);
            proxy = null; material = null; marker = null;
        }
    }
}
#endif
