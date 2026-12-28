using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using UnityEngine.LowLevel;
using UnityEngine.Rendering;
using UnityEngine.Video;
using Object = UnityEngine.Object;

namespace StutterFix
{
    // 빈 배경 카메라 건너뛰기.
    // 게임 화면은 세 카메라가 같은 camRT 에 차례로 그린다: Bgcamstatic(층 11, 배경색 지우기) → BGcam(층 10, 깊이 지우기) → camobj(나머지, 안 지움).
    // 대부분의 맵에서 층 10·11 에 그려지는 렌더러가 없다(사용자 지정 배경 그림 없음, 번쩍임 알파 0). 그래도 두 카메라는 매 프레임
    // 컬링·렌더 준비를 해서 메인 스레드 0.03~0.05ms 씩 쓴다(2026-12-01 camcensus, 7개 맵). 일시정지 화면 ABAB 상한: HELLO +3.8%, 7777 +3.6%, Lost +3.9%.
    // 그릴 것이 없는 프레임에는 카메라를 끄고, 카메라가 하던 지우기(배경색/깊이)만 다음 카메라의 BeforeForwardOpaque 명령으로 똑같이 한다.
    // 건너뛰지 않는 경우: 그 층에 그려질 수 있는 렌더러가 켜져 있음, 카메라에 화면 필터·OnPreRender 류 스크립트·명령 버퍼가 있음,
    // 동영상 배경이 그 카메라에 그림, 사용자 지정 FPS(카메라를 손으로 Render), 대상 텍스처가 다름, Skybox 지우기, 화면 일부(rect).
    // 층 10·11 렌더러 후보는 장면이 바뀔 때와 맵을 연 뒤 찾는다(게임에서 곡 중에 이 층으로 오는 것은 번쩍임 사각형뿐이라 그것은 따로 늘 본다).
    internal static class BgCamSkip
    {
        internal static bool Enabled;
        internal static bool WideHook;
        // 시험: M 이 아무것도 안 그리고 입력이 S 의 배경색 한 가지뿐일 때, 다시 표본만 뜨는 필터(흐림·왜곡)는 결과도 그 한 가지 색이다.
        // 그런 필터만 걸린 M 은 건너뛴다(화면 비교로 확인한 이름만).
        internal static bool UniformFilters = true;
        internal static readonly HashSet<string> UniformSafe = new HashSet<string> {
            "CameraFilterPack_Blur_Radial", "CameraFilterPack_Blur_Radial_Fast", "CameraFilterPack_Blur_Movie",
            "CameraFilterPack_Blur_Focus", "CameraFilterPack_Blur_GaussianBlur", "CameraFilterPack_Blur_Blurry",
            "CameraFilterPack_Distortion_Flag", "CameraFilterPack_Distortion_FishEye", "CameraFilterPack_Distortion_Dream2" };
        static bool uniformIn;   // 시험: M 에 화면 필터가 있어도 S 를 건너뛰고 지우기를 M 앞에 붙임
        internal static long Frames, SkipS, SkipM, CleanS, CleanM;
        internal static string LastBlock = "";
        internal static bool Counting;   // 진단 문자열은 볼 때만 만든다(매 프레임 이름을 읽으면 곡 중 메모리가 쌓인다)
        static readonly Dictionary<string, long> BlockS = new Dictionary<string, long>(), BlockM = new Dictionary<string, long>();
        static string Key(string b) { return b.Length > 40 ? b.Substring(0, 40) : b; }
        static string Top(Dictionary<string, long> d) { var l = new List<KeyValuePair<string, long>>(d); l.Sort((a, b) => b.Value.CompareTo(a.Value)); var sb = new System.Text.StringBuilder(); for (int i = 0; i < l.Count && i < 5; i++) sb.Append(l[i].Key).Append('=').Append(l[i].Value).Append(' '); return sb.ToString(); }

