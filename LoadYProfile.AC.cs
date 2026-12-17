using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using ADOFAI;
using DG.Tweening;
using HarmonyLib;
using UnityEngine;
using UObject = UnityEngine.Object;

namespace StutterFix
{
    internal static partial class LoadYProfile
    {
        internal static Sample EnterEditor(string metric) => editorProfile ? Enter(metric) : default;
        internal static bool CollectingEditor => editorProfile && current != null;

        private static void InstallACProfile()
        {
            Add(typeof(scrFloor), "floor_reset_body", nameof(scrFloor.Reset));
            Add(typeof(ffxMoveDecorationsPlus), "move_ffx_awake", nameof(ffxPlusBase.Awake));

            foreach (var method in new[]
            {
                AccessTools.DeclaredMethod(typeof(scrFloor), nameof(scrFloor.Reset)),
                AccessTools.DeclaredMethod(typeof(scrFloor), nameof(scrFloor.Awake)),
                AccessTools.DeclaredMethod(typeof(scrFloor), nameof(scrFloor.Start)),
                AccessTools.DeclaredMethod(typeof(scrFloor), "UpdateGlowSortingOrder"),
                AccessTools.DeclaredMethod(typeof(scrFloor), "UpdateIconSortingOrder"),
                AccessTools.DeclaredMethod(typeof(ffxChangeTrack), nameof(ffxChangeTrack.PrepFloor)),
                AccessTools.DeclaredMethod(typeof(scnGame), "ApplyEvent"), Prep
            })
                Patch(method, transpiler: Hook(nameof(ACCallSites), Priority.Last));
        }

