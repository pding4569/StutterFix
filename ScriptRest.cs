using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using BlendModes;
using HarmonyLib;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;

namespace StutterFix
{
    // 할 일이 없는 스크립트를 엔진이 매 프레임 부르지 않게 한다(2026-12-23).
    // 측정: 켜진 스크립트 하나를 부르는 값이 약 0.4us. HELLO 178초 BlendModeEffect 112개 + 파티클 장식 55개, Windflower 268초 48 + 115개, DD 281초 119개. 옛 GUI(OnGUI) 는 아무것도 안 그려도 프레임당 약 24us.
    // 게임 코드로 확인한 것:
    //   BlendModeEffect.Update: if (isMaterialDirty) SetMaterialProperties(); 가 전부.
    //   scrParticleDecoration.Update: autoPlay 로 시작, shape.scale 과 main.simulationSpeed 쓰기(ParticleFix 가 마지막에 쓴 값을 기억), 편집기 기즈모(재생 중에는 늘 꺼짐)가 전부.
    //   scrHoldRenderer.Update(긴 타일): 재질 값 쓰기. 읽는 값이 모두 그대로면 결과도 같다(HoldFix 가 하던 비교를 네이티브로).
    //   OnGUI: UMM 은 창이 모두 닫혀 있으면(GameMemo 의 문), AsyncInputManager 는 DebugMode 가 꺼져 있으면, scnEditor 는 RDC.debug 가 꺼져 있으면 아무것도 하지 않는다.
    // 방법: 엔진이 스크립트를 끌 때 하는 것과 똑같이 그 호출 목록에서만 빼 두고(native/sfnative/behrest.cpp), 매 프레임 네이티브가 필드 몇 개만 훑어 할 일이 있는 것만 부른다.
    // 차례: 값을 바꾸는 쪽(연출·곡·판정·트윈·UMM·편집기)과의 앞뒤가 원래와 같아야 한다. 엔진의 실제 목록에서 자리를 본다.
    //   맨 뒤: 바꾸는 쪽보다 모두 뒤에 있는 것은 Update 단계의 맨 끝(TileRest 와 같은 곳)에서 처리한다.
    //   앞(12-24): 게임 화면에서는 장식들이 연출 관리자와 scrController(맨 끝) 사이에 한데 모여 있다(12개 맵 중 9개). 우리 스크립트 하나(RestMarker)를 그 첫 장식
    //     바로 앞에 끼워 넣고 그것이 불릴 때 처리한다. 곡 중에 꺼졌다 켜진 것은 엔진이 목록 끝에 붙이므로 그때부터 맨 뒤 쪽에서 처리한다.
    //   그 구간 밖에 있는 것은 엔진에 맡긴다.
    //   게임은 멈출 때 scrController 를 끄고 풀 때 켠다(TogglePause). 켠 것은 엔진 목록의 끝에 붙어 앞뒤가 바뀐다. 편집기 재생에서는 처음부터 꺼져 있고(Update 가 안 돌므로 따질 것이 없다) 멈췄다 풀면 켜진다.
    //   그래서 바꾸는 쪽 하나라도 켜짐·꺼짐이 자리를 볼 때와 달라진 프레임에 모두 돌려주고 자리를 처음부터 다시 본다(Moved).
    // 새로 켜진 것은 엔진이 한 바퀴 부른 뒤(Start 와 첫 Update) 맡는다. 곡 밖에서는 전부 엔진에 돌려준다.
    internal static unsafe class ScriptRest
    {
        private const CallingConvention Std = CallingConvention.StdCall;
        [DllImport("sfnative", CallingConvention = Std)] private static extern int sf_beh_init(long module);
        [DllImport("sfnative", CallingConvention = Std)] private static extern int sf_beh_off(long behaviour, int which);
        [DllImport("sfnative", CallingConvention = Std)] private static extern int sf_beh_on(long behaviour, int which);
        [DllImport("sfnative", CallingConvention = Std)] private static extern int sf_beh_places(long* behaviour, int n, int* place);
        [DllImport("sfnative", CallingConvention = Std)] private static extern int sf_beh_blend(long* effect, byte* seen, byte* place, int which, int n, int* o, int* hit);
        [DllImport("sfnative", CallingConvention = Std)] private static extern int sf_beh_move_before(long behaviour, long target);
        [DllImport("sfnative", CallingConvention = Std)] private static extern int sf_beh_particle(long* deco, long* state, byte* seen, byte* place, int which, int n, int* o, float pitch, int force, int* hit);

        [DllImport("sfnative", CallingConvention = Std)] private static extern int sf_beh_hold(long* hold, long* rec, byte* seen, byte* last, int n, int* o, float tile, int* hit);
        [DllImport("sfnative", CallingConvention = Std)] private static extern int sf_beh_on_after(long behaviour, long after);
        [DllImport("sfnative", CallingConvention = Std)] private static extern int sf_beh_hold_size();
        [DllImport("sfnative", CallingConvention = Std)] private static extern void sf_beh_hold_start();

