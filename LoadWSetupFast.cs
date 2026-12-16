using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using ADOFAI;
using HarmonyLib;

namespace StutterFix
{
    internal static class LoadWSetupFast
    {
        private const string Owner = "StutterFix.loadw";
        private static readonly char[] Space = { ' ' };
        private static Harmony harmony;
        private static MethodInfo setup, getSprite;
        private static bool tagsEnabled, spritesEnabled;
        private static int revision, tagSites, spriteSites;
        private static string lastGate;
        [ThreadStatic] private static Scope scope;

        private struct Scope
        {
            internal bool Tags, Sprites;
            internal int Revision;
        }

        internal static void Configure(bool tags, bool sprites)
        {
            if (tags == tagsEnabled && sprites == spritesEnabled) return;
            Uninstall();
            if (!tags && !sprites) return;
            tagsEnabled = tags;
            spritesEnabled = sprites;
            try
            {
                setup = AccessTools.Method(typeof(scrDecoration), nameof(scrDecoration.Setup),
                    new[] { typeof(LevelEvent), typeof(bool).MakeByRefType(), typeof(bool) });
                getSprite = AccessTools.Method(typeof(TextureManager), nameof(TextureManager.GetOrAddSprite),
                    new[] { typeof(string), typeof(string), typeof(LoadResult).MakeByRefType() });
                harmony = new Harmony(Owner);
                harmony.Patch(setup, transpiler: Patch(nameof(PatchTags), Priority.Normal));
                if (sprites) harmony.Patch(getSprite, transpiler: Patch(nameof(PatchSprites), Priority.First));
                var end = Patch(nameof(EndScope), Priority.Last);
                harmony.Patch(AccessTools.Method(typeof(scnGame), nameof(scnGame.UpdateDecorationObjects), new[] { typeof(bool) }),
                    prefix: Patch(nameof(BeginLoad), Priority.Last), finalizer: end);
                harmony.Patch(AccessTools.Method(typeof(scnEditor), nameof(scnEditor.UpdateDecorationObject), new[] { typeof(LevelEvent) }),
                    prefix: Patch(nameof(BeginEdit), Priority.Last), finalizer: end);
                Lg.I($"LOADW_SETUP_PATCH tags={tagSites} sprite={spriteSites}");
            }
            catch (Exception ex)
            {
                Uninstall();
                Lg.I("LOADW_SETUP_PATCH 오류 " + ex);
            }
        }

        internal static void Uninstall()
        {
            tagsEnabled = spritesEnabled = false;
            Interlocked.Increment(ref revision);
            scope = default;
            tagSites = spriteSites = 0;
            lastGate = null;
#if AUTOTEST
            tagSplits = spriteHits = 0;
            blockedScopes = 0;
#endif
            var active = harmony;
            harmony = null;
            active?.UnpatchAll(Owner);
        }

        private static HarmonyMethod Patch(string name, int priority) => new HarmonyMethod(typeof(LoadWSetupFast), name) { priority = priority };

        private static void BeginLoad(scnGame __instance, bool reloadDecorations, out Scope __state)
        {
            __state = scope;
            scope = reloadDecorations && __instance == ADOBase.customLevel ? CheckScope() : default;
        }

        private static void BeginEdit(out Scope __state)
        {
            __state = scope;
            scope = CheckScope();
        }

        private static void EndScope(Scope __state) => scope = __state;

        private static Scope CheckScope()
        {
            int atStart = Volatile.Read(ref revision);
            string setupBlock = UnknownPatch(setup);
            string spriteBlock = spritesEnabled ? setupBlock ?? UnknownPatch(getSprite) : null;
            bool tags = tagsEnabled && tagSites != 0 && setupBlock == null;
            bool sprites = spritesEnabled && spriteSites != 0 && spriteBlock == null;
            string status = $"tags={tags} sprites={sprites} setup_block={setupBlock ?? "-"} sprite_block={spriteBlock ?? "-"}";
            if (status != lastGate) { lastGate = status; Lg.I("LOADW_SETUP_GATE " + status); }
#if AUTOTEST
            if (setupBlock != null || spriteBlock != null) blockedScopes++;
#endif
            return new Scope { Tags = tags, Sprites = sprites, Revision = atStart };
        }

