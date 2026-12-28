using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    // Keep the original order, including fallback calls. Returning an empty list suppresses
    // only the manager's already-completed loop, not its tiling/mask preparation or epilogue.
    internal static class TightLate
    {
        internal static bool Enabled = true;
        private sealed class RefEq : IEqualityComparer<scrDecoration>
        {
            public bool Equals(scrDecoration a, scrDecoration b) => ReferenceEquals(a, b);
            public int GetHashCode(scrDecoration d) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(d);
        }
        internal sealed class Entry
        {
            internal DecoEngine.State Engine;
            internal bool EngineRejected;
            internal int EngineDeferredFrame = -100;
            internal scrDecoration D;
            internal Transform Pivot;
            internal int Epoch = -1;
            internal bool ParentOK, Rejected;
            // 직전에 엔진에 쓴 값(입력). 같으면 설정자를 건너뛴다(같은 값을 다시 써도 엔진 상태는 같고, 다음 렌더 갱신만 헛일이다).
            internal bool Has, GpuOwn; internal int GpuVer;   // GPU 가 맡은 장식인지: 소유 목록 번호가 그대로면 다시 찾지 않는다
            internal int Near = -100;        // 마지막으로 어느 빠른 길이든 자리를 갱신한 프레임(미리 당기기가 고르는 데만 씀)
            internal int LastFrame = -100;   // 마지막으로 빠른 길에서 처리한 Unity 프레임 (건너뛴 프레임이 있으면 직전 값을 믿지 않는다)
            internal Vector3 LastPos, LastScale;
            internal Quaternion LastRot;
            internal int LastAngBits;
            internal LateLean.Memo Lean;   // 글자·오브젝트·파티클 장식의 마지막 값 (LateLean)
        }
        // 12-22 다시 잼: Timeline +2.5%, Exit·HELLO·Arche 0%. 대조에서 틀린 값(크기 0 이어야 할 장식이 10, 회전 끝자리)이 나와 켜지 않는다.
        internal static bool SkipSame = false;   // DEV/AUTOTEST에서만 tightskip-on 파일로 켬
        internal static bool EulerMemo = true;   // 모드 폴더 eulermemo-off 파일로 끔 (같은 각도의 Quaternion.Euler 결과 재사용, 순수 함수라 비트 동일)
        private static bool eulerValid; private static int eulerBits; private static Quaternion eulerQ; internal static long eulerCalls, eulerHits;
        internal static long writes, skipPos, skipRot, skipScale;
        private static readonly Dictionary<scrDecoration, Entry> records = new Dictionary<scrDecoration, Entry>(new RefEq());
        private static readonly List<scrDecoration> empty = new List<scrDecoration>(0);
        private static readonly List<Entry> engineDeferred = new List<Entry>();
        internal static long EngineFixups;
        private static readonly long[] engineAdmissionReasons = new long[8];
        internal static string EngineAdmissionReasons => string.Join("/", engineAdmissionReasons);
        internal static bool EngineAdmissionVisible(scrDecoration d)
            => rendererOn(d) && rendererColor(d).a != 0f;
        internal static void EngineDefer(Entry e)
        {
            if (e.EngineDeferredFrame == Time.frameCount) return;
            e.EngineDeferredFrame = Time.frameCount; engineDeferred.Add(e);
        }
        private static Entry[] slots = Array.Empty<Entry>();
#if DEV || AUTOTEST || GPUDECO
        internal static bool GpuListCaching=false; // 연구 전용, 기본 꺼짐. gpudeco latecache on/off
        private static GpuLateListCache<scrDecoration> gpuListStorage;
        private static GpuLateListCache<scrDecoration> gpuList => gpuListStorage ?? (gpuListStorage = new GpuLateListCache<scrDecoration>());
        internal static void ClearGpuList() { gpuListStorage?.Clear(); }
        internal static bool GpuListReady => gpuListStorage != null && gpuListStorage.Ready;
        private static void GpuListSkipped(scrDecoration d)
        {
            if ((object)d != null && records.TryGetValue(d, out var e)) e.Has = false;
        }
        internal static string GpuListStats => "late_cache=" + GpuListCaching + " rebuilds=" + gpuList.Rebuilds
            + " cache_ready=" + GpuListReady + " cpu_targets=" + gpuList.Count + " skipped=" + gpuList.Skipped;
#endif
        private static readonly AccessTools.FieldRef<scrDecoration, bool> rendererOn = AccessTools.FieldRefAccess<scrDecoration, bool>("rendererEnabled");
        private static readonly AccessTools.FieldRef<scrDecoration, Color> rendererColor = AccessTools.FieldRefAccess<scrDecoration, Color>("rendererColor");
        private static readonly AccessTools.FieldRef<scrVisualDecoration, bool> meshOn = AccessTools.FieldRefAccess<scrVisualDecoration, bool>("meshRendererEnabled");
        private static readonly AccessTools.FieldRef<scrParallax, bool> inited = AccessTools.FieldRefAccess<scrParallax, bool>("inited");
        private static readonly AccessTools.FieldRef<scrParallax, bool> isDeco = AccessTools.FieldRefAccess<scrParallax, bool>("isDecoration");
        private static readonly AccessTools.FieldRef<scrParallax, Transform> cached = AccessTools.FieldRefAccess<scrParallax, Transform>("cachedTransform");
        private static readonly AccessTools.FieldRef<scrParallax, Vector2> start = AccessTools.FieldRefAccess<scrParallax, Vector2>("startPosition");
        private static readonly AccessTools.FieldRef<scrParallax, Vector2> end = AccessTools.FieldRefAccess<scrParallax, Vector2>("endPosition");
        private static scrDecorationManager owner, completedOwner;
        private static scrCamera ownerCamera;
        private static Transform parentTransform, cameraTransform;
        private static bool parentIdentity, compatible;
        private static int preparedEpoch = -1;
        private static string compatibility = "pending";
        private static int epoch, completedFrame = -1;
        private static bool installed;
        internal static bool Verify;
        private static long frames, managerFrames, processed, checks, mismatches, invalidations, loopTicks, managerTicks, sample;
        private static int lastProcessed;
        private static readonly long[] reasons = new long[8];
        private static string first = "none";

        internal static void Install(Harmony h)
        {
            // No additional patches on per-decoration UpdatePosition/LogicUpdate/setters.
            // All mutable managed data is read in place; only the parent relationship is cached.
            try { LateLean.Install(h); } catch (Exception ex) { LateLean.Enabled = false; Lg.I("[장식 갱신] 설치 실패: " + ex.Message); }
            try { LateBatch.Install(h); } catch (Exception ex) { LateBatch.Hold = false; Lg.I("[장식 한 번에] 크기 0 건너뛰기는 안 씀: " + ex.Message); }
            h.Hook(AccessTools.Method(typeof(scrDecoration), "Setup"),
                postfix: new HarmonyMethod(typeof(TightLate), nameof(Invalidate)));
            var reorderType = TypeNames.Find("ADOFAI.LevelEditor.Controls.PropertyControl_DecorationsList")
                ?? TypeNames.Find("PropertyControl_DecorationsList");
            var reorder = reorderType == null ? null : AccessTools.Method(reorderType, "OnItemDropSides");
            if (reorder != null) h.Hook(reorder, prefix: new HarmonyMethod(typeof(TightLate), nameof(Invalidate)),
                finalizer: new HarmonyMethod(typeof(TightLate), nameof(ReorderEnd)));
            h.Hook(AccessTools.Method(typeof(scrDecorationManager), "LateUpdate"),
                prefix: new HarmonyMethod(typeof(TightLate), nameof(ManagerStart)) { priority = Priority.First },
                postfix: new HarmonyMethod(typeof(TightLate), nameof(EngineLatePostfix))
                    { priority = Priority.Low, before = new[] { "StutterFix.fuseprobe" } },
                finalizer: new HarmonyMethod(typeof(TightLate), nameof(ManagerEnd)) { priority = Priority.Last });
            installed = true;
        }
        public static void Invalidate() { unchecked { epoch++; } invalidations++; }
        public static Exception ReorderEnd(Exception __exception) { Invalidate(); return __exception; }
        internal static void Forget()
        {
            DecoEngine.RestoreAll();
            records.Clear(); Array.Clear(slots, 0, slots.Length); owner = completedOwner = null;
#if DEV || AUTOTEST || GPUDECO
            ClearGpuList();
#endif
            engineDeferred.Clear(); LateBatch.Forget();
            ownerCamera = null; parentTransform = cameraTransform = null; preparedEpoch = -1;
            completedFrame = -1; Invalidate();
        }
        internal static void Uninstall() { installed = false; Forget(); }
        public static void ManagerStart(out long __state)
        {
            __state = installed ? Stopwatch.GetTimestamp() : 0;
            completedFrame = -1; // a second invocation in the same frame still runs independently
        }
        public static void ManagerEnd(long __state)
        {
            if (engineDeferred.Count != 0) EngineLatePostfix(); // exception recovery; normal postfix already drained it
            if (__state != 0) { managerTicks += Stopwatch.GetTimestamp() - __state; managerFrames++; }
#if DEV || AUTOTEST || GPUDECO
#if DEV || AUTOTEST
            if (GpuDecoPlayer.Available) DecoBake.SignatureFrame();
#endif
#if DEV || AUTOTEST
            if (GpuDecoPlayer.Available) DecoBake.CanaryFrame();
#endif
            if (GpuDecoPlayer.Available) DecoBake.GpuLiveFrame();
#endif
        }
#if DEV || AUTOTEST || GPUDECO
        internal static bool CaptureReady => installed;
#endif
        public static void EngineLatePostfix()
        {
            // Same final input/time as MoveApply.ManagerLatePostfix's hidden
            // fixup. Keep entries even when the final Rec completed or the owner
            // was released after Update. No per-decoration HashSet registration.
            for (int i = 0; i < engineDeferred.Count; i++)
            {
                var e = engineDeferred[i];
                if (e.EngineDeferredFrame == -100) continue;
                e.EngineDeferredFrame = -100;
                var d = e.D;
                if (d == null) continue;
                try { if (!d.GetVisible()) { d.UpdatePosition(); e.Has = false; EngineFixups++; } }
                catch { e.EngineRejected = true; }
            }
            engineDeferred.Clear();
        }

        // Called at exactly the old allDecorations load, after manager mask preparation.
        public static List<scrDecoration> List(scrDecorationManager mgr)
        {
            if (completedFrame == Time.frameCount && ReferenceEquals(completedOwner, mgr)) return empty;
            var list = Dormancy.List(mgr);
#if DEV || AUTOTEST || GPUDECO
            if (!GpuListCaching || !GpuDecoPlayer.Active) ClearGpuList();
#endif
            if (!installed || !Enabled || SceneReset.Resetting
                || !MoveApply.Enabled || !Dormancy.Enabled || ADOBase.controller == null
                || !ADOBase.controller.disableV15Features || ADOBase.customLevel == null) { DecoDetach.CpuLost(); return list; }
            if (!Hitch.Playing) return list;
            if (!ReferenceEquals(owner, mgr)) { Forget(); owner = mgr; }
            if (preparedEpoch != epoch || !ReferenceEquals(ownerCamera, ADOBase.controller.camy))
            {
                ownerCamera = ADOBase.controller.camy; cameraTransform = ownerCamera.transform;
                parentTransform = mgr.transform; parentIdentity = Identity(parentTransform);
                compatible = Compatible(); LateLean.Prepare(); preparedEpoch = epoch;
            }
            if (!compatible) { DecoDetach.CpuLost(); return list; }
            var camera = cameraTransform;
            Vector3 cam = camera.position; // once per manager invocation
            var parent = parentTransform;
            bool parentOK = parentIdentity;
            DecoDetach.CpuTick(parent, Dormancy.AllCount, parentOK);
            int count = list.Count;
#if DEV || AUTOTEST || GPUDECO
            int listVersion = 0;
            bool useGpuList = GpuListCaching && GpuDecoPlayer.Active
                && Dormancy.TryGpuListVersion(list, out listVersion);
            if (useGpuList)
            {
                gpuList.Prepare(list, listVersion, DecoBake.GpuLateOwnershipEpoch, DecoBake.SkipGpuLate, GpuListSkipped);
                count = gpuList.Count;
            }
#endif
            if (slots.Length < count) Array.Resize(ref slots, Math.Max(count, slots.Length * 2 + 64));
            bool ahead = Prefetch && count >= 32 && AheadOk();
            LateLean.Begin(); FrameNow = Time.frameCount;
            long t = Stopwatch.GetTimestamp();
            lastProcessed = 0;
#if DEV || AUTOTEST || GPUDECO
            if (useGpuList) { lastProcessed = gpuList.Skipped; processed += gpuList.Skipped; }
#endif
            try
            {
                // 보통 이미지 장식은 네이티브가 한 번에(LateBatch). 남긴 자리만 아래에서 하나씩 한다
                bool gpuOn = false, batch = !DirectDeco.Active && !DecoEngine.Enabled && !SkipSame;
#if DEV || AUTOTEST || GPUDECO
                batch &= !useGpuList; gpuOn = GpuDecoPlayer.Available && DecoBake.GpuLateOn;
#endif
#if DEV || AUTOTEST
                batch &= !LiveDecoRenderer.Active && !DecoGpu.Active;
#endif
                int left = batch ? LateBatch.Run(list, count, parent, camera, cam, parentOK, gpuOn, OwnedVersion) : -1; var rest = LateBatch.Rest;
                if (left >= 0) { lastProcessed += LateBatch.Handled; processed += LateBatch.Handled; ahead = false; }
#if DEV || AUTOTEST
                if (left >= 0 && Verify) CompareBatch(list, count, left);
#endif
                for (int k = 0, stop = left >= 0 ? left : count; k < stop; k++)
                {
                    int i = left >= 0 ? rest[k] : k;
                    if (ahead && (i & 15) == 0) Ahead(i, Math.Min(16, count - i));
#if DEV || AUTOTEST || GPUDECO
                    var d = useGpuList ? gpuList.Items[i] : list[i];
#else
                    var d = list[i];
#endif
                    var e = slots[i];
                    if (e == null || !ReferenceEquals(e.D, d))
                    {
                        e = null;
                        if ((object)d != null)
                        {
                            if (!records.TryGetValue(d, out e)) { e = new Entry { D = d }; records.Add(d, e); }
                        }
                        slots[i] = e;
                    }
                    Dormancy.Cursor = i; LateLean.LastKind = -1;
                    if (Process(e, d, parent, parentOK, camera, cam)) { lastProcessed++; processed++; }
                    if (left >= 0 && e != null) LateBatch.Note(i, d, gpuOn && e.GpuVer == OwnedVersion && e.GpuOwn, e.Rejected || e.Engine != null);
                }
            }
            finally { Dormancy.Cursor = -1; loopTicks += Stopwatch.GetTimestamp() - t; frames++; }
            completedOwner = mgr; completedFrame = Time.frameCount;
            return empty;
        }
#if DEV || AUTOTEST || GPUDECO
        private static int OwnedVersion { get { return DecoBake.GpuOwnedVersion; } }
#else
        private const int OwnedVersion = 0;
#endif
#if DEV || AUTOTEST || GPUDECO
        private static bool GpuOwned(Entry e, scrDecoration d)
        {
            if (e == null) return DecoBake.SkipGpuLate(d); if (e.GpuVer != DecoBake.GpuOwnedVersion) { e.GpuVer = DecoBake.GpuOwnedVersion; e.GpuOwn = DecoBake.SkipGpuLate(d); } return e.GpuOwn;
        }
#endif
        private static bool Process(Entry e, scrDecoration d, Transform parent, bool parentOK, Transform camera, Vector3 cam)
        {
            // 직통 렌더러가 맡은 장식: 논리 값만 읽고(GPU 가 위치를 계산) Transform 은 쓰지 않는다.
            if (DirectDeco.Active && (object)d != null && DirectDeco.SkipLate(d)) { if (e != null) e.Has = false; return true; }
#if DEV || AUTOTEST || GPUDECO
#if DEV || AUTOTEST
            if (LiveDecoRenderer.SkipLate(d)) { if (e != null) e.Has = false; return true; }
#endif
#if DEV || AUTOTEST
            if (DecoGpu.SkipLate(d)) { if (e != null) e.Has = false; return true; }
#endif
            if (GpuDecoPlayer.Available && DecoBake.GpuLateOn && GpuOwned(e, d)) { if (e != null) e.Has = false; return true; }
#endif
            int reason = Eligible(e, parent, parentOK, camera);
            if (reason == 3 && e.Engine != null && Eligible(e, parent, parentOK, camera, true) == 0)
            {
                // Hidden residents stay owned. LogicMaybe retains the original
                // shader/hidden behavior; it does not write UpdatePosition here.
                e.Engine.Visible = false; e.Has = false; e.LastFrame = Time.frameCount;
                MoveApply.LogicMaybe(d, true); return false;
            }
            if ((reason == 1 || (reason == 4 || reason == 5) && e.Engine == null) && (object)d != null && LateLean.Try(e, d, parent, parentOK, camera, cam, reason != 1)) return true;
            // 마스크와 히트박스 이미지(메시로 그리는 것은 빼고): UpdateShader(true) 는 이미 꺼진 메시를 끄는 것뿐이고 자리 식은 보통 이미지와 같다. 보이는지만 GetVisible 로 본다.
            // 마스크의 자리는 다른 코드가 바로 쓰기도 해서, 엔진이 가진 값까지 대조하는 LateLean 에 맡긴다 (12-23 PLUM 565초: 마스크 403개, 프레임당 0.44ms).
            if (reason == 2 && LateLean.Masks && e.Engine == null && !meshOn((scrVisualDecoration)d) && LateLean.Try(e, d, parent, parentOK, camera, cam, true, true)) return true;
            if (reason != 0)
            {
                if (e != null && e.Engine != null) DecoEngine.ExitDecoration(d, reason);
                reasons[reason]++;
                if (e != null) e.Has = false;   // 원래 경로가 Transform 을 쓸 수 있다
                // Preserve Unity's destroyed-object null test on fallback, as the original manager does.
#if DEV || AUTOTEST
                if (LateCensus.On && d != null) { LateCensus.Before(d, reason); MoveApply.LogicMaybe(d, true); LateCensus.After(d); return false; }
#endif
                if (d != null) MoveApply.LogicMaybe(d, true);
                return false;
            }
            int fc = FrameNow; e.Near = fc;
            if (e.LastFrame != fc - 1 && e.LastFrame != fc) e.Has = false;   // 지난 프레임을 건너뛰었다(숨김·잠듦·원래 경로 등): 처음부터 다시 쓴다
            e.LastFrame = fc;
            bool engine = e.Engine != null;
            if (e.Engine != null) DecoEngine.Late(e.Engine, cam);
            else Apply(e, e.D, e.D.parallax, e.Pivot, cam);
#if DEV || AUTOTEST
            bool lateSample = engine && MoveApply.VerifyLate && ((MoveApply.LateChecked++ & 31) == 0);
            if ((Verify && (++sample & 63) == 0) || lateSample) Compare(e, lateSample);
#endif
            return true;
        }
        // 장식 하나에 이어진 객체 예닐곱 개를 차례로 따라가며 매번 메모리를 기다린다. 열여섯 개씩 묶어 한 단계씩 나란히 당긴다(sf_prefetch_decos, 읽기 힌트일 뿐이라 결과와 무관).
        [System.Runtime.InteropServices.DllImport("sfnative", CallingConvention = System.Runtime.InteropServices.CallingConvention.StdCall)] private static extern unsafe void sf_prefetch_decos(long* entry, int n, int* o, int frame);
        internal static bool Prefetch = true; private static int aheadState; private static int[] aheadAt;   // 0 모름, 1 됨, -1 안 됨
        private static readonly byte[] SetPositionCode = { 0x48, 0x83, 0xEC, 0x38, 0x48, 0x83, 0x79, 0x38, 0x00, 0x75, 0x19, 0x8B, 0x41, 0x08, 0x89, 0x44, 0x24, 0x28, 0x48, 0x8D, 0x41, 0x28, 0x48, 0x89, 0x44, 0x24, 0x20, 0x0F, 0x10, 0x44, 0x24, 0x20, 0x0F, 0x11, 0x41, 0x38 };
        private static readonly byte[] WriteCode = { 0x0F, 0x10, 0x0B, 0x66, 0x0F, 0x6F, 0xC1, 0x66, 0x0F, 0x73, 0xD8, 0x08, 0x66, 0x0F, 0x7E, 0xC0, 0x48, 0x8D, 0x14, 0x40, 0x66, 0x48, 0x0F, 0x7E, 0xC8, 0x48, 0xC1, 0xE2, 0x04, 0x48, 0x03, 0x50, 0x18 };
        private static readonly byte[] MarkCode = { 0x48, 0x8B, 0x48, 0x50, 0x66, 0x41, 0x0F, 0x7E, 0xC1, 0x4E, 0x8B, 0x04, 0xC9, 0x48, 0x8B, 0x48, 0x48, 0x4C, 0x23, 0xC2, 0x49, 0x8B, 0xD0, 0x4A, 0x0B, 0x14, 0xC9, 0x4A, 0x89, 0x14, 0xC9, 0x4C, 0x09, 0x40, 0x40, 0x48, 0x8B, 0x48, 0x28, 0x46, 0x8B, 0x04, 0x89, 0x48, 0x8B, 0x48, 0x70, 0x42, 0x8B, 0x14, 0x89 };
        internal static bool AheadOk() { return aheadState != 0 ? aheadState > 0 : AheadLearn(); }
        private static unsafe bool AheadLearn()
        {
            aheadState = -1;
            try
            {
                if (!SfNative.Ready || !SfNative.DecoPrefetchReady || !EngineRead.Ok || !EngineRead.MatchAt(0xCD240, SetPositionCode) || !EngineRead.MatchAt(0x5AB5B, WriteCode) || !EngineRead.MatchAt(0x5ABB0, MarkCode)) return false;
                Func<Type, string, int> at = (t, name) => { var f = AccessTools.Field(t, name); if (f == null) throw new MissingFieldException(t.Name + "." + name); return Unity.Collections.LowLevel.Unsafe.UnsafeUtility.GetFieldOffset(f); };
                var s = typeof(scrDecoration); var p = typeof(scrParallax);
                var deco = new List<int> { 0 }; foreach (var name in new[] { "hitbox", "rendererEnabled", "rendererColor", "followPlanet", "stickToFloor", "lockRotation", "lockScale", "parallax", "pivotTrans", "pivotPosVec", "rotAngle", "scaleVec", "scaleMultiplier", "textureScaleMultiplier", "parallaxOffset", "startRot" }) deco.Add(at(s, name)); deco.Add(at(typeof(scrVisualDecoration), "meshRendererEnabled"));
                var par = new List<int>(); foreach (var name in new[] { "inited", "isDecoration", "decoration", "cachedTransform", "cameraTransform", "clampToScreen", "dontAlterX", "dontAlterY", "startPosition", "posCamAtStart", "multiplier_x", "multiplier_y", "endPosition" }) par.Add(at(p, name));
                Thin(deco); Thin(par); var o = new List<int> { at(typeof(UnityEngine.Object), "m_CachedPtr"), at(typeof(Entry), "D"), at(typeof(Entry), "Pivot"), at(typeof(Entry), "Near"), at(s, "parallax"), deco.Count, par.Count }; o.AddRange(deco); o.AddRange(par);
                var probe = new Entry(); var array = new[] { null, probe }; if (*(long*)(TileRest.Address(array) + 0x28) != TileRest.Address(probe)) return false;   // 배열 자료는 0x20 부터
                aheadAt = o.ToArray();
                // 도는 애니메이션(DecoAnim): 기록 -> 장식 -> 자식 변환(위치) 또는 스프라이트 렌더러(색)
                var rec = new List<int> { 0 }; foreach (var name in new[] { "Engine", "EngineSkipFrame", "D", "Key", "Dur", "Pos", "Started", "Running", "E", "FStart", "FLast", "CStart", "CLast", "VStart", "VLast" }) rec.Add(at(typeof(DecoAnim.Rec), name));
                var body = new List<int> { 0 }; foreach (var name in new[] { "hitbox", "rendererEnabled", "rendererColor", "parallax", "childTransform", "pivotPosVec", "pivotOffsetVec", "croppedPivotOffset", "rotAngle", "scaleVec", "scaleMultiplier", "color", "opacity" }) body.Add(at(s, name)); body.Add(at(typeof(scrVisualDecoration), "spriteRenderer"));
                Thin(rec); Thin(body); var q = new List<int> { o[0], at(typeof(DecoAnim.Rec), "D"), at(typeof(DecoAnim.Rec), "Key"), at(s, "childTransform"), at(typeof(scrVisualDecoration), "spriteRenderer"), at(s, "parallax"), rec.Count, body.Count }; q.AddRange(rec); q.AddRange(body);
                // 효과 하나가 바꿀 타일들(FloorAnim, RecolorFast): 타일 -> 변환·그리개·트윈 표 -> 항목 -> 트윈 -> 그 뒤의 기록
                var table = typeof(Dictionary<global::TweenType, DG.Tweening.Tween>);
                bool shape = true; var one = FloorAnim.NewProxy(); var try1 = new Dictionary<global::TweenType, DG.Tweening.Tween> { { (global::TweenType)3, one }, { (global::TweenType)9, one } }; long body1 = TileRest.Address(AccessTools.Field(table, "_entries").GetValue(try1)) + 0x20;
                if (*(int*)(body1 + 8) != 3 || *(int*)(body1 + 24 + 8) != 9 || *(long*)(body1 + 16) != TileRest.Address(one) || *(long*)(body1 + 40) != TileRest.Address(one) || *(int*)(TileRest.Address(try1) + at(table, "_count")) != 2) shape = false;
                var fr = new List<int> { 0 }; foreach (var name in new[] { "F", "T", "Key", "Dur", "Pos", "Running", "E", "Over", "FStart", "FLast", "VStart", "VChange", "VLast" }) fr.Add(at(typeof(FloorAnim.Rec), name)); Thin(fr);
                var tile = new List<int>(); foreach (var name in new[] { "thisTransform", "floorRenderer", "moveTweens", "startPos", "startRot", "tweenRot", "opacity", "dontChangeMySprite", "freeroamArea" }) tile.Add(at(typeof(scrFloor), name)); Thin(tile);
                var g = new List<int> { o[0], at(typeof(scrFloor), "thisTransform"), at(typeof(scrFloor), "floorRenderer"), at(typeof(scrFloor), "moveTweens"), at(table, "_buckets"), at(table, "_entries"), at(table, "_count"), at(typeof(DG.Tweening.Tween), "id"), tile.Count, fr.Count }; g.AddRange(tile); g.AddRange(fr);
                // 타일 색 효과(RecolorFast)는 같은 함수를 다른 칸 목록으로 쓴다. 첫 줄은 객체 머리(미룬 일 표가 객체 해시를 쓴다)
                var paint = new List<int> { 0 }; foreach (var name in new[] { "floorRenderer", "moveTweens", "freeroamArea", "freeroamGenerated", "styleNum", "specialColorType", "specialColorTypeStart", "specialColor1", "specialColor2", "specialAnimDuration", "specialColorPulse", "specialPulseLength", "specialTimeOffset", "seqID" }) paint.Add(at(typeof(scrFloor), name)); Thin(paint);
                var gp = g.GetRange(0, 10); gp[8] = paint.Count; gp.AddRange(paint); gp.AddRange(fr);
                var few = new List<int> { at(typeof(scrFloor), "tweenRot"), at(typeof(scrFloor), "opacity") }; Thin(few); var u = new List<int> { o[0], at(typeof(FloorAnim.Rec), "T"), at(typeof(FloorAnim.Rec), "F"), fr.Count, few.Count }; u.AddRange(fr); u.AddRange(few);
                if (shape) { floorAt = g.ToArray(); paintAt = gp.ToArray(); floorRecAt = u.ToArray(); floorRecItems = AccessTools.FieldRefAccess<List<FloorAnim.Rec>, FloorAnim.Rec[]>("_items"); }
                recAt = q.ToArray(); recItems = AccessTools.FieldRefAccess<List<DecoAnim.Rec>, DecoAnim.Rec[]>("_items");
                aheadState = 1; Lg.I("[tightlate] 미리 당기기: 장식 " + string.Join(",", deco) + " | 시차 " + string.Join(",", par) + " | 기록 " + string.Join(",", rec) + " | 몸 " + string.Join(",", body)); return true;
            }
            catch (Exception x) { Lg.I("[tightlate] 미리 당기기 안 함: " + x.Message); return false; }
        }
        [System.Runtime.InteropServices.DllImport("sfnative", CallingConvention = System.Runtime.InteropServices.CallingConvention.StdCall)] private static extern unsafe void sf_prefetch_recs(long* rec, int n, int* o);
        private static int[] recAt; private static AccessTools.FieldRef<List<DecoAnim.Rec>, DecoAnim.Rec[]> recItems;
        internal static unsafe void AheadRecs(List<DecoAnim.Rec> l, int from, int n) { fixed (int* o = recAt) sf_prefetch_recs((long*)(TileRest.Address(recItems(l)) + 0x20) + from, n, o); }
#if DEV || AUTOTEST
        // 효과 하나의 처리 시간을 당기기 켬/끔으로 나눠 센다. 짝수째·홀수째를 번갈아 켜고 두 번 돌리면 같은 효과끼리 비교된다. 종류: 0 장식 이동, 1 타일 이동, 2 타일 색
        internal static int FxMode; private static readonly long[] fxTicks = new long[6], fxCount = new long[6]; private static readonly int[] fxTurn = new int[3]; internal static bool Fx = true;
        internal static long FxBegin(int kind) { int n = fxTurn[kind]++; Fx = FxMode == 0 || (FxMode == 2 && (n & 1) == 0) || (FxMode == 3 && (n & 1) == 1); return Stopwatch.GetTimestamp(); }
        internal static void FxEnd(int kind, long from) { int k = kind * 2 + (Fx ? 0 : 1); fxTicks[k] += Stopwatch.GetTimestamp() - from; fxCount[k]++; Fx = FxMode != 1; }
        private static string FxReport() { var s = "fx " + FxMode; for (int k = 0; k < 3; k++) s += string.Format(" | {0} on {1} {2:F0}us off {3} {4:F0}us", k == 0 ? "deco" : k == 1 ? "tile" : "color", fxCount[k * 2], fxTicks[k * 2] * 1e6 / Stopwatch.Frequency, fxCount[k * 2 + 1], fxTicks[k * 2 + 1] * 1e6 / Stopwatch.Frequency); return s; }
#else
        internal const bool Fx = true;
#endif
        [System.Runtime.InteropServices.DllImport("sfnative", CallingConvention = System.Runtime.InteropServices.CallingConvention.StdCall)] private static extern unsafe void sf_prefetch_floors(long* floor, int n, int* o, int place);
        [System.Runtime.InteropServices.DllImport("sfnative", CallingConvention = System.Runtime.InteropServices.CallingConvention.StdCall)] private static extern unsafe void sf_prefetch_floorrecs(long* rec, int n, int* o);
        private static int[] floorAt, floorRecAt, paintAt; private static AccessTools.FieldRef<List<FloorAnim.Rec>, FloorAnim.Rec[]> floorRecItems;
        internal static bool FloorsOk { get { return Fx && Prefetch && AheadOk() && floorAt != null; } }
        internal static unsafe void AheadFloors(List<scrFloor> l, int from, int end, int step, bool place)
        {
            long* p = stackalloc long[16]; int n = 0; for (int i = from; i <= end && n < 16 && i < l.Count; i += step) p[n++] = TileRest.Address(l[i]);
            fixed (int* o = floorAt) sf_prefetch_floors(p, n, o, place ? 1 : 0);
        }
        internal static unsafe void AheadPaint(List<scrFloor> l, int from, int end, int step)
        {
            long* p = stackalloc long[16]; int n = 0; for (int i = from; i <= end && n < 16 && i < l.Count; i += step) p[n++] = TileRest.Address(l[i]);
            fixed (int* o = paintAt) sf_prefetch_floors(p, n, o, 0);
        }
        internal static unsafe void AheadFloorRecs(List<FloorAnim.Rec> l, int from, int n) { fixed (int* o = floorRecAt) sf_prefetch_floorrecs((long*)(TileRest.Address(floorRecItems(l)) + 0x20) + from, n, o); }
        // 64바이트 줄 하나에 한 번만: 앞 자리에서 40바이트 안쪽이면 뺀다(객체 시작이 줄 시작과 맞지 않으므로 조금 겹치게)
        internal static void Thin(List<int> l) { l.Sort(); int last = -100; for (int i = 0; i < l.Count;) if (l[i] - last < 40) l.RemoveAt(i); else last = l[i++]; }
        private static unsafe void Ahead(int from, int n) { fixed (int* o = aheadAt) sf_prefetch_decos((long*)(TileRest.Address(slots) + 0x20) + from, n, o, FrameNow); }
        internal static int FrameNow;   // 이 훑기의 Time.frameCount (장식마다 엔진에 묻지 않게)

        private static int Eligible(Entry e, Transform parent, bool parentOK, Transform camera, bool allowHidden = false)
        {
            if (e == null || e.D.GetType() != typeof(scrVisualDecoration)) return 1;
            var d = e.D; var v = (scrVisualDecoration)d;
            if (e.Rejected) return 7;
            // Exact GetVisible equivalence for non-mask, hitbox-free visual decorations.
            if (d.hitbox != 0 || v.isMask() || meshOn(v)) return 2;
            if (!allowHidden && (!rendererOn(d) || rendererColor(d).a == 0f || InvisibleSkip.Below(v))) return 3;
            if ((object)d.followPlanet != null || d.stickToFloor || d.lockRotation || d.lockScale) return 4;
            var p = d.parallax; var pivot = d.pivotTrans;
            if ((object)p == null || (object)pivot == null || !inited(p) || !isDeco(p)
                || !ReferenceEquals(p.decoration, d) || !ReferenceEquals(cached(p), pivot)
                || !ReferenceEquals(p.cameraTransform, camera) || p.clampToScreen || p.dontAlterX || p.dontAlterY) return 5;
            if (e.Epoch != epoch || !ReferenceEquals(e.Pivot, pivot))
            {
                e.Pivot = pivot; e.ParentOK = ReferenceEquals(pivot.parent, parent) || (DecoDetach.DetachActive && (object)pivot.parent == null); e.Epoch = epoch; e.Has = false;
            }
            if (!parentOK || !e.ParentOK) return 6;
            return 0;
        }
        internal static bool ParentFine(Entry e, Transform pivot, Transform parent)
        {
            if (e.Epoch != epoch || !ReferenceEquals(e.Pivot, pivot))
            {
                e.Pivot = pivot; e.ParentOK = ReferenceEquals(pivot.parent, parent) || (DecoDetach.DetachActive && (object)pivot.parent == null); e.Epoch = epoch; e.Has = false; e.Lean.Has = false;
            }
            return e.ParentOK;
        }
        internal static List<scrDecoration> AllDecorations() { var l = new List<scrDecoration>(records.Count); foreach (var k in records.Keys) l.Add(k); return l; }
        internal static Entry EngineEntry(scrDecoration d, out int missing)
        {
            missing = 0;
            if (!installed || !Enabled || !compatible || !Hitch.Playing || SceneReset.Resetting
                || !MoveApply.Enabled || !Dormancy.Enabled || preparedEpoch != epoch) { missing = 1; return null; }
            if (!records.TryGetValue(d, out var e)) { missing = 2; return null; }
            if (e.EngineRejected) { missing = 3; return null; }
            int reason = Eligible(e, parentTransform, parentIdentity, cameraTransform);
            if (reason != 0) engineAdmissionReasons[reason]++;
            if (reason != 0) { missing = reason == 3 ? 4 : 5; return null; }
            // Admission follows the original Step. A just-unhidden decoration can
            // safely join now: this Late will establish its first current input.
            // Stale cached Transform values must never suppress that first write.
            if (e.LastFrame != Time.frameCount - 1 && e.LastFrame != Time.frameCount) { e.Has = false; missing = 6; }
            else if (e.LastFrame == Time.frameCount) missing = 7;
            return e;
        }
        internal static string EngineReasonDetail(Entry e)
        {
            var l = new List<string>();
            if (e.EngineRejected) l.Add("EngineRejected");
            if (!installed) l.Add("!installed"); if (!Enabled) l.Add("!Enabled"); if (!compatible) l.Add("!compatible");
            if (!Hitch.Playing) l.Add("!Hitch.Playing"); if (SceneReset.Resetting) l.Add("SceneReset.Resetting");
            if (!MoveApply.Enabled) l.Add("!MoveApply.Enabled"); if (!Dormancy.Enabled) l.Add("!Dormancy.Enabled");
            if (preparedEpoch != epoch) l.Add("epoch " + preparedEpoch + "!=" + epoch);
            if (completedFrame != Time.frameCount - 1 && completedFrame != Time.frameCount) l.Add("completedFrame=" + completedFrame + " fc=" + Time.frameCount);
            return string.Join(",", l);
        }
        internal static int EngineReason(Entry e)
        {
            if (e.EngineRejected) return 7;
            if (!installed || !Enabled || !compatible || !Hitch.Playing || SceneReset.Resetting
                || !MoveApply.Enabled || !Dormancy.Enabled || preparedEpoch != epoch) return 7;
            // Dormancy may remove a hidden resident from the manager list. The
            // manager heartbeat, rather than that entry's visible heartbeat,
            // proves that deferral is available on the next visible frame.
            if (completedFrame != Time.frameCount - 1 && completedFrame != Time.frameCount) return 7;
            int reason = Eligible(e, parentTransform, parentIdentity, cameraTransform);
            if (reason == 3 && e.Engine != null)
                reason = Eligible(e, parentTransform, parentIdentity, cameraTransform, true);
            return reason;
        }
        // List() 안(Process 루프)에서는 completedFrame 이 아직 -1 이다(ManagerStart 가 지움, 루프 끝에서 채움). 그 검사만 뺀 판.
        internal static int EngineReasonInLoop(Entry e)
        {
            if (e.EngineRejected) return 7;
            if (!installed || !Enabled || !compatible || !Hitch.Playing || SceneReset.Resetting
                || !MoveApply.Enabled || !Dormancy.Enabled || preparedEpoch != epoch) return 7;
            int reason = Eligible(e, parentTransform, parentIdentity, cameraTransform);
            if (reason == 3 && e.Engine != null)
                reason = Eligible(e, parentTransform, parentIdentity, cameraTransform, true);
            return reason;
        }
        internal static void EngineApply(Entry e, Vector3 cam, Vector2 pos, float angle, Vector2 scale)
            => Apply(e, e.D, e.D.parallax, e.Pivot, cam, pos, angle, scale);
        internal static Entry EngineBenchEntry(scrDecoration d)
        {
            var p = d.parallax;
            rendererOn(d) = true; rendererColor(d) = Color.white;
            inited(p) = true; isDeco(p) = true; cached(p) = d.pivotTrans; p.decoration = d;
            return new Entry { D = d, Pivot = d.pivotTrans, ParentOK = true, Epoch = epoch };
        }
        internal static int EngineBenchReason(Entry e, Transform parent) => Eligible(e, parent, true, null);
        private static bool Identity(Transform t)
        {
            var p = t.position; var r = t.rotation; var s = t.lossyScale;
            return p.x == 0f && p.y == 0f && p.z == 0f && r.x == 0f && r.y == 0f && r.z == 0f
                && r.w == 1f && s.x == 1f && s.y == 1f && s.z == 1f;
        }
        private static bool Compatible()
        {
            // Bypassing a foreign prefix/postfix would change that mod's semantics. Check on
            // lifecycle invalidation, never on each decoration. Keep Enabled intact for diagnosis.
            foreach (var spec in new[] {
                Tuple.Create(typeof(scrDecoration), "LogicUpdate"), Tuple.Create(typeof(scrDecoration), "UpdatePosition"),
                Tuple.Create(typeof(scrDecoration), "SetRotation"), Tuple.Create(typeof(scrDecoration), "SetScale"),
                Tuple.Create(typeof(scrDecoration), "get_camScaleMultiplier"), Tuple.Create(typeof(scrDecoration), "get_trueScaleMultiplier"),
                Tuple.Create(typeof(scrVisualDecoration), "GetVisible"), Tuple.Create(typeof(scrVisualDecoration), "GetAlpha"),
                Tuple.Create(typeof(scrVisualDecoration), "isMask"), Tuple.Create(typeof(scrVisualDecoration), "UpdateShader"),
                Tuple.Create(typeof(scrVisualDecoration), "EnableMeshRenderer"), Tuple.Create(typeof(scrParallax), "SetTrans"),
                Tuple.Create(typeof(scrParallax), "SetNewStartPosition") })
            {
                MethodBase method = AccessTools.Method(spec.Item1, spec.Item2);
                var patches = method == null ? null : Harmony.GetPatchInfo(method);
                if (patches == null) continue;
                foreach (var id in patches.Owners)
                    if (id != Main.Entry.Info.Id && (Foreign.Ours(id) || Foreign.Yield("장식 위치 한 번에", method, id)))
                    {
                        string message = spec.Item1.Name + "." + spec.Item2 + " owner=" + id;
                        if (compatibility != message) Lg.I("[tightlate] original loop retained: " + message);
                        compatibility = message; return false;
                    }
            }
            compatibility = "ok"; return true;
        }
        private static bool Same(Vector3 a, Vector3 b) => BitConverter.SingleToInt32Bits(a.x) == BitConverter.SingleToInt32Bits(b.x) && BitConverter.SingleToInt32Bits(a.y) == BitConverter.SingleToInt32Bits(b.y) && BitConverter.SingleToInt32Bits(a.z) == BitConverter.SingleToInt32Bits(b.z);
        private static bool Same(Quaternion a, Quaternion b) => BitConverter.SingleToInt32Bits(a.x) == BitConverter.SingleToInt32Bits(b.x) && BitConverter.SingleToInt32Bits(a.y) == BitConverter.SingleToInt32Bits(b.y) && BitConverter.SingleToInt32Bits(a.z) == BitConverter.SingleToInt32Bits(b.z) && BitConverter.SingleToInt32Bits(a.w) == BitConverter.SingleToInt32Bits(b.w);
        private static void Apply(Entry e, scrDecoration d, scrParallax p, Transform pivot, Vector3 camera)
            => Apply(e, d, p, pivot, camera, d.pivotPosVec, d.rotAngle, d.scaleVec);
        private static void Apply(Entry e, scrDecoration d, scrParallax p, Transform pivot, Vector3 camera,
            Vector2 position, float angle, Vector2 scaling)
        {
            Vector2 pos = position + Vector2.zero;
            Vector3 pos3 = pos;
            start(p) = pos3;
            p.posCamAtStart = pos;
            Vector2 u = (Vector2)(camera - p.posCamAtStart) * new Vector2(p.multiplier_x, p.multiplier_y) + start(p);
            // lockScale=false: retain scalar multiply by 1 and both vector multiply orders.
            Vector2 camScale = 1f * (d.scaleMultiplier * d.textureScaleMultiplier);
            Vector2 offset = d.parallaxOffset * camScale / d.textureScaleMultiplier;
            Vector2 result = u + offset;
            end(p) = result;
            var np = new Vector3(result.x, result.y, 0f);
            Quaternion nr;
            if (EulerMemo)
            {
                float ang = d.startRot + angle; int ab = BitConverter.SingleToInt32Bits(ang); eulerCalls++;
                if (e.Has && ab == e.LastAngBits) { nr = e.LastRot; eulerHits++; }
                else if (eulerValid && ab == eulerBits) { nr = eulerQ; e.LastAngBits = ab; eulerHits++; }
                else { nr = Quaternion.Euler(0f, 0f, ang); eulerQ = nr; eulerBits = ab; eulerValid = true; e.LastAngBits = ab; }
            }
            else { float ang = d.startRot + angle; e.LastAngBits = BitConverter.SingleToInt32Bits(ang); nr = Quaternion.Euler(0f, 0f, ang); }
            Vector2 scale = scaling * camScale * (Vector2)Vector3.one;
            var ns = new Vector3(scale.x, scale.y, 1f);
            if (e.Engine != null && DecoEngine.ShouldVerify(e.Engine))
                DecoEngine.CheckLate(e.Engine, camera, start(p), p.posCamAtStart, end(p), np, nr, ns);
            writes++;
            if (SkipSame && e.Has)
            {
                if (Same(np, e.LastPos)) skipPos++; else { pivot.position = np; e.LastPos = np; }
                if (Same(nr, e.LastRot)) skipRot++; else { pivot.rotation = nr; e.LastRot = nr; }
                if (Same(ns, e.LastScale)) skipScale++; else { pivot.localScale = ns; e.LastScale = ns; }
                return;
            }
            pivot.position = np; pivot.rotation = nr; pivot.localScale = ns;
            e.LastPos = np; e.LastRot = nr; e.LastScale = ns; e.Has = true;
        }
#if DEV || AUTOTEST
        private struct Snapshot
        {
            internal Vector3 P, S, Cam;
            internal Quaternion R;
            internal Vector2 Start, End, Scale;
            internal float Angle;
        }
        private static Snapshot Read(Entry e) => new Snapshot { P = e.Pivot.position, R = e.Pivot.rotation,
            S = e.Pivot.localScale, Cam = e.D.parallax.posCamAtStart, Start = start(e.D.parallax),
            End = end(e.D.parallax), Scale = e.D.scaleVec, Angle = e.D.rotAngle };
        private static bool Bit(float a, float b) => BitConverter.SingleToInt32Bits(a) == BitConverter.SingleToInt32Bits(b);
        private static bool Bit(Vector2 a, Vector2 b) => Bit(a.x, b.x) && Bit(a.y, b.y);
        private static bool Bit(Vector3 a, Vector3 b) => Bit(a.x, b.x) && Bit(a.y, b.y) && Bit(a.z, b.z);
        private static bool Bit(Quaternion a, Quaternion b) => Bit(a.x, b.x) && Bit(a.y, b.y) && Bit(a.z, b.z) && Bit(a.w, b.w);
        private static void Compare(Entry e, bool lateSample = false)
        {
            var a = Read(e);
            // TightLate never prefixes UpdatePosition: direct call runs the original path and all existing patches.
            e.D.UpdatePosition();
            var b = Read(e); checks++;
            if (Bit(a.P,b.P) && Bit(a.R,b.R) && Bit(a.S,b.S) && Bit(a.Cam,b.Cam)
                && Bit(a.Start,b.Start) && Bit(a.End,b.End) && Bit(a.Scale,b.Scale) && Bit(a.Angle,b.Angle)) return;
            mismatches++; e.Rejected = true; // persist for this decoration until the level is released
            if (lateSample) MoveApply.LateMismatch++;
            if (first == "none") first = e.D.name + " position=" + Bit(a.P,b.P) + " rotation=" + Bit(a.R,b.R)
                + " scale=" + Bit(a.S,b.S) + " parallax=" + (Bit(a.Cam,b.Cam) && Bit(a.Start,b.Start) && Bit(a.End,b.End))
                + " fast/original position=" + a.P.ToString("R") + "/" + b.P.ToString("R")
                + " rotation=" + a.R.ToString("R") + "/" + b.R.ToString("R")
                + " localScale=" + a.S.ToString("R") + "/" + b.S.ToString("R")
                + " start=" + a.Start.ToString("R") + "/" + b.Start.ToString("R")
                + " posCamAtStart=" + a.Cam.ToString("R") + "/" + b.Cam.ToString("R")
                + " end=" + a.End.ToString("R") + "/" + b.End.ToString("R")
                + " rotAngle=" + a.Angle.ToString("R") + "/" + b.Angle.ToString("R")
                + " scaleVec=" + a.Scale.ToString("R") + "/" + b.Scale.ToString("R");
            Lg.I("[tightlate] mismatch=" + mismatches + " decoration=" + e.D.name + "; fallback for this decoration; first=" + first);
        }
        // 네이티브가 한 번에 놓은 장식 가운데 몇 개를 골라, 원래 UpdatePosition 을 바로 이어 불러도 엔진이 가진 48바이트(자리·회전·크기)와 시차 값이 그대로인지 본다
        private static uint pickBatch = 1; private static long batchChecks, batchWrong, batchLocked, batchStick, batchOther, batchNil; private static string batchFirst = "";
        private static unsafe void CompareBatch(List<scrDecoration> list, int count, int left)
        {
            for (int i = 0; i < count; i++)   // 크기 0 이라 두었거나 방금 0 을 쓴 것 전부: 지금 크기도 엔진이 가진 크기도 정말 넓이가 0 인가
            {
                var d = list[i]; if ((object)d == null || !LateBatch.Ours(i, d) || !LateBatch.Held(i, d)) continue; float* g = (float*)EngineRead.Trs(d.pivotTrans); if (g == null) continue;
                Vector2 now = d.scaleVec * d.camScaleMultiplier; batchNil++; if ((now.x == 0f || now.y == 0f) && (g[8] == 0f || g[9] == 0f)) continue;
                batchWrong++; if (batchFirst.Length == 0) batchFirst = d.name + " 크기0 " + now.x + "," + now.y + "/" + g[8] + "," + g[9]; LateBatch.Note(i, d, false, true);
            }
            for (int q = 0; q < 24; q++)
            {
                pickBatch = unchecked(pickBatch * 1664525u + 1013904223u); int i = (int)((pickBatch >> 8) % (uint)count); var d = list[i]; if (q < 12) for (int k = 0; k < 200 && ((object)d == null || d.GetType() == typeof(scrVisualDecoration)); k++) { i = (i + 1) % count; d = list[i]; }   // 절반은 이미지가 아닌 장식에서
                if (q >= 20) { i = LateBatch.StickAt(list, count, i); d = list[i]; }   // 타일에 붙은 것도 꼭 본다
                if ((object)d == null || !LateBatch.Ours(i, d) || Array.BinarySearch(LateBatch.Rest, 0, left, i) >= 0) continue;
                if (LateBatch.Held(i, d)) continue;   // 위에서 전부 봤다
                if (d.GetType() != typeof(scrVisualDecoration))
                {
                    if (!d.GetVisible() || !records.TryGetValue(d, out var other)) continue; long bad = LateLean.Wrong; LateLean.Compare(other, d, d is scrParticleDecoration ? 3 : d is scrObjectDecoration ? 2 : 1); batchOther++;
                    if (LateLean.Wrong != bad) { batchWrong++; if (batchFirst.Length == 0) batchFirst = d.name; LateBatch.Note(i, d, false, true); } continue;
                }
                if (d.lockRotation || d.lockScale || LateBatch.Clamped(d)) batchLocked++;
                var pivot = d.pivotTrans; var p = d.parallax; int* a = stackalloc int[12]; int* f = (int*)EngineRead.Trs(pivot); if (f == null) continue; for (int k = 0; k < 12; k++) a[k] = f[k];
                var sr = ((scrVisualDecoration)d).spriteRenderer; var k0 = rendererColor(d); var k1 = sr.color; if (d.stickToFloor) batchStick++;
                var s0 = start(p); var c0 = p.posCamAtStart; var e0 = end(p); d.UpdatePosition(); f = (int*)EngineRead.Trs(pivot); string w = ""; for (int k = 0; k < 12; k++) if (k != 3 && k != 11 && a[k] != f[k]) w += " " + k + ":" + a[k].ToString("x8") + "/" + f[k].ToString("x8");
                if (!Bit(s0, start(p)) || !Bit(c0, p.posCamAtStart) || !Bit(e0, end(p))) w += " 시차"; if (!k0.Equals(rendererColor(d)) || !k1.Equals(sr.color)) w += " 색"; batchChecks++; if (w.Length == 0) continue;
                batchWrong++; if (batchFirst.Length == 0) batchFirst = d.name + w; if (records.TryGetValue(d, out var e)) e.Rejected = true; LateBatch.Note(i, d, false, true);
            }
        }
        internal static string Command(string arg)
        {
            if (arg == "left") return LateBatch.Leftover(Dormancy.List(completedOwner));
            if (arg.StartsWith("batch")) { if (arg == "batch on") LateBatch.Enabled = true; if (arg == "batch off") LateBatch.Enabled = false; if (arg == "batch stick on") LateBatch.Stick = true; if (arg == "batch stick off") LateBatch.Stick = false; if (arg == "batch hold on") LateBatch.Hold = true; if (arg == "batch hold off") LateBatch.Hold = false; if (arg == "batch poke off") LateBatch.PokeOff = true; if (arg == "batch poke on") LateBatch.PokeOff = false; if (arg == "batch prod") return LateBatch.Prod(Dormancy.List(completedOwner)); if (arg == "batch sizes on") LateBatch.Sizes = true; if (arg == "batch sizes off") LateBatch.Sizes = false; string r = LateBatch.State() + ", 대조 " + batchChecks + " (화면에 묶인 것 " + batchLocked + ", 타일에 붙은 것 " + batchStick + ", 크기 0 " + batchNil + ", 글자·타일·파티클 " + batchOther + ") 다름 " + batchWrong + " " + batchFirst; if (arg == "batch general on") LateBatch.General = true; if (arg == "batch general off") LateBatch.General = false; if (arg == "batch reset") { LateBatch.Reset(); batchChecks = batchWrong = batchLocked = batchOther = batchNil = batchStick = 0; batchFirst = ""; } return r; }
            if (arg == "prefetch on" || arg == "prefetch off") { Prefetch = arg == "prefetch on"; return "prefetch " + Prefetch + " 자리 " + aheadState + "; " + State(); }
            if (arg == "verify") { Verify = true; return "verify on (1/64); " + State(); }
            if (arg.StartsWith("fx")) { string r = FxReport(); if (arg == "fx on") FxMode = 0; else if (arg == "fx off") FxMode = 1; else if (arg == "fx even") FxMode = 2; else if (arg == "fx odd") FxMode = 3; Array.Clear(fxTicks, 0, fxTicks.Length); Array.Clear(fxCount, 0, fxCount.Length); Array.Clear(fxTurn, 0, fxTurn.Length); return r; }
            if (arg == "verify off") { Verify = false; return "verify off; " + State(); }
            if (arg == "bench") return Bench();
            return State();
        }
        private static string Bench()
        {
            const int n = 2150, repeat = 200;
            var root = new GameObject("tightlate-bench");
            var ds = new scrDecoration[n]; var ps = new scrParallax[n]; var ts = new Transform[n];
            var es = new Entry[n];
            bool oldVerify = Verify;
            try
            {
                Verify = false;
                for (int i = 0; i < n; i++)
                {
                    var go = new GameObject("tl" + i); ts[i] = go.transform; ts[i].SetParent(root.transform, false);
                    // Managed field containers only: no AddComponent/Awake or game callbacks.
                    ds[i] = (scrDecoration)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(scrVisualDecoration));
                    ps[i] = (scrParallax)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(scrParallax));
                    ds[i].pivotPosVec = new Vector2(i * .01f, -i * .02f); ds[i].scaleVec = Vector2.one;
                    ds[i].scaleMultiplier = 1f; ds[i].textureScaleMultiplier = Vector2.one;
                    ds[i].rotAngle = i; ps[i].multiplier_x = .3f; ps[i].multiplier_y = .6f;
                    ds[i].parallax = ps[i]; ds[i].pivotTrans = ts[i]; rendererOn(ds[i]) = true; rendererColor(ds[i]) = Color.white;
                    inited(ps[i]) = true; isDeco(ps[i]) = true; cached(ps[i]) = ts[i]; ps[i].decoration = ds[i];
                    es[i] = new Entry { D = ds[i], Pivot = ts[i], ParentOK = true, Epoch = epoch };
                }
                var parent = root.transform;
                var cam = new Vector3(2f, 3f, -10f);
                for (int r = 0; r < 5; r++) for (int i = 0; i < n; i++) Process(es[i], ds[i], parent, true, null, cam);
                long t = Stopwatch.GetTimestamp();
                for (int r = 0; r < repeat; r++)
                {
                    cam.x = 2f + r * .01f;
                    for (int i = 0; i < n; i++) Process(es[i], ds[i], parent, true, null, cam);
                }
                double us = (Stopwatch.GetTimestamp() - t) * 1e6 / Stopwatch.Frequency / repeat / n;
                return "Process (eligibility+Apply) N=2150 R=200 us/deco=" + us.ToString("F4") + " ms/frame=" + (us*n/1000).ToString("F3")
                    + "; excludes slot synchronization/cold parent check/fallback/verify; budget<=0.5us=" + (us <= .5);
            }
            finally { Verify = oldVerify; UnityEngine.Object.Destroy(root); }
        }
#endif
        internal static string State() => "enabled=" + Enabled + " installed=" + installed + " cached=" + records.Count
            + " batch/last=" + lastProcessed + " processed=" + processed + " frames=" + frames + " invalidations=" + invalidations
            + " loop-ms/frame=" + (frames == 0 ? 0 : loopTicks * 1000.0 / Stopwatch.Frequency / frames).ToString("F4")
            + " manager-frames=" + managerFrames + " manager-ms/frame=" + (managerFrames == 0 ? 0 : managerTicks * 1000.0 / Stopwatch.Frequency / managerFrames).ToString("F4")
            + " writes=" + writes + " skipped(pos/rot/scale)=" + skipPos + "/" + skipRot + "/" + skipScale + " skipSame=" + SkipSame + " eulerMemo=" + EulerMemo + " euler(hit/calls)=" + eulerHits + "/" + eulerCalls
            + " verify=" + Verify + " checked=" + checks + " mismatch=" + mismatches + " first=" + first
            + " compatibility=" + compatibility
            + " excluded(-/type/hitbox-mask-mesh/hidden/follow-stick-lock/parallax/parent/rejected)=" + string.Join("/", reasons);
    }
}
