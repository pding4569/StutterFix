using System;
using System.Globalization;
using System.Runtime.InteropServices;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;

namespace StutterFix
{
    // 필요한 칸만 그리기. 계산과 그리기는 네이티브(native/sfnative/cutdraw.cpp)가 렌더 스레드에서 하고, 여기서는 붙이고 떼기만 한다.
    //
    // 2026-12-22 측정(멈춘 장면, GpuDeco 끔, GPU 시간): 화면 크기로 겹겹이 쌓인 그림 대부분은 투명한 자리다. 그 자리도 GPU 는 픽셀마다 셰이더를 돌린다.
    //   HELLO 50초 6461→1931us, Exit 30초 2600→606us, DD 55초 5780→2347us, Lost 130초 2318→1523us. 픽셀은 비트까지 같다(가위 사각형으로 같은 그리기를 나눠 부른다).
    // Sprites/Default 처럼 "텍스처 알파가 0 이면 (0,0,0,0) 을 내는" 것을 아는 셰이더만 다룬다. 나머지는 원래대로.
    internal static class CutDraw
    {
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern IntPtr sf_cut_event();
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern IntPtr sf_cut_row_event(IntPtr rows); private static IntPtr rowEvent;
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern void sf_cut_config(int mode, int cell, int merge, int most);
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern unsafe void sf_cut_status(Status* s);
        [StructLayout(LayoutKind.Sequential)]
        private unsafe struct Status { internal ulong scenes, draws, cut, rects, skipped, clear, pixels, grids; internal fixed ulong why[9]; internal double setupUs; internal uint pictures, waiting, shaders, hot; internal ulong full, warm, idle, behind, rejected; }

