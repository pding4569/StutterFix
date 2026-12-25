using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using System.Threading.Tasks;
using ADOFAI;
using HarmonyLib;

namespace StutterFix
{
    internal static class ParallelDecode
    {
        internal static bool Enabled = true;
        internal static string Last = "";
        private const int MinEvents = 4000;
        internal static int MaxLanes = 6;

        [ThreadStatic] private static Context workerContext;
        internal static bool OnWorker => workerContext != null;
        [ThreadStatic] private static Batch made;

        private static MethodBase[] guarded;
        private static MethodInfo componentsMigration;
        private static bool takePatched, eventReadsPatched, migrationBypassed;
#if AUTOTEST
        internal static bool Compare;
#endif

        internal static void Install(Harmony h)
        {
            try
            {
                var decode = AccessTools.Method(typeof(LevelData), "Decode",
                    new[] { typeof(Dictionary<string, object>), typeof(LoadResult).MakeByRefType() });
                var eventArgs = new[] { typeof(Dictionary<string, object>), typeof(string), typeof(bool) };
                var evDecode = AccessTools.Method(typeof(LevelEvent), "Decode", eventArgs);
                var ctor = AccessTools.Constructor(typeof(LevelEvent), new[] { typeof(Dictionary<string, object>) });
                var defaults = AccessTools.Method(typeof(LevelEvent), "FixDefaultValues");
                var pro = AccessTools.PropertyGetter(typeof(LevelEvent), "enableProEvents");
                var taro = AccessTools.PropertyGetter(typeof(LevelEventInfo), "taroDLCCheck");
                guarded = new MethodBase[] { decode, evDecode, ctor, defaults, pro, taro };
                foreach (var method in guarded)
                    if (method == null) throw new MissingMethodException("LevelData / LevelEvent.Decode");
                componentsMigration = Array.Find(typeof(LevelEvent).GetMethods(AccessTools.all),
                    m => m.Name.StartsWith("<Decode>g__MigrateComponentsObject|", StringComparison.Ordinal)
                        && m.ReturnType == typeof(void));

                h.Hook(decode, prefix: new HarmonyMethod(typeof(ParallelDecode), nameof(DecodePrefix)) { priority = Priority.Last },
                    transpiler: new HarmonyMethod(typeof(ParallelDecode), nameof(DecodeTranspiler)),
                    finalizer: new HarmonyMethod(typeof(ParallelDecode), nameof(DecodeFinalizer)));
                h.Hook(evDecode, transpiler: new HarmonyMethod(typeof(ParallelDecode), nameof(EventTranspiler)));
                if (!takePatched || !eventReadsPatched) throw new InvalidOperationException("Decode IL");
                Lg.I("[맵 파일 읽기] 여러 코어로 이벤트 만들기 설치");
            }
            catch (Exception ex) { Enabled = false; Lg.I("[맵 파일 읽기] 여러 코어로 이벤트 만들기 설치 실패: " + ex.Message); }
        }

        public static IEnumerable<CodeInstruction> DecodeTranspiler(IEnumerable<CodeInstruction> ins)
        {
            takePatched = false;
            var ctor = AccessTools.Constructor(typeof(LevelEvent), new[] { typeof(Dictionary<string, object>) });
            var take = AccessTools.Method(typeof(ParallelDecode), nameof(Take));
            foreach (var c in ins)
            {
                if (c.opcode == OpCodes.Newobj && Equals(c.operand, ctor))
                {
                    takePatched = true;
                    c.opcode = OpCodes.Call; c.operand = take;
                }
                yield return c;
            }
        }

