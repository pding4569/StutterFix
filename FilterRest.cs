using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.LowLevel;

namespace StutterFix
{
    // 켜져 있지만 화면을 전혀 바꾸지 않는 필터(세기 0, 화면 밖에 있는 검은 띠, 값이 기본인 색 보정)를 그리는 동안만 쉬게 한다.
    // 맵은 필터를 끄는 대신 세기를 0 으로 두는 일이 많다: scam 은 늘 평균 2.2개, Lost 1.9개, Windflower 1.4개(2026-12-23 표본). 하나가 화면 전체를 한 번 이상 읽고 쓴다.
    // 근거: 필터 셰이더의 식이 그 값에서 정확히 원본 픽셀을 낸다(mad(세기, 효과-원본, 원본) 꼴, 또는 모든 표본이 같은 자리). 규칙마다 게임 안에서 무작위 그림으로 바이트 대조한다(filterrest prove).
    // 유니티는 필터를 컴포넌트 차례로 부르고 켜고 끄는 차례와 상관없다(filterorder 시험). 그래서 끈 필터만 정확히 빠진다.
    // 게임 코드는 enabled 를 읽고 쓰므로(필터 이벤트) 카메라가 그리기 시작할 때 끄고 그리기가 끝나면 바로 되돌린다: 게임이 보는 상태는 늘 원래 그대로다.
    // 알파: 필터 대부분은 알파에 1 을 쓴다. 쉬게 해서 뒤 필터나 마지막 그림의 알파가 달라지면 그런 필터 하나는 깨워 둔다(Plan).
    internal static class FilterRest
    {
        private delegate bool Test(float[] v);
        private sealed class Rule { internal string Type; internal bool One, Heavy; internal string[] Fields; internal Test Neutral; }
        private sealed class Info { internal bool Filter, One; internal Rule Rule; internal AccessTools.FieldRef<object, float>[] F; internal AccessTools.FieldRef<object, int>[] I; internal AccessTools.FieldRef<object, float> Time; internal AccessTools.FieldRef<object, Material> Mat; internal AccessTools.FieldRef<object, Shader> Shader; }
        private sealed class Cam { internal Camera Camera; internal GameObject Go; internal int Count; internal MonoBehaviour[] Mb = new MonoBehaviour[0]; internal Info[] Info = new Info[0]; internal ulong E0, E1, N0, N1; internal int[] Plan; }

