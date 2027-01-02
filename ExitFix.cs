using System;
using System.Reflection;
using System.Collections.Generic;
using ADOFAI;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    // 편집으로 나가기(scnEditor.SwitchToEditMode) 멈춤 줄이기: 판 중에 안 바뀐 장식은 다시 설정(Setup)을 가볍게.
    //
    // 2026-09-27 Arche(타일 4139, 장식 28835, 효과 약 11만 개), 개발자용 측정: 나가기 2.6초 =
    //   장식 다시 설정(scrDecorationManager.ResetDecorations) 1.5초: 장식마다 Setup(하나 50us: 이벤트 값 읽기 + 엔진 설정 수십 번)
    //   타일 다시 만들기(MakeLevel) 0.76초: 타일마다 붙어 있던 효과 컴포넌트를 하나씩 DestroyImmediate (11만 5천 번).
    //     뒤에서부터 지우기, 그동안 타일 충돌체 꺼 두기 둘 다 0.76초 그대로 - 유니티의 컴포넌트 지우기 값 자체라 손대지 않는다.
    //
    // Setup 은 장식 이벤트 값으로 장식의 모든 상태를 처음부터 다시 정한다. 재생 시작(마지막 장식 다시 설정) 뒤로 한 번도 안 바뀐 장식이면,
    // 그 결과는 지금 상태와 같다. 그래서 나가기에서는 장식마다:
    //   바뀌었는지 판단 = (1) 재생 시작 때 찍어 둔 값(Setup 이 정하고, 곡 중 효과가 바꾸는 필드 전부)과 지금 값이 같고
    //                     (2) 필드에 남지 않는 설정(깊이, 마스크 깊이, 히트박스 갱신, Setup)이 그 뒤로 불린 적 없고
    //                     (3) 장식 이벤트 데이터 전체(LoadFix 지문)와 장식 목록·이미지·붙은 타일이 그대로
    //                     (4) SetBlendMode(None) 가 두는 재질 상태(블렌드 효과 꺼짐, 셰이더, 메시 재질) 그대로
    //   안 바뀐 장식 = Setup 중 결과가 "지금 값 그대로" 인 설정은 건너뛰고, 나머지는 게임 함수를 그대로 부른다:
    //     이미지 확인(GetOrAddSprite), 놓는 기준 위치(SetPlacementType), 태그 목록 등록(과 태그 없는 장식의 "NO TAG" 빼기),
    //     점 샘플링 키워드·텍스처 반복 끔(SetSprite 끝), 마스크 캐시·타일링 갱신 알림,
    //     위치(SetPosition: 카메라·시차·회전·크기까지 다시 계산), 색(ApplyColor), 보임(SetVisible), 필터 목록, 에디터 클릭 상자.
    //   바뀐 장식, 그 밖의 종류(글자, 오브젝트, 파티클), 히트박스·블렌드·마스크·타일에 붙음·행성 따라감·"components" 가 있는 장식은 원래 Setup.
    //   장식 순서대로 섞어서 부르므로 태그 목록 순서, 마스크 캐시 알림 순서도 원래와 같다.
    // 개발자용 검증(exit-verify.txt 가 있으면 나가기마다): 가볍게 한 결과를 넓게 찍고(StateDump), 같은 프레임에 원래 방식으로 전부
    // 다시 설정해 다시 찍어 이름별로 비교한다(끝 상태는 원래 방식 결과).
    // 2026-09-27 자동 시험(재생 -> 나가기, 재생 -> 다시 하기 -> 나가기): Arche, Windflower, DDONGSSADA3302, HELLO (BPM) 2026, QuomodocunquizE,
    //   Battle Against A True Hero, 7777, Plum - Timeline 에서 가볍게 한 장식 전부 원래 방식과 같음, 매니저 목록도 같음.
    //   검증이 잡은 것: 태그 없는 장식을 Setup 이 "NO TAG" 목록에 넣었다가 곧바로 빼는 동작(따라 하게 고침).
    //   검증기 시험("sabotage"): 500개마다 하나씩 정렬·위치·색·태그 목록을 일부러 틀리게 하면 4종류 모두 잡음.
    internal static unsafe partial class ExitFix
    {
        internal static bool Enabled = true;
        internal static bool Verify;   // (개발자용) exit-verify.txt
        internal static long Exits, LightTotal, FullTotal, Fallbacks, VerifyRuns, VerifyDiffDecos, VerifyDiffGlobal;
        internal static string LastLine = "";
        private static bool foreignChecked, foreign;

        private static readonly AccessTools.FieldRef<scrDecorationManager, List<scrDecoration>> allRef = AccessTools.FieldRefAccess<scrDecorationManager, List<scrDecoration>>("allDecorations");
        private static readonly AccessTools.FieldRef<scrDecoration, bool> rendEnRef = AccessTools.FieldRefAccess<scrDecoration, bool>("rendererEnabled");
        private static readonly AccessTools.FieldRef<scrVisualDecoration, DecorationBlendMode> blendRef = AccessTools.FieldRefAccess<scrVisualDecoration, DecorationBlendMode>("blendMode");
        private static readonly AccessTools.FieldRef<scrVisualDecoration, MaskingType> maskRef = AccessTools.FieldRefAccess<scrVisualDecoration, MaskingType>("maskingType");
        private static readonly AccessTools.FieldRef<scrVisualDecoration, TextureManager.CustomSprite> spriteRef = AccessTools.FieldRefAccess<scrVisualDecoration, TextureManager.CustomSprite>("_sprite");
        private static readonly AccessTools.FieldRef<scrVisualDecoration, Material> meshMatRef = AccessTools.FieldRefAccess<scrVisualDecoration, Material>("meshRendererMat");
        private static readonly AccessTools.FieldRef<scrDecorationManager, HashSet<scrVisualDecoration>> alphaSetRef = AccessTools.FieldRefAccess<scrDecorationManager, HashSet<scrVisualDecoration>>("decorationsToUpdateAlphaMaskCache");
        private static readonly AccessTools.FieldRef<scrDecorationManager, HashSet<string>> tileKeysRef = AccessTools.FieldRefAccess<scrDecorationManager, HashSet<string>>("textureKeysToUpdate");
        private static Action<scrDecoration> applyColor;

        internal static void Install(Harmony h)
        {
            try
            {
                var sw = AccessTools.Method(typeof(scnEditor), "SwitchToEditMode");
                var rd = AccessTools.Method(typeof(scrDecorationManager), "ResetDecorations");
                var setup = AccessTools.Method(typeof(scrDecoration), "Setup");
                var ac = AccessTools.Method(typeof(scrDecoration), "ApplyColor");
                if (sw == null || rd == null || setup == null || ac == null) { Lg.I("[나가기] 게임 코드 모양이 달라 끔"); return; }
                applyColor = AccessTools.MethodDelegate<Action<scrDecoration>>(ac);   // 가상 호출 (scrVisualDecoration.ApplyColor, 여기 붙은 패치 포함)
                h.Hook(sw, prefix: new HarmonyMethod(typeof(ExitFix), nameof(SwitchPrefix)), finalizer: new HarmonyMethod(typeof(ExitFix), nameof(SwitchFinalizer)));
                var play = AccessTools.Method(typeof(scnEditor), "Play", Type.EmptyTypes);
                if (play != null) h.Hook(play, prefix: new HarmonyMethod(typeof(ExitFix), nameof(PlayPrefix)), finalizer: new HarmonyMethod(typeof(ExitFix), nameof(PlayFinalizer)));
                // 다른 앞 패치(LoadFix·TransitionFix 의 건너뛰기)가 정한 뒤에 본다
                h.Hook(rd, prefix: new HarmonyMethod(typeof(ExitFix), nameof(ResetPrefix)) { priority = Priority.Last }, postfix: new HarmonyMethod(typeof(ExitFix), nameof(ResetPostfix)));
                // 필드에 흔적이 안 남는 설정: 불리면 그 장식은 "바뀜"
                var touch = new HarmonyMethod(typeof(ExitFix), nameof(Touch));
                h.Hook(setup, prefix: touch);
                InstallCollider(h, setup);
                InstallObject(h, touch);
                InstallStay(h);
                foreach (var m in typeof(scrVisualDecoration).GetMethods(AccessTools.all))
                    if (m.DeclaringType == typeof(scrVisualDecoration) && (m.Name == "SetDepth" || m.Name == "SetMaskingDepth" || m.Name == "UpdateHitbox"))
                        h.Hook(m, prefix: touch);
                var mt = AccessTools.Method(typeof(scrVisualDecoration), "SetMaskingTarget"); if (mt == null) KeepOn = false; else h.Hook(mt, prefix: new HarmonyMethod(typeof(ExitFix), nameof(MaskTouch)));
                if (Edition.Dev)
                {
                    Verify = System.IO.File.Exists(System.IO.Path.Combine(Main.Entry.Path, "exit-verify.txt"));
                    Sabotage = Verify && System.IO.File.ReadAllText(System.IO.Path.Combine(Main.Entry.Path, "exit-verify.txt")).Contains("sabotage");
                    if (Verify) Lg.I("[나가기] (개발자용) 나가기마다 원래 방식과 비교함");
                }
                foreach (var m in typeof(scnGame).GetMethods(AccessTools.all))
                    if (m.Name == "LoadLevel" && m.DeclaringType == typeof(scnGame) && !m.IsAbstract) h.Hook(m, prefix: new HarmonyMethod(typeof(ExitFix), nameof(LoadLevelPrefix)));
                Lg.I("[나가기] 설치");
            }
            catch (Exception ex) { Lg.I("[나가기] 설치 실패: " + ex.Message); }
        }

        internal static bool Exiting, PlayStarting;
        private static bool dataSame;   // 이번 되돌리기에서 장식 데이터가 지난번 그대로였다(적어 둔 것을 다시 쓸 필요가 없다)
        public static void SwitchPrefix() { Exiting = true; if (Enabled) BoxLater.StopBegin(); }
        public static Exception SwitchFinalizer(Exception __exception) { Exiting = false; BoxLater.StopEnd(); return __exception; }
        // 에디터 재생 시작(scnEditor.Play): 재생 준비 끝의 다시 설정(FinishCustomLevelLoading)도 같은 방식. 편집 화면에서 손대지 않은 장식은
        // 지난 다시 설정(나가기) 뒤 그대로다. 편집으로 바뀐 장식은 Setup 을 거치거나(표시) 이벤트 값이 바뀌어(지문) 원래대로 한다.
        public static void PlayPrefix() { PlayStarting = true; }
        public static Exception PlayFinalizer(Exception __exception) { PlayStarting = false; LoadAAPlay.Forget(); return __exception; }
        // 에디터에서 죽고 다시 하기(TransitionFix.InRestart): 판이 끝난 뒤 장식을 처음 상태로 되돌리는 것은 나가기와 같다.
        // Arche 다시 하기 3.0초 중 장식 다시 설정이 1.3~1.45초씩 두 번(ResetScene 끝, 재생 준비 끝 FinishCustomLevelLoading).
        // 가볍게 하는 것은 ResetScene 안의 다시 설정(나가기와 같은 자리)과, 같은 다시 하기에서 그 뒤에 찍은 값이 있을 때의 재생 준비 끝뿐이다.
        // ResetScene 쪽을 건너뛰고(TransitionFix) 재생 준비 끝에서 재생 시작 때 찍은 값으로 가볍게 하면, 그 사이에 바뀐 장식 변환(회전·위치·크기)을
        // 놓쳤다(2026-10-04 검증: Windflower 10개, HELLO 2026 180~190개). 그래서 가볍게 할 수 있으면 TransitionFix 는 건너뛰지 않는다(LightReady).
        private static bool baseAtSceneReset;   // 지금 값이 이번 다시 하기의 ResetScene 안에서 찍은 것인가
        internal static bool LightReady { get { return Enabled && haveBase && !baseFromOpen && ADOBase.isLevelEditor; } }
        // 게임 화면에서 죽고 다시 하기: 장식 다시 설정은 ResetScene 안의 한 번뿐이다(Arche 1.2초). 첫 다시 하기는 원래대로 하고 끝에서 값을 찍어,
        // 두 번째부터 가볍게 한다(나가기와 같은 자리, 같은 판단). 재생 시작에는 다시 설정이 없어서 맵을 연 직후 값은 쓰지 않는다.
        internal static bool GameRestartReset { get { return TransitionFix.InRestartGame && SceneReset.Resetting && !ADOBase.isLevelEditor; } }
        private static string Label { get { return stayRun ? "[장식 남기기]" : Exiting ? "[나가기]" : TransitionFix.InRestart || TransitionFix.InRestartGame ? "[다시 하기]" : "[재생 시작]"; } }

        // ── 재생 시작 때 찍어 두는 값 ──
        private struct Base
        {
            public scrVisualDecoration D;
            public bool Ok;   // 가볍게 할 수 있는 종류
            public Vector2 PivotPos, PivotOff, ParOff, Scale, StartPos, TexScale;
            public float Rot, StartRot, ScaleMul, Opa, RepX, RepY, MulX, MulY;
            public Color Col;
            public bool RendEn, ForceHide, LockRot, LockScale, Smooth;
            public DecPlacementType Place;
            public TextureManager.CustomSprite Sprite;
            public DecorationBlendMode Blend; public MaskingType Mask;
            public scrFloor Floor;
            public int FloorNum;
            public LevelEvent Source;
            public HashSet<string> Tags;
            public int TagsCount;
            public string MaskTarget, DecoTag;
            public string[] RemoveTags;   // Setup 의 "예전 태그 - 새 태그" (지금 태그 집합과 이벤트 태그 문자열로 정해진다)
        }
        private static Base[] bases = new Base[0];
        private static List<scrDecoration> baseList;
        private static int filled;
        private static bool baseFromOpen;
        internal static bool HaveOpenBase => haveBase && baseFromOpen;
        // 새 맵 파일을 열 때: 지난 맵의 값 기록을 버린다 (다음 다시 설정까지는 원래 방식으로 돈다)
        internal static void Forget()
        {
            if (filled > 0) Array.Clear(bases, 0, filled);
            filled = 0; baseList = null; baseCount = 0; haveBase = baseFromOpen = false;
            touched.Clear(); ForgetObjects(); KeepForget(); StayForget();
        }
#if AUTOTEST
        internal static bool FlushOnLoad = true;
#endif
        public static void LoadLevelPrefix()
        {
#if AUTOTEST
            SystemMonitor.Mark("load"); if (FlushOnLoad) GL.Flush();
#endif
            ForgetLevelRecords(false); try { CutDraw.Forget(); TileRest.NewLevel(); FontFeat.Warm(); } catch { } LeakGuard.NoteLevel(); }
        // 지난 맵의 장식·타일·효과를 들고 있는 기록을 모두 놓는다. 맵 파일을 열 때와, 그 맵의 장면이 지워진 직후(left, LeakGuard.LeaveLevel)에 부른다
        internal static void ForgetLevelRecords(bool left)
        {
            try { UndoShare.Forget(); LoadAAPlay.NewLevel(); Forget(); LoadFix.ForgetFingerprints(); TilePrep.Forget(); FfxReuse.ForgetKept(); } catch { }
            try { FfxReuse.Prune(); } catch { } try { EffectBudget.ForgetDecos(); } catch { } try { ShapeReuse.ForgetLevel(); } catch { } try { Dormancy.ForgetLevel(); } catch { } try { LoadFix.ForgetLevel(); } catch { } try { BeatFix.ForgetLevel(); } catch { } try { MeshWarm.ForgetLevel(); } catch { } try { RunLod.ForgetLevel(); } catch { } try { FastMove.ForgetLevel(); } catch { } try { TrackFloorBatch.ForgetLevel(); } catch { } try { ObjFloorBatch.ForgetLevel(); } catch { } try { FfxSort.ForgetLevel(); } catch { }
#if DEV || AUTOTEST || GPUDECO
            if (left) try { DecoBake.DropLeftLevel(); } catch { }
#endif
            if (left) { try { FastBlend.DropDead(); } catch { } try { FfxReuse.LeaveLevel(); } catch { } try { ImageOffload.LeaveLevel(); } catch { } try { Precheck.LeaveLevel(); } catch { } try { DecoTrim.LeaveLevel(); } catch { } try { LazySprite.LeaveLevel(); } catch { } try { TileCull.StopAll(); } catch { } }
        }

        internal static bool CaptureOpen(scrDecorationManager mgr)
        {
            baseFromOpen = true; openShownDone = false; openAt = Time.unscaledTime;
            try { Capture(mgr); }
            catch { Forget(); throw; }
            if (!haveBase) Forget();
            return HaveOpenBase;
        }

        internal static void ForgetOpen() { if (baseFromOpen) Forget(); }
        private static int baseCount;
        private static bool haveBase;
        private sealed class RefEq : IEqualityComparer<scrDecoration>
        {
            public bool Equals(scrDecoration a, scrDecoration b) { return ReferenceEquals(a, b); }
            public int GetHashCode(scrDecoration o) { return System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(o); }
        }
        private static readonly HashSet<scrDecoration> touched = new HashSet<scrDecoration>(new RefEq());

        public static void Touch(scrDecoration __instance) { if (haveBase) touched.Add(__instance); }

        private static bool lightRan;

        public static bool ResetPrefix(scrDecorationManager __instance, bool __runOriginal)
        {
            lightRan = false;
            if (!__runOriginal) return false;
            if (baseFromOpen && LoadAAPlay.AtFirstReset) return true;
            if (baseFromOpen && GameRestartReset && Enabled && haveBase)
            {
                // 게임 화면 첫 다시 하기: 맵을 연 직후 값으로 (LoadAAPlay.AfterGameOpen)
                string block = null;
                try
                {
                    block = LoadAAPlay.GameRetryBlock(__instance);
                    if (block == null && Light(__instance, true)) { lightRan = true; haveBase = false; LoadAAPlay.GameRetryDone(); return false; }
                }
                catch (Exception ex) { keepNow = false; Fallbacks++; block = ex.GetType().Name; Lg.I("[다시 하기] 연 직후 값으로 가볍게 실패, 원래대로: " + ex.Message); }
                LoadAAPlay.GameBlock = block;
                LoadAAPlay.GameRetryDone();
                haveBase = false;
                return true;
            }
            bool restartOk = TransitionFix.InRestart && (SceneReset.Resetting || baseAtSceneReset);
            if (!baseFromOpen && ((Exiting || PlayStarting || restartOk) && ADOBase.isLevelEditor || GameRestartReset) && Enabled && haveBase)
            {
                try { if (Light(__instance, false)) { lightRan = true; haveBase = false; return false; } }
                catch (Exception ex) { keepNow = false; Fallbacks++; Lg.I("[나가기] 가볍게 다시 설정 실패, 원래대로: " + ex.Message); }
            }
            haveBase = false;   // 원래 다시 설정 중에는 표시하지 않는다(끝나면 새로 찍는다)
            return true;
        }

        internal static bool LightFromOpen(scrDecorationManager mgr)
        {
            haveBase = false;
            return Light(mgr, true);
        }

        public static void ResetPostfix(scrDecorationManager __instance, bool __runOriginal)
        {
            if (!__runOriginal && !lightRan) return;   // 원래가 돌았거나 우리가 가볍게 했을 때만 (가볍게 하면 원래를 건너뛰어 __runOriginal 이 false)
            lightRan = false;   // 가볍게 한 뒤에도 찍는다(결과가 원래 방식과 같음 - 검증)
            baseFromOpen = false;
            if (!Enabled || !(ADOBase.isLevelEditor || GameRestartReset)) return;
            baseAtSceneReset = TransitionFix.InRestart && SceneReset.Resetting;
            try { Capture(__instance); } catch (Exception ex) { haveBase = false; Lg.I("[나가기] 값 찍기 실패: " + ex.Message); }
        }

        private static void Capture(scrDecorationManager mgr)
        {
            var all = allRef(mgr);
            if (all == null || !ADOBase.customLevel) { haveBase = false; return; }
            if (bases.Length < all.Count) bases = new Base[all.Count + 256];
            // 지난번이 더 많았으면 그 뒤 칸을 비운다 (지난 맵의 지워진 장식을 계속 붙잡았다: Arche 뒤 다른 맵에서 장식 2만 8천 개)
            if (filled > all.Count) Array.Clear(bases, all.Count, filled - all.Count);
            filled = all.Count;
            for (int i = 0; i < all.Count; i++)
            {
                if (KeepSkips(i)) continue;   // 지난번 값 그대로
                bases[i] = default(Base);
                var v = all[i] as scrVisualDecoration;
                if ((object)v == null || v == null) continue;
                ref Base b = ref bases[i];
                b.D = v;
                var ev = v.sourceLevelEvent;
                b.Source = ev;
                b.Ok = ev != null && ev.eventType == LevelEventType.AddDecoration && v.decType == DecorationType.Image && v.hitbox == HitboxType.None
                    && !v.stickToFloor && !v.syncFloorDepth
                    && (object)v.followPlanet == null && spriteRef(v) != null && v.tags != null && (object)v.parallax != null && !HasComponents(ev);
                if (!b.Ok) { if (Edition.Dev) Why(v, ev); continue; }
                try { Read(v, ref b); } catch { b.Ok = false; }   // 읽다 실패한 장식만 원래대로
            }
            CaptureObjects(all);
            KeepAfter(all);
            baseList = all; baseCount = all.Count;
            touched.Clear();
            haveBase = true;
            if (!(dataSame && markCount == all.Count && markFloors == ADOBase.lm.listFloors.Count)) StayMark(all);
            dataSame = false;
            if (Edition.Dev && whyCount.Count > 0) { Lg.I("[나가기] (개발자용) 값 찍기: 가볍게 못 하는 종류 " + StateDump.Top(whyCount, 12)); whyCount.Clear(); }
            if (Edition.Dev && DevRemoveMismatch > 0) { Lg.I("[나가기] (개발자용) 빼는 태그 계산이 원래 계산과 다른 장식 " + DevRemoveMismatch + "개 (원래 계산으로 씀)"); DevRemoveMismatch = 0; }
        }
        private static readonly Dictionary<string, int> whyCount = new Dictionary<string, int>();
        private static void Why(scrVisualDecoration v, LevelEvent ev)
        {
            string w = ev == null ? "이벤트 없음" : ev.eventType != LevelEventType.AddDecoration ? "이벤트 " + ev.eventType : v.decType != DecorationType.Image ? "종류 " + v.decType
                : v.hitbox != HitboxType.None ? "히트박스" : blendRef(v) != DecorationBlendMode.None ? "블렌드" : maskRef(v) != MaskingType.None ? "마스크"
                : v.stickToFloor ? "타일에 붙음" : v.syncFloorDepth ? "타일 깊이" : (object)v.followPlanet != null ? "행성 따라감" : spriteRef(v) == null ? "그림 없음"
                : v.tags == null ? "태그 없음" : (object)v.parallax == null ? "시차 없음" : HasComponents(ev) ? "components" : "?";
            int n; whyCount.TryGetValue(w, out n); whyCount[w] = n + 1;
        }

#if AUTOTEST
        // 가볍게 못 한 장식의 이유: 종류가 안 맞음 / 판 중에 손댐 / 값이 바뀜 / 그 밖의 판단
        internal static bool WhyFull; private static bool whyFirst;
        private static string MatWhy(scrVisualDecoration v, ref Base b)
        {
            var sr = v.spriteRenderer; var sm = sr.sharedMaterial; BlendModes.BlendMode want;
            string n = b.Blend + "/" + b.Mask + " ";
            if (sm == null) return n + "재질 없음";
            if (b.Blend == DecorationBlendMode.None) { if (sm.shader != scrDecorationManager.tileShader) return n + "셰이더 " + sm.shader.name; if (v.blendModeEffect.enabled || v.meshBlendModeEffect.enabled) return n + "블렌드 켜짐"; if (meshMatRef(v) == null || v.meshRenderer.sharedMaterial != meshMatRef(v)) return n + "메시 재질"; }
            else { bool sw = FastBlend.Settled(v.blendModeEffect, sr, sm); if (!sw && !v.blendModeEffect.enabled) return n + "블렌드 꺼짐 " + sm.name; if (!v.meshBlendModeEffect.enabled) return n + "메시 블렌드 꺼짐"; BlendKind(b.Blend, out want); if (v.blendModeEffect.BlendMode != want || v.meshBlendModeEffect.BlendMode != want) return n + "종류 다름"; if (v.blendModeEffect.UsePointSampling != !v.smoothing) return n + "샘플링"; }
            if (b.Mask != MaskingType.None) { if (sr.maskInteraction != Interaction(b.Mask)) return n + "상호작용 " + sr.maskInteraction; }
            return n + "타일·그림";
        }
        private static int objWhyShown;
        private static string ObjDiff(scrObjectDecoration o, ref ObjBase b)
        {
            var f = o.floor; var r = f.floorRenderer as FloorMeshRenderer; var s = new List<string>();
            if (!Eq(ADOBase.conductor.song.pitch, basePitch)) s.Add("곡 속도"); if (!Eq(ADOBase.conductor.bpm, baseBpm)) s.Add("bpm"); if (!ReferenceEquals(r.material, b.Mat)) s.Add("재질");
            if (!Eq(o.pivotPosVec, b.PivotPos)) s.Add("위치"); if (!Eq(o.pivotOffsetVec, b.PivotOff)) s.Add("중심"); if (!Eq(o.parallaxOffset, b.ParOff)) s.Add("시차 위치"); if (!Eq(o.scaleVec, b.Scale)) s.Add("크기"); if (!Eq(o.startPos, b.StartPos)) s.Add("시작 위치");
            if (!Eq(o.rotAngle, b.Rot) || !Eq(o.startRot, b.StartRot)) s.Add("회전"); if (!Eq(o.opacity, b.Opa)) s.Add("투명도"); if (!Eq(f.opacity, b.FloorOpa)) s.Add("타일 투명도"); if (!Eq(o.parallax.multiplier_x, b.MulX) || !Eq(o.parallax.multiplier_y, b.MulY)) s.Add("시차");
            if (!Eq(o.color, b.Col)) s.Add("색"); if (rendEnRef(o) != b.RendEn) s.Add("보임"); if (!Eq(f.specialAnimDuration, b.AnimDur)) s.Add("색 길이"); if (!Eq(f.speed, b.Speed)) s.Add("속도"); if (!Eq(r.color, b.Shown)) s.Add("보이는 색"); if (!Eq(f.topGlow.color, b.GlowShown)) s.Add("빛 색");
            if (f.topGlow.gameObject.activeSelf != b.GlowOn) s.Add("빛 켜짐"); if (f.floorIcon != b.Icon) s.Add("아이콘"); if (r.sortingOrder != b.Order) s.Add("순서"); if (!Eq(r.floorMesh._angle0, b.Angle0) || !Eq(r.floorMesh._angle1, b.Angle1)) s.Add("각도");
            if (!Eq(o.scaleMultiplier, b.ScaleMul)) s.Add("크기 배율"); if (o.forceHide != b.ForceHide) s.Add("숨김"); if (o.lockRotation != b.LockRot || o.lockScale != b.LockScale) s.Add("고정"); if (o.placementType != b.Place) s.Add("배치");
            if (!ReferenceEquals(o.parentFloor, b.Floor) || o.parentFloorNum != b.FloorNum) s.Add("부모 타일"); if (!ReferenceEquals(o.tags, b.Tags) || o.tags.Count != b.TagsCount) s.Add("태그"); if (!ReferenceEquals(o.decorationTag, b.DecoTag)) s.Add("장식 태그");
            if (!Eq(f.specialColor1, b.Color1) || !Eq(f.specialColor2, b.Color2)) s.Add("특수 색"); if (!Eq(o.floorGlowColor, b.Glow)) s.Add("빛 설정"); if (f.redSwirl != b.RedSwirl || f.graySetSpeedIcon != b.Gray || f.outline != b.Outline) s.Add("표시");
            if (r.floorMesh._curvaturePoints != b.Curv) s.Add("곡선"); if (!ReferenceEquals(o.sourceLevelEvent, b.Source)) s.Add("출처");
            if (s.Count == 0) { int fn = Math.Clamp(o.sourceLevelEvent.floor, 0, ADOBase.lm.listFloors.Count - 1); if (fn != o.parentFloorNum || !ReferenceEquals(ADOBase.lm.listFloors[fn], o.parentFloor)) s.Add("타일 번호"); else if (!SoftSame(o, ref b)) s.Add("부드러운 차이 회전 " + b.Rot); }
            if (s.Contains("보이는 색") && objWhyShown++ < 4) Lg.I("[나가기] (시험) 보이는 색 기준 " + b.Shown + " 지금 " + r.color + " 장식 색 " + o.color + "/" + b.Col + " 타일 투명도 " + f.opacity + "/" + b.FloorOpa + " 장식 투명도 " + o.opacity + "/" + b.Opa);
            return s.Count == 0 ? "그 밖" : string.Join("+", s.ToArray());
        }
        private static void CountFull(scrDecoration d, int i)
        {
            string w; var v = d as scrVisualDecoration;
            if (d is scrObjectDecoration ob && i < objs.Length) w = "타일 장식: " + (touched.Contains(d) ? "손댐" : !objs[i].Ok ? "종류 " + ob.objectType + (ob.floor ? " " + ob.floor.specialColorType + " " + ob.floor.floorIcon : "") : ObjDiff(ob, ref objs[i]));
            else if ((object)v == null) w = d.GetType().Name + (touched.Contains(d) ? " 손댐" : " 안 손댐");
            else if (!bases[i].Ok) { Why(v, v.sourceLevelEvent); return; }
            else if (whyFirst && !ReferenceEquals(bases[i].Source, d.sourceLevelEvent)) w = "그림: 출처 이벤트 다름";
            else w = touched.Contains(d) ? "그림: 손댐" : !HardSame(v, ref bases[i]) ? "그림: 값 바뀜 " + HardWhy(v, ref bases[i]) : "그림: " + MatWhy(v, ref bases[i]);
            int n; whyCount.TryGetValue(w, out n); whyCount[w] = n + 1;
        }
#endif
        private static bool HasComponents(LevelEvent ev)
        {
            string s = "";   // Setup 과 같은 방법으로 읽는다
            ev.TryGetAndSet("components", ref s);
            return !string.IsNullOrEmpty(s);
        }

        private static void Read(scrVisualDecoration v, ref Base b)
        {
            b.PivotPos = v.pivotPosVec; b.PivotOff = v.pivotOffsetVec; b.ParOff = v.parallaxOffset; b.Scale = v.scaleVec; b.StartPos = v.startPos; b.TexScale = v.textureScaleMultiplier;
            b.Rot = v.rotAngle; b.StartRot = v.startRot; b.ScaleMul = v.scaleMultiplier; b.Opa = v.opacity; b.RepX = v.repeatX; b.RepY = v.repeatY;
            b.MulX = v.parallax.multiplier_x; b.MulY = v.parallax.multiplier_y;
            b.Col = v.color; b.RendEn = rendEnRef(v); b.ForceHide = v.forceHide; b.LockRot = v.lockRotation; b.LockScale = v.lockScale; b.Smooth = v.smoothing;
            b.Place = v.placementType; b.Sprite = spriteRef(v); b.Blend = blendRef(v); b.Mask = maskRef(v); b.Floor = v.parentFloor; b.FloorNum = v.parentFloorNum;
            b.Tags = v.tags; b.TagsCount = v.tags.Count; b.MaskTarget = v.spriteAlphaMask != null ? v.spriteAlphaMask.targetTag : null; b.DecoTag = v.decorationTag;
            // Setup 의 계산은 tags.Except(ev["tag"].ToString().Split(' ', 빈 것 빼고)). tags 는 방금 Setup 이 그 나눈 결과로 만든 집합(비었으면 {"NO TAG"})이고
            // 게임 코드는 tags 를 통째로 바꿀 뿐 안을 고치지 않으므로(IL: stfld 만), 결과는 "태그 없는 장식이면 NO TAG, 아니면 없음" 이다.
            // (공백으로 나누므로 "NO TAG" 하나짜리 태그는 이벤트에서 나올 수 없다.) 나갈 때도 tags 는 같은 객체·같은 개수여야 한다.
            b.RemoveTags = v.tags.Count == 1 && v.tags.Contains("NO TAG") ? NoTagArr : EmptyArr;
            if (Edition.Dev)
            {
                var full = System.Linq.Enumerable.ToArray(System.Linq.Enumerable.Except(v.tags, v.sourceLevelEvent["tag"].ToString().Split(new char[1] { ' ' }, StringSplitOptions.RemoveEmptyEntries)));
                if (full.Length != b.RemoveTags.Length || (full.Length == 1 && full[0] != b.RemoveTags[0])) { DevRemoveMismatch++; b.RemoveTags = full; }
            }
        }
        private static readonly string[] NoTagArr = { "NO TAG" }, EmptyArr = new string[0];
        internal static long DevRemoveMismatch;

        // 찍어 둔 값과 지금 값이 모두 같은가 (float 는 비트까지: 같은 계산이면 같은 값)
        private static bool Same(scrVisualDecoration v, ref Base b)
        {
            return SoftSame(v, ref b) && HardSame(v, ref b);
        }
        // 효과가 바꿔도 같은 설정 함수로 되돌릴 수 있는 값 (위치·크기·회전·색·투명도·보임)
        private static bool SoftSame(scrVisualDecoration v, ref Base b)
        {
            return Eq(v.pivotPosVec, b.PivotPos) && Eq(v.pivotOffsetVec, b.PivotOff) && Eq(v.parallaxOffset, b.ParOff) && Eq(v.scaleVec, b.Scale)
                && Eq(v.rotAngle, b.Rot) && Eq(v.opacity, b.Opa) && rendEnRef(v) == b.RendEn
                && Eq(v.color.r, b.Col.r) && Eq(v.color.g, b.Col.g) && Eq(v.color.b, b.Col.b) && Eq(v.color.a, b.Col.a);
        }
        private static bool HardSame(scrVisualDecoration v, ref Base b)
        {
            return Eq(v.startPos, b.StartPos) && Eq(v.textureScaleMultiplier, b.TexScale)
                && Eq(v.startRot, b.StartRot) && Eq(v.scaleMultiplier, b.ScaleMul) && Eq(v.repeatX, b.RepX) && Eq(v.repeatY, b.RepY)
                && (object)v.parallax != null && Eq(v.parallax.multiplier_x, b.MulX) && Eq(v.parallax.multiplier_y, b.MulY)
                && v.forceHide == b.ForceHide && v.lockRotation == b.LockRot && v.lockScale == b.LockScale && v.smoothing == b.Smooth
                && v.placementType == b.Place && ReferenceEquals(spriteRef(v), b.Sprite) && ReferenceEquals(v.parentFloor, b.Floor) && v.parentFloorNum == b.FloorNum
                && ReferenceEquals(v.tags, b.Tags) && v.tags.Count == b.TagsCount && v.spriteAlphaMask != null && string.Equals(v.spriteAlphaMask.targetTag, b.MaskTarget, StringComparison.Ordinal)
                && ReferenceEquals(v.decorationTag, b.DecoTag)
                && v.hitbox == HitboxType.None && blendRef(v) == b.Blend && maskRef(v) == b.Mask && !v.stickToFloor && !v.syncFloorDepth
                && (object)v.followPlanet == null && v.decType == DecorationType.Image;
        }
#if AUTOTEST
        private static string HardWhy(scrVisualDecoration v, ref Base b)
        {
            if (!Eq(v.startPos, b.StartPos)) return "startPos";
            if (!Eq(v.textureScaleMultiplier, b.TexScale)) return "texScale";
            if (!Eq(v.startRot, b.StartRot)) return "startRot";
            if (!Eq(v.scaleMultiplier, b.ScaleMul)) return "scaleMul";
            if (!Eq(v.repeatX, b.RepX) || !Eq(v.repeatY, b.RepY)) return "repeat";
            if ((object)v.parallax == null || !Eq(v.parallax.multiplier_x, b.MulX) || !Eq(v.parallax.multiplier_y, b.MulY)) return "parallax";
            if (v.forceHide != b.ForceHide) return "forceHide";
            if (v.lockRotation != b.LockRot || v.lockScale != b.LockScale) return "lock";
            if (v.smoothing != b.Smooth) return "smooth";
            if (v.placementType != b.Place) return "place";
            if (!ReferenceEquals(spriteRef(v), b.Sprite)) return "sprite";
            if (!ReferenceEquals(v.parentFloor, b.Floor) || v.parentFloorNum != b.FloorNum) return "floor";
            if (!ReferenceEquals(v.tags, b.Tags) || v.tags.Count != b.TagsCount) return "tags";
            if (v.spriteAlphaMask == null || !string.Equals(v.spriteAlphaMask.targetTag, b.MaskTarget, StringComparison.Ordinal)) return "maskTarget";
            if (!ReferenceEquals(v.decorationTag, b.DecoTag)) return "decoTag";
            return "기타(히트박스·블렌드·마스크·붙기)";
        }
#endif
        private static bool Eq(float a, float b) { return BitConverter.SingleToInt32Bits(a) == BitConverter.SingleToInt32Bits(b); }
        private static bool Eq(Vector2 a, Vector2 b) { return Eq(a.x, b.x) && Eq(a.y, b.y); }

        // 다른 모드가 Setup 이나 건너뛰는 설정 함수를 고쳤으면 가볍게 하지 않는다(그 모드가 할 일이 빠지므로)
        private static readonly string[] BypassedSetupMethods = { "Setup", "SetBlendMode", "SetSprite", "SetTile", "SetTextureScaleMultiplier",
            "SetMaskingType", "SetMaskingTarget", "SetMaskingDepth", "UpdateHitbox", "SetScale", "SetDepth", "SetParallax", "SetColor", "SetOpacity", "SetRotation" };

        private static bool Foreign()
        {
            if (foreignChecked) return foreign;
            foreignChecked = true;
            var who = new List<string>();
            foreach (var t in new[] { typeof(scrDecoration), typeof(scrVisualDecoration) })
                foreach (var m in t.GetMethods(AccessTools.all))
                {
                    if (m.DeclaringType != t || Array.IndexOf(BypassedSetupMethods, m.Name) < 0) continue;
                    var info = Harmony.GetPatchInfo(m);
                    if (info == null) continue;
                    foreach (var grp in new[] { info.Prefixes, info.Postfixes, info.Transpilers, info.Finalizers })
                        foreach (var p in grp)
                        {
                            string o = p.owner;
                            if (o.StartsWith("StutterFix", StringComparison.OrdinalIgnoreCase)) continue;
                            // Quartz 3.0.8 IdleDecoTransformPatches: Setup 뒤 자기 변환 캐시만 무효로 한다. 가볍게 다시 설정한 장식에는 같은 무효화를 직접 불러 준다.
                            if (grp == info.Postfixes && m.Name == "Setup" && t == typeof(scrDecoration) && QuartzInvalidateFor(p.PatchMethod)) continue;
                            if (StutterFix.Foreign.Yield("장식 가볍게 다시 설정", m, o) && !who.Contains(o + ":" + m.Name)) who.Add(o + ":" + m.Name);
                        }
                }
            var rd = Harmony.GetPatchInfo(AccessTools.Method(typeof(scrDecorationManager), "ResetDecorations"));
            if (rd != null) foreach (var p in rd.Transpilers) if (!StutterFix.Foreign.Ours(p.owner) && StutterFix.Foreign.Yield("장식 가볍게 다시 설정", null, p.owner)) who.Add(p.owner + ":ResetDecorations");
            foreign = who.Count > 0;
            if (foreign) Lg.I("[나가기] 다른 모드가 장식 설정을 고쳐서 가볍게 다시 설정은 끔: " + string.Join(", ", who.ToArray()));
            return foreign;
        }

        private static Action<scrDecoration> quartzInvalidate;
        private static bool QuartzInvalidateFor(MethodInfo patch)
        {
            if (!TryQuartzInvalidate(patch, out var invalidate)) return false;
            quartzInvalidate = invalidate;
            Lg.I("[나가기] Quartz 장식 변환 캐시 무효화(Setup 뒤)를 가볍게 다시 설정에서도 직접 부름");
            return true;
        }

        private static bool TryQuartzInvalidate(MethodInfo patch, out Action<scrDecoration> invalidate)
        {
            invalidate = null;
            try
            {
                var dt = patch?.DeclaringType;
                if (dt == null || dt.FullName != "Quartz.Features.Optimizer.IdleDecoTransformPatches+SetupInvalidatePatch") return false;
                var outer = dt.DeclaringType;
                var inv = outer?.GetMethod("Invalidate", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(scrDecoration) }, null);
                if (inv == null || inv.ReturnType != typeof(void)) return false;
                invalidate = (Action<scrDecoration>)Delegate.CreateDelegate(typeof(Action<scrDecoration>), inv);
                return true;
            }
            catch { return false; }
        }

        private static string FirstPlaySetupBlock(out Action<scrDecoration> invalidate)
        {
            invalidate = null;
            foreach (var type in new[] { typeof(scrDecoration), typeof(scrVisualDecoration) })
                foreach (var method in AccessTools.GetDeclaredMethods(type))
                {
                    if (Array.IndexOf(BypassedSetupMethods, method.Name) < 0) continue;
                    var info = Harmony.GetPatchInfo(method);
                    if (info == null) continue;
                    foreach (var patch in info.Transpilers)
                        if (HarmonyResolve.Method(patch)?.DeclaringType?.Assembly != typeof(ExitFix).Assembly)
                        {
                            if (!StutterFix.Foreign.Ours(patch.owner) && !StutterFix.Foreign.Yield("첫 재생 장식 설정", method, patch.owner)) continue;
                            return $"transpiler:{method.Name}:{patch.owner}";
                        }
                    foreach (var group in new[] { info.Prefixes, info.Postfixes, info.Finalizers })
                        foreach (var patch in group)
                        {
                            var callback = HarmonyResolve.Method(patch);
                            if (callback?.DeclaringType?.Assembly == typeof(ExitFix).Assembly) continue;
                            if (group == info.Postfixes && method.Name == nameof(scrDecoration.Setup) &&
                                invalidate == null && TryQuartzInvalidate(callback, out var quartz)) { invalidate = quartz; continue; }
                            if (!StutterFix.Foreign.Ours(patch.owner) && !StutterFix.Foreign.Yield("첫 재생 장식 설정", method, patch.owner)) continue;
                            return $"bypassed_callback:{method.Name}:{patch.owner}";
                        }
                }
            return null;
        }

        // 나가기의 ResetDecorations 대신. 원래: 태그·히트박스 목록 비우고, 장식 목록 순서대로 Setup(ev) + hitOnce = false.
        // false 면 아무것도 안 했으니 원래대로 하면 된다.
        private static bool Light(scrDecorationManager mgr, bool first)
        {
            var all = allRef(mgr);
            var cl = ADOBase.customLevel;
            Action<scrDecoration> invalidate = quartzInvalidate;
            string why = null; bool byKind = false; dataSame = false;
            if (all == null || !cl) why = "맵 없음";
            else if (!ReferenceEquals(all, baseList) || all.Count != baseCount) why = "장식 목록이 바뀜";
            else if (first) why = FirstPlaySetupBlock(out invalidate);
            else if (Foreign()) why = "다른 모드";
            else if (stayRun) byKind = kindMoved + kindChanged != 0;
            else if (LoadFix.SameDecorationData()) dataSame = true;
            else if (StayKinds(all, ADOBase.lm.listFloors)) { byKind = true; StayLightPlays++; }   // 바뀐 장식만 원래대로 다시 설정한다
            else why = "장식 데이터가 바뀜";
            if (why != null)
            {
                if (first) LoadAAPlay.ResetBlock = why.Contains(":") ? why : "decoration_list";
                Lg.I(Label + " 장식 다시 설정 원래대로 (" + why + ")");
                return false;
            }
            if (!first) invalidate = quartzInvalidate;

            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            Exits++;
            var floors = ADOBase.lm.listFloors;
            string dir = System.IO.Path.GetDirectoryName(ADOBase.levelPath);
            var sprites = mgr.imageHolder.customSprites;   // Setup 이 그림을 찾는 곳
            bool editor = ADOBase.isLevelEditor;
            var tagged = mgr.taggedDecorations;
            bool verify = Verify && !stayRun;
            List<int> lightIdx = verify ? new List<int>() : null;
            HashSet<scrVisualDecoration> alphaBefore = null; HashSet<string> tileBefore = null; bool refreshBefore = SpriteAlphaMaskUtils.doRefreshMaskCache;
            if (verify) { alphaBefore = new HashSet<scrVisualDecoration>(alphaSetRef(mgr)); tileBefore = new HashSet<string>(tileKeysRef(mgr)); }

            tagged.Clear(); ForgetPass();
            mgr.hitboxEventTags.Clear();
            mgr.hitboxEventTagDecorations.Clear();
            int light = 0, full = 0, kept = 0; KeepBegin(all, floors);
#if AUTOTEST
            whyFirst = first;
#endif
            for (int i = 0; i < all.Count; i++)
            {
                int kind = byKind ? kinds[i] : 0; if (kind != 0 && keepNow && i < keepCount) keepMark[i] = 0;
                if (kind == 0 && keepNow && KeepOne(i, all, mgr, dir, sprites, tagged, editor)) { kept++; invalidate?.Invoke(all[i]); lightIdx?.Add(i); if (Sabotage && kept % BreakEvery(all) == 0) Sabotage1(mgr, (scrVisualDecoration)all[i], kept / BreakEvery(all)); continue; }
                var d = all[i];
                bool done = false; if (kind == 1 && d != null && !touched.Contains(d)) StayFloor(i, d, floors);
                if (kind == 2) { }
                else if (bases[i].Ok && ReferenceEquals(bases[i].D, d) && d != null && !touched.Contains(d) &&
                    (!first || ReferenceEquals(bases[i].Source, d.sourceLevelEvent)))
                    done = LightOne(mgr, bases[i].D, ref bases[i], floors, dir, sprites, tagged, editor);
                else if ((!first || FirstObjects) && i < objs.Length && objs[i].Ok && ReferenceEquals(objs[i].D, d) && d != null && !touched.Contains(d))
                    done = LightObject(objs[i].D, ref objs[i], floors, tagged, editor);
                if (done) { light++; invalidate?.Invoke(d); if (lightIdx != null) lightIdx.Add(i); if (Sabotage && light % BreakEvery(all) == 0 && d is scrVisualDecoration) Sabotage1(mgr, (scrVisualDecoration)d, light / BreakEvery(all)); }
                else
                {
#if AUTOTEST
                    if (WhyFull) CountFull(d, i);
#endif
                    if (stayRun) StaySetup(d); else d.Setup(d.sourceLevelEvent, out _); full++;
                    if (lightIdx != null && d is scrObjectDecoration) lightIdx.Add(i);   // 충돌체 한 번만 켜기·같은 점 건너뛰기도 비교한다
                }
                d.hitOnce = false;
            }
            KeepEnd(kept); light += kept;
            ForgetPass();
            try { Dormancy.MarkHitboxDirty(); } catch { }
#if AUTOTEST
            if (WhyFull) { Lg.I(Label + " 전체 설정 이유 " + StateDump.Top(whyCount, 14)); whyCount.Clear(); }
#endif
            double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            LightTotal += light; FullTotal += full;
            LastLine = string.Format("장식 {0}개 중 판 중에 안 바뀐 {1}개는 가볍게, {2}개는 원래대로 다시 설정 {3:F0}ms", all.Count, light, full, ms) + (kept > 0 ? " (지난 그대로 " + kept + "개)" : "");
            Lg.I(Label + " " + LastLine);
            if (verify) RunVerify(mgr, all, lightIdx, alphaBefore, tileBefore, refreshBefore);
            if (first)
            {
                LoadAAPlay.UsedThisReset = light;
                LoadAAPlay.ResetBlock = light > 0 ? null : "no_eligible_decoration";
            }
            return true;
        }

        internal static bool Restore = true; internal static long Restored;   // 위치·크기·색·투명도만 바뀐 장식도 가볍게
        internal static bool Wide = true;   // 블렌드·마스크 장식도 가볍게
        private static readonly Dictionary<DecorationBlendMode, BlendModes.BlendMode> blendKinds = new Dictionary<DecorationBlendMode, BlendModes.BlendMode>();
        private static bool BlendKind(DecorationBlendMode m, out BlendModes.BlendMode k)
        {
            if (blendKinds.TryGetValue(m, out k)) return true;
            if (!Enum.TryParse(m.ToString(), out k)) return false;   // 원래 코드와 같은 이름 변환
            blendKinds[m] = k; return true;
        }
        private static SpriteMaskInteraction Interaction(MaskingType t)
        {
            return t == MaskingType.VisibleInsideMask ? SpriteMaskInteraction.VisibleInsideMask : t == MaskingType.VisibleOutsideMask ? SpriteMaskInteraction.VisibleOutsideMask : SpriteMaskInteraction.None;
        }

        // ── 타일·행성 장식: Setup 하나 안에서 편집용 충돌체 켜기는 끝에 한 번만 ──
        // SetType 과 Setup 끝이 각각 SetCollider(true)(둘 다 끄고 하나를 켬)를 부르고, 그 사이에 켜진 채로 점을 두 번 다시 넣는다(Lost 타일 장식 1,628개).
        // Setup 안에서 켜짐을 읽는 곳은 없으므로 켜는 것만 끝으로 미룬다. 끝 상태는 같다.
        internal static bool OneCollider = true; internal static long ColliderSkips;
        private static scrObjectDecoration colliderOf; private static bool colliderWait;
        private static AccessTools.FieldRef<scrObjectDecoration, Behaviour> activeColl, polyColl; private static AccessTools.FieldRef<scrDecoration, Behaviour> editColl;
        private static void InstallCollider(Harmony h, MethodInfo setup)
        {
            try
            {
                var sc = AccessTools.DeclaredMethod(typeof(scrObjectDecoration), "SetCollider", new[] { typeof(bool) });
                if (sc == null) return;
                activeColl = AccessTools.FieldRefAccess<scrObjectDecoration, Behaviour>("activeEditorCollider"); polyColl = AccessTools.FieldRefAccess<scrObjectDecoration, Behaviour>("polygonCollider");
                editColl = AccessTools.FieldRefAccess<scrDecoration, Behaviour>("editorCollider");
                h.Hook(sc, prefix: new HarmonyMethod(typeof(ExitFix), nameof(ColliderPrefix)));
                h.Hook(setup, prefix: new HarmonyMethod(typeof(ExitFix), nameof(SetupEnter)), finalizer: new HarmonyMethod(typeof(ExitFix), nameof(SetupLeave)));
            }
            catch (Exception ex) { OneCollider = false; Lg.I("[나가기] 충돌체 한 번만 켜기 설치 실패: " + ex.Message); }
        }
        public static void SetupEnter(scrDecoration __instance) { colliderWait = false; colliderOf = OneCollider ? __instance as scrObjectDecoration : null; }
        public static Exception SetupLeave(Exception __exception)
        {
            var d = colliderOf; colliderOf = null;
            if (colliderWait && (object)d != null) { colliderWait = false; activeColl(d).enabled = true; }
            return __exception;
        }
        public static bool ColliderPrefix(scrObjectDecoration __instance, bool enable)
        {
            if (BoxLater.Skip(enable)) return false;
            if (!ReferenceEquals(colliderOf, __instance) || !enable) { if (ReferenceEquals(colliderOf, __instance)) colliderWait = false; return true; }
            var e = editColl(__instance); e.enabled = false; polyColl(__instance).enabled = false; e.gameObject.SetActive(true);
            colliderWait = true; ColliderSkips++; return false;
        }

        // 같은 이미지를 쓰는 장식이 많다(Arche 2만 8,835개). 한 번 도는 동안 이미지마다 한 번이면 되는 일은 기억한다 (2026-12-20):
        // 경로 합치기 + GetOrAddSprite(파일 시각은 이미 한 프레임에 한 번만 읽으므로 그 안에서 그림이 바뀔 수 없다), 타일링 갱신 알림(같은 이름을 집합에 넣기만 함),
        // 텍스처 반복 끔(Setup 안에서 반복으로 되돌리는 코드는 없다). 태그 목록도 바로 앞 장식과 같은 태그면 다시 찾지 않는다(목록 객체는 Setup 이 바꾸지 않는다).
        internal static bool ImageOnce = true;
        private sealed class ImgPass { public TextureManager.CustomSprite Cs; public bool Told; public Sprite Clamped; }
        private static readonly Dictionary<string, ImgPass> imgPass = new Dictionary<string, ImgPass>();
        private static string lastImage; private static ImgPass lastImagePass;
        private static string lastTag; private static List<scrDecoration> lastTagList;
        private static void ForgetPass() { imgPass.Clear(); lastImage = null; lastImagePass = null; lastTag = null; lastTagList = null; }

        private static ImgPass FindImagePass(string img)
        {
            if (!ImageOnce) return null;
            // 사전의 문자열 비교와 같은 Ordinal. 바로 앞과 같은 이미지는 해시 계산·버킷 조회가 필요 없다.
            if (lastImagePass != null && string.Equals(img, lastImage, StringComparison.Ordinal)) return lastImagePass;
            if (!imgPass.TryGetValue(img, out var ip)) return null;
            lastImage = img; lastImagePass = ip;
            return ip;
        }

        private static bool LightOne(scrDecorationManager mgr, scrVisualDecoration v, ref Base b, List<scrFloor> floors, string dir,
            Dictionary<string, TextureManager.CustomSprite> sprites, Dictionary<string, List<scrDecoration>> tagged, bool editor)
        {
            var ev = v.sourceLevelEvent;
            // 판단 (아무것도 바꾸기 전)
            if (!HardSame(v, ref b)) return false;
            bool soft = !SoftSame(v, ref b);
            if (soft && (!Restore || !Eq(b.Rot, 0f))) return false;
            int fn = Math.Clamp(ev.floor, 0, floors.Count - 1);
            if (fn != v.parentFloorNum || fn < 0 || fn >= floors.Count || !ReferenceEquals(floors[fn], v.parentFloor)) return false;
            string img = ev["decorationImage"] as string;
            if (string.IsNullOrEmpty(img)) return false;
            ImgPass ip = FindImagePass(img);
            if (ip == null && img.StartsWith("prefab:", StringComparison.CurrentCultureIgnoreCase)) return false;
            // SetBlendMode(None) 가 두는 상태 그대로인가(블렌드 효과 꺼짐, 그림 재질 셰이더, 메시 재질). 누가 바꿨으면 원래 Setup
            var sr = v.spriteRenderer;
            var sm = sr.sharedMaterial;
            bool swapped = false;   // 화면 복사 없는 공유 재질로 바꿔 끼운 장식(FastBlend): 원래 Setup 은 되돌렸다가 다음 프레임에 다시 바꿔 끼운다
            if (b.Blend == DecorationBlendMode.None)
            {
                if (v.blendModeEffect.enabled || v.meshBlendModeEffect.enabled || sm == null || sm.shader != scrDecorationManager.tileShader
                    || meshMatRef(v) == null || v.meshRenderer.sharedMaterial != meshMatRef(v)) return false;
            }
            else
            {
                // 블렌드: SetBlendMode(같은 값) 은 켜짐·종류가 그대로면 "재질 다시 확인" 표시(UsePointSampling 대입)만 남긴다
                BlendModes.BlendMode want;
                swapped = Wide && FastBlend.Settled(v.blendModeEffect, sr, sm);
                if (!Wide || sm == null || !BlendKind(b.Blend, out want) || !swapped && !v.blendModeEffect.enabled || !v.meshBlendModeEffect.enabled
                    || v.blendModeEffect.BlendMode != want || v.meshBlendModeEffect.BlendMode != want || v.blendModeEffect.UsePointSampling != !v.smoothing) return false;
            }
            // 마스크: SetMaskingType(같은 값) 은 상호작용 값만 다시 쓴다. 1.5 기능을 끈 맵은 렌더러·마스크 켜짐도 쓰지만 뒤의 SetVisible 이 다시 정한다
            if (b.Mask != MaskingType.None && (!Wide || sr.maskInteraction != Interaction(b.Mask))) return false;
            // Setup 의 첫 일: 이미지 확인(파일이 바뀌었으면 다시 부름). 그 결과가 지금 그림과 다르면 원래 Setup (다시 불러도 같은 결과)
            TextureManager.CustomSprite cs;
            if (ip != null) cs = ip.Cs;
            else
            {
                ADOBase.customLevel.imgHolder.GetOrAddSprite(img, System.IO.Path.Combine(dir, img), out _);
                if (!sprites.TryGetValue(img, out cs) || cs == null) return false;
                if (ImageOnce) { imgPass[img] = ip = new ImgPass { Cs = cs }; lastImage = img; lastImagePass = ip; }
            }
            if (!ReferenceEquals(cs, b.Sprite)) return false;

            // 여기부터 Setup 과 같은 순서
            if (b.Blend != DecorationBlendMode.None) v.blendModeEffect.UsePointSampling = !v.smoothing;
            v.SetPlacementType(v.placementType);   // 붙은 타일 위치로 startPos 다시 계산 (타일이 옮겨졌을 수 있다)
            foreach (string tag in v.tags)
            {
                List<scrDecoration> l;
                if (ImageOnce && lastTagList != null && string.Equals(tag, lastTag)) { lastTagList.Add(v); continue; }
                if (!tagged.TryGetValue(tag, out l)) { l = new List<scrDecoration>(); tagged[tag] = l; }
                l.Add(v);
                lastTag = tag; lastTagList = l;
            }
            // Setup 은 "예전 태그 중 새 태그에 없는 것" 목록에서 이 장식을 뺀다(RemoveAll(Equals)). 태그 없는 장식은 예전 태그가 "NO TAG" 이고
            // 새 태그가 비어 있어서, 방금 넣은 "NO TAG" 목록에서 바로 다시 빠진다(게임 동작 그대로 따라 함)
            var rm = b.RemoveTags;
            if (!stayRun) for (int k = 0; k < rm.Length; k++) tagged[rm[k]].RemoveAll(v.Equals);
            // SetSprite 끝: 그림이 있으면 점 샘플링 키워드, (1.5 기능이면) 텍스처 반복 끔 - 여러 장식이 같이 쓰는 텍스처라 원래처럼 다시 한다
            var spr = sr.sprite;
            if ((bool)spr)
            {
                if (!swapped) sr.material.SetPointSamplingVariant(!v.smoothing);
                if (ip == null || !ReferenceEquals(ip.Clamped, spr))
                {
                    if (!ADOBase.controller.disableV15Features) spr.texture.wrapMode = TextureWrapMode.Clamp;
                    if (ip != null) ip.Clamped = spr;
                }
            }
            // SetTile: 그림이 있으면 타일링 갱신 알림 / SetMaskingTarget: 같은 태그를 마스크 대상으로 하는 장식들의 마스크 캐시 갱신 알림
            if (spr != null && (ip == null || !ip.Told)) { mgr.UpdateDecorationTiling(img); if (ip != null) ip.Told = true; }
            List<scrDecoration> same;
            if (b.MaskTarget != null && !(stayRun && b.MaskTarget == "NO TAG") && tagged.TryGetValue(b.MaskTarget, out same))
                for (int k = 0; k < same.Count; k++) { var sv = same[k] as scrVisualDecoration; if ((object)sv != null) mgr.ForceUpdateAlphaMaskCache(sv); }
            if (soft)
            {
                // 효과가 바꾼 값만 되돌린다. Setup 과 같은 함수·같은 순서(시차 배율이 바뀐 장식은 원래 Setup: 위치가 옛 배율로 계산되는 순서까지 따라야 한다)
                v.scaleVec = b.Scale; v.parallaxOffset = b.ParOff;
                v.SetPosition(v.startPos, b.PivotOff);
                v.SetScale(b.Scale); v.SetColor(b.Col); v.SetOpacity(b.Opa);
                Restored++;
            }
            else
            {
                v.SetPosition(v.startPos, v.pivotOffsetVec);   // 위치·시차·회전·크기 (카메라 기준도 지금 카메라로)
                applyColor(v);
            }
            v.SetVisible(ev.visible && !v.forceHide);
            if (soft) v.SetRotation(0f);
            SpriteAlphaMaskUtils.doRefreshMaskCache = true;
            v.cfpCache = CfpCache(v);
            if (editor && !BoxLater.Hold) v.SetCollider(true);
            return true;
        }

        // (개발자용, 검증기 시험) 가볍게 한 장식 몇 개마다 하나씩(많아야 500개마다) 일부러 틀리게: 검증이 잡아내는지 본다
        internal static bool Sabotage;
        private static int BreakEvery(List<scrDecoration> all) { return Math.Max(1, Math.Min(500, all.Count / 8)); }   // 장식이 적은 맵에서도 틀린 것이 생기게
        private static void Sabotage1(scrDecorationManager mgr, scrVisualDecoration v, int k)
        {
            switch (k % 4)
            {
                case 0: v.spriteRenderer.sortingOrder += 1; break;
                case 1: foreach (var l in mgr.taggedDecorations.Values) l.Remove(v); break;
                case 2: v.childTransform.localPosition += new Vector3(0.01f, 0f, 0f); break;
                default: v.spriteRenderer.color = new Color(0.5f, 0.5f, 0.5f, 0.5f); break;
            }
        }

        // ── (개발자용) 검증 ──
        private static void RunVerify(scrDecorationManager mgr, List<scrDecoration> all, List<int> lightIdx,
            HashSet<scrVisualDecoration> alphaBefore, HashSet<string> tileBefore, bool refreshBefore)
        {
            try
            {
                BoxLater.VerifyBegin(); long t0 = System.Diagnostics.Stopwatch.GetTimestamp();   // 원래 방식은 상자를 켜 둔다
                var a = new List<StateDump.Item>[lightIdx.Count];
                for (int k = 0; k < lightIdx.Count; k++) a[k] = StateDump.Deco(all[lightIdx[k]]);
                var ga = StateDump.Manager(mgr);
                // 원래 방식으로 같은 출발점에서: 매니저의 알림 목록을 가볍게 하기 전으로 돌리고 원래 ResetDecorations 본문 그대로
                var aset = alphaSetRef(mgr); aset.Clear(); aset.UnionWith(alphaBefore);
                var tset = tileKeysRef(mgr); tset.Clear(); tset.UnionWith(tileBefore);
                SpriteAlphaMaskUtils.doRefreshMaskCache = refreshBefore;
                mgr.taggedDecorations.Clear(); mgr.hitboxEventTags.Clear(); mgr.hitboxEventTagDecorations.Clear();
                bool oc = OneCollider, sp = SamePoints; OneCollider = SamePoints = false;
                try { foreach (var d in all) { d.Setup(d.sourceLevelEvent, out _); d.hitOnce = false; } }
                finally { OneCollider = oc; SamePoints = sp; }
                FastBlend.Tick();   // 원래는 다음 프레임에 바꿔 끼운다
                var byKey = new Dictionary<string, int>(); var first = new List<string>(); int diffDecos = 0;
                var ex = new System.Text.StringBuilder();
                for (int k = 0; k < lightIdx.Count; k++)
                {
                    var keys = new List<string>();
                    int n = StateDump.Compare(a[k], StateDump.Deco(all[lightIdx[k]]), byKey, keys);
                    if (n == 0) continue;
                    diffDecos++;
                    if (diffDecos <= 4)
                    {
                        string tag = ""; try { tag = Convert.ToString(all[lightIdx[k]].sourceLevelEvent["tag"]); } catch { }
                        ex.AppendFormat(" [#{0} 태그 '{1}': {2}]", lightIdx[k], tag, string.Join(", ", keys.ToArray()));
                    }
                }
                var gKeys = new Dictionary<string, int>();
                int gd = StateDump.Compare(ga, StateDump.Manager(mgr), gKeys, null);
                VerifyRuns++; VerifyDiffDecos += diffDecos; VerifyDiffGlobal += gd;
                double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                Lg.I(string.Format((Exiting ? "[나가기 검증]" : "[재생 시작 검증]") + " 가볍게 한 장식 {0}개 중 원래 방식과 다른 것 {1}개{2}{3} | 매니저 {4} | 검증 {5:F0}ms",
                    lightIdx.Count, diffDecos, diffDecos > 0 ? " (" + StateDump.Top(byKey, 8) + ")" : "", ex,
                    gd == 0 ? "같음" : "다름 (" + StateDump.Top(gKeys, 6) + ")", ms));
            }
            catch (Exception e) { Lg.I("[나가기 검증] 실패: " + e); }
        }
    }
}
