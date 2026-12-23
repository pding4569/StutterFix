using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    // 장식 이동 효과가 이미 같은 이미지를 다시 넣는 것을 건너뛰고, 깊이를 바꿀 때 그대로인 층·레이어는 다시 넣지 않는다.
    // DD 277~293초: 이미지 바꾸기 72,220번 중 98.4%가 이미 그 이미지였다. 그래도 게임은 재질을 얻어 키워드를 켜고 끄고 텍스처 감싸기를 다시 넣는다.
    // 같은 이미지일 때 SetSprite(customSprite) 가 하는 일은 그 둘뿐이다. 재질이 지난번 그대로이고(키워드는 부드럽게 값으로만 정해진다) 감싸기가 이미 Clamp 면 할 일이 없다.
    // 맡지 않는 것: 혼합 모드 장식(재질을 따로 만든다), 미뤄 둔 이미지가 있는 장식, 빈 이미지.
    internal static class SameSet
    {
        internal static bool Enabled = true;
        internal static long Skipped, Ran;
        // 재질 번호 -> SetSprite 가 넣은 부드럽게 값. 키워드는 재질의 것이고, 재질 번호는 게임을 끌 때까지 다시 쓰이지 않는다.
        private static readonly Dictionary<int, bool> smoothOf = new Dictionary<int, bool>();
        private static readonly AccessTools.FieldRef<scrVisualDecoration, TextureManager.CustomSprite> spriteRef = AccessTools.FieldRefAccess<scrVisualDecoration, TextureManager.CustomSprite>("_sprite");
        private static readonly AccessTools.FieldRef<scrVisualDecoration, bool> smoothRef = AccessTools.FieldRefAccess<scrVisualDecoration, bool>("smoothing");
        private static readonly AccessTools.FieldRef<scrVisualDecoration, DecorationBlendMode> blendRef = AccessTools.FieldRefAccess<scrVisualDecoration, DecorationBlendMode>("blendMode");

        // true: SetSprite 를 불러도 달라질 것이 없다
        internal static bool Sprite(scrVisualDecoration v, TextureManager.CustomSprite to)
        {
            if (!Enabled || (object)to == null || !ReferenceEquals(spriteRef(v), to) || blendRef(v) != DecorationBlendMode.None || !EngineRead.MoreOk) return false;
            if (LazySprite.Count > 0 && LazySprite.Has(v)) return false;
            long r = EngineRead.Ptr(v.spriteRenderer), t = EngineRead.Ptr(to.texture); if (r == 0 || t == 0) return false;
            bool smooth; if (!smoothOf.TryGetValue(EngineRead.MaterialId(r), out smooth) || smooth != smoothRef(v)) return false;
            if (!EngineRead.WrapClamp(t) && !ADOBase.controller.disableV15Features) return false;   // 옛 방식 맵에서는 게임이 감싸기를 건드리지 않는다
            Skipped++;
            return true;
        }
        // SetSprite 를 끝까지 부른 뒤
        internal static void Done(scrVisualDecoration v, TextureManager.CustomSprite to)
        {
            if (!Enabled || !EngineRead.MoreOk) return; Ran++;
            long r = EngineRead.Ptr(v.spriteRenderer); int id = r == 0 ? 0 : EngineRead.MaterialId(r); if (id == 0) return;
            if ((object)to == null || !to.sprite || !ReferenceEquals(spriteRef(v), to) || blendRef(v) != DecorationBlendMode.None) { smoothOf.Remove(id); return; }
            smoothOf[id] = smoothRef(v);
        }
        internal static void Forget() { smoothOf.Clear(); }

        // 깊이 바꾸기: 층(Bg/Default)과 레이어(9/7)가 이미 맞으면 그리는 순서만 넣는다. false 면 원래 코드가 돈다.
        // DD 277~293초 81,089번 중 층이 바뀐 것은 거의 없다. 원래 코드는 이름으로 층을 찾아 네 번 넣고 레이어도 두 번 넣는다.
        internal static long DepthFast, DepthFull;
        private static int rawBack = int.MinValue, rawFront = int.MinValue;   // 층 이름 -> 엔진 안의 층 순번 (원래 코드가 넣은 뒤 읽어 둔다)
        public static bool Depth(scrVisualDecoration v, int depth)
        {
            if (!Enabled || v.syncFloorDepth || !EngineRead.MoreOk) return false;
            var s = v.spriteRenderer; var m = v.meshRenderer; long a = EngineRead.Ptr(s), b = EngineRead.Ptr(m), g = EngineRead.Ptr(v.meshRendererObj);
            if (a == 0 || b == 0 || g == 0) return false;
            bool back = depth >= 0; int raw = back ? rawBack : rawFront, layer = back ? 9 : 7;
            if (raw == int.MinValue || EngineRead.SortLayerRaw(a) != raw || EngineRead.SortLayerRaw(b) != raw || EngineRead.LayerOf(EngineRead.GameObjectOf(a)) != layer || EngineRead.LayerOf(g) != layer) { DepthFull++; return false; }
            DepthFast++;
            s.sortingOrder = -depth; m.sortingOrder = -depth;
            return true;
        }

        internal static void Install(Harmony h)
        {
            try
            {
                var m = AccessTools.Method(typeof(scrVisualDecoration), "SetDepth", new[] { typeof(int) });
                if (m != null) h.Patch(m, transpiler: new HarmonyMethod(typeof(SameSet), nameof(DepthTranspiler)));
                Lg.I("[같은 값] 깊이: 층 " + names + "곳, 레이어 " + layers + "곳");
            }
            catch (Exception ex) { Lg.I("[같은 값] 깊이는 원래대로: " + ex.Message); }
        }
        private static int names, layers;
        public static IEnumerable<CodeInstruction> DepthTranspiler(IEnumerable<CodeInstruction> code, ILGenerator il)
        {
            var name = AccessTools.PropertySetter(typeof(Renderer), "sortingLayerName"); var layer = AccessTools.PropertySetter(typeof(GameObject), "layer"); names = layers = 0;
            var list = new List<CodeInstruction>(code); var go = il.DefineLabel(); SetupCfpFix.Labels(list[0]).Add(go);
            yield return new CodeInstruction(OpCodes.Ldarg_0); yield return new CodeInstruction(OpCodes.Ldarg_1);
            yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(SameSet), nameof(Depth)));
            yield return new CodeInstruction(OpCodes.Brfalse, go); yield return new CodeInstruction(OpCodes.Ret);
            foreach (var i in list)
            {
                if (i.operand is MethodInfo mi)
                {
                    if (mi == name) { i.opcode = OpCodes.Call; i.operand = AccessTools.Method(typeof(SameSet), nameof(LayerName)); names++; }
                    else if (mi == layer) { i.opcode = OpCodes.Call; i.operand = AccessTools.Method(typeof(SameSet), nameof(Layer)); layers++; }
                }
                yield return i;
            }
        }
        public static void LayerName(Renderer r, string to)
        {
            r.sortingLayerName = to;
            if ((rawBack == int.MinValue || rawFront == int.MinValue) && EngineRead.MoreOk && (to == "Bg" || to == "Default"))
            {
                int raw = EngineRead.SortLayerRaw(EngineRead.Ptr(r)); if (r.sortingLayerName != to) return;
                if (to == "Bg") rawBack = raw; else rawFront = raw;
            }
        }
        public static void Layer(GameObject g, int to) { if (!Enabled || g.layer != to) g.layer = to; }
    }
}
