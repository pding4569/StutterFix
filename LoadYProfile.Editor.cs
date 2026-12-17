using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using ADOFAI;
using HarmonyLib;
using UnityEngine;
using UObject = UnityEngine.Object;

namespace StutterFix
{
    internal static partial class LoadYProfile
    {
        private static readonly HashSet<string> exactEditorRows = new HashSet<string>(StringComparer.Ordinal);
        private static readonly string[] RegionNames = { "transition", "make", "aef", "prep_vfx" };

        private static int EditorRegion(string metric) => metric == "make" ? 1 : metric == "aef" ? 2 : metric == "prep_vfx" ? 3 : 0;

        private static void InstallEditorProfile()
        {
            var editorPlay = AccessTools.DeclaredMethod(typeof(scnEditor), nameof(scnEditor.Play), Type.EmptyTypes);
            Root(editorPlay, "EDITOR_PLAY");
            Root(AccessTools.DeclaredMethod(typeof(scnEditor), nameof(scnEditor.SwitchToEditMode), new[] { typeof(bool) }), "EDITOR_EXIT");
            Exact(typeof(scnEditor), "editor_path", "RemakePath");
            // scnEditor.ResetScene 은 감싸지 않는다: 감싸기만 해도 나간 뒤 재생 중으로 남는다(Quartz 의 TogglePauseGame 패치와 얽힘, 12-18 확인)
            Exact(typeof(scnEditor), "draw_number", "DrawFloorNums");
            Exact(typeof(scnEditor), "draw_offsets", "DrawFloorOffsetLines");
            Exact(typeof(scnEditor), "draw_holds", "DrawHolds");
            Exact(typeof(scnEditor), "draw_multiplanet", "DrawMultiPlanet");
            Exact(typeof(scnEditor), "floor_glows", "ClearFloorGlows");
            Exact(typeof(scnGame), "game_path", "RemakePath");
            Exact(typeof(scnGame), "game_play", "Play");
            Exact(typeof(scnGame), "game_reset", "ResetScene");
            Exact(typeof(scnGame), "reload_assets", "ReloadAssets");
            Exact(typeof(scrLevelMaker), "make", "MakeLevel");
            Exact(typeof(scrLevelMaker), "build_path", "InstantiateFloatFloors", "InstantiateStringFloors");
            Exact(typeof(scrLevelMaker), "calculate_entry_times", "CalculateFloorEntryTimes");
            Exact(typeof(scrDecorationManager), "reset_decorations", "ResetDecorations");
            Exact(typeof(scrDecorationManager), "editor_colliders", "ToggleClickableBoxColliderForLevelEditor");
            Exact(typeof(FloorMesh), "mesh_flush", "UpdateAllRequired");
            Exact(typeof(GcControl), "exit_gc", "ExitFinalizer");
            Exact(typeof(FfxReuse), "reuse_prefix", "PassPrefix");
            Exact(typeof(FfxReuse), "reuse_finalize", "PassFinalizer");
            Exact(typeof(scrVfxPlus), "vfx_reset", "Reset");
            Exact(typeof(scrVfxPlus), "vfx_scrub", "ScrubToTime");

            exactEditorRows.Add("aef");
            Measure(ApplyFloors, "aef");
            exactEditorRows.Add("prep_vfx");
            Measure(Prep, "prep_vfx");
            exactEditorRows.UnionWith(new[] { "aef_initial_group", "aef_cleanup_and_angle", "aef_effect_sweep", "prep_event_group", "vfx_materialize_sort" });
            exactEditorRows.Add("core_events");
            var holders = new[] { typeof(scnGame) }.Concat(typeof(scnGame).GetNestedTypes(AccessTools.all));
            foreach (var holder in holders)
                foreach (var method in holder.GetMethods(AccessTools.all | BindingFlags.DeclaredOnly))
                    if (method.Name.Contains("<ApplyEventsToFloors>g__ApplyCoreEventsToFloors"))
                        Measure(method, "core_events");

            Add(typeof(scrLevelMaker), "floor_reset", "ResetFloor");
            Add(typeof(scrLevelMaker), "floor_angle_length", "CalculateSingleFloorAngleLength");
            Add(typeof(scrFloor), "floor_angle", "UpdateAngle");
            Add(typeof(scrFloor), "floor_color", "SetTileColor");
            Add(typeof(scrFloor), "floor_layer", "SetSortingOrder");
            Add(typeof(FloorMesh), "mesh_update", "UpdateMesh");
            Add(typeof(FloorMesh), "mesh_generate", "GenerateMesh");
            Add(typeof(ffxChangeTrack), "change_track_prep", "PrepFloor");
            Add(typeof(scnGame), "vfx_conditional_lookup", "GetFloorConditionalEvents");
            Add(typeof(FfxReuse), "effect_cleanup", "Destroy");
            Add(typeof(FfxReuse), "split_cleanup", "RemoveSplitFloor");
            Add(typeof(FfxReuse), "effect_slot", "SlotOf");
            Patch(AccessTools.Method(typeof(scnGame), "ApplyEvent"), Hook(nameof(EventBegin), Priority.First), Hook(nameof(End), Priority.Last));

            foreach (var method in new[]
            {
                editorPlay, ApplyFloors, Prep, AccessTools.DeclaredMethod(typeof(scrLevelMaker), "ResetFloor"),
                AccessTools.DeclaredMethod(typeof(FfxReuse), nameof(FfxReuse.Destroy)),
                AccessTools.DeclaredMethod(typeof(FfxReuse), nameof(FfxReuse.EffectsForCleanup)),
                AccessTools.DeclaredMethod(typeof(FfxReuse), nameof(FfxReuse.ComponentEffectsForCleanup))
            })
                Patch(method, transpiler: Hook(nameof(EditorCallSites), Priority.Last));
            InstallACProfile();
            Lg.I($"LOADAB_PROFILE stride={stride} methods={methods.Count} failed_hooks={failures}");
        }

