using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;
using UnityEngine.LowLevel;

namespace StutterFix
{
    // 필드 하나를 읽는 함수. AccessTools.FieldRefAccess 는 부를 때마다 함수를 새로 컴파일해서(하나 약 1ms) 곡 중에 필터를 처음 보면 27ms 멈췄다(7777 13.8초, scam 24.6초 5ms).
    // 필드 자리를 바로 읽으면 컴파일이 없다. 켤 때 한 번 값을 맞춰 보고, 다르면 예전 방식으로
    internal static unsafe class RawField
    {
        private sealed class Slot<T> { internal int At; internal ref T Get(object o) { return ref UnsafeUtility.As<byte, T>(ref *(byte*)(TileRest.Address(o) + At)); } }
        private sealed class Probe { public float A = 1.5f; public int B = -7; public bool C = true; public Vector2 D = new Vector2(2.25f, -3f); public string E = "e"; }
        private static int state;   // 0 아직, 1 바로 읽기, -1 예전 방식
        internal static bool Ready()
        {
            if (state != 0) return state > 0; state = -1;
            try
            {
                var p = new Probe(); var t = typeof(Probe); state = 1; bool ok = Ref<float>(t.GetField("A"))(p) == 1.5f && Ref<int>(t.GetField("B"))(p) == -7 && Ref<bool>(t.GetField("C"))(p) && Ref<Vector2>(t.GetField("D"))(p) == p.D && ReferenceEquals(Ref<string>(t.GetField("E"))(p), p.E);
                Ref<float>(t.GetField("A"))(p) = 4f; if (!ok || p.A != 4f) state = -1;
            }
            catch (Exception ex) { state = -1; Lg.I("[필드 읽기] 예전 방식으로: " + ex.Message); }
            return state > 0;
        }
        internal static AccessTools.FieldRef<object, T> Ref<T>(FieldInfo f)
        {
            if (!Ready() || f.IsStatic || f.DeclaringType.IsValueType) return AccessTools.FieldRefAccess<object, T>(f);
            return new Slot<T> { At = UnsafeUtility.GetFieldOffset(f) }.Get;
        }
    }

    // 켜져 있지만 화면을 전혀 바꾸지 않는 필터(세기 0, 화면 밖에 있는 검은 띠, 값이 기본인 색 보정)를 그리는 동안만 쉬게 한다.
    // 맵은 필터를 끄는 대신 세기를 0 으로 두는 일이 많다: scam 은 늘 평균 2.2개, Lost 1.9개, Windflower 1.4개(2026-12-23 표본). 하나가 화면 전체를 한 번 이상 읽고 쓴다.
    // 근거: 필터 셰이더의 식이 그 값에서 정확히 원본 픽셀을 낸다(mad(세기, 효과-원본, 원본) 꼴, 또는 모든 표본이 같은 자리). 규칙마다 게임 안에서 무작위 그림으로 바이트 대조한다(filterrest prove).
    // 유니티는 필터를 컴포넌트 차례로 부르고 켜고 끄는 차례와 상관없다(filterorder 시험). 그래서 끈 필터만 정확히 빠진다.
    // 게임 코드는 enabled 를 읽고 쓰므로(필터 이벤트) 카메라가 그리기 시작할 때 끄고 그리기가 끝나면 바로 되돌린다: 게임이 보는 상태는 늘 원래 그대로다.
    // 알파: 필터 대부분은 알파에 1 을 쓴다. 쉬게 해서 뒤 필터나 마지막 그림의 알파가 달라지면 그런 필터 하나는 깨워 둔다(Plan).
    internal static unsafe class FilterRest
    {
        internal delegate bool Test(float[] v);
        internal sealed class Rule { internal string Type; internal bool One, Heavy; internal string[] Fields; internal float[] Example; internal Test Neutral; }
        internal sealed class Info { internal bool Filter, One, Asked, Depth; internal BarCut.Reach Reach; internal Rule Rule; internal AccessTools.FieldRef<object, float>[] F; internal AccessTools.FieldRef<object, int>[] I; internal AccessTools.FieldRef<object, Vector2>[] V; internal AccessTools.FieldRef<object, float> Time; internal AccessTools.FieldRef<object, Material> Mat; internal AccessTools.FieldRef<object, Shader> Shader; }
        internal sealed class Cam { internal ulong Z0, Z1; internal DepthTextureMode Held; internal int Turn; internal bool Raw, Fast, Same, Kept, Slow;   // Slow: 대조용(늘 원래 길로 처음부터)
            internal long GoAt; internal long[] List, Managed; internal byte[] Pick; internal int[] Word, First, Last; internal ulong On0, On1, Diff0, Diff1, Stale0, Stale1, R0, R1; internal readonly float[] InX = new float[128], InY = new float[128], OutX = new float[128], OutY = new float[128];   // Diff: 이번에 바뀐 필터, Stale: BarCut 이 마지막으로 계산한 뒤 바뀐 필터, R: 규칙이 있는 필터
            internal bool KeptEnabled; internal float Pw, Ph; internal int Iw, Ih; internal ulong A0, A1, B0, B1; internal Camera Camera; internal GameObject Go; internal int Count; internal MonoBehaviour[] Mb = new MonoBehaviour[0]; internal Info[] Info = new Info[0]; internal ulong E0, E1, N0, N1; internal int[] Plan; }

