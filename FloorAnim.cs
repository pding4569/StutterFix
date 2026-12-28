using System;
using System.Collections.Generic;
using System.Reflection;
using DG.Tweening;
using DG.Tweening.Core;
using DG.Tweening.Plugins.Options;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    // 타일 이동 애니메이션 직접 처리: 길이 있는 타일 이동 효과(ffxMoveFloorPlus, MoveTrack)의 애니메이션을 DOTween 대신 모드가 돌린다.
    //
    // 측정 (Lost Requiem 531.8초, 효과 하나 53ms, 타일 수천 개·트윈 2만 개): DOTween 16.8ms(끝내기 9.3, 크기 4.2, 만들기 2.8) + 불투명도 5.4
    // + transform 읽기 4.0 + 나머지 26.8 (타일마다 클로저·델리게이트, 사전 두 번 찾기 등). 장식(DecoAnim)과 같은 방식으로 맡는다.
    //
    // 원래 코드 (ffxMoveFloorPlus.StartEffect, 디컴파일로 확인): AdjustDurationForHardbake -> start/end 바꾸기 -> start..end (간격 gapLength) 타일과
    // 그 타일의 자유 이동 구역 중 착지 가능한 타일마다 TweenFloor:
    //   위치 X/Y: 이전 것 Kill(true) -> 지금 position 과 목표가 Approximately 면 안 만듦 -> DOTween.To(getter position.x, setter MoveX, 목표, 길이).SetEase.Done
    //   회전: Kill(true) -> eulerAngles.z 비교 -> To(getter tweenRot.z, setter tweenRot.z = r, 목표).SetEase.OnUpdate(eulerAngles = tweenRot).Done
    //   크기 X/Y: GetValueOrDefault?.Kill(true) -> localScale(만들 때).WithX(목표) 와 ApproximatelyXY -> DOScale(벡터, 길이).SetEase.SetOptions(축).Done
    //   불투명도: Kill(true) -> opacity 비교 -> TweenOpacity(목표, 길이, ease) (길이 > 0 이면 To(getter opacity, setter opacity), dontChangeMySprite = true)
    // 시작값은 DOTween 처럼 첫 갱신 때 getter 로 읽는다. 진행·끝내기·목록 순서는 DecoAnim 과 같다(같은 이징 함수, 같은 dt).
    // 길이 0 인 효과(Done 이 바로 끝냄)는 같은 계산으로 값을 바로 쓴다(ZeroTween 과 같은 식). 곡 시작 직후(되감기 구간)는 원래 코드가 돈다.
    //
    // 원래 게임은 같은 타일의 다른 진행 중 애니메이션(타일 나타나기의 위치·크기)과 겹치면 나중에 만든 것이 이긴다. 모드 애니메이션은
    // DOTween 갱신보다 먼저 돌아 순서가 바뀌므로, 그런 타일의 그 속성은 진짜 DOTween 으로 만든다(원래 코드와 같은 호출).
    //
    // 개발자용 검증: 64개 중 1개는 진짜 DOTween 애니메이션을 옆에 같이 돌려(값만 받아 둠) 매 프레임 비트 단위로 비교하고 끝나는 프레임도 비교한다.
    internal static class FloorAnim
    {
        internal static bool Enabled = true;
        internal static bool Installed;
        internal static long Effects, Fallbacks, Tiles, Created, Completed, Killed, Dropped, Frames, Steps, Reused, Real, VerifyN, VerifySteps, VerifyMismatch, Errors, Listed;
        internal static int Peak;
        internal static double UpdateMs, StartMs, LastFrameMs;
        internal static string First = "";
        private static readonly long[] whyNot = new long[4];

        private const int PX = 0, PY = 1, ROT = 2, SX = 3, SY = 4, OPA = 5, COL = 6;

        internal sealed class Rec
        {
            // 프레임마다 쓰는 것을 한데 모은다(DecoAnim.Rec 과 같다)
            public Tween Proxy; public Tween Shadow; public Transform T; public scrFloor F;
            public int Key; public float Dur, Pos; public Ease E; public float Over, Period; public bool Started, Running = true, Stepped, InList;
            public float FStart, FChange, FLast; public Vector3 VStart, VChange, VLast; public Color CStart, CChange, CLast;
            public float FEnd; public Vector3 VEnd; public Color CEnd, SC;
            // 개발자용 짝 (진짜 DOTween)
            public float SF; public Vector3 SV; public bool SDone, SStepped;
            internal ObjFloorBatch.Tag Tag;   // 자주 쓰는 칸 뒤에 둔다
        }

        private static readonly List<Rec> recs = new List<Rec>();
        private static MethodBase startEffect;

        private static readonly AccessTools.FieldRef<ffxMoveFloorPlus, int> startRef = AccessTools.FieldRefAccess<ffxMoveFloorPlus, int>("start");
        private static readonly AccessTools.FieldRef<ffxMoveFloorPlus, int> endRef = AccessTools.FieldRefAccess<ffxMoveFloorPlus, int>("end");
        private static readonly AccessTools.FieldRef<ffxMoveFloorPlus, int> gapRef = AccessTools.FieldRefAccess<ffxMoveFloorPlus, int>("gapLength");
        private static readonly AccessTools.FieldRef<ffxMoveFloorPlus, Vector2> tPosRef = AccessTools.FieldRefAccess<ffxMoveFloorPlus, Vector2>("targetPos");
        private static readonly AccessTools.FieldRef<ffxMoveFloorPlus, float> tRotRef = AccessTools.FieldRefAccess<ffxMoveFloorPlus, float>("targetRot");
        private static readonly AccessTools.FieldRef<ffxMoveFloorPlus, Vector2> tScaleRef = AccessTools.FieldRefAccess<ffxMoveFloorPlus, Vector2>("targetScaleV2");
        private static readonly AccessTools.FieldRef<ffxMoveFloorPlus, float> tOpaRef = AccessTools.FieldRefAccess<ffxMoveFloorPlus, float>("targetOpacity");
        private static readonly AccessTools.FieldRef<ffxMoveFloorPlus, bool> posUsedRef = AccessTools.FieldRefAccess<ffxMoveFloorPlus, bool>("positionUsed");
        private static readonly AccessTools.FieldRef<ffxMoveFloorPlus, bool> rotUsedRef = AccessTools.FieldRefAccess<ffxMoveFloorPlus, bool>("rotationUsed");
        private static readonly AccessTools.FieldRef<ffxMoveFloorPlus, bool> scaleUsedRef = AccessTools.FieldRefAccess<ffxMoveFloorPlus, bool>("scaleUsed");
        private static readonly AccessTools.FieldRef<ffxMoveFloorPlus, bool> opaUsedRef = AccessTools.FieldRefAccess<ffxMoveFloorPlus, bool>("opacityUsed");
        private static readonly AccessTools.FieldRef<ffxMoveFloorPlus, scrLevelMaker> lmRef = AccessTools.FieldRefAccess<ffxMoveFloorPlus, scrLevelMaker>("levelMaker");
        private static readonly AccessTools.FieldRef<ffxPlusBase, float> durRef = AccessTools.FieldRefAccess<ffxPlusBase, float>("duration");
        private static readonly AccessTools.FieldRef<ffxPlusBase, Ease> easeRef = AccessTools.FieldRefAccess<ffxPlusBase, Ease>("ease");

        internal static void Install(Harmony h)
        {
            try
            {
                if (!ZeroTween.CanEase) { Lg.I("[타일 애니메이션] 이징 함수가 없어 끔"); return; }
                foreach (var m in typeof(ffxMoveFloorPlus).GetMethods(AccessTools.all))
                    if (m.Name == "StartEffect" && m.DeclaringType == typeof(ffxMoveFloorPlus) && !m.IsAbstract && m.GetParameters().Length == 1) startEffect = m;
                var comp = TypeNames.Find("DG.Tweening.Core.DOTweenComponent");
                var upd = comp == null ? null : AccessTools.Method(comp, "Update");
                if (startEffect == null || upd == null) { Lg.I("[타일 애니메이션] 게임 코드 모양이 달라 끔"); return; }
                // 원래 코드의 필드 이름을 먼저 확인 (없으면 위 FieldRef 가 예외)
                if (startRef == null || tScaleRef == null || opaUsedRef == null) return;
                var prep = AccessTools.Method(typeof(scnGame), "PrepVfx", new[] { typeof(List<scrFloor>), typeof(int), typeof(List<ADOFAI.LevelEvent>), typeof(bool) });
                if (prep != null) h.Hook(prep, postfix: new HarmonyMethod(typeof(FloorAnim), nameof(PlanPostfix)));

                var kill = AccessTools.Method(typeof(TweenExtensions), "Kill", new[] { typeof(Tween), typeof(bool) });
                h.Hook(kill, prefix: new HarmonyMethod(typeof(FloorAnim), nameof(KillPrefix)) { priority = Priority.First });
                foreach (var m in typeof(DOTween).GetMethods(AccessTools.all))
                    if (m.Name == "KillAll" && m.GetParameters().Length >= 1 && m.GetParameters()[0].ParameterType == typeof(bool))
                        h.Hook(m, prefix: new HarmonyMethod(typeof(FloorAnim), nameof(KillAllPrefix)) { priority = Priority.First });
                var playing = AccessTools.Method(typeof(DOTween), "PlayingTweens");
                if (playing != null) h.Hook(playing, prefix: new HarmonyMethod(typeof(FloorAnim), nameof(PlayingPrefix)), postfix: new HarmonyMethod(typeof(FloorAnim), nameof(PlayingPostfix)));
                // (저사양 나누기) 타일을 건드리는 다른 효과·게임의 효과 끊기/되감기 전에 남은 것을 끝까지
                foreach (var t in new[] { typeof(ffxFloorAppearPlus), typeof(ffxFloorDisappearPlus) })
                    foreach (var m in t.GetMethods(AccessTools.all))
                        if (m.Name == "StartEffect" && m.DeclaringType == t && !m.IsAbstract)
                            h.Hook(m, prefix: new HarmonyMethod(typeof(FloorAnim), nameof(FlushPrefix)) { priority = Priority.First });
                foreach (var n in new[] { "Kill", "ScrubToTime" })
                {
                    var m = AccessTools.DeclaredMethod(typeof(ffxPlusBase), n);
                    if (m != null) h.Hook(m, prefix: new HarmonyMethod(typeof(FloorAnim), nameof(FlushPrefix)) { priority = Priority.First });
                }
                foreach (var m in typeof(TweenExtensions).GetMethods(AccessTools.all))
                    if (m.Name == "Complete" && m.GetParameters().Length >= 1 && m.GetParameters()[0].ParameterType == typeof(Tween))
                        h.Hook(m, prefix: new HarmonyMethod(typeof(FloorAnim), nameof(CompletePrefix)) { priority = Priority.First });
                h.Hook(upd, prefix: new HarmonyMethod(typeof(FloorAnim), nameof(UpdatePrefix)) { priority = Priority.First },
                    postfix: new HarmonyMethod(typeof(FloorAnim), nameof(UpdatePostfix)) { priority = Priority.Last });
                // 다른 모드(효과 지우기 등)·효과 나누기가 먼저 막으면 아무것도 안 한다 (__runOriginal)
                h.Hook(startEffect, prefix: new HarmonyMethod(typeof(FloorAnim), nameof(StartPrefix)) { priority = Priority.Last });
                var paint = AccessTools.DeclaredMethod(typeof(scrFloor), "TweenColor", new[] { typeof(Color), typeof(float), typeof(Ease), typeof(float) });
                if (paint != null) h.Hook(paint, prefix: new HarmonyMethod(typeof(FloorAnim), nameof(ColorPrefix)) { priority = Priority.Last });
                Installed = true;
                // 첫 효과에서 JIT 와 생성자 호출기 만들기(약 6ms)가 곡 중에 일어나지 않게 미리 한다
                try
                {
                    NewProxy();
                    // ZeroTween 의 이징 대역(AccessTools.CreateInstance + 첫 SetEase)도 여기서 만든다:
                    // PLUM MEGAMIX 곡 1.5초 첫 타일 이동 효과에서 EaseParams 가 약 64ms(표본 16개, 그 프레임 242ms)였다.
                    var easeSw = System.Diagnostics.Stopwatch.StartNew();
                    ZeroTween.EaseParams(DG.Tweening.Ease.OutQuad, out _, out _); ZeroTween.EaseEnd(DG.Tweening.Ease.OutQuad);
                    Lg.I("[타일 애니메이션] 이징 대역 미리 만듦 " + easeSw.Elapsed.TotalMilliseconds.ToString("F1") + "ms");
                    foreach (var n in new[] { "Run", "TweenFloor", "Prev", "New", "Step", "Apply", "Startup", "Complete", "UpdatePrefix", "UpdatePostfix", "Compact", "ZeroPos", "ZeroRot", "ZeroScale", "MaybeShadow", "StartPrefix", "KillPrefix" })
                        foreach (var m in typeof(FloorAnim).GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
                            if (m.Name == n && !m.IsGenericMethodDefinition) System.Runtime.CompilerServices.RuntimeHelpers.PrepareMethod(m.MethodHandle);
                }
                catch { }
                Lg.I("[타일 애니메이션] 설치");
            }
            catch (Exception ex) { Installed = false; Lg.I("[타일 애니메이션] 설치 실패: " + ex.Message); }
        }

        internal static bool Active { get { return Enabled && Installed; } }
        internal static bool AfterSongOk = true;   // 시험용 끄기(sfield)

        // 짝(진짜 DOTween)을 붙여 볼 때: 개발자용이거나 시험에서 켰을 때
#if DEV || AUTOTEST
        internal static bool Twin;
#else
        internal const bool Twin = false;
#endif
        private static bool Watch { get { return Edition.Dev || Twin; } }

        // ── 색 (scrFloor.TweenColor) ──
        // 원래: 지금 색에서 목표 색까지 DOTween.To(값만 바꿈).OnUpdate(SetColor(값)).SetEase.SetDelay. 끝내기(Kill(true))와 되감기(Goto)도 OnUpdate 를 부른다.
        // HELLO 125초: 색 애니메이션이 프레임의 10%(DOTween 진행 110us + SetColor 120us). 위치·회전과 같은 표에 넣어 한 번에 진행한다.
        internal static bool Colors = true; internal static long ColorTweens; private static bool colorsYield;
        private static Ease easeWas = Ease.Unset; private static float overWas, periodWas, overDefault, periodDefault;
        public static bool ColorPrefix(scrFloor __instance, Color color, float duration, Ease ease, float delay, ref Tween __result, bool __runOriginal)
        {
            if (!__runOriginal) return false;
            if (!Colors || colorsYield || !Active || !(Hitch.Playing || (AfterSongOk && Hitch.AfterSong)) || delay != 0f || !(duration >= 0f) || EffectBudget.InCatchUp) return true;
#if DEV || AUTOTEST
            if (TileSim.Capturing) return true;
#endif
            var look = __instance.floorRenderer as FloorMeshRenderer; if (!look) return true;
            if (ease != easeWas || overDefault != DOTween.defaultEaseOvershootOrAmplitude || periodDefault != DOTween.defaultEasePeriod)
            { ZeroTween.EaseParams(ease, out overWas, out periodWas); easeWas = ease; overDefault = DOTween.defaultEaseOvershootOrAmplitude; periodDefault = DOTween.defaultEasePeriod; }
            var c = new Ctx { Dur = duration, Ease = duration > 0f ? ease : Ease.INTERNAL_Zero /* DOTween 도 길이 0 이면 시작할 때 이렇게 바꾼다: 값 = 목표 */, Over = overWas, Period = periodWas }; var mt = __instance.moveTweens; Color now = look.color; Tween old; mt.TryGetValue(global::TweenType.Color, out old);
            var r = New(__instance, null, mt, COL, global::TweenType.Color, old, ref c); r.CStart = now; r.CEnd = color; MaybeShadow(); ColorTweens++; __result = r.Proxy; return false;
        }
        // RecolorDefer 의 t.Goto(지난 시간, true). 진짜 DOTween 이면 false
        internal static bool Seek(Tween t, float to)
        {
            var r = (object)t == null ? null : t.id as Rec; if (r == null) return false; if (!r.Running) return true;
            if (!r.Started) Startup(r); r.Pos = to; r.Stepped = true;
            try { Apply(r, to); } catch (Exception ex) { Error(ex); }
            if (r.Shadow != null && r.Shadow.active) r.Shadow.Goto(to, true); return true;
        }
        // 새 맵: 다른 모드가 타일 색 함수를 고쳤으면 맡지 않는다
        internal static void CheckColors()
        {
            colorsYield = false;
            foreach (var n in new[] { "TweenColor", "SetColor" })
            {
                var m = AccessTools.DeclaredMethod(typeof(scrFloor), n); var info = m == null ? null : Harmony.GetPatchInfo(m); if (info == null) continue;
                foreach (var id in info.Owners) if (id != Main.Entry.Info.Id && !Foreign.Ours(id) && Foreign.Yield("타일 색 애니메이션", m, id)) colorsYield = true;
            }
        }

        // ── 효과 시작 ──
        public static bool StartPrefix(ffxMoveFloorPlus __instance, bool __runOriginal)
        {
            if (!__runOriginal) return false;
            // 결과 화면(곡 끝 뒤, 게임 화면)도 맡는다: PLUM 596.2초 결과 화면 타일 이동이 원래 DOTween 으로 45~56ms 였다(2026-11-24 dropscan).
            if (!Active || !(Hitch.Playing || (AfterSongOk && Hitch.AfterSong))) return true;
            if (EffectBudget.InCatchUp && (Split || !ScrubFix.PassedNow)) { whyNot[0]++;   // 완전히 지나간 효과는 되감기에서도 맡는다(ScrubFix)
                Fallbacks++; return true; }
            // 길이는 AdjustDurationForHardbake 가 음악 속도로 나누기만 하므로(공식 맵만) 부호는 그대로다.
            // 0 이면 즉시 이동(Done 이 그 자리에서 끝냄)을 같은 계산으로 바로 쓴다. 음수는 원래 코드.
            float d0 = durRef(__instance);
            if (!(d0 > 0f) && !(d0 == 0f && ZeroOk)) { whyNot[1]++; Fallbacks++; return true; }
            var lm = lmRef(__instance); if (lm == null || lm.listFloors == null) { whyNot[2]++; Fallbacks++; return true; }
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            pHead = pPos = pRot = pScale = pOpa = pKillN = pRunning = pNewObj = 0; long tiles0 = Tiles, made0 = Created;
#if DEV || AUTOTEST
            long fx0 = TightLate.FxBegin(1);
#endif
            Run(__instance);
#if DEV || AUTOTEST
            TightLate.FxEnd(1, fx0);
#endif
            double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            StartMs += ms;
#if DEV || AUTOTEST
            if (ms > 3 && heavyLogged < 40) { heavyLogged++; Lg.I(string.Format("[타일 이동 효과] {0:F2}ms 타일 {1}개 길이 {2:F2} 불투명도만 {3} | 위치 {4} 회전 {5} 크기 {6} 불투명도 {7} | 값 위치 {8} 회전 {9} 크기 {10}", ms, Tiles - tiles0, durRef(__instance), opaOnlyLast, posUsedRef(__instance), rotUsedRef(__instance), scaleUsedRef(__instance), opaUsedRef(__instance), tPosRef(__instance), tRotRef(__instance), tScaleRef(__instance))); }
#endif
            if (Prof && ms > 5 && profLogged < 40)
            {
                profLogged++;
                double f = System.Diagnostics.Stopwatch.Frequency / 1000.0;
                Lg.I(string.Format("[타일 애니메이션] (개발자용) 효과 {0:F1}ms 타일 {1}개: 앞부분 {2:F1}, 위치 {3:F1}, 회전 {4:F1}, 크기 {5:F1}, 불투명도 {6:F1}ms, 나머지 {7:F1}ms | 이전 모드 표 {8}개(진행 중 {9}), 새로 만든 애니메이션 {10}개(새 표 객체 {11})",
                    ms, Tiles - tiles0, pHead / f, pPos / f, pRot / f, pScale / f, pOpa / f, ms - (pHead + pPos + pRot + pScale + pOpa) / f, pKillN, pRunning, Created - made0, pNewObj));
            }
            return false;
        }

        // 원래 StartEffect 와 같은 순서 (예외도 같은 자리에서 난다)
        // 곡 준비 끝: 이 맵에서 가장 큰 타일 이동 효과(길이 있는 것)가 새로 만들 기록 수
        private static readonly AccessTools.FieldRef<ffxMoveFloorPlus, float> oneScaleRef = AccessTools.FieldRefAccess<ffxMoveFloorPlus, float>("targetScale");
        public static void PlanPostfix()
        {
            try
            {
                var vfx = scrVfxPlus.instance; if (vfx == null || vfx.effects == null || !AnimPool.Big) return; int need = 0;
                foreach (var e in vfx.effects)
                {
                    var fx = e as ffxMoveFloorPlus; if ((object)fx == null || !(durRef(fx) > 0f)) continue;
                    int n = Math.Abs(endRef(fx) - startRef(fx)) / (1 + gapRef(fx)) + 1; if (n < AnimPool.BigMin) continue;
                    var tp = tPosRef(fx); var ts = tScaleRef(fx); int k = 0;
                    if (posUsedRef(fx)) { if (!float.IsNaN(tp.x)) k++; if (!float.IsNaN(tp.y)) k++; }
                    if (rotUsedRef(fx)) k++;
                    if (scaleUsedRef(fx)) { bool one = !float.IsNaN(oneScaleRef(fx)); if (one || !float.IsNaN(ts.x)) k++; if (one || !float.IsNaN(ts.y)) k++; }   // targetScale 은 Start 때 두 축으로 옮겨진다
                    if (opaUsedRef(fx)) k++;
                    need = Math.Max(need, n * k);
                }
                AnimPool.BigPlan(need);
            }
            catch (Exception ex) { AnimPool.Big = false; Lg.I("[효과 객체] 큰 효과 준비 안 함: " + ex.Message); }
        }
        private static void Run(ffxMoveFloorPlus fx)
        {
            fx.AdjustDurationForHardbake();
            if (endRef(fx) < startRef(fx)) { int n = endRef(fx); endRef(fx) = startRef(fx); startRef(fx) = n; }
            var tp = tPosRef(fx); var ts = tScaleRef(fx);
            var c = new Ctx
            {
                Pos = new Vector3(tp.x, tp.y, 0f), Rot = new Vector3(0f, 0f, tRotRef(fx)), Scale = new Vector3(ts.x, ts.y, 1f),
                PosUsed = posUsedRef(fx), RotUsed = rotUsedRef(fx), ScaleUsed = scaleUsedRef(fx), OpaUsed = opaUsedRef(fx),
                Opacity = tOpaRef(fx), Dur = durRef(fx), Ease = easeRef(fx)
            };
            ZeroTween.EaseParams(c.Ease, out c.Over, out c.Period);
            c.Zero = !(c.Dur > 0f);
            // 위치·크기를 "쓴다"고 표시돼도 값이 둘 다 비어 있으면(NaN) 원래 TweenFloor 도 아무것도 안 한다(HELLO 8,933칸 효과가 그렇다).
            bool posNone = !c.PosUsed || (float.IsNaN(c.Pos.x) && float.IsNaN(c.Pos.y));
            bool scaleNone = !c.ScaleUsed || (float.IsNaN(c.Scale.x) && float.IsNaN(c.Scale.y));
            c.OpaOnly = FastOpa && c.OpaUsed && posNone && !c.RotUsed && scaleNone;
#if DEV || AUTOTEST
            opaOnlyLast = c.OpaOnly;
#endif
            if (c.Zero) { c.K = ZeroTween.EaseEnd(c.Ease); ZeroEffects++; }
            Effects++;
            var floors = lmRef(fx).listFloors;
            int end = endRef(fx), step = 1 + gapRef(fx);
            if (Split && (end - startRef(fx)) / step + 1 > SplitMin) { RunSplit(floors, startRef(fx), end, step, c); return; }
            AnimPool.BigNow = AnimPool.Big && !c.Zero && (end - startRef(fx)) / step + 1 >= AnimPool.BigMin;
            bool pend = jobs.Count > 0; int ahead = (end - startRef(fx)) / step >= 8 && startRef(fx) >= 0 && TightLate.FloorsOk ? startRef(fx) : int.MaxValue;
            for (int i = startRef(fx); i <= end; i += step)
            {
                if (i >= ahead) { ahead = i + 16 * step; TightLate.AheadFloors(floors, i, end, step, !c.OpaOnly); }
                scrFloor f = floors[i];
                if (pend) BeforeAll(f);
                TweenFloor(f, ref c);
                if (f.freeroamArea == null) continue;
                foreach (scrFloor lf in f.freeroamArea.listFloors)
                    if (lf.isLandable) { if (pend) BeforeAll(lf); TweenFloor(lf, ref c); }
            }
            AnimPool.BigNow = false;
        }

        private struct Ctx
        {
            public Vector3 Pos, Rot, Scale;
            public bool PosUsed, RotUsed, ScaleUsed, OpaUsed;
            public float Opacity, Dur, Over, Period;
            public Ease Ease;
            public bool Zero; public float K;   // 길이 0: 이징 끝점
            public bool OpaOnly;                // 불투명도만 바꾸는 효과 (위치·회전·크기 안 씀, 길이 0 이든 아니든)
            public float Start;                 // (저사양 나누기) 늦게 만든 애니메이션이 이미 지났어야 할 시간
        }

        // (개발자용) 효과 하나 안의 시간 나눔: 타일 앞부분(transform·벡터) / 위치 / 회전 / 크기 / 불투명도 / 짝
        private static readonly bool Prof = Edition.Dev;
        internal static bool FastOpa = true;
        internal static bool PinTileCull = true;   // (진단) 끄면 2.8.1 처럼 알리지 않는다
        private static int profLogged;
#if DEV || AUTOTEST
        private static int heavyLogged; internal static bool opaOnlyLast;
#endif
        private static long pHead, pPos, pRot, pScale, pOpa, pKillN, pRunning, pNewObj;
        private static long TS() { return System.Diagnostics.Stopwatch.GetTimestamp(); }

        // 원래 코드의 "이전 것 Kill(true)". 모드 표는 KillPrefix 와 같은 일을 바로 한다 (Harmony 패치 여러 겹을 거치지 않게).
        // 진짜 DOTween(또는 null)은 원래처럼 Kill(true) 를 부른다. 돌려준 값은 같은 칸 표를 다시 쓸지 정할 때만 쓴다.
        private static Tween Prev(Dictionary<global::TweenType, Tween> mt, global::TweenType k, bool skipNull)
        {
            Tween old;
            if (!mt.TryGetValue(k, out old) || (object)old == null) return null;   // Kill(null) 은 아무 일도 안 한다 (DOTween IL)
            var r = old.id as Rec;
            if (r != null)
            {
                if (Prof) pKillN++;
                if (r.Running) { if (Prof) pRunning++; Killed++; Complete(r); }
                return old;
            }
            if (old.active) old.Kill(true);   // 끝난(active = false) 진짜 DOTween 은 Kill 이 바로 돌아온다
            return null;
        }

        // 불투명도만 바꾸는 효과(HELLO 8,933칸·2,357칸·1,799칸, Arche 3,043개 등)의 타일 하나. 원래 TweenFloor 에서 이 갈래가 안 쓰는
        // transform 읽기, startPos·startRot 계산을 뺀다. 불투명도 애니메이션 기록(OPA)은 Transform 을 쓰지 않는다(시작·적용·검증 모두 r.F 만).
        // 나머지(material 읽기, 이전 불투명도 애니메이션 정리, 값 비교·쓰기·애니메이션 등록)는 순서까지 같다.
        private static void OpaOnly(scrFloor target, ref Ctx c)
        {
            Tiles++;
            _ = target.floorRenderer.material;   // 원래도 읽는다 (재질 복사본을 만들고, floorRenderer 가 없으면 같은 자리에서 예외)
            var mt = target.moveTweens;
            Tween old = mt.Count != 0 ? Prev(mt, global::TweenType.Opacity, false) : null;
            if (!Approx(target.opacity, c.Opacity))
            {
                if (c.Zero) target.opacity = c.Opacity;
                else New(target, null, mt, OPA, global::TweenType.Opacity, old, ref c).FEnd = c.Opacity;
                target.dontChangeMySprite = true;
            }
            MaybeShadow();
        }

        // Mathf.Approximately 와 같은 참/거짓: Abs(b - a) < Max(1E-06f * Max(Abs(a), Abs(b)), Epsilon * 8f).
        // Mono 에서 Mathf.Abs 는 Math.Abs 엔진 호출(icall)이라 타일 수천 개 효과에서 비쌌다(Lost 528초 효과의 약 21%).
        // -0/NaN 도 비교 결과가 같다(Abs 의 부호는 이 식의 비교들에 영향이 없다). 확인: 자동 시험 approxcheck.
        internal static bool Approx(float a, float b)
        {
            float d = b - a; if (d < 0f) d = -d;
            float x = a < 0f ? -a : a, y = b < 0f ? -b : b;
            float m = 1E-06f * (x > y ? x : y), e = Mathf.Epsilon * 8f;
            return d < (m > e ? m : e);
        }
        private static bool ApproxXY(Vector3 v, Vector3 v2) { return Approx(v.x, v2.x) && Approx(v.y, v2.y); }
        private static void PinFloor(scrFloor target) { if (PinTileCull) TileCull.PinArg(target); else TrackFloorBatch.MotionFloor(target); }
        private static void TweenFloor(scrFloor target, ref Ctx c)
        {
            if (c.OpaOnly) { OpaOnly(target, ref c); return; }
            long a = Prof ? TS() : 0, b;
            Tiles++;
            // 화면 밖 타일 끄기(TileCull)는 게임의 TweenFloor 를 후크해 "움직이는 타일"을 관리에서 뺀다. 여기는 그 함수를 거치지 않으므로
            // 직접 알린다. 안 알리면 등록 때 크기로 화면 밖이라 꺼 둔 타일이 커지거나 옮겨져 화면에 들어와도 꺼진 채 남는다
            // (2026-11-15 제보: Silentroom - 1KXYZO, 타일 8,053개, 크기 바꾸는 MoveTrack 4,130개에서 큰 타일이 투명해짐).
            // 2026-11-23: 실제로 위치·회전·크기를 바꾸거나 이전 애니메이션을 끝내는 타일만 알린다. 불투명도는 경계 상자를 바꾸지 않는다.
            // Lost Requiem 528.4초(타일 8,171개를 시작 자리로 되돌리는 효과)에서 이미 그 자리인 꺼 둔 타일까지 한 프레임에 다시 켜 48ms 끊겼다.
            bool pinned = !(PinTileCull || TrackFloorBatch.Enabled);
            // scrFloor.Awake 가 넣어 두는 base.transform 과 같은 객체(엔진 호출을 줄인다). 비어 있으면 원래대로.
            Transform tt = (object)target.thisTransform != null ? target.thisTransform : target.transform;
            _ = target.floorRenderer.material;   // 원래 코드도 읽는다 (floorRenderer 가 없으면 같은 자리에서 예외)
            var mt = target.moveTweens;
            Vector3 vector = target.startPos + c.Pos;
            float z = (target.startRot + c.Rot).z;
            Tween old;
            if (Prof) { b = TS(); pHead += b - a; a = b; }
            if (c.PosUsed)
            {
                if (!float.IsNaN(vector.x))
                {
                    old = Prev(mt, global::TweenType.PositionX, false);
                    if ((object)old != null && !pinned) { PinFloor(target); pinned = true; }
                    if (!Approx(tt.position.x, vector.x))
                    {
                        if (!pinned) { PinFloor(target); pinned = true; }
                        if (c.Zero) ZeroPos(tt, mt, true, vector.x, ref c);
                        else if (RealOverlap(mt, global::TweenType.Position)) mt[global::TweenType.PositionX] = RealPosX(tt, vector.x, c.Dur, c.Ease);
                        else New(target, tt, mt, PX, global::TweenType.PositionX, old, ref c).FEnd = vector.x;
                    }
                }
                if (!float.IsNaN(vector.y))
                {
                    old = Prev(mt, global::TweenType.PositionY, false);
                    if ((object)old != null && !pinned) { PinFloor(target); pinned = true; }
                    if (!Approx(tt.position.y, vector.y))
                    {
                        if (!pinned) { PinFloor(target); pinned = true; }
                        if (c.Zero) ZeroPos(tt, mt, false, vector.y, ref c);
                        else if (RealOverlap(mt, global::TweenType.Position)) mt[global::TweenType.PositionY] = RealPosY(tt, vector.y, c.Dur, c.Ease);
                        else New(target, tt, mt, PY, global::TweenType.PositionY, old, ref c).FEnd = vector.y;
                    }
                }
                if (Prof) { b = TS(); pPos += b - a; a = b; }
            }
            if (c.RotUsed)
            {
                old = Prev(mt, global::TweenType.Rotation, false);
                if ((object)old != null && !pinned) { PinFloor(target); pinned = true; }
                if (!Approx(tt.eulerAngles.z, z))
                {
                    if (!pinned) { PinFloor(target); pinned = true; }
                    if (c.Zero) ZeroRot(target, tt, mt, (target.startRot + c.Rot).z, ref c);
                    else New(target, tt, mt, ROT, global::TweenType.Rotation, old, ref c).FEnd = (target.startRot + c.Rot).z;
                }
                if (Prof) { b = TS(); pRot += b - a; a = b; }
            }
            if (c.ScaleUsed)
            {
                Vector3 localScale = tt.localScale;
                if (!float.IsNaN(c.Scale.x))
                {
                    old = Prev(mt, global::TweenType.ScaleX, true);   // 원래: GetValueOrDefault(..)?.Kill(true) (null 이면 안 부름)
                    if ((object)old != null && !pinned) { PinFloor(target); pinned = true; }
                    Vector3 v2 = localScale.WithX(c.Scale.x);
                    if (!ApproxXY(tt.localScale, v2))
                    {
                        if (!pinned) { PinFloor(target); pinned = true; }
                        if (c.Zero) ZeroScale(tt, mt, true, v2, ref c);
                        else if (RealOverlap(mt, global::TweenType.Scale)) mt[global::TweenType.ScaleX] = RealScale(tt, v2, c.Dur, c.Ease, AxisConstraint.X);
                        else New(target, tt, mt, SX, global::TweenType.ScaleX, old, ref c).VEnd = v2;
                    }
                }
                if (!float.IsNaN(c.Scale.y))
                {
                    old = Prev(mt, global::TweenType.ScaleY, true);
                    if ((object)old != null && !pinned) { PinFloor(target); pinned = true; }
                    Vector3 v3 = localScale.WithY(c.Scale.y);
                    if (!ApproxXY(tt.localScale, v3))
                    {
                        if (!pinned) { PinFloor(target); pinned = true; }
                        if (c.Zero) ZeroScale(tt, mt, false, v3, ref c);
                        else if (RealOverlap(mt, global::TweenType.Scale)) mt[global::TweenType.ScaleY] = RealScale(tt, v3, c.Dur, c.Ease, AxisConstraint.Y);
                        else New(target, tt, mt, SY, global::TweenType.ScaleY, old, ref c).VEnd = v3;
                    }
                }
                if (Prof) { b = TS(); pScale += b - a; a = b; }
            }
            if (c.OpaUsed)
            {
                old = Prev(mt, global::TweenType.Opacity, false);
                if (!Approx(target.opacity, c.Opacity))
                {
                    // TweenOpacity: 길이 > 0 이면 애니메이션을 만들고, 0 이면 opacity 에 바로 쓰고 애니메이션은 없다(사전에 안 넣음). 둘 다 dontChangeMySprite = true
                    if (c.Zero) target.opacity = c.Opacity;
                    else New(target, tt, mt, OPA, global::TweenType.Opacity, old, ref c).FEnd = c.Opacity;
                    target.dontChangeMySprite = true;
                }
                if (Prof) { b = TS(); pOpa += b - a; a = b; }
            }
            MaybeShadow();
        }

        // ── (저사양) 타일 이동 나눠 처리 ──
        // 타일이 많은 효과(1000개 넘게)는 지금 타일에서 가까운 것부터 프레임당 예산만큼 처리하고 나머지는 다음 프레임들로 미룬다.
        // 늦게 만든 애니메이션은 그동안 지난 시간만큼 앞으로 당겨 두어(Pos) 끝나는 순간은 원래와 같다. 먼 타일이 처음 1~몇 프레임 늦게 움직이는 것만 다르다.
        // 다른 타일 이동이 남은 타일을 건드리면 그 타일만 먼저(원래 순서대로) 만들고, 타일 나타나기·사라지기가 시작되거나
        // 게임이 애니메이션을 모아 끊거나 완료할 때는 남은 것을 그 자리에서 끝까지 만든다.
        internal static bool Split;
        internal static float SplitBudgetMs = 4f;
        internal const int SplitMin = 1000;
        internal static long SplitEffects, SplitDeferred, SplitFlushes;
        private sealed class Job
        {
            public Ctx C; public List<scrFloor> Left = new List<scrFloor>(); public int Next; public float Elapsed;
            public Dictionary<scrFloor, int> Pending = new Dictionary<scrFloor, int>(RefEq.I);   // 아직 안 만든 타일 (같은 타일이 두 번 들어갈 수 있다)
        }
        private sealed class RefEq : IEqualityComparer<scrFloor>
        {
            internal static readonly RefEq I = new RefEq();
            public bool Equals(scrFloor a, scrFloor b) { return ReferenceEquals(a, b); }
            public int GetHashCode(scrFloor o) { return System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(o); }
        }
        private static readonly List<Job> jobs = new List<Job>();
        private static readonly List<scrFloor> orderBuf = new List<scrFloor>();

        private static void RunSplit(List<scrFloor> floors, int start, int end, int step, Ctx c)
        {
            SplitEffects++;
            int cur = -1;
            try { var ctl = ADOBase.controller; if (ctl != null && ctl.currFloor != null) cur = ctl.currFloor.seqID; } catch { }
            // 원래 순서대로 대상 목록 (자유 이동 구역의 착지 가능한 타일 포함). 인덱스는 원래처럼 읽는다(같은 자리에서 예외).
            orderBuf.Clear();
            for (int i = start; i <= end; i += step)
            {
                scrFloor f = floors[i];
                orderBuf.Add(f);
                if (f.freeroamArea == null) continue;
                foreach (scrFloor lf in f.freeroamArea.listFloors)
                    if (lf.isLandable) orderBuf.Add(lf);
            }
            var job = new Job { C = c };
            // 지금 타일에서 가까운 것부터: 목록은 타일 번호 순이므로 지금 타일 자리에서 양쪽으로 펼친다 (정렬 없이 O(n))
            int n = orderBuf.Count, p = 0;
            if (cur >= 0) { while (p < n && orderBuf[p].seqID < cur) p++; }
            int lo = p - 1, hi = p;
            while (lo >= 0 || hi < n)
            {
                if (hi >= n || (lo >= 0 && cur - orderBuf[lo].seqID < orderBuf[hi].seqID - cur)) job.Left.Add(orderBuf[lo--]);
                else job.Left.Add(orderBuf[hi++]);
            }
            orderBuf.Clear();
            for (int i = 0; i < job.Left.Count; i++) { int k; job.Pending.TryGetValue(job.Left[i], out k); job.Pending[job.Left[i]] = k + 1; }
            jobs.Add(job);
            long deadline = TS() + (long)(SplitBudgetMs * System.Diagnostics.Stopwatch.Frequency / 1000.0);
            Work(job, deadline);
            if (job.Next >= job.Left.Count) jobs.Remove(job);
            else SplitDeferred += job.Pending.Count;
        }
        private static void Work(Job job, long deadline)
        {
            int done = 0;
            while (job.Next < job.Left.Count)
            {
                var f = job.Left[job.Next++];
                if (TakeOne(job, f)) { Before(job, f); var c = job.C; c.Start = job.Elapsed; TweenFloor(f, ref c); }
                if ((++done & 31) == 0 && deadline != long.MaxValue && TS() > deadline) break;
            }
        }
        private static bool TakeOne(Job job, scrFloor f)
        {
            int k;
            if (!job.Pending.TryGetValue(f, out k) || k <= 0) return false;
            if (k == 1) job.Pending.Remove(f); else job.Pending[f] = k - 1;
            return true;
        }
        // 타일 하나를 만들기 전에, 그보다 먼저 시작된 효과가 그 타일에 남겨 둔 것을 원래 순서대로 먼저 만든다
        private static void Before(Job self, scrFloor f)
        {
            for (int i = 0; i < jobs.Count; i++)
            {
                var j = jobs[i];
                if (j == self) return;   // 자기보다 앞선 것만
                int k;
                while (j.Pending.TryGetValue(f, out k) && k > 0)
                {
                    TakeOne(j, f);
                    var c = j.C; c.Start = j.Elapsed; TweenFloor(f, ref c);
                    SplitPulled++;
                }
            }
        }
        // 나누지 않는 효과가 타일을 건드리기 전에 (jobs 에 없는 효과)
        private static void BeforeAll(scrFloor f) { if (jobs.Count > 0) Before(null, f); }
        internal static long SplitPulled;
        // 남은 것을 모두 지금 만든다 (먼저 시작된 효과부터)
        internal static void Flush()
        {
            if (jobs.Count == 0) return;
            SplitFlushes++;
            var copy = jobs.ToArray();
            foreach (var j in copy) Work(j, long.MaxValue);
            jobs.Clear();
        }
        // DOTween 갱신 앞: 예산만큼 이어서 만든다 (먼저 시작된 효과부터. 만든 것은 같은 갱신에서 바로 진행된다)
        private static void SplitTick()
        {
            long deadline = TS() + (long)(SplitBudgetMs * System.Diagnostics.Stopwatch.Frequency / 1000.0);
            for (int i = 0; i < jobs.Count; i++)
            {
                Work(jobs[i], deadline);
                if (TS() > deadline) break;
            }
            for (int i = jobs.Count - 1; i >= 0; i--) if (jobs[i].Pending.Count == 0) jobs.RemoveAt(i);
        }
        public static void FlushPrefix() { if (jobs.Count > 0) Flush(); }

        // ── 길이 0 (즉시 이동) ──
        // 원래: DOTween.To(...).SetEase(ease).Done() -> Done 이 길이 0 이면 그 자리에서 Complete:
        //   시작값 = getter(), 변화량 = 목표 - 시작 (float 로 저장), setter(시작 + 변화량 x 이징 끝점), (회전은 OnUpdate). 사전에는 죽은 애니메이션이 남는다.
        // 같은 계산은 ZeroTween 이 장식 26만 개로 DOTween 과 비트 단위로 맞춰 둔 것이다. 사전에는 꺼진 표 하나(모두 같은 것)를 넣는다:
        // 꺼진 애니메이션은 Kill·Goto·Play 모두 아무 일도 안 한다(원래 남는 죽은 애니메이션과 같음).
        private static bool ZeroOk { get { return ZeroTween.CanEase; } }
        internal static long ZeroEffects, ZeroWrites, ZeroChecked, ZeroMismatch;
        private static Tween dead;
        internal static Tween Dead() { if ((object)dead == null) { dead = NewProxy(); } return dead; }
        private static float Calc(float s, float e, float k) { float ch = e - s; float m = ch * k; return s + m; }
        private static long zeroCounter;
        private static bool ZeroSample() { return Edition.Dev && (++zeroCounter & 63) == 0; }

        private static void ZeroPos(Transform tt, Dictionary<global::TweenType, Tween> mt, bool isX, float to, ref Ctx c)
        {
            ZeroWrites++;
            var p = tt.position;
            float v = Calc(isX ? p.x : p.y, to, c.K);
            if (ZeroSample())
            {
                // 원래 코드로 처리하고 결과를 비교 (람다는 따로 뺀 함수에: 여기 두면 부를 때마다 담는 객체가 생긴다)
                var real = isX ? PosXPlain(tt, to, c.Dur, c.Ease) : PosYPlain(tt, to, c.Dur, c.Ease);
                mt[isX ? global::TweenType.PositionX : global::TweenType.PositionY] = real;
                ZeroCheck(isX ? "위치X" : "위치Y", v, isX ? tt.position.x : tt.position.y);
                return;
            }
            tt.position = isX ? new Vector3(v, p.y, p.z) : new Vector3(p.x, v, p.z);
            mt[isX ? global::TweenType.PositionX : global::TweenType.PositionY] = Dead();
        }
        private static Tween PosXPlain(Transform t, float to, float dur, Ease e) { return DOTween.To(() => t.position.x, x => t.MoveX(x), to, dur).SetEase(e).Done(); }
        private static Tween PosYPlain(Transform t, float to, float dur, Ease e) { return DOTween.To(() => t.position.y, y => t.MoveY(y), to, dur).SetEase(e).Done(); }
        private static Tween RotPlain(scrFloor f, Transform t, float to, float dur, Ease e) { return DOTween.To(() => f.tweenRot.z, r => { f.tweenRot.z = r; }, to, dur).SetEase(e).OnUpdate(() => { t.eulerAngles = f.tweenRot; }).Done(); }
        private static void ZeroRot(scrFloor f, Transform tt, Dictionary<global::TweenType, Tween> mt, float to, ref Ctx c)
        {
            ZeroWrites++;
            float v = Calc(f.tweenRot.z, to, c.K);
            if (ZeroSample())
            {
                var real = RotPlain(f, tt, to, c.Dur, c.Ease);
                mt[global::TweenType.Rotation] = real;
                ZeroCheck("회전", v, f.tweenRot.z);
                return;
            }
            f.tweenRot.z = v;
            tt.eulerAngles = f.tweenRot;
            mt[global::TweenType.Rotation] = Dead();
        }
        private static void ZeroScale(Transform tt, Dictionary<global::TweenType, Tween> mt, bool isX, Vector3 to, ref Ctx c)
        {
            ZeroWrites++;
            var s0 = tt.localScale;   // 시작값 = getter()
            var res = s0;             // EvaluateAndApply 의 getter() (같은 값)
            if (isX) res.x = Calc(s0.x, to.x, c.K); else res.y = Calc(s0.y, to.y, c.K);
            if (ZeroSample())
            {
                var real = tt.DOScale(to, c.Dur).SetEase(c.Ease).SetOptions(isX ? AxisConstraint.X : AxisConstraint.Y).Done();
                mt[isX ? global::TweenType.ScaleX : global::TweenType.ScaleY] = real;
                var now = tt.localScale;
                ZeroCheck(isX ? "크기X" : "크기Y", isX ? res.x : res.y, isX ? now.x : now.y);
                return;
            }
            tt.localScale = res;
            mt[isX ? global::TweenType.ScaleX : global::TweenType.ScaleY] = Dead();
        }
        private static void ZeroCheck(string what, float mine, float real)
        {
            ZeroChecked++;
            if (InstantMove.Bits(mine) != InstantMove.Bits(real))
            {
                ZeroMismatch++;
                if (First.Length < 600) First += " [즉시 " + what + " " + mine.ToString("R") + " / " + real.ToString("R") + "]";
            }
        }

        // 같은 타일에 진짜 DOTween 애니메이션(타일 나타나기·사라지기의 위치/크기)이 아직 돌고 있는가
        private static bool RealOverlap(Dictionary<global::TweenType, Tween> mt, global::TweenType key)
        {
            Tween t;
            return mt.TryGetValue(key, out t) && (object)t != null && t.active && !(t.id is Rec);
        }
        // 원래 코드와 같은 호출 (겹치는 경우만)
        private static Tween RealPosX(Transform t, float to, float dur, Ease e) { Real++; return DOTween.To(() => t.position.x, x => t.MoveX(x), to, dur).SetEase(e).Done(); }
        private static Tween RealPosY(Transform t, float to, float dur, Ease e) { Real++; return DOTween.To(() => t.position.y, y => t.MoveY(y), to, dur).SetEase(e).Done(); }
        private static Tween RealScale(Transform t, Vector3 to, float dur, Ease e, AxisConstraint ax) { Real++; return t.DOScale(to, dur).SetEase(e).SetOptions(ax).Done(); }

        private static Rec lastNew;
        // 꺼진 DOTween 객체(모드 표). AccessTools.CreateInstance 는 부를 때마다 생성자를 리플렉션으로 찾아 하나 약 2us 였다 (효과 하나에 7천 개).
        private static Func<Tween> factory;
        internal static Tween NewProxy()
        {
            if (factory == null)
            {
                try
                {
                    var ctor = typeof(TweenerCore<float, float, FloatOptions>).GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
                    var dm = new System.Reflection.Emit.DynamicMethod("StutterFix_NewFloorProxy", typeof(Tween), Type.EmptyTypes, typeof(FloorAnim).Module, true);
                    var il = dm.GetILGenerator();
                    il.Emit(System.Reflection.Emit.OpCodes.Newobj, ctor);
                    il.Emit(System.Reflection.Emit.OpCodes.Ret);
                    factory = (Func<Tween>)dm.CreateDelegate(typeof(Func<Tween>));
                }
                catch { factory = () => AccessTools.CreateInstance<TweenerCore<float, float, FloatOptions>>(); }
            }
            return factory();
        }
        private static Rec New(scrFloor f, Transform tt, Dictionary<global::TweenType, Tween> mt, int key, global::TweenType tk, Tween old, ref Ctx c)
        {
            // 같은 칸의 끝난 표를 다시 쓴다 (방금 Kill(true) 로 끝냈거나 이미 끝난 것). 기록이 목록에서 빠졌으면 기록도 다시 쓴다.
            Rec oldR = (object)old == null ? null : old.id as Rec; Rec r;
            bool reuseProxy = oldR != null && !oldR.Running && (!Watch || oldR.Shadow == null);
            if (reuseProxy && !oldR.InList && ReferenceEquals(oldR.F, f) && oldR.Key == key)
            {
                r = oldR; Reused++;
                r.Pos = 0f; r.Started = false; r.Running = true; r.Stepped = false;
                r.Shadow = null; r.SDone = false; r.SStepped = false;
            }
            else { r = AnimPool.Floor(); r.F = f; r.T = tt; r.Key = key; }
            r.Pos = c.Start;
            r.Dur = c.Dur; r.E = c.Ease; r.Over = c.Over; r.Period = c.Period;
            if (reuseProxy) r.Proxy = old;
            else
            {
                r.Proxy = AnimPool.Proxy();
                if (Prof) pNewObj++;
            }
            r.Proxy.id = r;
            mt[tk] = r.Proxy;
            recs.Add(r); r.InList = true; Created++;
            if (recs.Count > Peak) Peak = recs.Count;
            lastNew = r;
#if DEV || AUTOTEST
            if (TileSim.Capturing) TileSim.Created(r);
#endif
            return r;
        }
        private static global::TweenType TT(int key)
        {
            switch (key)
            {
                case PX: return global::TweenType.PositionX;
                case PY: return global::TweenType.PositionY;
                case ROT: return global::TweenType.Rotation;
                case SX: return global::TweenType.ScaleX;
                case SY: return global::TweenType.ScaleY;
                default: return global::TweenType.Opacity;
            }
        }

        // ── 개발자용 짝 ──
        private static long sampleCounter;
        private static void MaybeShadow()
        {
            var n = lastNew; lastNew = null;
            if (n == null || !Watch || n.Pos != 0f || (++sampleCounter & (Edition.Dev ? 63 : 3)) != 0) return;
            MakeShadow(n);
        }
        private static void MakeShadow(Rec r)   // 따로 둔다: 람다가 r 을 잡아, 한 함수에 있으면 타일 애니메이션마다 담는 객체가 생겼다
        {
            switch (r.Key)
            {
                case PX: r.Shadow = DOTween.To(() => r.Started ? r.FStart : r.T.position.x, v => { r.SF = v; r.SStepped = true; }, r.FEnd, r.Dur).SetEase(r.E).OnComplete(() => r.SDone = true); break;
                case PY: r.Shadow = DOTween.To(() => r.Started ? r.FStart : r.T.position.y, v => { r.SF = v; r.SStepped = true; }, r.FEnd, r.Dur).SetEase(r.E).OnComplete(() => r.SDone = true); break;
                case ROT: r.Shadow = DOTween.To(() => r.Started ? r.FStart : r.F.tweenRot.z, v => { r.SF = v; r.SStepped = true; }, r.FEnd, r.Dur).SetEase(r.E).OnComplete(() => r.SDone = true); break;
                case OPA: r.Shadow = DOTween.To(() => r.Started ? r.FStart : r.F.opacity, v => { r.SF = v; r.SStepped = true; }, r.FEnd, r.Dur).SetEase(r.E).OnComplete(() => r.SDone = true); break;
                case COL: r.Shadow = DOTween.To(() => r.CStart, v => { r.SC = v; r.SStepped = true; }, r.CEnd, r.Dur).SetEase(r.E).OnComplete(() => r.SDone = true); break;
                case SX: case SY:
                    r.Shadow = DOTween.To(() => r.Started ? r.VStart : r.T.localScale, v => { r.SV = v; r.SStepped = true; }, r.VEnd, r.Dur).SetEase(r.E)
                        .SetOptions(r.Key == SX ? AxisConstraint.X : AxisConstraint.Y).OnComplete(() => r.SDone = true);
                    break;
            }
        }

        // ── 진행 ──
        private static void Startup(Rec r)
        {
            r.Started = true;
            switch (r.Key)
            {
                case PX: r.FStart = r.T.position.x; break;
                case PY: r.FStart = r.T.position.y; break;
                case ROT: r.FStart = r.F.tweenRot.z; break;
                case OPA: r.FStart = r.F.opacity; break;
                case COL: r.CChange = r.CEnd - r.CStart; return;   // 시작 색은 만들 때의 색
                case SX: case SY:
                    r.VStart = r.T.localScale; r.VChange = r.VEnd - r.VStart;
#if DEV || AUTOTEST
                    if (TileSim.Capturing) TileSim.Started(r);
#endif
                    return;
            }
            r.FChange = r.FEnd - r.FStart;
#if DEV || AUTOTEST
            if (TileSim.Capturing) TileSim.Started(r);
#endif
        }
        // setter (+ 회전은 OnUpdate). DOTween FloatPlugin: 시작 + 변화 x 이징 / Vector3Plugin 축 제한: getter() 의 그 축만 바꿔 setter
        private static void Apply(Rec r, float pos)
        {
#if DEV || AUTOTEST
            long evalStamp = TileCost.EvalBegin();
#endif
            float e = ZeroTween.Eval(r.E, pos, r.Dur, r.Over, r.Period);
#if DEV || AUTOTEST
            TileCost.EvalEnd(evalStamp);
#endif
            switch (r.Key)
            {
                case PX: { float v = r.FStart + r.FChange * e; r.FLast = v; var p = r.T.position; r.T.position = new Vector3(v, p.y, p.z); break; }
                case PY: { float v = r.FStart + r.FChange * e; r.FLast = v; var p = r.T.position; r.T.position = new Vector3(p.x, v, p.z); break; }
                case ROT: { float v = r.FStart + r.FChange * e; r.FLast = v; r.F.tweenRot.z = v; r.T.eulerAngles = r.F.tweenRot; break; }
                case OPA: { float v = r.FStart + r.FChange * e; r.FLast = v; r.F.opacity = v; break; }
                case COL: { var c = r.CStart; c.r += r.CChange.r * e; c.g += r.CChange.g * e; c.b += r.CChange.b * e; c.a += r.CChange.a * e; r.CLast = c; r.F.SetColor(c); break; }
                case SX: { var s = r.T.localScale; s.x = r.VStart.x + r.VChange.x * e; r.VLast = s; r.T.localScale = s; break; }
                case SY: { var s = r.T.localScale; s.y = r.VStart.y + r.VChange.y * e; r.VLast = s; r.T.localScale = s; break; }
            }
        }
#if DEV || AUTOTEST
        internal static string Kinds()
        {
            var n = new Dictionary<string, int>(); int off = 0, inactive = 0;
            foreach (var r in recs) { if (!r.Running) { off++; continue; } if (r.F && !r.F.gameObject.activeInHierarchy) inactive++; string s = (r.Key == PX ? "X" : r.Key == PY ? "Y" : r.Key == ROT ? "회전" : r.Key == OPA ? "투명도" : r.Key == SX ? "크기X" : r.Key == COL ? "색" : "크기Y") + "/" + r.E; n.TryGetValue(s, out int c); n[s] = c + 1; }
            string t = "타일 기록 " + recs.Count + " 멈춤 " + off + " 꺼진 타일 " + inactive; foreach (var x in n) t += " | " + x.Key + " " + x.Value; return t;
        }
#endif
        private static void Step(Rec r, float td)
        {
            if (!r.Started) Startup(r);
            float to = r.Pos + td;
            bool done = false;
            if (to >= r.Dur) { to = r.Dur; done = true; }
            r.Pos = to;
            r.Stepped = true;
            Apply(r, to);
            if (done) { r.Running = false; Completed++; }
#if DEV || AUTOTEST
            if (TileSim.Capturing) TileSim.Stepped(r);
#endif
        }
#if DEV || AUTOTEST
        internal static void Plain(int from, int count, float td) { for (int i = from; i < count; i++) { var r = recs[i]; if (r.Running) Step(r, td); } }   // (AnimStep 대조)
#endif
        private static void Complete(Rec r)
        {
            if (!r.Running) return;
            if (!r.Started) Startup(r);
            r.Pos = r.Dur;
            r.Running = false;
            r.Stepped = true;
            try { Apply(r, r.Dur); }
            catch (Exception ex) { Error(ex); }
#if DEV || AUTOTEST
            if (TileSim.Capturing) TileSim.Completed(r);
#endif
            if (r.Shadow != null && r.Shadow.active) { try { r.Shadow.Complete(true); } catch { } }
        }

        public static bool KillPrefix(Tween t, bool complete)
        {
            if ((object)t == null) return true;
            var r = t.id as Rec;
            if (r == null) return true;
            if (complete) { if (r.Running) Killed++; Complete(r); }
            else if (r.Running)
            {
                r.Running = false; Dropped++;
#if DEV || AUTOTEST
                if (TileSim.Capturing) TileSim.Cancelled(r);
#endif
                if (r.Shadow != null) r.Shadow.Kill(false);
            }
            return false;
        }
        public static bool CompletePrefix(Tween t)
        {
            if ((object)t == null) return true;
            var r = t.id as Rec;
            if (r == null) return true;
            if (r.Running) { Killed++; Complete(r); }
            return false;
        }
        public static void PlayingPrefix() { HitMeterNap.WakeAll(); if (jobs.Count > 0) Flush(); }
        public static void PlayingPostfix(List<Tween> __0, ref List<Tween> __result)
        {
            int n = 0;
            for (int i = 0; i < recs.Count; i++) if (recs[i].Running) n++;
            if (n == 0) return;
            if (__0 != null) AddRunning(__0);
            if (__result == null) __result = __0 ?? AddRunning(new List<Tween>(n));
            else if (!ReferenceEquals(__result, __0)) AddRunning(__result);
            Listed += n;
        }
        private static List<Tween> AddRunning(List<Tween> list)
        {
            for (int i = 0; i < recs.Count; i++) if (recs[i].Running) list.Add(recs[i].Proxy);
            return list;
        }
        public static void KillAllPrefix(bool complete)
        {
            if (jobs.Count > 0) Flush();
            if (recs.Count == 0) return;
            var copy = recs.ToArray();
            foreach (var r in copy)
            {
                if (complete) Complete(r);
                else if (r.Running)
                {
                    r.Running = false; Dropped++;
#if DEV || AUTOTEST
                    if (TileSim.Capturing) TileSim.Cancelled(r);
#endif
                }
                r.InList = false;
            }
            recs.Clear();
        }
        internal static void DropAll() { jobs.Clear(); KillAllPrefix(false); }
        internal static void FinishAll() { KillAllPrefix(true); }

        public static void UpdatePrefix()
        {
#if DEV || AUTOTEST
            if (FrameCompare.Paused) return;
#endif
            if (DisplayPace.Light) return;
#if DEV || AUTOTEST
            if (TileSim.Capturing) TileSim.BeginFrame(recs, false);
#endif
            if (jobs.Count > 0) SplitTick();
            if (recs.Count == 0)
            {
                LastFrameMs = 0; AddElapsed();
#if DEV || AUTOTEST
                if (TileSim.Capturing) TileSim.EndFrame(recs, 0f);
#endif
                return;
            }
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            float dt = (DOTween.useSmoothDeltaTime ? Time.smoothDeltaTime : Time.deltaTime) * DOTween.timeScale;
            dt = DisplayPace.TakeDt(dt);
            float td = dt * 1f;
            Frames++;
            AddElapsed();
            bool whole = false; if (!(td < 1E-06f && td > -1E-06f))
            {
                whole = !Edition.Dev;
#if DEV || AUTOTEST
                whole = whole && !TileSim.Capturing;
#endif
                whole = whole && AnimStep.BeginTiles(recs, td); int hold = 0, ahead = !whole && recs.Count >= 24 && TightLate.FloorsOk ? 0 : int.MaxValue;
                for (int i = 0; i < recs.Count; i++)
                {
                    if (whole && i >= hold) { i = AnimStep.Tiles(recs, i); if (i >= recs.Count) break; hold = i + AnimStep.Run; }
                    if (i >= ahead) { ahead = i + 16; TightLate.AheadFloorRecs(recs, i, Math.Min(16, recs.Count - i)); }
                    var r = recs[i];
                    if (!r.Running) { if (whole) AnimStep.Ended(i); continue; }
                    Steps++;
                    try { Step(r, td); }
                    catch (Exception ex) { r.Running = false; Error(ex); }
                    if (whole && !r.Running) AnimStep.Ended(i);
                }
                if (whole) Steps += AnimStep.EndTiles(recs);
            }
            if (!Watch) { if (whole) Pack(); else Compact(); }
            LastFrameMs = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            UpdateMs += LastFrameMs;
#if DEV || AUTOTEST
            if (TileSim.Capturing) TileSim.EndFrame(recs, td);
#endif
        }

#if DEV || AUTOTEST
        internal static List<Rec> SimRecords() { return recs; }
        internal static bool SimDefaultPath() { return jobs.Count == 0; }
#endif

        // 남은 타일의 애니메이션이 이번 갱신까지 지났어야 할 시간 (DOTween 과 같은 dt, 너무 작으면 진행 안 함)
        private static void AddElapsed()
        {
            if (jobs.Count == 0) return;
            float td = (DOTween.useSmoothDeltaTime ? Time.smoothDeltaTime : Time.deltaTime) * DOTween.timeScale;
            if (td < 1E-06f && td > -1E-06f) return;
            for (int i = 0; i < jobs.Count; i++) jobs[i].Elapsed += td;
        }

        public static void UpdatePostfix()
        {
#if DEV || AUTOTEST
            if (FrameCompare.Paused) return;
#endif
            if (!Watch || recs.Count == 0) return;
            for (int i = 0; i < recs.Count; i++)
            {
                var r = recs[i];
                if (r.Shadow == null) { r.Stepped = false; continue; }
                if (r.Stepped || r.SStepped)
                {
                    VerifySteps++;
                    string diff = null;
                    if (r.Stepped != r.SStepped) diff = "진행한 프레임이 다름 (모드 " + r.Stepped + ", DOTween " + r.SStepped + ")";
                    else if (r.Key == SX) { if (B(r.VLast.x) != B(r.SV.x)) diff = "크기X " + r.VLast.x.ToString("R") + " / " + r.SV.x.ToString("R"); }
                    else if (r.Key == SY) { if (B(r.VLast.y) != B(r.SV.y)) diff = "크기Y " + r.VLast.y.ToString("R") + " / " + r.SV.y.ToString("R"); }
                    else if (r.Key == COL) { if (B(r.CLast.r) != B(r.SC.r) || B(r.CLast.g) != B(r.SC.g) || B(r.CLast.b) != B(r.SC.b) || B(r.CLast.a) != B(r.SC.a)) diff = "색 " + r.CLast.ToString("R") + " / " + r.SC.ToString("R"); }
                    else if (B(r.FLast) != B(r.SF)) diff = "키 " + r.Key + " " + r.FLast.ToString("R") + " / " + r.SF.ToString("R");
                    if (diff == null && (!r.Running) != r.SDone) diff = "끝난 프레임이 다름 (모드 " + (!r.Running) + ", DOTween " + r.SDone + ")";
                    if (diff != null) { VerifyMismatch++; if (First.Length < 600) First += " [" + diff + ", 위치 " + r.Pos.ToString("R") + "/" + r.Dur.ToString("R") + "]"; }
                }
                r.Stepped = false; r.SStepped = false;
                if (!r.Running) { VerifyN++; if (r.Shadow.active) r.Shadow.Kill(false); r.Shadow = null; }
            }
            Compact();
        }
        private static int B(float f) { return InstantMove.Bits(f); }

        private static void Pack()   // DecoAnim.Pack 과 같다
        {
            int dead = AnimStep.Dead(out var at); if (dead == 0) return;
#if DEV || AUTOTEST
            List<Rec> want = null; if (AnimStep.Verify) { want = new List<Rec>(recs.Count); foreach (var r in recs) if (r.Running) want.Add(r); }
#endif
            var a = ListPack<Rec>.Items(recs); int n = recs.Count, w = 0, from = 0;
            for (int k = 0; k < dead; k++) { int i = at[k]; a[i].InList = false; if (i > from) w = ListPack<Rec>.Move(a, from, i, w); from = i + 1; }
            w = ListPack<Rec>.Move(a, from, n, w); if (w < n) recs.RemoveRange(w, n - w);
#if DEV || AUTOTEST
            if (want != null) AnimStep.Packed(want, recs);
#endif
        }
        private static void Compact()
        {
#if DEV || AUTOTEST
            List<Rec> want = null; if (AnimStep.Verify) { want = new List<Rec>(recs.Count); foreach (var r in recs) if (r.Running || r.Shadow != null) want.Add(r); }
#endif
            var a = ListPack<Rec>.Items(recs); int n = recs.Count, w = 0, from = 0;
            for (int i = 0; i < n; i++)
            {
                var r = a[i]; if (r.Running || r.Shadow != null) continue;
                r.InList = false; if (i > from) w = ListPack<Rec>.Move(a, from, i, w); from = i + 1;
            }
            w = ListPack<Rec>.Move(a, from, n, w); if (w < n) recs.RemoveRange(w, n - w);
#if DEV || AUTOTEST
            if (want != null) AnimStep.Packed(want, recs);
#endif
        }

        private static void Error(Exception ex)
        {
            Errors++;
            if (First.Length < 600) First += " [예외: " + ex.GetType().Name + " " + ex.Message + "]";
        }

        internal static string Summary()
        {
            if (Effects == 0 && Fallbacks == 0) return "";
            string s = string.Format(" | 타일 이동 애니메이션 직접 처리: 효과 {0}개(타일 {1}개, 시작에 쓴 시간 {2:F0}ms), 원래 코드로 {3}개 [곡 시작 직후 {4}, 길이 음수 {5}, 기타 {6}], 만든 것 {7}개(동시 최대 {8}, 다시 씀 {9}, 겹쳐서 진짜 DOTween {10}), 끝까지 감 {11}, 끊겨서 완료 {12}, 버림 {13}, 갱신 {14:F0}ms ({15}프레임), 게임이 멈출 때 넘겨준 것 {16}{17}",
                Effects, Tiles, StartMs, Fallbacks, whyNot[0], whyNot[1], whyNot[2], Created, Peak, Reused, Real, Completed, Killed, Dropped, UpdateMs, Frames, Listed, Errors > 0 ? ", 예외 " + Errors : "");
            if (ZeroEffects > 0) s += string.Format(", 길이 0 효과 {0}개(바로 쓴 값 {1}개)", ZeroEffects, ZeroWrites);
            if (SplitEffects > 0) s += string.Format(", (저사양) 나눠 처리한 효과 {0}개(미룬 타일 {1}개, 다른 효과가 건드려 먼저 만든 것 {3}개, 남은 것을 한꺼번에 끝냄 {2}번)", SplitEffects, SplitDeferred, SplitFlushes, SplitPulled);
            if (Edition.Dev) s += " (검증: 진짜 DOTween 과 나란히 " + VerifyN + "개, 프레임 " + VerifySteps + "번 중 다름 " + VerifyMismatch + ", 길이 0 은 원래 코드 결과와 " + ZeroChecked + "번 비교 중 다름 " + ZeroMismatch + First + ")";
            else if (First.Length > 0) s += First;
            return s;
        }
        internal static void ResetStats() { Effects = Fallbacks = Tiles = Created = Completed = Killed = Dropped = Frames = Steps = Reused = Real = VerifyN = VerifySteps = VerifyMismatch = Errors = Listed = 0; ZeroEffects = ZeroWrites = ZeroChecked = ZeroMismatch = 0; SplitEffects = SplitDeferred = SplitFlushes = SplitPulled = 0; Peak = 0; UpdateMs = StartMs = 0; First = ""; Array.Clear(whyNot, 0, whyNot.Length); }
    }
}
