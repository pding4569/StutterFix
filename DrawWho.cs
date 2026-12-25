#if AUTOTEST
using System.Collections.Generic;
using System.Linq;
using System.Text;
using UnityEngine;

namespace StutterFix
{
    // 시험용: 화면에 보이는 렌더러를 (종류, 셰이더, 그림)별로 모아 적는다. 'drawwho 64 64' 는 그 크기의 그림을 쓰는 것만.
    // 파티클은 살아 있는 조각의 알파와 화면 크기까지 적는다(더해도 8비트에서 안 바뀌는 조각이 얼마나 되는지 보려고)
    internal static class DrawWho
    {
        // 화면을 64x40 점으로 나눠 보이는 그림 장식마다 그 점의 알파를 읽는다: 빈 점(지금도 건너뜀) / 옅어서 8비트에서 안 바뀌는 점(알파x불투명도 < 0.4) / 나머지
        private static readonly Dictionary<Texture, byte[]> alphas = new Dictionary<Texture, byte[]>();
        internal static void Faint()
        {
            var cam = Camera.main; if (cam == null) return; const int X = 64, Y = 40; double all = 0, zero = 0, faint = 0, faint8 = 0; int sprites = 0, dim = 0; var rows = new List<KeyValuePair<double, string>>();
            foreach (var r in Object.FindObjectsByType<SpriteRenderer>(FindObjectsSortMode.None))
            {
                if (!r.enabled || !r.isVisible || r.sprite == null || r.sharedMaterial == null) continue; var sp = r.sprite; var tex = sp.texture; if (tex == null) continue; sprites++; var m = r.sharedMaterial; float c = r.color.a; if (m.HasProperty("_Color")) c *= m.color.a; if (c < 1) dim++;
                if (!alphas.TryGetValue(tex, out var A)) { var rt = RenderTexture.GetTemporary(256, 256, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear); Graphics.Blit(tex, rt); var old = RenderTexture.active; RenderTexture.active = rt; var t = new Texture2D(256, 256, TextureFormat.RGBA32, false, true); t.ReadPixels(new Rect(0, 0, 256, 256), 0, 0); RenderTexture.active = old; RenderTexture.ReleaseTemporary(rt); var q = t.GetPixels32(); A = new byte[q.Length]; for (int i = 0; i < q.Length; i++) A[i] = q[i].a; alphas[tex] = A; Object.Destroy(t); }
                var tr = r.transform; Vector2 lo = sp.bounds.min, hi = sp.bounds.max; if (r.drawMode != SpriteDrawMode.Simple) { lo = -r.size / 2; hi = r.size / 2; } var tq = sp.textureRect; Vector2 u0 = new Vector2(tq.xMin / tex.width, tq.yMin / tex.height), u1 = new Vector2(tq.xMax / tex.width, tq.yMax / tex.height), st = m.mainTextureScale, so = m.mainTextureOffset;
                Vector3 o = tr.InverseTransformPoint(cam.ScreenToWorldPoint(new Vector3(0, 0, 10))), dx = tr.InverseTransformPoint(cam.ScreenToWorldPoint(new Vector3(cam.pixelWidth, 0, 10))) - o, dy = tr.InverseTransformPoint(cam.ScreenToWorldPoint(new Vector3(0, cam.pixelHeight, 10))) - o; int na = 0, nz = 0, nf = 0, nf8 = 0;
                for (int y = 0; y < Y; y++) for (int x = 0; x < X; x++)
                {
                    var l = o + dx * ((x + 0.5f) / X) + dy * ((y + 0.5f) / Y); float fx = (l.x - lo.x) / (hi.x - lo.x), fy = (l.y - lo.y) / (hi.y - lo.y); if (!(fx >= 0 && fx <= 1 && fy >= 0 && fy <= 1)) continue; if (r.flipX) fx = 1 - fx; if (r.flipY) fy = 1 - fy;
                    float u = Mathf.Repeat(Mathf.Lerp(u0.x, u1.x, fx) * st.x + so.x, 1), v = Mathf.Repeat(Mathf.Lerp(u0.y, u1.y, fy) * st.y + so.y, 1); int al = A[Mathf.Min(255, (int)(v * 256)) * 256 + Mathf.Min(255, (int)(u * 256))]; na++; if (al == 0) nz++; else if (al * c < 0.4f) nf++; if (al > 0 && al * c >= 0.4f && al * c < 1f) nf8++;
                }
                double k = 1.0 / (X * Y); all += na * k; zero += nz * k; faint += nf * k; faint8 += nf8 * k; if (nf > 0) rows.Add(new KeyValuePair<double, string>(nf * k, tex.name + " " + tex.width + "x" + tex.height + " 불투명 " + c.ToString("0.000") + " 넓이 " + (na * k).ToString("0.00") + " 빈 " + (nz * k).ToString("0.00") + " 옅음 " + (nf * k).ToString("0.00")));
            }
            Lg.I("[옅은 칸] 그림 장식 " + sprites + "개(반투명 " + dim + "), 겹친 넓이 화면 " + all.ToString("0.0") + "장 | 빈 곳 " + zero.ToString("0.0") + " | 옅어서 안 바뀜 " + faint.ToString("0.00") + " | 0.4~1 " + faint8.ToString("0.00") + " | 남는 것 " + (all - zero - faint).ToString("0.0")); foreach (var x in rows.OrderByDescending(z => z.Key).Take(5)) Lg.I("[옅은 칸]    " + x.Value);
        }

