using System;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Rendering;

namespace StutterFix
{
    // 연달아 놓인 화면 필터 잇기(네이티브 filterfuse.cpp). 앞 필터의 결과를 같은 자리에서만 읽는 필터는 앞 필터와 셰이더 하나로 합쳐, 화면 전체를 한 번 덜 쓰고 덜 읽는다.
    internal static class FilterFuse
    {
        [DllImport("sfnative")] private static extern IntPtr sf_fuse_event();
        [DllImport("sfnative")] private static extern IntPtr sf_fuse_rest();
        [DllImport("sfnative")] private static extern void sf_fuse_status(out Status s);
        [DllImport("sfnative")] private static extern void sf_fuse_twin(int on);
#if AUTOTEST
        [DllImport("sfnative")] private static extern int sf_fuse_warms(double back, out double last);
        // 시험: 끊긴 줄 옆에. 그 앞 3초 안에 처음 그린 이은 셰이더 수
        internal static string Near() { if (!ready) return ""; int n = sf_fuse_warms(3e6, out double last); return last < 0 ? " | 이은 셰이더 없음" : " | 이은 셰이더 처음 그린 것 3초 안 " + n + "개, 마지막 " + (last / 1e6).ToString("F2") + "초 전"; }
#endif
        [DllImport("sfnative")] private static extern void sf_fuse_cold(int seed);
        [StructLayout(LayoutKind.Sequential)] private struct Status { public ulong Regions, Draws, Held, Joined, Saved, Late, Miss, Spared, Copied, TwinChecked, TwinBad, TwinPixels; public uint TwinMax, Plans, Chains, Failed, Waiting, WarmUs, Made, On, Slow, CodeKb; }
        internal static bool Enabled; private static bool ready, failed; private static float nextTry; private static IntPtr call; private static unsafe int* rest; private static bool open, used; private static int gen; private static long skipped, opened;
        private sealed class Side { internal ulong A0, A1; internal int Gen = -1, Skip; internal bool Go; }   // 카메라마다: 켜진 필터 구성, 그 번호, 쉰 프레임 수
        private static readonly Side[] sides = { new Side(), new Side() };

