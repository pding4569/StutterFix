using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

namespace StutterFix
{
    internal static class LoadAC
    {
        private const string Owner = "StutterFix.LoadAC";
        internal static readonly Guid Game = new Guid("fb63caec-cafd-4f16-b465-a2f54fd038b5");
        private static readonly MethodInfo ApplyFloors = AccessTools.DeclaredMethod(typeof(scnGame), "ApplyEventsToFloors",
            new[] { typeof(List<scrFloor>), typeof(ADOFAI.LevelData), typeof(scrLevelMaker), typeof(List<ADOFAI.LevelEvent>) });
        private static readonly MethodInfo ApplyEvent = AccessTools.DeclaredMethod(typeof(scnGame), "ApplyEvent");
        private static readonly MethodInfo Prep = AccessTools.DeclaredMethod(typeof(scnGame), "PrepVfx",
            new[] { typeof(List<scrFloor>), typeof(int), typeof(List<ADOFAI.LevelEvent>), typeof(bool) });
        private static readonly MethodInfo ConditionalLookup = AccessTools.DeclaredMethod(typeof(scnGame), "GetFloorConditionalEvents");
        private static readonly MethodInfo Split = AccessTools.DeclaredMethod(typeof(string), nameof(string.Split),
            new[] { typeof(string), typeof(StringSplitOptions) });
        private static readonly MethodBase[] FfxBody = { ApplyFloors, ApplyEvent,
            AccessTools.DeclaredMethod(typeof(ffxMoveDecorationsPlus), nameof(ffxMoveDecorationsPlus.Awake)),
            AccessTools.DeclaredMethod(typeof(ffxMoveDecorationsPlus), nameof(ffxMoveDecorationsPlus.Decode)),
            AccessTools.DeclaredMethod(typeof(ffxPlusBase), nameof(ffxPlusBase.Awake)),
            AccessTools.DeclaredMethod(typeof(ffxPlusBase), nameof(ffxPlusBase.SetStartTime)) };

        private static Harmony ffxHooks, prepHooks;
        private static bool ffxRequested, prepRequested, splitSite, conditionalSite, lookupSite;
        private static string ffxBlock = "disabled", prepBlock = "disabled";
        private static long reused, tagHits, prepFloors, emptyConditions;
        [ThreadStatic] private static Dictionary<string, string[]> tags;
        [ThreadStatic] private static PrepScratch scratch;

        public sealed class PrepScratch
        {
            internal readonly List<HashSet<ffxPlusBase>> Sets = new List<HashSet<ffxPlusBase>>(9);
            internal int Floors, EmptyConditions;
            internal bool NextLookup;
        }

        public struct PrepScope
        {
            internal PrepScratch Previous;
            internal bool Entered;
        }

        private static HarmonyMethod Hook(string name) => new HarmonyMethod(typeof(LoadAC), name)
        {
            priority = Priority.Last,
            before = new[] { "StutterFix.LoadYProfile" }
        };

        internal static void Configure(bool ffx, bool prep)
        {
            if (ffx != ffxRequested)
            {
                ffxRequested = ffx;
                ffxHooks?.UnpatchAll(Owner + ".Ffx");
                ffxHooks = null;
                splitSite = false;
                ffxBlock = "disabled";
                reused = tagHits = 0;
                if (ffx) InstallFfx();
            }
            if (prep != prepRequested)
            {
                prepRequested = prep;
                prepHooks?.UnpatchAll(Owner + ".Prep");
                prepHooks = null;
                conditionalSite = lookupSite = false;
                prepBlock = "disabled";
                prepFloors = emptyConditions = 0;
                if (prep) InstallPrep();
            }
        }

        private static void InstallFfx()
        {
            if (typeof(scnGame).Module.ModuleVersionId != Game) { LogBlock("ffx", ref ffxBlock, "game_version"); return; }
            try
            {
                var reason = FfxBlock();
                if (reason != null) { LogBlock("ffx", ref ffxBlock, reason); return; }
                ffxHooks = new Harmony(Owner + ".Ffx");
                ffxHooks.Patch(ApplyEvent, transpiler: Hook(nameof(TranspileTags)));
                LogBlock("ffx", ref ffxBlock, splitSite ? "waiting_for_aef" : "split_site");
            }
            catch (Exception ex)
            {
                ffxHooks?.UnpatchAll(Owner + ".Ffx");
                ffxHooks = null;
                LogBlock("ffx", ref ffxBlock, "patch:" + ex.GetType().Name);
            }
        }

