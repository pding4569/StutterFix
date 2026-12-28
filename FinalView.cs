using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Rendering;

namespace StutterFix
{
    // 마지막 카메라(OverlayCam) 대신 그 사각형만 그린다 (2026-12-28).
    // 게임은 모든 것을 camRT 에 그린 뒤 층 20 만 보는 카메라로 사각형 하나(텍스처 camRT)를 화면에 그린다. 카메라 하나에는 장면 전체의 보임 검사, 그릴 목록 만들기,
    // 정렬이 따라와 가벼운 구간 메인 스레드 1,154us 가운데 47us 였다(편집기 재생 44개 구간 평균). 카메라를 끄고, 엔진이 화면 카메라를 그리기 시작하는 자리(finalview.cpp)에서
    // 같은 지우기, 같은 행렬, 같은 메시, 같은 재질로 한 번 그린다.
    // 하지 않는 경우: 그 층에 다른 렌더러가 켜져 있음, 카메라에 스크립트·명령 버퍼가 있음, 다른 모드가 카메라 콜백을 씀, 더 먼저 그리는 화면 카메라가 있음,
    // 이 카메라를 쓰는 우리 기능(FSR, 화면 효과, 프레임 늘리기, 반만 그리기, 선명도 보정)이 켜짐, 사용자 지정 FPS.
    internal static class FinalView
    {
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern int sf_final_view(IntPtr module, IntPtr call);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void Call();

        internal static bool Enabled = true, Off; internal static long Drawn; internal static string Why = "아직";
        private static readonly Call call = Draw; private static int code = 1;   // code: 1 아직, 0 됨, 음수 안 함
        private static scrCamera owner; private static Camera cam; private static GameObject quad; private static Transform place; private static MeshRenderer look; private static MeshFilter shape; private static Mesh mesh; private static Material material;
        private static Matrix4x4 at, view, lens; private static Color back; private static CommandBuffer cb; private static bool fit; private static int next, cameras; private static float nextTime; private static Delegate a0, a1, a2;
        private static readonly List<Renderer> others = new List<Renderer>(); private static Camera[] all = new Camera[8]; private static readonly List<MonoBehaviour> parts = new List<MonoBehaviour>();
#if DEV || AUTOTEST
        internal static bool Force, Bend; internal static long Checked, Wrong;   // Force: 멈춘 화면에서도(그림 비교용), Bend: 대조군(행렬을 조금 어긋나게)
#endif

        // 장면의 렌더러를 찾은 김에(BgCamSkip.Scan: 맵을 연 뒤, 장면이 바뀔 때)
        internal static void Found(List<Renderer> layer20) { others.Clear(); others.AddRange(layer20); next = 0;
            // 그 카메라나 그 층에 붙은 캔버스가 있으면 사각형만으로는 모자라다(렌더러 목록에는 안 나온다)
            canvas = null; var o = owner ? owner : scrCamera.instance; var oc = o ? o.Overlaycam : null;
            foreach (var c in UnityEngine.Object.FindObjectsByType<Canvas>(FindObjectsInactive.Include, FindObjectsSortMode.None)) if (c.isRootCanvas && c.renderMode != RenderMode.ScreenSpaceOverlay && (c.gameObject.layer == 20 || c.renderMode == RenderMode.ScreenSpaceCamera && c.worldCamera && ReferenceEquals(c.worldCamera, oc))) { canvas = c.name; break; } }

