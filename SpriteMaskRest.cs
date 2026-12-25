using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    // 아무도 확인하지 않는 마스크 그리기 빼기(2026-12-25).
    //
    // 장식의 "마스크"(SpriteMask)는 색을 그리지 않고 "여기부터 보임/안 보임" 표시(스텐실)만 남긴다. 엔진은 범위에 들어갈 때 한 번, 나올 때 한 번 그린다.
    // 그 표시를 보는 것은 maskInteraction 이 있는 그림뿐이다. 그런 그림이 정렬 범위 안에 없거나 자리가 겹치지 않으면 마스크는 화면에 아무것도 바꾸지 않는다.
    // 측정: 8초마다 본 장면 GPU 시간에서 마스크가 Lost 14%, HELLO 10%, 7777 9%. 곡 전체 이득은 Lost +2.1%, Windflower 0%(GPU 가 안 밀리면 일하지 않는다). Windflower 는 거의 늘 15~17개를 그리는데 확인하는 그림이 0~2개였다.
    //
    // 방법: 카메라 검사 직전에 켜져 있는 마스크마다 확인하는 그림이 있는지 보고, 없으면 자르기 기준(alphaCutoff)에 표시 값을 넣는다. 네이티브(cutdraw.cpp MaskIdle)가 그 값의 그리기를 버린다.
    //   그릴 때 네이티브가 붙어 있지 않으면 그냥 그려질 뿐이고, 어차피 아무도 보지 않는 마스크라 기준이 달라도 화면은 같다.
    //   엔진에서 끄는 것(forceRenderingOff, 시험용 engine)과 이득이 같다(Lost 142초 +5.9 / +6.0%). 엔진에서 끄면 앞뒤 그림의 묶음이 달라질 수 있어 이쪽을 쓴다.
    //   DD 54초의 픽셀 129~131개 차이는 이 기능 탓이 아니었다: 한 번도 켜지 않아도, CutDraw 를 꺼도 멈춘 장면이 두 상태를 오간다(12-25). 그런 장면은 끔 그림 여러 장과 견줘야 한다.
    //   확인하는 그림이 꺼져 있거나 색 알파가 0(Sprites/Default·Tile 은 알파 0 이면 바탕을 그대로 둔다, DXBC 확인)이면 없는 것으로 본다.
    //   범위는 양 끝을 모두 포함해 넉넉히 본다. 자리는 카메라가 정면(직교, 기울지 않음)일 때만 경계 상자로 비교하고 한 픽셀 넘게 떨어져 있어야 안 겹친 것으로 본다.
    // 확인하는 그림의 목록: 장식(SetMaskingType 한 곳에서만 바뀐다), 파티클 장식, 행성(ToggleSamurai 를 켠 적이 있는 것), 프리팹 장식 안의 렌더러. 다 훑기 전에는 아무 마스크도 끄지 않는다.
    internal static class SpriteMaskRest
    {
        internal static bool Enabled, Force, Broken;   // Force: 시험에서 일시정지 중에도, 훑기를 나누지 않고 한 프레임에(찍기 전에 다 끝나 있게). Broken: 시험에서 일부러 필요한 마스크까지 끔(대조가 차이를 잡는지)
        internal static int Resting, RestingMax, Masks, Testers; internal static long Frames, Rested, Looked;
        private sealed class M { internal SpriteMask R; internal float Cut; internal bool Off, Hard, Known, Ranged; internal T By; internal Bounds Box; internal int BoxFrame; internal long From, To; }   // From~To: 정렬 범위(양 끝 포함), Known 이 꺼지면 다시 읽는다
        private sealed class T { internal Renderer R; internal bool Sprite, Clear, On, Checked, Group; internal int Mat; internal Bounds Box; internal int Frame, BoxFrame; internal long Key; }
        private static readonly List<M> masks = new List<M>(); private static readonly List<T> testers = new List<T>(); private static readonly Dictionary<scrVisualDecoration, M> owner = new Dictionary<scrVisualDecoration, M>(FfxReuse.RefEq<scrVisualDecoration>.I);
        // 위 두 목록과 같은 순서의 렌더러와, 네이티브가 골라 준 "지금 켜진 것"의 번호. 하나씩 읽으면 메모리를 기다리느라 658개에 74us 였다
        private static Renderer[] maskAt = new Renderer[64], testerAt = new Renderer[64]; private static int[] maskOn = new int[64], testerOn = new int[64], testerClear = new int[64]; private static int maskLive, tagged;
        private const int Most = 64; private static readonly T[] sorted = new T[Most + 1]; private static int seen, grouped;   // sorted: 앞쪽 seen 개는 정렬 값 순서, 뒤쪽 grouped 개(끝에서부터)는 묶음 안의 것
        private static readonly int[] offsets = { 0, 0x1BC, 0x20, 0x47, 0x1F8, 0x150, 0x140 };   // EngineRead 의 RendererEnabled·GameObjectOf·ActiveInHierarchy·SpriteAlpha·MaterialId 와 같은 자리
        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] private static extern unsafe int sf_renderers_on(long* obj, int n, int* o, int* clear, int* found);
        private static unsafe int Live(Renderer[] at, int n, int[] found, int[] clear = null) { if (n == 0) return 0; fixed (int* o = offsets, f = found, c = clear) return sf_renderers_on((long*)(TileRest.Address(at) + 0x20), n, o, c, f); }   // clear: 알파 0 이면 아무것도 남기지 않는 재질의 번호(0 = 모름)
        private static void Append(ref Renderer[] at, ref int[] on, int n, Renderer r) { if (n > at.Length) { Array.Resize(ref at, n * 2); on = new int[n * 2]; } at[n - 1] = r; }
        private static readonly Dictionary<scrVisualDecoration, int> known = new Dictionary<scrVisualDecoration, int>(FfxReuse.RefEq<scrVisualDecoration>.I);   // 이미 목록에 넣은 것: 1 마스크, 2 확인하는 그림
        private static Harmony harmony; private static bool failed, active, ready; private static int lastFrame = -1, scanAt, playFrames, frame; private static float margin; private static bool flat;

        internal static void SetEnabled(bool on)
        {
            if (on == Enabled) return;
            if (on) { if (failed || !Install()) return; Enabled = true; Camera.onPreCull += PreCull; } else { Enabled = false; Camera.onPreCull -= PreCull; Release(); }
        }
        internal static void Shutdown() { if (Enabled) { Enabled = false; Camera.onPreCull -= PreCull; } Release(); try { harmony?.Unhook("StutterFix.maskrest"); } catch { } harmony = null; }
        private static bool Install()
        {
            if (harmony != null) return true;
            try
            {
                if (!EngineRead.Ok || !EngineRead.SpriteOk || !EngineRead.MoreOk) throw new InvalidOperationException("엔진 값 읽기 안 됨"); ImagePrefetch.LoadSfNativeOnly(); if (!SfNative.RenderersOnReady) throw new InvalidOperationException("네이티브 함수 없음(게임을 다시 켜면 됨)");
                offsets[0] = Unity.Collections.LowLevel.Unsafe.UnsafeUtility.GetFieldOffset(AccessTools.Field(typeof(UnityEngine.Object), "m_CachedPtr")); Layout();
                harmony = new Harmony("StutterFix.maskrest"); var post = new HarmonyMethod(typeof(SpriteMaskRest), nameof(Changed)); var flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                harmony.Hook(typeof(scrVisualDecoration).GetMethod("SetMaskingDepth", flags, null, new[] { typeof(int?), typeof(int?) }, null) ?? throw new MissingMethodException("scrVisualDecoration.SetMaskingDepth"), postfix: new HarmonyMethod(typeof(SpriteMaskRest), nameof(Depth)));   // 범위를 바꾸는 유일한 함수
                harmony.Hook(typeof(scrVisualDecoration).GetMethod("SetMaskingType", flags) ?? throw new MissingMethodException("scrVisualDecoration.SetMaskingType"), postfix: post);
                var again = new HarmonyMethod(typeof(SpriteMaskRest), nameof(Again)); harmony.Hook(typeof(scrParticleDecoration).GetMethod("SetMaskingType", flags) ?? throw new MissingMethodException("scrParticleDecoration.SetMaskingType"), postfix: again);
                harmony.Hook(typeof(PlanetRenderer).GetMethod("ToggleSamurai", flags) ?? throw new MissingMethodException("PlanetRenderer.ToggleSamurai"), postfix: new HarmonyMethod(typeof(SpriteMaskRest), nameof(Samurai)));
                foreach (var p in UnityEngine.Object.FindObjectsByType<PlanetRenderer>(FindObjectsInactive.Include, FindObjectsSortMode.None)) if (p.samuraiMode) samurai.Add(p);   // 모드를 켤 때 한 번만: 무거운 맵에서 80~95ms 걸리는 호출이라 곡 시작에 부르지 않는다
                return true;
            }
            catch (Exception e) { failed = true; try { harmony?.Unhook("StutterFix.maskrest"); } catch { } harmony = null; Lg.I("[쉬는 마스크] 사용 안 함: " + e.Message); return false; }
        }
        // 게임 함수 안에서 불리므로 예외를 밖으로 내보내지 않는다
        private static void Changed(scrVisualDecoration __instance) { if (!active) return; try { Take(__instance); } catch (Exception e) { Fail(e); } }
        private static void Depth(scrVisualDecoration __instance) { if (active && owner.TryGetValue(__instance, out M m)) m.Known = false; }
        // 배열 자료가 0x20 부터인지, m_CachedPtr 자리가 맞는지 실제 객체로 확인
        private static unsafe void Layout() { var go = new GameObject("StutterFix.마스크확인"); try { var r = go.AddComponent<SpriteRenderer>(); var a = new Renderer[] { null, r }; long at = *(long*)(TileRest.Address(a) + 0x28); if (at != TileRest.Address(r) || *(long*)(at + offsets[0]) != EngineRead.Ptr(r)) throw new InvalidOperationException("객체 배치가 다름"); a[0] = r; var f = new int[2]; bool on = Live(a, 2, f) == 2; r.enabled = false; bool off = Live(a, 2, f) == 0; r.enabled = true; go.SetActive(false); if (!on || !off || Live(a, 2, f) != 0) throw new InvalidOperationException("켜짐 판정이 다름"); } finally { UnityEngine.Object.DestroyImmediate(go); } }
        private static void Fail(Exception e) { Lg.I("[쉬는 마스크] 오류로 끔: " + e); failed = true; SetEnabled(false); }
        // 마스크를 확인하는 행성은 이 함수가 켜 준 것뿐이다(게임 코드에서 maskInteraction 을 쓰는 곳 전부 확인)
        private static readonly List<PlanetRenderer> samurai = new List<PlanetRenderer>();
        private static void Samurai(PlanetRenderer __instance, bool enabled) { if (!enabled || !__instance) return; for (int i = samurai.Count - 1; i >= 0; i--) if (!samurai[i]) samurai.RemoveAt(i); else if (ReferenceEquals(samurai[i], __instance)) { Again(); return; } samurai.Add(__instance); Again(); }
        private static void Again() { if (active) Restart(); }   // 드문 변화: 다시 훑는다. 훑는 동안은 모두 그린다
        private static void Restart() { ShowAll(); Array.Clear(maskAt, 0, masks.Count); Array.Clear(testerAt, 0, testers.Count); Array.Clear(sorted, 0, sorted.Length); masks.Clear(); testers.Clear(); owner.Clear(); known.Clear(); maskLive = 0; scanAt = 0; ready = false; Masks = Testers = 0; }
        private static void Release() { Restart(); active = false; playFrames = 0; }
        private static void ShowAll() { for (int i = 0; i < masks.Count; i++) if (masks[i].Off) { masks[i].Off = false; if (masks[i].R) Put(masks[i], false); } Resting = tagged = 0; }
        private static readonly float tag = BitConverter.ToSingle(BitConverter.GetBytes(0x3F7F1235), 0);   // cutdraw.cpp 의 kMaskIdle 과 같은 값
        internal static bool Steady;   // 시험: GPU 가 밀리지 않아도 배포와 같은 길로 살핀다(살피는 값을 재려고)
        internal static bool Dry;   // 시험: 훑기만 하고 끄지 않음(훑는 값만 재려고)
        internal static bool ByEngine;   // 시험: 엔진에서 끄기(묶음이 달라져 픽셀이 조금 바뀔 수 있다)
        private static void Put(M m, bool off) { if (off ? ByEngine : m.Hard) { m.Hard = off; m.R.forceRenderingOff = off; } else m.R.alphaCutoff = off ? tag : m.Cut; }

        private static void Take(scrVisualDecoration d)
        {
            if (!d) return; known.TryGetValue(d, out int k); int k0 = k;
            if ((k & 1) == 0 && d.isMask() && d.spriteMask && !d.spriteMask.forceRenderingOff) { k |= 1; Same(d.spriteMask); if (!Grouped(d.spriteMask)) { var m = new M { R = d.spriteMask, Cut = d.spriteMask.alphaCutoff, BoxFrame = -1 }; masks.Add(m); owner[d] = m; Append(ref maskAt, ref maskOn, masks.Count, m.R); } Masks = masks.Count; }
            if ((k & 2) == 0 && d.spriteRenderer && d.spriteRenderer.maskInteraction != SpriteMaskInteraction.None) { k |= 2; Tester(d.spriteRenderer); }
            if (k != k0) known[d] = k;
        }
        private static void Tester(Renderer r) { for (int i = 0; i < testers.Count && testers.Count < 64; i++) if (ReferenceEquals(testers[i].R, r)) return; Same(r); testers.Add(new T { R = r, Sprite = r is SpriteRenderer, Mat = int.MinValue, Group = Grouped(r), BoxFrame = -1 }); Append(ref testerAt, ref testerOn, testers.Count, r); if (testerClear.Length < testerOn.Length) Array.Resize(ref testerClear, testerOn.Length); testerClear[testers.Count - 1] = 0; Testers = testers.Count; }
        private static bool Grouped(Renderer r) { return r.GetComponentInParent<UnityEngine.Rendering.SortingGroup>(true) != null; }   // 묶음 안에서는 정렬 값의 뜻이 다르다: 그림은 늘 범위 안으로 보고, 마스크는 손대지 않는다
        private static void Same(Renderer r) { if (EngineRead.RendererEnabled(EngineRead.Ptr(r)) != r.enabled) throw new InvalidOperationException("켜짐 값이 엔진 값과 다름"); }
        private static bool Interacts(Renderer r) { return r is SpriteRenderer s ? s.maskInteraction != SpriteMaskInteraction.None : r is ParticleSystemRenderer p && p.maskInteraction != SpriteMaskInteraction.None; }
        private static bool Scan()
        {
            var mgr = scrDecorationManager.instance; var all = mgr ? mgr.allDecorations : null; if (all == null) return false;
            for (int left = Force ? int.MaxValue : 1500; scanAt < all.Count && left > 0; scanAt++, left--)
            {
                var d = all[scanAt]; if (!d) continue; if (d is scrVisualDecoration v) { Take(v); continue; } if (d is scrTextDecoration) continue;
                foreach (var r in d.GetComponentsInChildren<Renderer>(true)) if (Interacts(r)) Tester(r); left -= 20;
            }
            if (scanAt < all.Count) return false;
            foreach (var p in samurai) if (p) foreach (var r in p.GetComponentsInChildren<Renderer>(true)) if (Interacts(r)) Tester(r);
            return true;
        }

        private static void PreCull(Camera c)
        {
            int fc = Time.frameCount; if (fc == lastFrame) return; lastFrame = fc;
            try { Frame(fc); } catch (Exception e) { Fail(e); }
        }
        private static void Frame(int fc)
        {
            var ctl = scrController.instance; if (!Hitch.Playing && !Force || !ctl) { if (active) Release(); playFrames = 0; return; }
            if (!active) { if (++playFrames < 4 && !Force) return; active = true; scanAt = 0; ready = false; }
            if (!ready) { if (!Force && !Steady && !CutDraw.Busy) return; if (!Scan()) return; ready = true; }   // GPU 가 한 번도 밀리지 않는 곡은 훑지도 않는다
            // 버리는 일은 GPU 가 밀릴 때만 네이티브가 한다. 아닐 때 훑으면 메인 스레드만 쓴다(12-25 측정: WF 102초 -9%, PLUM 360초 -8%)
            if (masks.Count == 0) return; if (!Force && !Steady && !CutDraw.Busy) { if (tagged > 0) ShowAll(); return; }
            Judge(fc);
        }
        // 켜져 있는 이 그림이 화면에 무언가 남길 수 있는가(모르면 그렇다)
        private static bool On(T t, int at)
        {
            long p = EngineRead.Ptr(t.R); if (p == 0) return false;
            if (t.Sprite && EngineRead.SpriteAlpha(p) == 0f)
            {
                int m = EngineRead.MaterialId(p); if (m != 0) { if (m != t.Mat) { t.Mat = m; var s = t.R.sharedMaterial; string n = s ? s.shader.name : ""; t.Clear = n == "Sprites/Default" || n == "Sprites/Tile"; } if (t.Clear) { testerClear[at] = m; return false; } }
            }
            if (!t.Checked) { t.Checked = true; if (EngineRead.SortLayerRaw(p) != Layer(t.R.sortingLayerID) || EngineRead.SortOrder(p) != t.R.sortingOrder) throw new InvalidOperationException("정렬 값이 엔진 값과 다름"); }
            t.Key = Key(EngineRead.SortLayerRaw(p), EngineRead.SortOrder(p)); return true;
        }
        private static long Key(int layer, int order) { return ((long)layer << 32) + order; }   // 층이 먼저, 그다음 순서(음수도 그대로 견줄 수 있다)
        private static void Range(M m) { var r = m.R; m.Ranged = r.isCustomRangeActive; m.From = m.Ranged ? Key(Layer(r.backSortingLayerID), r.backSortingOrder) : long.MinValue; m.To = m.Ranged ? Key(Layer(r.frontSortingLayerID), r.frontSortingOrder) : long.MaxValue; m.Known = true; }
        private static bool Overlaps(M m, T t)
        {
            if (!t.Sprite || !flat) return true; if (m.BoxFrame != frame) { m.Box = m.R.bounds; m.BoxFrame = frame; } if (t.BoxFrame != frame) { Looked++; t.Box = t.R.bounds; t.BoxFrame = frame; }
            Vector3 a = m.Box.center - t.Box.center, e = m.Box.extents + t.Box.extents; return !(Math.Abs(a.x) > e.x + margin || Math.Abs(a.y) > e.y + margin);
        }
        // 이 마스크를 확인하는 그림이 있는가. 정렬 순서로 늘어놓은 것에서 범위의 처음을 이분 탐색으로 찾는다
        private static bool Wanted(M m, ref int look)
        {
            var b = m.By; if (b != null && b.Frame == frame && b.On && (b.Group || b.Key >= m.From && b.Key <= m.To) && Overlaps(m, b)) return true;
            int lo = 0, hi = seen; while (lo < hi) { int mid = (lo + hi) >> 1; if (sorted[mid].Key < m.From) lo = mid + 1; else hi = mid; }
            for (; lo < seen && sorted[lo].Key <= m.To; lo++) { if (++look > 600) return true; if (Overlaps(m, sorted[lo])) { m.By = sorted[lo]; return true; } }
            for (int i = 0; i < grouped; i++) { if (++look > 600) return true; if (Overlaps(m, sorted[Most - i])) { m.By = sorted[Most - i]; return true; } }
            return false;
        }
        private static bool Flat(Camera c) { if (!c.orthographic) return false; var q = c.transform.rotation; return Math.Abs(q.x) < 1e-6f && Math.Abs(q.y) < 1e-6f; }   // 정면을 보는 직교 카메라: 월드에서 안 겹치면 화면에서도 안 겹친다
        private static void Judge(int fc)
        {
            frame = fc; Frames++;
#if AUTOTEST
            Lap(-1);
#endif
            int n = maskLive = Live(maskAt, masks.Count, maskOn);
#if AUTOTEST
            Lap(0);
#endif
            if (n == 0) { Resting = 0; return; }
            int c = Live(testerAt, testers.Count, testerOn, testerClear); bool many = false; seen = grouped = 0;
#if AUTOTEST
            Lap(1);
#endif
            for (int i = 0; i < c; i++)
            {
                int at = testerOn[i]; var t = testers[at]; t.Frame = fc; if (!(t.On = On(t, at))) continue; if (seen + grouped >= Most) { many = true; break; }   // 확인하는 그림이 많은 프레임: 따지는 값이 더 든다
                if (t.Group) { sorted[Most - grouped++] = t; continue; }
                int j = seen++; for (; j > 0 && sorted[j - 1].Key > t.Key; j--) sorted[j] = sorted[j - 1]; sorted[j] = t;
            }
#if AUTOTEST
            Lap(2);
#endif
            bool any = !many && seen + grouped > 0; int look = 0, resting = 0;
            if (any) { var sc = scrCamera.instance; var cam = sc ? sc.camobj : null; flat = cam && Flat(cam) && (!sc.BGcam || Flat(sc.BGcam)) && (!sc.Bgcamstatic || Flat(sc.Bgcamstatic)); margin = flat ? cam.orthographicSize * 2f / Math.Max(1, cam.pixelHeight) * 1.5f : 0; }
            // 스스로 확인: 한 프레임에 하나씩, 기억한 범위가 지금 값과 같은가(다른 모드가 직접 바꿨으면 이 기능을 끈다)
            var one = masks[maskOn[fc % n]]; if (one.Known) { long from = one.From, to = one.To; Range(one); if (one.From != from || one.To != to) throw new InvalidOperationException("마스크 범위가 모르는 사이에 바뀜"); }
            for (int i = 0; i < n; i++)
            {
                var m = masks[maskOn[i]]; bool need = many; if (any) { if (!m.Known) Range(m); need = Wanted(m, ref look); }
                bool off = (!need || Broken) && !Dry; if (off) resting++; if (off != m.Off) { m.Off = off; tagged += off ? 1 : -1; Put(m, off); }
            }
            Resting = resting; Rested += resting; if (resting > RestingMax) RestingMax = resting;
#if AUTOTEST
            Lap(3);
#endif
        }
