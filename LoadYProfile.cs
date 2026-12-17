using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using ADOFAI;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    internal static partial class LoadYProfile
    {
        private const string Owner = "StutterFix.LoadYProfile";
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        private static readonly Dictionary<MethodBase, string> roots = new Dictionary<MethodBase, string>();
        private static readonly Dictionary<MethodBase, string> methods = new Dictionary<MethodBase, string>();
        private static Harmony hooks;
        private static int stride, passes, failures;
        private static bool sawMake, meshReported, prepReported, editorProfile;
        private static uint random;
        [ThreadStatic] private static Pass current;

        internal static MethodInfo ApplyFloors => AccessTools.Method(typeof(scnGame), "ApplyEventsToFloors",
            new[] { typeof(List<scrFloor>), typeof(LevelData), typeof(scrLevelMaker), typeof(List<LevelEvent>) });
        internal static MethodInfo Prep => AccessTools.Method(typeof(scnGame), "PrepVfx",
            new[] { typeof(List<scrFloor>), typeof(int), typeof(List<LevelEvent>), typeof(bool) });

        private sealed class Pass
        {
            internal string Phase;
            internal int Number, Gen0, Depth, Region;
            internal long Start, StartAllocated, Covered;
            internal readonly Dictionary<string, Row> Rows = new Dictionary<string, Row>(StringComparer.Ordinal);
            internal Dictionary<string, Row>[] RegionRows;
            internal readonly Dictionary<LevelEventType, Row> Events = new Dictionary<LevelEventType, Row>();
            internal Sample[] Windows;
        }

        internal sealed class Row
        {
            internal int Calls, Samples, Depth;
            internal long Ticks, Max, TopTicks;
            internal bool Exact;
        }

        internal readonly struct Sample
        {
            internal readonly Row Row;
            internal readonly long Start;
            internal readonly bool Top;
            internal readonly int PreviousRegion;
            internal Sample(Row row, long start, bool top, int previousRegion = -1)
            {
                Row = row; Start = start; Top = top; PreviousRegion = previousRegion;
            }
        }

        internal static void Command(string arg)
        {
            var words = arg.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 1 && words[0] == "off") { Stop(); return; }
            if (words.Length == 1 && words[0] == "report")
            {
                Lg.I($"LOADY_PROFILE active={hooks != null} editor={editorProfile} stride={stride} passes={passes} failed_hooks={failures}");
                return;
            }
            if (words.Length == 1 && words[0] == "count") { Start(0); return; }
            if (words.Length == 2 && words[0] == "editor" &&
                int.TryParse(words[1], NumberStyles.None, Inv, out int editorStride) && editorStride >= 0 && editorStride <= 4096)
            {
                Start(editorStride, true);
                return;
            }
            if (words.Length == 2 && words[0] == "sample" &&
                int.TryParse(words[1], NumberStyles.None, Inv, out int n) && n >= 1 && n <= 4096)
            {
                Start(n);
                return;
            }
            throw new ArgumentException("loadprof count | sample <1..4096> | editor <0..4096> | report | off");
        }

        private static HarmonyMethod Hook(string name, int priority) =>
            new HarmonyMethod(typeof(LoadYProfile), name) { priority = priority };

        private static void Start(int sampleStride, bool editor = false)
        {
            Stop();
            stride = sampleStride;
            editorProfile = editor;
            passes = failures = 0;
            sawMake = meshReported = prepReported = false;
            random = 0x61C88647;
            hooks = new Harmony(Owner);
            try
            {
                if (editor)
                {
                    InstallEditorProfile();
                    return;
                }
                Root(AccessTools.Method(typeof(scrLevelMaker), "MakeLevel"), "MAKE");
                Root(ApplyFloors, "AEF");
                Root(AccessTools.Method(typeof(FloorMesh), "UpdateAllRequired"), "MESH");
                Root(Prep, "PREP_VFX");

                Add(typeof(scrLevelMaker), "path_and_clone", "InstantiateFloatFloors", "InstantiateStringFloors");
                Add(typeof(scrLevelMaker), "floor_reset", "ResetFloor");
                Add(typeof(scrLevelMaker), "floor_angle_length", "CalculateSingleFloorAngleLength", "CalculateFloorAngleLengths");
                Add(typeof(scrLevelMaker), "floor_entry_times", "CalculateFloorEntryTimes");
                Add(typeof(scrLevelMaker), "freeroam", "MakeFreeroamGrid", "ClearFreeroam");
                Add(typeof(scrFloor), "floor_awake", "Awake");
                Add(typeof(scrFloor), "floor_style", "SetTrackStyle");
                Add(typeof(scrFloor), "floor_angle", "UpdateAngle");
                Add(typeof(scrFloor), "floor_visual", "SetTileColor", "SetSortingOrder", "SetTrackColor",
                    "SetOpacity", "UpdateIconSprite", "UpdateCommentGlow", "SetFloorIcon", "SpawnPortalParticles");
                Add(typeof(scrMisc), "path_vector", "getVectorFromAngle");
                Add(typeof(FloorMesh), "mesh_update", "UpdateMesh");
                Add(typeof(FloorMesh), "mesh_generate", "GenerateMesh");
                Add(typeof(FloorMesh), "mesh_positions", "GetPositions");
                Add(typeof(MeshWarm), "mesh_warm", "Postfix");
                Add(typeof(LevelEvent), "event_lookup", "get_Item", "ContainsKey", "GetFloat", "GetString",
                    "GetInt", "GetBool", "GetTile", "GetColor", "GetNullableColor", "GetMinMaxGradient");
                Add(typeof(ffxChangeTrack), "change_track_prep", "PrepFloor");
                Add(typeof(scrVfxPlus), "vfx_reset", "Reset");
                Add(typeof(scrVfxPlus), "vfx_scrub", "ScrubToTime");
                Add(typeof(ffxSetFilterAdvancedPlus), "filter_setup", "Setup");
                Add(typeof(TypeCache), "reflection_type", "Get");
                Add(typeof(FfxReuse), "reuse_finalize", "PassFinalizer");
                Add(typeof(FfxReuse), "effect_slot", "SlotOf");

                var gameTypes = new[] { typeof(scnGame) }.Concat(typeof(scnGame).GetNestedTypes(AccessTools.all));
                foreach (var method in gameTypes.SelectMany(t => t.GetMethods(AccessTools.all | BindingFlags.DeclaredOnly)))
                    if (method.Name.Contains("<ApplyEventsToFloors>g__ApplyCoreEventsToFloors"))
                    {
                        Measure(method, "core_events");
                        Calls(method);
                    }
                foreach (var type in typeof(ffxPlusBase).Assembly.GetTypes())
                {
                    if (!typeof(ffxPlusBase).IsAssignableFrom(type)) continue;
                    Add(type, "effect_awake", "Awake");
                    Add(type, "effect_decode", "Decode");
                    Add(type, "effect_start_time", "SetStartTime");
                    Add(type, "effect_prep", "PrepVfx");
                    foreach (var decode in type.GetMethods(AccessTools.all | BindingFlags.DeclaredOnly))
                        if (decode.Name == "Decode" && !decode.IsAbstract && !decode.ContainsGenericParameters)
                            Calls(decode);
                }

                var applyEvent = AccessTools.Method(typeof(scnGame), "ApplyEvent");
                Patch(applyEvent, Hook(nameof(EventBegin), Priority.First), Hook(nameof(End), Priority.Last));
                Calls(applyEvent);
                Calls(ApplyFloors);
                Calls(Prep);
                Calls(AccessTools.Method(typeof(scrLevelMaker), "InstantiateFloatFloors"));
                Calls(AccessTools.Method(typeof(scrLevelMaker), "InstantiateStringFloors"));
                Calls(AccessTools.Method(typeof(ffxChangeTrack), "PrepFloor"));
                Calls(AccessTools.Method(typeof(ffxSetFilterAdvancedPlus), "Setup"));
                Lg.I($"LOADY_PROFILE active=true stride={stride} methods={methods.Count} failed_hooks={failures}");
            }
            catch { Stop(); throw; }
        }

        internal static void Stop()
        {
            hooks?.UnpatchAll(Owner);
            hooks = null;
            current = null;
            editorProfile = false;
            roots.Clear();
            methods.Clear();
            exactEditorRows.Clear();
        }

        private static void Root(MethodInfo method, string phase)
        {
            if (method == null) throw new MissingMethodException(phase);
            roots.Add(method, phase);
            if (!Patch(method, Hook(nameof(RootBegin), Priority.First), Hook(nameof(RootEnd), Priority.Last)))
                throw new InvalidOperationException("LOADY_PROFILE root " + phase);
        }

        private static void Add(Type type, string metric, params string[] names)
        {
            foreach (var method in type.GetMethods(AccessTools.all | BindingFlags.DeclaredOnly))
                if (!method.IsAbstract && !method.ContainsGenericParameters && names.Contains(method.Name))
                    Measure(method, metric);
        }

        private static void Measure(MethodInfo method, string metric)
        {
            if (Patch(method, Hook(nameof(Begin), Priority.First), Hook(nameof(End), Priority.Last)))
                methods.Add(method, metric);
        }

        private static void Calls(MethodInfo method) => Patch(method, transpiler: Hook(nameof(CallSites), Priority.Last));

        private static bool Patch(MethodInfo method, HarmonyMethod prefix = null, HarmonyMethod finalizer = null, HarmonyMethod transpiler = null)
        {
            try
            {
                if (method == null) throw new MissingMethodException();
                hooks.Patch(method, prefix: prefix, finalizer: finalizer, transpiler: transpiler);
                return true;
            }
            catch (Exception ex)
            {
                failures++;
                Lg.I($"LOADY_PROFILE target={method} error={ex.GetType().Name}");
                return false;
            }
        }

        public static void RootBegin(MethodBase __originalMethod, out bool __state)
        {
            string phase = roots[__originalMethod];
            __state = current == null;
            if (!__state) return;
            // Track the first mesh flush and VFX preparation after each MakeLevel.
            switch (phase)
            {
                case "MAKE":
                    sawMake = true;
                    meshReported = prepReported = false;
                    break;
                case "MESH":
                    __state = sawMake && !meshReported && FloorMesh.floorMeshesThatNeedUpdate.Count != 0;
                    if (__state) meshReported = true;
                    break;
                case "PREP_VFX":
                    __state = sawMake && !prepReported;
                    if (__state) prepReported = true;
                    break;
            }
            if (!__state) return;
            current = new Pass
            {
                Phase = phase, Number = ++passes, Gen0 = GC.CollectionCount(0),
                StartAllocated = editorProfile ? GC.GetAllocatedBytesForCurrentThread() : 0,
                Start = Stopwatch.GetTimestamp()
            };
        }

        public static void RootEnd(bool __state, Exception __exception)
        {
            if (!__state || current == null) return;
            long elapsed = Stopwatch.GetTimestamp() - current.Start;
            int gc = GC.CollectionCount(0) - current.Gen0;
            var pass = current;
            current = null;
            if (editorProfile)
            {
                ReportEditor(pass, elapsed, gc, __exception == null);
                return;
            }
            Lg.I(FormattableString.Invariant($"LOADY_PASS phase={pass.Phase} pass={pass.Number} editor_play={ExitFix.PlayStarting} ms={Ms(elapsed):F3} gc0={gc} stride={stride} ok={__exception == null}"));
            foreach (var pair in pass.Rows.OrderBy(p => p.Key, StringComparer.Ordinal))
                ReportRow(pass, pair.Key, pair.Value);
            foreach (var pair in pass.Events.OrderBy(p => p.Key))
                ReportRow(pass, "event." + pair.Key, pair.Value);
        }

        private static double Ms(long ticks) => ticks * (1000.0 / Stopwatch.Frequency);
        private static void ReportRow(Pass pass, string name, Row row)
        {
            string estimate = row.Samples == 0 ? "NA" : (Ms(row.Ticks) * row.Calls / row.Samples).ToString("F3", Inv);
            Lg.I(FormattableString.Invariant($"LOADY_COST phase={pass.Phase} pass={pass.Number} part={name} calls={row.Calls} samples={row.Samples} sampled_ms={Ms(row.Ticks):F3} est_ms={estimate} max_sample_ms={Ms(row.Max):F3}"));
        }

        internal static Sample Enter(string name)
        {
            var pass = current;
            if (pass == null) return default;
            var rows = pass.Rows;
            if (pass.Region != 0)
            {
                pass.RegionRows ??= new Dictionary<string, Row>[4];
                rows = pass.RegionRows[pass.Region] ??= new Dictionary<string, Row>(StringComparer.Ordinal);
            }
            if (!rows.TryGetValue(name, out Row row))
                rows.Add(name, row = new Row { Exact = editorProfile && exactEditorRows.Contains(name) });
            return Enter(pass, row);
        }

        private static Sample Enter(Pass pass, Row row)
        {
            bool top = editorProfile && pass.Depth++ == 0;
            if (row.Depth++ != 0) return new Sample(row, 0, top);
            row.Calls++;
            random = unchecked(random * 1664525 + 1013904223);
            bool take = stride != 0 && (row.Exact || (random >> 8) % stride == 0);
            return new Sample(row, take ? Stopwatch.GetTimestamp() : 0, top);
        }

        public static void Begin(MethodBase __originalMethod, out Sample __state)
        {
            __state = default;
            var pass = current;
            if (pass == null) return;
            string metric = methods[__originalMethod];
            __state = Enter(metric);
            if (!editorProfile) return;
            int region = EditorRegion(metric);
            if (region == 0) return;
            __state = new Sample(__state.Row, __state.Start, __state.Top, pass.Region);
            pass.Region = region;
        }

        public static void EventBegin(LevelEvent __0, out Sample __state)
        {
            __state = default;
            var pass = current;
            if (pass == null || __0 == null) return;
            if (!pass.Events.TryGetValue(__0.eventType, out Row row)) pass.Events.Add(__0.eventType, row = new Row());
            __state = Enter(pass, row);
        }

        public static void End(Sample __state)
        {
            var row = __state.Row;
            if (row == null) return;
            if (editorProfile && current != null)
            {
                if (__state.PreviousRegion >= 0)
                {
                    EndEditorWindow();
                    current.Region = __state.PreviousRegion;
                }
                current.Depth--;
            }
            row.Depth--;
            if (__state.Start == 0) return;
            long ticks = Stopwatch.GetTimestamp() - __state.Start;
            row.Ticks += ticks;
            row.Samples++;
            row.Max = Math.Max(row.Max, ticks);
            if (__state.Top && row.Exact && current != null)
            {
                current.Covered += ticks;
                row.TopTicks += ticks;
            }
        }

        public static IEnumerable<CodeInstruction> CallSites(IEnumerable<CodeInstruction> source, MethodBase __originalMethod)
        {
            int replaced = 0;
            foreach (var instruction in source)
            {
                if (instruction.operand is MethodInfo call)
                {
                    MethodInfo target = null;
                    if (call.DeclaringType == typeof(UnityEngine.Object) && call.Name == "Instantiate" &&
                        call.IsGenericMethod && call.GetGenericArguments()[0] == typeof(GameObject))
                    {
                        var arguments = call.GetParameters();
                        if ((arguments.Length == 3 || arguments.Length == 4) &&
                            arguments[0].ParameterType == typeof(GameObject) &&
                            arguments[1].ParameterType == typeof(Vector3) &&
                            arguments[2].ParameterType == typeof(Quaternion) &&
                            (arguments.Length == 3 || arguments[3].ParameterType == typeof(Transform)))
                            target = AccessTools.Method(typeof(LoadYProfile), arguments.Length == 3 ? nameof(Clone) : nameof(CloneParent));
                    }
                    else if (call.DeclaringType == typeof(GameObject) && call.Name == "AddComponent" &&
                        call.IsGenericMethod && call.GetParameters().Length == 0)
                        target = AccessTools.Method(typeof(LoadYProfile), nameof(AddEffect)).MakeGenericMethod(call.GetGenericArguments());
                    else if (call.DeclaringType == typeof(LevelEvent) && call.Name == "TryGet" && call.IsGenericMethod)
                        target = AccessTools.Method(typeof(LoadYProfile), nameof(TryGet)).MakeGenericMethod(call.GetGenericArguments());
                    else if (call.DeclaringType == typeof(Dictionary<string, bool>) && call.Name == "get_Item")
                        target = AccessTools.Method(typeof(LoadYProfile), nameof(Disabled));
                    else if (call.DeclaringType == typeof(List<LevelEvent>) && call.Name == "Add")
                        target = AccessTools.Method(typeof(LoadYProfile), nameof(GroupEvent));
                    else if (__originalMethod == Prep && call.DeclaringType == typeof(Enumerable) && call.Name == "ToList" &&
                        call.IsGenericMethod && call.GetGenericArguments()[0] == typeof(ffxPlusBase))
                        target = AccessTools.Method(typeof(LoadYProfile), nameof(MaterializeSchedule));
                    else if (call.DeclaringType == typeof(Type) && call.Name == "GetFields" &&
                        call.GetParameters().Length == 1 && call.GetParameters()[0].ParameterType == typeof(BindingFlags))
                        target = AccessTools.Method(typeof(LoadYProfile), nameof(Fields));
                    if (target != null && (instruction.opcode == OpCodes.Call || instruction.opcode == OpCodes.Callvirt))
                    {
                        instruction.opcode = OpCodes.Call;
                        instruction.operand = target;
                        replaced++;
                    }
                }
                yield return instruction;
            }
            if (replaced != 0 || __originalMethod.Name != "Decode")
                Lg.I($"LOADY_HOOK method={__originalMethod.DeclaringType?.Name}.{__originalMethod.Name} callsites={replaced}");
        }

        public static GameObject Clone(GameObject prefab, Vector3 position, Quaternion rotation)
        {
            var time = Enter("floor_clone");
            try { return UnityEngine.Object.Instantiate(prefab, position, rotation); }
            finally { End(time); }
        }

        public static GameObject CloneParent(GameObject prefab, Vector3 position, Quaternion rotation, Transform parent)
        {
            var time = Enter("floor_clone");
            try { return UnityEngine.Object.Instantiate(prefab, position, rotation, parent); }
            finally { End(time); }
        }

        public static T AddEffect<T>(GameObject host) where T : Component
        {
            var time = Enter("effect_add");
            try { return host.AddComponent<T>(); }
            finally { End(time); }
        }

        public static bool TryGet<T>(LevelEvent ev, string key, out T value)
        {
            var time = Enter("event_lookup");
            try { return ev.TryGet(key, out value); }
            finally { End(time); }
        }

        public static bool Disabled(Dictionary<string, bool> disabled, string key)
        {
            var time = Enter("event_disabled_lookup");
            try { return disabled[key]; }
            finally { End(time); }
        }

        public static void GroupEvent(List<LevelEvent> events, LevelEvent ev)
        {
            var time = Enter("event_bucket_add");
            try { events.Add(ev); }
            finally { End(time); }
        }

        public static List<ffxPlusBase> MaterializeSchedule(IEnumerable<ffxPlusBase> effects)
        {
            var time = Enter("vfx_materialize_sort");
            try { return effects.ToList(); }
            finally { End(time); }
        }

        public static FieldInfo[] Fields(Type type, BindingFlags flags)
        {
            var time = Enter("reflection_fields");
            try { return type.GetFields(flags); }
            finally { End(time); }
        }
    }
}
