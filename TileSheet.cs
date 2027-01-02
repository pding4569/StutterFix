using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HarmonyLib;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;

namespace StutterFix
{
    // 타일 재질 쓰기를 모아서 (2026-12-29).
    //
    // 편집기에서 재생을 누르거나 정지하면 게임은 타일마다 재질 속성을 약 45번 쓴다(모두 되돌리기 20번, 아이콘 6번, 스타일 8번, 색 …). 같은 속성을 여러 번 쓰고,
    // 거의 다 이미 들어 있는 값이다. 타일 15,000개 맵에서 재생에 약 35ms, 정지에 75ms.
    //
    // 이벤트를 입히는 동안에는 속성마다 마지막 값만 적어 두고, 다 입힌 뒤 엔진이 지금 들고 있는 값(그리기에 쓰는 바로 그 자료)과 한 번에 비교해
    // 다른 것만 유니티 함수로 쓴다. "전에 같은 인자로 불렀으니 같을 것" 이라고 짐작하지 않고 실제 값을 읽으므로, 그사이 다른 코드가 바꾼 것도 고쳐진다.
    // 엔진 쪽 코드(sf_sheet_differ)는 읽기만 한다. 엔진 코드가 다르거나, 다른 모드가 이 함수들을 고쳤으면 쓰지 않는다.
    internal static unsafe class TileSheet
    {
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern int sf_sheet_init(long module, ulong* seen);
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern long sf_sheet_texture(long obj, int key);
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern int sf_sheet_differ(long* obj, byte* rows, int stride, int n, int pass, int* key, int* kind, int* off, int slots, long* known, int most, uint* differ);

        internal static bool Enabled = true, IsOpen; internal static long Passes, Writes, Rows, Set, Direct; internal static string Off = ""; internal static double FlushMs;
        // FloorMatReset 이 되돌리는 속성과 같은 목록. 0 숫자, 1 색·벡터, 2 그림
        private static readonly string[] names = { "_Color", "_Alpha", "_UV2Offset", "_IconTex", "_IconOutlineTex", "_IconFlipped", "_IconColor", "_IconAngle", "_IconScale", "_CommentColor",
            "_MainTex", "_TileTex", "_TileScale", "_TextureRatio", "_PerlinTex", "_ShadowTune", "_ShadowColor", "_Sprite", "_Flash", "_FlashColor" };
        private static readonly int[] kind = { 1, 0, 1, 2, 2, 0, 1, 0, 0, 1, 2, 2, 0, 0, 2, 0, 1, 0, 0, 0 };   // _FlashColor 는 이름과 달리 숫자다
        private static readonly int[] ids = new int[names.Length], at = new int[names.Length]; private const int Head = 16, Most = 64; private static int stride, colorId;
        private sealed class RefEq : IEqualityComparer<Material> { public bool Equals(Material a, Material b) { return ReferenceEquals(a, b); } public int GetHashCode(Material o) { return RuntimeHelpers.GetHashCode(o); } }
        private static Material[] mats; private static Dictionary<Material, int> index; private static List<scrFloor> floors; private static int count, cur, pass, missed; private static byte* rows, plain; private static int plainPass; private static bool plainOk, plainUsed; private static int room; private static uint[] differ;
        private static readonly List<Texture> table = new List<Texture>(); private static readonly Texture[] lastTex = new Texture[names.Length]; private static readonly int[] lastNo = new int[names.Length]; private static readonly int[] firstRow = new int[names.Length * Most]; private static readonly long[] known = new long[names.Length * Most];
        private static bool installed; private static int state; private static readonly List<MethodBase> places = new List<MethodBase>();

