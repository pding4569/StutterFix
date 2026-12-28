using System;
using System.Reflection;
using DG.Tweening;
using DG.Tweening.Core;
using DG.Tweening.Core.Easing;
using DG.Tweening.Plugins.Options;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    // 판정 오차 막대 눈금이 사라지는 동안의 중간 프레임을 모드가 한 번에 계산한다 (2026-12-29).
    // 눈금은 최대 60개가 3초 동안 떠 있어 무거운 구간마다 프레임당 17~27us 를 DOTween 의 틀(DoGoto, ApplyTween, EvaluateAndApply, 이징, 대리자)에 썼다.
    // DOTween 객체는 원래대로 만들고 목록에도 그대로 둔다: 첫 갱신(시작값 읽기)과 마지막 갱신(끝값, 끝남, OnKill)은 DOTween 이 한다.
    // 그 사이에는 isPlaying 만 꺼서 DOTween 이 지나가게 하고, 같은 dt 로 같은 식(InQuad)을 계산해 같은 곳에 쓴다. 자리(position)도 매번 적어 두므로
    // 누가 언제 끊거나(ID, KillAll) 다시 틀어도 원래와 같은 상태에서 이어진다.
    internal static class HitMeterNap
    {
        internal static bool Enabled = true, Installed; internal static long Naps, Steps, Ends, Left, Woken; internal static string Why = "";
        struct Rec { internal TweenerCore<Color, Color, ColorOptions> T; internal DOSetter<Color> Set; internal HitMeterShaderAlpha.Entry Slot; internal CanvasRenderer R; internal float A0, From, Change, Pos, Dur, Scale; internal bool Nap;
#if DEV || AUTOTEST
            internal Shade S;
#endif
        }
        static Rec[] recs = new Rec[128]; static int count;
        static AccessTools.FieldRef<Tween, bool> active, playing, startup, delayDone, backwards, inverted, sequenced, independent; static AccessTools.FieldRef<Tween, float> position, duration; static AccessTools.FieldRef<Tween, int> loops, doneLoops;
        static AccessTools.FieldRef<Tween, Ease> ease; static AccessTools.FieldRef<Tween, EaseFunction> customEase; static AccessTools.FieldRef<Tween, UpdateType> updateType;

        internal static void Install(Harmony h)
        {
            try
            {
                Type t = typeof(Tween); active = Ref<bool>(t, "<active>k__BackingField"); playing = Ref<bool>(t, "isPlaying"); startup = Ref<bool>(t, "startupDone"); delayDone = Ref<bool>(t, "delayComplete"); backwards = Ref<bool>(t, "isBackwards");
                inverted = Ref<bool>(t, "isInverted"); sequenced = Ref<bool>(t, "isSequenced"); independent = Ref<bool>(t, "isIndependentUpdate"); position = Ref<float>(t, "<position>k__BackingField"); duration = Ref<float>(t, "duration");
                loops = Ref<int>(t, "loops"); doneLoops = Ref<int>(t, "completedLoops"); ease = Ref<Ease>(t, "easeType"); customEase = Ref<EaseFunction>(t, "customEase"); updateType = Ref<UpdateType>(t, "updateType");
                var up = AccessTools.Method(TypeNames.Find("DG.Tweening.Core.TweenManager"), "Update", new[] { typeof(UpdateType), typeof(float), typeof(float) });
                if (up == null) { Why = "TweenManager.Update 없음"; Lg.I("[오차 막대] 눈금 묶어 계산 안 함: " + Why); return; }
                h.Hook(up, prefix: new HarmonyMethod(typeof(HitMeterNap), nameof(Step)) { priority = Priority.Last });
                Installed = true;
            }
            catch (Exception ex) { Why = ex.Message; Lg.I("[오차 막대] 눈금 묶어 계산 안 함: " + ex.Message); }
        }
        static AccessTools.FieldRef<Tween, F> Ref<F>(Type t, string name) { var f = AccessTools.Field(t, name); if (f == null || f.FieldType != typeof(F)) throw new MissingFieldException(t.Name, name); return AccessTools.FieldRefAccess<Tween, F>(f); }

        internal static void Add(TweenerCore<Color, Color, ColorOptions> t, HitMeterShaderAlpha.Entry slot, CanvasRenderer r, float a0)
        {
            if (!Installed || !Enabled) return; if (count == recs.Length) Array.Resize(ref recs, count * 2);
            var rec = new Rec { T = t, Set = t.setter, Slot = slot, R = r, A0 = a0 };
#if DEV || AUTOTEST
            if (Verify) rec.S = new Shade(t.endValue, t.getter(), duration(t));
#endif
            recs[count++] = rec;
        }

        static bool Take(ref Rec r)
        {
            var t = r.T;
            if (loops(t) != 1 || doneLoops(t) != 0 || backwards(t) || inverted(t) || sequenced(t) || independent(t) || !delayDone(t) || updateType(t) != UpdateType.Normal || ease(t) != Ease.InQuad || customEase(t) != null
                || t.plugOptions.alphaOnly || t.isRelative || t.onUpdate != null || t.onStepComplete != null || !(duration(t) > 0f) || !(position(t) < duration(t))) return false;
            r.From = t.startValue.a; r.Change = t.changeValue.a; r.Pos = position(t); r.Dur = duration(t); r.Scale = t.timeScale; playing(t) = false; r.Nap = true; Naps++; return true;
        }

        public static void Step(UpdateType updateType, float deltaTime)
        {
            if (count == 0 || updateType != UpdateType.Normal) return;
#if DEV || AUTOTEST
            if (Verify) Check();
#endif
            int keep = 0;
            for (int i = 0; i < count; i++)
            {
                ref Rec r = ref recs[i]; var t = r.T;
                if (!active(t) || !ReferenceEquals(t.setter, r.Set)) { Left++; continue; }   // 끊겼다(객체가 다시 쓰였을 수도 있다)
                if (!r.Nap)
                {
                    if (startup(t) && (!playing(t) || !Take(ref r))) { Left++; continue; }   // 모양이 다르면 끝까지 DOTween 이 한다
                    if (!r.Nap) { if (keep != i) recs[keep] = r; keep++; continue; }
                }
                else if (playing(t)) { Woken++; continue; }   // 누가 다시 틀었다: 자리는 맞춰져 있다
                float d = deltaTime * r.Scale;
                if (d < 1E-06f && d > -1E-06f) { if (keep != i) recs[keep] = r; keep++; continue; }
                float p = r.Pos + d;
                if (!(p > 0f) || p >= r.Dur) { playing(t) = true; Ends++; continue; }   // 마지막 갱신은 바로 뒤에 DOTween 이
                r.Pos = p; position(t) = p; double q = (double)p / r.Dur; float e = (float)(q * (float)q);   // EaseManager 의 (time /= duration) * time 과 비트까지 같게: Mono 는 앞의 값은 double 로 둔 채, 다시 읽은 time 은 float 로 곱한다
#if DEV || AUTOTEST
                if (Bend && (Steps % 50) == 0) e *= 1.00001f;
                float now = (float)(r.From + (double)r.Change * e); if (r.S != null) { r.S.Mine = now; r.S.Fresh = true; }
#else
                float now = (float)(r.From + (double)r.Change * e);
#endif
                if (!HitMeterFade.ProbeNoAlpha) HitMeterShaderAlpha.Write(r.Slot, r.R, now / r.A0); Steps++;
                if (keep != i) recs[keep] = r; keep++;
            }
            for (int i = keep; i < count; i++) recs[i] = default(Rec); count = keep;
        }
        // 게임이 '지금 도는 것' 목록을 달라고 할 때와 끌 때: 모두 DOTween 에 돌려준다
        internal static void WakeAll()
        {
            for (int i = 0; i < count; i++) { if (recs[i].Nap && active(recs[i].T) && ReferenceEquals(recs[i].T.setter, recs[i].Set)) { playing(recs[i].T) = true; Woken++; } recs[i] = default(Rec); } count = 0;
        }
        internal static string State()
        {
            string s = (Installed ? Enabled ? "켬" : "끔" : "안 함 " + Why) + ", 맡음 " + Naps + ", 계산 " + Steps + ", 끝까지 " + Ends + ", 도중에 끊김 " + Left + ", 돌려줌 " + Woken + ", 지금 " + count;
#if DEV || AUTOTEST
            s += " | 대조 " + Checked + " 다름 " + Wrong + " (자리부터 다름 " + WrongAt + ")";
#endif
            return s;
        }
#if DEV || AUTOTEST
        // 시험: 같은 값의 진짜 DOTween 을 나란히 돌려 매 프레임 비트까지 견준다
        internal static bool Verify, Bend; internal static long Checked, Wrong, WrongAt; static int WrongLines; internal static string WrongText = ""; static string Bits(float f) { return BitConverter.ToInt32(BitConverter.GetBytes(f), 0).ToString("X8"); }
        internal sealed class Shade
        {
            internal Color C; internal float Mine; internal bool Fresh; internal Tween T;
            internal Shade(Color end, Color start, float dur) { C = start; T = DOTween.To(() => C, x => C = x, end, dur).SetEase(Ease.InQuad); }
        }
        static void Check()
        {
            for (int i = 0; i < count; i++) { var s = recs[i].S; if (s == null || !s.Fresh) continue; s.Fresh = false; Checked++; if (BitConverter.ToInt32(BitConverter.GetBytes(s.C.a), 0) != BitConverter.ToInt32(BitConverter.GetBytes(s.Mine), 0)) { Wrong++; if (position(s.T) != recs[i].Pos) WrongAt++; if (WrongLines++ < 40) Lg.W("[눈금 어긋남] " + Bits(s.C.a) + " " + Bits(s.Mine) + " " + Bits(recs[i].Pos) + " " + Bits(position(s.T)) + " " + Bits(recs[i].Dur) + " " + Bits(duration(s.T)) + " " + Bits(recs[i].From) + " " + Bits(recs[i].Change) + " " + Bits(((TweenerCore<Color, Color, ColorOptions>)s.T).changeValue.a)); } }
        }
#endif
    }
}
