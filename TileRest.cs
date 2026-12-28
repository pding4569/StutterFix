using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using HarmonyLib;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;
using UnityEngine.LowLevel;

namespace StutterFix
{
    // 보이는 타일의 Update/LateUpdate 를 엔진 대신 모드가 부른다(2026-12-22).
    // 측정: 엔진이 스크립트 하나를 부르는 절차(객체 확인, 메모리 기다림)와 "바뀐 게 없음" 확인만으로 프레임당 Exit 466us(20%), Lost 435us(13%), HELLO 게임 화면 302us(10%).
    // 게임 코드로 확인한 것 (scrFloor):
    //   Update 가 일하는 때: 색이 움직이는 종류(Glow, Blink, Switch, Rainbow, Volume), 움직이는 아이콘, 아직 시작 안 함. 나머지는 아무것도 바꾸지 않는다.
    //   LateUpdate 가 일하는 때: 투명도·발광 배수가 지난 프레임과 다름, 다중 행성 선, 다음 타일이 없는데 holdLength 가 아직 -1 이 아님. 나머지는 아무도 읽지 않는 필드만 쓴다(FloorLateFix 참고).
    //   다음 타일이 없는 타일(자유 이동 칸)은 게임이 매 프레임 holdLength 에 -1 을 다시 넣을 뿐이다. 이미 -1 이면 부르지 않는다(12-24, Lost Requiem 프레임당 0.15ms).
    //   켜고 끄는 곳: scrFloor.Start/OnBecameVisible/OnBecameInvisible, ToggleVisible 의 두 함수뿐. 켜짐 상태를 읽는 게임 코드는 없다.
    // 그래서 켜라는 요청을 받아 목록에 적어 두고 엔진의 켜짐은 끈 채로 둔다. 매 프레임 네이티브 함수가 목록의 필드 몇 개만 훑어, 할 일이 있는 타일만 원래 함수를 부른다.
    // 차례: 프로파일 표본에서 타일 Update 는 Update 단계의 맨 끝, 타일 LateUpdate 는 LateUpdate 단계의 맨 앞이었다(세 맵, 반대 0번). 부르는 자리도 그 두 곳이다.
    // 처음 켜지는 타일은 한 프레임 엔진에 맡긴다: 유니티가 처음 한 번 부르는 Start 가 원래 시점에 불리게.
    internal static unsafe class TileRest
    {
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern int sf_tile_poll(long* tile, int n, int* off, int late, int* outIndex);

        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern void sf_prefetch_materials(long* material, long* renderer, int n, int cached, int tree, int key);

        // 재질에 색을 쓸 때 엔진은 속성 트리를 따라 내려가며 메모리를 네 번 이어서 기다린다(Exit 80us). 여러 타일의 같은 단계를 한꺼번에 당겨 와 기다림을 겹친다. 읽기만 하는 힌트라 결과와 무관하다
        internal static bool Prefetch = true; private static bool prefetchOk; private static long[] mats = new long[256], rends = new long[256]; internal static long Fetched;

