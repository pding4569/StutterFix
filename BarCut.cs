using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;

namespace StutterFix
{
    // 검은 띠(와이드스크린 필터)가 덮을 자리는 장면도 앞 필터도 그리지 않는다.
    // 맵 표본 70여 곳에서 Lost 24/37, HELLO 11/13, scam 14/14, Windflower 13/24 가 띠를 켜 두고 화면의 15~42%를 가린다. 띠 필터는 거의 맨 끝 차례라 가려질 자리까지 다 그린 뒤 검게 덮었다.
    // 근거: 띠의 셰이더는 가려진 픽셀에 입력과 상관없이 정확히 0, 알파 1 을 쓴다. 그래서 앞 단계는 "보이는 자리 + 그 뒤 필터들이 끌어오는 거리"만 맞으면 된다.
    // 필터마다 닿는 거리를 셰이더 식으로 구해(Reaches) 끝에서부터 거슬러 올라가며 필요한 영역을 넓힌다. 모르는 필터를 만나면 그 앞은 전부 그린다.
    // 띠는 모두 화면 가운데 대칭이라 영역은 가운데에서의 반너비·반높이 두 수(화면 = 0.5)로 충분하다. 그리기를 자르는 일은 native/sfnative/barcut.cpp 가 한다.
    internal static class BarCut
    {
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern IntPtr sf_bar_event();
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern IntPtr sf_bar_set();
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern void sf_bar_size(int w, int h);
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern void sf_bar_status(out Status s);
        [StructLayout(LayoutKind.Sequential)] private struct Status { public ulong Windows, Targets, Cut, States; public uint Open, Failed; public int L, T, R, B; }

