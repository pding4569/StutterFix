#if DEV || AUTOTEST
using System;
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
            finally { UnityEngine.Object.DestroyImmediate(go); rt.Release(); UnityEngine.Object.Destroy(rt); }
        }
        internal static void Copy(string id, RenderTexture s, RenderTexture d) { Calls.Append(id); Graphics.Blit(s, d); }
    }
    internal sealed class FilterOrderA : MonoBehaviour { private void OnRenderImage(RenderTexture s, RenderTexture d) => FilterOrderProbe.Copy("A", s, d); }
    internal sealed class FilterOrderB : MonoBehaviour { private void OnRenderImage(RenderTexture s, RenderTexture d) => FilterOrderProbe.Copy("B", s, d); }
    internal sealed class FilterOrderC : MonoBehaviour { private void OnRenderImage(RenderTexture s, RenderTexture d) => FilterOrderProbe.Copy("C", s, d); }

    // 자동 시험용: 다음 한 번의 필터 호출에서 들어온 그림과 나간 그림, 설정값을 파일로 남긴다(계산을 줄일 여지를 바깥에서 재기 위해). 맵 그림이라 저장소에 올리지 않는다.
    // 자동 시험용: 필터마다 나간 그림의 지문을 프레임별로 적는다. filterhash <프레임 수> <간격>, 읽기는 filterhash read
    internal static class FilterHash
    {
        private static HarmonyLib.Harmony harmony; private static readonly System.Collections.Generic.HashSet<System.Type> hooked = new System.Collections.Generic.HashSet<System.Type>(); private static int left, gap, start; private static readonly System.Collections.Generic.SortedDictionary<long, string> rows = new System.Collections.Generic.SortedDictionary<long, string>(); private static int step, last = -1;
        internal static string Run(string arg)
        {
            if (arg == "read") { left = 0; var sb = new StringBuilder(); lock (rows) { long f = -1; foreach (var r in rows) { if (r.Key / 1000 != f) { f = r.Key / 1000; sb.Append("\n[지문] ").Append(f).Append(':'); } sb.Append(' ').Append(r.Value); } rows.Clear(); } return sb.ToString(); }
            var a = arg.Split(' '); var game = scrCamera.instance; if (!game) return "카메라 없음"; if (harmony == null) harmony = new HarmonyLib.Harmony("StutterFix.FilterHash");
            foreach (var cam in new[] { game.camobj, game.BGcam, game.Bgcamstatic }) if (cam) foreach (var m in cam.GetComponents<MonoBehaviour>()) if (m && hooked.Add(m.GetType())) { var d = HarmonyLib.AccessTools.DeclaredMethod(m.GetType(), "OnRenderImage"); if (d != null) harmony.Hook(d, new HarmonyLib.HarmonyMethod(typeof(FilterHash), nameof(Before)), new HarmonyLib.HarmonyMethod(typeof(FilterHash), nameof(After))); }
            left = int.Parse(a[0]); gap = int.Parse(a[1]); start = Time.frameCount + 2; return "켬 " + hooked.Count;
        }
        private static bool Now() { int f = Time.frameCount; if (left <= 0 || f < start || (f - start) % gap != 0 || (f - start) / gap >= left) return false; if (f != last) { last = f; step = 0; } return true; }
        private static void Take(RenderTexture r, string name)
        {
            long key = Time.frameCount * 1000L + step++;
            if (!r) { lock (rows) rows[key] = name + "=화면"; return; }
            UnityEngine.Rendering.AsyncGPUReadback.Request(r, 0, q => { string v = "실패"; if (!q.hasError) { var d = q.GetData<ulong>(); ulong h = 14695981039346656037UL; for (int i = 0; i < d.Length; i++) h = (h ^ d[i]) * 1099511628211UL; v = (h >> 40).ToString("X6"); } lock (rows) rows[key] = name + "=" + v; });
        }
        private static void Before(RenderTexture __0) { if (Now() && step == 0) Take(__0, "입력"); }
        private static void After(MonoBehaviour __instance, RenderTexture __1) { if (Now()) Take(__1, __instance.GetType().Name.Replace("CameraFilterPack_", "")); }
    }
    internal static class FilterDump
    {
        private static HarmonyLib.Harmony harmony; private static string file, state = "대기"; private static RenderTexture input; private const string Dir = "E:/StutterFixWork/filterdump/";
        internal static string Run(string arg)
        {
            if (arg == "") return state; var a = arg.Split(' '); var t = TypeNames.Find(a[0]); if (t == null) return "형식 없음 " + a[0]; Stop(); file = Dir + a[1]; state = "기다림 " + a[0]; harmony = new HarmonyLib.Harmony("StutterFix.FilterDump");
            harmony.Hook(HarmonyLib.AccessTools.DeclaredMethod(t, "OnRenderImage"), new HarmonyLib.HarmonyMethod(typeof(FilterDump), nameof(Before)), new HarmonyLib.HarmonyMethod(typeof(FilterDump), nameof(After))); return state;
        }
        private static void Stop() { harmony?.UnpatchAll("StutterFix.FilterDump"); harmony = null; file = null; }
        private static void Before(RenderTexture __0) { if (file == null || input) return; input = RenderTexture.GetTemporary(__0.descriptor); Graphics.CopyTexture(__0, input); }
        private static void After(MonoBehaviour __instance, RenderTexture __0, RenderTexture __1)
        {
            if (file == null || !input) return; string f = file; file = null; Save(input, f + "-in.bin"); if (__1) Save(__1, f + "-out.bin"); RenderTexture.ReleaseTemporary(input); input = null;
            var sb = new StringBuilder(__instance.GetType().Name + " " + __0.width + "x" + __0.height + " " + __0.format + " " + __0.filterMode + " " + __0.wrapMode + "\n"); foreach (var v in __instance.GetType().GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)) if (v.FieldType.IsPrimitive || v.FieldType == typeof(Vector2)) sb.Append(v.Name).Append('=').Append(v.FieldType == typeof(float) ? ((float)v.GetValue(__instance)).ToString("R") : v.GetValue(__instance)).Append('\n');
            System.IO.File.WriteAllText(f + "-info.txt", sb.ToString()); state = "저장 " + f;
        }
        private static void Save(RenderTexture r, string path)
        {
            var was = RenderTexture.active; var t = new Texture2D(r.width, r.height, TextureFormat.RGBA32, false, true); RenderTexture.active = r; t.ReadPixels(new Rect(0, 0, r.width, r.height), 0, 0, false); RenderTexture.active = was; System.IO.File.WriteAllBytes(path, t.GetRawTextureData()); UnityEngine.Object.Destroy(t);
        }
    }

    // 자동 시험용: 한 프레임에 켜진 필터마다 들어온 그림과 나간 그림을 견줘, 화면을 (거의) 안 바꾸는 필터와 그때 설정값을 적는다. 쉬게 할 규칙을 찾는 데 쓴다.
    internal static class FilterSame
    {
        private static HarmonyLib.Harmony harmony; private static readonly System.Collections.Generic.HashSet<System.Type> hooked = new System.Collections.Generic.HashSet<System.Type>(); private static bool armed; private static StringBuilder log; private static int count; private static RenderTexture input; private static Texture2D a, b;
        internal static string Run(string arg)
        {
            if (arg == "read") { armed = false; string r = log == null ? "-" : count + "개" + log; log = null; return r; }
            var game = scrCamera.instance; if (!game) return "카메라 없음"; if (harmony == null) harmony = new HarmonyLib.Harmony("StutterFix.FilterSame");
            foreach (var cam in new[] { game.camobj, game.BGcam, game.Bgcamstatic }) if (cam) foreach (var m in cam.GetComponents<MonoBehaviour>()) if (m && m.enabled && hooked.Add(m.GetType())) { var d = HarmonyLib.AccessTools.DeclaredMethod(m.GetType(), "OnRenderImage"); if (d != null) harmony.Hook(d, new HarmonyLib.HarmonyMethod(typeof(FilterSame), nameof(Before)), new HarmonyLib.HarmonyMethod(typeof(FilterSame), nameof(After))); }
            log = new StringBuilder(); count = 0; armed = true; return "켬 " + hooked.Count;
        }
        private static void Before(RenderTexture __0) { if (!armed || input) return; input = RenderTexture.GetTemporary(__0.descriptor); Graphics.CopyTexture(__0, input); }
        private static void After(MonoBehaviour __instance, RenderTexture __0, RenderTexture __1)
        {
            if (!armed || !input) return; count++; int w = __0.width, h = __0.height; string name = __instance.GetType().Name.Replace("CameraFilterPack", "");
            if (__1 && __1.width == w && __1.height == h && __1.format == __0.format)
            {
                Take(input, ref a); Take(__1, ref b); var x = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(a.GetRawTextureData<byte>().AsReadOnlySpan()); var y = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(b.GetRawTextureData<byte>().AsReadOnlySpan()); int bad = 0, rgb = 0; if (!x.SequenceEqual(y)) for (int i = 0; i < x.Length; i++) if (x[i] != y[i]) { bad++; if (((x[i] ^ y[i]) & 0xffffff) != 0) rgb++; }
                if (bad * 200L < x.Length || rgb * 200L < x.Length) { log.Append(" | ").Append(name).Append(" 다름 ").Append(bad).Append(" 색 ").Append(rgb).Append(":"); foreach (var v in __instance.GetType().GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public)) if (v.FieldType.IsPrimitive || v.FieldType == typeof(Vector2)) log.Append(' ').Append(v.Name).Append('=').Append(v.FieldType == typeof(float) ? ((float)v.GetValue(__instance)).ToString("R") : v.GetValue(__instance)); } else log.Append(" | ").Append(name);
            }
            else log.Append(" | ").Append(name).Append(__1 ? " 크기 다름" : " 화면으로");
            RenderTexture.ReleaseTemporary(input); input = null;
        }
        private static void Take(RenderTexture r, ref Texture2D t)
        {
            if (!t || t.width != r.width || t.height != r.height) t = new Texture2D(r.width, r.height, TextureFormat.RGBA32, false, true); var was = RenderTexture.active; RenderTexture.active = r; t.ReadPixels(new Rect(0, 0, r.width, r.height), 0, 0, false); RenderTexture.active = was;
        }
    }
}
#endif