        struct BgCamSkipStep { }
        static bool loopInstalled;
        static scrCamera owner;
        static Camera S, M, C, clearOn;
        static bool sOff, mOff;
        // 건너뛴 카메라의 지우기는 다음으로 그리는 카메라의 onPreCull 에서 camRT 에 바로 한다(원래 카메라가 하던 그 자리).
        // 명령 버퍼(BeforeForwardOpaque)는 화면 필터가 있는 카메라에서 중간 텍스처를 지워 버려 안 된다
        // (7777 45초, BGcam 의 Blur_Movie 가 예외로 출력을 안 쓰는 프레임: 190픽셀 다름).
        static bool pClearColor, pClearDepth, preCullHooked;
        static Color pColor;
        static int pFrame = -1;
        static readonly List<Renderer> l10 = new List<Renderer>(), l11 = new List<Renderer>(), flash = new List<Renderer>();
        static VideoPlayer[] videos = new VideoPlayer[0];
        static bool scanWanted = true;
        static readonly List<MonoBehaviour> comps = new List<MonoBehaviour>();
        // 카메라마다 OnRenderImage 류를 가진 컴포넌트만 기억한다(30프레임마다 다시 읽음). 매 프레임은 켜짐만 본다.
        static readonly List<MonoBehaviour> safeM = new List<MonoBehaviour>();   // hooksM 가운데 UniformSafe 인 것
        static readonly List<MonoBehaviour> hooksS = new List<MonoBehaviour>(), hooksM = new List<MonoBehaviour>();
        static int hooksFrame = -999, countS = -1, countM = -1; static int liveS, liveM;
        static readonly Dictionary<Shader, bool> spriteDefault = new Dictionary<Shader, bool>();
        static readonly Dictionary<Type, bool> hookTypes = new Dictionary<Type, bool>();
        static readonly int SpritesDefault = Shader.PropertyToID("_Color");

        internal static void SetEnabled(bool on)
        {
            Enabled = on; if (!on) FinalView.Release();
            if (on) { InstallLoop(); if (!preCullHooked) { Camera.onPreCull += PreCull; preCullHooked = true; } } else Release();
        }

        internal static void Shutdown()
        {
            Enabled = false; Release(); RemoveLoop(); owner = null; if (soloDraw != null) { soloDraw.Release(); soloDraw = null; }
            if (preCullHooked) { Camera.onPreCull -= PreCull; preCullHooked = false; }
        }

        // 맵을 연 뒤(장식이 다 만들어진 다음) 다시 찾게 한다
        internal static void Rescan() { scanWanted = true; }

        // 맵 열기 프레임 안(장식을 다 만든 직후, ImagePrefetch 열기 끝)에서 바로 찾는다. 전체 렌더러 훑기가 Arche(장식 약 2.9만 개)에서
        // 약 130ms 라, 예전처럼 열기 3초 뒤 따로 하면 그 프레임이 끊김이 됐다(빨리 누르면 카운트다운·곡 초반, 2026-12-08 새 설치 검사 곡 6.3초 133~140ms).
        internal static Renderer[] ScanNow()
        {
            if (!Enabled) return null;
            try
            {
                var sc = scrCamera.instance;
                if (!sc) { scanWanted = true; return null; }
                if (sc != owner) { Release(); owner = sc; hooksFrame = -999; }
                return Scan();
            }
            catch (Exception e) { scanWanted = true; Lg.I("[배경 카메라] 열기 끝 찾기 실패: " + e.Message); }
            return null;
        }

        internal static string State()
        {
            return
#if AUTOTEST
                "layers=" + LayerSame + "/" + LayerDiff + " " +
#endif
                "enabled=" + Enabled + " frames=" + Frames + " skipS=" + SkipS + " skipM=" + SkipM + " l10=" + l10.Count + " l11=" + l11.Count + " flash=" + flash.Count
                + " videos=" + videos.Length + " sOff=" + sOff + " mOff=" + mOff + " 바로 그림=" + Drawn + " " + (solo ? string.Join("+", System.Linq.Enumerable.Select(System.Linq.Enumerable.Take(lay, solos), r => r.name)) : "-") + " " + SoloWhy + " 지우기=" + (S ? S.clearFlags + "" : "-") + "/" + (M ? M.clearFlags + "" : "-") + " 필터=" + Hooks() + " clearOn=" + (clearOn ? clearOn.name : "-") + " last=" + LastBlock + " | S blocks: " + Top(BlockS) + "| M blocks: " + Top(BlockM);
        }

        static string Hooks() { var sb = new System.Text.StringBuilder(); foreach (var h in hooksM) if (h && h.enabled) sb.Append(h.GetType().Name.Replace("CameraFilterPack_", "")).Append(safeM.Contains(h) ? "(안전) " : " "); return sb.Length == 0 ? "-" : sb.ToString(); }

