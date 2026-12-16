#if AUTOTEST
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using ADOFAI;
using BlendModes;
using HarmonyLib;
using UnityEngine;
using Object = UnityEngine.Object;

namespace StutterFix
{
    internal static class BlendBench
    {
        private const string Owner = "StutterFix.loadw.blendbench";
        private enum Stage { Clone, Setup }
        private enum Role { Sprite, Mesh }
        private enum Callback { Awake, Enable, Disable }
        private enum Phase { Extension, Properties, NewMaterial }
        private static readonly MethodInfo SetupMethod = AccessTools.Method(typeof(scrDecoration), nameof(scrDecoration.Setup),
            new[] { typeof(LevelEvent), typeof(bool).MakeByRefType(), typeof(bool) });
        private static readonly MethodInfo BlendMethod = AccessTools.Method(typeof(scrVisualDecoration), nameof(scrVisualDecoration.SetBlendMode),
            new[] { typeof(DecorationBlendMode) });
        private static readonly MethodInfo CreateMethod = AccessTools.Method(typeof(scrDecorationManager), nameof(scrDecorationManager.CreateDecoration));
        private static readonly MethodInfo PropertiesMethod = AccessTools.Method(typeof(BlendModeEffect), "SetMaterialProperties");
        private static readonly FieldInfo BlendMaterial = AccessTools.Field(typeof(BlendModeEffect), "blendMaterial");

        private static Harmony harmony;
        private static bool armed, baseline, complete, cloneInstrumented;
        private static int stride, count;
        private static string mode;
        private static scrDecorationManager watchManager;
        private static int watchCalls, watchEnables;
        [ThreadStatic] private static Capture current;

        private sealed class Capture
        {
            internal readonly Sample[,] Stats = new Sample[2 * 2, 3];
            internal readonly scrDecorationManager Manager;
            internal readonly GameObject Prefab;
            internal readonly Transform Parent;
            internal long Start;
            internal bool Cloning;
            internal int CloneRequests, Setups, OtherCallbacks, OutsideImageInit, MissingOwner, Nested, SkippedCallbacks;
            internal scrVisualDecoration Setup;
            internal BlendModeEffect Effect;
            internal Sample Sample;

            internal Capture(scrDecorationManager manager, GameObject prefab)
            {
                Manager = manager;
                Prefab = prefab;
                Parent = manager.transform;
                for (int i = 0; i < Stats.GetLength(0); i++)
                    for (int j = 0; j < Stats.GetLength(1); j++) Stats[i, j] = new Sample();
            }
        }

        private sealed class Sample
        {
            internal int Calls, Timed, MaterialChanges, PrivateMaterialChanges;
            internal long Ticks;
            internal readonly int[] PhaseCalls = new int[3];
            internal readonly long[] PhaseTicks = new long[3];
            internal double Estimate(long ticks) => Timed == 0 ? 0 : Milliseconds(ticks) * Calls / Timed;
        }

        private struct CallbackState
        {
            internal Sample Sample, PreviousSample;
            internal BlendModeEffect PreviousEffect;
            internal Material PreviousMaterial;
            internal bool TrackMaterial;
            internal long Start;
        }

        private struct SetupState
        {
            internal scrVisualDecoration Previous;
            internal bool Entered;
        }

