#if AUTOTEST
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;

namespace StutterFix
{
    // 자동 시험 전용. 두 배율 그리기 시제품 (tools/vrsprobe/twores.inl): 장면을 원래 해상도와 1/S 축소본에 같이 그리고,
    // 축소본을 늘려도 구분되지 않는 8x8 칸은 원래 해상도에서 계층 깊이로 통째로 버린다.
    internal static class TwoResProbe
    {
        [DllImport("vrsprobe")] private static extern void two_set(int s, float tErr, float tUp, float tTime, int dilate, int probe, int mode);
        [DllImport("vrsprobe")] private static extern void two_status(int[] o);
        [DllImport("vrsprobe")] private static extern void two_msaa_set(int on, int samples, int restore);
        [DllImport("vrsprobe")] private static extern void two_msaa_status(int[] o, out double ms);
        private static bool msaa;
        private static bool loaded;

        [DllImport("vrsprobe")] private static extern void two_filter(int f, float strong);
        [DllImport("vrsprobe")] private static extern void call_stat(int scenes);
        [DllImport("vrsprobe")] private static extern void two_small(int on);
        [DllImport("vrsprobe")] private static extern void two_ratio(IntPtr tex, float ratio);
        [DllImport("vrsprobe")] private static extern int two_small_status(out double mb);
        [DllImport("vrsprobe")] private static extern void two_song(double t);
        [DllImport("vrsprobe", CharSet = CharSet.Ansi)] private static extern int two_verify(string path);

        private static readonly List<KeyValuePair<Camera, CommandBuffer[]>> cams = new List<KeyValuePair<Camera, CommandBuffer[]>>();
        private static readonly AccessTools.FieldRef<scrCamera, RenderTexture> camRTRef =
            AccessTools.FieldRefAccess<scrCamera, RenderTexture>("camRT");
        private static IntPtr tex;