        static void InstallLoop()
        {
            if (loopInstalled) return;
            var root = PlayerLoop.GetCurrentPlayerLoop();
            var subs = root.subSystemList;
            for (int i = 0; i < subs.Length; i++)
            {
                if (subs[i].type != typeof(UnityEngine.PlayerLoop.PostLateUpdate)) continue;
                var list = new List<PlayerLoopSystem>(subs[i].subSystemList ?? new PlayerLoopSystem[0]);
                list.Insert(0, new PlayerLoopSystem { type = typeof(BgCamSkipStep), updateDelegate = Step });
                subs[i].subSystemList = list.ToArray();
                root.subSystemList = subs;
                PlayerLoop.SetPlayerLoop(root);
                loopInstalled = true;
                return;
            }
        }

        static void RemoveLoop()
        {
            if (!loopInstalled) return;
            var root = PlayerLoop.GetCurrentPlayerLoop();
            var subs = root.subSystemList;
            for (int i = 0; i < subs.Length; i++)
            {
                if (subs[i].type != typeof(UnityEngine.PlayerLoop.PostLateUpdate) || subs[i].subSystemList == null) continue;
                var list = new List<PlayerLoopSystem>(subs[i].subSystemList);
                list.RemoveAll(s => s.type == typeof(BgCamSkipStep));
                subs[i].subSystemList = list.ToArray();
            }
            root.subSystemList = subs;
            PlayerLoop.SetPlayerLoop(root);
            loopInstalled = false;
        }

        // 우리가 끈 카메라만 다시 켜고 명령 버퍼를 뗀다
        static void Release()
        {
            if (sOff && S) S.enabled = true;
            if (mOff && M) M.enabled = true;
            sOff = mOff = false;
            clearOn = null; pFrame = -1; solo = null; solos = 0; for (int k = 0; k < Most; k++) { seen[k] = null; seenMat[k] = null; }
        }

        static void PreCull(Camera cam)
        {
            if (cam != clearOn || pFrame != Time.frameCount) return;
            pFrame = -1;
            var prev = RenderTexture.active; bool own = solo != null && ReferenceEquals(cam, C);
#if DEV || AUTOTEST
            if (Bend) own = false;
#endif
            // 지우기도 배경과 같은 명령 묶음에: 대상을 두 번 묶었다 푸는 값을 아낀다
            if (own && Own.Lean) { DrawSolo(cam.targetTexture, true); if (!ReferenceEquals(RenderTexture.active, prev)) RenderTexture.active = prev; return; }
            RenderTexture.active = cam.targetTexture;
#if DEV || AUTOTEST
            if (Bend) pColor.g += pColor.g > 0.5f ? -0.004f : 0.004f;
#endif
            if (pClearDepth || pClearColor) GL.Clear(pClearDepth, pClearColor, pColor); if (solo != null && ReferenceEquals(cam, C)) DrawSolo(cam.targetTexture, false);
            RenderTexture.active = prev;
        }

#if AUTOTEST
        internal static bool LayerCheck; internal static long LayerSame, LayerDiff;
#endif
        static readonly List<Renderer> over = new List<Renderer>();
        static Renderer[] Scan()
        {
            scanWanted = false;
            l10.Clear(); l11.Clear(); flash.Clear();
            var renderers = Object.FindObjectsByType<Renderer>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            var layers = ObjRoom.Layers(renderers); over.Clear();   // 엔진 호출로 하나씩이면 Arche(렌더러 약 8만 개) 약 100ms
            for (int i = 0; i < renderers.Length; i++)
            {
                int layer = layers != null ? layers[i] : renderers[i].gameObject.layer;
#if AUTOTEST
                if (LayerCheck && layer != renderers[i].gameObject.layer) LayerDiff++; else LayerSame++;
#endif
                if (layer == 10) l10.Add(renderers[i]); else if (layer == 11) l11.Add(renderers[i]); else if (layer == 20) over.Add(renderers[i]);
            }
            FinalView.Found(over); row10.Set(l10, true); row11.Set(l11, true);
            if (owner)
            {
                if (owner.flashPlusRendererBg) flash.Add(owner.flashPlusRendererBg);
                if (owner.flashPlusRendererFg) flash.Add(owner.flashPlusRendererFg);
            }
            videos = Object.FindObjectsByType<VideoPlayer>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            return renderers;
        }

        static void Step()
        {
            try { StepCore(); if (Enabled && owner) FinalView.Step(owner); else FinalView.Release(); }
            catch (Exception e) { LastBlock = "error " + e.GetType().Name; Release(); Enabled = false; Lg.I("[배경 카메라] 오류로 끔: " + e); }
        }