        public static IEnumerable<CodeInstruction> EventTranspiler(IEnumerable<CodeInstruction> ins, ILGenerator il)
        {
            eventReadsPatched = migrationBypassed = false;
            bool proPatched = false, taroPatched = false, infoPatched = false;
            var pro = AccessTools.PropertyGetter(typeof(LevelEvent), "enableProEvents");
            var taro = AccessTools.PropertyGetter(typeof(LevelEventInfo), "taroDLCCheck");
            var myPro = AccessTools.Method(typeof(ParallelDecode), nameof(ProEvents));
            var myTaro = AccessTools.Method(typeof(ParallelDecode), nameof(TaroCheck));
            var info = AccessTools.Field(typeof(GCS), "levelEventsInfo");
            var myInfo = AccessTools.Method(typeof(ParallelDecode), nameof(EventInfo));
            var isWorker = AccessTools.PropertyGetter(typeof(ParallelDecode), nameof(OnWorker));
            foreach (var c in ins)
            {
                if (c.Calls(pro)) { c.opcode = OpCodes.Call; c.operand = myPro; proPatched = true; }
                else if (c.Calls(taro)) { c.opcode = OpCodes.Call; c.operand = myTaro; taroPatched = true; }
                else if (c.opcode == OpCodes.Ldsfld && Equals(c.operand, info))
                { c.opcode = OpCodes.Call; c.operand = myInfo; infoPatched = true; }
                else if (componentsMigration != null && c.Calls(componentsMigration) && c.blocks.Count == 0)
                {
                    // For eligible events the raw components key is absent, so the
                    // migration has no result. Skip its live scnGame read on workers.
                    var check = new CodeInstruction(OpCodes.Call, isWorker);
                    c.MoveLabelsTo(check);
                    var call = il.DefineLabel();
                    var end = il.DefineLabel();
                    AddLabel(c, call);
                    yield return check;
                    yield return new CodeInstruction(OpCodes.Brfalse, call);
                    int args = componentsMigration.GetParameters().Length + (componentsMigration.IsStatic ? 0 : 1);
                    for (int i = 0; i < args; i++) yield return new CodeInstruction(OpCodes.Pop);
                    yield return new CodeInstruction(OpCodes.Br, end);
                    yield return c;
                    var resume = new CodeInstruction(OpCodes.Nop);
                    AddLabel(resume, end);
                    yield return resume;
                    migrationBypassed = true;
                    continue;
                }
                yield return c;
            }
            eventReadsPatched = proPatched && taroPatched && infoPatched;
        }

        // UMM Harmony's label list names the mscorlib facade type.
        private static void AddLabel(CodeInstruction instruction, Label label)
            => ((System.Collections.IList)AccessTools.Field(typeof(CodeInstruction), "labels").GetValue(instruction)).Add(label);

        public static bool ProEvents() => workerContext?.Pro ?? LevelEvent.enableProEvents;
        public static Dictionary<string, LevelEventInfo> EventInfo() => workerContext?.Info ?? GCS.levelEventsInfo;

        public static bool TaroCheck(LevelEventInfo info)
        {
            var context = workerContext;
            return context == null ? info.taroDLCCheck : context.Official || context.Installed || !info.taroDLC;
        }

        public static LevelEvent Take(Dictionary<string, object> dict)
        {
            if (made != null && dict != null && made.Events.TryGetValue(dict, out var ev))
            {
                made.Events.Remove(dict);
                if (made.Fixups != null && made.Fixups.TryGetValue(dict, out var copy))
                {
                    // 원래 FixDefaultValues 가 이 사전에 했을 덧붙이기를 같은 순서로(사본은 원래 사전 복사 뒤 덧붙이기만 했다)
                    made.Fixups.Remove(dict);
#if AUTOTEST
                    Dictionary<string, object> before = made.CompareEvents ? new Dictionary<string, object>(dict, dict.Comparer) : null;
#endif
                    foreach (var kv in copy) if (!dict.ContainsKey(kv.Key)) dict.Add(kv.Key, kv.Value);
#if AUTOTEST
                    if (before != null)
                    {
                        // 원래 길: 원래 사전에 new LevelEvent 를 하면 사전이 어떻게 바뀌는지와 키 순서·값까지 대조
                        try { new LevelEvent(before); } catch { }
                        bool same = before.Count == dict.Count;
                        if (same) { using (var x = before.GetEnumerator()) using (var y = dict.GetEnumerator()) while (x.MoveNext() && y.MoveNext()) if (x.Current.Key != y.Current.Key || !Equals(x.Current.Value, y.Current.Value)) { same = false; break; } }
                        made.FixChecked++; if (!same) made.FixDiff++;
                    }
#endif
                }
#if AUTOTEST
                if (made.CompareEvents) CompareEvent(made, dict, ev);
#endif
                return ev;
            }
            return new LevelEvent(dict);
        }

