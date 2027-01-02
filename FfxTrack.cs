using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    // 타일 등장·사라짐 효과(ffxFloorAppearPlus / ffxFloorDisappearPlus)도 되돌려 쓴다 (2026-12-20).
    // 이 둘은 효과 붙이기(ApplyEventsToFloors)가 아니라 재생 준비의 ffxChangeTrack.PrepFloor 가 타일마다 직접 붙인다(등장 하나, 사라짐 하나, 이 순서).
    // 그래서 FfxReuse 의 기록(Slot)에 들지 않아 재생마다 새로 만들고(Lost·HELLO AddComponent 60~80ms) 나가기마다 지웠다(DestroyImmediate 36ms).
    //   남기기: 타일마다 등장 하나·사라짐 하나까지만(그래서 쌓일 수 없다). 남겨 둔 동안은 FfxReuse.pending 에 들어 게임의 효과 찾기에서 빠진다.
    //   쓰기: FfxReuse 와 같은 되돌리기(모든 필드 기본값 -> 생성자 -> 켜기 -> Awake).
    //   순서: 원래는 [등장, 사라짐] 순서로 붙는다. 등장을 새로 만들어야 하는데 사라짐만 남아 있으면 남은 것을 지워 순서를 지킨다.
    //     붙이기로 붙은 효과와의 순서(원래는 이 둘이 맨 뒤)는 Arrange 가 "기록된 것 먼저, 기록 밖의 것은 뒤" 로 맞춘다(touched 표시).
    internal static partial class FfxReuse
    {
        internal static bool KeepTrack = true;
        internal static long TrackReused, TrackFresh;
        private struct TrackPair { public ffxPlusBase Appear, Disappear; }
        private static readonly Dictionary<GameObject, TrackPair> trackParked = new Dictionary<GameObject, TrackPair>(RefEq<GameObject>.I);
        private static readonly HashSet<Component> trackOurs = new HashSet<Component>(RefEq<Component>.I);

        internal static void InstallTrack(Harmony h)
        {
            if (!installed) return;
            if (!GetInfo(typeof(ffxFloorAppearPlus)).ok || !GetInfo(typeof(ffxFloorDisappearPlus)).ok) { KeepTrack = false; return; }
            h.Hook(AccessTools.Method(typeof(ffxChangeTrack), "PrepFloor"), transpiler: new HarmonyMethod(typeof(FfxReuse), nameof(TrackIl)));
        }
        public static IEnumerable<CodeInstruction> TrackIl(IEnumerable<CodeInstruction> il)
        {
            var a = goAdd.MakeGenericMethod(typeof(ffxFloorAppearPlus)); var d = goAdd.MakeGenericMethod(typeof(ffxFloorDisappearPlus));
            foreach (var c in il)
            {
                if (c.opcode == OpCodes.Callvirt || c.opcode == OpCodes.Call)
                {
                    if (Equals(c.operand, a)) { c.opcode = OpCodes.Call; c.operand = AccessTools.Method(typeof(FfxReuse), nameof(TrackAppear)); }
                    else if (Equals(c.operand, d)) { c.opcode = OpCodes.Call; c.operand = AccessTools.Method(typeof(FfxReuse), nameof(TrackDisappear)); }
                }
                yield return c;
            }
        }

        // 지우기 대신 남기기. false 면 원래대로 지운다
        private static bool ParkTrack(ffxPlusBase f)
        {
            bool appear = f is ffxFloorAppearPlus;
            if (!appear && !(f is ffxFloorDisappearPlus)) return false;
            if (!trackOurs.Contains(f)) return false;
            if (!KeepTrack || !Enabled || ForceOff || checkpointHeld.Contains(f)) { ForgetTrack(f, appear); return false; }
            if (pending.Contains(f)) return true;   // 이미 남겨 둔 것(원래라면 이미 없는 것)
            var go = f.gameObject;
            TrackPair p; trackParked.TryGetValue(go, out p);
            if (!ReferenceEquals(appear ? p.Appear : p.Disappear, null)) { trackOurs.Remove(f); return false; }
            if (appear) p.Appear = f; else p.Disappear = f;
            trackParked[go] = p; pending.Add(f); touched.Add(go);
            return true;
        }
        private static void ForgetTrack(ffxPlusBase f, bool appear)
        {
            trackOurs.Remove(f);
            TrackPair p; var go = f.gameObject;
            if (!trackParked.TryGetValue(go, out p) || !ReferenceEquals(appear ? p.Appear : p.Disappear, f)) return;
            if (appear) p.Appear = null; else p.Disappear = null;
            if (p.Appear is null && p.Disappear is null) trackParked.Remove(go); else trackParked[go] = p;
        }

        public static ffxFloorAppearPlus TrackAppear(GameObject go) { return (ffxFloorAppearPlus)TrackAdd<ffxFloorAppearPlus>(go, true); }
        public static ffxFloorDisappearPlus TrackDisappear(GameObject go) { return (ffxFloorDisappearPlus)TrackAdd<ffxFloorDisappearPlus>(go, false); }
        private static ffxPlusBase TrackAdd<T>(GameObject go, bool appear) where T : ffxPlusBase
        {
            if (clean.Count != 0) clean.Remove(go);
            TrackPair p;
            if (trackParked.Count > 0 && trackParked.TryGetValue(go, out p))
            {
                var c = appear ? p.Appear : p.Disappear;
                if (KeepTrack && Enabled && !ForceOff && c != null && go.activeInHierarchy)
                {
                    if (appear) p.Appear = null; else p.Disappear = null;
                    pending.Remove(c);
                    if (trackPass != passCount) TrackScene(c);
                    if (trackLean && c.cam == (object)tCam && c.ctrl == (object)tCtrl && c.cond == (object)tCond && c.vfx == (object)tVfx && (object)c.floor != null && EngineRead.BehaviourEnabled(c)) TrackAgain(c);
                    else
                    {
                        TypeInfo<T>.Value.reset(c);
                        if (!c.enabled) c.enabled = true;
                        c.Awake();
                    }
                    TrackReused++;
                    if (p.Appear is null && p.Disappear is null)
                    {
                        trackParked.Remove(go);
                        if (!order.ContainsKey(go)) touched.Remove(go);   // 남겨 둔 것도 되돌려 쓴 것도 없는 타일: 컴포넌트 순서가 원래와 같다
                    }
                    else trackParked[go] = p;
                    return c;
                }
                DropTrack(go, p);   // 새로 붙는 것은 맨 뒤에 가므로 남은 것을 두면 순서가 뒤집힐 수 있다
            }
            var r = go.AddComponent<T>();
            if (KeepTrack && Enabled && !ForceOff) trackOurs.Add(r);
            TrackFresh++;
            return r;
        }
        // 되돌리기 + Awake 를 한 것과 같은 상태로. Awake 가 찾는 다섯(카메라·컨트롤러·지휘자·효과 관리자·타일)은 지난번 것이 지금 것과 같을 때만 온다.
        // 나머지 값은 모두 기본값을 적는다(시작 시각·길이·종류·칸 수는 바로 뒤에 게임이 다시 넣는다)
        internal static bool TrackLean = true; internal static long TrackQuick; private static bool trackLean; private static int trackPass = -1;
        private static scrCamera tCam; private static scrController tCtrl; private static scrConductor tCond; private static scrVfxPlus tVfx;
        private static void TrackScene(ffxPlusBase one)
        {
            trackPass = passCount; trackLean = false; if (!TrackLean || !EngineRead.BehaviourOk(one)) return;
            if (typeof(ffxPlusBase).GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly).Length != 20 || Own(typeof(ffxFloorAppearPlus)) != 3 || Own(typeof(ffxFloorDisappearPlus)) != 2) return;
            foreach (var t in new[] { typeof(ffxPlusBase), typeof(ffxFloorAppearPlus), typeof(ffxFloorDisappearPlus) })
            {
                var m = AccessTools.DeclaredMethod(t, "Awake"); var p = m == null ? null : Harmony.GetPatchInfo(m);
                if (p != null) foreach (var o in p.Owners) if (!Foreign.Ours(o) && Foreign.Yield("타일 등장 효과", m, o)) return;
            }
            tCam = scrCamera.instance; tCtrl = scrController.instance; tCond = scrConductor.instance; tVfx = scrVfxPlus.instance; trackLean = true;
        }
        private static int Own(Type t) { return t.GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly).Length; }
        private static void TrackAgain(ffxPlusBase c)
        {
            c.hifiEffect = c.disableIfMinFx = c.disableIfMaxFx = c.triggered = c.runManually = false; c.startTime = c.startEffectOffset = 0.0; c.duration = c.degreeOffset = c.crotchet = 0f;
            c.ease = DG.Tweening.Ease.Linear; c.sourceLevelEvent = null; c.floors = null; c.floorID = 0;
            var i = c.conditionalInfo; if (i == null || i.Length != 8) c.conditionalInfo = new bool[8]; else for (int k = 0; k < 8; k++) if (i[k]) { c.conditionalInfo = new bool[8]; break; }
            if (c is ffxFloorAppearPlus a) { a.prevFloor = null; a.tilesAhead = 3f; a.animType = default(TrackAnimationType); }
            else { var d = (ffxFloorDisappearPlus)c; d.tilesBehind = 4f; d.animType = default(TrackAnimationType2); }
            TrackQuick++;
#if AUTOTEST
            if (PrepLean.Bend && TrackQuick % 50 == 0) c.startEffectOffset = 0.01;
#endif
        }
        private static void DropTrack(GameObject go, TrackPair p)
        {
            trackParked.Remove(go);
            foreach (var c in new[] { p.Appear, p.Disappear })
            {
                if (c is null) continue;
                pending.Remove(c); trackOurs.Remove(c);
                if (c != null) UnityEngine.Object.DestroyImmediate(c);
            }
        }
