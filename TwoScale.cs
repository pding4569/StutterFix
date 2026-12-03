using System;
using System.Collections.Generic;
using ADOFAI;
using System.Globalization;
using System.Runtime.InteropServices;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;

namespace StutterFix
{
    // 참조가 그대로인 프레임에서는 네이티브 호출이나 할당 없이 돌아간다.
    internal static class TwoScale
    {
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern IntPtr sf_ts_event();
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern void sf_ts_config(int s, float err, float up, float time, int dilate, int probe, int mode, int force);
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern void sf_ts_status(out NativeStatus value);
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern void sf_ts_texture(IntPtr resource, float texelsPerPixel);
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern void sf_ts_prepare_texture(IntPtr resource);
        [StructLayout(LayoutKind.Sequential)]
        private struct NativeStatus
        {
            public int version, enabled, reason, mode;
            public double fullRatio, t0, t1, frameMs, enabledRatio;
            public ulong scenes, draws, missed, copies, enabledScenes, samples, transitions;
            public uint resources, cameraRefs, cooldown, highFrames;
            public double freeMB, smallMB;
            public uint smallCount, memoryBlocked;
        }
        private static readonly AccessTools.FieldRef<scrCamera, RenderTexture> rtRef = AccessTools.FieldRefAccess<scrCamera, RenderTexture>("camRT");
        private static readonly AccessTools.FieldRef<scrCamera, Camera> camRef = AccessTools.FieldRefAccess<scrCamera, Camera>("camobj");
        private static Camera camera;
        private static RenderTexture texture;
        private static CommandBuffer begin, end;
        private static IntPtr callback;
        private static IntPtr pinnedTexture;
        private static int quality = -1, mode, force = -1;
        private static int width, height;
        private static bool failed;
        internal static string Notice = "";
        private struct Picture { internal Texture2D texture; internal IntPtr pointer; internal float min; }
        private static readonly List<Picture> pictures = new List<Picture>();
        private static readonly Dictionary<Texture2D, int> pictureIndex = new Dictionary<Texture2D, int>();
        private static int decoAt;