        internal static bool CopyFailHitbox = true;
        private sealed class RefDict : IEqualityComparer<Dictionary<string, object>>
        {
            internal static readonly RefDict I = new RefDict();
            public bool Equals(Dictionary<string, object> a, Dictionary<string, object> b) => ReferenceEquals(a, b);
            public int GetHashCode(Dictionary<string, object> o) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(o);
        }

        internal sealed class Context
        {
            internal readonly bool Pro, Official, Installed, BypassComponents;
            internal readonly Dictionary<string, LevelEventInfo> Info;
            private readonly int infoCount;
            internal readonly CultureInfo Culture;
            internal Context(bool pro, bool official, bool installed)
            {
                Pro = pro; Official = official; Installed = installed;
                BypassComponents = migrationBypassed;
                Info = GCS.levelEventsInfo;
                infoCount = Info.Count;
                Culture = CultureInfo.CurrentCulture;
            }

            internal bool Matches(Context other) => other != null && Pro == other.Pro && Official == other.Official
                && Installed == other.Installed && BypassComponents == other.BypassComponents
                && ReferenceEquals(Info, other.Info) && infoCount == other.infoCount && ReferenceEquals(Culture, other.Culture);
        }

        internal static Context Capture(bool customDestination = false)
        {
            if (!Enabled || !takePatched || !eventReadsPatched || guarded == null || GCS.levelEventsInfo == null) { CaptureWhy = "base " + Enabled + takePatched + eventReadsPatched + (guarded != null) + (GCS.levelEventsInfo != null); return null; }
            foreach (var method in guarded)
                if (ForeignPatch(method)) { CaptureWhy = "foreign " + method.Name + " by " + ForeignOwner; return null; }
            if (componentsMigration != null && ForeignPatch(componentsMigration)) { CaptureWhy = "foreign components"; return null; }
            if (customDestination)
            {
                // GcControl may intern property dictionary keys in-place at LoadLevel.
                // Complete that work before speculative readers can touch the table.
                KeyIntern.Ensure();
                if (!KeyIntern.EventsReady) { CaptureWhy = "keyintern"; return null; }
            }

            bool official = !customDestination && ADOBase.isOfficialLevel;
            var neo = NeoCosmosManager.instance;
            if (!official && neo == null) { CaptureWhy = "neo null"; return null; }
            CaptureWhy = "ok";
            bool pro = customDestination
                ? Persistence.enableProEvents || (UnityEngine.Application.isEditor && !RDC.hideProEvents)
                : LevelEvent.enableProEvents;
            return new Context(pro, official, neo != null && neo.installed);
        }

        private static bool ForeignPatch(MethodBase method)
        {
            var patches = Harmony.GetPatchInfo(method);
            if (patches == null) return false;
            foreach (var group in new[] { patches.Prefixes, patches.Postfixes, patches.Transpilers, patches.Finalizers })
                foreach (var patch in group)
                {
                    if (patch.owner.StartsWith("StutterFix", StringComparison.OrdinalIgnoreCase)) continue;
                    // Quartz 3.0.7 LevelData.Decode: 앞에서 편집기 저장 막기 표시만 지우고 뒤에서 저장 단추를 새로 고침(맵 사전·이벤트는 건드리지 않음, 12-15 확인)
                    var type = patch.PatchMethod?.DeclaringType?.FullName;
                    if (type == "Quartz.Features.Interop.StrippedLevelSaveGuard+DecodePatch" && group != patches.Transpilers) continue;
                    if (!Foreign.Yield("이벤트 여러 코어 풀기", method, patch.owner)) continue;
                    ForeignOwner = patch.owner + ":" + type; return true;
                }
            return false;
        }

        private static List<object> Items(Dictionary<string, object> dom, string key)
            => dom.TryGetValue(key, out var value) ? value as List<object> : null;