        // Check fresh patch metadata at each synchronous entry. A wrapper rebuilt during an entry
        // runs our transpiler again and invalidates that scope before the next optimized operation.
        private static string UnknownPatch(MethodBase method)
        {
            try
            {
                var info = Harmony.GetPatchInfo(method);
                if (info == null) return null;
                // Prefix/postfix/finalizer of other mods see the same inputs and final state; only foreign
                // transpilers can change the IL our transpiler matches, so only those block the fast path.
                foreach (var group in new[] { info.Transpilers })
                    foreach (var p in group)
                    {
                        var type = HarmonyResolve.Method(p)?.DeclaringType;
                        if (type?.Assembly == typeof(LoadWSetupFast).Assembly && Allowed(type.Name)) continue;
                        return method.Name + "/" + p.owner + ":" + (type?.Name ?? "?");
                    }
                return null;
            }
            catch (Exception ex) { return method.Name + "/" + ex.GetType().Name; }
        }

        private static bool Allowed(string type) => type == nameof(LoadWSetupFast) || type == nameof(SetupCfpFix)
            || type == nameof(LoadFix) || type == nameof(ImageOffload) || type == nameof(ExitFix)
            || type == nameof(TightLate) || type == nameof(GpuDecoPlayer) || type == nameof(Dormancy)
            || type == "DecoBake" || type == "LiveDecoRenderer" || type == "SetupBench" || type == "StartProbe";

        private static bool FastTags() => scope.Tags && scope.Revision == Volatile.Read(ref revision);

        public static char[] TagSeparator()
        {
            if (!FastTags()) return new[] { ' ' };
#if AUTOTEST
            tagSplits++;
#endif
            return Space;
        }

        public static HashSet<string> MakeTags(string[] tags) => FastTags() && tags.Length == 0
            ? new HashSet<string> { "NO TAG" } : new HashSet<string>(tags);

        public static string[] RemovedTags(HashSet<string> old, string[] current)
        {
            // Except uses EqualityComparer<string>.Default even if the input set does not.
            if (!FastTags() || old.Count > 8 || current.Length > 8 || !ReferenceEquals(old.Comparer, EqualityComparer<string>.Default))
                return old.Except(current).ToArray();

            string[] removed = null;
            int count = 0;
            foreach (string tag in old)
            {
                if (Array.IndexOf(current, tag) >= 0) continue;
                if (removed == null) removed = new string[old.Count];
                removed[count++] = tag;
            }
            if (removed == null) return Array.Empty<string>();
            if (count != removed.Length) Array.Resize(ref removed, count);
            return removed;
        }

        public static void AddTagged(Dictionary<string, List<scrDecoration>> dict, string tag, scrDecoration deco)
        {
            if (!FastTags() || !ReferenceEquals(dict.Comparer, EqualityComparer<string>.Default))
            {
                if (!dict.ContainsKey(tag)) dict[tag] = new List<scrDecoration>();
                dict[tag].Add(deco);
                return;
            }
            if (!dict.TryGetValue(tag, out var list)) dict[tag] = list = new List<scrDecoration>();
            list.Add(deco);
        }

        public static IEnumerable<CodeInstruction> PatchTags(IEnumerable<CodeInstruction> instructions)
        {
            Interlocked.Increment(ref revision);
            tagSites = 0;
            var code = new List<CodeInstruction>(instructions);
            if (!tagsEnabled || UnknownPatch(setup) != null) return code;
            RewriteTags(code);
            return code;
        }