        static void StepCore()
        {
            if (!Enabled) return;
            var sc = scrCamera.instance;
            if (!ReferenceEquals(sc, owner)) { Release(); owner = sc; scanWanted = true; hooksFrame = -999; }
            if (!sc) return;
            S = sc.Bgcamstatic; M = sc.BGcam; C = sc.camobj;
            raw = Lean && Own.Lean && EngineRead.CamOk && (pS = EngineRead.Ptr(S)) != 0 && (pM = EngineRead.Ptr(M)) != 0 && (pC = EngineRead.Ptr(C)) != 0;
            if (scanWanted) Scan();
            Frames++;
            // 컴포넌트가 더해지거나 빠지면 바로, 아니면 30프레임마다 다시 읽는다
            int cs = Parts(S), cm = Parts(M);
            if (cs != countS || cm != countM || (Time.frameCount - hooksFrame >= 30 && (!Lean || Time.unscaledTime - hooksTime >= 0.1f)) || Time.frameCount < hooksFrame)
            { hooksFrame = Time.frameCount; hooksTime = Time.unscaledTime; countS = cs; countM = cm; ReadHooks(S, hooksS); ReadHooks(M, hooksM); }

            bool skipS = false, skipM = false;
            string block = Common(sc); solo = null;
            if (block == null)
            {
                var wipeS = Wipe(S, pS); var wipeM = Wipe(M, pM);
                string bs = CamBlock(S, l11, 11);
                uniformIn = UniformFilters && bs == null && wipeS == CameraClearFlags.SolidColor;
                string bm = CamBlock(M, l10, 10);
                skipS = bs == null && (wipeS == CameraClearFlags.SolidColor || wipeS == CameraClearFlags.Depth || wipeS == CameraClearFlags.Nothing);
                skipM = bm == null && (wipeM == CameraClearFlags.Depth || wipeM == CameraClearFlags.Nothing);
                if (!skipM && Direct && bm != null && (bm.StartsWith("renderer", StringComparison.Ordinal) || bm == "flash") && (wipeM == CameraClearFlags.Depth || wipeM == CameraClearFlags.Nothing)) { solo = Solo(); if (solo != null) skipM = true; } if (solo == null) solos = 0;
                // M 이 명령 버퍼·동영상과 함께 그리면 S 는 그대로 둔다. 화면 필터는 괜찮다: 예전에 7777 140초에서 본 2픽셀 차이는
                // 설정과 상관없이 그 장면이 스스로 두 그림을 오가는 것이었다(2026-12-28, 여섯 맵 16장면에서 끔·켬 그림이 같음. 가벼운 구간 +0.5%, 무거운 구간 +0.2%).
                if (skipS && !skipM && !(bm.StartsWith("renderer", StringComparison.Ordinal) || bm == "flash" || bm == "disabled" || bm == "inactive" || HookS && bm.StartsWith("hook", StringComparison.Ordinal))) skipS = false;
                if (Counting && bs != null) BlockS[Key(bs)] = (BlockS.TryGetValue(Key(bs), out var n1) ? n1 : 0) + 1;
                if (Counting && bm != null) BlockM[Key(bm)] = (BlockM.TryGetValue(Key(bm), out var n2) ? n2 : 0) + 1;
                block = Counting ? bs != null ? "S:" + bs : bm != null ? "M:" + bm : null : bs ?? bm;
            }
            LastBlock = block ?? "";

            // 지우기 명령: S 를 건너뛰면 S 의 지우기, M 을 건너뛰면 M 의 깊이 지우기. 다음으로 그리는 카메라 앞에 붙인다.
            Camera target = null;
            bool clearColor = false, clearDepth = false; Color color = Color.clear;
            if (skipS)
            {
                var wipe = Wipe(S, pS); if (wipe == CameraClearFlags.SolidColor) { clearColor = true; clearDepth = true; color = raw ? EngineRead.CamBack(pS) : S.backgroundColor; }
                else if (wipe == CameraClearFlags.Depth) clearDepth = true;
                // M 이 이번 프레임에 그리지 않으면(우리가 끔·게임이 끔) 그 다음 카메라 C 에서 지운다
                bool mRenders = !skipM && (On(M, pM) || mOff) && Awake(M, pM);
                target = mRenders ? M : C;
            }
            if (skipM)
            {
                if (Wipe(M, pM) == CameraClearFlags.Depth) clearDepth = true;
                target = C;
            }
            if (!clearColor && !clearDepth && solo == null) target = null;

            clearOn = target; pClearColor = clearColor; pClearDepth = clearDepth; pColor = color; pFrame = target ? Time.frameCount : -1;

            SetCam(S, pS, skipS, ref sOff);
            SetCam(M, pM, skipM, ref mOff);
            if (skipS) SkipS++;
            if (skipM) SkipM++; if (solo != null) Drawn++;
        }