        public static IEnumerable<CodeInstruction> ACCallSites(IEnumerable<CodeInstruction> source, MethodBase __originalMethod)
        {
            var il = source.ToList();
            var active = AccessTools.DeclaredMethod(typeof(GameObject), nameof(GameObject.SetActive));
            var sprite = AccessTools.PropertySetter(typeof(SpriteRenderer), nameof(SpriteRenderer.sprite));
            var order = AccessTools.PropertySetter(typeof(Renderer), nameof(Renderer.sortingOrder));
            var destroy = AccessTools.DeclaredMethod(typeof(UObject), nameof(UObject.Destroy), new[] { typeof(UObject) });
            var startTime = AccessTools.DeclaredMethod(typeof(ffxPlusBase), nameof(ffxPlusBase.SetStartTime));
            var decode = AccessTools.DeclaredMethod(typeof(ffxPlusBase), nameof(ffxPlusBase.Decode));
            var measuredDecode = AccessTools.DeclaredMethod(typeof(FfxReuse), nameof(FfxReuse.DecodeMeasured));
            var append = AccessTools.DeclaredMethod(typeof(List<ffxPlusBase>), nameof(List<ffxPlusBase>.Add));
            var hitboxEvents = AccessTools.Field(typeof(scrDecoration), "hitboxEvents");
            var measuredAppend = AccessTools.DeclaredMethod(typeof(FfxReuse), nameof(FfxReuse.AppendMeasured));
            var split = AccessTools.DeclaredMethod(typeof(string), nameof(string.Split), new[] { typeof(string), typeof(StringSplitOptions) });
            var cachedSplit = AccessTools.DeclaredMethod(typeof(LoadAC), nameof(LoadAC.EventTags));
            var tagLookup = AccessTools.DeclaredMethod(typeof(Dictionary<string, List<scrDecoration>>), nameof(Dictionary<string, List<scrDecoration>>.TryGetValue));
            var color = AccessTools.DeclaredMethod(typeof(scrFloor), nameof(scrFloor.ColorFloor));
            var style = AccessTools.DeclaredMethod(typeof(scrFloor), nameof(scrFloor.SetTrackStyle));
            var pos = AccessTools.PropertyGetter(typeof(Transform), nameof(Transform.position));
            var prepEffect = AccessTools.DeclaredMethod(typeof(ffxPlusBase), nameof(ffxPlusBase.PrepVfx));

            int sites = 0;
            for (int i = 0; i < il.Count; i++)
            {
                var instruction = il[i];
                if (!(instruction.operand is MethodInfo call) || (instruction.opcode != OpCodes.Call && instruction.opcode != OpCodes.Callvirt)) continue;
                string replacement = null;
                string name = __originalMethod.Name;
                if (name == nameof(scrFloor.Reset))
                {
                    if (call == sprite) replacement = nameof(FloorResetSprite);
                    else if (call == destroy) replacement = nameof(FloorResetDestroy);
                    else if (call.DeclaringType == typeof(scrFloor) && call.Name == nameof(scrFloor.Awake)) replacement = nameof(FloorResetAwake);
                    else if (call.DeclaringType == typeof(scrFloor) && call.Name == nameof(scrFloor.Start)) replacement = nameof(FloorResetStart);
                    else if (call.DeclaringType == typeof(Component) && call.Name == nameof(Component.GetComponentsInChildren) &&
                        call.IsGenericMethod && call.GetGenericArguments()[0] == typeof(Transform) && call.GetParameters().Length == 0)
                        replacement = nameof(FloorResetChildren);
                }
                else if (name == nameof(scrFloor.Awake))
                {
                    if (call == active) replacement = nameof(FloorStartActive);
                    else if (call.DeclaringType == typeof(UObject) && call.Name == nameof(UObject.Instantiate) &&
                        call.IsGenericMethod && call.GetGenericArguments()[0] == typeof(GameObject) &&
                        call.GetParameters().Length == 2 && call.GetParameters()[1].ParameterType == typeof(Transform))
                        replacement = nameof(FloorAwakeGlow);
                }
                else if (name == nameof(scrFloor.Start) || name == "UpdateGlowSortingOrder" || name == "UpdateIconSortingOrder")
                {
                    if (call == active) replacement = nameof(FloorStartActive);
                    else if (call == order) replacement = nameof(FloorStartOrder);
                }
                else if (name == "ApplyEvent")
                {
                    if (call == startTime) replacement = nameof(ApplyStartTime);
                    // Decode 자체에 다른 Harmony owner를 붙이면 기존 선계산이 맵 로드 때 차단된다.
                    else if (call == decode || call == measuredDecode) replacement = call == decode ? nameof(ApplyDecode) : nameof(ApplyDecodeMeasured);
                    else if (call == measuredAppend || call == append)
                    {
                        bool hitbox = i >= 2 && il[i - 2].LoadsField(hitboxEvents);
                        if (hitbox) replacement = call == measuredAppend ? nameof(HitboxAppendMeasured) : nameof(HitboxAppend);
                        else replacement = call == measuredAppend ? nameof(ApplyAppendMeasured) : nameof(ApplyAppend);
                    }
                    else if (call == split || call == cachedSplit) replacement = call == cachedSplit ? nameof(ApplyTagsCached) : nameof(ApplyTags);
                    else if (call == tagLookup) replacement = nameof(ApplyTagLookup);
                }
                else if (name == nameof(ffxChangeTrack.PrepFloor))
                {
                    if (call == color) replacement = nameof(ChangeTrackColor);
                    else if (call == style) replacement = nameof(ChangeTrackStyle);
                    else if (call.IsGenericMethod && call.DeclaringType == typeof(GameObject) && call.Name == nameof(GameObject.AddComponent))
                    {
                        var type = call.GetGenericArguments()[0];
                        if (type != typeof(ffxFloorAppearPlus) && type != typeof(ffxFloorDisappearPlus)) continue;
                        instruction.opcode = OpCodes.Call;
                        instruction.operand = AccessTools.DeclaredMethod(typeof(LoadYProfile), nameof(ChangeTrackAdd)).MakeGenericMethod(type);
                        sites++;
                    }
                }
                else if (name == nameof(scnGame.PrepVfx))
                {
                    if (call == pos) replacement = nameof(PrepPosition);
                    else if (call == prepEffect) replacement = nameof(PrepEffect);
                    else if (call == append) replacement = nameof(PrepAppend);
                }
                if (replacement == null) continue;
                instruction.opcode = OpCodes.Call;
                instruction.operand = AccessTools.DeclaredMethod(typeof(LoadYProfile), replacement);
                sites++;
            }
            if (__originalMethod == Prep)
            {
                var lookup = AccessTools.DeclaredMethod(typeof(scnGame), "GetFloorConditionalEvents");
                var moveNext = AccessTools.DeclaredMethod(typeof(List<scrFloor>.Enumerator), "MoveNext");
                int begin = il.FindIndex(x => x.Calls(lookup));
                int end = il.FindIndex(x => x.Calls(moveNext));
                if (begin >= 0 && end > begin && end == il.FindLastIndex(x => x.Calls(moveNext)))
                {
                    InsertMarker(il, end, nameof(EndEditorWindow));
                    InsertMarker(il, begin, nameof(BeginPrepSchedule));
                    sites += 2;
                }
            }
            Lg.I($"LOADAC_HOOK method={__originalMethod.DeclaringType.Name}.{__originalMethod.Name} callsites={sites}");
            return il;
        }

        public static void BeginPrepSchedule() => BeginEditorWindow("vfx_floor_schedule");

        public static void FloorResetSprite(SpriteRenderer renderer, Sprite sprite)
        {
            var time = EnterEditor("floor_reset_sprite");
            try { renderer.sprite = sprite; }
            finally { End(time); }
        }

        public static void FloorResetDestroy(UObject target)
        {
            var time = EnterEditor("floor_reset_destroy_deferred");
            try { UObject.Destroy(target); }
            finally { End(time); }
        }

        public static Transform[] FloorResetChildren(Component floor)
        {
            var time = EnterEditor("floor_reset_children");
            try { return floor.GetComponentsInChildren<Transform>(); }
            finally { End(time); }
        }

        public static void FloorResetAwake(scrFloor floor)
        {
            var time = EnterEditor("floor_reset_awake");
            try { floor.Awake(); }
            finally { End(time); }
        }

        public static void FloorResetStart(scrFloor floor)
        {
            var time = EnterEditor("floor_reset_start");
            try { floor.Start(); }
            finally { End(time); }
        }