        private static void Exact(Type type, string metric, params string[] names)
        {
            exactEditorRows.Add(metric);
            Add(type, metric, names);
        }

        private static void ReportEditor(Pass pass, long elapsed, int gc, bool ok)
        {
            long allocated = GC.GetAllocatedBytesForCurrentThread() - pass.StartAllocated;
            string rest = stride == 0 ? "NA" : Ms(Math.Max(0, elapsed - pass.Covered)).ToString("F3", Inv);
            Lg.I(FormattableString.Invariant($"LOADAB_PASS phase={pass.Phase} pass={pass.Number} ms={Ms(elapsed):F3} unmeasured_ms={rest} alloc_bytes={allocated} gc0={gc} stride={stride} ok={ok}"));
            foreach (var pair in pass.Rows.OrderBy(p => p.Key, StringComparer.Ordinal))
                EditorRow(pass, RegionNames[0], pair.Key, pair.Value);
            if (pass.RegionRows != null)
                for (int i = 1; i < pass.RegionRows.Length; i++)
                    if (pass.RegionRows[i] != null)
                        foreach (var pair in pass.RegionRows[i].OrderBy(p => p.Key, StringComparer.Ordinal))
                            EditorRow(pass, RegionNames[i], pair.Key, pair.Value);
            foreach (var pair in pass.Events.OrderBy(p => p.Key))
                EditorRow(pass, "event_types", "apply_event." + pair.Key, pair.Value);
        }

        private static void EditorRow(Pass pass, string region, string name, Row row)
        {
            string estimate = row.Samples == 0 ? "NA" : (Ms(row.Ticks) * row.Calls / row.Samples).ToString("F3", Inv);
            Lg.I(FormattableString.Invariant($"LOADAB_COST pass={pass.Number} region={region} part={name} calls={row.Calls} samples={row.Samples} ms={estimate} sampled_ms={Ms(row.Ticks):F3} top_ms={Ms(row.TopTicks):F3}"));
        }