        internal static void Install(Harmony h)
        {
            // ApplyEventsToFloors와 장식이 실제로 생긴 ResetDecorations 둘 다 준비 구간이다.
            var apply = AccessTools.Method(typeof(scnGame), "ApplyEventsToFloors", new[] { typeof(List<scrFloor>), typeof(LevelData), typeof(scrLevelMaker), typeof(List<LevelEvent>) });
            var reset = AccessTools.Method(typeof(scrDecorationManager), "ResetDecorations");
            if (apply != null) h.Patch(apply, postfix: new HarmonyMethod(typeof(TwoScale), nameof(Prepare)) { priority = Priority.Last });
            if (reset != null) h.Patch(reset, postfix: new HarmonyMethod(typeof(TwoScale), nameof(Prepare)) { priority = Priority.Last });
        }
        public static void Prepare()
        {
            pictures.Clear(); pictureIndex.Clear(); decoAt = 0;
            if (Main.Config == null || !Main.Config.TwoScale || SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D11) return;
            try
            {
                ImagePrefetch.LoadSfNativeOnly();
                if (!SfNative.TwoScaleReady) return;
                var dm = scrDecorationManager.instance;
                var all = dm != null ? dm.allDecorations : null;
                if (all == null) return;
                for (int i = 0; i < all.Count; i++)
                {
                    var raw = all[i];
                    var d = raw != null && raw.GetType() == typeof(scrVisualDecoration) ? (scrVisualDecoration)raw : null;
                    var r = d != null ? d.spriteRenderer : null;
                    var sprite = r != null ? r.sprite : null;
                    var t = sprite != null ? sprite.texture : null;
                    if (t == null || t.mipmapCount != 1 || t.width < 512 || t.height < 512 || pictureIndex.ContainsKey(t)) continue;
                    IntPtr ptr = t.GetNativeTexturePtr(); // 재생 준비에서만. 곡 중 후보가 늘면 다음 준비까지 건너뛴다.
                    if (ptr == IntPtr.Zero) continue;
                    sf_ts_prepare_texture(ptr); // 살아 있는 준비 시점에 수명 표식을 새로 붙인다.
                    pictureIndex.Add(t, pictures.Count);
                    pictures.Add(new Picture { texture = t, pointer = ptr, min = float.PositiveInfinity });
                }
            }
            catch (Exception ex) { pictures.Clear(); pictureIndex.Clear(); Lg.I("[두 배율 그리기] 작은 그림 준비 실패: " + ex.Message); }
        }
        private static void PictureTick()
        {
            if (pictures.Count == 0 || camera == null || !camera.orthographic) return;
            var dm = scrDecorationManager.instance;
            var all = dm != null ? dm.allDecorations : null;
            if (all == null || all.Count == 0) return;
            float pixels = camera.pixelHeight / (2f * camera.orthographicSize);
            if (!(pixels > 0)) return;
            // 리스트/사전의 크기 변경, 열거기 boxing, GetNativeTexturePtr는 이 길에 없다.
            for (int n = 0; n < 48 && decoAt < all.Count; n++, decoAt++)
            {
                var raw = all[decoAt];
                var d = raw != null && raw.GetType() == typeof(scrVisualDecoration) ? (scrVisualDecoration)raw : null;
                var r = d != null ? d.spriteRenderer : null;
                if (r == null || !r.enabled || !r.isVisible || r.forceRenderingOff || !r.gameObject.activeInHierarchy) continue;
                var sprite = r.sprite;
                var t = sprite != null ? sprite.texture : null;
                if (t == null || !pictureIndex.TryGetValue(t, out int index)) continue;
                var scale = r.transform.lossyScale;
                float k = Mathf.Max(Mathf.Abs(scale.x), Mathf.Abs(scale.y));
                if (!(k > 1e-6f)) continue;
                float repeat = 1f;
                var m = r.sharedMaterial;
                if (m != null && m.HasProperty(scrDecorationManager.ShaderProperty_RepeatX) && m.HasProperty(scrDecorationManager.ShaderProperty_RepeatY))
                    repeat = Mathf.Max(1f, Mathf.Min(Mathf.Abs(m.GetFloat(scrDecorationManager.ShaderProperty_RepeatX)), Mathf.Abs(m.GetFloat(scrDecorationManager.ShaderProperty_RepeatY))));
                float ratio = sprite.pixelsPerUnit * repeat / (pixels * k);
                var p = pictures[index];
                if (ratio < p.min) { p.min = ratio; pictures[index] = p; }
            }
            if (decoAt < all.Count) return;
            for (int i = 0; i < pictures.Count; i++)
            {
                var p = pictures[i];
                sf_ts_texture(p.pointer, p.texture != null && !float.IsInfinity(p.min) ? p.min : 0);
                p.min = float.PositiveInfinity; pictures[i] = p;
            }
            decoAt = 0;
        }