        public static void FloorStartActive(GameObject target, bool value)
        {
            var time = EnterEditor("floor_start_set_active");
            try { target.SetActive(value); }
            finally { End(time); }
        }

        public static void FloorStartOrder(Renderer renderer, int order)
        {
            var time = EnterEditor("floor_start_sort_order");
            try { renderer.sortingOrder = order; }
            finally { End(time); }
        }

        public static GameObject FloorAwakeGlow(GameObject prefab, Transform parent)
        {
            var time = EnterEditor("floor_awake_glow_instantiate");
            try { return UObject.Instantiate(prefab, parent); }
            finally { End(time); }
        }

        public static void ApplyStartTime(ffxPlusBase effect, float bpm, float degreeOffset)
        {
            var time = EnterEditor(effect is ffxMoveDecorationsPlus ? "move_ffx_start_time" : "ffx_start_time_other");
            try { effect.SetStartTime(bpm, degreeOffset); }
            finally { End(time); }
        }

        public static void ApplyDecode(ffxPlusBase effect, LevelEvent evnt)
        {
            var time = EnterEditor(effect is ffxMoveDecorationsPlus ? "move_ffx_decode" : "ffx_decode_other");
            try { effect.Decode(evnt); }
            finally { End(time); }
        }

        public static void ApplyDecodeMeasured(ffxPlusBase effect, LevelEvent evnt)
        {
            var time = EnterEditor(effect is ffxMoveDecorationsPlus ? "move_ffx_decode" : "ffx_decode_other");
            try { FfxReuse.DecodeMeasured(effect, evnt); }
            finally { End(time); }
        }

        public static void ApplyAppend(List<ffxPlusBase> effects, ffxPlusBase effect)
        {
            var time = EnterEditor(effect is ffxMoveDecorationsPlus ? "move_ffx_append" : "ffx_append_other");
            try { effects.Add(effect); }
            finally { End(time); }
        }

        public static void ApplyAppendMeasured(List<ffxPlusBase> effects, ffxPlusBase effect)
        {
            var time = EnterEditor(effect is ffxMoveDecorationsPlus ? "move_ffx_append" : "ffx_append_other");
            try { FfxReuse.AppendMeasured(effects, effect); }
            finally { End(time); }
        }

        public static void HitboxAppend(List<ffxPlusBase> effects, ffxPlusBase effect)
        {
            var time = EnterEditor("ffx_event_tag_register");
            try { effects.Add(effect); }
            finally { End(time); }
        }

        public static void HitboxAppendMeasured(List<ffxPlusBase> effects, ffxPlusBase effect)
        {
            var time = EnterEditor("ffx_event_tag_register");
            try { FfxReuse.AppendMeasured(effects, effect); }
            finally { End(time); }
        }

        public static string[] ApplyTags(string value, string separator, StringSplitOptions options)
        {
            var time = EnterEditor("ffx_event_tag_split");
            try { return value.Split(separator, options); }
            finally { End(time); }
        }

        public static string[] ApplyTagsCached(string value, string separator, StringSplitOptions options)
        {
            var time = EnterEditor("ffx_event_tag_split");
            try { return LoadAC.EventTags(value, separator, options); }
            finally { End(time); }
        }

        public static bool ApplyTagLookup(Dictionary<string, List<scrDecoration>> tags, string tag, out List<scrDecoration> decorations)
        {
            var time = EnterEditor("ffx_event_tag_lookup");
            try { return tags.TryGetValue(tag, out decorations); }
            finally { End(time); }
        }

        public static void ChangeTrackColor(scrFloor floor, TrackColorType type, Color primary, Color secondary,
            float animDuration, TrackColorPulse pulse, float pulseLength, int startOfColorChange, float duration, Ease ease)
        {
            var time = EnterEditor("change_track_color");
            try { floor.ColorFloor(type, primary, secondary, animDuration, pulse, pulseLength, startOfColorChange, duration, ease); }
            finally { End(time); }
        }

        public static void ChangeTrackStyle(scrFloor floor, TrackStyle style, bool initial, Color? shadow)
        {
            var time = EnterEditor("change_track_style");
            try { floor.SetTrackStyle(style, initial, shadow); }
            finally { End(time); }
        }

        public static T ChangeTrackAdd<T>(GameObject owner) where T : Component
        {
            var time = EnterEditor("change_track_add_component");
            try { return owner.AddComponent<T>(); }
            finally { End(time); }
        }

        public static Vector3 PrepPosition(Transform transform)
        {
            var time = EnterEditor("vfx_floor_position");
            try { return transform.position; }
            finally { End(time); }
        }

        public static void PrepEffect(ffxPlusBase effect)
        {
            var time = EnterEditor("vfx_effect_prep");
            try { effect.PrepVfx(); }
            finally { End(time); }
        }

        public static void PrepAppend(List<ffxPlusBase> effects, ffxPlusBase effect)
        {
            var time = EnterEditor("vfx_effect_append");
            try { effects.Add(effect); }
            finally { End(time); }
        }
    }
}
