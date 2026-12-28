using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    // 안 보이는 타일 그리기 빼기.
    //
    // 2026-12-22 측정(그리기를 하나씩 빈 바탕에 따로 그려 셈): Lost 130초 그리기 712개 중 577개, HELLO 50초 588개 중 258개, 7777 120초 335개 중 191개가
    // 화면에 아무것도 남기지 않는 타일(투명도 0)과 꺼진 발광(topGlow, 알파 0)이었다. 엔진은 투명해도 그리기 준비를 다 한다(그리기 하나 메인 약 3us).
    //
    // 그려도 화면이 같다는 근거: ADOFAI/FloorMesh 의 두 갈래 모두 마지막에 색 전체를 _Alpha 로 곱하고(DXBC 확인), Sprites/Default 는 색 알파로 곱한다.
    //   섞기는 One, OneMinusSrcAlpha 라 (0,0,0,0) 은 바탕을 그대로 둔다. 깊이·스텐실도 쓰지 않는다.
    //
    // 방법: 지금 화면에 있는 타일(OnBecameVisible 을 받은 것)만 목록에 두고, 카메라 검사 직전에
    //   타일: 재질 _Alpha 가 정확히 0 이면 forceRenderingOff. _Alpha 를 쓰는 곳은 scrFloor.LateUpdate 한 곳뿐이고 그 바로 뒤 알림(ObjFloorBatch.AlphaSet)을 받아 같은 프레임에 되돌린다.
    //   발광: 색 알파가 정확히 0 이면 forceRenderingOff. 색을 쓰는 곳이 많아 숨긴 발광은 매 프레임 색을 확인해 같은 프레임에 되돌린다.
    // 게임이 보는 것: 타일(scrFloor.OnBecameVisible/Invisible)과 발광(ToggleVisible, 타일 스크립트를 켜고 끔)마다 "게임이 알고 있는 보임"(TV, GV)을 따로 들고 있다.
    //   우리가 숨기거나 되돌려서 생긴 유니티 알림은 막고(막지 않으면 타일 스크립트가 꺼져 투명도 변화를 놓친다), 숨긴 채 화면을 나갔는지는
    //   경계 상자로 직접 확인해(8프레임에 한 번씩 돌아가며) 원래 함수를 부른다.
    // 일시정지면 전부 다시 보이고, 곡이 끝나거나 장면이 다시 놓이면 전부 원래대로 돌리고 잊는다.
    internal static class TileGhost
    {
        internal static bool Enabled;
        internal static int TilesHidden, GlowsHidden, TilesMax, GlowsMax; internal static long Shows, Leaves, Blocked;
        private sealed class E
        {
            internal scrFloor F; internal Renderer R; internal Material M; internal SpriteRenderer G; internal ToggleVisible T;
            internal bool TV, GV;           // 게임이 알고 있는 보임
            internal bool Tile, Glow;       // 지금 우리가 숨김
            internal int PendT, PendG;      // 되돌린 프레임: 유니티의 "보임" 알림이 한 번 더 온다(0 = 없음)
            internal bool Dirty, TileOk, GlowOk; internal int I, N;   // I: live 의 자리, N: dim 의 자리
        }
        private static readonly Dictionary<scrFloor, E> map = new Dictionary<scrFloor, E>(FfxReuse.RefEq<scrFloor>.I);
        private static readonly List<E> live = new List<E>(), dirty = new List<E>(), dim = new List<E>();   // dim: 지금 숨긴 발광
        private static readonly Dictionary<Material, bool> spriteDefault = new Dictionary<Material, bool>(FfxReuse.RefEq<Material>.I);
        private static Harmony harmony; private static bool active, ourCall, failed, held; internal static bool Lean = true; private static int sweep, lastFrame = -1, playFrames, scanAt = -1, scanDeco = -1;
        private static Action<scrFloor> tileGone; private static Action<ToggleVisible> glowGone; private static int idAlpha;

        internal static void SetEnabled(bool on)
        {
            if (on == Enabled) return;
            if (on) { if (failed || !Install()) return; Enabled = true; Camera.onPreCull += PreCull; }
            else { Enabled = false; Camera.onPreCull -= PreCull; ReleaseAll(); }
        }
        internal static void Shutdown()
        {
            if (Enabled) { Enabled = false; Camera.onPreCull -= PreCull; }
            ReleaseAll(); try { harmony?.Unhook("StutterFix.tileghost"); } catch { }
            harmony = null; spriteDefault.Clear();
        }
        private static bool Install()
        {
            if (harmony != null) return true;
            try
            {
                ObjFloorBatch.EnsureTouch();
                if (!ObjFloorBatch.AlphaHooked) throw new InvalidOperationException("_Alpha 쓰기 알림 없음");
                var vis = AccessTools.Method(typeof(scrFloor), "OnBecameVisible"); var invis = AccessTools.Method(typeof(scrFloor), "OnBecameInvisible");
                var gvis = AccessTools.Method(typeof(ToggleVisible), "OnBecameVisible"); var ginvis = AccessTools.Method(typeof(ToggleVisible), "OnBecameInvisible");
                var reset = AccessTools.Method(typeof(scnGame), "ResetScene");
                if (vis == null || invis == null || gvis == null || ginvis == null || reset == null) throw new MissingMethodException("보임 알림 함수");
                tileGone = (Action<scrFloor>)Delegate.CreateDelegate(typeof(Action<scrFloor>), invis); glowGone = (Action<ToggleVisible>)Delegate.CreateDelegate(typeof(Action<ToggleVisible>), ginvis);
                harmony = new Harmony("StutterFix.tileghost");
                harmony.Hook(vis, prefix: new HarmonyMethod(typeof(TileGhost), nameof(Visible)) { priority = Priority.First });
                harmony.Hook(invis, prefix: new HarmonyMethod(typeof(TileGhost), nameof(Invisible)) { priority = Priority.First });
                harmony.Hook(gvis, prefix: new HarmonyMethod(typeof(TileGhost), nameof(GlowVisible)) { priority = Priority.First });
                harmony.Hook(ginvis, prefix: new HarmonyMethod(typeof(TileGhost), nameof(GlowInvisible)) { priority = Priority.First });
                harmony.Hook(reset, prefix: new HarmonyMethod(typeof(TileGhost), nameof(BeforeReset)) { priority = Priority.First });
                idAlpha = Shader.PropertyToID("_Alpha");
                return true;
            }
            catch (Exception e) { failed = true; Lg.I("[안 보이는 타일] 설치 안 함: " + e.Message); try { harmony?.Unhook("StutterFix.tileghost"); } catch { } harmony = null; return false; }
        }

        // ---------- 유니티 알림 ----------
        public static bool Visible(scrFloor __instance)
        {
            if (!active || ourCall) return true;
            var e = Get(__instance); if (e == null) return true;
            if (e.Tile || e.PendT != 0) { e.PendT = 0; Blocked++; return false; }
            e.TV = true; Mark(e); return true;
        }
        public static bool Invisible(scrFloor __instance)
        {
            E e; if (!active || ourCall || !map.TryGetValue(__instance, out e)) return true;
            if (e.Tile || e.PendT != 0) { Blocked++; return false; }
            e.TV = false; bool stay = (e.Glow || e.PendG != 0) && e.GV;   // 원래 함수는 발광이 보이면 아무것도 하지 않는다(숨긴 발광은 isVisible 이 거짓이라 여기서 대신)
            Drop(e); return !stay;
        }
        public static bool GlowVisible(ToggleVisible __instance)
        {
            var f = __instance.scriptToToggle as scrFloor; if (!active || ourCall || (object)f == null) return true;
            var e = Get(f); if (e == null || !ReferenceEquals(e.T, __instance)) return true;
            if (e.Glow || e.PendG != 0) { e.PendG = 0; Blocked++; return false; }
            e.GV = true; return true;
        }
        public static bool GlowInvisible(ToggleVisible __instance)
        {
            var f = __instance.scriptToToggle as scrFloor; E e; if (!active || ourCall || (object)f == null || !map.TryGetValue(f, out e) || !ReferenceEquals(e.T, __instance)) return true;
            if (e.Glow || e.PendG != 0) { Blocked++; return false; }
            e.GV = false; Drop(e); return true;
        }
        public static void BeforeReset() { ReleaseAll(); }
        // scrFloor.LateUpdate 가 재질 _Alpha 를 쓴 직후 (ObjFloorBatch.AlphaSet 에서)
        internal static void AlphaSet(scrFloor f) { E e; if (active && map.TryGetValue(f, out e)) Mark(e); }
        // 타일 장식 묶기가 이 타일을 가져가기 직전
        internal static void Forget(scrFloor f) { E e; if ((object)f != null && map.TryGetValue(f, out e)) Remove(e); }

        // ---------- 목록 ----------
        private static void Mark(E e) { if (!e.Dirty) { e.Dirty = true; dirty.Add(e); } }
        private static E Get(scrFloor f)
        {
            E e; if (map.TryGetValue(f, out e)) return e;
            if (ObjFloorBatch.Owns(f)) return null;
            var fr = f.floorRenderer as FloorMeshRenderer; if (!fr) return null;
            var r = fr.renderer; var m = fr.material; if (!r || !m || r.forceRenderingOff) return null;
            e = new E { F = f, R = r, M = m, G = f.topGlow, I = live.Count, TileOk = m.shader.name == "ADOFAI/FloorMesh", TV = r.isVisible };
            if (e.G && !e.G.forceRenderingOff)
            {
                e.T = e.G.GetComponent<ToggleVisible>(); e.GV = e.G.isVisible;
                var gm = e.G.sharedMaterial; bool ok; if (gm) { if (!spriteDefault.TryGetValue(gm, out ok)) spriteDefault[gm] = ok = gm.shader.name == "Sprites/Default"; e.GlowOk = ok && e.T && ReferenceEquals(e.T.scriptToToggle, f); }
            }
            map[f] = e; live.Add(e); Mark(e); return e;
        }
        private static void Drop(E e) { if (!e.TV && !e.GV && !e.Tile && !e.Glow && e.PendT == 0 && e.PendG == 0) Remove(e); }
        private static void Remove(E e)
        {
            if (e.I < 0) return;
            Tile(e, false); Glow(e, false); map.Remove(e.F);
            int last = live.Count - 1; if (e.I < last) { live[e.I] = live[last]; live[e.I].I = e.I; } live.RemoveAt(last); e.I = -1;
        }
        private static void Tile(E e, bool hide)
        {
            if (e.Tile == hide) return; e.Tile = hide; TilesHidden += hide ? 1 : -1;
            if (hide) { e.PendT = 0; if (TilesHidden > TilesMax) TilesMax = TilesHidden; } else { e.PendT = Time.frameCount; Shows++; }
            if (e.R) e.R.forceRenderingOff = hide;
        }
        private static void Glow(E e, bool hide)
        {
            if (e.Glow == hide) return; e.Glow = hide; GlowsHidden += hide ? 1 : -1;
            if (hide) { e.N = dim.Count; dim.Add(e); } else { int z = dim.Count - 1; if (e.N < z) { dim[e.N] = dim[z]; dim[e.N].N = e.N; } dim.RemoveAt(z); }
            if (hide) { e.PendG = 0; if (GlowsHidden > GlowsMax) GlowsMax = GlowsHidden; } else { e.PendG = Time.frameCount; Shows++; }
            if (e.G) e.G.forceRenderingOff = hide;
        }
        private static bool TileZero(E e) { return e.TileOk && ReferenceEquals(e.F.floorRenderer.material, e.M) && e.M.GetFloat(idAlpha) == 0f; }
        private static bool Seen(Renderer r) { return r && r.enabled && r.gameObject.activeInHierarchy && ObjFloorBatch.WouldBeVisible(r); }

        // ---------- 매 프레임 (카메라 검사 직전) ----------
        private static void PreCull(Camera c)
        {
            int fc = Time.frameCount; if (fc == lastFrame) return; lastFrame = fc;
            try { Frame(fc); }
            catch (Exception e) { Lg.I("[안 보이는 타일] 오류로 끔: " + e); failed = true; SetEnabled(false); }
        }
        private static void Frame(int fc)
        {
#if DEV || AUTOTEST
            CacheProbe.Here("cull");
#endif
            var ctl = scrController.instance;
            if (!Hitch.Playing || !ctl || TrackFloorBatch.Enabled) { playFrames = 0; if (active) ReleaseAll(); return; }
            if (!active)
            {
                if (++playFrames < 3) return;   // 타일 장식 묶기가 먼저 자기 것을 고른 뒤
                active = true; scanAt = scanDeco = 0; held = false;
            }
            if (ctl.paused != held)
            {
                held = ctl.paused;
                for (int i = 0; i < live.Count; i++) if (held) { Tile(live[i], false); Glow(live[i], false); } else Mark(live[i]);
            }
            Scan();
            for (int i = 0; i < dirty.Count; i++)
            {
                var e = dirty[i]; e.Dirty = false; if (e.I < 0) continue;
                if (!e.F || !e.R) { Remove(e); continue; }
                if (!held) Tile(e, e.TV && e.PendT == 0 && TileZero(e));
            }
            dirty.Clear();
            // 숨긴 발광의 색은 매 프레임(엔진 함수를 거치지 않고 읽는다), 나머지 검사는 8프레임에 한 번씩 돌아가며
            bool direct = EngineRead.SpriteOk;
            for (int i = dim.Count - 1; i >= 0; i--) { var e = dim[i]; long p = EngineRead.Ptr(e.G); if (p == 0 || (direct ? EngineRead.SpriteAlpha(p) : e.G.color.a) != 0f) Glow(e, false); }
            // 한 바퀴에 8프레임 또는 128ms(60 FPS 의 8프레임) 중 긴 쪽. 늦게 보는 동안 그 타일은 여전히 투명하거나 화면 밖이라 그림은 같다
            int round = !Lean ? 8 : Own.Lean ? Mathf.Clamp((int)(0.128f / Mathf.Max(Time.unscaledDeltaTime, 0.0005f)), 8, 256) : Mathf.Clamp((int)(0.032f / Mathf.Max(Time.unscaledDeltaTime, 0.0005f)), 8, 64);
            for (int left = (live.Count + round - 1) / round; left > 0 && live.Count > 0; left--)
            {
                if (sweep >= live.Count) sweep = 0; var e = live[sweep++];
                if (!e.F || !e.R) { Remove(e); continue; }
                // 되돌린 뒤 유니티가 "보임"을 보내지 않음 = 그사이 화면을 나감
                if (e.PendT != 0 && fc > e.PendT + 1) { e.PendT = 0; if (!e.R.isVisible) TileLeft(e); }
                if (e.PendG != 0 && fc > e.PendG + 1) { e.PendG = 0; if (!e.G || !e.G.isVisible) GlowLeft(e); }
                if (e.Tile) { if (!TileZero(e)) Tile(e, false); else if (!Seen(e.R)) { Tile(e, false); e.PendT = 0; TileLeft(e); } }
                else if (!held && e.TV && e.PendT == 0 && TileZero(e)) Tile(e, true);
                if (e.Glow) { if (!Seen(e.G)) { Glow(e, false); e.PendG = 0; GlowLeft(e); } }
                else if (!held && e.GV && e.PendG == 0 && e.GlowOk && e.G && e.G.color.a == 0f) Glow(e, true);
                Drop(e);
            }
#if DEV || AUTOTEST
            if (Verify) Check();
#endif
        }
        // 재생이 시작될 때 이미 화면에 있던 타일(그 뒤로는 알림으로 들어온다). 한 프레임에 1000개씩만 본다
        private static void Scan()
        {
            if (scanAt < 0 && scanDeco < 0) return; int left = 1000;
            var fl = scrLevelMaker.instance ? scrLevelMaker.instance.listFloors : null;
            if (scanAt >= 0) { for (; fl != null && scanAt < fl.Count && left > 0; scanAt++, left--) { var f = fl[scanAt]; if (f && f.enabled) Get(f); } if (fl == null || scanAt >= fl.Count) scanAt = -1; }
            var mgr = scrDecorationManager.instance; var ds = mgr ? mgr.allDecorations : null;
            if (scanDeco >= 0) { for (; ds != null && scanDeco < ds.Count && left > 0; scanDeco++, left--) { var o = ds[scanDeco] as scrObjectDecoration; if ((object)o != null && o && o.floor && o.floor.enabled) Get(o.floor); } if (ds == null || scanDeco >= ds.Count) scanDeco = -1; }
        }
        private static void TileLeft(E e)
        {
            if (!e.TV) return; e.TV = false; Leaves++; if ((e.Glow || e.PendG != 0) && e.GV) return;
            ourCall = true; try { tileGone(e.F); } finally { ourCall = false; }
        }
        private static void GlowLeft(E e)
        {
            if (!e.GV) return; e.GV = false; Leaves++; if (!e.T) return;
            ourCall = true; try { glowGone(e.T); } finally { ourCall = false; }
        }
        // 전부 원래대로. 화면에 있는 것은 유니티가 "보임"을 다시 보내 타일 스크립트가 켜지고, 이미 나간 것은 여기서 원래 처리를 부른다
        private static void ReleaseAll()
        {
            if (!active && live.Count == 0) return;
            try
            {
                for (int i = live.Count - 1; i >= 0; i--)
                {
                    var e = live[i]; bool t = false, g = false;
                    try { if (e.F && e.R) { t = (e.Tile || e.PendT != 0) && !Seen(e.R); g = (e.Glow || e.PendG != 0) && !Seen(e.G); } } catch { }
                    try { Tile(e, false); Glow(e, false); e.PendT = e.PendG = 0; if (t) TileLeft(e); if (g) GlowLeft(e); } catch { }
                }
            }
            finally { ourCall = active = held = false; foreach (var e in live) e.I = -1; live.Clear(); map.Clear(); dirty.Clear(); dim.Clear(); TilesHidden = GlowsHidden = 0; playFrames = 0; scanAt = scanDeco = -1; }
        }
        internal static string State() { return FormattableString.Invariant($"켬={Enabled} 도는 중={active} 목록={live.Count} 숨긴 타일={TilesHidden}(최대 {TilesMax}) 숨긴 발광={GlowsHidden}(최대 {GlowsMax}) 되돌림={Shows} 나감={Leaves} 막은 알림={Blocked}"); }
#if DEV || AUTOTEST
        // 매 프레임: 숨긴 것이 정말 투명한지(화면 차이 0 의 조건), 화면에 있는데 타일 스크립트가 꺼졌는지
        internal static bool Verify; private static long checks, badTile, badGlow, sleepy; private static string first = "";
        private static void Check()
        {
            foreach (var e in live)
            {
                if (!e.F) continue; checks++;
                if (e.Tile && (!TileZero(e) || e.M.shader.name != "ADOFAI/FloorMesh" || !ReferenceEquals(e.R.sharedMaterial, e.M))) { badTile++; if (first.Length == 0) first = "타일 " + e.F.seqID + " 알파 " + e.M.GetFloat(idAlpha) + " 셰이더 " + e.M.shader.name + " 같은 재질 " + ReferenceEquals(e.R.sharedMaterial, e.M); }
                if (e.Glow && e.G && e.G.color.a != 0f) { badGlow++; if (first.Length == 0) first = "발광 " + e.F.seqID + " 알파 " + e.G.color.a; }
                if ((e.Tile || e.Glow) && e.TV && (e.GV || !e.T) && !e.F.enabled) { sleepy++; if (first.Length == 0) first = "꺼진 스크립트 " + e.F.seqID; }
            }
        }
        internal static string VerifyState() { return "매 프레임 검사 " + checks + "건: 투명하지 않은 타일 " + badTile + ", 투명하지 않은 발광 " + badGlow + ", 꺼진 스크립트 " + sleepy + (first.Length > 0 ? " (처음: " + first + ")" : ""); }
        // 숨긴 것마다 지금 정말 투명한지, 목록 밖에 빠진 투명 타일이 몇 개인지
        internal static string Audit()
        {
            int bad = 0, asleep = 0, left = 0, leftGlow = 0, vis = 0, stuck = 0; foreach (var e in live) { if (e.Tile && !TileZero(e)) bad++; if (e.Glow && e.G.color.a != 0f) bad++; if (e.TV && e.GV && !e.F.enabled) asleep++; }
            foreach (var f in UnityEngine.Object.FindObjectsByType<scrFloor>(FindObjectsSortMode.None))
            {
                var fr = f.floorRenderer as FloorMeshRenderer; if (!fr || !fr.renderer) continue;
                if (!active && ((fr.renderer.forceRenderingOff && !ObjFloorBatch.Owns(f)) || (f.topGlow && f.topGlow.forceRenderingOff))) stuck++;
                if (fr.renderer.isVisible && !fr.renderer.forceRenderingOff) { vis++; if (fr.material.GetFloat(idAlpha) == 0f || fr.material.GetColor("_Color").a == 0f) left++; }
                if (f.topGlow && f.topGlow.isVisible && !f.topGlow.forceRenderingOff && f.topGlow.color.a == 0f) leftGlow++;
            }
            return State() + " | 잘못 숨김 " + bad + ", 꺼진 타일 스크립트 " + asleep + ", 보이는 타일 " + vis + ", 남은 투명 타일 " + left + ", 남은 투명 발광 " + leftGlow + ", 끝난 뒤 숨은 채 남음 " + stuck + " | " + VerifyState();
        }
#endif
    }
}