        // 검은 띠: 어두워지는 정도 = 1 - smoothstep((Size - 가운데에서의 거리) / Smooth). 화면에서 가장 먼 픽셀까지 1 이면 원본 그대로
        private static bool Bars(float size, float smooth, float far) => smooth >= 0 && size < 1e6f && size - far >= smooth * 1.0001f + 2e-5f;
        private const float Corner = 0.70711f;   // 셰이더는 한 축 거리도 (d,d) 의 길이로 재서 √2 배다: 가장자리 0.5 가 0.7071
        private static bool Once(float[] v) => v[0] > 0.10000f && v[0] < 0.29999f && Mathf.Round(v[0] / 0.2f) == 1 && v[1] >= 1e-3f && Fin(v[1]) && Near(v[2]) && Near(v[3]);
        private static bool Still(float[] v) => Math.Abs(v[0]) <= 0.001f && Math.Abs(v[1]) <= 0.001f && v[2] >= 2 && v[2] <= 16;
        private static bool Fin(float x) => x > -1e6f && x < 1e6f;
        private static bool Near(float x) => x >= -1 && x <= 1;               // (uv-c)*1+c 의 반올림이 한 픽셀의 1/512 보다 훨씬 작은 범위
        private static Rule R(string type, bool one, string fields, Test t, bool heavy = false, params float[] example) => new Rule { Example = example, Type = "CameraFilterPack" + type, One = one, Heavy = heavy, Fields = fields.Split(','), Neutral = t };
        private static readonly Rule[] Rules =
        {
            R("_TV_WideScreenHorizontal", true, "Size,Smooth", v => Bars(v[0], v[1], Corner)), R("_TV_WideScreenVertical", true, "Size,Smooth", v => Bars(v[0], v[1], Corner)),
            R("_TV_WideScreenHV", true, "Size,Smooth", v => Bars(v[0], v[1], Corner)), R("_TV_WideScreenCircle", true, "Size,Smooth", v => Bars(v[0], v[1], Corner)),
            R("_Color_GrayScale", true, "_Fade", v => v[0] == 0), R("Legacy_Color_GrayScale", true, "Intensity", v => v[0] == 0), R("_Color_Sepia", true, "_Fade", v => v[0] == 0), R("Legacy_Color_Sepia", true, "Intensity", v => v[0] == 0),
            R("_Color_Contrast", true, "Contrast", v => v[0] == 1), R("Legacy_Color_Contrast", true, "Contrast", v => v[0] == 1), R("_Color_BrightContrastSaturation", true, "Brightness,Saturation,Contrast", v => v[0] == 1 && v[1] == 1 && v[2] == 1),
            R("_Color_Noise", false, "Noise", v => v[0] == 0), R("_Color_Invert", false, "_Fade", v => v[0] == 0), R("_Color_Chromatic_Aberration", false, "Offset", v => v[0] == 0), R("Legacy_Color_Chromatic_Aberration", false, "Offset", v => v[0] == 0),
            R("_Colors_RgbClamp", false, "Red_Start,Green_Start,Blue_Start,RGB_Start,Red_End,Green_End,Blue_End,RGB_End", v => v[0] <= 0 && v[1] <= 0 && v[2] <= 0 && v[3] <= 0 && v[4] >= 1 && v[5] >= 1 && v[6] >= 1 && v[7] >= 1),
            R("_Noise_TV", false, "Fade", v => v[0] == 0), R("Legacy_Noise_TV", false, "Fade", v => v[0] == 0), R("_Noise_TV_2", false, "Fade,Fade_Additive,Fade_Distortion", v => v[0] == 0 && v[1] == 0 && v[2] == 0), R("_Noise_TV_3", false, "Fade,Fade_Additive,Fade_Distortion", v => v[0] == 0 && v[1] == 0 && v[2] == 0),
            R("Legacy_TV_CompressionFX", true, "Parasite", v => v[0] == 0), R("_TV_LED", true, "Fade,Size", v => v[0] == 0 && v[1] >= 1 && v[1] < 4096), R("_FX_Glitch3", false, "_Glitch,_Noise", v => v[0] == 0 && v[1] == 0),
            R("_TV_Chromatical2", true, "Aberration,Fade,ZoomFade,ZoomSpeed", v => v[2] == 0 && (v[0] == 0 || v[1] == 0) && Fin(v[0]) && Near(v[1] * 0.25f) && Fin(v[3])),
            R("_Edge_Edge_filter", false, "RedAmplifier,GreenAmplifier,BlueAmplifier", v => v[0] == 0 && v[1] == 0 && v[2] == 0), R("_Distortion_Noise", false, "Distortion", v => v[0] == 0),
            R("_Distortion_Twist", false, "Distortion,Size,CenterX,CenterY", v => v[0] == 0 && (v[1] >= 1e-3f || v[1] <= -1e-3f) && Fin(v[1]) && Near(v[2]) && Near(v[3])), R("_FX_Screens", false, "Tiles,PosX,PosY,Speed", v => v[0] == 0 && v[1] == 0 && v[2] == 0 && Fin(v[3])),
            R("_Distortion_FishEye", true, "Distortion", v => v[0] == 0.5f), R("Legacy_Distortion_FishEye", true, "Distortion", v => v[0] == 0.5f), R("_EXTRA_Rotation", false, "Rotation,PositionX,PositionY", v => v[0] == 0 && v[1] == 0.5f && v[2] == 0.5f),
            R("_Blur_Radial", false, "Intensity,MovX,MovY", v => v[0] == 0 && Near(v[1]) && Near(v[2]), true), R("_Blur_Radial_Fast", false, "Intensity,MovX,MovY", v => v[0] == 0 && Near(v[1]) && Near(v[2]), true),
            // 거리 0: 같은 텍셀을 Level 번 더해 Level 로 나눈다. 0.001 픽셀까지는 표본 자리가 반올림(1/256 텍셀)으로 텍셀 한가운데에 붙는다
            R("_Blur_DitherOffset", false, "Distance.x,Distance.y,Level", Still, true, 0, 0, 16), R("_Blur_Dithering2x2", false, "Distance.x,Distance.y,Level", Still, true, 0, 0, 4), R("_Blur_Noise", false, "Distance.x,Distance.y,Level", Still, true, 0, 0, 2),
            // 게임이 _Size 를 0.2 단위로 반올림해 넘기고 셰이더는 0.2 씩 _Size 까지 돈다: 0.2 면 제자리 한 번 읽어 0.2*5=1 로 나눔(맵 제작기 기본값 0.10001 이 여기다)
            R("Legacy_Blur_Focus", true, "_Size,_Eyes,CenterX,CenterY", Once, true, 0.10001f, 2, 0, 0), R("_Blur_Focus", true, "_Size,_Eyes,CenterX,CenterY", Once, true, 0.10001f, 2, 0, 0),
            // 한 자리만 읽는 17번의 평균(두 묶음 모두), 흩어짐 0
            R("Legacy_Pixelisation_OilPaint", true, "Value", v => v[0] == 0, true, 0),
            R("_FX_EarthQuake", true, "X,Y,Speed", v => v[0] == 0 && v[1] == 0 && Fin(v[2]), false, 0, 0, 15), R("_Colors_Brightness", true, "_Brightness", v => v[0] == 1, false, 1), R("_Color_Switching", true, "Color", v => v[0] == 0, false, 0),
            R("_Colors_Adjust_FullColors", true, "Red_R,Red_G,Red_B,Red_Constant,Green_R,Green_G,Green_B,Green_Constant,Blue_R,Blue_G,Blue_B,Blue_Constant", v => v[0] == 100 && v[1] == 0 && v[2] == 0 && v[3] == 0 && v[4] == 0 && v[5] == 100 && v[6] == 0 && v[7] == 0 && v[8] == 0 && v[9] == 0 && v[10] == 100 && v[11] == 0, false, 100, 0, 0, 0, 0, 100, 0, 0, 0, 0, 100, 0),
            R("_TV_BrokenGlass", true, "Broken_Small,Broken_Medium,Broken_High,Broken_Big,LightReflect", v => v[0] == 0 && v[1] == 0 && v[2] == 0 && v[3] == 0 && Fin(v[4]), false, 0, 0, 0, 0, 0.002f),
            R("_TV_BrokenGlass2", true, "Bullet_1,Bullet_2,Bullet_3,Bullet_4,Bullet_5,Bullet_6,Bullet_7,Bullet_8,Bullet_9,Bullet_10,Bullet_11,Bullet_12", v => { for (int k = 0; k < 12; k++) if (v[k] != 0) return false; return true; }, false, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0),
            R("_Blur_Movie", false, "Radius,Factor,FastFilter", v => v[0] >= 0 && v[0] <= 0.02f && v[1] >= 0 && Fin(v[1]) && v[2] == 1, true), R("Legacy_Blur_GaussianBlur", true, "Size", v => v[0] == 0, true), R("Legacy_Blur_Blurry", true, "Amount,FastFilter", v => v[0] == 0 && v[1] == 1, true),
            R("Legacy_Light_Water2", false, "Intensity,Speed,Speed_X,Speed_Y", v => v[0] == 0 && Fin(v[1]) && Fin(v[2]) && Fin(v[3])), R("_Light_Water2", false, "Intensity,Speed,Speed_X,Speed_Y", v => v[0] == 0 && Fin(v[1]) && Fin(v[2]) && Fin(v[3])),
            R("_Glow_Glow", true, "Intensity,FastFilter,Precision", v => v[0] == 0 && v[1] > 1 && v[2] > 1e-3f, true), R("_Glow_Glow_Color", true, "Intensity,FastFilter,Precision", v => v[0] == 0 && v[1] > 1 && v[2] > 1e-3f, true),
            R("_Film_Grain", false, "Value", v => v[0] == 0), R("Legacy_Film_Grain", false, "Value", v => v[0] == 0), R("_Drawing_Manga_FlashWhite", false, "Intensity,Speed,Size,PosX,PosY", v => v[0] == 0 && Fin(v[1]) && Fin(v[2]) && Fin(v[3]) && Fin(v[4])),
            R("_Sharpen_Sharpen", false, "Value2,Value", v => v[0] == 0 && Fin(v[1])), R("Legacy_Sharpen_Sharpen", false, "Value2,Value", v => v[0] == 0 && Fin(v[1])),
            new Rule { Type = "VideoBloom", Example = new float[0], Fields = new[] { "MasterAmount", "MediumAmount", "LargeAmount" }, Neutral = v => v[0] == 0 || v[1] == 0 && v[2] == 0 },   // 게임 코드가 이때 그냥 복사한다
        };
        // 모든 패스가 알파에 1 을 쓰고 원본 알파를 읽지 않는 필터(셰이더 기계어를 훑어 뽑음, shaderlab/alphaclass.py). 여기 없으면 알파를 읽는다고 본다
        private const string OneNew = "AAA_SuperComputer AAA_SuperHexagon AAA_WaterDrop Alien_Vision Antialiasing_FXAA Atmosphere_Snow_8bits Blizzard Blur_BlurHole Blur_Blurry Blur_Focus Blur_GaussianBlur Blur_Tilt_Shift Blur_Tilt_Shift_Hole Blur_Tilt_Shift_V Color_BrightContrastSaturation Color_Contrast Color_GrayScale Color_Sepia Color_Switching Colors_Adjust_FullColors Colors_Brightness Colors_DarkColor Colors_NewPosterize Distortion_Aspiration Distortion_Dissipation Distortion_FishEye Drawing_BluePrint Drawing_Comics Drawing_Crosshatch Drawing_Curve Drawing_EnhancedComics Drawing_Lines Drawing_Manga3 Drawing_Paper Drawing_Paper2 Drawing_Paper3 Edge_Golden Edge_Sigmoid Edge_Sobel EyesVision_1 EyesVision_2 FX_8bits FX_8bits_gb FX_Ascii FX_EarthQuake FX_Funk FX_Glitch2 FX_Hexagon_Black FX_Hypno FX_InverChromiLum FX_Mirror FX_Spot FX_ZebraColor Film_ColorPerfection Glow_Glow Glow_Glow_Color Light_Rainbow Light_Rainbow2 NightVisionFX Oculus_NightVision3 OldFilm_Cutting1 OldFilm_Cutting2 Pixel_Pixelisation Pixelisation_Dot Real_VHS Retro_Loading Special_Bubble TV_50 TV_80 TV_ARCADE TV_ARCADE_2 TV_ARCADE_3 TV_ARCADE_Fast TV_BrokenGlass TV_BrokenGlass2 TV_Chromatical TV_Chromatical2 TV_CompressionFX TV_Distorted TV_LED TV_Old TV_Old_Movie TV_PlanetMars TV_Rgb TV_Tiles TV_VHS_Rewind TV_Vcr TV_Video3D TV_Vintage TV_WideScreenCircle TV_WideScreenHV TV_WideScreenHorizontal TV_WideScreenVertical VHS_Tracking Vision_Aura Vision_AuraDistortion Vision_Crystal Vision_Drost Vision_Plasma Vision_Psycho Vision_Rainbow Vision_Tunnel Vision_Warp Vision_Warp2";
        private const string OneOld = "AAA_WaterDrop Atmosphere_Snow_8bits Blizzard Blur_Blurry Blur_Focus Blur_GaussianBlur Color_Contrast Color_GrayScale Color_Invert Color_Sepia Distortion_FishEye Drawing_Paper FX_8bits_gb FX_Funk FX_Hexagon_Black Pixel_Pixelisation Real_VHS TV_50 TV_80 TV_ARCADE TV_CompressionFX TV_LED TV_Video3D";

