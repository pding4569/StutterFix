using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using ADOFAI;
using HarmonyLib;
using Unity.Collections.LowLevel.Unsafe;

namespace StutterFix
{
    // 재생 준비(scnGame.PrepVfx)와 효과 되살리기에서 결과에 쓰이지 않는 일과 메모리를 기다리는 시간을 줄인다 (2026-12-29).
    //  1. PrepVfx 는 타일마다 그 타일의 이벤트 목록·되풀이 표·조건 표를 새로 만들고 이벤트 전부에서 "bgImage" 를 찾는다. 만든 것은 배경 그림이 있는 이벤트에만 쓰이는데
    //     그런 이벤트는 맵에 0~9개다(DD 17만 1천 개 중 2개). 배경 그림 이벤트가 있는 타일만 원래대로 하고 나머지 타일은 그 부분을 건너뛴다.
    //     어떤 이벤트에 배경 그림이 있는지는 같은 재생의 효과 붙이기가 "이벤트가 모두 그대로" 라고 확인했을 때만 지난 답을 쓴다. 아니면 처음부터 훑는다.
    //  2. 타일마다 새로 만들던 조건 목록(9칸)은 하나를 다시 쓴다. 게임은 그 자리에서 읽기만 한다.
    //  3. 효과·이벤트 수십만 개를 차례로 읽는 반복은 거의 다 메모리를 기다린다: 앞으로 읽을 32개를 한꺼번에 불러 기다림을 겹친다(값은 읽지도 쓰지도 않는다).
    //  4. 타일 아이콘마다 설정(속도 변화 움직임)을 저장 사전에서 찾던 것은 타일을 다시 입히는 동안 한 번만 찾는다.
    // PrepVfx 와 그 안의 람다가 확인한 것과 같을 때만 1·2 를 한다(GameShape.Split).
    internal static unsafe class PrepLean
    {
        internal static bool Enabled = true, AheadOn = true, IconOn = true; internal static long Skipped, Scans, Uses;
        private static List<LevelEvent> source; private static int count; private static bool known, fresh, on;
        private static readonly HashSet<LevelEvent> pictured = new HashSet<LevelEvent>(FfxReuse.RefEq<LevelEvent>.I);
        private static readonly Dictionary<int, List<LevelEvent>> at = new Dictionary<int, List<LevelEvent>>();
        private static readonly List<HashSet<ffxPlusBase>> conds = new List<HashSet<ffxPlusBase>>(9) { null, null, null, null, null, null, null, null, null };

        internal static void Install(Harmony h)
        {
            try
            {
                if (GameShape.Split) h.Hook(AccessTools.Method(typeof(scnGame), "PrepVfx", new[] { typeof(List<scrFloor>), typeof(int), typeof(List<LevelEvent>), typeof(bool) }), transpiler: new HarmonyMethod(typeof(PrepLean), nameof(Il)));
            }
            catch (Exception e) { Lg.I("[재생 준비 덜기] 쓰지 않음: " + (e.InnerException ?? e).Message); }
#if AUTOTEST
            var after = new HarmonyMethod(typeof(PrepLean), nameof(Record)); after.priority = Priority.First;
            h.Hook(AccessTools.Method(typeof(scnGame), "PrepVfx", new[] { typeof(List<scrFloor>), typeof(int), typeof(List<LevelEvent>), typeof(bool) }), postfix: after);
#endif
            try { h.Hook(AccessTools.Method(typeof(scrFloor), "UpdateIconSprite"), transpiler: new HarmonyMethod(typeof(PrepLean), nameof(IconIl))); }
            catch (Exception e) { Lg.I("[재생 준비 덜기] 아이콘 설정은 원래대로: " + (e.InnerException ?? e).Message); }
        }
        internal static void Forget() { source = null; known = fresh = on = false; pictured.Clear(); at.Clear(); for (int i = 0; i < 9; i++) conds[i] = null; }