#if AUTOTEST
        private static readonly long[] laps = new long[5]; private static long lapAt, lapFrames;
        private static void Lap(int k) { long t = System.Diagnostics.Stopwatch.GetTimestamp(); if (k >= 0) laps[k] += t - lapAt; else lapFrames++; lapAt = t; }
        private static string Cost() { string o = " | 살핀 값 us: "; string[] n = { "켜진 마스크 고르기", "켜진 그림 고르기", "그림 살피기", "견주고 적용" }; for (int i = 0; i < 4; i++) { o += n[i] + " " + (laps[i] * 1e6 / System.Diagnostics.Stopwatch.Frequency / Math.Max(1, lapFrames)).ToString("0.0") + " "; laps[i] = 0; } lapFrames = 0; return o + "(켜진 마스크 " + maskLive + ", 켜진 그림 " + (seen + grouped) + ")"; }
#endif
        private static readonly Dictionary<int, int> layers = new Dictionary<int, int>();
        private static int Layer(int id) { if (!layers.TryGetValue(id, out int v)) layers[id] = v = SortingLayer.GetLayerValueFromID(id); return v; }
        internal static string State() { return "켬 " + Enabled + (failed ? "(실패)" : "") + ", 마스크 " + Masks + ", 확인하는 그림 " + Testers + ", 지금 쉼 " + Resting + "(최대 " + RestingMax + "), 프레임 " + Frames + " 평균 " + (Frames > 0 ? Rested / (double)Frames : 0).ToString("0.0") + "개 쉼, 자리 비교 " + Looked + ", 밀린 비율 " + CutDraw.Behind.ToString("0.00"); }
