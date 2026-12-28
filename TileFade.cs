using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    // 불투명도나 발광 세기가 지난 프레임과 달라진 타일의 LateUpdate 를 네이티브에서 한 번에 한다(native/sfnative/tileglow.cpp 의 sf_glow_fade). TileRest 가 부른다.
    // 2026-12-28: 타일 하나가 재질 둘(_Alpha, _IconColor)과 스프라이트 둘(발광, 테두리)을 관리 코드와 엔진을 오가며 하나씩 써서 1.7us. Exit 85초 63개 107us, scam 55초 50개 60us.
    // 메시 타일이고 다중 행성 선도 딸린 행성도 없는 보통 경우만 맡고, 나머지는 예전처럼 게임 함수를 부른다.
    internal static unsafe class TileFade
    {
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern int sf_glow_fade(long* tile, long* go, int n, int* off, int* o, long type, int paused, int alpha, int icon, byte* done);
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern void sf_glow_fadepeek(long mat, long top, long edge, int alpha, int icon, int* o);
#if DEV || AUTOTEST
        internal static bool Enabled = true;
#else
        internal const bool Enabled = true;
#endif
        private static readonly int[] at = new int[18]; private static bool ready; private static string why = "준비 안 됨"; private static int toProve, icon; private static Action<scrFloor> late;
        private static long[] tile = new long[64], go = new long[64]; private static byte[] done = new byte[64]; internal static long Done, Back;
        private static readonly AccessTools.FieldRef<scrFloor, float> wasOpacity = AccessTools.FieldRefAccess<scrFloor, float>("opacityLastFrame"), wasGlow = AccessTools.FieldRefAccess<scrFloor, float>("glowMultiplierLastFrame");

        internal static void Install()
        {
            ready = false; toProve = 32;
            try
            {
                int i = 0; foreach (var name in new[] { "nextfloor", "multiplanetLine", "opacity", "opacityLastFrame", "glowMultiplier", "glowMultiplierLastFrame", "holdLength", "dummyPlanets", "", "topGlow", "outlineSprite", "outline", "isFake", "lastPos", "lastScale", "isTweening", "isFading", "isChangingGlowMult" })
                {
                    var f = i == 8 ? AccessTools.Field(typeof(List<PlanetRenderer>), "_size") : AccessTools.Field(typeof(scrFloor), name); if (f == null) throw new MissingFieldException(name);
                    var want = i == 0 ? typeof(scrFloor) : i == 1 ? typeof(LineRenderer) : i <= 5 ? typeof(float) : i == 6 || i == 8 ? typeof(int) : i == 7 ? typeof(List<PlanetRenderer>) : i <= 10 ? typeof(SpriteRenderer) : i == 13 || i == 14 ? typeof(Vector3) : typeof(bool);
                    if (f.FieldType != want) throw new InvalidOperationException("형식 " + name + " " + f.FieldType.Name); at[i++] = Unity.Collections.LowLevel.Unsafe.UnsafeUtility.GetFieldOffset(f);
                }
                icon = Shader.PropertyToID("_IconColor"); late = (Action<scrFloor>)Delegate.CreateDelegate(typeof(Action<scrFloor>), AccessTools.DeclaredMethod(typeof(scrFloor), "LateUpdate")); ready = true;
            }
            catch (Exception e) { why = e.Message; Lg.I("[타일 흐려짐 묶음] 쓰지 않음: " + why); }
        }
        internal static bool Usable { get { return Enabled && ready && TileGlow.Usable && FloorLateFix.Enabled && FloorLateFix.Replaced == 4; } }

        // owner 의 앞 n 개 가운데 보통 것을 처리하고, 처리한 자리에 1(발광만)·2(불투명도)가 든 배열을 돌려준다. null 이면 아무것도 하지 않았다
        internal static byte[] Pass(TileRest.Rec[] owner, int n)
        {
            var c = ADOBase.controller; if (!c || !c.gameworld) { Turned++; return null; } if (TileGlow.MeshType == 0) { TileGlow.Learn(owner[0].F.floorRenderer); if (TileGlow.MeshType == 0) { Turned++; return null; } } if (done.Length < n) { tile = new long[owner.Length]; go = new long[owner.Length]; done = new byte[owner.Length]; }
            for (int i = 0; i < n; i++) { var r = owner[i]; tile[i] = TileRest.Address(r.F); if (r.Go == 0) r.Go = EngineRead.Ptr(r.F.gameObject); go[i] = r.At < 0 ? 0 : r.Go; }
            bool paused = c.paused; int k; float[] a = null, b = null;
#if DEV || AUTOTEST
            bool look = Verify; if (Bend) paused = !paused;   // 대조군: 아이콘 색을 빼먹는다
#else
            const bool look = false;
#endif
            if (toProve > 0 || look) { a = new float[n]; b = new float[n]; for (int i = 0; i < n; i++) { a[i] = wasOpacity(owner[i].F); b[i] = wasGlow(owner[i].F); } }
            fixed (long* t = tile) fixed (long* g = go) fixed (int* o = TileGlow.Offsets) fixed (int* p = at) fixed (byte* d = done) k = sf_glow_fade(t, g, n, o, p, TileGlow.MeshType, paused ? 1 : 0, scrFloor.ShaderProperty_Alpha, icon, d);
            Done += k; Back += n - k;
            for (int i = 0; i < n; i++) if (done[i] == 2) { ObjFloorBatch.AlphaSet(owner[i].F); if (!paused) ObjFloorBatch.PropTouch(owner[i].F); }
            if (a != null) Check(owner, n, a, b);
            return done;
        }

        // 켠 뒤 처음 몇 개(시험 빌드에서 대조를 켜면 전부): 지난 프레임 값을 되돌려 놓고 게임 함수를 이어서 불러, 남은 값이 하나도 달라지지 않는지 본다
        internal static long Checks, Wrong;
        private static void Check(TileRest.Rec[] owner, int n, float[] a, float[] b)
        {
            int* x = stackalloc int[20]; int* y = stackalloc int[20];
            for (int i = 0; i < n; i++)
            {
                if (done[i] == 0) continue; if (toProve > 0) toProve--; else if (!Verifying) return;
                var f = owner[i].F; Peek(f, x); bool t0 = f.isTweening, t1 = f.isFading, t2 = f.isChangingGlowMult; wasOpacity(f) = a[i]; wasGlow(f) = b[i]; late(f); Peek(f, y); Checks++;
                bool same = t0 == f.isTweening && t1 == f.isFading && t2 == f.isChangingGlowMult && wasOpacity(f) == f.opacity && wasGlow(f) == f.glowMultiplier; for (int j = 0; j < 20; j++) if (x[j] != y[j]) same = false; if (same) continue;
                Wrong++; if (Wrong < 6) { string s = "", u = ""; for (int j = 0; j < 20; j++) { s += x[j].ToString("X") + " "; u += y[j].ToString("X") + " "; } Lg.I("[타일 흐려짐 묶음] 다름 " + f.seqID + " 한 일 " + done[i] + " | " + s + "| " + u); }
                if (!Verifying) { ready = false; why = "게임과 값이 다름"; Lg.I("[타일 흐려짐 묶음] 쓰지 않음: " + why); return; }
            }
        }
        private static void Peek(scrFloor f, int* o) { sf_glow_fadepeek(EngineRead.Ptr(f.floorRenderer.material), EngineRead.Ptr(f.topGlow), f.outlineSprite ? EngineRead.Ptr(f.outlineSprite) : 0, scrFloor.ShaderProperty_Alpha, icon, o); }
        private static long Turned;
        internal static string State() { return ready ? " | 흐려짐 묶음 " + Done + " 돌려보냄 " + Back + (Turned > 0 ? " 못 함 " + Turned : "") + (Usable ? "" : " (지금 못 씀: 색 묶음 " + TileGlow.Usable + " 자리 읽기 줄이기 " + FloorLateFix.Enabled + "/" + FloorLateFix.Replaced + ")") : " | 흐려짐 묶음 안 함 " + why; }
#if DEV || AUTOTEST
        internal static bool Verify, Bend; private static bool Verifying { get { return Verify; } }
        internal static string Command(string s)
        {
            if (s == "on") Enabled = true; else if (s == "off") Enabled = false; else if (s == "verify") { Verify = true; Checks = Wrong = 0; } else if (s == "verify off") Verify = false; else if (s == "reset") Done = Back = 0;
            return "켬 " + Enabled + State() + " 대조 " + Checks + " 다름 " + Wrong;
        }
#else
        private const bool Verifying = false;
#endif
    }
}
