using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using DG.Tweening;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace StutterFix
{
    internal static class HitTextPool
    {
        private static readonly ConstructorInfo constructor = AccessTools.Constructor(typeof(scrHitTextManager), new[] { typeof(scrPlayerManager) });
        private static readonly MethodInfo transpiler = AccessTools.Method(typeof(HitTextPool), nameof(ReuseAfterBase));
        private static readonly MethodInfo postfix = AccessTools.Method(typeof(HitTextPool), nameof(CaptureFresh));
        private static readonly MethodInfo init = AccessTools.Method(typeof(scrHitTextMesh), nameof(scrHitTextMesh.Init));
        private static readonly MethodInfo fadeInit = AccessTools.Method(typeof(HitTextFade), nameof(HitTextFade.InitPostfix));
        private static readonly HitMargin[] margins = (HitMargin[])Enum.GetValues(typeof(HitMargin));
        private const int SlotsPerMargin = 100;
        private static AccessTools.FieldRef<scrHitTextManager, Dictionary<HitMargin, scrHitTextMesh[]>> texts;
        private static AccessTools.FieldRef<scrHitTextMesh, Camera> camera;
        private static AccessTools.FieldRef<scrHitTextMesh, bool> forceOnScreen;
        private static AccessTools.FieldRef<scrHitTextMesh, float> minBorderDistance;
        private static Pool pool;
        private static bool enabled;
        private static bool reuseBranchInstalled;

        private sealed class Pool
        {
            internal GameObject Root;
            internal Inputs Inputs;
            internal scrController Owner;
            internal Scene Scene;
            internal Dictionary<HitMargin, scrHitTextMesh[]> Rows;
            internal readonly HashSet<scrHitTextMesh> Unused = new HashSet<scrHitTextMesh>();
        }

        private struct Inputs
        {
            internal RDConstants Constants;
            internal GameObject Prefab;
            internal SystemLanguage Preference, Language;
            internal TMP_FontAsset Font, Chinese, Japanese;
            internal Font Latin;
            internal Material ChineseBorder, JapaneseBorder;
            internal float FontScale, LineSpacing;
            internal ulong Visibility;

            internal bool Matches(Inputs current) =>
                Constants == current.Constants && Prefab == current.Prefab &&
                Preference == current.Preference && Language == current.Language &&
                Font == current.Font && Chinese == current.Chinese && Japanese == current.Japanese &&
                Latin == current.Latin && ChineseBorder == current.ChineseBorder && JapaneseBorder == current.JapaneseBorder &&
                FontScale.Equals(current.FontScale) && LineSpacing.Equals(current.LineSpacing) &&
                Visibility == current.Visibility;
        }

        internal static void Install(Harmony harmony)
        {
            texts = AccessTools.FieldRefAccess<scrHitTextManager, Dictionary<HitMargin, scrHitTextMesh[]>>("cachedHitTexts");
            camera = AccessTools.FieldRefAccess<scrHitTextMesh, Camera>("gameCam");
            forceOnScreen = AccessTools.FieldRefAccess<scrHitTextMesh, bool>("forceOnScreen");
            minBorderDistance = AccessTools.FieldRefAccess<scrHitTextMesh, float>("minBorderDistance");
            if (constructor == null || init == null || margins.Length > 64) return;

            var show = AccessTools.Method(typeof(scrHitTextMesh), nameof(scrHitTextMesh.Show));
            harmony.Patch(show, prefix: new HarmonyMethod(typeof(HitTextPool), nameof(MarkUsed)) { priority = Priority.First });
            harmony.Patch(constructor, postfix: new HarmonyMethod(postfix), transpiler: new HarmonyMethod(transpiler)
#if AUTOTEST
                , prefix: new HarmonyMethod(typeof(HitTextPool), nameof(BeginConstructor))
#endif
            );
            SceneManager.sceneUnloaded += OnSceneUnloaded;
        }

        private static IEnumerable<CodeInstruction> ReuseAfterBase(IEnumerable<CodeInstruction> source, ILGenerator il)
        {
            var instructions = new List<CodeInstruction>(source);
            var field = AccessTools.Field(typeof(scrHitTextManager), nameof(scrHitTextManager.playerManager));
            var gameObjectCtor = AccessTools.Constructor(typeof(GameObject), new[] { typeof(string) });
            // Current game: call base, store playerManager, then create the HitTexts root.
            reuseBranchInstalled = instructions.Count > 7 &&
                instructions[4].opcode == OpCodes.Stfld && Equals(instructions[4].operand, field) &&
                instructions[5].opcode == OpCodes.Ldarg_0 && instructions[6].opcode == OpCodes.Ldstr &&
                Equals(instructions[6].operand, "HitTexts") && instructions[7].opcode == OpCodes.Newobj &&
                Equals(instructions[7].operand, gameObjectCtor) && instructions[5].blocks.Count == 0;
            if (reuseBranchInstalled)
            {
                var fresh = il.DefineLabel();
                // Unity Mod Manager's Harmony exposes the label list through the mscorlib facade.
                ((System.Collections.IList)AccessTools.Field(typeof(CodeInstruction), "labels").GetValue(instructions[5])).Add(fresh);
                instructions.InsertRange(5, new[]
                {
                    new CodeInstruction(OpCodes.Ldarg_0),
                    CodeInstruction.Call(typeof(HitTextPool), nameof(TryReuse)),
                    new CodeInstruction(OpCodes.Brfalse, fresh),
                    new CodeInstruction(OpCodes.Ret)
                });
            }
            else Lg.I("[판정 글자 풀] 생성 호출이 달라 원래 경로 사용");
            return instructions;
        }

        private static void MarkUsed(scrHitTextMesh __instance)
        {
            // Remove only. No per-hit allocation, traversal, or Instantiate.
            pool?.Unused.Remove(__instance);
        }

        // 이 모드의 훅 + (다른 모드에 물러나는 설정이면) 다른 모드의 훅
        private static List<Patch> Known(IEnumerable<Patch> patches, MethodBase method)
        {
            var r = new List<Patch>();
            foreach (var p in patches) if (Foreign.Ours(p.owner) || Foreign.Yield("판정 글자 다시 쓰기", method, p.owner)) r.Add(p);
            return r;
        }
        private static bool SupportedPatches()
        {
            var ctorPatches = Harmony.GetPatchInfo(constructor);
            if (ctorPatches == null) return false;
            var ctorTrans = Known(ctorPatches.Transpilers, constructor); var ctorPost = Known(ctorPatches.Postfixes, constructor); var ctorPre = Known(ctorPatches.Prefixes, constructor);
            if (ctorTrans.Count != 1 || ctorTrans[0].PatchMethod != transpiler || ctorPost.Count != 1 || ctorPost[0].PatchMethod != postfix ||
                Known(ctorPatches.Finalizers, constructor).Count != 0) return false;
#if AUTOTEST
            if (ctorPre.Count != 1 || ctorPre[0].PatchMethod !=
                AccessTools.Method(typeof(HitTextPool), nameof(BeginConstructor))) return false;
#else
            if (ctorPre.Count != 0) return false;
#endif
            var initPatches = Harmony.GetPatchInfo(init);
            if (initPatches == null) return true;
            if (Known(initPatches.Prefixes, init).Count != 0 || Known(initPatches.Transpilers, init).Count != 0 || Known(initPatches.Finalizers, init).Count != 0)
                return false;
            foreach (var patch in Known(initPatches.Postfixes, init))
                if (patch.PatchMethod != fadeInit) return false;
            return true;
        }

        private static Inputs ReadInputs()
        {
            var gc = RDConstants.data;
            RDString.Setup();
            var font = RDString.fontData;
            ulong visible = 0;
            for (int i = 0; i < margins.Length; i++)
                if (Array.IndexOf(GCS.InvisibleHitMargins, margins[i]) < 0) visible |= 1UL << i;
            return new Inputs
            {
                Constants = gc, Prefab = gc.hitTextPrefab, Preference = Persistence.language, Language = RDString.language,
                Font = font.fontTMP, FontScale = font.fontScale, LineSpacing = font.lineSpacingTMP,
                Latin = gc.latinFont, Chinese = gc.chineseFontTMPro, Japanese = gc.japaneseFontTMPro,
                ChineseBorder = gc.chineseFontTMProXPerfectBorderMaterial, JapaneseBorder = gc.japaneseFontTMProXPerfectBorderMaterial,
                Visibility = visible
            };
        }

        private static bool TryReuse(scrHitTextManager manager)
        {
            if (!enabled || pool == null || Fixture || pool.Owner) return false;
            try
            {
                var owner = scrController.instance;
                if (owner && owner.camy && owner.gameObject.scene.IsValid() && pool.Scene != owner.gameObject.scene &&
                    SupportedPatches() && pool.Inputs.Matches(ReadInputs()) && CanRestore(pool))
                {
                    var cam = owner.camy.GetComponent<Camera>();
                    if (cam)
                    {
                        Reuse(pool, manager, owner, cam);
                        return true;
                    }
                }
            }
            catch (Exception ex) { Lg.W("[판정 글자 풀] " + ex.Message); }
            Release();
            return false;
        }

        private static void CaptureFresh(scrHitTextManager __instance
#if AUTOTEST
            , long __state
#endif
        )
        {
            if (Fixture) return;
            var manager = __instance;
            bool reused = pool != null && ReferenceEquals(pool.Root, manager.hitTextContainer);
            if (!reused && enabled && reuseBranchInstalled && pool == null)
            {
                try
                {
                    var owner = scrController.instance;
                    if (owner && owner.camy && SupportedPatches())
                    {
                        var inputs = ReadInputs();
                        if (inputs.Prefab && inputs.Font) Capture(manager, owner, inputs);
                    }
                }
                catch (Exception ex) { Lg.W("[판정 글자 풀] " + ex.Message); }
            }
#if AUTOTEST
            bool captured = pool != null && ReferenceEquals(pool.Root, manager.hitTextContainer);
            HitTextPoolAudit.Constructed(reused ? "reuse" : captured ? "seed" : "vanilla",
                reused ? replacements : manager.hitTextContainer ? manager.hitTextContainer.transform.childCount : 0,
                (System.Diagnostics.Stopwatch.GetTimestamp() - __state) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
#endif
        }

        private static void Capture(scrHitTextManager manager, scrController owner, Inputs inputs)
        {
            var root = manager.hitTextContainer;
            if (!root || root.scene != owner.gameObject.scene) return;
            var candidate = new Pool { Root = root, Inputs = inputs, Owner = owner, Scene = root.scene, Rows = texts(manager) };
            var prefabMesh = inputs.Prefab.GetComponentInChildren<scrHitTextMesh>(true);
            if (!prefabMesh || !CanRestore(candidate)) return;
            // An active wrapper is safe to park only when its other branches are transforms.
            foreach (var component in inputs.Prefab.GetComponentsInChildren<Component>(true))
                if (!component || (!(component is Transform) && component.transform != prefabMesh.transform &&
                    !component.transform.IsChildOf(prefabMesh.transform)))
                    return;
            foreach (var row in candidate.Rows.Values)
                foreach (var mesh in row) candidate.Unused.Add(mesh);
            Object.DontDestroyOnLoad(root);
            pool = candidate;
        }

        private static bool Visible(Inputs inputs, int i) => (inputs.Visibility & (1UL << i)) != 0;

        private static bool CanRestore(Pool candidate)
        {
            var root = candidate.Root;
            if (!root || root.name != "HitTexts" || root.layer != 0 || root.isStatic ||
                !root.CompareTag("Untagged") || root.transform.parent ||
                !root.transform.localPosition.Equals(Vector3.zero) ||
                !root.transform.localRotation.Equals(Quaternion.identity) ||
                !root.transform.localScale.Equals(Vector3.one)) return false;
            var parent = root.transform;
            int childIndex = 0, rowCount = 0, childCount = parent.childCount;
            for (int i = 0; i < margins.Length; i++)
            {
                if (!Visible(candidate.Inputs, i)) continue;
                rowCount++;
                if (!candidate.Rows.TryGetValue(margins[i], out var row) || row.Length != SlotsPerMargin) return false;
                foreach (var mesh in row)
                {
                    if (childIndex >= childCount || !mesh || !mesh.text || !mesh.xPerfectBorder ||
                        mesh.hitMargin != margins[i]) return false;
                    var clone = parent.GetChild(childIndex++);
                    if (mesh.transform != clone && !mesh.transform.IsChildOf(clone)) return false;
                }
            }
            return rowCount == candidate.Rows.Count && childIndex == childCount;
        }

        private static void Park(Pool candidate)
        {
            candidate.Root.SetActive(false);
            foreach (var row in candidate.Rows.Values)
                foreach (var mesh in row)
                    if (mesh)
                    {
                        if (!candidate.Unused.Contains(mesh)) Kill(mesh);
                        camera(mesh) = null;
                    }
            candidate.Owner = null;
        }

        private static void Kill(scrHitTextMesh mesh)
        {
            mesh.transform.DOKill();
            if (mesh.text) mesh.text.DOKill();
            if (mesh.xPerfectBorder) mesh.xPerfectBorder.DOKill();
        }

        private static void Reuse(Pool candidate, scrHitTextManager manager, scrController owner, Camera cam)
        {
            if (!ReferenceEquals(candidate.Owner, null)) Park(candidate);
            var root = candidate.Root;
            int childIndex = root.transform.childCount - 1;
#if AUTOTEST
            replacements = 0;
#endif
            for (int i = margins.Length - 1; i >= 0; i--)
            {
                if (!Visible(candidate.Inputs, i)) continue;
                var row = candidate.Rows[margins[i]];
                for (int j = row.Length - 1; j >= 0; j--, childIndex--)
                {
                    var mesh = row[j];
                    if (candidate.Unused.Contains(mesh) && mesh.dead && !mesh.gameObject.activeSelf) continue;
                    var clone = root.transform.GetChild(childIndex);
                    clone.gameObject.SetActive(false);
                    candidate.Unused.Remove(mesh);
                    HitTextFade.Forget(mesh);
                    // Destroy is deferred. Remove the hidden clone from the live hierarchy now.
                    clone.SetParent(null, false);
                    Object.Destroy(clone.gameObject);
                    row[j] = null;
#if AUTOTEST
                    replacements++;
#endif
                }
            }

            root.SetActive(true);
            childIndex = 0;
            for (int i = 0; i < margins.Length; i++)
            {
                if (!Visible(candidate.Inputs, i)) continue;
                var row = candidate.Rows[margins[i]];
                for (int j = 0; j < row.Length; j++, childIndex++)
                {
                    var mesh = row[j];
                    if (!mesh)
                    {
                        var clone = Object.Instantiate(candidate.Inputs.Prefab, root.transform);
                        mesh = clone.GetComponentInChildren<scrHitTextMesh>();
                        mesh.Init(margins[i]);
                        clone.transform.SetSiblingIndex(childIndex);
                        row[j] = mesh;
                        candidate.Unused.Add(mesh);
                    }
                    camera(mesh) = cam;
                    forceOnScreen(mesh) = owner.forceHitTextOnScreen;
                    minBorderDistance(mesh) = owner.hitTextMinBorderDistance;
                }
            }

            manager.hitTextContainer = root;
            texts(manager) = candidate.Rows;
            candidate.Owner = owner;
            candidate.Scene = owner.gameObject.scene;
        }

        private static void OnSceneUnloaded(Scene scene)
        {
            if (pool == null || pool.Scene != scene) return;
            try
            {
                if (!pool.Root) { pool = null; return; }
                Park(pool);
                pool.Scene = default;
            }
            catch (Exception ex) { Release(); Lg.W("[판정 글자 풀] " + ex.Message); }
        }

        internal static void Configure(bool value)
        {
            enabled = value;
            if (!value) Release();
        }

        private static void Release()
        {
            var old = pool;
            pool = null;
            if (old == null || !old.Root) return;
            if (old.Owner && old.Scene.isLoaded)
            {
                SceneManager.MoveGameObjectToScene(old.Root, old.Scene);
                return;
            }
            old.Root.SetActive(false);
            foreach (var row in old.Rows.Values)
                foreach (var mesh in row)
                {
                    if (!mesh) continue;
                    if (!old.Unused.Contains(mesh)) Kill(mesh);
                    HitTextFade.Forget(mesh);
                }
            Object.Destroy(old.Root);
        }

        internal static void Unload()
        {
            SceneManager.sceneUnloaded -= OnSceneUnloaded;
            Configure(false);
        }

#if AUTOTEST
        private static int replacements;
        internal static bool Fixture;
        private static void BeginConstructor(out long __state) => __state = System.Diagnostics.Stopwatch.GetTimestamp();
        internal static Dictionary<HitMargin, scrHitTextMesh[]> Rows(scrHitTextManager manager) => texts(manager);
        internal static Camera MeshCamera(scrHitTextMesh mesh) => camera(mesh);
        internal static bool MeshForceOnScreen(scrHitTextMesh mesh) => forceOnScreen(mesh);
        internal static float MeshMinBorderDistance(scrHitTextMesh mesh) => minBorderDistance(mesh);
#else
        private const bool Fixture = false;
#endif
    }
}
