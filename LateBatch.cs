using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    // 보통 이미지 장식의 매 프레임 위치 갱신을 네이티브에서 한 번에 한다(native/sfnative/late.cpp).
    // 2026-12-23 DD 281초: 이 일에 프레임당 1.3ms(장식 1,500개 남짓). 엔진에 값을 쓰는 데는 0.27ms 뿐이고 나머지는 메모리 기다림과 장식마다 엔진을 세 번 드나드는 값이었다.
    // 식과 차례는 TightLate.Apply 와 같고, 쓰기는 엔진 자신의 함수를 그대로 부른다. 조금이라도 다른 모양의 장식은 손대지 않고 자리 번호만 돌려받아 원래 하던 대로 한다.
    internal static unsafe class LateBatch
    {
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern int sf_late_init(long module);
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern int sf_late_decos(long* list, Slot* slot, int n, int* o, Frame* f, int* rest);
        // late.cpp 의 Slot, Frame 과 같은 배치
        [StructLayout(LayoutKind.Sequential)] private struct Slot { internal long Deco; internal int Mark, Angle; internal float X, Y, Z, W, SizeX, SizeY, CamX, CamY; internal long Key; internal int Epoch, Full; }
        [StructLayout(LayoutKind.Sequential)] private struct Frame { internal long Type, Camera, Parent; internal int ParentIndex, Detached, Mark, Mask; internal float X, Y; internal int Done, Owned; internal long Text, Object, Particle, Look, View; internal float Zoom, Turn, RectX, RectY, RectW, RectH, Tile; internal int Epoch, General, Touched, Wide, FloorKind, PlanetKind, Sizes, Editor, Stick, FrameNow, Held, Below; internal long Poked; }
        internal static bool Sizes = true;   // 카메라를 따라 크기가 바뀌는 파티클과 행성 모양까지
        internal static bool Stick = true;   // 타일에 붙은 이미지 장식(타일의 자리·각도·크기·투명도를 따른다)까지
        // 크기가 0 인 장식(효과 조각이 나타나기 전, 사라진 뒤)은 어디에 있든 픽셀이 없다. 엔진이 이미 크기 0 을 갖고 있으면 자리와 각도를 계산하지도 넣지도 않는다(2026-12-28 DD 281초: 프레임당 2,400개 중 1,830개, 348 -> 398 FPS).
        // 지난 프레임에도 그랬고 그 뒤로 아무도 SetScale 을 부르지 않았을 때만. 재생 중에만: 편집 화면은 고른 장식의 실제 자리에서 맵 값을 계산하므로 멈추면 바로 다음 프레임에 전부 다시 놓는다. 부른 장식은 poked 에 표시된다(번지수를 1,024칸으로 접은 것이라 엉뚱한 장식이 걸려도 한 번 더 쓸 뿐이다)
        internal static bool Hold = true; private static readonly ulong[] poked = new ulong[16]; private static bool anyPoked; internal static long HeldSum;
        internal static void Install(Harmony h) { h.Hook(AccessTools.DeclaredMethod(typeof(scrDecoration), "SetScale"), postfix: new HarmonyMethod(typeof(LateBatch), nameof(Poke))); }
        public static void Poke(scrDecoration __instance)
        {
#if AUTOTEST
            if (PokeOff) return;
#endif
            ulong spot = ((ulong)TileRest.Address(__instance) >> 4) * 0x9E3779B97F4A7C15UL >> 54; poked[spot >> 6] |= 1UL << (int)(spot & 63); anyPoked = true;
        }
        internal static bool Enabled = true, General = true;   // General: 화면에 묶인 이미지·글자·파티클·타일 모양까지
        private static Slot[] slots = Array.Empty<Slot>(); internal static int[] Rest = Array.Empty<int>(); private static int[] at; private static int state, mark; private static long type;   // state: 0 모름, 1 됨, -1 안 됨
        internal static long Frames, Done, Left; internal static string Why = "";

        private static bool Learn()
        {
            state = -1;
            try
            {
                if (sizeof(Slot) != 64 || sizeof(Frame) != 184) throw new InvalidOperationException("자료 크기");
                if (!SfNative.Ready || !SfNative.LateReady || !EngineRead.Ok || !TightLate.AheadOk()) throw new InvalidOperationException("준비 안 됨");
                int code = sf_late_init(EngineRead.Module); if (code != 0) throw new InvalidOperationException("엔진 코드 " + code);
                Func<Type, string, Type, int> f = (t, name, kind) =>
                {
                    var x = AccessTools.Field(t, name); if (x == null) throw new MissingFieldException(t.Name + "." + name);
                    var k = x.FieldType.IsEnum ? Enum.GetUnderlyingType(x.FieldType) : x.FieldType; if (kind.IsValueType ? k != kind : k.IsValueType) throw new InvalidOperationException(t.Name + "." + name + " " + k.Name);
                    return Unity.Collections.LowLevel.Unsafe.UnsafeUtility.GetFieldOffset(x);
                };
                Type d = typeof(scrDecoration), v = typeof(scrVisualDecoration), p = typeof(scrParallax), b = typeof(bool), n = typeof(float), two = typeof(Vector2), any = typeof(object);
                var o = new List<int> { f(typeof(UnityEngine.Object), "m_CachedPtr", typeof(IntPtr)), f(d, "hitbox", typeof(int)), f(v, "maskingType", typeof(int)), f(v, "meshRendererEnabled", b), f(d, "rendererEnabled", b), f(d, "rendererColor", typeof(Color)) + 12,
                    f(d, "followPlanet", any), f(d, "stickToFloor", b), f(d, "lockRotation", b), f(d, "lockScale", b), f(d, "parallax", any), f(d, "pivotTrans", any), f(d, "pivotPosVec", two), f(d, "rotAngle", n), f(d, "scaleVec", two), f(d, "scaleMultiplier", n),
                    f(d, "textureScaleMultiplier", two), f(d, "parallaxOffset", two), f(d, "startRot", n), f(p, "inited", b), f(p, "isDecoration", b), f(p, "decoration", any), f(p, "cachedTransform", any), f(p, "cameraTransform", any), f(p, "clampToScreen", b), f(p, "dontAlterX", b),
                    f(p, "dontAlterY", b), f(p, "startPosition", two), f(p, "posCamAtStart", typeof(Vector3)), f(p, "multiplier_x", n), f(p, "multiplier_y", n), f(p, "endPosition", two),
                    f(p, "screenRelativePos", two), f(typeof(scrTextDecoration), "text", any), f(typeof(UnityEngine.UI.Graphic), "m_Color", typeof(Color)) + 12, f(typeof(scrObjectDecoration), "objectType", typeof(int)), f(typeof(scrObjectDecoration), "floor", any), f(typeof(scrFloor), "opacity", n), f(typeof(scrFloor), "floorRenderer", any),
                    f(typeof(FloorMeshRenderer), "floorMesh", any), f(typeof(FloorMesh), "cacheKey", any), f(typeof(scrObjectDecoration), "bordersScaleMultiplier", two),
                    f(typeof(scrObjectDecoration), "planetRenderer", any), f(typeof(scrParticleDecoration), "particleSystem", any), f(typeof(scrParticleDecoration), "particleTransform", any), f(typeof(scrParticleDecoration), "gizmoTransform", any),
                    f(typeof(ParticleFix.State), "Ps", any), f(typeof(ParticleFix.State), "Pt", any), f(typeof(ParticleFix.State), "Local", typeof(Vector3)), f(typeof(ParticleFix.State), "HasLocal", b), f(typeof(ParticleFix.State), "Gizmo", typeof(Vector3)), f(typeof(ParticleFix.State), "HasEditor", b),
                    f(d, "parentFloor", any), f(d, "startPos", two), f(d, "color", typeof(Color)), f(d, "opacity", n), f(v, "spriteRenderer", any) };
                textType = Table(typeof(scrTextDecoration)); objectType = Table(typeof(scrObjectDecoration)); particleType = Table(typeof(scrParticleDecoration)); lookType = Table(typeof(FloorMeshRenderer)); wide = Rounding();
                var deco = new List<int> { 0 }; deco.AddRange(o.GetRange(1, 18)); var par = o.GetRange(19, 13); par.Add(o[27] + 7); par.Add(o[28] + 11); par.Add(o[31] + 7); TightLate.Thin(deco); TightLate.Thin(par);
                o.Add(deco.Count); o.Add(par.Count); o.AddRange(deco); o.AddRange(par); at = o.ToArray(); state = 1; Lg.I("[장식 한 번에] 준비됨"); return true;
            }
            catch (Exception x) { Why = x.Message; Lg.I("[장식 한 번에] 안 씀: " + x.Message); return false; }
        }

        private static long textType, objectType, particleType, lookType; private static int wide;   // 형식마다 객체 머리의 표 주소. wide: 1 이면 Mono 가 이어지는 float 더하기의 가운데를 반올림하지 않는다, -1 이면 어느 쪽도 아님
        private static long Table(Type t) { return *(long*)TileRest.Address(System.Runtime.Serialization.FormatterServices.GetUninitializedObject(t)); }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)] private static float Same(float v) { return v; }
        private static float Three(float a, float b, float c, bool more) { float angle = a + b; if (more) angle += Same(c); return angle; }   // 화면 회전을 따르는 장식의 각도(게임·LateLean 과 같은 모양)
        private static int Rounding()
        {
            var r = new System.Random(3); bool one = true, two = true;
            for (int i = 0; i < 3000; i++)
            {
                float a = (float)(r.NextDouble() * 720 - 360), b = (float)(r.NextDouble() * 9000 - 4500), c = (float)(r.NextDouble() * 360), got = Three(a, b, c, true); float mid = (float)((double)a + (double)b);
                if (got != (float)((double)a + (double)b + (double)c)) one = false; if (got != (float)((double)mid + (double)c)) two = false;
            }
            return one ? 1 : two ? 0 : -1;
        }

        // 남은 자리 수, 못 하면 -1
        internal static int Run(List<scrDecoration> list, int count, Transform parent, Transform camera, Vector3 cam, bool parentOK, bool gpu, int version)
        {
            if (!Enabled || !parentOK || count < 32 || state < 0 || (state == 0 && !Learn())) return -1;
            if (type == 0) { for (int i = 0; i < count && type == 0; i++) { var d = list[i]; if ((object)d != null && d.GetType() == typeof(scrVisualDecoration)) type = *(long*)TileRest.Address(d); } if (type == 0) return -1; }
            long t = EngineRead.Ptr(parent); if (t == 0) return -1;
            if (slots.Length < count)
            {
                int size = Math.Max(count, Dormancy.AllCount + 64); int from = slots.Length; Array.Resize(ref slots, size); Rest = new int[size]; var zero = Quaternion.Euler(0f, 0f, 0f);
                for (int i = from; i < size; i++) slots[i] = new Slot { X = zero.x, Y = zero.y, Z = zero.z, W = zero.w };   // 각도 0 의 답으로 채워 둔다
            }
            mark = gpu ? version << 2 : 0; var f = new Frame { Type = type, Camera = TileRest.Address(camera), Parent = *(long*)(t + 0x28), ParentIndex = *(int*)(t + 0x30), Detached = DecoDetach.DetachActive ? 1 : 0, Mark = mark, Mask = (int)MaskingType.Mask, X = cam.x, Y = cam.y };
            f.Text = textType; f.Object = objectType; f.Particle = particleType; f.Look = lookType; f.Wide = wide; f.FloorKind = (int)ObjectDecorationType.Floor; f.PlanetKind = Sizes ? (int)ObjectDecorationType.Planet : -1; f.Sizes = Sizes && ParticleFix.ScaleOn ? 1 : 0; f.Editor = ADOBase.isLevelEditor ? 1 : 0; f.Epoch = LateLean.ColliderEpoch; f.Stick = Stick && wide >= 0 && ColorFast.Direct ? 1 : 0;
            if (General && wide >= 0 && LateLean.General) { f.General = 1; f.View = LateLean.Screen(out f.Zoom, out f.Turn, out Rect r0, out f.Tile); f.RectX = r0.x; f.RectY = r0.y; f.RectW = r0.width; f.RectH = r0.height; if (f.View == 0) f.General = 0; }
            int left; fixed (Slot* s = slots) fixed (int* o = at) fixed (int* r = Rest) fixed (ulong* q = poked) { f.FrameNow = Time.frameCount; f.Below = InvisibleSkip.BelowOn ? 1 : 0; f.Poked = Hold && Hitch.Playing && !ADOBase.controller.paused ? (long)q : 0; left = sf_late_decos((long*)(TileRest.Address(items(list)) + 0x20), s, count, o, &f, r); }
#if DEV || AUTOTEST
            seenList = list; seenCount = count;
#endif
            if (left < 0) return -1; if (anyPoked) { Array.Clear(poked, 0, poked.Length); anyPoked = false; } HeldSum += f.Held; for (int i = 0; i < f.Touched; i++) ObjFloorBatch.Touch(list[Rest[count - 1 - i]]); Frames++; Done += f.Done; Left += left;
#if DEV || AUTOTEST
            LastLeft = left;
#endif
             Handled = f.Done + f.Owned; return left;
        }
        internal static int Handled;
        private static readonly AccessTools.FieldRef<List<scrDecoration>, scrDecoration[]> items = AccessTools.FieldRefAccess<List<scrDecoration>, scrDecoration[]>("_items");
        // 이 자리에 지금 어떤 장식이 있는지: 다음 프레임부터 네이티브가 알아본다. own: GPU 가 맡음, skip: 네이티브가 손대면 안 됨
        internal static void Note(int i, scrDecoration d, bool own, bool skip) { ref var s = ref slots[i]; s.Deco = TileRest.Address(d); s.Mark = mark | (own ? 1 : 0) | (skip ? 2 : 0); s.Full = 0; s.Epoch = 0; if (LateLean.LastKind >= 2) { s.Full = 1; s.SizeX = d.scaleVec.x; s.SizeY = d.scaleVec.y; s.CamX = LateLean.LastScale.x; s.CamY = LateLean.LastScale.y; s.Key = LateLean.LastKey == null ? 0 : TileRest.Address(LateLean.LastKey); s.Epoch = LateLean.ColliderEpoch; if (LateLean.LastKind == 4) { s.Full = 2; long box = LateLean.LastBox, at = LateLean.LastAt; s.SizeX = *(float*)&at; s.SizeY = *((float*)&at + 1); s.CamX = *(float*)&box; s.CamY = *((float*)&box + 1); } } }
        internal static void Forget() { for (int i = 0; i < slots.Length; i++) slots[i].Deco = 0; }
        internal static string State() { return "한 번에 " + (Enabled ? "켬" : "끔") + " " + state + Why + (Frames > 0 ? FormattableString.Invariant($" 프레임당 {(double)Done / Frames:F0}개, 남김 {(double)Left / Frames:F1}개, 크기 0 이라 둔 것 {(double)HeldSum / Frames:F0}개") : ""); }
