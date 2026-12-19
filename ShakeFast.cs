using System;
using System.Reflection;
using DG.Tweening;
using DG.Tweening.Core;
using DG.Tweening.Core.Easing;
using DG.Tweening.Core.Enums;
using DG.Tweening.Plugins.Core;
using DG.Tweening.Plugins.Options;
using HarmonyLib;
using UnityEngine;
using Random = UnityEngine.Random;

namespace StutterFix
{
    // 화면 흔들기(ShakeScreen) 시작할 때의 끊김 없애기.
    // 게임은 DOTween.Shake 로 흔들림 위치를 길이 x 세기만큼 미리 다 계산한다(DDONGSSADA 1555박 x 세기 3333: 한 프레임 16~20ms, 2026-12-20 표본 수집).
    // 배열도 다섯 번 만들고, 흔드는 동안 매 프레임 길이 배열을 처음부터 더해 가며 지금 칸을 찾는다.
    // 여기서는 시작할 때 난수만 원래와 같은 순서로 모두 뽑아 두고(난수 상태도 원래와 똑같이 끝난다), 위치는 그 칸을 화면에 쓸 때
    // 원래와 같은 식으로 계산한다. 칸은 지난 프레임 자리에서 이어 찾는다. 나온 값은 비트까지 같다(자동 시험 shaketest 가 진짜 DOTween 과 비교).
    internal static class ShakeFast
    {
        internal static bool Enabled = true;
        internal static long Fast, Original;
        internal static double MaxMs;
        private const int MinPoints = 64;   // 이보다 짧으면 원래 코드가 이미 싸다
        internal static bool Bypass, Managed;   // 시험: 원래 코드로 / 네이티브 없이
        private static FieldInfo startupMode, fromAllowed;
        private static object shakeMode;
        private static bool ready;

        internal static void Install(Harmony h)
        {
            MethodInfo target = null;
            foreach (var m in typeof(DOTween).GetMethods(BindingFlags.Static | BindingFlags.NonPublic))
                if (m.Name == "Shake" && m.GetParameters().Length == 10) target = m;
            startupMode = AccessTools.Field(typeof(Tween), "specialStartupMode");
            fromAllowed = AccessTools.Field(typeof(Tweener), "isFromAllowed") ?? AccessTools.Field(typeof(Tween), "isFromAllowed");
            if (target == null || startupMode == null || fromAllowed == null) { Lg.I("[흔들기] 게임 코드 모양이 달라 적용 안 함"); return; }
            shakeMode = Enum.Parse(startupMode.FieldType, "SetShake");
            UnityRandom.Check();
            h.Patch(target, prefix: new HarmonyMethod(typeof(ShakeFast), nameof(ShakePrefix)));
            ready = true;
        }

        private static bool ShakePrefix(DOGetter<Vector3> getter, DOSetter<Vector3> setter, float duration, Vector3 strength, int vibrato, float randomness,
            bool ignoreZAxis, bool vectorBased, bool fadeOut, ShakeRandomnessMode randomnessMode, ref TweenerCore<Vector3, Vector3[], Vector3ArrayOptions> __result)
        {
            if (!Enabled || !ready || Bypass || vectorBased || ignoreZAxis || randomnessMode != ShakeRandomnessMode.Full || !(duration > 0f)) return true;
            int n = (int)((float)vibrato * duration);
            if (n < MinPoints) { Original++; return true; }
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            var plugin = new Points(duration, strength.x, n, randomness, fadeOut);
            // 목표 배열은 한 칸짜리 자리 표시다: 값은 플러그인이 낸다.
            var t = DOTween.To(plugin, getter, setter, new Vector3[1], plugin.Total);
            if (t == null) { __result = null; return false; }
            // 풀에 돌아가면 다음 보통 흔들기가 이 플러그인을 물려받으므로(Tweener.Setup 은 남아 있는 플러그인을 다시 쓴다) 다시 쓰지 않게 한다.
            t.SetRecyclable(false);
            fromAllowed.SetValue(t, false);
            startupMode.SetValue(t, shakeMode);
            __result = t; Fast++;
            double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            if (ms > MaxMs) MaxMs = ms;
            return false;
        }

