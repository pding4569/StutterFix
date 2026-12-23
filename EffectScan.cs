using System;
using System.Diagnostics;
using System.Reflection;
using HarmonyLib;

namespace StutterFix
{
    // 어느 효과가 시작될 때 화면이 멈추는지 찍는다.
    //
    // 지금까지 좁혀진 것:
    //   137.8초의 441ms 중 402ms가 Update 단계 -> 그중 398ms가 scrVfxPlus.Update 한 번
    //   scrVfxPlus.Update 는 곡 위치가 되면 예약된 효과를 꺼내 StartEffect 를 부르는 일만 한다
    //   30~45ms짜리 잔펀치도 대부분 같은 함수다
    //
    // 즉 "맵 특정 구간에서 끊긴다"의 정체는 그 구간에서 시작되는 효과다.
    // 효과 종류마다 처음 쓸 때 셰이더나 화면 버퍼를 만드는 비용이 있을 수 있으므로
    // 이름과 걸린 시간, 몇 번째 사용인지까지 남긴다.
    public static class EffectScan
    {
        internal static bool Enabled = Edition.Dev || Main.MeasureBuild;   // 통계/로그 (측정용 플레이어 빌드도). 효과 나누기는 이 값과 상관없이 돈다
        internal static float LogOverMs = 3f;
#if AUTOTEST
        struct SlowFxEntry { internal Type Type; internal int Frame,Tags,Targets; internal double Song,Ms; internal float Duration; internal uint Properties; internal string FirstTag; }
        static SlowFxEntry[] slowFx;
        static int slowFxCount,slowFxDropped;
        static bool slowFxArmed;
        static double slowFxFrom,slowFxTo,slowFxThreshold;
        internal static void ClearSlowFx()
        {slowFxArmed=false;slowFx=null;slowFxCount=slowFxDropped=0;}
        internal static string SlowFxCommand(string arg)
        {
            var a=arg.Split(new[]{' '},StringSplitOptions.RemoveEmptyEntries);
            var inv=System.Globalization.CultureInfo.InvariantCulture;
            if(a.Length==4 && a[0]=="arm")
            {
                double from=double.Parse(a[1],inv),to=double.Parse(a[2],inv),threshold=double.Parse(a[3],inv);
                if(!(from>=0 && to>from && to<=3600 && threshold>=0 && threshold<=1000))throw new ArgumentException("slowfx range/threshold");
                ClearSlowFx();slowFx=new SlowFxEntry[512];slowFxFrom=from;slowFxTo=to;slowFxThreshold=threshold;slowFxArmed=true;
                return "SLOWFX_ARM from="+from.ToString("R",inv)+" to="+to.ToString("R",inv)+" threshold_ms="+threshold.ToString("R",inv)
                    +" capacity=512 extra_clock_reads=0 per_frame_hook=0 performance_acceptance=False";
            }
            if(arg=="off"){ClearSlowFx();return "SLOWFX_OFF";}
            if(arg!="report")throw new ArgumentException("slowfx arm <from> <to> <ms>|report|off");
            slowFxArmed=false;
            var text=new System.Text.StringBuilder("SLOWFX_REPORT count="+slowFxCount+" dropped="+slowFxDropped+" scope=outer_StartEffect_elapsed_includes_waits");
            for(int i=0;i<slowFxCount;i++)
            {
                var e=slowFx[i];text.Append("\nSLOWFX_SAMPLE song=").Append(e.Song.ToString("F6",inv)).Append(" frame=").Append(e.Frame)
                    .Append(" ms=").Append(e.Ms.ToString("F6",inv)).Append(" type=").Append(e.Type?.FullName??"null")
                    .Append(" duration=").Append(e.Duration.ToString("R",inv)).Append(" tags=").Append(e.Tags).Append(" targets=").Append(e.Targets)
                    .Append(" properties=").Append(e.Properties.ToString("X",inv)).Append(" first_tag=").Append(e.FirstTag??"-");
            }
            return text.ToString();
        }
        static void CaptureSlowFx(object effect,double ms)
        {
            // Reuse the timing already needed by EffectBudget. No new timers,
            // reflection scans, strings, effect-instance roots or file IO here.
            if(!slowFxArmed || ms<slowFxThreshold)return;
            var conductor=scrConductor.instance;if(!conductor)return;
            double song=conductor.songposition_minusi;if(song<slowFxFrom || song>slowFxTo)return;
            if(slowFxCount==slowFx.Length){slowFxDropped++;return;}
            var entry=new SlowFxEntry{Type=effect?.GetType(),Frame=UnityEngine.Time.frameCount,Song=song,Ms=ms,Targets=-1};
            if(effect is ffxMoveDecorationsPlus move)FastMove.SlowFxShape(move,out entry.FirstTag,out entry.Tags,out entry.Targets,out entry.Duration,out entry.Properties);
            slowFx[slowFxCount++]=entry;
        }
#endif