        private static void InstallPrep()
        {
            if (typeof(scnGame).Module.ModuleVersionId != Game) { LogBlock("prep", ref prepBlock, "game_version"); return; }
            try
            {
                var reason = PrepBlock();
                if (reason != null) { LogBlock("prep", ref prepBlock, reason); return; }
                prepHooks = new Harmony(Owner + ".Prep");
                prepHooks.Patch(ConditionalLookup, transpiler: Hook(nameof(TranspileLookup)));
                prepHooks.Patch(Prep, prefix: Hook(nameof(BeginPrep)), finalizer: Hook(nameof(EndPrep)),
                    transpiler: Hook(nameof(TranspileConditionalLength)));
                LogBlock("prep", ref prepBlock, lookupSite && conditionalSite ? "waiting_for_play" : "prep_sites");
            }
            catch (Exception ex)
            {
                prepHooks?.UnpatchAll(Owner + ".Prep");
                prepHooks = null;
                LogBlock("prep", ref prepBlock, "patch:" + ex.GetType().Name);
            }
        }

        internal static string TranspilerBlock(params MethodBase[] methods)
        {
            foreach (var method in methods)
            {
                if (method == null) return "missing_method";
                var info = Harmony.GetPatchInfo(method);
                if (info == null) continue;
                foreach (var patch in info.Transpilers)
                    if (HarmonyResolve.Method(patch)?.DeclaringType?.Assembly != typeof(LoadAC).Assembly)
                        return "transpiler:" + method.Name + ":" + patch.owner;
            }
            return null;
        }

        private static void LogBlock(string part, ref string previous, string reason)
        {
            if (previous == reason) return;
            previous = reason;
            Lg.I($"LOADAC_BLOCK part={part} reason={reason ?? "-"}");
        }

        internal static bool BeginFfx(bool reuse)
        {
            tags = null;
            if (ffxHooks == null || (!ExitFix.PlayStarting && !ExitFix.Exiting)) return false;
            // AEF/ApplyEvent 훅은 변경 전후의 게임 상태를 받는다. Split 결과는 원본 IL의 루프 내부에서만 읽는다.
            string reason;
            try { reason = !reuse ? "reuse_off" : !splitSite ? "split_site" : FfxBlock(); }
            catch (Exception ex) { reason = "patch_metadata:" + ex.GetType().Name; }
            LogBlock("ffx", ref ffxBlock, reason);
            if (reason != null) return false;
            tags = new Dictionary<string, string[]>(StringComparer.Ordinal);
            return true;
        }

        private static string FfxBlock()
        {
            var reason = TranspilerBlock(FfxBody) ?? TranspilerBlock(Split);
            if (reason != null) return reason;
            // 캐시는 Split 호출 및 반환 배열 생성을 생략하므로 함수 자체에 걸린 콜백은 유지해야 한다.
            var info = Harmony.GetPatchInfo(Split);
            if (info != null && (info.Prefixes.Count != 0 || info.Postfixes.Count != 0 || info.Finalizers.Count != 0))
                return "split_callback";
            return FfxReuse.MoveResetBlock();
        }

        internal static void EndFfx(int count)
        {
            if (tags == null) return;
            tags = null;
            reused += count;
            Lg.I($"LOADAC_FFX reset_pass={count} reset_total={reused} tag_hits_total={tagHits}");
        }

        public static IEnumerable<CodeInstruction> TranspileTags(IEnumerable<CodeInstruction> source)
        {
            var il = source.ToList();
            var sites = il.Where(i => i.Calls(Split)).ToArray();
            splitSite = sites.Length == 1;
            if (splitSite) Replace(sites[0], nameof(EventTags));
            return il;
        }

        public static string[] EventTags(string value, string separator, StringSplitOptions options)
        {
            var cache = tags;
            if (cache == null || FfxReuse.Verifying || value == null || value.Length > 128 ||
                separator != " " || options != StringSplitOptions.None) return value.Split(separator, options);
            if (cache.TryGetValue(value, out var parts)) { tagHits++; return parts; }
            parts = value.Split(separator, options);
            if (cache.Count < 256) cache.Add(value, parts);
            return parts;
        }

        private static string PrepBlock()
        {
            var reason = TranspilerBlock(Prep, ConditionalLookup);
            if (reason != null) return reason;
            // PrepVfx 앞뒤 훅은 입력/완료 상태만 본다. 비공개 조회 함수 자체의 외부 훅은 임시 List를
            // 보관하거나 교체할 수 있어 그 경우에만 원본 목록을 쓴다.
            var info = Harmony.GetPatchInfo(ConditionalLookup);
            if (info == null) return null;
            foreach (var patch in info.Prefixes.Concat(info.Postfixes).Concat(info.Finalizers))
                if (HarmonyResolve.Method(patch)?.DeclaringType?.Assembly != typeof(LoadAC).Assembly)
                    return "lookup_callback:" + patch.owner;
            return null;
        }