#if AUTOTEST
        // (시험) 타일마다 게임이 보는 효과 목록과 순서 + 타일이 들고 있는 효과 목록: 종류·시작 시각·길이·켜짐·모든 값 필드
        internal static string OrderDump(string path)
        {
            var floors = ADOBase.lm.listFloors; int n = 0;
            var fs = new Dictionary<Type, List<System.Reflection.FieldInfo>>();
            using (var w = new System.IO.StreamWriter(path, false, new System.Text.UTF8Encoding(false)))
                for (int i = 0; i < floors.Count; i++)
                {
                    var sb = new System.Text.StringBuilder(); sb.Append(i);
                    foreach (var list in new IEnumerable<ffxPlusBase>[] { CGets<ffxPlusBase>(floors[i]), floors[i].plusEffects })
                    {
                        sb.Append(" ||");
                        foreach (var e in list)
                        {
                            var t = e.GetType(); n++;
                            if (!fs.TryGetValue(t, out var l))
                            {
                                l = new List<System.Reflection.FieldInfo>();
                                foreach (var f in AllFields(t)) if (f.FieldType.IsPrimitive || f.FieldType.IsEnum || f.FieldType.IsValueType) l.Add(f);
                                fs[t] = l;
                            }
                            sb.Append(' ').Append(t.Name).Append(e.enabled ? "" : "-");
                            if (n < 400000) { sb.Append('('); foreach (var f in l) sb.Append(f.GetValue(e)).Append(','); sb.Append(')'); }
                            if (e is ffxFloorAppearPlus a) sb.Append(a.prevFloor == null ? "n" : a.prevFloor.seqID.ToString());
                        }
                    }
                    w.WriteLine(sb.ToString());
                }
            return "효과 " + n + "개 | 등장·사라짐 다시 씀 " + TrackReused + ", 새로 " + TrackFresh + ", 남겨 둔 타일 " + trackParked.Count + ", 순서 표시 " + touched.Count;
        }
#endif
        private static void PruneTrack()
        {
            if (trackOurs.Count > 0) trackOurs.RemoveWhere(c => c == null);
            if (trackParked.Count == 0) return;
            List<GameObject> dead = null;
            foreach (var k in trackParked.Keys) if (k == null) (dead ?? (dead = new List<GameObject>())).Add(k);
            if (dead != null) foreach (var k in dead) trackParked.Remove(k);
        }
    }
}
