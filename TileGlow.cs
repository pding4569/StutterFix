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
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern int sf_glow_gather(long* tile, long* go, int n, int* off, long* type, int most, int room, int* who, long* mat, float* shift, float* span, int* kinds, int* rest, int* restCount, int* flat);
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern void sf_glow_flat(long* tile, int* who, long* mat, float* amount, int* kinds, Color* given, int n, int* off, int now, byte* done);
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern int sf_glow_apply(long* tile, int* who, long* mat, float* amount, int* kinds, Color* given, int n, int* off, int key, byte* done);
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern void sf_glow_now(long* mat, int* kinds, int n, int ptr, int key, Color* color, byte* known);
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern void sf_glow_peek(long mat, int key, int* o);
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern void sf_glow_why(int* o);
        internal static bool Enabled = true;
#if DEV || AUTOTEST
        internal static int Most = (int)TrackColorType.Rainbow;   // 3 이면 무지개·번갈아 타일은 원래 함수로(비교용)
#else
        private const int Most = (int)TrackColorType.Rainbow;
#endif
        private static readonly int[] off = new int[12]; private static int code = -1, toProve; private static readonly long[] type = new long[3];   // 메시 타일 모습, 스프라이트 타일 모습, SpriteRenderer
        private static string why = "";
        private static int[] who = new int[0], kinds, slots; private static Color[] given, before; private static long[] mats; private static float[] shift, span; private static byte[] done;
        internal static long Done, Slow, Back, Flats;
        private static Action<scrFloor> update;

        internal static bool Usable { get { return Enabled && code == 0; } }
#if DEV || AUTOTEST
        internal static void Peek(Material m, int* o) { sf_glow_peek(*(long*)(TileRest.Address(m) + off[0]), scrFloor.ShaderProperty_Color, o); }