        internal static void Install(Harmony h)
        {
            installed = false; state = 0; places.Clear(); Off = "";
            try
            {
                int o = Head; stride = 0;
                for (int k = 0; k < names.Length; k++) { ids[k] = Shader.PropertyToID(names[k]); if (kind[k] == 1) { at[k] = o; o += 16; } }
                for (int k = 0; k < names.Length; k++) if (kind[k] != 1) { at[k] = o; o += 4; }
                stride = (o + 15) & ~15; colorId = ids[0];
                var remake = AccessTools.Method(typeof(scnGame), "RemakePath"); var apply = AccessTools.Method(typeof(scnGame), "ApplyEventsToFloors", new[] { typeof(List<scrFloor>), typeof(ADOFAI.LevelData), typeof(scrLevelMaker), typeof(List<ADOFAI.LevelEvent>) });
                if (remake == null || apply == null) { Off = "대상 함수"; return; }
                foreach (var w in new[] { ("SetIconSprite", 2), ("SetIconOutlineSprite", 2), ("SetIconFlipped", 1), ("SetIconColor", 1), ("SetIconAngle", 1), ("SetIconScale", 1), ("UpdateCommentGlow", 1), ("SetTrackStyle", 8), ("Start", 2), ("UpdateMultitapTexture", 1) })
                    if (!Change(h, AccessTools.DeclaredMethod(typeof(scrFloor), w.Item1), w.Item2)) return;
                if (!Change(h, AccessTools.PropertySetter(typeof(FloorMeshRenderer), "color"), 1) || !Change(h, AccessTools.PropertyGetter(typeof(FloorMeshRenderer), "color"), 1) || !Change(h, AccessTools.DeclaredMethod(typeof(scrLevelMaker), "ColorFreeroam"), 1)) return;
                h.Hook(remake, prefix: new HarmonyMethod(typeof(TileSheet), nameof(RemakeIn)) { priority = Priority.First }, finalizer: new HarmonyMethod(typeof(TileSheet), nameof(Out)));
                h.Hook(apply, prefix: new HarmonyMethod(typeof(TileSheet), nameof(ApplyIn)) { priority = Priority.First }, postfix: new HarmonyMethod(typeof(TileSheet), nameof(Done)) { priority = Priority.First }, finalizer: new HarmonyMethod(typeof(TileSheet), nameof(Out)));
                installed = true;
            }
            catch (Exception ex) { Off = ex.Message; }
            finally { if (Off != "") Lg.I("[타일 재질 묶음] 쓰지 않음: " + Off); }
        }
        private static int sites;
        private static bool Change(Harmony h, MethodBase m, int want)
        {
            sites = -1; if (m == null) { Off = "함수 없음"; return false; }
            h.Hook(m, transpiler: new HarmonyMethod(typeof(TileSheet), nameof(Il))); places.Add(m);
            if (sites != want) { Off = m.Name + " 자리 " + sites + "/" + want; return false; }
            return true;
        }
        // Material.SetX("_이름", 값) -> SetX(재질, 자리 번호, 값). 맞는 자리가 아니면 그대로 둔다(그래도 바꾼 자리는 닫혀 있을 때 원래 함수를 부른다)
        public static IEnumerable<CodeInstruction> Il(IEnumerable<CodeInstruction> ins)
        {
            var code = new List<CodeInstruction>(ins); int n = 0;
            for (int i = 0; i < code.Count; i++)
            {
                if (!(code[i].operand is MethodInfo m) || m.DeclaringType != typeof(Material)) continue;
                var p = m.GetParameters(); if (p.Length == 0 || p.Length > 2) continue;
                if (p[0].ParameterType == typeof(int) && (m.Name == "SetColor" || m.Name == "GetColor")) { Put(code[i], m.Name == "SetColor" ? nameof(ColorOf) : nameof(ColorNow)); n++; continue; }
                if (p[0].ParameterType != typeof(string)) continue;
                if (m.Name == "GetColor") { if (i > 0 && code[i - 1].opcode == OpCodes.Ldstr && (string)code[i - 1].operand == names[0]) { code[i - 1].opcode = OpCodes.Ldc_I4; code[i - 1].operand = colorId; Put(code[i], nameof(ColorNow)); n++; } continue; }
                string to = m.Name == "SetTexture" ? nameof(Tex) : m.Name == "SetFloat" ? nameof(Num) : m.Name == "SetInt" ? nameof(Whole) : m.Name == "SetColor" ? nameof(Col) : m.Name == "SetVector" ? nameof(Vec) : null; if (to == null) continue;
                int s = -1, j = i - 1; for (; j >= 0 && i - j < 40; j--) if (code[j].opcode == OpCodes.Ldstr) { s = Array.IndexOf(names, (string)code[j].operand); break; }
                if (s < 0 || kind[s] != (to == nameof(Tex) ? 2 : to == nameof(Num) || to == nameof(Whole) ? 0 : 1)) continue;
                code[j].opcode = OpCodes.Ldc_I4; code[j].operand = s; Put(code[i], to); n++;
            }
            sites = n; return code;
        }
        private static void Put(CodeInstruction c, string to) { c.opcode = OpCodes.Call; c.operand = AccessTools.Method(typeof(TileSheet), to); }

