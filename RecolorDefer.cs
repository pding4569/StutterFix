using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using DG.Tweening;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    // 화면 밖(TileCull 이 렌더러를 꺼 둔) 타일의 색 바꾸기 엔진 호출을 타일이 다시 켜질 때까지 미룬다. 기본 꺼짐.
    //
    // 원래 코드(ffxRecolorFloorPlus.StartEffect, 타일마다): styleNum 대입, UpdateAngle(false), (스타일이 있으면) SetTrackStyle,
    // 움직임 정리(Kill(true)), ColorFloor. 실측(HELLO): 타일 하나 6.5us 중 SetTrackStyle 3.2 / ColorFloor 1.5 / UpdateAngle 1.1us,
    // 한 효과가 타일 4,800개(대부분 화면 밖)를 칠해 한 번에 7~10ms 였다. 화면 밖 타일은 그리지 않으므로 엔진 쪽 값(재질 값, 메시 각도,
    // 색 애니메이션)은 그 타일이 다시 켜질 때(TileCull.Uncull, 움직여 관리에서 뺄 때, 전부 켤 때) 하나로 모아 적용해도 같다.
    //
    // 미루지 않는 것: 지금 화면 안(렌더러 켜짐)인 타일, 자유 이동 영역 타일, 무지개 색, 모양 렌더러가 아닌 타일 -> 원래 호출 그대로.
    // 미루는 호출은 관리 값(styleNum, special* 필드, specialTimeOffset)을 원래와 똑같이 즉시 쓰고, 엔진 쪽만 기록한다.
    //   UpdateAngle: 있었는지만 (각도는 곡 중 안 바뀜). SetTrackStyle: 마지막 인자 하나 (모든 재질 값을 덮어쓰므로).
    //   색: 순서대로 목록. 마지막 하나는 지난 시간이 길이보다 짧으면 같은 애니메이션을 만들어 그 시간만큼 앞으로 보낸다(Goto).
    //   앞의 것은 원래도 다음 효과의 Kill(true)로 끝값이 되므로 끝값만 적용한다.
    // 어느 한 호출이라도 미룰 수 없으면 그 타일의 밀린 것을 먼저 적용하고 원래대로 부른다(순서 유지).
    internal static partial class RecolorDefer
    {
        internal static bool Enabled;
        internal static bool Installed;
        internal static bool InMeshUpdate;   // AfterStep 의 메시 갱신 중 (TileCull 이 화면 밖 타일을 켜지 않게)
        internal static long Deferred, FlushedFloors, Fallbacks, Skipped, Drained;
        internal static double FlushMs, FlushWorstMs;
        internal static int Count { get { return pending.Count; } }
        internal static bool Waiting(scrFloor f) { return pending.Count > 0 && pending.ContainsKey(f); }

        private struct ColorReq { public TrackColorType Type; public Color C1, C2; public int Start; public float Dur; public Ease Ease; public float Time; }
        private sealed class Pending
        {
            public bool Angle, Style, Initial;
            public TrackStyle StyleVal;
            public Color? Shadow;
            public readonly List<ColorReq> Colors = new List<ColorReq>(2);
        }
        private sealed class RefEq : IEqualityComparer<scrFloor>
        {
            public bool Equals(scrFloor a, scrFloor b) { return ReferenceEquals(a, b); }
            public int GetHashCode(scrFloor o) { return RuntimeHelpers.GetHashCode(o); }
        }
        private static readonly Dictionary<scrFloor, Pending> pending = new Dictionary<scrFloor, Pending>(new RefEq());
        private static readonly Stack<Pending> pool = new Stack<Pending>();
        private static int depth;
        private static bool bypass, flushedThisStep;
        // 미뤄 둔 것을 오래 쌓아 두면 효과가 많은 타일을 한꺼번에 움직여(타일 이동 효과가 움직이는 타일을 관리에서 빼며 밀린 것을 적용) 그 프레임이 무거워진다.
        // 그래서 프레임마다 DrainMs 만큼은 먼저 들어온 순서대로 적용해 쌓인 양을 줄인다(적용은 언제 해도 원래 호출을 늦춘 것과 같다).
        internal static float DrainMs = 0.6f;
        private static readonly List<scrFloor> order = new List<scrFloor>();
        private static int drainAt;

        internal static void Install(Harmony h)
        {
            try
            {
                System.Reflection.MethodInfo se = null;
                foreach (var m in typeof(ffxRecolorFloorPlus).GetMethods(AccessTools.all))
                    if (m.Name == "StartEffect" && m.DeclaringType == typeof(ffxRecolorFloorPlus) && !m.IsAbstract) se = m;
                if (se == null) { Lg.I("[색 바꾸기 미루기] StartEffect 없음"); return; }
                var ua = AccessTools.Method(typeof(scrFloor), "UpdateAngle", new[] { typeof(bool) });
                var st = AccessTools.Method(typeof(scrFloor), "SetTrackStyle", new[] { typeof(TrackStyle), typeof(bool), typeof(Color?) });
                var cf = AccessTools.Method(typeof(scrFloor), "ColorFloor", new[] { typeof(TrackColorType), typeof(Color), typeof(Color), typeof(float), typeof(TrackColorPulse), typeof(float), typeof(int), typeof(float), typeof(Ease) });
                if (ua == null || st == null || cf == null) { Lg.I("[색 바꾸기 미루기] 대상 함수 없음 (UpdateAngle " + (ua != null) + ", SetTrackStyle " + (st != null) + ", ColorFloor " + (cf != null) + ")"); return; }
                h.Hook(se, prefix: new HarmonyMethod(typeof(RecolorDefer), nameof(EnterPrefix)), finalizer: new HarmonyMethod(typeof(RecolorDefer), nameof(ExitFinalizer)));
                h.Hook(ua, prefix: new HarmonyMethod(typeof(RecolorDefer), nameof(UpdateAnglePrefix)));
                h.Hook(st, prefix: new HarmonyMethod(typeof(RecolorDefer), nameof(SetTrackStylePrefix)));
                h.Hook(cf, prefix: new HarmonyMethod(typeof(RecolorDefer), nameof(ColorFloorPrefix)));
                // 미룰 수 없는 색(무지개)으로 바꾸는 효과: 원래는 타일마다 ColorFloor 앞에서 지난 움직임을 Kill(true) 한다(StartEffect 안 람다).
                // 밀린 색을 ColorFloor 에서야 적용하면 그 취소를 지나쳐 지난 색 애니메이션이 살아 남으므로, 그 취소 바로 앞에서 적용한다.
                foreach (var nt in typeof(ffxRecolorFloorPlus).GetNestedTypes(AccessTools.all))
                {
                    var tf = AccessTools.Field(nt, "target");
                    var b0 = AccessTools.Method(nt, "<StartEffect>b__0");
                    if (tf == null || b0 == null || tf.FieldType != typeof(scrFloor)) continue;
                    killTarget = tf;
                    h.Hook(b0, prefix: new HarmonyMethod(typeof(RecolorDefer), nameof(KillPrefix)));
                }
                // 타일 색을 읽어 다른 값(발광 투명도 등)에 남기는 함수: 밀린 것을 먼저 (scrPlanet.MoveToNextFloor·LightUp·OnBeat 가 부름)
                var consumer = new HarmonyMethod(typeof(RecolorDefer), nameof(ConsumerPrefix));
                foreach (var m in typeof(scrFloor).GetMethods(AccessTools.all))
                    if ((m.Name == "SetToRandomColor" || m.Name == "TweenColor") && m.DeclaringType == typeof(scrFloor) && !m.IsAbstract) h.Hook(m, prefix: consumer);
                InstallFast(ua, st, cf);
                Installed = true;
            }
            catch (Exception ex) { Lg.I("[색 바꾸기 미루기] 설치 실패: " + ex.Message); }
        }

        private static readonly AccessTools.FieldRef<ffxRecolorFloorPlus, bool> usedTypeRef = AccessTools.FieldRefAccess<ffxRecolorFloorPlus, bool>("usedColorType");
        private static readonly AccessTools.FieldRef<ffxRecolorFloorPlus, TrackColorType> typeRef = AccessTools.FieldRefAccess<ffxRecolorFloorPlus, TrackColorType>("colorType");
        private static System.Reflection.FieldInfo killTarget;
        private static readonly bool[] unsStack = new bool[16];
        private static bool unsupportedNow;   // 지금 효과가 미룰 수 없는 색을 칠함
        private static bool Supported(TrackColorType t)
        {
            return t == TrackColorType.Single || t == TrackColorType.Stripes || t == TrackColorType.Glow
                || t == TrackColorType.Blink || t == TrackColorType.Switch || t == TrackColorType.Volume;
        }
        public static void EnterPrefix(ffxRecolorFloorPlus __instance)
        {
            if (depth < unsStack.Length) unsStack[depth] = unsupportedNow;
#if DEV || AUTOTEST
            if (depth == 0) fx0 = TightLate.FxBegin(2);
#endif
            depth++; ctx = null;
            unsupportedNow = __instance != null && usedTypeRef(__instance) && !Supported(typeRef(__instance));
        }
#if DEV || AUTOTEST
        private static long fx0;
#endif
        public static void ExitFinalizer()
        {
#if DEV || AUTOTEST
            if (depth == 1) TightLate.FxEnd(2, fx0);
#endif
            if (depth > 0) depth--; ctx = null;
            unsupportedNow = depth > 0 && depth < unsStack.Length && unsStack[depth];   // 들어오기 전 값 (맨 바깥이면 false)
        }
        // 효과 안 타일별 Kill(true) 람다 앞
        public static void KillPrefix(object __instance)
        {
            if (!unsupportedNow || pending.Count == 0 || bypass) return;
            FlushIf(killTarget.GetValue(__instance) as scrFloor);
        }
        internal static void BeforeKill(scrFloor f) { if (!unsupportedNow || pending.Count == 0 || bypass) return; FlushIf(f); }
        public static void ConsumerPrefix(scrFloor __instance) { if (!bypass && pending.Count > 0) FlushIf(__instance); }

        private static bool CanDefer(scrFloor f)
        {
            return Enabled && Installed && depth > 0 && !bypass && !ReferenceEquals(f, null) && f.freeroamArea == null && !f.freeroamGenerated
                && f.floorRenderer is FloorMeshRenderer && TileCull.IsCulled(f);
        }

        private static Pending Get(scrFloor f)
        {
            Pending p;
            if (pending.TryGetValue(f, out p)) return p;
            p = pool.Count > 0 ? pool.Pop() : new Pending();
            pending[f] = p;
            order.Add(f);
            return p;
        }

        // ── 가로채기 ──
        public static bool UpdateAnglePrefix(scrFloor __instance, bool rotate)
        {
            if (bypass) return true;
            if (rotate || unsupportedNow || !CanDefer(__instance)) { FlushIf(__instance); return true; }
            Get(__instance).Angle = true;
            Skipped++;
            return false;
        }

        public static bool SetTrackStylePrefix(scrFloor __instance, TrackStyle style, bool initial, Color? customShadowColor)
        {
            if (bypass) return true;
            if (initial || unsupportedNow || !CanDefer(__instance)) { FlushIf(__instance); return true; }
            var p = Get(__instance);
            p.Style = true; p.StyleVal = style; p.Initial = initial; p.Shadow = customShadowColor;
            Skipped++;
            return false;
        }

        public static bool ColorFloorPrefix(scrFloor __instance, TrackColorType colorType, Color color1, Color color2, float animDuration, TrackColorPulse pulseType, float pulseLength, int startOfColorChange, float duration, Ease ease)
        {
            if (bypass) return true;
            bool supported = Supported(colorType);
            if (!supported || !CanDefer(__instance)) { FlushIf(__instance); if (depth > 0 && Enabled) Fallbacks++; return true; }
            Paint(__instance, null, colorType, color1, color2, animDuration, pulseType, pulseLength, startOfColorChange, duration, ease, Time.time);
            return false;
        }
        private static void Paint(scrFloor f, Pending p, TrackColorType colorType, Color color1, Color color2, float animDuration, TrackColorPulse pulseType, float pulseLength, int startOfColorChange, float duration, Ease ease, float now)
        {
            if (colorType == TrackColorType.Volume) LowEnd.ColorFloorPrefix(colorType);
            // 원래 ColorFloor 의 관리 값 쓰기 (엔진 호출 앞부분)
            f.specialColorType = colorType;
            f.specialColorTypeStart = startOfColorChange;
            f.specialColor1 = color1;
            f.specialColor2 = color2;
            f.specialAnimDuration = animDuration;
            f.specialColorPulse = pulseType;
            f.specialPulseLength = pulseLength;
            if ((colorType == TrackColorType.Single || colorType == TrackColorType.Stripes) && startOfColorChange == -1)
            { Skipped++; return; }   // 원래도 여기서 돌아간다 (펄스 계산 앞)
            (p ?? Get(f)).Colors.Add(new ColorReq { Type = colorType, C1 = color1, C2 = color2, Start = startOfColorChange, Dur = duration, Ease = ease, Time = now });
            switch (pulseType)
            {
                case TrackColorPulse.None:
                    f.specialTimeOffset = 0f;
                    break;
                case TrackColorPulse.Forward:
                    f.specialTimeOffset = (1f - 1f / pulseLength * ((float)f.seqID % pulseLength)) * animDuration;
                    break;
                case TrackColorPulse.Backward:
                    f.specialTimeOffset = 1f / pulseLength * ((float)f.seqID % pulseLength) * animDuration;
                    break;
            }
            Deferred++;
        }

        // ── 적용 ──
        private static void FlushIf(scrFloor f)
        {
            if (pending.Count == 0 || ReferenceEquals(f, null)) return;
            Pending p;
            if (!pending.TryGetValue(f, out p)) return;
            Apply(f, p);
        }

        // TileCull.Uncull 에서: 렌더러를 켜기 직전
        internal static void FlushFloor(scrFloor f)
        {
            if (pending.Count == 0) return;
            FlushIf(f);
        }

        internal static void FlushAll()
        {
            if (pending.Count == 0) return;
            var list = new List<KeyValuePair<scrFloor, Pending>>(pending);
            foreach (var kv in list) Apply(kv.Key, kv.Value);
            if (pending.Count == 0) { order.Clear(); drainAt = 0; }
        }

        // 적용하지 않고 버린다: 타일 값·재질을 곧 전부 다시 쓰는 것이 확실할 때만 (TileCull.PauseHook, 편집으로 나가기)
        internal static long Dropped;
        internal static void DropAll()
        {
            foreach (var p in pending.Values) { p.Angle = p.Style = p.Initial = false; p.Shadow = null; p.Colors.Clear(); pool.Push(p); }
            Dropped += pending.Count;
            pending.Clear(); order.Clear(); drainAt = 0;
        }

        // PlayerLoop 의 TileCull 단계가 끝난 뒤: 방금 적용한 타일 메시를 그리기 전에 만든다
        // busy: 이 프레임은 타일을 켜느라 이미 무거웠다 -> 쌓인 것 줄이기는 쉰다. painted: 방금 화면 안 타일도 칠했다(메시 갱신 필요).
        internal static void AfterStep(bool busy = false, bool painted = false)
        {
            if (painted) flushedThisStep = true;
            if (!busy && pending.Count > 0 && DrainMs > 0f) Drain();
            if (pending.Count == 0 && order.Count > 0) { order.Clear(); drainAt = 0; }
            if (!flushedThisStep) return;
            flushedThisStep = false;
            InMeshUpdate = true;
            try { FloorMesh.UpdateAllRequired(); } catch (Exception ex) { Lg.I("[색 바꾸기 미루기] 메시 갱신 실패: " + ex.Message); }
            finally { InMeshUpdate = false; }
        }

        private static void Drain()
        {
            long t0 = Stopwatch.GetTimestamp();
            long limit = (long)(DrainMs / 1000.0 * Stopwatch.Frequency);
            while (drainAt < order.Count && Stopwatch.GetTimestamp() - t0 < limit)
            {
                var f = order[drainAt++];
                Pending p;
                if (!ReferenceEquals(f, null) && pending.TryGetValue(f, out p)) { Apply(f, p); Drained++; }
            }
            if (drainAt >= order.Count) { order.Clear(); drainAt = 0; }
            else if (drainAt > 8192) { order.RemoveRange(0, drainAt); drainAt = 0; }
        }

        private static void Apply(scrFloor f, Pending p)
        {
            long t0 = Stopwatch.GetTimestamp();
            pending.Remove(f);
            bool prev = bypass;
            bypass = true;
            try
            {
                if (!ReferenceEquals(f, null) && f)
                {
                    if (p.Angle) f.UpdateAngle(false);
                    if (p.Style) f.SetTrackStyle(p.StyleVal, p.Initial, p.Shadow);
                    int n = p.Colors.Count;
                    for (int i = 0; i < n; i++) ApplyColor(f, p.Colors[i], i == n - 1);
                    flushedThisStep = true;
                }
            }
            catch (Exception ex) { Lg.I("[색 바꾸기 미루기] 적용 오류: " + ex.Message); }
            finally
            {
                bypass = prev;
                p.Angle = p.Style = p.Initial = false; p.Shadow = null; p.Colors.Clear();
                pool.Push(p);
                FlushedFloors++;
                double ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                FlushMs += ms; if (ms > FlushWorstMs) FlushWorstMs = ms;
            }
        }

        private static void ApplyColor(scrFloor f, ColorReq r, bool last)
        {
            switch (r.Type)
            {
                case TrackColorType.Single: Tween(f, r.C1, r, last); break;
                case TrackColorType.Stripes:
                    {
                        bool flag = (r.Start - f.seqID) % 2 == 0;   // 자유 이동 영역 타일은 미루지 않았다
                        Tween(f, flag ? r.C1 : r.C2, r, last);
                        break;
                    }
                default:   // Glow, Blink, Switch, Volume
                    f.SetColor(Color.white);
                    f.floorRenderer.color = r.C1;
                    break;
            }
        }

        // 원래: TweenColor(색, 길이, 이징). 같은 DOTween 을 만들어(끝값 계산이 시작값 + 변화량 x 1 이라 SetColor(끝값)과 마지막 비트가 다를 수 있다)
        // 앞의 것은 다음 효과의 Kill(true)처럼 끝내고, 마지막은 지난 시간이 길이를 넘었으면 끝내고 아니면 그 시간만큼 앞으로 보낸다.
        private static void Tween(scrFloor f, Color color, ColorReq r, bool last)
        {
            var t = f.TweenColor(color, r.Dur, r.Ease);
            if (t == null) return;
            float elapsed = Time.time - r.Time;
            if (!last || !(r.Dur > 0f) || elapsed >= r.Dur) t.Kill(true);
            else if (elapsed > 0f && !FloorAnim.Seek(t, elapsed)) t.Goto(elapsed, true);
        }

        internal static void Shutdown() { Enabled = false; FlushAll(); order.Clear(); drainAt = 0; depth = 0; unsupportedNow = false; }
        internal static string State
        {
            get
            {
                return "enabled=" + Enabled + " installed=" + Installed + " pending=" + pending.Count + " deferred=" + Deferred + " skippedCalls=" + Skipped
                    + " flushedFloors=" + FlushedFloors + " flushMs=" + FlushMs.ToString("F1") + " flushWorstMs=" + FlushWorstMs.ToString("F2") + " fallbacks=" + Fallbacks + " drained=" + Drained;
            }
        }
    }
}
