using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using ADOFAI;
using HarmonyLib;

namespace StutterFix
{
    internal static class LoadABPrepScratch
    {
        private const string Owner = "StutterFix.LoadABPrepScratch";
        private static readonly Guid SupportedGame = new Guid("fb63caec-cafd-4f16-b465-a2f54fd038b5");
        private static readonly MethodInfo FindAll = AccessTools.Method(typeof(List<LevelEvent>), nameof(List<LevelEvent>.FindAll));
        private static Harmony hooks;
        private static MethodInfo prep;
        private static string block = "disabled";
        private static long runs, floors, filters;
        private static bool requested, sitesReady;
        [ThreadStatic] private static Scratch current;

        internal sealed class Scratch
        {
            internal Dictionary<string, Tuple<int, float>> RepeatTags;
            internal string[] ConditionalTags;
            internal List<LevelEvent> Matches;
            internal int Floors, Filters;
        }

        internal struct Scope
        {
            internal Scratch Previous;
            internal bool Entered;
        }

        internal static void Configure(bool enabled)
        {
            if (enabled == requested) return;
            if (!enabled) { Uninstall(); return; }
            requested = true;
            block = "game_version";
            if (typeof(scnGame).Module.ModuleVersionId != SupportedGame)
            {
                Lg.I("LOADAB_PREP block=" + block);
                return;
            }

            prep = AccessTools.DeclaredMethod(typeof(scnGame), nameof(scnGame.PrepVfx),
                new[] { typeof(List<scrFloor>), typeof(int), typeof(List<LevelEvent>), typeof(bool) });
            try
            {
                if (prep == null) throw new MissingMethodException(nameof(scnGame.PrepVfx));
                block = PatchBlock();
                if (block != null)
                {
                    Lg.I("LOADAB_PREP block=" + block);
                    return;
                }
                hooks = new Harmony(Owner);
                hooks.Patch(prep, prefix: Hook(nameof(Begin), Priority.Last), finalizer: Hook(nameof(End), Priority.Last),
                    transpiler: Hook(nameof(Transpile), Priority.Last));
                block = sitesReady ? "waiting_for_play" : "prep_il";
                Lg.I("LOADAB_PREP block=" + block);
            }
            catch (Exception ex)
            {
                Uninstall();
                requested = true;
                block = "patch:" + ex.GetType().Name;
                Lg.I("LOADAB_PREP block=" + block);
            }
        }

        private static HarmonyMethod Hook(string name, int priority) =>
            new HarmonyMethod(typeof(LoadABPrepScratch), name) { priority = priority };

        internal static void Uninstall()
        {
            hooks?.UnpatchAll(Owner);
            hooks = null;
            requested = sitesReady = false;
            current = null;
            runs = floors = filters = 0;
            block = "disabled";
        }

        public static void Begin(List<LevelEvent> __2, bool __3, out Scope __state)
        {
            __state = new Scope { Previous = current, Entered = true };
            current = null;
            if (!ExitFix.PlayStarting) return;
            string reason = !sitesReady ? "prep_il" : !__3 || __2 == null ? "no_event_rebuild" : PatchBlock();
            if (reason == null) current = new Scratch();
            else
            {
                block = reason;
                Lg.I("LOADAB_PREP floors=0 filters=0 block=" + reason);
            }
        }

        public static void End(Scope __state, Exception __exception)
        {
            if (!__state.Entered) return;
            var used = current;
            current = __state.Previous;
            if (used == null) return;
            if (__exception == null && used.Floors > 0)
            {
                runs++;
                floors += used.Floors;
                filters += used.Filters;
            }
            block = __exception != null ? "prep_exception" : used.Floors == 0 ? "no_floor_work" : null;
            Lg.I($"LOADAB_PREP floors={used.Floors} filters={used.Filters} block={block ?? "-"}");
        }