        // ── 게임 코드가 부르는 자리 ──
        public static void Num(Material m, int slot, float v) { byte* r = Row(m, slot); if (r == null) m.SetFloat(ids[slot], v); else *(float*)(r + at[slot]) = v; }
        public static void Whole(Material m, int slot, int v) { byte* r = Row(m, slot); if (r == null) m.SetInt(ids[slot], v); else *(float*)(r + at[slot]) = v; }
        public static void Col(Material m, int slot, Color v) { byte* r = Row(m, slot); if (r == null) m.SetColor(ids[slot], v); else *(Color*)(r + at[slot]) = v; }
        public static void Vec(Material m, int slot, Vector4 v) { byte* r = Row(m, slot); if (r == null) m.SetVector(ids[slot], v); else *(Vector4*)(r + at[slot]) = v; }
        public static void Tex(Material m, int slot, Texture v)
        {
            byte* r = Row(m, slot); int no = -1;
            if (r != null) { no = Number(slot, v); if (no < 0) { *(uint*)r &= ~(1u << slot); r = null; } }
            if (r == null) { m.SetTexture(ids[slot], v); return; }
            *(int*)(r + at[slot]) = no; if (firstRow[slot * Most + no] < 0) firstRow[slot * Most + no] = cur;
        }
        public static void ColorOf(Material m, int id, Color v) { byte* r = id == colorId ? Row(m, 0) : null; if (r == null) m.SetColor(id, v); else *(Color*)(r + at[0]) = v; }
        public static Color ColorNow(Material m, int id)
        {
            if (IsOpen && id == colorId && (object)m != null) { int c = Find(m); if (c >= 0) { byte* r = rows + (long)stride * c; if (((int*)r)[1] == pass && (*(uint*)r & 1u) != 0) return *(Color*)(r + at[0]); } }
            return m.GetColor(id);
        }

        private static int Number(int slot, Texture t)
        {
            if (table.Count > 0 && ReferenceEquals(lastTex[slot], t) && lastNo[slot] >= 0) return lastNo[slot];
            int i = 0; for (; i < table.Count; i++) if (ReferenceEquals(table[i], t)) break;
            if (i == table.Count) { if (i == Most) return -1; table.Add(t); }
            lastTex[slot] = t; return lastNo[slot] = i;
        }
        private static byte* Row(Material m, int slot)
        {
            if (!IsOpen || (object)m == null) return null;
            int c = Find(m); if (c < 0) { missed++; Direct++; return null; }
            byte* r = rows + (long)stride * c; if (((int*)r)[1] != pass) { ((int*)r)[1] = pass; *(uint*)r = 0; }
            *(uint*)r |= 1u << slot; Set++; return r;
        }
        private static int Find(Material m)
        {
            int c = cur; if (ReferenceEquals(mats[c], m)) return c;
            if (++c < count && ReferenceEquals(mats[c], m)) { if ((c & 15) == 0) TileAhead.Near(TileAhead.Paint, c); return cur = c; }
            if (ReferenceEquals(mats[0], m)) { TileAhead.Near(TileAhead.Paint, 0); return cur = 0; }
            if (index == null) { index = new Dictionary<Material, int>(count, new RefEq()); for (int i = 0; i < count; i++) if ((object)mats[i] != null) index[mats[i]] = i; }
            return index.TryGetValue(m, out c) ? cur = c : -1;
        }

