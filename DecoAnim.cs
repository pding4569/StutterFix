using System;
using System.Collections.Generic;
using System.Linq;
using DG.Tweening;
using DG.Tweening.Core;
using DG.Tweening.Plugins.Options;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    // 장식 애니메이션 직접 처리: 길이 있는 장식 이동 효과의 애니메이션을 DOTween 대신 모드가 돌린다.
    //
    // 측정 (측정용 플레이어 빌드, Arche 64초 부근 25ms 프레임): 애니메이션 갱신 7~7.5ms 중 장식 설정 함수가 3.7~4.0ms,
    // 나머지 약 3.5ms 가 DOTween 관리(목록 순회, 위치 계산, 플러그인, 델리게이트 두 번). 길이 있는 장식 이동은 한 판에
    // "위치X+위치Y+회전+크기X+크기Y" 약 4만 6천 효과(애니메이션 23만 개), "색" 1만 3천 효과(8만 개)가 대부분이다.
    //
    // 원래(IL 로 확인, 속성마다): 이전 것 Kill(true) -> 시작값을 클로저에 담음 -> DOTween.To(getter, setter, 끝값, 길이).SetEase(ease)
    //   [.SetOptions(축)].OnUpdate(설정 함수(클로저 값)).OnComplete(설정 함수(목표값)) -> 사전에 저장.
    //   위치: 시작 = 만들 때 pivotPosVec 의 그 축, OnUpdate/OnComplete = SetPositionX/Y(값, 부를 때의 pivotOffsetVec)
    //   회전/색/불투명도: 시작 = 만들 때 rotAngle/color/opacity, OnUpdate/OnComplete = SetRotation/SetColor/SetOpacity
    //   크기(X, Y 따로): getter = 지금 scaleVec (시작값은 첫 갱신 때 읽음), setter = SetScale(지금 scaleVec 에서 그 축만 바꾼 값), 콜백 없음
    // DOTween 의 진행(DOTween.dll IL 로 확인): 프레임마다 dt = Time.deltaTime(또는 smoothDeltaTime) x DOTween.timeScale,
    //   |dt| < 1e-6 이면 건너뜀. 첫 갱신 때 시작값·변화량(끝 - 시작, float). 위치 += dt (float), 끝 이상이면 끝으로.
    //   값 = 시작 + 변화량 x 이징(위치, 길이) -> setter -> OnUpdate -> (끝났으면) OnComplete. Kill(true) 는 끝 위치로 같은 순서.
    //   목록 순서(만든 순서)대로 갱신한다.
    // 여기서도 똑같이 한다. 게임 사전에는 "모드 애니메이션 표"(꺼진 DOTween 객체, id 에 기록)를 넣고, TweenExtensions.Kill 을
    // 가로채 표를 끊으면 이 기록을 DOTween 과 똑같이 완료한다. DOTween.KillAll 도 따라간다. 게임 일시정지는 Time.timeScale 이라 dt 로 따라온다.
    // 곡 시작 직후(곡 중간부터 시작할 때 되감기, ScrubToTime)는 만들지 않는다(원래 DOTween).
    //
    // 개발자용 검증: 64개 중 1개는 진짜 DOTween 애니메이션을 옆에 같이 돌려(값은 따로 받아 둠, 장식은 안 건드림) 매 프레임 두 값을
    // 비트 단위로 비교하고, 끝나는 프레임도 비교한다.
    internal static partial class DecoAnim
    {
        internal static bool Enabled = true;
        internal static bool Installed;
        internal static long Created, Completed, Killed, Dropped, Frames, VerifyN, VerifySteps, VerifyMismatch, Errors;
        // (측정용) 매 프레임 DOTween 갱신 앞에서 가장 먼저 돌아서 다른 측정(함수별, 애니메이션 갱신)에 안 잡혔다. 따로 잰다.
#if DEV || AUTOTEST || GPUDECO
        internal static bool Prof = Edition.Dev || Main.MeasureBuild;
#else
        internal static readonly bool Prof = Edition.Dev || Main.MeasureBuild;
#endif
        private static long profN;
        internal static readonly long[] ProfN = new long[16], ProfApply = new long[16], ProfSet = new long[16];
        internal static long Steps;
        internal static double LastFrameMs;   // 이번 프레임 모드 애니메이션 갱신 시간
        internal static int Peak;
        internal static double UpdateMs;
        internal static readonly long[] MismatchByKey = new long[16];
        internal static string First = "";

        internal sealed class Rec
        {
            // 프레임마다 쓰는 것을 한데 모은다. Mono 는 참조를 먼저, 나머지를 적은 차례대로 놓는다: 마지막 참조인 D 부터 FLast 까지가 붙어 있어
            // 기록 하나에 메모리 한두 줄이면 된다(DD 281초에는 한 프레임에 기록이 2,700개다)
            public Tween Proxy; public Tween Shadow; internal DecoEngine.State Engine; internal DecoEngine.State OwnerHint; public scrDecoration D;
            public int Key; public float Dur, Pos; public Ease E; public float Over, Period; public bool Started, Running = true, Stepped;
            public bool InList;   // recs 목록에 들어 있음 (다시 쓰면 두 번 진행되므로 목록에서 빠진 것만 다시 쓴다)
            public float FStart, FChange, FLast;          // 1,2 위치  5 회전  10 불투명도
            public Vector2 VStart, VChange, VLast;        // 7 크기X  8 크기Y  11 시차 배율
            public Color CStart, CChange, CLast;          // 9 색
            internal long EngineOrder;
            internal int EngineSkipFrame = -1;
            internal int BatchSlot = -1;
            internal long BatchOrder;
#if DEV || AUTOTEST
            internal int BatchShadowSlot = -1;
            internal int GpuSource, GpuStartFrame = -1, GpuGeneration = -1, GpuCaptureEpoch = -1;
            internal bool GpuOrderObserved = true;
            internal long GpuOrder;
            internal double GpuStartSong;
#elif GPUDECO
            internal int GpuSource { get=>GpuDecoRecordStore.For(this).Source; set=>GpuDecoRecordStore.For(this).Source=value; }
            internal int GpuStartFrame { get=>GpuDecoRecordStore.For(this).StartFrame; set=>GpuDecoRecordStore.For(this).StartFrame=value; }
            internal int GpuGeneration { get=>GpuDecoRecordStore.For(this).Generation; set=>GpuDecoRecordStore.For(this).Generation=value; }
            internal int GpuCaptureEpoch { get=>GpuDecoRecordStore.For(this).CaptureEpoch; set=>GpuDecoRecordStore.For(this).CaptureEpoch=value; }
            internal bool GpuOrderObserved { get=>GpuDecoRecordStore.For(this).OrderObserved; set=>GpuDecoRecordStore.For(this).OrderObserved=value; }
            internal long GpuOrder { get=>GpuDecoRecordStore.For(this).Order; set=>GpuDecoRecordStore.For(this).Order=value; }
            internal double GpuStartSong { get=>GpuDecoRecordStore.For(this).StartSong; set=>GpuDecoRecordStore.For(this).StartSong=value; }
#endif
            internal int PosSlot = -1, PosGeneration;
            public long NativeEpoch; public int NativeIndex;
            public float FEnd; public Vector2 VEnd; public Color CEnd;
            // 개발자용 짝 (진짜 DOTween)
            public float SF; public Color SC; public Vector2 SV; public bool SDone, SStepped;
        }
        internal static long Reused, NewProxies;

        private static readonly List<Rec> recs = new List<Rec>();
        private static long nativeEpoch, activeNativeEpoch;
        private static readonly AccessTools.FieldRef<scrDecoration, Vector2> pivotPosRef = AccessTools.FieldRefAccess<scrDecoration, Vector2>("pivotPosVec");
        private static readonly AccessTools.FieldRef<scrDecoration, Vector2> pivotOffRef = AccessTools.FieldRefAccess<scrDecoration, Vector2>("pivotOffsetVec");
        private static readonly AccessTools.FieldRef<scrDecoration, float> rotRef = AccessTools.FieldRefAccess<scrDecoration, float>("rotAngle");
        private static readonly AccessTools.FieldRef<scrDecoration, Color> colRef = AccessTools.FieldRefAccess<scrDecoration, Color>("color");
        private static readonly AccessTools.FieldRef<scrDecoration, float> opaRef = AccessTools.FieldRefAccess<scrDecoration, float>("opacity");
        private static readonly AccessTools.FieldRef<scrDecoration, Vector2> scaleRef = AccessTools.FieldRefAccess<scrDecoration, Vector2>("scaleVec");
        private delegate void SetXY(scrDecoration d, float v, Vector2 off);
        private static SetXY setPosX, setPosY;
        private static Action<scrDecoration, Vector2, Vector2> setPos;
        internal static bool PairXY = true;
        // 다른 모드가 SetPositionX/Y/SetPosition 을 감쌌으면 짝 합치기를 하지 않는다(호출 횟수·예외 처리가 원래와 달라짐). 처음 쓸 때 한 번 본다.
        private static int pairOk;   // 0 모름 1 됨 2 안 됨
        private static bool PairAllowed()
        {
            if (pairOk != 0) return pairOk == 1;
            pairOk = 1;
            try
            {
                foreach (var m in typeof(scrDecoration).GetMethods(AccessTools.all))
                {
                    if (m.Name != "SetPositionX" && m.Name != "SetPositionY" && m.Name != "SetPosition") continue;
                    var info = Harmony.GetPatchInfo(m);
                    if (info == null) continue;
                    foreach (var o in info.Owners) if (!o.StartsWith("StutterFix") && Foreign.Yield("위치 X·Y 합치기", m, o)) { pairOk = 2; Lg.I("[장식 애니메이션] " + o + " 가 " + m.Name + " 을 감싸 위치 X·Y 합치기를 쓰지 않음"); return false; }
                }
                var wide = AccessTools.PropertySetter(typeof(scrParallax), "multiplier"); var by = wide == null ? null : Harmony.GetPatchInfo(wide); bool ours = wide != null;
                if (by != null) foreach (var o in by.Owners) if (!o.StartsWith("StutterFix") && Foreign.Yield("시차 배율 애니메이션", wide, o)) ours = false; AnimStep.Spread = ours;
                bool shift = true; foreach (var name in new[] { "SetPivotX", "SetPivotY", "SetParallaxOffsetX", "SetParallaxOffsetY", "SetRotation", "SetScale", "UpdatePosition" })
                {
                    var m = AccessTools.Method(typeof(scrDecoration), name); var info = m == null ? null : Harmony.GetPatchInfo(m); if (m == null) shift = false; if (info == null) continue;
                    foreach (var o in info.Owners) if (!o.StartsWith("StutterFix") && Foreign.Yield("회전축·숨은 장식 애니메이션", m, o)) shift = false;
                }
                AnimStep.Shift = shift;
            }
            catch { pairOk = 2; }
            return pairOk == 1;
        }
        internal static long PairSteps;
        private static Action<scrDecoration, float> setRot, setOpa;
        private static Action<scrDecoration, Color> setCol;
        private static Action<scrDecoration, Vector2> setScale;
        // 피벗·시차 (원래 블록도 회전과 같은 모양: 시작값 = 만들 때 값, OnUpdate/OnComplete = 설정 함수)
        private static readonly AccessTools.FieldRef<scrDecoration, Vector2> parOffRef = AccessTools.FieldRefAccess<scrDecoration, Vector2>("parallaxOffset");
        private static readonly AccessTools.FieldRef<scrDecoration, scrParallax> parallaxRef = AccessTools.FieldRefAccess<scrDecoration, scrParallax>("parallax");
        private static Action<scrDecoration, float> setPivX, setPivY, setParOffX, setParOffY;
        internal static bool CanPivotParallax;

        internal static void Install(Harmony h)
        {
            try
            {
                if (!ZeroTween.CanEase) { Lg.I("[장식 애니메이션] 이징 함수가 없어 끔"); return; }
                UpdateEvalMemo.Configure(Main.Entry.Path);
                ConfigureGroup(Main.Entry.Path);
                ConfigureFastLane(Main.Entry.Path);
                ConfigureBatch(Main.Entry.Path);
                DecoEngine.Configure(Main.Entry.Path);
                var d = typeof(scrDecoration);
                setPosX = AccessTools.MethodDelegate<SetXY>(AccessTools.Method(d, "SetPositionX", new[] { typeof(float), typeof(Vector2) }));
                setPosY = AccessTools.MethodDelegate<SetXY>(AccessTools.Method(d, "SetPositionY", new[] { typeof(float), typeof(Vector2) }));
                setPos = AccessTools.MethodDelegate<Action<scrDecoration, Vector2, Vector2>>(AccessTools.Method(d, "SetPosition", new[] { typeof(Vector2), typeof(Vector2) }));
                setRot = AccessTools.MethodDelegate<Action<scrDecoration, float>>(AccessTools.Method(d, "SetRotation", new[] { typeof(float) }));
                setOpa = AccessTools.MethodDelegate<Action<scrDecoration, float>>(AccessTools.Method(d, "SetOpacity", new[] { typeof(float) }));
                setCol = AccessTools.MethodDelegate<Action<scrDecoration, Color>>(AccessTools.Method(d, "SetColor", new[] { typeof(Color) }));
                setScale = AccessTools.MethodDelegate<Action<scrDecoration, Vector2>>(AccessTools.Method(d, "SetScale", new[] { typeof(Vector2) }));
                try
                {
                    setPivX = AccessTools.MethodDelegate<Action<scrDecoration, float>>(AccessTools.Method(d, "SetPivotX", new[] { typeof(float) }));
                    setPivY = AccessTools.MethodDelegate<Action<scrDecoration, float>>(AccessTools.Method(d, "SetPivotY", new[] { typeof(float) }));
                    setParOffX = AccessTools.MethodDelegate<Action<scrDecoration, float>>(AccessTools.Method(d, "SetParallaxOffsetX", new[] { typeof(float) }));
                    setParOffY = AccessTools.MethodDelegate<Action<scrDecoration, float>>(AccessTools.Method(d, "SetParallaxOffsetY", new[] { typeof(float) }));
                    CanPivotParallax = setPivX != null && setPivY != null && setParOffX != null && setParOffY != null;
                }
                catch (Exception ex) { CanPivotParallax = false; Lg.I("[장식 애니메이션] 피벗·시차 함수를 못 찾아 그 효과는 원래대로: " + ex.Message); }
                var kill = AccessTools.Method(typeof(TweenExtensions), "Kill", new[] { typeof(Tween), typeof(bool) });
                h.Hook(kill, prefix: new HarmonyMethod(typeof(DecoAnim), nameof(KillPrefix)) { priority = Priority.First });
                foreach (var m in typeof(DOTween).GetMethods(AccessTools.all))
                    if (m.Name == "KillAll" && m.GetParameters().Length >= 1 && m.GetParameters()[0].ParameterType == typeof(bool))
                        h.Hook(m, prefix: new HarmonyMethod(typeof(DecoAnim), nameof(KillAllPrefix)) { priority = Priority.First });
                // 게임은 "재생 중인 애니메이션 목록"(DOTween.PlayingTweens)을 받아 끊거나 완료하는 곳이 두 군데 있다 (IL 전체 검색):
                //   scnGame.ResetScene (편집기에서 플레이를 멈출 때 등): 목록의 것을 Kill(false)
                //   scrController.WaitForStartCo (체크포인트에서 시작): 목록의 것을 Complete(true)
                // 모드 표는 꺼진 객체라 이 목록에 없어서, 멈춘 뒤에도 모드 애니메이션이 계속 돌아 초기화된 장식(글자 등)을 다시 바꿔 놓았다.
                // 진행 중인 모드 표를 목록 끝에 넣어 원래 DOTween 애니메이션과 똑같이 끊기거나 완료되게 한다.
                var playing = AccessTools.Method(typeof(DOTween), "PlayingTweens");
                if (playing != null) h.Hook(playing, postfix: new HarmonyMethod(typeof(DecoAnim), nameof(PlayingPostfix)));
                else Lg.I("[장식 애니메이션] PlayingTweens 를 못 찾음");
                foreach (var m in typeof(TweenExtensions).GetMethods(AccessTools.all))
                    if (m.Name == "Complete" && m.GetParameters().Length >= 1 && m.GetParameters()[0].ParameterType == typeof(Tween))
                        h.Hook(m, prefix: new HarmonyMethod(typeof(DecoAnim), nameof(CompletePrefix)) { priority = Priority.First });
                var comp = TypeNames.Find("DG.Tweening.Core.DOTweenComponent");
                var upd = comp == null ? null : AccessTools.Method(comp, "Update");
                if (upd == null) { Lg.I("[장식 애니메이션] DOTween 갱신 함수를 못 찾아 끔"); return; }
                h.Hook(upd, prefix: new HarmonyMethod(typeof(DecoAnim), nameof(UpdatePrefix)) { priority = Priority.First },
                    postfix: new HarmonyMethod(typeof(DecoAnim), nameof(UpdatePostfix)) { priority = Priority.Last });
                Installed = true;
                Lg.I("[장식 애니메이션] 설치");
            }
            catch (Exception ex) { Installed = false; Lg.I("[장식 애니메이션] 설치 실패: " + ex.Message); }
        }

        internal static bool Active { get { return Enabled && Installed; } }
#if DEV || AUTOTEST
        // 도는 애니메이션이 넓이 없는 장식(지금 크기 0) 것인지 종류별로 센다. 그 장식에 크기 애니메이션이 있으면 곧 나타난다는 뜻이라 따로
        internal static string Census()
        {
            var key = new int[16]; var nil = new int[16]; var grow = new HashSet<scrDecoration>(); var decs = new HashSet<scrDecoration>(); var zero = new HashSet<scrDecoration>(); int run = 0, idle = 0; float rest = 0f, whole = 0f; int still = 0, stillGrow = 0;
            foreach (var r in recs) if (r.Running && (r.Key == 7 || r.Key == 8)) grow.Add(r.D);
            foreach (var r in recs)
            {
                if (!r.Running) { idle++; continue; } run++; decs.Add(r.D); key[r.Key & 15]++; var v = r.D.scaleVec * r.D.camScaleMultiplier; if (v.x != 0f && v.y != 0f) continue;
                nil[r.Key & 15]++; zero.Add(r.D); rest += r.Dur - r.Pos; whole += r.Dur; if (r.FChange == 0f && r.VChange == Vector2.zero && r.CChange == default(Color)) still++; if (grow.Contains(r.D)) stillGrow++;
            }
            int n = Math.Max(1, nil.Sum()); return $"도는 것 {run} (멈춘 것 {idle}), 장식 {decs.Count} = 종류별 {string.Join(" ", key)} | 넓이 0: 장식 {zero.Count} 중 크기 애니 있는 것 {zero.Count(x => grow.Contains(x))}, 기록 {nil.Sum()} = {string.Join(" ", nil)}, 그중 크기 애니 장식 것 {stillGrow}, 변화 0 인 것 {still}, 평균 남은 {rest / n:F2}초 / 길이 {whole / n:F2}초";
        }
#endif
        internal static bool IsRunning(Tween t) { var r = t.id as Rec; return r != null && r.Running; }
        // 프레임 늘리기 힌트: 지금 위치·회전·크기를 돌리고 있는 장식 (키 1,2 위치  5 회전  7,8 크기)
        internal static void CollectMoving(List<scrDecoration> into, HashSet<scrDecoration> seen)
        {
            into.Clear(); seen.Clear();
            DecoEngine.Collect(into, seen);
            if (batchCount != 0)
            {
                foreach (var r in BatchView()) if (r.Running && r.D != null && BatchKey(r.Key) && seen.Add(r.D)) into.Add(r.D);
                return;
            }
            for (int i = 0; i < recs.Count; i++)
            {
                var r = recs[i];
                if (!r.Running || r.D == null) continue;
                int k = r.Key;
                if ((k == 1 || k == 2 || k == 5 || k == 7 || k == 8) && seen.Add(r.D)) into.Add(r.D);
            }
        }

        // ── 만들기 (FastMove 루프가 원래 블록 순서대로 부른다) ──
        // 원래 코드: 사전에 있으면 Kill(true) (null 이어도 부른다)
        // 돌려주는 것: 그 칸에 있는 표(없으면 null). 모드 표는 Kill 을 가로챈 Harmony 패치 겹을 거치지 않고 바로 끝낸다(FloorAnim 과 같다)
        private static Tween KillKey(Dictionary<global::TweenType, Tween> d, int key)
        {
            Tween t;
#if DEV || AUTOTEST
            UpdateCostProbe.DictionaryRead();
#endif
            if (!d.TryGetValue((global::TweenType)key, out t)) return null;
            if ((object)t != null && t.id is Rec) { KillPrefix(t, true); return t; }
            t.Kill(true);
            d.TryGetValue((global::TweenType)key, out t);   // 진짜 DOTween 은 끝날 때 게임 콜백이 돈다: 예전처럼 다시 읽는다
            return t;
        }
        private static Rec NewRec(scrDecoration dec, Dictionary<global::TweenType, Tween> d, int key, float dur, Ease ease, Tween old)
        {
            // 같은 칸에 끝난 표가 있으면 다시 쓴다 (그 칸만 이 표를 가리키고, 방금 끊었다). 없으면 새 꺼진 객체 (active = false)
            // 표 안의 기록(Rec)도 목록에서 빠졌으면 같이 다시 쓴다. 한 판에 수십만 개가 생기던 것이라(곡 중엔 GC 를 멈춰 두어 그대로 쌓였다)
            // 같은 장식·같은 속성을 계속 옮기는 맵에서는 대부분 새로 만들지 않는다.
            Rec oldR = null; Rec r;
            bool reuseProxy = (object)old != null && (oldR = old.id as Rec) != null && !oldR.Running && (!Edition.Dev || oldR.Shadow == null);
            var engine = DecoEngine.PrepareNew(dec, key, oldR);
            if (reuseProxy && !oldR.InList && ReferenceEquals(oldR.D, dec) && oldR.Key == key)
            {
                r = oldR; Reused++;
                r.Pos = 0f; r.Started = false; r.Running = true; r.Stepped = false;
                r.EngineSkipFrame = -1;
                r.Shadow = null; r.SDone = false; r.SStepped = false;
                r.Dur = dur; r.E = ease;
            }
            else { r = AnimPool.Deco(); r.D = dec; r.Key = key; r.Dur = dur; r.E = ease; }
#if DEV || AUTOTEST
            if (FuseProbe.On) FuseProbe.NewRec(dec, key, dur, (object)old != null, oldR != null && oldR.Running);
#endif
            r.NativeEpoch = 0;
#if DEV || AUTOTEST || GPUDECO
            if (GpuDecoPlayer.Available) DecoBake.StampGpuRec(r);
#endif
            r.EngineOrder = DecoEngine.NextOrder();
            DecoEngine.Dirty = true;
            if (batchOn) r.BatchOrder = ++batchOrder;
            PosFast.Bind(r);
            ZeroTween.EaseParams(ease, out r.Over, out r.Period);
            if (!reuseProxy) NewProxies++;
            r.Proxy = reuseProxy ? old : AnimPool.Proxy();   // 리플렉션 생성(하나 약 2us) 대신 생성자 호출기
            r.Proxy.id = r;
            if (!reuseProxy)   // 다시 쓰는 표는 이미 그 칸에 있다
            {
#if DEV || AUTOTEST
                UpdateCostProbe.DictionaryWrite();
#endif
                d[(global::TweenType)key] = r.Proxy;
            }
            recs.Add(r); r.InList = true; Created++;
            DecoEngine.BindNew(engine, r);
            if (recs.Count > Peak) Peak = recs.Count;
            return r;
        }
        internal static void Pos(scrDecoration dec, Dictionary<global::TweenType, Tween> d, int key, float startAxis, float target, float dur, Ease ease)
        {
            var old = KillKey(d, key);
            var pp = pivotPosRef(dec);
            var r = NewRec(dec, d, key, dur, ease, old);
            r.FStart = key == 1 ? pp.x : pp.y;
            r.FEnd = startAxis + target;
            MaybeShadowF(r);
        }
        internal static void Rot(scrDecoration dec, Dictionary<global::TweenType, Tween> d, float target, float dur, Ease ease)
        {
            var old = KillKey(d, 5);
            float start = rotRef(dec);
            var r = NewRec(dec, d, 5, dur, ease, old);
            r.FStart = start; r.FEnd = target;
            MaybeShadowF(r);
        }
        internal static void Opa(scrDecoration dec, Dictionary<global::TweenType, Tween> d, float target, float dur, Ease ease)
        {
            var old = KillKey(d, 10);
            float start = opaRef(dec);
            var r = NewRec(dec, d, 10, dur, ease, old);
            r.FStart = start; r.FEnd = target;
            DecoEngine.AlphaEvent(r);
            MaybeShadowF(r);
        }
        internal static void Col(scrDecoration dec, Dictionary<global::TweenType, Tween> d, Color target, float dur, Ease ease)
        {
            var old = KillKey(d, 9);
            var start = colRef(dec);
            var r = NewRec(dec, d, 9, dur, ease, old);
            r.CStart = start; r.CEnd = target;
            DecoEngine.AlphaEvent(r);
            if (Sample()) ShadowC(r);
#if DEV || AUTOTEST
            if (DecoSim.Capturing) DecoSim.Created(r);
#endif
        }
        internal static void Scale(scrDecoration dec, Dictionary<global::TweenType, Tween> d, int key, Vector2 target, float dur, Ease ease)
        {
            var old = KillKey(d, key);
            var r = NewRec(dec, d, key, dur, ease, old);
            r.VEnd = target;
            if (Sample()) ShadowV(r);
#if DEV || AUTOTEST
            if (DecoSim.Capturing) DecoSim.Created(r);
#endif
        }
        // 피벗 X/Y (키 3/4): 시작 = 만들 때 pivotOffsetVec 의 그 축, OnUpdate/OnComplete = SetPivotX/Y
        internal static void Piv(scrDecoration dec, Dictionary<global::TweenType, Tween> d, int key, float target, float dur, Ease ease)
        {
            var old = KillKey(d, key);
            var po = pivotOffRef(dec);
            var r = NewRec(dec, d, key, dur, ease, old);
            r.FStart = key == 3 ? po.x : po.y; r.FEnd = target;
            MaybeShadowF(r);
        }
        // 시차 오프셋 X/Y (키 12/13): 시작 = 만들 때 parallaxOffset 의 그 축, OnUpdate/OnComplete = SetParallaxOffsetX/Y
        internal static void ParOff(scrDecoration dec, Dictionary<global::TweenType, Tween> d, int key, float target, float dur, Ease ease)
        {
            var old = KillKey(d, key);
            var po = parOffRef(dec);
            var r = NewRec(dec, d, key, dur, ease, old);
            r.FStart = key == 12 ? po.x : po.y; r.FEnd = target;
            MaybeShadowF(r);
        }
        // 시차 배율 (키 11): getter 는 만들 때 담은 값(바뀌지 않음), setter = parallax.multiplier 에 바로 씀, 축 제한 없음, 콜백 없음
        internal static void Par(scrDecoration dec, Dictionary<global::TweenType, Tween> d, Vector2 target, float dur, Ease ease)
        {
            var old = KillKey(d, 11);
            var start = parallaxRef(dec).multiplier;   // 원래 코드도 여기서 읽는다 (시차 부품이 없으면 원래도 예외 -> CanAnim 에서 거른다)
            var r = NewRec(dec, d, 11, dur, ease, old);
            r.VStart = start; r.VEnd = target;
            if (Sample()) ShadowP(r);
#if DEV || AUTOTEST
            if (DecoSim.Capturing) DecoSim.Created(r);
#endif
        }
        internal static bool HasParallax(scrDecoration dec) { return parallaxRef(dec) != null; }

        private static long sampleCounter;
        private static bool Sample() { return Edition.Dev && (++sampleCounter & 63) == 0; }
        private static void MaybeShadowF(Rec r)
        {
            if (Sample()) ShadowF(r);
#if DEV || AUTOTEST
            if (DecoSim.Capturing) DecoSim.Created(r);
#endif
        }
        // 짝 만들기는 따로 뺀다. 람다가 지역 변수를 잡으면 C# 이 그 함수에 들어올 때마다 담는 객체를 만든다(짝을 안 만들어도). 애니메이션마다 하나씩,
        // 곡 중에는 GC 를 멈춰 두어 그대로 쌓였다.
        private static void ShadowF(Rec r) { r.Shadow = DOTween.To(() => r.FStart, v => { r.SF = v; r.SStepped = true; }, r.FEnd, r.Dur).SetEase(r.E).OnComplete(() => r.SDone = true); }
        private static void ShadowC(Rec r) { r.Shadow = DOTween.To(() => r.CStart, c => { r.SC = c; r.SStepped = true; }, r.CEnd, r.Dur).SetEase(r.E).OnComplete(() => r.SDone = true); }
        private static void ShadowP(Rec r) { r.Shadow = DOTween.To(() => r.VStart, v => { r.SV = v; r.SStepped = true; }, r.VEnd, r.Dur).SetEase(r.E).OnComplete(() => r.SDone = true); }
        private static void ShadowV(Rec r)
        {
            r.Shadow = DOTween.To(() => r.Started ? r.VStart : scaleRef(r.D), v => { r.SV = v; r.SStepped = true; }, r.VEnd, r.Dur).SetEase(r.E)
                .SetOptions(r.Key == 7 ? AxisConstraint.X : AxisConstraint.Y).OnComplete(() => r.SDone = true);
        }

        // ── 진행 ──
        private static void Startup(Rec r)
        {
            r.Started = true;
            switch (r.Key)
            {
                case 9: r.CChange = r.CEnd - r.CStart; break;
                case 7: case 8: r.VStart = scaleRef(r.D); r.VChange = r.VEnd - r.VStart; break;
                case 11: r.VChange = r.VEnd - r.VStart; break;   // 시작값은 만들 때 담았다
                default: r.FChange = r.FEnd - r.FStart; break;
            }
            BatchShadowStart(r);
#if DEV || AUTOTEST
            if (DecoSim.Capturing) DecoSim.Started(r);
#endif
        }
        // Calls and declarations disappear from a normal Player build.
        static partial void BatchShadowStart(Rec r);
        static partial void BatchShadowCancel(Rec r);
        static partial void BatchShadowBegin(float td);
        static partial void BatchShadowEnd();
        static partial void BatchShadowScale(Rec r, Vector2 v);
        static partial void GpuResumeAuditFrame(float dt);
        // setter (값 계산 + 넣기)
        private static void Apply(Rec r, float pos, bool nativeStep = false)
        {
            if (nativeStep && NativeMotion.Enabled && activeNativeEpoch != 0 && r.NativeEpoch == activeNativeEpoch && !NativeMotion.Failed)
            {
                int i=r.NativeIndex;
                // A prior setter can cancel/reuse an animation. Do not consume
                // prepared values after its source state has changed.
                if(r.Running && r.E==Ease.Linear && pos==NativeMotion.Position[i] && r.Dur==NativeMotion.Duration[i]
                    && r.FStart==NativeMotion.Start[i] && r.FChange==NativeMotion.Change[i])
                {
                    float value=NativeMotion.Output[i];
                    if(Edition.Dev)
                    {
                        float expected=r.FStart+r.FChange*ZeroTween.Eval(r.E,pos,r.Dur,r.Over,r.Period);
                        NativeMotion.Checks++;
                        if(B(value)!=B(expected)){NativeMotion.Mismatch++;NativeMotion.Failed=true;value=expected;}
                    }
                    r.FLast=value;return;
                }
            }
            float e = nativeStep && UpdateEvalMemo.Enabled
                ? UpdateEvalMemo.Eval(r.E, pos, r.Dur, r.Over, r.Period)
                : ZeroTween.Eval(r.E, pos, r.Dur, r.Over, r.Period);
            ApplyE(r, e);
        }
        private static void ApplyE(Rec r, float e)
        {
            switch (r.Key)
            {
                // DOTween ColorPlugin 과 같은 모양: 성분마다 "시작 += 변화 x 이징" (색 연산자로 하면 곱을 한 번 더 반올림해 끝자리가 달랐다)
                case 9: { var c = r.CStart; c.r += r.CChange.r * e; c.g += r.CChange.g * e; c.b += r.CChange.b * e; c.a += r.CChange.a * e; r.CLast = c; break; }
                case 7: { var v = scaleRef(r.D); BatchShadowScale(r, v); v.x = r.VStart.x + r.VChange.x * e; r.VLast = v; if (MoveApply.DeferTransform(r.D, v)) scaleRef(r.D) = v; else setScale(r.D, v); break; }
                case 8: { var v = scaleRef(r.D); BatchShadowScale(r, v); v.y = r.VStart.y + r.VChange.y * e; r.VLast = v; if (MoveApply.DeferTransform(r.D, v)) scaleRef(r.D) = v; else setScale(r.D, v); break; }
                // DOTween Vector2Plugin (축 제한 없음) 과 같은 모양: 성분마다 "시작 += 변화 x 이징" 후 setter
                case 11: { var v = r.VStart; v.x += r.VChange.x * e; v.y += r.VChange.y * e; r.VLast = v; parallaxRef(r.D).multiplier = v; break; }
                default: r.FLast = r.FStart + r.FChange * e; break;
            }
        }
        private static void OnUpdate(Rec r)
        {
#if DEV || AUTOTEST
#if DEV || AUTOTEST
            if (UpdateCostProbe.InWindow && (r.Key == 9 || r.Key == 10))
#endif
#if DEV || AUTOTEST
                UpdateCostProbe.ColorStep(r, colRef(r.D), opaRef(r.D));
#endif
#endif
            switch (r.Key)
            {
                case 1: if (PosFast.Enabled) PositionUpdate(r, r.FLast); else setPosX(r.D, r.FLast, pivotOffRef(r.D)); break;
                case 2: if (PosFast.Enabled) PositionUpdate(r, r.FLast); else setPosY(r.D, r.FLast, pivotOffRef(r.D)); break;
                case 3: setPivX(r.D, r.FLast); break;
                case 4: setPivY(r.D, r.FLast); break;
                case 5: if (MoveApply.DeferTransform(r.D, r.FLast)) rotRef(r.D) = r.FLast; else setRot(r.D, r.FLast); break;
                case 12: setParOffX(r.D, r.FLast); break;
                case 13: setParOffY(r.D, r.FLast); break;
                case 9: DecoEngine.AlphaWillSet(r, r.CLast.a); if (!ColorFast.Enabled || !ColorFast.TryColor(r.D, r.CLast)) setCol(r.D, r.CLast); break;
                case 10: DecoEngine.AlphaWillSet(r, r.FLast); if (!ColorFast.Enabled || !ColorFast.TryOpacity(r.D, r.FLast)) setOpa(r.D, r.FLast); break;
            }
        }

        private static void OnComplete(Rec r)
        {
            if (PosFast.Enabled && (r.Key == 1 || r.Key == 2)) PosFast.Completing(r);
            switch (r.Key)
            {
                case 1: setPosX(r.D, r.FEnd, pivotOffRef(r.D)); break;
                case 2: setPosY(r.D, r.FEnd, pivotOffRef(r.D)); break;
                case 3: setPivX(r.D, r.FEnd); break;
                case 4: setPivY(r.D, r.FEnd); break;
                case 5: if (MoveApply.DeferTransform(r.D, r.FEnd)) rotRef(r.D) = r.FEnd; else setRot(r.D, r.FEnd); break;
                case 12: setParOffX(r.D, r.FEnd); break;
                case 13: setParOffY(r.D, r.FEnd); break;
                case 9: DecoEngine.AlphaWillSet(r, r.CEnd.a); if (!ColorFast.Enabled || !ColorFast.TryColor(r.D, r.CEnd)) setCol(r.D, r.CEnd); break;
                case 10: DecoEngine.AlphaWillSet(r, r.FEnd); if (!ColorFast.Enabled || !ColorFast.TryOpacity(r.D, r.FEnd)) setOpa(r.D, r.FEnd); break;
            }
            if (PosFast.Enabled && (r.Key == 1 || r.Key == 2)) PosFast.Remember(r);
        }
        private static void Step(Rec r, float td)
        {
            if (!r.Started) Startup(r);
            float to = r.Pos + td;
            bool done = false;
            if (to >= r.Dur) { to = r.Dur; done = true; }
            r.Pos = to;
            r.Stepped = true;
            if (Prof && (++profN & 15) == 0) { long a0 = System.Diagnostics.Stopwatch.GetTimestamp(); Apply(r, to, true); long a1 = System.Diagnostics.Stopwatch.GetTimestamp(); OnUpdate(r); long a2 = System.Diagnostics.Stopwatch.GetTimestamp(); int k = r.Key & 15; ProfN[k]++; ProfApply[k] += a1 - a0; ProfSet[k] += a2 - a1; }
            else { Apply(r, to, true);
            OnUpdate(r); }
            if (done) { r.Running = false; fastDirty = true; Completed++; OnComplete(r); }
#if DEV || AUTOTEST
            if (DecoSim.Capturing) DecoSim.Stepped(r);
#endif
        }
        // Alpha-boundary lane: original arithmetic and setter/lazy semantics.
        // Color records remain in recs; EngineSkipFrame prevents a second Step.
#if DEV || AUTOTEST
        // (AnimStep 대조) 앞에서부터 count 개를 네이티브 없이
        internal static void Plain(int from, int count, float td)
        {
            for (int i = from; i < count; i++)
            {
                var r = recs[i]; if (!r.Running) continue; var n = r.Key == 1 && i + 1 < count ? recs[i + 1] : null;
                if (n != null && n.Key == 2 && n.Running && ReferenceEquals(n.D, r.D)) { StepPair(r, n, td); i++; } else Step(r, td);
            }
        }
#endif
        internal static bool EngineReplayStep(Rec r, float td)
        {
            Steps++;
            try { Step(r, td); return true; }
            catch (Exception ex) { r.Running = false; fastDirty = true; Error(ex); return false; }
        }
        internal static bool EngineReplayPair(Rec r, Rec n, float td, out bool success)
        {
            success = true;
            if (!PairXY || Prof || (object)setPos == null || !PairAllowed()) return false;
            Steps += 2; PairSteps++;
            try { StepPair(r, n, td); }
            catch (Exception ex) { r.Running = n.Running = false; fastDirty = true; Error(ex); success = false; }
            return true;
        }
        // 위치 X(r)·Y(n) 짝: 원래는 X 진행 -> SetPositionX(값) [-> 끝나면 SetPositionX(끝값)] -> Y 진행 -> SetPositionY(값) [-> SetPositionY(끝값)].
        // SetPositionX/Y 는 SetPosition(pivotPosVec.WithX/Y(v), 오프셋) 이고 SetPosition 의 결과(pivotPosVec, 자식 위치, 화면 고정 값, UpdatePosition)는
        // 마지막 호출의 인자로만 정해진다(오프셋은 그 사이 안 바뀜). 그래서 최종 (X, Y) 로 한 번만 부른다.
        private static void StepPair(Rec r, Rec n, float td)
        {
            if (!r.Started) Startup(r);
            if (!n.Started) Startup(n);
            float tr = r.Pos + td; bool dr = false; if (tr >= r.Dur) { tr = r.Dur; dr = true; }
            float tn = n.Pos + td; bool dn = false; if (tn >= n.Dur) { tn = n.Dur; dn = true; }
            r.Pos = tr; r.Stepped = true; n.Pos = tn; n.Stepped = true;
            Apply(r, tr, true);
            Apply(n, tn, true);
            float x = dr ? r.FEnd : r.FLast, y = dn ? n.FEnd : n.FLast;
            var pos = new Vector2(x, y);
            if (!PosFast.Try(r, pos))
            {
                setPos(r.D, pos, pivotOffRef(r.D));
                PosFast.Remember(r);
            }
            if (dr) { r.Running = false; fastDirty = true; Completed++; }
            if (dn) { n.Running = false; fastDirty = true; Completed++; }
#if DEV || AUTOTEST
            if (DecoSim.Capturing) { DecoSim.Stepped(r); DecoSim.Stepped(n); }
#endif
        }

        private static void PositionUpdate(Rec r, float value)
        {
            var pos = pivotPosRef(r.D);
            if (r.Key == 1) pos.x = value; else pos.y = value;
            if (PosFast.Try(r, pos)) return;
            // Keep the original axis setter and exception boundary on fallback.
            if (r.Key == 1) setPosX(r.D, value, pivotOffRef(r.D));
            else setPosY(r.D, value, pivotOffRef(r.D));
            PosFast.Remember(r);
        }

        // Kill(true) / KillAll(true): 끝 위치로 한 번 (시작 전이면 시작 처리부터)
        private static void Complete(Rec r)
        {
            DecoEngine.DetachRecord(r);
            if (r.BatchSlot >= 0) BatchRelease(r, true);
            BatchShadowCancel(r);
            fastDirty = true;
            if (!r.Running) return;
            if (!r.Started) Startup(r);
            r.Pos = r.Dur;
            r.Running = false;
            r.Stepped = true;
            try { Apply(r, r.Dur); OnUpdate(r); OnComplete(r); }
            catch (Exception ex) { Error(ex); }
            BatchShadowCancel(r); // Startup can have enrolled an unstarted completion.
#if DEV || AUTOTEST
            if (DecoSim.Capturing) DecoSim.Completed(r);
#endif
            if (Edition.Dev && r.Shadow != null && r.Shadow.active) { try { r.Shadow.Complete(true); } catch { } }
        }

        public static bool KillPrefix(Tween t, bool complete)
        {
            if ((object)t == null) return true;
            var r = t.id as Rec;
            if (r == null) return true;
            DecoEngine.DetachRecord(r);
            if (r.BatchSlot >= 0) BatchRelease(r, true);
            BatchShadowCancel(r);
            if (complete) { Killed++; Complete(r); }
            else if (r.Running) { r.Running = false; fastDirty = true; Dropped++; if (r.Shadow != null) r.Shadow.Kill(false); }
#if DEV || AUTOTEST
            if (DecoSim.Capturing) DecoSim.Cancelled(r);
#endif
            return false;   // 표 자체는 꺼진 객체라 DOTween 에 넘길 것이 없다
        }
        // Complete(t) / Complete(t, withCallbacks): 트위너는 어느 쪽이든 끝값 + OnComplete (DOTween 과 같음)
        public static bool CompletePrefix(Tween t)
        {
            if ((object)t == null) return true;
            var r = t.id as Rec;
            if (r == null) return true;
            if (r.Running) { Killed++; Complete(r); }
            return false;
        }
        internal static long Listed;
        public static void PlayingPostfix(List<Tween> __0, ref List<Tween> __result)
        {
            DecoEngine.RestoreAll();
            if (batchOn) BatchRestoreAll();
            int n = 0;
            for (int i = 0; i < recs.Count; i++) if (recs[i].Running) n++;
            if (n == 0) return;
            // 원래 DOTween 은 진행 중인 것이 없으면 null 을 돌려준다. 모드 표가 있으면 원래는 진행 중인 DOTween 애니메이션이었으므로 목록을 만든다.
            // 게임은 넘긴 목록(ResetScene)이나 돌려받은 목록(WaitForStartCo) 중 하나를 쓴다. 둘 다 채운다 (같은 목록이면 한 번)
            if (__0 != null) AddRunning(__0);
            if (__result == null) __result = __0 ?? AddRunning(new List<Tween>(n));
            else if (!ReferenceEquals(__result, __0)) AddRunning(__result);
            Listed += n;
            Lg.I("[장식 애니메이션] 게임이 재생 중인 애니메이션 목록을 가져감 (멈춤/체크포인트 시작): 모드 애니메이션 " + n + "개를 함께 넘김");
        }
        private static List<Tween> AddRunning(List<Tween> list)
        {
            for (int i = 0; i < recs.Count; i++) if (recs[i].Running) list.Add(recs[i].Proxy);
            return list;
        }
        public static void KillAllPrefix(bool complete)
        {
            DecoEngine.RestoreAll();
            if (batchOn) BatchRestoreAll();
            fastDirty = true;
            if (recs.Count == 0 && batchCount == 0 && DecoEngine.Count == 0) { LastFrameMs = 0; return; }
            var copy = recs.ToArray();
            foreach (var r in copy)
            {
                BatchShadowCancel(r);
                if (complete) Complete(r);
                else if (r.Running) { r.Running = false; Dropped++; }
#if DEV || AUTOTEST
                if (DecoSim.Capturing) DecoSim.Cancelled(r);
#endif
                r.InList = false;
            }
            recs.Clear();
            DecoEngine.Forget();
        }

        // scnGame.ResetScene 앞(SceneReset): 게임이 재생 중인 DOTween 을 Kill() (완료 없이) 하는 것과 같이, 진행 중인 표를 그 자리에서 버린다.
        // 모드 표는 꺼진 객체라 게임이 받는 DOTween.PlayingTweens 목록에 없어서, 안 버리면 에디터에서도 계속 돌며 장식을 곡 중 값으로 되돌렸다.
        internal static void DropAll() { KillAllPrefix(false); }

        // DOTweenComponent.Update 앞:DOTween 과 같은 dt 로, 만든 순서대로 진행
        private static bool Finite(float value){return !float.IsNaN(value)&&!float.IsInfinity(value);}
        private static void PrepareNative(float td)
        {
            activeNativeEpoch=0;
            if(!NativeMotion.Enabled||NativeMotion.Failed||recs.Count<NativeMotion.Minimum||!Finite(td))return;
            if(!NativeMotion.EnsureCompatible())return;
            long token=++nativeEpoch;
            int n=0;
            for(int i=0;i<recs.Count && n<NativeMotion.Capacity;i++)
            {
                var r=recs[i];
                if(!r.Running||!r.Started||r.E!=Ease.Linear||r.Key==7||r.Key==8||r.Key==9||r.Key==11)continue;
                float pos=r.Pos+td;if(pos>=r.Dur)pos=r.Dur;
                if(!(r.Dur>0)||!Finite(pos)||!Finite(r.Dur)||!Finite(r.FStart)||!Finite(r.FChange))continue;
                NativeMotion.Start[n]=r.FStart;NativeMotion.Change[n]=r.FChange;
                NativeMotion.Position[n]=pos;NativeMotion.Duration[n]=r.Dur;
                r.NativeEpoch=token;r.NativeIndex=n++;
            }
            if(NativeMotion.Run(n))activeNativeEpoch=token;
        }
#if AUTOTEST
        internal static bool SampOn;
        internal static readonly long[] sampTicks = new long[16], sampCalls = new long[16];
        internal static long sampCompactTicks, sampLoopTicks, sampFrames, sampRecs, sampBatchTicks;
        internal static string SampReport()
        {
            double tk = System.Diagnostics.Stopwatch.Frequency / 1e6; long f = Math.Max(1, sampFrames);
            string[] nm = { "?", "위치X(단독)", "위치Y(단독)", "피벗X", "피벗Y", "회전", "?", "크기X", "크기Y", "색", "투명도", "시차배율", "시차X", "시차Y", "위치쌍(X+Y)", "그 밖" };
            var sb = new System.Text.StringBuilder();
            sb.Append("표본 프레임 ").Append(sampFrames).Append(" 루프 전체 프레임당 ").Append((sampLoopTicks / tk / 1000.0 / f).ToString("F3")).Append("ms (기록 ").Append((sampRecs / (double)f).ToString("F0")).Append("개) 정리(Compact) ").Append((sampCompactTicks / tk / 1000.0 / f).ToString("F3")).Append("ms | 호출별(Stopwatch 쌍 약 0.05us 포함): ");
            double sum = 0;
            for (int k = 0; k < 16; k++) if (sampCalls[k] > 0)
            { double ms = sampTicks[k] / tk / 1000.0 / f; sum += ms; sb.Append(nm[k]).Append(" 프레임당 ").Append((sampCalls[k] / (double)f).ToString("F0")).Append("번 ").Append((sampTicks[k] / tk / sampCalls[k]).ToString("F2")).Append("us = ").Append(ms.ToString("F3")).Append("ms, "); }
            sb.Append("호출 합 ").Append(sum.ToString("F3")).Append("ms");
            sb.Append(" | batch 포함 ").Append((sampBatchTicks / tk / 1000.0 / f).ToString("F3")).Append("ms/frame (merge+maintenance 포함, 전체 루프에 이미 포함)");
            if (DecoEngine.Enabled) sb.Append(" | decoengine: ").Append(DecoEngine.Command("state"));
            return sb.ToString();
        }
        internal static void SampReset() { Array.Clear(sampTicks, 0, 16); Array.Clear(sampCalls, 0, 16); sampBatchTicks = sampCompactTicks = sampLoopTicks = sampFrames = sampRecs = 0; }
#endif
#if AUTOTEST
        internal static int AblateMask;   // 자동 시험 decoablate: 키 비트마스크. 화면이 달라지는 측정 전용 설정
#endif
        public static void UpdatePrefix()
        {
#if DEV || AUTOTEST
            if (FrameCompare.Paused) return;
#endif
            if (DisplayPace.Light) return;
#if DEV || AUTOTEST || GPUDECO
            GpuCpuUpdateFrame=Time.frameCount;
            if (GpuDecoPlayer.Available) DecoBake.AdvanceClock();
            #if DEV || AUTOTEST
            if (!GpuDecoPlayer.Product) DecoBake.ObserveGpuFrame();
#endif
#if DEV || AUTOTEST
            if (GpuDecoPlayer.Available) DecoBake.AdoptFrame();
#endif
#if DEV || AUTOTEST
            if (DecoSim.Capturing) DecoSim.BeginFrame(recs, batchOn || DecoEngine.Enabled || GroupEnabled || NativeMotion.Enabled);
#endif
#endif
            UpdateEvalMemo.NewFrame();
            if (batchCount != 0 && !BatchAllowed()) BatchRestoreAll();
#if DEV || AUTOTEST
            UpdateCostProbe.Frame(recs);
#endif
#if DEV || AUTOTEST
            if (DecoSim.Capturing && recs.Count == 0 && batchCount == 0 && DecoEngine.Count == 0) DecoSim.EndFrame(recs, 0f);
#endif
            if (recs.Count == 0 && batchCount == 0 && DecoEngine.Count == 0) { LastFrameMs = 0; return; }
            GroupFrameStart();
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            float dt = (DOTween.useSmoothDeltaTime ? Time.smoothDeltaTime : Time.deltaTime) * DOTween.timeScale;
            dt = DisplayPace.TakeDt(dt);
            float td = dt * 1f;   // 애니메이션마다의 timeScale 은 1
            Frames++;
            DecoEngine.BeginFrame();
            bool batchRan = false, packed = false;
#if AUTOTEST
            bool sampFrame = SampOn && (Frames & 15) == 0;
            long sampFrameStart = sampFrame ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
#endif
            if (!(td < 1E-06f && td > -1E-06f))
            {
                DecoEngine.Update(td);
                BatchShadowBegin(td);
                if (batchOn && BatchAllowed())
                {
#if AUTOTEST
                    long batchStart = sampFrame ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
#endif
                    BatchFrame(td); batchRan = true;
#if AUTOTEST
                    if (sampFrame) sampBatchTicks += System.Diagnostics.Stopwatch.GetTimestamp() - batchStart;
#endif
                }
                else
                {
                if (batchCount != 0) BatchRestoreAll();
                PrepareNative(td); bool whole = !Edition.Dev && !Prof && !DecoEngine.Enabled && !GroupEnabled && !NativeMotion.Enabled && !PosFast.Enabled && PairXY && (object)setPos != null && PairAllowed();
#if DEV || AUTOTEST
                whole = whole && !DecoSim.Capturing && !UpdateCostProbe.InWindow;
#endif
#if AUTOTEST
                whole = whole && AblateMask == 0 && !sampFrame;
#endif
                whole = whole && AnimStep.BeginDecos(recs, td); int hold = 0, ahead = !whole && TightLate.Prefetch && recs.Count >= 24 && TightLate.AheadOk() ? 0 : int.MaxValue;
                for (int i = 0; i < recs.Count; i++)
                {
                    if (whole && i >= hold) { i = AnimStep.Decos(recs, i); if (i >= recs.Count) break; hold = i + AnimStep.Run; }
#if DEV || AUTOTEST
                    if (whole) AnimStep.Left(recs[i]);
#endif
                    if (i >= ahead) { ahead = i + 16; TightLate.AheadRecs(recs, i, Math.Min(16, recs.Count - i)); }
                    var r = recs[i];
                    if (!r.Running) { fastDirty = true; if (whole) AnimStep.Ended(i); continue; }
                    if (DecoEngine.Enabled && r.EngineSkipFrame == Time.frameCount) continue;
#if AUTOTEST
                    if (AblateMask != 0 && r.Key >= 0 && r.Key < 31 && (AblateMask & (1 << r.Key)) != 0) continue;   // (측정 전용) 이 키의 기록은 진행하지 않는다: 비용 귀속용
#endif
                    if (GroupEnabled && !Prof && GroupAllowed())
                    {
                        fastDirty = true;
                        if (!GroupNative(r))
                        {
                            int count = GroupCount(i);
                            if (count > 1) { StepGroup(i, count, td); i += count - 1; continue; }
                            // A singleton may still form the existing PairXY
                            // (its two axes need not have matching clocks/ease).
                        }
                        else GroupReason(1); // Keep the existing native Apply + PairXY path.
                    }
                    // 같은 장식의 위치 X·Y 가 나란히 있으면(한 효과가 만든 짝) 한 번의 SetPosition 으로 합친다
                    if (r.Key == 1 && PairXY && !Prof && i + 1 < recs.Count && (object)setPos != null && PairAllowed())
                    {
                        var n = recs[i + 1];
                        if (n.Key == 2 && n.Running && ReferenceEquals(n.D, r.D))
                        {
                            Steps += 2; PairSteps++;
#if AUTOTEST
                            long sp0 = sampFrame ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
#endif
                            try { StepPair(r, n, td); }
                            catch (Exception ex) { r.Running = false; n.Running = false; fastDirty = true; Error(ex); }
#if AUTOTEST
                            if (sampFrame) { sampTicks[14] += System.Diagnostics.Stopwatch.GetTimestamp() - sp0; sampCalls[14]++; }
#endif
                            if (whole) { if (!r.Running) AnimStep.Ended(i); if (!n.Running) AnimStep.Ended(i + 1); }
                            i++;
                            continue;
                        }
                    }
                    Steps++;
#if AUTOTEST
                    long ss0 = sampFrame ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
#endif
                    try { Step(r, td); }
                    catch (Exception ex) { r.Running = false; fastDirty = true; Error(ex); }   // DOTween 안전 모드: 예외가 나면 그 애니메이션을 끝냄
                    if (whole && !r.Running) AnimStep.Ended(i);
#if AUTOTEST
                    if (sampFrame) { int sk = r.Key >= 0 && r.Key < 14 ? r.Key : 15; sampTicks[sk] += System.Diagnostics.Stopwatch.GetTimestamp() - ss0; sampCalls[sk]++; }
#endif
                }
                if (whole) { AnimStep.EndDecos(recs, out int done, out int pairs, out bool dirty); Steps += done; PairSteps += pairs; if (dirty) fastDirty = true; packed = true; }
                }
            }
            BatchShadowEnd();
            DecoEngine.Admit();
            DecoEngine.EndFrame();
            GpuResumeAuditFrame(td);
#if DEV || AUTOTEST
            if (DecoSim.Capturing) DecoSim.EndFrame(recs, td);
#endif
#if AUTOTEST
            long sampCompact0 = sampFrame ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
#endif
            if (!Edition.Dev)
            {
                if (packed) Pack(); else if (!batchRan && !FastMaySkipCompact()) Compact();
            }
#if AUTOTEST
            if (sampFrame) { long now = System.Diagnostics.Stopwatch.GetTimestamp(); sampCompactTicks += now - sampCompact0; sampLoopTicks += now - sampFrameStart; sampFrames++; sampRecs += recs.Count + batchCount; }
#endif
            long elapsedTicks = System.Diagnostics.Stopwatch.GetTimestamp() - t0;
            LastFrameMs = elapsedTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            UpdateMs += LastFrameMs;
            if (groupProbe) groupTicks += elapsedTicks;
#if DEV || AUTOTEST
            UpdateCostProbe.FrameEnd(LastFrameMs);
#endif
        }

        // 개발자용: DOTween 이 짝을 갱신한 뒤 비교
        public static void UpdatePostfix()
        {
#if DEV || AUTOTEST
            if (FrameCompare.Paused) return;
#endif
            if (!Edition.Dev || recs.Count == 0) return;
            for (int i = 0; i < recs.Count; i++)
            {
                var r = recs[i];
                if (r.Shadow == null) { r.Stepped = false; continue; }
                if (r.Stepped || r.SStepped)
                {
                    VerifySteps++;
                    string diff = null;
                    if (r.Stepped != r.SStepped) diff = "진행한 프레임이 다름 (모드 " + r.Stepped + ", DOTween " + r.SStepped + ")";
                    else if (r.Key == 9) { if (!C4(r.CLast, r.SC)) diff = "색 " + r.CLast.ToString("R") + " / " + r.SC.ToString("R"); }
                    else if (r.Key == 7) { if (B(r.VLast.x) != B(r.SV.x)) diff = "크기X " + r.VLast.x.ToString("R") + " / " + r.SV.x.ToString("R"); }
                    else if (r.Key == 8) { if (B(r.VLast.y) != B(r.SV.y)) diff = "크기Y " + r.VLast.y.ToString("R") + " / " + r.SV.y.ToString("R"); }
                    else if (r.Key == 11) { if (B(r.VLast.x) != B(r.SV.x) || B(r.VLast.y) != B(r.SV.y)) diff = "시차배율 " + r.VLast.ToString("R") + " / " + r.SV.ToString("R"); }
                    else if (B(r.FLast) != B(r.SF)) diff = "키 " + r.Key + " " + r.FLast.ToString("R") + " / " + r.SF.ToString("R");
                    if (diff == null && (!r.Running) != r.SDone) diff = "끝난 프레임이 다름 (모드 " + (!r.Running) + ", DOTween " + r.SDone + ")";
                    if (diff != null) { VerifyMismatch++; MismatchByKey[r.Key]++; if (First.Length < 600) First += " [" + diff + ", 위치 " + r.Pos.ToString("R") + "/" + r.Dur.ToString("R") + "]"; }
                }
                r.Stepped = false; r.SStepped = false;
                if (!r.Running) { VerifyN++; if (r.Shadow.active) r.Shadow.Kill(false); r.Shadow = null; }
            }
            Compact();
        }
        private static bool C4(Color a, Color b) { return B(a.r) == B(b.r) && B(a.g) == B(b.g) && B(a.b) == B(b.b) && B(a.a) == B(b.a); }
        private static int B(float f) { return InstantMove.Bits(f); }

        private static void Compact()
        {
            CompactRecords(recs);
            fastDirty = false;
        }
        // 끝난 기록의 자리를 훑으면서 적어 두었다: 남는 것은 들여다보지 않고 그 사이를 통째로 당긴다
        private static void Pack()
        {
            fastDirty = false; int dead = AnimStep.Dead(out var at); if (dead == 0) return;
#if DEV || AUTOTEST
            List<Rec> want = null; if (AnimStep.Verify) { want = new List<Rec>(recs.Count); foreach (var r in recs) if (r.Running) want.Add(r); }
#endif
            var a = ListPack<Rec>.Items(recs); int n = recs.Count, w = 0, from = 0;
            for (int k = 0; k < dead; k++) { int i = at[k]; var r = a[i]; BatchShadowCancel(r); r.InList = false; if (i > from) w = ListPack<Rec>.Move(a, from, i, w); from = i + 1; }
            w = ListPack<Rec>.Move(a, from, n, w); if (w < n) recs.RemoveRange(w, n - w);
#if DEV || AUTOTEST
            if (want != null) AnimStep.Packed(want, recs);
#endif
        }
        private static void CompactRecords(List<Rec> records)
        {
#if DEV || AUTOTEST
            List<Rec> want = null; if (AnimStep.Verify) { want = new List<Rec>(records.Count); foreach (var r in records) if (r.BatchSlot < 0 && r.Engine == null && (r.Running || (Edition.Dev && r.Shadow != null))) want.Add(r); }
#endif
            var a = ListPack<Rec>.Items(records); int n = records.Count, w = 0, from = 0;
            for (int i = 0; i < n; i++)
            {
                var r = a[i];
                if (r.BatchSlot < 0 && r.Engine == null) // resident ownership is not a recs entry
                {
                    if (r.Running || (Edition.Dev && r.Shadow != null)) continue;
                    BatchShadowCancel(r); r.InList = false;
                }
                if (i > from) w = ListPack<Rec>.Move(a, from, i, w); from = i + 1;
            }
            w = ListPack<Rec>.Move(a, from, n, w); if (w < n) records.RemoveRange(w, n - w);
#if DEV || AUTOTEST
            if (want != null) AnimStep.Packed(want, records);
#endif
        }

        private static void Error(Exception ex)
        {
            Errors++;
            if (First.Length < 600) First += " [예외: " + ex.GetType().Name + " " + ex.Message + "]";
        }

        // 설정을 끄면 진행 중인 것을 DOTween 처럼 끝까지 가게 할 수는 없으니 완료시킨다 (Kill(true) 와 같음)
        internal static void FinishAll() { KillAllPrefix(true); }

        // (자동 시험 animstat) 지금 도는 애니메이션: 종류별 수와 그중 안 그리는(투명) 장식 대상 수
#if DEV || AUTOTEST
        // Probe-only live view: never mutate or retain its records.
        internal static System.Collections.Generic.IReadOnlyList<Rec> ProbeRecords => batchCount == 0 ? recs : new List<Rec>(BatchView());
        internal static HashSet<scrDecoration> RunningDecorations()
        {
            var set = new HashSet<scrDecoration>();
            foreach (var r in BatchView()) if (r != null && r.Running) set.Add(r.D);
            return set;
        }
        // 장식마다 도는 속성 조합 (위치X=1 위치Y=2 회전=5 크기X=7 크기Y=8 색=9 투명도=10) -> 가장 흔한 것들
        internal static string KeyCombos()
        {
            var per = new Dictionary<scrDecoration, int>();
            foreach (var r in BatchView()) if (r != null && r.Running && r.Key >= 0 && r.Key < 31) { int m; per.TryGetValue(r.D, out m); per[r.D] = m | (1 << r.Key); }
            var cnt = new Dictionary<int, int>();
            foreach (var kv in per) { int c; cnt.TryGetValue(kv.Value, out c); cnt[kv.Value] = c + 1; }
            var l = new List<KeyValuePair<int, int>>(cnt); l.Sort((a, b) => b.Value.CompareTo(a.Value));
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < l.Count && i < 6; i++) { sb.Append(i > 0 ? ", " : "").Append('{'); bool f = true; for (int k = 0; k < 31; k++) if ((l[i].Key & (1 << k)) != 0) { sb.Append(f ? "" : "+").Append(k); f = false; } sb.Append("} ").Append(l[i].Value); }
            if (DecoEngine.Enabled) sb.Append(" | decoengine: ").Append(DecoEngine.Command("state"));
            return sb.ToString();
        }