        private static bool Eligible(Dictionary<string, object> dict, Context context, bool modernTarget, out bool copy)
        {
            copy = false;
            if (dict == null || !dict.TryGetValue("eventType", out var value) || !(value is string name)
                || !context.Info.TryGetValue(name, out var info) || info?.propertiesInfo == null)
                return false;
            if (info.propertiesInfo.ContainsKey("components")
                && (!context.BypassComponents || (!modernTarget && dict.TryGetValue("components", out var raw)
                    && raw is string components && components.Length != 0))) return false;

            // FixDefaultValues can change these dictionaries. Keep both the
            // speculatively published DOM and the failure path untouched.
            switch (info.type)
            {
                case LevelEventType.AddDecoration:
                    // failHitbox 가 있고 hitbox 가 없으면 FixDefaultValues 가 hitbox 를 덧붙인다(TryAdd, 맨 끝). 작업 스레드는 사본으로 만들고
                    // 메인이 받을 때(Take) 같은 키를 같은 순서로 원래 사전에 붙인다. 이전에는 빠져서 Arche 장식 2만 8천 개가 메인에서 만들어졌다.
                    if (!dict.ContainsKey("decorationImage") || !dict.ContainsKey("parallax")) return false;
                    copy = CopyFailHitbox && dict.ContainsKey("failHitbox") && !dict.ContainsKey("hitbox");
                    return CopyFailHitbox || !dict.ContainsKey("failHitbox");
                case LevelEventType.AddText: return dict.ContainsKey("parallax");
                case LevelEventType.CustomBackground:
                case LevelEventType.BackgroundSettings: return dict.ContainsKey("scalingRatio");
                case LevelEventType.ScalePlanets:
                    return !dict.TryGetValue("targetPlanet", out var planet) || !Equals(planet, "Both");
                default: return true;
            }
        }

        internal sealed class Batch
        {
            internal readonly Dictionary<Dictionary<string, object>, LevelEvent> Events;
            internal Dictionary<Dictionary<string, object>, Dictionary<string, object>> Fixups;
            internal readonly string Summary;
            internal readonly bool RequiresCurrentLevel;
#if AUTOTEST
            internal bool CompareEvents;
            internal int Compared, Taken, Differences, FixChecked, FixDiff;
            internal string FirstDifference;
#endif
            internal Batch(Dictionary<Dictionary<string, object>, LevelEvent> events, string summary, bool requiresCurrentLevel)
            { Events = events; Summary = summary; RequiresCurrentLevel = requiresCurrentLevel; }
        }

        internal static string BuildWhy = "", CaptureWhy = "", ForeignOwner = "";
#if AUTOTEST
        internal static bool SampleWorker;   // (시험) 이벤트를 만드는 스레드 하나를 표본으로 잰다: sfield 로 켜고 profsamp end 로 끝낸다
#endif
        internal static Batch Build(Dictionary<string, object> dom, Context context, CancellationToken cancellation, bool allowModernTarget)
        {
            if (dom == null || context == null) { BuildWhy = "dom/context null " + (dom == null) + "/" + (context == null); return null; }
            if (!dom.TryGetValue("settings", out var rawSettings) || !(rawSettings is Dictionary<string, object> settings)) { BuildWhy = "settings " + (rawSettings?.GetType().Name ?? "null"); return null; }
            bool modernTarget = allowModernTarget && settings.TryGetValue("version", out var version)
                && version is int v && v >= 13 && v <= 19;
            var actions = Items(dom, "actions");
            var decorations = Items(dom, "decorations");
            int actionCount = actions?.Count ?? 0;
            int total = actionCount + (decorations?.Count ?? 0);
            if (total < MinEvents) { BuildWhy = "total " + total + " actions " + (dom.TryGetValue("actions", out var ra) ? ra?.GetType().Name : "none"); return null; }

            long t0 = Stopwatch.GetTimestamp();
            var results = new LevelEvent[total];
            var copies = new Dictionary<string, object>[total];
            int next = 0, failed = 0;
            int lanes = Math.Max(1, Math.Min(MaxLanes, Environment.ProcessorCount - 1));
            Parallel.For(0, lanes, new ParallelOptions { MaxDegreeOfParallelism = lanes, CancellationToken = cancellation }, lane =>
            {
                var previousCulture = CultureInfo.CurrentCulture;
                workerContext = context;
                try
                {
                    CultureInfo.CurrentCulture = context.Culture;
#if AUTOTEST
                    if (SampleWorker && lane == 0) Lg.I("[이벤트 표본] " + ProfSamp.Begin("2500 native full max=100000"));
#endif
                    while (true)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        int start = Interlocked.Add(ref next, 256) - 256;
                        if (start >= total) return;
                        int end = Math.Min(start + 256, total);
                        for (int i = start; i < end; i++)
                        {
                            var dict = (i < actionCount ? actions[i] : decorations[i - actionCount]) as Dictionary<string, object>;
                            if (!Eligible(dict, context, modernTarget, out bool copy)) continue;
                            try
                            {
                                if (copy) { var c = new Dictionary<string, object>(dict, dict.Comparer); results[i] = new LevelEvent(c); copies[i] = c; }
                                else results[i] = new LevelEvent(dict);
                            }
                            catch { Interlocked.Increment(ref failed); }
                        }
                    }
                }
                finally
                {
                    CultureInfo.CurrentCulture = previousCulture;
                    DecodeFix.ClearWorkerCache();
                    workerContext = null;
                }
            });

