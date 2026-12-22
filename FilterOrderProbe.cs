#if DEV || AUTOTEST
using System.Text;
using UnityEngine;

namespace StutterFix
{
    // 자동 시험용: 카메라 필터를 껐다 켰을 때 유니티가 부르는 차례가 바뀌는지, 그리기 바로 앞에서 끄고 켠 것이 그 그리기에 바로 먹는지 본다.
    internal static class FilterOrderProbe
    {
        internal static StringBuilder Calls = new StringBuilder(); internal static System.Action PreCull;
        internal static string Run()
        {
            var go = new GameObject("StutterFix.FilterOrder"); var rt = new RenderTexture(64, 64, 24); var outText = new StringBuilder();
            try
            {
                var cam = go.AddComponent<Camera>(); cam.enabled = false; cam.cullingMask = 0; cam.targetTexture = rt;
                var a = go.AddComponent<FilterOrderA>(); var b = go.AddComponent<FilterOrderB>(); var c = go.AddComponent<FilterOrderC>();
                void Step(string name) { Calls.Clear(); cam.Render(); outText.Append(name).Append('=').Append(Calls).Append(' '); }
                Step("처음"); a.enabled = false; Step("A끔"); a.enabled = true; Step("A다시켬"); b.enabled = false; b.enabled = true; Step("B껐다켬"); c.enabled = false; a.enabled = false; c.enabled = true; a.enabled = true; Step("C,A순서로켬");
                Camera.CameraCallback hook = x => { if (x == cam) PreCull?.Invoke(); }; Camera.onPreCull += hook;
                try { PreCull = () => b.enabled = false; Step("그리기직전B끔"); PreCull = () => b.enabled = true; Step("그리기직전B켬"); PreCull = () => a.enabled = b.enabled = c.enabled = false; Step("직전모두끔"); PreCull = () => a.enabled = b.enabled = c.enabled = true; Step("직전모두켬"); }
                finally { Camera.onPreCull -= hook; PreCull = null; }
                return outText.ToString();
            }
            finally { Object.DestroyImmediate(go); rt.Release(); Object.Destroy(rt); }
        }
        internal static void Copy(string id, RenderTexture s, RenderTexture d) { Calls.Append(id); Graphics.Blit(s, d); }
    }
    internal sealed class FilterOrderA : MonoBehaviour { private void OnRenderImage(RenderTexture s, RenderTexture d) => FilterOrderProbe.Copy("A", s, d); }
    internal sealed class FilterOrderB : MonoBehaviour { private void OnRenderImage(RenderTexture s, RenderTexture d) => FilterOrderProbe.Copy("B", s, d); }
    internal sealed class FilterOrderC : MonoBehaviour { private void OnRenderImage(RenderTexture s, RenderTexture d) => FilterOrderProbe.Copy("C", s, d); }
}
#endif