#if DEV || AUTOTEST
        // 매 프레임 자리를 다시 놓는 장식 중 화면에 보이는 것이 몇 개인지(지난 프레임에 카메라가 그렸는가)
        private static List<scrDecoration> seenList; private static int seenCount, seenFrames; private static bool seenOn; private static readonly long[] seenSum = new long[8]; private static readonly Dictionary<scrDecoration, (Matrix4x4 at, Renderer look)> seenAt = new Dictionary<scrDecoration, (Matrix4x4, Renderer)>();
        internal static string Seen(string arg)
        {
            if (arg == "on") { seenOn = true; seenFrames = 0; Array.Clear(seenSum, 0, 8); seenAt.Clear(); return "보임 세기 켬"; } seenOn = false; double n = Math.Max(1, seenFrames);
            return FormattableString.Invariant($"보임 세기 {seenFrames}프레임, 프레임당: 목록 {seenSum[0] / n:F0}, 우리가 놓음 {seenSum[1] / n:F0} = 움직임·보임 {seenSum[2] / n:F0} + 움직임·안보임 {seenSum[3] / n:F0} + 그대로·보임 {seenSum[4] / n:F0} + 그대로·안보임 {seenSum[5] / n:F0}, 렌더러 없음 {seenSum[6] / n:F0}, 끈 렌더러 {seenSum[7] / n:F0}");
        }
        internal static void SeenTick()
        {
            if (!seenOn || seenList == null) return; int n = Math.Min(seenCount, seenList.Count); bool first = seenAt.Count == 0; if (!first) { seenFrames++; seenSum[0] += n; }
            for (int i = 0; i < n; i++)
            {
                var d = seenList[i]; if (!d || !Ours(i, d)) continue; var pivot = d.parallax ? d.parallax.transform : d.transform; var now = pivot.localToWorldMatrix; bool had = seenAt.TryGetValue(d, out var old); var look = had ? old.look : d.GetComponentInChildren<Renderer>(true); seenAt[d] = (now, look); if (!had || first) continue;
                seenSum[1]++; if (!look) { seenSum[6]++; continue; } if (!look.enabled) seenSum[7]++; bool same = now == old.at; seenSum[(same ? 4 : 2) + (look.isVisible ? 0 : 1)]++;
            }
        }
        internal static bool Ours(int i, scrDecoration d) { return i < slots.Length && slots[i].Deco == TileRest.Address(d) && (slots[i].Mark & 3) == 0 && (slots[i].Mark & ~3) == mark; }
        internal static void Reset() { Frames = Done = Left = HeldSum = 0; }
        internal static bool PokeOff;
        // 대조군: 두고 있는 장식 몇 개에 SetScale 로 다른 크기를 넣고 값만 0 으로 되돌린다(같은 프레임에 다른 효과가 겹친 것과 같다). 표시가 살아 있으면 다음 LateUpdate 가 0 을 다시 쓴다
        internal static string Prod(List<scrDecoration> list)
        {
            int n = 0; for (int i = 0; i < list.Count && i < slots.Length; i++) { var d = list[i]; if (i % 7 != 0) continue; if ((object)d == null || slots[i].Deco != TileRest.Address(d) || slots[i].Full != 0 || slots[i].Epoch < Time.frameCount - 1 || d.GetType() != typeof(scrVisualDecoration)) continue; var keep = d.scaleVec; d.SetScale(new Vector2(3f, 3f)); d.scaleVec = keep; if (d.pivotTrans.localScale.x != 0f) n++; }
            return "크기를 몰래 바꾼 장식 " + n;
        }
        internal static bool Held(int i, scrDecoration d) { return Hold && slots[i].Full == 0 && slots[i].Epoch == Time.frameCount && (d is scrTextDecoration || d.GetType() == typeof(scrVisualDecoration) && !d.stickToFloor); }
        internal static void SetClamped(scrDecoration d, bool v) { clampRef(d.parallax) = v; }
        internal static int StickAt(List<scrDecoration> list, int count, int from) { for (int k = 0; k < count; k++) { int i = (from + k) % count; var d = list[i]; if ((object)d != null && d.stickToFloor) return i; } return from; }
        internal static bool Clamped(scrDecoration d) { return d.parallax && clampRef(d.parallax); }
        internal static int LastLeft; private static readonly AccessTools.FieldRef<scrVisualDecoration, bool> meshOn = AccessTools.FieldRefAccess<scrVisualDecoration, bool>("meshRendererEnabled");
        private static readonly AccessTools.FieldRef<scrParallax, bool> clampRef = AccessTools.FieldRefAccess<scrParallax, bool>("clampToScreen"), keepX = AccessTools.FieldRefAccess<scrParallax, bool>("dontAlterX"), keepY = AccessTools.FieldRefAccess<scrParallax, bool>("dontAlterY");
        // 마지막 프레임에 남긴 장식을 모양별로 센다
        internal static string Leftover(List<scrDecoration> list)
        {
            var n = new Dictionary<string, int>(); if (list == null) return "목록 없음";
            for (int k = 0; k < LastLeft && k < Rest.Length; k++)
            {
                int i = Rest[k]; var d = i < list.Count ? list[i] : null; string s;
                if (!d) s = "없음";
                else
                {
                    s = d.GetType().Name.Replace("scr", "").Replace("Decoration", ""); var v = d as scrVisualDecoration; bool shown = d.GetVisible();
                    if (!shown) s += "/숨김"; if (d.hitbox != 0) s += "/히트박스"; if (v && meshOn(v)) s += "/메시"; if ((object)d.followPlanet != null) s += "/행성"; if (d.stickToFloor) s += "/타일"; if (d.lockRotation) s += "/회전고정"; if (d.lockScale) s += "/크기고정";
                    var p = d.parallax; if (!p) s += "/시차없음"; else { if (clampRef(p)) s += "/화면자리"; if (keepX(p)) s += "/X그대로"; if (keepY(p)) s += "/Y그대로"; } if (slots[i].Deco != TileRest.Address(d)) s += "/처음"; if ((slots[i].Mark & 2) != 0) s += "/거절";
                }
                n.TryGetValue(s, out int c); n[s] = c + 1;
            }
            var all = new List<KeyValuePair<string, int>>(n); all.Sort((a, b) => b.Value - a.Value); string r = "남긴 것 " + LastLeft; foreach (var x in all) r += " | " + x.Key + " " + x.Value; return r;
        }
#endif
    }
}
