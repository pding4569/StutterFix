using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using ADOFAI;
using BlendModes;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    internal static class LoadWBlendLazy
    {
        private const string Owner = "StutterFix.loadw.blendlazy";
        private const string ExtensionFieldName = "сomponentExtension"; // 게임 필드의 첫 글자는 키릴 문자다.
        private const string EffectStateName = "componentExtensionState";
        private const string BlendMaterialName = "blendMaterial";
        private const string MaterialDirtyName = "isMaterialDirty";
        private const string ExtensionStateName = "state";
        private static readonly MethodInfo AwakeMethod = AccessTools.DeclaredMethod(typeof(BlendModeEffect), "Awake");
        private static readonly MethodInfo EnableMethod = AccessTools.DeclaredMethod(typeof(BlendModeEffect), "OnEnable");
        private static readonly MethodInfo DisableMethod = AccessTools.DeclaredMethod(typeof(BlendModeEffect), "OnDisable");
        private static readonly MethodInfo Initialize = AccessTools.DeclaredMethod(typeof(BlendModeEffect), nameof(BlendModeEffect.InitializeComponentExtension));
        private static readonly MethodInfo CreateMaterial = AccessTools.DeclaredMethod(typeof(BlendModeEffect), "CreateBlendMaterial", new[] { typeof(Shader) });
        private static readonly MethodInfo Setter = AccessTools.DeclaredMethod(typeof(scrVisualDecoration), nameof(scrVisualDecoration.SetBlendMode), new[] { typeof(DecorationBlendMode) });
        private static readonly MethodInfo Reset = AccessTools.DeclaredMethod(typeof(scrDecorationManager), nameof(scrDecorationManager.ResetDecorations));

#if AUTOTEST
        internal static readonly FieldInfo EffectState = AccessTools.DeclaredField(typeof(BlendModeEffect), EffectStateName);
        internal static readonly FieldInfo BlendMaterial = AccessTools.DeclaredField(typeof(BlendModeEffect), BlendMaterialName);
        internal static readonly FieldInfo MaterialDirty = AccessTools.DeclaredField(typeof(BlendModeEffect), MaterialDirtyName);
        internal static readonly FieldInfo ExtensionState = AccessTools.DeclaredField(typeof(ComponentExtension), ExtensionStateName);
#endif
        internal static readonly FieldInfo SpriteDefaultMaterial = AccessTools.DeclaredField(typeof(RendererExtension<SpriteRenderer>), "defaultMaterial");

        private static AccessTools.FieldRef<BlendModeEffect, ComponentExtension> extensionRef;
        private static AccessTools.FieldRef<BlendModeEffect, ComponentExtensionState> effectStateRef;
        private static AccessTools.FieldRef<ComponentExtension, ComponentExtensionState> extensionStateRef;
        private static AccessTools.FieldRef<BlendModeEffect, string> familyRef;
        private static AccessTools.FieldRef<BlendModeEffect, Material> materialRef;
        private static AccessTools.FieldRef<BlendModeEffect, bool> dirtyRef;
        private static AccessTools.FieldRef<Material> defaultMaterialRef;
        private static Func<Shader, Material> createMaterial;

        private static Harmony harmony;
        private static bool requested, awakeSite, enableSite;
        private static string installBlock;
        private static string lastUsage = "used=0 block=no_load";
        private static int resets;
        [ThreadStatic] private static Scope load;
        [ThreadStatic] private static Scope cloning;

        internal sealed class Scope
        {
            internal GameObject Prefab;
            internal scrDecorationManager Manager;
            internal Transform Parent;
            internal Template Sample;
            internal readonly Dictionary<BlendModeEffect, Deferred> Pending = new Dictionary<BlendModeEffect, Deferred>();
            internal string Block;
            internal scrVisualDecoration LastUsed;
            internal int Samples, Awake, Enable, Used, NonNone, Recovered, PrivateMaterials, Skipped, Late;
            internal bool[] Plan;     // 이번 묶음의 순서대로 블렌드를 쓰는 장식인가 (없으면 모두 만든다)
            internal int PlanAt;
        }

        internal sealed class Template
        {
            internal Material Material, DefaultMaterial;
            internal BlendModeEffect Source;
            internal Shader Shader;
            internal string Family;
            internal ShaderProperty[] Properties;
            internal bool Shared;
        }

        internal struct Deferred
        {
            internal Template Sample;
            internal Material Material;
            internal SpriteRenderer Renderer;
            internal bool Enabled;
            internal bool Unused;     // 블렌드 없는 장식이라 블렌드용 재질을 만들지 않았다
        }

        // 블렌드 없는 장식의 블렌드용 재질(게임은 복제할 때 하나씩 만들고 다시 쓰지 않는다, Arche 28,808개 약 0.16초)을 만들지 않는다.
        // 나중에 블렌드가 켜지면 게임의 SetMaterialProperties 가 재질이 없는 것을 보고 새로 만든다. 다만 그때는 재질 번호(같은 깊이의 그리기 순서)가
        // 원래보다 뒤가 되므로, 사용자가 블렌드를 바꿀 수 있는 편집기에서는 하지 않는다. 맵 이벤트가 블렌드를 바꾸는 맵은 CheckEvents 가 이미 뺀다.
        internal static bool SkipUnused = true;
        internal static bool WantsPlan => SkipUnused && load != null && load.Block == null && !ADOBase.isLevelEditor;
        private static Material MakePrivate(Template sample)
        {
            var m = createMaterial(sample.Shader);
            m.CopyPropertiesFromMaterial(sample.Material);
            return m;
        }
        private static void Ensure(Scope scope, ref Deferred entry)
        {
            if (!entry.Unused) return;
            entry.Unused = false; entry.Material = MakePrivate(entry.Sample); scope.PrivateMaterials++; scope.Late++;
        }

        internal static void Configure(bool enabled)
        {
            if (requested == enabled) return;
            if (!enabled) { Uninstall(); return; }
            requested = true;
            try
            {
                extensionRef = AccessTools.FieldRefAccess<BlendModeEffect, ComponentExtension>(ExtensionFieldName);
                effectStateRef = AccessTools.FieldRefAccess<BlendModeEffect, ComponentExtensionState>(EffectStateName);
                extensionStateRef = AccessTools.FieldRefAccess<ComponentExtension, ComponentExtensionState>(ExtensionStateName);
                familyRef = AccessTools.FieldRefAccess<BlendModeEffect, string>("shaderFamily");
                materialRef = AccessTools.FieldRefAccess<BlendModeEffect, Material>(BlendMaterialName);
                dirtyRef = AccessTools.FieldRefAccess<BlendModeEffect, bool>(MaterialDirtyName);
                defaultMaterialRef = AccessTools.StaticFieldRefAccess<Material>(SpriteDefaultMaterial);
                createMaterial = (Func<Shader, Material>)CreateMaterial.CreateDelegate(typeof(Func<Shader, Material>));

                harmony = new Harmony(Owner);
                harmony.Hook(AwakeMethod, transpiler: Patch(nameof(TranspileCallback)));
                harmony.Hook(EnableMethod, transpiler: Patch(nameof(TranspileCallback)));
                if (!awakeSite || !enableSite) throw new InvalidOperationException("Awake/OnEnable IL");
                harmony.Hook(DisableMethod, prefix: Patch(nameof(BeforeDisable)));
                harmony.Hook(Setter, prefix: Patch(nameof(BeforeSetter)));
                harmony.Hook(Reset, prefix: Patch(nameof(BeforeReset)));
                installBlock = null;
            }
            catch (Exception ex)
            {
                RemoveHooks();
                installBlock = "hook:" + ex.GetType().Name;
                Lg.I("LOADW_BLEND_PATCH " + ex.Message);
            }
        }

        private static HarmonyMethod Patch(string name) => new HarmonyMethod(typeof(LoadWBlendLazy), name) { priority = Priority.First };

        private static IEnumerable<CodeInstruction> TranspileCallback(IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            var code = instructions.ToList();
            bool awake = original == AwakeMethod;
            var body = code.Where(i => i.opcode != OpCodes.Nop).ToArray();
            bool valid = body.Length == 3 && body[0].opcode == OpCodes.Ldarg_0 && body[1].Calls(Initialize) && body[2].opcode == OpCodes.Ret;
            if (awake) awakeSite = valid;
            else enableSite = valid;
            if (valid)
            {
                body[1].opcode = OpCodes.Call;
                body[1].operand = AccessTools.DeclaredMethod(typeof(LoadWBlendLazy), awake ? nameof(CloneAwake) : nameof(CloneEnable));
            }
            return code;
        }

        private static void RemoveHooks()
        {
            var active = harmony;
            harmony = null;
            active?.Unhook(Owner);
            awakeSite = enableSite = false;
        }

        internal static void Uninstall()
        {
            requested = false;
            try { EndLoad(); }
            finally { RemoveHooks(); resets = 0; }
        }

        internal static void BeginLoad(scnGame game, bool reloadDecorations)
        {
            if (!reloadDecorations || game != ADOBase.customLevel) return;
            if (load != null)
            {
                load.Block = "nested_load";
                EndLoad();
                return;
            }
            if (!requested) { lastUsage = "used=0 block=off"; return; }
            if (ADOBase.isOfficialLevel) { lastUsage = "used=0 block=official_level"; return; }

            var scope = new Scope { Manager = game.decManager };
            load = scope;
            try { scope.Block = CheckLoad(game, scope); }
            catch (Exception ex) { scope.Block = "gate:" + ex.GetType().Name; }
        }

        private static string CheckLoad(scnGame game, Scope scope)
        {
            if (harmony == null || !awakeSite || !enableSite) return installBlock ?? "callback_il";
            // FastBlend: SetMaterialProperties 뒤 큐에 넣고 다음 프레임 TrySwap 은 enabled=false(블렌드 없음)면 바로 돌아간다 → 건너뛴 None 장식은 영향 없음.
            // 블렌드 있는 장식은 원래 순서로 다시 돌려 FastBlend 도 같은 호출을 본다. (2026-12-16 Claude: 기본 켬 FastBlend 때문에 시간 대조 사용 0)
            if (DecoLoadBlend.Enabled) return "DecoLoadBlend";
            if (Main.Config.LoadWSetupFast) return "LoadWSetupFast";
            // GpuDeco: Setup postfix(DecoBake.SetupPostfix)는 블렌드 상태를 다시 만든 뒤 최종 상태를 모은다. 준비(Prepared)도 장식 다 만든 뒤 → 막지 않음 (12-16 Claude, decoload+framecmp 로 확인)
            if (Edition.Dev) return "dev_batch_compare";
            if (!HasBody(nameof(ComponentExtension.GetPropertyBlock), 0x14, 0x2a)
                || !HasBody(nameof(ComponentExtension.SetPropertyBlock), 0x2a)
                || !HasBody(nameof(ComponentExtension.OnEffectMaterialCreated), 0x2a)) return "extension_il";

            var guardedTypes = new[] { typeof(BlendModeEffect), typeof(ComponentExtension), typeof(ComponentExtensionState),
                typeof(SpriteRendererExtension), typeof(RendererExtension<SpriteRenderer>), typeof(SharedMaterials), typeof(ShaderProperty),
                typeof(ShaderResources), typeof(ShaderUtilities), typeof(scrLockToCamera) };
            foreach (var method in guardedTypes.SelectMany(AccessTools.GetDeclaredMethods).Cast<MethodBase>()
                .Concat(guardedTypes.SelectMany(t => t.GetConstructors(AccessTools.allDeclared)))
                .Concat(new MethodBase[] { Setter, Reset,
                    AccessTools.DeclaredMethod(typeof(scrDecoration), nameof(scrDecoration.Setup),
                        new[] { typeof(LevelEvent), typeof(bool).MakeByRefType(), typeof(bool) }),
                    AccessTools.DeclaredMethod(typeof(scrDecoration), nameof(scrDecoration.Awake)),
                    AccessTools.DeclaredMethod(typeof(scrDecoration), nameof(scrDecoration.SetPlacementType)),
                    AccessTools.DeclaredMethod(typeof(scrVisualDecoration), "Awake"),
                    AccessTools.DeclaredMethod(typeof(RDUtils), nameof(RDUtils.SetPointSamplingVariant)),
                    AccessTools.DeclaredMethod(typeof(scrDecorationManager), nameof(scrDecorationManager.CreateDecoration)),
                    AccessTools.DeclaredMethod(typeof(scnGame), nameof(scnGame.UpdateDecorationObjects)) }))
            {
                if (method == null) return "unknown_hooks";
                var info = Harmony.GetPatchInfo(method);
                if (info == null) continue;
                // Setup·CreateDecoration 의 외부 postfix/finalizer 는 블렌드 상태를 다시 만든 뒤(Setup 안 SetBlendMode)에 돌아 최종 상태만 본다 → 허용.
                // (Quartz 3.0.8 SetupInvalidatePatch 등. 2026-12-16 W5 첫 실기에서 이것 때문에 세 맵 모두 사용 0)
                // SetPlacementType 의 Quartz PlacementInvalidatePatch postfix 는 위치 캐시 무효화만(블렌드·재질을 읽지 않음, alpha-11 디컴파일 확인).
                bool afterOnly = method.Name == nameof(scrDecoration.Setup) || method.Name == nameof(scrDecorationManager.CreateDecoration)
                    || method.Name == nameof(scrDecoration.SetPlacementType) || method.Name == nameof(scnGame.UpdateDecorationObjects);
                // UpdateDecorationObjects 의 prefix 는 이 호출이 장식을 하나도 만들기 전에 돈다(Quartz DecorationPreloadPatches.UpdateDecorationsPatch = 미리 불러온 이미지 넘겨받기).
                bool wholeCallOnly = method.Name == nameof(scnGame.UpdateDecorationObjects);
                var checkedPatches = wholeCallOnly ? info.Transpilers.AsEnumerable()
                    : afterOnly ? info.Prefixes.Concat(info.Transpilers) : info.Prefixes.Concat(info.Postfixes).Concat(info.Transpilers).Concat(info.Finalizers);
                foreach (var patch in checkedPatches)
                    if (HarmonyResolve.Method(patch)?.DeclaringType?.Assembly != typeof(LoadWBlendLazy).Assembly && (Foreign.Ours(patch.owner) || Foreign.Yield("블렌드 나중에 만들기", method, patch.owner)))
                        return $"foreign_patch:{method.DeclaringType.Name}.{method.Name}/{patch.owner}";
            }

            string mapBlock = CheckEvents(game);
            if (mapBlock != null) return mapBlock;
            if (!scope.Manager || !scope.Manager.gameObject.activeInHierarchy) return "inactive_manager";
            scope.Parent = scope.Manager.transform;
            scope.Prefab = scope.Manager.prefab_visualDecoration;
            if (!scope.Prefab) return "missing_prefab";
            var visual = scope.Prefab.GetComponent<scrVisualDecoration>();
            if (!visual || !visual.blendModeEffect || !visual.meshBlendModeEffect || !visual.spriteRenderer
                || visual.blendModeEffect.gameObject != visual.spriteRenderer.gameObject || !visual.blendModeEffect.enabled
                || !ActiveInPrefab(visual.blendModeEffect.transform, visual.transform)
                || !visual.meshBlendModeEffect.transform.IsChildOf(visual.transform)
                || ActiveInPrefab(visual.meshBlendModeEffect.transform, visual.transform)
                || scope.Prefab.GetComponentsInChildren<BlendModeEffect>(true).Length != 2)
                return "prefab_shape";
            foreach (var script in scope.Prefab.GetComponentsInChildren<MonoBehaviour>(true))
                if (!script || script.GetType().Assembly != typeof(scrVisualDecoration).Assembly) return "prefab_script";
            return null;
        }

        private static bool HasBody(string name, params byte[] expected)
        {
            var method = AccessTools.DeclaredMethod(typeof(ComponentExtension), name);
            var body = method?.GetMethodBody()?.GetILAsByteArray();
            return body != null && body.SequenceEqual(expected);
        }

        private static bool ActiveInPrefab(Transform child, Transform root)
        {
            for (var t = child; t; t = t.parent)
            {
                if (!t.gameObject.activeSelf) return false;
                if (t == root) return true;
            }
            return false;
        }

        private static readonly HashSet<long> BlendDefined = new HashSet<long>(Enum.GetValues(typeof(DecorationBlendMode)).Cast<object>().Select(v => Convert.ToInt64(v)));
        private static string CheckEvents(scnGame game)
        {
            Stack<LevelEvent> nested = null;
            foreach (var action in game.events)
            {
                if (action == null) continue;
                if (action.ContainsKey("blendMode")) return "action_blend_mode";
                if (action.realEvents == null || action.realEvents.Count == 0) continue;
                nested ??= new Stack<LevelEvent>();
                foreach (var child in action.realEvents) nested.Push(child);
            }
            if (nested != null)
            {
                var seen = new HashSet<LevelEvent>();
                while (nested.Count != 0)
                {
                    var action = nested.Pop();
                    if (action == null || !seen.Add(action)) continue;
                    if (action.ContainsKey("blendMode")) return "action_blend_mode";
                    if (action.realEvents != null)
                        foreach (var child in action.realEvents) nested.Push(child);
                }
            }

            var knownComponents = new HashSet<string>(StringComparer.Ordinal);
            foreach (var decoration in game.decorations)
            {
                if (decoration == null || !decoration.active) continue;
                if (decoration.eventType == LevelEventType.AddDecoration
                    && (!decoration.TryGet<DecorationBlendMode>("blendMode", out var mode)
                        || !BlendDefined.Contains(Convert.ToInt64(mode)))) return "unknown_initial_mode";   // Enum.IsDefined 와 같음(정의된 값 목록), 장식마다 리플렉션 없이
                if (decoration.TryGet<string>("components", out var components) && !string.IsNullOrEmpty(components)
                    && knownComponents.Add(components)
                    && (components.IndexOf('[') >= 0 || !(FastJson.Parse("{" + components.Trim() + "}") is Dictionary<string, object> parsed)
                        || parsed.Keys.Any(key => key.Trim() != nameof(scrLockToCamera)))) return "custom_components";
            }
            return null;
        }

        internal static Scope BeginClone(GameObject prefab, Transform parent, bool batch, bool[] plan = null)
        {
            var previous = cloning;
            cloning = null;
            var scope = load;
            if (scope != null) { scope.Plan = plan; scope.PlanAt = 0; }
            if (scope == null || scope.Block != null) return previous;
            // Each batch starts with vanilla writes. Other prefab types can also touch shared state.
            if (batch || prefab != scope.Prefab || previous != null) scope.Sample = null;
            if (previous == null && prefab == scope.Prefab && parent == scope.Parent) cloning = scope;
            return previous;
        }

        internal static void EndClone(Scope previous) => cloning = previous;

        private static void CloneAwake(BlendModeEffect effect)
        {
            var scope = cloning;
            if (scope == null || scope.Block != null || !effect.enabled)
            { effect.InitializeComponentExtension(); return; }

            var visual = effect.GetComponentInParent<scrVisualDecoration>(true);
            if (!visual || visual.transform.parent != scope.Parent || effect != visual.blendModeEffect || !visual.spriteRenderer)
            {
                scope.Block = "unexpected_clone_effect";
                effect.InitializeComponentExtension();
                return;
            }

            int at = scope.PlanAt++;
            var sample = scope.Sample;
            if (sample == null)
            {
                bool fresh = extensionRef(effect) == null && dirtyRef(effect);
                effect.InitializeComponentExtension();
                var extension = effect.GetComponentExtension<ComponentExtension>();
                var state = effectStateRef(effect);
                var material = materialRef(effect);
                var shader = material ? material.shader : null;
                var defaultMaterial = defaultMaterialRef();
                var defaultShader = defaultMaterial ? defaultMaterial.shader : null;
                var expectedFlags = effect.ShareMaterial ? HideFlags.HideAndDontSave : HideFlags.HideInHierarchy | HideFlags.NotEditable;
                if (!fresh || extension?.GetType() != typeof(SpriteRendererExtension) || state == null
                    || !ReferenceEquals(extensionStateRef(extension), state) || state.ExtendedComponent != visual.spriteRenderer
                    || state.ShaderProperties == null || dirtyRef(effect) || !shader || material.hideFlags != expectedFlags
                    || !defaultShader || defaultShader.name != "Sprites/Default" || visual.spriteRenderer.sharedMaterial != material)
                {
                    scope.Block = "sample_state";
                    return;
                }
                scope.Sample = new Template { Family = effect.ShaderFamily, Material = material, Source = effect, Shader = shader,
                    DefaultMaterial = defaultMaterial, Properties = CopyProperties(state.ShaderProperties), Shared = effect.ShareMaterial };
                scope.Samples++;
                return;
            }

            if (!sample.Material || !sample.Shader || effect.ShareMaterial != sample.Shared
                || sample.DefaultMaterial != defaultMaterialRef() || effectStateRef(effect) == null
                || extensionRef(effect) != null || !dirtyRef(effect))
            {
                scope.Block = "clone_state";
                effect.InitializeComponentExtension();
                return;
            }
            var retained = sample.Material;
            bool unused = !sample.Shared && scope.Plan != null && at < scope.Plan.Length && !scope.Plan[at];
            if (unused) { retained = null; scope.Skipped++; }
            else if (!sample.Shared)
            {
                // Preserve the allocation site and the number/order of private Unity material IDs.
                retained = MakePrivate(sample);
                scope.PrivateMaterials++;
            }
            scope.Pending.Add(effect, new Deferred { Sample = sample, Material = retained, Renderer = visual.spriteRenderer, Unused = unused });
            scope.Awake++;
        }

        private static void CloneEnable(BlendModeEffect effect)
        {
            var scope = load;
            if (scope != null && scope.Pending.TryGetValue(effect, out var entry))
            {
                if (cloning == scope && scope.Block == null && !entry.Enabled)
                {
                    entry.Enabled = true;
                    scope.Pending[effect] = entry;
                    scope.Enable++;
                    return;
                }
                Ensure(scope, ref entry);
                var extension = Restore(scope, effect, entry);
                extension.SetRenderMaterial(entry.Material);
                scope.Recovered++;
            }
            effect.InitializeComponentExtension();
        }

        private static ShaderProperty[] CopyProperties(ShaderProperty[] source)
        {
            if (source.Length == 0) return Array.Empty<ShaderProperty>();
            var copy = new ShaderProperty[source.Length];
            for (int i = 0; i < copy.Length; i++) copy[i] = new ShaderProperty(source[i]);
            return copy;
        }

        private static void BeforeSetter(scrVisualDecoration __instance, DecorationBlendMode __0)
        {
            var scope = load;
            if (scope == null || __instance.manager != scope.Manager) return;
            var effect = __instance.blendModeEffect;
            // A private sample may become the material used by SetSprite after a non-None setter.
            if (__0 != DecorationBlendMode.None && scope.Sample?.Source == effect) scope.Sample = null;
            if (!effect || !scope.Pending.TryGetValue(effect, out var entry)) return;

            var sample = entry.Sample;
            bool full = __0 != DecorationBlendMode.None || !entry.Enabled || scope.Block != null || !entry.Unused && !entry.Material
                || sample.DefaultMaterial != defaultMaterialRef() || !effect.isActiveAndEnabled || !__instance.spriteRenderer;
            if (full) Ensure(scope, ref entry);
            var extension = Restore(scope, effect, entry);
            if (full)
            {
                extension.SetRenderMaterial(entry.Material);
                // The material and extension from Awake already exist. The full OnEnable path can reuse both.
                if (entry.Enabled) effect.InitializeComponentExtension();
                if (__0 != DecorationBlendMode.None) scope.NonNone++;
                else scope.Recovered++;
                return;
            }

            // The original setter disables the effect before reading spriteRenderer.material.
            // Its original OnDisable fills the slots with the default material. Stock SpriteRendererExtension leaves MPBs alone.
            scope.LastUsed = __instance;
            scope.Used++;
        }

        private static ComponentExtension Restore(Scope scope, BlendModeEffect effect, Deferred entry)
        {
            var state = effectStateRef(effect);
            var extension = new SpriteRendererExtension();
            state.ShaderProperties = CopyProperties(entry.Sample.Properties);
            state.ExtendedComponent = entry.Renderer;
            extensionStateRef(extension) = state;
            extensionRef(effect) = extension;
            familyRef(effect) = entry.Sample.Family;
            materialRef(effect) = entry.Material;
            dirtyRef(effect) = false;
            scope.Pending.Remove(effect);
            return extension;
        }

        private static void Replay(Scope scope, BlendModeEffect effect, Deferred entry)
        {
            if (!effect) { scope.Pending.Remove(effect); return; }
            Ensure(scope, ref entry);
            Restore(scope, effect, entry).SetRenderMaterial(entry.Material);
            if (entry.Enabled) effect.InitializeComponentExtension();
        }

        private static void BeforeDisable(BlendModeEffect __instance)
        {
            var scope = load;
            if (scope == null || !scope.Pending.TryGetValue(__instance, out var entry)) return;
            Restore(scope, __instance, entry);
            scope.Recovered++;
        }

        internal static void EndLoad()
        {
            var scope = load;
            load = cloning = null;
            if (scope == null) return;
            Exception failure = null;
            foreach (var pair in scope.Pending.ToArray())
            {
                try { Replay(scope, pair.Key, pair.Value); }
                catch (Exception ex) { failure ??= ex; }
                scope.Recovered++;
            }
            string block = scope.Block ?? (scope.Samples == 0 ? "no_clone_sample" : scope.Used == 0 ? "no_none_used" : "-");
            int lastUsed = scope.LastUsed && scope.Manager ? scope.Manager.allDecorations.IndexOf(scope.LastUsed) : -1;
            lastUsage = $"used={scope.Used} block={block} samples={scope.Samples} deferred_awake={scope.Awake} deferred_enable={scope.Enable} private_materials={scope.PrivateMaterials} skipped={scope.Skipped} late={scope.Late} replay_non_none={scope.NonNone} recovered={scope.Recovered} last_used={lastUsed}";
            Report();
            if (failure != null) throw failure;
        }

        private static void BeforeReset(scrDecorationManager __instance)
        {
            if (ADOBase.customLevel && __instance == ADOBase.customLevel.decManager) resets++;
        }

        internal static void Report() => Lg.I($"LOADW_BLEND_USE {lastUsage} enabled={requested} reset_calls={resets}");
    }
}