        internal static int StartedThisFrame;
        internal static double MsThisFrame;

        private static readonly System.Collections.Generic.Dictionary<string, int> useCount
            = new System.Collections.Generic.Dictionary<string, int>();

        internal static void Install(Harmony harmony)
        {
            try
            {
                var baseType = AccessTools.TypeByName("ffxPlusBase");
                if (baseType == null) { Lg.E("ffxPlusBase 없음"); return; }

                // 같은 이름의 함수가 여러 개인 타입이 있다. AccessTools.DeclaredMethod 는 그럴 때 예외를 던지고,
                // 그 예외 하나 때문에 설치가 통째로 중단됐었다. 이름으로 전부 찾아 하나씩 따로 감싼다.
                int count = 0;
                foreach (var t in baseType.Assembly.GetTypes())
                {
                    if (!baseType.IsAssignableFrom(t) || t.ContainsGenericParameters) continue;
                    foreach (var m in t.GetMethods(AccessTools.all))
                    {
                        if (m.Name != "StartEffect" || m.DeclaringType != t) continue;
                        if (m.IsAbstract || m.ContainsGenericParameters) continue;
                        try
                        {
                            // Post 는 finalizer 로 건다: 효과가 예외를 던져도 반드시 돌아야 효과 나누기의 중첩 수(depth)가 맞는다.
                            // (postfix 였을 때는 예외 한 번이면 depth 가 남아, 다음 재시작까지 모든 효과가 "내부 호출" 로 보였다)
                            // 게임 것 두 가지(StartEffect(), StartEffect(scrPlanet))는 원래 함수 정보와 인자 배열을 받지 않는다. 받으면 효과마다
                            // GetMethodFromHandle 과 새 배열이 두 번씩 든다(DD 279~293초 긴 프레임에서 0.33ms). 쓰이는 곳은 효과를 미룰 때뿐이다.
                            var ps = m.GetParameters(); string pre = LeanPre && m.ReturnType == typeof(void) ? ps.Length == 0 && m.DeclaringType == baseType ? nameof(PreBase) : ps.Length == 1 && ps[0].ParameterType == typeof(scrPlanet) && m.IsVirtual ? nameof(PrePlanet) : nameof(Pre) : nameof(Pre);
                            harmony.Patch(m,
                                prefix: new HarmonyMethod(typeof(EffectScan), pre),
                                finalizer: new HarmonyMethod(typeof(EffectScan), nameof(Post)));
                            count++;
                        }
                        catch { }
                    }
                }
                // StartEffect 28개가 합계 1ms인데 scrVfxPlus.Update 는 404ms였다.
                // 시간이 효과 시작이 아니라 그 앞의 걸러내기에 있을 수 있으므로 그쪽도 같이 센다.
                int checks = 0;
                if (Edition.Dev) foreach (var m in baseType.GetMethods(AccessTools.all))
                {
                    if (m.Name != "IsAllowedByVisualSettings" || m.IsAbstract) continue;
                    try
                    {
                        harmony.Patch(m,
                            prefix: new HarmonyMethod(typeof(EffectScan), nameof(CheckPre)),
                            postfix: new HarmonyMethod(typeof(EffectScan), nameof(CheckPost)));
                        checks++;
                    }
                    catch { }
                }

                Lg.I("[효과] StartEffect " + count + "개, 걸러내기 " + checks + "개 감쌈");
            }
            catch (Exception ex)
            {
                Lg.E("[효과] 설치 실패: " + ex.Message);
            }
        }

        // ── 타일 등장 연출 ────────────────────────────────────────────
        // 28~40초의 박자 끊김 프레임마다 시작된 효과는 전부 ffxFloorAppearPlus 였다.
        // 이 효과 자체는 타일 하나에 위치/크기/투명도 애니메이션을 거는 가벼운 일이다.
        // 그런데 곡 내내 박자마다 나오는데 끊김은 그 구간에만 있다. 그 구간 타일에
        // 무거운 것(딸린 장식 등)이 붙어 있는지 보려고 등장할 때마다 딸린 렌더러 수를 남긴다.
        internal static bool LogFloorAppear;   // 결론 남(평범한 타일, 원인 아님). 다시 볼 때만 켠다