        // 검은 띠: 어두워지는 정도 = 1 - smoothstep((Size - 가운데에서의 거리) / Smooth). 화면에서 가장 먼 픽셀까지 1 이면 원본 그대로
        private static bool Bars(float size, float smooth, float far) => smooth >= 0 && size < 1e6f && size - far >= smooth * 1.0001f + 2e-5f;
        private const float Corner = 0.70711f;   // 셰이더는 한 축 거리도 (d,d) 의 길이로 재서 √2 배다: 가장자리 0.5 가 0.7071
        private static bool Fin(float x) => x > -1e6f && x < 1e6f;
        private static bool Near(float x) => x >= -1 && x <= 1;               // (uv-c)*1+c 의 반올림이 한 픽셀의 1/512 보다 훨씬 작은 범위
        private static Rule R(string type, bool one, string fields, Test t, bool heavy = false) => new Rule { Type = "CameraFilterPack" + type, One = one, Heavy = heavy, Fields = fields.Split(','), Neutral = t };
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
            R("_Blur_Movie", false, "Radius,Factor,FastFilter", v => v[0] == 0 && v[1] >= 0 && Fin(v[1]) && v[2] == 1, true), R("Legacy_Blur_GaussianBlur", true, "Size", v => v[0] == 0, true), R("Legacy_Blur_Blurry", true, "Amount,FastFilter", v => v[0] == 0 && v[1] == 1, true),
            R("Legacy_Light_Water2", false, "Intensity,Speed,Speed_X,Speed_Y", v => v[0] == 0 && Fin(v[1]) && Fin(v[2]) && Fin(v[3])), R("_Light_Water2", false, "Intensity,Speed,Speed_X,Speed_Y", v => v[0] == 0 && Fin(v[1]) && Fin(v[2]) && Fin(v[3])),
            R("_Glow_Glow", true, "Intensity,FastFilter,Precision", v => v[0] == 0 && v[1] > 1 && v[2] > 1e-3f, true), R("_Glow_Glow_Color", true, "Intensity,FastFilter,Precision", v => v[0] == 0 && v[1] > 1 && v[2] > 1e-3f, true),
            R("_Film_Grain", false, "Value", v => v[0] == 0), R("Legacy_Film_Grain", false, "Value", v => v[0] == 0), R("_Drawing_Manga_FlashWhite", false, "Intensity,Speed,Size,PosX,PosY", v => v[0] == 0 && Fin(v[1]) && Fin(v[2]) && Fin(v[3]) && Fin(v[4])),
            R("_Sharpen_Sharpen", false, "Value2,Value", v => v[0] == 0 && Fin(v[1])), R("Legacy_Sharpen_Sharpen", false, "Value2,Value", v => v[0] == 0 && Fin(v[1])),
            new Rule { Type = "VideoBloom", Fields = new[] { "MasterAmount", "MediumAmount", "LargeAmount" }, Neutral = v => v[0] == 0 || v[1] == 0 && v[2] == 0 },   // 게임 코드가 이때 그냥 복사한다
        };
        // 모든 패스가 알파에 1 을 쓰고 원본 알파를 읽지 않는 필터(셰이더 기계어를 훑어 뽑음, shaderlab/alphaclass.py). 여기 없으면 알파를 읽는다고 본다
        private const string OneNew = "AAA_SuperComputer AAA_SuperHexagon AAA_WaterDrop Alien_Vision Antialiasing_FXAA Atmosphere_Snow_8bits Blizzard Blur_BlurHole Blur_Blurry Blur_Focus Blur_GaussianBlur Blur_Tilt_Shift Blur_Tilt_Shift_Hole Blur_Tilt_Shift_V Color_BrightContrastSaturation Color_Contrast Color_GrayScale Color_Sepia Color_Switching Colors_Adjust_FullColors Colors_Brightness Colors_DarkColor Colors_NewPosterize Distortion_Aspiration Distortion_Dissipation Distortion_FishEye Drawing_BluePrint Drawing_Comics Drawing_Crosshatch Drawing_Curve Drawing_EnhancedComics Drawing_Lines Drawing_Manga3 Drawing_Paper Drawing_Paper2 Drawing_Paper3 Edge_Golden Edge_Sigmoid Edge_Sobel EyesVision_1 EyesVision_2 FX_8bits FX_8bits_gb FX_Ascii FX_EarthQuake FX_Funk FX_Glitch2 FX_Hexagon_Black FX_Hypno FX_InverChromiLum FX_Mirror FX_Spot FX_ZebraColor Film_ColorPerfection Glow_Glow Glow_Glow_Color Light_Rainbow Light_Rainbow2 NightVisionFX Oculus_NightVision3 OldFilm_Cutting1 OldFilm_Cutting2 Pixel_Pixelisation Pixelisation_Dot Real_VHS Retro_Loading Special_Bubble TV_50 TV_80 TV_ARCADE TV_ARCADE_2 TV_ARCADE_3 TV_ARCADE_Fast TV_BrokenGlass TV_BrokenGlass2 TV_Chromatical TV_Chromatical2 TV_CompressionFX TV_Distorted TV_LED TV_Old TV_Old_Movie TV_PlanetMars TV_Rgb TV_Tiles TV_VHS_Rewind TV_Vcr TV_Video3D TV_Vintage TV_WideScreenCircle TV_WideScreenHV TV_WideScreenHorizontal TV_WideScreenVertical VHS_Tracking Vision_Aura Vision_AuraDistortion Vision_Crystal Vision_Drost Vision_Plasma Vision_Psycho Vision_Rainbow Vision_Tunnel Vision_Warp Vision_Warp2";
        private const string OneOld = "AAA_WaterDrop Atmosphere_Snow_8bits Blizzard Blur_Blurry Blur_Focus Blur_GaussianBlur Color_Contrast Color_GrayScale Color_Invert Color_Sepia Distortion_FishEye Drawing_Paper FX_8bits_gb FX_Funk FX_Hexagon_Black Pixel_Pixelisation Real_VHS TV_50 TV_80 TV_ARCADE TV_CompressionFX TV_LED TV_Video3D";