        // 흔들림 하나. Vector3ArrayPlugin 과 같은 순서·같은 식으로, 필요한 칸만 계산한다.
        internal sealed class Points : ABSTweenPlugin<Vector3, Vector3[], Vector3ArrayOptions>
        {
            private readonly int n;
            private readonly float duration; private float scale;
            private readonly bool fade;
            private readonly float[] until;        // 그 칸까지의 시간 합 (원래 반복문이 더하던 순서 그대로)
            private readonly float[] angle, turn;  // 난수로 정해지는 각도와 회전
            private readonly float[] size;         // 점점 줄어드는 흔들림(fadeOut)일 때만
            private readonly float flat;
            private Vector3 origin;                // 시작할 때의 값
            private int at;                        // 지난번에 찾은 칸
            private int cachedA = -1, cachedB = -1;
            private Vector3 valueA, valueB;

            internal float Total => until[n - 1];

            internal unsafe Points(float duration, float strength, int count, float randomness, bool fadeOut)
            {
                n = count; this.duration = duration; fade = fadeOut; flat = strength;
                until = new float[count]; angle = new float[count]; turn = new float[count];
                if (fadeOut) size = new float[count];
                if (UnityRandom.Known && !Managed)
                {
                    var state = Random.state;
                    fixed (float* u = until, a = angle, t = turn, z = size)
                        if (SfNative.Shake(duration, strength, count, randomness, fadeOut, (uint*)&state, u, a, t, z, out scale)) { Random.state = state; return; }
                }
                float sum = 0f;
                for (int i = 0; i < count; i++) { float step = Step(i); sum += step; }
                scale = duration / sum;
                float passed = 0f;
                for (int i = 0; i < count; i++) { float d = Length(i); passed += d; until[i] = passed; }
                if (fadeOut)
                {
                    float left = strength, less = strength / (float)count;
                    for (int i = 0; i < count; i++) { size[i] = left; left -= less; }
                }
                int last = count - 1; float low = 0f - randomness;
                if (UnityRandom.Known)
                {
                    var state = Random.state; uint* s = (uint*)&state;
                    uint a = s[0], b = s[1], c = s[2], d = s[3];
                    float deg = UnityRandom.Range(ref a, ref b, ref c, ref d, 0f, 360f);
                    for (int i = 0; i < last; i++)
                    {
                        if (i > 0) { float r = UnityRandom.Range(ref a, ref b, ref c, ref d, low, randomness); deg = deg - 180f + r; }
                        angle[i] = deg; turn[i] = UnityRandom.Range(ref a, ref b, ref c, ref d, low, randomness);
                    }
                    s[0] = a; s[1] = b; s[2] = c; s[3] = d; Random.state = state;
                }
                else
                {
                    float deg = Random.Range(0f, 360f);
                    for (int i = 0; i < last; i++)
                    {
                        if (i > 0) deg = deg - 180f + Random.Range(low, randomness);
                        angle[i] = deg; turn[i] = Random.Range(low, randomness);
                    }
                }
            }

            private float Step(int i)
            {
                float part = (float)(i + 1) / (float)n;
                return fade ? duration * part : duration / (float)n;
            }
            private float Length(int i) { float d = Step(i); d *= scale; return d; }

            private Vector3 Compute(int i)
            {
                if (i >= n - 1) return Vector3.zero + origin;
                float f = angle[i] * ((float)Math.PI / 180f), m = fade ? size[i] : flat;
                return Quaternion.AngleAxis(turn[i], Vector3.up) * new Vector3(m * Mathf.Cos(f), m * Mathf.Sin(f), 0f) + origin;
            }
            private Vector3 End(int i)
            {
                if (i == cachedA) return valueA;
                if (i == cachedB) return valueB;
                var v = Compute(i);
                cachedB = cachedA; valueB = valueA; cachedA = i; valueA = v;
                return v;
            }
            private Vector3 Start(int i) { return i == 0 ? origin : End(i - 1); }
            private Vector3 Change(int i) { return End(i) - Start(i); }

            // elapsed <= until[i] 인 첫 칸. 없으면 n
            private int Find(float elapsed)
            {
                int i = at;
                if (i > 0 && !(elapsed > until[i - 1])) i = 0;
                for (int k = 0; k < 16; k++, i++) if (i >= n || !(elapsed > until[i])) return i;
                int lo = i, hi = n;
                while (lo < hi) { int mid = (lo + hi) >> 1; if (elapsed > until[mid]) lo = mid + 1; else hi = mid; }
                return lo;
            }