        internal static bool Enabled; internal static long HoldCalls, BlendCalls, ParticleCalls, Frames; private static int code = -1; private static bool failed; private static string why = "";
        private static bool active, held; private static int lastPass = -1, scanAt = -1, waited;
        private static readonly List<BlendModeEffect> blends = new List<BlendModeEffect>(); private static long[] blendAt = new long[64]; private static byte[] blendSeen = new byte[64];
        private static readonly List<scrParticleDecoration> parts = new List<scrParticleDecoration>(); private static long[] partAt = new long[64], partState = new long[64]; private static byte[] partSeen = new byte[64];
        private static readonly List<ParticleFix.State> partKeep = new List<ParticleFix.State>();
        // 자리: 0 앞(끼워 넣은 스크립트가 불릴 때), 1 맨 뒤, 2 엔진에 맡김. Spot 은 처음 찾은 목록 번호(돌려놓을 때 원래 차례)
        private static byte[] blendSide = new byte[0], partSide = new byte[0]; private static int[] blendSpot = new int[0], partSpot = new int[0]; private static bool front, leaving; private static int frontFrame; private static RestMarker marker; private static bool[] editingAt = new bool[2];
        [DllImport("sfnative", CallingConvention = Std)] private static extern int sf_beh_listed(long behaviour);
        private static List<MonoBehaviour> Changers() { var l = new List<MonoBehaviour> { scrVfxPlus.instance, scrConductor.instance, scrController.instance, tweens == null ? null : tweens.GetValue(null) as MonoBehaviour, UnityModManagerNet.UnityModManager.UI.Instance, scnEditor.instance }; l.RemoveAll(x => !x); return l; }
        private static List<MonoBehaviour> changers; private static bool[] listed = new bool[0]; internal static long Again;
        private static bool Moved() { if (scanAt >= 0 || listed.Length != changers.Count) return false; for (int i = 0; i < listed.Length; i++) { long p = EngineRead.Ptr(changers[i]); if (p == 0 || (sf_beh_listed(p) != 0) != listed[i]) return true; } return false; }
        internal static bool FrontOn = true; internal static long FrontPasses;
        internal sealed class RestMarker : MonoBehaviour { private void Update() { Front(); } }
        private static readonly List<scrHoldRenderer> holds = new List<scrHoldRenderer>(); private static long[] holdAt = new long[64], holdRec = new long[64]; private static byte[] holdSeen = new byte[64], holdLast = new byte[0]; private static int holdSize, floorAt = -1;
        private static readonly List<HoldFix.Rec> holdKeep = new List<HoldFix.Rec>(); private static readonly int[] holdOff = new int[25]; private static Action<scrHoldRenderer> holdUpdate; private static bool holdOk;
        private static int[] hit = new int[64]; private static readonly int[] blendOff = new int[2], partOff = new int[11];
        private static Action<BlendModeEffect> blendUpdate; private static Action<scrParticleDecoration> partUpdate;
        private static AccessTools.FieldRef<BlendModeEffect, bool> dirtyRef;
        // OnGUI: 0 UMM, 1 AsyncInputManager, 2 scnEditor
        private static readonly MonoBehaviour[] gui = new MonoBehaviour[3]; private static readonly bool[] guiOff = new bool[3];

        private static bool Install()
        {
            if (code == 0) return true; if (failed || !SfNative.BehReady || !EngineRead.Ok) return false;
            try
            {
                Func<Type, string, Type, int> at = (t, name, want) => { var f = AccessTools.Field(t, name) ?? AccessTools.Field(t, "<" + name + ">k__BackingField"); if (f == null || f.IsStatic || f.FieldType != want) throw new MissingFieldException(t.Name + "." + name); return UnsafeUtility.GetFieldOffset(f); };
                var b = typeof(BlendModeEffect); var p = typeof(scrParticleDecoration); var s = typeof(ParticleFix.State);
                blendOff[0] = partOff[0] = at(typeof(UnityEngine.Object), "m_CachedPtr", typeof(IntPtr)); blendOff[1] = at(b, "isMaterialDirty", typeof(bool));
                partOff[1] = at(p, "scale", typeof(Vector2)); partOff[2] = at(p, "autoPlay", typeof(bool)); partOff[3] = at(p, "simulationSpeed", typeof(float)); partOff[4] = at(p, "particleSystem", typeof(ParticleSystem));
                partOff[5] = at(s, "Ps", typeof(ParticleSystem)); partOff[6] = at(s, "HasScale", typeof(bool)); partOff[7] = at(s, "HasSpeed", typeof(bool)); partOff[8] = at(s, "CullSet", typeof(bool)); partOff[9] = at(s, "Scale", typeof(Vector3)); partOff[10] = at(s, "Speed", typeof(float));
                var h = typeof(scrHoldRenderer); var f = typeof(scrFloor); var r = typeof(HoldFix.Rec); var tr = typeof(Transform); var fl = typeof(float); holdOff[0] = blendOff[0];
                holdOff[1] = at(h, "startFloor", f); holdOff[2] = at(h, "headFloor", f); holdOff[3] = at(h, "tailFloor", f); holdOff[4] = at(h, "extendAlp", fl); holdOff[5] = at(h, "hit", typeof(bool)); holdOff[6] = at(h, "unfilling", typeof(bool)); holdOff[7] = at(h, "touchColor", typeof(Color));
                holdOff[8] = at(f, "extendAnim", fl); holdOff[9] = at(f, "nextfloor", f); holdOff[10] = at(f, "showHoldTiming", typeof(bool)); holdOff[11] = at(f, "radiusScale", fl); holdOff[12] = at(f, "exitangle", typeof(double)); holdOff[13] = at(f, "holdOpacity", fl); holdOff[14] = at(f, "holdCompletionEased", fl); holdOff[15] = at(f, "opacity", fl); holdOff[16] = at(f, "freeroam", typeof(bool));
                holdOff[17] = at(r, "Valid", typeof(bool)); holdOff[18] = at(r, "Head", f); holdOff[19] = at(r, "Tail", f); holdOff[20] = at(r, "StartT", tr); holdOff[21] = at(r, "HeadT", tr); holdOff[22] = at(r, "TailT", tr); holdOff[23] = at(r, "HeadRT", tr); holdOff[24] = at(r, "TailRT", tr);
                holdUpdate = (Action<scrHoldRenderer>)Delegate.CreateDelegate(typeof(Action<scrHoldRenderer>), AccessTools.DeclaredMethod(h, "Update"));
                dirtyRef = AccessTools.FieldRefAccess<BlendModeEffect, bool>("isMaterialDirty");
                blendUpdate = (Action<BlendModeEffect>)Delegate.CreateDelegate(typeof(Action<BlendModeEffect>), AccessTools.DeclaredMethod(b, "Update")); partUpdate = (Action<scrParticleDecoration>)Delegate.CreateDelegate(typeof(Action<scrParticleDecoration>), AccessTools.DeclaredMethod(p, "Update"));
                code = sf_beh_init(EngineRead.Module); if (code != 0) throw new InvalidOperationException("엔진 코드 " + code); holdSize = sf_beh_hold_size(); return true;
            }
            catch (Exception e) { failed = true; why = e.Message; Lg.I("[스크립트 쉬기] 쓰지 않음: " + e.Message); return false; }
        }
        internal static void SetEnabled(bool on) { if (on == Enabled) return; if (!on) Release(); Enabled = on; }
        internal static void Shutdown() { Release(); Enabled = false; if (marker) UnityEngine.Object.Destroy(marker.gameObject); marker = null; }

