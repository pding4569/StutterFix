using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    // 파티클 장식(scrParticleDecoration).
    // 1) 변화 없는 갱신 건너뛰기 (기본 켜짐, 화면 동일)
    //    Update 가 매 프레임 파티클 모양 크기(shape.scale)와 시뮬레이션 속도(main.simulationSpeed = 속도 x 곡 피치)를 유니티에 넣는다(IL 확인).
    //    둘 다 엔진 호출이라, 넣을 값이 지난번에 넣은 값과 비트까지 같으면 건너뛴다. 이 두 값을 쓰는 곳은 Update 말고 ResetParticle, SetScale
    //    뿐이라(IL 전체 검색) 그 둘이 불리면 기억을 지운다. 파티클 시스템이 바뀌거나 에디터 편집 중이면 원래대로 넣는다.
    // 2) (저사양) 화면 밖 파티클 멈추기 (기본 꺼짐)
    //    파티클 시스템의 컬링 방식을 "화면 밖이면 멈춤" 으로 바꿔 화면 밖 파티클의 CPU 시뮬레이션을 멈춘다. 다시 화면에 들어오면 멈춘 곳부터
    //    이어가므로 원래와 모양·시점이 달라질 수 있다. 끄면 원래 방식으로 되돌린다.
    // Quartz 의 같은 기능이 켜져 있으면 이쪽은 쉰다(Compat).
    internal static class ParticleFix
    {
        internal static bool SkipIdle = true;
        internal static bool PauseOffscreen;
        internal static bool CatchupOffscreen;
        internal static long Skipped, Written, Paused;

        internal sealed class State
        {
            public ParticleSystem Ps;
            public bool HasScale, HasSpeed, CullSet;
            public Vector3 Scale; public float Speed;
            public bool HasLocal; public Vector3 Local;   // SetScale 이 마지막으로 쓴 particleTransform.localScale
            public ParticleSystemCullingMode CullBefore, CullApplied;
            public Transform Pt; public bool HasEditor; public Vector2 Box; public Vector3 Gizmo;   // 편집기 전용 두 쓰기(고르기 상자, 기즈모)의 마지막 값
        }
        private static readonly ConditionalWeakTable<scrParticleDecoration, State> states = new ConditionalWeakTable<scrParticleDecoration, State>();
        private static readonly AccessTools.FieldRef<scrParticleDecoration, ParticleSystem> psRef = AccessTools.FieldRefAccess<scrParticleDecoration, ParticleSystem>("particleSystem");
        internal static State StateOf(scrParticleDecoration d) { return states.GetOrCreateValue(d); }
        private static State cur;
        private static readonly List<WeakReference> culled = new List<WeakReference>();

        internal static void Install(Harmony h)
        {
            try
            {
                var t = typeof(scrParticleDecoration);
                var upd = AccessTools.Method(t, "Update");
                if (upd == null) return;
                h.Hook(upd, prefix: new HarmonyMethod(typeof(ParticleFix), nameof(UpdatePrefix)), transpiler: new HarmonyMethod(typeof(ParticleFix), nameof(Transpiler)),
                    postfix: new HarmonyMethod(typeof(ParticleFix), nameof(UpdatePostfix)));
                foreach (var name in new[] { "ResetParticle", "SetScale", "SetSprite" })
                {
                    var m = AccessTools.Method(t, name);
                    if (m != null) h.Hook(m, postfix: new HarmonyMethod(typeof(ParticleFix), nameof(Forget)));
                }
                var ss = AccessTools.DeclaredMethod(t, "SetScale", new[] { typeof(Vector2) });
                if (ss != null && SkipScale) h.Hook(ss, prefix: new HarmonyMethod(typeof(ParticleFix), nameof(SetScalePrefix)));
                Lg.I("[파티클] 설치 (바꾼 호출 " + replaced + "곳)");
            }
            catch (Exception ex) { Lg.I("[파티클] 설치 실패: " + ex.Message); }
        }

        private static int replaced;
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> ins)
        {
            var setScale = AccessTools.PropertySetter(typeof(ParticleSystem.ShapeModule), "scale");
            var setSpeed = AccessTools.PropertySetter(typeof(ParticleSystem.MainModule), "simulationSpeed");
            foreach (var i in ins)
            {
                if (i.opcode == OpCodes.Call && ReferenceEquals(i.operand, setScale)) { i.operand = AccessTools.Method(typeof(ParticleFix), nameof(ShapeScale)); replaced++; }
                else if (i.opcode == OpCodes.Call && ReferenceEquals(i.operand, setSpeed)) { i.operand = AccessTools.Method(typeof(ParticleFix), nameof(SimSpeed)); replaced++; }
                yield return i;
            }
        }

        private static bool Active { get { return SkipIdle && !Compat.QSkipIdleParticles && Hitch.Playing; } }

        public static void UpdatePrefix(scrParticleDecoration __instance)
        {
            cur = null;
            try
            {
                var ps = psRef(__instance);
                if ((object)ps == null) return;
                var s = states.GetOrCreateValue(__instance);
                if (!ReferenceEquals(s.Ps, ps)) { s.Ps = ps; s.HasScale = s.HasSpeed = false; s.CullSet = false; }
                cur = s;
                // 저사양: 화면 밖이면 멈춤
                bool wantPause = PauseOffscreen && !Compat.QPauseOffscreenParticles && Hitch.Playing;
                var wantedMode=CatchupOffscreen?ParticleSystemCullingMode.PauseAndCatchup:ParticleSystemCullingMode.Pause;
                if (wantPause != s.CullSet || (wantPause && wantedMode != s.CullApplied))
                {
                    var main = ps.main;
                    if (wantPause)
                    {
                        if(s.CullSet && main.cullingMode!=s.CullApplied)return;
                        if(!s.CullSet){s.CullBefore=main.cullingMode;lock(culled)culled.Add(new WeakReference(__instance));}
                        main.cullingMode=wantedMode;s.CullApplied=wantedMode;Paused++;
                    }
                    else if(main.cullingMode==s.CullApplied)main.cullingMode = s.CullBefore;
                    s.CullSet = wantPause;
                }
            }
            catch { cur = null; }
        }
        public static void UpdatePostfix() { cur = null; }

        public static void Forget(scrParticleDecoration __instance)
        {
            if (scaleHandled) { scaleHandled = false; return; }   // 바로 앞 SetScalePrefix 가 쓴 값을 기억에 맞춰 두었다
            State s;
            if (states.TryGetValue(__instance, out s)) { s.HasScale = s.HasSpeed = false; s.HasLocal = false; s.HasEditor = false; }
        }

        // SetScale(2026-11-23): 장식 위치 갱신(UpdatePosition)이 보이는 파티클 장식마다 매 프레임 부른다(Lost 논리 갱신의 약 15%).
        // 원래: scaleVec = scale; shape.scale = scale; this.scale = scale; particleTransform.localScale = one * camScaleMultiplier; (에디터면 충돌체·기즈모)
        // 같은 순서로 하되, 엔진에 넣을 두 값이 이 장식에 마지막으로 넣은 값과 비트까지 같으면 그 엔진 호출만 건너뛴다.
        // 두 값을 쓰는 곳은 게임 전체에서 SetScale·Update(shape.scale, ParticleFix 가 같은 기억으로 추적)·ResetParticle·SetSprite(기억을 지움)뿐이다.
        internal static bool ScaleOn { get { return SkipScale && Active && (SkipScaleEditor || !ADOBase.isLevelEditor); } }   // LateBatch 가 크기를 대신 넣어도 되는 때
        internal static bool SkipScale = true;
        // 편집기 재생(2026-12-22): 전에는 편집기면 원래 코드로 돌렸다. shape.scale 쓰기 하나가 파티클 작업이 끝나길 기다려
        // HELLO 35초에서 프레임당 약 190us 였고, 그때마다 기억이 지워져 Update 의 건너뛰기도 함께 무력했다.
        // 편집기에서만 하는 두 쓰기(충돌 상자, 기즈모)는 원래 순서·원래 값 그대로 매번 한다.
        internal static bool SkipScaleEditor = true;
        internal static long ScaleSkips, ScaleWrites;
        [ThreadStatic] private static bool scaleHandled;
        private static readonly AccessTools.FieldRef<scrParticleDecoration, Transform> ptRef = AccessTools.FieldRefAccess<scrParticleDecoration, Transform>("particleTransform");
        private static bool B(float a, float b) => BitConverter.SingleToInt32Bits(a) == BitConverter.SingleToInt32Bits(b);
        public static bool SetScalePrefix(scrParticleDecoration __instance, Vector2 scale)
        {
            State s = null; if (!TryApplyScale(__instance, scale, __instance.camScaleMultiplier, ref s)) return true;
            scaleHandled = true;
            return false;
        }
        // LateLean 도 바로 부른다(known: 이 장식의 기억. 한 번 이어지면 바뀌지 않으므로 표를 다시 찾지 않는다)
        internal static bool TryApplyScale(scrParticleDecoration __instance, Vector2 scale, Vector2 camScale, ref State known)
        {
            if (!SkipScale || !Active) return false;
            bool editor = ADOBase.isLevelEditor;
            if (editor && (!SkipScaleEditor || (object)__instance.editorCollider == null)) return false;
            var ps = psRef(__instance); var pt = ptRef(__instance);
            if ((object)ps == null || (object)pt == null || (EngineRead.Ok ? EngineRead.Ptr(ps) == 0 || EngineRead.Ptr(pt) == 0 : !ps || !pt)) return false;
            var s = known ?? (known = states.GetOrCreateValue(__instance)); if (!ReferenceEquals(s.Pt, pt)) { s.Pt = pt; s.HasLocal = false; }
            if (!ReferenceEquals(s.Ps, ps)) { s.Ps = ps; s.HasScale = s.HasSpeed = false; s.HasLocal = false; s.CullSet = false; }
            __instance.scaleVec = scale;
            Vector3 v = scale;
            if (s.HasScale && B(s.Scale.x, v.x) && B(s.Scale.y, v.y) && B(s.Scale.z, v.z)) ScaleSkips++;
            else { var sh = ps.shape; sh.scale = v; s.Scale = v; s.HasScale = true; ScaleWrites++; }
            __instance.scale = scale;
            Vector3 l = Vector3.one * camScale;
            if (s.HasLocal && B(s.Local.x, l.x) && B(s.Local.y, l.y) && B(s.Local.z, l.z)) ScaleSkips++;
            else { pt.localScale = l; s.Local = l; s.HasLocal = true; ScaleWrites++; }
            if (editor)
            {
                // 두 값을 쓰는 곳은 SetScale 뿐이다(원래 코드가 돌면 Forget 이 기억을 지운다)
                Vector3 g = Vector3.one / camScale;
                if (!(s.HasEditor && B(s.Box.x, scale.x) && B(s.Box.y, scale.y) && B(s.Gizmo.x, g.x) && B(s.Gizmo.y, g.y) && B(s.Gizmo.z, g.z)))
                {
                    __instance.editorCollider.size = scale;
                    if (__instance.gizmoTransform != null) __instance.gizmoTransform.localScale = g;
                    s.HasEditor = true; s.Box = scale; s.Gizmo = g;
                }
            }
#if DEV || AUTOTEST
            if (VerifyScale) CheckScale(ps, pt, v, l);
#endif
            return true;
        }

