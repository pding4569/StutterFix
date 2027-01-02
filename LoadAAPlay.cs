using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using ADOFAI;
using HarmonyLib;

namespace StutterFix
{
    internal static class LoadAAPlay
    {
        private static readonly MethodInfo Finish = AccessTools.DeclaredMethod(typeof(scnGame),
            nameof(scnGame.FinishCustomLevelLoading), new[] { typeof(int), typeof(bool) });
        private static readonly MethodInfo Reset = AccessTools.DeclaredMethod(typeof(scrDecorationManager),
            nameof(scrDecorationManager.ResetDecorations), Type.EmptyTypes);
        private static readonly MethodInfo OpenDecorations = AccessTools.DeclaredMethod(typeof(scnGame),
            nameof(scnGame.UpdateDecorationObjects), new[] { typeof(bool) });
        private static readonly MethodInfo CreateDecoration = AccessTools.DeclaredMethod(typeof(scrDecorationManager),
            nameof(scrDecorationManager.CreateDecoration));
        private static readonly MethodInfo EditorRefresh = AccessTools.DeclaredMethod(typeof(scnEditor),
            nameof(scnEditor.UpdateDecorationObjects), Type.EmptyTypes);
        private static bool installed, resetSite, resetBody, firstBodyPending;
        private static scnGame created, opened;
        private static LevelData data;
        private static string path, invalidated;
        private static float tileSize;
        private static bool disableV15;
        private static long fingerprint;
        private static long captures, plays, used;

        private static bool Enabled => installed && resetSite && resetBody && ExitFix.Enabled && !Resilience.SafeMode &&
            Main.Config?.LoadAAPlayDecorations == true;
        internal static bool AtFirstReset { get; private set; }
        internal static int UsedThisReset { get; set; }
        internal static string ResetBlock { get; set; }

        internal static void Install(Harmony harmony)
        {
            var save = AccessTools.DeclaredMethod(typeof(scnEditor), nameof(scnEditor.SaveState), new[] { typeof(bool), typeof(bool) });
            var undo = AccessTools.DeclaredMethod(typeof(scnEditor), nameof(scnEditor.UndoOrRedo), new[] { typeof(bool) });
            var edit = AccessTools.DeclaredMethod(typeof(scnEditor), nameof(scnEditor.UpdateDecorationObject), new[] { typeof(LevelEvent) });
            var quit = AccessTools.DeclaredMethod(typeof(scnEditor), "QuitToMenu", Type.EmptyTypes);
            if (Finish == null || Reset == null || OpenDecorations == null || CreateDecoration == null || EditorRefresh == null ||
                save == null || undo == null || edit == null || quit == null)
                throw new MissingMethodException("LoadAAPlay 진입점");
            harmony.Hook(Finish, transpiler: Hook(nameof(FinishCalls)));
            harmony.Hook(Reset, transpiler: Hook(nameof(ResetBody)));
            harmony.Hook(save, prefix: Hook(nameof(BeforeSaveState)));
            harmony.Hook(undo, prefix: Hook(nameof(BeforeUndoOrRedo)));
            harmony.Hook(edit, prefix: Hook(nameof(BeforeDecorationEdit)));
            harmony.Hook(EditorRefresh, prefix: Hook(nameof(BeforeRefresh)), finalizer: Hook(nameof(AfterRefresh)));
            harmony.Hook(quit, prefix: Hook(nameof(Forget)));
            harmony.Hook(OpenDecorations, finalizer: Hook(nameof(AfterGameOpen)));
            var finishUpdate = AccessTools.DeclaredMethod(typeof(scrDecorationManager), "FinishUpdateDecorations", Type.EmptyTypes);
            if (finishUpdate != null) harmony.Hook(finishUpdate, finalizer: Hook(nameof(AfterFinishUpdate)));
            installed = true;
        }

        private static HarmonyMethod Hook(string method) => new HarmonyMethod(typeof(LoadAAPlay), method) { priority = Priority.Last };

        public static IEnumerable<CodeInstruction> FinishCalls(IEnumerable<CodeInstruction> instructions)
        {
            var body = instructions.ToList();
            var sites = body.Where(i => i.Calls(Reset)).ToArray();
            resetSite = sites.Length == 1 && sites[0].opcode == OpCodes.Callvirt;
            if (resetSite)
            {
                sites[0].opcode = OpCodes.Call;
                sites[0].operand = AccessTools.Method(typeof(LoadAAPlay), nameof(FinishReset));
            }
            return body;
        }