        private static string canvas; private static int wide, high, lookId; private static bool fresh = true; internal static long Builds;
        // 매 프레임, 그리기 전
        internal static void Step(scrCamera sc)
        {
            bool want = Enabled && code >= 0 && Hitch.Playing;
#if DEV || AUTOTEST
            if (Force && Enabled && code >= 0) want = true;
#endif
            if (!want) { if (Off) Release(); return; }
            try
            {
                if (!ReferenceEquals(sc, owner)) { Release(); owner = sc; next = 0; }
                // 꺼진 카메라는 화면 크기가 바뀌어도 비율을 다시 계산하지 않는다: 한 프레임 원래대로 그리게 하고 다음 프레임에 다시 맡는다
                int sw = Screen.width, sh = Screen.height; if (sw != wide || sh != high) { wide = sw; high = sh; next = 0; if (Off) { Release(); return; } }
                if (Time.frameCount >= next && Time.unscaledTime >= nextTime || next == 0 || Camera.allCamerasCount + (Off ? 1 : 0) != cameras || !ReferenceEquals(Camera.onPreCull, a0) || !ReferenceEquals(Camera.onPreRender, a1) || !ReferenceEquals(Camera.onPostRender, a2)) { next = Time.frameCount + 30; nextTime = Time.unscaledTime + 0.1f; string no = Look(sc); fresh = true; fit = no == null; Why = no ?? "됨"; }
                bool lean = Own.Lean && EngineRead.CamOk; long q = lean ? EngineRead.Ptr(quad) : 0, e = lean ? EngineRead.Ptr(cam) : 0; lean = q != 0 && e != 0; int seen = lean ? EngineRead.ActiveInHierarchy(q) : -1;
                want = fit && (seen < 0 ? quad.activeInHierarchy : seen != 0) && !sc.enableCustomFPS && !FrameGen.Active && !ScreenEffects.Enabled && !Fsr.Active && !HalfRender.Enabled;
                if (want) for (int i = 0; i < others.Count; i++) { var r = others[i]; long rp = lean ? EngineRead.Ptr(r) : 0; if (rp != 0 && EngineRead.RendererOk(rp) && !EngineRead.RendererEnabled(rp)) continue; if (r && !ReferenceEquals(r, look) && r.enabled && r.gameObject.activeInHierarchy) { want = false; break; } }
                int on = lean ? EngineRead.BehaviourOn(e) : -1; if (want && Off && (on < 0 ? cam.enabled : on != 0)) want = false;   // 다른 곳이 다시 켰다
                if (!want) { if (Off) Release(); return; }
                if (code > 0) { code = SfNative.Ready && EngineRead.Module != 0 ? sf_final_view((IntPtr)EngineRead.Module, Marshal.GetFunctionPointerForDelegate(call)) : -100; if (code != 0) { Why = "엔진 코드 " + code; Lg.I("[마지막 그림] 안 씀: " + Why); return; } Lg.I("[마지막 그림] 준비됨"); }
                // 재질·메시·값은 번호가 그대로면 지난번 것이다. Look 을 한 프레임에는 모두 새로 읽는다
                Matrix4x4 p = place.localToWorldMatrix, v = cam.worldToCameraMatrix, l = cam.projectionMatrix; Color c = lean ? EngineRead.CamBack(e) : cam.backgroundColor; long lp = lean ? EngineRead.Ptr(look) : 0; int id = lp != 0 && EngineRead.RendererOk(lp) ? EngineRead.MaterialId(lp) : 0;
                var m = id != 0 && id == lookId && !fresh && EngineRead.Ptr(material) != 0 ? material : look.sharedMaterial; lookId = id; var s = lean && !fresh && EngineRead.Ptr(mesh) != 0 ? mesh : shape.sharedMesh; fresh = false;
#if DEV || AUTOTEST
                if (BgCamSkip.LeanVerify && lean) { Checked++; if (!p.Equals(place.localToWorldMatrix) || !v.Equals(cam.worldToCameraMatrix) || !c.Equals(cam.backgroundColor) || !ReferenceEquals(m, look.sharedMaterial) || !ReferenceEquals(s, shape.sharedMesh) || EngineRead.BehaviourOn(e) == 1 != cam.enabled || EngineRead.ActiveInHierarchy(q) == 1 != quad.activeInHierarchy) Wrong++; }
#endif
                // 카메라 묶음은 거의 매 프레임 움직인다: 자리가 달라졌으면 행렬을 끝까지 견줄 것 없이 다시 묶는다
                if (cb == null || !ReferenceEquals(m, material) || !ReferenceEquals(s, mesh) || lean && (p.m03 != at.m03 || p.m13 != at.m13) || p != at || v != view || l != lens || c != back) { at = p; view = v; lens = l; back = c; material = m; mesh = s; Build(); Builds++; }
                if (!Off) { cam.enabled = false; Off = true; }
            }
            catch (Exception x) { Release(); code = -101; Why = x.GetType().Name; Lg.I("[마지막 그림] 안 씀: " + x); }
        }

        private static void Build()
        {
            if (cb == null) cb = new CommandBuffer { name = "StutterFix.마지막 그림" }; cb.Clear();
            cb.ClearRenderTarget(true, true, back, 1f); cb.SetViewProjectionMatrices(view, lens); var p = at;
#if DEV || AUTOTEST
            if (Bend) p.m03 += 0.004f;
#endif
            cb.DrawMesh(mesh, p, material, 0, 0);
        }