        private static string PatchBlock()
        {
            // PrepVfx 앞뒤 훅은 같은 입력과 완료된 예약 목록을 본다. 임시 컬렉션에 닿는 것은
            // 본문과 FindAll 훅이다. FindAll 훅은 검색 결과를 읽거나 바꿀 수 있어 보존한다.
            try
            {
                var info = Harmony.GetPatchInfo(prep);
                if (info != null)
                    foreach (var patch in info.Transpilers)
                        if (HarmonyResolve.Method(patch)?.DeclaringType?.Assembly != typeof(LoadABPrepScratch).Assembly)
                            return "transpiler:" + patch.owner;
                var filterInfo = Harmony.GetPatchInfo(FindAll);
                return filterInfo != null && filterInfo.Owners.Count > 0 ? "findall_callback" : null;
            }
            catch (Exception ex) { return "patch_metadata:" + ex.GetType().Name; }
        }

        public static IEnumerable<CodeInstruction> Transpile(IEnumerable<CodeInstruction> source)
        {
            var il = source.ToList();
            var repeatCtor = typeof(Dictionary<string, Tuple<int, float>>).GetConstructor(Type.EmptyTypes);
            var dictionaries = il.Where(i => i.opcode == OpCodes.Newobj && Equals(i.operand, repeatCtor)).ToArray();
            var arrays = il.Where(i => i.opcode == OpCodes.Newarr && Equals(i.operand, typeof(string))).ToArray();
            var findCalls = il.Where(i => i.Calls(FindAll)).ToArray();
            sitesReady = dictionaries.Length == 1 && arrays.Length == 1 && findCalls.Length == 2;
            if (!sitesReady) return il;

            Replace(dictionaries[0], nameof(RepeatTags));
            Replace(arrays[0], nameof(ConditionalTags));
            foreach (var instruction in findCalls) Replace(instruction, nameof(Filter));
            return il;
        }

        private static void Replace(CodeInstruction instruction, string method)
        {
            instruction.opcode = OpCodes.Call;
            instruction.operand = AccessTools.Method(typeof(LoadABPrepScratch), method);
        }

        public static Dictionary<string, Tuple<int, float>> RepeatTags()
        {
            var s = current;
            if (s == null) return new Dictionary<string, Tuple<int, float>>();
            s.Floors++;
            // 큰 타일 하나의 버킷을 이후 작은 타일마다 비우는 비용을 피한다.
            if (s.RepeatTags == null || s.RepeatTags.Count > 128)
                s.RepeatTags = new Dictionary<string, Tuple<int, float>>();
            else s.RepeatTags.Clear();
            return s.RepeatTags;
        }

        public static string[] ConditionalTags(int length)
        {
            var s = current;
            if (s == null) return new string[length];
            if (s.ConditionalTags == null || s.ConditionalTags.Length != length)
                s.ConditionalTags = new string[length];
            else Array.Clear(s.ConditionalTags, 0, length);
            return s.ConditionalTags;
        }

        public static List<LevelEvent> Filter(List<LevelEvent> events, Predicate<LevelEvent> predicate)
        {
            var s = current;
            if (s == null || predicate == null || events == null) return events.FindAll(predicate);
            s.Filters++;
            // 두 FindAll 결과는 각각 즉시 열거되고 다음 FindAll 전에 수명이 끝난다.
            if (s.Matches == null || s.Matches.Count > 128) s.Matches = new List<LevelEvent>();
            else s.Matches.Clear();
            for (int i = 0; i < events.Count; i++)
            {
                LevelEvent ev = events[i];
                if (predicate(ev)) s.Matches.Add(ev);
            }
            return s.Matches;
        }

#if AUTOTEST
        internal static void Command(string arg)
        {
            if (arg != "status" && arg != "used") throw new ArgumentException("loadabprep status | used");
            Lg.I($"LOADAB_PREP_STATUS enabled={requested} sites={sitesReady} runs={runs} floors={floors} filters={filters} block={block ?? "-"}");
            if (arg == "used" && (block != null || floors == 0 || filters != floors * 2))
                throw new InvalidOperationException("LOADAB_PREP 후보 미사용 또는 호출 수 불일치");
        }
#endif
    }
}
