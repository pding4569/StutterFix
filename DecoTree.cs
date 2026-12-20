#if AUTOTEST
using System;
using System.Globalization;
using System.IO;
using System.Text;
using UnityEngine;

namespace StutterFix
{
    // (시험) 장식 관리자 밑의 나무 전체를 적는다: 순서, 이름, 켜짐, 변환, 컴포넌트, 렌더러 상태. 행성 부분(타일 장식에서는 안 보이는 곳)은 P 로 표시
    internal static class DecoTree
    {
        private static string F(float v) { return v.ToString("R", CultureInfo.InvariantCulture); }
        private static string V(Vector3 v) { return F(v.x) + "," + F(v.y) + "," + F(v.z); }
        internal static string Run(string path, bool floors = false)
        {
            var m = scrDecorationManager.instance.transform; int n = 0, lines = 0; var fl = scrLevelMaker.instance.listFloors;
            using (var w = new StreamWriter(path, false, new UTF8Encoding(false)))
                for (int i = 0; i < (floors ? fl.Count : m.childCount); i++)
                {
                    var t = floors ? fl[i].transform : m.GetChild(i); n++; var o = t.GetComponent<scrObjectDecoration>(); bool floor = o != null && o.objectType == ObjectDecorationType.Floor;
                    foreach (var x in t.GetComponentsInChildren<Transform>(true))
                    {
                        bool p = floor && (x.IsChildOf(o.planetObject.transform) || x.IsChildOf(o.bubbleObject.transform)); var sb = new StringBuilder(p ? "P " : "  "); sb.Append(i).Append(' '); if (floors && x == t) sb.Append(t.parent != null ? t.parent.name : "없음").Append(t.GetSiblingIndex()).Append(' ').Append(fl[i].entryangle.ToString("R")).Append(' ').Append(fl[i].exitangle.ToString("R")).Append(V(t.position)).Append(' ');
                        string at = ""; for (var y = x; y != t; y = y.parent) at = "/" + y.name + "#" + y.GetSiblingIndex() + at;
                        sb.Append(x == t ? x.name : at).Append(" | ").Append(x.gameObject.activeSelf ? 1 : 0).Append(x.gameObject.activeInHierarchy ? 1 : 0).Append(" L").Append(x.gameObject.layer).Append(" | ").Append(V(x.localPosition)).Append(" ").Append(V(x.localEulerAngles)).Append(" ").Append(V(x.localScale)).Append(" |");
                        foreach (var c in x.GetComponents<Component>())
                        {
                            if (c == null) { sb.Append(" ?"); continue; }
                            sb.Append(' ').Append(c.GetType().Name); var b = c as Behaviour; if (b != null) sb.Append(b.enabled ? "+" : "-"); var l = c as Collider2D; if (l != null) sb.Append(V(l.offset));
                            var r = c as Renderer; if (r != null) { sb.Append(r.enabled ? "+" : "-").Append(r.sortingLayerID).Append(':').Append(r.sortingOrder).Append(' ').Append(r.sharedMaterial != null ? r.sharedMaterial.shader.name : "-"); var s = r as SpriteRenderer; if (s != null) sb.Append(' ').Append(s.sprite != null ? s.sprite.name : "-").Append(s.color).Append(s.size); }
                            var f = c as scrFloor; if (f != null) sb.Append(V(f.startPos)).Append(V(f.startRot)).Append(V(f.tweenRot)).Append(f.opacity).Append(f.floorIcon).Append(f.floorRenderer != null ? f.floorRenderer.color.ToString() : "-");
                            var ps = c as ParticleSystem; if (ps != null) sb.Append(ps.isPlaying ? 1 : 0).Append(ps.main.maxParticles);
                        }
                        w.WriteLine(sb); lines++;
                    }
                }
            return "장식 " + n + " 줄 " + lines;
        }
        // 타일 장식 몇 개의 종류를 행성으로 바꾼다(편집기에서 종류를 바꾼 것처럼 이벤트를 고치고 다시 설정)
        internal static string ToPlanet(int count)
        {
            int n = 0; var all = scrDecorationManager.instance.allDecorations;
            foreach (var d in all)
            {
                var o = d as scrObjectDecoration; if (o == null || o.objectType != ObjectDecorationType.Floor) continue;
                bool was = DecoTrim.IsTrimmed(o); o.sourceLevelEvent["objectType"] = n % 2 == 0 ? ObjectDecorationType.Planet : ObjectDecorationType.PlayerBubble; bool loaded; o.Setup(o.sourceLevelEvent, out loaded);
                if (DecoTrim.IsTrimmed(o)) return "채워지지 않음 " + n + " (비움 " + was + ")"; if (++n >= count) break;
            }
            return "행성으로 바꿈 " + n + " 채움 " + DecoTrim.Filled;
        }
    }
}
#endif