        // 보이는 스프라이트 마스크마다: 정렬 범위 안에서 마스크를 확인하는 그림이 있는지, 있으면 자리가 겹치는지. 아무도 확인하지 않는 마스크는 그려도 화면이 안 바뀐다
        internal static void Masks()
        {
            var cam = Camera.main; if (cam == null) return; var testers = new List<Renderer>(); double scr = cam.pixelWidth * (double)cam.pixelHeight;
            Rect Box(Renderer r) { var b = r.bounds; float x0 = 1e9f, y0 = 1e9f, x1 = -1e9f, y1 = -1e9f; for (int i = 0; i < 4; i++) { var q = cam.WorldToScreenPoint(new Vector3((i & 1) == 0 ? b.min.x : b.max.x, (i & 2) == 0 ? b.min.y : b.max.y, b.center.z)); x0 = Mathf.Min(x0, q.x); x1 = Mathf.Max(x1, q.x); y0 = Mathf.Min(y0, q.y); y1 = Mathf.Max(y1, q.y); } x0 = Mathf.Clamp(x0, 0, cam.pixelWidth); x1 = Mathf.Clamp(x1, 0, cam.pixelWidth); y0 = Mathf.Clamp(y0, 0, cam.pixelHeight); y1 = Mathf.Clamp(y1, 0, cam.pixelHeight); return new Rect(x0, y0, x1 - x0, y1 - y0); }
            foreach (var r in Object.FindObjectsByType<Renderer>(FindObjectsSortMode.None)) { if (!r.enabled || !r.isVisible) continue; if (r is SpriteRenderer s && s.maskInteraction != SpriteMaskInteraction.None && s.color.a > 0 && s.sprite != null) testers.Add(r); else if (r is ParticleSystemRenderer p && p.maskInteraction != SpriteMaskInteraction.None) testers.Add(r); }
            int n = 0, global = 0, noRange = 0, noTouch = 0; double area = 0, idle = 0, need = 0; var ex = new Dictionary<string, int>();
            foreach (var m in Object.FindObjectsByType<SpriteMask>(FindObjectsSortMode.None))
            {
                if (!m.enabled || !m.isVisible || m.sprite == null) continue; n++; var b = Box(m); double ar = b.width * (double)b.height / scr; area += ar; int fl = SortingLayer.GetLayerValueFromID(m.frontSortingLayerID), bl = SortingLayer.GetLayerValueFromID(m.backSortingLayerID); if (!m.isCustomRangeActive) global++; int inRange = 0; float x0 = 1e9f, y0 = 1e9f, x1 = -1e9f, y1 = -1e9f;
                foreach (var t in testers) { int l = SortingLayer.GetLayerValueFromID(t.sortingLayerID), o = t.sortingOrder; if (m.isCustomRangeActive && !((l > bl || l == bl && o >= m.backSortingOrder) && (l < fl || l == fl && o <= m.frontSortingOrder))) continue; inRange++; var q = Box(t); float a0 = Mathf.Max(q.xMin, b.xMin), a1 = Mathf.Min(q.xMax, b.xMax), c0 = Mathf.Max(q.yMin, b.yMin), c1 = Mathf.Min(q.yMax, b.yMax); if (a1 <= a0 || c1 <= c0) continue; x0 = Mathf.Min(x0, a0); x1 = Mathf.Max(x1, a1); y0 = Mathf.Min(y0, c0); y1 = Mathf.Max(y1, c1); }
                double use = x1 > x0 ? (x1 - x0) * (double)(y1 - y0) / scr : 0; need += use; if (inRange == 0) noRange++; else if (use == 0) noTouch++; if (use == 0) idle += ar; string k = m.sprite.texture.name + " 앞 " + (m.isCustomRangeActive ? SortingLayer.IDToName(m.frontSortingLayerID) + m.frontSortingOrder + "~" + SortingLayer.IDToName(m.backSortingLayerID) + m.backSortingOrder : "전체") + " 확인하는 그림 " + inRange + " 넓이 " + ar.ToString("0.00") + " 필요 " + use.ToString("0.00"); ex[k] = ex.TryGetValue(k, out int c) ? c + 1 : 1;
            }
            Lg.I("[마스크] 보이는 마스크 " + n + "개(범위 없음 " + global + "), 확인하는 그림 " + testers.Count + "개 | 범위 안에 확인하는 그림 없음 " + noRange + ", 자리가 안 겹침 " + noTouch + " | 마스크 넓이 화면 " + area.ToString("0.00") + "장, 쓸데없는 마스크 " + idle.ToString("0.00") + "장, 겹치는 네모만 " + need.ToString("0.00") + "장"); foreach (var x in ex.Take(5)) Lg.I("[마스크]    " + x.Value + "x " + x.Key);
        }

