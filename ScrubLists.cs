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
        internal static long ListFast, ListOrig;
        private static bool listsOn, runReady, seqOk, gettersClean;
        private static int listSites;
        private static readonly Tween[] none = new Tween[0];
        private static readonly List<Tween> buf = new List<Tween>(256);
        private static Func<ffxPlusBase, IEnumerable<Tween>> getter;
        private static AccessTools.FieldRef<ffxRecolorFloorPlus, scrLevelMaker> makerRef;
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
            try
            {
                var m = AccessTools.DeclaredMethod(typeof(ffxPlusBase), "ScrubToTime");
                var g = AccessTools.PropertyGetter(typeof(ffxPlusBase), "eventTweens");
                if (m == null || g == null) { Lg.I("[중간부터 재생] 애니메이션 목록 함수를 못 찾음 - 원래대로"); return; }
                getter = AccessTools.MethodDelegate<Func<ffxPlusBase, IEnumerable<Tween>>>(g);
                makerRef = AccessTools.FieldRefAccess<ffxRecolorFloorPlus, scrLevelMaker>("levelMaker");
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
            listSites = at.Count;
            if (at.Count == 3)
                for (int k = 0; k < 3; k++)
                {
                    code[at[k]].opcode = OpCodes.Call;
                    code[at[k]].operand = AccessTools.Method(typeof(ScrubFix), k == 0 ? nameof(HasTweens) : nameof(TweensOf));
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
                gettersClean = Unpatched(typeof(ffxRecolorFloorPlus)) && Unpatched(typeof(ffxMoveDecorationsPlus)) && Unpatched(typeof(scrDecorationManager), "GetTaggedDecorations");
            }
            return gettersClean;
        }
        private static bool Unpatched(Type t, string name = "get_eventTweens")
        {
            foreach (var m in t.GetMethods(AccessTools.all))
            {
                if (m.Name != name || m.IsGenericMethodDefinition || m.DeclaringType != t) continue;
                var info = Harmony.GetPatchInfo(m);
                if (info != null && info.Owners.Count > 0) return false;
            }
            return true;
        }

        // null 인지만 보는 첫 읽기. 이 두 효과의 목록은 null 이 될 수 없으므로 만들지 않는다.
        public static IEnumerable<Tween> HasTweens(ffxPlusBase e)
        {
            if (!ReferenceEquals(e, null) && Ready()) { var t = e.GetType(); if (t == typeof(ffxRecolorFloorPlus) || t == typeof(ffxMoveDecorationsPlus)) return none; }
            return getter(e);
        }
        public static IEnumerable<Tween> TweensOf(ffxPlusBase e)
        {
            if (Ready())
            {
                var t = e.GetType(); bool ok = false; buf.Clear();
                if (t == typeof(ffxRecolorFloorPlus)) ok = Recolor((ffxRecolorFloorPlus)e);
                else if (t == typeof(ffxMoveDecorationsPlus)) ok = Decorations((ffxMoveDecorationsPlus)e);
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
            int a = Math.Max(0, e.start), b = Math.Min(f.Count - 1, e.end);
            for (int i = a; i <= b; i++)
            {
                var d = f[i].moveTweens; if (d.Count == 0) continue;
                foreach (var p in d) if (p.Key == global::TweenType.Color || p.Key == global::TweenType.Glow) buf.Add(p.Value);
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
            for (int i = 0; i < src.Count; i++)
            {
                var d = src[i].eventTweens; if (d == null) return false;
                if (d.Count == 0) continue;
                foreach (var p in d) buf.Add(p.Value);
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
            runReady = false; seqList = null; byTag.Clear(); buf.Clear(); seen.Clear(); multi.Clear();
        }

#if AUTOTEST
        // 검증: 원래 목록과 순서까지 같은지 바로 보고, 그 효과의 ScrubToTime 이 끝나는 자리에서(끊기가 끝난 뒤) 한 번 더 본다.
        // 원래 타일 색 목록은 끊는 동안 조금씩 만들어지므로, 끊기가 목록을 바꾸지 않는 것까지 확인해야 같다고 할 수 있다.
        internal static long ListChecks, ListItems, ListDiff, ListAfterDiff;
        private static ffxPlusBase lastFx; private static readonly List<Tween> lastList = new List<Tween>();
        private static bool SameAs(List<Tween> mine, ffxPlusBase e)
        {
            int i = 0;
            foreach (var t in getter(e)) { if (i >= mine.Count || !ReferenceEquals(mine[i], t)) return false; i++; }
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
            if (e is ffxMoveDecorationsPlus) { lastList.Clear(); return; }   // 원래도 끊기 전에 다 만들어 둔 목록
            if (!SameAs(lastList, e)) ListAfterDiff++;
            lastList.Clear();
        }
        internal static string ListState()
        {
            return "애니메이션 목록 " + (listsOn && Lists ? "켬" : "끔") + " 바꾼 곳 " + listSites + ", 빠른 " + ListFast + " 원래 " + ListOrig + ", 대조 " + ListChecks + "번(" + ListItems + "개) 다름 " + ListDiff + " 끊은 뒤 " + ListAfterDiff;
        }
#endif
    }
}