        // M 이 그릴 것이 넷까지면 카메라(보임 검사, 목록 만들기, 정렬: 30us 안팎) 대신 그것만 M 의 행렬로 차례대로 바로 그린다 (2026-12-28).
        // 차례는 정렬 층과 순서로 정해진다. 둘 다 같은 것이 있으면 엔진의 다른 규칙(거리 등)이 끼므로 하지 않는다.
        // 88개 구간 가운데 40곳이 그랬다: 사용자 지정 배경 그림(Arche·Flower·Timeline), 번쩍임 사각형(DD·PLUM·HELLO·Lost), 기본 배경(Exit).
        internal static bool Direct = true; internal static long Drawn; internal static string SoloWhy = "";
        const int Most = 4; static int solos; static readonly Renderer[] lay = new Renderer[Most], seen = new Renderer[Most]; static readonly Material[] layMat = new Material[Most], seenMat = new Material[Most]; static readonly bool[] seenFit = new bool[Most]; static readonly long[] layAt = new long[Most]; static readonly int[] seenId = new int[Most];
        // 목록의 객체 주소: 대부분 꺼져 있는 것을 하나씩 물어보지 않고 한 번에 지나간다
        sealed class Row
        {
            internal long[] At = new long[16]; internal int N; internal bool Ok;
            internal void Set<T>(List<T> from, bool renderer) where T : Object
            {
                N = from.Count; if (At.Length < N) At = new long[N + 16]; Ok = EngineRead.CamOk;
                for (int i = 0; i < N; i++) { At[i] = TileRest.Address(from[i]); Ok = Ok && EngineRead.RowOk(At[i], from[i], renderer); }
            }
        }
        static readonly Row row10 = new Row(), row11 = new Row(), rowS = new Row(), rowM = new Row();
        static int Lit(List<Renderer> list, int i, int layer)
        {
            var row = layer == 11 ? row11 : row10; if (!raw || !row.Ok) return i; int k = EngineRead.NextLit(row.At, row.N, i, layer);
#if DEV || AUTOTEST
            if (LeanVerify) { bool was = Lean; Lean = false; for (int j = i; j < k; j++) { leanChecks++; if (LiveOf(list[j], layer)) { leanWrong++; leanText = "지나간 것이 보임 " + list[j].name; } } Lean = was; }
#endif
            return k;
        }
        static Renderer solo; static int soloW, soloH; static CommandBuffer soloDraw;
        static Renderer Solo()
        {
            solos = 0; for (int i = Lit(l10, 0, 10); i < l10.Count; i = Lit(l10, i + 1, 10)) if (Live(l10[i], 10) && !Add(l10[i])) return null;
            for (int i = 0; i < flash.Count; i++) { bool had = false; for (int k = 0; k < solos; k++) had |= ReferenceEquals(lay[k], flash[i]); if (!had && Live(flash[i], 10) && !Add(flash[i])) return null; }
            if (solos == 0) return null; for (int i = 0; i < videos.Length; i++) if (videos[i] && videos[i].isActiveAndEnabled) { if (Counting) SoloWhy = "동영상"; return null; }
            for (int k = 0; k < solos; k++)
            {
                var one = lay[k]; int id = raw ? EngineRead.MaterialId(EngineRead.Ptr(one)) : 0;
                var m = id != 0 && id == seenId[k] && ReferenceEquals(one, seen[k]) && EngineRead.Ptr(seenMat[k]) != 0 ? seenMat[k] : one.sharedMaterial; layMat[k] = m; seenId[k] = id;
                if (!ReferenceEquals(one, seen[k]) || !ReferenceEquals(m, seenMat[k])) { seen[k] = one; seenMat[k] = m; seenFit[k] = Fit(one, m); } if (!seenFit[k]) return null;
            }
            // 꺼진 카메라는 대상의 크기가 바뀌어도 비율을 다시 계산하지 않는다: 바뀐 프레임은 카메라가 그린다
            var rt = raw ? rtSeen : M.targetTexture; if (rt.width != soloW || rt.height != soloH) { soloW = rt.width; soloH = rt.height; return null; } return lay[0];
        }
        static bool Add(Renderer r)
        {
            if (solos == Most) { if (Counting) SoloWhy = "너무 많음"; return false; } long p = raw ? EngineRead.Ptr(r) : 0; long at = p != 0 ? ((long)EngineRead.SortLayerRaw(p) << 32) + EngineRead.SortOrder(p) : ((long)SortingLayer.GetLayerValueFromID(r.sortingLayerID) << 32) + r.sortingOrder; int k = solos;
            while (k > 0 && layAt[k - 1] > at) { layAt[k] = layAt[k - 1]; lay[k] = lay[k - 1]; k--; } if (k > 0 && layAt[k - 1] == at) { if (Counting) SoloWhy = "순서가 같음 " + lay[k - 1].name + "/" + r.name; return false; }
            layAt[k] = at; lay[k] = r; solos++; return true;
        }
        static readonly ShaderTagId lightMode = new ShaderTagId("LightMode"); static readonly List<Material> mats = new List<Material>();
        static bool Fit(Renderer r, Material m)
        {
            SoloWhy = ""; if (!m || !m.shader) { SoloWhy = "재질 없음"; return false; } r.GetSharedMaterials(mats); int n = mats.Count; mats.Clear(); var sr = r as SpriteRenderer;
            if (n != 1 || m.passCount != 1 || m.shader.FindPassTagValue(0, lightMode) != ShaderTagId.none) SoloWhy = "재질 " + m.shader.name + " " + n + "/" + m.passCount;
            else if (m.renderQueue <= 2500) SoloWhy = "불투명 " + m.shader.name;   // 불투명한 것은 순서와 상관없이 먼저 그려진다
            else if (sr != null ? sr.maskInteraction != SpriteMaskInteraction.None : !(r is MeshRenderer)) SoloWhy = "종류 " + r.GetType().Name;
            return SoloWhy == "";
        }
        static void DrawSolo(RenderTexture to, bool wipe)
        {
            if (soloDraw == null) soloDraw = new CommandBuffer { name = "StutterFix.배경 하나" }; soloDraw.Clear(); soloDraw.SetRenderTarget(to); if (wipe && (pClearDepth || pClearColor)) soloDraw.ClearRenderTarget(pClearDepth, pClearColor, pColor); var p = M.projectionMatrix;
#if DEV || AUTOTEST
            if (BendSolo) p.m02 += 0.002f;
#endif
            soloDraw.SetViewProjectionMatrices(M.worldToCameraMatrix, p); 
#if DEV || AUTOTEST
            if (BendSolo) solos--;
#endif
            for (int k = 0; k < solos; k++) soloDraw.DrawRenderer(lay[k], layMat[k], 0, 0); Graphics.ExecuteCommandBuffer(soloDraw);
        }

#if DEV || AUTOTEST
        internal static bool Bend, BendSolo;   // 대조군: 지우는 색을 한 단계 다르게, 배경 하나를 조금 옆에
#endif
        internal static bool HookS = true;   // M 에 화면 필터가 있어도 빈 S 는 쉬게 한다(끄는 것은 시험용)
        internal static bool Lean = true; static float hooksTime;   // Lean: 엔진 값을 바로 읽기(EngineRead 가 기계어를 확인한 버전에서만). 끄는 것은 시험용
        static int Parts(Camera c)
        {
#if DEV || AUTOTEST
            if (LeanVerify && EngineRead.ListOk) { long q = EngineRead.Ptr(c); int a = q == 0 ? 0 : EngineRead.ComponentCountOf(EngineRead.GameObjectOf(q)), b = c ? c.gameObject.GetComponentCount() : 0; leanChecks++; if (a != b) { leanWrong++; leanText = "부품 " + a + " 원래 " + b; } }
#endif
            if (Lean && EngineRead.ListOk) { long p = EngineRead.Ptr(c); return p == 0 ? 0 : EngineRead.ComponentCountOf(EngineRead.GameObjectOf(p)); } return c ? c.gameObject.GetComponentCount() : 0; }

