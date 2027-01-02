using System;
using System.Collections.Generic;
using System.Reflection;
using ADOFAI;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    // 편집할 때 장식을 다시 만들지 않기 (2026-12-29).
    //
    // 게임은 편집기에서 타일을 하나 놓을 때마다, 또 타일에 걸린 이벤트를 고칠 때마다 맵의 장식을 모두 지우고 새로 만든다(scnEditor.UpdateDecorationObjects).
    // Arche(28,835개)는 한 번에 3.5초, Windflower 1초, Exit·HELLO 0.5초다. 장식 이벤트가 그대로면 새로 만든 결과는 지금 있는 장식을 처음 상태로 되돌린 것과 같다.
    // 되돌리는 길은 이미 있다(정지할 때와 재생할 때 쓰는 ExitFix.Light): 바뀐 것이 없는 장식은 건너뛰고, 붙은 타일이 옮겨진 장식은 자리만 다시 계산한다.
    //
    // 장식마다 이벤트 객체, 값의 해시, 타일 번호, 보임 표시를 되돌리기가 끝날 때 적어 두고 다음에 비교한다.
    //   그대로        : 가볍게 되돌린다
    //   타일 번호만   : 앞에 타일을 끼우거나 지웠을 때. 붙은 타일만 바꾸고 가볍게 되돌린다
    //   값이 바뀜     : 평범한 이미지 장식(블렌드·마스크 없음)이면 그 장식만 다시 설정한다. 그 밖에는 재질이 만들어지는 차례가 화면에 영향을 줄 수 있어 원래대로 모두 새로 만든다
    // 장식을 더하거나 지웠으면 원래대로 한다.
    //
    // 새로 만든 장식과 되돌린 장식의 차이 하나: 태그 없는 장식은 처음 설정될 때 "NO TAG" 목록에 남고 두 번째부터는 빠진다(게임 동작). 새로 만든 것처럼 남긴다.
    internal static unsafe partial class ExitFix
    {
        internal static bool StayOn = true;
        internal static long Stays, StayRefused, StayMoved, StaySet, StayLightPlays;
        internal static string StayWhy = "", StayLast = "";
#if AUTOTEST
        internal static bool StayBend, StayFull;   // 되돌린 장식 몇 개를 일부러 틀리게 (대조가 찾아내는지), 다음 한 번은 원래대로 새로 만들기
        private struct Sig { public int[][] Keys; public long[][] Vals; public Dictionary<string, long> Mgr; public int Step; public string[] Text; }
        private static readonly Dictionary<string, Sig> sigs = new Dictionary<string, Sig>(); private static readonly Dictionary<string, int> sigIds = new Dictionary<string, int>(); private static readonly List<string> sigNames = new List<string>();
        // 모든 장식의 상태(StateDump: 스크립트 필드 전부, 변환, 그리기, 재질 값, 충돌 상자)와 관리자의 목록들을 객체 번호 대신 내용으로 찍는다
        internal static string StaySig(string name)
        {
            var mgr = scrDecorationManager.instance; var all = allRef(mgr); int step = all.Count > 12000 ? 5 : all.Count > 5000 ? 2 : 1, n = (all.Count + step - 1) / step; var s = new Sig { Keys = new int[n][], Vals = new long[n][], Text = new string[n], Step = step, Mgr = new Dictionary<string, long>() };
            try { LazySprite.FlushAll(); } catch { } bool tw = StateDump.TweenHashMode; StateDump.ByContent = StateDump.TweenHashMode = StateDump.FxByContent = true; long items = 0;
            try
            {
                for (int i = 0; i < n; i++)
                {
                    var d = all[i * step]; if (d.parallax != null) d.UpdatePosition();   // 안 보이는 장식의 자리는 게임이 보일 때 다시 계산한다(LogicUpdate): 지금 카메라로 맞춰 놓고 비교
                    var l = StateDump.Deco(d); l.Add(new StateDump.Item("sibling", d.transform.parent == mgr.transform ? d.transform.GetSiblingIndex() : -1)); var k = new int[l.Count]; var v = new long[l.Count]; items += l.Count;
                    for (int j = 0; j < l.Count; j++) { if (!sigIds.TryGetValue(l[j].Key, out k[j])) { sigIds[l[j].Key] = k[j] = sigNames.Count; sigNames.Add(l[j].Key); } v[j] = l[j].H; }
                    s.Keys[i] = k; s.Vals[i] = v; var px = d.parallax; var cam = ADOBase.controller.camy; var ps = d.transform.position;
                    s.Text[i] = string.Format("pos {0:R},{1:R},{2:R} mult {3},{4} camAt {5} cam {6:R},{7:R} off {8} scale {9}/{10} place {11} parent {12} start {13}", ps.x, ps.y, ps.z, px == null ? 0 : px.multiplier_x, px == null ? 0 : px.multiplier_y, px == null ? default : px.posCamAtStart, cam.transform.position.x, cam.transform.position.y, d.parallaxOffset, d.camScaleMultiplier, d.textureScaleMultiplier, d.placementType, d.parentFloorNum, d.startPos) + StayLook(d);
                }
                var at = new Dictionary<scrDecoration, int>(new RefEq()); for (int i = 0; i < all.Count; i++) at[all[i]] = i;
                long Order(IEnumerable<scrDecoration> l) { unchecked { long h = 17; foreach (var d in l) h = h * 31 + (at.TryGetValue(d, out int q) ? q : -7); return h; } }
                foreach (var t in mgr.taggedDecorations) s.Mgr["태그 " + t.Key] = Order(t.Value) * 31 + t.Value.Count;
                foreach (var t in sameTex(mgr)) s.Mgr["그림 " + t.Key] = Order(t.Value) * 31 + t.Value.Count;
                foreach (var t in mgr.hitboxEventTagDecorations) s.Mgr["상자 " + t.Key] = Order(t.Value) * 31 + t.Value.Count;
                foreach (var t in mgr.hitboxEventTags) s.Mgr["상자 태그 " + t] = 1;
                s.Mgr["장식 수"] = all.Count;
            }
            finally { StateDump.ByContent = StateDump.FxByContent = false; StateDump.TweenHashMode = tw; }
            sigs[name] = s; return name + ": 장식 " + n + "개(" + step + "개마다), 항목 " + items + ", 목록 " + s.Mgr.Count;
        }
        // 타일 모양 장식마다 지금 색이 맵이 정한 색인지, 색 트윈이 어떤 상태인지 (원래 게임이 새로 만든 장식을 어떻게 두는지 보기)
        internal static string StayColors(string label)
        {
            var all = allRef(scrDecorationManager.instance); var n = new Dictionary<string, int>(); string ex = "";
            foreach (var d in all)
            {
                var f = (d as scrObjectDecoration)?.floor; var r = f != null ? f.floorRenderer : null; if (r == null) continue; var c = r.color;
                string k = (Eq(c, f.specialColor1) ? "맞음" : Eq(c, Color.white) ? "흰색" : "딴색") + (d.opacity > 0f ? " 보임" : " 투명") + (r.renderer.enabled ? " 켜짐" : " 꺼짐") + (Eq(f.specialColor1, Color.white) ? " (원래 흰색)" : "") + " " + f.specialColorType;
                DG.Tweening.Tween t = null; if (f.moveTweens != null) f.moveTweens.TryGetValue(global::TweenType.Color, out t);
                k += t == null ? " 트윈 없음" : !t.active ? " 트윈 끝남" : " 트윈 살아 있음 " + t.position.ToString("F2") + "/" + DG.Tweening.TweenExtensions.Duration(t, false).ToString("F2") + (DG.Tweening.TweenExtensions.IsPlaying(t) ? "" : " 멈춤");
                n[k] = n.TryGetValue(k, out int q) ? q + 1 : 1;
            }
            foreach (var x in n) ex += " | " + x.Key + " " + x.Value; return label + " 시간배율 " + Time.timeScale + ex;
        }
        // 타일 모양 장식의 색: 재질에 들어 있는 것(화면)과 게임이 기억하는 두 값
        private static string StayLook(scrDecoration d)
        {
            var f = (d as scrObjectDecoration)?.floor; var r = f != null ? f.floorRenderer : null; if (r == null) return "";
            return string.Format(" | 색 {0} 기억 {1} 고르기 전 {2} 종류 {3} {4}/{5} 투명도 {6} 시작 {7}", r.color.ToString("F4"), r.cachedColor.ToString("F4"), r.deselectedColor.ToString("F4"), f.specialColorType, f.specialColor1, f.specialColor2, f.opacity, f.specialColorTypeStart);
        }
        internal static string StayCompare(string a, string b)
        {
            Sig x = sigs[a], y = sigs[b]; if (x.Keys.Length != y.Keys.Length) return a + " 대 " + b + ": 장식 수가 다름 " + x.Keys.Length + " " + y.Keys.Length;
            var why = new Dictionary<string, int>(); int odd = 0, shownText = 0; string first = "", texts = "";
            for (int i = 0; i < x.Keys.Length; i++)
            {
                bool bad = false; if (x.Keys[i].Length != y.Keys[i].Length) { bad = true; why["항목 수"] = why.TryGetValue("항목 수", out int q) ? q + 1 : 1; }
                else for (int j = 0; j < x.Keys[i].Length; j++) if (x.Keys[i][j] != y.Keys[i][j] || x.Vals[i][j] != y.Vals[i][j]) { bad = true; string k = sigNames[x.Keys[i][j]]; why[k] = why.TryGetValue(k, out int q) ? q + 1 : 1; }
                if (bad && odd++ < 6) first += (first.Length > 0 ? "," : "") + i * x.Step;
                if (bad && x.Text[i] != y.Text[i] && shownText++ < 3) texts += " || " + i * x.Step + " " + x.Text[i] + " <-> " + y.Text[i];
            }
            int lists = 0; string which = ""; foreach (var t in x.Mgr) if (!y.Mgr.TryGetValue(t.Key, out long v) || v != t.Value) if (lists++ < 4) which += " " + t.Key; foreach (var t in y.Mgr) if (!x.Mgr.ContainsKey(t.Key)) if (lists++ < 4) which += " +" + t.Key;
            return a + " 대 " + b + ": 장식 " + x.Keys.Length + "개 중 다른 것 " + odd + "개" + (odd > 0 ? " [" + StateDump.Top(why, 14) + "] 번호 " + first : "") + ", 목록 다른 것 " + lists + which + texts;
        }
        // 편집기에서 타일 놓기(자판으로 치는 것과 같은 함수)와 지우기
        internal static string StayType(string arg)
        {
            var q = arg.Split(' '); var ed = scnEditor.instance; int at = q[0].EndsWith("%") ? ed.floors.Count * int.Parse(q[0].TrimEnd('%')) / 100 : int.Parse(q[0]); if (at < 0) at += ed.floors.Count; int was = ed.floors.Count; ed.SelectFloor(ed.floors[at]); long s0 = Stays, r0 = StayRefused; var sw = System.Diagnostics.Stopwatch.StartNew();
            var data = ADOBase.customLevel.levelData; float angle = 0; char path = 'R';
            if (q.Length > 1 && q[1] != "=") angle = float.Parse(q[1], System.Globalization.CultureInfo.InvariantCulture);
            else if (data.isOldLevel) { if (at > 0 && at <= data.pathData.Length) path = data.pathData[at - 1]; if (path == '!') path = 'R'; }   // = : 그 타일과 같은 쪽으로 하나 더
            else { if (at > 0 && at <= data.angleData.Count) angle = data.angleData[at - 1]; if (angle == 999f) angle = 0f; }
            if (q.Length > 1) { if (data.isOldLevel) ed.CreateFloorWithCharOrAngle(0f, path); else ed.CreateFloorWithCharOrAngle(angle, '?'); }
            else ed.DeleteSingleSelection(false);
            return string.Format("타일 {0} {1}: {2} -> {3}개 {4:F1}ms, 남김 {5} 새로 {6}", at, q.Length > 1 ? "뒤에 놓음" : "뒤를 지움", was, ed.floors.Count, sw.Elapsed.TotalMilliseconds, Stays - s0, StayRefused - r0);
        }
#endif
        private struct Mark { public LevelEvent E; public long H; public int Floor, Bits; }
        private static Mark[] marks = new Mark[0]; private static int markCount, markFloors; private static float markTile; private static bool markV15, stayRun, stayFresh, stayDid; private static string markPath;
        private static byte[] kinds = new byte[0];   // 0 그대로, 1 타일 번호만, 2 값이 바뀜
        private static int kindMoved, kindChanged;
        private static AccessTools.FieldRef<scnEditor, bool> refreshRef;
        private static readonly AccessTools.FieldRef<scrDecorationManager, Dictionary<string, List<scrVisualDecoration>>> sameTex = AccessTools.FieldRefAccess<scrDecorationManager, Dictionary<string, List<scrVisualDecoration>>>("decorationsWithSameTexture");

        internal static void InstallStay(Harmony h)
        {
            var m = AccessTools.DeclaredMethod(typeof(scnEditor), nameof(scnEditor.UpdateDecorationObjects), Type.EmptyTypes);
            if (m == null || AccessTools.Field(typeof(scnEditor), "refreshDecSprites") == null) { StayOn = false; Lg.I("[장식 남기기] 안 씀: 게임 모양"); return; }
            refreshRef = AccessTools.FieldRefAccess<scnEditor, bool>("refreshDecSprites");
            // LoadAAPlay 의 앞 훅(맵을 연 직후 값 버리기)보다 먼저, 우리가 하면 원래 함수는 돌지 않는다
            h.Hook(m, prefix: new HarmonyMethod(typeof(ExitFix), nameof(StayPrefix)) { priority = Priority.First }, finalizer: new HarmonyMethod(typeof(ExitFix), nameof(StayFinalizer)) { priority = Priority.Last });
        }

        private static int Bits(LevelEvent e) { return (e.active ? 1 : 0) | (e.visible ? 2 : 0) | (e.isFake ? 4 : 0) | (int)e.eventType << 3; }

        // 되돌리기가 끝나 값을 찍을 때(Capture) 함께
        private static void StayMark(List<scrDecoration> all)
        {
            int n = all.Count; markCount = 0; if (!StayOn || !ADOBase.isLevelEditor) return;
            if (marks.Length < n) marks = new Mark[n + 256]; else if (n < marks.Length) Array.Clear(marks, n, marks.Length - n);
            for (int i = 0; i < n; i++)
            {
                var d = all[i]; var e = (object)d == null ? null : d.sourceLevelEvent; if (e == null) return;
                ref Mark m = ref marks[i]; m.E = e; m.H = LoadFix.DecoDataHash(e); m.Floor = e.floor; m.Bits = Bits(e);
            }
            markFloors = ADOBase.lm.listFloors.Count; markTile = ADOBase.controller.tileSize; markV15 = ADOBase.controller.disableV15Features; markPath = ADOBase.customLevel.levelPath; markCount = n;
        }
        internal static void StayForget() { if (markCount > 0) Array.Clear(marks, 0, marks.Length); markCount = 0; markPath = null; }

        // 장식마다 무엇이 바뀌었나. 적어 둔 것이 없거나 맵 전체에 걸린 값이 다르면 false
        private static bool StayKinds(List<scrDecoration> all, List<scrFloor> floors)
        {
            kindMoved = kindChanged = 0;
            if (!StayOn || markCount == 0 || markCount != all.Count || markTile != ADOBase.controller.tileSize || markV15 != ADOBase.controller.disableV15Features || !string.Equals(markPath, ADOBase.customLevel.levelPath, StringComparison.Ordinal)) return false;
            if (kinds.Length < markCount) kinds = new byte[markCount + 256];
            int last = floors.Count - 1, was = markFloors - 1;
            for (int i = 0; i < markCount; i++)
            {
                ref Mark m = ref marks[i]; var d = all[i]; var e = (object)d == null ? null : d.sourceLevelEvent; if (e == null) return false;
                byte k = 0;
                if (!ReferenceEquals(e, m.E) || Bits(e) != m.Bits || LoadFix.DecoDataHash(e) != m.H) { k = 2; kindChanged++; }
                else if (e.floor != m.Floor || last != was && Math.Clamp(e.floor, 0, last) != Math.Clamp(e.floor, 0, was)) { k = 1; kindMoved++; }
                kinds[i] = k;
            }
            return true;
        }

        public static bool StayPrefix(scnEditor __instance)
        {
            stayDid = false; if (!StayOn || !Enabled || __instance.isLoading) return true;
            try
            {
                long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                string why = Stay(__instance);
                if (why == null)
                {
                    refreshRef(__instance) = false; stayDid = true; Stays++;
                    StayLast = string.Format("장식 {0}개를 다시 만들지 않고 되돌림 {1:F1}ms (타일 번호만 바뀐 것 {2}, 다시 설정 {3})", marks.Length == 0 ? 0 : markCount, (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency, kindMoved, kindChanged);
                    Lg.I("[장식 남기기] " + StayLast); return false;
                }
                StayWhy = why; StayRefused++; Lg.I("[장식 남기기] 원래대로 모두 새로 만듦: " + why);
            }
            catch (Exception ex) { StayWhy = ex.GetType().Name + " " + ex.Message; StayRefused++; Lg.W("[장식 남기기] 실패, 원래대로 모두 새로 만듦: " + ex.Message); }
            stayRun = stayFresh = keepNow = keepReady = haveBase = baseFromOpen = false; StayForget();   // 곧 모두 지워진다
            return true;
        }
        // 원래대로 새로 만들었으면 그 상태를 찍어 둔다: 다음 편집과 다음 재생이 이것을 쓴다
        public static Exception StayFinalizer(scnEditor __instance, Exception __exception)
        {
            if (stayDid || __exception != null || !StayOn || !Enabled || __instance.isLoading || !ADOBase.isLevelEditor || __instance.playMode) return __exception;
            var mgr = scrDecorationManager.instance; if (mgr == null) return __exception;
            try { stayFresh = true; baseFromOpen = false; Capture(mgr); } catch (Exception ex) { haveBase = false; Lg.I("[장식 남기기] 값 찍기 실패: " + ex.Message); }
            finally { stayFresh = false; }
            return __exception;
        }
        // 맵을 연 직후 찍은 값은 편집하면 버렸다(LoadAAPlay). 장식마다 적어 둔 것이 있으면 바뀐 장식만 가려낼 수 있으므로 계속 쓴다
        internal static bool OpenToEdit()
        {
            if (!StayOn || !baseFromOpen || !haveBase || markCount == 0) return false;
            baseFromOpen = false; return true;
        }

        private static string Stay(scnEditor ed)
        {
            var game = ADOBase.customLevel; var mgr = scrDecorationManager.instance; if (!game || game != ed.customLevel || mgr == null || game.decManager != mgr || !ADOBase.isLevelEditor) return "맵 없음";
            if (ed.playMode || Hitch.Playing || PlayStarting || Exiting || SceneReset.Resetting) return "재생 중";
            if (ADOBase.controller.visualQuality == VisualQuality.Low) return "낮은 화질";
            var all = allRef(mgr); var floors = ADOBase.lm.listFloors;
            if (!haveBase || baseFromOpen || all == null || !ReferenceEquals(all, baseList) || all.Count != baseCount) return "찍어 둔 것 없음";
            if (Foreign() || StayForeign()) return "다른 모드";
            if (ed.selectedDecorations.Count != 0) return "고른 장식 있음";
            // 지금 켜진 장식 이벤트와 있는 장식이 같은 차례인가. 되돌리기(Ctrl+Z) 뒤에는 같은 자리의 이벤트가 새 객체일 수 있다: 값이 같으면 가리키는 것만 바꾼다
            var evs = game.decorations; int at = 0; swaps.Clear();
            for (int i = 0; i < evs.Count; i++) { var e = evs[i]; if (!e.active) continue; if (at >= all.Count || (object)all[at] == null || all[at] == null) return "장식 수가 다름"; if (!ReferenceEquals(all[at].sourceLevelEvent, e)) swaps.Add(new KeyValuePair<int, LevelEvent>(at, e)); at++; }
            if (at != all.Count) return "장식 수가 다름";
            if (!StayKinds(all, floors)) return "적어 둔 것 없음";
            foreach (var s in swaps)
            {
                int i = s.Key; var e = s.Value; if (kinds[i] == 1) kindMoved--; else if (kinds[i] == 2) kindChanged--; ref Mark m = ref marks[i];
                if (!ReferenceEquals(all[i].sourceLevelEvent, m.E) || Bits(e) != m.Bits || LoadFix.DecoDataHash(e) != m.H) { kinds[i] = 2; kindChanged++; } else { kinds[i] = 1; kindMoved++; }
            }
            if (kindChanged != 0) { int s = 0; for (int i = 0; i < all.Count; i++) { while (s < swaps.Count && swaps[s].Key < i) s++; if (kinds[i] == 2 && !Plain(all[i], i, s < swaps.Count && swaps[s].Key == i ? swaps[s].Value : all[i].sourceLevelEvent)) return "바뀐 장식의 종류"; } }
            foreach (var s in swaps) all[s.Key].sourceLevelEvent = s.Value;
#if AUTOTEST
            if (StayFull) { StayFull = false; return "시험: 원래대로"; }
#endif
            var hover = mgr.hoveredDecoration; if (hover != null) { var hd = scrDecorationManager.GetDecoration(hover); if (hd != null) hd.ShowSelectionBorders(false); }   // 새로 만든 장식에는 테두리가 없다
            stayRun = true;
            try
            {
                if (!Light(mgr, false)) return "되돌리기";
                NoTagMasks(mgr, all);
                if (kindChanged != 0)
                {
                    for (int i = 0; i < all.Count; i++) if (kinds[i] == 2) all[i].gameObject.name = (string)all[i].sourceLevelEvent["decorationImage"];
                    SameTextures(mgr, all);
                }
#if AUTOTEST
                if (StayBend) for (int i = 0, n = Math.Max(1, all.Count / 8), q = 0; i < all.Count; i += n) { int k = i; while (k < all.Count && (!(all[k] is scrVisualDecoration sv) || sv.spriteRenderer == null)) k++; if (k < all.Count) Sabotage1(mgr, all[k] as scrVisualDecoration, q++); }
#endif
                MoveImages(game, ed); StayMoved += kindMoved; StaySet += kindChanged;
                baseFromOpen = false; stayFresh = true; Capture(mgr); LoadFix.StayFingerprint();
            }
            finally { stayRun = stayFresh = false; }
            return haveBase ? null : "값 찍기";
        }

        // 그 자리에서 다시 설정해도 새로 만든 것과 같은 장식: 블렌드도 마스크도 쓰지 않는 이미지(재질을 따로 만들지 않는다)
        private static readonly List<KeyValuePair<int, LevelEvent>> swaps = new List<KeyValuePair<int, LevelEvent>>();
        private static bool Plain(scrDecoration d, int i, LevelEvent e)
        {
            var v = d as scrVisualDecoration;
            if ((object)v == null || v.GetType() != typeof(scrVisualDecoration) || v.decType != DecorationType.Image || e.eventType != LevelEventType.AddDecoration || i >= filled || !ReferenceEquals(bases[i].D, v) || !bases[i].Ok
                || bases[i].Blend != DecorationBlendMode.None || bases[i].Mask != MaskingType.None || blendRef(v) != DecorationBlendMode.None || maskRef(v) != MaskingType.None) return false;
            return (DecorationBlendMode)e["blendMode"] == DecorationBlendMode.None && (MaskingType)e["maskingType"] == MaskingType.None && e["decorationImage"] is string s && !Prefab(s) && !HasComponents(e);
        }

        // CreateDecoration 처럼: 처음 설정하는 장식은 예전 태그가 없고, 설정 뒤 충돌 상자를 한 번 더 맞춘다
        private static void StaySetup(scrDecoration d) { d.tags = null; d.Setup(d.sourceLevelEvent, out _); d.UpdateHitbox(); }
        private static void StayFloor(int i, scrDecoration d, List<scrFloor> floors)
        {
            int n = Math.Clamp(d.sourceLevelEvent.floor, 0, floors.Count - 1); d.parentFloorNum = n; d.parentFloor = floors[n];
            if (i < filled && bases[i].Ok && ReferenceEquals(bases[i].D, d)) { bases[i].FloorNum = n; bases[i].Floor = floors[n]; }
            else if (i < objs.Length && objs[i].Ok && ReferenceEquals(objs[i].D, d)) { objs[i].FloorNum = n; objs[i].Floor = floors[n]; }
        }

        // SetMaskingTarget("NO TAG") 이 하던 알림: 그때까지 "NO TAG" 목록에 든 장식들. 마지막으로 부르는 장식까지만 넣으면 된다(집합)
        private static void NoTagMasks(scrDecorationManager mgr, List<scrDecoration> all)
        {
            if (!mgr.taggedDecorations.TryGetValue("NO TAG", out var none) || none.Count == 0) return;
            int last = all.Count - 1; for (; last >= 0; last--) { var v = all[last] as scrVisualDecoration; if ((object)v != null && v.spriteAlphaMask != null && v.spriteAlphaMask.targetTag == "NO TAG") break; }
            if (last < 0) return; var end = all[last]; int at = 0;
            for (int i = 0; i <= last && at < none.Count; i++) { if (!ReferenceEquals(none[at], all[i])) continue; var v = none[at++] as scrVisualDecoration; if ((object)v != null) mgr.ForceUpdateAlphaMaskCache(v); }
        }
        private static void SameTextures(scrDecorationManager mgr, List<scrDecoration> all)
        {
            var same = sameTex(mgr); if (same == null) return; same.Clear();
            for (int i = 0; i < all.Count; i++)
            {
                if (all[i].decType != DecorationType.Image || !(all[i].sourceLevelEvent["decorationImage"] is string s) || s.Length == 0) continue;
                if (!same.TryGetValue(s, out var l)) same[s] = l = new List<scrVisualDecoration>(); l.Add(all[i] as scrVisualDecoration);
            }
        }
        // 이미지 이름이 "prefab:" 으로 시작하는지. 게임은 문화권 비교(하나 약 0.4us)를 쓴다: 첫 글자가 p 아닌 영문자·숫자·한글이면 어느 문화권에서도 아니므로 바로 답한다
        internal static bool Prefab(string s)
        {
            if (s.Length == 0) return false; char c = s[0];
            if (c >= 'a' && c <= 'z' && c != 'p' || c >= 'A' && c <= 'Z' && c != 'P' || c >= '0' && c <= '9' || c >= '\uAC00' && c <= '\uD7A3') return false;
            return s.StartsWith("prefab:", StringComparison.CurrentCultureIgnoreCase);
        }
        // 장식 이동 이벤트가 쓰는 이미지도 여기서 불러온다(이름마다 한 번이면 같다)
        private static readonly HashSet<string> moveImages = new HashSet<string>();
        private static void MoveImages(scnGame game, scnEditor ed)
        {
            moveImages.Clear(); var evs = game.events; string dir = System.IO.Path.GetDirectoryName(game.levelPath);
            for (int i = 0; i < evs.Count; i++)
            {
                var e = evs[i]; if (e.eventType != LevelEventType.MoveDecorations) continue; string s = null;
                if (!e.TryGetAndSet("decorationImage", ref s, true) || string.IsNullOrEmpty(s) || !moveImages.Add(s)) continue;
                game.imgHolder.GetOrAddSprite(s, System.IO.Path.Combine(dir, s), out var status); ed.UpdateImageLoadResult(s, status);
            }
        }

        private static bool stayForeignChecked, stayForeign;
        private static bool StayForeign()
        {
            if (stayForeignChecked) return stayForeign; stayForeignChecked = true;
            foreach (var m in new MethodBase[] { AccessTools.DeclaredMethod(typeof(scnEditor), nameof(scnEditor.UpdateDecorationObjects), Type.EmptyTypes), AccessTools.DeclaredMethod(typeof(scnGame), nameof(scnGame.UpdateDecorationObjects), new[] { typeof(bool) }),
                AccessTools.DeclaredMethod(typeof(scrDecorationManager), nameof(scrDecorationManager.CreateDecoration)), AccessTools.DeclaredMethod(typeof(scrDecorationManager), nameof(scrDecorationManager.ClearDecorations)) })
            {
                var p = m == null ? null : PatchInfoCache.Get(m); if (p == null) continue;
                foreach (var g in new[] { p.Prefixes, p.Postfixes, p.Transpilers, p.Finalizers }) foreach (var x in g) if (!StutterFix.Foreign.Ours(x.owner) && StutterFix.Foreign.Yield("장식 남기기", m, x.owner)) stayForeign = true;
            }
            return stayForeign;
        }

        internal static string StayState() { return "켬 " + StayOn + ", 남긴 횟수 " + Stays + ", 새로 만든 횟수 " + StayRefused + (StayWhy.Length > 0 ? " (" + StayWhy + ")" : "") + ", 타일 번호만 " + StayMoved + ", 다시 설정 " + StaySet + ", 바뀐 장식만 되돌린 재생·정지 " + StayLightPlays + ", 적어 둔 장식 " + markCount + (haveBase ? "" : " (값 없음)") + (StayLast.Length > 0 ? " | " + StayLast : ""); }
    }
}
