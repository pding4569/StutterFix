using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using ADOFAI;
using HarmonyLib;

namespace StutterFix
{
    // 편집 되돌리기(Ctrl+Z) 저장에서 안 바뀐 이벤트는 지난 저장의 것을 함께 쓰기 (2026-12-29).
    //
    // 게임은 편집할 때마다(타일 하나 놓기, 값 하나 고치기) 맵 전체를 복사해 되돌리기 목록에 넣는다(scnEditor.SaveState, 최대 100개).
    // DD(이벤트 17만 개)는 한 번에 0.65초에 수백 MB다. 바뀐 것은 보통 이벤트 하나다. 버려지는 복사는 UndoCopySkip 이 이미 건너뛴다. 여기는 진짜로 쓰는 복사다.
    //
    // 저장: 이벤트마다 지난 저장 때의 값 사전(같은 객체, 같은 바뀐 횟수)과 타일 번호·표시를 비교한다. 그대로면 지난 복사본을 그대로 넣고,
    //       타일 번호나 표시만 다르면(앞에 타일을 끼웠을 때) 값 사전은 함께 쓰는 새 복사본을, 값이 바뀌었으면 원래처럼 새로 복사한다. 저장된 복사본은 아무도 고치지 않는다.
    // 되돌리기: 저장된 복사본을 지금 맵으로 쓰면 이제부터 고쳐지므로 함께 쓰는 것을 그대로 내주면 안 된다. 지금 맵의 이벤트가 그 복사본과 같은 값이면 지금 이벤트를 그대로 쓰고
    //       (타일 번호·표시만 맞춘다), 아니면 따로 복사해 준다. 그래서 되돌린 뒤에도 안 바뀐 장식·효과가 그대로 이어진다.
    internal static class UndoShare
    {
        internal static bool Enabled = true; internal static string Why = "";
        internal static long Saves, Same, Moved, Fresh, Undos, Kept, Given; internal static double LastSaveMs, LastUndoMs;
        private struct Row { public LevelEvent Live, Copy; public Dictionary<string, object> Data; public Dictionary<string, bool> Off; public int DataVer, OffVer; }
        private sealed class Rows { public Row[] Now = new Row[0], Spare = new Row[0]; public int Count; public void Clear() { Now = new Row[0]; Spare = new Row[0]; Count = 0; } }
        private static readonly Rows events = new Rows(), decos = new Rows(); private static LevelData last;
        private static AccessTools.FieldRef<LevelEvent, Dictionary<string, object>> dataRef; private static AccessTools.FieldRef<Dictionary<string, object>, int> dataVer; private static AccessTools.FieldRef<Dictionary<string, bool>, int> offVer;
        private static Func<object, object> clone; private static bool ready; private static scnEditor owner;