        private static void RewriteTags(List<CodeInstruction> code)
        {
            var split = AccessTools.Method(typeof(string), nameof(string.Split), new[] { typeof(char[]), typeof(StringSplitOptions) });
            var exceptString = typeof(Enumerable).GetMethods().Single(m => m.Name == nameof(Enumerable.Except) && m.GetParameters().Length == 2).MakeGenericMethod(typeof(string));
            var array = AccessTools.Method(typeof(Enumerable), nameof(Enumerable.ToArray)).MakeGenericMethod(typeof(string));
            var ctor = AccessTools.Constructor(typeof(HashSet<string>), new[] { typeof(IEnumerable<string>) });
            var tagsField = AccessTools.Field(typeof(scrDecoration), nameof(scrDecoration.tags));
            for (int i = 0; i < code.Count; i++)
            {
                if (i + 7 < code.Count && code[i].opcode == OpCodes.Ldc_I4_1 && code[i + 1].opcode == OpCodes.Newarr
                    && Equals(code[i + 1].operand, typeof(char)) && code[i + 2].opcode == OpCodes.Dup && code[i + 3].opcode == OpCodes.Ldc_I4_0
                    && code[i + 4].opcode == OpCodes.Ldc_I4_S && Convert.ToInt32(code[i + 4].operand) == ' '
                    && code[i + 5].opcode == OpCodes.Stelem_I2 && code[i + 6].opcode == OpCodes.Ldc_I4_1 && code[i + 7].Calls(split)
                    && NoEntries(code, i + 1, 5))
                {
                    Replace(code[i], nameof(TagSeparator));
                    Nop(code, i + 1, 5);
                    tagSites++;
                }
                else if (i >= 2 && i + 1 < code.Count && code[i].Calls(exceptString) && code[i + 1].Calls(array)
                    && Equals(code[i - 2].operand, tagsField) && NoEntries(code, i + 1, 1))
                {
                    Replace(code[i], nameof(RemovedTags));
                    Nop(code, i + 1, 1);
                    tagSites++;
                }
                else if (i > 0 && i + 1 < code.Count && code[i].opcode == OpCodes.Newobj && Equals(code[i].operand, ctor)
                    && code[i - 1].operand is LocalBuilder local && local.LocalType == typeof(string[])
                    && code[i + 1].opcode == OpCodes.Stfld && Equals(code[i + 1].operand, tagsField))
                {
                    Replace(code[i], nameof(MakeTags));
                    tagSites++;
                }
            }
            PatchRegistration(code);
        }

        private static void PatchRegistration(List<CodeInstruction> code)
        {
            var type = typeof(Dictionary<string, List<scrDecoration>>);
            int i = code.FindIndex(c => c.Calls(AccessTools.Method(type, "ContainsKey")));
            if (i < 2 || i + 10 >= code.Count) return;
            var branch = code[i + 1];
            var entry = SetupCfpFix.Labels(code[i + 6]);
            if ((branch.opcode != OpCodes.Brtrue && branch.opcode != OpCodes.Brtrue_S) || entry.Count != 1 || !entry.Contains(branch.operand)
                || code[i + 4].opcode != OpCodes.Newobj || !Equals(code[i + 4].operand, AccessTools.Constructor(typeof(List<scrDecoration>), Type.EmptyTypes))
                || !code[i + 5].Calls(AccessTools.PropertySetter(type, "Item")) || !code[i + 8].Calls(AccessTools.PropertyGetter(type, "Item"))
                || code[i + 9].opcode != OpCodes.Ldarg_0 || !code[i + 10].Calls(AccessTools.Method(typeof(List<scrDecoration>), "Add"))
                || !SameOperand(code, i - 2, i + 2, i + 6) || !SameOperand(code, i - 1, i + 3, i + 7)
                || !NoEntries(code, i, 6) || code[i + 6].blocks.Count != 0 || !NoEntries(code, i + 7, 4)) return;
            for (int j = 0; j < code.Count; j++)
                if (j != i + 1 && (Equals(code[j].operand, branch.operand) || code[j].operand is Label[] labels && Array.IndexOf(labels, (Label)branch.operand) >= 0)) return;
            entry.Clear();
            code[i].opcode = OpCodes.Ldarg_0;
            code[i].operand = null;
            Replace(branch, nameof(AddTagged));
            Nop(code, i + 2, 9);
            tagSites++;
        }