            public override void Reset(TweenerCore<Vector3, Vector3[], Vector3ArrayOptions> t) { t.startValue = (t.endValue = (t.changeValue = null)); }
            public override void SetFrom(TweenerCore<Vector3, Vector3[], Vector3ArrayOptions> t, bool isRelative) { }
            public override void SetFrom(TweenerCore<Vector3, Vector3[], Vector3ArrayOptions> t, Vector3[] fromValue, bool setImmediately, bool isRelative) { }
            public override Vector3[] ConvertToStartValue(TweenerCore<Vector3, Vector3[], Vector3ArrayOptions> t, Vector3 value)
            { origin = value; cachedA = cachedB = -1; return new[] { value }; }
            // 흔들기는 시작할 때 isRelative / isSpeedBased 를 끄므로(SetPunch) 아래 둘은 불리지 않는다.
            public override void SetRelativeEndValue(TweenerCore<Vector3, Vector3[], Vector3ArrayOptions> t) { }
            public override float GetSpeedBasedDuration(Vector3ArrayOptions options, float unitsXSecond, Vector3[] changeValue) { return duration; }
            public override void SetChangeValue(TweenerCore<Vector3, Vector3[], Vector3ArrayOptions> t) { t.changeValue = new Vector3[1]; }

            public override void EvaluateAndApply(Vector3ArrayOptions options, Tween t, bool isRelative, DOGetter<Vector3> getter, DOSetter<Vector3> setter, float elapsed,
                Vector3[] startValue, Vector3[] changeValue, float total, bool usingInversePosition, int newCompletedSteps, UpdateNotice updateNotice)
            {
                Vector3 offset = Vector3.zero;
                if (t.hasLoops && Loops.Type(t) == LoopType.Incremental)
                {
                    int done = t.IsComplete() ? t.CompletedLoops() - 1 : t.CompletedLoops();
                    if (done > 0) offset = (Start(n - 1) + Change(n - 1) - Start(0)) * done;
                }
                Tween parent = Loops.Parent(t);
                if (parent != null && Loops.Type(parent) == LoopType.Incremental)
                {
                    int done = (Loops.Type(t) != LoopType.Incremental ? 1 : Loops.Count(t)) * (parent.IsComplete() ? parent.CompletedLoops() - 1 : parent.CompletedLoops());
                    if (done > 0) offset += (Start(n - 1) + Change(n - 1) - Start(0)) * done;
                }
                int i = Find(elapsed);
                float into, length;
                // 끝까지 더해도 넘치면 원래 반복문은 첫 칸에 전체 합과 마지막 길이를 넣은 채 끝난다. 그대로 따른다.
                if (i >= n) { i = 0; into = until[n - 1]; length = Length(n - 1); at = n - 1; }
                else { at = i; into = elapsed - (i == 0 ? 0f : until[i - 1]); length = Length(i); }
                float k = EaseManager.Evaluate(Loops.EaseOf(t), Loops.Custom(t), into, length, t.easeOvershootOrAmplitude, t.easePeriod);
                Vector3 start = Start(i), change = End(i) - start, v;
                switch (options.axisConstraint)
                {
                    case AxisConstraint.X: v = getter(); v.x = start.x + offset.x + change.x * k; if (options.snapping) v.x = (float)Math.Round(v.x); setter(v); return;
                    case AxisConstraint.Y: v = getter(); v.y = start.y + offset.y + change.y * k; if (options.snapping) v.y = (float)Math.Round(v.y); setter(v); return;
                    case AxisConstraint.Z: v = getter(); v.z = start.z + offset.z + change.z * k; if (options.snapping) v.z = (float)Math.Round(v.z); setter(v); return;
                }
                v.x = start.x + offset.x + change.x * k;
                v.y = start.y + offset.y + change.y * k;
                v.z = start.z + offset.z + change.z * k;
                if (options.snapping) { v.x = (float)Math.Round(v.x); v.y = (float)Math.Round(v.y); v.z = (float)Math.Round(v.z); }
                setter(v);
            }
        }