        internal static bool Enabled; private static bool installed, failed, window; private static string why = "";
        private static readonly Dictionary<Type, Info> infos = new Dictionary<Type, Info>(); private static readonly Dictionary<string, Rule> rules = new Dictionary<string, Rule>(); private static readonly HashSet<string> ones = new HashSet<string>();
        internal static Cam[] cams = { new Cam(), new Cam(), new Cam() }; private static readonly List<MonoBehaviour> scan = new List<MonoBehaviour>(); private static readonly float[] v = new float[16];
        private static MonoBehaviour[] resting = new MonoBehaviour[16]; private static int count;
        internal static bool Force;   // 시험: 멈춘 장면에서도 돌게
        internal static long Frames, Rested, KeptForAlpha, Plans, Ticks; internal static bool Timing;
        private struct FilterRestBegin { } private struct FilterRestEnd { }

        internal static void Tick()
        {
            var c = Main.Config; if (!installed && !failed && c != null && c.BarCut && !Resilience.SafeMode) Install(); bool on = c != null && c.FilterRest && !Resilience.SafeMode && !Resilience.Off("FilterRest") && !failed;
            if (on == Enabled) return; if (on && !installed) Install(); Enabled = on && installed; if (!Enabled) { Wake(); DepthBack(); }
        }
        internal static void Install()
        {
            if (installed) return;
            RawField.Ready();
            try
            {
                foreach (var r in Rules) rules[r.Type] = r; foreach (var n in OneNew.Split(' ')) ones.Add("CameraFilterPack_" + n); foreach (var n in OneOld.Split(' ')) ones.Add("CameraFilterPackLegacy_" + n);
                AddLoop(); Camera.onPreCull += PreCull; installed = true;
            }
            catch (Exception e) { Fail(e); }
        }
        private static void Fail(Exception e) { failed = true; Enabled = false; why = e.GetType().Name + " " + e.Message; Wake(); Lg.I("[쉬는 필터] 끔: " + why); }
        internal static void Shutdown() { Enabled = false; Wake(); DepthBack(); if (!installed) return; Camera.onPreCull -= PreCull; RemoveLoop(); installed = false; infos.Clear(); foreach (var c in cams) { c.Camera = null; c.Go = null; c.Mb = new MonoBehaviour[0]; c.Info = new Info[0]; c.Plan = null; } }

