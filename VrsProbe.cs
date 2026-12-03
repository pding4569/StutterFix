#if AUTOTEST
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;

namespace StutterFix
{
    // 자동 시험 전용. 게임 화면 카메라의 장면 그리기 구간에만 가변 셰이딩(VRS)을 걸고
    // 그 구간의 GPU 시간·픽셀 셰이더 호출 수를 잰다 (tools/vrsprobe).
    internal static class VrsProbe
    {
        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibraryW(string path);
        [DllImport("vrsprobe")] private static extern IntPtr vrs_event_func();
        [DllImport("vrsprobe")] private static extern void vrs_read(double[] out6);
        [DllImport("vrsprobe")] private static extern void vrs_thresholds(float fine, float mid, int dilate);
        [DllImport("vrsprobe")] private static extern int vrs_adapt_status();

        private static readonly AccessTools.FieldRef<scrCamera, RenderTexture> camRTRef =
            AccessTools.FieldRefAccess<scrCamera, RenderTexture>("camRT");
        private static readonly List<KeyValuePair<Camera, CommandBuffer[]>> attached = new List<KeyValuePair<Camera, CommandBuffer[]>>();
        private static IntPtr func;
        private static int readFrame;
        private static double readTime;

        // vrs off|2x2|4x4|2x1|detach|read <이름>
        internal static string Command(string arg)
        {
            if (arg.StartsWith("read", StringComparison.Ordinal))
            {
                var v = new double[6];
                vrs_read(v);
                int frames = Mathf.Max(1, Time.frameCount - readFrame);
                readFrame = Time.frameCount;
                double elapsed = Time.realtimeSinceStartupAsDouble - readTime;
                readTime = Time.realtimeSinceStartupAsDouble;
                return string.Format(CultureInfo.InvariantCulture,
                    "{0}: FPS " + (frames / Math.Max(1e-6, elapsed)).ToString("F1", CultureInfo.InvariantCulture) + ", 프레임 {1}, 카메라 구간 GPU {2:F3}ms/프레임, 픽셀 셰이더 {3:F2}백만/프레임, 삼각형 {4:F0}/프레임, 구간 {5:F2}/프레임, nv {6}, set {7}",
                    arg, frames, v[0] / frames, v[1] / frames / 1e6, v[5] / frames, v[2] / frames, (int)v[3], (int)v[4]) + ", adapt " + vrs_adapt_status();
            }
            if (arg.StartsWith("fmt ", StringComparison.Ordinal)) return Format(arg.Substring(4));
            if (arg.StartsWith("mask ", StringComparison.Ordinal)) return Mask(arg.Substring(5));
            Detach();
            if (arg == "detach") return "해제";
            // adapt <원래 해상도 문턱> <2x2 문턱> [둘레 칸] : 밝기 차(0~255) 기준
            string[] adapt = arg.StartsWith("adapt ", StringComparison.Ordinal) ? arg.Split(' ') : null;
            int rate = arg == "off" ? 0 : arg == "2x2" ? 1 : arg == "4x4" ? 2 : arg == "2x1" ? 3 : adapt != null ? 10 : -1;
            if (rate < 0) throw new InvalidOperationException("vrs off|2x2|4x4|2x1|detach|read");
            if (func == IntPtr.Zero)
            {
                if (LoadLibraryW(@"E:\StutterFixWork\vrsprobe\vrsprobe.dll") == IntPtr.Zero)
                    throw new InvalidOperationException("vrsprobe.dll 을 못 불러옴 " + Marshal.GetLastWin32Error());
                func = vrs_event_func();
            }
            if (adapt != null)
                vrs_thresholds(float.Parse(adapt[1], CultureInfo.InvariantCulture) / 255f, float.Parse(adapt[2], CultureInfo.InvariantCulture) / 255f,
                    adapt.Length > 3 ? int.Parse(adapt[3]) : 1);
            var sc = scrCamera.instance;
            var rt = sc != null ? camRTRef(sc) : null;
            if (rt == null) throw new InvalidOperationException("camRT 없음");
            IntPtr tex = rt.GetNativeTexturePtr();
            var names = new List<string>();
            foreach (var c in Camera.allCameras)
            {
                if (c.targetTexture != rt) continue;
                var begin = new CommandBuffer { name = "SF.vrs.begin" };
                begin.IssuePluginEventAndData(func, 100 + rate, tex);
                var end = new CommandBuffer { name = "SF.vrs.end" };
                end.IssuePluginEventAndData(func, adapt != null && c.name == "Camera" ? 201 : 200, tex);
                c.AddCommandBuffer(CameraEvent.BeforeForwardOpaque, begin);
                c.AddCommandBuffer(CameraEvent.AfterForwardAlpha, end);
                attached.Add(new KeyValuePair<Camera, CommandBuffer[]>(c, new[] { begin, end }));
                names.Add(c.name);
            }
            readFrame = Time.frameCount;
            readTime = Time.realtimeSinceStartupAsDouble;
            return arg + " 카메라 " + string.Join(",", names);
        }

