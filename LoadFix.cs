using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    // 맵 열기·재생 시작 로딩 줄이기.
    //
    // 1) 이미지 파일 수정 시각 캐시 (기본 켜짐)
    //    TextureManager.GetOrAddSprite / AddTexture 는 부를 때마다 new FileInfo(경로).LastWriteTimeUtc 로 디스크에서 파일 시각을 읽어
    //    "파일이 바뀌었으면 다시 불러오기" 를 한다(IL 확인). 장식마다 불리므로 Arche 를 에디터에서 재생하면 5만 7천 번(0.87초).
    //    같은 프레임 안에서는 같은 파일의 시각을 한 번만 읽고 기억해 둔다. 프레임이 바뀌면 잊으므로, 파일을 고친 뒤 다시 재생하거나
    //    맵을 다시 열면 전처럼 바뀐 것을 알아챈다(한 번의 불러오기 도중에 파일이 바뀌는 경우만 다음 불러오기로 미뤄진다).
    // 2) (개발자용) 에디터 클릭용 충돌 상자 켜고 끄기(scrDecoration.SetCollider) 비용을 GameObject 켜기/끄기와 충돌 상자 켜기/끄기로 나눠 잰다.
    //    Arche 에서 재생 시작·편집 복귀 때마다 2.7초. 어느 쪽이 비싼지 보고 줄일 방법을 정한다.
    internal static class LoadFix
    {
        internal static bool CacheFileTimes = true;
        internal static long TimeHits, TimeMisses;
        private static readonly Dictionary<string, DateTime> times = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        private static int timesFrame = -1;
        private static int replaced;

        internal static void Install(Harmony h)
        {
            try
            {
                foreach (var name in new[] { "GetOrAddSprite", "AddTexture" })
                    foreach (var m in typeof(TextureManager).GetMethods(AccessTools.all))
                        if (m.Name == name && !m.IsAbstract) h.Hook(m, transpiler: new HarmonyMethod(typeof(LoadFix), nameof(TimeTranspiler)));
                Lg.I("[로딩] 이미지 파일 시각 캐시 설치 (바꾼 곳 " + replaced + ")");
                // 에디터 클릭용 충돌 상자를 끌 때 넣은 반대 순서로 (아래 ToggleReverse 설명)
                var tog = AccessTools.Method(typeof(scrDecorationManager), "ToggleClickableBoxColliderForLevelEditor");
                var sc = AccessTools.Method(typeof(scrDecoration), "SetCollider", new[] { typeof(bool) });
                if (tog != null && sc != null && tog.GetParameters().Length == 1)
                {
                    setCollider = AccessTools.MethodDelegate<Action<scrDecoration, bool>>(sc);   // 가상 호출 (scrObjectDecoration 도 원래대로)
                    h.Hook(tog, prefix: new HarmonyMethod(typeof(LoadFix), nameof(ToggleReverse)));
                    var clear = AccessTools.Method(typeof(scrDecorationManager), "ClearDecorations", Type.EmptyTypes);
                    if (clear != null) h.Hook(clear, prefix: new HarmonyMethod(typeof(LoadFix), nameof(BeforeClear)) { priority = Priority.First });
                    var leave = AccessTools.Method(typeof(scrLoader), "LoadScene", new[] { typeof(string) });
                    if (leave != null) h.Hook(leave, prefix: new HarmonyMethod(typeof(LoadFix), nameof(BeforeLeave)));
                }
                if (Edition.Dev)
                {
                    var apply = AccessTools.Method(typeof(Texture2D), "Apply", new[] { typeof(bool), typeof(bool) });
                    if (apply != null) h.Hook(apply, prefix: new HarmonyMethod(typeof(LoadFix), nameof(ApplyPrefix)), postfix: new HarmonyMethod(typeof(LoadFix), nameof(ApplyPostfix)));
                    foreach (var m in typeof(Texture2D).GetMethods())
                        if (m.Name == "Compress") h.Hook(m, prefix: new HarmonyMethod(typeof(LoadFix), nameof(ApplyPrefix)), postfix: new HarmonyMethod(typeof(LoadFix), nameof(CompressPostfix)));
                }
            }
            catch (Exception ex) { Lg.I("[로딩] 설치 실패: " + ex.Message); }
        }

        // newobj FileInfo(string) ; callvirt FileSystemInfo.get_LastWriteTimeUtc  ->  call LoadFix.WriteTime(string) ; nop
        public static IEnumerable<CodeInstruction> TimeTranspiler(IEnumerable<CodeInstruction> ins)
        {
            var ctor = AccessTools.Constructor(typeof(FileInfo), new[] { typeof(string) });
            var getter = AccessTools.PropertyGetter(typeof(FileSystemInfo), "LastWriteTimeUtc");
            var list = new List<CodeInstruction>(ins);
            for (int i = 0; i + 1 < list.Count; i++)
            {
                if (list[i].opcode == OpCodes.Newobj && ReferenceEquals(list[i].operand, ctor)
                    && (list[i + 1].opcode == OpCodes.Callvirt || list[i + 1].opcode == OpCodes.Call) && ReferenceEquals(list[i + 1].operand, getter)
                    )
                {
                    list[i].opcode = OpCodes.Call; list[i].operand = AccessTools.Method(typeof(LoadFix), nameof(WriteTime));
                    list[i + 1].opcode = OpCodes.Nop; list[i + 1].operand = null;
                    replaced++;
                }
            }
            return list;
        }

        public static DateTime WriteTime(string path) => WriteTimeCore(path, spriteLookup: false);
        public static DateTime WriteSpriteTime(string path) => WriteTimeCore(path, spriteLookup: true);

        private static DateTime WriteTimeCore(string path, bool spriteLookup)
        {
            WindowGhost.Tick();
            if (!CacheFileTimes || path == null) return new FileInfo(path).LastWriteTimeUtc;
            int f = Time.frameCount;
            if (f != timesFrame) { times.Clear(); timesFrame = f; }
            bool recent = spriteLookup && LoadWSetupFast.Use(LoadWSetupFast.Parts.FileTimes);
            if (recent && LoadWSetupFast.TryRecentWriteTime(path, f, out var t))
            {
                TimeHits++;
                return t;
            }
            if (times.TryGetValue(path, out t))
                TimeHits++;
            else
            {
                if (!PersistentBlobCache.TimeOf(path, out t)) t = new FileInfo(path).LastWriteTimeUtc;   // 없는 파일, 잘못된 경로도 원래와 같은 값·예외. 이번 열기에서 이미 물은 파일은 그 값
                times[path] = t;
                TimeMisses++;
            }
            if (recent) LoadWSetupFast.RememberWriteTime(path, f, t);
            return t;
        }

        // ── (개발자용) 충돌 상자 켜고 끄기 비용 ──
        private static readonly System.Reflection.FieldInfo colField = AccessTools.Field(typeof(scrDecoration), "editorCollider");
        internal static long ColCalls, ColActiveTicks, ColEnableTicks, ColActiveChanged, ColEnableChanged;
        // 에디터 클릭용 충돌 상자 끄기 (scrDecorationManager.ToggleClickableBoxColliderForLevelEditor)
        // 원래: 장식 목록 앞에서부터 SetCollider(값) (IL). 재생 시작 때 끄기가 Arche 에서 2.2~2.7초, 편집 복귀 때 켜기는 0.02초.
        // 오브젝트를 켜 둔 채 충돌 상자만 꺼도(enabled) 똑같이 2.4초가 들어서, 비용은 "물리에서 충돌 상자 빼기" 자체다. 켜기와 100배 차이가
        // 나는 것은 물리 엔진(Box2D)이 리지드바디 없는 충돌 상자를 한 고정 몸체의 목록에 넣고(맨 앞에 추가), 뺄 때 목록을 앞에서부터 찾기
        // 때문으로 보인다: 넣은 순서대로 빼면 매번 목록 끝까지 뒤진다(2만 8천 x 2만 8천). 끌 때만 목록을 뒤에서부터 돌면 매번 맨 앞에서
        // 찾는다. 부르는 함수와 값은 원래와 같고(가상 호출이라 scrObjectDecoration 도 자기 것), 순서만 거꾸로다. 켤 때는 원래대로 둔다.
        internal static bool ReverseToggle = true;
        private static Action<scrDecoration, bool> setCollider;
        internal static long ToggleTicks;
        public static bool ToggleReverse(bool __0)
        {
            if (!ReverseToggle || setCollider == null) return true;
            var mgr = scrDecorationManager.instance;
            var all = mgr == null ? null : allRef(mgr);
            if (all == null) return true;
            if (__0) return !(BoxLater.StopOnAll(all) || ToggleOn(all));
            BoxLater.PlayOff();
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
#if AUTOTEST
            long world = PhysMoves.World(all);
#endif
            bool moves = PhysMoves.Begin(all);
            try { for (int i = all.Count - 1; i >= 0; i--) { setCollider(all[i], false); if ((i & 255) == 0) WindowGhost.Tick(); } }   // 원래는 foreach (null 이면 원래도 예외)
            finally { if (moves) PhysMoves.End(); }
#if AUTOTEST
            Lg.I(string.Format("[로딩] (시험) 충돌 상자 {0}개 끄기 {1:F1}ms (이동 목록 {2}) {3}", all.Count, (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency, moves, world != 0 ? PhysMoves.Snapshot(all, world) : "모양 없음"));
#endif
            ToggleTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0; ColCalls += all.Count;
            return false;
        }

        // 장식을 모두 지우기 직전(편집기 안에서 맵 열기·되돌리기·장식 빼기)과 장면을 떠나기 직전에 충돌 상자를 넣은 반대 순서로 먼저 뺀다 (2026-12-28).
        // 물리 엔진(b2Body::DestroyFixture)은 한 줄로 이어진 목록을 가장 나중 것부터 훑어 찾는데, 게임은 가장 오래된 장식부터 지워서 매번 끝까지 간다:
        // Arche(장식 28,835개) 장면 치우기 2.9초 중 2.25초. 곧 지워질 것들이라 끄는 것 말고 남는 차이는 없다.
        internal static bool LeaveReverse = true; internal static long Leaves; internal static double LeaveMs;
        public static void BeforeClear(scrDecorationManager __instance) { Detach(__instance); }
        public static void BeforeLeave() { if (ADOBase.isLevelEditor) Detach(scrDecorationManager.instance); }
        private static void Detach(scrDecorationManager mgr)
        {
            BoxLater.Forget(); if (!LeaveReverse || !ReverseToggle || setCollider == null || !mgr) return;
            var all = allRef(mgr); if (all == null || all.Count < 1000) return;
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp(); bool moves = false;
            try
            {
                moves = PhysMoves.Begin(all);
                for (int i = all.Count - 1; i >= 0; i--) { var d = all[i]; if (d) setCollider(d, false); if ((i & 255) == 0) WindowGhost.Tick(); }
            }
            catch (Exception ex) { LeaveReverse = false; Lg.I("[로딩] 지우기 전 충돌 상자 빼기 실패 - 끔: " + ex.Message); }
            finally { if (moves) PhysMoves.End(); }
            Leaves++; LeaveMs = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
#if AUTOTEST
            Lg.I(string.Format("[로딩] (시험) 지우기 전 충돌 상자 {0}개 빼기 {1:F1}ms", all.Count, LeaveMs));
#endif
        }

        // 편집으로 나갈 때의 켜기 (2026-12-20). 물체 장식(scrObjectDecoration)의 SetCollider(true)는 충돌 상자 둘을 껐다가 쓰는 쪽만 다시 켠다.
        // 그런데 바로 앞의 장식 다시 설정(Setup)이 이미 켜 두었으므로, 켜진 것을 빼고(물리 엔진이 타일까지 든 목록을 앞에서부터 찾는다) 다시 넣는
        // 일만 한다: Lost(타일 1만 5천, 물체 장식 3,173) 나가기 1.3초 중 0.15초. 이미 끝 상태이면 건너뛴다.
        internal static bool SkipOnToggle = true;
        internal static long OnToggleSkipped, OnToggleRan;
        private static AccessTools.FieldRef<scrDecoration, BoxCollider2D> boxRef;
        private static AccessTools.FieldRef<scrObjectDecoration, PolygonCollider2D> polyRef;
        private static AccessTools.FieldRef<scrObjectDecoration, Collider2D> activeColRef;
        private static bool onToggleTried;
        private static void BoxRefs()
        {
            if (!onToggleTried)
            {
                onToggleTried = true;
                try
                {
                    boxRef = AccessTools.FieldRefAccess<scrDecoration, BoxCollider2D>("editorCollider");
                    polyRef = AccessTools.FieldRefAccess<scrObjectDecoration, PolygonCollider2D>("polygonCollider");
                    activeColRef = AccessTools.FieldRefAccess<scrObjectDecoration, Collider2D>("activeEditorCollider");
                }
                catch (Exception ex) { activeColRef = null; Lg.I("[로딩] 충돌 상자 켜기 줄이기 안 씀: " + ex.Message); }
            }
        }
        private static bool ToggleOn(List<scrDecoration> all)
        {
            if (!SkipOnToggle) return false;
            BoxRefs();
            if (activeColRef == null) return false;
            for (int i = 0; i < all.Count; i++) BoxOn(all[i]);   // 원래는 foreach
            return true;
        }
        internal static List<scrDecoration> Decorations() { var m = scrDecorationManager.instance; return m == null ? null : allRef(m); }
        internal static void BoxOn(scrDecoration d)
        {
            if (!onToggleTried) BoxRefs();
            if (activeColRef != null && d is scrObjectDecoration o)
            {
                var box = boxRef(o); var poly = polyRef(o); var act = activeColRef(o);
                if (box != null && poly != null && act != null && box.gameObject.activeSelf && act.enabled
                    && (ReferenceEquals(act, box) ? !poly.enabled : ReferenceEquals(act, poly) && !box.enabled)) { OnToggleSkipped++; return; }
            }
            setCollider(d, true); OnToggleRan++;
        }
#if AUTOTEST
        internal static string BoxCount()
        {
            var all = Decorations(); if (all == null) return "-"; int on = 0, half = 0;
            foreach (var d in all) { var b = colField.GetValue(d) as Behaviour; if (!b) continue; bool e = b.enabled; if (d is scrObjectDecoration o && activeColRef != null) { var a = activeColRef(o); e = a && a.enabled; } bool g = b.gameObject.activeSelf; if (e && g) on++; else if (e || g) half++; }
            return on + "/" + all.Count + (half > 0 ? " 반만 " + half : "");
        }
        // 편집기 클릭이 쓰는 물리 검사(scnEditor.ObjectsAtMouse 와 같은 레이)의 결과가 원래 방식(껐다 켜기)과 같은지: 물체 장식 자리마다
        // 지금 클릭 순서를 찍어 앞서 찍은 것들과 비교한다 (나가기를 되풀이했을 때 원래 방식이 늘 같은 순서를 주는지). 값: 맞은 것 집합/정렬 뒤 순서/맨 위
        private static readonly List<KeyValuePair<string, string[][]>> clickShots = new List<KeyValuePair<string, string[][]>>();
        internal static string ClickShot(string name)
        {
            var all = allRef(scrDecorationManager.instance);
            int mask = LayerMask.GetMask("Foreground");
            Func<GameObject, int> key = g => { var r = g.GetComponentInParent<Renderer>(); if (r != null) return r.sortingOrder; var c = g.GetComponentInParent<Canvas>(); return c != null ? c.sortingOrder : g.layer; };
            Physics2D.SyncTransforms();
            var shot = new List<string[]>(); int ties = 0, step = Math.Max(1, all.Count / 3000), at = 0;
            foreach (var d in all)
            {
                if (d == null || !(d is scrObjectDecoration) && at++ % step != 0) continue;
                var hits = Physics2D.RaycastAll(d.transform.position, Vector2.zero, 0f, mask);
                var go = new GameObject[hits.Length]; for (int k = 0; k < go.Length; k++) go[k] = hits[k].collider.gameObject;
                Array.Sort(go, (x, y) => key(y).CompareTo(key(x)));   // scnEditor.ObjectsAtMouse 와 같은 정렬
                if (go.Length > 1 && key(go[0]) == key(go[1])) ties++;
                var ids = Array.ConvertAll(go, g => g.GetInstanceID().ToString());
                var set = (string[])ids.Clone(); Array.Sort(set);
                shot.Add(new[] { string.Join(",", set), string.Join(",", ids), ids.Length > 0 ? ids[0] : "" });
            }
            var now = shot.ToArray(); var sb = new System.Text.StringBuilder(name + ": 점 " + now.Length + ", 맨 위가 같은 깊이로 겹친 곳 " + ties + " |");
            foreach (var old in clickShots)
            {
                int a0 = 0, a1 = 0, a2 = 0;
                for (int i = 0; i < now.Length && i < old.Value.Length; i++) { if (now[i][0] != old.Value[i][0]) a0++; if (now[i][1] != old.Value[i][1]) a1++; if (now[i][2] != old.Value[i][2]) a2++; }
                sb.Append(" ").Append(old.Key).Append("=").Append(a0).Append("/").Append(a1).Append("/").Append(a2);
            }
            clickShots.Add(new KeyValuePair<string, string[][]>(name, now));
            return sb.Append(" | 건너뜀 " + OnToggleSkipped + " 실행 " + OnToggleRan).ToString();
        }
#endif

        // (개발자용) 이미지 올리기(Texture2D.Apply) 비용: 크기와 시간
        [ThreadStatic] private static long applyT0;
        internal static long ApplyN, ApplyTicks, ApplyBytes; internal static string ApplySlow = ""; private static double applySlowMs;
        public static void ApplyPrefix() { applyT0 = System.Diagnostics.Stopwatch.GetTimestamp(); }
        public static void ApplyPostfix(Texture2D __instance)
        {
            long dt = System.Diagnostics.Stopwatch.GetTimestamp() - applyT0;
            ApplyN++; ApplyTicks += dt;
            long bytes = 0; try { bytes = (long)__instance.width * __instance.height * 4; } catch { }
            ApplyBytes += bytes;
            double ms = dt * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            if (ms > applySlowMs) { applySlowMs = ms; ApplySlow = string.Format("{0}x{1} {2} {3:F0}ms", __instance.width, __instance.height, __instance.format, ms); }
            string k = __instance.format.ToString(); double v; applyByFormat.TryGetValue(k, out v); applyByFormat[k] = v + ms;
            int c; applyCountByFormat.TryGetValue(k, out c); applyCountByFormat[k] = c + 1;
        }
        private static readonly Dictionary<string, double> applyByFormat = new Dictionary<string, double>();
        private static readonly Dictionary<string, int> applyCountByFormat = new Dictionary<string, int>();
        internal static long CompressN; internal static double CompressMs;
        public static void CompressPostfix() { CompressN++; CompressMs += (System.Diagnostics.Stopwatch.GetTimestamp() - applyT0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency; }
        internal static string ApplySummary()
        {
            if (ApplyN == 0) return "";
            double ms = ApplyTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            string s = string.Format("이미지 올리기 {0}장 {1}MB {2:F0}ms ({3:F0}MB/s), 가장 느린 것 {4}", ApplyN, ApplyBytes / 1048576, ms, ms > 0 ? ApplyBytes / 1048576.0 / (ms / 1000.0) : 0, ApplySlow);
            s += " | 형식별:"; foreach (var kv in applyByFormat) s += string.Format(" {0} {1}장 {2:F0}ms", kv.Key, applyCountByFormat[kv.Key], kv.Value);
            if (CompressN > 0) s += string.Format(" | 압축(Compress) {0}번 {1:F0}ms", CompressN, CompressMs);
            ApplyN = ApplyTicks = ApplyBytes = 0; ApplySlow = ""; applySlowMs = 0; applyByFormat.Clear(); applyCountByFormat.Clear(); CompressN = 0; CompressMs = 0;
            return s;
        }

        // ── 3) 에디터 재생 시작 때 장식 다시 설정 한 번 줄이기 ──
        // scnEditor.Play 는 scnGame.ReloadAssets 안에서 장식 전체를 한 번 다시 설정(ResetDecorations)하고, 곧이어 scnGame.Play 의
        // FinishCustomLevelLoading 에서 또 한 번 한다(Arche: 1.8초 + 1.9초). 첫 번째는 "쓰는 이미지 표시"(MarkAllUnused -> 설정 중
        // GetOrAddSprite -> Unload 로 안 쓰는 이미지 내리기)와 태그 목록 다시 만들기를 겸하는데, 그 사이에 태그 목록을 읽는 곳은
        // 필터 효과 준비(ffxSetFilterAdvancedPlus.Setup) 정도다. 지난 다시 설정 뒤로 장식 데이터(목록, 순서, 각 장식 이벤트의 모든 값)가
        // 하나도 바뀌지 않았으면 태그 목록도 그때와 똑같으므로, 첫 번째 다시 설정과 짝인 표시/내리기를 건너뛴다(안 쓰는 이미지는 다음
        // 맵 열기 때 내려간다). 조금이라도 바뀌었으면 원래대로 한다.
        // 개발자용: 건너뛴 재생과 안 건너뛴 재생을 번갈아 하고, 재생 준비가 끝난 순간 모든 장식의 상태를 비교한다.
        // 검증(2026-09-26, Arche): 건너뛰지 않은 재생끼리도 안 보이는 장식 73개의 실제 위치가 매번 달랐고(원래 흔들림), 건너뛴 재생과의 차이도
        // 똑같은 73개(실제 위치)뿐이었다. 태그 목록, 그림, 색, 보임, 히트박스는 모두 같았다. 건너뛰기가 만든 차이는 0.
        internal static bool SkipDoubleReset = true;
        internal static long ResetsSkipped, ResetsKept;
        private static bool inEditorPlay, inReload, skipping, haveFp, lastPlaySkipped;
        private static long lastFp;
        private static long devVerifiedFp = long.MinValue;
        private static readonly AccessTools.FieldRef<scrDecorationManager, List<scrDecoration>> allRef = AccessTools.FieldRefAccess<scrDecorationManager, List<scrDecoration>>("allDecorations");
        private static readonly System.Reflection.FieldInfo dataField = AccessTools.Field(TypeNames.Find("ADOFAI.LevelEvent") ?? TypeNames.Find("LevelEvent"), "data");

        internal static void InstallDoubleReset(Harmony h)
        {
            try
            {
                var play = AccessTools.Method(typeof(scnEditor), "Play");
                var reload = AccessTools.Method(typeof(scnGame), "ReloadAssets");
                var reset = AccessTools.Method(typeof(scrDecorationManager), "ResetDecorations");
                var mark = AccessTools.Method(typeof(TextureManager), "MarkAllUnused");
                var unload = AccessTools.Method(typeof(TextureManager), "Unload");
                if (play == null || reload == null || reset == null || mark == null || unload == null || dataField == null) { Lg.I("[로딩] 장식 다시 설정 줄이기: 게임 코드 모양이 달라 끔"); return; }
                h.Hook(play, prefix: new HarmonyMethod(typeof(LoadFix), nameof(PlayPrefix)), postfix: new HarmonyMethod(typeof(LoadFix), nameof(PlayPostfix)), finalizer: new HarmonyMethod(typeof(LoadFix), nameof(PlayFinalizer)));
                h.Hook(reload, prefix: new HarmonyMethod(typeof(LoadFix), nameof(ReloadPrefix)), finalizer: new HarmonyMethod(typeof(LoadFix), nameof(ReloadFinalizer)));
                h.Hook(reset, prefix: new HarmonyMethod(typeof(LoadFix), nameof(ResetPrefix)) { priority = Priority.First }, postfix: new HarmonyMethod(typeof(LoadFix), nameof(ResetPostfix)));
                h.Hook(mark, prefix: new HarmonyMethod(typeof(LoadFix), nameof(SkipIfSkipping)));
                h.Hook(unload, prefix: new HarmonyMethod(typeof(LoadFix), nameof(SkipIfSkipping)));
                var create = AccessTools.Method(typeof(scnGame), "UpdateDecorationObjects", new[] { typeof(bool) });
                if (create != null) h.Hook(create, postfix: new HarmonyMethod(typeof(LoadFix), nameof(CreatedPostfix)));
                Lg.I("[로딩] 에디터 재생 시작 때 장식 다시 설정 줄이기 설치" + (create != null ? " (맵 연 뒤 첫 재생 포함)" : ""));
            }
            catch (Exception ex) { Lg.I("[로딩] 장식 다시 설정 줄이기 설치 실패: " + ex.Message); }
        }

        // 12-18: 장식 클릭용 충돌 상자를 타일 다시 만들기 전에 먼저 끄면, 타일이 많은 맵에서 타일 충돌 상자를 다시 넣을 때 장식 충돌 상자와 얽히는 비용이 준다.
        // 원래의 끄기(scnEditor.Play 끝)도 그대로 불려 마지막 상태는 같다. 그 사이 게임 코드에서 이 충돌 상자를 읽는 곳은 없다(크기 쓰기만).
        // 타일이 하나뿐이면 Play 가 바로 돌아가므로 하지 않고, Play 가 예외로 끝나면 다시 켠다.
        internal static bool EarlyToggle = true; private static bool earlyToggled;
        internal static double EarlyMs;
        public static void PlayPrefix(scnEditor __instance)
        {
            inEditorPlay = true; earlyToggled = false; EarlyMs = 0; if (ReverseToggle && setCollider != null) BoxLater.PlayBegin();
            if (!EarlyToggle || !ReverseToggle || setCollider == null) return;
            try
            {
                var mgr = scrDecorationManager.instance;
                if (mgr == null || __instance == null || __instance.floors == null || __instance.floors.Count <= 1) return;
                // 실측(2쌍 x 재생 5번): 타일이 많은 Lost(타일 15,001 / 장식 3,173) 재생 1.91 -> 1.74초, HELLO 같음. 장식이 많은 Arche(4,139 / 28,835)는
                // 오히려 +0.06~0.3초(먼저 끄는 쪽이 느림), DD(5,318 / 6,314) 이득 없음 -> 타일이 장식의 두 배를 넘을 때만.
                var decos = allRef(mgr);
                if (decos == null || __instance.floors.Count <= decos.Count * 2) return;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                earlyToggled = true;
                ToggleReverse(false); BoxLater.PlayBegin();
                EarlyMs = sw.Elapsed.TotalMilliseconds;
            }
            catch (Exception ex) { EarlyToggle = false; Lg.I("[로딩] 충돌 상자 먼저 끄기 실패 - 끔: " + ex.Message); }
        }
        public static void PlayPostfix() { if (Edition.Dev) VerifyAfterPlay(); try { TileCull.PlayReady(); if (TileCull.Early && !Hitch.Playing && scnEditor.instance != null && scnEditor.instance.playMode) ShaderWarm.MaybeRun(); } catch (Exception ex) { Lg.I("[로딩] 재생 준비 끝 처리 실패: " + ex.Message); } }
        public static Exception PlayFinalizer(Exception __exception)
        {
            inEditorPlay = false; inReload = false; skipping = false;
            if (__exception != null && earlyToggled)
                try { scrDecorationManager.instance.ToggleClickableBoxColliderForLevelEditor(true); } catch { }
            earlyToggled = false; BoxLater.PlayEnd();
            return __exception;
        }
        public static void ReloadPrefix()
        {
            inReload = true; skipping = false;
            if (!inEditorPlay || !SkipDoubleReset || !haveFp) return;
            try
            {
                bool same = FingerprintMemo() == lastFp;
                // 맵 연 뒤(장식을 새로 만든 뒤) 첫 재생은 개발자용도 늘 건너뛴다 - 맵 열 때 따로 검증했다(CreatedPostfix)
                // 개발자용은 같은 장식 데이터마다 한 번만 안 건너뛰고 비교한다(VerifyAfterPlay). 2026-09-27 자동 시험: 안 건너뛴 Play 는 약 6초 멈춰
                // 첫 판 FPS 느린 상태가 27번 중 5번 생겼고, 건너뛴 Play(4.6~5.4초)는 한 번도 새로 생기지 않았다 - 번갈아 하던 비교가 개발자용을 더 느리게 했다.
                skipping = same && (fpFromOpen || !Edition.Dev || devVerifiedFp == lastFp);
                if (Edition.Dev && same && !skipping) devVerifiedFp = lastFp;
                if (skipping && fpFromOpen) { OpenSkips++; Lg.I("[로딩] 장식을 새로 만든 뒤 첫 재생: 장식 다시 설정 한 번 건너뜀"); }
                if (!same) Lg.I("[로딩] 장식이 바뀌어 장식 다시 설정을 원래대로 두 번 함");
            }
            catch (Exception ex) { skipping = false; Lg.I("[로딩] 장식 지문 실패, 원래대로: " + ex.Message); }
            lastPlaySkipped = skipping;
        }
        public static Exception ReloadFinalizer(Exception __exception) { inReload = false; skipping = false; return __exception; }
        public static bool SkipIfSkipping() { return !(inReload && skipping); }
        public static bool ResetPrefix()
        {
            if (inReload && skipping) { ResetsSkipped++; return false; }
            if (inReload) ResetsKept++;
            return true;
        }
        public static void ResetPostfix()
        {
            // 에디터에서만 지문을 남긴다 (재생 준비 끝의 다시 설정이 마지막)
            // 같은 프레임에 이미 잰 지문(재생 시작의 ReloadAssets 앞, 편집으로 나가기의 ExitFix)이 있으면 그것을 쓴다. 다시 설정은 장식 데이터를 바꾸지 않는다.
            // Arche 에디터 Play 는 한 프레임에 지문을 세 번 쟀다(ReloadAssets 앞, 건너뛴 다시 설정 뒤, 재생 준비 끝 다시 설정 뒤, 한 번 약 0.1초).
            try { if (SkipDoubleReset && (ADOBase.isLevelEditor || ExitFix.GameRestartReset)) { lastFp = ReuseFingerprint(); haveFp = true; fpFromOpen = false; } }
            catch { haveFp = false; }
        }

        // (ExitFix) 장식 데이터(목록, 순서, 이벤트 값 전부)가 마지막 장식 다시 설정 때와 같은가. 잰 지문은 이 다시 설정 끝(ResetPostfix)에서 다시 쓴다.
        internal static bool SameDecorationData()
        {
            if (!haveFp || !SkipDoubleReset) return false;
            return ReuseFingerprint() == lastFp;   // 재생 시작은 같은 프레임 ReloadAssets 앞에서 이미 쟀다
        }

        // 이번 프레임에 잰 지문 기억: 같은 장식 목록 객체, 같은 개수, 처음·끝 장식이 같은 객체일 때만 다시 쓴다(장식을 새로 만들면 객체가 바뀐다)
        private static long memoFp; private static int memoFrame = -1, memoCount; private static List<scrDecoration> memoList; private static scrDecoration memoFirst, memoLast;
        private static long FingerprintMemo()
        {
#if AUTOTEST
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp(), h0 = FpHits, m0 = FpMisses;
#endif
            long fp = Fingerprint();
#if AUTOTEST
            Lg.I(string.Format("[로딩] (시험) 장식 지문 {0:F1}ms {1:X} (기억 {2}, 다시 씀 {3}, 새로 {4}, 다름 {5})", (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency, fp, FpCache, FpHits - h0, FpMisses - m0, FpDiff));
#endif
            var all = AllDecorations();
            memoFp = fp; memoFrame = Time.frameCount; memoList = all; memoCount = all == null ? -1 : all.Count;
            memoFirst = all != null && all.Count > 0 ? all[0] : null; memoLast = all != null && all.Count > 0 ? all[all.Count - 1] : null;
            return fp;
        }
        private static long ReuseFingerprint()
        {
            var all = AllDecorations();
            if (memoFrame == Time.frameCount && all != null && ReferenceEquals(all, memoList) && all.Count == memoCount
                && (all.Count == 0 || (ReferenceEquals(all[0], memoFirst) && ReferenceEquals(all[all.Count - 1], memoLast)))) { FpReused++; return memoFp; }
            return FingerprintMemo();
        }
        internal static long FpReused;

        // ── 3-2) 맵 연 뒤 첫 재생 ──
        // 위 건너뛰기는 "지난 다시 설정 뒤로 장식 데이터가 그대로" 일 때만 했다. 맵을 막 열었을 때는 다시 설정이 한 번도 없어서 첫 재생은
        // 늘 두 번 했다(Arche 에디터 Play 5.5초 중 1.35초). 그런데 맵 열기(scnGame.UpdateDecorationObjects)는 장식을 전부 지우고 새로 만들며
        // 장식마다 같은 Setup 을 부른다 - 다시 설정(ResetDecorations = 태그 목록 비우고 모든 장식 Setup)을 막 한 것과 같은 상태다.
        // 두 다시 설정 사이(효과 붙이기, ApplyEventsToFloors)가 장식에서 읽는 것은 태그 목록(taggedDecorations)과 히트박스 이벤트 태그 목록
        // (hitboxEventTagDecorations)뿐이고(효과 Decode 는 태그 이름만 적어 두고, 장식 찾기는 재생 중에 한다 - 디컴파일로 확인), 장식마다의
        // 상태는 두 번째 다시 설정이 어차피 처음부터 다시 정한다. 그래서 장식을 새로 만든 직후에도 지문을 남겨, 데이터가 그대로면 첫 재생의
        // 첫 번째 다시 설정을 건너뛴다.
        // 개발자용 검증(맵마다 한 번, 맵 열 때): 새로 만든 직후 상태를 찍고, 다시 설정을 한 번 해 다시 찍어 비교한다. 태그·히트박스 목록
        // (장식 순서까지)이 다르면 이번 실행 동안 이 건너뛰기를 끈다.
        private static bool fpFromOpen, openSkipOff;
        internal static bool DevVerifyOpen = true;   // (개발자용) 다른 검증을 할 때 끌 수 있게
        internal static long OpenSkips;
        private static readonly HashSet<string> verifiedOpen = new HashSet<string>();
        public static void CreatedPostfix(scnGame __instance, bool reloadDecorations, bool __runOriginal)
        {
            if (!SkipDoubleReset || !reloadDecorations || inEditorPlay || openSkipOff) return;
            try
            {
                if (!ADOBase.isLevelEditor) return;
                var mgr = scrDecorationManager.instance;
                var all = mgr == null ? null : allRef(mgr);
                if (all == null) return;
                if (Edition.Dev && DevVerifyOpen && all.Count > 0 && verifiedOpen.Add(ADOBase.levelPath ?? "")) VerifyOpen(mgr, all);
                if (openSkipOff) return;
                lastFp = Fingerprint(); haveFp = true; fpFromOpen = true;
                if (__runOriginal) LoadAAPlay.MarkCreated(__instance);
            }
            catch (Exception ex) { fpFromOpen = false; Lg.I("[로딩] 맵 연 뒤 장식 지문 실패: " + ex.Message); }
        }

        // 편집에서 장식을 다시 만들지 않고 되돌린 뒤(DecoStay.cs): 새로 만든 직후와 같은 상태다
        internal static void StayFingerprint()
        {
            haveFp = false; if (!SkipDoubleReset || openSkipOff) return;
            lastFp = Fingerprint(); haveFp = true; fpFromOpen = true;
        }

        // 판정: (1) 두 다시 설정 사이에 쓰이는 태그·히트박스 목록이 새로 만든 직후와 다시 설정한 뒤 같은가,
        // (2) 다시 설정의 결과가 그 앞 상태(새로 만든 직후 / 다시 설정한 뒤)와 상관없이 같은가 = 다시 설정 1번 뒤 대 2번 뒤.
        // 건너뛰면 재생 준비 끝의 다시 설정은 "새로 만든 직후" 위에서, 안 건너뛰면 "다시 설정한 뒤" 위에서 돈다. (2)가 같으면 결과가 같다.
        // 참고로 새로 만든 직후 대 다시 설정 1번 뒤도 적는다(이 모드의 "안 보이는 장식 위치 반영 미루기" 때문에 안 보이는 장식의 실제 위치는
        // 다를 수 있다 - 보이게 될 때 반영).
        private static void VerifyOpen(scrDecorationManager mgr, List<scrDecoration> all)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var s0 = OpenSnapshot(all); long t0 = TagDetail(mgr), h0 = HitboxTagDetail(mgr);
            mgr.ResetDecorations();
            var s1 = OpenSnapshot(all); long t1 = TagDetail(mgr), h1 = HitboxTagDetail(mgr);
            mgr.ResetDecorations();
            var s2 = OpenSnapshot(all); long t2 = TagDetail(mgr), h2 = HitboxTagDetail(mgr);
            string d01, d12;
            int diff01 = CompareOpen(all, s0, s1, out d01);
            int diff12 = CompareOpen(all, s1, s2, out d12);
            bool ok = t0 == t1 && h0 == h1 && t1 == t2 && h1 == h2 && diff12 == 0;
            if (!ok) openSkipOff = true;
            Lg.I(string.Format("[로딩 검증] 맵 연 뒤 첫 재생 건너뛰기: 다시 설정 1번 뒤 대 2번 뒤 장식 {0}개 중 다른 것 {1}개{2} | 태그 목록 {3}, 히트박스 태그 목록 {4} -> {5} ({6}ms)",
                all.Count, diff12, d12, t0 == t1 && t1 == t2 ? "같음" : "다름", h0 == h1 && h1 == h2 ? "같음" : "다름", ok ? "통과" : "실패, 이번 실행 동안 끔", sw.ElapsedMilliseconds));
            Lg.I(string.Format("[로딩 검증]   (참고) 새로 만든 직후 대 다시 설정 1번 뒤: 다른 것 {0}개{1}", diff01, d01));
        }

        // Snapshot 7부분 + 8번째(기타): 켜짐, hitOnce, 태그 집합, 히트박스 이벤트 태그, 렌더러마다 켜짐·정렬·재질
        private const int OpenParts = Parts + 1;
        private static long[] OpenSnapshot(List<scrDecoration> all)
        {
            var basic = Snapshot(all);
            var snap = new long[all.Count * OpenParts];
            for (int i = 0; i < all.Count; i++)
            {
                Array.Copy(basic, i * Parts, snap, i * OpenParts, Parts);
                var d = all[i];
                if ((object)d == null) continue;
                unchecked
                {
                    long e = d.gameObject.activeSelf ? 1 : 2;
                    e = e * 31 + (d.hitOnce ? 1 : 0);
                    if (d.tags != null) { long th = 0; foreach (var t in d.tags) th += t == null ? 0 : t.GetHashCode(); e = e * 31 + th; }
                    if (d.hitboxEventTags != null) foreach (var t in d.hitboxEventTags) e = e * 31 + (t == null ? 0 : t.GetHashCode());
                    foreach (var r in d.GetComponentsInChildren<Renderer>(true))
                    {
                        e = e * 31 + (r.enabled ? 1 : 0);
                        e = e * 31 + r.sortingOrder; e = e * 31 + r.sortingLayerID;
                        var m = r.sharedMaterial; e = e * 31 + (m == null ? 0 : m.GetInstanceID());
                    }
                    snap[i * OpenParts + Parts] = e;
                }
            }
            return snap;
        }
        private static int CompareOpen(List<scrDecoration> all, long[] a, long[] b, out string detail)
        {
            int diff = 0, hidden = 0; var byPart = new int[OpenParts]; var sb = new System.Text.StringBuilder();
            for (int i = 0; i < all.Count; i++)
            {
                bool any = false;
                for (int p = 0; p < OpenParts; p++) if (a[i * OpenParts + p] != b[i * OpenParts + p]) { byPart[p]++; any = true; }
                if (!any) continue;
                diff++;
                try { if ((object)all[i] != null && !all[i].GetVisible()) hidden++; } catch { }
                if (diff <= 6)
                {
                    var d = all[i]; string tag = "";
                    try { var ev = d.sourceLevelEvent; if (ev != null) tag = Convert.ToString(ev["tag"]); } catch { }
                    sb.AppendFormat(" [#{0} {1} 태그 '{2}':", i, d.GetType().Name, tag);
                    for (int p = 0; p < OpenParts; p++) if (a[i * OpenParts + p] != b[i * OpenParts + p]) sb.Append(" " + (p < Parts ? PartName[p] : "기타"));
                    sb.Append("]");
                }
            }
            var parts = new List<string>(); for (int p = 0; p < OpenParts; p++) if (byPart[p] > 0) parts.Add((p < Parts ? PartName[p] : "기타") + " " + byPart[p]);
            detail = (parts.Count > 0 ? " (" + string.Join(", ", parts.ToArray()) + ", 그중 안 보이는 장식 " + hidden + ")" : "") + sb.ToString();
            return diff;
        }
        // 태그 -> 장식 목록: 키 순서와 상관없이, 목록 안은 순서대로 (장식 객체 자체로)
        private static long TagDetail(scrDecorationManager mgr) { return ListDictHash(mgr.taggedDecorations); }
        private static long HitboxTagDetail(scrDecorationManager mgr)
        {
            long h = ListDictHash(mgr.hitboxEventTagDecorations);
            unchecked { if (mgr.hitboxEventTags != null) foreach (var t in mgr.hitboxEventTags) h += (t == null ? 0 : t.GetHashCode()) * 1000003L; }
            return h;
        }
        private static long ListDictHash(Dictionary<string, List<scrDecoration>> d)
        {
            if (d == null) return -1;
            long h = d.Count;
            unchecked
            {
                foreach (var kv in d)
                {
                    long e = kv.Key == null ? 0 : kv.Key.GetHashCode();
                    if (kv.Value != null) foreach (var x in kv.Value) e = e * 1099511628211L + System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(x);
                    h += e * 31 + (kv.Value == null ? -1 : kv.Value.Count);
                }
            }
            return h;
        }

        // 장식 목록(순서, 객체), 각 장식의 이벤트 객체와 그 모든 값
        // 값 사전이 같은 객체이고 바뀐 횟수(Dictionary._version: 넣기·덮어쓰기·지우기·비우기마다 오른다)도 그대로면 그 이벤트의 지난 지문을 그대로 쓴다 (2026-12-20).
        // Arche 는 재생할 때와 나갈 때 2만 8천 개 x 값 30개를 매번 다시 재어 109ms 씩 썼다. 안쪽이 따로 바뀔 수 있는 값(목록 등)이 든 이벤트는 기억하지 않는다.
        internal static bool FpCache = true; internal static long FpHits, FpMisses, FpDiff;
#if AUTOTEST
        internal static bool FpVerify;
#endif
        private static Dictionary<string, object>[] fpDict = new Dictionary<string, object>[0]; private static int[] fpVer = new int[0]; private static long[] fpHash = new long[0];
        private static AccessTools.FieldRef<ADOFAI.LevelEvent, Dictionary<string, object>> dataRef; private static AccessTools.FieldRef<Dictionary<string, object>, int> verRef; private static bool fpTried;
        internal static void ForgetFingerprints() { fpDict = new Dictionary<string, object>[0]; fpVer = new int[0]; fpHash = new long[0]; }
        private static bool FpReady(int count)
        {
            if (!fpTried)
            {
                fpTried = true;
                try { dataRef = AccessTools.FieldRefAccess<ADOFAI.LevelEvent, Dictionary<string, object>>("data"); verRef = AccessTools.FieldRefAccess<Dictionary<string, object>, int>("_version"); if (!VersionMoves()) throw new InvalidOperationException("사전의 바뀐 횟수가 예상과 다름"); }
                catch (Exception ex) { dataRef = null; verRef = null; Lg.I("[로딩] 장식 지문 기억 안 씀: " + ex.Message); }
            }
            if (!FpCache || dataRef == null || verRef == null) return false;
            if (fpDict.Length < count) { Array.Resize(ref fpDict, count); Array.Resize(ref fpVer, count); Array.Resize(ref fpHash, count); }
            return true;
        }
        // 이 실행 환경의 사전이 넣기·덮어쓰기(같은 값이어도)·지우기·비우기마다 횟수를 올리는지 한 번 본다. 하나라도 아니면 기억하지 않는다
        private static bool VersionMoves()
        {
            var d = new Dictionary<string, object> { { "a", 1 } }; int v = verRef(d);
            d["a"] = 2; if (verRef(d) == v) return false; v = verRef(d);
            d["b"] = 3; if (verRef(d) == v) return false; v = verRef(d);
            d.Remove("b"); if (verRef(d) == v) return false; v = verRef(d);
            d.Clear(); return verRef(d) != v;
        }
        // 게임 화면: 맵이 열린 뒤 키를 기다리는 프레임에 위 지문 기억(fpDict/fpVer/fpHash)을 같은 EventHash 로 미리 채운다 (2026-12-22).
        // 맵 열기는 다른 해시(DecorationFingerprint)를 써서 첫 다시 하기가 늘 전부 새로 쟀다(Arche 2만 8,835개 약 100ms, 두 번째는 2.8ms).
        // 쓸 때는 원래 검사(같은 사전 객체·같은 변경 횟수)를 그대로 하므로 그 사이 바뀐 것은 다시 잰다. 음악이 시작되면 멈춘다.
        internal static bool FpWarm = true; internal static double FpWarmBudgetMs = 3.0; internal static int FpWarmed, FpWarmFrames;
        private static bool fpWarmOn; private static int fpWarmAt;
        internal static void FpWarmStart() { fpWarmOn = FpWarm && !ADOBase.isLevelEditor; fpWarmAt = 0; }
        internal static void FpWarmStop() { fpWarmOn = false; }
        internal static void FpWarmTick()
        {
            if (!fpWarmOn) return;
            if (ADOBase.isLevelEditor) { fpWarmOn = false; return; }
            if (MeshWarm.GamePending) return;   // 타일 메시 미리 만들기가 먼저
            try
            {
                var mgr = scrDecorationManager.instance; var all = mgr == null ? null : allRef(mgr);
                if (all == null || !FpReady(all.Count)) { fpWarmOn = false; return; }
                long end = System.Diagnostics.Stopwatch.GetTimestamp() + (long)(System.Diagnostics.Stopwatch.Frequency * FpWarmBudgetMs / 1000.0);
                FpWarmFrames++;
                for (; fpWarmAt < all.Count; fpWarmAt++)
                {
                    if ((fpWarmAt & 63) == 0 && System.Diagnostics.Stopwatch.GetTimestamp() > end) return;
                    var d = all[fpWarmAt]; if ((object)d == null) continue;
                    var ev = d.sourceLevelEvent; if (ev == null) continue;
                    var dict = dataRef(ev); if (dict == null) continue;
                    int ver = verRef(dict);
                    if (ReferenceEquals(fpDict[fpWarmAt], dict) && fpVer[fpWarmAt] == ver) continue;
                    long eh = EventHash(dict, out bool stable);
                    fpDict[fpWarmAt] = stable ? dict : null; fpVer[fpWarmAt] = ver; fpHash[fpWarmAt] = eh; FpWarmed++;
                }
                fpWarmOn = false;
            }
            catch (Exception e) { fpWarmOn = false; Lg.I("[로딩] 장식 지문 미리 채우기 멈춤: " + e.Message); }
        }

        private static long EventHash(Dictionary<string, object> typed, out bool stable)
        {
            stable = true;
            unchecked
            {
                long eh = typed.Count;
                foreach (var kv in typed)
                {
                    if (stable && kv.Value is System.Collections.IEnumerable && !(kv.Value is string)) stable = false;
                    eh += (long)(kv.Key == null ? 0 : kv.Key.GetHashCode()) * 31 + ValueHash(kv.Value);   // 순서와 상관없게 더한다
                }
                return eh;
            }
        }

        // 값을 새로 재야 하는 장식이 많으면(맵을 막 열었을 때) 여러 코어로 먼저 잰다. 두 지문(EventHash·DataHash)의 값을 사전 한 번 훑기로 같이 구해
        // 각자의 기억에 넣어 두고, 아래의 원래 반복문은 그 기억을 원래 검사대로 쓴다. 도중에 문제가 있으면 넣지 않는다(원래 길로 잰다).
        internal static bool FpLanes = true; internal static long FpAhead; internal static double FpAheadMs;
        private static void HashAhead(List<scrDecoration> all)
        {
            int n = all.Count, m = 0; if (n < 1000) return;
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            var dicts = new Dictionary<string, object>[n]; var at = new int[n];
            for (int i = 0; i < n; i++)
            {
                var d = all[i]; var ev = (object)d == null ? null : d.sourceLevelEvent; var dict = ev == null ? null : dataRef(ev);
                if (dict == null || ReferenceEquals(fpDict[i], dict) && fpVer[i] == verRef(dict)) continue;
                dicts[m] = dict; at[m++] = i;
            }
            if (m < 1000) return;
            var one = new long[m]; var two = new long[m]; var kind = new byte[m]; int next = 0; bool failed = false;
            const int Step = 256;
            System.Threading.Tasks.Parallel.For(0, Math.Max(2, Math.Min(5, Environment.ProcessorCount - 1)), lane =>
            {
                try
                {
                    for (int s; !failed && (s = System.Threading.Interlocked.Add(ref next, Step) - Step) < m;)
                        for (int i = s, e = Math.Min(m, s + Step); i < e; i++) kind[i] = BothHashes(dicts[i], out one[i], out two[i]);
                }
                catch { failed = true; }
            });
            if (failed) return;
            var list = ADOBase.customLevel != null ? ADOBase.customLevel.decorations : null; bool data = DecoFpCache && DataReady(list);
            for (int i = 0; i < m; i++)
            {
                int k = at[i]; int ver = verRef(dicts[i]);
                fpDict[k] = (kind[i] & 1) != 0 ? dicts[i] : null; fpVer[k] = ver; fpHash[k] = one[i];
                if (data && (kind[i] & 2) != 0) dfpCache[all[k].sourceLevelEvent] = new DfpEntry { D = dicts[i], Ver = ver, H = two[i] };
            }
            FpAhead += m; FpAheadMs = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        }
#if AUTOTEST
        // 지금 기억해 둔 두 지문을 원래 함수로 다시 재 대조한다
        internal static string AheadCheck()
        {
            var all = allRef(scrDecorationManager.instance); int a = 0, ad = 0, b = 0, bd = 0; bool keep = DecoFpCache;
            for (int i = 0; i < all.Count; i++)
            {
                var ev = all[i].sourceLevelEvent; var dict = dataRef(ev);
                if (i < fpDict.Length && ReferenceEquals(fpDict[i], dict) && fpVer[i] == verRef(dict)) { a++; if (EventHash(dict, out bool st) != fpHash[i] || !st) ad++; }
                if (dfpCache.TryGetValue(ev, out var c) && ReferenceEquals(c.D, dict) && c.Ver == verRef(dict)) { b++; DecoFpCache = false; if (DataHash(ev) != c.H) bd++; DecoFpCache = keep; }
            }
            return "여러 코어 " + FpAhead + "개 " + FpAheadMs.ToString("F1") + "ms, 지문1 " + a + " 다름 " + ad + ", 지문2 " + b + " 다름 " + bd + " / 장식 " + all.Count;
        }
#endif
        // 1 = EventHash 의 stable, 2 = DataHash 의 plain
        private static byte BothHashes(Dictionary<string, object> dict, out long one, out long two)
        {
            bool stable = true, plain = true; long a = dict.Count, b = 1469598103934665603L;
            unchecked
            {
                foreach (var kv in dict)
                {
                    object v = kv.Value; bool text = v is string;
                    if (stable && !text && v is System.Collections.IEnumerable) stable = false;
                    if (plain && v != null && !text && !(v is ValueType)) plain = false;
                    long kh = kv.Key.GetHashCode(), vh = ValueHash(v);
                    a += kh * 31 + vh; b = (b ^ kh) * 1099511628211L; b = (b ^ vh) * 1099511628211L;
                }
            }
            one = a; two = b; return (byte)((stable ? 1 : 0) | (plain ? 2 : 0));
        }

        private static long Fingerprint()
        {
            var mgr = scrDecorationManager.instance;
            var all = mgr == null ? null : allRef(mgr);
            if (all == null) return 0;
            unchecked
            {
                long h = 1469598103934665603L ^ all.Count; bool cache = FpReady(all.Count); int at = -1;
                if (cache && FpLanes) HashAhead(all);
                foreach (var d in all)
                {
                    at++;
                    h = (h ^ System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(d)) * 1099511628211L;
                    if ((object)d == null) continue;
                    var ev = d.sourceLevelEvent;
                    if (ev == null) continue;
                    h = (h ^ System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(ev)) * 1099511628211L;
                    long eh; bool stable;
                    if (cache)
                    {
                        var dict = dataRef(ev);
                        if (dict != null)
                        {
                            int ver = verRef(dict);
                            if (ReferenceEquals(fpDict[at], dict) && fpVer[at] == ver)
                            {
                                eh = fpHash[at]; FpHits++;
#if AUTOTEST
                                if (FpVerify && EventHash(dict, out stable) != eh) FpDiff++;
#endif
                            }
                            else
                            {
                                eh = EventHash(dict, out stable); FpMisses++;
                                fpDict[at] = stable ? dict : null; fpVer[at] = ver; fpHash[at] = eh;
                            }
                            h = (h ^ eh) * 1099511628211L;
                            continue;
                        }
                    }
                    object raw = dataField.GetValue(ev);
                    var typed = raw as Dictionary<string, object>;   // 박싱 없이 (Arche 2만 8천 개 x 값 30개)
                    if (typed != null)
                    {
                        eh = EventHash(typed, out stable);
                    }
                    else
                    {
                        var data = raw as System.Collections.IDictionary;
                        if (data == null) continue;
                        eh = data.Count;
                        foreach (System.Collections.DictionaryEntry kv in data) eh += (long)(kv.Key == null ? 0 : kv.Key.GetHashCode()) * 31 + ValueHash(kv.Value);
                    }
                    h = (h ^ eh) * 1099511628211L;
                }
                return h;
            }
        }
        // 자주 나오는 값 형식은 형변환 검사 없이 바로(같은 GetHashCode). 값 형식(구조체·열거형)은 IEnumerable 이 아니면 GetHashCode 그대로
        private static long ValueHash(object v)
        {
            if (v == null) return 7;
            if (v is float f) return f.GetHashCode();
            if (v is bool b) return b.GetHashCode();
            if (v is int i) return i.GetHashCode();
            if (v is ValueType && !(v is System.Collections.IEnumerable)) return v.GetHashCode();
            return ValueHashOld(v);
        }
        private static long ValueHashOld(object v)
        {
            if (v == null) return 7;
            if (v is string) return v.GetHashCode();
            var e = v as System.Collections.IEnumerable;
            if (e != null) { long h = 17; unchecked { foreach (var x in e) h = h * 31 + ValueHash(x); } return h; }
            return v.GetHashCode();
        }

        internal static long DecorationFingerprint()
        {
            long h = 1469598103934665603L;
            var decorations = ADOBase.customLevel.decorations;
            unchecked
            {
                foreach (var ev in decorations)
                {
                    h = (h ^ System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(ev)) * 1099511628211L;
                    h = (h ^ ev.floor) * 1099511628211L;
                    h = (h ^ (int)ev.eventType) * 1099511628211L;
                    h = (h ^ (ev.active ? 1 : 0) ^ (ev.visible ? 2 : 0) ^ (ev.isFake ? 4 : 0)) * 1099511628211L;
                    h = (h ^ DataHash(ev)) * 1099511628211L;
                }
            }
            if (dfpList != null && dfpCache.Count > decorations.Count * 2) { dfpCache.Clear(); }
            return h;
        }

        // 장식 값 해시를 장식마다 기억 (2026-12-21): 첫 재생의 확인이 Arche 2만 8천 개 값을 다 훑어 93ms 였다.
        // 값 사전이 같은 객체이고 바뀐 횟수(_version)가 같으며 값이 모두 바꿀 수 없는 것(문자열·값 형식)이면 지난 해시를 쓴다.
        // 배열·목록 같은 참조 값이 있으면 그 자리에서 바뀔 수 있어 기억하지 않는다.
        private struct DfpEntry { public Dictionary<string, object> D; public int Ver; public long H; }
        private static readonly Dictionary<ADOFAI.LevelEvent, DfpEntry> dfpCache = new Dictionary<ADOFAI.LevelEvent, DfpEntry>(FfxReuse.RefEq<ADOFAI.LevelEvent>.I);
        private static List<ADOFAI.LevelEvent> dfpList;
        private static AccessTools.FieldRef<Dictionary<string, object>, int> dfpVersion;
        private static bool dfpTried;
        internal static bool DecoFpCache = true;
        internal static long DecoFpHits, DecoFpMisses;
#if AUTOTEST
        internal static bool DataHashVerify; internal static long DataHashChecked, DataHashDiff;
#endif
        internal static long DecoDataHash(ADOFAI.LevelEvent ev) { return DataHash(ev); }
        // 되돌리기(UndoShare)가 목록만 새것으로 바꾸고 장식 이벤트 대부분을 그대로 돌려준 경우: 재 둔 값을 버리지 않는다(Arche 93ms). 값은 이벤트마다 사전의 변경 번호로 확인하므로 목록이 달라도 맞다
        internal static bool KeepHashes = true;
        internal static void DecoListMoved(List<ADOFAI.LevelEvent> from, List<ADOFAI.LevelEvent> to)
        {
            if (KeepHashes && from != null && to != null && ReferenceEquals(from, dfpList) && dfpCache.Count <= to.Count * 2L + 1000) dfpList = to;
        }
        private static bool DataReady(List<ADOFAI.LevelEvent> list)
        {
            if (!dfpTried) { dfpTried = true; try { dfpVersion = AccessTools.FieldRefAccess<Dictionary<string, object>, int>("_version"); } catch { dfpVersion = null; } }
            if (!ReferenceEquals(list, dfpList)) { dfpCache.Clear(); dfpList = list; }
            return dfpVersion != null;
        }
        private static long DataHash(ADOFAI.LevelEvent ev)
        {
            var d = ev.GetData();
            if (d == null) return 3;
            bool use = DataReady(ADOBase.customLevel != null ? ADOBase.customLevel.decorations : null) && DecoFpCache;
            int ver = use ? dfpVersion(d) : 0;
            if (use && dfpCache.TryGetValue(ev, out var c) && ReferenceEquals(c.D, d) && c.Ver == ver) { DecoFpHits++; return c.H; }
            long h = 1469598103934665603L; bool plain = true;
            unchecked
            {
                foreach (var kv in d)
                {
                    var v = kv.Value;
                    if (v != null && !(v is string) && !(v is ValueType)) plain = false;   // GetType().IsValueType 와 같음(Mono 에서 리플렉션 IsSubclassOf)
                    h = (h ^ kv.Key.GetHashCode()) * 1099511628211L;
                    h = (h ^ ValueHash(v)) * 1099511628211L;
                }
            }
#if AUTOTEST
            if (DataHashVerify)
            {
                long o = 1469598103934665603L; bool op = true;
                unchecked { foreach (var kv in d) { var v = kv.Value; if (v != null && !(v is string) && !v.GetType().IsValueType) op = false; o = (o ^ kv.Key.GetHashCode()) * 1099511628211L; o = (o ^ ValueHashOld(v)) * 1099511628211L; } }
                DataHashChecked++; if (o != h || op != plain) DataHashDiff++;
            }
#endif
            DecoFpMisses++;
            if (use) { if (plain) dfpCache[ev] = new DfpEntry { D = d, Ver = ver, H = h }; else dfpCache.Remove(ev); }
            return h;
        }

        // (개발자용) 재생 준비가 끝난 순간 모든 장식 상태를 비교
        private static readonly AccessTools.FieldRef<scrDecoration, Vector2> pivotPosRef = AccessTools.FieldRefAccess<scrDecoration, Vector2>("pivotPosVec");
        private static readonly AccessTools.FieldRef<scrDecoration, float> rotRef = AccessTools.FieldRefAccess<scrDecoration, float>("rotAngle");
        private static readonly AccessTools.FieldRef<scrDecoration, Vector2> scaleRef = AccessTools.FieldRefAccess<scrDecoration, Vector2>("scaleVec");
        private static readonly AccessTools.FieldRef<scrDecoration, Color> colRef2 = AccessTools.FieldRefAccess<scrDecoration, Color>("color");
        private static readonly AccessTools.FieldRef<scrDecoration, float> opaRef = AccessTools.FieldRefAccess<scrDecoration, float>("opacity");
        // 장식마다 부분별 해시: 0 기준 위치·회전·크기, 1 색·불투명도, 2 보임, 3 히트박스, 4 실제 위치, 5 실제 회전·크기, 6 그림(스프라이트·켜짐·색)
        private const int Parts = 7;
        private static readonly string[] PartName = { "기준 위치/회전/크기", "색/불투명도", "보임", "히트박스", "실제 위치", "실제 회전/크기", "그림" };
        private static long[] lastSnap; private static long lastTags; private static long lastSnapFp; private static bool lastSnapSkipped;
        internal static long VerifyN, VerifyDiffs;
        private static void VerifyAfterPlay()
        {
            try
            {
                var mgr = scrDecorationManager.instance;
                var all = mgr == null ? null : allRef(mgr);
                if (all == null || !haveFp) return;
                var snap = Snapshot(all);
                long tags = TagCount(mgr);
                // 같은 장식 데이터로 연 두 재생끼리 비교: 건너뜀/안 건너뜀이 섞인 쌍과, 같은 방식끼리의 쌍(원래 흔들림 기준선)
                if (lastSnap != null && lastSnap.Length == snap.Length && lastSnapFp == lastFp)
                {
                    string detail;
                    int diff = Compare(all, lastSnap, snap, out detail);
                    string kind = lastSnapSkipped == lastPlaySkipped ? (lastPlaySkipped ? "건너뜀끼리(기준선)" : "안 건너뜀끼리(기준선)") : "건너뜀 대 안 건너뜀";
                    if (lastSnapSkipped != lastPlaySkipped) { VerifyN++; VerifyDiffs += diff; }
                    Lg.I(string.Format("[로딩 검증] {0}: 장식 {1}개 중 재생 준비 끝 상태가 다른 것 {2}개{3}{4}", kind, all.Count, diff,
                        detail, tags != lastTags ? ", 태그 목록 다름" : ", 태그 목록 같음"));
                }
                lastSnap = snap; lastTags = tags; lastSnapFp = lastFp; lastSnapSkipped = lastPlaySkipped;
            }
            catch (Exception ex) { Lg.I("[로딩 검증] 실패: " + ex.Message); }
        }

        // 장식마다 부분별 해시 (TransitionFix 검증도 쓴다)
        internal static long[] Snapshot(List<scrDecoration> all)
        {
            var snap = new long[all.Count * Parts];
            for (int i = 0; i < all.Count; i++)
            {
                var d = all[i];
                if ((object)d == null) continue;
                unchecked
                {
                    int o = i * Parts;
                    snap[o] = pivotPosRef(d).GetHashCode() * 31L + rotRef(d).GetHashCode() * 7L + scaleRef(d).GetHashCode();
                    snap[o + 1] = colRef2(d).GetHashCode() * 31L + opaRef(d).GetHashCode();
                    snap[o + 2] = d.GetVisible() ? 1 : 0;
                    snap[o + 3] = d.hitbox.GetHashCode();
                    var t = d.transform; snap[o + 4] = t.position.GetHashCode(); snap[o + 5] = t.rotation.GetHashCode() * 31L + t.lossyScale.GetHashCode();
                    long g = 0;
                    var v = d as scrVisualDecoration;
                    if (v != null) foreach (var r in v.GetComponentsInChildren<SpriteRenderer>(true)) { g = g * 31 + (r.sprite == null ? 0 : r.sprite.GetInstanceID()); g = g * 31 + (r.enabled ? 1 : 0); g = g * 31 + r.color.GetHashCode(); }
                    snap[o + 6] = g;
                }
            }
            return snap;
        }

        // 다른 장식 수. detail: " (부분별 수) [처음 몇 개]"
        internal static int Compare(List<scrDecoration> all, long[] a, long[] b, out string detail)
        {
            int diff = 0; var byPart = new int[Parts]; var sb = new System.Text.StringBuilder();
            for (int i = 0; i < all.Count && (i + 1) * Parts <= a.Length && (i + 1) * Parts <= b.Length; i++)
            {
                bool any = false;
                for (int p = 0; p < Parts; p++) if (b[i * Parts + p] != a[i * Parts + p]) { byPart[p]++; any = true; }
                if (!any) continue;
                diff++;
                if (diff <= 6)
                {
                    var d = all[i]; string tag = "";
                    try { var ev = d.sourceLevelEvent; if (ev != null) tag = Convert.ToString(ev["tag"]); } catch { }
                    sb.AppendFormat(" [#{0} {1} 태그 '{2}' 보임 {3}:", i, d.GetType().Name, tag, d.GetVisible());
                    for (int p = 0; p < Parts; p++) if (b[i * Parts + p] != a[i * Parts + p]) sb.Append(" " + PartName[p]);
                    sb.Append("]");
                }
            }
            var parts = new List<string>(); for (int p = 0; p < Parts; p++) if (byPart[p] > 0) parts.Add(PartName[p] + " " + byPart[p]);
            detail = (parts.Count > 0 ? " (" + string.Join(", ", parts.ToArray()) + ")" : "") + sb.ToString();
            return diff;
        }
        internal static void ForgetLevel() { dfpCache.Clear(); dfpList = null; memoList = null; memoFirst = null; memoLast = null; memoFrame = -1; memoCount = -1; }
        internal static List<scrDecoration> AllDecorations() { var mgr = scrDecorationManager.instance; return mgr == null ? null : allRef(mgr); }
        internal static long TagHash() { var mgr = scrDecorationManager.instance; return mgr == null ? 0 : TagCount(mgr); }
        private static readonly System.Reflection.FieldInfo tagField = AccessTools.Field(typeof(scrDecorationManager), "taggedDecorations");
        private static long TagCount(scrDecorationManager mgr)
        {
            var d = tagField == null ? null : tagField.GetValue(mgr) as System.Collections.IDictionary;
            if (d == null) return -1;
            long n = d.Count;
            foreach (System.Collections.DictionaryEntry kv in d) { var c = kv.Value as System.Collections.ICollection; n = n * 31 + (c == null ? 0 : c.Count) + (kv.Key == null ? 0 : kv.Key.GetHashCode()); }
            return n;
        }

        // ── 4) 에디터에서 죽고 다시 할 때 클릭용 충돌 상자 ──
        // scrDecoration.Setup 은 끝에서 "에디터면 SetCollider(true)" 를 한다(IL). 재생 시작(scnEditor.Play)은 장식을 다시 설정한 뒤 마지막에
        // ToggleClickableBoxColliderForLevelEditor(false) 로 모두 끄지만, 죽고 다시 할 때(scrController.ResetCustomLevel 코루틴 -> scnGame.ResetScene
        // -> scnGame.Play)는 다시 설정만 두 번 하고 끄지 않는다(원래 게임도 같음). 그래서 다시 한 판 동안 클릭용 충돌 상자 2만 8천 개(Arche)가
        // 켜진 채로 장식이 움직일 때마다 물리 엔진이 겹침을 다시 찾았다(겹쳐 놓인 장식이 많다): 재시작 프레임의 "그 밖" 5~6초,
        // 곡 중 Physics2DFixedUpdate 가장 무거운 구간 17.6ms (FPS 250 -> 57), 가벼운 구간은 0.1ms (2026-09-26).
        // 다시 할 때는 다시 설정 안의 켜기(SetCollider(true))를 건너뛰고(재생 중에는 꺼져 있었으므로 그대로 꺼진 채),
        // 끝나면 하나라도 켜져 있는지 보고 켜져 있으면 재생 시작과 같은 끄기를 부른다. 편집으로 돌아가면(SwitchToEditMode) 게임이 원래대로 모두 켠다.
        internal static bool RetryColliders = true;
        private static bool retrying;
        internal static long RetrySkips, RetryFixes;
        private static System.Reflection.MethodInfo toggleMethod;

        internal static void InstallRetryColliders(Harmony h)
        {
            try
            {
                toggleMethod = AccessTools.Method(typeof(scrDecorationManager), "ToggleClickableBoxColliderForLevelEditor");
                var ctl = TypeNames.Find("scrController");
                System.Reflection.MethodInfo move = null;
                if (ctl != null)
                    foreach (var nt in ctl.GetNestedTypes(AccessTools.all))
                        if (nt.Name.StartsWith("<ResetCustomLevel>", StringComparison.Ordinal)) move = AccessTools.Method(nt, "MoveNext");
                var baseSet = AccessTools.Method(typeof(scrDecoration), "SetCollider", new[] { typeof(bool) });
                var objSet = AccessTools.DeclaredMethod(typeof(scrObjectDecoration), "SetCollider", new[] { typeof(bool) });
                if (move == null || baseSet == null || toggleMethod == null || colField == null) { Lg.I("[로딩] 다시 할 때 충돌 상자: 게임 코드 모양이 달라 끔"); return; }
                h.Hook(move, prefix: new HarmonyMethod(typeof(LoadFix), nameof(RetryPrefix)), finalizer: new HarmonyMethod(typeof(LoadFix), nameof(RetryFinalizer)));
                h.Hook(baseSet, prefix: new HarmonyMethod(typeof(LoadFix), nameof(ColliderPrefix)));
                if (objSet != null) h.Hook(objSet, prefix: new HarmonyMethod(typeof(LoadFix), nameof(ColliderPrefix)));
                Lg.I("[로딩] 에디터에서 다시 할 때 클릭용 충돌 상자 켜지 않기 설치");
            }
            catch (Exception ex) { Lg.I("[로딩] 다시 할 때 충돌 상자 설치 실패: " + ex.Message); }
        }

        public static void RetryPrefix() { if (RetryColliders && ADOBase.isLevelEditor) retrying = true; }
        public static Exception RetryFinalizer(Exception __exception)
        {
            if (retrying) { retrying = false; EnsureCollidersOff(); }
            return __exception;
        }
        public static bool ColliderPrefix(bool __0)
        {
            WindowGhost.Tick();
            if (retrying && __0) { RetrySkips++; return false; }
            if (BoxLater.Skip(__0)) return false;
            return true;
        }
        // TransitionFix 가 다시 하기 끝에서 장식 다시 설정을 대신 부른 뒤(Setup 이 에디터 충돌 상자를 켠다) 다시 끈다
        internal static void AfterRetryReset() { if (RetryColliders && ADOBase.isLevelEditor) EnsureCollidersOff(); }
        private static void EnsureCollidersOff()
        {
            try
            {
                var mgr = scrDecorationManager.instance;
                var all = mgr == null ? null : allRef(mgr);
                if (all == null) return;
                int on = 0;
                for (int i = 0; i < all.Count; i++)
                {
                    var d = all[i];
                    if ((object)d == null) continue;
                    var c = colField.GetValue(d) as Behaviour;
                    if ((object)c != null && c != null && (c.enabled || c.gameObject.activeSelf)) on++;
                }
                if (on == 0) return;
                RetryFixes++;
                toggleMethod.Invoke(mgr, new object[] { false });
                Lg.I("[로딩] 다시 할 때 켜져 있던 클릭용 충돌 상자 " + on + "개를 끔 (재생 시작과 같게)");
            }
            catch (Exception ex) { Lg.I("[로딩] 충돌 상자 확인 실패: " + ex.Message); }
        }

        // ── 5) 같은 이미지를 쓰는 장식 목록에 넣기 ──
        // scrDecorationManager.TryAddDecorationToDictionary (장식을 만들 때마다, IL): 이미지 이름별 List 에서 Contains 로 찾고 없으면 Add.
        // 목록을 처음부터 훑으므로 한 이미지를 쓰는 장식이 많으면 제곱으로 늘어난다(Arche 2만 8천 개: 맵 열 때 1.8초, 한 번에 62us).
        // 이 목록은 게임 전체에서 여기서만 늘고(Add), ClearDecorations 에서 사전째 비우고, 그 밖에는 읽기만 한다(IL 전체 검색).
        // 그래서 목록마다 "들어 있는 장식" 집합을 옆에 두고 Contains 대신 쓴다. 넣는 순서와 결과(목록 내용)는 원래와 같다.
        // 목록 개수와 집합 개수가 다르면(다른 모드가 목록을 직접 바꾼 경우) 집합을 목록에서 다시 만든다. 장식이 이미 파괴됐으면 원래 코드로.
        internal static bool FastTextureDict = true;
        internal static long DictAdds;
        // 필드 형식: Dictionary<string, List<scrVisualDecoration>>, 함수 인자: scrVisualDecoration (리플렉션으로 확인).
        // 형식이 다르면 정적 초기화에서 예외가 나 모드 전체가 안 켜진다(2026-09-26 실제로 그랬다). 그래서 설치할 때 try 안에서 만든다.
        private static AccessTools.FieldRef<scrDecorationManager, Dictionary<string, List<scrVisualDecoration>>> sameTexRef;
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<List<scrVisualDecoration>, HashSet<scrVisualDecoration>> sameTexSets = new System.Runtime.CompilerServices.ConditionalWeakTable<List<scrVisualDecoration>, HashSet<scrVisualDecoration>>();
        private sealed class RefEq : IEqualityComparer<scrVisualDecoration>
        {
            internal static readonly RefEq Instance = new RefEq();
            public bool Equals(scrVisualDecoration a, scrVisualDecoration b) { return ReferenceEquals(a, b); }
            public int GetHashCode(scrVisualDecoration d) { return System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(d); }
        }

        internal static void InstallTextureDict(Harmony h)
        {
            try
            {
                var m = AccessTools.Method(typeof(scrDecorationManager), "TryAddDecorationToDictionary");
                var f = AccessTools.Field(typeof(scrDecorationManager), "decorationsWithSameTexture");
                if (m == null || m.GetParameters().Length != 1 || m.GetParameters()[0].ParameterType != typeof(scrVisualDecoration)
                    || f == null || f.FieldType != typeof(Dictionary<string, List<scrVisualDecoration>>))
                { Lg.I("[로딩] 같은 이미지 목록: 게임 코드 모양이 달라 끔"); return; }
                sameTexRef = AccessTools.FieldRefAccess<scrDecorationManager, Dictionary<string, List<scrVisualDecoration>>>(f);
                h.Hook(m, prefix: new HarmonyMethod(typeof(LoadFix), nameof(TexDictPrefix)));
                Lg.I("[로딩] 같은 이미지 장식 목록 넣기 빠르게 설치");
            }
            catch (Exception ex) { sameTexRef = null; Lg.I("[로딩] 같은 이미지 목록 설치 실패: " + ex.Message); }
        }

        public static bool TexDictPrefix(scrDecorationManager __instance, scrVisualDecoration __0)
        {
            if (!FastTextureDict || sameTexRef == null) return true;
            try
            {
                var d = __0;
                if ((object)d == null || d == null) return true;   // 파괴된 장식은 원래 코드(유니티 null 비교 규칙)로
                var ev = d.sourceLevelEvent;
                if (ev == null) return true;
                string img = ev["decorationImage"] as string;
                if (string.IsNullOrEmpty(img)) return false;       // 원래도 여기서 끝
                var dict = sameTexRef(__instance);
                if (dict == null) return false;                     // 원래도 여기서 끝
                List<scrVisualDecoration> list;
                if (!dict.TryGetValue(img, out list)) { list = new List<scrVisualDecoration>(); dict[img] = list; }
                HashSet<scrVisualDecoration> set;
                if (!sameTexSets.TryGetValue(list, out set)) { set = new HashSet<scrVisualDecoration>(RefEq.Instance); sameTexSets.Add(list, set); }
                if (set.Count != list.Count) { set.Clear(); foreach (var x in list) set.Add(x); }
                if (set.Add(d)) { list.Add(d); DictAdds++; }
                return false;
            }
            catch { return true; }
        }

        internal static void ResetStats() { TimeHits = TimeMisses = 0; ResetsSkipped = ResetsKept = 0; ColCalls = ColActiveTicks = ColEnableTicks = ColActiveChanged = ColEnableChanged = 0; ToggleTicks = 0; RetrySkips = 0; }

        internal static string Summary()
        {
            string s = "";
            if (TimeHits + TimeMisses > 0) s += string.Format(" | 이미지 파일 시각: {0}번 중 디스크 {1}번", TimeHits + TimeMisses, TimeMisses);
            if (ResetsSkipped + ResetsKept > 0) s += string.Format(" | 재생 준비 장식 다시 설정: 건너뜀 {0}번, 함 {1}번", ResetsSkipped, ResetsKept);
            if (RetrySkips > 0) s += string.Format(" | 클릭용 충돌 상자 켜기 건너뜀 {0}번", RetrySkips);
            if (ColCalls > 0)
            {
                double f = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                s += string.Format(" | 충돌 상자 끄기(뒤에서부터) {0}개 {1:F0}ms", ColCalls, ToggleTicks * f);
            }
            return s;
        }
    }
}