        internal const string Id = "StutterFix.BarCut";
        internal delegate bool Back(float[] v, ref float x, ref float y, float w, float h);   // 출력에 필요한 반너비·반높이를 받아 입력에 필요한 것으로. false 면 모름(전부 필요)
        internal sealed class Reach { internal string Type; internal string[] Fields = new string[0]; internal Back Back; internal bool Bar, Local, Multi;   // Multi: 화면 크기의 중간 그림을 쓰는 필터. 도는 동안은 입력에 필요한 넓이를 그린다
            internal Func<object, float>[] Read; internal AccessTools.FieldRef<object, Shader> Shader; }
        private static Reach G(string type, string fields, Back b, bool bar = false) => new Reach { Type = type.StartsWith("_") || type.StartsWith("Legacy_") ? "CameraFilterPack" + type : type, Fields = fields == "" ? new string[0] : fields.Split(','), Back = b, Bar = bar };
        private static float A(float x) => Math.Abs(x);
        private static bool Grow(ref float x, ref float y, float dx, float dy) { x += dx; y += dy; return true; }
        // 가운데가 아닌 점 c 를 중심으로 1 과 s 사이로 늘이는 흐림: v' - 0.5 = (c - 0.5)(1 - s) + (v - 0.5)s
        private static float Zoom(float h, float c, float s) => Math.Max(h, A(0.5f - c) * A(1 - s) + h * A(s));
        // 어안: 가운데에서의 거리 r 이 r' 로 간다. 볼록(D>0.5)은 0.5*tan(rP)/tan(P/2), 오목은 0.5*atan(10rP)/atan(5P)
        private static bool Eye(float d, ref float x, ref float y)
        {
            if (!(d > -4 && d <= 0.95f)) return false; float p = 4.442894f * A(d - 0.5f); if (p < 1e-5f) return true;
            if (d > 0.5f) { double r = Math.Sqrt(x * x + y * y), g = 0.5 * Math.Tan(r * p) / Math.Tan(0.5 * p) / r; x = (float)Math.Max(x, x * g); y = (float)Math.Max(y, y * g); }
            else { double t = Math.Atan(5 * p); x = (float)Math.Max(x, 0.5 * Math.Atan(10 * p * x) / t); y = (float)Math.Max(y, 0.5 * Math.Atan(10 * p * y) / t); }
            x += 0.001f; y += 0.001f; return true;
        }
        // VideoBloom: 세로 198줄로 줄인 그림에서 흐린다. 단계마다 최대 1.3334*2^(i/2) 칸 + 표본 한 칸
        private static int Steps(double r) { double m = r < 10 ? 0.1 * r * 1.468417 : r < 36.3287 ? 0.127368 * r + 0.194737 : 0.8 * Math.Sqrt(r); return m > 0 ? (int)m : 0; }
        private static bool Bloom(float[] v, ref float x, ref float y, float w, float h)
        {
            if (v[0] == 0 || v[1] == 0 && v[2] == 0) return true; if (h < 400) return false; float s = 198f / h; int lw = (int)(s * w), lh = (int)(s * h); if (lw < 1 || lh < 1) return false;
            int n = Steps(v[3] * v[4] * s); if (v[2] != 0) n = Math.Max(n, Steps(Math.Max(v[3] * v[5] * s, v[3] * v[4] * s))); double reach = 4, step = 1; for (int i = 0; i <= n; i++) { reach += step * 1.3334 + 1; step *= 1.4142136; }
            return Grow(ref x, ref y, (float)(reach / lw), (float)(reach / lh));
        }
        private static bool Bars(float size, float smooth, ref float h) { if (!(smooth >= 0) || float.IsNaN(size)) return false; h = Math.Min(h, Math.Max(0.002f, size / 1.4142135f + 1e-4f)); return true; }
        private static readonly Reach[] Reaches =
        {
            G("_TV_WideScreenHorizontal", "Size,Smooth", (float[] v, ref float x, ref float y, float w, float h) => Bars(v[0], v[1], ref y), true), G("_TV_WideScreenVertical", "Size,Smooth", (float[] v, ref float x, ref float y, float w, float h) => Bars(v[0], v[1], ref x), true),
            G("_TV_WideScreenHV", "Size,Smooth", (float[] v, ref float x, ref float y, float w, float h) => Bars(v[0], v[1], ref x) && Bars(v[0], v[1], ref y), true),
            G("_Color_Chromatic_Aberration", "Offset", (float[] v, ref float x, ref float y, float w, float h) => Grow(ref x, ref y, A(v[0]) + 1 / w, A(v[0]) + 1 / h)), G("Legacy_Color_Chromatic_Aberration", "Offset", (float[] v, ref float x, ref float y, float w, float h) => Grow(ref x, ref y, A(v[0]) + 1 / w, A(v[0]) + 1 / h)),
            G("_Noise_TV", "", (float[] v, ref float x, ref float y, float w, float h) => true), G("Legacy_Noise_TV", "", (float[] v, ref float x, ref float y, float w, float h) => true),
            G("_Noise_TV_2", "Fade_Distortion", (float[] v, ref float x, ref float y, float w, float h) => Grow(ref x, ref y, A(v[0]) / 32 + 1 / w, 0)), G("_Noise_TV_3", "Fade_Distortion", (float[] v, ref float x, ref float y, float w, float h) => Grow(ref x, ref y, A(v[0]) / 32 + 1 / w, 0)),
            G("_TV_Chromatical2", "Aberration,Fade,ZoomFade", (float[] v, ref float x, ref float y, float w, float h) => { float s = 1 + 0.2f * A(v[1] * v[2]); x = x * s * (1 + 0.019f * A(v[0])) + 1 / w; y = y * s + 1 / h; return true; }),
            G("_FX_Glitch1", "", (float[] v, ref float x, ref float y, float w, float h) => Grow(ref x, ref y, 0.5f, 1 / h)), G("Legacy_FX_Glitch1", "", (float[] v, ref float x, ref float y, float w, float h) => Grow(ref x, ref y, 0.5f, 1 / h)), G("_FX_Glitch3", "", (float[] v, ref float x, ref float y, float w, float h) => Grow(ref x, ref y, 0.5f, 1 / h)),
            G("_TV_LED", "Size", (float[] v, ref float x, ref float y, float w, float h) => v[0] >= 1 && Grow(ref x, ref y, (v[0] + 2) / w, (v[0] + 2) / h)), G("Legacy_TV_LED", "Size", (float[] v, ref float x, ref float y, float w, float h) => v[0] >= 1 && Grow(ref x, ref y, (v[0] + 2) / w, (v[0] + 2) / h)),
            G("_TV_Old_Movie_2", "", (float[] v, ref float x, ref float y, float w, float h) => Grow(ref x, ref y, 0.002f + 1 / w, 0.002f + 1 / h)),
            G("Legacy_Blur_GaussianBlur", "Size", (float[] v, ref float x, ref float y, float w, float h) => Grow(ref x, ref y, (2 * A(v[0]) + 2) / w, (2 * A(v[0]) + 2) / h)),
            G("_Blur_Movie", "Radius,FastFilter", (float[] v, ref float x, ref float y, float w, float h) => v[1] >= 1 && v[1] <= 64 && Grow(ref x, ref y, 20 * v[1] * A(v[0]) / (w * w) + (3 * v[1] + 2) / w, 20 * v[1] * A(v[0]) / (w * h) + (3 * v[1] + 2) / h)),
            G("_Blur_Radial", "Intensity,MovX,MovY", (float[] v, ref float x, ref float y, float w, float h) => { float s = 1 + 1.13f * v[0]; x = Zoom(x, v[1], s) + 2 / w; y = Zoom(y, v[2], s) + 2 / h; return true; }),
            G("_Blur_Radial_Fast", "Intensity,MovX,MovY", (float[] v, ref float x, ref float y, float w, float h) => { float s = 1 + 1.06f * v[0]; x = Zoom(x, v[1], s) + 2 / w; y = Zoom(y, v[2], s) + 2 / h; return true; }),
            G("_Blur_BlurHole", "Size", (float[] v, ref float x, ref float y, float w, float h) => Grow(ref x, ref y, (2 * A(v[0]) + 2) / w, (2 * A(v[0]) + 2) / h)),
            G("_Blur_DitherOffset", "Level,Distance.x,Distance.y", (float[] v, ref float x, ref float y, float w, float h) => v[0] >= 2 && Grow(ref x, ref y, (A(v[1]) + 2) / w, (A(v[2]) + 2) / h)),
            G("_Distortion_Dream2", "", (float[] v, ref float x, ref float y, float w, float h) => { x = Math.Max(x, 0.9f * x + 0.061f); y = Math.Max(y, 0.9f * y + 0.061f); return true; }),
            G("_Atmosphere_Rain_Pro", "Intensity,Distortion", (float[] v, ref float x, ref float y, float w, float h) => { float d = 0.83f * A(v[0] * v[1]); return Grow(ref x, ref y, d + 5 / w, d + 5 / h); }),
            G("_TV_ARCADE_2", "Fade", (float[] v, ref float x, ref float y, float w, float h) => { x = 0.5f; y = y * (1 + 0.11f * Math.Max(1, A(v[0]))) + 0.02f; return true; }),
            G("_Distortion_FishEye", "Distortion", (float[] v, ref float x, ref float y, float w, float h) => Eye(v[0], ref x, ref y)), G("Legacy_Distortion_FishEye", "Distortion", (float[] v, ref float x, ref float y, float w, float h) => Eye(v[0], ref x, ref y)),
            G("_Sharpen_Sharpen", "Value,Value2", (float[] v, ref float x, ref float y, float w, float h) => { float d = Math.Max(A(v[0]), A(v[1])) / w; return Grow(ref x, ref y, d + 2 / w, d + 2 / h); }), G("Legacy_Sharpen_Sharpen", "Value,Value2", (float[] v, ref float x, ref float y, float w, float h) => { float d = Math.Max(A(v[0]), A(v[1])) / w; return Grow(ref x, ref y, d + 2 / w, d + 2 / h); }),
            G("Legacy_Distortion_Wave_Horizontal", "", (float[] v, ref float x, ref float y, float w, float h) => Grow(ref x, ref y, 0.5f, 0)), G("_Light_Water", "", (float[] v, ref float x, ref float y, float w, float h) => Grow(ref x, ref y, 0.5f, 0)),
            G("ScreenTile", "tileX,tileY", (float[] v, ref float x, ref float y, float w, float h) => v[0] == 1 && v[1] == 1 && Grow(ref x, ref y, 2 / w, 2 / h)),
            G("_TV_WideScreenCircle", "Size,Smooth", (float[] v, ref float x, ref float y, float w, float h) => { if (!(v[1] >= 0) || float.IsNaN(v[0])) return false; float d = Math.Max(0.002f, v[0] + 1e-4f); x = Math.Min(x, d); y = Math.Min(y, d); return true; }, true),
            G("_Glow_Glow", "Amount,FastFilter", (float[] v, ref float x, ref float y, float w, float h) => { float n = Math.Max(1, v[1]), a = 3.1f * A(v[0]) * n; return n <= 64 && Grow(ref x, ref y, a / h + 9 * n / w, a / w + 9 * n / h); }),
            G("_Glow_Glow_Color", "Amount,FastFilter", (float[] v, ref float x, ref float y, float w, float h) => { float n = Math.Max(1, v[1]), a = 3.1f * A(v[0]) * n; return n <= 64 && Grow(ref x, ref y, a / h + 9 * n / w, a / w + 9 * n / h); }),
            G("_Edge_Edge_filter", "", (float[] v, ref float x, ref float y, float w, float h) => Grow(ref x, ref y, 2 / w, 2 / h)),
            G("Legacy_Edge_BlackLine", "", (float[] v, ref float x, ref float y, float w, float h) => Grow(ref x, ref y, 0.02f + 2 / w, 0.02f + 2 / h)),
            G("_TV_ARCADE", "Fade", (float[] v, ref float x, ref float y, float w, float h) => { float f = Math.Max(1, A(v[0])); x = x * (1 + 0.07f * f) + 0.025f; y = y * (1 + 0.11f * f) + 0.017f; return true; }),
            G("_TV_80", "Fade", (float[] v, ref float x, ref float y, float w, float h) => Grow(ref x, ref y, 0.0235f + 0.003f * A(v[0]), 0.016f + 0.001f * A(v[0]))),
            G("Legacy_TV_80", "", (float[] v, ref float x, ref float y, float w, float h) => Grow(ref x, ref y, 0.0245f, 0.016f)),
            G("_TV_Chromatical", "Fade,Intensity", (float[] v, ref float x, ref float y, float w, float h) => Grow(ref x, ref y, 0.12f * A(v[0] * v[1]) + 1 / w, 1 / h)),
            G("_Distortion_Noise", "Distortion", (float[] v, ref float x, ref float y, float w, float h) => Grow(ref x, ref y, 0.101f * A(v[0]) + 1 / w, 0.101f * A(v[0]) + 1 / h)),
            G("_FX_Screens", "Tiles", (float[] v, ref float x, ref float y, float w, float h) => v[0] >= 1 && Grow(ref x, ref y, 1 / v[0] + 2 / w, 1 / v[0] + 2 / h)),
            G("_FX_EarthQuake", "X,Y", (float[] v, ref float x, ref float y, float w, float h) => Grow(ref x, ref y, 0.5f * A(v[0]) + 1 / w, 0.5f * A(v[1]) + 1 / h)),
            G("_Distortion_Twist", "CenterX,CenterY,Size", (float[] v, ref float x, ref float y, float w, float h) => { float d = 0.5f * A(v[2]) + 0.001f; x = Math.Max(x, A(v[0] - 0.5f) + d); y = Math.Max(y, A(v[1] - 0.5f) + d); return true; }),
            G("_Atmosphere_Rain", "Intensity,Distortion", (float[] v, ref float x, ref float y, float w, float h) => { float d = 3.4f * A(v[0] * v[1]); return Grow(ref x, ref y, d + 1 / w, d + 1 / h); }),
            G("Legacy_Atmosphere_Rain", "Intensity,Distortion", (float[] v, ref float x, ref float y, float w, float h) => { float d = 3.4f * A(v[0] * v[1]); return Grow(ref x, ref y, d + 1 / w, d + 1 / h); }),
            G("_Pixel_Pixelisation", "_Pixelisation,_SizeX,_SizeY", (float[] v, ref float x, ref float y, float w, float h) => v[0] > 0 && v[1] > 0 && v[2] > 0 && Grow(ref x, ref y, (v[0] + v[1]) / 512 + 2 / w, (v[0] + v[2]) / 512 + 2 / h)),
            G("Legacy_Pixel_Pixelisation", "_Pixelisation,_SizeX,_SizeY", (float[] v, ref float x, ref float y, float w, float h) => v[0] > 0 && v[1] > 0 && v[2] > 0 && Grow(ref x, ref y, (v[0] + v[1]) / 512 + 2 / w, (v[0] + v[2]) / 512 + 2 / h)),
            G("_Pixelisation_OilPaint", "Value", (float[] v, ref float x, ref float y, float w, float h) => Grow(ref x, ref y, (4 * A(v[0]) + 1) / w, (4 * A(v[0]) + 1) / h)),
            G("Legacy_Pixelisation_OilPaint", "Value", (float[] v, ref float x, ref float y, float w, float h) => Grow(ref x, ref y, (4 * A(v[0]) + 1) / w, (4 * A(v[0]) + 1) / h)),
            G("Legacy_Blur_Blurry", "Amount,FastFilter", (float[] v, ref float x, ref float y, float w, float h) => { float n = Math.Max(1, v[1]), a = 1.03f * A(v[0]) * n + 2 * n + 2; return n <= 64 && Grow(ref x, ref y, a / w, a / h); }),
            G("_Blur_Focus", "CenterX,CenterY,_Size,_Eyes", (float[] v, ref float x, ref float y, float w, float h) => { if (!(v[2] >= 0 && v[3] > 0)) return false; float a = x + 0.5f * A(v[0]), b = y + 0.5f * A(v[1]), k = (a * a + b * b) * (v[2] + 0.2f) / v[3]; return Grow(ref x, ref y, a * k + 1 / w, b * k + 1 / h); }),
            G("Legacy_Blur_Focus", "CenterX,CenterY,_Size,_Eyes", (float[] v, ref float x, ref float y, float w, float h) => { if (!(v[2] >= 0 && v[3] > 0)) return false; float a = x + 0.5f * A(v[0]), b = y + 0.5f * A(v[1]), k = (a * a + b * b) * (v[2] + 0.2f) / v[3]; return Grow(ref x, ref y, a * k + 1 / w, b * k + 1 / h); }),
            G("VideoBloom", "MasterAmount,MediumAmount,LargeAmount,KernelSize,MediumKernelScale,LargeKernelScale", Bloom),
            // 속도는 깊이에서만 나오고 길이가 maxVelocity 픽셀로 묶인다. 이웃 칸(변이 maxVelocity)의 최댓값까지 본다
            G("CameraMotionBlur", "filterType,maxVelocity,velocityDownsample,preview,showVelocity", (float[] v, ref float x, ref float y, float w, float h) => { if (v[0] != 2 || v[3] != 0 || v[4] != 0 || v[2] < 1) return false; float r = 5 * Math.Max(2, A(v[1])) * v[2] + 8; return Grow(ref x, ref y, r / w, r / h); }),
        };
        // 원본을 자기 픽셀에서만 읽는 필터(셰이더 기계어의 표본 좌표를 훑어 뽑음, shaderlab/localclass.py)
        private const string LocalNew = "AAA_SuperComputer Atmosphere_Snow_8bits Color_BrightContrastSaturation Color_Contrast Color_GrayScale Color_Invert Color_Noise Color_RGB Color_Sepia Color_Switching Color_YUV Colors_Adjust_ColorRGB Colors_Adjust_FullColors Colors_BleachBypass Colors_Brightness Colors_DarkColor Colors_HUE_Rotate Colors_NewPosterize Colors_RgbClamp Colors_Threshold Drawing_Comics Drawing_Curve Drawing_EnhancedComics Drawing_Lines Drawing_Manga3 Drawing_Manga_Flash Drawing_Manga_FlashWhite Drawing_Manga_Flash_Color FX_DigitalMatrix FX_Funk FX_Hypno FX_InverChromiLum FX_Psycho FX_Spot FX_ZebraColor Film_ColorPerfection Film_Grain Light_Rainbow Light_Rainbow2 Oculus_ThermaVision Retro_Loading TV_Noise TV_Old TV_PlanetMars TV_Posterize TV_Tiles Vision_Aura Vision_Crystal Vision_Plasma Vision_Rainbow Vision_Warp";
        private const string LocalOld = "Atmosphere_Snow_8bits Color_Contrast Color_GrayScale Color_Invert Color_Sepia FX_Funk Film_Grain TV_Posterize";
        private static readonly Dictionary<string, Reach> table = new Dictionary<string, Reach>();
        internal static Reach For(Type t)
        {
            if (table.Count == 0) { Back same = (float[] v, ref float x, ref float y, float w, float h) => true; foreach (var n in LocalNew.Split(' ')) table["CameraFilterPack_" + n] = new Reach { Type = "CameraFilterPack_" + n, Back = same, Local = true }; foreach (var n in LocalOld.Split(' ')) table["CameraFilterPackLegacy_" + n] = new Reach { Type = "CameraFilterPackLegacy_" + n, Back = same, Local = true }; foreach (var r in Reaches) table[r.Type] = r; foreach (var n in new[] { "CameraFilterPackLegacy_Blur_GaussianBlur", "CameraFilterPack_Blur_Movie", "CameraFilterPack_Glow_Glow", "CameraFilterPack_Glow_Glow_Color", "CameraFilterPackLegacy_Blur_Blurry", "CameraMotionBlur" }) table[n].Multi = true; }
            if (!table.TryGetValue(t.Name, out var a)) return null; if (a.Read != null) return a; var read = new Func<object, float>[a.Fields.Length]; const BindingFlags all = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            for (int k = 0; k < read.Length; k++)
            {
                var name = a.Fields[k].Split('.'); var f = t.GetField(name[0], all); if (f == null) return null; var ft = f.FieldType.IsEnum ? typeof(int) : f.FieldType;
                if (ft == typeof(float)) { var g = AccessTools.FieldRefAccess<object, float>(f); read[k] = o => g(o); } else if (ft == typeof(int)) { var g = AccessTools.FieldRefAccess<object, int>(f); read[k] = o => g(o); } else if (ft == typeof(bool)) { var g = AccessTools.FieldRefAccess<object, bool>(f); read[k] = o => g(o) ? 1 : 0; }
                else if (ft == typeof(Vector2)) { var g = AccessTools.FieldRefAccess<object, Vector2>(f); if (name[1] == "x") read[k] = o => g(o).x; else read[k] = o => g(o).y; } else return null;
            }
            var sh = t.GetField("SCShader", all); if (sh != null && sh.FieldType == typeof(Shader)) a.Shader = AccessTools.FieldRefAccess<object, Shader>(sh); if (a.Bar && a.Shader == null) return null; a.Read = read; return a;
        }