        internal static void Command(string arg)
        {
            if (arg == "status") { Status(); return; }
            if (arg.StartsWith("toggle ", StringComparison.Ordinal)) { ToggleForAudit(arg.Substring(7)); return; }
            if (arg == "watchreport")
            {
                if (watchManager is null) throw new InvalidOperationException("blendbench: watch를 먼저 실행해야 함");
                Lg.I($"BLEND_BENCH WATCH calls={watchCalls} non_none_from_disabled={watchEnables}");
                Stop();
                return;
            }
            if (arg == "report")
            {
                bool ok = complete && (baseline || count > 0);
                Stop();
                if (!ok) throw new InvalidOperationException("blendbench: 완료된 프리팹 복제/Setup 기록 없음");
                return;
            }
            if (harmony != null) throw new InvalidOperationException("blendbench: 이전 실행을 report로 끝내야 함");
            if (arg == "watch") { Watch(); return; }
            baseline = arg == "baseline";
            if (baseline || arg == "count") stride = 0;
            else if (!int.TryParse(arg, out stride) || stride < 2)
                throw new ArgumentException("blendbench baseline | count | <stride >= 2> | report | status | watch | watchreport | toggle <index|lastnone> <mode>");
            mode = baseline || stride == 0 ? arg : "sample";
            harmony = new Harmony(Owner);
            try
            {
                if (!baseline)
                {
                    harmony.Patch(CreateMethod, transpiler: Patch(nameof(TranspileCreate), Priority.Last));
                    if (!cloneInstrumented) throw new InvalidOperationException("blendbench: 프리팹 복제 호출 위치를 확인하지 못함");
                    Hook(SetupMethod, nameof(BeginSetup), nameof(EndSetup));
                    Hook(EffectMethod("Awake"), nameof(BeginAwake), nameof(EndCallback));
                    Hook(EffectMethod("OnEnable"), nameof(BeginEnable), nameof(EndCallback));
                    Hook(EffectMethod("OnDisable"), nameof(BeginDisable), nameof(EndCallback));
                }
                if (stride != 0)
                {
                    Hook(AccessTools.Method(typeof(ComponentExtension), nameof(ComponentExtension.CreateForObject)), nameof(BeginExtension), nameof(EndExtension));
                    Hook(PropertiesMethod, nameof(BeginProperties), nameof(EndProperties));
                    Hook(EffectMethod("CreateBlendMaterial"), nameof(BeginMaterial), nameof(EndMaterial));
                }
                Hook(AccessTools.Method(typeof(scnGame), nameof(scnGame.UpdateDecorationObjects), new[] { typeof(bool) }), nameof(BeginLoad), nameof(EndLoad));
                armed = true;
            }
            catch
            {
                Stop();
                throw;
            }
        }

        private static MethodInfo EffectMethod(string name) => AccessTools.Method(typeof(BlendModeEffect), name);
        private static HarmonyMethod Patch(string name, int priority) => new HarmonyMethod(typeof(BlendBench), name) { priority = priority };
        private static void Hook(MethodBase method, string prefix, string finalizer) =>
            harmony.Patch(method, prefix: Patch(prefix, Priority.First), finalizer: Patch(finalizer, Priority.Last));

        internal static void Stop()
        {
            armed = complete = cloneInstrumented = false;
            count = 0;
            watchManager = null;
            current = null;
            var active = harmony;
            harmony = null;
            active?.UnpatchAll(Owner);
        }

        private static void BeginLoad(scnGame __instance, bool reloadDecorations, out Capture __state)
        {
            __state = null;
            if (!armed || !reloadDecorations || __instance != ADOBase.customLevel) return;
            var manager = __instance.decManager;
            if (!manager || !manager.prefab_visualDecoration) return;
            armed = false;
            var prefab = manager.prefab_visualDecoration;
            __state = new Capture(manager, prefab);
            if (!baseline)
            {
                var visual = prefab.GetComponent<scrVisualDecoration>();
                LogPrefab("sprite", visual ? visual.blendModeEffect : null);
                LogPrefab("mesh", visual ? visual.meshBlendModeEffect : null);
                current = __state;
            }
            __state.Start = Stopwatch.GetTimestamp();
        }

        private static void LogPrefab(string role, BlendModeEffect effect)
        {
            if (!effect) { Lg.I($"BLEND_BENCH PREFAB role={role} missing=true"); return; }
            Lg.I($"BLEND_BENCH PREFAB role={role} object={effect.gameObject.name} enabled={effect.enabled} active_self={effect.gameObject.activeSelf} active_hierarchy={effect.gameObject.activeInHierarchy} share={effect.ShareMaterial} extension={ExtensionType(effect)} material={(bool)(BlendMaterial.GetValue(effect) as Material)} family={effect.ShaderFamily}");
        }