        internal static void Tick()
        {
            var c = Main.Config; Enabled = c != null && c.FilterFuse && !Resilience.SafeMode && !Resilience.Off("FilterFuse") && !failed; if (!SfNative.JoinReady) return;
            if (used && !Hitch.Playing) { used = false; GL.IssuePluginEvent(call, 5); }   // 곡이 끝나면 빌려 쓴 화면 크기 그림을 돌려준다
            if (ready || failed || !Enabled || Time.realtimeSinceStartup < nextTry) return; nextTry = Time.realtimeSinceStartup + 0.5f;
            try
            {
                if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D11) { failed = true; return; } call = sf_fuse_event(); unsafe { rest = (int*)sf_fuse_rest(); }
                var rt = RenderTexture.GetTemporary(8, 8, 0); rt.Create(); var cb = new CommandBuffer(); cb.IssuePluginEventAndData(call, 0, rt.GetNativeTexturePtr()); Graphics.ExecuteCommandBuffer(cb); cb.Release(); RenderTexture.ReleaseTemporary(rt); Camera.onPostRender += PostRender; ready = true; Lg.I("[필터 잇기] 준비됨");
            }
            catch (Exception e) { failed = true; Lg.I("[필터 잇기] 준비 실패로 끔: " + e.Message); }
        }
        private static CommandBuffer One(IntPtr call, int id) { var cb = new CommandBuffer { name = "StutterFix.FilterFuse" }; cb.IssuePluginEventAndData(call, id, IntPtr.Zero); return cb; }
        internal static bool On => Enabled && ready;
        // GPU 가 놀고 있으면 이어 봐야 빨라지지 않고 지켜보는 비용(프레임당 10us 안팎)만 든다: 곡 전체 측정에서 CPU 가 GPU 를 안 기다린 구간 -0.3%, 0.08ms 넘게 기다린 구간 +2.4~4.0%
        internal static bool Always; private static bool hungry; private static long rested;   // Always: 시험
        private static int beat;
        // 12 프레임에 한 번: 이번 프레임 앞에 표시를 남기고 다음 프레임 앞에서 GPU 가 거기까지 왔는지 묻는다. 최근 12번 중 6번 넘게 못 왔으면 켜고, 2번 아래면 쉰다
        private static unsafe void Beat() { int b = beat = beat == 11 ? 0 : beat + 1; if (b == 0) GL.IssuePluginEvent(call, 6); else if (b == 1) GL.IssuePluginEvent(call, 7); else if (b == 2) { int n = Lag; hungry = n >= (hungry ? 2 : 6); } }
        private static unsafe int Lag { get { int v = rest[2] & 0xfff, n = 0; while (v != 0) { v &= v - 1; n++; } return n; } }
        // 카메라가 그리기 전(FilterRest 가 부른다): 이번에 그릴 필터 구성을 보고 지켜볼지 정한다. 이을 것이 없다고 판정된 구성은 바뀔 때까지 쉰다(같은 필터가 그리는 횟수를 바꿀 수 있어 512 프레임마다 다시 본다)
        internal static unsafe void PreCull(int side, FilterRest.Cam c)
        {
            var s = sides[side]; s.Go = false; if (side == 0) Beat(); if (!hungry && !Always) { rested++; return; } ulong a = c.A0, b = c.A1; if ((a & (a - 1)) == 0 && (b & (b - 1)) == 0 && (a == 0 || b == 0)) return;   // 필터가 둘은 있어야 잇는다
            if (s.Gen < 0 || a != s.A0 || b != s.A1 || s.Skip >= 512) { s.A0 = a; s.A1 = b; s.Skip = 0; s.Gen = gen = gen + 1 & 0x3fffff; } int v = rest[side]; if (v >> 8 == s.Gen && (v & 255) >= 8) { s.Skip++; skipped++; return; } s.Go = true;
        }
        // 장면을 다 그린 뒤, 필터를 그리기 직전. 카메라에 명령 묶음을 달아 두면 엔진이 카메라마다 더 일해(PLUM 메인 스레드 +50~70us) 여기서 직접 넣는다
        private static void PostRender(Camera camera)
        {
            if (!sides[0].Go && !sides[1].Go) return; var game = scrCamera.instance; if (!game) return; int side = ReferenceEquals(camera, game.camobj) ? 0 : ReferenceEquals(camera, game.BGcam) ? 1 : -1; if (side < 0 || !sides[side].Go) return;
            sides[side].Go = false; open = used = true; opened++; GL.IssuePluginEvent(call, side + 1 | sides[side].Gen << 8);
        }
        internal static void End() { if (!open) return; open = false; GL.IssuePluginEvent(call, 3); }   // 다음 카메라 앞이나 그리기 단계 끝
        internal static void Shutdown() { Enabled = false; if (!ready) return; ready = false; Camera.onPostRender -= PostRender; End(); sides[0].Go = sides[1].Go = false; var cb = One(call, 4); Graphics.ExecuteCommandBuffer(cb); cb.Release(); }
        internal static string State()
        {
            if (!ready) return "준비 안 됨" + (failed ? " (실패)" : ""); sf_fuse_status(out var s);
            return "켬 " + Enabled + " 지켜봄 " + opened + " 쉼 " + skipped + " GPU 한가해 쉼 " + rested + " (밀림 " + Lag + "/12) | 구간 " + s.Regions + " 그리기 " + s.Draws + " 이어 그림 " + s.Joined + " 줄인 그리기 " + s.Saved + " 늦게 그림 " + s.Late + " 조건 다름 " + s.Miss + " 우리 그림 " + s.Spared + " 옮김 " + s.Copied
                + " | 순서 " + s.Plans + " 이은 셰이더 " + s.Chains + " 실패 " + s.Failed + " 만드는 중 " + s.Waiting + " 첫 그리기 최대 " + s.WarmUs + "us (1ms 넘음 " + s.Slow + "번) 셰이더 " + s.Made + "개 " + s.CodeKb + "KB" + " | 대조 " + s.TwinChecked + " 다름 " + s.TwinBad + " 픽셀 " + s.TwinPixels + " 최대 " + s.TwinMax;
        }
        internal static string Command(string a) { if (a == "always" || a == "auto") Always = a == "always"; else if (a.StartsWith("twin")) sf_fuse_twin(a == "twin" ? 1 : a == "twin break" ? 2 : 0); else if (a.StartsWith("cold")) sf_fuse_cold(a.EndsWith("off") ? 0 : Environment.TickCount & 0x3fffffff | 1); else if (a == "on" || a == "off") Main.Config.FilterFuse = a == "on"; return State(); }
    }
}