        // 트윈의 내부 값 읽기
        private static class Loops
        {
            private static readonly AccessTools.FieldRef<Tween, LoopType> type = AccessTools.FieldRefAccess<Tween, LoopType>("loopType");
            private static readonly AccessTools.FieldRef<Tween, int> count = AccessTools.FieldRefAccess<Tween, int>("loops");
            private static readonly AccessTools.FieldRef<Tween, bool> sequenced = AccessTools.FieldRefAccess<Tween, bool>("isSequenced");
            private static readonly AccessTools.FieldRef<Tween, Sequence> parent = AccessTools.FieldRefAccess<Tween, Sequence>("sequenceParent");
            private static readonly AccessTools.FieldRef<Tween, Ease> ease = AccessTools.FieldRefAccess<Tween, Ease>("easeType");
            private static readonly AccessTools.FieldRef<Tween, EaseFunction> custom = AccessTools.FieldRefAccess<Tween, EaseFunction>("customEase");
            internal static LoopType Type(Tween t) { return type(t); }
            internal static int Count(Tween t) { return count(t); }
            internal static Tween Parent(Tween t) { return sequenced(t) ? parent(t) : null; }
            internal static Ease EaseOf(Tween t) { return ease(t); }
            internal static EaseFunction Custom(Tween t) { return custom(t); }
        }

