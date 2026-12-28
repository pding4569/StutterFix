using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using DG.Tweening;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    // 도는 중인 장식·타일 애니메이션의 한 프레임을 네이티브에서 한꺼번에(animstep.cpp). DecoAnim·FloorAnim 의 고리가 부른다.
    // DD 281초: 기록 2,700개에 739us(프레임의 16%). 계산은 얼마 안 되고, 기록마다 장식 -> 이미지·시차·자식 -> 엔진 객체를 따라가며 메모리를 기다리고
    // C# 과 엔진을 드나드는 값이다. scam 74초의 타일 1,020개는 271us 중 90us 가 같은 이징 값을 타일마다 다시 구하는 값이었다.
    // 이징은 이번 프레임에 필요한 서로 다른 값만 게임의 이징 함수로 한 번씩 구한다(처음 필요한 기록에서 잠깐 돌아와 값을 채우고 같은 기록부터 이어 간다). 시작·끝·숨은 장식처럼 평범하지 않은 기록에서는 돌아오고,
    // 그 기록은 원래 코드가 처리한 뒤 이어 간다(기록의 차례는 그대로).
    internal static unsafe class AnimStep
    {
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern int sf_step_init(long module);
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern int sf_step_unseen(long* deco, int n, int* o, int* at);
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern int sf_step_decos(long* items, int from, int n, int* o, Ask* asks, Frame* f, long* touched, int* dead);
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern int sf_step_tiles(long* items, int from, int n, int* o, Ask* asks, Frame* f, int* touched, int* dead);
        // animstep.cpp 의 Ask, Frame 과 같은 배치
        [StructLayout(LayoutKind.Sequential)] private struct Ask { internal int Ease; internal float To, Dur, Over, Period, Value; }
        [StructLayout(LayoutKind.Sequential)] private struct Frame { internal long Visual, Mesh; internal float Td; internal int Linear, Wide, Mask, Camera, CameraAspect, Dirty, Touched, Pairs, Steps, Ahead, Stop, Run, Paint, Key, Asked, Dead, Spread, Fetched, Veil, Veiled, Room, Pad; }
        internal static bool Enabled = true, Spread, Shift; internal static int VeilMask = 7;   // Shift: 회전축·시차 오프셋(키 3 4 12 13)도, VeilMask: 시험에서 끄기(1 회전축·오프셋, 2 숨은 장식, 4 숨은 장식의 색)
        internal static long VeiledSum;   // Spread: 시차 배율(키 11)도 네이티브가 한다
        internal static string Why = "";
        private static int state, wide;   // state: 0 모름, 1 됨, -1 안 됨. wide: 1 이면 Mono 가 이어지는 float 계산의 가운데를 반올림하지 않는다
        private const int Need = 10; private static int[] decoAt, tileAt, touched = new int[256], dead = new int[256]; private static long[] late = new long[256]; private static readonly Ask[] asks = new Ask[1024]; private static Frame frame;   // late: 이번 LateUpdate 가 자리를 다시 잡을 장식(주소). dead: 끝난 기록의 자리
        private static AccessTools.FieldRef<List<DecoAnim.Rec>, DecoAnim.Rec[]> decoItems; private static AccessTools.FieldRef<List<FloorAnim.Rec>, FloorAnim.Rec[]> tileItems;
        internal static long Frames, Steps, Back, Asks;
#if DEV || AUTOTEST
        // 목록 정리 대조: 하나씩 옮긴 결과와 같은 것이 같은 차례로 남았나
        internal static long Packs; internal static void Packed<T>(List<T> want, List<T> got) where T : class { Packs++; bool same = want.Count == got.Count; for (int i = 0; same && i < want.Count; i++) same = ReferenceEquals(want[i], got[i]); if (!same) { Wrong++; if (First.Length < 500) First += " [목록 정리 " + typeof(T).DeclaringType + " " + want.Count + "/" + got.Count + "]"; } }
        internal static readonly long[] Stops = new long[11]; private static readonly Dictionary<string, int> left = new Dictionary<string, int>(); private static long pairs;
        internal static void Left(DecoAnim.Rec r) { if (!Verify) return; var d = r.D; string s = r.Key + (r.Started ? "" : " 시작") + (!d ? " 없음" : " " + d.GetType().Name.Replace("scr", "").Replace("Decoration", "") + (d.GetVisible() ? "" : " 숨김") + (d.hitbox != 0 ? " 판정" : "") + (d is scrVisualDecoration v && v.isMask() ? " 마스크" : "") + " " + d.placementType + (r.Pos + frame.Td >= r.Dur ? " 끝" : "") + (d.childTransform && Off(d) ? " 자식다름" : "")); left.TryGetValue(s, out int n); left[s] = n + 1; }
        private static bool Off(scrDecoration d) { Vector2 w = (d.pivotOffsetVec + d.croppedPivotOffset) / d.trueScaleMultiplier; Vector3 p = d.childTransform.localPosition; return p.x != w.x || p.y != w.y || p.z != 0f; } internal static bool Verify; internal static long Checks, Wrong; internal static string First = "";
#endif

        internal static void Warm() { if (Enabled) Ready(); }
        private static bool Ready()
        {
            if (state != 0) return state > 0; state = -1;
            try
            {
                if (!SfNative.Ready || !SfNative.StepReady || !EngineRead.Ok) { Why = "준비 안 됨"; state = SfNative.Ready && EngineRead.Ok ? -1 : 0; return false; }
                int code = sf_step_init(EngineRead.Module); if (code != 0) throw new InvalidOperationException("엔진 코드 " + code);
                if (sizeof(Ask) != 24 || sizeof(Frame) != 112) throw new InvalidOperationException("자료 크기");
                wide = Rounding(); if (wide < 0) throw new InvalidOperationException("반올림이 예상과 다름");
                Func<Type, string, Type, int> f = (t, name, kind) =>
                {
                    var x = AccessTools.Field(t, name); if (x == null) throw new MissingFieldException(t.Name + "." + name);
                    var k = x.FieldType.IsEnum ? Enum.GetUnderlyingType(x.FieldType) : x.FieldType; if (kind.IsValueType ? k != kind : k.IsValueType) throw new InvalidOperationException(t.Name + "." + name + " " + k.Name);
                    return Unity.Collections.LowLevel.Unsafe.UnsafeUtility.GetFieldOffset(x);
                };
                Type n = typeof(float), b = typeof(bool), two = typeof(Vector2), any = typeof(object), i4 = typeof(int), col = typeof(Color), d = typeof(scrDecoration), p = typeof(scrParallax);
                Func<Type, Type, List<int>> common = (r, v) => new List<int> { f(typeof(UnityEngine.Object), "m_CachedPtr", typeof(IntPtr)), f(r, "Key", i4), f(r, "Dur", n), f(r, "Pos", n), f(r, "Started", b), f(r, "Running", b), f(r, "Stepped", b),
                    f(r, "E", i4), f(r, "Over", n), f(r, "Period", n), f(r, "FStart", n), f(r, "FChange", n), f(r, "FLast", n), f(r, "VStart", v), f(r, "VChange", v), f(r, "VLast", v) };
                var a = common(typeof(DecoAnim.Rec), two); int shared = a.Count;
                a.AddRange(new[] { f(typeof(DecoAnim.Rec), "D", any), f(typeof(DecoAnim.Rec), "CStart", col), f(typeof(DecoAnim.Rec), "CChange", col), f(typeof(DecoAnim.Rec), "CLast", col) }); int own = a.Count;
                a.AddRange(new[] { f(d, "hitbox", i4), f(typeof(scrVisualDecoration), "maskingType", i4), f(d, "rendererEnabled", b), f(d, "rendererColor", col), f(d, "stickToFloor", b), f(d, "pivotPosVec", two), f(d, "pivotOffsetVec", two), f(d, "croppedPivotOffset", two),
                    f(d, "rotAngle", n), f(d, "color", col), f(d, "opacity", n), f(d, "scaleVec", two), f(d, "scaleMultiplier", n), f(d, "textureScaleMultiplier", two), f(d, "parallax", any), f(d, "childTransform", any), f(d, "placementType", i4), f(typeof(scrVisualDecoration), "spriteRenderer", any) });
                var rec = new List<int>(a.GetRange(1, own - 1)); rec.Add(a[own - 1] + 12); var deco = new List<int> { 0 }; deco.AddRange(a.GetRange(own, a.Count - own)); deco.Add(a[own + 3] + 12); deco.Add(a[own + 9] + 12);
                a.Add(f(p, "clampToScreen", b)); a.Add(f(p, "screenRelativePos", two)); a.Add(f(d, "parentFloor", any)); a.Add(f(typeof(scrFloor), "opacity", n)); a.Add(f(p, "multiplier_x", n)); a.Add(f(p, "multiplier_y", n)); a.Add(f(d, "parallaxOffset", two)); decoAt = Pack(a, rec, deco);
                var c = common(typeof(FloorAnim.Rec), typeof(Vector3)); c.Add(f(typeof(FloorAnim.Rec), "F", any)); c.Add(f(typeof(FloorAnim.Rec), "T", any)); foreach (var x in new[] { "CStart", "CChange", "CLast" }) c.Add(f(typeof(FloorAnim.Rec), x, col)); rec = new List<int>(c.GetRange(1, c.Count - 1));
                c.Add(f(typeof(scrFloor), "tweenRot", typeof(Vector3))); c.Add(f(typeof(scrFloor), "opacity", n)); c.Add(f(typeof(scrFloor), "floorRenderer", any)); c.Add(f(typeof(scrFloor), "freeroamArea", any)); var tile = c.GetRange(c.Count - 4, 4);
                c.Add(f(typeof(FloorRenderer), "material", any)); c.Add(f(typeof(FloorRenderer), "cachedColor", col)); c.Add(f(typeof(FloorRenderer), "deselectedColor", col)); tileAt = Pack(c, rec, tile);
                decoItems = AccessTools.FieldRefAccess<List<DecoAnim.Rec>, DecoAnim.Rec[]>("_items"); tileItems = AccessTools.FieldRefAccess<List<FloorAnim.Rec>, FloorAnim.Rec[]>("_items");
                frame.Visual = *(long*)TileRest.Address(System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(scrVisualDecoration)));
                frame.Mesh = *(long*)TileRest.Address(System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(FloorMeshRenderer))); frame.Key = scrFloor.ShaderProperty_Color;
                frame.Linear = (int)Ease.Linear; frame.Wide = wide; frame.Mask = (int)MaskingType.Mask; frame.Camera = (int)DecPlacementType.Camera; frame.CameraAspect = (int)DecPlacementType.CameraAspect;
                state = 1; Lg.I("[애니메이션 한 번에] 준비됨");
            }
            catch (Exception ex) { Why = ex.Message; Lg.I("[애니메이션 한 번에] 원래 방식으로 둡니다: " + Why); }
            return state > 0;
        }
        // 칸 0: 필드 뒤 줄 목록의 자리, 그다음 필드들, 기록의 줄, 대상의 줄
        private static int[] Pack(List<int> fields, List<int> lines, List<int> target)
        {
            TightLate.Thin(lines); TightLate.Thin(target); var o = new List<int> { 1 + fields.Count }; o.AddRange(fields); o.Add(lines.Count); o.AddRange(lines); o.Add(target.Count); o.AddRange(target); return o.ToArray();
        }

        // Mono 가 a + b * e 를 어떻게 반올림하는지: 기록 처리와 같은 모양(필드, Color, Vector2)으로 재 본다
        private sealed class Shape { internal float Start, Change, Last; internal Color CStart, CChange, CLast; internal Vector2 VStart, VChange, VLast; internal Vector3 WStart, WChange, WLast; }
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Mix(Shape r, float e)
        {
            r.Last = r.Start + r.Change * e; var c = r.CStart; c.r += r.CChange.r * e; c.g += r.CChange.g * e; c.b += r.CChange.b * e; c.a += r.CChange.a * e; r.CLast = c;
            var v = r.VLast; v.x = r.VStart.x + r.VChange.x * e; r.VLast = v; var w = r.WLast; w.y = r.WStart.y + r.WChange.y * e; r.WLast = w;
        }
        private static int Rounding()
        {
            var g = new System.Random(5); bool one = true, two = true; var s = new Shape();
            for (int i = 0; i < 3000; i++)
            {
                float a = (float)(g.NextDouble() * 2000 - 1000), b = (float)(g.NextDouble() * 3000 - 1500), e = (float)(g.NextDouble() * 1.2 - 0.1);
                s.Start = s.CStart.g = s.VStart.x = s.WStart.y = a; s.Change = s.CChange.g = s.VChange.x = s.WChange.y = b; Mix(s, e); float m = (float)((double)b * (double)e);
                float w1 = (float)((double)a + (double)b * (double)e), w2 = (float)((double)a + (double)m);
                one &= s.Last == w1 && s.CLast.g == w1 && s.VLast.x == w1 && s.WLast.y == w1; two &= s.Last == w2 && s.CLast.g == w2 && s.VLast.x == w2 && s.WLast.y == w2;
                float t = Math.Abs(a), u = Math.Abs(b) + .001f; if (ZeroTween.Eval(Ease.Linear, t, u, 0f, 0f) != (float)((double)t / (double)u)) return -1;
            }
            return two ? 0 : one ? 1 : -1;
        }

        // 숨은 장식(꺼졌거나 투명한 이미지 장식)은 값만 진행하고, 보이게 되는 순간 한 번 반영한다(InvisibleSkip 의 미루기 목록). 전에는 투명한 장식의 위치만 그렇게 했고, 꺼진 장식과
        // 회전·크기는 매 프레임 엔진에 다시 썼다: WF 255초는 꺼진 장식 219개에 애니메이션 1,100개가 돌아 프레임당 590us 였다(2026-12-28)
        private static int VeilNow() { if (!Shift || GpuDecoPlayer.Active) return 0; int v = MoveApply.EpsilonSkip ? 0 : 1; if (InvisibleSkip.Veiling) v |= Precheck.Active == 0 ? 6 : 2; return v & VeilMask; }
        private static void Prepare(int n, float td)
        {
            if (dead.Length < n) dead = new int[n * 2]; frame.Asked = -1; frame.Td = td; frame.Dirty = frame.Touched = frame.Pairs = frame.Steps = frame.Stop = frame.Ahead = frame.Fetched = frame.Dead = 0; frame.Spread = Spread ? 1 : 0; frame.Veiled = 0; frame.Room = late.Length; frame.Veil = VeilNow(); Frames++;
        }
        // 네이티브가 처음 보는 이징에서 멈췄다: 게임의 이징 함수로 값을 채운다
        private static void Answer() { ref Ask q = ref asks[frame.Asked - 1]; q.Value = ZeroTween.Eval((Ease)q.Ease, q.To, q.Dur, q.Over, q.Period); Asks++; }
        // 원래 코드가 진행한 기록이 끝났다. 목록 정리(Pack)가 이 자리들만 뺀다
        internal static void Ended(int i) { dead[frame.Dead++] = i; }
        internal static int Dead(out int[] at) { at = dead; return frame.Dead; }
        internal static int Run { get { return frame.Run; } }   // 멈춘 자리부터 원래 코드가 이어서 맡을 기록 수(숨은 장식이 줄지어 있을 때 하나마다 드나들지 않게)
        internal static bool BeginDecos(List<DecoAnim.Rec> recs, float td)
        {
            if (!Enabled || recs.Count < 12 || !Ready() || !ColorFast.Direct || !MoveApply.Defers)
            {
#if DEV || AUTOTEST
                if (Enabled && recs.Count >= 12 && Refused++ % 200 == 0 && Refused < 4000) Lg.I("[애니메이션 한 번에] 이번 프레임은 원래 코드: 기록 " + recs.Count + ", " + ColorFast.DirectNow + ", " + MoveApply.DefersNow);
#endif
                return false;
            }
            if (late.Length < recs.Count) late = new long[recs.Count * 2]; Prepare(recs.Count, td); return true;
        }
        // from 부터 이어서 처리한다. 돌려주는 값: 원래 코드가 맡을 기록의 자리(없으면 recs.Count)
        internal static int Decos(List<DecoAnim.Rec> recs, int from)
        {
#if DEV || AUTOTEST
            if (Verify && (Frames & 15) < 2) return Compare(recs, from);   // 한 프레임에 장식·타일이 한 번씩 세므로 둘 다 걸리게
#endif
            return Go(recs, from);
        }
        private static int Go(List<DecoAnim.Rec> recs, int from, int n = int.MaxValue)
        {
            int at = from; n = Math.Min(n, recs.Count); long items = TileRest.Address(decoItems(recs)) + 0x20;
            fixed (Ask* q = asks) fixed (int* o = decoAt) fixed (Frame* f = &frame) fixed (long* t = late) fixed (int* e = dead)
                while (true) { f->Stop = 0; at = sf_step_decos((long*)items, at, n, o, q, f, t, e); if (f->Stop != Need) break; Answer(); }
            if (at < recs.Count) Stopped(); return at;
        }
        private static void Stopped()
        {
            Back++;
#if DEV || AUTOTEST
            Stops[frame.Stop]++;
#endif
        }
        // 이번 LateUpdate 가 자리를 다시 잡을 장식을 알리고, 센 것을 돌려준다
        internal static void EndDecos(List<DecoAnim.Rec> recs, out int steps, out int pairs, out bool dirty)
        {
            if (frame.Veiled > 0) { VeiledSum += frame.Veiled; for (int i = 0; i < frame.Veiled; i++) InvisibleSkip.Veil(MoveApply.At(late[frame.Room - 1 - i])); }
            if (frame.Touched > 0) late = MoveApply.Deferred(late, frame.Touched);
            steps = frame.Steps; pairs = frame.Pairs; dirty = frame.Dirty != 0; Steps += steps;
#if DEV || AUTOTEST
            AnimStep.pairs += pairs;
#endif
        }
        internal static bool BeginTiles(List<FloorAnim.Rec> recs, float td)
        {
            if (!Enabled || recs.Count < 12 || !Ready()) return false; if (touched.Length < recs.Count) touched = new int[recs.Count * 2];
            Prepare(recs.Count, td); frame.Paint = TileGlow.Usable && !TileRest.ColorForeign ? 1 : 0; return true;
        }
        internal static int Tiles(List<FloorAnim.Rec> recs, int from)
        {
#if DEV || AUTOTEST
            if (Verify && (Frames & 15) < 2) return Compare(recs, from);   // 한 프레임에 장식·타일이 한 번씩 세므로 둘 다 걸리게
#endif
            return Go(recs, from);
        }
        private static int Go(List<FloorAnim.Rec> recs, int from, int n = int.MaxValue)
        {
            int at = from; n = Math.Min(n, recs.Count); long items = TileRest.Address(tileItems(recs)) + 0x20;
            fixed (Ask* q = asks) fixed (int* o = tileAt) fixed (Frame* f = &frame) fixed (int* t = touched, e = dead)
                while (true) { f->Stop = 0; at = sf_step_tiles((long*)items, at, n, o, q, f, t, e); if (f->Stop != Need) break; Answer(); }
            if (at < recs.Count) Stopped(); return at;
        }
        // 넘겨받은 장식 가운데 지금 보이지 않는 것의 자리(LateUpdate 가 자리를 잡아 주지 않았다)
        private static int[] unseen = new int[256];
        internal static int Unseen(long[] d, int n, out int[] at)
        {
            if (unseen.Length < n) unseen = new int[d.Length]; at = unseen; fixed (long* p = d) fixed (int* o = decoAt) fixed (int* q = unseen) return sf_step_unseen(p, n, o, q);
        }
        internal static int EndTiles(List<FloorAnim.Rec> recs)
        {
            if (frame.Touched > 0 && (ObjFloorBatch.Grouped || TrackFloorBatch.Enabled)) for (int i = 0; i < frame.Touched; i++) { var r = recs[touched[i]]; ObjFloorBatch.TouchTag(r.F.floorRenderer, ref r.Tag); }   // 게임의 색 쓰기 뒤에 붙어 있던 알림
            Steps += frame.Steps; return frame.Steps;
        }