        // 재질에 처음 쓸 때마다 엔진은 재질 자료를 통째로 새로 할당해 복사한다(지난 프레임을 그리는 쪽이 옛것을 잡고 있어서. 타일 하나 4.5us, PLUM 566초 프레임당 0.54ms).
        // 엔진이 만든 자료 몇 벌을 번갈아 쓰면 복사가 필요 없다. 엔진의 복사와 결과가 같은 이유와 조건은 native/sfnative/matswap.cpp 머리말에.
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern int sf_mat_init(long module);
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] internal static extern void sf_mat_ready(long* material, int* slot, int n, int cached, int check);
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] internal static extern void sf_mat_seal(long* material, int* slot, int n, int cached);
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern void sf_mat_drop(int slot);
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern void sf_mat_status(long* o);
        internal static bool Swapping = true; private static int swapCode = -1; private static bool swapForeign; private static int[] slots = new int[256]; private static Rec[] owner = new Rec[256]; private static bool window; private static readonly List<int> later = new List<int>();
        private static readonly byte[] SetColorCode = { 0x89,0x54,0x24,0x10,0x53,0x56,0x41,0x56,0x48,0x81,0xEC,0x80,0x00,0x00,0x00,0x48,0x8B,0x41,0x78,0x48,0x8B,0xF1,0x8B,0xDA,0x4D,0x8B,0xF0,0x48,0x8B,0xD0,0x48,0x8B,0x48,0x08,0x80,0x79,0x19,0x00,0x75,0x17,0x39,0x59,0x1C,0x7D,0x06,0x48,0x8B,0x49,0x10,0xEB,0x06,0x48,0x8B,0xD1,0x48,0x8B,0x09,0x80,0x79,0x19,0x00,0x74,0xE9,0x80,0x7A,0x19,0x00 };
        internal static bool Enabled; internal static long Calls, LateCalls, Polled, Adopted; private static int most;
        internal sealed class Rec { internal scrFloor F; internal long Go; internal int At = -1, Fresh = -1, Frame; internal bool Seen; internal Material Mat; internal FloorRenderer Look; internal int LookAt; internal bool Mesh, Skip; internal ObjFloorBatch.Tag Tag; }
        private static readonly Dictionary<scrFloor, Rec> recs = new Dictionary<scrFloor, Rec>(FfxReuse.RefEq<scrFloor>.I);
        private static Rec[] list = new Rec[256]; private static long[] addr = new long[256], goAt = new long[256]; private static int[] slotAt = new int[256];   // list 와 같은 자리: 관리 객체, 게임 객체(엔진), 번갈아 쓰기 번호
        private static int[] hit = new int[256]; private static int count;
        private static readonly List<Rec> fresh = new List<Rec>(); private static Rec[] work = new Rec[256];
        private static readonly int[] off = new int[11];
        private static Harmony harmony; private static bool want, failed, foreign; private static int lastPass = -1; private static string why = "";
        private static Action<scrFloor> update, late;
        private struct TileRestUpdate { } private struct TileRestLate { }

        internal static void SetEnabled(bool on)
        {
            want = on; if (on == Enabled) return;
            if (on && !SfNative.TileReady) return;   // 네이티브를 꺼내 쓰기 전에 부르면 설치 폴더의 옛 DLL 이 잡힌다. 준비되면 Tick 이 켠다
            if (!on) { Release(); Enabled = false; return; }
            if (failed || !Install()) return; Enabled = true;
            // 이미 켜져 있던 타일: 다음 프레임에 엔진이 한 번 더 부른 뒤 넘겨받는다
            if (!foreign) foreach (var f in UnityEngine.Object.FindObjectsByType<scrFloor>(FindObjectsInactive.Exclude, FindObjectsSortMode.None)) if (f.enabled) Set(f, true);
        }
        internal static void Shutdown()
        {
            Release(); Enabled = false; RemoveLoop(); try { harmony?.Unhook(harmony.Id); } catch { } harmony = null;
        }

        private static bool Install()
        {
            if (harmony != null) return true;
            try
            {
                if (!EngineRead.Ok) throw new InvalidOperationException("엔진 읽기 " + EngineRead.Why);
                var t = typeof(scrFloor); int i = 0;
                foreach (var name in new[] { null, "opacity", "opacityLastFrame", "glowMultiplier", "glowMultiplierLastFrame", "specialColorType", "floorIcon", "multiplanetLine", "nextfloor", "didRunStart", "holdLength" })
                {
                    var f = name == null ? AccessTools.Field(typeof(UnityEngine.Object), "m_CachedPtr") : AccessTools.Field(t, name); if (f == null) throw new MissingFieldException("scrFloor." + name);
                    var want = i == 0 ? typeof(IntPtr) : i <= 4 ? typeof(float) : i == 5 ? typeof(TrackColorType) : i == 6 ? typeof(FloorIcon) : i == 7 ? typeof(LineRenderer) : i == 8 ? typeof(scrFloor) : i == 9 ? typeof(bool) : typeof(int);
                    if (f.FieldType != want) throw new InvalidOperationException("형식 " + name + " " + f.FieldType.Name); off[i++] = UnsafeUtility.GetFieldOffset(f);
                }
                if ((int)TrackColorType.Single != 0 || (int)TrackColorType.Stripes != 1 || (int)FloorIcon.AnimatedSnail != 19 || (int)FloorIcon.AnimatedDoubleRabbit != 22) throw new InvalidOperationException("열거 값");
                update = Open("Update"); late = Open("LateUpdate"); SelfTest(); prefetchOk = EngineRead.MatchAt(0x609700, SetColorCode); swapCode = sf_mat_init(EngineRead.Module); TileGlow.Install(off); TileFade.Install();
                harmony = new Harmony("StutterFix.tilerest"); var swap = new HarmonyMethod(typeof(TileRest), nameof(Swap)); int all = 0;
                foreach (var m in new[] { AccessTools.DeclaredMethod(t, "Start"), AccessTools.DeclaredMethod(t, "OnBecameVisible"), AccessTools.DeclaredMethod(t, "OnBecameInvisible"), AccessTools.DeclaredMethod(typeof(ToggleVisible), "OnBecameVisible"), AccessTools.DeclaredMethod(typeof(ToggleVisible), "OnBecameInvisible") })
                { swapped = 0; harmony.Hook(m, transpiler: swap); if (swapped == 0) throw new InvalidOperationException("켜고 끄는 곳 없음 " + m.Name); all += swapped; }
                InstallLoop(); Lg.I("[타일 쉬기] 타일 스크립트를 모드가 직접 부름 (켜고 끄는 곳 " + all + "개)"); return true;
            }
            catch (Exception e) { failed = true; Lg.I("[타일 쉬기] 쓰지 않음: " + e.Message); try { harmony?.Unhook(harmony.Id); } catch { } harmony = null; RemoveLoop(); return false; }
        }
        private static Action<scrFloor> Open(string name) { return (Action<scrFloor>)Delegate.CreateDelegate(typeof(Action<scrFloor>), AccessTools.DeclaredMethod(typeof(scrFloor), name)); }
        // 필드 자리가 맞는지: 엔진 객체 없이 만든 타일에 값을 넣고 네이티브가 같은 값을 보는지
        private static void SelfTest()
        {
            var a = (scrFloor)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(scrFloor)); var b = (scrFloor)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(scrFloor));
            var ptr = AccessTools.Field(typeof(UnityEngine.Object), "m_CachedPtr"); var opl = AccessTools.Field(typeof(scrFloor), "opacityLastFrame"); var gl = AccessTools.Field(typeof(scrFloor), "glowMultiplierLastFrame"); var run = AccessTools.Field(typeof(scrFloor), "didRunStart");
            string bad = null; if (Probe(a, 1) != ~0) bad = "없앤 타일";
            try
            {
                ptr.SetValue(a, (IntPtr)1); ptr.SetValue(b, (IntPtr)1); a.nextfloor = b; a.opacity = 0.5f; opl.SetValue(a, 0.5f); a.glowMultiplier = 0.25f; gl.SetValue(a, 0.25f); run.SetValue(a, true);
                if (Probe(a, 0) != -1000 || Probe(a, 1) != -1000) bad = "쉬는 타일";
                a.opacity = 0.75f; if (Probe(a, 1) != 0) bad = "투명도"; a.opacity = 0.5f; a.glowMultiplier = 1f; if (Probe(a, 1) != 0) bad = "발광"; a.glowMultiplier = 0.25f;
                a.nextfloor = null; if (Probe(a, 1) != 0) bad = "다음 타일"; a.nextfloor = b; ptr.SetValue(b, IntPtr.Zero); if (Probe(a, 1) != 0) bad = "없앤 다음 타일";
                a.holdLength = -1; if (Probe(a, 1) != -1000) bad = "길이 -1, 없앤 다음 타일"; a.nextfloor = null; if (Probe(a, 1) != -1000) bad = "길이 -1"; a.opacity = 0.75f; if (Probe(a, 1) != 0) bad = "길이 -1 투명도"; a.opacity = 0.5f; a.holdLength = 0;
                a.specialColorType = TrackColorType.Rainbow; if (Probe(a, 0) != 0) bad = "색"; a.specialColorType = TrackColorType.Stripes; a.floorIcon = FloorIcon.AnimatedRabbit; if (Probe(a, 0) != 0) bad = "아이콘"; a.floorIcon = FloorIcon.None;
                run.SetValue(a, false); if (Probe(a, 0) != 0) bad = "시작"; run.SetValue(a, true); if (Probe(a, 0) != -1000) bad = "되돌림";
            }
            finally { ptr.SetValue(a, IntPtr.Zero); ptr.SetValue(b, IntPtr.Zero); a.nextfloor = null; }
            if (bad != null) throw new InvalidOperationException("필드 자리 " + bad);
        }
        internal static long Address(object o) { return UnsafeUtility.As<object, IntPtr>(ref o).ToInt64(); }   // Mono 의 GC 는 객체를 옮기지 않는다
        private static int Probe(scrFloor f, int which) { long at = Address(f); int got; fixed (int* o = off) return sf_tile_poll(&at, 1, o, which, &got) == 0 ? -1000 : got; }

        private static int swapped;
        public static IEnumerable<CodeInstruction> Swap(IEnumerable<CodeInstruction> code)
        {
            var set = AccessTools.PropertySetter(typeof(Behaviour), "enabled"); var mine = AccessTools.Method(typeof(TileRest), nameof(Set));
            foreach (var c in code) { if (c.Calls(set)) { c.opcode = OpCodes.Call; c.operand = mine; swapped++; } yield return c; }
        }

        // 게임이 타일 스크립트를 켜거나 끄려는 자리 (scrFloor 가 아니면 그대로)
        public static void Set(Behaviour b, bool on)
        {
            var f = b as scrFloor; if (!Enabled || foreign || (object)f == null) { b.enabled = on; return; }
            Rec r; recs.TryGetValue(f, out r);
            if (!on) { if (r != null) { if (r.At >= 0) Take(r); if (r.Fresh >= 0) Unfresh(r); } b.enabled = false; return; }
            if (r != null && (r.At >= 0 || r.Fresh >= 0)) return;
            if (r == null) recs[f] = r = new Rec { F = f };
            if (r.Seen) { Put(r); return; }
            b.enabled = true; r.Frame = Time.frameCount; r.Fresh = fresh.Count; fresh.Add(r);
        }
        private static void Put(Rec r)
        {
            if (count == list.Length) { int n = count * 2; Array.Resize(ref list, n); Array.Resize(ref addr, n); Array.Resize(ref goAt, n); Array.Resize(ref slotAt, n); hit = new int[n]; work = new Rec[n]; }
            if (r.Go == 0) r.Go = EngineRead.Ptr(r.F.gameObject); r.At = count; list[count] = r; goAt[count] = r.Go; slotAt[count] = 0; addr[count++] = Address(r.F); if (count > most) most = count;
        }
        private static void Let(Rec r) { if (r.At < 0) return; int s = slotAt[r.At]; if (s == 0) return; slotAt[r.At] = 0; if (window) later.Add(s); else sf_mat_drop(s); }
        private static void Take(Rec r) { Let(r); int i = r.At, last = --count; if (i != last) { list[i] = list[last]; addr[i] = addr[last]; goAt[i] = goAt[last]; slotAt[i] = slotAt[last]; list[i].At = i; } list[last] = null; r.At = -1; }
        private static void Unfresh(Rec r) { int i = r.Fresh, last = fresh.Count - 1; if (i != last) { fresh[i] = fresh[last]; fresh[i].Fresh = i; } fresh.RemoveAt(last); r.Fresh = -1; }

        // 객체가 꺼져 있으면 엔진도 부르지 않는다
        private static bool Active(Rec r)
        {
            if (r.Go == 0) r.Go = EngineRead.Ptr(r.F.gameObject); int a = EngineRead.ActiveInHierarchy(r.Go); return a >= 0 ? a != 0 : r.F.gameObject.activeInHierarchy;
        }
        private static int Collect(int which)
        {
            int n, live = 0; if (count == 0) return 0;
            if (which == 0 && TileGlow.Usable && CanSwap) n = TileGlow.Pass(list, addr, goAt, slotAt, hit, count);   // 색만 바뀌는 보통 타일은 여기서 끝난다
            else fixed (long* a = addr) fixed (int* o = off) fixed (int* h = hit) n = sf_tile_poll(a, count, o, which, h);
            Polled += count;
            for (int i = 0; i < n; i++) { int k = hit[i]; if (k >= 0) work[live++] = list[k]; }
            // 엔진에서 없어진 타일은 뒤에서부터 뺀다(빼면 맨 뒤 것이 그 자리로 오므로)
            for (int i = n - 1; i >= 0; i--) if (hit[i] < 0) { var r = list[~hit[i]]; Take(r); recs.Remove(r.F); }
            return live;
        }
        private static void Run(int which, Action<scrFloor> call)
        {
            int n = Collect(which); if (n == 0) return; var w = work; int k = which == 0 && (n >= 4 && Prefetch && prefetchOk || CanSwap) ? Fetch(w, n) : 0;
            if (k > 0 && CanSwap)
            {
#if DEV || AUTOTEST
                var before = Verify ? Seen(k) : null;
#endif
                fixed (long* m = mats) fixed (int* s = slots) sf_mat_ready(m, s, k, off[0], Checking); for (int i = 0; i < k; i++) if (slots[i] > 0 && owner[i].At >= 0) slotAt[owner[i].At] = slots[i]; window = true;
#if DEV || AUTOTEST
                if (before != null) { var now = Seen(k); for (int i = 0; i < k; i++) { if (before[i] == null) continue; Checks++; if (now[i] == before[i]) continue; Wrong++; if (Wrong < 6) Lg.I("[타일 쉬기] 자료 바꿈 다름: " + owner[i].F.seqID + " " + before[i] + " -> " + now[i]); } }
#endif
            }
            if (which == 1 && CanSwap && TileFade.Usable) { var did = TileFade.Pass(w, n); if (did != null) for (int i = 0; i < n; i++) if (did[i] != 0) w[i].Skip = true; }
            for (int i = 0; i < n; i++)
            {
                var r = w[i]; w[i] = null; if (r.Skip) { r.Skip = false; LateCalls++; continue; } if (r.At < 0 || EngineRead.Ptr(r.F) == 0 || !Active(r)) continue;
                try { call(r.F); } catch (Exception e) { Debug.LogException(e, r.F); }   // 엔진도 기록하고 다음 스크립트로 넘어간다
                if (which == 0) Calls++; else LateCalls++;
#if DEV || AUTOTEST
                if (Why != null) { var f = r.F; string s = (which == 0 ? "Update " + f.specialColorType + " 아이콘 " + ((int)f.floorIcon >= 19 && (int)f.floorIcon <= 22 ? "움직임" : "-") + " " + (f.floorRenderer ? f.floorRenderer.GetType().Name : "?") : "Late " + (f.nextfloor ? "" : "끝타일 ") + (f.floorRenderer ? f.floorRenderer.GetType().Name : "?")) + (f.gameObject.activeInHierarchy ? "" : " 꺼짐"); Why.TryGetValue(s, out int c); Why[s] = c + 1; }
#endif
            }
            if (window)
            {
                window = false; fixed (long* m = mats) fixed (int* s = slots) sf_mat_seal(m, s, k, off[0]);
                foreach (var s in later) sf_mat_drop(s); later.Clear();
            }
        }
        private static bool CanSwap { get { return Swapping && swapCode == 0 && !swapForeign; } }