        public static bool CanReuseSprite(TextureManager holder)
        {
            bool allowed = scope.Sprites && scope.Revision == Volatile.Read(ref revision)
                && ReferenceEquals(holder.customSprites.Comparer, EqualityComparer<string>.Default);
#if AUTOTEST
            if (allowed) spriteHits++;
#endif
            return allowed;
        }

        public static IEnumerable<CodeInstruction> PatchSprites(IEnumerable<CodeInstruction> instructions, ILGenerator il)
        {
            Interlocked.Increment(ref revision);
            spriteSites = 0;
            var code = new List<CodeInstruction>(instructions);
            if (!spritesEnabled || UnknownPatch(setup) != null || UnknownPatch(getSprite) != null) return code;
            RewriteSpriteHit(code, il);
            return code;
        }

        private static void RewriteSpriteHit(List<CodeInstruction> code, ILGenerator il)
        {
            var type = typeof(Dictionary<string, TextureManager.CustomSprite>);
            var item = AccessTools.PropertyGetter(type, "Item");
            var modified = AccessTools.Field(typeof(TextureManager.CustomSprite), nameof(TextureManager.CustomSprite.fileLastModified));
            var inUse = AccessTools.Field(typeof(TextureManager.CustomSprite), nameof(TextureManager.CustomSprite.inUse));
            var dict = AccessTools.Field(typeof(TextureManager), nameof(TextureManager.customSprites));
            int i = code.FindIndex(c => c.Calls(item));
            int tail = code.Count - 14;
            if (i < 0 || i + 11 >= tail || !Equals(code[i + 1].operand, modified) || code[i + 1].opcode != OpCodes.Ldfld
                || !code[i + 3].Calls(AccessTools.Method(typeof(DateTime), "Compare", new[] { typeof(DateTime), typeof(DateTime) }))
                || code[i + 4].opcode != OpCodes.Ldc_I4_0 || code[i + 5].opcode != OpCodes.Ceq
                || (code[i + 6].opcode != OpCodes.Br && code[i + 6].opcode != OpCodes.Br_S)
                || code[i + 7].opcode != OpCodes.Ldc_I4_0 || code[i + 8].opcode != OpCodes.Ldc_I4_0 || code[i + 9].opcode != OpCodes.Ceq
                || !SetupCfpFix.Labels(code[i + 8]).Contains(code[i + 6].operand)
                || (code[i + 10].opcode != OpCodes.Brfalse && code[i + 10].opcode != OpCodes.Brfalse_S)
                || !SetupCfpFix.Labels(code[tail]).Contains(code[i + 10].operand)
                || !SuccessTail(code, tail, dict, item, inUse) || !NoEntries(code, i + 1, 1) || !NoEntries(code, i + 11, 1)
                || code[i + 10].blocks.Count != 0) return;

            var cached = il.DeclareLocal(typeof(TextureManager.CustomSprite));
            var reload = il.DefineLabel();
            SetupCfpFix.Labels(code[i + 11]).Add(reload);
            var useOriginal = new CodeInstruction(OpCodes.Brtrue, reload);
            code[i + 10].MoveLabelsTo(useOriginal);
            object success = code[i + 10].operand;
            code.RemoveAt(i + 10);
            code.InsertRange(i + 10, new[] {
                useOriginal,
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(LoadWSetupFast), nameof(CanReuseSprite))),
                new CodeInstruction(OpCodes.Brfalse, success),
                new CodeInstruction(OpCodes.Ldarg_3), new CodeInstruction(OpCodes.Ldc_I4_0), new CodeInstruction(OpCodes.Stind_I4),
                new CodeInstruction(OpCodes.Ldloc, cached), new CodeInstruction(OpCodes.Dup),
                new CodeInstruction(OpCodes.Ldc_I4_1), new CodeInstruction(OpCodes.Stfld, inUse), new CodeInstruction(OpCodes.Ret)
            });
            code.InsertRange(i + 1, new[] { new CodeInstruction(OpCodes.Dup), new CodeInstruction(OpCodes.Stloc, cached) });
            spriteSites = 1;
        }

        private static bool SuccessTail(List<CodeInstruction> c, int i, FieldInfo dict, MethodInfo item, FieldInfo inUse) =>
            c[i].opcode == OpCodes.Ldarg_3 && c[i + 1].opcode == OpCodes.Ldc_I4_0 && c[i + 2].opcode == OpCodes.Stind_I4
            && c[i + 3].opcode == OpCodes.Ldarg_0 && c[i + 4].opcode == OpCodes.Ldfld && Equals(c[i + 4].operand, dict)
            && c[i + 5].opcode == OpCodes.Ldarg_1 && c[i + 6].Calls(item) && c[i + 7].opcode == OpCodes.Ldc_I4_1
            && c[i + 8].opcode == OpCodes.Stfld && Equals(c[i + 8].operand, inUse) && c[i + 9].opcode == OpCodes.Ldarg_0
            && c[i + 10].opcode == OpCodes.Ldfld && Equals(c[i + 10].operand, dict) && c[i + 11].opcode == OpCodes.Ldarg_1
            && c[i + 12].Calls(item) && c[i + 13].opcode == OpCodes.Ret;

        private static bool SameOperand(List<CodeInstruction> c, int a, int b, int d)
        {
            var op = c[a].opcode;
            return (op == OpCodes.Ldloc || op == OpCodes.Ldloc_S || op == OpCodes.Ldloc_0 || op == OpCodes.Ldloc_1
                || op == OpCodes.Ldloc_2 || op == OpCodes.Ldloc_3) && op == c[b].opcode && op == c[d].opcode
                && Equals(c[a].operand, c[b].operand) && Equals(c[a].operand, c[d].operand);
        }

        private static bool NoEntries(List<CodeInstruction> code, int start, int count)
        {
            for (int i = start; i < start + count; i++)
                if (SetupCfpFix.Labels(code[i]).Count != 0 || code[i].blocks.Count != 0) return false;
            return true;
        }

        private static void Replace(CodeInstruction c, string name)
        {
            c.opcode = OpCodes.Call;
            c.operand = AccessTools.Method(typeof(LoadWSetupFast), name);
        }

        private static void Nop(List<CodeInstruction> code, int start, int count)
        {
            for (int i = start; i < start + count; i++) { code[i].opcode = OpCodes.Nop; code[i].operand = null; }
        }