        // 모드 OnUpdate: 곡이 시작되면 이 맵의 대상을 모으고, 끝나면 돌려준다
        internal static void Tick()
        {
            if (!Enabled) return; bool want = Hitch.Playing && !failed && TileRest.Enabled;
            if (!want)
            {   // 지금은 엔진이 목록을 도는 중이다. 이번 프레임 몫까지 처리한 뒤 맨 끝(Pass)에서 돌려놓는다. 거기가 불리지 않는 상태면 바로
                if (active) { if (!failed && TileRest.Enabled && Time.frameCount - lastPass <= 2) leaving = true; else Release(); }
                waited = 0; return;
            }
            if (active) { if (lastPass >= 0 && Time.frameCount - lastPass > 2) { failed = true; why = "단계가 돌지 않음"; Lg.I("[스크립트 쉬기] 멈춤: " + why); Release(); } else GuiTick(); return; }
            if (++waited < 3 || !Install()) return; changers = Changers(); listed = new bool[0];
            active = true; scanAt = 0; floorAt = 0; editingAt[0] = editingAt[1] = false; front = false; lastPass = Time.frameCount; gui[1] = FrameTax.InputManager; gui[2] = scnEditor.instance; GuiTick();
            if (!marker) { var go = new GameObject("StutterFix RestMarker") { hideFlags = HideFlags.HideAndDontSave }; UnityEngine.Object.DontDestroyOnLoad(go); marker = go.AddComponent<RestMarker>(); }
            marker.enabled = true;   // 엔진이 목록에 넣는다. 자리는 장식을 다 모은 뒤 옮긴다
        }
        // UMM 창 문(GameMemo)이 열고 닫을 때 부른다
        internal static void UmmGui(MonoBehaviour ui, bool rest) { try { if (rest) { if (Enabled && active) { gui[0] = ui; Gui(0, true); } } else Gui(0, false); } catch { } }
        private static void GuiTick() { Gui(1, !AsyncInputManager.DebugMode); Gui(2, !RDC.debug); }
        private static void Gui(int i, bool rest)
        {
            var g = gui[i]; if ((object)g == null || rest == guiOff[i] && !rest) return; long p = EngineRead.Ptr(g); if (p == 0) { gui[i] = null; guiOff[i] = false; return; }
            if (rest) { sf_beh_off(p, 1); guiOff[i] = true; } else { sf_beh_on(p, 1); guiOff[i] = false; }
        }