        // 카메라 값 읽기. raw 면 엔진 자리에서 바로(기계어를 확인한 버전에서만), 아니면 원래 API 로
        static bool raw; static long pS, pM, pC; static RenderTexture rtSeen; static int rtId;
        static bool On(Behaviour c, long p) { int v = raw ? EngineRead.BehaviourOn(p) : -1; return v < 0 ? c.enabled : v != 0; }
        static bool Awake(Camera c, long p) { int v = raw ? EngineRead.ActiveInHierarchy(EngineRead.GameObjectOf(p)) : -1; return v < 0 ? c.gameObject.activeInHierarchy : v != 0; }
        static CameraClearFlags Wipe(Camera c, long p) { return raw ? (CameraClearFlags)EngineRead.CamClear(p) : c.clearFlags; }
        static void SetCam(Camera cam, long p, bool skip, ref bool off)
        {
            if (skip) { if (On(cam, p)) { cam.enabled = false; off = true; } }
            else if (off) { cam.enabled = true; off = false; }
        }

        static string Common(scrCamera sc)
        {
            if (raw)
            {
                if (sc.enableCustomFPS) return "customfps"; int id = EngineRead.CamTargetId(pC); if (id == 0) return "target";
                if (id != rtId || EngineRead.Ptr(rtSeen) == 0) { rtSeen = C.targetTexture; rtId = rtSeen ? id : 0; if (rtId == 0) return "target"; }
                if (EngineRead.CamTargetId(pS) != id || EngineRead.CamTargetId(pM) != id) return "target";
                float ds = EngineRead.CamDepth(pS), dm = EngineRead.CamDepth(pM); if (!(ds < dm && dm < EngineRead.CamDepth(pC))) return "order";
                return On(C, pC) && Awake(C, pC) ? null : "main-off";
            }
            if (!S || !M || !C) return "nocam";
            if (sc.enableCustomFPS) return "customfps";
            var rt = C.targetTexture;
            if (!rt || S.targetTexture != rt || M.targetTexture != rt) return "target";
            if (!(S.depth < M.depth && M.depth < C.depth)) return "order";
            if (!C.enabled || !C.gameObject.activeInHierarchy) return "main-off";
            return null;
        }