#if DEV || AUTOTEST
        private static int Checking { get { return Verify ? 1 : 0; } }
#else
        private const int Checking = 0;
#endif
        // 이 단계에서 게임이 재질에 쓰는 것이 _Color 하나뿐인 타일만 번갈아 쓴다: 메시 타일이고 움직이는 아이콘(그림도 바꿈)이 아닌 것
        private static bool OnlyColor(Rec r) { var icon = r.F.floorIcon; return r.Mesh && (icon < FloorIcon.AnimatedSnail || icon > FloorIcon.AnimatedDoubleRabbit); }
        private static int Fetch(Rec[] w, int n)
        {
            if (mats.Length < n) { mats = new long[w.Length]; rends = new long[w.Length]; slots = new int[w.Length]; owner = new Rec[w.Length]; } int k = 0, now = Time.frameCount;
            for (int i = 0; i < n; i++)
            {
                var r = w[i];
                if ((object)r.Mat == null || now - r.LookAt > 120) { r.LookAt = now + (k & 31); r.Look = r.F.floorRenderer; r.Mesh = r.Look is FloorMeshRenderer; r.Mat = (object)r.Look == null ? null : r.Look.material; if ((object)r.Mat == null) continue; }
                bool only = OnlyColor(r); if (!only) Let(r); owner[k] = r; slots[k] = only && r.At >= 0 ? slotAt[r.At] : -1; mats[k] = Address(r.Mat); rends[k++] = Address(r.Look);
            }
            if (Prefetch && prefetchOk) { fixed (long* m = mats) fixed (long* o = rends) sf_prefetch_materials(m, o, k, off[0], 0x78, scrFloor.ShaderProperty_Color); Fetched += k; } return k;
        }
        private static void UpdatePass()
        {
#if DEV || AUTOTEST
            CacheProbe.Here("update");
#endif
            if (!Enabled) return; ScriptRest.Pass();
            try
            {
                lastPass = Time.frameCount; Run(0, update);
                // 지난 프레임까지 켜진 새 타일은 방금 엔진이 Start 와 Update 를 불렀다. 이제부터 맡는다
                for (int i = fresh.Count - 1; i >= 0; i--)
                {
                    var r = fresh[i]; if (r.Frame >= lastPass) continue;
                    if (EngineRead.Ptr(r.F) == 0) { Unfresh(r); recs.Remove(r.F); continue; }
                    if (!r.F.isActiveAndEnabled) continue;
                    Unfresh(r); r.F.enabled = false; r.Seen = true; Adopted++; Put(r);
                }
            }
            catch (Exception e) { Stop(e.ToString()); }
        }
        private static void LatePass()
        {
#if DEV || AUTOTEST
            CacheProbe.Here("late"); if (Shapes > 0) ShapeLog();
#endif
            if (!Enabled) return; try { Run(1, late); } catch (Exception e) { Stop(e.ToString()); return; }
#if DEV || AUTOTEST
            if (Verify) Compare();
#endif
        }
        // 매 프레임 (모드 OnUpdate): 다른 모드가 PlayerLoop 를 바꿔 우리 단계가 빠졌으면 전부 엔진에 돌려준다
        internal static void Tick()
        {
#if DEV || AUTOTEST
            CacheProbe.Here("tick");
#endif
            if (want && !Enabled && !failed && SfNative.TileReady && !Hitch.Playing) SetEnabled(true);
            if (Enabled && count > 0 && lastPass >= 0 && Time.frameCount - lastPass > 2) Stop("단계가 돌지 않음");
        }
        private static void Stop(string reason) { failed = true; why = reason; Lg.I("[타일 쉬기] 멈춤, 원래대로: " + reason); Release(); Enabled = false; }
        // 맡은 타일을 모두 엔진에 돌려준다
        private static void Release()
        {
            for (int i = 0; i < count; i++) { var r = list[i]; list[i] = null; r.At = -1; Let(r); try { if (r.F != null) r.F.enabled = true; } catch { } }
            count = 0; foreach (var r in fresh) r.Fresh = -1; fresh.Clear(); recs.Clear(); Array.Clear(work, 0, work.Length); Array.Clear(owner, 0, owner.Length);
        }
        // 새 맵을 열기 전: 지난 맵의 타일을 붙잡지 않는다. 다른 모드가 타일의 Update 에 붙어 있으면 이 맵에서는 맡지 않는다
        internal static bool ColorForeign { get { return swapForeign; } }
        internal static void NewLevel()
        {
            FloorAnim.CheckColors(); if (harmony == null) return; Release(); foreign = swapForeign = false;
            foreach (var m in new MethodBase[] { AccessTools.PropertySetter(typeof(FloorMeshRenderer), "color"), AccessTools.PropertySetter(typeof(FloorSpriteRenderer), "color"), AccessTools.PropertySetter(typeof(SpriteRenderer), "color"), AccessTools.Method(typeof(Material), "SetColor", new[] { typeof(int), typeof(Color) }), AccessTools.Method(typeof(Material), "SetColor", new[] { typeof(string), typeof(Color) }), AccessTools.Method(typeof(Material), "SetFloat", new[] { typeof(int), typeof(float) }), AccessTools.Method(typeof(scrFloor), "SetIconColor") })
            { var info = m == null ? null : Harmony.GetPatchInfo(m); if (info == null) continue; foreach (var id in info.Owners) if (id != Main.Entry.Info.Id && !Foreign.Ours(id)) swapForeign = true; }
            foreach (var name in new[] { "Update", "LateUpdate" })
            {
                var m = AccessTools.DeclaredMethod(typeof(scrFloor), name); var info = Harmony.GetPatchInfo(m); if (info == null) continue;
                foreach (var id in info.Owners) if (id != Main.Entry.Info.Id && !Foreign.Ours(id) && Foreign.Yield("타일 쉬기", m, id)) { foreign = true; Lg.I("[타일 쉬기] 다른 모드가 타일 " + name + " 을 고쳐 원래대로: " + id); }
            }
        }

        // ---------- PlayerLoop: Update 단계의 스크립트 바로 뒤, LateUpdate 단계의 스크립트 바로 앞 ----------
        private static void InstallLoop()
        {
            var root = PlayerLoop.GetCurrentPlayerLoop(); bool a = false, b = false;
            Edit(ref root, (list, i) =>
            {
                if (list[i].type == typeof(UnityEngine.PlayerLoop.Update.ScriptRunBehaviourUpdate)) { list.Insert(i + 1, new PlayerLoopSystem { type = typeof(TileRestUpdate), updateDelegate = UpdatePass }); a = true; return true; }
                if (list[i].type == typeof(UnityEngine.PlayerLoop.PreLateUpdate.ScriptRunBehaviourLateUpdate)) { list.Insert(i, new PlayerLoopSystem { type = typeof(TileRestLate), updateDelegate = LatePass }); b = true; return true; }
                return false;
            });
            if (!a || !b) throw new InvalidOperationException("PlayerLoop 자리 " + a + "/" + b); PlayerLoop.SetPlayerLoop(root);
        }
        private static void RemoveLoop()
        {
            var root = PlayerLoop.GetCurrentPlayerLoop(); bool any = false;
            for (int k = 0; k < 2; k++) Edit(ref root, (list, i) => { if (list[i].type != typeof(TileRestUpdate) && list[i].type != typeof(TileRestLate)) return false; list.RemoveAt(i); any = true; return true; });
            if (any) PlayerLoop.SetPlayerLoop(root);
        }
        private static void Edit(ref PlayerLoopSystem root, Func<List<PlayerLoopSystem>, int, bool> edit)
        {
            var subs = root.subSystemList;
            for (int s = 0; s < subs.Length; s++)
            {
                if (subs[s].subSystemList == null) continue; var list = new List<PlayerLoopSystem>(subs[s].subSystemList);
                for (int i = 0; i < list.Count; i++) if (edit(list, i)) { subs[s].subSystemList = list.ToArray(); break; }
            }
            root.subSystemList = subs;
        }

        internal static string State() { return "켬 " + Enabled + " 다른 모드 " + foreign + " | 맡은 타일 " + count + " (가장 많을 때 " + most + ") 새 타일 " + fresh.Count + " 기억 " + recs.Count + " | 훑음 " + Polled + " Update 부름 " + Calls + " LateUpdate 부름 " + LateCalls + TileGlow.State() + TileFade.State() + " 넘겨받음 " + Adopted + " 당겨 옴 " + Fetched + (prefetchOk ? "" : "(엔진이 달라 안 함)") + SwapState() + (why == "" ? "" : " | " + why); }

        private static string SwapState() { if (swapCode != 0) return " | 자료 번갈아 쓰기 안 함 " + swapCode; long* o = stackalloc long[8]; sf_mat_status(o); return " | 자료 바꿈 " + o[0] + " 바로 씀 " + o[1] + " 엔진 복사 " + o[2] + " 거절 " + o[3] + " 맡김 " + o[4] + " 놓침 " + o[5] + " 재질 " + o[6] + " 값 " + o[7] + "바이트" + (swapForeign ? " (다른 모드가 색 쓰기를 고침)" : ""); }