#if DEV || AUTOTEST
        // 대조: 첫 구간을 네이티브로 돌린 결과를 적고, 되돌린 뒤 같은 구간을 원래 코드로 돌려 비트까지 비교한다(남는 것은 원래 코드의 결과)
        private static readonly AccessTools.FieldRef<scrDecoration, Color> shade = AccessTools.FieldRefAccess<scrDecoration, Color>("rendererColor");
        internal static int Refused, Waits; internal static long Veils; private static long Watched, CheckDecos, Odds, Late; internal static long Sights, Hidden; internal static void Odd(string what, int k) { Say(what, k, 0, 1); }
        private static int Bits(float v) { return BitConverter.SingleToInt32Bits(v); }
        private static void Put(List<int> l, float a) { l.Add(Bits(a)); }
        private static void Put(List<int> l, Vector2 v) { l.Add(Bits(v.x)); l.Add(Bits(v.y)); }
        private static void Put(List<int> l, Color v) { l.Add(Bits(v.r)); l.Add(Bits(v.g)); l.Add(Bits(v.b)); l.Add(Bits(v.a)); }
        private static void Say(string what, int k, int a, int b) { Wrong++; if (First.Length < 500) First += " [" + what + " 칸 " + k + " " + a.ToString("x8") + "/" + b.ToString("x8") + "]"; }
        private static void Look(DecoAnim.Rec r, List<int> l)
        {
            var d = r.D; l.Add(r.Running ? 1 : 0); Put(l, r.Pos); l.Add(r.Stepped ? 1 : 0); Put(l, r.FLast); Put(l, r.CLast); Put(l, r.VLast); if (!d) { for (int i = 0; i < 32; i++) l.Add(0); return; }
            bool see = d.GetVisible(); Put(l, d.parallaxOffset); Put(l, d.pivotPosVec); Put(l, d.pivotOffsetVec); Put(l, d.rotAngle); Put(l, d.color); Put(l, d.opacity); Put(l, shade(d)); Put(l, d.scaleVec); l.Add(see && d.parallax && LateBatch.Clamped(d) ? 1 : 0); Put(l, see && d.parallax ? d.parallax.screenRelativePos : default(Vector2)); Put(l, d.parallax ? d.parallax.multiplier : default(Vector2));
            var v = d as scrVisualDecoration; Put(l, v != null && v.spriteRenderer ? v.spriteRenderer.color : default(Color)); var c = d.childTransform; Vector3 p = see && c ? c.localPosition : default(Vector3); Put(l, p.x); Put(l, p.y); Put(l, p.z); l.Add(0); l.Add(0);
        }
        private struct Kept { internal float Pos, Last, Angle, Opacity; internal bool Stepped, Clamp; internal Color Now, Colour, Shade, Sprite; internal Vector2 Size, Place, Off, Scale, Rel, Wide, Push; internal Vector3 Child; }
        private static int Compare(List<DecoAnim.Rec> recs, int from)
        {
            int n = Math.Min(recs.Count, from + 400), had = frame.Touched; var keep = new Kept[n];
            for (int i = from; i < n; i++)
            {
                var r = recs[i]; var d = r.D; var k = new Kept { Pos = r.Pos, Last = r.FLast, Stepped = r.Stepped, Now = r.CLast, Size = r.VLast }; if (d)
                { k.Angle = d.rotAngle; k.Opacity = d.opacity; k.Colour = d.color; k.Shade = shade(d); k.Place = d.pivotPosVec; k.Off = d.pivotOffsetVec; k.Push = d.parallaxOffset; if (d.childTransform) k.Child = d.childTransform.localPosition; k.Scale = d.scaleVec; if (d.parallax) { k.Clamp = LateBatch.Clamped(d); k.Rel = d.parallax.screenRelativePos; k.Wide = d.parallax.multiplier; } var v = d as scrVisualDecoration; if (v != null && v.spriteRenderer) k.Sprite = v.spriteRenderer.color; }
                keep[i] = k;
            }
            int at = Go(recs, from, n); var a = new List<int>(); var b = new List<int>(); for (int i = from; i < at; i++) Look(recs[i], a);
            for (int i = from; i < at; i++)
            {
                var r = recs[i]; var d = r.D; var k = keep[i]; r.Pos = k.Pos; r.FLast = k.Last; r.Stepped = k.Stepped; r.CLast = k.Now; r.VLast = k.Size; if (!d) continue;
                d.rotAngle = k.Angle; d.opacity = k.Opacity; d.color = k.Colour; shade(d) = k.Shade; d.pivotPosVec = k.Place; d.pivotOffsetVec = k.Off; d.parallaxOffset = k.Push; if (d.childTransform) { var was = d.childTransform.localPosition; if (was.x != k.Child.x || was.y != k.Child.y || was.z != k.Child.z) d.childTransform.localPosition = k.Child; } d.scaleVec = k.Scale; if (d.parallax) { LateBatch.SetClamped(d, k.Clamp); d.parallax.screenRelativePos = k.Rel; d.parallax.multiplier = k.Wide; } var v = d as scrVisualDecoration; if (v != null && v.spriteRenderer) v.spriteRenderer.color = k.Sprite;
            }
            if (Precheck.Active != 0) for (int i = from; i < at; i++) { Watched++; if (recs[i].Key == 11 || !recs[i].D || !recs[i].Running) continue; int bits = InvisibleSkip.WatchBits(recs[i].D); if (bits > 0) Say("지켜보는 장식", recs[i].Key, 0, bits); else if (bits == 0 && Odds++ < 12) Lg.I("[애니메이션 한 번에] 안 그리는 목록에 있는데 색이 보임: 키 " + recs[i].Key + ", " + InvisibleSkip.HiddenState(recs[i].D)); } CheckDecos += at - from;
            int before = MoveApply.LateCount; DecoAnim.Plain(from, at, frame.Td); for (int i = from; i < at; i++) Look(recs[i], b); int size = a.Count / Math.Max(1, at - from);
            for (int k = 0; k < a.Count; k++) if (a[k] != b[k]) { Say(recs[from + k / size].Key + " " + (recs[from + k / size].D ? recs[from + k / size].D.GetType().Name : "?"), k % size, a[k], b[k]); }
            var where = new Dictionary<long, scrDecoration>(); for (int i = from; i < at; i++) if (recs[i].D) where[TileRest.Address(recs[i].D)] = recs[i].D;
            // 원래 코드가 이번에 다시 정한 것만 비교한다: 위치·회전축(키 1~4)은 모두, 회전은 회전만, 크기는 크기만(나머지는 원래 코드에서도 지난번 카메라로 정해진 채다)
            var asked = new Dictionary<scrDecoration, int>(); for (int i = from; i < at; i++) { var d = recs[i].D; int key = recs[i].Key; if (!d || d.GetVisible() || d.hitbox != 0) continue; asked.TryGetValue(d, out int m); asked[d] = m | (key <= 4 ? 15 : key == 5 ? 9 : key == 7 || key == 8 ? 5 : 1); }
            foreach (var p in asked) { int off = InvisibleSkip.Same(p.Key); if (off >= 0) Veils++; if (off > 0 && (off & p.Value) != 0) Say("숨은 장식 반영", p.Value, 0, off); } int left = InvisibleSkip.LazySeen(out int all); Waits = Math.Max(Waits, all); if (left > 0) Say("보이는데 미룸", left, all, 1);
            var shift = new HashSet<scrDecoration>(); for (int i = from; i < at; i++) { int key = recs[i].Key; if (key <= 5 || key == 7 || key == 8) shift.Add(recs[i].D); }   // 시차 오프셋만 움직이는 것은 원래 코드가 미룸에 알리지 않는다
            var seen = new HashSet<scrDecoration>(); for (int i = had; i < frame.Touched; i++) if (where.TryGetValue(late[i], out var d)) { if (shift.Contains(d)) seen.Add(d); } else Say("모르는 장식", 0, 0, 1); // 보이는 장식은 LateUpdate 가 어차피 자리를 잡으므로 적어 두었는지는 상관없다(불투명도가 음수인 것도 여기에 든다). 안 보이는 것만 똑같아야 한다
            int mine = 0, theirs = 0; foreach (var d in seen) if (!d.GetVisible()) { mine++; if (!MoveApply.WillLate(d)) Say("미룸 빠짐", 0, 0, 1); }
            if (before == 0) { foreach (var d in MoveApply.LateOnes()) if (d && !d.GetVisible()) theirs++; if (theirs != mine) Say("미룸 수", 1, mine, theirs); } Late += mine; Checks += at - from; return at;
        }
        private struct TileKept { internal float Pos, Last, Opacity; internal bool Stepped; internal Vector3 Now, Turn, P, S; internal Quaternion Q; internal Color Last4, Mat, Cached, Plain; }
        private static void Look(FloorAnim.Rec r, List<int> l)
        {
            l.Add(r.Running ? 1 : 0); Put(l, r.Pos); l.Add(r.Stepped ? 1 : 0); Put(l, r.FLast); Put(l, r.VLast.x); Put(l, r.VLast.y); Put(l, r.VLast.z); var t = r.F ? r.F.tweenRot : default(Vector3); Put(l, t.x); Put(l, t.y); Put(l, t.z); Put(l, r.F ? r.F.opacity : 0f);
            Put(l, r.CLast); var look = r.F ? r.F.floorRenderer : null; Put(l, look ? look.cachedColor : default(Color)); Put(l, look ? look.deselectedColor : default(Color));
            int* m = stackalloc int[12]; for (int k = 0; k < 8; k++) m[k] = 0; if (look && look.material && TileGlow.Usable) TileGlow.Peek(look.material, m); for (int k = 0; k < 8; k++) l.Add(m[k]);
            float* f = r.T ? (float*)EngineRead.Trs(r.T) : null; for (int k = 0; k < 12; k++) if (k != 3 && k != 11) Put(l, f == null ? 0f : f[k]);
        }
        private static int Compare(List<FloorAnim.Rec> recs, int from)
        {
            int n = Math.Min(recs.Count, from + 400); var keep = new TileKept[n];
            for (int i = from; i < n; i++)
            { var r = recs[i]; var k = new TileKept { Pos = r.Pos, Last = r.FLast, Stepped = r.Stepped, Now = r.VLast }; k.Last4 = r.CLast; if (r.F) { k.Turn = r.F.tweenRot; k.Opacity = r.F.opacity; var y = r.F.floorRenderer; if (y && y.material) { k.Mat = y.color; k.Cached = y.cachedColor; k.Plain = y.deselectedColor; } } if (r.T) { k.P = r.T.localPosition; k.Q = r.T.localRotation; k.S = r.T.localScale; } keep[i] = k; }
            int at = Go(recs, from, n); var a = new List<int>(); var b = new List<int>(); for (int i = from; i < at; i++) Look(recs[i], a);
            for (int i = from; i < at; i++) { var r = recs[i]; var k = keep[i]; r.Pos = k.Pos; r.FLast = k.Last; r.Stepped = k.Stepped; r.VLast = k.Now; r.CLast = k.Last4; if (r.F) { r.F.tweenRot = k.Turn; r.F.opacity = k.Opacity; var y = r.F.floorRenderer; if (y && y.material) { y.color = k.Mat; y.cachedColor = k.Cached; y.deselectedColor = k.Plain; } } if (r.T) { r.T.localPosition = k.P; r.T.localRotation = k.Q; r.T.localScale = k.S; } }
            FloorAnim.Plain(from, at, frame.Td); for (int i = from; i < at; i++) Look(recs[i], b); int size = a.Count / Math.Max(1, at - from);
            for (int k = 0; k < a.Count; k++) if (a[k] != b[k]) Say("타일 " + recs[from + k / size].Key, k % size, a[k], b[k]); Checks += at - from; return at;
        }
        internal static string Command(string arg)
        {
            if (arg == "twin" || arg == "twin off") FloorAnim.Twin = arg == "twin"; else if (arg == "colors on" || arg == "colors off") FloorAnim.Colors = arg == "colors on";
            if (arg == "on" || arg == "off") Enabled = arg == "on"; else if (arg == "verify") Verify = true; else if (arg == "verify off") Verify = false;
            string s = "목록 정리 대조 " + Packs + "번, 색 " + (FloorAnim.Colors ? "켬" : "끔") + " " + FloorAnim.ColorTweens + "개, 진짜 DOTween 과 나란히 " + FloorAnim.VerifyN + "개 " + FloorAnim.VerifySteps + "번 다름 " + FloorAnim.VerifyMismatch + FloorAnim.First + ", 타일 [" + FloorAnim.Kinds() + "], 켬 " + Enabled + " 상태 " + state + " " + Why + " wide " + wide + ", 묶음 " + Frames + ", 기록 " + Steps + ", 이징 " + Asks + ", 돌아옴 " + Back + " (" + string.Join(" ", Stops) + "), 음악 반응 계산 " + LowEnd.FftRun + "/건너뜀 " + LowEnd.FftSkipped + ", 대조 " + Checks + " 다름 " + Wrong + First;
            if (arg == "volume") { int n = 0; float first = -1, last = -1; string near = ""; var c = scrConductor.instance; foreach (var x in scrLevelMaker.instance.listFloors) if (x && AccessTools.FieldRefAccess<scrFloor, TrackColorType>(x, "specialColorType") == TrackColorType.Volume) { n++; if (first < 0) first = (float)x.entryTime; last = (float)x.entryTime; if (Math.Abs(x.entryTime - c.songposition_minusi) < 3 && near.Length < 90) near += " " + x.seqID + (x.floorRenderer.renderer.isVisible ? "보임" : "") + x.floorRenderer.color; } s = "Volume 타일 " + n + "개, " + first.ToString("F1") + "~" + last.ToString("F1") + "초, 값 " + scrVfxPlus.instance.vTrackerFloat.output + ", 가까운 타일" + near + "; " + s; }
            if (arg == "wrong" || arg == "right") frame.Wide = arg == "wrong" ? 1 - wide : wide;   // 대조가 잡아내는지: 일부러 다르게 반올림한다
            s += ", 장식 대조 " + CheckDecos + ", 목록에 있는데 보임 " + Odds + ", 미리 확인 중 " + Watched + ", 끝 확인 " + Sights + "개 중 안 보임 " + Hidden + ", 숨은 장식 " + (Shift ? "켬" : "꺼짐") + " " + VeilMask + " " + VeiledSum + "개 반영 대조 " + Veils + " 자리 미룸 대조 " + Late + " 미룬 최대 " + Waits + " 음수 " + InvisibleSkip.LazyOdd + InvisibleSkip.LazyLook + " 켜져서 반영 " + InvisibleSkip.Shows + "번(" + InvisibleSkip.ShowTimes + "초), 배치";
            foreach (var p in new[] { "D", "Key", "Running", "FLast", "VStart", "VLast", "CStart", "CLast", "FEnd" }) s += " " + p + "=" + Unity.Collections.LowLevel.Unsafe.UnsafeUtility.GetFieldOffset(AccessTools.Field(typeof(DecoAnim.Rec), p));
            if (arg == "left") { var l = new List<KeyValuePair<string, int>>(left); l.Sort((x, y) => y.Value - x.Value); s += " | 남긴 것(묶음당)"; for (int i = 0; i < l.Count && i < 14; i++) s += " | " + l[i].Key + " " + (l[i].Value / (float)Math.Max(1, Frames)).ToString("F1"); s += " 짝 " + pairs; }
            if (arg == "reset") { left.Clear(); pairs = 0; Frames = Steps = Back = Asks = Checks = Wrong = Veils = VeiledSum = 0; Waits = InvisibleSkip.Shows = 0; InvisibleSkip.ShowTimes = ""; InvisibleSkip.LazyOdd = 0; InvisibleSkip.LazyLook = ""; First = ""; Array.Clear(Stops, 0, Stops.Length); } return s;
        }
#endif
    }
}