        internal static string ExtensionType(BlendModeEffect effect) => effect.GetComponentExtension<ComponentExtension>()?.GetType().FullName ?? "none";

        private static IEnumerable<CodeInstruction> TranspileCreate(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var batch = AccessTools.Method(typeof(DecoBatch), nameof(DecoBatch.Instantiate));
            var calls = code.Where(i => i.Calls(batch) || i.opcode == OpCodes.Call && i.operand is MethodInfo m
                && m.DeclaringType == typeof(Object) && m.Name == nameof(Object.Instantiate) && m.IsGenericMethod
                && m.ReturnType == typeof(GameObject) && m.GetParameters().Select(p => p.ParameterType).SequenceEqual(new[] { typeof(GameObject), typeof(Transform) })).ToArray();
            cloneInstrumented = calls.Length == 1;
            if (cloneInstrumented)
            {
                var call = calls[0];
                call.operand = AccessTools.Method(typeof(BlendBench), call.Calls(batch) ? nameof(CloneBatch) : nameof(CloneSync));
            }
            return code;
        }

        private static GameObject CloneSync(GameObject original, Transform parent) => Clone(original, parent, false);
        private static GameObject CloneBatch(GameObject original, Transform parent) => Clone(original, parent, true);

        private static GameObject Clone(GameObject original, Transform parent, bool batch)
        {
            var capture = current;
            if (capture == null || original != capture.Prefab || parent != capture.Parent)
                return batch ? DecoBatch.Instantiate(original, parent) : Object.Instantiate(original, parent);
            bool previous = capture.Cloning;
            capture.Cloning = true;
            capture.CloneRequests++;
            try { return batch ? DecoBatch.Instantiate(original, parent) : Object.Instantiate(original, parent); }
            finally { capture.Cloning = previous; }
        }

        private static void BeginSetup(scrDecoration __instance, LevelEvent ev, out SetupState __state)
        {
            __state = default;
            var c = current;
            if (c == null || !(__instance is scrVisualDecoration visual) || visual.manager != c.Manager
                || visual.decType != DecorationType.Image || ev == null || ev.eventType != LevelEventType.AddDecoration) return;
            __state.Entered = true;
            __state.Previous = c.Setup;
            c.Setup = visual;
            c.Setups++;
        }

        private static void EndSetup(SetupState __state)
        {
            if (__state.Entered && current != null) current.Setup = __state.Previous;
        }

        private static void BeginAwake(BlendModeEffect __instance, out CallbackState __state) => __state = BeginCallback(__instance, Callback.Awake);
        private static void BeginEnable(BlendModeEffect __instance, out CallbackState __state) => __state = BeginCallback(__instance, Callback.Enable);
        private static void BeginDisable(BlendModeEffect __instance, out CallbackState __state) => __state = BeginCallback(__instance, Callback.Disable);

        private static CallbackState BeginCallback(BlendModeEffect effect, Callback callback)
        {
            var c = current;
            if (c == null) return default;
            var stage = c.Cloning ? Stage.Clone : Stage.Setup;
            var visual = c.Cloning ? effect.GetComponentInParent<scrVisualDecoration>(true) : c.Setup;
            if (!visual)
            {
                if (c.Cloning) c.MissingOwner++;
                else
                {
                    c.OtherCallbacks++;
                    if (callback != Callback.Disable)
                    {
                        var owner = effect.GetComponentInParent<scrVisualDecoration>(true);
                        if (owner && owner.transform.parent == c.Parent
                            && (ReferenceEquals(effect, owner.blendModeEffect) || ReferenceEquals(effect, owner.meshBlendModeEffect)))
                            c.OutsideImageInit++;
                    }
                }
                return default;
            }
            Role role;
            if (ReferenceEquals(effect, visual.blendModeEffect)) role = Role.Sprite;
            else if (ReferenceEquals(effect, visual.meshBlendModeEffect)) role = Role.Mesh;
            else { c.OtherCallbacks++; return default; }
            var sample = c.Stats[2 * (int)stage + (int)role, (int)callback];
            sample.Calls++;
            if (c.Effect is not null) c.Nested++;
            var state = new CallbackState { Sample = sample, PreviousSample = c.Sample, PreviousEffect = c.Effect };
            c.Effect = effect;
            c.Sample = null;
            if (stride != 0 && (sample.Calls - 1) % stride == 0)
            {
                c.Sample = sample;
                state.TrackMaterial = callback != Callback.Disable;
                if (state.TrackMaterial) state.PreviousMaterial = BlendMaterial.GetValue(effect) as Material;
                state.Start = Stopwatch.GetTimestamp();
            }
            return state;
        }

