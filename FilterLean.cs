using System;
using System.Runtime.InteropServices;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;

namespace StutterFix
{
    // 무거운 화면 필터를 같은 결과로 더 적게 계산한다(네이티브 blurlean.cpp 의 filters). 게임 필터가 도는 동안에만 끼어들어
    // 그 필터의 픽셀 셰이더 하나를 바꿔 그린다. 새 셰이더는 원본과 바이트까지 같은 것만 넣는다(tools/supercheck, 게임 안 쌍둥이 대조).
    // SuperComputer: 원본은 픽셀마다 난수 90개를 sin/cos 로 구하지만 화면 전체가 쓰는 난수는 610개뿐이라 표 하나로 대신한다. 0.69 -> 0.16~0.25ms(2560x1600)
    // BlurHole: 가운데 구멍은 한 번만 읽고, 간격이 정수면 25번 읽기를 세로·가로 두 단계로 나눈다. 반올림이 갈릴 수 있는 픽셀만 원본 식으로 다시 센다. 0.30 -> 0.13~0.15ms
    internal static class FilterLean
    {
        internal const string Id = "StutterFix.FilterLean";
        [DllImport("sfnative")] private static extern IntPtr sf_blur_event();
        [DllImport("sfnative")] private static extern void sf_blur_twin(int on);
        [DllImport("sfnative")] private static extern void sf_filter_status(int k, out Status s);
        [StructLayout(LayoutKind.Sequential)] private struct Status { public ulong Seen, Swapped, TwinChecked, TwinBad, TwinPixels; public uint TwinMax, Learned, Begun, Hooked, Draws, Other, Two, Rule; }
        private static readonly string[][] Filters = { new[] { "CameraFilterPack_AAA_SuperComputer", "CameraFilterPack/AAA_Super_Computer" }, new[] { "CameraFilterPack_Blur_BlurHole", "CameraFilterPack/BlurHole" } };   // 네이티브 번호 차례: 형식, 셰이더

        internal static bool Enabled; private static bool failed, ready; private static float nextTry; private static CommandBuffer end; private static readonly CommandBuffer[] begin = new CommandBuffer[Filters.Length]; private static CommandBuffer beginTwo; private static AccessTools.FieldRef<object, float> holeSize; private static bool midUsed; private static int hole = 2;   // 시험용: BlurHole 0 원본, 1 한 단계만, 2 두 단계까지

