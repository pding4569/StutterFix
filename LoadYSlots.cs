using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using ADOFAI;
using HarmonyLib;

namespace StutterFix
{
    internal static partial class FfxReuse
    {
        private static bool loadYLazySlots, loadYReport;
        private static int loadYUsed, loadYPools, loadYCursors;
        private static string loadYBlock;
        private static MethodBase[] loadYGuard;

        private static void BeginLoadYSlots()
        {
            loadYLazySlots = false;
            loadYUsed = loadYPools = loadYCursors = 0;
            loadYReport = Main.Config.LoadYLazyEffectSlots;
            if (!loadYReport) return;

            loadYBlock = "effect_reuse_off";
            if (!inPass) return;
            loadYBlock = "safe_mode";
            if (Resilience.SafeMode) return;
            loadYBlock = "not_custom";
            if (!ADOBase.customLevel) return;
            loadYBlock = "shape";
            try
            {
                if (loadYGuard == null)
                {
                    var apply = AccessTools.Method(typeof(scnGame), "ApplyEventsToFloors",
                        new[] { typeof(List<scrFloor>), typeof(LevelData), typeof(scrLevelMaker), typeof(List<LevelEvent>) });
                    var applyEvent = AccessTools.Method(typeof(scnGame), "ApplyEvent");
                    var reset = AccessTools.Method(typeof(scrLevelMaker), "ResetFloor");
                    if (apply == null || applyEvent == null || reset == null) return;
                    var core = typeof(scnGame).GetMethods(AccessTools.all)
                        .Where(m => m.Name.Contains("<ApplyEventsToFloors>g__ApplyCoreEventsToFloors")).ToArray();
                    if (core.Length != 1) return;
                    loadYGuard = new MethodBase[] { apply, applyEvent, reset, core[0] };
                }
                string owner = Main.Entry.Info.Id;
                foreach (var method in loadYGuard)
                {
                    var info = Harmony.GetPatchInfo(method);
                    if (info == null) continue;
                    foreach (var patch in info.Transpilers)
                    {
                        if ((patch.owner == owner || patch.owner.StartsWith(owner + ".", StringComparison.Ordinal)) &&
                            patch.PatchMethod?.DeclaringType?.Assembly == typeof(FfxReuse).Assembly)
                            continue;
                        loadYBlock = "transpiler:" + method.Name + ":" + patch.owner;
                        return;
                    }
                }
                loadYBlock = "-";
                loadYLazySlots = true;
            }
            catch (Exception ex) { loadYBlock = "guard:" + ex.GetType().Name; }
        }

        private static void EndLoadYSlots(bool ok)
        {
            loadYLazySlots = false;
            if (loadYReport || Edition.AutoTest)
                Lg.I($"LOADY_USE candidate=lazy_effect_slots enabled={loadYReport} used={loadYUsed} slots={slots.Count} fresh={Fresh} reused={Reused} " +
                    $"saved_pool_dicts={loadYUsed - loadYPools} saved_cursor_dicts={loadYUsed - loadYCursors} block={(loadYReport ? loadYBlock : "off")} ok={ok}");
        }
    }
}