        private static FieldInfo floorField, animTypeField;

        private static void DescribeFloorAppear(object instance)
        {
            try
            {
                var t = instance.GetType();
                if (floorField == null) floorField = AccessTools.Field(t, "floor");
                if (animTypeField == null) animTypeField = AccessTools.Field(t, "animType");

                var floor = floorField != null ? floorField.GetValue(instance) as UnityEngine.Component : null;
                if (floor == null) { Lg.I("[타일등장] 대상 없음"); return; }

                var tr = floor.transform;
                int renderers = floor.GetComponentsInChildren<UnityEngine.Renderer>(true).Length;
                Lg.I(string.Format("[타일등장] {0} | 방식 {1} | 자식 {2}개, 렌더러 {3}개",
                    floor.name, animTypeField != null ? animTypeField.GetValue(instance) : "?", tr.childCount, renderers));
            }
            catch (Exception ex) { Lg.I("[타일등장] 읽기 실패: " + ex.Message); }
        }

        private const bool LeanPre = true;
        private static readonly MethodBase startBase = AccessTools.DeclaredMethod(typeof(ffxPlusBase), "StartEffect", Type.EmptyTypes), startPlanet = AccessTools.DeclaredMethod(typeof(ffxPlusBase), "StartEffect", new[] { typeof(scrPlanet) });
        private static readonly object[] noArgs = new object[0];
        public static bool PreBase(ffxPlusBase __instance, out long __state)
        {
            __state = Stopwatch.GetTimestamp();
            if (EffectBudget.Holds(__instance)) { EffectBudget.Hold(__instance, startBase, noArgs); return false; }
            return Begin(__instance);
        }
        // 미룬 효과를 부를 때는 가상 호출이라, 함수 정보는 기본 클래스 것이면 된다(지금 불린 가장 바깥 함수와 같은 곳에 간다)
        public static bool PrePlanet(ffxPlusBase __instance, scrPlanet __0, out long __state)
        {
            __state = Stopwatch.GetTimestamp();
            if (EffectBudget.Holds(__instance)) { EffectBudget.Hold(__instance, startPlanet, new object[] { __0 }); return false; }
            return Begin(__instance);
        }
        private static bool Begin(object instance)
        {
            if (Edition.Dev && EffectBudget.OuterCall && instance is ffxMoveFloorPlus) mfTweens0 = DG.Tweening.DOTween.TotalActiveTweens();
            EffectBudget.Enter();
            return true;
        }
        // false 를 돌려주면 그 효과는 이번 프레임에 시작하지 않고 다음 프레임으로 밀린다.
        public static bool Pre(object __instance, MethodBase __originalMethod, object[] __args, out long __state)
        {
            __state = Stopwatch.GetTimestamp();
            // GetType().Name 은 부를 때마다 문자열을 새로 만든다. 효과가 시작될 때마다 돌던 자리라,
            // 기록이 꺼진 플레이어용에서는 아예 들어오지 않게 순서를 바꿨다.
            if (LogFloorAppear && __instance != null && GcControl.Paused && EffectBudget.OuterCall
                && __instance.GetType().Name == "ffxFloorAppearPlus") DescribeFloorAppear(__instance);
            if (!EffectBudget.ShouldRun(__instance, __originalMethod, __args)) return false;
            if (Edition.Dev && EffectBudget.OuterCall && __instance is ffxMoveFloorPlus) mfTweens0 = DG.Tweening.DOTween.TotalActiveTweens();
            EffectBudget.Enter();
            return true;
        }
        // (개발자용) 무거운 타일 이동 효과: 타일 범위와 살아 있는 트윈 수 변화 (2026-10-04, Lost Requiem 효과 하나 45ms)
        private static int mfTweens0, mfLogged;
        private static readonly AccessTools.FieldRef<ffxMoveFloorPlus, int> mfStart = AccessTools.FieldRefAccess<ffxMoveFloorPlus, int>("start");
        private static readonly AccessTools.FieldRef<ffxMoveFloorPlus, int> mfEnd = AccessTools.FieldRefAccess<ffxMoveFloorPlus, int>("end");
        private static readonly AccessTools.FieldRef<ffxMoveFloorPlus, int> mfGap = AccessTools.FieldRefAccess<ffxMoveFloorPlus, int>("gapLength");
        private static readonly AccessTools.FieldRef<ffxPlusBase, float> mfDur = AccessTools.FieldRefAccess<ffxPlusBase, float>("duration");
        private static void LogMoveFloor(ffxMoveFloorPlus m, double ms)
        {
            if (mfLogged >= 40) return;
            mfLogged++;
            int tiles = (Math.Abs(mfEnd(m) - mfStart(m)) / (1 + Math.Max(0, mfGap(m)))) + 1;
            int after = DG.Tweening.DOTween.TotalActiveTweens();
            Lg.I(string.Format("[타일 이동] {0:F1}ms | 타일 {1}~{2} 간격 {3} (약 {4}개, 타일당 {5:F2}us) | 길이 {6} | 살아 있는 트윈 {7} -> {8}",
                ms, mfStart(m), mfEnd(m), mfGap(m), tiles, ms * 1000.0 / Math.Max(1, tiles), mfDur(m), mfTweens0, after));
        }

#if AUTOTEST
        internal static double SumMs; internal static long SumN;   // 구간 비교용(dropscan)
#endif
        public static void Post(object __instance, long __state)
        {
            double ms = (Stopwatch.GetTimestamp() - __state) * 1000.0 / Stopwatch.Frequency;
            EffectBudget.Exit(ms);
            if (Edition.Dev && EffectBudget.OuterCall && ms > 5.0) { var mf = __instance as ffxMoveFloorPlus; if ((object)mf != null) LogMoveFloor(mf, ms); }   // 바깥 호출이 끝난 뒤
            // 실시간 모니터가 "왜 끊겼는지"를 가리려면 플레이어용에서도 프레임마다 효과 시작 시간 합계가 필요하다.
            // 이미 잰 값을 더하기만 하므로 비용은 없다.
#if AUTOTEST
            if (EffectBudget.OuterCall) { SumMs += ms; SumN++; }
#endif
            if (EffectBudget.OuterCall) { FrameEffectMs += ms; FrameN++; var mv = __instance as ffxMoveDecorationsPlus; if ((object)mv != null) { FrameMoveMs += ms; if (durRef(mv) > 0f) FrameAnimMs += ms; } }
#if AUTOTEST
            if(slowFxArmed && EffectBudget.OuterCall)
                try{CaptureSlowFx(__instance,ms);}catch{slowFxArmed=false;}
#endif
            if (!Enabled) return;
            try { Record(__instance, ms); } catch { }   // finalizer 안이라 여기서 예외가 나면 안 된다
        }