        public static IEnumerable<CodeInstruction> Il(IEnumerable<CodeInstruction> code)
        {
            var l = new List<CodeInstruction>(code); var ev = new List<int>(); int sets = -1, n = 0, seq = -1; var mine = typeof(PrepLean);
            for (int i = 0; i < l.Count; i++)
            {
                if (l[i].opcode == OpCodes.Ldarg_2) ev.Add(i);
                if (l[i].operand is MethodInfo m && m.Name == "GetFloorConditionalEvents") { sets = i; n++; }
            }
            if (ev.Count != 4 || n != 1) throw new InvalidOperationException("PrepVfx 모양이 다름 " + ev.Count + "/" + n);
            for (int i = ev[3]; i < ev[3] + 8; i++) if (l[i].opcode == OpCodes.Ldfld && ((FieldInfo)l[i].operand).Name == "seqID" && l[i + 1].opcode == OpCodes.Ldelem_Ref) seq = i;
            if (seq < 0) throw new InvalidOperationException("타일 이벤트 목록을 읽는 자리가 다름");
            l[sets].opcode = OpCodes.Call; l[sets].operand = AccessTools.Method(mine, nameof(Conds));
            l[seq + 1].opcode = OpCodes.Call; l[seq + 1].operand = AccessTools.Method(mine, nameof(ListAt));
            var floor = new CodeInstruction(l[seq - 1].opcode, l[seq - 1].operand);
            l.InsertRange(ev[3] + 1, new[] { floor, new CodeInstruction(OpCodes.Call, AccessTools.Method(mine, nameof(Here))) });
            l.Insert(ev[0] + 1, new CodeInstruction(OpCodes.Call, AccessTools.Method(mine, nameof(Few))));
            return l;
        }
        // 효과 붙이기가 이벤트를 다 견준 뒤. equal: 모든 이벤트가 같은 자리에 있고, 값이 바뀐 것은 changed 에 모두 들어 있다
        internal static void Compared(List<LevelEvent> events, bool equal, HashSet<LevelEvent> changed)
        {
            fresh = true; if (!known) return;
            if (!equal || !ReferenceEquals(events, source) || events.Count != count) { known = false; return; }
            if (changed != null) foreach (var e in changed) if (pictured.Contains(e) || Picture(e)) { known = false; return; }
        }
        private static bool Picture(LevelEvent e) { return e.TryGet<string>("bgImage", out var s) && !string.IsNullOrEmpty(s); }
        private static bool Scan(List<LevelEvent> events)
        {
            known = false; pictured.Clear(); at.Clear(); Scans++;
            for (int i = 0; i < events.Count; i++)
            {
                if ((i & 31) == 0) Events(events, i + 48);
                var e = events[i]; if (e == null || e.floor < 0) return false;   // 원래 방식이 예외를 낼 자리: 원래대로
                if (Picture(e)) { pictured.Add(e); if (!at.ContainsKey(e.floor)) at[e.floor] = new List<LevelEvent>(); }
            }
#if AUTOTEST
            if (Bend && at.Count != 0) foreach (var k in new List<int>(at.Keys)) { at.Remove(k); break; }   // 일부러 틀리게: 배경 그림 타일 하나를 빠뜨린다
#endif
            if (at.Count != 0) for (int i = 0; i < events.Count; i++) if (at.TryGetValue(events[i].floor, out var l)) l.Add(events[i]);
            source = events; count = events.Count; return known = true;
        }
        // "이벤트가 있나" 를 처음 묻는 자리: 표를 쓸 수 있으면 없다고 답해 타일마다 목록을 만들지 않게 한다
        public static List<LevelEvent> Few(List<LevelEvent> events)
        {
            on = false; if (events == null || !Enabled) { fresh = false; return events; }
            bool use = known && fresh && ReferenceEquals(events, source) && events.Count == count; fresh = false;
            if (!use && !Scan(events)) return events;
            on = true; Uses++; return null;
        }
        public static List<LevelEvent> Here(List<LevelEvent> events, scrFloor floor)
        {
            if (!on) return events; if (at.Count != 0 && at.ContainsKey(floor.seqID)) return events;
            Skipped++; return null;
        }
        public static List<LevelEvent> ListAt(List<LevelEvent>[] lists, int seq) { var l = lists[seq]; return l == null && on && at.TryGetValue(seq, out var mine) ? mine : l; }
        public static IReadOnlyList<HashSet<ffxPlusBase>> Conds(scrFloor f)
        {
            var l = Enabled ? conds : new List<HashSet<ffxPlusBase>>(9) { null, null, null, null, null, null, null, null, null };
            l[0] = f.perfectEffects; l[1] = f.earlyPerfectEffects; l[2] = f.latePerfectEffects; l[3] = f.veryEarlyEffects; l[4] = f.veryLateEffects; l[5] = f.tooEarlyEffects; l[6] = f.tooLateEffects; l[7] = f.lossEffects; l[8] = f.onCheckpointEffects;
            TileAhead.Near(TileAhead.Prep, f); var e = f.plusEffects; if (e != null && e.Count >= 4) Effects(e, 0, true);
            return l;
        }