        private static void AddLoop()
        {
            var root = PlayerLoop.GetCurrentPlayerLoop(); var subs = root.subSystemList; bool done = false;
            for (int i = 0; i < subs.Length && !done; i++)
            {
                if (subs[i].subSystemList == null) continue; var list = new List<PlayerLoopSystem>(subs[i].subSystemList); list.RemoveAll(s => s.type == typeof(FilterRestBegin) || s.type == typeof(FilterRestEnd)); int at = list.FindIndex(s => s.type == typeof(UnityEngine.PlayerLoop.PostLateUpdate.FinishFrameRendering)); if (at < 0) continue;
                list.Insert(at + 1, new PlayerLoopSystem { type = typeof(FilterRestEnd), updateDelegate = End }); list.Insert(at, new PlayerLoopSystem { type = typeof(FilterRestBegin), updateDelegate = Begin }); subs[i].subSystemList = list.ToArray(); done = true;
            }
            if (!done) throw new InvalidOperationException("그리기 단계 없음"); root.subSystemList = subs; PlayerLoop.SetPlayerLoop(root);
        }
        private static void RemoveLoop()
        {
            var root = PlayerLoop.GetCurrentPlayerLoop(); var subs = root.subSystemList; for (int i = 0; i < subs.Length; i++) if (subs[i].subSystemList != null) subs[i].subSystemList = Array.FindAll(subs[i].subSystemList, s => s.type != typeof(FilterRestBegin) && s.type != typeof(FilterRestEnd));
            root.subSystemList = subs; PlayerLoop.SetPlayerLoop(root);
        }
        private static int turn; private static bool fuse; private static void Begin() { turn++; if (count > 0) Wake(); if (!(Hitch.Playing || Force)) { DepthBack(); return; } if (BarCut.Enabled) BarCut.Begin(); fuse = FilterFuse.On; if (!Enabled) { DepthBack(); return; } window = true; Frames++; }
        private static void End() { window = fuse = false; FilterFuse.End(); if (count > 0) Wake(); if (BarCut.Window) BarCut.End(); }
        private static void Wake()
        {
            for (int i = 0; i < count; i++) { var m = resting[i]; resting[i] = null; try { if (m) m.enabled = true; } catch (Exception e) { why = e.Message; } } count = 0;
        }

        private static void PreCull(Camera camera)
        {
            FilterFuse.End(); if (BarCut.Window) BarCut.PreCull(camera); if (!window && !fuse) return; var game = scrCamera.instance; if (!game) return; Cam c; if (ReferenceEquals(camera, game.camobj)) c = cams[0]; else if (ReferenceEquals(camera, game.BGcam)) c = cams[1]; else return;
            long t0 = Timing ? System.Diagnostics.Stopwatch.GetTimestamp() : 0; try { if (window) Rest(c, camera); if (fuse && (c.Turn == turn || Look(c, camera))) FilterFuse.PreCull(ReferenceEquals(c, cams[0]) ? 0 : 1, c); } catch (MissingReferenceException) { c.Count = -1; c.Kept = false; } catch (Exception e) { Fail(e); } if (Timing) Ticks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
        }
        // ---- 아무도 읽지 않는 깊이 그림 쉬기 (2026-12-27) ----
        // 카메라 모션 블러 같은 필터는 처음 켜질 때 카메라에 "깊이 그림도 그려라"를 켜고, 필터가 꺼져도 그대로 둔다. 그 뒤로 엔진은 곡이 끝날 때까지 매 프레임 화면 크기의 깊이 그림을
        // 따로 준비한다(12맵 중 9맵, 가벼운 구간 메인 스레드 평균 12us·무거운 구간 22us + 렌더 스레드·GPU). 게임의 셰이더 459개 중 깊이 그림을 읽는 것은 23개뿐이고 모두 화면 필터다
        // (shaderlab/scripts/depth_readers.py). 이번 프레임에 실제로 그릴 필터 가운데 읽는 것이 없으면 그 표시를 내려 두고, 하나라도 있으면 그리기 전에 원래대로 돌려놓는다. 모르는 필터는 읽는다고 본다.
        internal static bool DepthRest = true; internal static long DepthFrames, DepthSkipped, DepthTurns;
        private static bool ReadsDepth(Type t)
        {
            var n = t.Name; if (!t.Assembly.GetName().Name.StartsWith("Assembly-CSharp")) return true; if (n == "VideoBloom" || n == "ScreenTile" || n == "ScreenScroll") return false; if (!n.StartsWith("CameraFilterPack")) return true;
            return n.Contains("_3D_") || n.Contains("Atmosphere_Fog") || n.Contains("Rain_Pro_3D") || n.Contains("Blend2Camera") || n.Contains("DeepOilPaint") || n.Contains("Deep_OilPaint");
        }
        private static void DepthLook(Cam c, Camera camera, bool known)
        {
            DepthFrames++; if (!DepthRest || !known || ((c.A0 & c.Z0) | (c.A1 & c.Z1)) != 0 || camera.commandBufferCount > CutDraw.Buffers(camera) + BlurLean.Buffers(camera)) {   // 남이 단 명령 버퍼는 깊이 그림을 읽을 수 있다
                if (c.Held != DepthTextureMode.None) { DepthBack(c); DepthTurns++; } return; }
            var mode = camera.depthTextureMode; if (mode == DepthTextureMode.None) { if (c.Held != DepthTextureMode.None) DepthSkipped++; return; }
            c.Held |= mode; camera.depthTextureMode = DepthTextureMode.None; DepthTurns++; DepthSkipped++;
        }
        private static void DepthBack() { foreach (var c in cams) DepthBack(c); }
        private static void DepthBack(Cam c) { if (c.Held == DepthTextureMode.None) return; var m = c.Held; c.Held = DepthTextureMode.None; if (c.Camera) c.Camera.depthTextureMode |= m; }

