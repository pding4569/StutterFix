using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using ADOFAI;
using DG.Tweening;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    internal static class MoveDecoPreDecode
    {
        // Decode and its value conversions were checked against this game assembly.
        private static readonly Guid GameModule = new Guid("fb63caec-cafd-4f16-b465-a2f54fd038b5");
        private static readonly char[] TagSeparator = { ' ' };
        private static readonly string[] NoTag = { "NO TAG" };
        private static AccessTools.FieldRef<Dictionary<string, object>, int> dataVersion;
        private static AccessTools.FieldRef<Dictionary<string, bool>, int> disabledVersion;
        private static MethodBase[] dependencies;
        private static string harmonyId;
        private static Batch current;

        internal static void Install(Harmony harmony)
        {
            if (typeof(ffxMoveDecorationsPlus).Module.ModuleVersionId != GameModule)
            {
                Lg.I("[Load G] 지원하는 게임 모듈과 달라 미리 계산을 끔");
                return;
            }
            dataVersion = GetVersion<object>();
            disabledVersion = GetVersion<bool>();
            if (!TracksWrites(dataVersion, new object(), new object()) ||
                !TracksWrites(disabledVersion, false, true))
            {
                Lg.I("[Load G] 사전 변경 버전을 확인하지 못해 미리 계산을 끔");
                return;
            }

            var decode = AccessTools.Method(typeof(ffxMoveDecorationsPlus), nameof(ffxMoveDecorationsPlus.Decode));
            dependencies = new[]
            {
                decode,
                AccessTools.Method(typeof(LevelEvent), nameof(LevelEvent.GetData)),
                AccessTools.PropertyGetter(typeof(LevelEvent), "Item"),
                AccessTools.Method(typeof(LevelEvent), nameof(LevelEvent.Get)),
                AccessTools.Method(typeof(LevelEvent), nameof(LevelEvent.GetFloat)),
                AccessTools.Method(typeof(LevelEvent), nameof(LevelEvent.GetBool)),
                AccessTools.Method(typeof(LevelEvent), nameof(LevelEvent.GetInt)),
                AccessTools.Method(typeof(LevelEvent), nameof(LevelEvent.GetString)),
                AccessTools.Method(typeof(LevelEvent), nameof(LevelEvent.GetColor)),
                AccessTools.Method(typeof(RDUtils), nameof(RDUtils.HexToColor)),
                AccessTools.Method(typeof(RDUtils), nameof(RDUtils.TryHexToColor)),
            };
            harmonyId = harmony.Id;
            var loadSignature = new[] { typeof(string), typeof(LoadResult).MakeByRefType() };
            var gameLoad = AccessTools.Method(typeof(scnGame), nameof(scnGame.LoadLevel), loadSignature);
            var levelLoad = AccessTools.Method(typeof(LevelData), nameof(LevelData.LoadLevel), loadSignature);
            harmony.Patch(decode, prefix: new HarmonyMethod(typeof(MoveDecoPreDecode), nameof(DecodePrefix)) { priority = Priority.Last });
            harmony.Patch(AccessTools.Method(typeof(scnGame), "OnDestroy"),
                prefix: new HarmonyMethod(typeof(MoveDecoPreDecode), nameof(DestroyPrefix)));
            harmony.Patch(gameLoad,
                prefix: new HarmonyMethod(typeof(MoveDecoPreDecode), nameof(Forget)) { priority = Priority.First },
                finalizer: new HarmonyMethod(typeof(MoveDecoPreDecode), nameof(GameLoadFinalizer)));
            harmony.Patch(levelLoad, postfix: new HarmonyMethod(typeof(MoveDecoPreDecode), nameof(LevelLoaded)) { priority = Priority.Last });
        }

        private static AccessTools.FieldRef<Dictionary<string, T>, int> GetVersion<T>()
        {
            var field = AccessTools.Field(typeof(Dictionary<string, T>), "_version");
            return field?.FieldType == typeof(int) ? AccessTools.FieldRefAccess<Dictionary<string, T>, int>(field) : null;
        }

        private static bool TracksWrites<T>(AccessTools.FieldRef<Dictionary<string, T>, int> version, T before, T after)
        {
            if (version == null) return false;
            var dictionary = new Dictionary<string, T> { { "probe", before } };
            int stamp = version(dictionary);
            dictionary["probe"] = after;
            if (version(dictionary) == stamp) return false;
            stamp = version(dictionary);
            dictionary.Remove("probe");
            if (version(dictionary) == stamp) return false;
            dictionary.Add("probe", before);
            stamp = version(dictionary);
            dictionary.Clear();
            return version(dictionary) != stamp;
        }

        private static bool HasForeignPatch()
        {
            foreach (var method in dependencies)
            {
                if (method == null) return true;
                var patches = Harmony.GetPatchInfo(method);
                if (patches == null) continue;
                foreach (var owner in patches.Owners)
                    if (owner != harmonyId && (Foreign.Ours(owner) || Foreign.Yield("장식 이동 미리 풀기", method, owner))) return true;
            }
            return false;
        }

        internal static void Forget()
        {
            var batch = current;
            current = null;
            batch?.Stop();
        }

        private static void DestroyPrefix(scnGame __instance)
        {
            if (ReferenceEquals(current?.Level, __instance.levelData)) Forget();
        }

        private static Exception GameLoadFinalizer(bool __result, Exception __exception)
        {
            if (!__result || __exception != null) Forget();
            return __exception;
        }

        private static void LevelLoaded(LevelData __instance, bool __result, ref LoadResult __1)
        {
            if (!__result || __1 != LoadResult.Successful || Main.Config?.PreDecodeMoveDeco != true) return;
            var game = scnGame.instance;
            if (game == null || !ReferenceEquals(game.levelData, __instance)) return;
            Forget();
            try
            {
                if (HasForeignPatch())
                {
                    Lg.I("[Load G] Decode 또는 값 읽기에 다른 패치가 있어 미리 계산을 끔");
                    return;
                }
                var watch = Stopwatch.StartNew();
                var batch = new Batch(__instance);
                if (batch.Count == 0) return;
                current = batch;
                batch.Start();
                Lg.I($"[Load G] events={batch.Count} kickoff_ms={watch.Elapsed.TotalMilliseconds:F2}");
            }
            catch (Exception ex)
            {
                Forget();
                Lg.I("[Load G] 미리 계산 시작 실패: " + ex.Message);
            }
        }

        // Stop speculative work after the first application. Ready entries stay available
        // for later passes as long as the same event and dictionary stamps still match.
        internal static void EndPass(LevelData level)
        {
            var batch = current;
            if (batch == null || !ReferenceEquals(batch.Level, level)) return;
            bool first = !batch.Stopped;
            batch.Stop();
            if (first || (Edition.AutoTest && batch.Hits + batch.Unpublished + batch.Changed > 0))
                Lg.I($"[Load G] pass first={first} hits={batch.Hits} unpublished={batch.Unpublished} changed={batch.Changed} events={batch.Count}");
            batch.Hits = batch.Unpublished = batch.Changed = 0;
        }

        private static bool DecodePrefix(ffxMoveDecorationsPlus __instance, LevelEvent __0)
        {
            var batch = current;
            if (batch == null || FfxReuse.Verifying || Main.Config?.PreDecodeMoveDeco != true ||
                __0 == null || __0.eventType != LevelEventType.MoveDecorations || __instance.targetTags == null ||
                !batch.Index.TryGetValue(__0, out int index)) return true;
            ref var entry = ref batch.Entries[index];
            if (!Volatile.Read(ref entry.Ready))
            {
                batch.Unpublished++;
                return true;
            }
            if (!ReferenceEquals(entry.Data, __0.GetData()) ||
                !ReferenceEquals(entry.Disabled, __0.disabled) || !entry.VersionsMatch())
            {
                batch.Changed++;
                return true;
            }
            entry.Values.Apply(__instance);
            batch.Hits++;
            return false;
        }

        private sealed class Batch
        {
            internal readonly LevelData Level;
            internal readonly Dictionary<LevelEvent, int> Index;
            internal readonly Entry[] Entries;
            internal int Count => Index.Count;
            internal int Hits, Unpublished, Changed;
            private volatile bool stopped;
            private int next;
            internal bool Stopped => stopped;

            internal Batch(LevelData level)
            {
                Level = level;
                var events = level.levelEvents;
                int eligible = 0;
                foreach (var evt in events)
                    if (evt.eventType == LevelEventType.MoveDecorations && evt.active) eligible++;
                Index = new Dictionary<LevelEvent, int>(eligible, FfxReuse.RefEq<LevelEvent>.I);
                Entries = new Entry[eligible];
                foreach (var evt in events)
                {
                    if (evt.eventType != LevelEventType.MoveDecorations || !evt.active) continue;
                    var data = evt.GetData();
                    var disabled = evt.disabled;
                    if (data == null || disabled == null ||
                        !ReferenceEquals(data.Comparer, EqualityComparer<string>.Default) ||
                        !ReferenceEquals(disabled.Comparer, EqualityComparer<string>.Default)) continue;
                    int index = Index.Count;
                    if (Index.TryAdd(evt, index)) Entries[index] = new Entry(data, disabled);
                }
            }

            internal void Start()
            {
                int workers = Math.Max(1, Math.Min(4, Environment.ProcessorCount - 1));
                workers = Math.Min(workers, (Count + 255) / 256);
                for (int i = 0; i < workers; i++)
                    new Thread(Work) { IsBackground = true, Name = "StutterFix.MoveDeco", Priority = System.Threading.ThreadPriority.BelowNormal }.Start();
            }

            internal void Stop() => stopped = true;

            private void Work()
            {
                int limit = Count;
                const int chunk = 128;
                while (!stopped)
                {
                    int start = Interlocked.Add(ref next, chunk) - chunk;
                    if (start >= limit) return;
                    int end = Math.Min(start + chunk, limit);
                    for (int i = start; i < end && !stopped; i++)
                    {
                        ref var entry = ref Entries[i];
                        // The stamps were sampled before starting workers, on the game's
                        // main thread. A later edit invalidates even an overlapping read.
                        if (!entry.VersionsMatch()) continue;
                        try
                        {
                            entry.Values = new Values(entry.Data, entry.Disabled);
                            if (!stopped && entry.VersionsMatch()) Volatile.Write(ref entry.Ready, true);
                        }
                        catch (Exception)
                        {
                            // Unexpected values follow the original Decode, including its errors.
                        }
                    }
                }
            }
        }

        private struct Entry
        {
            internal readonly Dictionary<string, object> Data;
            internal readonly Dictionary<string, bool> Disabled;
            private readonly int dataStamp, disabledStamp;
            internal Values Values;
            internal bool Ready;

            internal Entry(Dictionary<string, object> data, Dictionary<string, bool> disabled)
            {
                Data = data;
                Disabled = disabled;
                dataStamp = dataVersion(data);
                disabledStamp = disabledVersion(disabled);
                Values = default;
                Ready = false;
            }

            internal bool VersionsMatch() => dataStamp == Volatile.Read(ref dataVersion(Data)) &&
                disabledStamp == Volatile.Read(ref disabledVersion(Disabled));
        }

        [Flags]
        private enum Used
        {
            Placement = 1 << 0, Visible = 1 << 1, Image = 1 << 2, Size = 1 << 3, Crop = 1 << 4,
            Depth = 1 << 5, Parallax = 1 << 6, ParallaxOffset = 1 << 7, Position = 1 << 8,
            Pivot = 1 << 9, Rotation = 1 << 10, Scale = 1 << 11, Color = 1 << 12, Opacity = 1 << 13,
            Smoothing = 1 << 14, Mask = 1 << 15, MaskDepth = 1 << 16, MaskFront = 1 << 17, MaskBack = 1 << 18,
        }

        private readonly struct Values
        {
            private readonly Vector2 size, crop, parallax, parallaxOffset, position, pivot, scale;
            private readonly float beats, rotation, opacity;
            private readonly int depth, maskFront, maskBack;
            private readonly bool visible, smoothing, maskDepth;
            private readonly DecPlacementType placement;
            private readonly MaskingType mask;
            private readonly string image;
            private readonly Color color;
            private readonly string[] tags;
            private readonly Ease ease;
            private readonly Used used;

            internal Values(Dictionary<string, object> data, Dictionary<string, bool> disabled)
            {
                const string placementKey = "relativeTo", visibleKey = "visible", imageKey = "decorationImage",
                    sizeKey = "originalSize", cropKey = "cropPivotOffset", depthKey = "depth", parallaxKey = "parallax",
                    parallaxOffsetKey = "parallaxOffset", positionKey = "positionOffset", pivotKey = "pivotOffset",
                    rotationKey = "rotationOffset", scaleKey = "scale", colorKey = "color", opacityKey = "opacity",
                    smoothingKey = "imageSmoothing", maskKey = "maskingType", maskDepthKey = "useMaskingDepth",
                    maskFrontKey = "maskingFrontDepth", maskBackKey = "maskingBackDepth";

                beats = Read<float>(data, "duration");
                placement = (DecPlacementType)data[placementKey];
                visible = Read<bool>(data, visibleKey);
                image = Read<string>(data, imageKey);
                size = (Vector2)data[sizeKey];
                crop = (Vector2)data[cropKey];
                depth = Read<int>(data, depthKey);
                parallax = (Vector2)data[parallaxKey];
                parallaxOffset = (Vector2)data[parallaxOffsetKey];
                position = (Vector2)data[positionKey];
                pivot = (Vector2)data[pivotKey];
                rotation = Read<float>(data, rotationKey);
                scale = (Vector2)data[scaleKey] / 100f;
                color = ((string)data[colorKey]).HexToColor();
                opacity = Read<float>(data, opacityKey) / 100f;
                smoothing = Read<bool>(data, smoothingKey);
                mask = (MaskingType)data[maskKey];
                maskDepth = Read<bool>(data, maskDepthKey);
                maskFront = Read<int>(data, maskFrontKey);
                maskBack = Read<int>(data, maskBackKey);
                var split = ((string)data["tag"]).Split(TagSeparator, StringSplitOptions.RemoveEmptyEntries);
                tags = split.Length == 0 ? NoTag : split;
                ease = (Ease)data["ease"];

                used = Flag(disabled, placementKey, Used.Placement) | Flag(disabled, visibleKey, Used.Visible)
                    | Flag(disabled, imageKey, Used.Image) | Flag(disabled, sizeKey, Used.Size)
                    | Flag(disabled, cropKey, Used.Crop) | Flag(disabled, depthKey, Used.Depth)
                    | Flag(disabled, parallaxKey, Used.Parallax) | Flag(disabled, parallaxOffsetKey, Used.ParallaxOffset)
                    | Flag(disabled, positionKey, Used.Position) | Flag(disabled, pivotKey, Used.Pivot)
                    | Flag(disabled, rotationKey, Used.Rotation) | Flag(disabled, scaleKey, Used.Scale)
                    | Flag(disabled, colorKey, Used.Color) | Flag(disabled, opacityKey, Used.Opacity)
                    | Flag(disabled, smoothingKey, Used.Smoothing) | Flag(disabled, maskKey, Used.Mask)
                    | Flag(disabled, maskDepthKey, Used.MaskDepth) | Flag(disabled, maskFrontKey, Used.MaskFront)
                    | Flag(disabled, maskBackKey, Used.MaskBack);
            }

            private static T Read<T>(Dictionary<string, object> data, string key) =>
                data.TryGetValue(key, out object value) ? (T)value : default;

            private static Used Flag(Dictionary<string, bool> disabled, string key, Used flag) => disabled[key] ? 0 : flag;

            internal void Apply(ffxMoveDecorationsPlus effect)
            {
                float tileSize = ADOBase.controller.tileSize;
                effect.decManager = scnGame.suitableDecManager;
                effect.duration = beats * effect.crotchet;
                effect.movementType = placement;
                effect.movementTypeUsed = (used & Used.Placement) != 0;
                effect.visible = visible;
                effect.visibleUsed = (used & Used.Visible) != 0;
                effect.targetImageFilename = image;
                effect.imageFilenameUsed = (used & Used.Image) != 0;
                effect.targetOriginalSize = size;
                effect.originalSizeUsed = (used & Used.Size) != 0;
                effect.targetCropPivotOffset = crop;
                effect.cropPivotOffsetUsed = (used & Used.Crop) != 0;
                effect.targetDepth = depth;
                effect.depthUsed = (used & Used.Depth) != 0;
                effect.targetParallax = parallax;
                effect.parallaxUsed = (used & Used.Parallax) != 0;
                effect.parallaxOffsetUsed = (used & Used.ParallaxOffset) != 0;
                effect.targetParallaxOffset = tileSize * parallaxOffset;
                effect.positionUsed = (used & Used.Position) != 0;
                effect.targetPos = tileSize * position;
                effect.pivotUsed = (used & Used.Pivot) != 0;
                effect.targetPivot = tileSize * pivot;
                effect.targetRot = rotation;
                effect.rotationUsed = (used & Used.Rotation) != 0;
                effect.targetScaleV2 = scale;
                effect.scaleUsed = (used & Used.Scale) != 0;
                effect.targetColor = color;
                effect.colorUsed = (used & Used.Color) != 0;
                effect.targetOpacity = opacity;
                effect.opacityUsed = (used & Used.Opacity) != 0;
                effect.targetSmoothing = smoothing;
                effect.smoothingUsed = (used & Used.Smoothing) != 0;
                effect.targetMaskingType = mask;
                effect.maskingTypeUsed = (used & Used.Mask) != 0;
                effect.targetUseMaskingDepth = maskDepth;
                effect.useMaskingDepthUsed = (used & Used.MaskDepth) != 0;
                effect.targetMaskingFrontDepth = maskFront;
                effect.maskingFrontDepthUsed = (used & Used.MaskFront) != 0;
                effect.targetMaskingBackDepth = maskBack;
                effect.maskingBackDepthUsed = (used & Used.MaskBack) != 0;
                effect.targetTags.AddRange(tags);
                effect.ease = ease;
            }
        }
    }
}