#if DEV || AUTOTEST
        // 건너뛴 뒤 엔진이 실제로 갖고 있는 값이 원래 코드가 넣었을 값과 같은지(읽기도 작업을 기다리므로 성능 판에서는 끈다)
        internal static bool VerifyScale; internal static long ScaleChecked, ScaleWrong;
        private static void CheckScale(ParticleSystem ps, Transform pt, Vector3 v, Vector3 l)
        {
            Vector3 a = ps.shape.scale, b = pt.localScale; ScaleChecked++;
            if (B(a.x, v.x) && B(a.y, v.y) && B(a.z, v.z) && B(b.x, l.x) && B(b.y, l.y) && B(b.z, l.z)) return;
            if (ScaleWrong++ < 5) Lg.I("[파티클] 크기 다름: 모양 " + a.ToString("R") + " / " + v.ToString("R") + ", 변환 " + b.ToString("R") + " / " + l.ToString("R"));
        }
        internal static string ScaleStatus() { return "대조 " + ScaleChecked + "번 다름 " + ScaleWrong + ", 건너뜀 " + ScaleSkips + " 씀 " + ScaleWrites; }
#endif

        public static void ShapeScale(ref ParticleSystem.ShapeModule m, Vector3 v)
        {
            var s = cur;
            if (s != null && Active && s.HasScale && s.Scale.x == v.x && s.Scale.y == v.y && s.Scale.z == v.z) { Skipped++; return; }
            m.scale = v; Written++;
            if (s != null) { s.Scale = v; s.HasScale = true; }
        }
        public static void SimSpeed(ref ParticleSystem.MainModule m, float v)
        {
            var s = cur;
            if (s != null && Active && s.HasSpeed && s.Speed == v) { Skipped++; return; }
            m.simulationSpeed = v; Written++;
            if (s != null) { s.Speed = v; s.HasSpeed = true; }
        }

        // 모드를 끌 때: 멈춤으로 바꾼 컬링 방식을 되돌린다
        internal static void Shutdown()
        {
            lock (culled)
            {
                foreach (var w in culled)
                {
                    var d = w.Target as scrParticleDecoration; State s;
                    if (d == null || !states.TryGetValue(d, out s) || !s.CullSet || s.Ps == null) continue;
                    try { var main = s.Ps.main; if(main.cullingMode==s.CullApplied)main.cullingMode = s.CullBefore; s.CullSet = false; } catch { }
                }
                culled.Clear();
            }
        }

#if DEV || AUTOTEST
        internal static string CullSnapshot()
        {
            int owned=0,pause=0,catchup=0,foreign=0;
            lock(culled)foreach(var weak in culled)
            {
                var dec=weak.Target as scrParticleDecoration;State s;
                if(dec==null||!states.TryGetValue(dec,out s)||!s.CullSet||s.Ps==null)continue;
                owned++;var mode=s.Ps.main.cullingMode;
                if(mode!=s.CullApplied)foreign++;
                if(mode==ParticleSystemCullingMode.Pause)pause++;
                if(mode==ParticleSystemCullingMode.PauseAndCatchup)catchup++;
            }
            return "owned="+owned+" pause="+pause+" catchup="+catchup+" foreign="+foreign;
        }
#endif

        internal static string Summary()
        {
            if (Skipped + Written == 0) return "";
            return string.Format(" | 파티클 장식: 같은 값 넣기 {0}번 중 {1}번 건너뜀{2}", Skipped + Written, Skipped, Paused > 0 ? ", 화면 밖 멈춤 " + Paused + "개" : "");
        }
    }
}