        // 타일 되돌리기: 기본 재질의 값을 통째로 적는다. false 면 부른 쪽이 원래대로 쓴다 (FloorMatReset)
        internal static bool Defaults(Material m, int[] f, float[] fv, int[] v, Vector4[] vv, int[] t, Texture[] tv)
        {
            int c = Find(m); if (c < 0) { missed++; return false; }
            if (plainPass != pass) { plainPass = pass; plainUsed = false; plainOk = Plain(f, fv, v, vv, t, tv); }
            if (!plainOk) { NoPlain++; Drop(m); return false; }
            Plains++;
            UnsafeUtility.MemCpy(rows + (long)stride * c, plain, stride); Set += names.Length;
            if (!plainUsed) { plainUsed = true; for (int k = 0; k < names.Length; k++) if (kind[k] == 2 && (*(uint*)plain >> k & 1) != 0) { int no = *(int*)(plain + at[k]); if (firstRow[k * Most + no] < 0) firstRow[k * Most + no] = c; } }
            return true;
        }
        internal static void Moved(Material m, Vector4 uv, Texture icon, float iconScale) { Vec(m, 2, uv); Tex(m, 3, icon); Num(m, 8, iconScale); }
        private static bool Plain(int[] f, float[] fv, int[] v, Vector4[] vv, int[] t, Texture[] tv)
        {
            UnsafeUtility.MemClear(plain, stride); uint set = 0; ((int*)plain)[1] = pass;
            for (int i = 0; i < f.Length; i++) { int k = SlotOf(f[i]); if (k < 0 || kind[k] != 0) { PlainWhy = "숫자 " + k + " " + f[i]; return false; } *(float*)(plain + at[k]) = fv[i]; set |= 1u << k; }
            for (int i = 0; i < v.Length; i++) { int k = SlotOf(v[i]); if (k < 0 || kind[k] != 1) { PlainWhy = "벡터 " + k + " " + v[i]; return false; } *(Vector4*)(plain + at[k]) = vv[i]; set |= 1u << k; }
            for (int i = 0; i < t.Length; i++) { int k = SlotOf(t[i]); if (k < 0 || kind[k] != 2) { PlainWhy = "그림 " + k + " " + t[i]; return false; } int no = Number(k, tv[i]); if (no < 0) return false; *(int*)(plain + at[k]) = no; set |= 1u << k; }
            *(uint*)plain = set; return true;
        }
        private static int SlotOf(int id) { for (int k = 0; k < ids.Length; k++) if (ids[k] == id) return k; return -1; }
        // 원래 함수로 재질 전체를 복사했다: 이 창에서 적어 둔 것은 이제 옛 값이다
        internal static void Drop(Material m) { if (IsOpen && (object)m != null) { int c = Find(m); if (c >= 0) { byte* r = rows + (long)stride * c; ((int*)r)[1] = 0; } } }

        // ── 창 열고 닫기 ──
        public static void RemakeIn(bool __0, bool __1) { if (__0 && __1) { Open(ADOBase.lm != null ? ADOBase.lm.listFloors : null); } }
        public static void ApplyIn(List<scrFloor> __0) { if (!IsOpen && ADOBase.lm != null && ReferenceEquals(ADOBase.lm.listFloors, __0)) Open(__0); }
        public static void Done() { Close(); }
        public static Exception Out(Exception __exception) { Close(); return __exception; }