#if AUTOTEST
        private static long tagSplits, spriteHits, blockedScopes;

        internal static void Check(string arg)
        {
            if (arg == "reset") { tagSplits = spriteHits = blockedScopes = 0; return; }
            Lg.I($"LOADW_SETUP_USE tags={tagSplits} sprite_hits={spriteHits} blocked_scopes={blockedScopes} {lastGate}");
            if (arg == "configured")
            {
                bool tags = Main.Config.LoadWSetupFast && Main.Config.LoadWSetupTags;
                bool sprites = Main.Config.LoadWSetupFast && Main.Config.LoadWSetupSpriteHits;
                bool tagsMatch = tags ? tagSites == 5 && tagSplits > 0 : tagSplits == 0;
                if (tagsMatch && sprites == (spriteHits > 0)) return;
                throw new InvalidOperationException("setupfast: 설정대로 가속 경로가 실행되지 않음");
            }
            bool ok = arg == "status" || arg == "tags" && tagSites == 5 && tagSplits > 0 && spriteHits == 0
                || arg == "sprites" && spriteHits > 0 && tagSplits == 0 || arg == "both" && tagSites == 5 && tagSplits > 0 && spriteHits > 0
                || arg == "fallback" && tagSplits == 0 && spriteHits == 0 && blockedScopes > 0;
            if (!ok) throw new InvalidOperationException("setupfast status | reset | configured | tags | sprites | both | fallback: 요청한 경로의 실행을 확인하지 못함");
        }
#endif
    }
}