        // 엔진이 만드는 정점(BakeMesh)을 화면에 놓아 본다: 조각마다 화면과 겹치는 넓이, 겹친 곳의 그림이 전부 투명한지
        internal static void Quads(string arg)
        {
            var cam = Camera.main; if (cam == null) return; var tail = new Dictionary<Texture, Color32[]>(); int W = cam.pixelWidth, H = cam.pixelHeight; var mesh = new Mesh();
            foreach (var ps in Object.FindObjectsByType<ParticleSystem>(FindObjectsSortMode.None))
            {
                var r = ps.GetComponent<ParticleSystemRenderer>(); if (r == null || !r.enabled || !r.isVisible || ps.particleCount < 30) continue; var m = r.sharedMaterial; var tex = m != null ? m.mainTexture : null; if (tex == null) continue;
                if (!tail.TryGetValue(tex, out var px)) { var rt = RenderTexture.GetTemporary(tex.width, tex.height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear); Graphics.Blit(tex, rt); var old = RenderTexture.active; RenderTexture.active = rt; var t = new Texture2D(tex.width, tex.height, TextureFormat.RGBA32, false, true); t.ReadPixels(new Rect(0, 0, tex.width, tex.height), 0, 0); RenderTexture.active = old; RenderTexture.ReleaseTemporary(rt); px = t.GetPixels32(); tail[tex] = px; Object.Destroy(t); }
                r.BakeMesh(mesh, cam, ParticleSystemBakeMeshOptions.BakePosition | ParticleSystemBakeMeshOptions.BakeRotationAndScale); var v = mesh.vertices; var uv = mesh.uv; var col = mesh.colors32; int n = v.Length / 4, on = 0, clear = 0, full = 0; double area = 0, clearArea = 0; float big = 0, small = 1e9f; int tw = tex.width, th = tex.height; float amax = 0;
                for (int i = 0; i < n; i++)
                {
                    float x0 = 1e9f, y0 = 1e9f, x1 = -1e9f, y1 = -1e9f; var s = new Vector2[4]; for (int k = 0; k < 4; k++) { var q = cam.WorldToScreenPoint(v[i * 4 + k]); s[k] = q; x0 = Mathf.Min(x0, q.x); x1 = Mathf.Max(x1, q.x); y0 = Mathf.Min(y0, q.y); y1 = Mathf.Max(y1, q.y); }
                    float side = Vector2.Distance(s[0], s[1]); big = Mathf.Max(big, side); small = Mathf.Min(small, side); if (x1 <= 0 || y1 <= 0 || x0 >= W || y0 >= H) continue;
                    // 화면으로 자른 사각형의 네 귀퉁이를 조각 좌표로 되돌려 그림 범위를 넉넉히 구한다
                    Vector2 e1 = s[1] - s[0], e2 = s[3] - s[0]; float det = e1.x * e2.y - e1.y * e2.x; if (Mathf.Abs(det) < 1e-6f) continue; float cx0 = Mathf.Max(0, x0), cx1 = Mathf.Min(W, x1), cy0 = Mathf.Max(0, y0), cy1 = Mathf.Min(H, y1); float a0 = 1e9f, a1 = -1e9f, b0 = 1e9f, b1 = -1e9f;
                    for (int k = 0; k < 4; k++) { var c = new Vector2(k == 0 || k == 3 ? cx0 : cx1, k < 2 ? cy0 : cy1) - s[0]; float a = (c.x * e2.y - c.y * e2.x) / det, b = (e1.x * c.y - e1.y * c.x) / det; a0 = Mathf.Min(a0, a); a1 = Mathf.Max(a1, a); b0 = Mathf.Min(b0, b); b1 = Mathf.Max(b1, b); }
                    a0 = Mathf.Clamp01(a0); a1 = Mathf.Clamp01(a1); b0 = Mathf.Clamp01(b0); b1 = Mathf.Clamp01(b1); if (a1 <= a0 || b1 <= b0) continue; on++; double ar = (a1 - a0) * (b1 - b0) * (double)Mathf.Abs(det); area += ar; if (a1 - a0 > 0.999f && b1 - b0 > 0.999f) full++;
                    Vector2 u0 = uv[i * 4], ue = uv[i * 4 + 1] - u0, uf = uv[i * 4 + 3] - u0; float ux0 = 1e9f, ux1 = -1e9f, uy0 = 1e9f, uy1 = -1e9f; foreach (var pq in new[] { new Vector2(a0, b0), new Vector2(a1, b0), new Vector2(a0, b1), new Vector2(a1, b1) }) { var u = u0 + ue * pq.x + uf * pq.y; ux0 = Mathf.Min(ux0, u.x); ux1 = Mathf.Max(ux1, u.x); uy0 = Mathf.Min(uy0, u.y); uy1 = Mathf.Max(uy1, u.y); }
                    bool zero = true; for (int ty = Mathf.FloorToInt(uy0 * th - 0.51f); ty <= Mathf.FloorToInt(uy1 * th + 0.51f) && zero; ty++) for (int tx = Mathf.FloorToInt(ux0 * tw - 0.51f); tx <= Mathf.FloorToInt(ux1 * tw + 0.51f); tx++) { var c = px[Mathf.Clamp(ty, 0, th - 1) * tw + Mathf.Clamp(tx, 0, tw - 1)]; if (c.r != 0 || c.g != 0 || c.b != 0 || c.a != 0) { zero = false; break; } }
                    if (zero) { clear++; clearArea += ar; } amax = Mathf.Max(amax, col.Length > i * 4 ? col[i * 4].a : 0);
                }
                var tr = ps.transform; string path = tr.name; for (int i = 0; i < 3 && tr.parent != null; i++) { tr = tr.parent; path = tr.name + "/" + path; } double scr = W * (double)H; int blank = 0; foreach (var c in px) if (c.r == 0 && c.g == 0 && c.b == 0 && c.a == 0) blank++;
                Lg.I("[파티클 조각] " + path + " | 조각 " + n + ", 한 변 " + small.ToString("0") + "~" + big.ToString("0") + "px, 화면에 걸침 " + on + " (온전히 " + full + "), 겹친 넓이 화면 " + (area / scr).ToString("0.00") + "장 | 그중 그림이 빈 조각 " + clear + "개 " + (clearArea / scr).ToString("0.00") + "장 | 최대 알파 " + amax + " | 그림의 빈 칸 " + (100 * blank / px.Length) + "% | 최대 크기 " + r.maxParticleSize + " 확대 " + ps.main.scalingMode + " 배율 " + ps.transform.lossyScale.x.ToString("0.0") + " 정렬 " + r.sortingLayerName + "/" + r.sortingOrder + " 재질 줄 " + m.renderQueue + " 레이어 " + ps.gameObject.layer);
            }
            Object.Destroy(mesh);
        }