        private static bool Ready()
        {
            if (state != 0) return state > 0; state = -1;
            if (!SfNative.SheetReady || !EngineRead.Ok) { Off = "네이티브 없음"; Lg.I("[타일 재질 묶음] 쓰지 않음: " + Off); return false; }
            var seen = new ulong[8]; int bad; fixed (ulong* s = seen) bad = sf_sheet_init(EngineRead.Module, s);
            if (bad != 0) { Off = "엔진 코드가 다름 " + bad + " " + seen[bad - 1].ToString("X"); Lg.I("[타일 재질 묶음] 쓰지 않음: " + Off); return false; }
            state = 1; Lg.I("[타일 재질 묶음] 준비됨: 한 줄 " + stride); return true;
        }
        private static void Say(string owner, MethodBase m) { if (Off != "") return; Off = owner + " 가 " + m.Name + " 을 고침"; Lg.I("[타일 재질 묶음] 쓰지 않음: " + Off); }
        private static bool Foreigners()
        {
            foreach (var m in places)
            {
                var i = PatchInfoCache.Get(m); if (i == null) continue;
                // 앞뒤에 붙은 훅은 이 모드를 우선한다(함수 안의 재질 쓰기는 그대로 이쪽으로 온다). 함수 본문을 고쳐 쓴 모드가 있으면 재질에 바로 쓰는 코드가 섞였을 수 있어 쓰지 않는다
                foreach (var p in i.Transpilers) if (!Foreign.Ours(p.owner)) { Say(p.owner, m); return true; }
                foreach (var o in i.Owners) if (!Foreign.Ours(o) && Foreign.Yield("타일 재질 묶음", m, o)) { Say(o, m); return true; }
            }
            Off = ""; return false;
        }
        private static void Open(List<scrFloor> list)
        {
            if (IsOpen || !Enabled || !installed || list == null || list.Count < 64 || !Application.isPlaying || scrFloor.ShaderProperty_Color != colorId || !Ready() || Foreigners()) return;
            int n = list.Count;
            if (!ReferenceEquals(list, floors) || n != count || missed > 0 || mats == null)
            {
                if (mats == null || mats.Length < n) { mats = new Material[n + 64]; differ = new uint[n + 64]; }
                if (rows == null || room < n) { if (rows != null) UnsafeUtility.Free(rows, Unity.Collections.Allocator.Persistent); room = n + 64; rows = (byte*)UnsafeUtility.Malloc((long)stride * room, 64, Unity.Collections.Allocator.Persistent); UnsafeUtility.MemClear(rows, (long)stride * room); }
                if (plain == null) plain = (byte*)UnsafeUtility.Malloc(stride, 64, Unity.Collections.Allocator.Persistent);
                before.Clear();
                for (int i = 0; i < n; i++) { var f = list[i]; var r = (object)f == null ? null : f.floorRenderer as FloorMeshRenderer; mats[i] = (object)r == null ? null : r.material; }
                if (mats.Length > n) Array.Clear(mats, n, mats.Length - n);
                floors = list; count = n; index = null;
            }
            pass++; missed = 0; cur = 0; table.Clear(); for (int k = 0; k < names.Length; k++) { lastTex[k] = null; lastNo[k] = -1; } for (int k = 0; k < firstRow.Length; k++) { firstRow[k] = -1; known[k] = -1; }
            IsOpen = true; PrepLean.NewWindow();
        }
        private static void Close()
        {
            if (!IsOpen) return; IsOpen = false;
#if AUTOTEST
            Array.Clear(by, 0, by.Length); Array.Clear(ex, 0, ex.Length);
#endif
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp(); int bad, done = 0;
            // 그림은 엔진 안의 표시가 유니티 쪽에서 바로 보이지 않으므로, 그림마다 첫 타일 하나는 유니티 함수로 쓰고 그때 남은 표시와 비교한다
            for (int k = 0; k < names.Length; k++) if (kind[k] == 2) for (int t = 0; t < table.Count; t++)
            {
                int r = firstRow[k * Most + t]; if (r < 0 || mats[r] == null) continue;
                if (!Settled(table[t])) continue;
                mats[r].SetTexture(ids[k], table[t]); known[k * Most + t] = sf_sheet_texture(TileRest.Address(mats[r]), ids[k]); done++;
            }
            fixed (int* key = ids) fixed (int* kd = kind) fixed (int* o = at) fixed (long* kn = known) fixed (uint* d = differ)
                bad = sf_sheet_differ((long*)(TileRest.Address(mats) + 0x20), rows, stride, count, pass, key, kd, o, names.Length, kn, Most, d);
#if AUTOTEST
            if (Bend) for (int i = 0; i < count; i++) if (differ[i] != 0 && i % 5 == 3) { differ[i] = 0; Bent++; }   // 일부러 틀리게
#endif
            if (bad != 0) for (int i = 0; i < count; i++)
            {
                uint x = differ[i]; if (x == 0) continue; var m = mats[i]; if (m == null) continue; byte* r = rows + (long)stride * i;
#if AUTOTEST
                for (int k = 0; k < names.Length; k++) if ((x >> k & 1) != 0 && by[k]++ == 0) ex[k] = "타일 " + i + " " + (kind[k] == 0 ? m.GetFloat(ids[k]) + ">" + *(float*)(r + at[k]) : kind[k] == 1 ? m.GetVector(ids[k]).ToString("G9") + ">" + (*(Vector4*)(r + at[k])).ToString("G9") : (m.GetTexture(ids[k]) == null ? "-" : m.GetTexture(ids[k]).name) + ">" + (table[*(int*)(r + at[k])] == null ? "-" : table[*(int*)(r + at[k])].name));
#endif
                for (int k = 0; k < names.Length; k++) if ((x >> k & 1) != 0)
                {
                    if (kind[k] == 0) m.SetFloat(ids[k], *(float*)(r + at[k])); else if (kind[k] == 1) m.SetVector(ids[k], *(Vector4*)(r + at[k])); else m.SetTexture(ids[k], table[*(int*)(r + at[k])]);
                    done++;
                }
            }
            Passes++; Rows += Math.Max(0, bad); Writes += done; LastBad = bad; LastWrites = done;
            FlushMs = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
#if AUTOTEST
            if (Verify) Check();
#endif
            before.Clear(); foreach (var x in table) if (x != null) before.Add((x, x.width, x.height));
            table.Clear(); Array.Clear(lastTex, 0, lastTex.Length);
        }
        // 실행 중에 만든 그림(사용자 타일 그림)이 이번에 처음 나왔거나 크기가 바뀌었으면 표시로 비교하지 않고 모두 유니티 함수로 쓴다: 지워진 그림의 번호를 새 그림이 물려받으면
        // 표시는 같은데 재질이 기억하는 그림은 다를 수 있다. 게임에 들어 있는 그림(번호가 양수)은 지워지지 않는다
        private static readonly List<(Texture, int, int)> before = new List<(Texture, int, int)>();
        private static bool Settled(Texture t)
        {
            if (t == null || t.GetInstanceID() > 0) return true;
            for (int i = 0; i < before.Count; i++) if (ReferenceEquals(before[i].Item1, t)) return before[i].Item2 == t.width && before[i].Item3 == t.height;
            return false;
        }
        internal static int LastBad, LastWrites; private static string PlainWhy = ""; private static long Plains, NoPlain;
        internal static void Forget() { IsOpen = false; floors = null; index = null; count = 0; if (mats != null) Array.Clear(mats, 0, mats.Length); table.Clear(); before.Clear(); Array.Clear(lastTex, 0, lastTex.Length); }
        internal static void Shut() { if (IsOpen) Close(); installed = false; Forget(); mats = null; if (rows != null) { UnsafeUtility.Free(rows, Unity.Collections.Allocator.Persistent); rows = null; room = 0; } if (plain != null) { UnsafeUtility.Free(plain, Unity.Collections.Allocator.Persistent); plain = null; plainPass = 0; } }
        internal static string State() { return "켬 " + Enabled + ", 설치 " + installed + ", 창 " + Passes + "번, 적은 값 " + Set + ", 바로 쓴 것 " + Direct + ", 달라서 쓴 것 " + Writes + "(타일 " + Rows + ") | 지난번 타일 " + count + " 중 " + LastBad + " 쓰기 " + LastWrites + " " + FlushMs.ToString("F1") + "ms" + " | 통째 " + Plains + "(못 씀 " + NoPlain + " " + PlainWhy + ")" + (Off == "" ? "" : ", 까닭: " + Off); }
#if AUTOTEST
        private static readonly int[] by = new int[names.Length]; private static readonly string[] ex = new string[names.Length];
        internal static string By() { string s = ""; for (int k = 0; k < names.Length; k++) if (by[k] > 0) s += " " + names[k] + " " + by[k] + "(" + ex[k] + ")"; return s; }
        // 검증: 창을 닫은 뒤 유니티 함수로 모든 값을 읽어, 적어 둔 값과 비트까지 같은지 본다
        internal static bool Verify, Bend; internal static long Checked, Wrong, Bent; private static string first = "";
        private static void Check()
        {
            for (int i = 0; i < count; i++)
            {
                byte* r = rows + (long)stride * i; var m = mats[i]; if (m == null || ((int*)r)[1] != pass) continue; uint x = *(uint*)r;
                for (int k = 0; k < names.Length; k++) if ((x >> k & 1) != 0)
                {
                    bool ok;
                    if (kind[k] == 0) { float v = m.GetFloat(ids[k]); ok = *(int*)&v == *(int*)(r + at[k]); }
                    else if (kind[k] == 1) { var v = m.GetVector(ids[k]); ok = ((long*)&v)[0] == *(long*)(r + at[k]) && ((long*)&v)[1] == *(long*)(r + at[k] + 8); }
                    else ok = ReferenceEquals(m.GetTexture(ids[k]), table[*(int*)(r + at[k])]) || m.GetTexture(ids[k]) == null && table[*(int*)(r + at[k])] == null;
                    Checked++; if (!ok) { Wrong++; if (first == "") first = " 첫 다름 타일 " + i + " " + names[k]; }
                }
            }
        }
        internal static string Checks() { string s = "값 " + Checked + "개 중 다름 " + Wrong + first + " (일부러 빼먹은 타일 " + Bent + ")"; Checked = Wrong = Bent = 0; first = ""; return s; }
#endif
    }
}
