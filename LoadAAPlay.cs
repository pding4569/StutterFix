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
            harmony.Patch(Finish, transpiler: Hook(nameof(FinishCalls)));
            harmony.Patch(Reset, transpiler: Hook(nameof(ResetBody)));
            harmony.Patch(save, prefix: Hook(nameof(BeforeSaveState)));
            harmony.Patch(undo, prefix: Hook(nameof(BeforeUndoOrRedo)));
            harmony.Patch(edit, prefix: Hook(nameof(BeforeDecorationEdit)));
            harmony.Patch(EditorRefresh, prefix: Hook(nameof(BeforeRefresh)), finalizer: Hook(nameof(AfterRefresh)));
            harmony.Patch(quit, prefix: Hook(nameof(Forget)));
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
            ExitFix.ForgetOpen();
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
                    if (HarmonyResolve.Method(patch)?.DeclaringType?.Assembly != typeof(LoadAAPlay).Assembly)
                        return $"transpiler:{method.Name}:{patch.owner}";
            }
            return null;
        }

        private static double Ms(long start) => (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;

        internal static void Forget()
        {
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
