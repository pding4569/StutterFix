using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using DG.Tweening;
using HarmonyLib;

namespace StutterFix
{
    // 곡 중간부터 재생할 때 지나간 효과마다 만드는 "끊을 애니메이션 목록"을 빠르게.
    //
    // ffxPlusBase.ScrubToTime 은 효과를 실행한 뒤 eventTweens 를 두 번 읽는다(null 인지, 그다음 하나씩 끊기).
    //   타일 색(ffxRecolorFloorPlus): 맵의 모든 타일을 훑어 범위 안 타일의 색·빛 애니메이션만 고른다(LINQ).
    //   장식 이동(ffxMoveDecorationsPlus): 태그로 찾은 장식의 애니메이션을 새 목록에 담는다. 두 번 읽으므로 두 번 만든다.
    // DD 391.8초부터 재생: 지나간 효과 실행 7.4초 중 이 목록이 3.7초(타일 색 2.8초, 장식 0.9초, 2026-12-20 표본).
    //
    // 여기서는 같은 애니메이션을 같은 순서로 담은 목록을 한 번만 만든다. 타일 색은 범위 안 타일만 본다
    // (모든 타일의 seqID 가 자기 자리와 같을 때만, 되감기마다 한 번 확인). 조건이 다르면 원래 목록을 쓴다.
    internal static partial class ScrubFix
    {
        internal static bool Lists = true;
        // 완전히 지나간 효과(끝 시각 <= 시작 지점)를 실행하는 동안만 참. 게임은 이런 효과도 DOTween 애니메이션을 만들었다가 바로 완료시킨다.
        // 모드의 장식·타일 애니메이션(DecoAnim·FloorAnim)은 곡 중에 같은 "만들고 완료" 를 DOTween 과 같은 계산·순서로 하는 것이 확인돼 있어 그 길로 보낸다.
        // 아직 진행 중인 효과는 게임이 중간 시점으로 옮기고(Goto) 잠시 멈춰 두므로(pausedTweens) 진짜 DOTween 이어야 한다: 예전처럼 원래 코드.
        internal static bool PassedNow;
        internal static bool Passed = true;
        // 방금 실행한 완전히 지나간 효과: 이 효과의 목록은 전부 Kill(true) 할 것이므로 이미 끝난 애니메이션(끊어도 아무 일 없음)은 넣지 않는다
        private static ffxPlusBase passedFx;
        internal static bool SkipDone = true;
        internal static long PassedRuns;
        public static void RunEffect(ffxPlusBase e, float t)
        {
            // 공식 레벨은 StartEffect 안에서 길이를 재생 속도로 나눈다(AdjustDurationForHardbake): 느린 속도면 길어져 아직 안 끝났을 수 있으므로 맡지 않는다.
            PassedNow = Enabled && Passed && listsOn && ADOBase.customLevel && (double)t >= e.startTime + (double)e.duration;
            if (PassedNow) PassedRuns++;
            passedFx = PassedNow && SkipDone ? e : null; RecolorDefer.SlowOf = null;
            try { e.StartEffect(); } finally { PassedNow = false; }
        }
        internal static long ListFast, ListOrig;
        private static bool listsOn, runReady, seqOk, gettersClean;
        private static int listSites;
        private static readonly Tween[] none = new Tween[0];
        private static readonly List<Tween> buf = new List<Tween>(256);
        private static Func<ffxPlusBase, IEnumerable<Tween>> getter;
        private static AccessTools.FieldRef<ffxRecolorFloorPlus, scrLevelMaker> makerRef;
        private static AccessTools.FieldRef<ffxMoveFloorPlus, scrLevelMaker> floorMakerRef;
        private static List<scrFloor> seqList; private static int seqCount;
        // 태그 하나 -> 중복 없는 장식 목록(원래의 Distinct 결과). 되감기가 끝나면 비운다.
        private sealed class TagEntry { internal List<scrDecoration> Source, Distinct; internal int Count; }
        private static readonly Dictionary<string, TagEntry> byTag = new Dictionary<string, TagEntry>();
        private static readonly HashSet<scrDecoration> seen = new HashSet<scrDecoration>(new DecRef());
        private static readonly List<scrDecoration> multi = new List<scrDecoration>();

        private sealed class DecRef : IEqualityComparer<scrDecoration>
        {
            public bool Equals(scrDecoration a, scrDecoration b) { return ReferenceEquals(a, b); }
            public int GetHashCode(scrDecoration o) { return System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(o); }
        }