        private static readonly AccessTools.FieldRef<scrCamera, RenderTexture> rtRef = AccessTools.FieldRefAccess<scrCamera, RenderTexture>("camRT");
        // 번호는 네이티브(cutdraw.cpp)의 셰이더 종류와 같다. 뒤의 키워드 판은 같은 식이고 UV 를 텍셀 가운데로 맞추기만 한다
        private static readonly string[][] shaders = { new[] { "1", "Sprites/Default", "" }, new[] { "2", "Sprites/Tile", "" }, new[] { "2", "Sprites/Tile", "USE_POINT_SAMPLING" }, new[] { "3", "Legacy Shaders/Particles/Additive", "" }, new[] { "4", "Sprites/Mask", "" },
            // 혼합 모드 장식. 스물다섯 판 모두 (알파 x 색, 알파)를 내고 그 알파는 그림 알파 x 정점 색이라, 그림이 투명한 자리는 (0,0,0,0) 이다. 정점 단계와 상수 배치는 Sprites/Default 와 같다.
            // 저장한 화면은 자기 픽셀 자리에서만 읽는다. 장식이 쓰는 여섯 판에는 0 으로 나눌 수 있는 식이 없다
            new[] { "5", Blend, "BLENDMODES_MODE_SCREEN" }, new[] { "5", Blend, "BLENDMODES_MODE_LINEARDODGE" }, new[] { "5", Blend, "BLENDMODES_MODE_OVERLAY" }, new[] { "5", Blend, "BLENDMODES_MODE_SOFTLIGHT" }, new[] { "5", Blend, "BLENDMODES_MODE_DIFFERENCE" }, new[] { "5", Blend, "BLENDMODES_MODE_MULTIPLY" },
            new[] { "5", Blend, "BLENDMODES_MODE_SCREEN|USE_POINT_SAMPLING" }, new[] { "5", Blend, "BLENDMODES_MODE_LINEARDODGE|USE_POINT_SAMPLING" }, new[] { "5", Blend, "BLENDMODES_MODE_OVERLAY|USE_POINT_SAMPLING" }, new[] { "5", Blend, "BLENDMODES_MODE_SOFTLIGHT|USE_POINT_SAMPLING" }, new[] { "5", Blend, "BLENDMODES_MODE_DIFFERENCE|USE_POINT_SAMPLING" }, new[] { "5", Blend, "BLENDMODES_MODE_MULTIPLY|USE_POINT_SAMPLING" } };
        private const string Blend = "Hidden/BlendModes/SpritesDefault/Grab";
        private static Camera camera; private static RenderTexture texture; private static int width, height; private static CommandBuffer begin, end; private static IntPtr callback, pinned; private static bool failed, learned; private static scnGame level;
        internal static int Cell = 64, Merge = 6000, Most = 64, Mode = 1;   // Mode: 1 GPU 가 밀릴 때만, 2 늘(시험)
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern void sf_cut_touch(IntPtr resource, int never);
        // 표를 만든 뒤 유니티가 같은 그림의 내용을 다시 올리면(다른 모드가 움직이는 그림을 만드는 등) 표를 버리고 다시 계산한다. 세 번 넘게 바뀌는 그림은 아예 자르지 않는다
        private static readonly Harmony harmony = new Harmony("StutterFix.cutdraw"); private static bool patched; private static readonly System.Collections.Generic.Dictionary<int, int> touched = new System.Collections.Generic.Dictionary<int, int>();
        private static void Applied(Texture2D __instance)
        {
            // 처음 올리는 것도 알린다: 빈 채로 이미 한 번 그려졌을 수 있다. 표가 없는 그림이면 네이티브가 그냥 넘긴다
            if (!held || !__instance || __instance.width < 16) return;
            int id = __instance.GetInstanceID(), n; touched.TryGetValue(id, out n); if (n > 3) return; touched[id] = n + 1;
            try { sf_cut_touch(__instance.GetNativeTexturePtr(), n >= 3 ? 1 : 0); } catch { }   // 이 호출이 렌더 스레드를 기다리므로 업로드가 끝난 뒤에 적힌다
        }
        // GPU 에서 다른 그림을 복사해 넣은 것 (첫 인자가 아니라 받는 쪽: 이름이 dst)
        private static void Copied(Texture dst) { if (held) Applied(dst as Texture2D); }
        // LoadImage 가 크기나 형식을 바꾸면 유니티가 D3D 그림을 새로 만들어 표가 따라가지 않는다. 그대로일 때만 같은 자리에 덮어쓴 것이다
        private static void LoadBefore(Texture2D tex, out long __state) { __state = held && tex ? Shape(tex) : -1; }
        private static void LoadAfter(Texture2D tex, long __state) { if (__state >= 0 && held && tex && Shape(tex) == __state) Applied(tex); }
        private static long Shape(Texture2D t) { return ((long)t.width << 40) | ((long)t.height << 16) | (long)(int)t.graphicsFormat; }
        private static void Patch()
        {
            if (patched) return; patched = true;
            try
            {
                var m = AccessTools.Method(typeof(Texture2D), "Apply", new[] { typeof(bool), typeof(bool) }); harmony.Hook(m, postfix: new HarmonyMethod(typeof(CutDraw), nameof(Applied)));
                var copied = new HarmonyMethod(typeof(CutDraw), nameof(Copied)); var before = new HarmonyMethod(typeof(CutDraw), nameof(LoadBefore)); var after = new HarmonyMethod(typeof(CutDraw), nameof(LoadAfter)); int copies = 0, loads = 0;
                foreach (var x in typeof(Graphics).GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static))
                {
                    if (x.Name != "CopyTexture" && x.Name != "ConvertTexture") continue; bool to = false;
                    foreach (var q in x.GetParameters()) if (q.Name == "dst" && q.ParameterType == typeof(Texture)) to = true;
                    if (to) { harmony.Hook(x, postfix: copied); copies++; }
                }
                foreach (var x in typeof(ImageConversion).GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static))
                    if (x.Name == "LoadImage" && x.GetParameters().Length == 3 && x.GetParameters()[0].Name == "tex") { harmony.Hook(x, prefix: before, postfix: after); loads++; }
                if (copies < 4 || loads < 1) throw new MissingMethodException("그림 덮어쓰기 함수 " + copies + "/" + loads);
            }
            catch (Exception e) { failed = true; Lg.I("[필요한 칸만] 그림 변경 감시를 걸지 못해 끔: " + e.Message); }
        }
        internal static bool Force;   // 시험: 멈춘 장면에서도 붙임
        private static bool Paused { get { var k = scrController.instance; return k && k.paused; } }   // 일시정지 중에는 붙은 채로 둔다(표를 다시 만들지 않게)
        internal static bool Attached { get { return begin != null; } }
        internal static int Buffers(Camera c) { return begin != null && ReferenceEquals(c, camera) ? 2 : 0; }   // 이 카메라에 우리가 달아 둔 명령 버퍼 수
        // GPU 가 정말 밀려 있는가(SpriteMaskRest 는 이때만 일한다). hot 은 한 번 밀리면 300장면 이어지므로, 그 안에서 실제로 밀린 장면의 비율까지 32장면마다 본다
        internal static float Behind; private static bool busy; private static ulong lastScenes, lastBehind;
        internal static unsafe bool Busy
        {
            get
            {
                if (begin == null || !SfNative.CutReady) return busy = false; if (Mode == 2) return true; Status s; sf_cut_status(&s); if (s.hot == 0) { lastScenes = s.scenes; lastBehind = s.behind; Behind = 0; return busy = false; }
                if (s.scenes < lastScenes || s.behind < lastBehind) { lastScenes = s.scenes; lastBehind = s.behind; }
                if (s.scenes - lastScenes >= 32) { Behind = (s.behind - lastBehind) / (float)(s.scenes - lastScenes); busy = Behind > (busy ? 0.8f : 0.95f); lastScenes = s.scenes; lastBehind = s.behind; }
                return busy;
            }
        }

        internal static void Tick()
        {
            var c = Main.Config; bool want = c != null && c.CutDraw && !c.TwoScale && !Resilience.SafeMode && !Resilience.Off("CutDraw") && (Hitch.Playing || Force || (begin != null && Paused)) && !failed && SystemInfo.graphicsDeviceType == GraphicsDeviceType.Direct3D11;
            if (held && (c == null || !c.CutDraw || (want && !ReferenceEquals(level, scnGame.instance)))) Forget();
            if (!learned && !failed && c != null && c.CutDraw && !Hitch.Playing && !Resilience.SafeMode && !Resilience.Off("CutDraw") && SystemInfo.graphicsDeviceType == GraphicsDeviceType.Direct3D11) Prepare();
            var sc = want ? scrCamera.instance : null; var rt = sc ? rtRef(sc) : null;
            if (!rt) { if (begin != null) Detach(); return; }
            if (camera && ReferenceEquals(texture, rt) && rt.width == width && rt.height == height && camera.targetTexture == rt) return;
            Camera cam = null; foreach (var x in Camera.allCameras) if (x.name == "Camera" && x.targetTexture == rt) cam = x;
            if (!cam) { if (begin != null) Detach(); return; }
            try
            {
                Detach(); if (!learned) Prepare(); if (failed) return;
                IntPtr ptr = rt.GetNativeTexturePtr(); if (callback == IntPtr.Zero || ptr == IntPtr.Zero) throw new InvalidOperationException("카메라 그림 포인터 없음");
                Marshal.AddRef(ptr); pinned = ptr;   // 게임이 같은 프레임에 그림을 바꿔도 이미 기록한 이벤트의 포인터는 유효해야 한다
                held = true; level = scnGame.instance;
                begin = new CommandBuffer { name = "StutterFix.CutDraw.시작" }; end = new CommandBuffer { name = "StutterFix.CutDraw.끝" };
                Stir(begin); begin.IssuePluginEventAndData(callback, 0, ptr); end.IssuePluginEventAndData(callback, 1, ptr);
                camera = cam; texture = rt; width = rt.width; height = rt.height;
                cam.AddCommandBuffer(CameraEvent.BeforeForwardOpaque, begin); cam.AddCommandBuffer(CameraEvent.AfterForwardAlpha, end); Watch(true);
            }
            catch (Exception e) { Detach(); failed = true; Lg.I("[필요한 칸만] 중단: " + e.Message); }
        }
        // 이 카메라가 그리기 직전의 화면 행렬을 렌더 스레드에 순서대로 넘긴다. 칸 여덟 개를 돌려 쓰므로 렌더 스레드가 몇 프레임 늦어도 덮어쓰지 않는다
        private const int Slots = 8; private static IntPtr slots; private static CommandBuffer[] pass; private static int slot; private static bool watching;
        private static void Watch(bool on)
        {
            if (on == watching) return; watching = on; if (on) Camera.onPreRender += PreRender; else Camera.onPreRender -= PreRender;
            if (on && pass == null)
            {
                slots = Marshal.AllocHGlobal(Slots * 64); rowEvent = sf_cut_row_event(slots); pass = new CommandBuffer[Slots];   // 놓지 않는다(512바이트): 이미 기록된 이벤트가 읽을 수 있다
                for (int i = 0; i < Slots; i++) { pass[i] = new CommandBuffer { name = "StutterFix.CutDraw.행렬" }; pass[i].IssuePluginEventAndData(callback, 6, slots + i * 64); }
            }
        }
        private static unsafe void PreRender(Camera c)
        {
            if (!ReferenceEquals(c, camera) || begin == null) return;
            slot = (slot + 1) % Slots; var m = GL.GetGPUProjectionMatrix(c.projectionMatrix, true) * c.worldToCameraMatrix; *(Matrix4x4*)(slots + slot * 64) = m; if (Own.Lean && rowEvent != IntPtr.Zero) GL.IssuePluginEvent(rowEvent, slot); else Graphics.ExecuteCommandBuffer(pass[slot]);
        }
        // 후크·셰이더 알아보기·표 계산 버퍼. 곡 밖에서 한 번만(곡 중 첫 붙이기에서 하면 그 프레임이 길어진다)
        private static void Prepare()
        {
            try
            {
                ImagePrefetch.LoadSfNativeOnly(); if (!SfNative.CutReady) { failed = true; return; }
                callback = sf_cut_event(); if (callback == IntPtr.Zero) { failed = true; return; } sf_cut_config(Mode, Cell, Merge, Most); Patch(); if (failed) return; Learn(); learned = true;
            }
            catch (Exception e) { failed = true; Lg.I("[필요한 칸만] 준비 실패로 끔: " + e.Message); }
        }
        // 아는 셰이더로 8x8 그림에 한 번 그리고, 그 순간 묶여 있는 셰이더를 네이티브가 기억한다
        private static void Learn()
        {
            var rt = RenderTexture.GetTemporary(8, 8, 0); var mesh = new Mesh { vertices = new[] { new Vector3(0, 0), new Vector3(1, 0), new Vector3(0, 1) }, uv = new Vector2[3], colors = new Color[3], triangles = new[] { 0, 1, 2 } };
            try
            {
                rt.Create(); var ptr = rt.GetNativeTexturePtr();
                foreach (var row in shaders)
                {
                    var sh = Shader.Find(row[1]); if (!sh) continue; var m = new Material(sh); if (row[2] != "") foreach (var word in row[2].Split('|')) m.EnableKeyword(word); var cb = new CommandBuffer { name = "StutterFix.CutDraw.셰이더" };
                    try { cb.SetRenderTarget(rt); cb.DrawMesh(mesh, Matrix4x4.identity, m, 0, m.passCount - 1);   // 혼합 모드는 화면을 저장하는 단계가 앞에 있어 마지막 것이 그리는 단계다. 아무것도 안 그려졌으면 앞 줄의(이미 아는) 셰이더가 그대로 묶여 있어 아무 일도 없다
                        cb.IssuePluginEventAndData(callback, 16 + int.Parse(row[0]), ptr); Graphics.ExecuteCommandBuffer(cb); }
                    finally { cb.Release(); UnityEngine.Object.Destroy(m); }
                }
            }
            finally { RenderTexture.ReleaseTemporary(rt); UnityEngine.Object.Destroy(mesh); }
        }
        // 스프라이트의 색·뒤집기 상수와 물체 행렬은 값이 앞 그리기와 같으면 유니티가 다시 올리지 않는다. 앞 장면부터 줄곧 같으면 네이티브가 값을 볼 길이 없어 그 장식들을 통째로 그렸다.
        // 장면 앞에서 넓이 없는 삼각형 하나를 있을 수 없는 값으로 그려 두면, 첫 스프라이트에서 반드시 다시 올라온다(화면에는 아무것도 안 그려진다)
        internal static bool StirOn = true; private static Material stir; private static Mesh dot;
        private static void Stir(CommandBuffer cb)
        {
            if (!StirOn) return;
            if (!stir) { var sh = Shader.Find("Sprites/Default"); if (!sh) return; stir = new Material(sh) { name = "StutterFix.CutDraw.흔들기", hideFlags = HideFlags.HideAndDontSave }; stir.SetColor("_RendererColor", new Color(0.375f, 0.25f, 0.125f, 0.0625f)); stir.SetVector("_Flip", new Vector4(3f, 5f, 7f, 9f)); }
            if (!dot) dot = new Mesh { name = "StutterFix.CutDraw.점", hideFlags = HideFlags.HideAndDontSave, vertices = new Vector3[3], uv = new Vector2[3], colors = new Color[3], triangles = new[] { 0, 1, 2 } };
            cb.DrawMesh(dot, Matrix4x4.TRS(new Vector3(0.375f, 0.625f, 0.875f), Quaternion.identity, new Vector3(3f, 5f, 7f)), stir, 0, 0);   // 물체 행렬도 있을 수 없는 값으로. 기본값이면 바로 뒤의 묶음(역시 기본값)이 다시 올라오지 않는다
        }
        private static bool held;   // 네이티브가 표·상태를 들고 있음
        private static void Detach()
        {
            if (camera) { if (begin != null) camera.RemoveCommandBuffer(CameraEvent.BeforeForwardOpaque, begin); if (end != null) camera.RemoveCommandBuffer(CameraEvent.AfterForwardAlpha, end); }
            if (begin != null) { Lg.I("[필요한 칸만] " + State()); begin.Release(); begin = null; }
            if (end != null) { end.Release(); end = null; }
            Watch(false); camera = null; texture = null;
            if (pinned == IntPtr.Zero) return;
            // 카메라 그림만 바뀐 것(자동 해상도 등)이면 알파 표는 그대로 쓴다. 예전: 다시 붙일 때마다 전부 다시 계산해 몇 초마다 느려졌다(2026-12-22 HELLO)
            Unpin();
        }
        // 이미 기록된 장면 이벤트가 끝난 뒤 놓도록, 놓는 것도 렌더 스레드 순서에 맞춘다
        private static void Unpin()
        {
            var cb = new CommandBuffer { name = "StutterFix.CutDraw.놓기" }; try { cb.IssuePluginEventAndData(callback, 4, pinned); Graphics.ExecuteCommandBuffer(cb); pinned = IntPtr.Zero; } finally { cb.Release(); }
        }
        // 맵이 바뀌면 옛 그림의 표를 버린다. 정리 이벤트에는 살아 있는 D3D 객체가 필요 없다
        internal static void Forget() { if (!held || !SfNative.CutReady) return; Detach(); held = false; touched.Clear(); var cb = new CommandBuffer { name = "StutterFix.CutDraw.정리" }; try { cb.IssuePluginEventAndData(callback, 2, IntPtr.Zero); Graphics.ExecuteCommandBuffer(cb); } finally { cb.Release(); } }
        internal static void Shutdown() { try { if (SfNative.CutReady) { Detach(); Forget(); if (pass != null) { foreach (var x in pass) x.Release(); pass = null; } if (learned) { learned = false; var cb = new CommandBuffer { name = "StutterFix.CutDraw.끝정리" }; try { cb.IssuePluginEventAndData(callback, 5, IntPtr.Zero); Graphics.ExecuteCommandBuffer(cb); } finally { cb.Release(); } } } } finally { failed = false; if (stir) UnityEngine.Object.Destroy(stir); if (dot) UnityEngine.Object.Destroy(dot); stir = null; dot = null; if (patched) { patched = false; harmony.Unhook(harmony.Id); } } }
        internal static unsafe string State()
        {
            if (!SfNative.CutReady) return "네이티브 없음"; Status s; sf_cut_status(&s); double n = Math.Max(1, s.scenes);
            return string.Format(CultureInfo.InvariantCulture, "붙음 {0}, 장면 {1}(자름 {22} 살핌 {23} 그대로 {24}, GPU 밀림 {25}, 되돌림 {26}), 장면당: 그리기 {2:F1}, 자름 {3:F1}(가위 {4:F1}), 건너뜀 {5:F1}(색 알파 0 {6:F1}), 줄인 픽셀 {7:F1}M, 준비 {8:F1}us | 통째 이유: 셰이더 {9:F1}, 상태 {10:F1}, 버퍼 {11:F1}, 여러 장 {12:F1}, 표 준비 중 {13:F1}, 표 못 씀 {14:F1}, 꽉 찬 그림 {15:F1}, 기하 {16:F1}, 이득 적음 {17:F1} | 그림 {18}, 표 {19}, 기다림 {20}, 셰이더 {21}",
                Attached, s.scenes, s.draws / n, s.cut / n, s.rects / n, s.skipped / n, s.clear / n, s.pixels / n / 1e6, s.setupUs / n, s.why[0] / n, s.why[1] / n, s.why[2] / n, s.why[3] / n, s.why[4] / n, s.why[5] / n, s.why[6] / n, s.why[7] / n, s.why[8] / n, s.pictures, s.grids, s.waiting, s.shaders, s.full, s.warm, s.idle, s.behind, s.rejected);
        }