        private static void Rest(Cam c, Camera camera)
        {
            bool known = c.Turn == turn || Look(c, camera); DepthLook(c, camera, known); if (!known || (c.N0 | c.N1) == 0) return; var plan = c.Plan; for (int k = 0; k < plan.Length; k++) Sleep(c.Mb[plan[k]], c.Info[plan[k]]); Rested += plan.Length;
        }
        // 지금 켜진 필터와 그중 쉬게 할 것을 고른다. A0/A1: 실제로 그릴 필터
        private static int Low(ulong bit) { int n = 0; if ((bit & 0xffffffff) == 0) { n = 32; bit >>= 32; } if ((bit & 0xffff) == 0) { n += 16; bit >>= 16; } if ((bit & 0xff) == 0) { n += 8; bit >>= 8; } if ((bit & 0xf) == 0) { n += 4; bit >>= 4; } if ((bit & 3) == 0) { n += 2; bit >>= 2; } return (bit & 1) == 0 ? n + 1 : n; }
        internal static bool Look(Cam c, Camera camera)
        {
            c.Turn = turn; if (!ReferenceEquals(c.Camera, camera)) { DepthBack(c); c.Camera = camera; c.Go = camera.gameObject; c.Count = -1; } ulong e0 = 0, e1 = 0, n0 = 0, n1 = 0; int got = c.Fast && c.Count >= 0 ? Poll(c, ref e0, ref e1) : 0; bool polled = got != 0; c.Same = got == 2 && c.Kept && c.KeptEnabled == Enabled; if (c.Same) return true;   // 켜진 필터도 읽는 값도 지난 프레임과 같다
            bool part = polled && c.Kept && c.KeptEnabled == Enabled; ulong was0 = c.N0, was1 = c.N1; c.Kept = polled; c.KeptEnabled = Enabled; if (!polled) { c.Stale0 = c.Stale1 = ~0UL; }
            if (!polled) { int n = c.Go.GetComponentCount(); if (n != c.Count || c.Fast) Scan(c, n); } var mb = c.Mb; var info = c.Info; bool raw = c.Raw; if (mb.Length > 128) { c.Kept = false; c.N0 = c.N1 = c.A0 = c.A1 = 0; return false; }
            if (part)   // 바뀐 필터만 다시 묻는다
            {
                n0 = was0 & e0 & ~c.Diff0; n1 = was1 & e1 & ~c.Diff1; if (Enabled) for (int h = 0; h < 2; h++) for (ulong left = h == 0 ? e0 & c.Diff0 & c.R0 : e1 & c.Diff1 & c.R1; left != 0; left &= left - 1) { ulong bit = left & (0 - left); int i = h * 64 + Low(bit); if (Neutral(mb[i], info[i])) if (h == 0) n0 |= bit; else n1 |= bit; }
            }
            else for (int i = 0; i < mb.Length; i++)
            {
                ulong bit = 1UL << (i & 63); if (polled) { if (((i < 64 ? e0 : e1) & bit) == 0) continue; } else { if (!(raw ? EngineRead.BehaviourEnabled(mb[i]) : mb[i].enabled)) continue; if (i < 64) e0 |= bit; else e1 |= bit; }
                if (Enabled && info[i].Rule != null && Neutral(mb[i], info[i])) { if (i < 64) n0 |= bit; else n1 |= bit; }
            }
            if ((n0 | n1) == 0) { c.N0 = c.N1 = 0; c.Plan = null; c.A0 = e0; c.A1 = e1; return true; }
            if (c.Plan == null || e0 != c.E0 || e1 != c.E1 || n0 != c.N0 || n1 != c.N1) { c.E0 = e0; c.E1 = e1; c.N0 = n0; c.N1 = n1; c.Plan = Plan(c); Plans++; c.A0 = e0; c.A1 = e1; foreach (int k in c.Plan) if (k < 64) c.A0 &= ~(1UL << k); else c.A1 &= ~(1UL << (k & 63)); }
            return true;
        }
        [System.Runtime.InteropServices.DllImport("sfnative", CallingConvention = System.Runtime.InteropServices.CallingConvention.StdCall)] private static extern int sf_filter_poll(long go, long* list, byte* pick, int n, long* managed, int* word, int* first, int* last, ulong* bits);
        // 목록이 그대로면 켜진 필터를 한꺼번에. 카메라가 지워졌으면(주소 0) 원래 길로
        private static int Poll(Cam c, ref ulong e0, ref ulong e1)
        {
            if (EngineRead.Ptr(c.Go) != c.GoAt || c.GoAt == 0) return 0; int got; ulong* bits = stackalloc ulong[4]; bits[0] = c.On0; bits[1] = c.On1; fixed (long* list = c.List, managed = c.Managed) fixed (byte* pick = c.Pick) fixed (int* word = c.Word, first = c.First, last = c.Last) got = sf_filter_poll(c.GoAt, list, pick, c.List.Length, managed, c.Word.Length == 0 ? first : word, first, last, bits); if (got != 0) { e0 = c.On0 = bits[0]; e1 = c.On1 = bits[1]; c.Diff0 = bits[2]; c.Diff1 = bits[3]; c.Stale0 |= bits[2]; c.Stale1 |= bits[3]; } return got;
        }
        private static bool Neutral(MonoBehaviour m, Info i)
        {
            if (i.Shader != null && i.Shader(m) is null) return false;   // 아직 시작 전: 게임도 그냥 복사한다
            for (int k = 0; k < i.F.Length; k++) v[k] = i.F[k] != null ? i.F[k](m) : i.I[k] != null ? i.I[k](m) : i.Rule.Fields[k].EndsWith(".x") ? i.V[k](m).x : i.V[k](m).y; return i.Rule.Neutral(v);
        }
        private static void Sleep(MonoBehaviour m, Info i)
        {
            // 원래 그렸다면 했을 시계 진행(셰이더의 _TimeX). 꺼질 때 게임은 재질을 지운다: 잠깐 숨겨 두어 다시 켰을 때 그대로 쓰게 한다
            if (i.Time != null) { ref float t = ref i.Time(m); t += Time.deltaTime; if (t > 100f) t = 0f; }
            if (i.Mat != null) { ref var slot = ref i.Mat(m); var keep = slot; slot = null; try { m.enabled = false; } finally { slot = keep; } } else m.enabled = false;
            if (count == resting.Length) Array.Resize(ref resting, count * 2); resting[count++] = m;
        }
        private static void Scan(Cam c, int n)
        {
            c.Count = n; c.Plan = null; scan.Clear(); c.Go.GetComponents(scan); var mb = new List<MonoBehaviour>(); var info = new List<Info>(); foreach (var m in scan) { if (!m) continue; var i = Of(m.GetType()); if (i.Filter) { mb.Add(m); info.Add(i); } } scan.Clear(); c.Mb = mb.ToArray(); c.Info = info.ToArray(); c.Raw = !c.Slow; foreach (var m in c.Mb) c.Raw &= EngineRead.BehaviourOk(m);
            c.R0 = c.R1 = 0; for (int k = 0; k < c.Info.Length && k < 128; k++) if (c.Info[k].Rule != null) if (k < 64) c.R0 |= 1UL << k; else c.R1 |= 1UL << (k & 63);
            c.Z0 = c.Z1 = 0; for (int k = 0; k < c.Info.Length && k < 128; k++) if (c.Info[k].Depth) if (k < 64) c.Z0 |= 1UL << k; else c.Z1 |= 1UL << (k & 63);
            c.B0 = c.B1 = 0; for (int k = 0; k < c.Info.Length && k < 128; k++) if (c.Info[k].Reach != null && c.Info[k].Reach.Bar) if (k < 64) c.B0 |= 1UL << k; else c.B1 |= 1UL << (k & 63);   // 검은 띠 필터 자리
            c.Fast = c.Raw && SfNative.PollReady && EngineRead.ListOk && c.Mb.Length <= 128; if (!c.Fast) return; c.GoAt = EngineRead.Ptr(c.Go); c.List = new long[n]; c.Pick = new byte[n]; c.Managed = new long[c.Mb.Length]; int found = 0;
            for (int i = 0; i < n; i++) { long at = c.List[i] = EngineRead.Component(c.GoAt, i); c.Pick[i] = 0xff; for (int k = 0; k < c.Mb.Length; k++) if (EngineRead.Ptr(c.Mb[k]) == at) { c.Pick[i] = (byte)k; found++; } }
            for (int k = 0; k < c.Mb.Length; k++) c.Managed[k] = TileRest.Address(c.Mb[k]); c.On0 = c.On1 = 0; c.Kept = false; c.Fast = found == c.Mb.Length && Words(c);
        }
        // 규칙들이 읽는 값의 자리. 자리마다 리플렉션으로 읽은 값과 같은지 확인하고, 하나라도 다르면 원래 길로
        private static bool Words(Cam c)
        {
            var word = new List<int>(); c.First = new int[c.Mb.Length + 1]; const BindingFlags all = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            for (int k = 0; k < c.Mb.Length; k++)
            {
                c.First[k] = word.Count; var i = c.Info[k]; var t = c.Mb[k].GetType(); var names = new HashSet<string>(); if (i.Rule != null) foreach (var n in i.Rule.Fields) names.Add(n.Split('.')[0]); if (i.Reach != null) foreach (var n in i.Reach.Fields) names.Add(n.Split('.')[0]); if (names.Count > 0) names.Add("SCShader");
                foreach (var n in names)
                {
                    var f = t.GetField(n, all); if (f == null) { if (n == "SCShader") continue; return false; } int o = Unity.Collections.LowLevel.Unsafe.UnsafeUtility.GetFieldOffset(f); byte* at = (byte*)c.Managed[k] + o; var v = f.GetValue(c.Mb[k]); var ft = f.FieldType;
                    if (ft == typeof(float)) { float x = (float)v; if (*(int*)at != *(int*)&x) return false; word.Add(o); } else if (ft == typeof(int) || ft.IsEnum) { if (*(int*)at != Convert.ToInt32(v)) return false; word.Add(o); } else if (ft == typeof(bool)) { if (*at != 0 != (bool)v) return false; word.Add(o | 1 << 30); }
                    else if (ft == typeof(Vector2)) { var x = (Vector2)v; if (*(float*)at != x.x || *(float*)(at + 4) != x.y) return false; word.Add(o); word.Add(o + 4); } else if (!ft.IsValueType) { if (*(long*)at != (v is null ? 0 : TileRest.Address(v))) return false; word.Add(o); word.Add(o + 4); } else return false;
                }
            }
            c.First[c.Mb.Length] = word.Count; c.Word = word.ToArray(); c.Last = new int[Math.Max(1, word.Count)]; return true;
        }
        private static Info Of(Type t)
        {
            if (infos.TryGetValue(t, out var i)) return i; i = new Info(); infos[t] = i; const BindingFlags all = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            for (var b = t; b != null && b != typeof(MonoBehaviour); b = b.BaseType) if (b.GetMethod("OnRenderImage", all | BindingFlags.DeclaredOnly, null, new[] { typeof(RenderTexture), typeof(RenderTexture) }, null) != null) { i.Filter = true; break; }
            i.Depth = i.Filter && ReadsDepth(t); if (!i.Filter || !t.Assembly.GetName().Name.StartsWith("Assembly-CSharp")) return i; i.Reach = BarCut.For(t); i.One = ones.Contains(t.Name); if (!rules.TryGetValue(t.Name, out var r)) return i;
            var f = new AccessTools.FieldRef<object, float>[r.Fields.Length]; var n = new AccessTools.FieldRef<object, int>[r.Fields.Length]; var p = new AccessTools.FieldRef<object, Vector2>[r.Fields.Length];
            for (int k = 0; k < f.Length; k++) { var x = t.GetField(r.Fields[k].Split('.')[0], all); if (x == null) return i; if (x.FieldType == typeof(float)) f[k] = RawField.Ref<float>(x); else if (x.FieldType == typeof(int)) n[k] = RawField.Ref<int>(x); else if (x.FieldType == typeof(Vector2)) p[k] = RawField.Ref<Vector2>(x); else return i; }
            if (t.Name != "VideoBloom")
            {
                var time = t.GetField("TimeX", all); var mat = t.GetField("SCMaterial", all); var sh = t.GetField("SCShader", all); if (time != null && time.FieldType != typeof(float) || mat?.FieldType != typeof(Material) || sh?.FieldType != typeof(Shader)) return i;
                if (time != null) i.Time = RawField.Ref<float>(time); i.Mat = RawField.Ref<Material>(mat); i.Shader = RawField.Ref<Shader>(sh); if (r.One) i.One = true;
            }
            i.F = f; i.I = n; i.V = p; i.Rule = r; return i;
        }
        // 어느 필터를 쉬게 할지. 원래 사슬과 줄인 사슬의 알파를 나란히 따라가(0 장면 그대로, 1 전부 1, 그 밖 이름표) 알파를 읽는 필터 앞과 맨 끝에서 다르면 알파에 1 을 쓰는 필터 하나를 깨워 둔다
        private static int[] Plan(Cam c)
        {
            int n = c.Mb.Length; var rest = new bool[n]; for (int i = 0; i < n; i++) rest[i] = Bit(c.N0, c.N1, i);
            while (true)
            {
                int real = 0, ours = 0, name = 2, wake = -1; bool bad = false;
                for (int i = 0; i <= n; i++)
                {
                    if (i < n && !Bit(c.E0, c.E1, i)) continue; bool one = i < n && c.Info[i].One;
                    if (i < n && rest[i]) { if (one) { real = 1; if (wake < 0 || !c.Info[i].Rule.Heavy) wake = i; } continue; }
                    if (one) { real = ours = 1; wake = -1; continue; }
                    if (real != ours) { bad = true; break; } if (i < n) { real = ours = name++; wake = -1; }
                }
                if (!bad) break; rest[wake] = false; KeptForAlpha++;
            }
            var list = new List<int>(); for (int i = 0; i < n; i++) if (rest[i]) list.Add(i); return list.ToArray();
        }
        internal static bool Bit(ulong a, ulong b, int i) => (((i < 64 ? a : b) >> (i & 63)) & 1) != 0;

