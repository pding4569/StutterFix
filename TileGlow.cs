using System;
using System.Runtime.InteropServices;
using DG.Tweening;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    // 반짝임(Glow)·깜빡임(Blink) 타일의 매 프레임 색 쓰기를 네이티브에서 한 번에 한다(native/sfnative/tileglow.cpp). TileRest 가 부른다.
    // 2026-12-23 PLUM 566초: 타일 584개의 색 갱신이 프레임당 0.63ms(메인 스레드의 4분의 1). 타일 하나가 관리 코드와 엔진을 오가며 열 개 남짓한 객체를
    // 차례로 따라가고, 색 계산은 그중 작은 몫이다. 두 색 사이 어디쯤인지(비율)는 게임과 같은 식을 같은 Mono 로 계산하고, 색 섞기와 쓰기만 모아서 한다.
    // 메시 타일이고 아이콘이 움직이지 않는 것만 맡고, 나머지는 자리 번호만 돌려받아 예전처럼 게임 함수를 부른다.
    internal static unsafe class TileGlow
    {
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern int sf_glow_init(long module, float* a, float* b, float* t, float* want, int n);
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern int sf_glow_gather(long* tile, long* go, int n, int* off, long type, int* who, long* mat, float* shift, float* span, int* blink, int* rest, int* restCount);
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern int sf_glow_apply(long* tile, int* who, long* mat, float* amount, int n, int* off, int key, byte* done);
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern void sf_glow_peek(long mat, int key, int* o);
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern void sf_glow_why(int* o);
        internal static bool Enabled = true;
        private static readonly int[] off = new int[11]; private static int code = -1, toProve; private static long type; private static string why = "";
        private static int[] who = new int[0], blink, slots; private static long[] mats; private static float[] shift, span; private static byte[] done;
        internal static long Done, Slow, Back;
        private static Action<scrFloor> update;

        internal static bool Usable { get { return Enabled && code == 0; } }
#if DEV || AUTOTEST
        internal static void Peek(Material m, int* o) { sf_glow_peek(*(long*)(TileRest.Address(m) + off[0]), scrFloor.ShaderProperty_Color, o); }
#endif

        internal static void Install(int[] tile)
        {
            code = -1; type = 0; toProve = 48;
            try
            {
                off[0] = tile[0]; off[1] = tile[5]; off[2] = tile[6]; off[3] = tile[9]; int i = 4;
                foreach (var f in new[] { At(typeof(scrFloor), "floorRenderer", typeof(FloorRenderer)), At(typeof(scrFloor), "specialTimeOffset", typeof(float)), At(typeof(scrFloor), "specialAnimDuration", typeof(float)), At(typeof(scrFloor), "specialColor1", typeof(Color)), At(typeof(scrFloor), "specialColor2", typeof(Color)), At(typeof(FloorRenderer), "material", typeof(Material)), At(typeof(FloorRenderer), "cachedColor", typeof(Color)) }) off[i++] = f;
                if ((int)TrackColorType.Glow != 2 || (int)TrackColorType.Blink != 3 || sizeof(Color) != 16) throw new InvalidOperationException("열거 값");
                update = (Action<scrFloor>)Delegate.CreateDelegate(typeof(Action<scrFloor>), AccessTools.DeclaredMethod(typeof(scrFloor), "Update"));
                const int n = 1500; var a = new Color[n]; var b = new Color[n]; var t = new float[n]; var want = new Color[n]; var r = new System.Random(5);
                for (int k = 0; k < n; k++) { a[k] = Some(r); b[k] = Some(r); t[k] = k < 8 ? k * 0.5f - 1f : (float)r.NextDouble(); want[k] = Color.Lerp(a[k], b[k], t[k]); }
                fixed (Color* x = a) fixed (Color* y = b) fixed (float* z = t) fixed (Color* w = want) code = sf_glow_init(EngineRead.Module, (float*)x, (float*)y, z, (float*)w, n);
                if (code != 0) why = "엔진 코드가 다름 " + code;
            }
            catch (Exception e) { code = -2; why = e.Message; }
            Lg.I("[타일 색 묶음] " + (code == 0 ? "준비됨" : "쓰지 않음: " + why));
        }
        private static Color Some(System.Random r) { return new Color((float)r.NextDouble(), (float)r.NextDouble(), (float)r.NextDouble() * 2f, r.Next(3) == 0 ? 1f : (float)r.NextDouble()); }
        private static int At(Type t, string name, Type want) { var f = AccessTools.Field(t, name); if (f == null || f.FieldType != want) throw new InvalidOperationException("필드 " + name); return Unity.Collections.LowLevel.Unsafe.UnsafeUtility.GetFieldOffset(f); }

        // scrFloor.Update 의 식 그대로 (계산 정밀도가 달라지지 않게 모양도 같게)
        private static float Glow(float time, float shift, float span) { float num = time + shift; float num2 = span; return (1f - Mathf.Cos(MathF.PI * 2f * (num / num2))) / 2f; }
        private static float Blink(float time, float shift, float span) { float num = time + shift; float num2 = span; return DOVirtual.EasedValue(0f, 1f, num % num2 / num2, Ease.Linear); }

        // 이번 프레임에 할 일이 있는 타일 가운데 보통 것의 색을 쓰고, 나머지의 자리 번호(없어진 타일은 ~번호)를 rest 에 넣어 그 수를 돌려준다
        internal static int Pass(TileRest.Rec[] list, long[] tile, long[] go, int[] slotAt, int[] rest, int count)
        {
            if (type == 0) for (int i = 0; i < count && type == 0; i++) { var f = list[i].F.floorRenderer; if (f is FloorMeshRenderer && f.GetType() == typeof(FloorMeshRenderer)) type = *(long*)TileRest.Address(f); }
            if (who.Length < count) { int n = list.Length; who = new int[n]; blink = new int[n]; slots = new int[n]; mats = new long[n]; shift = new float[n]; span = new float[n]; done = new byte[n]; }
            int others = 0, m;
            fixed (long* t = tile) fixed (long* g = go) fixed (int* o = off) fixed (int* w = who) fixed (long* x = mats) fixed (float* s = shift) fixed (float* d = span) fixed (int* b = blink) fixed (int* r = rest) fixed (int* sl = slots) fixed (byte* dn = done)
            {
                m = sf_glow_gather(t, g, count, o, type, w, x, s, d, b, r, &others); if (m == 0) return others;
                float now = Time.time, ls = float.NaN, ld = 0f, amount = 0f; int lb = -1;
                for (int i = 0; i < m; i++)
                {
                    sl[i] = slotAt[w[i]]; float a = s[i], c = d[i];
                    if (a != ls || c != ld || b[i] != lb) { ls = a; ld = c; lb = b[i]; amount = lb != 0 ? Blink(now, a, c) : Glow(now, a, c); }   // 이웃 타일은 박자가 같은 때가 많다
                    s[i] = amount;
                }
                TileRest.sf_mat_ready(x, sl, m, o[0], 0); for (int i = 0; i < m; i++) if (sl[i] > 0) slotAt[w[i]] = sl[i];
                Slow += sf_glow_apply(t, w, x, s, m, o, scrFloor.ShaderProperty_Color, dn);
                if (toProve > 0) Prove(list, m);
#if DEV || AUTOTEST
                if (Verify) Compare(list, m);
#endif
                TileRest.sf_mat_seal(x, sl, m, o[0]);
                for (int i = 0; i < m; i++) if (dn[i] == 0) { r[others++] = w[i]; Back++; }
            }
            Done += m; TileRest.Calls += m;
            if (ObjFloorBatch.Grouped || TrackFloorBatch.Enabled) for (int i = 0; i < m; i++) if (done[i] != 0) ObjFloorBatch.PropTouch(list[who[i]].F.floorRenderer);
            return others;
        }

        // 켠 뒤 처음 몇 개는 게임 함수를 이어서 불러 같은 값이 나오는지 본다(같은 프레임이면 시각이 같아 결과도 같아야 한다)
        private static void Prove(TileRest.Rec[] list, int m)
        {
            for (int k = 0; k < 8 && toProve > 0; k++)
            {
                int i = (int)((k * 2654435761L + toProve) % m); if (done[i] == 0) continue; var f = list[who[i]].F; var look = f.floorRenderer; Color a = look.cachedColor, b = look.color; update(f); toProve--;
                if (a.Equals(look.cachedColor) && b.Equals(look.color)) continue;
                code = 200; why = "게임과 값이 다름 " + a + " " + look.cachedColor; Lg.I("[타일 색 묶음] 쓰지 않음: " + why); return;
            }
        }
        private static string Reasons() { int* w = stackalloc int[8]; sf_glow_why(w); string s = "(이유"; for (int i = 0; i < 8; i++) s += " " + w[i]; return s + ")"; }
        internal static string State() { return code == 0 ? " (묶음 " + Done + " 엔진 함수로 " + Slow + (Slow > 0 ? Reasons() : "") + " 돌려보냄 " + Back + ")" : " (묶음 안 함 " + why + ")"; }
#if DEV || AUTOTEST
        internal static bool Verify; internal static long Checks, Wrong; private static uint pick = 3;
        private static void Compare(TileRest.Rec[] list, int m)
        {
            int* a = stackalloc int[12]; int* b = stackalloc int[12]; int key = scrFloor.ShaderProperty_Color;
            for (int k = 0; k < 24; k++)
            {
                pick = unchecked(pick * 1664525u + 1013904223u); int i = (int)((pick >> 8) % (uint)m); if (done[i] == 0) continue; var f = list[who[i]].F; var look = f.floorRenderer; long mat = EngineRead.Ptr(look.material); if (mat == 0) continue;
                var was = look.cachedColor; sf_glow_peek(mat, key, a); update(f); sf_glow_peek(mat, key, b); var now = look.cachedColor; Checks++; bool same = Same(was, now); for (int j = 0; j < 12; j++) if (a[j] != b[j]) same = false; if (same) continue;
                Wrong++; if (Wrong < 6) { string s = "", u = ""; for (int j = 0; j < 12; j++) { s += a[j].ToString("X") + " "; u += b[j].ToString("X") + " "; } Lg.I("[타일 색 묶음] 다름 " + f.seqID + " 종류 " + f.specialColorType + " 비율 " + shift[i].ToString("R") + " | " + s + "| " + u); }
            }
        }
        private static bool Same(Color a, Color b) { int* x = (int*)&a; int* y = (int*)&b; return x[0] == y[0] && x[1] == y[1] && x[2] == y[2] && x[3] == y[3]; }
        internal static string Command(string a)
        {
            if (a == "on") Enabled = true; else if (a == "off") Enabled = false; else if (a == "verify") { Verify = true; Checks = Wrong = 0; } else if (a == "verify off") Verify = false; else if (a == "reset") Done = Slow = Back = 0;
            return "켬 " + Enabled + State() + " | 대조 " + Checks + " 다름 " + Wrong;
        }
#endif
    }
}