        // two on <배율 2|4> <오차> <축소본 굴곡> <시간 변화> [둘레=1] [다시 확인 주기=16] [모드 0 보통, 1 칠해 보기, 2 모두 원래, 3 모두 축소본, 4 확인] | verify [파일] | off | count | status
        internal static string Command(string arg)
        {
            var a = arg.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (a.Length == 0) throw new InvalidOperationException("two msaa on [4] [0|1]|off|status");
            if (a[0] == "msaa") return Msaa(a);
            if (a[0] == "off") { Detach(); return "끔"; }
            if (a[0] == "count") { var cb = new CommandBuffer(); VrsProbe.Event(cb, 403, tex); Graphics.ExecuteCommandBuffer(cb); cb.Release(); return "세기"; }
            if (a[0] == "status")
            {
                var o = new int[9]; two_status(o);
                int made = two_small_status(out double mb);
                return "작은 그림 " + made + "장 " + mb.ToString("F0") + "MB, " + string.Format(CultureInfo.InvariantCulture, "상태 {0}, 장면 {1}, 그리기 {2}/장면, 중간 복사 {3}, 다시 걸기 {4}, 다른 대상 {5}, 놓침 {6}, 원래 해상도 칸 {7:P1}",
                    o[0], o[1], o[2] / Mathf.Max(1, o[1]), o[3], o[4], o[5], o[8], o[7] / Mathf.Max(1f, o[6] + o[7]));
            }
            if (a[0] == "calls")   // 본 카메라 장면의 D3D11 호출 세기 -> E:/StutterFixWork/vrsprobe/callstat.txt
            {
                Detach();
                tex = camRTRef(scrCamera.instance).GetNativeTexturePtr();
                var w = new CommandBuffer(); VrsProbe.Event(w, 999, tex); w.Release();
                foreach (var c in Camera.allCameras) if (c.targetTexture == camRTRef(scrCamera.instance) && c.name == "Camera")
                {
                    var b = new CommandBuffer(); var e = new CommandBuffer(); VrsProbe.Event(b, 410, tex); VrsProbe.Event(e, 411, tex);
                    c.AddCommandBuffer(CameraEvent.BeforeForwardOpaque, b); c.AddCommandBuffer(CameraEvent.AfterForwardAlpha, e);
                    cams.Add(new KeyValuePair<Camera, CommandBuffer[]>(c, new[] { b, e }));
                }
                call_stat(20); return "호출 세기";
            }
            if (a[0] == "filter") { var w = new CommandBuffer(); VrsProbe.Event(w, 999, camRTRef(scrCamera.instance).GetNativeTexturePtr()); w.Release(); two_filter(int.Parse(a[1]), a.Length > 2 ? float.Parse(a[2], CultureInfo.InvariantCulture) : 1f); return "늘리기 " + a[1]; }
            if (a[0] == "small") return Small(a[1] == "on");
            if (a[0] == "verify")
            {
                string path = arg.Length > 6 ? arg.Substring(6).Trim().Trim('"') : "";
                if (msaa || path.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                {
                    if (path.Length == 0) throw new InvalidOperationException("two verify <화면.png>");
                    path = Path.GetFullPath(path);
                    if (!path.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) path += ".png";
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    ScreenCapture.CaptureScreenshot(path);
                    return "현재 프레임 끝 화면 저장 예약 " + path;
                }
                return "확인 기록 " + (path.Length > 0 ? path : "끝") + ", 앞 기록에서 놓친 프레임 " + two_verify(path);
            }
            if (a[0] != "on") throw new InvalidOperationException("two on|off|count|status");
            Detach();
            var sc = scrCamera.instance;
            var rt = sc != null ? camRTRef(sc) : null;
            if (rt == null) throw new InvalidOperationException("camRT 없음");
            tex = rt.GetNativeTexturePtr();
            float F(int i) => float.Parse(a[i], CultureInfo.InvariantCulture) / 255f;
            int N(int i, int d) => a.Length > i ? int.Parse(a[i]) : d;
            var warm = new CommandBuffer(); VrsProbe.Event(warm, 999, tex); warm.Release();   // DLL 불러오기
            loaded = true;
            two_set(N(1, 4), F(2), F(3), F(4), N(5, 1), N(6, 16), N(7, 0));
            var names = new List<string>();
            foreach (var c in Camera.allCameras)
            {
                if (c.targetTexture != rt) continue;
                bool main = c.name == "Camera";
                var b = new CommandBuffer { name = "SF.two.begin" }; var e = new CommandBuffer { name = "SF.two.end" };
                VrsProbe.Event(b, main ? 400 : 404, tex);
                VrsProbe.Event(e, main ? 401 : 402, tex);
                c.AddCommandBuffer(CameraEvent.BeforeForwardOpaque, b);
                c.AddCommandBuffer(CameraEvent.AfterForwardAlpha, e);
                cams.Add(new KeyValuePair<Camera, CommandBuffer[]>(c, new[] { b, e }));
                names.Add(c.name + "(깊이 " + c.depth + " 지우기 " + c.clearFlags + " 가까움 " + c.nearClipPlane + " z " + c.transform.position.z + " rect " + c.rect + ")");
            }
            Camera.onPreRender += Song;
            return arg + " 카메라 " + string.Join(", ", names);
        }

        // The scene latch finishes an in-flight camera even if the main thread requests off.
        private static string Msaa(string[] a)
        {
            if (a.Length < 2) throw new InvalidOperationException("two msaa on [4] [0|1]|off|status");
            if (a[1] == "off") { Detach(); return "MSAA 끔"; }
            if (a[1] == "status")
            {
                if (!loaded) return "MSAA 아직 안 켬";
                var o = new int[7]; two_msaa_status(o, out double gpu);
                return string.Format(CultureInfo.InvariantCulture,
                    "MSAA 켜짐 {0}, 상태 {1}, 누적 장면 {2}, 가로챈 그리기 {3}, GrabPass {4}, 놓침 {5}, 마지막 카메라 구간 GPU {6:F4}ms, 유효 timestamp {7}",
                    o[0], o[1], o[2], o[3], o[4], o[5], gpu, o[6]);
            }
            if (a[1] != "on" || a.Length > 4) throw new InvalidOperationException("two msaa on [4] [0|1]|off|status");
            int samples = a.Length > 2 ? int.Parse(a[2], CultureInfo.InvariantCulture) : 4;
            int restore = a.Length > 3 ? int.Parse(a[3], CultureInfo.InvariantCulture) : 0;
            if (samples != 4 || restore < 0 || restore > 1) throw new InvalidOperationException("샘플은 4, 되돌리기는 0 또는 1");
            var sc = scrCamera.instance;
            var rt = sc != null ? camRTRef(sc) : null;
            if (rt == null) throw new InvalidOperationException("camRT 없음");
            Camera camera = null;
            foreach (var c in Camera.allCameras) if (c.name == "Camera" && c.targetTexture == rt) { camera = c; break; }
            if (camera == null) throw new InvalidOperationException("camRT 본 카메라 없음");
            Detach(); tex = rt.GetNativeTexturePtr();
            var warm = new CommandBuffer(); VrsProbe.Event(warm, 999, tex); warm.Release(); loaded = true;
            var b = new CommandBuffer { name = "SF.msaa.begin" }; var e = new CommandBuffer { name = "SF.msaa.end" };
            VrsProbe.Event(b, 400, tex); VrsProbe.Event(e, 401, tex);
            two_msaa_set(1, samples, restore); msaa = true;
            camera.AddCommandBuffer(CameraEvent.BeforeForwardOpaque, b); camera.AddCommandBuffer(CameraEvent.AfterForwardAlpha, e);
            cams.Add(new KeyValuePair<Camera, CommandBuffer[]>(camera, new[] { b, e }));
            return "MSAA 반해상도 4x, 되돌리기 " + restore + ", 카메라 " + camera.name;
        }

        // 축소본에서 쓸 작은 그림: 화면에서 화소당 텍셀이 0.6 이상인 그림만 (크게 늘린 그림은 원본이 이미 싸고, 줄이면 흐려진다)
        private static string Small(bool on)
        {
            if (!on) { two_small(0); return "작은 그림 끔"; }
            var warm = new CommandBuffer(); VrsProbe.Event(warm, 999, camRTRef(scrCamera.instance).GetNativeTexturePtr()); warm.Release();
            var cam = scrCamera.instance.GetComponent<Camera>() ?? Camera.main;
            float px = cam.pixelHeight / (2f * cam.orthographicSize);
            var min = new Dictionary<Texture2D, float>();
            foreach (var r in Resources.FindObjectsOfTypeAll<SpriteRenderer>())
            {
                if (r.sprite == null || r.sprite.texture == null || !r.gameObject.scene.IsValid()) continue;
                var s = r.transform.lossyScale; float k = Mathf.Max(Mathf.Abs(s.x), Mathf.Abs(s.y)); if (k < 1e-5f) continue;
                float rep = 1f; var m = r.sharedMaterial; if (m != null && m.HasProperty("RepeatX")) rep = Mathf.Max(1f, Mathf.Min(Mathf.Abs(m.GetFloat("RepeatX")), Mathf.Abs(m.GetFloat("RepeatY"))));
                float ratio = r.sprite.pixelsPerUnit * rep / (px * k);
                var t = r.sprite.texture;
                if (!min.TryGetValue(t, out float old) || ratio < old) min[t] = ratio;
            }
            int used = 0;
            foreach (var kv in min) { if (kv.Key.mipmapCount != 1 || kv.Key.width < 256 || kv.Key.height < 256) continue; two_ratio(kv.Key.GetNativeTexturePtr(), kv.Value); if (kv.Value >= 0.6f) used++; }
            two_small(1);
            return "작은 그림 켬: 그림 " + min.Count + " 중 후보 " + used + ", 화소/단위 " + px.ToString("F1");
        }

        private static void Song(Camera c)
        {
            if (cams.Count > 0 && cams[0].Key == c && scrConductor.instance != null) two_song(scrConductor.instance.songposition_minusi);
        }

        internal static void Detach()
        {
            bool wasMsaa = msaa;
            if (loaded) two_msaa_set(0, 4, 0);
            msaa = false;
            Camera.onPreRender -= Song;
            foreach (var kv in cams)
            {
                if (kv.Key != null) { kv.Key.RemoveCommandBuffer(CameraEvent.BeforeForwardOpaque, kv.Value[0]); kv.Key.RemoveCommandBuffer(CameraEvent.AfterForwardAlpha, kv.Value[1]); }
                kv.Value[0].Release(); kv.Value[1].Release();
            }
            cams.Clear();
            if (wasMsaa)
            {
                var cleanup = new CommandBuffer { name = "SF.msaa.cleanup" };
                VrsProbe.Event(cleanup, 401, tex); Graphics.ExecuteCommandBuffer(cleanup); cleanup.Release();
            }
        }
    }
}
#endif
