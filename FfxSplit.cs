using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using ADOFAI;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    internal static partial class FfxReuse
    {
        // Child GameObjects are owned by the floor. These types have no removal callbacks
        // and only use the logical floor (MoveFloor's Start initializes a value on itself).
        internal static int SplitThreshold = 128;
        internal static int SplitCapacity = 50;
        private static readonly Guid SplitGame = new Guid("fb63caec-cafd-4f16-b465-a2f54fd038b5");
        private static bool splitReady, splitPass;
        private static Harmony splitHarmony;
        private static int splitAdded, splitCreated;
        private sealed class SplitFloor
        {
            internal readonly scrFloor Owner;
            internal readonly List<Component> Effects;
            internal readonly List<GameObject> Hosts = new List<GameObject>();
            internal int Used;
            internal SplitFloor(scrFloor owner, List<Component> effects) { Owner = owner; Effects = effects; }
        }
        private static readonly Dictionary<GameObject, SplitFloor> splitFloors = new Dictionary<GameObject, SplitFloor>(RefEq<GameObject>.I);
        private static readonly Dictionary<GameObject, scrFloor> splitHosts = new Dictionary<GameObject, scrFloor>(RefEq<GameObject>.I);

        // 2026-12-15: 시간 효과 10종 추가(SplitWide). 자기 gameObject·transform 을 타일로 쓰지 않고(floor 필드만, Awake·SetStartTime 의
        // 타일 찾기는 바꿔 끼움), 형식별 GetComponent 조회는 WaitForStartCo(ffxSetFilterPlus) 뿐이며 그 조회도 원래 순서로 돌려준다.
        // Exit 1127번 타일 9,397개(그중 ffxSetFilterPlus 8,440)가 붙이기 제곱 비용 약 2초였다.
        internal static bool SplitWide = true;
        private static bool CanSplit(Type t)
        {
            if (t == typeof(ffxMoveFloorPlus) || t == typeof(ffxMoveDecorationsPlus) || t == typeof(ffxRecolorFloorPlus)) return true;
            return SplitWide && (t == typeof(ffxSetFilterPlus) || t == typeof(ffxSetFilterAdvancedPlus) || t == typeof(ffxBloomPlus)
                || t == typeof(ffxFlashPlus) || t == typeof(ffxCameraPlus) || t == typeof(ffxShakeScreenPlus) || t == typeof(ffxHallOfMirrorsPlus)
                || t == typeof(ffxScreenTilePlus) || t == typeof(ffxScreenScrollPlus) || t == typeof(ffxCustomBackgroundPlus));
        }

        private static void InstallSplit(Harmony h, HarmonyMethod queryPatch)
        {
            if (typeof(scnGame).Module.ModuleVersionId != SplitGame) return;
            h.Patch(AccessTools.Method(typeof(scnCLS), "MoveToFloorAtPosition"), transpiler: queryPatch);
            var floorPatch = new HarmonyMethod(typeof(FfxReuse), nameof(SplitFloorTranspiler));
            h.Patch(AccessTools.Method(typeof(ffxPlusBase), nameof(ffxPlusBase.Awake)), transpiler: floorPatch,
                prefix: new HarmonyMethod(typeof(FfxReuse), nameof(AwakeMeasurePrefix)),
                finalizer: new HarmonyMethod(typeof(FfxReuse), nameof(AwakeMeasureFinalizer)));
            h.Patch(AccessTools.Method(typeof(ffxPlusBase), nameof(ffxPlusBase.SetStartTime)), transpiler: floorPatch);
            splitHarmony = h;
            splitReady = true;
        }

        public static IEnumerable<CodeInstruction> SplitFloorTranspiler(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
        {
            var code = new List<CodeInstruction>(instructions);
            bool awake = __originalMethod.Name == nameof(ffxPlusBase.Awake);
            var lookup = (awake ? cGet : goGet).MakeGenericMethod(typeof(scrFloor));
            int index = code.FindIndex(x => x.Calls(lookup));
            if (index < 0 || code.FindLastIndex(x => x.Calls(lookup)) != index)
                throw new InvalidOperationException("Unexpected floor lookup in " + __originalMethod.Name);
            ReplaceSplitCall(code[index], awake ? nameof(EffectFloor) : nameof(EffectGameObjectFloor));
            return code;
        }

        public static scrFloor EffectFloor(ffxPlusBase effect)
        {
            if (splitHosts.Count != 0 && splitHosts.TryGetValue(effect.gameObject, out var owner)) return owner;
            return effect.GetComponent<scrFloor>();
        }

        public static scrFloor EffectGameObjectFloor(GameObject go)
        {
            if (splitHosts.Count != 0 && splitHosts.TryGetValue(go, out var owner)) return owner;
            return go.GetComponent<scrFloor>();
        }

        private static bool PatchSplitPassCall(CodeInstruction ins, MethodInfo mi, bool cleanup, MethodBase method)
        {
            if (typeof(scnGame).Module.ModuleVersionId != SplitGame ||
                (ins.opcode != OpCodes.Call && ins.opcode != OpCodes.Callvirt)) return false;
            if (cleanup && mi.IsGenericMethod && mi.GetGenericArguments()[0] == typeof(ffxPlusBase))
            {
                var def = mi.GetGenericMethodDefinition();
                if (def == cGets || def == goGets)
                {
                    ReplaceSplitCall(ins, def == cGets ? nameof(ComponentEffectsForCleanup) : nameof(EffectsForCleanup));
                    return true;
                }
            }
            if (method.DeclaringType != typeof(scnGame) || method.Name != "ApplyEvent") return false;
            if (mi == AccessTools.Method(typeof(ffxPlusBase), nameof(ffxPlusBase.Decode)))
                ReplaceSplitCall(ins, nameof(DecodeMeasured));
            else if (mi == AccessTools.Method(typeof(List<ffxPlusBase>), nameof(List<ffxPlusBase>.Add)))
                ReplaceSplitCall(ins, nameof(AppendMeasured));
            else return false;
            return true;
        }

        private static void ReplaceSplitCall(CodeInstruction ins, string method)
        {
            ins.opcode = OpCodes.Call;
            ins.operand = AccessTools.Method(typeof(FfxReuse), method);
        }

        public static ffxPlusBase[] ComponentEffectsForCleanup(Component x)
        {
            if (splitFloors.Count != 0) RemoveSplitFloor(x.gameObject);
            return x.GetComponents<ffxPlusBase>();
        }

        public static ffxPlusBase[] EffectsForCleanup(GameObject go)
        {
            if (splitFloors.Count != 0) RemoveSplitFloor(go);
            return go.GetComponents<ffxPlusBase>();
        }

        private static void RemoveSplitFloor(GameObject go)
        {
            if (!splitFloors.TryGetValue(go, out var floor)) return;
            foreach (var host in floor.Hosts)
            {
                if (host != null) UnityEngine.Object.DestroyImmediate(host);
                splitHosts.Remove(host);
            }
            splitFloors.Remove(go);
        }

        private static void PruneSplit()
        {
            if (splitFloors.Count == 0) return;
            var dead = new List<GameObject>();
            foreach (var floor in splitFloors.Keys)
                if (floor == null) dead.Add(floor);
            foreach (var floor in dead) RemoveSplitFloor(floor);
        }

        internal static bool CanUninstallSplit()
        {
            PruneSplit();
            if (splitFloors.Count == 0) return true;
            Lg.I("[효과 분산] 맵을 닫은 뒤 모드를 끄거나 다시 불러오세요. 현재 타일의 효과를 유지합니다.");
            return false;
        }

        internal static void UninstallSplit()
        {
            splitReady = splitPass = profileSplit = measuringSplit = awakeOverridesPatched = dumpSplit = Verify = false;
            splitHarmony = null;
        }

        private static GameObject SplitHost<T>(GameObject go, Slot slot) where T : Component
        {
            if (!splitPass || !slot.active || !CanSplit(typeof(T)) || slot.logical.Count < SplitThreshold) return go;
            if (!splitFloors.TryGetValue(go, out var floor))
            {
                if (!go.activeInHierarchy) return go;
                var owner = go.GetComponent<scrFloor>();
                if (owner == null) return go;
                floor = new SplitFloor(owner, slot.logical);
                splitFloors.Add(go, floor);
            }
            if (floor.Used == SplitCapacity || floor.Hosts.Count == 0)
            {
                var host = new GameObject("StutterFix effects");
                host.transform.SetParent(go.transform, false);
                splitHosts.Add(host, floor.Owner);
                floor.Hosts.Add(host);
                floor.Used = 0;
                splitCreated++;
            }
            floor.Used++;
            splitAdded++;
            return floor.Hosts[floor.Hosts.Count - 1];
        }

        internal static long sgCalls, sgTicks, sgMax;
        private static bool TrySplitGet<T>(GameObject go, out T[] result) where T : Component
        {
            result = null;
            if (splitFloors.Count == 0 || (typeof(T) != typeof(ffxPlusBase) && !CanSplit(typeof(T))) ||
                !splitFloors.TryGetValue(go, out var floor)) return false;
            long t0 = Stopwatch.GetTimestamp();
            try { return TrySplitGetBody(go, floor, out result); }
            finally { long dt = Stopwatch.GetTimestamp() - t0; sgCalls++; sgTicks += dt; if (dt > sgMax) sgMax = dt; }
        }
        private static bool TrySplitGetBody<T>(GameObject go, SplitFloor floor, out T[] result) where T : Component
        {
            var direct = go.GetComponents<T>();
            var merged = new List<T>(typeof(T) == typeof(ffxPlusBase) ? floor.Effects.Count : direct.Length);
            foreach (var effect in floor.Effects)
                if (effect is T typed && typed != null && !pending.Contains(typed)) merged.Add(typed);
            foreach (var effect in direct)
                if (!pending.Contains(effect) && !logicalIndex.ContainsKey(effect) &&
                    (!inPass || !floor.Effects.Contains(effect))) merged.Add(effect);
            result = merged.ToArray();
            return true;
        }

        private static T[] SplitChildren<T>(GameObject go, T[] root, T[] children) where T : Component
        {
            var descendants = new List<T>();
            foreach (var effect in children)
            {
                if (effect == null) continue;
                var host = effect.gameObject;
                if (!ReferenceEquals(host, go) && !splitHosts.ContainsKey(host)) descendants.Add(effect);
            }
            var tail = Arrange(descendants.ToArray());
            if (tail.Length == 0) return root;
            var result = new T[root.Length + tail.Length];
            root.CopyTo(result, 0);
            tail.CopyTo(result, root.Length);
            return result;
        }

        private static bool profileSplit, measuringSplit, awakeOverridesPatched, dumpSplit;
        private static int addDepth, awakeDepth, gc0, gc1, gc2;
        private static long addTicks, awakeTicks, decodeTicks, appendTicks, profileStart;
        private static int addSamples, awakeSamples, decodeSamples, appendSamples;

        private static void BeginSplitPass(List<LevelEvent> events)
        {
            splitAdded = splitCreated = 0;
            splitPass = splitReady && inPass && Main.Config.SplitFloorEffects && ADOBase.customLevel != null && events != null;
            if (splitPass)
            {
                // Arbitrary calls can inspect physical components and bypass the game lookups.
                foreach (var e in events)
                    if (e.active && (e.eventType == LevelEventType.CallMethod || e.eventType == LevelEventType.AddComponent))
                    {
                        splitPass = false;
                        break;
                    }
            }
            measuringSplit = splitReady && profileSplit;
            if (!measuringSplit) return;
            addTicks = awakeTicks = decodeTicks = appendTicks = 0;
            addSamples = awakeSamples = decodeSamples = appendSamples = 0;
            gc0 = GC.CollectionCount(0);
            gc1 = GC.CollectionCount(1);
            gc2 = GC.CollectionCount(2);
            profileStart = Stopwatch.GetTimestamp();
        }

        private static T AddMeasured<T>(GameObject host) where T : Component
        {
#if AUTOTEST
            if (typeof(T) == typeof(ffxMoveDecorationsPlus) && LoadYProfile.CollectingEditor)
            {
                var time = LoadYProfile.EnterEditor("move_ffx_add_component");
                try { return AddNative<T>(host); }
                finally { LoadYProfile.End(time); }
            }
#endif
            return AddNative<T>(host);
        }

        private static T AddNative<T>(GameObject host) where T : Component
        {
            if (!measuringSplit) return host.AddComponent<T>();
            long start = Stopwatch.GetTimestamp();
            addDepth++;
            try { return host.AddComponent<T>(); }
            finally
            {
                addDepth--;
                addSamples++;
                addTicks += Stopwatch.GetTimestamp() - start;
            }
        }

        public static void AwakeMeasurePrefix(out long __state)
        {
            __state = 0;
            if (measuringSplit && addDepth > 0)
                __state = awakeDepth++ == 0 ? Stopwatch.GetTimestamp() : -1;
        }

        public static void AwakeMeasureFinalizer(long __state)
        {
            if (__state == 0) return;
            awakeDepth--;
            if (__state < 0) return;
            awakeSamples++;
            awakeTicks += Stopwatch.GetTimestamp() - __state;
        }

        private static void InstallAwakeMeasurements()
        {
            if (!splitReady || awakeOverridesPatched) return;
            var apply = AccessTools.Method(typeof(scnGame), "ApplyEvent");
            var patched = new HashSet<MethodInfo> { AccessTools.Method(typeof(ffxPlusBase), nameof(ffxPlusBase.Awake)) };
            foreach (var instruction in PatchProcessor.ReadMethodBody(apply))
            {
                if (!(instruction.Value is MethodInfo add) || !add.IsGenericMethod ||
                    add.GetGenericMethodDefinition() != goAdd) continue;
                var awake = AccessTools.DeclaredMethod(add.GetGenericArguments()[0], nameof(ffxPlusBase.Awake), Type.EmptyTypes);
                if (awake == null || !patched.Add(awake)) continue;
                splitHarmony.Patch(awake,
                    prefix: new HarmonyMethod(typeof(FfxReuse), nameof(AwakeMeasurePrefix)),
                    finalizer: new HarmonyMethod(typeof(FfxReuse), nameof(AwakeMeasureFinalizer)));
            }
            awakeOverridesPatched = true;
        }

        public static void DecodeMeasured(ffxPlusBase effect, LevelEvent evnt)
        {
            if (!measuringSplit) { effect.Decode(evnt); return; }
            long start = Stopwatch.GetTimestamp();
            effect.Decode(evnt);
            decodeSamples++;
            decodeTicks += Stopwatch.GetTimestamp() - start;
        }

        public static void AppendMeasured(List<ffxPlusBase> effects, ffxPlusBase effect)
        {
            if (!measuringSplit) { effects.Add(effect); return; }
            long start = Stopwatch.GetTimestamp();
            effects.Add(effect);
            appendSamples++;
            appendTicks += Stopwatch.GetTimestamp() - start;
        }

        private static double SplitMs(long ticks) { return ticks * 1000.0 / Stopwatch.Frequency; }

        private static void EndSplitPass()
        {
            if (splitPass || splitAdded != 0)
                Lg.I($"[효과 분산] moved={splitAdded} hosts={splitCreated} live_tiles={splitFloors.Count} pass_ms={passSw.Elapsed.TotalMilliseconds:F2}");
            splitPass = false;
            if (!measuringSplit) return;
            measuringSplit = false;
            Lg.I($"[효과 분산 계측] pass_ms={SplitMs(Stopwatch.GetTimestamp() - profileStart):F2} " +
                $"add_ms={SplitMs(addTicks):F2}/{addSamples} awake_ms={SplitMs(awakeTicks):F2}/{awakeSamples} " +
                $"decode_ms={SplitMs(decodeTicks):F2}/{decodeSamples} list_ms={SplitMs(appendTicks):F2}/{appendSamples} " +
                $"gc={GC.CollectionCount(0)-gc0}/{GC.CollectionCount(1)-gc1}/{GC.CollectionCount(2)-gc2}");
        }

        internal static string SplitCommand(string arg)
        {
            switch (arg)
            {
                case "on": Main.Config.SplitFloorEffects = true; break;
                case "off": Main.Config.SplitFloorEffects = false; break;
                case "profile on": InstallAwakeMeasurements(); profileSplit = splitReady; break;
                case "profile off": profileSplit = false; break;
                case "verify on": Verify = true; break;
                case "verify off": Verify = false; break;
                case "verify dump": dumpSplit = true; break;
                case "audit": return AuditSplit();
                case "status": break;
                default: return "fxsplit on|off|profile on|profile off|verify on|verify off|verify dump|audit|status";
            }
            PruneSplit();
            return $"get_calls={sgCalls} get_ms={sgTicks*1000.0/Stopwatch.Frequency:F2} get_max_ms={sgMax*1000.0/Stopwatch.Frequency:F3} " + $"ready={splitReady} requested={Main.Config.SplitFloorEffects} reuse={Enabled && !ForceOff} " +
                $"live_tiles={splitFloors.Count} live_hosts={splitHosts.Count} moved_last={splitAdded} " +
                $"profile={profileSplit} verify={Verify} dump_next={dumpSplit}";
        }

        private static string AuditSplit()
        {
            PruneSplit();
            int effects = 0, badOwner = 0, badLookup = 0, badOrder = 0, maxHost = 0;
            foreach (var entry in splitFloors)
            {
                var owner = entry.Value.Owner;
                var ordered = GoGets<ffxPlusBase>(entry.Key);
                var children = CKids<ffxPlusBase>(owner);
                for (int i = 0; i < ordered.Length; i++)
                    if (i >= children.Length || !ReferenceEquals(ordered[i], children[i])) badOrder++;
                var found = new HashSet<ffxPlusBase>(ordered, RefEq<ffxPlusBase>.I);
                foreach (var host in entry.Value.Hosts)
                {
                    if (host == null) { badOwner++; continue; }
                    var attached = host.GetComponents<ffxPlusBase>();
                    maxHost = Math.Max(maxHost, attached.Length);
                    foreach (var effect in attached)
                    {
                        effects++;
                        if (!ReferenceEquals(effect.floor, owner)) badOwner++;
                        if (!found.Contains(effect)) badLookup++;
                    }
                }
            }
            return $"live_tiles={splitFloors.Count} live_hosts={splitHosts.Count} effects={effects} " +
                $"max_host_effects={maxHost} bad_owner={badOwner} bad_lookup={badLookup} bad_order={badOrder}";
        }

        private static void WriteSplitDump(string file, List<List<CompSnap>> snapshot)
        {
            using var output = new StreamWriter(Path.Combine(Main.Entry.Path, file));
            output.WriteLine("tile\tindex\ttype\tfield=hash...");
            for (int i = 0; i < snapshot.Count; i++)
            {
                output.WriteLine($"{i}\t-\tcount={snapshot[i].Count}");
                for (int j = 0; j < snapshot[i].Count; j++)
                {
                    var effect = snapshot[i][j];
                    var fields = GetInfo(effect.type).fields ?? AllFields(effect.type);
                    output.Write($"{i}\t{j}\t{effect.type.FullName}");
                    for (int k = 0; k < fields.Length; k++)
                        output.Write($"\t{fields[k].DeclaringType.Name}.{fields[k].Name}={effect.vals[k]:x16}");
                    output.WriteLine();
                }
            }
        }
    }
}