        // Quartz 가 긴 타일·파티클의 Update 에 건 훅도 "입력이 같으면 건너뛰기"뿐이다. 이 모드 우선(Foreign.cs)이 꺼져 있으면 물러난다
        private static bool Untouched(Type t) { return !Foreign.Blocks("스크립트 쉬기", AccessTools.DeclaredMethod(t, "Update")); }
        private static void Add<T>(T o, List<T> l, ref long[] at, ref byte[] seen) where T : class
        {
            int n = l.Count; if (n == at.Length) { Array.Resize(ref at, n * 2); Array.Resize(ref seen, n * 2); } at[n] = TileRest.Address(o); seen[n] = 0; l.Add(o);
        }
        private static bool blendOk, partOk;
        private static bool PartsFree { get { return ParticleFix.SkipIdle && !ParticleFix.PauseOffscreen && !Compat.QSkipIdleParticles; } }   // 기억을 쓰는 동안에만
        // 장식 목록을 한 프레임에 1,000개씩 훑어 대상을 모은다
        private static void Scan()
        {
            var mgr = scrDecorationManager.instance; var ds = mgr ? mgr.allDecorations : null; if (ds == null) { scanAt = -1; return; }
            if (scanAt == 0) { blendOk = Untouched(typeof(BlendModeEffect)); partOk = PartsFree && Untouched(typeof(scrParticleDecoration)); }
            int end = Math.Min(ds.Count, scanAt + 1000);
            for (; scanAt < end; scanAt++)
            {
                var d = ds[scanAt]; if ((object)d == null || EngineRead.Ptr(d) == 0) continue;
                if (d is scrVisualDecoration v) { if (blendOk) { Blend(v.blendModeEffect); Blend(v.meshBlendModeEffect); } }
                else if (partOk && d is scrParticleDecoration q) { int n = parts.Count; Add(q, parts, ref partAt, ref partSeen); if (partState.Length < partAt.Length) Array.Resize(ref partState, partAt.Length); var s = ParticleFix.StateOf(q); partKeep.Add(s); partState[n] = TileRest.Address(s); }
            }
            if (scanAt < ds.Count) return; if (floorAt >= 0 && ScanHolds()) return; scanAt = -1; InOrder();
            int most = Math.Max(holds.Count, Math.Max(blends.Count, parts.Count)); if (hit.Length < most) hit = new int[most]; sf_beh_hold_start();
            if (holdLast.Length < holds.Count * holdSize) holdLast = new byte[holds.Count * holdSize]; for (int i = 0; i < holds.Count * holdSize; i++) holdLast[i] = 0xFF;
        }
        // 긴 타일: 타일 목록을 한 프레임에 4,000개씩
        private static bool ScanHolds()
        {
            var fs = ADOBase.lm ? ADOBase.lm.listFloors : null; if (floorAt == 0) holdOk = HoldFix.Enabled && !HoldFix.Checking && EngineRead.LocalOk && Untouched(typeof(scrHoldRenderer)); if (fs == null || !holdOk) { floorAt = -1; return false; }
            int end = Math.Min(fs.Count, floorAt + 4000);
            for (; floorAt < end; floorAt++)
            {
                var f = fs[floorAt]; var h = (object)f == null ? null : f.holdRenderer; if ((object)h == null || EngineRead.Ptr(h) == 0 || !h.enabled) continue;
                int n = holds.Count; Add(h, holds, ref holdAt, ref holdSeen); if (holdRec.Length < holdAt.Length) Array.Resize(ref holdRec, holdAt.Length); var r = HoldFix.Of(h); holdKeep.Add(r); holdRec[n] = TileRest.Address(r);
            }
            if (floorAt < fs.Count) return true; floorAt = -1; return false;
        }
        internal static void DropHolds() { GiveHolds(); Leader = null; holds.Clear(); holdKeep.Clear(); }   // 긴 타일을 새로 그릴 때(HoldFix 의 기억이 비워진다)
        // 원래 차례 그대로 맨 앞 긴 타일 바로 뒤에 돌려놓는다(목록 끝에 붙이면 행성보다 뒤가 되어 한 프레임 이른 값을 본다)
        private static void GiveHolds()
        {
            long after = EngineRead.Ptr(Leader); var order = new List<int>(); for (int i = 0; i < holds.Count; i++) if (holdSeen[i] == 2) order.Add(i); order.Sort((x, y) => holdPlace[x].CompareTo(holdPlace[y]));
            foreach (int i in order) { long p = EngineRead.Ptr(holds[i]); if (p == 0) continue; if (after != 0 && sf_beh_on_after(p, after) != 0) after = p; else sf_beh_on(p, 0); }
        }
        private static int[] holdPlace = new int[0];
        private static void Blend(BlendModeEffect e) { if ((object)e != null && EngineRead.Ptr(e) != 0 && e.enabled) Add(e, blends, ref blendAt, ref blendSeen); }
        private static readonly FieldInfo tweens = AccessTools.Field(typeof(DG.Tweening.DOTween), "instance");
        // 값을 바꾸는 쪽이 모두 앞에 있는가 (엔진의 실제 목록에서)
        private static void InOrder()
        {
            int n = blends.Count + parts.Count + holds.Count; if (n == 0) { if (marker) marker.enabled = false; return; }
            var first = new List<MonoBehaviour>(changers); int common = first.Count;
            var ps = scrPlayerManager.instance ? scrPlayerManager.instance.players : null; if (ps == null) holds.Clear(); else foreach (var q in ps) if (q) { first.Add(q); if (q.planetarySystem) { first.Add(q.planetarySystem); foreach (var z in q.planetarySystem.allPlanets) if (z) first.Add(z); } }
            var at = new long[first.Count + n]; var place = new int[at.Length]; for (int i = 0; i < first.Count; i++) at[i] = EngineRead.Ptr(first[i]);
            for (int i = 0; i < blends.Count; i++) at[first.Count + i] = EngineRead.Ptr(blends[i]); for (int i = 0; i < parts.Count; i++) at[first.Count + blends.Count + i] = EngineRead.Ptr(parts[i]); for (int i = 0; i < holds.Count; i++) at[first.Count + blends.Count + parts.Count + i] = EngineRead.Ptr(holds[i]);
            int all; fixed (long* q0 = at) fixed (int* p0 = place) all = sf_beh_places(q0, at.Length, p0); int last = -1, low = int.MaxValue; string who = "";
            for (int i = 0; i < common; i++) if (place[i] > last) { last = place[i]; who = first[i].GetType().Name; } for (int i = first.Count; i < at.Length - holds.Count; i++) if (place[i] >= 0 && place[i] < low) low = place[i];
            listed = new bool[common]; for (int i = 0; i < common; i++) listed[i] = place[i] >= 0;
            order = "목록 " + all + " 바꾸는 쪽 끝 " + last + "(" + who + ") 대상 처음 " + (low == int.MaxValue ? -1 : low);
#if DEV || AUTOTEST
            { int lo = int.MaxValue, hi = -1; string c = ""; for (int i = 0; i < common; i++) { c += " " + first[i].GetType().Name + "=" + place[i]; if (place[i] >= 0) { if (place[i] < lo) lo = place[i]; if (place[i] > hi) hi = place[i]; } }
              int b0 = 0, b1 = 0, b2 = 0, p0n = 0, p1 = 0, p2 = 0; for (int i = 0; i < blends.Count; i++) { int q = place[first.Count + i]; if (q >= 0) { if (q < lo) b0++; else if (q > hi) b2++; else b1++; } } for (int i = 0; i < parts.Count; i++) { int q = place[first.Count + blends.Count + i]; if (q >= 0) { if (q < lo) p0n++; else if (q > hi) p2++; else p1++; } }
              Lg.I("[스크립트 쉬기] 자리: 목록 " + all + " |" + c + " | 켜진 섞기 앞 " + b0 + " 사이 " + b1 + " 뒤 " + b2 + " (모두 " + blends.Count + ") | 켜진 파티클 앞 " + p0n + " 사이 " + p1 + " 뒤 " + p2 + " (모두 " + parts.Count + ")"); }
#endif
            // 긴 타일은 옮기지 않고 맨 앞 하나(Leader)가 불릴 때 한꺼번에 처리한다. 긴 타일 사이에 값을 바꾸는 스크립트가 끼어 있으면 맡지 않는다
            int h0 = at.Length - holds.Count, a = int.MaxValue, z1 = -1, lead = -1; for (int i = h0; i < at.Length; i++) if (place[i] >= 0) { if (place[i] < a) { a = place[i]; lead = i - h0; } if (place[i] > z1) z1 = place[i]; }
            bool between = false; for (int i = 0; i < h0; i++) if (place[i] > a && place[i] < z1) between = true;
            order += " 긴 타일 " + a + "~" + z1 + (between ? " 사이에 다른 것" : ""); if (between || lead < 0 || holds.Count < 3) { holds.Clear(); holdKeep.Clear(); } else { holdPlace = new int[holds.Count]; Array.Copy(place, h0, holdPlace, 0, holds.Count); Leader = holds[lead]; RemoveHold(lead); leadFrame = Time.frameCount; }
            // 바꾸는 쪽 사이의 한 구간을 고른다: 켜진 대상이 가장 많은 구간(맨 뒤 구간은 따로). 자리 = 그 앞에 있는 바꾸는 쪽의 수
            var cut = new List<int>(); for (int i = 0; i < common; i++) if (place[i] >= 0) cut.Add(place[i]); cut.Sort(); var many = new int[cut.Count + 1]; var lowest = new int[many.Length]; var top = new int[many.Length];
            Func<int, int> part = q => { int k = 0; while (k < cut.Count && cut[k] < q) k++; return k; };
            int targets = blends.Count + parts.Count; for (int i = 0; i < targets; i++) { int q = place[first.Count + i]; if (q < 0) continue; int k = part(q); if (many[k]++ == 0 || q < place[first.Count + lowest[k]]) lowest[k] = i; }
            int pickAt = -1; for (int k = 0; k < cut.Count; k++) if (many[k] > 0 && (pickAt < 0 || many[k] > many[pickAt])) pickAt = k;
            front = false; int kept = 0;
#if DEV || AUTOTEST
            gapAt = pickAt;
#endif
            if (pickAt >= 0 && FrontOn && many[pickAt] >= 3 && marker)
            {
                int i = lowest[pickAt]; long me = EngineRead.Ptr(marker), it = i < blends.Count ? EngineRead.Ptr(blends[i]) : EngineRead.Ptr(parts[i - blends.Count]); front = me != 0 && it != 0 && sf_beh_move_before(me, it) == 1;
                if (front)
                {   // 정말 그 자리인지 엔진의 목록에서 다시 본다
                    int j = first.Count + i; var see = new long[common + 2]; var spot = new int[common + 2]; see[0] = me; see[1] = it; for (int k = 0; k < common; k++) see[k + 2] = at[k]; fixed (long* q0 = see) fixed (int* p0 = spot) sf_beh_places(q0, see.Length, p0);
                    int before = 0; for (int k = 2; k < see.Length; k++) if (spot[k] >= 0 && spot[k] < spot[0]) before++; if (spot[1] != spot[0] + 1 || before != pickAt) { front = false; Lg.I("[스크립트 쉬기] 끼워 넣은 자리가 다름: " + spot[0] + " " + spot[1] + " 앞 " + before); }
                }
            }
            if (blendSide.Length < blends.Count) { blendSide = new byte[blends.Count]; blendSpot = new int[blends.Count]; } if (partSide.Length < parts.Count) { partSide = new byte[parts.Count]; partSpot = new int[parts.Count]; }
            for (int i = 0; i < targets; i++)
            {
                int q = place[first.Count + i]; int k = q < 0 ? cut.Count : part(q); byte side = (byte)(k == cut.Count ? 1 : front && k == pickAt ? 0 : 2), seen0 = (byte)(side == 0 ? 3 : 0); if (side == 2) kept++;
                if (i < blends.Count) { blendSide[i] = side; blendSpot[i] = q; blendSeen[i] = seen0; } else { int z = i - blends.Count; partSide[z] = side; partSpot[z] = q; partSeen[z] = seen0; }
            }
            if (!front && marker) marker.enabled = false; frontFrame = Time.frameCount;
            order += " | 앞 " + (front ? many[pickAt] : 0) + " 뒤 " + many[cut.Count] + " 엔진에 맡김 " + kept;
        }
        private static string order = "";