        // UnityEngine.Random 과 같은 난수(xorshift128)를 C# 에서. 켤 때 실제 유니티 결과와 비트까지 맞는지 보고, 다르면 유니티 함수를 그대로 부른다.
        private static unsafe class UnityRandom
        {
            internal static bool Known;
            internal static void Check()
            {
                Known = false;
                if (sizeof(Random.State) != 16) return;
                var saved = Random.state;
                try
                {
                    Random.InitState(20261220);
                    var state = Random.state; uint* s = (uint*)&state; uint a = s[0], b = s[1], c = s[2], d = s[3];
                    for (int i = 0; i < 4096; i++)
                    {
                        float lo = (i & 1) == 0 ? -90f : 0f, hi = (i & 1) == 0 ? 90f : 360f;
                        float theirs = Random.Range(lo, hi), mine = Range(ref a, ref b, ref c, ref d, lo, hi);
                        if (*(int*)&theirs != *(int*)&mine)
                        {
#if AUTOTEST
                            Lg.I("[흔들기] 난수 첫 다름 " + i + ": 유니티 " + (*(int*)&theirs).ToString("X8") + " 계산 " + (*(int*)&mine).ToString("X8") + " d=" + d.ToString("X8") + " 처음 상태 " + s[0].ToString("X8") + "/" + s[1].ToString("X8") + "/" + s[2].ToString("X8") + "/" + s[3].ToString("X8"));
#endif
                            return;
                        }
                    }
                    var end = Random.state; uint* e = (uint*)&end;
                    Known = e[0] == a && e[1] == b && e[2] == c && e[3] == d;
                }
                finally { Random.state = saved; if (!Known) Lg.I("[흔들기] 유니티 난수 식이 달라 유니티 함수를 그대로 사용"); }
            }
            internal static float Range(ref uint a, ref uint b, ref uint c, ref uint d, float min, float max)
            {
                uint t = a ^ (a << 11); a = b; b = c; c = d; d = d ^ (d >> 19) ^ t ^ (t >> 8);
                // Mono 는 중간 계산을 double 로 하므로, 유니티(C++ float)처럼 단계마다 float 로 반올림한다.
                float v = (float)((float)(int)(d & 0x7FFFFF) * 1.192093E-07f);
                float left = (float)((float)(1f - v) * max), right = (float)(v * min);
                return (float)(right + left);
            }
        }

#if AUTOTEST
        // 진짜 DOTween.Shake 와 같은 난수로 나란히 만들고, 같은 시각들로 옮겨 가며 나온 값을 비트로 비교한다.
        internal static unsafe string Verify()
        {
            if (!ready) return "SHAKE_VERIFY ready=False pass=False";
            var saved = Random.state; var rng = new System.Random(20261220); var sb = new System.Text.StringBuilder();
            long values = 0, diff = 0, stateDiff = 0, durationDiff = 0, kinds = 0; int largest = 466 * 667;
            // (길이 초, 세기, 진동수) - 시험 맵들의 흔들기와 경계값
            var cases = new[] { new[]{466.5f,.25f,667f}, new[]{466.5f,.12f,667f}, new[]{106f,.15f,667f}, new[]{115.2f,.25f,200f}, new[]{9.6f,5f,2000f}, new[]{233f,.15f,67f},
                new[]{307f,.35f,40f}, new[]{2.7f,.1f,2000f}, new[]{.65f,1f,100f}, new[]{.64f,1f,100f}, new[]{3.3f,10f,20f}, new[]{1.0001f,.4f,65f} };
            try
            {
                for (int way = 0; way < 2; way++)
                foreach (var c in cases)
                    for (int variant = 0; variant < 8; variant++)
                    {
                        bool fade = (variant & 1) != 0; Vector3 from = (variant & 2) != 0 ? new Vector3(.37f, -1.25f, .011f) : Vector3.zero;
                        int loops = variant < 4 ? 1 : 3; var loopType = variant == 5 || variant == 6 ? LoopType.Incremental : LoopType.Yoyo;
                        kinds++; Managed = way == 1;
                        Random.InitState(rng.Next()); var seed = Random.state;
                        Vector3 va = from, vb = from;
                        GC.KeepAlive(seed);
                        Bypass = true; Tweener a; try { a = DOTween.Shake(() => from, x => va = x, c[0], c[1], (int)c[2], 90f, false, fade); } finally { Bypass = false; }
                        var endA = Random.state; Random.state = seed; long before = Fast;
                        Tweener b = DOTween.Shake(() => from, x => vb = x, c[0], c[1], (int)c[2], 90f, false, fade);
                        var endB = Random.state;
                        for (int i = 0; i < 4; i++) if (((uint*)&endA)[i] != ((uint*)&endB)[i]) { stateDiff++; break; }
                        int n = (int)(c[2] * c[0]); if (n >= MinPoints && Fast == before) durationDiff++;
                        foreach (var t in new[] { a, b }) t.SetUpdate(UpdateType.Manual).SetAutoKill(false).SetLoops(loops, loopType).SetEase(Ease.InQuad).Pause();
                        float da = a.Duration(false), db = b.Duration(false); if (*(int*)&da != *(int*)&db) durationDiff++;
                        float all = da * loops, now = 0f;
                        int steps = n > 100000 ? 400 : 1500;   // 원래 쪽은 한 번마다 배열 전체를 훑는다
                        for (int i = 0; i < steps; i++)
                        {
                            if (i % 5 == 4) now = (float)(rng.NextDouble() * all);           // 아무 데나
                            else if (i == steps - 2) now = all; else if (i == steps - 1) now = 0f;
                            else now += (float)(rng.NextDouble() * (i % 3 == 0 ? .004 : .05)); // 프레임처럼 조금씩
                            if (now > all) now = all;
                            a.Goto(now); b.Goto(now); values++;
                            Vector3 pa = va, pb = vb;
                            if (*(int*)&pa.x != *(int*)&pb.x || *(int*)&pa.y != *(int*)&pb.y || *(int*)&pa.z != *(int*)&pb.z)
                            {
                                diff++;
                                if (diff <= 4) sb.Append("\n  다름 ").Append(string.Join("/", c)).Append(" 변형 ").Append(variant).Append(" t=").Append(now.ToString("R")).Append(" 원래 ").Append(va.ToString("R")).Append(" 새것 ").Append(vb.ToString("R"));
                            }
                        }
                        a.Complete(); b.Complete(); values++; if (va != vb) diff++;
                        a.Kill(); b.Kill();
                        // 다음 보통 흔들기(짧은 것)가 새 플러그인을 물려받지 않는지
                        if (c[2] == 20f) { Vector3 vs = from; var s = DOTween.Shake(() => from, x => vs = x, 1f, 1f, 10, 90f, false, false); s.SetUpdate(UpdateType.Manual); s.Goto(.5f); if (vs == from) diff++; s.Kill(); }
                    }
            }
            finally { Random.state = saved; Bypass = Managed = false; }
            // 걸린 시간: 원래 / C# / 네이티브 (가장 긴 흔들기, 7번의 중앙값)
            var ms = new double[3];
            for (int way = 0; way < 3; way++)
            {
                var took = new double[7];
                for (int i = 0; i < took.Length; i++)
                {
                    Bypass = way == 0; Managed = way == 1; GC.Collect();
                    long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                    var t = DOTween.Shake(() => Vector3.zero, x => { }, 466.5f, .25f, 667, 90f, false, false);
                    took[i] = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency; t.Kill();
                }
                Array.Sort(took); ms[way] = took[3];
            }
            Bypass = Managed = false; Random.state = saved;
            return "SHAKE_VERIFY cases=" + kinds + " values=" + values + " different=" + diff + " random_state_different=" + stateDiff + " duration_or_path_different=" + durationDiff
                + " own_random=" + UnityRandom.Known + " largest_points=" + largest + " native=" + SfNative.ShakeReady + " original_ms=" + ms[0].ToString("F2") + " managed_ms=" + ms[1].ToString("F2") + " native_ms=" + ms[2].ToString("F2")
                + " pass=" + (diff == 0 && stateDiff == 0 && durationDiff == 0) + sb;
        }
#endif
    }
}