#if DEV || AUTOTEST
        // 시험: 지금 쉬는 마스크를 모두 켜거나(한 프레임 비교용) 다시 맡긴다
        internal static string Command(string a) { if (a == "force" || a == "unforce") Force = a == "force"; if (a == "steady" || a == "unsteady") Steady = a == "steady"; if (a == "dry" || a == "undry") Dry = a == "dry"; if (a == "break" || a == "unbreak") Broken = a == "break"; if (a == "engine" || a == "native") { ShowAll(); ByEngine = a == "engine"; } if (a == "on" || a == "off") SetEnabled(a == "on"); 
#if AUTOTEST
            if (a == "cost") return State() + Cost();
#endif
            return State() + (a == "audit" ? Audit() : ""); }
        // 시험: 화면에 있는 것을 모두 뒤져 목록에서 빠진 "확인하는 그림"이 있는지 본다
        private static string Audit()
        {
            var have = new HashSet<Renderer>(); foreach (var t in testers) have.Add(t.R); int all = 0, lost = 0; string names = "";
            foreach (var r in UnityEngine.Object.FindObjectsByType<Renderer>(FindObjectsInactive.Include, FindObjectsSortMode.None)) { if (!Interacts(r)) continue; all++; if (have.Contains(r)) continue; if (++lost <= 6) names += " / " + r.name + "(" + r.GetType().Name + ", 부모 " + (r.transform.parent ? r.transform.parent.name : "-") + ", 켜짐 " + (r.enabled && r.gameObject.activeInHierarchy) + ")"; }
            return " | 전수 확인: 확인하는 그림 " + all + ", 목록에 없음 " + lost + names;
        }
#endif
    }
}
