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
    // 이징은 이번 프레임에 필요한 서로 다른 값만 게임의 이징 함수로 한 번씩 구해 넘긴다. 시작·끝·숨은 장식처럼 평범하지 않은 기록에서는 돌아오고,
    // 그 기록은 원래 코드가 처리한 뒤 이어 간다(기록의 차례는 그대로).
    internal static unsafe class AnimStep
    {
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern int sf_step_init(long module);
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern int sf_step_ask(long* items, int n, int* o, float td, int linear, Ask* asks, int most);
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern int sf_step_decos(long* items, int from, int n, int* o, Ask* asks, Frame* f, int* touched);
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern int sf_step_tiles(long* items, int from, int n, int* o, Ask* asks, Frame* f, int* touched);
        // animstep.cpp 의 Ask, Frame 과 같은 배치
        [StructLayout(LayoutKind.Sequential)] private struct Ask { internal int Ease; internal float To, Dur, Over, Period, Value; }
        [StructLayout(LayoutKind.Sequential)] private struct Frame { internal long Visual, Mesh; internal float Td; internal int Linear, Wide, Mask, Camera, CameraAspect, Dirty, Touched, Pairs, Steps, Ahead, Stop, Run, Paint, Key; }
        internal static bool Enabled = true;
        internal static string Why = "";
        private static int state, wide;   // state: 0 모름, 1 됨, -1 안 됨. wide: 1 이면 Mono 가 이어지는 float 계산의 가운데를 반올림하지 않는다
        private static int[] decoAt, tileAt, touched = new int[256]; private static readonly Ask[] asks = new Ask[1024]; private static Frame frame; private static int asked;
        private static AccessTools.FieldRef<List<DecoAnim.Rec>, DecoAnim.Rec[]> decoItems; private static AccessTools.FieldRef<List<FloorAnim.Rec>, FloorAnim.Rec[]> tileItems;
        internal static long Frames, Steps, Back, Asks;
#if DEV || AUTOTEST
        // 목록 정리 대조: 하나씩 옮긴 결과와 같은 것이 같은 차례로 남았나
        internal static long Packs; internal static void Packed<T>(List<T> want, List<T> got) where T : class { Packs++; bool same = want.Count == got.Count; for (int i = 0; same && i < want.Count; i++) same = ReferenceEquals(want[i], got[i]); if (!same) { Wrong++; if (First.Length < 500) First += " [목록 정리 " + typeof(T).DeclaringType + " " + want.Count + "/" + got.Count + "]"; } }
        internal static readonly long[] Stops = new long[10]; private static readonly Dictionary<string, int> left = new Dictionary<string, int>(); private static long pairs;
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
                if (sizeof(Ask) != 24 || sizeof(Frame) != 80) throw new InvalidOperationException("자료 크기");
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
                a.Add(f(p, "clampToScreen", b)); a.Add(f(p, "screenRelativePos", two)); a.Add(f(d, "parentFloor", any)); a.Add(f(typeof(scrFloor), "opacity", n)); decoAt = Pack(a, rec, deco);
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

        private static void Prepare(long items, int n, int[] at, float td)
        {
            fixed (Ask* q = asks) fixed (int* o = at)
            {
                asked = sf_step_ask((long*)items, n, o, td, frame.Linear, q, asks.Length);
                for (int i = 0; i < asked; i++) q[i].Value = ZeroTween.Eval((Ease)q[i].Ease, q[i].To, q[i].Dur, q[i].Over, q[i].Period);
            }
            frame.Td = td; frame.Ahead = 0; frame.Dirty = frame.Touched = frame.Pairs = frame.Steps = frame.Stop = 0; Frames++; Asks += asked;
        }
        internal static int Run { get { return frame.Run; } }   // 멈춘 자리부터 원래 코드가 이어서 맡을 기록 수(숨은 장식이 줄지어 있을 때 하나마다 드나들지 않게)
        internal static bool BeginDecos(List<DecoAnim.Rec> recs, float td)
        {
            if (!Enabled || recs.Count < 12 || !Ready() || !ColorFast.Direct || !MoveApply.Defers) return false;
            if (touched.Length < recs.Count) touched = new int[recs.Count * 2]; Prepare(TileRest.Address(decoItems(recs)) + 0x20, recs.Count, decoAt, td); return true;
        }
        // from 부터 이어서 처리한다. 돌려주는 값: 원래 코드가 맡을 기록의 자리(없으면 recs.Count)
        internal static int Decos(List<DecoAnim.Rec> recs, int from)
        {
#if DEV || AUTOTEST
            if (Verify && (Frames & 15) == 0) return Compare(recs, from);
#endif
            return Go(recs, from);
        }
        private static int Go(List<DecoAnim.Rec> recs, int from, int n = int.MaxValue)
        {
            int at; fixed (Ask* q = asks) fixed (int* o = decoAt) fixed (Frame* f = &frame) fixed (int* t = touched) at = sf_step_decos((long*)(TileRest.Address(decoItems(recs)) + 0x20), from, Math.Min(n, recs.Count), o, q, f, t);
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
            for (int i = 0; i < frame.Touched; i++) MoveApply.Deferred(recs[touched[i]].D);
            steps = frame.Steps; pairs = frame.Pairs; dirty = frame.Dirty != 0; Steps += steps;
#if DEV || AUTOTEST
            AnimStep.pairs += pairs;
#endif
        }
        internal static bool BeginTiles(List<FloorAnim.Rec> recs, float td)
        {
            if (!Enabled || recs.Count < 12 || !Ready()) return false; if (touched.Length < recs.Count) touched = new int[recs.Count * 2];
            Prepare(TileRest.Address(tileItems(recs)) + 0x20, recs.Count, tileAt, td); frame.Paint = TileGlow.Usable && !TileRest.ColorForeign ? 1 : 0; return true;
        }
        internal static int Tiles(List<FloorAnim.Rec> recs, int from)
        {
#if DEV || AUTOTEST
            if (Verify && (Frames & 15) == 0) return Compare(recs, from);
#endif
            return Go(recs, from);
        }
        private static int Go(List<FloorAnim.Rec> recs, int from, int n = int.MaxValue)
        {
            int at; fixed (Ask* q = asks) fixed (int* o = tileAt) fixed (Frame* f = &frame) fixed (int* t = touched) at = sf_step_tiles((long*)(TileRest.Address(tileItems(recs)) + 0x20), from, Math.Min(n, recs.Count), o, q, f, t); if (at < recs.Count) Stopped(); return at;
        }
        internal static int EndTiles(List<FloorAnim.Rec> recs)
        {
            if (frame.Touched > 0 && (ObjFloorBatch.Grouped || TrackFloorBatch.Enabled)) for (int i = 0; i < frame.Touched; i++) ObjFloorBatch.PropTouch(recs[touched[i]].F.floorRenderer);   // 게임의 색 쓰기 뒤에 붙어 있던 알림
            Steps += frame.Steps; return frame.Steps;
        }

#if DEV || AUTOTEST
        // 대조: 첫 구간을 네이티브로 돌린 결과를 적고, 되돌린 뒤 같은 구간을 원래 코드로 돌려 비트까지 비교한다(남는 것은 원래 코드의 결과)
        private static readonly AccessTools.FieldRef<scrDecoration, Color> shade = AccessTools.FieldRefAccess<scrDecoration, Color>("rendererColor");
        private static int Bits(float v) { return BitConverter.SingleToInt32Bits(v); }
        private static void Put(List<int> l, float a) { l.Add(Bits(a)); }
        private static void Put(List<int> l, Vector2 v) { l.Add(Bits(v.x)); l.Add(Bits(v.y)); }
        private static void Put(List<int> l, Color v) { l.Add(Bits(v.r)); l.Add(Bits(v.g)); l.Add(Bits(v.b)); l.Add(Bits(v.a)); }
        private static void Say(string what, int k, int a, int b) { Wrong++; if (First.Length < 500) First += " [" + what + " 칸 " + k + " " + a.ToString("x8") + "/" + b.ToString("x8") + "]"; }
        private static void Look(DecoAnim.Rec r, List<int> l)
        {
            var d = r.D; l.Add(r.Running ? 1 : 0); Put(l, r.Pos); l.Add(r.Stepped ? 1 : 0); Put(l, r.FLast); Put(l, r.CLast); Put(l, r.VLast); if (!d) { for (int i = 0; i < 28; i++) l.Add(0); return; }
            Put(l, d.pivotPosVec); Put(l, d.pivotOffsetVec); Put(l, d.rotAngle); Put(l, d.color); Put(l, d.opacity); Put(l, shade(d)); Put(l, d.scaleVec); l.Add(d.parallax && LateBatch.Clamped(d) ? 1 : 0); Put(l, d.parallax ? d.parallax.screenRelativePos : default(Vector2));
            var v = d as scrVisualDecoration; Put(l, v != null && v.spriteRenderer ? v.spriteRenderer.color : default(Color)); var c = d.childTransform; Vector3 p = c ? c.localPosition : default(Vector3); Put(l, p.x); Put(l, p.y); Put(l, p.z); l.Add(0); l.Add(0);
        }
        private struct Kept { internal float Pos, Last, Angle, Opacity; internal bool Stepped, Clamp; internal Color Now, Colour, Shade, Sprite; internal Vector2 Size, Place, Off, Scale, Rel; }
        private static int Compare(List<DecoAnim.Rec> recs, int from)
        {
            int n = Math.Min(recs.Count, from + 400), had = frame.Touched; var keep = new Kept[n];
            for (int i = from; i < n; i++)
            {
                var r = recs[i]; var d = r.D; var k = new Kept { Pos = r.Pos, Last = r.FLast, Stepped = r.Stepped, Now = r.CLast, Size = r.VLast }; if (d)
                { k.Angle = d.rotAngle; k.Opacity = d.opacity; k.Colour = d.color; k.Shade = shade(d); k.Place = d.pivotPosVec; k.Off = d.pivotOffsetVec; k.Scale = d.scaleVec; if (d.parallax) { k.Clamp = LateBatch.Clamped(d); k.Rel = d.parallax.screenRelativePos; } var v = d as scrVisualDecoration; if (v != null && v.spriteRenderer) k.Sprite = v.spriteRenderer.color; }
                keep[i] = k;
            }
            int at = Go(recs, from, n); var a = new List<int>(); var b = new List<int>(); for (int i = from; i < at; i++) Look(recs[i], a);
            for (int i = from; i < at; i++)
            {
                var r = recs[i]; var d = r.D; var k = keep[i]; r.Pos = k.Pos; r.FLast = k.Last; r.Stepped = k.Stepped; r.CLast = k.Now; r.VLast = k.Size; if (!d) continue;
                d.rotAngle = k.Angle; d.opacity = k.Opacity; d.color = k.Colour; shade(d) = k.Shade; d.pivotPosVec = k.Place; d.pivotOffsetVec = k.Off; d.scaleVec = k.Scale; if (d.parallax) { LateBatch.SetClamped(d, k.Clamp); d.parallax.screenRelativePos = k.Rel; } var v = d as scrVisualDecoration; if (v != null && v.spriteRenderer) v.spriteRenderer.color = k.Sprite;
            }
            int before = MoveApply.LateCount; DecoAnim.Plain(from, at, frame.Td); for (int i = from; i < at; i++) Look(recs[i], b); int size = a.Count / Math.Max(1, at - from);
            for (int k = 0; k < a.Count; k++) if (a[k] != b[k]) { Say(recs[from + k / size].Key + " " + (recs[from + k / size].D ? recs[from + k / size].D.GetType().Name : "?"), k % size, a[k], b[k]); }
            var seen = new HashSet<scrDecoration>(); for (int i = had; i < frame.Touched; i++) seen.Add(recs[touched[i]].D); foreach (var d in seen) if (!MoveApply.WillLate(d)) Say("미룸 빠짐", 0, 0, 1);
            if (before == 0 && MoveApply.LateCount != seen.Count) Say("미룸 수", 1, seen.Count, MoveApply.LateCount); Checks += at - from; return at;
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
            if (arg == "left") { var l = new List<KeyValuePair<string, int>>(left); l.Sort((x, y) => y.Value - x.Value); s += " | 남긴 것(묶음당)"; for (int i = 0; i < l.Count && i < 14; i++) s += " | " + l[i].Key + " " + (l[i].Value / (float)Math.Max(1, Frames)).ToString("F1"); s += " 짝 " + pairs; }
            if (arg == "reset") { left.Clear(); pairs = 0; Frames = Steps = Back = Asks = Checks = Wrong = 0; First = ""; Array.Clear(Stops, 0, Stops.Length); } return s;
        }
#endif
    }
}