        internal static bool Enabled; private static bool installed, failed, window; private static string why = "";
        private static readonly Dictionary<Type, Info> infos = new Dictionary<Type, Info>(); private static readonly Dictionary<string, Rule> rules = new Dictionary<string, Rule>(); private static readonly HashSet<string> ones = new HashSet<string>();
        private static readonly Cam[] cams = { new Cam(), new Cam() }; private static readonly List<MonoBehaviour> scan = new List<MonoBehaviour>(); private static readonly float[] v = new float[8];
        private static MonoBehaviour[] resting = new MonoBehaviour[16]; private static int count;
        internal static bool Force;   // 시험: 멈춘 장면에서도 돌게
        internal static long Frames, Rested, KeptForAlpha, Plans, Ticks; internal static bool Timing;
        private struct FilterRestBegin { } private struct FilterRestEnd { }

        internal static void Tick()
        {
            var c = Main.Config; bool on = c != null && c.FilterRest && !Resilience.SafeMode && !Resilience.Off("FilterRest") && !failed;
            if (on == Enabled) return; if (on && !installed) Install(); Enabled = on && installed; if (!Enabled) Wake();
        }
        private static void Install()
        {
            try
            {
                foreach (var r in Rules) rules[r.Type] = r; foreach (var n in OneNew.Split(' ')) ones.Add("CameraFilterPack_" + n); foreach (var n in OneOld.Split(' ')) ones.Add("CameraFilterPackLegacy_" + n);
                AddLoop(); Camera.onPreCull += PreCull; installed = true;
            }
            catch (Exception e) { Fail(e); }
        }
        private static void Fail(Exception e) { failed = true; Enabled = false; why = e.GetType().Name + " " + e.Message; Wake(); Lg.I("[쉬는 필터] 끔: " + why); }
        internal static void Shutdown() { Enabled = false; Wake(); if (!installed) return; Camera.onPreCull -= PreCull; RemoveLoop(); installed = false; infos.Clear(); foreach (var c in cams) { c.Camera = null; c.Go = null; c.Mb = new MonoBehaviour[0]; c.Info = new Info[0]; c.Plan = null; } }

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
        private static void Begin() { if (count > 0) Wake(); if (!Enabled || !(Hitch.Playing || Force)) return; window = true; Frames++; }
        private static void End() { window = false; if (count > 0) Wake(); }
        private static void Wake()
        {
            for (int i = 0; i < count; i++) { var m = resting[i]; resting[i] = null; try { if (m) m.enabled = true; } catch (Exception e) { why = e.Message; } } count = 0;
        }