        private static void InstallLists(Harmony h)
        {
            listsOn = false; listSites = 0;
            RecolorLean.Install(h);
            try
            {
                var m = AccessTools.DeclaredMethod(typeof(ffxPlusBase), "ScrubToTime");
                var g = AccessTools.PropertyGetter(typeof(ffxPlusBase), "eventTweens");
                if (m == null || g == null) { Lg.I("[중간부터 재생] 애니메이션 목록 함수를 못 찾음 - 원래대로"); return; }
                getter = AccessTools.MethodDelegate<Func<ffxPlusBase, IEnumerable<Tween>>>(g);
                makerRef = AccessTools.FieldRefAccess<ffxRecolorFloorPlus, scrLevelMaker>("levelMaker");
                floorMakerRef = AccessTools.FieldRefAccess<ffxMoveFloorPlus, scrLevelMaker>("levelMaker");
                h.Patch(m, transpiler: new HarmonyMethod(typeof(ScrubFix), nameof(ListTranspiler)));
                listsOn = listSites == 3;
#if AUTOTEST
                if (listsOn) h.Patch(m, postfix: new HarmonyMethod(typeof(ScrubFix), nameof(VerifyAfter)));
#endif
                if (!listsOn) Lg.I("[중간부터 재생] 애니메이션 목록 읽는 곳 " + listSites + "곳 (예상 3) - 원래대로");
            }
            catch (Exception ex) { listsOn = false; Lg.I("[중간부터 재생] 애니메이션 목록 설치 실패, 원래대로: " + ex.Message); }
        }

        // 읽는 곳이 정확히 셋(null 확인, 끊기, 중간으로 옮기기)일 때만 바꾼다
        public static IEnumerable<CodeInstruction> ListTranspiler(IEnumerable<CodeInstruction> ins)
        {
            var g = AccessTools.PropertyGetter(typeof(ffxPlusBase), "eventTweens");
            var code = new List<CodeInstruction>(ins); var at = new List<int>();
            for (int i = 0; i < code.Count; i++) if ((code[i].opcode == OpCodes.Callvirt || code[i].opcode == OpCodes.Call) && Equals(code[i].operand, g)) at.Add(i);
            var run = AccessTools.DeclaredMethod(typeof(ffxPlusBase), "StartEffect", Type.EmptyTypes); int runAt = -1, runs = 0;
            for (int i = 0; i < code.Count; i++) if ((code[i].opcode == OpCodes.Callvirt || code[i].opcode == OpCodes.Call) && Equals(code[i].operand, run)) { runAt = i; runs++; }
            listSites = at.Count + (runs == 1 ? 0 : 100);
            if (listSites == 3)
                for (int k = 0; k < 3; k++)
                {
                    code[at[k]].opcode = OpCodes.Call;
                    code[at[k]].operand = AccessTools.Method(typeof(ScrubFix), k == 0 ? nameof(HasTweens) : nameof(TweensOf));
                }
            if (listSites == 3)
            {
                code[runAt].opcode = OpCodes.Call; code[runAt].operand = AccessTools.Method(typeof(ScrubFix), nameof(RunEffect));
                code.Insert(runAt, new CodeInstruction(OpCodes.Ldarg_1));
            }
            return code;
        }

        private static bool Ready()
        {
            if (!Enabled || !Lists || !listsOn) return false;
            if (!runReady)
            {
                runReady = true; seqList = null; byTag.Clear();
                // 다른 모드가 목록 함수 자체를 바꿨으면 그쪽 결과를 써야 한다
                gettersClean = Unpatched(typeof(ffxRecolorFloorPlus)) && Unpatched(typeof(ffxMoveDecorationsPlus)) && Unpatched(typeof(ffxMoveFloorPlus)) && Unpatched(typeof(scrDecorationManager), "GetTaggedDecorations");
            }
            return gettersClean;
        }
        private static bool Unpatched(Type t, string name = "get_eventTweens")
        {
            foreach (var m in t.GetMethods(AccessTools.all))
            {
                if (m.Name != name || m.IsGenericMethodDefinition || m.DeclaringType != t) continue;
                var info = Harmony.GetPatchInfo(m);
                if (info != null) foreach (var o in info.Owners) if (Foreign.Ours(o) || Foreign.Yield("중간 시작 목록", m, o)) return false;
            }
            return true;
        }