        internal static void Tick()
        {
            var c = Main.Config;
            if (c == null || !c.TwoScale) { pictures.Clear(); pictureIndex.Clear(); decoAt = 0; }
            bool wanted = c != null && c.TwoScale && !Resilience.SafeMode && !Resilience.Off("TwoScale") && Hitch.Playing;
            if (!wanted || HalfRender.Enabled || FrameGen.Active || c.FrameGenOutside >= 2)
            {
                if (camera != null || begin != null) Detach();
                return;
            }
            if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D11)
            {
                Notice = "Direct3D 11에서 사용할 수 있습니다.";
                if (begin != null) Detach();
                return;
            }
            if (failed) return;
            var sc = scrCamera.instance;
            var rt = sc != null ? rtRef(sc) : null;
            var cam = sc != null ? camRef(sc) : null;
            if (rt == null || cam == null || cam.targetTexture != rt)
            {
                if (begin != null) Detach();
                return;
            }
            if (camera == cam && texture == rt && quality == c.TwoScaleQuality && rt.width == width && rt.height == height) { PictureTick(); return; }
            try
            {
                Detach();
                ImagePrefetch.LoadSfNativeOnly();
                if (!SfNative.TwoScaleReady)
                {
                    Notice = "새 네이티브 파일을 쓰려면 게임을 다시 켜 주세요.";
                    failed = true;
                    return;
                }
                callback = sf_ts_event();
                if (callback == IntPtr.Zero) throw new InvalidOperationException("렌더 이벤트 없음");
                Configure(c.TwoScaleQuality);
                IntPtr ptr = rt.GetNativeTexturePtr();   // 게임이 재생 시작 때 그림을 새로 만들므로 여기서 얻는다 (곡 시작 때 한 번)
                if (ptr == IntPtr.Zero) throw new InvalidOperationException("카메라 그림 포인터 없음");
                // 게임이 같은 프레임의 LateUpdate에서 RT를 교체해도 이미 기록한 이벤트의 포인터는 유효해야 한다.
                Marshal.AddRef(ptr); pinnedTexture = ptr;
                begin = new CommandBuffer { name = "StutterFix.TwoScale.시작" };
                end = new CommandBuffer { name = "StutterFix.TwoScale.끝" };
                begin.IssuePluginEventAndData(callback, 0, ptr);
                end.IssuePluginEventAndData(callback, 1, ptr);
                camera = cam; texture = rt; width = rt.width; height = rt.height;
                cam.AddCommandBuffer(CameraEvent.BeforeForwardOpaque, begin);
                cam.AddCommandBuffer(CameraEvent.AfterForwardAlpha, end);
                Notice = "";
                PictureTick();
            }
            catch (Exception ex)
            {
                Detach(); failed = true; Notice = "두 배율 그리기 중단: " + ex.Message;
                Lg.I("[두 배율 그리기] " + Notice);
            }
        }
        private static void Configure(int q)
        {
            quality = q;
            sf_ts_config(4, (q == 1 ? 5f : 3f) / 255f, (q == 1 ? 15f : 9f) / 255f, (q == 1 ? 12f : 8f) / 255f, 1, 32, mode, force);
        }
        private static void Detach()
        {
            if (camera != null)
            {
                if (begin != null) camera.RemoveCommandBuffer(CameraEvent.BeforeForwardOpaque, begin);
                if (end != null) camera.RemoveCommandBuffer(CameraEvent.AfterForwardAlpha, end);
            }
            if (begin != null) { begin.Release(); begin = null; }
            if (end != null) { end.Release(); end = null; }
            camera = null; texture = null; quality = -1;
            if (callback != IntPtr.Zero)
            {
                var cleanup = new CommandBuffer { name = "StutterFix.TwoScale.정리" };
                try { cleanup.IssuePluginEventAndData(callback, 2, pinnedTexture); Graphics.ExecuteCommandBuffer(cleanup); pinnedTexture = IntPtr.Zero; }
                finally { cleanup.Release(); callback = IntPtr.Zero; }
            }
        }
        internal static void Shutdown() { Detach(); pictures.Clear(); pictureIndex.Clear(); decoAt = 0; failed = false; force = -1; mode = 0; Notice = ""; }
#if AUTOTEST
        internal static string Command(string arg)
        {
            var a = arg.Trim().Split(' ');
            ImagePrefetch.LoadSfNativeOnly();
            if (!SfNative.TwoScaleReady) return "네이티브 내보내기 없음. 게임을 다시 켜 주세요.";
            if (a[0] == "force" && a.Length == 2 && (a[1] == "on" || a[1] == "off" || a[1] == "auto"))
            {
                force = a[1] == "on" ? 1 : a[1] == "off" ? 0 : -1;
                Main.Config.TwoScale = true; failed = false;
                Configure(Main.Config.TwoScaleQuality); Tick();
            }
            else if (a[0] == "mode" && a.Length == 2 && int.TryParse(a[1], out int n) && n >= 0 && n <= 4)
            {
                mode = n; Configure(Main.Config.TwoScaleQuality);
            }
            else if (a[0] != "status") return "twoscale status|force on|force off|force auto|mode <0..4>";
            sf_ts_status(out var s);
            return string.Format(CultureInfo.InvariantCulture,
                "켬 {0}, 이유 {1}, 켜짐 비율 {2:P1}, T0 {3:F4}ms, T1 {4:F4}ms, 원래 해상도 칸 {5:P1}, 그리기 {6:F1}/장면, 놓침 {7}, 중간 복사 {8}, 자원 {9}, 카메라 참조 {10}, 재시도 {11}초, 작은 그림 {12}개 {13:F2}MB, 비디오 메모리 여유 {14:F1}MB (-1=확인 불가), 메모리 회복 대기 {15}",
                s.enabled, s.reason, s.enabledRatio, s.t0, s.t1, s.fullRatio, s.scenes == 0 ? 0 : (double)s.draws / s.scenes, s.missed, s.copies, s.resources, s.cameraRefs, s.cooldown, s.smallCount, s.smallMB, s.freeMB, s.memoryBlocked);
        }
#endif
    }
}
