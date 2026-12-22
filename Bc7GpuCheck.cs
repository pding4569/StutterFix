#if AUTOTEST
using System;
using System.IO;
using UnityEngine;

namespace StutterFix
{
    // 시험 bc7gpu <png>: 우리 BC7 압축 결과를 실제 GPU 가 해독한 것과 우리 해독기(sf_bc7_decode)가 같은지 픽셀마다 비교한다.
    // 모드 1·3·4·5·6·7 의 비트 배치 확인. 대조: 압축 안 한 RGBA32 를 같은 길로 그려 읽은 것이 원본과 같아야 한다.
    internal static unsafe class Bc7GpuCheck
    {
        internal static string Run(string path)
        {
            var src = new Texture2D(2, 2, TextureFormat.RGBA32, false, true);
            if (!ImageConversion.LoadImage(src, File.ReadAllBytes(path.Trim()), false)) return "읽기 실패";
            int w = src.width, h = src.height; if (w < 4 || h < 4) return "작음";
            var raw = src.GetRawTextureData();
            // LoadImage 는 PNG 를 ARGB32 로 돌려줄 수 있다: 압축기 입력 순서(layout 1)와 대조의 채널 위치를 맞춘다
            int lay = src.format == TextureFormat.ARGB32 ? 1 : 0; var fmt = src.format;
            int bw = (w + 3) / 4, bh = (h + 3) / 4;
            var blocks = new byte[bw * bh * 16]; var dec = new byte[w * h * 4];
            // 2영역 모드(1·3·7)까지 쓰는 다시 압축 길로 (모든 모드의 비트 배치 확인)
            fixed (byte* s = raw) fixed (byte* b = blocks) fixed (byte* d = dec) { if (SfNative.Bc7PartReady) SfNative.Bc7EncodeRowsPart(s, w, h, lay, b, 0, bh); else SfNative.Bc7EncodeRowsRef(s, w, h, lay, b, 0, bh); SfNative.Bc7Decode(b, w, h, d); }
            int[] modes = new int[9]; for (int i = 0; i < blocks.Length; i += 16) { int m = 8; for (int k = 0; k < 8; k++) if ((blocks[i] >> k & 1) != 0) { m = k; break; } modes[m]++; }
            Texture2D bc;
            try { bc = new Texture2D(w, h, TextureFormat.BC7, false, true) { filterMode = FilterMode.Point }; bc.LoadRawTextureData(blocks); bc.Apply(false); }
            catch (Exception ex) { return w + "x" + h + " BC7 텍스처 만들기 실패: " + ex.Message; }
            byte[] gpu = Read(bc, w, h);
            src.filterMode = FilterMode.Point;
            byte[] ctl = Read(src, w, h);
            int bad = 0, maxd = 0, ctlBad = 0; int[] badMode = new int[9];
            for (int i = 0; i < w * h; i++)
            {
                bool pb = false; for (int c = 0; c < 4; c++) { int dd = Math.Abs(gpu[i * 4 + c] - dec[i * 4 + c]); if (dd > 0) pb = true; if (dd > maxd) maxd = dd; if (ctl[i * 4 + c] != raw[i * 4 + (lay == 1 ? (c + 1) & 3 : c)]) ctlBad++; }
                if (pb) { bad++; int x = i % w, y = i / w; int bi = ((y / 4) * bw + x / 4) * 16; int m = 8; for (int k = 0; k < 8; k++) if ((blocks[bi] >> k & 1) != 0) { m = k; break; } badMode[m]++; }
            }
            UnityEngine.Object.Destroy(src); UnityEngine.Object.Destroy(bc);
            string used = "", diffs = "";
            foreach (int m in new[] { 1, 3, 4, 5, 6, 7 }) { if (used.Length > 0) { used += " "; diffs += " "; } used += m + ":" + modes[m]; diffs += m + ":" + badMode[m]; }
            return string.Format("{0}x{1} " + fmt + " 블록 모드별 {2} | GPU 와 우리 해독이 다른 픽셀 {3} (최대 차 {4}, 모드별 {5}) | 대조(압축 안 한 그림) 다른 값 {6}",
                w, h, used, bad, maxd, diffs, ctlBad);
        }
        internal static byte[] Read(Texture tex, int w, int h)
        {
            var rt = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
            var prev = RenderTexture.active; Graphics.Blit(tex, rt); RenderTexture.active = rt;
            var t = new Texture2D(w, h, TextureFormat.RGBA32, false, true); t.ReadPixels(new Rect(0, 0, w, h), 0, 0, false); t.Apply(false);
            RenderTexture.active = prev; RenderTexture.ReleaseTemporary(rt);
            var r = t.GetRawTextureData(); UnityEngine.Object.Destroy(t); return r;
        }
    }
    // 시험 texmem: 올라와 있는 텍스처를 형식별로 개수·메모리(GetRuntimeMemorySizeLong) 합계. VRAM 이 무엇으로 차 있는지 나눠 보기
    internal static class TexMem
    {
        static double Bpp(TextureFormat f)
        {
            switch (f) { case TextureFormat.DXT1: case TextureFormat.BC4: return 0.5; case TextureFormat.DXT5: case TextureFormat.BC7: case TextureFormat.BC5: case TextureFormat.Alpha8: case TextureFormat.R8: return 1; case TextureFormat.RGBAHalf: return 8; case TextureFormat.RGBAFloat: return 16; case TextureFormat.R16: case TextureFormat.RHalf: case TextureFormat.RGB565: return 2; default: return 4; }
        }
        internal static string Run()
        {
            var by = new System.Collections.Generic.Dictionary<string, long[]>();
            long tot = 0;
            foreach (var t in Resources.FindObjectsOfTypeAll<Texture>())
            {
                long b = 0; try { b = UnityEngine.Profiling.Profiler.GetRuntimeMemorySizeLong(t); } catch { }
                if (b == 0 && t is Texture2D tq) b = (long)(tq.width * (long)tq.height * Bpp(tq.format) * (tq.mipmapCount > 1 ? 4.0 / 3 : 1));   // GPU 전용(읽기 끔) 텍스처는 프로파일러가 0
                if (t is Texture2DArray ta) b = (long)(ta.width * (long)ta.height * ta.depth * Bpp(ta.format) * (ta.mipmapCount > 1 ? 4.0 / 3 : 1));
                string k = t is Texture2D t2 ? "T2D " + t2.format + (t2.width * t2.height >= 1 << 20 ? " 큰" : "") : t is RenderTexture rt ? "RT " + rt.format : t.GetType().Name;
                long[] v; if (!by.TryGetValue(k, out v)) by[k] = v = new long[2];
                v[0]++; v[1] += b; tot += b;
            }
            var sb = new System.Text.StringBuilder("텍스처 합계 " + (tot >> 20) + "MB:");
            var keys = new System.Collections.Generic.List<string>(by.Keys); keys.Sort((a, b) => by[b][1].CompareTo(by[a][1]));
            foreach (var k in keys) if (by[k][1] >= 1 << 20) sb.Append(" | ").Append(k).Append(' ').Append(by[k][0]).Append("개 ").Append(by[k][1] >> 20).Append("MB");
            return sb.ToString();
        }
    }
    // 시험 padcheck: 4의 배수로 채운 그림을 쓰는 장식마다 스프라이트 영역이 원래 크기인지(영역·경계 크기·중심)
    internal static class PadCheck
    {
        internal static string Run()
        {
            int n = 0, bad = 0, tex = 0; var seen = new System.Collections.Generic.HashSet<int>(); string ex = "";
            foreach (var d in UnityEngine.Object.FindObjectsByType<scrVisualDecoration>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                var sr = d.spriteRenderer; if (sr == null || sr.sprite == null) continue; var sp = sr.sprite; var t = sp.texture;
                if (!ImagePrefetch.IsPadded(t)) continue;
                n++; if (seen.Add(t.GetInstanceID())) tex++;
                int lw = ImagePrefetch.RectTexW(t), lh = ImagePrefetch.RectTexH(t);
                var r = sp.rect; var bs = sp.bounds.size * sp.pixelsPerUnit; var bc = sp.bounds.center;
                bool ok = r.x == 0 && r.y == 0 && r.width == lw && r.height == lh && Mathf.Abs(bs.x - lw) < 0.01f && Mathf.Abs(bs.y - lh) < 0.01f && Mathf.Abs(bc.x) < 1e-4f && Mathf.Abs(bc.y) < 1e-4f;
                if (!ok) { bad++; if (ex.Length == 0) ex = " 예: " + t.width + "x" + t.height + " rect=" + r + " bounds=" + bs + " center=" + bc; }
            }
            return "채운 그림 장식 " + n + "개(텍스처 " + tex + "장), 어긋남 " + bad + ex;
        }
        // 맵 그림마다 스프라이트의 화면 크기(bounds)·rect·ppu·텍스처 크기와 형식을 파일로. 두 열기를 대조할 때 쓴다.
        internal static string DumpSizes(string file)
        {
            var holder = scnGame.instance != null ? scnGame.instance.imgHolder : null; if (holder == null) return "imgHolder 없음";
            var sb = new System.Text.StringBuilder(); int n = 0;
            foreach (var kv in holder.customSprites)
            {
                var cs = kv.Value; if (cs == null || cs.sprite == null || cs.texture == null) continue; var sp = cs.sprite; var b = sp.bounds;
                sb.Append(kv.Key).Append('\t').Append(b.size.x.ToString("R")).Append('\t').Append(b.size.y.ToString("R")).Append('\t').Append(b.center.x.ToString("R")).Append('\t').Append(b.center.y.ToString("R"))
                  .Append('\t').Append(sp.pixelsPerUnit.ToString("R")).Append('\t').Append(sp.rect.width).Append('\t').Append(sp.rect.height).Append('\t').Append(cs.texture.width).Append('\t').Append(cs.texture.height).Append('\t').Append(cs.texture.format).Append('\n'); n++;
            }
            System.IO.File.WriteAllText(file, sb.ToString()); return n + "개 -> " + file;
        }
    }
}
#endif