#if DEV || AUTOTEST
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern unsafe int sf_cut_notes(int on, byte* text, int size);
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern unsafe int sf_cut_audit(int round, ulong* counts);
        private static int auditRound;
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern void sf_cut_range(int from, int to);
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Unicode)] private static extern void sf_cut_dump(string path);
        internal static unsafe string Notes(int on) { var b = new byte[65536]; fixed (byte* p = b) { int n = sf_cut_notes(on, p, b.Length); return System.Text.Encoding.ASCII.GetString(b, 0, n); } }
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern unsafe int sf_cut_twin(ulong* v, byte* error, int size);
        // 같은 장면을 잘라 그린 것과 통째로 그린 것을 GPU 에서 픽셀마다 비교한 결과
        private static unsafe string Twin(string name)
        {
            ulong* v = stackalloc ulong[9]; var e = new byte[120]; fixed (byte* p = e) sf_cut_twin(v, p, e.Length); int n = Array.IndexOf(e, (byte)0);
            string text = string.Format(CultureInfo.InvariantCulture, "TWIN {0} 비교 {1} 다름 {2} 픽셀합 {3} 최대차 {4} 한장면최대 {5} 그리기 {6:F0} 처음장면 {7} 자리 {8},{9} 비교 자리 {11:F1}번 오류 '{10}'", name, v[0], v[1], v[2], v[5], v[7], v[3] / Math.Max(1.0, v[0]), v[4], v[6] & 65535, v[6] >> 16, System.Text.Encoding.ASCII.GetString(e, 0, Math.Max(0, n)), v[8] / Math.Max(1.0, v[0]));
            Lg.I("[필요한 칸만] " + text); return text;
        }
        // cutdraw | cutdraw <칸> <합치기> <최대 사각형>
        internal static string Command(string arg)
        {
            var a = arg.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (a.Length == 1 && a[0].StartsWith("notes")) { var lines = Notes(a[0] == "notes" ? 1 : 0).Split('\n'); foreach (var x in lines) if (x.Length > 0) Lg.I("[필요한 칸만/적기] " + x); return lines.Length + "줄"; }
            if (a.Length == 3 && a[0] == "range") { sf_cut_range(int.Parse(a[1]), int.Parse(a[2])); return "사각형 " + a[1] + "~" + a[2] + " 만 자름"; }
            if (a.Length == 2 && a[0] == "twin") { if (a[1] == "on" || a[1] == "off") { sf_cut_range(-4, a[1] == "on" ? 1 : 0); return "쌍둥이 검사 " + a[1]; } return Twin(a[1]); }
            if (a.Length == 2 && a[0] == "dump") { sf_cut_dump(a[1]); return "다음 장면을 적음: " + a[1]; }
            if (a.Length == 1 && a[0] == "audit") unsafe { ulong* c = stackalloc ulong[2]; sf_cut_audit(++auditRound, c); return "표 다시 계산 시작 " + auditRound + ", 지금까지 " + c[0] + "개 중 다름 " + c[1]; }
            if (a.Length == 1 && (a[0] == "force" || a[0] == "unforce")) Force = a[0] == "force";
            if (a.Length == 3) { Cell = int.Parse(a[0]); Merge = int.Parse(a[1]); Most = int.Parse(a[2]); if (SfNative.CutReady) sf_cut_config(Mode, Cell, Merge, Most); }
            if (a.Length == 1 && (a[0] == "always" || a[0] == "auto")) { Mode = a[0] == "always" ? 2 : 1; if (SfNative.CutReady) sf_cut_config(Mode, Cell, Merge, Most); }
            return State();
        }
#endif
    }
}
