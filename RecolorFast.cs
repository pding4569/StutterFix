using System;
using System.Collections.Generic;
using DG.Tweening;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    // 화면 밖 타일의 색 바꾸기를 한 함수에서: 원래 반복문은 타일마다 묶음 객체를 만들고 UpdateAngle·SetTrackStyle·ColorFloor 를 차례로 부르며,
    // RecolorDefer 는 그 세 호출을 하나씩 가로채 미뤘다(타일 하나 약 1us, Lost Requiem 520초부터 재생에 27만 개 = 280ms).
    // 미룰 수 있는 타일이면 반복문 첫머리에서 같은 일(관리 값 쓰기 + 미룰 것 기록)을 한 번에 하고 다음 타일로 넘어간다.
    //
    // 원래 길로 보내는 것: 화면 안·자유 이동·모양 렌더러가 아닌 타일, 미룰 수 없는 색, 아직 안 끝난 애니메이션이 있는 타일(끊으면 색을 써서
    // 밀린 것을 먼저 적용하거나 타일이 다시 켜질 수 있다), 다른 모드가 세 함수나 효과를 바꾼 경우. 순서와 계산은 원래 코드와 같다.
    internal static partial class RecolorDefer
    {
        internal static bool Fast = true;
        internal static long FastTiles, FastBack;
        private static ffxRecolorFloorPlus ctx;   // 지금 값을 읽어 둔 효과. 효과를 드나들 때 지운다(길이가 실행 때마다 바뀔 수 있다)
        private static int cStep, cAhead;   // 메모리 미리 당기기: 다음에 당길 타일 번호
        private static bool ctxOk, cStyle, cTex, cScale, cType, cColor1, cColor2, cDur, cPulse, cLen, cGlow;
        private static List<scrFloor> cFloors; private static List<global::TweenType> cKinds;
        private static TrackStyle cStyleVal; private static Texture2D cTexVal; private static float cScaleVal, cDurVal, cLenVal, cGlowVal, cPitch, cLength, cTime;
        private static TrackColorType cTypeVal; private static Color cColor1Val, cColor2Val; private static TrackColorPulse cPulseVal; private static int cStart; private static Ease cEase;
        private static AccessTools.FieldRef<ffxRecolorFloorPlus, scrLevelMaker> makerRef;
        private static AccessTools.FieldRef<ffxRecolorFloorPlus, List<global::TweenType>> kindsRef;
        private static System.Reflection.MethodBase[] fastTargets;

        internal static void InstallFast(params System.Reflection.MethodBase[] targets)
        {
            makerRef = AccessTools.FieldRefAccess<ffxRecolorFloorPlus, scrLevelMaker>("levelMaker");
            kindsRef = AccessTools.FieldRefAccess<ffxRecolorFloorPlus, List<global::TweenType>>("tweenTypes");
            fastTargets = targets;
        }

        internal static void WarmChecks() { if (fastTargets != null) foreach (var m in fastTargets) PatchInfoCache.Get(m); }
        private static bool Begin(ffxRecolorFloorPlus e)
        {
            ctx = e; ctxOk = false;
            if (!Fast || !Enabled || !Installed || fastTargets == null || unsupportedNow || bypass || depth == 0 || ReferenceEquals(e.cond, null)) return false;
            foreach (var m in fastTargets)
            {
                var info = PatchInfoCache.Get(m); if (info == null) continue;
                foreach (var o in info.Owners) if (!Foreign.Ours(o) && Foreign.Yield("타일 색 빠른 길", m, o)) return false;
            }
            var lm = makerRef(e); if (ReferenceEquals(lm, null)) return false;
            cFloors = lm.listFloors; cKinds = kindsRef(e); if (cFloors == null || cKinds == null) return false;
            cStyleVal = e.style; cTex = e.usedTrackTexture && !string.IsNullOrEmpty(e.trackTexture); cScale = e.usedTrackTextureScale; cScaleVal = e.trackTextureScale; cStyle = e.usedStyle;
            if (cTex) { TextureManager.CustomTexture t; cTexVal = scrDecorationManager.instance.imageHolder.customTextures.TryGetValue(e.trackTexture, out t) && t != null ? t.texture : null; }
            cType = e.usedColorType; cTypeVal = e.colorType; cStart = e.start; cColor1 = e.usedColor1; cColor1Val = e.color1; cColor2 = e.usedColor2; cColor2Val = e.color2;
            cDur = e.usedColorAnimDuration; cDurVal = e.colorAnimDuration; cPulse = e.usedPulseType; cPulseVal = e.pulseType; cLen = e.usedPulseLength; cLenVal = e.pulseLength;
            cGlow = e.usedGlowMult; cGlowVal = e.glowMult; cLength = e.duration; cEase = e.ease;
            cPitch = e.cond.song.pitch; cTime = Time.time;
            e.enabled = false;   // 원래는 타일마다
            SlowOf = e; Slow.Clear(); cStep = 1 + e.gapLength; cAhead = cStep > 0 && e.start >= 0 && (e.end - e.start) / cStep >= 8 && TightLate.FloorsOk ? e.start : int.MaxValue;
            return ctxOk = true;
        }

        internal static bool Finished(Tween t)
        {
            if ((object)t == null || ReferenceEquals(t, FloorAnim.Dead())) return true;
            if (t.active) return false;
            if (t.id == null) return true;
            var r = t.id as FloorAnim.Rec; if (r != null) return !r.Running;
            return t.id is DecoAnim.Rec d && !d.Running && d.BatchSlot < 0 && d.Engine == null;   // 자리가 남아 있으면 끊을 때 치우는 일이 있다
        }

        private static void GlowTween(scrFloor f) { f.moveTweens[global::TweenType.Glow] = DOTween.To(() => f.glowMultiplier, x => f.glowMultiplier = x, cGlowVal, cLength).SetEase(cEase).Done(); }

        // 지금 효과에서 원래 길로 간 타일 번호. 한 번에 처리한 타일은 끊을 애니메이션이 없음을 확인했고 새로 만들지도 않았다(지나간 효과일 때)
        internal static readonly List<int> Slow = new List<int>(); internal static ffxRecolorFloorPlus SlowOf;
        // 반복문 첫머리. 참이면 이 타일은 끝났다
        public static bool Tile(ffxRecolorFloorPlus e, int i)
        {
            if (Fill(e, i)) return true;
            if (!ReferenceEquals(SlowOf, e)) { SlowOf = e; Slow.Clear(); }
            Slow.Add(i); return false;
        }
        private static bool Fill(ffxRecolorFloorPlus e, int i)
        {
            if (!(ReferenceEquals(ctx, e) ? ctxOk : Begin(e))) return false;
            if (i >= cAhead) { cAhead = i + 16 * cStep; TightLate.AheadPaint(cFloors, i, e.end, cStep); }
            var f = cFloors[i];
            if (ReferenceEquals(f, null) || !TileCull.IsCulledAt(i, f) || f.freeroamArea != null || f.freeroamGenerated || !(f.floorRenderer is FloorMeshRenderer)) { FastBack++; return false; }
            var type = cType ? cTypeVal : f.specialColorType;
            if (!cType && !Supported(type)) { FastBack++; return false; }
            var moves = f.moveTweens;
            if (moves.Count > 0)
                for (int k = 0; k < cKinds.Count; k++) { Tween t; if (moves.TryGetValue(cKinds[k], out t) && !Finished(t)) { FastBack++; return false; } }

            f.styleNum = (int)cStyleVal;
            var p = Get(f); p.Angle = true;
            if (cTex) f.customTexture = cTexVal;
            if (cScale) f.customTextureScale = cScaleVal;
            if (cTex || cScale || cStyle) { p.Style = true; p.StyleVal = cStyleVal; p.Initial = false; p.Shadow = null; }

            int start = cType ? cStart : f.specialColorTypeStart;
            Paint(f, p, type, cColor1 ? cColor1Val : f.specialColor1, cColor2 ? cColor2Val : f.specialColor2, (cDur ? cDurVal : f.specialAnimDuration) / cPitch,
                cPulse ? cPulseVal : f.specialColorPulse, cLen ? cLenVal : f.specialPulseLength, start, cLength, cEase, cTime);
            if (cGlow && RecolorLean.Glow(true, e, f)) GlowTween(f);
            FastTiles++;
            return true;
        }
    }
}