#endif

        internal static void Install(int[] tile)
        {
            code = -1; type[0] = type[1] = type[2] = 0; toProve = 48;
            try
            {
                off[0] = tile[0]; off[1] = tile[5]; off[2] = tile[6]; off[3] = tile[9]; int i = 4;
                foreach (var f in new[] { At(typeof(scrFloor), "floorRenderer", typeof(FloorRenderer)), At(typeof(scrFloor), "specialTimeOffset", typeof(float)), At(typeof(scrFloor), "specialAnimDuration", typeof(float)), At(typeof(scrFloor), "specialColor1", typeof(Color)), At(typeof(scrFloor), "specialColor2", typeof(Color)), At(typeof(FloorRenderer), "material", typeof(Material)), At(typeof(FloorRenderer), "cachedColor", typeof(Color)), At(typeof(FloorRenderer), "renderer", typeof(Renderer)) }) off[i++] = f;
                if ((int)TrackColorType.Glow != 2 || (int)TrackColorType.Blink != 3 || (int)TrackColorType.Switch != 4 || (int)TrackColorType.Rainbow != 5 || sizeof(Color) != 16) throw new InvalidOperationException("열거 값");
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

        // 번갈아(Switch): 시각을 더한 값이 float 로 잘리는지에 따라 답이 갈리는 순간이면 0(게임 함수에 맡긴다), 첫 색 1, 둘째 색 2
        private static int Side(float time, float shift, float span)
        {
            double num2 = span, a = (double)(float)((double)time + shift) % num2, b = ((double)time + shift) % num2, half = num2 / 2.0; bool x = a < half; return x == b < half && x == (float)a < (float)half ? x ? 1 : 2 : 0;
        }
        // 무지개(Rainbow). 게임 식은 HSVToRGB(num / num2 % 1f, S, V) 인데 중간값을 어디서 float 로 자르는지는 JIT 가 정한다. 넷 가운데 게임 함수와 같은 답을 내는 것을 처음 타일들로 고른다.
        // PLUM 555초: 무지개 타일 386개가 하나씩 원래 함수로 돌아 프레임당 248us 였다(2026-12-28)
        private static float Hue(int way, float time, float shift, float span)
        {
#if DEV || AUTOTEST
            if (Bend) time += 0.001f;
#endif
            double num = (double)time + shift; if (way == 0 || way == 2) num = (float)num; double q = num / span; if (way >= 2) q = (float)q; return (float)(q % 1.0);
        }
        private static Color Turn(float hue, Color was) { Color.RGBToHSV(was, out float _, out float S, out float V); var c = Color.HSVToRGB(hue, S, V); return new Color(c.r, c.g, c.b, was.a); }
        private static int way = -1, fits = 15;   // way: 고른 계산법(-1 고르는 중, 4 없음)
        private static Color Rainbow(scrFloor f, float time, float shift, float span, Color was)
        {
            if (way >= 0) return Turn(Hue(way, time, shift, span), was);
            float hue = float.NaN; bool split = false; for (int k = 0; k < 4; k++) if ((fits >> k & 1) != 0) { float h = Hue(k, time, shift, span); if (hue != hue) hue = h; else if (h != hue) split = true; }
            if (!split && hue == hue) return Turn(hue, was);   // 남은 계산법의 답이 모두 같다: 어느 것이든 된다
            update(f); Color got = f.floorRenderer.color; int left = 0; for (int k = 0; k < 4; k++) { if ((fits >> k & 1) == 0) continue; if (Equal(Turn(Hue(k, time, shift, span), was), got)) { left++; way = k; } else fits &= ~(1 << k); }
            if (left == 1) Lg.I("[타일 색 묶음] 무지개 계산법 " + way); else if (left > 1) way = -1; else { way = 4; Lg.I("[타일 색 묶음] 무지개 타일은 게임 함수로: 같은 답을 내는 계산법이 없음"); }
            return got;
        }
        private static bool Equal(Color a, Color b) { int* x = (int*)&a; int* y = (int*)&b; return x[0] == y[0] && x[1] == y[1] && x[2] == y[2] && x[3] == y[3]; }

        // 이번 프레임에 할 일이 있는 타일 가운데 보통 것의 색을 쓰고, 나머지의 자리 번호(없어진 타일은 ~번호)를 rest 에 넣어 그 수를 돌려준다
        internal static int Pass(TileRest.Rec[] list, long[] tile, long[] go, int[] slotAt, int[] rest, int count)
        {
            if (who.Length < count) { int n = list.Length; who = new int[n]; kinds = new int[n]; given = new Color[n]; before = new Color[n]; slots = new int[n]; mats = new long[n]; shift = new float[n]; span = new float[n]; done = new byte[n]; }
            int others = 0, m, flat = 0, room = who.Length;
            fixed (long* t = tile) fixed (long* g = go) fixed (int* o = off) fixed (int* w = who) fixed (long* x = mats) fixed (float* s = shift) fixed (float* d = span) fixed (int* b = kinds) fixed (Color* gc = given) fixed (Color* bc = before) fixed (int* r = rest) fixed (int* sl = slots) fixed (byte* dn = done) fixed (long* ty = type)
            {
                m = sf_glow_gather(t, g, count, o, ty, Most, room, w, x, s, d, b, r, &others, &flat);
                if (type[0] == 0 || type[1] == 0) for (int i = 0; i < others; i++) if (r[i] >= 0) Learn(list[r[i]].F.floorRenderer);
                if (flat > 0) others = Flat(list, room - flat, flat, t, w, x, s, d, b, gc, bc, o, dn, r, others);
                if (m == 0) return others;
                sf_glow_now(x, b, m, o[0], scrFloor.ShaderProperty_Color, bc, dn);
                float now = Time.time, ls = float.NaN, ld = 0f, amount = 0f; int lb = -1;
                for (int i = 0; i < m; i++)
                {
                    sl[i] = slotAt[w[i]]; float a = s[i], c = d[i]; int kind = b[i];
                    if (kind >= 4)
                    {
                        long f = t[w[i]]; if (kind == 4) { int side = Side(now, a, c); if (side == 0) s[i] = float.NaN; else gc[i] = *(Color*)(f + o[side == 1 ? 7 : 8]); continue; }
                        if (way == 4) { s[i] = float.NaN; continue; } if (dn[i] == 0) bc[i] = list[w[i]].F.floorRenderer.color; Color was = bc[i]; gc[i] = Rainbow(list[w[i]].F, now, a, c, was); continue;
                    }
                    if (a != ls || c != ld || kind != lb) { ls = a; ld = c; lb = kind; amount = lb == 3 ? Blink(now, a, c) : Glow(now, a, c); }   // 이웃 타일은 박자가 같은 때가 많다
                    s[i] = amount;
                }
                TileRest.sf_mat_ready(x, sl, m, o[0], 0); for (int i = 0; i < m; i++) if (sl[i] > 0) slotAt[w[i]] = sl[i];
                Slow += sf_glow_apply(t, w, x, s, b, gc, m, o, scrFloor.ShaderProperty_Color, dn);
                if (toProve > 0) Prove(list, m);
#if DEV || AUTOTEST
                if (Verify) Compare(list, m);
#endif
                TileRest.sf_mat_seal(x, sl, m, o[0]);
                for (int i = 0; i < m; i++) if (dn[i] == 0) { r[others++] = w[i]; Back++; }
            }
            Done += m; TileRest.Calls += m;
            if (ObjFloorBatch.Grouped || TrackFloorBatch.Enabled) for (int i = 0; i < m; i++) if (done[i] != 0) { var r = list[who[i]]; ObjFloorBatch.TouchTag(r.F.floorRenderer, ref r.Tag); }
            return others;
        }

        internal static long MeshType { get { return type[0]; } }
        internal static int[] Offsets { get { return off; } }
        internal static void Learn(FloorRenderer f)
        {
            if (!f) return; long at = *(long*)TileRest.Address(f);
            if (f.GetType() == typeof(FloorMeshRenderer)) type[0] = at;
            else if (f.GetType() == typeof(FloorSpriteRenderer) && f.renderer && f.renderer.GetType() == typeof(SpriteRenderer)) { type[2] = *(long*)TileRest.Address(f.renderer); type[1] = at; }
        }
        // 스프라이트로 그리는 타일(옛 형식 맵). Flower 185초: 타일 206개가 하나씩 원래 함수로 돌아 프레임당 96us 였다(2026-12-28)
        private static int Flat(TileRest.Rec[] list, int from, int m, long* t, int* w, long* x, float* s, float* d, int* b, Color* gc, Color* bc, int* o, byte* dn, int* r, int others)
        {
            float now = Time.time, ls = float.NaN, ld = 0f, amount = 0f; int lb = -1; bool read = false;
            for (int i = from; i < from + m; i++)
            {
                float a = s[i], c = d[i]; int kind = b[i];
                if (kind == 4) { long f = t[w[i]]; int side = Side(now, a, c); if (side == 0) s[i] = float.NaN; else gc[i] = *(Color*)(f + o[side == 1 ? 7 : 8]); continue; }
                if (kind == 5)
                {
                    if (way == 4) { s[i] = float.NaN; continue; } if (!read) { read = true; sf_glow_flat(t, w + from, x + from, s + from, b + from, bc + from, m, o, 1, dn + from); }
                    gc[i] = Rainbow(list[w[i]].F, now, a, c, bc[i]); continue;
                }
                if (a != ls || c != ld || kind != lb) { ls = a; ld = c; lb = kind; amount = lb == 3 ? Blink(now, a, c) : Glow(now, a, c); }
                s[i] = amount;
            }
            sf_glow_flat(t, w + from, x + from, s + from, b + from, gc + from, m, o, 0, dn + from);
            if (toProve > 0) ProveFlat(list, from, m);
#if DEV || AUTOTEST
            if (Verify) CompareFlat(list, from, m);
#endif
            for (int i = from; i < from + m; i++) if (dn[i] == 0) { r[others++] = w[i]; Back++; }
            Done += m; Flats += m; TileRest.Calls += m; return others;
        }
        private static void ProveFlat(TileRest.Rec[] list, int from, int m)
        {
            for (int k = 0; k < 8 && toProve > 0; k++)
            {
                int i = from + (int)((k * 2654435761L + toProve) % m); if (done[i] == 0) continue; var f = list[who[i]].F; var look = f.floorRenderer; Color a = look.color; if (kinds[i] == 5) look.color = before[i]; update(f); toProve--;
                if (a.Equals(look.color)) continue;
                code = 201; why = "게임과 값이 다름(스프라이트) " + a + " " + look.color; Lg.I("[타일 색 묶음] 쓰지 않음: " + why); return;
            }
        }

        // 켠 뒤 처음 몇 개는 게임 함수를 이어서 불러 같은 값이 나오는지 본다(같은 프레임이면 시각이 같아 결과도 같아야 한다)
        private static void Prove(TileRest.Rec[] list, int m)
        {
            for (int k = 0; k < 8 && toProve > 0; k++)
            {
                int i = (int)((k * 2654435761L + toProve) % m); if (done[i] == 0) continue; var f = list[who[i]].F; var look = f.floorRenderer; Color a = look.cachedColor, b = look.color; if (kinds[i] == 5) look.color = before[i]; update(f); toProve--;
                if (a.Equals(look.cachedColor) && b.Equals(look.color)) continue;
                code = 200; why = "게임과 값이 다름 " + a + " " + look.cachedColor; Lg.I("[타일 색 묶음] 쓰지 않음: " + why); return;
            }
        }
        private static string Reasons() { int* w = stackalloc int[8]; sf_glow_why(w); string s = "(이유"; for (int i = 0; i < 8; i++) s += " " + w[i]; return s + ")"; }
        internal static string State() { return code == 0 ? " (묶음 " + Done + (Flats > 0 ? " 그중 스프라이트 " + Flats : "") + " 엔진 함수로 " + Slow + (Slow > 0 ? Reasons() : "") + " 돌려보냄 " + Back + ")" : " (묶음 안 함 " + why + ")"; }
#if DEV || AUTOTEST
        internal static bool Bend; internal static long Rainbows;   // Bend: 대조군(시각을 조금 어긋나게)
        internal static bool Verify; internal static long Checks, Wrong; private static uint pick = 3;
        private static void Compare(TileRest.Rec[] list, int m)
        {
            int* a = stackalloc int[12]; int* b = stackalloc int[12]; int key = scrFloor.ShaderProperty_Color;
            for (int k = 0; k < 24; k++)
            {
                pick = unchecked(pick * 1664525u + 1013904223u); int i = (int)((pick >> 8) % (uint)m); if (done[i] == 0) continue; var f = list[who[i]].F; var look = f.floorRenderer; long mat = EngineRead.Ptr(look.material); if (mat == 0) continue;
                var was = look.cachedColor; sf_glow_peek(mat, key, a); if (kinds[i] == 5) look.color = before[i]; update(f); sf_glow_peek(mat, key, b); var now = look.cachedColor; Checks++; if (kinds[i] >= 4) Rainbows++; bool same = Same(was, now); for (int j = 0; j < 12; j++) if (a[j] != b[j]) same = false; if (same) continue;
                Wrong++; if (Wrong < 6) { string s = "", u = ""; for (int j = 0; j < 12; j++) { s += a[j].ToString("X") + " "; u += b[j].ToString("X") + " "; } Lg.I("[타일 색 묶음] 다름 " + f.seqID + " 종류 " + f.specialColorType + " 비율 " + shift[i].ToString("R") + " | " + s + "| " + u); }
            }
        }
        private static void CompareFlat(TileRest.Rec[] list, int from, int m)
        {
            for (int k = 0; k < 24; k++)
            {
                pick = unchecked(pick * 1664525u + 1013904223u); int i = from + (int)((pick >> 8) % (uint)m); if (done[i] == 0) continue; var f = list[who[i]].F; var look = f.floorRenderer; Color a = look.color; if (kinds[i] == 5) look.color = before[i]; update(f); Color b = look.color;
                Checks++; if (kinds[i] >= 4) Rainbows++; if (Same(a, b)) continue; Wrong++; if (Wrong < 6) Lg.I("[타일 색 묶음] 다름(스프라이트) " + f.seqID + " 종류 " + f.specialColorType + " " + a + " " + b);
            }
        }
        private static bool Same(Color a, Color b) { int* x = (int*)&a; int* y = (int*)&b; return x[0] == y[0] && x[1] == y[1] && x[2] == y[2] && x[3] == y[3]; }
        internal static string Command(string a)
        {
            if (a == "on") Enabled = true; else if (a == "off") Enabled = false; else if (a == "verify") { Verify = true; Checks = Wrong = Rainbows = 0; } else if (a == "verify off") Verify = false; else if (a == "reset") Done = Slow = Back = 0;
            return "켬 " + Enabled + State() + " | 대조 " + Checks + " (무지개·번갈아 " + Rainbows + ") 다름 " + Wrong;
        }
#endif
    }
}