        // 카메라와 사각형이 우리가 아는 모양인가. null = 됨
        private static string Look(scrCamera sc)
        {
            cameras = Camera.allCamerasCount + (Off ? 1 : 0); a0 = Camera.onPreCull; a1 = Camera.onPreRender; a2 = Camera.onPostRender; cam = sc.Overlaycam; quad = sc.quad; if (!cam || !quad) return "없음";
            if (!(cam.enabled || Off) || !cam.gameObject.activeInHierarchy) return "꺼짐"; if (canvas != null) return "캔버스 " + canvas;
            if (cam.cullingMask != 1 << 20 || quad.layer != 20) return "층"; if (cam.clearFlags != CameraClearFlags.SolidColor) return "지우기"; if (cam.targetTexture || cam.targetDisplay != 0 || cam.rect != new Rect(0f, 0f, 1f, 1f)) return "대상"; if (cam.commandBufferCount > 0) return "명령 버퍼";
            cam.GetComponents(parts); for (int i = 0; i < parts.Count; i++) if (parts[i] && parts[i].enabled && BgCamSkip.HasHook(parts[i].GetType())) return "스크립트 " + parts[i].GetType().Name;
            place = quad.transform; look = quad.GetComponent<MeshRenderer>(); shape = quad.GetComponent<MeshFilter>(); if (!look || !shape || !look.enabled || look.forceRenderingOff || !shape.sharedMesh || shape.sharedMesh.subMeshCount != 1 || quad.transform.childCount != 0) return "사각형";
            var list = look.sharedMaterials; if (list.Length != 1 || !list[0] || look.HasPropertyBlock() || !Known(list[0])) return "재질 " + (list.Length > 0 && list[0] ? list[0].shader.name + " " + list[0].passCount : "");
            if (all.Length < cameras) all = new Camera[cameras + 4]; int n = Camera.GetAllCameras(all); for (int i = 0; i < n; i++) { var c = all[i]; all[i] = null; if (c && !ReferenceEquals(c, cam) && !c.targetTexture && c.targetDisplay == 0 && c.depth <= cam.depth) return "앞선 카메라 " + c.name; }
            if (!ReferenceEquals(a0, b0) || !ReferenceEquals(a1, b1) || !ReferenceEquals(a2, b2)) { b0 = a0; b1 = a1; b2 = a2; who = Others(a0) ?? Others(a1) ?? Others(a2); } return who == null ? null : "다른 모드 " + who;
        }
        // 유니티 내장 셰이더. 차례 둘: 0 은 라이트맵 없는 물체(빛 계산 없이 텍스처만), 1 은 라이트맵 있는 물체. 사각형에는 라이트맵이 없다
        private static Shader known; private static Delegate b0, b1, b2; private static string who;
        private static bool Known(Material m) { var s = m.shader; if (ReferenceEquals(s, known)) return true; if (!s || m.passCount != 1 && !(m.passCount == 2 && s.name == "Mobile/Unlit (Supports Lightmap)" && look.lightmapIndex >= 65534 | look.lightmapIndex < 0)) return false; known = s; return true; }
        private static string Others(Delegate d) { if (d == null) return null; foreach (var x in d.GetInvocationList()) if (x.Method.Module.Assembly != typeof(FinalView).Assembly) return x.Method.DeclaringType + ""; return null; }

        private static void Draw() { try { if (Off && cam && cb != null && material && mesh) { Graphics.ExecuteCommandBuffer(cb); Drawn++;
#if DEV || AUTOTEST
            if (watch) { if (mainAt == Time.frameCount) quadAfter++; else quadBefore++; }
#endif
        } } catch { } }

#if DEV || AUTOTEST
        // 시험: 내보내는 그림이 이번 프레임에 그린 것인가(본 카메라가 이번 프레임에 이미 그렸는가). 원래 카메라와 우리 것을 따로 센다
        private static bool watch; private static int mainAt = -1; private static long quadAfter, quadBefore, camAfter, camBefore;
        private static void SeenMain(Camera c) { if (owner && ReferenceEquals(c, owner.camobj)) mainAt = Time.frameCount; }
        private static void Over(Camera c) { if (ReferenceEquals(c, cam)) { if (mainAt == Time.frameCount) camAfter++; else camBefore++; } }
        internal static string Order(bool on) { var s = "본 카메라 다음에 내보냄: 사각형 " + quadAfter + " (앞섬 " + quadBefore + "), 원래 카메라 " + camAfter + " (앞섬 " + camBefore + ")"; if (on != watch) { watch = on; quadAfter = quadBefore = camAfter = camBefore = 0; if (on) { Camera.onPostRender += SeenMain; Camera.onPreRender += Over; } else { Camera.onPostRender -= SeenMain; Camera.onPreRender -= Over; } } return s; }
        internal static void Rebuild() { if (cb != null && mesh && material) Build(); }
#endif
        internal static void Release() { if (Off && cam) cam.enabled = true; Off = false; }
        internal static void Shutdown() { Release(); owner = null; if (code == 0) { sf_final_view((IntPtr)EngineRead.Module, IntPtr.Zero); code = 1; } if (cb != null) { cb.Release(); cb = null; } }

        internal static string State() { return "켬 " + Enabled + ", 지금 " + (Off ? "사각형만" : "카메라") + ", 그림 " + Drawn + "번, 다시 묶음 " + Builds + ", " + Why + ", 층 20 렌더러 " + others.Count + (material ? ", " + material.shader.name + " 차례 " + material.renderQueue : ""); }
    }
}