#endif
        internal static string Stat()
        {
            var n = new int[16]; var h = new int[16]; int run = 0;
            var decs = new System.Collections.Generic.HashSet<scrDecoration>(); var hidDecs = new System.Collections.Generic.HashSet<scrDecoration>();
            foreach (var r in BatchView())
            {
                if (r == null || !r.Running || r.Key < 0 || r.Key >= 16) continue;
                run++; n[r.Key]++; decs.Add(r.D);
                if (InvisibleSkip.IsHidden(r.D)) { h[r.Key]++; hidDecs.Add(r.D); }
            }
            var sb = new System.Text.StringBuilder();
            sb.Append("도는 애니메이션 ").Append(run).Append("개(장식 ").Append(decs.Count).Append(", 그중 투명 ").Append(hidDecs.Count).Append(") 종류별[투명]:");
            string[] nm = { "?", "위치X", "위치Y", "피벗X", "피벗Y", "회전", "?", "크기X", "크기Y", "색", "투명도", "시차", "시차오프X", "시차오프Y", "?", "?" };
            for (int k = 0; k < 16; k++) if (n[k] > 0) sb.Append(' ').Append(nm[k]).Append(' ').Append(n[k]).Append('[').Append(h[k]).Append(']');
            sb.Append(" | 이번 프레임 갱신 ").Append(LastFrameMs.ToString("F2")).Append("ms");
            return sb.ToString() + GroupStat();
        }
        internal static string Summary()
        {
            if (Created == 0) return "";
            string s = string.Format(" | 장식 애니메이션 직접 처리: 만든 것 {0}개(동시 최대 {1}개), 끝까지 감 {2}, 끊겨서 완료 {3}, 버림 {4}, 기록 다시 씀 {8}, 새 표 객체 {10}, 갱신에 쓴 시간 {5:F0}ms ({6}프레임), 게임이 멈출 때 넘겨준 것 {9}{7}",
                Created, Peak, Completed, Killed, Dropped, UpdateMs, Frames, Errors > 0 ? ", 예외 " + Errors : "", Reused, Listed, NewProxies);
            if (Edition.Dev) s += " (검증: 진짜 DOTween 과 나란히 " + VerifyN + "개, 프레임 " + VerifySteps + "번 중 다름 " + VerifyMismatch + " [위치X " + MismatchByKey[1] + ", 위치Y " + MismatchByKey[2] + ", 회전 " + MismatchByKey[5] + ", 크기X " + MismatchByKey[7] + ", 크기Y " + MismatchByKey[8] + ", 색 " + MismatchByKey[9] + ", 불투명도 " + MismatchByKey[10] + ", 피벗 " + (MismatchByKey[3] + MismatchByKey[4]) + ", 시차배율 " + MismatchByKey[11] + ", 시차 " + (MismatchByKey[12] + MismatchByKey[13]) + "]" + First + ")";
            else if (First.Length > 0) s += First;
            if (Prof && Steps > 0)
            {
                double us = UpdateMs * 1000.0 / Steps, tk = System.Diagnostics.Stopwatch.Frequency / 1e6;
                s += string.Format(" | 애니메이션 한 번 진행 평균 {0:F2}us (진행 {1}번, 프레임당 {2:F0}번)", us, Steps, Frames > 0 ? (double)Steps / Frames : 0);
                string[] nm = { "", "위치X", "위치Y", "피벗X", "피벗Y", "회전", "", "크기X", "크기Y", "색", "불투명도", "시차배율", "시차X", "시차Y" };
                for (int k = 1; k <= 13; k++) if (ProfN[k] > 0) s += string.Format(", {0} 계산 {1:F2}+설정 {2:F2}us", nm[k], ProfApply[k] / tk / ProfN[k], ProfSet[k] / tk / ProfN[k]);
            }
            return s + GroupStat();
        }
        internal static void ResetStats() { ResetGroup(); Array.Clear(MismatchByKey, 0, 16); Created = Completed = Killed = Dropped = Frames = VerifyN = VerifySteps = VerifyMismatch = Errors = 0; Peak = 0; UpdateMs = 0; First = ""; Reused = 0; NewProxies = 0; Steps = 0; Array.Clear(ProfN, 0, 16); Array.Clear(ProfApply, 0, 16); Array.Clear(ProfSet, 0, 16); }
    }
}
