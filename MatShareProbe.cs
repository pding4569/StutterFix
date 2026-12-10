#if AUTOTEST
using System;
using System.Collections.Generic;
using UnityEngine;

namespace StutterFix
{
    // 진단(화면 정확성 아님): 장식·타일 렌더러가 같은 (셰이더, 주 텍스처) 끼리 재질 하나를 쓰게 임시로 바꿔
    // GPU 시간이 재질 전환(SetPass) 수에 얼마나 묶여 있는지 상한을 잰다. off 로 원래 재질을 돌려놓는다.
    internal static class MatShareProbe
    {
        static readonly List<KeyValuePair<Renderer, Material>> saved = new List<KeyValuePair<Renderer, Material>>();
        static readonly Dictionary<string, Material> canon = new Dictionary<string, Material>();
        internal static string Command(string arg)
        {
            arg = (arg ?? "").Trim();
            if (arg == "off")
            {
                int n = 0; foreach (var kv in saved) if (kv.Key) { kv.Key.sharedMaterial = kv.Value; n++; }
                saved.Clear(); canon.Clear(); return "restored " + n;
            }
            if (arg != "on" && arg != "tiles" && arg != "sprites") throw new ArgumentException("matshare on|tiles|sprites|off");
            if (saved.Count > 0) return "already on";
            bool tiles = arg != "sprites", sprites = arg != "tiles";
            int changed = 0, groups = 0, seen = 0;
            foreach (var r in UnityEngine.Object.FindObjectsByType<Renderer>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
            {
                if (!r.enabled || r.sharedMaterials.Length != 1) continue;
                var m = r.sharedMaterial; if (!m || !m.shader) continue;
                bool isTile = r is MeshRenderer && m.shader.name == "ADOFAI/FloorMesh";
                bool isSprite = r is SpriteRenderer;
                if (!(isTile && tiles) && !(isSprite && sprites)) continue;
                seen++;
                var tex = m.HasProperty("_MainTex") ? m.mainTexture : null;
                string key = m.shader.GetInstanceID() + "|" + (tex ? tex.GetInstanceID() : 0) + "|" + m.renderQueue + "|" + string.Join(",", m.shaderKeywords);
                Material c; if (!canon.TryGetValue(key, out c)) { canon[key] = c = m; groups++; }
                if (ReferenceEquals(c, m)) continue;
                saved.Add(new KeyValuePair<Renderer, Material>(r, m)); r.sharedMaterial = c; changed++;
            }
            return "seen=" + seen + " changed=" + changed + " groups=" + groups;
        }
    }
}
#endif