        // ── 아이콘 ──
        private static bool iconRead, iconValue;
        internal static void NewWindow() { iconRead = false; }
        public static IEnumerable<CodeInstruction> IconIl(IEnumerable<CodeInstruction> code)
        {
            var get = AccessTools.PropertyGetter(typeof(Persistence), "animateSpeedChange"); var l = new List<CodeInstruction>(code); int n = 0;
            foreach (var c in l) if (get != null && c.operand is MethodInfo m && m == get) { c.opcode = OpCodes.Call; c.operand = AccessTools.Method(typeof(PrepLean), nameof(Animated)); n++; }
            if (n != 1) throw new InvalidOperationException("설정을 읽는 자리 " + n); return l;
        }
        public static bool Animated()
        {
            if (!TileSheet.IsOpen || !IconOn) return Persistence.animateSpeedChange;
            if (!iconRead) { iconValue = Persistence.animateSpeedChange; iconRead = true; } return iconValue;
        }

        // ── 앞당겨 부르기 ──
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern void sf_ahead(long* p, int n, int* own, int owns, int* via, int vias, int then);
        private static int state; private static AccessTools.FieldRef<List<ffxPlusBase>, ffxPlusBase[]> fxItems; private static AccessTools.FieldRef<List<LevelEvent>, LevelEvent[]> evItems;
        private static readonly int[] own = new int[8], sortOwn = new int[3], sortVia = new int[1], fxVia = new int[1], evOwn = new int[5], evVia = new int[2]; private static int seqAt, versionAt;
        internal static bool Ready()
        {
            if (state != 0) return state > 0 && AheadOn; state = -1; if (!SfNative.AheadReady) return false;
            try
            {
                Func<Type, string, int> f = (t, n) => { var x = t.GetField(n, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic); if (x == null) throw new MissingFieldException(t.Name + "." + n); return UnsafeUtility.GetFieldOffset(x); };
                var fx = typeof(ffxPlusBase); int i = 0; foreach (var n in new[] { "triggered", "sourceLevelEvent", "floorID", "crotchet", "startTime", "conditionalInfo", "runManually" }) own[i++] = f(fx, n); own[7] = 0x10;
                sortOwn[0] = f(fx, "startTime"); sortOwn[1] = f(fx, "startEffectOffset"); sortOwn[2] = sortVia[0] = f(fx, "floor"); seqAt = f(typeof(scrFloor), "seqID"); fxVia[0] = f(fx, "conditionalInfo");
                var ev = typeof(LevelEvent); evOwn[0] = evVia[0] = f(ev, "data"); evOwn[1] = evVia[1] = f(ev, "disabled"); evOwn[2] = f(ev, "floor"); evOwn[3] = f(ev, "eventType"); evOwn[4] = f(ev, "active");
                versionAt = f(typeof(Dictionary<string, object>), "_version"); if (versionAt != f(typeof(Dictionary<string, bool>), "_version")) throw new InvalidOperationException("사전 모양이 다름");
                fxItems = AccessTools.FieldRefAccess<List<ffxPlusBase>, ffxPlusBase[]>("_items"); evItems = AccessTools.FieldRefAccess<List<LevelEvent>, LevelEvent[]>("_items"); state = 1;
            }
            catch (Exception e) { Lg.I("[재생 준비 덜기] 앞당겨 부르기 안 씀: " + e.Message); }
            return state > 0 && AheadOn;
        }
        private static void Go(long* p, int n, int[] own, int[] via, int then) { fixed (int* o = own) fixed (int* v = via) sf_ahead(p, n, o, own.Length, v, via.Length, then); }
        internal static void Events(List<LevelEvent> l, int from) { int n = Math.Min(32, l.Count - from); if (n > 0 && Ready()) Go((long*)(TileRest.Address(evItems(l)) + 0x20) + from, n, evOwn, evVia, versionAt); }
        internal static void Effects(List<ffxPlusBase> l, int from, bool whole = false) { int n = Math.Min(whole ? 64 : 32, l.Count - from); if (n > 0 && Ready()) Go((long*)(TileRest.Address(fxItems(l)) + 0x20) + from, n, own, fxVia, 0x18); }
        internal static void Sorting(List<ffxPlusBase> l, int from) { int n = Math.Min(32, l.Count - from); if (n > 0 && Ready()) Go((long*)(TileRest.Address(fxItems(l)) + 0x20) + from, n, sortOwn, sortVia, seqAt); }
        internal static void Some(long* p, int n) { if (n > 0) Go(p, n, own, fxVia, 0x18); }
        internal static ffxPlusBase[] Items(List<ffxPlusBase> l) { return state > 0 || Ready() ? fxItems(l) : null; }
#if AUTOTEST
        // ── 검증: 재생 준비가 끝난 효과 전부(순서, 모든 필드, 타일의 조건 목록)를 글로 적어 켬/끔을 견준다 ──
        internal static bool Bend; internal static string RecordAs, Folder; private static readonly Dictionary<Type, FieldInfo[]> shapes = new Dictionary<Type, FieldInfo[]>();
        private static string Show(object v, Dictionary<LevelEvent, int> ids, Dictionary<ffxPlusBase, int> fx, int depth)
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            if (v == null) return "-"; if (v is string s) return s; if (v is float f) return f.ToString("R", inv); if (v is double d) return d.ToString("R", inv);
            if (v is LevelEvent e) return ids.TryGetValue(e, out int i) ? "e" + i : "e?"; if (v is ffxPlusBase x) return fx.TryGetValue(x, out int q) ? "fx" + q : "fx?" + x.GetType().Name;
            if (v is scrFloor t) return t == null ? "tile-" : "tile" + t.seqID; if (v is UnityEngine.Object o) return o == null ? "gone" : o.GetType().Name + ":" + o.name;
            if (v is UnityEngine.Vector2 w) return w.x.ToString("R", inv) + "," + w.y.ToString("R", inv); if (v is UnityEngine.Color c) return c.r.ToString("R", inv) + "," + c.g.ToString("R", inv) + "," + c.b.ToString("R", inv) + "," + c.a.ToString("R", inv);
            if (v is DG.Tweening.Tween || v is Delegate) return "~";
            if (v is System.Collections.IEnumerable l && depth < 2) { var b = new System.Text.StringBuilder("["); int n = 0; foreach (var y in l) { if (n++ == 60) { b.Append("..."); break; } b.Append(Show(y, ids, fx, depth + 1)).Append(' '); } return b.Append(n).Append(']').ToString(); }
            var ty = v.GetType(); return ty.IsPrimitive || ty.IsEnum ? Convert.ToString(v, inv) : ty.IsValueType ? v.ToString() : ty.Name;
        }
        // 시험: 배경 그림이 있는 첫 이벤트의 그림을 지우거나 되돌린다 / 그림 없는 배경 이벤트에 그림을 넣는다
        private static LevelEvent took, gave; private static object picture;
        internal static string Edit()
        {
            LevelEvent has = null, no = null; foreach (var e in scnGame.instance.events) if (e != null && e.eventType == LevelEventType.CustomBackground) { if (Picture(e)) { if (has == null) has = e; } else if (no == null) no = e; }
            AccessTools.FieldRefAccess<scnEditor, bool>("_unsavedChanges")(scnEditor.instance) = true;
            if (took != null) { took["bgImage"] = picture; took = null; if (no != null) { no["bgImage"] = picture; gave = no; } return "되돌림, 새로 넣음 " + (gave != null); }
            if (gave != null) { gave["bgImage"] = ""; gave = null; return "넣은 것 지움"; }
            if (has == null) return "그림 이벤트 없음"; picture = has["bgImage"]; has["bgImage"] = ""; took = has; return "첫 그림 지움 타일 " + has.floor;
        }
        public static void Record(List<scrFloor> floors, List<LevelEvent> events)
        {
            if (RecordAs == null || scrVfxPlus.instance == null) return; var parts = RecordAs.Split(' '); var name = parts[0]; var against = parts.Length > 1 ? parts[1] : null; RecordAs = null;
            var list = scrVfxPlus.instance.effects; var ids = new Dictionary<LevelEvent, int>(FfxReuse.RefEq<LevelEvent>.I); if (events != null) for (int i = 0; i < events.Count; i++) if (events[i] != null) ids[events[i]] = i;
            var fx = new Dictionary<ffxPlusBase, int>(FfxReuse.RefEq<ffxPlusBase>.I); for (int i = 0; i < list.Count; i++) if (!ReferenceEquals(list[i], null)) fx[list[i]] = i;
            var file = System.IO.Path.Combine(Folder, "prepfx-" + name + ".txt"); int lines = 0, back = 0;
            using (var w = new System.IO.StreamWriter(file, false))
            {
                Action<string, ffxPlusBase> line = (head, e) =>
                {
                    var t = e.GetType(); if (!shapes.TryGetValue(t, out var fs)) { var l = new List<FieldInfo>(); for (var b = t; b != null && b != typeof(ADOBase) && b != typeof(UnityEngine.MonoBehaviour); b = b.BaseType) l.AddRange(b.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)); shapes[t] = fs = l.ToArray(); }
                    var sb = new System.Text.StringBuilder(head).Append(t.Name).Append(" on=").Append(e.enabled); foreach (var f in fs) sb.Append(' ').Append(f.Name).Append('=').Append(Show(f.GetValue(e), ids, fx, 0).Replace('\n', ' ')); w.WriteLine(sb.ToString()); lines++; if (t.Name.Contains("Background")) back++;
                };
                for (int i = 0; i < list.Count; i++) if (list[i] != null) line(i + " ", list[i]);
                foreach (var f in floors)
                {
                    if (f == null) continue; var sb = new System.Text.StringBuilder("tile ").Append(f.seqID); bool any = false;
                    foreach (var set in new[] { f.perfectEffects, f.earlyPerfectEffects, f.latePerfectEffects, f.veryEarlyEffects, f.veryLateEffects, f.tooEarlyEffects, f.tooLateEffects, f.lossEffects, f.onCheckpointEffects }) { sb.Append(" |"); if (set != null) foreach (var e in set) { sb.Append(' ').Append(Show(e, ids, fx, 0)); any = true; } }
                    sb.Append(" + ").Append(f.plusEffects == null ? -1 : f.plusEffects.Count); if (any || f.plusEffects != null && f.plusEffects.Count > 0) { w.WriteLine(sb.ToString()); lines++; }
                    if (f.plusEffects != null) foreach (var e in f.plusEffects) if (e != null && !fx.ContainsKey(e)) line("t" + f.seqID + " ", e);
                }
            }
            string odd = "";
            if (against != null)
            {
                int bad = 0, total = 0; string first = "";
                using (var a = new System.IO.StreamReader(System.IO.Path.Combine(Folder, "prepfx-" + against + ".txt"))) using (var b = new System.IO.StreamReader(file))
                    for (;;) { var p = a.ReadLine(); var q = b.ReadLine(); if (p == null && q == null) break; total++; if (p == q) continue; if (bad++ < 3) { int at = 0; if (p != null && q != null) while (at < p.Length && at < q.Length && p[at] == q[at]) at++; Func<string, string> cut = z => z == null ? "없음" : z.Substring(Math.Max(0, Math.Min(at, z.Length) - 60), Math.Min(150, z.Length - Math.Max(0, Math.Min(at, z.Length) - 60))); first += "\n   " + cut(p) + "\n   " + cut(q); } }
                odd = " | " + against + " 와 다른 줄 " + bad + "/" + total + first; System.IO.File.Delete(file);
            }
            Lg.W("[재생 준비 기록] " + name + " 줄 " + lines + " 효과 " + list.Count + " 배경 " + back + " | " + State() + " | 등장 빠르게 " + FfxReuse.TrackQuick + " 목록 기억 " + FfxReuse.ListHits + " 다름 " + FfxReuse.ListOdd + odd);
        }
#endif
        internal static string State() { return "켬 " + Enabled + ", 표로 답한 준비 " + Uses + "번(훑은 것 " + Scans + "번), 건너뛴 타일 " + Skipped + ", 배경 그림 " + pictured.Count + "개 타일 " + at.Count + "개, 앞당겨 부르기 " + state + "/" + AheadOn; }
    }
}