        internal static bool Enabled, Window; private static bool failed, ready; private static string why = ""; private static IntPtr set; private static float nextTry; private static int patched, width, height, open; private static bool planned; private static Harmony harmony;
        private static readonly float[] v = new float[8]; private static readonly int[][] rects = { new int[128], new int[128] }; private static int bars, atBack, atMain, current, next;   // open: 지금 네이티브에 걸린 직사각형(0 이면 없음)
        internal static long Frames, Cuts, Lost, Ticks, Changes; internal static bool Timing; private static double saved, stageCut, oneCut; private static long stages; private static readonly Dictionary<string, int> unknown = new Dictionary<string, int>();

        internal static void Tick()
        {
            var c = Main.Config; bool on = c != null && c.BarCut && !c.TwoScale && !Resilience.SafeMode && !Resilience.Off("BarCut") && !failed; Enabled = on && ready;
            if (!on || ready && wanted.Count == 0 || Hitch.Playing || Time.realtimeSinceStartup < nextTry || !SfNative.BarReady) return; nextTry = Time.realtimeSinceStartup + 0.05f; if (!scrCamera.instance) return;
            try
            {
                if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D11) { failed = true; return; } if (harmony == null) { harmony = new Harmony(Id); For(typeof(BarCut)); foreach (var r in Reaches) if (r.Bar) Want(AccessTools.TypeByName(r.Type)); }
                var clock = System.Diagnostics.Stopwatch.StartNew(); while (wanted.Count > 0 && clock.ElapsedMilliseconds < 3) { var t = wanted.Dequeue(); harmony.Patch(AccessTools.DeclaredMethod(t, "OnRenderImage"), prefix: new HarmonyMethod(typeof(BarCut), nameof(Stage)) { priority = Priority.First }); patched++; } patchMs += clock.Elapsed.TotalMilliseconds; if (wanted.Count > 0 || ready) return;   // 곡 밖에서 조금씩
                var rt = RenderTexture.GetTemporary(8, 8, 0); rt.Create(); var cb = new CommandBuffer { name = "StutterFix.BarCut" }; cb.IssuePluginEventAndData(sf_bar_event(), 0, rt.GetNativeTexturePtr()); Graphics.ExecuteCommandBuffer(cb); cb.Release(); RenderTexture.ReleaseTemporary(rt);
                set = sf_bar_set(); Camera.onPreRender += PreRender; ready = true;
            }
            catch (Exception e) { Fail(e); }
        }
        // 이 필터가 불릴 때 직사각형을 다시 정할 수 있게 앞에 끼어든다. 곡 중에 처음 켜진 것은 다음에 멈췄을 때 붙인다(그때까지는 앞 단계의 더 넓은 직사각형으로 그려 화면은 같다)
        private static readonly Queue<Type> wanted = new Queue<Type>(); private static readonly HashSet<Type> asked = new HashSet<Type>(); private static double patchMs; internal static void Want(Type t) { if (t != null && asked.Add(t)) wanted.Enqueue(t); }
        private static void Fail(Exception e) { failed = true; Enabled = Window = false; why = e.GetType().Name + " " + e.Message; Close(); Lg.I("[띠 아래] 끔: " + why); }
        internal static void Shutdown()
        {
            Enabled = Window = false; if (ready) { Close(); Camera.onPreRender -= PreRender; var cb = new CommandBuffer { name = "StutterFix.BarCut" }; cb.IssuePluginEventAndData(sf_bar_event(), 3, IntPtr.Zero); Graphics.ExecuteCommandBuffer(cb); cb.Release(); }
            ready = false; patched = 0; try { harmony?.UnpatchAll(Id); } catch { } harmony = null; wanted.Clear(); asked.Clear(); bars = 0;
        }
        // 그리기 단계의 앞뒤(FilterRest 가 PlayerLoop 에 끼운 자리에서 부른다)
        internal static void Begin() { Window = true; planned = false; bars = 0; atBack = atMain = 0; current = -1; Frames++; }
        internal static void End() { Window = false; if (open != 0) { Lost++; Close(); } }
        private static void Close() { if (open == 0) return; open = 0; GL.IssuePluginEvent(set, 0); }
        private static void Put(int rect)
        {
            if (rect == open) return; if (rect == 0) { Close(); return; }
            if (open != 0 && (rect & 0x1fff) >= (open & 0x1fff) && rect >> 13 >= open >> 13 && Area(open) - Area(rect) < 0.02) return;   // 거의 같으면 더 넓은 지금 것으로
            open = rect; Changes++; GL.IssuePluginEvent(set, rect);
        }

