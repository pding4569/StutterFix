using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    // 곡 끝 포털(scrPortalParticles)이 매 프레임 같은 값을 다시 쓰는 것을 건너뛴다 (2026-12-28).
    // 원래 Refresh 는 LateUpdate 마다 아이콘을 켰다가 곧바로 speedTrial 값으로 다시 끄고(장면 목록에 넣었다 뺌), 파티클 색과 그림 세 장의 색을 다시 쓴다.
    // 모든 맵의 모든 구간에서 프레임당 5~15us(편집기 재생 88곳 평균 가벼운 구간 6.6us).
    // 원래 함수가 끝났을 때의 상태를 똑같이 계산해, 지금 상태가 이미 전부 그 값이면(비트까지) 부르지 않는다. 하나라도 다르면 원래 함수가 그대로 한다.
    internal static class PortalLean
    {
        internal static bool Enabled = true; internal static long Ran, Skipped;
        private static Func<object, FloorRenderer> floorOf; private static bool ok;
        // 원래 함수가 마지막으로 돈 뒤의 입력(색·투명도·크기)과 파티클에 쓴 색. 그림 세 장의 색과 켜짐은 게임 전체에서 이 함수만 쓰므로(새 코스모스 입구 화면은 곡이 아니다) 입력이 같으면 결과도 같다.
        // 화면 밖 포털이라 그 값들을 읽는 것만으로 메모리를 기다린다(읽기만 5us). 그래서 보통은 입력만 보고, 64번에 한 번은 결과까지 전부 견준다.
        private sealed class Tint { public scrPortalParticles Who; public Color Start; public Transform Tile; public FloorRenderer Floor; public float A, X; public bool Speed, Full; public int Age; }
        private static readonly List<Tint> tints = new List<Tint>();

        internal static void Hook(Harmony harmony)
        {
            ok = false; tints.Clear();
            try
            {
                var m = AccessTools.DeclaredMethod(typeof(scrPortalParticles), "Refresh"); var f = AccessTools.DeclaredField(typeof(scrPortalParticles), "floor");
                if (m == null || f == null || f.FieldType != typeof(FloorRenderer)) throw new MissingMemberException("Refresh/floor");
                var read = RawField.Ref<FloorRenderer>(f); floorOf = o => read(o);
                harmony.Hook(m, prefix: new HarmonyMethod(typeof(PortalLean), nameof(Before)), postfix: new HarmonyMethod(typeof(PortalLean), nameof(After))); ok = true;
            }
            catch (Exception e) { Lg.I("[포털] 원래대로: " + e.Message); }
        }
        internal static void Clear() { tints.Clear(); }
        internal static string State() { return "켬 " + Enabled + " 걸림 " + ok + " 부름 " + Ran + " 건너뜀 " + Skipped + " 적은 것 " + tints.Count; }

        private static bool Before(scrPortalParticles __instance, out bool __state)
        {
            __state = false; if (!Enabled || !ok || !Hitch.Playing) return true;
            bool same; try { same = Same(__instance); } catch { same = false; }
#if DEV || AUTOTEST
            if (Verify) { __state = true; planned = same || Bend; if (Bend) __instance.cap.color = __instance.cap.color.WithAlpha(0.25f); if (planned) Snap(__instance, 0); return true; }
#endif
            if (same) { Skipped++; return false; }
            __state = true; Ran++; return true;
        }
        private static void After(scrPortalParticles __instance, bool __state)
        {
            if (!__state) return;
#if DEV || AUTOTEST
            if (Verify && planned) { Snap(__instance, 1); Compare(); }
#endif
            var t = Find(__instance); if (t == null) { if (tints.Count >= 32) tints.Clear(); tints.Add(t = new Tint { Who = __instance }); }
            t.Start = ColorOf(__instance); t.Full = false;
        }
        private static Tint Find(scrPortalParticles p) { for (int i = 0; i < tints.Count; i++) if (ReferenceEquals(tints[i].Who, p)) return tints[i]; return null; }
        private static Color ColorOf(scrPortalParticles p) { return p.speedTrial ? ADOBase.gc.speedPortalColor : p.color; }
        private static bool Eq(Color a, Color b) { return a.r.Equals(b.r) && a.g.Equals(b.g) && a.b.Equals(b.b) && a.a.Equals(b.a); }

        private static bool Same(scrPortalParticles p)
        {
            var floor = floorOf(p); if (floor == null || p.disabled) return false;
            var t = Find(p); if (t == null) return false; var c = ColorOf(p); if (!Eq(t.Start, c)) return false;
            if (!ReferenceEquals(t.Floor, floor)) { t.Floor = floor; t.Tile = floor.transform; t.Full = false; }
            var m = floor.material; int key = scrFloor.ShaderProperty_Alpha; float a = !m.HasProperty(key) ? floor.color.a : m.GetFloat(key), x = t.Tile.localScale.x;
            if (t.Full && (++t.Age & 63) != 0 && t.A.Equals(a) && t.X.Equals(x) && t.Speed == p.speedTrial) return a < 1f || x < 1f ? !p.ps.isEmitting : !(a == 1f && x == 1f) || !p.ps.isStopped;
            t.Full = false; if (!Whole(p, c, a, x)) return false; t.A = a; t.X = x; t.Speed = p.speedTrial; return t.Full = true;
        }
        private static bool Whole(scrPortalParticles p, Color c, float a, float x)
        {
            if (!Eq(p.icon.color, c.WithAlpha(a * 0.45f)) || !Eq(p.glowSprite.color, c.WithAlpha(a * c.a)) || !p.cap.color.a.Equals(a)) return false;
            if (TileCull.GetEnabled(p.icon) != p.speedTrial || !TileCull.GetEnabled(p.glowSprite) || !TileCull.GetEnabled(p.cap) || TileCull.GetEnabled(p.disabledCap) || !p.ps.gameObject.activeSelf) return false;
            if (a < 1f || x < 1f) return !p.ps.isEmitting;
            return !(a == 1f && x == 1f) || !p.ps.isStopped;
        }

#if DEV || AUTOTEST
        internal static bool Verify, Bend; internal static long Checked, Wrong; private static bool planned; private static readonly string[] snap = new string[2];
        private static string C(Color c) { return c.r.ToString("R") + "," + c.g.ToString("R") + "," + c.b.ToString("R") + "," + c.a.ToString("R"); }
        private static void Snap(scrPortalParticles p, int at)
        {
            snap[at] = TileCull.GetEnabled(p.icon) + "|" + TileCull.GetEnabled(p.glowSprite) + "|" + TileCull.GetEnabled(p.cap) + "|" + TileCull.GetEnabled(p.disabledCap) + "|" + p.icon.enabled + p.glowSprite.enabled + p.cap.enabled + p.disabledCap.enabled
                + "|" + C(p.icon.color) + "|" + C(p.glowSprite.color) + "|" + C(p.cap.color) + "|" + C(p.disabledCap.color) + "|" + C(p.ps.main.startColor.color) + "|" + p.ps.main.startColor.mode + "|" + p.ps.isEmitting + p.ps.isStopped + p.ps.isPlaying + "|" + p.ps.gameObject.activeSelf + "|" + p.ps.particleCount;
        }
        private static void Compare() { Checked++; if (snap[0] != snap[1]) { if (Wrong++ < 3) Lg.I("[포털] 다름: " + snap[0] + " -> " + snap[1]); } }
        internal static string VerifyState() { return "대조 " + Checked + " 다름 " + Wrong; }
#endif
    }
}
