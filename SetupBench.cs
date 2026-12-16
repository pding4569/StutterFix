#if AUTOTEST
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using ADOFAI;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    // Measure the next real load. Repeating Setup on live decorations would append tag/hitbox entries.
    internal static class SetupBench
    {
        internal const string Owner = "StutterFix.loadw.bench";
        private enum Phase
        {
            ImageFilePrep, ImageTileCrop, ImageBlendMask, General, Placement, TagsAndSelection, Blend, SpriteAndTile,
            Mask, HitboxValues, HitboxUpdate, PositionScale, DepthParallax, ColorVisibleRotation, FiltersCollider,
            SpriteCall, ImagePath, NameRead, NameWrite, Json, SpriteSelection, FilterCall,
            SpriteHitBody, SpriteMissBody, SpriteHitBeforeTime, SpriteHitTimeCache, SpriteHitTimeDisk,
            SpriteHitTimeOther, SpriteHitAfterTime,
            BlendSpriteEffect, BlendMeshEffect, BlendSpriteMaterial, BlendSpriteShader, BlendNewMeshMaterial,
            BlendMeshMaterial, BlendEnum
        }

        private static readonly string[] phases = {
            "image-file-prep-including-sprite", "image-tile-crop-values", "image-blend-mask-values", "general-input", "placement-components-floor",
            "tags-sprite-selection", "visual-blend", "visual-sprite-tile-size", "visual-mask",
            "visual-hitbox-event-values", "visual-hitbox-update", "output-position-scale", "output-depth-parallax",
            "output-color-visible-rotation", "output-filter-cache-collider",
            "GetOrAddSprite", "image-path-directory-combine", "gameObjectName", "gameObject.name",
            "Json.Deserialize", "visual-sprite-table", "output-cfp-call",
            "sprite-hit-body", "sprite-miss-body", "sprite-hit-before-file-time", "sprite-hit-file-time-cache",
            "sprite-hit-file-time-disk", "sprite-hit-file-time-uncached", "sprite-hit-after-file-time",
            "visual-blend-sprite-effect-enabled", "visual-blend-mesh-effect-enabled", "visual-blend-sprite-material-get",
            "visual-blend-sprite-shader-set", "visual-blend-mesh-material-new", "visual-blend-mesh-material-set", "visual-blend-enum-parse"
        };
        private static readonly long[] ticks = new long[phases.Length];
        private static readonly int[] counts = new int[phases.Length];
        private static Harmony harmony;
        private static bool armed, recording, complete, instrumented, spriteInstrumented, blendInstrumented;
        [ThreadStatic] private static bool nextSprite;
        [ThreadStatic] private static scrDecoration nextBlend;
        private static int stride, remaining, thread, calls;

        internal static void Command(string arg)
        {
            if (arg == "report")
            {
                bool ok = complete;
                if (stride != 0)
                {
                    for (int i = 0; i <= (int)Phase.FiltersCollider; i++) ok &= counts[i] > 0 && counts[i] == counts[0];
                    int none = counts[(int)Phase.BlendSpriteMaterial];
                    ok &= counts[(int)Phase.BlendSpriteEffect] == counts[0] && counts[(int)Phase.BlendMeshEffect] == counts[0]
                        && none + counts[(int)Phase.BlendEnum] == counts[0] && counts[(int)Phase.BlendSpriteShader] == none
                        && counts[(int)Phase.BlendMeshMaterial] == none && counts[(int)Phase.BlendNewMeshMaterial] <= none;
                }
                Stop();
                if (!ok) throw new InvalidOperationException("setupbench: 완료된 장식 표본 없음");
                return;
            }
            if (harmony != null) throw new InvalidOperationException("setupbench: 이전 실행을 report로 끝내야 함");
            if (arg == "baseline") stride = 0;
            else if (!int.TryParse(arg, out stride) || stride < 2) throw new ArgumentException("setupbench baseline | <stride >= 2> | report");
            calls = 0;
            remaining = stride;
            Array.Clear(ticks, 0, ticks.Length);
            Array.Clear(counts, 0, counts.Length);
            harmony = new Harmony(Owner);
            try
            {
                if (stride != 0)
                {
                    var setup = AccessTools.Method(typeof(scrDecoration), nameof(scrDecoration.Setup),
                        new[] { typeof(LevelEvent), typeof(bool).MakeByRefType(), typeof(bool) });
                    harmony.Patch(setup, transpiler: new HarmonyMethod(typeof(SetupBench), nameof(Transpile)) { priority = Priority.Last });
                    if (!instrumented) throw new InvalidOperationException("setupbench: Setup IL 경계를 확인하지 못함");
                    var sprite = AccessTools.Method(typeof(TextureManager), nameof(TextureManager.GetOrAddSprite),
                        new[] { typeof(string), typeof(string), typeof(LoadResult).MakeByRefType() });
                    harmony.Patch(sprite, transpiler: new HarmonyMethod(typeof(SetupBench), nameof(TranspileSprite)) { priority = Priority.Last });
                    if (!spriteInstrumented) throw new InvalidOperationException("setupbench: GetOrAddSprite IL 경계를 확인하지 못함");
                    var blend = AccessTools.Method(typeof(scrVisualDecoration), nameof(scrVisualDecoration.SetBlendMode),
                        new[] { typeof(DecorationBlendMode) });
                    harmony.Patch(blend, transpiler: new HarmonyMethod(typeof(SetupBench), nameof(TranspileBlend)) { priority = Priority.Last });
                    if (!blendInstrumented) throw new InvalidOperationException("setupbench: SetBlendMode IL 경계를 확인하지 못함");
                }
                var load = AccessTools.Method(typeof(scnGame), nameof(scnGame.UpdateDecorationObjects), new[] { typeof(bool) });
                harmony.Patch(load,
                    prefix: new HarmonyMethod(typeof(SetupBench), nameof(BeginLoad)) { priority = Priority.First },
                    finalizer: new HarmonyMethod(typeof(SetupBench), nameof(EndLoad)) { priority = Priority.Last });
                armed = true;
            }
            catch
            {
                Stop();
                throw;
            }
        }

        internal static void Stop()
        {
            armed = recording = complete = instrumented = spriteInstrumented = blendInstrumented = nextSprite = false;
            nextBlend = null;
            var active = harmony;
            harmony = null;
            active?.UnpatchAll(Owner);
        }

        private static void BeginLoad(scnGame __instance, bool reloadDecorations, out long __state)
        {
            __state = 0;
            if (!armed || !reloadDecorations || ADOBase.isLevelEditor || __instance != ADOBase.customLevel) return;
            armed = false;
            thread = Environment.CurrentManagedThreadId;
            recording = stride != 0;
            __state = Stopwatch.GetTimestamp();
        }

        private static void EndLoad(long __state, Exception __exception)
        {
            if (__state == 0) return;
            long elapsed = Stopwatch.GetTimestamp() - __state;
            recording = nextSprite = false;
            nextBlend = null;
            complete = __exception == null && (stride == 0 || instrumented && spriteInstrumented && blendInstrumented);
            double us = 1e6 / Stopwatch.Frequency;
            int samples = counts[0];
            Lg.I(FormattableString.Invariant($"SETUP_BENCH_TOTAL stride={stride} ok={complete} image_calls={calls} samples={samples} ms={elapsed * us / 1000:F3}"));
            if (!complete || stride == 0) return;
            if (samples > 0)
            {
                long spriteTicks = ticks[(int)Phase.SpriteCall];
                long setupTicks = Sum(Phase.ImageFilePrep, Phase.FiltersCollider);
                Lg.I(FormattableString.Invariant($"SETUP_BENCH_SAMPLE setup_us={setupTicks * us / samples:F3} setup_less_sprite_us={(setupTicks - spriteTicks) * us / samples:F3}"));
                Report("image-input", Sum(Phase.ImageFilePrep, Phase.ImageBlendMask), samples, us);
                Report("image-file-prep-less-sprite", ticks[0] - spriteTicks, samples, us);
                Report("visual-hitbox", Sum(Phase.Blend, Phase.HitboxUpdate), samples, us);
                Report("common-output", Sum(Phase.PositionScale, Phase.FiltersCollider), samples, us);
                long body = Sum(Phase.SpriteHitBody, Phase.SpriteMissBody);
                Report("sprite-wrapper-and-hooks", spriteTicks - body, counts[(int)Phase.SpriteCall], us);
            }
            for (int i = 0; i < phases.Length; i++)
                Report(phases[i], ticks[i], counts[i], us);
        }

        private static long Sum(Phase first, Phase last)
        {
            long total = 0;
            for (int i = (int)first; i <= (int)last; i++) total += ticks[i];
            return total;
        }

        private static void Report(string name, long total, int count, double us) =>
            Lg.I(FormattableString.Invariant($"SETUP_BENCH_PHASE {name} samples={count} us_per_call={(count == 0 ? 0 : total * us / count):F3}"));

        public static long BeginSample(scrDecoration deco, LevelEvent ev)
        {
            if (!recording || thread != Environment.CurrentManagedThreadId || deco.decType != DecorationType.Image
                || ev == null || ev.eventType != LevelEventType.AddDecoration) return 0;
            calls++;
            if (--remaining != 0) return 0;
            remaining = stride;
            return Stopwatch.GetTimestamp();
        }

        public static long Mark(long from, int phase)
        {
            if (from == 0) return 0;
            long now = Stopwatch.GetTimestamp();
            Record((Phase)phase, now - from);
            return now;
        }

        private static void Record(Phase phase, long elapsed)
        {
            ticks[(int)phase] += elapsed;
            counts[(int)phase]++;
        }

        public static long StartSprite()
        {
            nextSprite = true;
            return Stopwatch.GetTimestamp();
        }

        public static void EndSprite(long start)
        {
            nextSprite = false;
            Mark(start, (int)Phase.SpriteCall);
        }

        public static void ArmBlend(scrDecoration deco) => nextBlend = deco;

        public static bool BeginBlend(scrVisualDecoration deco)
        {
            if (ReferenceEquals(nextBlend, null) || !ReferenceEquals(nextBlend, deco)) return false;
            nextBlend = null;
            return true;
        }

        public static IEnumerable<CodeInstruction> Transpile(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
        {
            instrumented = false;
            var code = new List<CodeInstruction>(instructions);
            int tileKey = code.FindIndex(c => c.opcode == OpCodes.Ldstr && Equals(c.operand, "tile"));
            int blendKey = code.FindIndex(c => c.opcode == OpCodes.Ldstr && Equals(c.operand, "blendMode"));
            int image = Call(code, typeof(scrDecoration), "get_gameObjectName");
            int placement = Call(code, typeof(scrDecoration), "SetPlacementType");
            int tags = Call(code, typeof(string), "Split");
            int visual = Call(code, typeof(scrVisualDecoration), "SetBlendMode");
            int mask = Call(code, typeof(scrVisualDecoration), "SetMaskingType");
            int maskDepth = Call(code, typeof(scrVisualDecoration), "SetMaskingDepth");
            int hitbox = Call(code, typeof(scrDecoration), "UpdateHitbox");
            int output = code.FindIndex(c => c.opcode == OpCodes.Stfld && Equals(c.operand, AccessTools.Field(typeof(scrDecoration), "startRot")));
            int depth = Call(code, typeof(scrDecoration), "SetDepth");
            int color = Call(code, typeof(scrDecoration), "SetColor");
            int rotation = Call(code, typeof(scrDecoration), "SetRotation");
            int end = code.FindIndex(c => c.opcode == OpCodes.Ret);
            int sprite = Call(code, typeof(TextureManager), nameof(TextureManager.GetOrAddSprite));
            int pathStart = Call(code, typeof(ADOBase), "get_levelPath");
            int pathEnd = code.FindIndex(c => IsCall(c) && c.operand is MethodInfo m && m.Name == "Combine"
                && (m.DeclaringType == typeof(System.IO.Path) || m.DeclaringType == typeof(SetupCfpFix)));
            int name = Call(code, typeof(UnityEngine.Object), "set_name");
            int json = code.FindIndex(c => IsCall(c) && c.operand is MethodInfo m && m.Name == "Deserialize" && m.DeclaringType?.Name == "Json");
            int selection = Call(code, typeof(Dictionary<string, TextureManager.CustomSprite>), "TryGetValue");
            int filterCall = Call(code, typeof(SetupCfpFix), nameof(SetupCfpFix.Cfp));
            if (!(0 < pathStart && pathStart < pathEnd && pathEnd < sprite && sprite < tileKey - 1
                && code[tileKey - 1].opcode == OpCodes.Ldarg_1 && tileKey < blendKey - 1
                && code[blendKey - 1].opcode == OpCodes.Ldarg_1 && blendKey < image && image < name && name < json
                && json < placement && placement < tags && tags < selection && selection < visual && visual + 1 < mask
                && mask < maskDepth && maskDepth + 1 < hitbox && hitbox < output && output < depth && depth < color
                && color < rotation && rotation + 1 < end && end == code.Count - 1)) return code;

            var sample = generator.DeclareLocal(typeof(long));
            var span = generator.DeclareLocal(typeof(long));
            var result = new List<CodeInstruction>(code.Count + 150) {
                new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldarg_1),
                Hook(nameof(BeginSample)),
                new CodeInstruction(OpCodes.Stloc, sample)
            };
            int[] boundaries = { tileKey - 1, blendKey - 1, image, placement, tags, visual, visual + 1, mask, maskDepth + 1,
                hitbox, output, depth, color, rotation + 1, end };
            (int Start, int End, Phase Phase)[] spans = {
                (pathStart, pathEnd, Phase.ImagePath), (sprite, sprite, Phase.SpriteCall),
                (image, image, Phase.NameRead), (name, name, Phase.NameWrite), (json, json, Phase.Json),
                (selection, selection, Phase.SpriteSelection), (filterCall, filterCall, Phase.FilterCall)
            };
            for (int i = 0; i < code.Count; i++)
            {
                int phase = Array.IndexOf(boundaries, i);
                int startSpan = Array.FindIndex(spans, s => s.Start == i);
                int endSpan = Array.FindIndex(spans, s => s.End == i);
                if (phase >= 0 || startSpan >= 0)
                {
                    var load = new CodeInstruction(OpCodes.Ldloc, sample);
                    MoveEntry(code[i], load);
                    var skip = generator.DefineLabel();
                    result.Add(load);
                    result.Add(new CodeInstruction(OpCodes.Brfalse, skip));
                    if (phase >= 0)
                    {
                        result.Add(new CodeInstruction(OpCodes.Ldloc, sample));
                        result.Add(new CodeInstruction(OpCodes.Ldc_I4, phase));
                        result.Add(Hook(nameof(Mark)));
                        result.Add(new CodeInstruction(OpCodes.Stloc, sample));
                    }
                    if (i == visual || i == visual + 1)
                    {
                        result.Add(new CodeInstruction(i == visual ? OpCodes.Ldarg_0 : OpCodes.Ldnull));
                        result.Add(Hook(nameof(ArmBlend)));
                    }
                    if (startSpan >= 0)
                    {
                        result.Add(spans[startSpan].Phase == Phase.SpriteCall ? Hook(nameof(StartSprite))
                            : new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(Stopwatch), nameof(Stopwatch.GetTimestamp))));
                        result.Add(new CodeInstruction(OpCodes.Stloc, span));
                    }
                    SetupCfpFix.Labels(code[i]).Add(skip);
                }
                result.Add(code[i]);
                if (endSpan >= 0)
                {
                    var skip = generator.DefineLabel();
                    result.Add(new CodeInstruction(OpCodes.Ldloc, sample));
                    result.Add(new CodeInstruction(OpCodes.Brfalse, skip));
                    result.Add(new CodeInstruction(OpCodes.Ldloc, span));
                    if (spans[endSpan].Phase == Phase.SpriteCall) result.Add(Hook(nameof(EndSprite)));
                    else
                    {
                        result.Add(new CodeInstruction(OpCodes.Ldc_I4, (int)spans[endSpan].Phase));
                        result.Add(Hook(nameof(Mark)));
                        result.Add(new CodeInstruction(OpCodes.Pop));
                    }
                    var next = new CodeInstruction(OpCodes.Nop);
                    SetupCfpFix.Labels(next).Add(skip);
                    result.Add(next);
                }
            }
            instrumented = true;
            return result;
        }

        public static IEnumerable<CodeInstruction> TranspileBlend(IEnumerable<CodeInstruction> instructions, ILGenerator il)
        {
            blendInstrumented = false;
            var code = new List<CodeInstruction>(instructions);
            var enabled = AccessTools.PropertySetter(typeof(Behaviour), nameof(Behaviour.enabled));
            var fastEnabled = AccessTools.Method(typeof(LoadWSetupFast), nameof(LoadWSetupFast.SetBlendEffectEnabled));
            var fastParse = AccessTools.Method(typeof(LoadWSetupFast), nameof(LoadWSetupFast.ParseBlendMode));
            var materialCtor = AccessTools.Constructor(typeof(Material), new[] { typeof(Shader) });
            bool IsEnabled(CodeInstruction c) => c.Calls(enabled) || c.Calls(fastEnabled);
            int spriteEffect = code.FindIndex(IsEnabled);
            int meshEffect = code.FindLastIndex(IsEnabled);
            int parse = code.FindIndex(c => c.Calls(LoadWSetupFast.BlendEnumParse) || c.Calls(fastParse));
            int spriteMaterial = Call(code, typeof(Renderer), "get_material");
            int spriteShader = Call(code, typeof(Material), "set_shader");
            int newMeshMaterial = code.FindIndex(c => c.opcode == OpCodes.Newobj && Equals(c.operand, materialCtor));
            int meshMaterial = Call(code, typeof(Renderer), "set_material");
            if (!(0 < spriteEffect && spriteEffect < meshEffect && meshEffect < parse - 3 && parse < spriteMaterial
                && spriteMaterial < spriteShader && spriteShader < newMeshMaterial && newMeshMaterial < meshMaterial)
                || code.FindIndex(spriteEffect + 1, IsEnabled) != meshEffect || code[0].blocks.Count != 0) return code;
            var parseStart = code[parse - 3];
            if (code[parse].Calls(fastParse) ? parseStart.opcode != OpCodes.Ldarg_1
                : parseStart.opcode != OpCodes.Ldarga && parseStart.opcode != OpCodes.Ldarga_S) return code;

            var spans = new (int Start, int End, Phase Phase)[] {
                (spriteEffect, spriteEffect, Phase.BlendSpriteEffect), (meshEffect, meshEffect, Phase.BlendMeshEffect),
                (parse - 3, parse, Phase.BlendEnum), (spriteMaterial, spriteMaterial, Phase.BlendSpriteMaterial),
                (spriteShader, spriteShader, Phase.BlendSpriteShader), (newMeshMaterial, newMeshMaterial, Phase.BlendNewMeshMaterial),
                (meshMaterial, meshMaterial, Phase.BlendMeshMaterial)
            };
            var sample = il.DeclareLocal(typeof(bool));
            var spanTime = il.DeclareLocal(typeof(long));
            var result = new List<CodeInstruction>(code.Count + 72) {
                new CodeInstruction(OpCodes.Ldarg_0), Hook(nameof(BeginBlend)), new CodeInstruction(OpCodes.Stloc, sample)
            };
            for (int i = 0; i < code.Count; i++)
            {
                int start = Array.FindIndex(spans, s => s.Start == i);
                int end = Array.FindIndex(spans, s => s.End == i);
                if (start >= 0)
                {
                    var load = new CodeInstruction(OpCodes.Ldloc, sample);
                    var skip = il.DefineLabel();
                    MoveEntry(code[i], load);
                    result.Add(load);
                    result.Add(new CodeInstruction(OpCodes.Brfalse, skip));
                    result.Add(new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(Stopwatch), nameof(Stopwatch.GetTimestamp))));
                    result.Add(new CodeInstruction(OpCodes.Stloc, spanTime));
                    SetupCfpFix.Labels(code[i]).Add(skip);
                }
                result.Add(code[i]);
                if (end >= 0)
                {
                    var skip = il.DefineLabel();
                    result.Add(new CodeInstruction(OpCodes.Ldloc, sample));
                    result.Add(new CodeInstruction(OpCodes.Brfalse, skip));
                    result.Add(new CodeInstruction(OpCodes.Ldloc, spanTime));
                    result.Add(new CodeInstruction(OpCodes.Ldc_I4, (int)spans[end].Phase));
                    result.Add(Hook(nameof(Mark)));
                    result.Add(new CodeInstruction(OpCodes.Pop));
                    var next = new CodeInstruction(OpCodes.Nop);
                    SetupCfpFix.Labels(next).Add(skip);
                    result.Add(next);
                }
            }
            blendInstrumented = true;
            return result;
        }

        public struct SpriteSample
        {
            internal long Start, Before, After, CacheHits, CacheMisses;
            internal PhaseBucket TimeBucket;
        }

        public enum PhaseBucket { Uncached, Cached, Disk }

        public static SpriteSample BeginSpriteBody()
        {
            if (!nextSprite) return default;
            nextSprite = false;
            return new SpriteSample { Start = Stopwatch.GetTimestamp() };
        }

        public static void BeforeFileTime(ref SpriteSample sample)
        {
            if (sample.Start == 0) return;
            sample.CacheHits = LoadFix.TimeHits;
            sample.CacheMisses = LoadFix.TimeMisses;
            sample.Before = Stopwatch.GetTimestamp();
        }

        public static void AfterFileTime(ref SpriteSample sample)
        {
            if (sample.Start == 0) return;
            sample.After = Stopwatch.GetTimestamp();
            if (LoadFix.TimeMisses != sample.CacheMisses) sample.TimeBucket = PhaseBucket.Disk;
            else if (LoadFix.TimeHits != sample.CacheHits) sample.TimeBucket = PhaseBucket.Cached;
        }

        public static void EndSpriteBody(ref SpriteSample sample, int compare)
        {
            if (sample.Start == 0) return;
            long end = Stopwatch.GetTimestamp();
            if (compare != 0 || sample.After == 0)
            {
                Record(Phase.SpriteMissBody, end - sample.Start);
                return;
            }
            Record(Phase.SpriteHitBody, end - sample.Start);
            Record(Phase.SpriteHitBeforeTime, sample.Before - sample.Start);
            var bucket = sample.TimeBucket == PhaseBucket.Cached ? Phase.SpriteHitTimeCache
                : sample.TimeBucket == PhaseBucket.Disk ? Phase.SpriteHitTimeDisk : Phase.SpriteHitTimeOther;
            Record(bucket, sample.After - sample.Before);
            Record(Phase.SpriteHitAfterTime, end - sample.After);
        }

        public static IEnumerable<CodeInstruction> TranspileSprite(IEnumerable<CodeInstruction> instructions, ILGenerator il)
        {
            spriteInstrumented = false;
            var code = new List<CodeInstruction>(instructions);
            int start = code.FindIndex(c => IsCall(c) && c.operand is MethodInfo m && m.DeclaringType == typeof(LoadFix)
                && (m.Name == nameof(LoadFix.WriteTime) || m.Name == nameof(LoadFix.WriteSpriteTime)));
            int end = start;
            if (start < 0)
            {
                var ctor = AccessTools.Constructor(typeof(System.IO.FileInfo), new[] { typeof(string) });
                start = code.FindIndex(c => c.opcode == OpCodes.Newobj && Equals(c.operand, ctor));
                end = Call(code, typeof(System.IO.FileSystemInfo), "get_LastWriteTimeUtc");
            }
            int compare = Call(code, typeof(DateTime), "Compare");
            if (start < 1 || end < start || compare <= end || code[start - 1].opcode != OpCodes.Ldarg_2
                || !code.Exists(c => c.opcode == OpCodes.Ret)) return code;

            var sample = il.DeclareLocal(typeof(SpriteSample));
            var comparison = il.DeclareLocal(typeof(int));
            var result = new List<CodeInstruction>(code.Count + 24) {
                Hook(nameof(BeginSpriteBody)), new CodeInstruction(OpCodes.Stloc, sample),
                new CodeInstruction(OpCodes.Ldc_I4_1), new CodeInstruction(OpCodes.Stloc, comparison)
            };
            for (int i = 0; i < code.Count; i++)
            {
                bool returning = code[i].opcode == OpCodes.Ret;
                if (i == start || returning)
                {
                    var bypass = EmitSpriteProbe(result, il, sample, returning ? nameof(EndSpriteBody) : nameof(BeforeFileTime),
                        returning ? comparison : null, code[i]);
                    SetupCfpFix.Labels(code[i]).Add(bypass);
                }
                result.Add(code[i]);
                if (i == end)
                {
                    var next = new CodeInstruction(OpCodes.Nop);
                    SetupCfpFix.Labels(next).Add(EmitSpriteProbe(result, il, sample, nameof(AfterFileTime)));
                    result.Add(next);
                }
                if (i == compare)
                {
                    result.Add(new CodeInstruction(OpCodes.Dup));
                    result.Add(new CodeInstruction(OpCodes.Stloc, comparison));
                }
            }
            spriteInstrumented = true;
            return result;
        }

        private static Label EmitSpriteProbe(List<CodeInstruction> code, ILGenerator il, LocalBuilder sample,
            string name, LocalBuilder compare = null, CodeInstruction original = null)
        {
            var bypass = il.DefineLabel();
            var load = new CodeInstruction(OpCodes.Ldloca, sample);
            if (original != null) MoveEntry(original, load);
            code.Add(load);
            code.Add(new CodeInstruction(OpCodes.Ldfld, AccessTools.Field(typeof(SpriteSample), nameof(SpriteSample.Start))));
            code.Add(new CodeInstruction(OpCodes.Brfalse, bypass));
            code.Add(new CodeInstruction(OpCodes.Ldloca, sample));
            if (compare != null) code.Add(new CodeInstruction(OpCodes.Ldloc, compare));
            code.Add(Hook(name));
            return bypass;
        }

        private static CodeInstruction Hook(string name) =>
            new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(SetupBench), name));

        private static void MoveEntry(CodeInstruction from, CodeInstruction to)
        {
            from.MoveLabelsTo(to);
            to.blocks.AddRange(from.blocks);
            from.blocks.Clear();
        }

        private static bool IsCall(CodeInstruction c) => c.opcode == OpCodes.Call || c.opcode == OpCodes.Callvirt;

        private static int Call(List<CodeInstruction> code, Type owner, string method) =>
            code.FindIndex(c => IsCall(c) && c.operand is MethodInfo m && m.DeclaringType == owner && m.Name == method);
    }
}
#endif