        internal static void Run(string arg)
        {
            if ((arg ?? "").Trim() == "quads") { Quads(arg); return; }
            if ((arg ?? "").Trim() == "faint") { Faint(); Masks(); return; }
            var a = (arg ?? "").Split(' '); int w = 0, h = 0; if (a.Length >= 2) { int.TryParse(a[0], out w); int.TryParse(a[1], out h); }
            var cam = Camera.main; var n = new Dictionary<string, int>(); var first = new Dictionary<string, Renderer>();
            foreach (var r in Object.FindObjectsByType<Renderer>(FindObjectsSortMode.None))
            {
                if (!r.enabled || !r.isVisible) continue; var m = r.sharedMaterial; Texture t = m != null && m.HasProperty("_MainTex") ? m.mainTexture : null; if (r is SpriteRenderer sr && sr.sprite != null) t = sr.sprite.texture;
                if (w > 0 && (t == null || t.width != w || t.height != h)) continue;
                string k = r.GetType().Name + " | " + (m != null ? m.shader.name : "재질 없음") + " | " + (t != null ? t.GetType().Name + " " + t.name + " " + t.width + "x" + t.height + " " + t.graphicsFormat : "그림 없음"); n[k] = n.TryGetValue(k, out int c) ? c + 1 : 1; if (!first.ContainsKey(k)) first[k] = r;
            }
            foreach (var p in n.OrderByDescending(x => x.Value).Take(w > 0 ? 40 : 25)) { var tr = first[p.Key].transform; string path = tr.name; for (int i = 0; i < 4 && tr.parent != null; i++) { tr = tr.parent; path = tr.name + "/" + path; } Lg.I("[그리는 것] " + p.Value + "개 " + p.Key + " | 예: " + path); }
            if (cam == null) return; float px = cam.pixelHeight / (2f * cam.orthographicSize);
            foreach (var ps in Object.FindObjectsByType<ParticleSystem>(FindObjectsSortMode.None))
            {
                var r = ps.GetComponent<ParticleSystemRenderer>(); if (r == null || !r.enabled || !r.isVisible || ps.particleCount < 30) continue; var q = new ParticleSystem.Particle[ps.particleCount]; int c = ps.GetParticles(q); var hist = new int[9]; double area = 0, dead = 0, half = 0; float big = 0; var m = r.sharedMaterial; var tex = m != null ? m.mainTexture : null;
                for (int i = 0; i < c; i++) { Color32 col = q[i].GetCurrentColor(ps); float s = q[i].GetCurrentSize(ps) * px * ps.transform.lossyScale.x; double ar = s * (double)s; area += ar; big = Mathf.Max(big, s); float top = Mathf.Max(col.r, Mathf.Max(col.g, col.b)) * (col.a / 255f); if (top < 0.5f) dead += ar; if (top < 8f) half += ar; hist[Mathf.Min(8, col.a / 32)]++; }
                var tint = m != null && m.HasProperty("_TintColor") ? m.GetColor("_TintColor").ToString() : "-"; var tr = ps.transform; string path = tr.name; for (int i = 0; i < 3 && tr.parent != null; i++) { tr = tr.parent; path = tr.name + "/" + path; }
                Lg.I("[파티클] " + path + " | " + c + "개, 셰이더 " + (m != null ? m.shader.name : "?") + " 그림 " + (tex != null ? tex.name + " " + tex.width + "x" + tex.height + " " + tex.graphicsFormat : "?") + " 색조 " + tint + " | 넓이 화면 " + (area / (cam.pixelWidth * (double)cam.pixelHeight)).ToString("0.00") + "장, 가장 큰 " + big.ToString("0") + "px, 색x알파<0.5: " + (100 * dead / System.Math.Max(1, area)).ToString("0") + "%, <8: " + (100 * half / System.Math.Max(1, area)).ToString("0") + "% | 알파 분포(32칸) " + string.Join(" ", hist) + " | 정렬 " + r.sortMode + " 모양 " + r.renderMode + " 공간 " + ps.main.simulationSpace);
            }
        }
    }
}
#endif