        private static readonly long[] laps = new long[6]; private static long lapAt; private static void Lap(int i) { if (!Timing) return; long t = System.Diagnostics.Stopwatch.GetTimestamp(); laps[i] += t - lapAt; lapAt = t; }   // 진단
        internal static void PreCull(Camera camera)
        {
            var game = scrCamera.instance; if (!game) return; bool main = ReferenceEquals(camera, game.camobj); if (planned) return; if (!main && !ReferenceEquals(camera, game.BGcam) && !ReferenceEquals(camera, game.Bgcamstatic)) return;
            long t0 = Timing ? System.Diagnostics.Stopwatch.GetTimestamp() : 0; lapAt = t0; try { Make(game); } catch (MissingReferenceException) { foreach (var c in FilterRest.cams) { c.Count = -1; c.Kept = false; } kept = backOk = stillOk = false; bars = 0; atBack = atMain = 0; Array.Clear(rects[0], 0, 128); Array.Clear(rects[1], 0, 128); } catch (Exception e) { Fail(e); }
#if DEV || AUTOTEST
            if (Verify && !failed) Check(game);
#endif
            if (Timing) Ticks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
        }
        // 끝에서부터 거슬러 올라간다. 프레임의 첫 카메라 앞에서 한 번
        private static void Make(scrCamera game)
        {
            planned = true; bars = 0; atMain = atBack = 0; var all = FilterRest.cams; var c = all[0]; if (c.Turn != made || backOk && all[1].Turn != made || stillOk && all[2].Turn != made) kept = false;   // 그사이 다른 곳이 목록을 읽었으면 '지난번과 같다'를 믿을 수 없다
            bool looked = FilterRest.Look(c, game.camobj); made = c.Turn; if (!looked) { kept = backOk = stillOk = false; return; } if ((c.A0 & c.B0 | c.A1 & c.B1) == 0) { kept = backOk = stillOk = false; Lap(0); return; }   // 켜진 띠가 없으면 여기서 끝
            var b = game.BGcam; var s = game.Bgcamstatic; int key = (b && b.isActiveAndEnabled ? 1 : 0) | (s && s.isActiveAndEnabled ? 2 : 0) | Screen.width << 2 | Screen.height << 16; if (key != keptKey) { kept = false; keptKey = key; }
            if (kept && c.Same && (Frames & 15) != 0 && (!backOk || FilterRest.Look(all[1], game.BGcam) && all[1].Same) && (!stillOk || FilterRest.Look(all[2], game.Bgcamstatic) && all[2].Same))
            { bars = keptBars; atMain = keptMain; atBack = keptBack; if (atMain != 0) { Cuts++; saved += 1 - Area(atMain); } Lap(0); return; }   // 필터 값이 하나도 안 바뀌었으면 지난 답 그대로(그림 크기는 네이티브가 매번 맞춰 본다)
            Lap(0); kept = backOk = stillOk = false; Plan(game, c); kept = true; keptBars = bars; keptMain = atMain; keptBack = atBack;
        }
        private static bool kept, backOk, stillOk; private static int keptBars, keptMain, keptBack, keptKey, made = -1;   // backOk, stillOk: 이 답을 낼 때 배경·맨 뒤 카메라를 확인했는지
        private static void Plan(scrCamera game, FilterRest.Cam c)
        {
            var target = game.camobj.targetTexture; if (!target) return; int w = target.width, h = target.height; float pw = Math.Min(w, Screen.width), ph = Math.Min(h, Screen.height); if (w > 8191 || h > 8191 || w < 64 || h < 64) return;
            float x = 0.5f, y = 0.5f; long s0 = stages; if (w != width || h != height) { width = w; height = h; sf_bar_size(w, h); } Lap(1); Walk(c, ref x, ref y, pw, ph, true); c.Stale0 = c.Stale1 = 0; Lap(2); if (bars == 0) return; if (Timing) oneCut += (stages - s0) * (1 - 4.0 * x * y);
            atMain = Pack(x, y, w, h);
            if (atMain != 0) { Cuts++; saved += 1 - Area(atMain); } var b = game.BGcam; if (!b || !b.isActiveAndEnabled || b.targetTexture != target) { atBack = b && b.isActiveAndEnabled ? 0 : atMain; return; }
            var z = FilterRest.cams[2]; var s = game.Bgcamstatic; if (s && s.isActiveAndEnabled) { if (!FilterRest.Look(z, s) || (z.A0 | z.A1) != 0) return; stillOk = true; }   // 맨 뒤 카메라에 필터가 붙은 옛 공식 맵: 배경은 그대로 둔다
            Lap(3); var d = FilterRest.cams[1]; if (FilterRest.Look(d, b)) { Lap(4); Walk(d, ref x, ref y, pw, ph, false); d.Stale0 = d.Stale1 = 0; atBack = Pack(x, y, w, h); backOk = true; Lap(5); }
        }
        private static void Walk(FilterRest.Cam c, ref float x, ref float y, float w, float h, bool main)
        {
            var to = rects[main ? 0 : 1]; int iw = width, ih = height; if (w != c.Pw || h != c.Ph || iw != c.Iw || ih != c.Ih) { c.Pw = w; c.Ph = h; c.Iw = iw; c.Ih = ih; c.Stale0 = c.Stale1 = ~0UL; } bool memo = c.Fast;
            for (int i = c.Mb.Length - 1; i >= 0; i--)
            {
                if (!FilterRest.Bit(c.A0, c.A1, i)) { to[i] = 0; c.InX[i] = -1; continue; } bool cut = x < 0.5f || y < 0.5f; if (!cut && !FilterRest.Bit(c.B0, c.B1, i)) { to[i] = 0; c.InX[i] = -1; continue; }
                if (memo && c.InX[i] == x && c.InY[i] == y && !FilterRest.Bit(c.Stale0, c.Stale1, i)) { x = c.OutX[i]; y = c.OutY[i]; if (x >= 0) continue; }   // 값도 넘어온 넓이도 같다
                var r = c.Info[i].Reach; to[i] = 0; c.InX[i] = -1; float inX = x, inY = y;
                if (r != null) for (int k = 0; k < r.Read.Length; k++) v[k] = r.Read[k](c.Mb[i]);
                if (r != null && r.Bar)
                {
                    if (!Started(c, i) || !main && !cut) continue; to[i] = cut ? Pack(x, y, iw, ih) : 0; float x0 = x, y0 = y; if (!r.Back(v, ref x, ref y, w, h)) { x = x0; y = y0; if (cut) { x = y = 0.5f; if (main) bars = 0; } }   // 읽을 수 없는 값의 띠
                    else if (!cut && (x < 0.5f || y < 0.5f)) bars = 1; continue;
                }
                if (!cut) continue; if (r != null && !r.Multi) to[i] = Pack(x, y, iw, ih); var f = c.Info[i]; if (!f.Asked) { f.Asked = true; Want(c.Mb[i].GetType()); }
                if (Timing) { stages++; stageCut += 1 - 4.0 * x * y; if (r == null) { var n = c.Mb[i].GetType().Name; unknown.TryGetValue(n, out int k); unknown[n] = k + 1; } }
                if (r == null || !r.Back(v, ref x, ref y, w, h) || float.IsNaN(x + y)) { x = y = 0.5f; bars = main ? 0 : bars; } else { x = Math.Min(x, 0.5f); y = Math.Min(y, 0.5f); if (r.Multi) to[i] = Pack(x, y, iw, ih); c.InX[i] = inX; c.InY[i] = inY; c.OutX[i] = x; c.OutY[i] = y; }
            }
        }
        private static bool Started(FilterRest.Cam c, int i) => c.Info[i].Reach.Shader(c.Mb[i]) != null;   // 시작 전이면 띠를 그리지 않고 복사만 한다
        // 네이티브가 쓰는 직사각형: 왼쪽·위쪽 여백(대칭). 줄어드는 넓이가 3% 도 안 되면 0
        private static int Side(float h, int n) => h >= 0.5f ? 0 : Math.Max(0, (int)Math.Floor((0.5f - h) * n) - 2);
        private static int Pack(float x, float y, int w, int h) { int l = Math.Min(Side(x, w), w / 2 - 1), t = Math.Min(Side(y, h), h / 2 - 1); return (w - 2 * l) * (long)(h - 2 * t) > 0.97 * w * h ? 0 : l | t << 13; }
        private static double Area(int p) => (1 - 2.0 * (p & 0x1fff) / width) * (1 - 2.0 * (p >> 13 & 0x1fff) / height);