            var map = new Dictionary<Dictionary<string, object>, LevelEvent>(total);
            Dictionary<Dictionary<string, object>, Dictionary<string, object>> fix = null;
            for (int i = 0; i < total; i++)
            {
                if ((i & 255) == 0) cancellation.ThrowIfCancellationRequested();
                if (results[i] != null)
                {
                    var d = (Dictionary<string, object>)(i < actionCount ? actions[i] : decorations[i - actionCount]);
                    map[d] = results[i];
                    if (copies[i] != null) (fix ?? (fix = new Dictionary<Dictionary<string, object>, Dictionary<string, object>>(RefDict.I)))[d] = copies[i];
                }
            }
            if (map.Count == 0) { BuildWhy = "map 0 of " + total + " failed " + failed; return null; }
            BuildWhy = "ok";
            double ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
            return new Batch(map, $"이벤트 {map.Count}/{total}개 여러 코어({lanes}개)로 {ms:F0}ms, 실패 {failed}개" + (fix != null ? ", 사본 " + fix.Count + "개" : ""), modernTarget) { Fixups = fix };
        }

        public static void DecodePrefix(LevelData __instance, Dictionary<string, object> __0, out Batch __state)
        {
            __state = made;
            made = null; Last = "";
            if (!Enabled || __0 == null) return;
            try
            {
                var context = Capture();
                if (context == null) return;
                bool currentLevel = ReferenceEquals(scnGame.instance?.levelData, __instance);
                if (!FastJson.TakePreparedEvents(__0, context, currentLevel, out var batch))
                {
                    if ((Items(__0, "actions")?.Count ?? 0) + (Items(__0, "decorations")?.Count ?? 0) < MinEvents) return;
#if AUTOTEST
                    long start = Stopwatch.GetTimestamp();
#endif
                    batch = FastJson.WaitFor(Task.Run(() => Build(__0, context, default, currentLevel)));
#if AUTOTEST
                    FastJson.RecordDecodeWait(start, false);
#endif
                }
                if (batch == null) return;
#if AUTOTEST
                batch.CompareEvents = Compare;
#endif
                made = batch;
                Last = batch.Summary;
            }
            catch (Exception ex) { Lg.I("[맵 파일 읽기] 여러 코어로 이벤트 만들기 실패, 원래대로: " + ex.Message); }
        }