        public static void BeginPrep(out PrepScope __state)
        {
            __state = new PrepScope { Previous = scratch, Entered = true };
            scratch = null;
            if (!ExitFix.PlayStarting || prepHooks == null) return;
            string reason;
            try { reason = !lookupSite || !conditionalSite ? "prep_sites" : PrepBlock(); }
            catch (Exception ex) { reason = "patch_metadata:" + ex.GetType().Name; }
            LogBlock("prep", ref prepBlock, reason);
            if (reason == null) scratch = new PrepScratch();
        }

        public static void EndPrep(PrepScope __state, Exception __exception)
        {
            if (!__state.Entered) return;
            var used = scratch;
            scratch = __state.Previous;
            if (used == null) return;
            if (__exception == null)
            {
                prepFloors += used.Floors;
                emptyConditions += used.EmptyConditions;
            }
            string reason = __exception != null ? "prep_exception" : used.Floors == 0 ? "no_floor_work" : null;
            LogBlock("prep", ref prepBlock, reason);
            Lg.I($"LOADAC_PREP floor_pass={used.Floors} empty_pass={used.EmptyConditions}");
        }

        public static IEnumerable<CodeInstruction> TranspileLookup(IEnumerable<CodeInstruction> source)
        {
            var il = source.ToList();
            var ctor = typeof(List<HashSet<ffxPlusBase>>).GetConstructor(Type.EmptyTypes);
            var sites = il.Where(i => i.opcode == OpCodes.Newobj && Equals(i.operand, ctor)).ToArray();
            lookupSite = sites.Length == 1;
            if (lookupSite) Replace(sites[0], nameof(ConditionalList));
            return il;
        }

        public static IEnumerable<CodeInstruction> TranspileConditionalLength(IEnumerable<CodeInstruction> source)
        {
            var il = source.ToList();
            var field = AccessTools.Field(typeof(ffxPlusBase), nameof(ffxPlusBase.conditionalInfo));
            var sites = il.Where((op, i) => i > 0 && op.opcode == OpCodes.Ldlen && il[i - 1].LoadsField(field)).ToArray();
            int lookup = il.FindIndex(op => op.Calls(ConditionalLookup));
            conditionalSite = sites.Length == 1 && lookup >= 0 && lookup == il.FindLastIndex(op => op.Calls(ConditionalLookup));
            if (conditionalSite)
            {
                Replace(sites[0], nameof(ConditionalLength));
                var marker = new CodeInstruction(OpCodes.Call, AccessTools.DeclaredMethod(typeof(LoadAC), nameof(MarkLookup)));
                il[lookup].MoveLabelsTo(marker);
                il[lookup].MoveBlocksTo(marker);
                il.Insert(lookup, marker);
            }
            return il;
        }

        private static void Replace(CodeInstruction instruction, string method)
        {
            instruction.opcode = OpCodes.Call;
            instruction.operand = AccessTools.DeclaredMethod(typeof(LoadAC), method);
        }

        public static List<HashSet<ffxPlusBase>> ConditionalList()
        {
            var used = scratch;
            if (used == null || !used.NextLookup) return new List<HashSet<ffxPlusBase>>();
            used.NextLookup = false;
            // 원래 목록의 열거와 인덱스 참조는 한 타일 안에서 완료된다. 집합 자체는 타일 소유다.
            used.Floors++;
            used.Sets.Clear();
            return used.Sets;
        }

        public static void MarkLookup()
        {
            if (scratch != null) scratch.NextLookup = true;
        }

        public static unsafe int ConditionalLength(bool[] flags)
        {
            int length = flags.Length;
            var used = scratch;
            if (used == null || (length != 8 && length != 9)) return length;
            fixed (bool* ptr = flags)
            {
                if (*(ulong*)ptr != 0 || (length == 9 && ptr[8])) return length;
            }
            // 참인 원소가 하나도 없으면 원본 루프는 집합, 효과, 타일에 아무것도 쓰지 않는다.
            used.EmptyConditions++;
            return 0;
        }

#if AUTOTEST
        internal static void Command(string arg)
        {
            Lg.I($"LOADAC_STATUS ffx={ffxRequested} reset={reused} tag_hits={tagHits} ffx_block={ffxBlock ?? "-"} " +
                $"prep={prepRequested} floors={prepFloors} empty={emptyConditions} prep_block={prepBlock ?? "-"}");
            if (arg == "status") return;
            if (arg == "used ffx" && reused > 0 && ffxBlock == null) return;
            if (arg == "used prep" && prepFloors > 0 && emptyConditions > 0 && prepBlock == null) return;
            throw new InvalidOperationException("loadac status | used ffx | used prep (후보 사용량과 차단 사유 확인)");
        }
#endif
    }
}