        private static void Record(object __instance, double ms)
        {

            string name = __instance != null ? __instance.GetType().Name : "?";

            // 기본 클래스 -> 상속 클래스로 겹쳐 불리므로 바깥 호출만 센다 (예전엔 개수와 시간이 두 배로 찍혔다).
            // 이름은 종류별 개수와 시간으로 묶는다. 순서대로 300자를 이어 붙이던 때는 103초 끊김의
            // 주범(색 바꾸기 41ms 한 개)이 이동 효과 이름들에 밀려 잘려 나갔다.
            if (EffectBudget.OuterCall)
            {
                StartedThisFrame++;
                MsThisFrame += ms;
                NameStat st;
                if (!namesThisFrame.TryGetValue(name, out st)) { st = new NameStat(); namesThisFrame[name] = st; }
                st.Count++;
                st.Ms += ms;
            }
            int n;
            useCount.TryGetValue(name, out n);
            useCount[name] = n + 1;

            // 처음 쓰는 효과인지 알아야 한다. 처음만 느리다면 미리 한 번 돌려두는 것으로 해결된다.
            // 2400번째 사용에도 그대로 느린 것이 확인됐으므로, 이제는 무엇을 얼마나 건드리는지를 본다.
            if (ms >= LogOverMs && EffectBudget.OuterCall)
                Lg.I(string.Format("[효과] {0} {1:F0}ms ({2}번째 사용) {3}", name, ms, n + 1, Detail(__instance)));
        }