        // 이 카메라를 건너뛸 수 없는 이유(없으면 null)
        static string CamBlock(Camera cam, List<Renderer> layerList, int layer)
        {
#if DEV || AUTOTEST
            if (LeanVerify && raw) { int l = layer == 11 ? liveS : liveM; string a = Block(cam, layerList, layer); raw = false; string b = Block(cam, layerList, layer), n = Common(owner); raw = true; string m = Common(owner); if (layer == 11) liveS = l; else liveM = l; leanChecks += 2; if (a != b || n != m) { leanWrong++; leanText = "카메라 " + layer + " " + a + "/" + m + " 원래 " + b + "/" + n; } }
#endif
            return Block(cam, layerList, layer);
        }
        static string Block(Camera cam, List<Renderer> layerList, int layer)
        {
            bool isS = layer == 11; long p = isS ? pS : pM;
            if (!(On(cam, p) || (isS ? sOff : mOff))) return "disabled";
            if (!Awake(cam, p)) return "inactive";
            if (raw)
            {
                if (!EngineRead.CamFull(p)) return "rect";
                if (!EngineRead.CamNoCommands(p) && cam.commandBufferCount > 0) return "cmdbuf";
                if (EngineRead.CamMask(p) != 1 << layer) return "mask";
            }
            else
            {
                if (cam.rect != new Rect(0f, 0f, 1f, 1f)) return "rect";
                if (cam.commandBufferCount > 0) return "cmdbuf";
                if (cam.cullingMask != 1 << layer) return "mask";
            }
            var hooks = isS ? hooksS : hooksM;
            var row = isS ? rowS : rowM; bool fast = raw && row.Ok;
            for (int i = fast ? EngineRead.NextOn(row.At, row.N, 0) : 0; i < hooks.Count; i = fast ? EngineRead.NextOn(row.At, row.N, i + 1) : i + 1)
            {
                var mb = hooks[i]; long h = raw ? EngineRead.Ptr(mb) : 0;
                if ((raw ? h != 0 : (bool)mb) && On(mb, h) && !(!isS && uniformIn && safeM.Contains(mb))) return Counting ? "hook " + mb.GetType().Name : "hook";
            }
            // 지난 프레임에 걸린 것부터 본다(대부분 그대로라 목록을 다 돌지 않는다)
            int at = isS ? liveS : liveM;
            if (at < layerList.Count && Live(layerList[at], layer)) return Counting ? "renderer " + layerList[at].name : "renderer";
            for (int i = Lit(layerList, 0, layer); i < layerList.Count; i = Lit(layerList, i + 1, layer)) if (i != at && Live(layerList[i], layer)) { if (isS) liveS = i; else liveM = i; return Counting ? "renderer " + layerList[i].name : "renderer"; }
            for (int i = 0; i < flash.Count; i++) if (Live(flash[i], layer)) return "flash";
            for (int i = 0; i < videos.Length; i++)
            {
                var v = videos[i];
                if (v && v.isActiveAndEnabled && (v.renderMode == VideoRenderMode.CameraFarPlane || v.renderMode == VideoRenderMode.CameraNearPlane) && v.targetCamera == cam) return "video";
            }
            return null;
        }