        private static void EndCallback(CallbackState __state, bool __runOriginal, Exception __exception)
        {
            if (__state.Sample == null || current == null) return;
            if (!__runOriginal || __exception != null) current.SkippedCallbacks++;
            else if (__state.Start != 0)
            {
                __state.Sample.Ticks += Stopwatch.GetTimestamp() - __state.Start;
                __state.Sample.Timed++;
                var effect = current.Effect;
                if (__state.TrackMaterial && effect && BlendMaterial.GetValue(effect) is Material material && material && material != __state.PreviousMaterial)
                {
                    __state.Sample.MaterialChanges++;
                    if (!effect.ShareMaterial) __state.Sample.PrivateMaterialChanges++;
                }
            }
            current.Sample = __state.PreviousSample;
            current.Effect = __state.PreviousEffect;
        }

        private static void BeginExtension(GameObject __0, out long __state) =>
            __state = current?.Sample != null && current.Effect.gameObject == __0 ? Stopwatch.GetTimestamp() : 0;
        private static void BeginProperties(BlendModeEffect __instance, out long __state) =>
            __state = current?.Sample != null && ReferenceEquals(current.Effect, __instance) ? Stopwatch.GetTimestamp() : 0;
        private static void BeginMaterial(out long __state) => __state = current?.Sample != null ? Stopwatch.GetTimestamp() : 0;
        private static void EndExtension(long __state) => EndPhase(__state, Phase.Extension);
        private static void EndProperties(long __state) => EndPhase(__state, Phase.Properties);
        private static void EndMaterial(long __state) => EndPhase(__state, Phase.NewMaterial);

        private static void EndPhase(long start, Phase phase)
        {
            if (start == 0 || current?.Sample == null) return;
            current.Sample.PhaseTicks[(int)phase] += Stopwatch.GetTimestamp() - start;
            current.Sample.PhaseCalls[(int)phase]++;
        }