        internal static string State()
        {
            var sb = new System.Text.StringBuilder("켬 " + Enabled + (failed ? " 실패 " + why : "") + " | 프레임 " + Frames + ", 쉬게 함 " + Rested + " (프레임당 " + (Frames > 0 ? (Rested / (double)Frames).ToString("0.00") : "-") + "), 묶음 다시 정함 " + Plans + ", 알파 때문에 깨움 " + KeptForAlpha);
            if (Timing && Frames > 0) sb.Append(", 고르고 끄는 데 프레임당 ").Append((Ticks * 1e6 / System.Diagnostics.Stopwatch.Frequency / Frames).ToString("0.0")).Append("us");
            foreach (var c in cams) if (c.Camera && c.Plan != null) { sb.Append(" | ").Append(c.Camera.name).Append(' ').Append(c.Mb.Length).Append(c.Fast ? "개:" : "개(느린 읽기):"); foreach (int k in c.Plan) sb.Append(' ').Append(c.Mb[k].GetType().Name.Replace("CameraFilterPack", "")); }
            sb.Append(" | 깊이 그림 ").Append(DepthRest ? "쉬기 켬" : "쉬기 끔").Append(" 본 것 ").Append(DepthFrames).Append(" 쉼 ").Append(DepthSkipped).Append(" 바꿈 ").Append(DepthTurns); foreach (var c in cams) if (c.Camera) sb.Append(' ').Append(c.Camera.name).Append('=').Append(c.Camera.depthTextureMode).Append('/').Append(c.Held).Append("(버퍼 ").Append(c.Camera.commandBufferCount).Append('-').Append(CutDraw.Buffers(c.Camera) + BlurLean.Buffers(c.Camera)).Append(')');
            return sb.ToString();
        }
#if DEV || AUTOTEST
        // 바로 읽은 값과 리플렉션으로 읽은 값을 나란히: filterrest fields
        private static string Fields()
        {
            int n = 0, bad = 0, kinds = 0; string first = ""; const BindingFlags all = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic; var seen = new HashSet<Type>();
            void Same(Type t, string name, object x, object y) { n++; if (Equals(x, y)) return; bad++; if (first.Length == 0) first = t.Name + "." + name + " " + x + "/" + y; }
            foreach (var c in cams) for (int q = 0; c.Mb != null && q < c.Mb.Length; q++)
            {
                var m = c.Mb[q]; var i = c.Info[q]; if (!m) continue; var t = m.GetType(); if (seen.Add(t) && (i.Rule != null || i.Reach != null)) kinds++;
                if (i.Rule != null) { for (int k = 0; k < i.Rule.Fields.Length; k++) { var f = t.GetField(i.Rule.Fields[k].Split('.')[0], all); var v = f.GetValue(m); if (f.FieldType.IsEnum) v = Convert.ToInt32(v); Same(t, f.Name, i.F[k] != null ? i.F[k](m) : i.I[k] != null ? i.I[k](m) : (object)i.V[k](m), v); }
                    if (i.Time != null) Same(t, "TimeX", i.Time(m), t.GetField("TimeX", all).GetValue(m)); if (i.Mat != null) { n++; if (!ReferenceEquals(i.Mat(m), t.GetField("SCMaterial", all).GetValue(m))) bad++; } if (i.Shader != null) { n++; if (!ReferenceEquals(i.Shader(m), t.GetField("SCShader", all).GetValue(m))) bad++; } }
                if (i.Reach != null && i.Reach.Read != null) for (int k = 0; k < i.Reach.Fields.Length; k++) { var w = i.Reach.Fields[k].Split('.'); var v = t.GetField(w[0], all).GetValue(m); if (v is Vector2 u) v = w[1] == "x" ? u.x : u.y; else if (v is bool b) v = b ? 1f : 0f; else v = Convert.ToSingle(v); Same(t, i.Reach.Fields[k], i.Reach.Read[k](m), v); }
            }
            return "필드 " + (RawField.Ready() ? "바로 읽기" : "예전 방식") + ", 필터 종류 " + kinds + ", 대조 " + n + " 다름 " + bad + " " + first;
        }
        internal static string Command(string a)
        {
            if (a == "fields") return Fields();
            if (a == "on" || a == "off") { Main.Config.FilterRest = a == "on"; Tick(); } else if (a == "reset") { Frames = Rested = KeptForAlpha = Plans = Ticks = DepthFrames = DepthSkipped = DepthTurns = 0; } else if (a == "depth on" || a == "depth off") DepthRest = a == "depth on"; else if (a == "force" || a == "unforce") Force = a == "force"; else if (a == "time") { Timing = true; Frames = Rested = Ticks = 0; } else if (a.StartsWith("prove")) return Prove();
            return State();
        }
        // 규칙마다: 그 형식의 필터를 새로 하나 만들어 규칙이 받아들이는 여러 값(상관없는 값은 무작위)으로 무작위 그림을 거르고, 결과가 원본과 바이트까지 같은지 본다
        private static string Prove()
        {
            Install(); var rng = new System.Random(5); int w = Screen.width, h = Screen.height, bad = 0, done = 0; var raw = new byte[w * h * 4]; rng.NextBytes(raw); for (int i = 0; i < raw.Length / 2; i += 4) { int y = i / 4 / w, x = i / 4 % w; raw[i] = (byte)(x >> 3); raw[i + 1] = (byte)(y >> 2); raw[i + 2] = (byte)(x + y >> 4); }
            var tex = new Texture2D(w, h, TextureFormat.RGBA32, false); tex.LoadRawTextureData(raw); tex.Apply(); var src = RenderTexture.GetTemporary(w, h, 0); var dst = RenderTexture.GetTemporary(w, h, 0); var read = new Texture2D(w, h, TextureFormat.RGBA32, false); var log = new System.Text.StringBuilder(); var was = RenderTexture.active;
            byte[] Pixels(RenderTexture r) { RenderTexture.active = r; read.ReadPixels(new Rect(0, 0, w, h), 0, 0, false); return read.GetRawTextureData(); }
            Graphics.Blit(tex, src); var want = Pixels(src); const BindingFlags all = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic; float[] snap = { 0, 0, 0, 0.5f, 1, 1 };
            foreach (var r in Rules)
            {
                var t = TypeNames.Find(r.Type); if (t == null || r.Type == "VideoBloom") { log.Append(" [").Append(r.Type).Append(" 건너뜀]"); continue; }
                var statics = new List<KeyValuePair<FieldInfo, object>>(); foreach (var f in t.GetFields(all)) if (f.IsStatic && !f.IsLiteral && !f.IsInitOnly) statics.Add(new KeyValuePair<FieldInfo, object>(f, f.GetValue(null)));
                var go = new GameObject("StutterFix.FilterRest"); int n = 0; long color = 0, alpha = 0; int most = 0;
                try
                {
                    go.AddComponent<Camera>().enabled = false; var m = (MonoBehaviour)go.AddComponent(t); AccessTools.DeclaredMethod(t, "Start")?.Invoke(m, null); var info = Of(t); if (info.Rule == null) { log.Append(" [").Append(r.Type).Append(" 필드 다름]"); bad++; continue; }
                    var draw = AccessTools.DeclaredMethod(t, "OnRenderImage"); var args = new object[] { src, dst };
                    for (int tries = 0; tries < 200000 && n < 10; tries++)
                    {
                        foreach (var f in t.GetFields(BindingFlags.Instance | BindingFlags.Public))
                        {
                            bool key = Array.IndexOf(r.Fields, f.Name) >= 0; float x = key && rng.NextDouble() < 0.75 ? snap[rng.Next(snap.Length)] : (float)(rng.NextDouble() * 3 - 0.5);
                            if (f.FieldType == typeof(float)) f.SetValue(m, x); else if (f.FieldType == typeof(int)) f.SetValue(m, rng.Next(1, 9)); else if (f.FieldType == typeof(Color)) f.SetValue(m, new Color((float)rng.NextDouble(), (float)rng.NextDouble(), (float)rng.NextDouble(), 1));
                        }
                        if (r.Example.Length > 0) for (int k = 0; k < r.Fields.Length; k++)
                            {
                                var part = r.Fields[k].Split('.'); var f = t.GetField(part[0], all); float x = r.Example[k]; if (f.FieldType == typeof(int)) f.SetValue(m, r.Fields[k] == "Level" ? rng.Next(2, 17) : (int)x); else if (f.FieldType == typeof(float)) f.SetValue(m, x);
                                else { var p = (Vector2)f.GetValue(m); float s = n < 3 ? 0 : (float)(rng.NextDouble() * 0.002 - 0.001); if (part[1] == "x") p.x = s; else p.y = s; f.SetValue(m, p); }
                            }
                        if (!Neutral(m, info)) continue; if (info.Time != null) info.Time(m) = (float)(rng.NextDouble() * 99); draw.Invoke(m, args); var got = Pixels(dst); n++;
                        for (int i = 0; i < got.Length; i++) { int d = Math.Abs(got[i] - ((i & 3) == 3 && r.One ? 255 : want[i])); if (d == 0) continue; if ((i & 3) == 3) alpha++; else color++; if (d > most) most = d; }
                    }
                }
                finally { UnityEngine.Object.DestroyImmediate(go); foreach (var s in statics) s.Key.SetValue(null, s.Value); }
                done++; bool ok = n > 0 && color == 0 && alpha == 0; if (!ok) bad++; log.Append(ok ? " " : " !!").Append(r.Type.Replace("CameraFilterPack", "")).Append('=').Append(n).Append(ok ? "" : "판 색 " + color + " 알파 " + alpha + " 최대 " + most);
            }
            RenderTexture.active = was; RenderTexture.ReleaseTemporary(src); RenderTexture.ReleaseTemporary(dst); UnityEngine.Object.Destroy(tex); UnityEngine.Object.Destroy(read);
            return "규칙 " + done + "개 대조(" + w + "x" + h + "), 다름 " + bad + "개:" + log;
        }
#endif
    }
}