        static void ReadHooks(Camera cam, List<MonoBehaviour> into)
        {
            into.Clear(); var row = into == hooksM ? rowM : rowS; row.N = 0; row.Ok = false;
            if (!cam) return;
            cam.GetComponents(comps);
            if (into == hooksM) safeM.Clear();
            for (int i = 0; i < comps.Count; i++) if (comps[i] && HasHook(comps[i].GetType())) { into.Add(comps[i]); if (into == hooksM && UniformSafe.Contains(comps[i].GetType().Name)) safeM.Add(comps[i]); }
            row.Set(into, false);
        }

        static bool IsSpritesDefault(Material m)
        {
            if (!m) return false;
            var sh = m.shader;
            if (!sh) return false;
            bool v;
            if (!spriteDefault.TryGetValue(sh, out v)) { v = sh.name == "Sprites/Default"; spriteDefault[sh] = v; }
            return v;
        }

        static bool Live(Renderer r, int layer)
        {
#if DEV || AUTOTEST
            if (LeanVerify) { bool was = Lean; Lean = true; bool a = LiveOf(r, layer); Lean = false; bool b = LiveOf(r, layer); Lean = was; leanChecks++; if (a != b) { leanWrong++; leanText = "보임 " + a + " 원래 " + b + " " + (r ? r.name : "없음"); } }
#endif
            return LiveOf(r, layer);
        }
#if DEV || AUTOTEST
        internal static bool LeanVerify; static long leanChecks, leanWrong; static string leanText = "";
        internal static string LeanState() { return "바로 읽기 대조 " + leanChecks + "번 다름 " + leanWrong + " " + leanText + " (읽기 가능 " + EngineRead.ListOk + "/" + EngineRead.MoreOk + ")"; }
#endif
        static bool LiveOf(Renderer r, int layer)
        {
            long p; int act = -1;
            if (Lean && EngineRead.MoreOk)
            {
                p = EngineRead.Ptr(r); if (p == 0) return false;
                if (EngineRead.RendererOk(p)) { if (!EngineRead.RendererEnabled(p) || EngineRead.ForceOff(p)) return false; long go = EngineRead.GameObjectOf(p); if (EngineRead.LayerOf(go) != layer) return false; act = EngineRead.ActiveInHierarchy(go); if (act == 0) return false; }
            }
            if (act < 0 && (!r || !r.enabled || r.forceRenderingOff || r.gameObject.layer != layer || !r.gameObject.activeInHierarchy)) return false;
            var sr = r as SpriteRenderer;
            if (sr != null)
            {
                if (!sr.sprite) return false;
                if (act >= 0 && Own.Lean && EngineRead.SpriteOk && EngineRead.SpriteAlpha(EngineRead.Ptr(sr)) > 0f) return true;   // 투명하지 않으면 재질은 볼 것도 없다
                var m = sr.sharedMaterial;
                // 알파 0 스프라이트(Sprites/Default)는 화면에 아무것도 더하지 않는다
                if (sr.color.a <= 0f && IsSpritesDefault(m)) return false;
                return true;
            }
            // 번쩍임 사각형: 재질 알파 0 이면 FlashSkip 과 같은 규칙으로 안 보임
            if (flash.Contains(r))
            {
                var m = r.sharedMaterial;
                if (m && m.HasProperty(SpritesDefault) && m.color.a <= 0f) return false;
            }
            return true;
        }

        internal static bool HasHook(Type t)
        {
            bool v;
            if (hookTypes.TryGetValue(t, out v)) return v;
            const BindingFlags f = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            v = false;
            for (var tt = t; tt != null && tt != typeof(MonoBehaviour); tt = tt.BaseType)
                foreach (var n in new[] { "OnRenderImage", "OnPreRender", "OnPostRender", "OnPreCull", "OnRenderObject", "OnWillRenderObject" })
                    if (tt.GetMethod(n, f | BindingFlags.DeclaredOnly) != null) { v = true; break; }
            hookTypes[t] = v;
            return v;
        }
    }
}