        // null 인지만 보는 첫 읽기. 이 세 효과의 목록은 null 이 될 수 없으므로 만들지 않는다.
        public static IEnumerable<Tween> HasTweens(ffxPlusBase e)
        {
            if (!ReferenceEquals(e, null) && Ready()) { var t = e.GetType(); if (t == typeof(ffxRecolorFloorPlus) || t == typeof(ffxMoveDecorationsPlus) || t == typeof(ffxMoveFloorPlus)) return none; }
            return getter(e);
        }
        public static IEnumerable<Tween> TweensOf(ffxPlusBase e)
        {
            if (Ready())
            {
                var t = e.GetType(); bool ok = false; buf.Clear();
                if (t == typeof(ffxRecolorFloorPlus)) ok = Recolor((ffxRecolorFloorPlus)e);
                else if (t == typeof(ffxMoveDecorationsPlus)) ok = Decorations((ffxMoveDecorationsPlus)e);
                else if (t == typeof(ffxMoveFloorPlus)) ok = Floors((ffxMoveFloorPlus)e);
                if (ok)
                {
                    ListFast++;
#if AUTOTEST
                    if (Verify) VerifyList(e);
#endif
                    return buf;
                }
            }
            ListOrig++;
            return getter(e);
        }

        private static bool Recolor(ffxRecolorFloorPlus e)
        {
            var lm = makerRef(e); if (ReferenceEquals(lm, null)) return false;
            var f = lm.listFloors; if (f == null) return false;
            if (!ReferenceEquals(f, seqList) || seqCount != f.Count)
            {
                seqList = f; seqCount = f.Count; seqOk = true;
                for (int i = 0; i < f.Count; i++) if (ReferenceEquals(f[i], null) || f[i].seqID != i || f[i].moveTweens == null) { seqOk = false; break; }
            }
            if (!seqOk) return false;
            int a = Math.Max(0, e.start), b = Math.Min(f.Count - 1, e.end); bool skip = ReferenceEquals(passedFx, e);
            if (skip && e.gapLength == 0 && ReferenceEquals(RecolorDefer.SlowOf, e))
            {
                // 한 번에 처리한 타일에는 끊을 것이 없다: 원래 길로 간 타일만
                var slow = RecolorDefer.Slow;
                for (int k = 0; k < slow.Count; k++)
                {
                    int i = slow[k]; if (i < a || i > b) continue;
                    foreach (var p in f[i].moveTweens) if ((p.Key == global::TweenType.Color || p.Key == global::TweenType.Glow) && !RecolorDefer.Finished(p.Value)) buf.Add(p.Value);
                }
                return true;
            }
            for (int i = a; i <= b; i++)
            {
                var d = f[i].moveTweens; if (d.Count == 0) continue;
                foreach (var p in d) if ((p.Key == global::TweenType.Color || p.Key == global::TweenType.Glow) && !(skip && RecolorDefer.Finished(p.Value))) buf.Add(p.Value);
            }
            return true;
        }
        // 원래: new List 에 start~end 를 gapLength 간격으로 돌며 moveTweens.Values 를 더한다 (효과마다 두 번, HELLO 160초부터 재생에 쓰레기 100MB)
        private static bool Floors(ffxMoveFloorPlus e)
        {
            var lm = floorMakerRef(e); if (ReferenceEquals(lm, null)) return false;
            var f = lm.listFloors; if (f == null || e.gapLength < 0 || e.start < 0 || e.end >= f.Count) return false;
            bool skip = ReferenceEquals(passedFx, e);
            for (int i = e.start; i <= e.end; i += 1 + e.gapLength)
            {
                var fl = f[i]; if (ReferenceEquals(fl, null) || fl.moveTweens == null) { buf.Clear(); return false; }
                if (fl.moveTweens.Count == 0) continue;
                foreach (var p in fl.moveTweens) if (!(skip && RecolorDefer.Finished(p.Value))) buf.Add(p.Value);
            }
            return true;
        }
        private static bool Decorations(ffxMoveDecorationsPlus e)
        {
            var mgr = e.decManager; var tags = e.targetTags;
            if (ReferenceEquals(mgr, null) || tags == null) return false;
            var dict = mgr.taggedDecorations; if (dict == null) return false;
            List<scrDecoration> src;
            if (tags.Count == 1) { if (!Distinct(dict, tags[0], out src)) return false; }
            else
            {
                seen.Clear(); multi.Clear(); src = multi;
                for (int i = 0; i < tags.Count; i++)
                {
                    List<scrDecoration> l; if (!Distinct(dict, tags[i], out l)) return false;
                    if (l != null) for (int j = 0; j < l.Count; j++) if (seen.Add(l[j])) multi.Add(l[j]);
                }
            }
            if (src == null) return true;   // 없는 태그: 빈 목록
            bool skip = ReferenceEquals(passedFx, e);
            for (int i = 0; i < src.Count; i++)
            {
                var d = src[i].eventTweens; if (d == null) return false;
                if (d.Count == 0) continue;
                foreach (var p in d) if (!(skip && RecolorDefer.Finished(p.Value))) buf.Add(p.Value);
            }
            return true;
        }
        // 태그의 장식을 처음 나온 순서대로 한 번씩. 없는 태그면 null, 맡을 수 없으면 false
        private static bool Distinct(Dictionary<string, List<scrDecoration>> dict, string tag, out List<scrDecoration> list)
        {
            list = null; if (tag == null) return false;
            List<scrDecoration> l; if (!dict.TryGetValue(tag, out l)) return true;
            if (l == null) return false;
            TagEntry t;
            if (!byTag.TryGetValue(tag, out t) || !ReferenceEquals(t.Source, l) || t.Count != l.Count)
            {
                t = new TagEntry { Source = l, Count = l.Count, Distinct = new List<scrDecoration>(l.Count) };
                var one = new HashSet<scrDecoration>(new DecRef());
                for (int i = 0; i < l.Count; i++) { if (ReferenceEquals(l[i], null)) { t.Distinct = null; break; } if (one.Add(l[i])) t.Distinct.Add(l[i]); }
                byTag[tag] = t;
            }
            list = t.Distinct; return list != null;
        }

