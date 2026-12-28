using System;
using System.Runtime.InteropServices;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;

namespace StutterFix
{
    // 움직임 흐림(필터 MotionBlur) 줄이기. 게임의 CameraMotionBlur 는 마지막 단계에서 화면 픽셀마다 깊이 그림을 11번 읽는데,
    // 이 게임의 장면은 거의 깊이를 쓰지 않아 깊이 그림이 지운 그대로인 때가 많다. 그때 깊이 항은 정확히 1 이라 읽지 않아도 결과가 같다.
    // 네이티브(blurlean.cpp)가 그 프레임의 깊이 그림에 정말 아무것도 안 그려졌는지 세고, 맞을 때만 깊이를 읽지 않는 셰이더로 바꿔 그린다.
    // 여기서는 언제 세고 언제 바꿀지만 렌더 순서에 끼워 넣는다. 필터가 꺼져 있으면 카메라에 아무것도 달지 않는다.
    internal static class BlurLean
    {
        internal const string Id = "StutterFix.BlurLean";
        [DllImport("sfnative")] private static extern IntPtr sf_blur_event(); [DllImport("sfnative")] private static extern IntPtr sf_blur_plain_event(); private static IntPtr plain;
        [DllImport("sfnative")] private static extern void sf_blur_status(out Status s);
        [DllImport("sfnative")] private static extern void sf_blur_twin(int on);
        [StructLayout(LayoutKind.Sequential)] private struct Status { public ulong DepthPasses, EmptyPasses, Seen, Swapped, NotEmpty, TwinChecked, TwinBad, TwinPixels; public uint TwinMax, Learned, Bytes, Format; }

        internal static bool Enabled; private static bool failed, learned, patched; private static float nextTry;
        private static Type type; private static AccessTools.FieldRef<object, int> kind;
        private static CommandBuffer depthBegin, depthEnd, sceneBegin, blurBegin, blurEnd; private static Camera camera; private static int lastFrame;