        private static void PreCull(Camera camera)
        {
            if (!window) return; var game = scrCamera.instance; if (!game) return; Cam c; if (ReferenceEquals(camera, game.camobj)) c = cams[0]; else if (ReferenceEquals(camera, game.BGcam)) c = cams[1]; else return;
            long t0 = Timing ? System.Diagnostics.Stopwatch.GetTimestamp() : 0; try { Rest(c, camera); } catch (MissingReferenceException) { c.Count = -1; } catch (Exception e) { Fail(e); } if (Timing) Ticks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
        }
        private static void Rest(Cam c, Camera camera)
        {
            if (!ReferenceEquals(c.Camera, camera)) { c.Camera = camera; c.Go = camera.gameObject; c.Count = -1; } int n = c.Go.GetComponentCount(); if (n != c.Count) Scan(c, n);
            ulong e0 = 0, e1 = 0, n0 = 0, n1 = 0; var mb = c.Mb; var info = c.Info; if (mb.Length > 128) return;
            for (int i = 0; i < mb.Length; i++)
            {
                if (!mb[i].enabled) continue; ulong bit = 1UL << (i & 63); if (i < 64) e0 |= bit; else e1 |= bit;
                if (info[i].Rule != null && Neutral(mb[i], info[i])) { if (i < 64) n0 |= bit; else n1 |= bit; }
            }
            if ((n0 | n1) == 0) return;
            if (c.Plan == null || e0 != c.E0 || e1 != c.E1 || n0 != c.N0 || n1 != c.N1) { c.E0 = e0; c.E1 = e1; c.N0 = n0; c.N1 = n1; c.Plan = Plan(c); Plans++; }
            var plan = c.Plan; for (int k = 0; k < plan.Length; k++) Sleep(mb[plan[k]], info[plan[k]]); Rested += plan.Length;
        }
        private static bool Neutral(MonoBehaviour m, Info i)
        {
            if (i.Shader != null && i.Shader(m) is null) return false;   // 아직 시작 전: 게임도 그냥 복사한다
            for (int k = 0; k < i.F.Length; k++) v[k] = i.F[k] != null ? i.F[k](m) : i.I[k](m); return i.Rule.Neutral(v);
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
            c.Count = n; c.Plan = null; scan.Clear(); c.Go.GetComponents(scan); var mb = new List<MonoBehaviour>(); var info = new List<Info>(); foreach (var m in scan) { if (!m) continue; var i = Of(m.GetType()); if (i.Filter) { mb.Add(m); info.Add(i); } } scan.Clear(); c.Mb = mb.ToArray(); c.Info = info.ToArray();
        }
        private static Info Of(Type t)
        {
            if (infos.TryGetValue(t, out var i)) return i; i = new Info(); infos[t] = i; const BindingFlags all = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            for (var b = t; b != null && b != typeof(MonoBehaviour); b = b.BaseType) if (b.GetMethod("OnRenderImage", all | BindingFlags.DeclaredOnly, null, new[] { typeof(RenderTexture), typeof(RenderTexture) }, null) != null) { i.Filter = true; break; }
            if (!i.Filter || !t.Assembly.GetName().Name.StartsWith("Assembly-CSharp")) return i; i.One = ones.Contains(t.Name); if (!rules.TryGetValue(t.Name, out var r)) return i;
            var f = new AccessTools.FieldRef<object, float>[r.Fields.Length]; var n = new AccessTools.FieldRef<object, int>[r.Fields.Length];
            for (int k = 0; k < f.Length; k++) { var x = t.GetField(r.Fields[k], all); if (x == null) return i; if (x.FieldType == typeof(float)) f[k] = AccessTools.FieldRefAccess<object, float>(x); else if (x.FieldType == typeof(int)) n[k] = AccessTools.FieldRefAccess<object, int>(x); else return i; }
            if (t.Name != "VideoBloom")
            {
                var time = t.GetField("TimeX", all); var mat = t.GetField("SCMaterial", all); var sh = t.GetField("SCShader", all); if (time?.FieldType != typeof(float) || mat?.FieldType != typeof(Material) || sh?.FieldType != typeof(Shader)) return i;
                i.Time = AccessTools.FieldRefAccess<object, float>(time); i.Mat = AccessTools.FieldRefAccess<object, Material>(mat); i.Shader = AccessTools.FieldRefAccess<object, Shader>(sh); if (r.One) i.One = true;
            }
            i.F = f; i.I = n; i.Rule = r; return i;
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
        private static bool Bit(ulong a, ulong b, int i) => (((i < 64 ? a : b) >> (i & 63)) & 1) != 0;

        internal static string State()
        {
            var sb = new System.Text.StringBuilder("켬 " + Enabled + (failed ? " 실패 " + why : "") + " | 프레임 " + Frames + ", 쉬게 함 " + Rested + " (프레임당 " + (Frames > 0 ? (Rested / (double)Frames).ToString("0.00") : "-") + "), 묶음 다시 정함 " + Plans + ", 알파 때문에 깨움 " + KeptForAlpha);
            if (Timing && Frames > 0) sb.Append(", 고르고 끄는 데 프레임당 ").Append((Ticks * 1e6 / System.Diagnostics.Stopwatch.Frequency / Frames).ToString("0.0")).Append("us");
            foreach (var c in cams) if (c.Camera && c.Plan != null) { sb.Append(" | ").Append(c.Camera.name).Append(':'); foreach (int k in c.Plan) sb.Append(' ').Append(c.Mb[k].GetType().Name.Replace("CameraFilterPack", "")); }
            return sb.ToString();
        }
#if DEV || AUTOTEST
        internal static string Command(string a)
        {
            if (a == "on" || a == "off") { Main.Config.FilterRest = a == "on"; Tick(); } else if (a == "reset") { Frames = Rested = KeptForAlpha = Plans = Ticks = 0; } else if (a == "force" || a == "unforce") Force = a == "force"; else if (a == "time") { Timing = true; Frames = Rested = Ticks = 0; } else if (a.StartsWith("prove")) return Prove();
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
                var t = AccessTools.TypeByName(r.Type); if (t == null || r.Type == "VideoBloom") { log.Append(" [").Append(r.Type).Append(" 건너뜀]"); continue; }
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
                        if (!Neutral(m, info)) continue; info.Time(m) = (float)(rng.NextDouble() * 99); draw.Invoke(m, args); var got = Pixels(dst); n++;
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