        // 효과가 몇 개의 타일을 건드리는지 본다.
        // ffxRecolorFloorPlus.StartEffect 는 start~end 구간의 타일마다
        // UpdateAngle / SetTrackStyle / ColorFloor 를 부르고 타일마다 애니메이션을 만든다.
        // 구간이 넓으면 한 번 시작하는 데 수십 ms가 걸리는 것이 당연하다.
        private static string Detail(object instance)
        {
            if (instance == null) return "";
            try
            {
                var t = instance.GetType();
                var start = AccessTools.Field(t, "start");
                var end = AccessTools.Field(t, "end");
                if (start == null || end == null) return "";
                int s = Convert.ToInt32(start.GetValue(instance));
                int e = Convert.ToInt32(end.GetValue(instance));

                string extra = "";
                var dur = AccessTools.Field(t, "colorAnimDuration") ?? AccessTools.Field(t, "duration");
                if (dur != null) extra = ", 지속 " + Convert.ToDouble(dur.GetValue(instance)).ToString("F2");

                return "타일 " + s + "~" + e + " (" + (e - s + 1) + "개)" + extra;
            }
            catch { return ""; }
        }

        private class NameStat { public int Count; public double Ms; }
        // 매 프레임 비우지 않고 0으로 되돌려 재사용한다 (프레임마다 새로 만들면 그 자체가 할당이다)
        private static readonly System.Collections.Generic.Dictionary<string, NameStat> namesThisFrame
            = new System.Collections.Generic.Dictionary<string, NameStat>();

        internal static string LastNames = "";
        internal static string CurNames() { return FrameEffectMs >= 4 ? NamesByCost() : ""; }
        private static string NamesByCost()
        {
            var list = new System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<string, NameStat>>();
            foreach (var kv in namesThisFrame) if (kv.Value.Count > 0) list.Add(kv);
            list.Sort((a, b) => b.Value.Ms.CompareTo(a.Value.Ms));
            var sb = new System.Text.StringBuilder();
            foreach (var kv in list)
            {
                if (sb.Length > 0) sb.Append(", ");
                sb.Append(kv.Key.Replace("Plus", "")).Append(" ×").Append(kv.Value.Count).Append(' ').Append(kv.Value.Ms.ToString("F0")).Append("ms");
            }
            return sb.ToString();
        }

        internal static int ChecksThisFrame;
        internal static double CheckMsThisFrame;

        public static void CheckPre(out long __state)
        {
            __state = Stopwatch.GetTimestamp();
        }

        public static void CheckPost(long __state)
        {
            if (!Enabled) return;
            ChecksThisFrame++;
            CheckMsThisFrame += (Stopwatch.GetTimestamp() - __state) * 1000.0 / Stopwatch.Frequency;
        }

        internal static string FrameSummary()
        {
            return string.Format("효과 {0}개 시작 {1:F0}ms [{4}], 걸러내기 {2}회 {3:F0}ms",
                StartedThisFrame, MsThisFrame, ChecksThisFrame, CheckMsThisFrame, NamesByCost());
        }

        // 지난 프레임과 이번 프레임의 효과 시작 시간 합계 (항상 켜짐)
        internal static double FrameEffectMs, LastFrameEffectMs, FrameMoveMs, LastFrameMoveMs, FrameAnimMs, LastFrameAnimMs;   // 그중 장식 이동, 그중 길이 있는(애니메이션을 만드는) 장식 이동
        private static readonly HarmonyLib.AccessTools.FieldRef<ffxPlusBase, float> durRef = HarmonyLib.AccessTools.FieldRefAccess<ffxPlusBase, float>("duration");
        internal static int FrameN, LastFrameN;

        internal static void ResetFrame()
        {
            // (측정용) 효과가 무거웠던 프레임은 효과 종류별 시간을 남겨 둔다 (가장 무거운 프레임 목록에 붙임)
            if (Edition.Dev || Main.MeasureBuild) LastNames = FrameEffectMs >= 4 ? NamesByCost() : "";
            LastFrameEffectMs = FrameEffectMs; LastFrameMoveMs = FrameMoveMs; LastFrameN = FrameN; LastFrameAnimMs = FrameAnimMs; FrameAnimMs = 0;
            FrameParts.ResetFrame();
            FrameMoveMs = 0; FrameN = 0;
            FrameEffectMs = 0;
            StartedThisFrame = 0;
            MsThisFrame = 0;
            ChecksThisFrame = 0;
            CheckMsThisFrame = 0;
            foreach (var st in namesThisFrame.Values) { st.Count = 0; st.Ms = 0; }
        }
    }
}