        public static IEnumerable<CodeInstruction> EditorCallSites(IEnumerable<CodeInstruction> source, MethodBase __originalMethod)
        {
            var il = source.ToList();
            var numberText = AccessTools.Field(typeof(scrFloor), "editorNumText");
            var destroy = AccessTools.Method(typeof(UObject), nameof(UObject.Destroy), new[] { typeof(UObject) });
            var destroyImmediate = AccessTools.Method(typeof(UObject), nameof(UObject.DestroyImmediate), new[] { typeof(UObject) });
            var setActive = AccessTools.Method(typeof(GameObject), nameof(GameObject.SetActive));
            var group = AccessTools.Method(typeof(List<LevelEvent>), nameof(List<LevelEvent>.Add));
            var findAll = AccessTools.Method(typeof(List<LevelEvent>), nameof(List<LevelEvent>.FindAll));
            var setPose = AccessTools.Method(typeof(Transform), nameof(Transform.SetPositionAndRotation));
            var setScale = AccessTools.PropertySetter(typeof(Transform), nameof(Transform.localScale));
            var copyMaterial = AccessTools.Method(typeof(Material), nameof(Material.CopyPropertiesFromMaterial));
            var materialize = AccessTools.Method(typeof(LoadYProfile), nameof(MaterializeSchedule));
            int sites = 0;
            bool windows = __originalMethod == ApplyFloors || __originalMethod == Prep;
            if (windows) AddEditorWindows(il, __originalMethod == ApplyFloors);
            for (int i = 0; i < il.Count; i++)
            {
                var instruction = il[i];
                if (!(instruction.operand is MethodInfo call) || (instruction.opcode != OpCodes.Call && instruction.opcode != OpCodes.Callvirt)) continue;
                string replacement = null;
                if (__originalMethod.DeclaringType == typeof(scnEditor))
                {
                    if (call == destroy) replacement = nameof(DestroyConnector);
                    else if (call == setActive && i >= 3 && il[i - 1].opcode == OpCodes.Ldc_I4_0 &&
                             il[i - 3].LoadsField(numberText)) replacement = nameof(SetNumberActive);
                }
                else if (call == destroyImmediate) replacement = nameof(DestroyEffectNative);
                else if (call == group) replacement = nameof(GroupEvent);
                else if (call == findAll && __originalMethod == Prep) replacement = nameof(FilterPrepEvents);
                else if (call == setPose && __originalMethod.Name == "ResetFloor") replacement = nameof(ResetFloorPose);
                else if (call == setScale && __originalMethod.Name == "ResetFloor") replacement = nameof(ResetFloorScale);
                else if (call == copyMaterial && __originalMethod.Name == "ResetFloor") replacement = nameof(ResetFloorMaterial);
                else if (call.Name == nameof(GameObject.GetComponents) && call.IsGenericMethod &&
                    call.GetGenericArguments()[0] == typeof(ffxPlusBase) && call.GetParameters().Length == 0)
                {
                    if (call.DeclaringType == typeof(GameObject)) replacement = nameof(QueryEffectsOnObject);
                    if (call.DeclaringType == typeof(Component)) replacement = nameof(QueryEffectsOnComponent);
                }
                MethodInfo target = replacement != null ? AccessTools.Method(typeof(LoadYProfile), replacement) : null;
                if (__originalMethod == Prep && call.DeclaringType == typeof(Enumerable) && call.Name == nameof(Enumerable.ToList) &&
                    call.IsGenericMethod && call.GetGenericArguments()[0] == typeof(ffxPlusBase))
                    target = materialize;
                if (target == null) continue;
                instruction.opcode = OpCodes.Call;
                instruction.operand = target;
                sites++;
            }
            Lg.I($"LOADAB_HOOK method={__originalMethod.DeclaringType.Name}.{__originalMethod.Name} callsites={sites}");
            return il;
        }

