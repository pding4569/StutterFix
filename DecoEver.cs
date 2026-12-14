#if DEV || AUTOTEST
using System;
using System.Text;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    // (자동 시험 decoever begin [간격=6] / end) 곡 동안 한 번이라도 그려질 수 있었던(켜짐·알파>0) 장식과 화면에 실제로 보인(isVisible) 장식 수.
    // "필요할 때 만들기"로 맵 열기의 장식 만들기를 줄일 수 있는지 상한 조사. 읽기만 한다. 성능 판에서는 끈다.
    internal static class DecoEver
    {
        private static bool[] drawable = new bool[0], onScreen = new bool[0];
        private static bool active; private static int gap = 6, frame = -1, samples;
        private static float firstSong, lastSong;
        private static readonly AccessTools.FieldRef<scrDecoration, Color> colRef = AccessTools.FieldRefAccess<scrDecoration, Color>("rendererColor");
        internal static string Begin(string arg)
        {
            Stop(); int g; gap = int.TryParse((arg ?? "").Trim(), out g) && g >= 1 ? g : 6;
            int n = scrDecorationManager.instance?.allDecorations?.Count ?? 0;
            drawable = new bool[n]; onScreen = new bool[n]; samples = 0;
            firstSong = Song(); lastSong = firstSong; active = true; Camera.onPreRender += Capture;
            return "시작 장식 " + n + "개, 간격 " + gap;
        }
        private static float Song() { return scrConductor.instance == null ? float.NaN : (float)scrConductor.instance.songposition_minusi; }
        internal static void Stop() { active = false; Camera.onPreRender -= Capture; }
        private static void Capture(Camera c)
        {
            if (!active || c == null || scrCamera.instance == null || c != scrCamera.instance.camobj) return;
            if (frame == Time.frameCount || Time.frameCount % gap != 0) return;
            frame = Time.frameCount;
            var list = scrDecorationManager.instance?.allDecorations; if (list == null) return;
            int n = Math.Min(list.Count, drawable.Length);
            for (int i = 0; i < n; i++)
            {
                var d = list[i]; if (d == null) continue;
                if (d is scrVisualDecoration v)
                {
                    var sr = v.spriteRenderer;
                    if (sr == null || !sr.enabled || sr.sprite == null || !v.gameObject.activeInHierarchy || colRef(v).a <= 0f) continue;
                    drawable[i] = true; if (sr.isVisible) onScreen[i] = true;
                }
                else if (d.gameObject.activeInHierarchy) { drawable[i] = true; onScreen[i] = true; }
            }
            samples++; lastSong = Song();
        }
        internal static string End()
        {
            Stop();
            var list = scrDecorationManager.instance?.allDecorations; if (list == null) return "관리자 없음";
            int n = Math.Min(list.Count, drawable.Length), vis = 0, d = 0, o = 0, visNever = 0, tagged = 0, masks = 0;
            for (int i = 0; i < n; i++)
            {
                bool isVisual = list[i] is scrVisualDecoration; if (isVisual) vis++;
                if (drawable[i]) d++; if (onScreen[i]) o++;
                if (isVisual && !drawable[i])
                {
                    visNever++;
                    var tags = list[i].tags; if (tags != null && tags.Count > 0) tagged++;
                    var v = (scrVisualDecoration)list[i]; if (v.GetComponentInChildren<SpriteMask>(true) is SpriteMask m && m.enabled) masks++;
                }
            }
            var sb = new StringBuilder();
            sb.Append("표본 ").Append(samples).Append("번 (곡 ").Append(firstSong.ToString("F1")).Append("~").Append(lastSong.ToString("F1")).Append("초) | 장식 ").Append(n)
              .Append(" (이미지 ").Append(vis).Append(") | 한 번이라도 그릴 수 있었음 ").Append(d).Append(" | 화면에 보임 ").Append(o)
              .Append(" | 이미지 장식 중 곡 내내 안 보임 ").Append(visNever).Append(" (그중 태그 있음 ").Append(tagged).Append(", 마스크 켜짐 ").Append(masks).Append(")");
            return sb.ToString();
        }
    }
}
#endif