        public static IEnumerable<CodeInstruction> ResetBody(IEnumerable<CodeInstruction> instructions, ILGenerator il)
        {
            var body = instructions.ToList();
            var setup = AccessTools.DeclaredMethod(typeof(scrDecoration), nameof(scrDecoration.Setup));
            resetBody = body.Count != 0 && body[0].blocks.Count == 0 && setup != null && body.Count(i => i.Calls(setup)) == 1;
            if (!resetBody) return body;
            var original = il.DefineLabel();
            SetupCfpFix.Labels(body[0]).Add(original);
            body.InsertRange(0, new[]
            {
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(LoadAAPlay), nameof(TryFirstReset))),
                new CodeInstruction(OpCodes.Brfalse, original),
                new CodeInstruction(OpCodes.Ret)
            });
            return body;
        }

        private static void BeforeRefresh(scnEditor __instance)
        {
            created = null;
            if (!__instance.isLoading) Edited("decoration_editor");
        }

        // 안쪽 게임 호출에서 정상 생성이 확인된 뒤, 바깥 에디터 호출의 마지막에서 기준을 잡는다.
        internal static void MarkCreated(scnGame game)
        {
            if (!Enabled) return;
            var editor = ADOBase.editor;
            if (!editor || !editor.isLoading || editor.playMode || !ADOBase.customLevel) return;
            if (!game || game != editor.customLevel || game != ADOBase.customLevel || !game.decManager ||
                game.decManager.allDecorations.Count == 0) return;
            if (ADOBase.controller.visualQuality == VisualQuality.Low && (ADOBase.isOfficialLevel || Persistence.forceVisualSettings) &&
                !ADOBase.levelIsMikoSkip) return;
            created = game;
        }

        private static void AfterRefresh(scnEditor __instance, Exception __exception)
        {
            var game = created;
            created = null;
            if (__exception != null || !game || game != __instance.customLevel || !Enabled) return;

            var start = Stopwatch.GetTimestamp();
            opened = game;
            try
            {
                data = game.levelData;
                path = game.levelPath;
                tileSize = ADOBase.controller.tileSize;
                disableV15 = ADOBase.controller.disableV15Features;
                invalidated = ForeignTranspiler(EditorRefresh, OpenDecorations, CreateDecoration);
                if (invalidated == null)
                {
                    fingerprint = LoadFix.DecorationFingerprint();
                    if (ExitFix.CaptureOpen(game.decManager)) captures++;
                    else invalidated = "capture";
                }
            }
            catch (Exception ex) { invalidated = "capture_" + ex.GetType().Name; }
            Lg.I(FormattableString.Invariant($"LOADAA_OPEN captured={invalidated == null} block={invalidated ?? "-"} ms={Ms(start):F3}"));
        }

        public static void BeforeSaveState(bool dataHasChanged)
        {
            if (dataHasChanged) Edited("save_state");
        }

        public static void BeforeUndoOrRedo() => Edited("undo_redo");
        public static void BeforeDecorationEdit() => Edited("decoration_editor");

        internal static void Edited(string reason)
        {
            if (ReferenceEquals(opened, null) || ExitFix.PlayStarting) return;
            invalidated ??= reason;
            if (!ExitFix.OpenToEdit()) ExitFix.ForgetOpen();
        }

        public static void FinishReset(scrDecorationManager manager)
        {
            if (ReferenceEquals(opened, null) || !ExitFix.PlayStarting || AtFirstReset)
            {
                manager.ResetDecorations();
            }
            else
            {
                long start = Stopwatch.GetTimestamp();
                UsedThisReset = 0;
                AtFirstReset = firstBodyPending = true;
                ResetBlock = invalidated ?? "reset_body_not_run";
                try { manager.ResetDecorations(); }
                finally
                {
                    AtFirstReset = firstBodyPending = false;
                    plays++;
                    used += UsedThisReset;
                    Lg.I(FormattableString.Invariant($"LOADAA_PLAY_DECO run={plays} used={UsedThisReset} block={ResetBlock ?? "-"} ms={Ms(start):F3}"));
                    Forget();
                }
            }
#if AUTOTEST
            if (ExitFix.PlayStarting) DecoLoadAudit.CapturePlay();
#endif
        }

        public static bool TryFirstReset(scrDecorationManager manager)
        {
            if (!firstBodyPending) return false;
            firstBodyPending = false;
            try
            {
                ResetBlock = invalidated ?? Check(manager);
                return ResetBlock == null && ExitFix.LightFromOpen(manager);
            }
            catch (Exception ex)
            {
                ResetBlock = "reset_" + ex.GetType().Name;
                return false;
            }
        }

        private static string Check(scrDecorationManager manager)
        {
            if (!Enabled) return "disabled";
            if (!ExitFix.HaveOpenBase) return "open_baseline_lost";
            if (Hitch.Playing || SceneReset.Resetting || TransitionFix.InRestart) return "play_context";
            if (!ADOBase.isLevelEditor || !opened || opened != ADOBase.customLevel || opened.decManager != manager ||
                !ReferenceEquals(opened.levelData, data) || !string.Equals(opened.levelPath, path, StringComparison.Ordinal)) return "level_changed";
            if (tileSize != ADOBase.controller.tileSize || disableV15 != ADOBase.controller.disableV15Features) return "setup_context";
            string block = ForeignTranspiler(Finish, Reset, EditorRefresh, OpenDecorations, CreateDecoration);
            if (block != null) return block;
            return LoadFix.DecorationFingerprint() == fingerprint ? null : "decoration_data";
        }

        private static string ForeignTranspiler(params MethodBase[] methods)
        {
            foreach (var method in methods)
            {
                var patches = Harmony.GetPatchInfo(method);
                if (patches == null) continue;
                foreach (var patch in patches.Transpilers)
                    if (HarmonyResolve.Method(patch)?.DeclaringType?.Assembly != typeof(LoadAAPlay).Assembly && (Foreign.Ours(patch.owner) || Foreign.Yield("첫 재생 준비", method, patch.owner)))
                        return $"transpiler:{method.Name}:{patch.owner}";
            }
            return null;
        }

        private static double Ms(long start) => (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;

        // 12-21: 게임 화면(목록에서 연 맵)의 첫 다시 하기. 게임 화면은 재생 시작에 장식 다시 설정이 없고 첫 다시 하기의 ResetScene 에서
        //   처음 한 번 전체 다시 설정을 했다(Arche 1.25초, 두 번째부터 0.26초). 에디터 첫 Play 와 같이 맵을 연 직후 값을 기준으로
        //   판 중에 안 바뀐 장식은 가볍게 한다(ExitFix.ResetPrefix). 검증은 개발자용 exit-verify 로 같은 프레임 원래 방식과 비교.
        internal static bool GameRetry = true;
        private static scnGame gameOpened, gamePending; private static LevelData gameData; private static string gamePath;
        private static float gameTile; private static bool gameV15; private static long gameFingerprint;
        internal static string GameBlock;

        // 게임 화면 열기 순서: UpdateDecorationObjects -> ApplyEventsToFloors(타일이 옮겨짐) -> FinishUpdateDecorations(startPos·위치 다시 계산).
        // 그래서 값은 FinishUpdateDecorations 끝에서 찍는다(UpdateDecorationObjects 끝에서 찍으면 startPos 가 달라 거의 못 씀).
        private static void AfterGameOpen(scnGame __instance, Exception __exception)
        {
            gamePending = null;
            if (__exception == null && Enabled && GameRetry && !ADOBase.isLevelEditor && !Hitch.Playing && !SceneReset.Resetting &&
                !TransitionFix.InRestart && !TransitionFix.InRestartGame) gamePending = __instance;
        }

        private static void AfterFinishUpdate(scrDecorationManager __instance, Exception __exception)
        {
            if (__exception == null && !ADOBase.isLevelEditor) LoadFix.FpWarmStart();   // 열린 뒤 키 기다리는 동안 장식 지문 기억 채우기
            var pending = gamePending; gamePending = null;
            if (ReferenceEquals(pending, null) || !pending || pending.decManager != __instance) return;
            CaptureGame(pending, __exception);
        }

        private static void CaptureGame(scnGame __instance, Exception __exception)
        {
            if (__exception != null || !Enabled || !GameRetry || ADOBase.isLevelEditor) return;
            if (Hitch.Playing || SceneReset.Resetting || TransitionFix.InRestart || TransitionFix.InRestartGame) return;
            var game = __instance;
            if (!game || game != ADOBase.customLevel || !game.decManager || game.decManager.allDecorations.Count == 0) return;
            if (ADOBase.controller.visualQuality == VisualQuality.Low && (ADOBase.isOfficialLevel || Persistence.forceVisualSettings) &&
                !ADOBase.levelIsMikoSkip) return;
            var start = Stopwatch.GetTimestamp();
            string block = ForeignTranspiler(OpenDecorations, CreateDecoration, Reset);
            gameOpened = null;
            try
            {
                if (block == null)
                {
                    gameFingerprint = LoadFix.DecorationFingerprint();
                    gameData = game.levelData; gamePath = game.levelPath;
                    gameTile = ADOBase.controller.tileSize; gameV15 = ADOBase.controller.disableV15Features;
                    if (ExitFix.CaptureOpen(game.decManager)) { gameOpened = game; captures++; }
                    else block = "capture";
                }
            }
            catch (Exception ex) { block = "capture_" + ex.GetType().Name; }
            Lg.I(FormattableString.Invariant($"LOADAA_GAME_OPEN captured={gameOpened != null} block={block ?? "-"} ms={Ms(start):F3}"));
        }

        // 게임 화면 첫 다시 하기의 ResetDecorations 에서 맵을 연 직후 값을 쓸 수 있는가 (null 이면 됨)
        internal static string GameRetryBlock(scrDecorationManager manager)
        {
            if (!Enabled || !GameRetry) return "disabled";
            if (ReferenceEquals(gameOpened, null)) return "no_game_open";
            if (!ExitFix.HaveOpenBase) return "open_baseline_lost";
            if (ADOBase.isLevelEditor || !gameOpened || gameOpened != ADOBase.customLevel || gameOpened.decManager != manager ||
                !ReferenceEquals(gameOpened.levelData, gameData) || !string.Equals(gameOpened.levelPath, gamePath, StringComparison.Ordinal)) return "level_changed";
            if (gameTile != ADOBase.controller.tileSize || gameV15 != ADOBase.controller.disableV15Features) return "setup_context";
            string block = ForeignTranspiler(OpenDecorations, CreateDecoration, Reset);
            if (block != null) return block;
            return LoadFix.DecorationFingerprint() == gameFingerprint ? null : "decoration_data";
        }

        internal static void GameRetryDone() { gameOpened = gamePending = null; gameData = null; gamePath = null; }

        internal static void Forget()
        {
            GameRetryDone();
            ExitFix.ForgetOpen();
            created = opened = null;
            data = null;
            path = invalidated = null;
        }

        internal static void NewLevel()
        {
            Forget();
            UsedThisReset = 0;
            ResetBlock = null;
        }

        internal static void Uninstall()
        {
            NewLevel();
            installed = resetSite = resetBody = false;
            captures = plays = used = 0;
        }

#if AUTOTEST
        internal static void Command(string arg)
        {
            switch (arg.Trim())
            {
                case "status":
                    Lg.I($"LOADAA_STATUS enabled={Enabled} finish_site={resetSite} reset_body={resetBody} captured={captures} plays={plays} used={used} pending={opened != null} block={invalidated ?? "-"}");
                    break;
                case "used":
                    if (plays == 0 || UsedThisReset <= 0 || ResetBlock != null)
                        throw new InvalidOperationException("첫 Play 장식 재사용 기록 없음: " + (ResetBlock ?? "no_play"));
                    break;
                case "fallback":
                    if (plays == 0 || UsedThisReset != 0 ||
                        (ResetBlock != "decoration_editor" && ResetBlock != "save_state" && ResetBlock != "undo_redo" && ResetBlock != "decoration_data"))
                        throw new InvalidOperationException("편집으로 원본 경로를 사용한 기록 없음: " + (ResetBlock ?? "no_play"));
                    break;
                case "undo":
                    var editor = ADOBase.editor;
                    if (!editor || editor.playMode) throw new InvalidOperationException("loadaaplay undo: 편집 상태 필요");
                    editor.Undo();
                    break;
                default: throw new ArgumentException("loadaaplay status | used | fallback | undo");
            }
        }
#endif
    }
}