#if DEV || AUTOTEST
        private static string[] Seen(int k) { var a = new string[k]; for (int i = Time.frameCount % Math.Max(1, k / 3); i < k; i += Math.Max(1, k / 3)) a[i] = Shot(owner[i].F); return a; }   // 프레임당 서너 개만: 다 하면 느려져서 그리는 쪽이 따라잡고, 바꿀 일이 없어진다
        // 대조: 쉬게 둔 타일 몇 개를 뽑아 원래 함수 두 개를 불러 보고, 보이는 상태가 하나라도 바뀌는지 센다(안 바뀌어야 건너뛴 것이 옳다)
        internal static bool Verify; internal static long Checks, Wrong, WaitSeen, WaitDiff, WaitBusy; private static uint pick = 7; private static readonly HashSet<Rec> busy = new HashSet<Rec>(); private static string first = "";
        private static string Shot(scrFloor f)
        {
            var fr = f.floorRenderer; var m = fr.material; var sb = new System.Text.StringBuilder(256);
            sb.Append(Bits(fr.color)).Append('|').Append(m.HasProperty("_Alpha") ? BitConverter.ToString(BitConverter.GetBytes(m.GetFloat("_Alpha"))) : "-").Append('|').Append(f.topGlow ? Bits(f.topGlow.color) + f.topGlow.enabled : "-");
            sb.Append('|').Append(f.holdLength).Append('|').Append(f.opacity.ToString("R")).Append('|').Append(f.floorIcon).Append('|').Append(f.outlineSprite ? Bits(f.outlineSprite.color) + (f.outlineSprite.sprite ? f.outlineSprite.sprite.GetInstanceID() : 0) : "-");
            if (m.HasProperty("_IconColor")) sb.Append('|').Append(Bits(m.GetColor("_IconColor"))); foreach (var name in m.GetTexturePropertyNames()) { var x = m.GetTexture(name); sb.Append('|').Append(x ? x.GetInstanceID() : 0); }
            var t = f.transform; sb.Append('|').Append(t.position.ToString("R")).Append(t.localScale.ToString("R")).Append(t.rotation.ToString("R")); return sb.ToString();
        }
        private static string Bits(Color c) { return c.r.ToString("R") + "," + c.g.ToString("R") + "," + c.b.ToString("R") + "," + c.a.ToString("R"); }
        private static void Compare()
        {
            if (count == 0) return; busy.Clear(); int n = Collect(0); for (int i = 0; i < n; i++) busy.Add(work[i]); n = Collect(1); for (int i = 0; i < n; i++) busy.Add(work[i]);   // 할 일이 있는 타일은 뺀다(이미 원래 함수를 불렀다)
            for (int k = 0; k < 6 && count > 0; k++)
            {
                pick = unchecked(pick * 1664525u + 1013904223u); var r = list[(int)((pick >> 8) % (uint)count)]; if (busy.Contains(r) || !Active(r)) continue;
                // 화면 밖 타일에 미뤄 둔 색·스타일(RecolorDefer)은 원래 함수가 불리기 직전에 적용된다(TileCull.ScriptPrefix). 쉬기와 상관없는 변화라 먼저 적용하고 따로 센다(12-24 scam 1번).
                if (RecolorDefer.Waiting(r.F)) { string w = Shot(r.F); RecolorDefer.FlushFloor(r.F); WaitSeen++; if (w != Shot(r.F)) WaitDiff++;
                    // 적용하면서 움직이는 색이 됐으면 이제 할 일이 있는 타일이다(다음 프레임부터 원래 함수를 부른다). 네이티브에 다시 물어 그렇다고 하면 비교하지 않는다
                    if (Probe(r.F, 0) != -1000 || Probe(r.F, 1) != -1000) { WaitBusy++; continue; } }
                string a = Shot(r.F); update(r.F); late(r.F); string b = Shot(r.F); Checks++; if (a == b) continue;
                Wrong++; if (first == "") first = r.F.seqID + " " + a + " -> " + b; if (Wrong < 6) Lg.I("[타일 쉬기] 다름: " + r.F.seqID + " " + a + " -> " + b);
            }
        }
        // 지금 화면의 타일이 어떤 색 애니메이션을 하는지(종류별 수), 재질 자료의 크기
        private static unsafe string Kinds()
        {
            var n = new int[32]; int mesh = 0, icon = 0, swap = 0, zero = 0; long bytes = 0; var gaps = new HashSet<string>();
            for (int i = 0; i < count; i++)
            {
                var f = list[i].F; if (!f) continue; int t = (int)f.specialColorType; if (t == 0 || t == 1) { n[t]++; continue; } n[t]++; var m = f.floorRenderer as FloorMeshRenderer; if (m) mesh++; if (f.floorIcon >= FloorIcon.AnimatedSnail && f.floorIcon <= FloorIcon.AnimatedDoubleRabbit) icon++;
                if (slotAt[i] > 0) swap++; if (m) { long p = EngineRead.Ptr(m.material); if (p != 0) bytes = *(long*)(*(long*)(p + 0xE0) + 0xC0); if (m.material.GetFloat("_Alpha") == 0f) zero++; } gaps.Add(f.specialAnimDuration + "/" + f.specialTimeOffset + "/" + f.specialColor1 + "/" + f.specialColor2);
            }
            string s = "종류"; for (int i = 0; i < 32; i++) if (n[i] > 0) s += " " + (TrackColorType)i + " " + n[i]; return s + " | 메시 " + mesh + " 아이콘 " + icon + " 번갈아 " + swap + " 투명 " + zero + " 값 바이트 " + bytes + " 서로 다른 조합 " + gaps.Count;
        }
        // 매 프레임 색이 변하는 타일 가운데 지금 어느 카메라에든 보인 것이 얼마나 되는지(엔진의 지난 컬링 결과)
        // 원래 함수로 돌아간 타일의 종류: tilerest why, 끝나면 tilerest whyend
        internal static Dictionary<string, int> Why; private static int whyFrom; internal static int Shapes;
        // 모양(메시)을 다시 만들 타일: 앞의 몇 프레임만 적는다
        private static void ShapeLog()
        {
            var set = FloorMesh.floorMeshesThatNeedUpdate; if (set.Count == 0) return; Shapes--; string s = ""; int n = 0;
            foreach (var m in set) { if (!m) continue; var f = m.GetComponentInParent<scrFloor>(); if (n++ < 5) s += " [" + (f ? f.seqID + " " + f.styleNum + " " + (f.freeroam ? "자유 " : "") + f.name : m.name) + " " + m._angle0.ToString("R") + "," + m._angle1.ToString("R") + "," + m._width.ToString("R") + "," + m._length.ToString("R") + "," + m._curvaturePoints + (m._isSprite ? " 스프라이트" : "") + "]"; }
            Lg.I("[타일 모양] 프레임 " + Time.frameCount + " " + set.Count + "개" + s + " 표 " + FloorMesh.cache.Count);
        }
        private static string SeenNow()
        {
            int all = 0, on = 0, seen = 0, mesh = 0; var kinds = new int[16];
            for (int i = 0; i < count; i++) { int k = *(int*)(addr[i] + off[5]); if (k < 2) continue; var r = list[i]; if (EngineRead.Ptr(r.F) == 0) continue; all++; if (!r.F.gameObject.activeInHierarchy) continue; on++; if (r.Mesh) mesh++; var v = r.F.floorRenderer.renderer; if (v != null && v.enabled && v.isVisible) { seen++; if (k < 16) kinds[k]++; } }
            return "색이 변하는 타일 " + all + " 켜진 것 " + on + " (메시 " + mesh + ") 보이는 것 " + seen + " | 종류별 보이는 것 " + string.Join(" ", kinds);
        }
        internal static string Command(string a)
        {
            if (a == "why") { Why = new Dictionary<string, int>(); whyFrom = Time.frameCount; return "세기 시작"; }
            if (a == "whyend") { var l = new List<KeyValuePair<string, int>>(Why); Why = null; l.Sort((x, y) => y.Value - x.Value); string s = "원래 함수(프레임당)"; foreach (var p in l) s += " | " + p.Key + " " + (p.Value / (float)Math.Max(1, Time.frameCount - whyFrom)).ToString("F1"); return s; }
            if (a == "shapes") { Shapes = 12; return "모양 적기"; }
            if (a == "seen") return SeenNow(); if (a == "kinds") return Kinds(); if (a == "anim") return FloorAnim.Kinds(); if (a.StartsWith("fade")) return TileFade.Command(a.Substring(4).Trim()); if (a.StartsWith("glow")) return TileGlow.Command(a.Substring(4).Trim());
            if (a == "next off") off[10] = off[5]; else if (a == "next on") off[10] = UnsafeUtility.GetFieldOffset(AccessTools.Field(typeof(scrFloor), "holdLength"));   // 다음 타일이 없는 타일 건너뛰기만 끄고 비교
            else if (a == "on") SetEnabled(true); else if (a == "off") SetEnabled(false); else if (a == "verify") { Verify = true; Checks = Wrong = 0; first = ""; } else if (a == "verify off") Verify = false; else if (a == "prefetch on") Prefetch = true; else if (a == "prefetch off") Prefetch = false; else if (a == "swap on") Swapping = true; else if (a == "swap off") { Swapping = false; for (int i = 0; i < count; i++) Let(list[i]); } else if (a == "reset") Calls = LateCalls = Polled = Adopted = most = 0;
            return State() + " | 대조 " + Checks + " 다름 " + Wrong + " (밀린 색이 있던 타일 " + WaitSeen + ", 적용하니 바뀐 것 " + WaitDiff + ", 그 뒤 할 일이 생긴 것 " + WaitBusy + ") " + first;
        }
#endif
    }
}