        internal static scrHoldRenderer Leader; private static int leadFrame;
        private static void RemoveHold(int k)
        {
            int z = holds.Count - 1; holds[k] = holds[z]; holdKeep[k] = holdKeep[z]; holdAt[k] = holdAt[z]; holdRec[k] = holdRec[z]; holdSeen[k] = holdSeen[z]; holdPlace[k] = holdPlace[z];
            if (holdLast.Length >= (z + 1) * holdSize) Buffer.BlockCopy(holdLast, z * holdSize, holdLast, k * holdSize, holdSize); holds.RemoveAt(z); holdKeep.RemoveAt(z);
        }
        // 엔진이 맨 앞 긴 타일의 Update 를 부르는 순간
        internal static unsafe void HoldPass()
        {
            var g = scrController.instance; if (!active || scanAt >= 0 || holds.Count == 0 || !g || leadFrame == Time.frameCount) return; leadFrame = Time.frameCount;
            try
            {
                int n; fixed (long* a = holdAt) fixed (long* t = holdRec) fixed (byte* s = holdSeen) fixed (byte* l = holdLast) fixed (int* o = holdOff) fixed (int* h = hit) n = sf_beh_hold(a, t, s, l, holds.Count, o, g.tileSize, h);
                for (int i = 0; i < n; i++) if (hit[i] >= 0) { HoldCalls++; var e = holds[hit[i]]; try { holdUpdate(e); } catch (Exception x) { Debug.LogException(x, e); } }
                for (int i = n - 1; i >= 0; i--) if (hit[i] < 0) RemoveHold(~hit[i]);
            }
            catch (Exception e) { failed = true; why = e.Message; Lg.I("[스크립트 쉬기] 오류로 멈춤: " + e); Release(); }
        }

