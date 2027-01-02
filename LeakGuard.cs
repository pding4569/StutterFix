using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    // 게임 메모리 누수 막기.
    //
    // 1) 사용자 지정 FPS 효과 화면 버퍼 (scrCamera.SetCustomFrameRate, IL 확인)
    //    켤 때마다 화면 크기 RenderTexture 를 새로 만들어 사각형(quad) 텍스처로 끼우는데, 이미 켜져 있을 때 또 켜면 이전 버퍼를 풀지 않는다
    //    (3440x1440 에서 한 번에 약 40MB 그래픽 메모리). 끌 때는 끼워져 있던 텍스처를 Release 만 하고 없애지 않으며, 켜진 적이 없어도
    //    게임 화면 버퍼(camRT) 자체를 Release 해서 다음 프레임에 다시 만들게 한다. scnGame.ResetScene 이 재시작마다 끄기를 부른다.
    //    -> 켤 때 이전 버퍼를 풀고 없앤다. 끌 때 끼워진 것이 camRT 면 Release 없이 원래대로 두고, 따로 만든 버퍼면 풀고 없앤다.
    //    화면 결과는 같다(끼워지는 텍스처, 필드 값 모두 원래와 같음).
    // 3) 편집기 종료 확인 콜백 (scnEditor.Start 가 Application.wantsToQuit += TryApplicationQuit, 빼는 곳은 QuitToMenu 뿐. IL 확인)
    //    편집기에서 맵을 새로 열면 장면을 다시 불러 새 scnEditor 가 또 더한다. 지워진 옛 편집기가 정적 이벤트에 남아
    //    옛 scnGame -> 옛 LevelData(이벤트·장식 전부)를 붙잡았다: Arche(이벤트 10만 8천, 장식 2만 8천) 뒤 다른 맵에서 힙 약 1.1GB 가 안 풀렸다.
    //    -> 새 편집기가 시작될 때 대상이 지워진 편집기인 콜백만 뺀다 (지금 편집기 것은 그대로, 게임을 끌 때 확인 창은 원래대로).
    //    다른 모드(PACL2 VariableStateManager._textDecorationsOnPlay)도 옛 글자 장식을 들고 있어 옛 타일 -> 옛 scnGame -> 옛 LevelData,
    //    옛 장식 관리자 -> 옛 장식 전부로 이어졌다. 다른 모드는 건드리지 않고, 이미 지워진 옛 scnGame 의 levelData 와 옛 장식 관리자의 목록만 비워 사슬을 끊는다.
    // 2) (개발자용) 누수 확인: 맵을 열 때와 장면이 바뀐 뒤 2초에, 남아 있는 텍스처·화면 버퍼·머티리얼·메시·오디오를 종류별·이름별로 세어
    //    지난번보다 늘어난 것을 로그에 남긴다. 맵을 여러 번 열고 닫았을 때 계속 늘어나는 것이 누수다.
    internal static class LeakGuard
    {
        internal static bool Enabled = true;
        internal static long FpsBuffersFreed, CamRTReleaseSkipped;
        private static readonly AccessTools.FieldRef<scrCamera, RenderTexture> camRTRef = AccessTools.FieldRefAccess<scrCamera, RenderTexture>("camRT");
        private static readonly AccessTools.FieldRef<scrCamera, MeshRenderer> quadMeshRef = AccessTools.FieldRefAccess<scrCamera, MeshRenderer>("camQuadMesh");
        private static readonly AccessTools.FieldRef<scrCamera, bool> customRef = AccessTools.FieldRefAccess<scrCamera, bool>("enableCustomFPS");
        private static FieldInfo frameRateField, pendingField;

        internal static void Install(Harmony h)
        {
            try
            {
                var m = AccessTools.Method(typeof(scrCamera), "SetCustomFrameRate");
                frameRateField = AccessTools.Field(typeof(scrCamera), "frameRate");
                // 2026-11-24 게임 업데이트(빌드 26835838): 켤 때 버퍼를 만들지 않고 snapshotPending 만 세우며, 버퍼는
                // UpdateCustomFrameRateScreen 이 없을 때만 만들고 재사용한다(게임이 직접 누수를 고침). 이 필드가 있으면 켤 때 개입하지 않는다.
                pendingField = AccessTools.Field(typeof(scrCamera), "customFrameRateSnapshotPending");
                if (m == null || frameRateField == null || m.GetParameters().Length != 2) { Lg.I("[누수] SetCustomFrameRate 모양이 달라 끔"); return; }
                h.Hook(m, prefix: new HarmonyMethod(typeof(LeakGuard), nameof(CfrPrefix)) { priority = Priority.First });
                var st = AccessTools.Method(typeof(scnEditor), "Start");
                if (st != null) h.Hook(st, prefix: new HarmonyMethod(typeof(LeakGuard), nameof(EditorStartPrefix)), postfix: new HarmonyMethod(typeof(LeakGuard), nameof(EditorStartPostfix)));
                var cd = AccessTools.Method(typeof(scrDecorationManager), "ClearDecorations");
                if (cd != null) h.Hook(cd, prefix: new HarmonyMethod(typeof(LeakGuard), nameof(ClearDecoPrefix)) { priority = Priority.First }, postfix: new HarmonyMethod(typeof(LeakGuard), nameof(ClearDecoPostfix)) { priority = Priority.Last });
                Lg.I("[누수] 설치 (사용자 지정 FPS 화면 버퍼, 옛 편집기 종료 콜백)");
            }
            catch (Exception ex) { Lg.I("[누수] 설치 실패: " + ex.Message); }
        }

        // 4) 지난 맵을 떠날 때(장면이 바뀐 직후, 유니티의 자산 정리보다 먼저) 이 모드가 들고 있던 지난 맵 기록을 놓는다.
        //    예전에는 다음 맵 파일을 열 때(LoadLevelPrefix) 비워서 이미 자산 정리가 끝난 뒤였다: 지워진 장식 하나만 붙잡아도
        //    장식 -> 장식 관리자 -> 장식 전부 -> 장식마다의 재질 3개로 이어져, 정리가 하나도 못 풀고 훑는 시간만 늘었다
        //    (Arche 뒤 작은 맵: 재질 8만 6,800개와 힙 약 690MB 가 남고 정리 0.04 -> 0.8초). 메뉴로 나가면 다음 맵까지 계속 남았다.
        //    붙잡는 곳은 우리 것만이 아니다: 지워진 타일 하나(행성의 지금 타일, 게임·다른 모드의 정적 필드)만 남아도 타일 -> scrVfxPlus.effects ->
        //    효과 전부 -> 대상 장식으로 이어진다. 그래서 붙잡는 곳을 하나씩 막지 않고, 지워진 옛 scrVfxPlus·장식 관리자·scnGame 의 목록을 비워 사슬을 끊는다.
        internal static bool SceneRelease = true;
        internal static int LevelsReleased;
        private static scnGame leaveGame; private static scrDecorationManager leaveMgr; private static scrVfxPlus leaveVfx; private static scrLevelMaker leaveMaker;
        internal static void NoteLevel() { try { leaveGame = ADOBase.customLevel; leaveMgr = scrDecorationManager.instance; leaveVfx = scrVfxPlus.instance; leaveMaker = ADOBase.lm; } catch { } }
        internal static void LeaveLevel()
        {
            if (!Enabled || !SceneRelease || (object)leaveMgr == null || leaveMgr != null) return;   // 옛 장면이 정말 지워졌을 때만
            var sw = System.Diagnostics.Stopwatch.StartNew(); long mats0 = DecoMaterialsFreed; var game = leaveGame; var mgr = leaveMgr; var vfx = leaveVfx; var maker = leaveMaker; leaveMaker = null; leaveGame = null; leaveMgr = null; leaveVfx = null;
#if AUTOTEST
            SystemMonitor.Mark("leave");
#endif
            ExitFix.ForgetLevelRecords(true);
            try { if ((object)game != null && game == null) game.levelData = null; } catch { }
            try { if ((object)vfx != null && vfx == null && vfx.effects != null) vfx.effects.Clear(); } catch { }
            slow.Clear(); DropMaterials(TakeMaterials(mgr));
            // 타일마다 자기 장식 목록을 들고 있다. Quartz 의 MenuTweaks.lastMuteConductor 는 옛 지휘자 -> scnGame -> scrLevelMaker.listFloors 로 지난 맵 전체를 붙잡았다
            try
            {
                if ((object)maker != null && maker == null && maker.listFloors != null)
                {
                    foreach (var f in maker.listFloors) if ((object)f != null && f == null) CutFloor(f);
                    maker.listFloors.Clear();
                }
            }
            catch { }
            ClearLists(mgr); LevelsReleased++;
#if AUTOTEST
            if (AutoTest.RootsOnLeave) AutoTest.DeadRoots(AutoTest.RootsKind + " 떠난 순간");
#endif
            Lg.I("[누수] 지난 맵 기록을 놓음: 장식 재질 " + (DecoMaterialsFreed - mats0) + "개 지움 (" + sw.Elapsed.TotalMilliseconds.ToString("F1") + "ms)");
        }
        // 지워진 타일이 들고 있는 효과·장식·움직임 목록 (타일 -> 효과 -> 원본 이벤트)
        private static void CutFloor(scrFloor f)
        {
            f.targetDecorations?.Clear(); f.plusEffects?.Clear(); f.moveTweens?.Clear();
            f.perfectEffects?.Clear(); f.earlyPerfectEffects?.Clear(); f.latePerfectEffects?.Clear(); f.veryEarlyEffects?.Clear(); f.veryLateEffects?.Clear();
            f.tooEarlyEffects?.Clear(); f.tooLateEffects?.Clear(); f.lossEffects?.Clear(); f.onCheckpointEffects?.Clear();
        }
        // 5) 장식마다 만든 메시용 재질 (게임: scrVisualDecoration.SetBlendMode 가 HideAndDontSave 로 새로 만들어 자기 필드에만 두고, OnDestroy 에서 지우지 않는다)
        //    이 속성의 재질은 유니티의 자산 정리도 건드리지 않아 게임을 끌 때까지 남았다: Arche 를 한 번 열 때마다 28,828개. 주인 장식이 지워지면 여기서 지운다.
        internal static long DecoMaterialsFreed;
        private static readonly AccessTools.FieldRef<scrDecorationManager, List<scrDecoration>> allDecos = AccessTools.FieldRefAccess<scrDecorationManager, List<scrDecoration>>("allDecorations");
        private static readonly AccessTools.FieldRef<scrVisualDecoration, Material> decoMeshMat = AccessTools.FieldRefAccess<scrVisualDecoration, Material>("meshRendererMat");
        // 섞기(블렌드) 장식은 효과마다 재질을 하나 더 만들고(BlendModeEffect.CreateBlendMaterial) 장식을 지워도 아무도 지우지 않는다: 편집기 안에서
        // Windflower 를 두 번 열면 4,691개가 남았다. 그 장식만 쓰는 것(한 번만 나오고 실행 중에 만든 것)만 함께 지운다.
        internal static bool BlendToo = true; internal static long BlendMaterialsFreed;
        private static readonly AccessTools.FieldRef<BlendModes.BlendModeEffect, Material> blendMat = AccessTools.FieldRefAccess<BlendModes.BlendModeEffect, Material>("blendMaterial");
        private static readonly AccessTools.FieldRef<BlendModes.BlendModeEffect, bool> blendShare = AccessTools.FieldRefAccess<BlendModes.BlendModeEffect, bool>("shareMaterial");
        private static void TakeBlend(scrVisualDecoration v, BlendModes.BlendModeEffect e, Dictionary<Material, scrVisualDecoration> own)
        {
            if ((object)e == null || blendShare(e)) return; var m = blendMat(e); if ((object)m == null) return;
            own[m] = own.ContainsKey(m) ? null : v;   // 둘 이상이 쓰면 건드리지 않는다
        }
        private static List<KeyValuePair<scrVisualDecoration, Material>> TakeMaterials(scrDecorationManager mgr)
        {
            Dictionary<Material, scrVisualDecoration> own = BlendToo ? new Dictionary<Material, scrVisualDecoration>() : null;
            var list = new List<KeyValuePair<scrVisualDecoration, Material>>();
            try
            {
                var all = allDecos(mgr); if (all == null) return list;
                foreach (var d in all)
                {
                    var v = d as scrVisualDecoration; if ((object)v == null) continue;
                    var m = decoMeshMat(v); if ((object)m != null && !DecoMeshMat.IsShared(m)) list.Add(new KeyValuePair<scrVisualDecoration, Material>(v, m));
                    if (own != null) { TakeBlend(v, v.blendModeEffect, own); TakeBlend(v, v.meshBlendModeEffect, own); }
                }
                if (own != null) foreach (var kv in own) if ((object)kv.Value != null && kv.Key != null && kv.Key.GetInstanceID() < 0) { list.Add(new KeyValuePair<scrVisualDecoration, Material>(kv.Value, kv.Key)); BlendMaterialsFreed++; }
            }
            catch { }
            return list;
        }
        private static void DropMaterials(List<KeyValuePair<scrVisualDecoration, Material>> list)   // 주인이 정말 지워진 것만 (다른 모드가 지우기를 막았으면 그대로 둔다)
        { foreach (var kv in list) try { if (kv.Key == null && kv.Value != null) { UnityEngine.Object.DestroyImmediate(kv.Value); DecoMaterialsFreed++; } } catch { } }
        // 그림 렌더러도 .material 을 읽을 때 제 재질을 하나씩 만드는데(SetBlendMode) 유니티는 렌더러가 지워져도 그 재질을 지우지 않는다. 장면을 바꾸면 자산 정리가
        // 치우지만, 편집기 안에서 다시 열거나 되돌리면 장식 수만큼 남는다(Arche 한 번에 28,828개). 지우는 데 시간이 들어 편집 화면에서 프레임마다 조금씩 지운다.
        internal static bool SpritesToo = true; internal static long SpriteMaterialsFreed; private const double SlowMs = 0.5;
        private static readonly Stack<Material> slow = new Stack<Material>(); private static List<KeyValuePair<scrVisualDecoration, Material>> spriteTaken;
        private static void TakeSprites(scrDecorationManager mgr)
        {
            spriteTaken = null; if (!SpritesToo) return;
            try
            {
                var all = allDecos(mgr); if (all == null || all.Count < 100) return;
                var list = new List<KeyValuePair<scrVisualDecoration, Material>>(all.Count); var seen = new HashSet<Material>(); bool same = false;
                foreach (var d in all)
                {
                    var v = d as scrVisualDecoration; if ((object)v == null || !v || !v.spriteRenderer) continue;
                    var m = v.spriteRenderer.sharedMaterial; if (!m || m.GetInstanceID() >= 0 || DecoMeshMat.IsShared(m)) continue;
                    if (!seen.Add(m)) same = true; list.Add(new KeyValuePair<scrVisualDecoration, Material>(v, m));
                }
                if (same)   // 둘 이상이 함께 쓰는 재질은 그 장식 것이 아니다
                {
                    var times = new Dictionary<Material, int>(); foreach (var kv in list) { times.TryGetValue(kv.Value, out int c); times[kv.Value] = c + 1; }
                    list.RemoveAll(kv => times[kv.Value] > 1);
                }
                spriteTaken = list;
            }
            catch (Exception ex) { spriteTaken = null; SpritesToo = false; Lg.I("[누수] 그림 재질 모으기 실패 - 끔: " + ex.Message); }
        }
        private static void QueueSprites()
        {
            var list = spriteTaken; spriteTaken = null; if (list == null) return;
            foreach (var kv in list) if (kv.Key == null) slow.Push(kv.Value);
        }
        private static void FreeSlowly()
        {
            if (Hitch.Playing) return; var ed = scnEditor.instance; if (!ed) { slow.Clear(); return; }   // 편집기를 떠났으면 장면 정리가 치운다(붙잡고 있으면 안 된다)
            if (ed.playMode) return;
            long end = System.Diagnostics.Stopwatch.GetTimestamp() + (long)(SlowMs * System.Diagnostics.Stopwatch.Frequency / 1000);
            while (slow.Count > 0)
            {
                for (int i = 0; i < 16 && slow.Count > 0; i++) { var m = slow.Pop(); if (m) { UnityEngine.Object.DestroyImmediate(m); SpriteMaterialsFreed++; } }
                if (System.Diagnostics.Stopwatch.GetTimestamp() > end) break;
            }
            if (slow.Count == 0) slow.TrimExcess();
        }
        // 편집기가 장식을 전부 지우고 다시 만들 때
        public static void ClearDecoPrefix(scrDecorationManager __instance, out List<KeyValuePair<scrVisualDecoration, Material>> __state) { __state = Enabled && SceneRelease ? TakeMaterials(__instance) : null; if (__state != null) TakeSprites(__instance); }
        public static void ClearDecoPostfix(scrDecorationManager __instance, List<KeyValuePair<scrVisualDecoration, Material>> __state)
        {
            HierFit.AfterClear(__instance);
            if (__state != null) { DropMaterials(__state); QueueSprites(); }
            try { if (GpuDecoPlayer.RuntimeInitialized) DecoBake.DecorationsCleared(__instance); } catch (Exception ex) { Lg.I("[누수] 지운 장식 기록 놓기 실패: " + ex.Message); }
            FlashSkip.AfterClear();
        }

        // 지워진 장식 관리자의 목록·사전 필드를 모두 비운다 (allDecorations, taggedDecorations 등)
        private static void ClearLists(scrDecorationManager mgr)
        {
            foreach (var fi in typeof(scrDecorationManager).GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                try
                {
                    var v = fi.GetValue(mgr);
                    if (v is System.Collections.IList l && !l.IsFixedSize && !l.IsReadOnly) l.Clear();
                    else if (v is System.Collections.IDictionary dd && !dd.IsReadOnly) dd.Clear();
                }
                catch { }
            }
        }
        internal static int StaleQuitRemoved;
        private static scrDecorationManager prevMgr;
        public static void EditorStartPostfix() { if (Enabled) prevMgr = scrDecorationManager.instance; }
        public static void EditorStartPrefix()
        {
            FloorMatReset.Forget();
            TileKeep.Forget(); TileSheet.Forget(); PrepLean.Forget();
            if (!Enabled) return;
            try
            {
                var f = typeof(Application).GetField("wantsToQuit", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                var d = f != null ? f.GetValue(null) as Func<bool> : null;
                if (d == null) return;
                int n = 0;
                foreach (var x in d.GetInvocationList())
                {
                    var ed = x.Target as scnEditor;
                    if ((object)ed != null && ed == null)   // 지워진 편집기 것만
                    {
                        Application.wantsToQuit -= (Func<bool>)x; n++;
                        try { var g = Traverse.Create(ed).Field("customLevel").GetValue() as scnGame; if ((object)g != null && g == null) g.levelData = null; } catch { }
                    }
                }
                // 지워진 옛 장식 관리자의 목록·사전 필드를 모두 비운다 (allDecorations, taggedDecorations 등)
                if ((object)prevMgr != null && prevMgr == null) ClearLists(prevMgr);
                prevMgr = null;
                if (n > 0) { StaleQuitRemoved += n; Lg.I("[누수] 지워진 편집기의 종료 확인 콜백 " + n + "개 뺌 (지난 맵 데이터를 놓아 줌)"); }
            }
            catch (Exception ex) { Lg.I("[누수] 종료 콜백 정리 실패: " + ex.Message); }
        }

        public static bool CfrPrefix(scrCamera __instance, object[] __args)
        {
            if (!Enabled || Compat.QLeakGuard) return true;
            try
            {
                bool enable = (bool)__args[0];
                var qm = quadMeshRef(__instance);
                var camRT = camRTRef(__instance);
                if (qm == null) return true;
                var mat = qm.material;
                var old = mat.mainTexture as RenderTexture;
                bool ownBuffer = old != null && !ReferenceEquals(old, camRT) && !Fsr.IsOwn(old) && !ScreenEffects.IsOwn(old);   // 후처리 출력 버퍼는 소유자가 관리
                if (enable && pendingField != null) return true;   // 새 게임: 원래 코드가 버퍼를 재사용한다
                if (enable)
                {
                    // 이전에 만든 버퍼가 끼워져 있으면 풀고 없앤 뒤 원래 코드가 새로 만들게 둔다
                    if (ownBuffer) { mat.mainTexture = camRT; old.Release(); UnityEngine.Object.Destroy(old); FpsBuffersFreed++; }
                    return true;
                }
                // 끄기: 원래 코드와 같은 값을 넣되, camRT 는 Release 하지 않고 따로 만든 버퍼는 없앤다
                customRef(__instance) = false;
                frameRateField.SetValue(__instance, __args[1]);
                if (pendingField != null) pendingField.SetValue(__instance, false);   // 새 게임 원래 코드와 같게
                if (ownBuffer) { old.Release(); UnityEngine.Object.Destroy(old); FpsBuffersFreed++; }
                else if (old != null) CamRTReleaseSkipped++;
                mat.mainTexture = camRT;
                return false;
            }
            catch (Exception ex) { Lg.I("[누수] 화면 버퍼 처리 실패, 원래대로: " + ex.Message); return true; }
        }

        // ── (개발자용) 누수 확인 ──
        private static float censusAt = -1f;
        private static string censusWhy = "";
        private static Dictionary<string, long> lastCount, lastBytes;
        private static Dictionary<string, int> lastNames;

        internal static void ScheduleCensus(string why, float delay)
        {
            if (!Edition.Dev) return;
            censusAt = Time.realtimeSinceStartup + delay; censusWhy = why;
        }
        internal static void Tick()
        {
            if (slow.Count > 0) FreeSlowly();
            if (censusAt < 0f || Time.realtimeSinceStartup < censusAt || Hitch.Playing) return;
            censusAt = -1f;
            Census(censusWhy);
        }

        internal static void CensusNow(string why) { Census(why); }
        private static void Census(string why)
        {
            try
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var count = new Dictionary<string, long>(); var bytes = new Dictionary<string, long>(); var names = new Dictionary<string, int>();
                Add<RenderTexture>("화면버퍼", count, bytes, names, true);
                Add<Texture2D>("이미지", count, bytes, names, true);
                Add<Material>("머티리얼", count, bytes, names, true);
                Add<Mesh>("메시", count, bytes, names, false);
                Add<AudioClip>("오디오", count, bytes, names, true);
                Add<Sprite>("스프라이트", count, bytes, names, false);
                var sb = new System.Text.StringBuilder("[누수 확인] " + why + ":");
                foreach (var k in count.Keys)
                {
                    long c = count[k], b = bytes[k];
                    string d = "";
                    if (lastCount != null && lastCount.ContainsKey(k)) d = string.Format(" ({0:+#;-#;0}개, {1:+#;-#;0}MB)", c - lastCount[k], (b - lastBytes[k]) / 1048576);
                    sb.AppendFormat(" {0} {1}개 {2}MB{3} |", k, c, b / 1048576, d);
                }
                // 이름별로 늘어난 것 상위 12개
                if (lastNames != null)
                {
                    var grew = new List<KeyValuePair<string, int>>();
                    foreach (var kv in names) { int before; lastNames.TryGetValue(kv.Key, out before); if (kv.Value - before >= 3) grew.Add(new KeyValuePair<string, int>(kv.Key, kv.Value - before)); }
                    grew.Sort((a, b) => b.Value.CompareTo(a.Value));
                    sb.Append(" 늘어난 이름:");
                    for (int i = 0; i < grew.Count && i < 12; i++) sb.AppendFormat(" {0} +{1},", grew[i].Key, grew[i].Value);
                }
                long mono = GC.GetTotalMemory(false) / 1048576, native = UnityEngine.Profiling.Profiler.GetTotalAllocatedMemoryLong() / 1048576;
                sb.AppendFormat(" 관리 힙 {0}MB, 엔진 메모리 {1}MB ({2}ms)", mono, native, sw.ElapsedMilliseconds);
                string ap = LoadFix.ApplySummary(); if (ap.Length > 0) sb.Append(" | " + ap);
                Lg.I(sb.ToString());
                lastCount = count; lastBytes = bytes; lastNames = names;
            }
            catch (Exception ex) { Lg.I("[누수 확인] 실패: " + ex.Message); }
        }

        private static void Add<T>(string label, Dictionary<string, long> count, Dictionary<string, long> bytes, Dictionary<string, int> names, bool byName) where T : UnityEngine.Object
        {
            long c = 0, b = 0;
            foreach (var o in Resources.FindObjectsOfTypeAll<T>())
            {
                if (o == null) continue;
                c++;
                b += UnityEngine.Profiling.Profiler.GetRuntimeMemorySizeLong(o);
                if (byName)
                {
                    string n = label + ":" + (string.IsNullOrEmpty(o.name) ? "(이름 없음)" : o.name);
                    int v; names.TryGetValue(n, out v); names[n] = v + 1;
                }
            }
            count[label] = c; bytes[label] = b;
        }

        internal static string Summary()
        {
            if (FpsBuffersFreed + CamRTReleaseSkipped == 0) return "";
            return string.Format(" | 누수 막기: 사용자 지정 FPS 버퍼 {0}개 없앰, 게임 화면 버퍼 불필요한 해제 {1}번 막음", FpsBuffersFreed, CamRTReleaseSkipped);
        }
    }
}