        internal static void ForgetInstall() { try { Unshare(); } catch { } ready = false; Forget(); }
        // 모드를 끌 때: 게임의 원래 되돌리기는 저장본을 그대로 지금 맵으로 쓰므로 함께 쓰는 것을 저마다의 복사본으로 나눈다. 원래 방식의 메모리가 다시 드니 오래된 저장본은 버린다
        private static void Unshare()
        {
            var ed = scnEditor.instance; if (Saves == 0 || ed == null) return; long room = 2000000;
            foreach (var states in new[] { ed.undoStates, ed.redoStates }) for (int i = states.Count - 1; i >= 0; i--)
            {
                var d = states[i].data; if (d == null) continue; room -= d.levelEvents.Count + d.decorations.Count; if (room < 0 && i < states.Count - 1) { states.RemoveRange(0, i + 1); break; }
                foreach (var l in new List<LevelEvent>[] { d.levelEvents, d.decorations }) for (int k = 0; k < l.Count; k++) l[k] = l[k].Copy();
            }
        }
        internal static void Forget() { events.Clear(); decos.Clear(); last = null; owner = null; }
        internal static void Install(Harmony h)
        {
            try
            {
                var undo = AccessTools.Method(typeof(scnEditor), "UndoOrRedo", new[] { typeof(bool) }); if (undo == null) throw new MissingMethodException("UndoOrRedo");
                var known = new HashSet<string> { "floor", "eventType", "data", "disabled", "isFake", "realEvents", "info", "active", "visible", "locked" };   // 이벤트에 모르는 값이 생기면 쓰지 않는다
                foreach (var f in typeof(LevelEvent).GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)) if (!known.Contains(f.Name)) throw new InvalidOperationException("이벤트의 모르는 값 " + f.Name);
                dataRef = AccessTools.FieldRefAccess<LevelEvent, Dictionary<string, object>>("data"); dataVer = AccessTools.FieldRefAccess<Dictionary<string, object>, int>("_version"); offVer = AccessTools.FieldRefAccess<Dictionary<string, bool>, int>("_version");
                if (!FfxReuse.CountsChanges(dataVer, offVer)) throw new InvalidOperationException("사전의 바뀐 횟수가 예상과 다름");
                clone = (Func<object, object>)Delegate.CreateDelegate(typeof(Func<object, object>), typeof(object).GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic));
                h.Hook(undo, transpiler: new HarmonyMethod(typeof(UndoShare), nameof(UndoIl)));
                ready = true;
            }
            catch (Exception ex) { ready = false; Why = ex.Message; Lg.I("[편집 되돌리기] 함께 쓰기 안 씀: " + ex.Message); }
        }
        // customLevel.levelData = levelState.data 하나를 = Restore(levelState.data) 로
        public static IEnumerable<CodeInstruction> UndoIl(IEnumerable<CodeInstruction> code)
        {
            var field = AccessTools.Field(typeof(scnGame), nameof(scnGame.levelData)); int n = 0;
            foreach (var c in code)
            {
                if (c.opcode == OpCodes.Stfld && c.operand is FieldInfo f && f == field) { n++; yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(UndoShare), nameof(Restore))); }
                yield return c;
            }
            if (n != 1) throw new InvalidOperationException("UndoOrRedo 의 맵 바꾸기 " + n + "곳(1곳이어야 함)");
        }

        // SaveState 의 levelData.Copy() 자리 (UndoCopySkip.CopyIf 가 부른다)
        internal static LevelData Copy(LevelData src)
        {
            if (!Enabled || !ready || src == null || src.levelEvents == null || src.decorations == null) { if (events.Count != 0) Forget(); return src.Copy(); }
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp(); var ed = scnEditor.instance; if (!ReferenceEquals(ed, owner)) { Forget(); owner = ed; }
            var ev = src.levelEvents; var de = src.decorations; LevelData c;
            try
            {
                // 목록 말고 나머지(설정들)는 게임 함수가 그대로 복사한다
                src.levelEvents = new EventsArray<LevelEvent>(); src.decorations = new DecorationsArray<LevelEvent>();
                try { c = src.Copy(); } finally { src.levelEvents = ev; src.decorations = de; }
                Fill(ev, c.levelEvents, events); Fill(de, c.decorations, decos);
            }
            catch (Exception ex) { Enabled = false; Why = ex.Message; Forget(); Lg.W("[편집 되돌리기] 함께 쓰기 실패, 끔: " + ex.Message); return src.Copy(); }
            if (de.Count > 0 && ed != null) ed.propertyControlDecorationsList.OnDecorationUpdate();   // 복사하며 장식을 넣을 때마다 부르던 것(표시만 켠다)
            last = src; Saves++; LastSaveMs = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
#if AUTOTEST
            if (Verify) CheckCopy(src, c);
#endif
            return c;
        }

        private static bool Holds(ref Row r, LevelEvent e)
        {
            var d = dataRef(e); var o = e.disabled;
            return ReferenceEquals(d, r.Data) && ReferenceEquals(o, r.Off) && d != null && o != null && dataVer(d) == r.DataVer && offVer(o) == r.OffVer && e.eventType == r.Copy.eventType && ReferenceEquals(e.info, r.Copy.info);
        }
        private static Row Make(LevelEvent live, LevelEvent copy)
        {
            var d = dataRef(live); var o = live.disabled; return new Row { Live = live, Copy = copy, Data = d, Off = o, DataVer = d == null ? 0 : dataVer(d), OffVer = o == null ? 0 : offVer(o) };
        }
        private static void Fill(List<LevelEvent> from, List<LevelEvent> to, Rows rows)
        {
            int n = from.Count, m = rows.Count, cur = 0, missed = 0; var old = rows.Now; var now = rows.Spare; if (now.Length < n) now = new Row[n + n / 8 + 64]; Dictionary<LevelEvent, int> find = null;
            to.Capacity = Math.Max(to.Capacity, n);
            for (int i = 0; i < n; i++)
            {
                var e = from[i]; int j = -1;
                if (cur < m && ReferenceEquals(old[cur].Live, e)) j = cur;
                else
                {
                    for (int k = cur + 1; k < m && k <= cur + 8; k++) if (ReferenceEquals(old[k].Live, e)) { j = k; break; }   // 앞의 몇 개가 지워졌다
                    if (j < 0 && m > 0 && ++missed > 16)
                    {   // 차례가 많이 달라졌다: 이벤트로 찾는다
                        if (find == null) { find = new Dictionary<LevelEvent, int>(m, FfxReuse.RefEq<LevelEvent>.I); for (int k = 0; k < m; k++) find[old[k].Live] = k; }
                        if (!find.TryGetValue(e, out j)) j = -1;
                    }
                }
                LevelEvent c;
                if (j >= 0 && Holds(ref old[j], e))
                {
                    c = old[j].Copy;
                    if (c.floor != e.floor || c.active != e.active || c.visible != e.visible || c.locked != e.locked) { c = (LevelEvent)clone(c); c.floor = e.floor; c.active = e.active; c.visible = e.visible; c.locked = e.locked; Moved++; }
                    else Same++;
                }
                else { c = e.Copy(); Fresh++; }
                if (j >= 0) cur = j + 1;
                now[i] = Make(e, c); to.Add(c);
            }
            if (rows.Spare.Length > n) Array.Clear(now, n, now.Length - n);
            rows.Now = now; rows.Spare = old; rows.Count = n; if (old.Length > 0) Array.Clear(old, 0, old.Length);
        }

        // 저장된 맵을 지금 맵으로 쓰기 직전. 바로 앞에서 SaveState 가 지금 맵을 저장했으므로 표는 지금 맵의 것이다
        public static LevelData Restore(LevelData data)
        {
            if (data == null || Saves == 0) return data;   // 함께 쓴 적이 없다
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
#if AUTOTEST
            LevelData was = Verify ? Shadow(data) : null;
#endif
            bool own = Enabled && ready && last != null && ADOBase.customLevel != null && ReferenceEquals(ADOBase.customLevel.levelData, last);
            var ed = scnEditor.instance; var hold = new HashSet<LevelEvent>(FfxReuse.RefEq<LevelEvent>.I);   // 화면의 설정 칸이 잡고 있는 이벤트는 원래처럼 새 객체로 준다(늦게 끝난 입력이 되돌린 맵에 쓰이지 않게)
            if (ed != null) { foreach (var e in ed.selectedDecorations) if (e != null) hold.Add(e); if (ed.levelEventsPanel != null && ed.levelEventsPanel.selectedEvent != null) hold.Add(ed.levelEventsPanel.selectedEvent); }
            Give(data.levelEvents, events, own, hold); Give(data.decorations, decos, own, hold); if (own) LoadFix.DecoListMoved(last.decorations, data.decorations); last = data; Undos++;
            LastUndoMs = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
#if AUTOTEST
            if (Verify) CheckRestore(was, data);
#endif
            return data;
        }
        private static void Give(List<LevelEvent> list, Rows rows, bool own, HashSet<LevelEvent> hold)
        {
            int n = list.Count, m = own ? rows.Count : 0, cur = 0, missed = 0; var old = rows.Now; var now = rows.Spare; if (now.Length < n) now = new Row[n + n / 8 + 64]; Dictionary<Dictionary<string, object>, int> find = null;
            for (int i = 0; i < n; i++)
            {
                var c = list[i]; var d = dataRef(c); int j = -1;
                if (cur < m && ReferenceEquals(dataRef(old[cur].Copy), d)) j = cur;
                else
                {
                    for (int k = cur + 1; k < m && k <= cur + 8; k++) if (ReferenceEquals(dataRef(old[k].Copy), d)) { j = k; break; }
                    if (j < 0 && m > 0 && ++missed > 16)
                    {
                        if (find == null) { find = new Dictionary<Dictionary<string, object>, int>(m, FfxReuse.RefEq<Dictionary<string, object>>.I); for (int k = 0; k < m; k++) find[dataRef(old[k].Copy)] = k; }
                        if (!find.TryGetValue(d, out j)) j = -1;
                    }
                }
                LevelEvent live = null;
                if (j >= 0)
                {
                    cur = j + 1; ref Row r = ref old[j]; var e = r.Live;
                    if (e != null && ReferenceEquals(c.disabled, r.Copy.disabled) && c.eventType == r.Copy.eventType && ReferenceEquals(c.info, r.Copy.info) && Holds(ref r, e) && !e.isFake && !hold.Contains(e))
                    { live = e; r.Live = null; live.floor = c.floor; live.active = c.active; live.visible = c.visible; live.locked = c.locked; Kept++; }
                }
                if (live == null) { live = c.Copy(); Given++; }
                now[i] = Make(live, c); list[i] = live;
            }
            if (rows.Spare.Length > n) Array.Clear(now, n, now.Length - n);
            rows.Now = now; rows.Spare = old; rows.Count = n; if (old.Length > 0) Array.Clear(old, 0, old.Length);
        }

        internal static string State() { return "켬 " + Enabled + " 준비 " + ready + (Why.Length > 0 ? " (" + Why + ")" : "") + ", 저장 " + Saves + "번(마지막 " + LastSaveMs.ToString("F1") + "ms): 그대로 " + Same + " 자리만 " + Moved + " 새로 " + Fresh + ", 되돌리기 " + Undos + "번(마지막 " + LastUndoMs.ToString("F1") + "ms): 지금 것 " + Kept + " 새로 " + Given
#if AUTOTEST
            + (Verify ? ", 대조 " + Checked + "번 다름 " + Odd + (OddAt.Length > 0 ? " [" + OddAt + "]" : "") : "")
#endif
            ; }