        // ROP 가 메모리 대역폭에 막히는지 가리기: camRT 객체는 두고 형식·깊이만 바꿔 다시 만든다 (시험 전용).
        private static string Format(string what)
        {
            var sc = scrCamera.instance;
            var rt = sc != null ? camRTRef(sc) : null;
            if (rt == null) throw new InvalidOperationException("camRT 없음");
            var active = RenderTexture.active;
            rt.Release();
            if (what == "565") rt.format = RenderTextureFormat.RGB565;
            else if (what == "argb32") rt.format = RenderTextureFormat.ARGB32;
            else if (what == "half") rt.format = RenderTextureFormat.ARGBHalf;
            else if (what == "nodepth") rt.depth = 0;
            else if (what == "depth") rt.depth = 24;
            else throw new InvalidOperationException("vrs fmt argb32|565|half|nodepth|depth");
            rt.Create();
            RenderTexture.active = active;
            return "camRT " + rt.width + "x" + rt.height + " " + rt.format + " 깊이 " + rt.depth;
        }

        private static readonly Dictionary<Camera, int> masks = new Dictionary<Camera, int>();

        // 어느 레이어가 픽셀을 쓰는지 가리기: mask all|none|<레이어 번호> (camRT 카메라 전부)
        private static string Mask(string what)
        {
            var sc = scrCamera.instance;
            var rt = sc != null ? camRTRef(sc) : null;
            var names = new List<string>();
            foreach (var c in Camera.allCameras)
            {
                if (c.targetTexture != rt) continue;
                if (!masks.ContainsKey(c)) masks[c] = c.cullingMask;
                int orig = masks[c];
                c.cullingMask = what == "all" ? orig : what == "none" ? 0 : orig & (1 << int.Parse(what));
                names.Add(c.name + " 0x" + orig.ToString("x"));
            }
            return "mask " + what + " (원래 " + string.Join(", ", names) + ")";
        }

        // 다른 시험 코드도 같은 플러그인 이벤트 함수를 쓴다.
        internal static void Event(CommandBuffer cb, int id, IntPtr data)
        {
            if (func == IntPtr.Zero)
            {
                if (LoadLibraryW(@"E:\StutterFixWork\vrsprobe\vrsprobe.dll") == IntPtr.Zero)
                    throw new InvalidOperationException("vrsprobe.dll 을 못 불러옴 " + Marshal.GetLastWin32Error());
                func = vrs_event_func();
            }
            cb.IssuePluginEventAndData(func, id, data);
        }

        internal static void Detach()
        {
            foreach (var kv in attached)
            {
                if (kv.Key != null)
                {
                    kv.Key.RemoveCommandBuffer(CameraEvent.BeforeForwardOpaque, kv.Value[0]);
                    kv.Key.RemoveCommandBuffer(CameraEvent.AfterForwardAlpha, kv.Value[1]);
                }
                kv.Value[0].Release(); kv.Value[1].Release();
            }
            attached.Clear();
        }
    }
}
#endif
