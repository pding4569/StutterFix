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
        // 한 오브젝트에 많이 붙을수록 AddComponent 하나가 비싸진다(16개 3.3us, 64개 4.5us, 256개 10us). 128/50 -> 32/32 (2026-12-21, 16/16 은 거의 같음)
        internal static int SplitThreshold = 32;
        internal static int SplitCapacity = 32;
        private static bool splitReady, splitPass;
        private static Harmony splitHarmony;
        private static int splitAdded, splitCreated;
        private sealed class SplitFloor
        {
            internal readonly scrFloor Owner;
            internal readonly List<Component> Effects;
            internal readonly List<GameObject> Hosts = new List<GameObject>();   // 전부
            internal readonly List<GameObject> KeepHosts = new List<GameObject>();   // 그중 다시 쓸 수 있는 효과만 붙인 것
            internal List<ffxPlusBase> Kept = new List<ffxPlusBase>();   // KeepHosts 에 붙은 효과 (붙인 순서)
            internal Parked Queue;   // 지난 재생에서 남긴 것 (이번 붙이기에서 차례로 꺼내 쓴다)
            internal GameObject KeepHost, DropHost;
            internal int KeepUsed, DropUsed;
            internal SplitFloor(scrFloor owner, List<Component> effects) { Owner = owner; Effects = effects; }
        }
        // 나눠 붙인 효과도 남겨 두기 (2026-12-20). 전에는 편집으로 나갈 때 통째로 지우고 재생마다 새로 붙였다: DD 12만 5,578개, 재생 준비
        // 1.9초 중 AddComponent 0.54초 + 나가기 0.09초. 다시 쓸 수 있는 종류(GetInfo)만 따로 모아 붙인 자식 물체는 지우지 않고 꺼 둔다
        // (게임의 GetComponentsInChildren 은 꺼진 자식을 보지 않는다). 다음에 같은 타일에서 나눠 붙이기가 시작되면 켜서, 같은 종류를 붙인
        // 순서대로 되돌려 쓴다(되돌리기는 FfxReuse.Add 와 같음). 남은 것은 붙이기가 끝날 때 지운다.
        internal static bool KeepSplit = true;
        // 되돌려 쓰는 자식 물체는 다시 켜지 않는다 (2026-12-20). 남겨 두는 종류(GetInfo)는 유니티 메시지도 코루틴도 없고, 게임의 효과 찾기는 이 파일의 목록으로
        // 답하므로 켜져 있을 필요가 없다. 켜면 컴포넌트마다 엔진 등록이 다시 돈다: DD 12만 5,578개, 재생 준비마다 145ms(끄기 23ms).
        internal static bool StayOff = true;
        internal static int SplitParked, SplitRevived, SplitLeft;
        private sealed class Parked
        {
            internal List<GameObject> Hosts;
            internal readonly Dictionary<Type, EffectQueue> ByType = new Dictionary<Type, EffectQueue>();
            internal int Age;
        }
        private static readonly Dictionary<GameObject, Parked> parked = new Dictionary<GameObject, Parked>(RefEq<GameObject>.I);
        private static readonly List<SplitFloor> revived = new List<SplitFloor>();
        private static readonly Dictionary<GameObject, SplitFloor> splitFloors = new Dictionary<GameObject, SplitFloor>(RefEq<GameObject>.I);
        private static readonly Dictionary<GameObject, scrFloor> splitHosts = new Dictionary<GameObject, scrFloor>(RefEq<GameObject>.I);

        // 2026-12-15: 시간 효과 10종 추가(SplitWide). 자기 gameObject·transform 을 타일로 쓰지 않고(floor 필드만, Awake·SetStartTime 의
        // 타일 찾기는 바꿔 끼움), 형식별 GetComponent 조회는 WaitForStartCo(ffxSetFilterPlus) 뿐이며 그 조회도 원래 순서로 돌려준다.
        // Exit 1127번 타일 9,397개(그중 ffxSetFilterPlus 8,440)가 붙이기 제곱 비용 약 2초였다.
        internal static bool SplitWide = true;
        private static bool CanSplit(Type t)
        {
            return CanSplit(t, SplitWide);
        }
        private static bool CanSplit(Type t, bool wide)
        {
            if (t == typeof(ffxMoveFloorPlus) || t == typeof(ffxMoveDecorationsPlus) || t == typeof(ffxRecolorFloorPlus)) return true;
            return wide && (t == typeof(ffxSetFilterPlus) || t == typeof(ffxSetFilterAdvancedPlus) || t == typeof(ffxBloomPlus)
                || t == typeof(ffxFlashPlus) || t == typeof(ffxCameraPlus) || t == typeof(ffxShakeScreenPlus) || t == typeof(ffxHallOfMirrorsPlus)
                || t == typeof(ffxScreenTilePlus) || t == typeof(ffxScreenScrollPlus) || t == typeof(ffxCustomBackgroundPlus));
        }
        private static class SplitType<T>
        {
            internal static readonly bool Narrow = CanSplit(typeof(T), false), Wide = CanSplit(typeof(T), true);
        }
        private static bool CanSplit<T>() { return SplitType<T>.Narrow || (SplitWide && SplitType<T>.Wide); }

        private static void InstallSplit(Harmony h, HarmonyMethod queryPatch)
        {
            if (!GameShape.Split) { Lg.I("[효과 나눠 붙이기] 게임 코드가 달라 끔"); return; }
            h.Hook(AccessTools.Method(typeof(scnCLS), "MoveToFloorAtPosition"), transpiler: queryPatch);
            var floorPatch = new HarmonyMethod(typeof(FfxReuse), nameof(SplitFloorTranspiler));
            h.Hook(AccessTools.Method(typeof(ffxPlusBase), nameof(ffxPlusBase.Awake)), transpiler: floorPatch,
                prefix: new HarmonyMethod(typeof(FfxReuse), nameof(AwakeMeasurePrefix)),
                finalizer: new HarmonyMethod(typeof(FfxReuse), nameof(AwakeMeasureFinalizer)));
            h.Hook(AccessTools.Method(typeof(ffxPlusBase), nameof(ffxPlusBase.SetStartTime)), transpiler: floorPatch);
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
            if (!GameShape.Split ||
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
            if (x is scrFloor f) TileAhead.Near(TileAhead.Clean, f);
            var go = x.gameObject; if (splitFloors.Count != 0) RemoveSplitFloor(go);
            return CleanupList(go);
        }

        public static ffxPlusBase[] EffectsForCleanup(GameObject go)
        {
            if (splitFloors.Count != 0) RemoveSplitFloor(go);
            return CleanupList(go);
        }

        // 타일 되돌리기(ResetFloor)에서 효과 치우기를 건너뛰어도 되나: 곧이어 ApplyEventsToFloors 가 타일마다 똑같이 치운다.
        // 나눠 붙인 타일이 남아 있으면(이벤트 붙이기 시작 때 그 목록을 본다) 원래 순서대로 한다
        internal static bool CleanupLater => installed && Enabled && !ForceOff && !verifying && splitFloors.Count == 0;

        private static void RemoveSplitFloor(GameObject go)
        {
            if (!splitFloors.TryGetValue(go, out var floor)) return;
            if (slots.TryGetValue(go, out var slot)) slot.split = null;
            bool keep = KeepSplit && Enabled && !ForceOff && !verifying && go != null && floor.Kept.Count > 0;
            if (keep && checkpointHeld.Count > 0)
                foreach (var e in floor.Kept) if (checkpointHeld.Contains(e)) { keep = false; break; }   // 체크포인트 목록은 게임이 비우지 않는다: 원래대로 지운다
            foreach (var host in floor.Hosts)
            {
                splitHosts.Remove(host);
                if (host != null && !(keep && floor.KeepHosts.Contains(host))) UnityEngine.Object.DestroyImmediate(host);
            }
            splitFloors.Remove(go);
            if (!keep) return;
            var p = new Parked { Hosts = floor.KeepHosts };
            Type last = null; EffectQueue q = null;
            foreach (var e in floor.Kept)
            {
                if (e is ffxSetFilterAdvancedPlus) AdvLeave(e);   // 지워질 때 하던 일
                var t = e.GetType();
                if (t != last) { last = t; if (!p.ByType.TryGetValue(t, out q)) p.ByType[t] = q = new EffectQueue(); }
                q.Effects.Add(e);
            }
            foreach (var host in p.Hosts) if (host != null) host.SetActive(false);
            parked[go] = p;
            SplitParked += floor.Kept.Count;
        }

        private static void DestroyParked(Parked p) { foreach (var h in p.Hosts) if (h != null) UnityEngine.Object.DestroyImmediate(h); }
        internal static void DropParked()
        {
            foreach (var p in parked.Values) DestroyParked(p);
            parked.Clear(); revived.Clear();
        }

        // 붙이기가 끝날 때: 꺼냈는데 쓰지 않은 효과는 지우고, 오래 안 꺼낸 것도 지운다
        private static void EndParked()
        {
            foreach (var f in revived)
            {
                var p = f.Queue; f.Queue = null;
                if (p == null) continue;
                foreach (var q in p.ByType.Values)
                {
                    for (int i = q.Used; i < q.Effects.Count; i++) if (q.Effects[i] != null) { UnityEngine.Object.DestroyImmediate(q.Effects[i]); SplitLeft++; }
                }
            }
            revived.Clear();
            if (parked.Count == 0 || passPaused) return;   // 편집 화면의 붙이기는 효과를 쓰지 않으므로 나이를 먹이지 않는다(여러 번 편집하면 다음 재생이 전부 새로 붙였다)
            List<GameObject> old = null;
            foreach (var kv in parked)
                if (kv.Key == null || ++kv.Value.Age >= MaxAge) { DestroyParked(kv.Value); (old ?? (old = new List<GameObject>())).Add(kv.Key); }
            if (old != null) foreach (var g in old) parked.Remove(g);
        }

        private static void PruneSplit()
        {
            if (parked.Count > 0)
            {
                var gone = new List<GameObject>();
                foreach (var kv in parked) if (kv.Key == null) { DestroyParked(kv.Value); gone.Add(kv.Key); }
                foreach (var g in gone) parked.Remove(g);
            }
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

        // 모드를 끌 때: 게임에는 없는 것으로 보이던 효과를 지운다(패치가 풀리면 게임의 찾기에 보이게 된다)
        private static void DropPending()
        {
            int n = 0;
            foreach (var c in pending) { age.Remove(c); ours.Remove(c); if (c != null) { UnityEngine.Object.DestroyImmediate(c); n++; } }
            pending.Clear(); trackParked.Clear(); trackOurs.Clear(); ForgetKept();
            if (n > 0) Lg.I("[효과 재사용] 남겨 둔 효과 " + n + "개를 지움");
        }

        internal static void UninstallSplit()
        {
            PreparkStop();
            DropParked();
            DropPending();
            splitReady = splitPass = profileSplit = measuringSplit = awakeOverridesPatched = dumpSplit = Verify = false;
            splitHarmony = null;
        }

        // host != go 이면 나눠 붙일 자리, reused 가 null 이 아니면 지난번 것을 되돌려 쓴 것
        private static GameObject SplitHost<T>(GameObject go, Slot slot, out T reused) where T : Component
        {
            reused = null;
            if (!splitPass || !slot.active || slot.logical.Count < SplitThreshold || !CanSplit<T>()) return go;
            var floor = slot.split ?? OpenSplit(go, slot);
            if (floor == null) return go;
            var info = TypeInfo<T>.Value;
            bool keep = KeepSplit && info.ok && (!info.Leave || AdvSplit);
            splitAdded++;
            if (floor.Queue != null && floor.Queue.ByType.TryGetValue(typeof(T), out var q))
            {
                int i = q.Used;
                while (i < q.Effects.Count && q.Effects[i] == null) i++;
                if (i < q.Effects.Count)
                {
                    var c = q.Effects[i];
                    q.Used = i + 1;
                    Revive<T>(c, info);
                    floor.Kept.Add(c);
                    SplitRevived++;
                    reused = (T)(Component)c; addHosted = true;
                    return go;   // 다시 썼으면 호출자는 host를 쓰지 않는다. 네이티브 gameObject 읽기 생략.
                }
                q.Used = i;
            }
            var cur = keep ? floor.KeepHost : floor.DropHost;
            if (cur == null || (keep ? floor.KeepUsed : floor.DropUsed) == SplitCapacity)
            {
                cur = new GameObject("StutterFix effects");
                cur.transform.SetParent(go.transform, false);
                splitHosts.Add(cur, floor.Owner);
                floor.Hosts.Add(cur);
                if (keep) { floor.KeepHosts.Add(cur); floor.KeepHost = cur; floor.KeepUsed = 0; }
                else { floor.DropHost = cur; floor.DropUsed = 0; }
                splitCreated++;
            }
            if (keep) floor.KeepUsed++; else floor.DropUsed++;
            return cur;
        }
        private static bool NoteKept(Slot slot, GameObject host, Component added)
        {
            var f = slot.split;
            if (f != null && ReferenceEquals(host, f.KeepHost) && added is ffxPlusBase e) { f.Kept.Add(e); return true; }
            return false;
        }
        // 타일의 나눠 붙이기를 연다(지난번 남긴 것이 있으면 꺼내 놓는다). 못 여는 타일이면 null
        private static SplitFloor OpenSplit(GameObject go, Slot slot)
        {
            if (!splitFloors.TryGetValue(go, out var floor))
            {
                if (!go.activeInHierarchy) return null;
                var owner = go.GetComponent<scrFloor>();
                if (owner == null) return null;
                floor = new SplitFloor(owner, slot.logical);
                splitFloors.Add(go, floor);
                if (parked.Count > 0 && parked.TryGetValue(go, out var p))
                {
                    parked.Remove(go);
                    foreach (var h in p.Hosts)
                    {
                        if (h == null) continue;
                        splitHosts.Add(h, owner); floor.Hosts.Add(h); floor.KeepHosts.Add(h);
                        if (!StayOff) h.SetActive(true);
                    }
                    floor.Queue = p; revived.Add(floor);
                }
            }
            slot.split = floor;
            return floor;
        }

        internal static long sgCalls, sgTicks, sgMax;
        private static bool TrySplitGet<T>(GameObject go, out T[] result) where T : Component
        {
            result = null;
            if (splitFloors.Count == 0 || (typeof(T) != typeof(ffxPlusBase) && !CanSplit<T>()) ||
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
                splitHarmony.Hook(awake,
                    prefix: new HarmonyMethod(typeof(FfxReuse), nameof(AwakeMeasurePrefix)),
                    finalizer: new HarmonyMethod(typeof(FfxReuse), nameof(AwakeMeasureFinalizer)));
            }
            awakeOverridesPatched = true;
        }

        public static void DecodeMeasured(ffxPlusBase effect, LevelEvent evnt)
        {
            if (TryKeep(effect, evnt)) return;
            if (effect is ffxMoveDecorationsPlus) MoveDecoFresh++;
            if (!measuringSplit) { effect.Decode(evnt); if (inPass) NoteDecoded(effect); return; }
            long start = Stopwatch.GetTimestamp();
            effect.Decode(evnt);
            if (inPass) NoteDecoded(effect);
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
                Lg.I($"[효과 분산] moved={splitAdded} hosts={splitCreated} live_tiles={splitFloors.Count} pass_ms={passSw.Elapsed.TotalMilliseconds:F2} parked={SplitParked} revived={SplitRevived} left={SplitLeft} waiting={parked.Count} kept={KeptDecode} stale={KeepStale} bad={KeepBad}");
            SplitParked = SplitRevived = SplitLeft = 0;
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
                case "keep on": KeepSplit = true; break;
                case "keep off": KeepSplit = false; break;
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