        // 곡 밖에서 한 번: 작은 그림에 게임 셰이더로 그려 네이티브가 기억하게 하고 필터 함수에 붙는다
        internal static void Tick()
        {
            var c = Main.Config; Enabled = c != null && c.FilterLean && !Resilience.SafeMode && !Resilience.Off("FilterLean");
            if (ready && Enabled && !Hitch.Playing && Time.realtimeSinceStartup >= nextTry) { nextTry = Time.realtimeSinceStartup + 2f; for (int k = 0; k < Filters.Length; k++) { sf_filter_status(k, out var s); if (s.Other == other[k]) continue; other[k] = s.Other; var sh = Shader.Find(Filters[k][1]); if (sh) Learn(sh, sf_blur_event(), k); } }   // 게임이 셰이더를 내렸다 다시 올렸으면 새 것을 기억한다
            if (midUsed && !Hitch.Playing) { midUsed = false; var cb = One(sf_blur_event(), 9); Graphics.ExecuteCommandBuffer(cb); cb.Release(); }   // 두 단계의 중간 그림(화면 크기, 16MB)은 곡이 끝나면 돌려준다
            if (!Enabled || ready || failed || Hitch.Playing || Time.realtimeSinceStartup < nextTry || !SfNative.BlurReady) return;
            nextTry = Time.realtimeSinceStartup + 2f; if (!scrCamera.instance) return;
            try
            {
                if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D11 || !SystemInfo.supportsComputeShaders) { failed = true; return; }
                IntPtr call = sf_blur_event(); if (call == IntPtr.Zero) { failed = true; return; } end = One(call, 7); var h = new Harmony(Id); int n = 0;
                for (int k = 0; k < Filters.Length; k++)
                {
                    var type = TypeNames.Find(Filters[k][0]); var draw = type == null ? null : AccessTools.DeclaredMethod(type, "OnRenderImage"); var shader = Shader.Find(Filters[k][1]); if (draw == null || !shader || !shader.isSupported) continue;
                    if (k == 1) { holeSize = AccessTools.FieldRefAccess<float>(type, "Size"); beginTwo = One(call, 301); } Learn(shader, call, k); begin[k] = One(call, 200 + k); h.Hook(draw, prefix: new HarmonyMethod(typeof(FilterLean), "Before" + k), finalizer: new HarmonyMethod(typeof(FilterLean), nameof(After))); n++;
                }
                ready = true; Lg.I("[필터 줄이기] 준비됨 " + n + "개");
            }
            catch (Exception e) { failed = true; Lg.I("[필터 줄이기] 준비 실패로 끔: " + e.Message); }
        }
        private static CommandBuffer One(IntPtr call, int id) { var cb = new CommandBuffer { name = "StutterFix.FilterLean" }; cb.IssuePluginEventAndData(call, id, IntPtr.Zero); return cb; }
        private static void Learn(Shader shader, IntPtr call, int k)
        {
            var rt = RenderTexture.GetTemporary(8, 8, 0); var mesh = new Mesh { vertices = new[] { new Vector3(0, 0), new Vector3(1, 0), new Vector3(0, 1) }, uv = new Vector2[3], triangles = new[] { 0, 1, 2 } }; if (held[k]) UnityEngine.Object.Destroy(held[k]); var m = held[k] = new Material(shader) { hideFlags = HideFlags.HideAndDontSave }; var cb = new CommandBuffer { name = "StutterFix.FilterLean.셰이더" };
            try { rt.Create(); cb.SetRenderTarget(rt); cb.DrawMesh(mesh, Matrix4x4.identity, m, 0, 0); cb.IssuePluginEventAndData(call, 100 + k, rt.GetNativeTexturePtr()); Graphics.ExecuteCommandBuffer(cb); }
            finally { cb.Release(); UnityEngine.Object.Destroy(mesh); RenderTexture.ReleaseTemporary(rt); }
        }
        private static readonly Material[] held = new Material[Filters.Length]; private static readonly uint[] other = new uint[Filters.Length];   // 재질을 들고 있어야 유니티가 안 쓰는 셰이더로 보고 내리지 않는다
        internal static long Calls; private static bool Begin(int k) { Calls++; if (!Enabled || !ready || begin[k] == null) return false; Graphics.ExecuteCommandBuffer(begin[k]); return true; }
        private static void Before0(out bool __state) => __state = Begin(0);
        // 간격이 정수이고 그림이 화면과 같은 크기면 25자리가 모두 텍셀 한가운데라 두 단계로 나눠도 된다. 나머지 조건(8비트, 가장자리, 섞기)은 네이티브가 그리기 직전에 본다
        private static void Before1(object __instance, RenderTexture sourceTexture, RenderTexture destTexture, out bool __state)
        {
            __state = false; Calls++; if (!Enabled || !ready || begin[1] == null || hole == 0) return; bool two = false;
            if (hole == 2 && sourceTexture && destTexture && holeSize != null) { float s = holeSize(__instance); two = s >= 0 && s <= 64 && s == (int)s && sourceTexture.width == Screen.width && sourceTexture.height == Screen.height; }
            if (two) midUsed = true; Graphics.ExecuteCommandBuffer(two ? beginTwo : begin[1]); __state = true;
        }
        private static void After(bool __state) { if (__state) Graphics.ExecuteCommandBuffer(end); }
        internal static void Shutdown()
        {
            Enabled = false; if (end == null) return; ready = false;   // 패치는 Main.Unload 의 HarmonyIds 로 풀린다
            var cb = One(sf_blur_event(), 8); Graphics.ExecuteCommandBuffer(cb); cb.Release(); end.Release(); end = null; for (int k = 0; k < held.Length; k++) if (held[k]) { UnityEngine.Object.Destroy(held[k]); held[k] = null; } for (int k = 0; k < begin.Length; k++) { begin[k]?.Release(); begin[k] = null; } beginTwo?.Release(); beginTwo = null;
        }
        internal static string State()
        {
            if (!ready) return "준비 안 됨" + (failed ? " (실패)" : ""); var sb = new System.Text.StringBuilder("켬 " + Enabled + " 함수 " + Calls);
            for (int k = 0; k < Filters.Length; k++) { sf_filter_status(k, out var s); sb.Append(" | ").Append(Filters[k][0].Replace("CameraFilterPack_", "")).Append(" 기억 ").Append(s.Learned).Append(" 시작 ").Append(s.Begun).Append(" 걸림 ").Append(s.Hooked).Append(" 그리기 ").Append(s.Draws).Append(" 다른 셰이더 ").Append(s.Other).Append(" 두 단계 ").Append(s.Two).Append(" 반올림 규칙 ").Append(s.Rule).Append(" 부름 ").Append(s.Seen).Append(" 바꿈 ").Append(s.Swapped).Append(" 대조 ").Append(s.TwinChecked).Append(" 다름 ").Append(s.TwinBad).Append(" 픽셀 ").Append(s.TwinPixels).Append(" 최대 ").Append(s.TwinMax); }
            return sb.ToString();
        }
        internal static string Command(string a) { if (a == "twin") sf_blur_twin(1); else if (a == "twin off") sf_blur_twin(0); else if (a == "on" || a == "off") Main.Config.FilterLean = a == "on"; else if (a.StartsWith("hole ")) hole = a == "hole off" ? 0 : a == "hole one" ? 1 : 2; return State(); }
    }
}
