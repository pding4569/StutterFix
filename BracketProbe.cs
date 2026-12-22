#if AUTOTEST
using System;
using System.IO;
using System.Runtime.InteropServices;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;

namespace StutterFix
{
    // 자동 시험 전용. 두 바탕 증명 (tools/vrsprobe/bracket.inl): 멈춘 장면에서 위쪽 층만으로 최종 색이 정해지는 칸과 칠한 횟수를 잰다.
    internal static class BracketProbe
    {
        [DllImport("vrsprobe", CharSet = CharSet.Ansi)] private static extern int bracket_run(string dir, int steps);
        [DllImport("vrsprobe")] private static extern int bracket_done();
        private static readonly AccessTools.FieldRef<scrCamera, RenderTexture> camRTRef = AccessTools.FieldRefAccess<scrCamera, RenderTexture>("camRT");
        private static Camera cam; private static CommandBuffer begin, end; private static float since; private static string dir;

        // bracket <이름> [단계=32]. 끝날 때까지 같은 단계에 머문다
        internal static bool Step(string arg)
        {
            if (cam == null)
            {
                var a = arg.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                dir = Path.Combine(Main.Entry.Path, "bracket", a[0]).Replace('\\', '/'); Directory.CreateDirectory(dir);
                var rt = camRTRef(scrCamera.instance); var tex = rt.GetNativeTexturePtr();
                foreach (var c in Camera.allCameras) if (c.name == "Camera" && c.targetTexture == rt) cam = c;
                if (cam == null) throw new InvalidOperationException("camRT 본 카메라 없음");
                { var vp = GL.GetGPUProjectionMatrix(cam.projectionMatrix, true) * cam.worldToCameraMatrix; var h = new System.Text.StringBuilder(); for (int k = 0; k < 16; k++) h.Append(BitConverter.ToInt32(BitConverter.GetBytes(vp[k]), 0).ToString("x8")).Append(k < 15 ? " " : "\n"); File.WriteAllText(Path.Combine(dir, "vp.txt"), h.ToString()); }
                begin = new CommandBuffer { name = "SF.bracket.begin" }; end = new CommandBuffer { name = "SF.bracket.end" };
                VrsProbe.Event(begin, 430, tex); VrsProbe.Event(end, 431, tex);
                if (bracket_run(dir, a.Length > 1 ? int.Parse(a[1]) : 32) != 1) { Detach(); throw new InvalidOperationException("bracket 시작 못 함"); }
                cam.AddCommandBuffer(CameraEvent.BeforeForwardOpaque, begin); cam.AddCommandBuffer(CameraEvent.AfterForwardAlpha, end);
                since = Time.realtimeSinceStartup; return false;
            }
            if (bracket_done() == 0) { if (Time.realtimeSinceStartup - since > 60f) { Detach(); throw new InvalidOperationException("bracket 시간 초과"); } return false; }
            Detach(); Lg.I("[자동 시험] [bracket] " + dir + " " + (Time.realtimeSinceStartup - since).ToString("F1") + "초");
            return true;
        }
        internal static void Detach()
        {
            if (cam != null) { cam.RemoveCommandBuffer(CameraEvent.BeforeForwardOpaque, begin); cam.RemoveCommandBuffer(CameraEvent.AfterForwardAlpha, end); }
            begin?.Release(); end?.Release(); begin = end = null; cam = null;
        }
    }
}
#endif
