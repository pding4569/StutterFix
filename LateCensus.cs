#if DEV || AUTOTEST
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    // 진단: 원래 LogicUpdate 로 가는 장식이 프레임마다 정말로 바뀌는가 (종류별 수, 결과가 지난 프레임과 같은 수, 시간). `latecensus on|off|상태`
    internal static class LateCensus
    {
        internal static bool On;
        private struct In { internal Vector2 pos, scale, off, tex, mult; internal float rot, start, sm; internal int frame; }
        private static readonly Dictionary<scrDecoration, In> last = new Dictionary<scrDecoration, In>();
        private static readonly string[] names = { "이미지", "글자", "오브젝트", "파티클", "기타" };
        private const int M = 13;   // 수, 보임, 결과같음, 입력같음, 시차0, 화면크기고정, 화면회전고정, 타일붙음, 행성따라감, 화면고정, 히트박스, 시간, 보임결과같음
        private static readonly long[,] sum = new long[5, M];
        private static readonly long[,] why = new long[5, 8];
        private static int frames, frameNo = -1;
        private static Vector3 p0, s0; private static Quaternion r0; private static int kind; private static bool vis, sameIn; private static long t0; private static Vector3 camLast; private static int camFrame = -1; private static bool camSame;
        private static readonly AccessTools.FieldRef<scrParallax, bool> clampRef = AccessTools.FieldRefAccess<scrParallax, bool>("clampToScreen");
        internal static void Before(scrDecoration d, int reason)
        {
            int fc = Time.frameCount; if (fc != frameNo) { frameNo = fc; frames++; var c = ADOBase.controller.camy.transform.position; camSame = c == camLast; camLast = c; }
            kind = d is scrTextDecoration ? 1 : d is scrVisualDecoration ? 0 : d is scrObjectDecoration ? 2 : d is scrParticleDecoration ? 3 : 4; vis = d.GetVisible(); why[kind, reason & 7]++;
            var p = d.parallax; var n = new In { pos = d.pivotPosVec, scale = d.scaleVec, off = d.parallaxOffset, tex = d.textureScaleMultiplier, mult = new Vector2(p.multiplier_x, p.multiplier_y), rot = d.rotAngle, start = d.startRot, sm = d.scaleMultiplier, frame = fc };
            bool zero = n.mult.x == 0f && n.mult.y == 0f && !clampRef(p);
            sameIn = last.TryGetValue(d, out var o) && o.frame == fc - 1 && o.pos == n.pos && o.scale == n.scale && o.off == n.off && o.tex == n.tex && o.mult == n.mult && o.rot == n.rot && o.start == n.start && o.sm == n.sm && (zero || camSame) && !d.stickToFloor && (object)d.followPlanet == null && !d.lockRotation && !d.lockScale;
            last[d] = n; sum[kind, 0]++; if (vis) sum[kind, 1]++; if (sameIn && vis) sum[kind, 3]++; if (vis) { if (zero) sum[kind, 4]++; if (d.lockScale) sum[kind, 5]++; if (d.lockRotation) sum[kind, 6]++; if (d.stickToFloor) sum[kind, 7]++; if ((object)d.followPlanet != null) sum[kind, 8]++; if (clampRef(p)) sum[kind, 9]++; if (d.useHitbox) sum[kind, 10]++; }
            var t = d.pivotTrans; p0 = t.position; r0 = t.rotation; s0 = t.localScale; t0 = Stopwatch.GetTimestamp();
        }
        internal static void After(scrDecoration d)
        {
            sum[kind, 11] += Stopwatch.GetTimestamp() - t0; var t = d.pivotTrans; var p = t.position; var r = t.rotation; var s = t.localScale;
            bool same = p.x == p0.x && p.y == p0.y && p.z == p0.z && r.x == r0.x && r.y == r0.y && r.z == r0.z && r.w == r0.w && s.x == s0.x && s.y == s0.y && s.z == s0.z; if (same) sum[kind, 2]++; if (same && vis) sum[kind, 12]++;
        }
        internal static string Command(string a)
        {
            if (a == "on") { System.Array.Clear(sum, 0, sum.Length); System.Array.Clear(why, 0, why.Length); last.Clear(); frames = 0; On = true; return "켬"; }
            if (a == "off") On = false;
            var b = new StringBuilder("프레임 " + frames); double f = System.Math.Max(1, frames);
            for (int k = 0; k < 5; k++)
            {
                if (sum[k, 0] == 0) continue; b.Append("\n    ").Append(names[k]); string[] h = { "수", "보임", "결과같음", "입력같음(보임)", "시차0", "크기고정", "회전고정", "타일붙음", "행성따라감", "화면고정", "히트박스", "us", "보임+결과같음" };
                for (int m = 0; m < M; m++) b.Append(' ').Append(h[m]).Append(' ').Append((m == 11 ? sum[k, m] * 1e6 / Stopwatch.Frequency / f : sum[k, m] / f).ToString("F1"));
                b.Append(" | 이유(형식/마스크·메시/숨김/고정/시차/부모/거부)"); for (int m = 1; m < 8; m++) b.Append(' ').Append((why[k, m] / f).ToString("F1"));
            }
            return b.ToString();
        }
    }
}
#endif