        // 곡 밖에서 한 번: 게임 셰이더로 작은 그림에 그려 네이티브가 그 셰이더를 기억하게 하고 필터 함수에 붙는다
        internal static void Tick()
        {
            var c = Main.Config; Enabled = c != null && c.BlurLean && !Resilience.SafeMode && !Resilience.Off("BlurLean");
            if (camera is object && (!Enabled || !camera || Time.frameCount - lastFrame > 120)) Detach();
            if (!Enabled || learned || failed || Hitch.Playing || Time.realtimeSinceStartup < nextTry || !SfNative.BlurReady) return;
            nextTry = Time.realtimeSinceStartup + 2f; var cam = scrCamera.instance; if (!cam) return;
            try
            {
                if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D11) { failed = true; return; }
                type = type ?? TypeNames.Find("UnityStandardAssets.ImageEffects.CameraMotionBlur"); var draw = type == null ? null : AccessTools.Method(type, "OnRenderImage"); if (draw == null) { failed = true; return; }
                var comp = cam.GetComponent(type) ?? cam.GetComponentInChildren(type, true); if (!comp) return;
                var shader = AccessTools.Field(type, "shader").GetValue(comp) as Shader; if (!shader || !shader.isSupported) return;
                IntPtr call = sf_blur_event(); if (call == IntPtr.Zero) { failed = true; return; }
                Learn(shader, call); plain = sf_blur_plain_event(); depthBegin = One(call, 1); depthEnd = One(call, 2); sceneBegin = One(call, 3); blurBegin = One(call, 4); blurEnd = One(call, 5);
                if (!patched) { kind = AccessTools.FieldRefAccess<object, int>(AccessTools.Field(type, "filterType")); new Harmony(Id).Hook(draw, prefix: new HarmonyMethod(typeof(BlurLean), nameof(Before)), finalizer: new HarmonyMethod(typeof(BlurLean), nameof(After))); patched = true; }
                learned = true; Lg.I("[움직임 흐림] 준비됨");
            }
            catch (Exception e) { failed = true; Lg.I("[움직임 흐림] 준비 실패로 끔: " + e.Message); }
        }
        private static CommandBuffer One(IntPtr call, int id) { var cb = new CommandBuffer { name = "StutterFix.BlurLean" }; cb.IssuePluginEventAndData(call, id, IntPtr.Zero); return cb; }
        private static void Learn(Shader shader, IntPtr call)
        {
            var rt = RenderTexture.GetTemporary(8, 8, 0); var mesh = new Mesh { vertices = new[] { new Vector3(0, 0), new Vector3(1, 0), new Vector3(0, 1) }, uv = new Vector2[3], triangles = new[] { 0, 1, 2 } }; var m = new Material(shader); var cb = new CommandBuffer { name = "StutterFix.BlurLean.셰이더" };
            try { rt.Create(); cb.SetRenderTarget(rt); cb.DrawMesh(mesh, Matrix4x4.identity, m, 0, 4); cb.IssuePluginEventAndData(call, 0, rt.GetNativeTexturePtr()); Graphics.ExecuteCommandBuffer(cb); }
            finally { cb.Release(); UnityEngine.Object.Destroy(m); UnityEngine.Object.Destroy(mesh); RenderTexture.ReleaseTemporary(rt); }
        }
        private static void Before(MonoBehaviour __instance, out bool __state)
        {
            __state = false; if (!Enabled || !learned) return; lastFrame = Time.frameCount;
            try { if (!(camera is object)) { Attach(__instance.GetComponent<Camera>()); return; } if (kind(__instance) != 2 || camera.gameObject != __instance.gameObject) return; Graphics.ExecuteCommandBuffer(blurBegin); __state = true; }
            catch (Exception e) { failed = true; learned = false; Lg.I("[움직임 흐림] 끔: " + e.Message); }
        }
        private static void After(bool __state) { if (__state) Graphics.ExecuteCommandBuffer(blurEnd); }
        private static void Attach(Camera c) { if (!c) return; camera = c; c.AddCommandBuffer(CameraEvent.AfterDepthTexture, depthEnd); c.AddCommandBuffer(CameraEvent.BeforeForwardOpaque, sceneBegin); Camera.onPreRender += PreRender; }
        internal static int Buffers(Camera c) { return camera is object && ReferenceEquals(c, camera) ? 2 : 0; }   // 이 카메라에 우리가 달아 둔 명령 버퍼 수(깊이 그림이 없어도 된다: 본 장면 시작에서 정리한다)
        private static void PreRender(Camera c) { if (!ReferenceEquals(c, camera)) return; if (Own.Lean && plain != IntPtr.Zero) GL.IssuePluginEvent(plain, 1); else Graphics.ExecuteCommandBuffer(depthBegin); }
        private static void Detach()
        {
            if (camera) { camera.RemoveCommandBuffer(CameraEvent.AfterDepthTexture, depthEnd); camera.RemoveCommandBuffer(CameraEvent.BeforeForwardOpaque, sceneBegin); }
            camera = null; Camera.onPreRender -= PreRender;
        }
        internal static void Shutdown()
        {
            Enabled = false; Detach(); if (!learned && !patched) return; learned = patched = false;   // 패치는 Main.Unload 의 HarmonyIds 로 풀린다
            var cb = One(sf_blur_event(), 6); Graphics.ExecuteCommandBuffer(cb); cb.Release(); foreach (var x in new[] { depthBegin, depthEnd, sceneBegin, blurBegin, blurEnd }) x?.Release();
        }
        internal static string State()
        {
            if (!learned) return "준비 안 됨" + (failed ? " (실패)" : ""); sf_blur_status(out var s);
            return "켬 " + Enabled + " 달림 " + (camera is object) + " | 깊이 그림 " + s.DepthPasses + "번 중 빈 것 " + s.EmptyPasses + " | 마지막 단계 " + s.Seen + " 바꿈 " + s.Swapped + " 비어 있지 않음 " + s.NotEmpty + " | 대조 " + s.TwinChecked + " 다름 " + s.TwinBad + " 픽셀 " + s.TwinPixels + " 최대 " + s.TwinMax + " 형식 " + s.Format;
        }
        internal static string Command(string a) { if (a == "twin") sf_blur_twin(1); else if (a == "twin off") sf_blur_twin(0); else if (a == "on" || a == "off") Main.Config.BlurLean = a == "on"; return State(); }
    }
}