        private static void AddEditorWindows(List<CodeInstruction> il, bool aef)
        {
            int bucket = il.FindIndex(i => i.opcode == OpCodes.Newarr && Equals(i.operand, typeof(List<LevelEvent>)));
            int endGroup = il.FindIndex(i => i.Calls(aef
                ? AccessTools.PropertyGetter(typeof(LevelData), "bpm")
                : AccessTools.PropertyGetter(typeof(scrVfxPlus), nameof(scrVfxPlus.instance))));
            if (bucket < 0 || endGroup <= bucket)
            {
                Lg.I("LOADAB_HOOK windows=missing_event_group");
                return;
            }
            if (!aef)
            {
                InsertMarker(il, endGroup, nameof(EndEditorWindow));
                InsertMarker(il, bucket, nameof(BeginPrepGrouping));
                Lg.I("LOADAB_HOOK windows=prep_event_group");
                return;
            }

            int core = il.FindIndex(i => i.operand is MethodInfo m &&
                m.Name.Contains("<ApplyEventsToFloors>g__ApplyCoreEventsToFloors"));
            int apply = il.FindIndex(i => i.Calls(AccessTools.DeclaredMethod(typeof(scnGame), "ApplyEvent")));
            var findAll = AccessTools.Method(typeof(List<LevelEvent>), nameof(List<LevelEvent>.FindAll));
            var beforeApply = il.Take(Math.Max(0, apply)).Select((instruction, index) => (instruction, index))
                .Where(p => p.instruction.Calls(findAll)).Select(p => p.index).ToArray();
            int camera = il.FindIndex(i => i.operand is MethodInfo m && m.IsGenericMethod &&
                (m.DeclaringType == typeof(GameObject) && m.Name == nameof(GameObject.AddComponent) ||
                 m.DeclaringType == typeof(FfxReuse) && m.Name == nameof(FfxReuse.Add)) &&
                m.GetGenericArguments()[0] == typeof(ffxCameraPlus));
            if (core <= endGroup || beforeApply.Length < 2 || beforeApply[beforeApply.Length - 2] <= core || camera <= apply)
            {
                Lg.I("LOADAB_HOOK windows=missing_aef_boundaries");
                return;
            }
            InsertMarker(il, camera, nameof(EndEditorWindow));
            InsertMarker(il, beforeApply[beforeApply.Length - 2], nameof(BeginAefSweep));
            InsertMarker(il, core, nameof(EndEditorWindow));
            InsertMarker(il, endGroup, nameof(BeginAefCleanup));
            InsertMarker(il, bucket, nameof(BeginAefGrouping));
            Lg.I("LOADAB_HOOK windows=aef_initial_group,aef_cleanup_and_angle,aef_effect_sweep");
        }

        private static void InsertMarker(List<CodeInstruction> il, int index, string name)
        {
            var target = il[index];
            var marker = new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(LoadYProfile), name));
            target.MoveLabelsTo(marker);
            target.MoveBlocksTo(marker);
            il.Insert(index, marker);
        }

        public static void BeginPrepGrouping() => BeginEditorWindow("prep_event_group");
        public static void BeginAefGrouping() => BeginEditorWindow("aef_initial_group");
        public static void BeginAefCleanup() => BeginEditorWindow("aef_cleanup_and_angle");
        public static void BeginAefSweep() => BeginEditorWindow("aef_effect_sweep");

        private static void BeginEditorWindow(string metric)
        {
            var pass = current;
            if (pass == null) return;
            EndEditorWindow();
            pass.Windows ??= new Sample[RegionNames.Length];
            pass.Windows[pass.Region] = Enter(metric);
        }

        public static void EndEditorWindow()
        {
            var pass = current;
            if (pass?.Windows == null) return;
            var window = pass.Windows[pass.Region];
            pass.Windows[pass.Region] = default;
            End(window);
        }

        public static void DestroyConnector(UObject go)
        {
            var time = Enter("play_destroy_connector");
            try { UObject.Destroy(go); }
            finally { End(time); }
        }

        public static void SetNumberActive(GameObject go, bool value)
        {
            var time = Enter("play_number_set_active");
            try { go.SetActive(value); }
            finally { End(time); }
        }

        public static void DestroyEffectNative(UObject effect)
        {
            var time = Enter("effect_destroy_native");
            try { UObject.DestroyImmediate(effect); }
            finally { End(time); }
        }

        public static ffxPlusBase[] QueryEffectsOnObject(GameObject go)
        {
            var time = Enter("effect_query");
            try { return go.GetComponents<ffxPlusBase>(); }
            finally { End(time); }
        }

        public static ffxPlusBase[] QueryEffectsOnComponent(Component component)
        {
            var time = Enter("effect_query");
            try { return component.GetComponents<ffxPlusBase>(); }
            finally { End(time); }
        }

        public static void ResetFloorPose(Transform transform, Vector3 position, Quaternion rotation)
        {
            var time = Enter("floor_reset_pose");
            try { transform.SetPositionAndRotation(position, rotation); }
            finally { End(time); }
        }

        public static void ResetFloorScale(Transform transform, Vector3 value)
        {
            var time = Enter("floor_reset_scale");
            try { transform.localScale = value; }
            finally { End(time); }
        }

        public static void ResetFloorMaterial(Material material, Material source)
        {
            var time = Enter("floor_reset_material");
            try { material.CopyPropertiesFromMaterial(source); }
            finally { End(time); }
        }

        public static List<LevelEvent> FilterPrepEvents(List<LevelEvent> events, Predicate<LevelEvent> predicate)
        {
            var time = Enter("vfx_find_all");
            try { return events.FindAll(predicate); }
            finally { End(time); }
        }
    }
}
