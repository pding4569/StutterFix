#if AUTOTEST
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    // (시험용) 장식 이동 효과가 깊이·이미지에 이미 같은 값을 다시 넣는 비율
    internal static class SameCensus
    {
        internal static bool On;
        private static long depth, depthSame, depthOther, sprite, spriteSame, spriteAll, tag0, skip0;
        private static readonly AccessTools.FieldRef<scrVisualDecoration, TextureManager.CustomSprite> spriteRef = AccessTools.FieldRefAccess<scrVisualDecoration, TextureManager.CustomSprite>("_sprite");
        private static readonly AccessTools.FieldRef<scrVisualDecoration, MeshRenderer> meshRef = AccessTools.FieldRefAccess<scrVisualDecoration, MeshRenderer>("meshRenderer");
        private static readonly AccessTools.FieldRef<scrVisualDecoration, bool> smoothRef = AccessTools.FieldRefAccess<scrVisualDecoration, bool>("smoothing");
        internal static void Depth(scrDecoration d, int to)
        {
            if (!On) return; depth++; var v = d as scrVisualDecoration; if ((object)v == null) { depthOther++; return; }
            var s = v.spriteRenderer; var m = meshRef(v); string name = to >= 0 ? "Bg" : "Default"; int layer = to >= 0 ? 9 : 7;
            if (s.sortingOrder == -to && m.sortingOrder == -to && s.gameObject.layer == layer && m.gameObject.layer == layer && s.sortingLayerName == name && m.sortingLayerName == name) depthSame++;
        }
        internal static void Sprite(scrVisualDecoration v, TextureManager.CustomSprite c)
        {
            if (!On) return; sprite++; if (ReferenceEquals(spriteRef(v), c)) spriteSame++;
            var s = c?.sprite; if (s && s.texture.wrapMode == TextureWrapMode.Clamp && v.spriteRenderer.material.IsKeywordEnabled("USE_POINT_SAMPLING") == !smoothRef(v)) spriteAll++;
        }
        private static long check, bad; private static string first = "";
        // 건너뛴 이미지: SetSprite 가 남겼을 상태와 같은가. 깊이: 부른 뒤 값이 게임이 넣는 값과 같은가
        internal static void SpriteCheck(scrVisualDecoration v, TextureManager.CustomSprite c)
        {
            if (!On) return; check++; var r = v.spriteRenderer; var m = r.sharedMaterial;
            string w = !ReferenceEquals(r.sprite, c.sprite) ? "이미지" : c.sprite.texture.wrapMode != TextureWrapMode.Clamp && !ADOBase.controller.disableV15Features ? "감싸기" : m.IsKeywordEnabled("USE_POINT_SAMPLING") != !smoothRef(v) ? "키워드" : !ReferenceEquals(r.material, m) ? "재질" : null;
            if (w != null) { bad++; if (first.Length < 200) first += " [" + w + " " + v.name + "]"; }
        }
        internal static void DepthCheck(scrDecoration d, int to)
        {
            if (!On) return; var v = d as scrVisualDecoration; if ((object)v == null) return; check++; var s = v.spriteRenderer; var m = meshRef(v); string name = to >= 0 ? "Bg" : "Default"; int layer = to >= 0 ? 9 : 7;
            if (s.sortingOrder == -to && m.sortingOrder == -to && s.gameObject.layer == layer && m.gameObject.layer == layer && s.sortingLayerName == name && m.sortingLayerName == name) return;
            bad++; if (first.Length < 200) first += " [깊이 " + v.name + "]";
        }
        internal static string Report(string arg)
        {
            if (arg == "on") { On = true; depth = depthSame = depthOther = sprite = spriteSame = spriteAll = 0; tag0 = TagIndex.AheadBuilt; check = bad = 0; first = ""; skip0 = SameSet.Skipped; }
            else if (arg == "off") On = false;
            return "깊이 " + depth + " 그대로 " + depthSame + " 이미지 아님 " + depthOther + ", 이미지 " + sprite + " 같은 이미지 " + spriteSame + " 재질·감싸기 그대로 " + spriteAll + ", 태그 표 미리 " + (TagIndex.AheadBuilt - tag0) + " 전체 " + TagIndex.Compiled + ", 건너뜀 " + (SameSet.Skipped - skip0) + " 깊이 빠르게 " + SameSet.DepthFast + "/" + SameSet.DepthFull + " 확인 " + check + " 다름 " + bad + first;
        }
    }
}
#endif