        // 끼워 넣은 스크립트가 불리는 순간: 앞쪽 장식들의 원래 차례
        private static void Front()
        {
            if (!active || scanAt >= 0 || !front || frontFrame == Time.frameCount) return; frontFrame = Time.frameCount;
            try
            {
                if (parts.Count > 0 && !PartsFree) return;   // 이번 프레임 맨 뒤에서 돌려준다
                FrontPasses++; Poll(0);
#if DEV || AUTOTEST
                if (Verify) Compare(0);
#endif
            }
            catch (Exception e) { failed = true; why = e.Message; Lg.I("[스크립트 쉬기] 오류로 멈춤: " + e); }   // 돌려놓기는 맨 뒤에서(엔진이 목록을 도는 중에는 넣지 않는다)
        }
        private static void Poll(int which)
        {
            int n; if (blends.Count > 0)
            {
                fixed (long* a = blendAt) fixed (byte* s = blendSeen) fixed (byte* l = blendSide) fixed (int* o = blendOff) fixed (int* h = hit) n = sf_beh_blend(a, s, l, which, blends.Count, o, h);
                for (int i = 0; i < n; i++) if (hit[i] >= 0) { BlendCalls++; var e = blends[hit[i]]; try { blendUpdate(e); } catch (Exception x) { Debug.LogException(x, e); } }
                for (int i = n - 1; i >= 0; i--) if (hit[i] < 0) { int k = ~hit[i], z = blends.Count - 1; blends[k] = blends[z]; blendAt[k] = blendAt[z]; blendSeen[k] = blendSeen[z]; blendSide[k] = blendSide[z]; blendSpot[k] = blendSpot[z]; blends.RemoveAt(z); }
            }
            var c = scrConductor.instance; var g = scrController.instance; bool edit = g && g.paused && ADOBase.isLevelEditor, turned = edit != editingAt[which]; editingAt[which] = edit; if (parts.Count > 0 && c)
            {
                float pitch = c.song.pitch; fixed (long* a = partAt) fixed (long* t = partState) fixed (byte* s = partSeen) fixed (byte* l = partSide) fixed (int* o = partOff) fixed (int* h = hit) n = sf_beh_particle(a, t, s, l, which, parts.Count, o, pitch, turned ? 1 : 0, h);
                for (int i = 0; i < n; i++) if (hit[i] >= 0) { ParticleCalls++; var e = parts[hit[i]]; try { partUpdate(e); } catch (Exception x) { Debug.LogException(x, e); } }
                for (int i = n - 1; i >= 0; i--) if (hit[i] < 0) { int k = ~hit[i], z = parts.Count - 1; parts[k] = parts[z]; partKeep[k] = partKeep[z]; partAt[k] = partAt[z]; partState[k] = partState[z]; partSeen[k] = partSeen[z]; partSide[k] = partSide[z]; partSpot[k] = partSpot[z]; parts.RemoveAt(z); partKeep.RemoveAt(z); }
            }
        }
        // 앞쪽에서 맡은 것을 원래 차례대로 끼워 넣은 스크립트 바로 뒤에 돌려놓는다(엔진의 목록 끝에 붙이면 scrController 보다 뒤가 되어 한 프레임 이른 값을 본다)
        private static void GiveFront()
        {
            if (!front) return; front = false; long after = marker ? EngineRead.Ptr(marker) : 0; var order = new List<int>();
            for (int i = 0; i < blends.Count; i++) if (blendSide[i] == 0) { if (blendSeen[i] == 2) order.Add(i); blendSide[i] = 2; }
            for (int i = 0; i < parts.Count; i++) if (partSide[i] == 0) { if (partSeen[i] == 2) order.Add(~i); partSide[i] = 2; }
            order.Sort((x, y) => (x >= 0 ? blendSpot[x] : partSpot[~x]).CompareTo(y >= 0 ? blendSpot[y] : partSpot[~y]));
            foreach (int i in order) { long p = i >= 0 ? EngineRead.Ptr(blends[i]) : EngineRead.Ptr(parts[~i]); if (i >= 0) blendSeen[i] = 0; else partSeen[~i] = 0; if (p == 0) continue; if (after != 0 && sf_beh_on_after(p, after) != 0) after = p; else sf_beh_on(p, 0); }
#if DEV || AUTOTEST
            backAt = new long[order.Count]; for (int i = 0; i < backAt.Length; i++) backAt[i] = order[i] >= 0 ? EngineRead.Ptr(blends[order[i]]) : EngineRead.Ptr(parts[~order[i]]);
#endif
            if (marker) marker.enabled = false;
        }
        private static void DropParts()
        {
            bool had = front; GiveFront(); for (int i = 0; i < parts.Count; i++) if (partSeen[i] == 2) sf_beh_on(EngineRead.Ptr(parts[i]), 0); parts.Clear(); partKeep.Clear();
            if (had) Lg.I("[스크립트 쉬기] 파티클 건너뛰기가 꺼져 앞쪽 장식을 모두 돌려놓음");
        }
        // Update 단계 맨 끝 (TileRest 의 자리)
        internal static void Pass()
        {
#if DEV || AUTOTEST
            if (backAt != null) BackCheck();
#endif
            if (!active) return; lastPass = Time.frameCount; if (failed || leaving && scanAt >= 0) { Release(); return; }
            try
            {
                if (Moved()) { Again++; Release(); waited = 0; return; }
                if (scanAt >= 0)
                {
#if DEV || AUTOTEST
                    long t0 = System.Diagnostics.Stopwatch.GetTimestamp(); Scan(); scanMost = Math.Max(scanMost, (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency); return;
#else
                    Scan(); return;
#endif
                }
                Frames++;
                if (front && frontFrame != lastPass) { Lg.I("[스크립트 쉬기] 끼워 넣은 스크립트가 불리지 않음 - 돌려놓음"); GiveFront(); }
                if (parts.Count > 0 && !PartsFree) DropParts();
                Poll(1);
                if (holds.Count > 0 && leadFrame != lastPass) DropHolds();   // 맨 앞 긴 타일이 불리지 않았다(꺼짐·지워짐): 엔진에 돌려준다
#if DEV || AUTOTEST
                if (Verify) Compare(1);
#endif
                if (leaving) Release();
            }
            catch (Exception e) { failed = true; why = e.Message; Lg.I("[스크립트 쉬기] 오류로 멈춤: " + e); Release(); }
        }
        // 맡은 것을 모두 엔진의 목록에 돌려놓는다
        private static void Release()
        {
            if (!active) return; active = false; leaving = false; scanAt = -1;
            GiveFront(); if (marker) marker.enabled = false;
            for (int i = 0; i < blends.Count; i++) if (blendSeen[i] == 2) sf_beh_on(EngineRead.Ptr(blends[i]), 0);
            GiveParts(); DropHolds();
            for (int i = 0; i < 3; i++) if (guiOff[i]) Gui(i, false);
            blends.Clear(); parts.Clear(); partKeep.Clear(); gui[1] = gui[2] = null;
        }
        private static void GiveParts() { for (int i = 0; i < parts.Count; i++) if (partSeen[i] == 2) sf_beh_on(EngineRead.Ptr(parts[i]), 0); }
        private static int Count(byte[] seen, int n) { int k = 0; for (int i = 0; i < n; i++) if (seen[i] == 2) k++; return k; }
        internal static string State()
        {
            int b = 0, p = 0; for (int i = 0; i < blends.Count; i++) if (blendSeen[i] == 2) b++; for (int i = 0; i < parts.Count; i++) if (partSeen[i] == 2) p++;
            return "켬 " + Enabled + " 도는 중 " + active + " | 섞기 " + b + "/" + blends.Count + " 부름 " + BlendCalls + " | 파티클 " + p + "/" + parts.Count + " 부름 " + ParticleCalls + " | 긴 타일 " + Count(holdSeen, holds.Count) + "/" + holds.Count + " 부름 " + HoldCalls + " | GUI 뺌 " + (guiOff[0] ? "UMM " : "") + (guiOff[1] ? "입력 " : "") + (guiOff[2] ? "편집기 " : "") + "| 프레임 " + Frames + " 앞 처리 " + FrontPasses + " 다시 봄 " + Again + " | " + order + " " + why;
        }
#if DEV || AUTOTEST
        // 대조: 쉬게 둔 것 하나씩을 골라 원래 Update 를 부르고, 엔진 값이 바뀌는지 본다
        // 돌려놓은 뒤 엔진의 실제 목록: 맡기 전과 같은 구간(앞에 있는 바꾸는 쪽의 수)에, 처음 찾은 차례대로 있어야 한다. 목록을 도는 중에는 볼 수 없어 단계 맨 끝에서 본다
        private static long[] backAt; private static int gapAt;
        private static void BackCheck()
        {
            var mine = backAt; backAt = null; int c = changers.Count; var at = new long[c + mine.Length]; var spot = new int[at.Length]; for (int i = 0; i < c; i++) at[i] = EngineRead.Ptr(changers[i]);
            Array.Copy(mine, 0, at, c, mine.Length); fixed (long* a = at) fixed (int* q = spot) sf_beh_places(a, at.Length, q); int bad = 0, gone = 0, last = -1;
            for (int i = 0; i < mine.Length; i++) { int z = spot[c + i]; if (z < 0) { gone++; continue; } int before = 0; for (int k = 0; k < c; k++) if (spot[k] >= 0 && spot[k] < z) before++; if (z <= last || before != gapAt) bad++; last = z; }
            Lg.I("[스크립트 쉬기] 돌려놓은 자리 확인: " + mine.Length + "개, 구간 " + gapAt + ", 자리 다름 " + bad + ", 목록에 없음 " + gone);
        }
        private static double scanMost; internal static bool Verify; private static long checks, wrong; private static uint pick = 11; private static string first = "";
        private static string Shot(BlendModeEffect e) { var r = e.GetComponent<Renderer>(); var m = r ? r.sharedMaterial : null; return dirtyRef(e) + "|" + (m ? m.GetInstanceID() + " " + m.shader.name + " " + string.Join(",", m.shaderKeywords) + " " + m.renderQueue : "-"); }
        private static string Shot(scrParticleDecoration e) { var q = e.particleSystem; return q.shape.scale.ToString("R") + "|" + q.main.simulationSpeed.ToString("R") + "|" + q.isPlaying + q.isPaused + q.isEmitting + "|" + e.autoPlay + "|" + (e.gizmo != null && e.gizmo.activeSelf); }
        private static void Compare(int which)
        {
            pick = unchecked(pick * 1664525u + 1013904223u); string a = null, b = null, name = null;
            if (blends.Count > 0) { int i = (int)((pick >> 8) % (uint)blends.Count); var e = blends[i]; if (blendSeen[i] == 2 && blendSide[i] == which && e && e.isActiveAndEnabled) { name = e.name; a = Shot(e); blendUpdate(e); b = Shot(e); Judge(name, a, b); } }
            if (parts.Count > 0) { int i = (int)((pick >> 8) % (uint)parts.Count); var e = parts[i]; if (partSeen[i] == 2 && partSide[i] == which && e && e.isActiveAndEnabled) { name = e.name; a = Shot(e); ParticleFix.Forget(e); partUpdate(e); b = Shot(e); Judge(name, a, b); } } if (which == 1) CompareHold();
        }
        private static void CompareHold()
        {
            if (holds.Count == 0) return; int i = (int)((pick >> 8) % (uint)holds.Count); var e = holds[i]; if (holdSeen[i] != 2 || !e || !e.isActiveAndEnabled || !holdKeep[i].Valid) return;
            string a = HoldFix.Shot(e); HoldFix.Raw = true; try { holdUpdate(e); } finally { HoldFix.Raw = false; } Judge(e.name + i, a, HoldFix.Shot(e));
        }
        private static void Judge(string name, string a, string b) { checks++; if (a == b) return; wrong++; if (first == "") first = name + " " + a + " -> " + b; if (wrong < 6) Lg.I("[스크립트 쉬기] 다름: " + name + " " + a + " -> " + b); }
        internal static string Command(string a)
        {
            if (a == "front off") FrontOn = false; else if (a == "front on") FrontOn = true; else if (a == "on") { failed = false; SetEnabled(true); } else if (a == "off") SetEnabled(false); else if (a == "verify") { Verify = true; checks = wrong = 0; first = ""; } else if (a == "verify off") Verify = false;
            return State() + " | 찾기 가장 긴 프레임 " + scanMost.ToString("F2") + "ms | 대조 " + checks + " 다름 " + wrong + " " + first;
        }
#endif
    }
}
