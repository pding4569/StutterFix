#if AUTOTEST
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;

namespace StutterFix
{
    // 진단: 곡 동안 보이는 스프라이트마다 "화면 픽셀 / 텍셀" 최댓값을 텍스처별로 기록한다.
    // 이미지를 실제로 필요한 해상도만큼만 올리면 VRAM 이 얼마나 드는지(보이는 크기 기반 이미지 해상도) 가늠하는 용도.
    // texneed begin [간격 프레임=4] / texneed dump : 모드 폴더 texneed.csv
    internal sealed class TexNeed : MonoBehaviour
    {
        sealed class Row { internal Texture T; internal string Name; internal int W, H; internal long Bytes; internal float MaxRatio; internal int Frames; internal float FirstSong = -1, MaxAt; }
        static TexNeed inst; static int every = 4;
        readonly Dictionary<int, Row> rows = new Dictionary<int, Row>();
        readonly List<SpriteRenderer> buf = new List<SpriteRenderer>();
        int frames; float lastScan = -1; SpriteRenderer[] all = new SpriteRenderer[0];
        internal static string Command(string arg)
        {
            var a = (arg ?? "").Trim().Split(' ');
            if (a[0] == "begin")
            {
                if (a.Length > 1) every = Math.Max(1, int.Parse(a[1]));
                if (inst == null) { var go = new GameObject("SF TexNeed") { hideFlags = HideFlags.HideAndDontSave }; DontDestroyOnLoad(go); inst = go.AddComponent<TexNeed>(); }
                inst.rows.Clear(); inst.frames = 0; return "begin every=" + every;
            }
            if (a[0] == "dump") return inst == null ? "not running" : inst.Dump();
            throw new ArgumentException("texneed begin [every] | dump");
        }
        void LateUpdate()
        {
            if (!Hitch.Playing || (Time.frameCount % every) != 0) return;
            var cam = GpuSplit.FindMain(); if (!cam || !cam.orthographic) return;
            // 렌더러 목록은 2초마다 다시 모은다(장식은 곡 중 거의 새로 생기지 않는다)
            if (Time.unscaledTime - lastScan > 2f) { all = FindObjectsByType<SpriteRenderer>(FindObjectsInactive.Exclude, FindObjectsSortMode.None); lastScan = Time.unscaledTime; }
            frames++;
            float pxPerUnit = cam.pixelHeight / (2f * cam.orthographicSize);
            var c = scrConductor.instance; float song = c != null ? (float)c.songposition_minusi : 0f;
            for (int i = 0; i < all.Length; i++)
            {
                var r = all[i]; if (!r || !r.enabled || !r.isVisible) continue;
                if (((cam.cullingMask >> r.gameObject.layer) & 1) == 0) continue;
                var s = r.sprite; if (!s) continue; var t = s.texture; if (!t) continue;
                if (r.color.a <= 0f) continue;
                var rect = s.rect; if (rect.width < 1 || rect.height < 1) continue;
                // 스프라이트 한 변의 월드 길이 = rect/PPU * 축 크기(회전은 무시: 각 축 크기로)
                var ls = r.transform.lossyScale;
                float sw = Mathf.Abs(rect.width / s.pixelsPerUnit * ls.x) * pxPerUnit, sh = Mathf.Abs(rect.height / s.pixelsPerUnit * ls.y) * pxPerUnit;
                if (r.drawMode != SpriteDrawMode.Simple) { var sz = r.size; sw = Mathf.Abs(sz.x * ls.x) * pxPerUnit; sh = Mathf.Abs(sz.y * ls.y) * pxPerUnit; }
                float ratio = Math.Max(sw / rect.width, sh / rect.height);
                int id = t.GetInstanceID(); Row row;
                if (!rows.TryGetValue(id, out row))
                {
                    rows[id] = row = new Row { T = t, Name = t.name, W = t.width, H = t.height, FirstSong = song };
                    try { row.Bytes = UnityEngine.Profiling.Profiler.GetRuntimeMemorySizeLong(t); } catch { }
                }
                row.Frames++;
                if (ratio > row.MaxRatio) { row.MaxRatio = ratio; row.MaxAt = song; }
            }
        }
        string Dump()
        {
            var sb = new StringBuilder("name,w,h,bytes,maxRatio,maxAt,firstSong,frames,screenH\n");
            int H = Screen.height;
            foreach (var r in rows.Values) sb.Append('"').Append(r.Name.Replace("\"", "'")).Append("\",").Append(r.W).Append(',').Append(r.H).Append(',').Append(r.Bytes).Append(',').Append(r.MaxRatio.ToString("R")).Append(',').Append(r.MaxAt.ToString("F2")).Append(',').Append(r.FirstSong.ToString("F2")).Append(',').Append(r.Frames).Append(',').Append(H).Append('\n');
            string p = Path.Combine(Main.Entry.Path, "texneed.csv"); File.WriteAllText(p, sb.ToString());
            return "dump textures=" + rows.Count + " scans=" + frames + " -> " + p;
        }
    }
}
#endif
