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
        [StructLayout(LayoutKind.Sequential)] private struct Slot { internal long Deco; internal int Mark, Angle; internal float X, Y, Z, W; }
        [StructLayout(LayoutKind.Sequential)] private struct Frame { internal long Type, Camera, Parent; internal int ParentIndex, Detached, Mark, Mask; internal float X, Y; internal int Done, Owned; }
        internal static bool Enabled = true;
        private static Slot[] slots = Array.Empty<Slot>(); internal static int[] Rest = Array.Empty<int>(); private static int[] at; private static int state, mark; private static long type;   // state: 0 모름, 1 됨, -1 안 됨
        internal static long Frames, Done, Left; internal static string Why = "";

        private static bool Learn()
        {
            state = -1;
            try
            {
                if (sizeof(Slot) != 32 || sizeof(Frame) != 56) throw new InvalidOperationException("자료 크기");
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
                    f(p, "dontAlterY", b), f(p, "startPosition", two), f(p, "posCamAtStart", typeof(Vector3)), f(p, "multiplier_x", n), f(p, "multiplier_y", n), f(p, "endPosition", two) };
                var deco = new List<int> { 0 }; deco.AddRange(o.GetRange(1, 18)); var par = o.GetRange(19, 13); par.Add(o[27] + 7); par.Add(o[28] + 11); par.Add(o[31] + 7); TightLate.Thin(deco); TightLate.Thin(par);
                o.Add(deco.Count); o.Add(par.Count); o.AddRange(deco); o.AddRange(par); at = o.ToArray(); state = 1; Lg.I("[장식 한 번에] 준비됨"); return true;
            }
            catch (Exception x) { Why = x.Message; Lg.I("[장식 한 번에] 안 함: " + x.Message); return false; }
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
            int left; fixed (Slot* s = slots) fixed (int* o = at) fixed (int* r = Rest) left = sf_late_decos((long*)(TileRest.Address(items(list)) + 0x20), s, count, o, &f, r);
            if (left < 0) return -1; Frames++; Done += f.Done; Left += left; Handled = f.Done + f.Owned; return left;
        }
        internal static int Handled;
        private static readonly AccessTools.FieldRef<List<scrDecoration>, scrDecoration[]> items = AccessTools.FieldRefAccess<List<scrDecoration>, scrDecoration[]>("_items");
        // 이 자리에 지금 어떤 장식이 있는지: 다음 프레임부터 네이티브가 알아본다. own: GPU 가 맡음, skip: 네이티브가 손대면 안 됨
        internal static void Note(int i, scrDecoration d, bool own, bool skip) { ref var s = ref slots[i]; s.Deco = TileRest.Address(d); s.Mark = mark | (own ? 1 : 0) | (skip ? 2 : 0); }
        internal static void Forget() { for (int i = 0; i < slots.Length; i++) slots[i].Deco = 0; }
        internal static string State() { return "한 번에 " + (Enabled ? "켬" : "끔") + " " + state + Why + (Frames > 0 ? FormattableString.Invariant($" 프레임당 {(double)Done / Frames:F0}개, 남김 {(double)Left / Frames:F1}개") : ""); }
#if DEV || AUTOTEST
        internal static bool Ours(int i, scrDecoration d) { return i < slots.Length && slots[i].Deco == TileRest.Address(d) && (slots[i].Mark & 3) == 0 && (slots[i].Mark & ~3) == mark; }
        internal static void Reset() { Frames = Done = Left = 0; }
#endif
    }
}