#if AUTOTEST
        internal static bool Verify, Bend; internal static long Checked, Odd; internal static string OddAt = "";
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<LevelData, LevelData> truth = new System.Runtime.CompilerServices.ConditionalWeakTable<LevelData, LevelData>();   // 저장본 -> 원래 방식으로 따로 복사한 것
        private static bool SameEvent(LevelEvent a, LevelEvent b, out string why)
        {
            why = null; if (a.floor != b.floor) why = "타일"; else if (a.eventType != b.eventType || !ReferenceEquals(a.info, b.info)) why = "종류"; else if (a.active != b.active || a.visible != b.visible || a.locked != b.locked) why = "표시"; else if (a.isFake != b.isFake || a.realEvents.Count != b.realEvents.Count) why = "가짜";
            else
            {
                var x = a.GetData(); var y = b.GetData(); if (x.Count != y.Count || a.disabled.Count != b.disabled.Count) why = "값 수";
                else
                {
                    using (var p = x.GetEnumerator()) using (var q = y.GetEnumerator()) while (p.MoveNext() && q.MoveNext()) if (p.Current.Key != q.Current.Key || !(ReferenceEquals(p.Current.Value, q.Current.Value) || p.Current.Value != null && p.Current.Value.Equals(q.Current.Value))) { why = "값 " + p.Current.Key; return false; }
                    using (var p = a.disabled.GetEnumerator()) using (var q = b.disabled.GetEnumerator()) while (p.MoveNext() && q.MoveNext()) if (p.Current.Key != q.Current.Key || p.Current.Value != q.Current.Value) { why = "꺼짐 " + p.Current.Key; return false; }
                }
            }
            return why == null;
        }
        private static void Compare(string name, LevelData a, LevelData b)
        {
            Checked++; string why = null; int odd = 0;
            foreach (var pair in new[] { (name + " 이벤트", (List<LevelEvent>)a.levelEvents, (List<LevelEvent>)b.levelEvents), (name + " 장식", a.decorations, b.decorations) })
            {
                if (pair.Item2.Count != pair.Item3.Count) { odd++; why = why ?? pair.Item1 + " 수 " + pair.Item2.Count + "/" + pair.Item3.Count; continue; }
                for (int i = 0; i < pair.Item2.Count; i++) if (!SameEvent(pair.Item2[i], pair.Item3[i], out var w)) { odd++; why = why ?? pair.Item1 + " " + i + " " + w; }
            }
            if (a.angleData.Count != b.angleData.Count || a.pathData != b.pathData || !System.Linq.Enumerable.SequenceEqual(a.angleData, b.angleData)) { odd++; why = why ?? name + " 길"; }
            if (odd > 0) { Odd++; if (OddAt.Length < 300) OddAt += (OddAt.Length > 0 ? "; " : "") + why + " (" + odd + ")"; }
        }
        private static void CheckCopy(LevelData src, LevelData c)
        {
            var o = src.Copy(); if (Bend && c.levelEvents.Count > 0) c.levelEvents[c.levelEvents.Count / 2].floor++;   // 일부러 틀리게
            Compare("저장", o, c); truth.Remove(c); truth.Add(c, o);
        }
        private static LevelData Shadow(LevelData c) { if (!truth.TryGetValue(c, out var o)) return null; Compare("보관", o, c); return o; }   // 저장한 뒤로 아무도 고치지 않았나
        private static void CheckRestore(LevelData was, LevelData now) { if (was != null) Compare("되돌림", was, now); foreach (var e in now.levelEvents) if (e.realEvents.Count != 0) { Odd++; break; } }
        internal static string LevelHash()
        {
            unchecked
            {
                var d = ADOBase.customLevel.levelData; long h = 17; foreach (var a in d.angleData) h = h * 31 + a.GetHashCode(); h = h * 31 + (d.pathData ?? "").GetHashCode();
                foreach (var l in new List<LevelEvent>[] { d.levelEvents, d.decorations }) foreach (var e in l)
                { h = h * 31 + e.floor; h = h * 31 + (int)e.eventType * 8 + (e.active ? 1 : 0) + (e.visible ? 2 : 0) + (e.locked ? 4 : 0); foreach (var k in e.GetData()) h = h * 31 + k.Key.GetHashCode() + (k.Value == null ? 0 : k.Value.GetType().IsValueType || k.Value is string || k.Value.GetType().FullName.StartsWith("System.Tuple") ? k.Value.GetHashCode() : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(k.Value)) * 7L; foreach (var k in e.disabled) h = h * 31 + k.Key.GetHashCode() + (k.Value ? 1 : 0); }
                return h.ToString("X16") + " 이벤트 " + d.levelEvents.Count + " 장식 " + d.decorations.Count + " 타일 " + ADOBase.lm.listFloors.Count;
            }
        }
#endif
    }
}