        private static void EndLists()
        {
#if AUTOTEST
            if (Shots) shotFrame = UnityEngine.Time.frameCount;
#endif
            RecolorLean.EndScrub();
            passedFx = null; RecolorDefer.SlowOf = null;
            runReady = false; seqList = null; byTag.Clear(); buf.Clear(); seen.Clear(); multi.Clear();
        }

#if AUTOTEST
        // 검증: 원래 목록과 순서까지 같은지 바로 보고, 그 효과의 ScrubToTime 이 끝나는 자리에서(끊기가 끝난 뒤) 한 번 더 본다.
        // 원래 타일 색 목록은 끊는 동안 조금씩 만들어지므로, 끊기가 목록을 바꾸지 않는 것까지 확인해야 같다고 할 수 있다.
        internal static long ListChecks, ListItems, ListDiff, ListAfterDiff;
        private static ffxPlusBase lastFx; private static readonly List<Tween> lastList = new List<Tween>();
        private static bool Done(Tween t) { return t is null || !(ReferenceEquals(t.id, null) ? t.active : t.active || DecoAnim.IsRunning(t) || t.id is FloorAnim.Rec r && r.Running); }
        private static bool SameAs(List<Tween> mine, ffxPlusBase e)
        {
            int i = 0;
            foreach (var t in getter(e)) { if (ReferenceEquals(passedFx, e) && Done(t)) continue; if (i >= mine.Count || !ReferenceEquals(mine[i], t)) return false; i++; }
            return i == mine.Count;
        }
        private static void VerifyList(ffxPlusBase e)
        {
            ListChecks++; ListItems += buf.Count; if (!SameAs(buf, e)) ListDiff++;
            lastFx = e; lastList.Clear(); lastList.AddRange(buf);
        }
        public static void VerifyAfter()
        {
            if (ReferenceEquals(lastFx, null)) return;
            var e = lastFx; lastFx = null;
            if (ReferenceEquals(passedFx, e)) { foreach (var t in getter(e)) if (!Done(t)) { ListAfterDiff++; break; } lastList.Clear(); return; }   // 다 끊었으면 살아 있는 것이 없어야 한다
            if (e is ffxMoveDecorationsPlus || e is ffxMoveFloorPlus) { lastList.Clear(); return; }   // 원래도 끊기 전에 다 만들어 둔 목록
            if (!SameAs(lastList, e)) ListAfterDiff++;
            lastList.Clear();
        }
        // 되감기한 프레임의 장식·타일 상태를 그리기 전(장식 관리자 LateUpdate 뒤)에 찍어 바로 앞 되감기와 비교한다. 미뤄 둔 이미지·위치는 먼저 반영한다.
        // 모드의 애니메이션은 화면 객체의 회전·크기 쓰기를 LateUpdate 로 미루므로 되감기 함수가 끝난 순간에 찍으면 그것만 다르게 보인다.
        private static int shotFrame = -1;
        public static void ShootLate()
        {
            if (shotFrame < 0) return;
            int d = UnityEngine.Time.frameCount - shotFrame; shotFrame = -1;
            try { Shoot(); ShotLog = "(되감기 " + d + "프레임 뒤) " + ShotLog; } catch (Exception ex) { ShotLog = "비교 실패 " + ex; }
        }
        internal static bool Shots;
        private struct F { internal UnityEngine.Vector3 P, S, T; internal UnityEngine.Quaternion R; internal float O; internal int Run; }
        private static object lastDeco, lastForced; private static F[] lastFloor; private static int[] lastRun; private static int lastPaused;
        internal static string ShotLog = "";
        public static void SeedRandom() { if (Shots) UnityEngine.Random.InitState(20261220); }   // 타일 나타나기·사라지기가 난수를 쓴다
        private static int Running(Dictionary<global::TweenType, Tween> d)
        {
            int n = 0; if (d == null) return -1;
            foreach (var t in d.Values) if ((object)t != null) { var r = t.id as FloorAnim.Rec; if (t.active || DecoAnim.IsRunning(t) || r != null && r.Running) n++; }
            return n;
        }
        private static bool Same(UnityEngine.Vector3 a, UnityEngine.Vector3 b) { return a.x.Equals(b.x) && a.y.Equals(b.y) && a.z.Equals(b.z); }
        private static void Shoot()
        {
            LazySprite.FlushAll(); InvisibleSkip.ApplyAllLazy();
            var decs = scrDecorationManager.instance.allDecorations; var fl = ADOBase.lm.listFloors;
            var deco = FastMove.SnapAll(decs); var run = new int[decs.Count]; for (int i = 0; i < run.Length; i++) run[i] = decs[i] == null ? -1 : Running(decs[i].eventTweens);
            // 게임의 위치 계산을 모든 장식에 한 번 더: 찍은 값이 낡은 것이었는지(보이는 장식), 값 자체가 같은지
            foreach (var d in decs) if (d != null && d.parallax != null) d.UpdatePosition();
            var forced = FastMove.SnapAll(decs); var stale = new System.Text.StringBuilder(); int staleN = FastMove.DiffAll(deco, forced, decs, stale);
            var f = new F[fl.Count];
            for (int i = 0; i < f.Length; i++) { var t = fl[i].transform; f[i] = new F { P = t.localPosition, S = t.localScale, R = t.localRotation, T = fl[i].tweenRot, O = fl[i].opacity, Run = Running(fl[i].moveTweens) }; }
            int paused = 0; foreach (var t in scrVfxPlus.instance.pausedTweens) if (t != null && t.active) paused++;
            if (lastFloor != null)
            {
                var first = new System.Text.StringBuilder(); int dn = FastMove.DiffAll(lastDeco, deco, decs, first), rn = 0, fn = 0;
                first.Append(" || 위치 다시 계산 뒤: "); int gn = FastMove.DiffAll(lastForced, forced, decs, first); first.Append(" 보이는 장식 다름 " + gn + " || 이번 판에서 낡은 값이던 보이는 장식 " + staleN + stale);
                for (int i = 0; i < run.Length && i < lastRun.Length; i++) if (run[i] != lastRun[i]) { if (++rn <= 2) first.Append(" [장식 " + i + " 진행 중 " + lastRun[i] + " -> " + run[i] + "]"); }
                for (int i = 0; i < f.Length && i < lastFloor.Length; i++)
                {
                    var a = lastFloor[i]; var b = f[i];
                    if (Same(a.P, b.P) && Same(a.S, b.S) && Same(a.T, b.T) && a.O.Equals(b.O) && a.Run == b.Run && UnityEngine.Quaternion.Angle(a.R, b.R) <= 0.001f) continue;
                    if (++fn <= 3) first.Append(" [타일 " + i + " 위치 " + a.P.ToString("R") + " -> " + b.P.ToString("R") + " 크기 " + a.S.ToString("R") + " -> " + b.S.ToString("R") + " 회전 " + a.T.z + " -> " + b.T.z + " 불투명 " + a.O + " -> " + b.O + " 진행 중 " + a.Run + " -> " + b.Run + "]");
                }
                ShotLog = "장식 " + run.Length + "개 다름 " + dn + " 진행 중 다름 " + rn + ", 타일 " + f.Length + "개 다름 " + fn + ", 멈춰 둔 것 " + lastPaused + " -> " + paused + first;
            }
            lastDeco = deco; lastForced = forced; lastFloor = f; lastRun = run; lastPaused = paused;
        }
        internal static string ListState()
        {
            return "지나간 효과 빠른 길 " + (Passed ? "켬" : "끔") + " " + PassedRuns + "번" + (ShotLog.Length > 0 ? " | 앞 되감기와 상태 비교: " + ShotLog : "") + " | " + "애니메이션 목록 " + (listsOn && Lists ? "켬" : "끔") + " 바꾼 곳 " + listSites + ", 빠른 " + ListFast + " 원래 " + ListOrig + ", 대조 " + ListChecks + "번(" + ListItems + "개) 다름 " + ListDiff + " 끊은 뒤 " + ListAfterDiff;
        }
#endif
    }
}