        public static Exception DecodeFinalizer(Batch __state, Exception __exception)
        {
#if AUTOTEST
            if (made?.CompareEvents == true)
                Lg.I($"[맵 파일 읽기 검증] 이벤트 {made.Compared}개 대조, 다름 {made.Differences}개, 처음 {made.FirstDifference ?? "없음"}, 사본 사전 덧붙이기 {made.FixChecked}개 대조 다름 {made.FixDiff}개");
#endif
            if (made != null && made.Events.Count > 0 && __exception == null) Last += ", 쓰이지 않음 " + made.Events.Count + "개";
            made = __state;
            return __exception;
        }

#if AUTOTEST
        // 자동 시험: 미리 만든 것과 같은 사전으로 차례로 다시 만든 것이 같은가(종류·타일·켜짐·데이터·끈 속성)
        private static void CompareEvent(Batch batch, Dictionary<string, object> dict, LevelEvent actual)
        {
            int i = batch.Taken++;
            if (i > 3000 && i % 37 != 0) return;
            batch.Compared++;
            string why;
            try { why = Same(actual, new LevelEvent(new Dictionary<string, object>(dict))); }
            catch (Exception ex) { why = ex.GetType().Name; }
            if (why == null) return;
            batch.Differences++;
            if (batch.FirstDifference == null) batch.FirstDifference = "#" + i + " " + why;
        }

        private static readonly FieldInfo dataF = AccessTools.Field(typeof(LevelEvent), "data");
        private static string Same(LevelEvent a, LevelEvent b)
        {
            if (a.eventType != b.eventType) return "종류";
            if (a.floor != b.floor || a.active != b.active || a.visible != b.visible || a.locked != b.locked) return "타일·켜짐";
            if (!ReferenceEquals(a.info, b.info)) return "정보";
            var da = dataF.GetValue(a) as Dictionary<string, object>; var db = dataF.GetValue(b) as Dictionary<string, object>;
            if ((da == null) != (db == null) || (da != null && da.Count != db.Count)) return "데이터 수";
            if (da != null)
            {
                var ka = new List<string>(da.Keys); var kb = new List<string>(db.Keys);
                for (int k = 0; k < ka.Count; k++)
                {
                    if (ka[k] != kb[k]) return "데이터 순서 " + ka[k];
                    if (!ValueEq(da[ka[k]], db[kb[k]])) return "데이터 " + ka[k];
                }
            }
            if ((a.disabled == null) != (b.disabled == null) || (a.disabled != null && a.disabled.Count != b.disabled.Count)) return "끈 속성 수";
            if (a.disabled != null) foreach (var kv in a.disabled) { bool v; if (!b.disabled.TryGetValue(kv.Key, out v) || v != kv.Value) return "끈 속성 " + kv.Key; }
            return null;
        }

        private static bool ValueEq(object x, object y)
        {
            if (x == null || y == null) return x == null && y == null;
            if (x.GetType() != y.GetType()) return false;
            if (x is float xf) return BitConverter.SingleToInt32Bits(xf) == BitConverter.SingleToInt32Bits((float)y);
            if (x is UnityEngine.Vector2 xv)
            {
                var yv = (UnityEngine.Vector2)y;
                return BitConverter.SingleToInt32Bits(xv.x) == BitConverter.SingleToInt32Bits(yv.x)
                    && BitConverter.SingleToInt32Bits(xv.y) == BitConverter.SingleToInt32Bits(yv.y);
            }
            if (ReferenceEquals(x, y) || x.Equals(y)) return true;
            var lx = x as System.Collections.IList; var ly = y as System.Collections.IList;
            if (lx != null && ly != null)
            {
                if (lx.Count != ly.Count) return false;
                for (int i = 0; i < lx.Count; i++) if (!ValueEq(lx[i], ly[i])) return false;
                return true;
            }
            var dx = x as System.Collections.IDictionary; var dy = y as System.Collections.IDictionary;
            if (dx != null && dy != null)
            {
                if (dx.Count != dy.Count) return false;
                foreach (System.Collections.DictionaryEntry e in dx) if (!dy.Contains(e.Key) || !ValueEq(e.Value, dy[e.Key])) return false;
                return true;
            }
            return x.GetType() == y.GetType() && x.ToString() == y.ToString();   // 직렬화 객체 등: 같은 문자열이면 같다고 본다
        }

#endif
    }
}
