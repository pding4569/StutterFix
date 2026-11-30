#if DEV || AUTOTEST
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using UnityEngine;
using Object = UnityEngine.Object;

namespace StutterFix
{
    // camcensus: 켜진 카메라마다 깊이·컬링 마스크·대상 텍스처·그 마스크에 걸리는 켜진 렌더러 수, 그리고
    // N 프레임 동안 onPreCull→onPostRender 메인 스레드 시간(필터 OnRenderImage 는 포함 안 됨).
    // camoff <이름>|on: 상한 측정용으로 카메라를 끈다 (화면이 달라질 수 있음, 측정 전용).
    internal static class CamCensus
    {
        static readonly Dictionary<Camera, long> start = new Dictionary<Camera, long>();
        static readonly Dictionary<string, long> total = new Dictionary<string, long>();
        static readonly Dictionary<string, int> count = new Dictionary<string, int>();
        static bool hooked;
        static int frames, endFrame;
        static readonly List<Camera> off = new List<Camera>();

        internal static string Run(string arg)
        {
            int n;
            if (!int.TryParse(arg, out n) || n <= 0) n = 300;
            var rs = Object.FindObjectsByType<Renderer>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
            var sb = new StringBuilder();
            sb.Append("renderers enabled=").Append(rs.Count(r => r.enabled)).Append(" visible=").Append(rs.Count(r => r.enabled && r.isVisible));
            foreach (var cam in Camera.allCameras.OrderBy(c => c.depth))
            {
                int mask = cam.cullingMask, inMask = 0, vis = 0;
                foreach (var r in rs) if (r.enabled && (mask & (1 << r.gameObject.layer)) != 0) { inMask++; if (r.isVisible) vis++; }
                var layers = new List<string>();
                for (int i = 0; i < 32; i++) if ((mask & (1 << i)) != 0) layers.Add(i.ToString());
                sb.Append(" | ").Append(cam.name).Append(" d=").Append(cam.depth).Append(" clear=").Append(cam.clearFlags)
                  .Append(" rt=").Append(cam.targetTexture ? cam.targetTexture.width + "x" + cam.targetTexture.height : "screen")
                  .Append(" ortho=").Append(cam.orthographic).Append(" layers=[").Append(string.Join(",", layers)).Append("]")
                  .Append(" inMask=").Append(inMask).Append(" visibleAny=").Append(vis);
            }
            if (!hooked) { Camera.onPreCull += Pre; Camera.onPostRender += Post; hooked = true; }
            start.Clear(); total.Clear(); count.Clear(); frames = 0; endFrame = Time.frameCount + n;
            return sb.ToString();
        }

        static readonly List<string> order = new List<string>();
        static int orderFrame = -1;
        static void Pre(Camera c)
        {
            start[c] = Stopwatch.GetTimestamp();
            if (orderFrame < 0) orderFrame = Time.frameCount + 5;
            if (Time.frameCount == orderFrame) order.Add(c.name + (c.enabled ? "" : "(off)"));
        }
        static void Post(Camera c)
        {
            long t0;
            if (!start.TryGetValue(c, out t0)) return;
            long d = Stopwatch.GetTimestamp() - t0;
            long v; total.TryGetValue(c.name, out v); total[c.name] = v + d;
            int k; count.TryGetValue(c.name, out k); count[c.name] = k + 1;
        }

        // AutoTest 가 매 프레임 부른다(훅이 걸려 있을 때만 일함).
        internal static string Poll()
        {
            if (!hooked || Time.frameCount < endFrame) return null;
            Camera.onPreCull -= Pre; Camera.onPostRender -= Post; hooked = false;
            var sb = new StringBuilder("[camtime] order=" + string.Join(">", order));
            order.Clear(); orderFrame = -1;
            foreach (var kv in total.OrderByDescending(kv => kv.Value))
                sb.Append(" | ").Append(kv.Key).Append(" n=").Append(count[kv.Key])
                  .Append(" avg=").Append((kv.Value * 1000.0 / Stopwatch.Frequency / count[kv.Key]).ToString("F3")).Append("ms");
            return sb.ToString();
        }

        internal static void Unhook() { if (hooked) { Camera.onPreCull -= Pre; Camera.onPostRender -= Post; hooked = false; } On(); }

        internal static string Off(string name)
        {
            if (name == "on") return On();
            int n = 0;
            foreach (var cam in Camera.allCameras) if (cam.name == name && cam.enabled) { cam.enabled = false; off.Add(cam); n++; }
            return "off " + name + " " + n;
        }

        static string On()
        {
            int n = 0;
            foreach (var c in off) if (c) { c.enabled = true; n++; }
            off.Clear();
            return "restored " + n;
        }
    }
}
#endif