        private static double Milliseconds(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

        private static void EndLoad(Capture __state, bool __runOriginal, Exception __exception)
        {
            if (__state == null) return;
            long elapsed = Stopwatch.GetTimestamp() - __state.Start;
            current = null;
            count = __state.Setups;
            complete = __exception == null && __runOriginal && (baseline || cloneInstrumented && __state.CloneRequests > 0
                && __state.MissingOwner == 0 && __state.OutsideImageInit == 0 && __state.Nested == 0 && __state.SkippedCallbacks == 0);
            Lg.I(FormattableString.Invariant($"BLEND_BENCH TOTAL mode={mode} stride={stride} ok={complete} ms={Milliseconds(elapsed):F3} clone_requests={__state.CloneRequests} image_setups={count} batched={DecoBatch.Batched} leftovers={DecoBatch.Leftover} other_callbacks={__state.OtherCallbacks} outside_image_init={__state.OutsideImageInit} missing_owner={__state.MissingOwner} nested={__state.Nested} skipped={__state.SkippedCallbacks}"));
            if (baseline) return;
            double cloneAndDisable = 0, properties = 0;
            foreach (Stage stage in Enum.GetValues(typeof(Stage)))
                foreach (Role role in Enum.GetValues(typeof(Role)))
                    foreach (Callback callback in Enum.GetValues(typeof(Callback)))
                    {
                        var s = __state.Stats[2 * (int)stage + (int)role, (int)callback];
                        double total = s.Estimate(s.Ticks);
                        double set = s.Estimate(s.PhaseTicks[(int)Phase.Properties]);
                        double create = s.Estimate(s.PhaseTicks[(int)Phase.Extension]);
                        if (stage == Stage.Clone && callback != Callback.Disable || stage == Stage.Setup && callback == Callback.Disable)
                            cloneAndDisable += total;
                        if (stage == Stage.Clone && callback != Callback.Disable) properties += set;
                        Lg.I(FormattableString.Invariant($"BLEND_BENCH CALLBACK stage={stage} role={role} callback={callback} calls={s.Calls} samples={s.Timed} sample_ms={Milliseconds(s.Ticks):F3} est_ms={total:F3} extension_calls_sample={s.PhaseCalls[(int)Phase.Extension]} extension_est_ms={create:F3} properties_calls_sample={s.PhaseCalls[(int)Phase.Properties]} properties_est_ms={set:F3} new_calls_sample={s.PhaseCalls[(int)Phase.NewMaterial]} new_est_ms={s.Estimate(s.PhaseTicks[(int)Phase.NewMaterial]):F3} material_ref_changes_sample={s.MaterialChanges} private_ref_changes_sample={s.PrivateMaterialChanges} rest_est_ms={total - create - set:F3}"));
                    }
            if (stride == 0) return;
            var clock = new long[257];
            for (int i = 0; i < clock.Length; i++)
            {
                long a = Stopwatch.GetTimestamp();
                clock[i] = Stopwatch.GetTimestamp() - a;
            }
            Array.Sort(clock);
            Lg.I(FormattableString.Invariant($"BLEND_BENCH BUDGET valid={complete} callback_est_ms={cloneAndDisable:F3} clone_properties_est_ms={properties:F3} clock_pair_median_ns={Milliseconds(clock[clock.Length / 2]) * 1e6:F1}"));
        }

        private static void Status()
        {
            LoadWBlendLazy.Report();
            var game = ADOBase.customLevel;
            if (!game) return;
            int none = 0, nonNone = 0, unknown = 0, components = 0, action = 0;
            foreach (var e in game.decorations)
            {
                if (e == null || !e.active || e.eventType != LevelEventType.AddDecoration) continue;
                if (!e.TryGet<DecorationBlendMode>("blendMode", out var value) || !Enum.IsDefined(typeof(DecorationBlendMode), value)) unknown++;
                else if (value == DecorationBlendMode.None) none++;
                else nonNone++;
                if (e.TryGet<string>("components", out var component) && !string.IsNullOrEmpty(component)) components++;
            }
            foreach (var e in game.events)
                if (e != null && e.ContainsKey("blendMode")) action++;

            var methods = new[] { CreateMethod, SetupMethod, BlendMethod, PropertiesMethod, EffectMethod("Awake"), EffectMethod("OnEnable"), EffectMethod("OnDisable"),
                EffectMethod(nameof(BlendModeEffect.InitializeComponentExtension)), AccessTools.Method(typeof(ComponentExtension), nameof(ComponentExtension.CreateForObject)),
                AccessTools.Method(typeof(SharedMaterials), nameof(SharedMaterials.GetSharedFor)) };
            foreach (var method in methods)
            {
                if (method == null) continue;
                var patches = Harmony.GetPatchInfo(method);
                if (patches == null) continue;
                var foreign = patches.Prefixes.Concat(patches.Postfixes).Concat(patches.Transpilers).Concat(patches.Finalizers)
                    .Where(p => p.PatchMethod?.DeclaringType?.Assembly != typeof(BlendBench).Assembly).Select(p => p.owner).Distinct().ToArray();
                Lg.I($"BLEND_BENCH PATCH method={method.DeclaringType.Name}.{method.Name} owners={string.Join(",", patches.Owners.OrderBy(x => x, StringComparer.Ordinal))} foreign={string.Join(",", foreign)}");
            }
            Lg.I($"BLEND_BENCH STATUS initial_none={none} initial_non_none={nonNone} initial_unknown={unknown} custom_components={components} action_blend_keys={action} batch={DecoBatch.Enabled} pipeline={DecoBatch.PipelineEnabled} gpu_product={GpuDecoPlayer.Product}");
        }

        private static void ToggleForAudit(string arg)
        {
            var args = arg.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            var game = ADOBase.customLevel;
            if (!game || !game.decManager || args.Length != 2 || !Enum.TryParse<DecorationBlendMode>(args[1], out var mode)
                || !Enum.IsDefined(typeof(DecorationBlendMode), mode))
                throw new ArgumentException("blendbench toggle <index|lastnone> <mode>: 커스텀 맵 필요");
            var decorations = game.decManager.allDecorations;
            int index;
            if (args[0] == "lastnone")
                index = decorations.FindLastIndex(d => d is scrVisualDecoration visual && visual && visual.decType == DecorationType.Image
                    && visual.blendModeEffect && !visual.blendModeEffect.enabled
                    && visual.blendModeEffect.gameObject.activeInHierarchy
                    && visual.sourceLevelEvent.TryGet<DecorationBlendMode>("blendMode", out var initial) && initial == DecorationBlendMode.None);
            else if (!int.TryParse(args[0], out index)) throw new ArgumentException("blendbench toggle: 장식 번호가 필요함");

            if (index < 0 || index >= decorations.Count || !(decorations[index] is scrVisualDecoration target) || !target
                || target.decType != DecorationType.Image || !target.blendModeEffect || !target.blendModeEffect.IsComponentExtensionValid)
                throw new InvalidOperationException("blendbench toggle: 유효한 이미지 장식과 스프라이트 extension 필요");
            target.SetBlendMode(mode);
            if (target.blendModeEffect.enabled != (mode != DecorationBlendMode.None) || !target.blendModeEffect.IsComponentExtensionValid)
                throw new InvalidOperationException("blendbench toggle: 효과 상태 또는 extension 불일치");
            Lg.I($"BLEND_BENCH TOGGLE index={index} mode={mode} enabled={target.blendModeEffect.enabled} family={target.blendModeEffect.ShaderFamily} extension={ExtensionType(target.blendModeEffect)}");
        }

        private static void Watch()
        {
            var game = ADOBase.customLevel;
            if (!game || !game.decManager || ADOBase.isLevelEditor) throw new InvalidOperationException("blendbench watch: 먼저 플레이어에서 맵을 열어야 함");
            watchCalls = watchEnables = 0;
            watchManager = game.decManager;
            harmony = new Harmony(Owner);
            try { harmony.Patch(BlendMethod, prefix: Patch(nameof(WatchBlend), Priority.First)); }
            catch { Stop(); throw; }
        }

        private static void WatchBlend(scrVisualDecoration __instance, DecorationBlendMode __0)
        {
            if (__0 == DecorationBlendMode.None || !watchManager || __instance.manager != watchManager) return;
            watchCalls++;
            var sprite = __instance.blendModeEffect;
            var mesh = __instance.meshBlendModeEffect;
            if ((!sprite || sprite.enabled) && (!mesh || mesh.enabled)) return;
            if (++watchEnables > 8) return;
            var frames = new StackTrace(1, false).GetFrames();
            string callers = frames == null ? "" : string.Join(",", frames.Take(8).Select(f => f.GetMethod()?.Name));
            Lg.I($"BLEND_BENCH WATCH_ENABLE mode={__0} sprite_enabled={(sprite && sprite.enabled)} mesh_enabled={(mesh && mesh.enabled)} callers={callers}");
        }
    }
}
#endif