        private static void PreRender(Camera camera)
        {
            if (!Window) return; var game = scrCamera.instance; if (!game) return;
            next = 0; current = -1; if (ReferenceEquals(camera, game.camobj)) { current = 0; Put(atMain); } else if (ReferenceEquals(camera, game.BGcam)) { current = 1; Put(backOk ? atBack : 0); } else if (ReferenceEquals(camera, game.Bgcamstatic)) Put(stillOk ? atBack : 0); else if (open != 0) { Lost++; Close(); }
        }
        // 필터가 불리기 직전. 유니티는 컴포넌트 차례로 부르므로 앞에서 찾은 자리부터 찾는다
        private static void Stage(MonoBehaviour __instance)
        {
            if (!Window || bars == 0 || current < 0) return; var mb = FilterRest.cams[current].Mb; var to = rects[current];
            for (int k = next; k < mb.Length; k++) if (ReferenceEquals(mb[k], __instance)) { next = k + 1; Put(to[k]); return; }
            Close();   // 목록에 없는 필터: 전부 그린다
        }

        internal static string State()
        {
            var sb = new System.Text.StringBuilder("켬 " + Enabled + (failed ? " 실패 " + why : ready ? "" : " 준비 중 " + patched) + " | 프레임 " + Frames + ", 자른 프레임 " + Cuts + ", 본 장면에서 안 그린 넓이 평균 " + (Frames > 0 ? (saved / Frames * 100).ToString("0.0") : "-") + "%, 놓친 닫기 " + Lost + ", 바꿈 " + Changes + ", 끼운 필터 " + patched + "(" + patchMs.ToString("0") + "ms), 기다림 " + wanted.Count);
            if (Timing && Frames > 0) sb.Append(", 계산 프레임당 ").Append((Ticks * 1e6 / System.Diagnostics.Stopwatch.Frequency / Frames).ToString("0.0")).Append("us(목록 읽기/그림/본 사슬/배경 카메라/목록/사슬 ").Append(string.Join(" ", Array.ConvertAll(laps, l => (l * 1e6 / System.Diagnostics.Stopwatch.Frequency / Frames).ToString("0.0")))).Append("), 필터 단계 ").Append(stages).Append("개에서 안 그린 넓이 한 직사각형 ").Append((oneCut / Math.Max(1, stages) * 100).ToString("0.0")).Append("% / 단계마다 좁히면 ").Append((stageCut / Math.Max(1, stages) * 100).ToString("0.0")).Append("%"); foreach (var u in unknown) sb.Append(" 모름:").Append(u.Key).Append('=').Append(u.Value);
            sb.Append(" | 배경 ").Append(atBack & 0x1fff).Append(',').Append(atBack >> 13).Append(" 본 ").Append(atMain & 0x1fff).Append(',').Append(atMain >> 13).Append(" / ").Append(width).Append('x').Append(height); if (ready) { sf_bar_status(out var s); sb.Append(" | 네이티브 구간 ").Append(s.Windows).Append(", 그림 ").Append(s.Targets).Append(" 중 자른 ").Append(s.Cut).Append(", 상태 ").Append(s.States).Append(", 실패 ").Append(s.Failed); }
            return sb.ToString();
        }
#if DEV || AUTOTEST
        internal static string Command(string a)
        {
            if (a == "on" || a == "off") { Main.Config.BarCut = a == "on"; Tick(); } else if (a == "reset") { Frames = Cuts = Lost = Changes = 0; saved = 0; } else if (a == "time") { Timing = true; Array.Clear(laps, 0, laps.Length); Frames = Ticks = stages = 0; oneCut = stageCut = 0; unknown.Clear(); } else if (a == "verify") { Verify = true; checks = wrongs = 0; wrongText = ""; } else if (a == "prove") return Prove(); if (Verify) return "대조 " + checks + "프레임, 다름 " + wrongs + wrongText + " | " + State();
            return State();
        }
        // 바뀐 필터만 다시 계산한 답이, 모든 필터를 원래 길(엔진 호출)로 처음부터 읽어 계산한 답과 같은가. 프레임마다
        private static bool Verify; private static int checks, wrongs; private static string wrongText = ""; private static FilterRest.Cam[] shadow;
        private static void Check(scrCamera game)
        {
            var real = FilterRest.cams; var was = (kept, backOk, stillOk, keptBars, keptMain, keptBack, keptKey, made, bars, atMain, atBack); var stat = (Cuts, saved, stages, stageCut, oneCut); var r = new[] { (int[])rects[0].Clone(), (int[])rects[1].Clone() }; if (shadow == null) shadow = new[] { new FilterRest.Cam { Slow = true }, new FilterRest.Cam { Slow = true }, new FilterRest.Cam { Slow = true } };
            string diff = null;
            try
            {
                FilterRest.cams = shadow; kept = false; foreach (var c in shadow) c.Count = -1; Make(game);
                if (bars != was.bars || atMain != was.atMain || (backOk ? atBack : 0) != (was.backOk ? was.atBack : 0) || (stillOk ? atBack : 0) != (was.stillOk ? was.atBack : 0)) diff = "답 " + was.bars + "," + was.atMain + "," + was.atBack + " 원래 " + bars + "," + atMain + "," + atBack;
                for (int k = 0; k < 2 && diff == null; k++)
                {
                    if (k == 1 && !backOk) break; var a = real[k]; var z = shadow[k]; if (a.A0 != z.A0 || a.A1 != z.A1) { diff = "필터 " + k + " " + a.A0.ToString("x") + "," + a.A1.ToString("x") + " 원래 " + z.A0.ToString("x") + "," + z.A1.ToString("x"); break; }
                    if (bars != 0) for (int i = 0; i < z.Mb.Length; i++) if (FilterRest.Bit(z.A0, z.A1, i) && r[k][i] != rects[k][i]) { diff = "단계 " + z.Mb[i].GetType().Name + " " + r[k][i] + " 원래 " + rects[k][i]; break; }
                }
            }
            finally
            {
                FilterRest.cams = real; (kept, backOk, stillOk, keptBars, keptMain, keptBack, keptKey, made, bars, atMain, atBack) = was; (Cuts, saved, stages, stageCut, oneCut) = stat; Array.Copy(r[0], rects[0], r[0].Length); Array.Copy(r[1], rects[1], r[1].Length);
            }
            checks++; if (diff != null && wrongs++ < 4) wrongText += " [" + diff + "]";
        }
        // 규칙마다: 필요한 자리만 같고 바깥은 다른 두 그림을 거른 결과가, 필요하다고 한 출력 자리에서 바이트까지 같은가. 띠는 가린 자리가 정말 0 인가
        private static string Prove()
        {
            For(typeof(VideoBloom)); FilterRest.Install(); var rng = new System.Random(11); int w = Screen.width, h = Screen.height, bad = 0, done = 0, sets = 0; var log = new System.Text.StringBuilder(); var was = RenderTexture.active; var game = scrCamera.instance;
            var tex = new Texture2D(w, h, TextureFormat.RGBA32, false); var read = new Texture2D(w, h, TextureFormat.RGBA32, false); var rt = new RenderTexture[5]; for (int i = 0; i < 5; i++) rt[i] = new RenderTexture(w, h, 0, RenderTextureFormat.ARGB32) { wrapMode = TextureWrapMode.Clamp };   // 0 원본, 1 쓰레기, 2 안쪽만 원본, 3·4 결과
            byte[] Pixels(RenderTexture r) { RenderTexture.active = r; read.ReadPixels(new Rect(0, 0, w, h), 0, 0, false); return read.GetRawTextureData(); }
            for (int i = 0; i < 2; i++) { var raw = new byte[w * h * 4]; rng.NextBytes(raw); tex.LoadRawTextureData(raw); tex.Apply(); Graphics.Blit(tex, rt[i]); }
            const BindingFlags all = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic; float U(float a, float b) => a + (float)rng.NextDouble() * (b - a);
            foreach (var pair in new List<KeyValuePair<string, Reach>>(table))
            {
                var t = AccessTools.TypeByName(pair.Key); var r = t == null ? null : For(t); if (r == null || r.Type == "CameraMotionBlur") { log.Append(" [").Append(pair.Key).Append(r == null ? " 필드 다름]" : " 건너뜀]"); if (r == null) bad++; continue; }
                var statics = new List<KeyValuePair<FieldInfo, object>>(); foreach (var f in t.GetFields(all)) if (f.IsStatic && !f.IsLiteral && !f.IsInitOnly) statics.Add(new KeyValuePair<FieldInfo, object>(f, f.GetValue(null)));
                var go = new GameObject("StutterFix.BarCut"); int n = 0, whole = 0; long wrong = 0; int most = 0; string first = "";
                try
                {
                    go.AddComponent<Camera>().enabled = false; go.SetActive(false); var m = (MonoBehaviour)go.AddComponent(t); var have = game ? game.camobj.GetComponent(t) : null;
                    if (have) foreach (var f in t.GetFields(all)) if (!f.IsStatic && (f.FieldType == typeof(Shader) || typeof(Texture).IsAssignableFrom(f.FieldType))) f.SetValue(m, f.GetValue(have));
                    go.SetActive(true); AccessTools.DeclaredMethod(t, "Start")?.Invoke(m, null); var draw = AccessTools.DeclaredMethod(t, "OnRenderImage"); var time = AccessTools.Field(t, "TimeX"); var start = new Dictionary<FieldInfo, object>(); foreach (var f in t.GetFields(BindingFlags.Instance | BindingFlags.Public)) start[f] = f.GetValue(m); int goal = r.Local ? 5 : 16;
                    for (int tries = 0; tries < 4000 && n < goal; tries++)
                    {
                        foreach (var f in start)
                        {
                            if (f.Key.FieldType == typeof(float)) { float d = (float)f.Value; int k = rng.Next(5); f.Key.SetValue(m, k == 0 ? d : k == 1 ? d * U(0, 2) : k == 2 ? U(0, 1) : k == 3 ? U(-1, 1) : U(-1, 1) * (float)Math.Pow(10, U(0, 2.7f))); }
                            else if (f.Key.FieldType == typeof(int)) f.Key.SetValue(m, rng.Next(3) == 0 ? f.Value : rng.Next(1, 17)); else if (f.Key.FieldType == typeof(Vector2)) f.Key.SetValue(m, new Vector2(U(-60, 60), U(-60, 60))); else if (f.Key.FieldType == typeof(Color)) f.Key.SetValue(m, new Color(U(0, 1), U(0, 1), U(0, 1), 1));
                        }
                        float x = r.Bar ? 0.5f : U(0.08f, 0.45f), y = r.Bar ? 0.5f : U(0.08f, 0.45f); int ol = r.Bar ? 0 : (int)Math.Ceiling((0.5 - x) * w), ot = r.Bar ? 0 : (int)Math.Ceiling((0.5 - y) * h); for (int k = 0; k < r.Read.Length; k++) v[k] = r.Read[k](m);
                        if (!r.Back(v, ref x, ref y, w, h) || float.IsNaN(x + y)) { whole++; continue; } int l = Math.Min(Side(x, w), w / 2 - 1), b = Math.Min(Side(y, h), h / 2 - 1); if (l == 0 && b == 0) { whole++; continue; }
                        Graphics.CopyTexture(rt[1], rt[2]); Graphics.CopyTexture(rt[0], 0, 0, l, b, w - 2 * l, h - 2 * b, rt[2], 0, 0, l, b); object at = U(0, 99); n++; sets++;
                        time?.SetValue(m, at); draw.Invoke(m, new object[] { rt[0], rt[3] }); var one = (byte[])Pixels(rt[3]).Clone(); time?.SetValue(m, at); draw.Invoke(m, new object[] { rt[2], rt[4] }); var two = Pixels(rt[4]);
                        for (int j = ot; j < h - ot; j++)
                        {
                            int s = (j * w + ol) * 4, c = (w - 2 * ol) * 4; if (new ReadOnlySpan<byte>(one, s, c).SequenceEqual(new ReadOnlySpan<byte>(two, s, c))) continue;
                            for (int i = s; i < s + c; i++) { int d = Math.Abs(one[i] - two[i]); if (d == 0) continue; wrong++; if (d > most) most = d; if (first == "") { first = " 자리 " + i / 4 % w + "," + j + " 나온 " + ol + "," + ot + " 들어간 " + l + "," + b; for (int k = 0; k < r.Fields.Length; k++) first += " " + r.Fields[k] + "=" + v[k]; } }
                        }
                    }
                }
                catch (Exception e) { first = " " + (e.InnerException ?? e).GetType().Name + " " + (e.InnerException ?? e).Message; wrong++; }
                finally { UnityEngine.Object.DestroyImmediate(go); foreach (var s in statics) s.Key.SetValue(null, s.Value); }
                done++; bool ok = n > 0 && wrong == 0; if (!ok) bad++; log.Append(ok ? " " : " !!").Append(r.Type.Replace("CameraFilterPack", "")).Append('=').Append(n); if (whole > 0) log.Append("(전부 ").Append(whole).Append(')'); if (!ok) log.Append("판 다름 ").Append(wrong).Append(" 최대 ").Append(most).Append(first);
            }
            RenderTexture.active = was; foreach (var r in rt) { r.Release(); UnityEngine.Object.Destroy(r); } UnityEngine.Object.Destroy(tex); UnityEngine.Object.Destroy(read);
            return "규칙 " + done + "개, " + sets + "판 대조(" + w + "x" + h + "), 다름 " + bad + "개:" + log;
        }
#endif
    }
}
