#if AUTOTEST
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using ADOFAI;
using HarmonyLib;

namespace StutterFix
{
    // Measure the next real load. Repeating Setup on live decorations would append tag/hitbox entries.
    internal static class SetupBench
    {
        internal const string Owner = "StutterFix.loadw.bench";
        private static readonly string[] phases = {
            "image-input", "general-input", "placement-components-floor", "tags-sprite-selection",
            "visual-hitbox", "common-output", "GetOrAddSprite", "gameObject.name", "Json.Deserialize"
        };
        private static readonly long[] ticks = new long[phases.Length];
        private static readonly int[] counts = new int[phases.Length];
        private static Harmony harmony;
        private static bool armed, recording, complete, instrumented;
        private static int stride, remaining, thread, calls;

        internal static void Command(string arg)
        {
            if (arg == "report")
            {
                bool ok = complete;
                if (stride != 0)
                    for (int i = 0; i < 6; i++) ok &= counts[i] > 0 && counts[i] == counts[5];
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
            armed = recording = complete = instrumented = false;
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
            recording = false;
            complete = __exception == null && (stride == 0 || instrumented);
            double us = 1e6 / Stopwatch.Frequency;
            Lg.I(FormattableString.Invariant($"SETUP_BENCH_TOTAL stride={stride} ok={complete} image_calls={calls} samples={counts[5]} ms={elapsed * us / 1000:F3}"));
            if (!complete || stride == 0) return;
            long setupTicks = ticks[0] + ticks[1] + ticks[2] + ticks[3] + ticks[4] + ticks[5];
            if (counts[5] > 0)
                Lg.I(FormattableString.Invariant($"SETUP_BENCH_SAMPLE setup_us={setupTicks * us / counts[5]:F3} setup_less_sprite_us={(setupTicks - ticks[6]) * us / counts[5]:F3}"));
            for (int i = 0; i < phases.Length; i++)
                Lg.I(FormattableString.Invariant($"SETUP_BENCH_PHASE {phases[i]} samples={counts[i]} us_per_call={(counts[i] == 0 ? 0 : ticks[i] * us / counts[i]):F3}"));
        }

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
            ticks[phase] += now - from;
            counts[phase]++;
            return now;
        }

        public static long StartSpan(long sample) => sample == 0 ? 0 : Stopwatch.GetTimestamp();

        public static IEnumerable<CodeInstruction> Transpile(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
        {
            instrumented = false;
            var code = new List<CodeInstruction>(instructions);
            int image = Call(code, typeof(scrDecoration), "get_gameObjectName");
            int placement = Call(code, typeof(scrDecoration), "SetPlacementType");
            int tags = Call(code, typeof(string), "Split");
            int visual = Call(code, typeof(scrVisualDecoration), "SetBlendMode");
            int output = code.FindIndex(c => c.opcode == OpCodes.Stfld && Equals(c.operand, AccessTools.Field(typeof(scrDecoration), "startRot")));
            int end = code.FindIndex(c => c.opcode == OpCodes.Ret);
            int sprite = Call(code, typeof(TextureManager), nameof(TextureManager.GetOrAddSprite));
            int name = Call(code, typeof(UnityEngine.Object), "set_name");
            int json = code.FindIndex(c => IsCall(c) && c.operand is MethodInfo m && m.Name == "Deserialize" && m.DeclaringType?.Name == "Json");
            if (!(0 < sprite && sprite < image && image < name && name < json && json < placement && placement < tags
                && tags < visual && visual < output && output < end && end == code.Count - 1)) return code;

            var sample = generator.DeclareLocal(typeof(long));
            var span = generator.DeclareLocal(typeof(long));
            var mark = AccessTools.Method(typeof(SetupBench), nameof(Mark));
            var start = AccessTools.Method(typeof(SetupBench), nameof(StartSpan));
            var result = new List<CodeInstruction>(code.Count + 48) {
                new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldarg_1),
                new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(SetupBench), nameof(BeginSample))),
                new CodeInstruction(OpCodes.Stloc, sample)
            };
            int[] boundaries = { image, placement, tags, visual, output, end };
            int[] spans = { sprite, name, json };
            for (int i = 0; i < code.Count; i++)
            {
                int phase = Array.IndexOf(boundaries, i);
                int sub = Array.IndexOf(spans, i);
                if (phase >= 0 || sub >= 0)
                {
                    var load = new CodeInstruction(OpCodes.Ldloc, sample);
                    foreach (object label in SetupCfpFix.Labels(code[i])) SetupCfpFix.Labels(load).Add(label);
                    load.blocks.AddRange(code[i].blocks);
                    SetupCfpFix.Labels(code[i]).Clear();
                    code[i].blocks.Clear();
                    result.Add(load);
                    if (phase >= 0) result.Add(new CodeInstruction(OpCodes.Ldc_I4, phase));
                    result.Add(new CodeInstruction(OpCodes.Call, phase >= 0 ? mark : start));
                    result.Add(new CodeInstruction(OpCodes.Stloc, phase >= 0 ? sample : span));
                }
                result.Add(code[i]);
                if (sub >= 0)
                {
                    result.Add(new CodeInstruction(OpCodes.Ldloc, span));
                    result.Add(new CodeInstruction(OpCodes.Ldc_I4, 6 + sub));
                    result.Add(new CodeInstruction(OpCodes.Call, mark));
                    result.Add(new CodeInstruction(OpCodes.Pop));
                }
            }
            instrumented = true;
            return result;
        }

        private static bool IsCall(CodeInstruction c) => c.opcode == OpCodes.Call || c.opcode == OpCodes.Callvirt;

        private static int Call(List<CodeInstruction> code, Type owner, string method) =>
            code.FindIndex(c => IsCall(c) && c.operand is MethodInfo m && m.DeclaringType == owner && m.Name == method);
    }
}
#endif
