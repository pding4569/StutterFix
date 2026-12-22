using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using ADOFAI;
using HarmonyLib;
using UnityEngine.EventSystems;

namespace StutterFix
{
    // 편집기 levelEventsPanel 의 이벤트 종류별 PropertiesPanel.Init 을 처음 필요할 때까지 미룬다 (2026-12-22, 장면 전환 프레임 약 1.49 -> 0.96초).
    internal static class EditorPanelLazy
    {
        internal static bool Enabled = true;
        // 남은 패널을 한가할 때 채우기. 패널 하나가 5~60ms 라 편집기를 연 직후 16~82ms 프레임이 27~49개 생겨(HELLO·Arche) 기본 끔: 처음 보일 때만 만든다
        internal static bool IdleBuild = false;
        internal static long Deferred, DemandBuilt, IdleBuilt, ForcedBuilt, Discarded;
        private const string Owner = "StutterFix.EditorPanelLazy";
        private static readonly MethodInfo InspectorInit = AccessTools.DeclaredMethod(typeof(InspectorPanel), "Init");
        private static readonly MethodInfo Show = AccessTools.DeclaredMethod(typeof(InspectorPanel), "ShowPanel");
        private static readonly MethodInfo Get = AccessTools.DeclaredMethod(typeof(InspectorPanel), "GetPanelOfType");
        private static readonly MethodInfo PanelInit = AccessTools.DeclaredMethod(typeof(PropertiesPanel), "Init");
        private static readonly MethodInfo Render = AccessTools.DeclaredMethod(typeof(PropertiesPanel), "RenderControl");
        private static readonly MethodInfo Set = AccessTools.DeclaredMethod(typeof(PropertiesPanel), "SetProperties");
        private static readonly MethodBase[] Watched = { InspectorInit, Show, Get, PanelInit, Render, Set };
        private static Harmony harmony;
        private static Batch batch;
        private static bool conflict, draining, callSite;
        [ThreadStatic] private static Batch initializing;

        private sealed class Batch
        {
            internal InspectorPanel Inspector;
            internal readonly EditorPanelLazyQueue<PropertiesPanel, LevelEventInfo> Queue = new EditorPanelLazyQueue<PropertiesPanel, LevelEventInfo>();
            internal int Deferred, Demand, Idle, Forced, Discarded;
            internal readonly List<string> Eager = new List<string>();
            internal bool Complete, Reported;
        }

        private static HarmonyMethod Patch(string method) => new HarmonyMethod(typeof(EditorPanelLazy), method) { priority = Priority.First };

        internal static void Install()
        {
            if (harmony != null) return;
            conflict = false;
            callSite = false;
            harmony = new Harmony(Owner);
            try
            {
                if (Watched.Any(m => m == null)) throw new MissingMethodException("editor panel methods");
                harmony.Patch(InspectorInit, prefix: Patch(nameof(BeforeInspectorInit)), transpiler: Patch(nameof(DeferCall)), finalizer: Patch(nameof(AfterInspectorInit)));
                if (!callSite) throw new InvalidOperationException("InspectorPanel.Init call site");
                harmony.Patch(Show, prefix: Patch(nameof(BeforeShow)));
                harmony.Patch(Get, postfix: Patch(nameof(AfterGet)));
                foreach (var method in new[] { Set, Render, AccessTools.DeclaredMethod(typeof(PropertiesPanel), "SelectTab") })
                    harmony.Patch(method, prefix: Patch(nameof(BeforePanelUse)));

                Guard(AccessTools.PropertySetter(typeof(Persistence), "enableProEvents"));
                Guard(AccessTools.PropertySetter(typeof(RDC), "hideProEvents"));
                Guard(AccessTools.PropertySetter(typeof(RDC), "runningOnSteamDeck"));
                Guard(AccessTools.PropertySetter(typeof(Persistence), "language"));
                foreach (string name in new[] { "ChangeLanguage", "DownloadStringsFromWeb", "LoadLevelEditorFonts", "CleanEditorFontFallbacks" })
                    Guard(AccessTools.DeclaredMethod(typeof(RDString), name));
                harmony.Patch(AccessTools.DeclaredMethod(typeof(RDString), "Setup"), prefix: Patch(nameof(BeforeStringSetup)));
                Guard(AccessTools.PropertySetter(typeof(EventSystem), "current"));
                var localization = AccessTools.TypeByName("SA.GoogleDoc.Localization");
                Guard(AccessTools.DeclaredMethod(localization, "SetLanguage", new[] { typeof(UnityEngine.SystemLanguage) }));
                var localizationClient = AccessTools.TypeByName("SA.GoogleDoc.LocalizationClient");
                Guard(AccessTools.DeclaredMethod(localizationClient, "SetLanguage"));
                Guard(AccessTools.DeclaredMethod(localizationClient, "FillLocalizationDictionary"));

                // GCS.isDev has no setter. Guard its two non-constant inputs' game writers.
                Guard(AccessTools.DeclaredMethod(typeof(ADOStartup), "<Startup>g__InitializeSteamIntegration|1_8"));
                Guard(AccessTools.DeclaredMethod(typeof(ADOStartup), "<Startup>g__GetPlatform|1_1"));
                Guard(AccessTools.DeclaredMethod(typeof(ADOStartup), "SetupLevelEventsInfo"));
                Guard(AccessTools.DeclaredMethod(typeof(DiscordController), "<OnEnable>b__11_0"));
                CheckCompatibility();
                Lg.I("[편집기 패널] 이벤트 속성 패널은 처음 보일 때 만듦");
            }
            catch
            {
                Uninstall();
                throw;
            }
        }

        private static void Guard(MethodBase method)
        {
            if (method == null) throw new MissingMethodException("editor panel state guard");
            harmony.Patch(method, prefix: Patch(nameof(BeforeStateChange)));
        }

        private static bool CheckCompatibility()
        {
            if (conflict) return false;
            foreach (var method in Watched)
            {
                var patches = Harmony.GetPatchInfo(method);
                if (patches == null) continue;
                foreach (var p in AllPatches(patches))
                {
                    string owner = p.owner;
                    if (owner != null && owner.StartsWith("StutterFix", StringComparison.Ordinal)) continue;
                    if (Harmless(method, p) || !Foreign.Yield("편집기 패널 나중에 만들기", method, owner)) continue;
                    conflict = true;
                    Lg.I("[편집기 패널] 다른 모드 패치로 지연 생성 끔: " + method.DeclaringType.Name + "." + method.Name + " owner=" + owner);
                    FlushAll();
                    return false;
                }
            }
            return true;
        }

        private static IEnumerable<HarmonyLib.Patch> AllPatches(HarmonyLib.Patches p)
        {
            foreach (var x in p.Prefixes) yield return x;
            foreach (var x in p.Postfixes) yield return x;
            foreach (var x in p.Transpilers) yield return x;
            foreach (var x in p.Finalizers) yield return x;
        }

        // 패널 만들기와 상관없는 것으로 확인한 다른 모드 패치.
        // Quartz 3.0.8 KeyLimiter EnumToStringPatch: ShowPanel 안의 LevelEventType.ToString() 호출(제목 글자)만 자기 문자열 함수로 바꾸는 transpiler
        private static bool Harmless(MethodBase target, HarmonyLib.Patch p)
        {
            var pm = p.PatchMethod; var dt = pm?.DeclaringType;
            return target.Name == "ShowPanel" && pm.Name == "Transpiler" && dt != null
                && dt.FullName == "Quartz.Features.KeyLimiter.EnumToStringPatch" && p.owner == "quartz.feature.keylimiter";
        }

        private static IEnumerable<CodeInstruction> DeferCall(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            int count = code.Count(i => i.Calls(PanelInit));
            callSite = count == 1;
            if (callSite)
            {
                var instruction = code.First(i => i.Calls(PanelInit));
                instruction.opcode = OpCodes.Call;
                instruction.operand = AccessTools.DeclaredMethod(typeof(EditorPanelLazy), nameof(InitializeOrDefer));
            }
            return code;
        }

        private static void BeforeInspectorInit(InspectorPanel __instance, bool floorPanel, out object __state)
        {
            __state = initializing;
            initializing = null;
            if (!floorPanel) return;
            Forget(); // A second Init must never realize panels from the previous list.
            var editor = scnEditor.instance;
            if (!Enabled || !editor || !ReferenceEquals(editor.levelEventsPanel, __instance) || !CheckCompatibility()) return;
            batch = initializing = new Batch { Inspector = __instance };
        }

        private static Exception AfterInspectorInit(Exception __exception, object __state)
        {
            var current = initializing;
            initializing = (Batch)__state;
            if (current != null)
            {
                current.Complete = true;
                if (__exception != null && ReferenceEquals(batch, current)) Forget();
                else Report(current, "초기화");
            }
            return __exception;
        }

        // All shells, tabs and sub-tab groups are still made by the original InspectorPanel.Init.
        private static void InitializeOrDefer(PropertiesPanel panel, InspectorPanel inspector, LevelEventInfo info)
        {
            var current = initializing;
            if (current == null || !ReferenceEquals(current, batch) || !Enabled || conflict)
            {
                panel.Init(inspector, info);
                return;
            }
            string reason = EagerReason(info);
            if (reason != null)
            {
                current.Eager.Add(info?.name + ":" + reason);
                panel.Init(inspector, info);
                return;
            }
            panel.inspectorPanel = inspector;
            current.Queue.Add(panel, info);
            current.Deferred++;
            Deferred++;
        }

        internal static bool CanDefer(LevelEventInfo info) => EagerReason(info) == null;

        private static string EagerReason(LevelEventInfo info)
        {
            if (info?.propertiesInfo == null) return "missing-metadata";
            foreach (var property in info.propertiesInfo.Values)
            {
                // Exclude the entire kind even when the property is currently hidden/pro-only.
                if (property == null) return "missing-property";
                if (property.type == PropertyType.List) return "list-global";
                if (property.type == PropertyType.LongString) return "longtext-world-position";
                if (property.type == PropertyType.Array || property.type == PropertyType.NotAssigned) return "unsupported-control";
                if (property.type == PropertyType.Enum && property.enumType == typeof(ObjectDecorationType)) return "isDev";
                // This list is mutable and used while constructing filter labels.
                if (property.stringDropdown && property.name != "component" && property.name != "hitsound") return "mutable-or-unknown-dropdown";
                if (!Enum.IsDefined(typeof(PropertyType), property.type)) return "unknown-control";
            }
            return null;
        }

        private static void BeforeShow(InspectorPanel __instance, LevelEventType eventType)
        {
            var current = batch;
            if (current == null || !ReferenceEquals(current.Inspector, __instance)) return;
            if (!Enabled || !CheckCompatibility()) { FlushAll(); return; }
            foreach (var panel in __instance.panelsList)
                if (panel && panel.levelEventType == eventType) { Ensure(panel); return; }
        }

        private static void AfterGet(PropertiesPanel __result) => Ensure(__result);
        private static void BeforePanelUse(PropertiesPanel __instance) => Ensure(__instance);

        private static void Ensure(PropertiesPanel panel)
        {
            var current = batch;
            if (current == null || ReferenceEquals(panel, null) || !current.Queue.Contains(panel)) return;
            if (!Enabled || !CheckCompatibility()) { FlushAll(); return; }
            if (current.Queue.TryTake(panel, out var info)) Realize(current, panel, info, 0);
            Finish(current);
        }

        private static void Realize(Batch current, PropertiesPanel panel, LevelEventInfo info, int reason)
        {
            if (!panel || !current.Inspector)
            {
                current.Discarded++; Discarded++;
                return;
            }
            // The queue entry is already removed, including during RenderControl/SetProperties callbacks.
            panel.Init(current.Inspector, info);
            if (reason == 0) { current.Demand++; DemandBuilt++; }
            else if (reason == 1) { current.Idle++; IdleBuilt++; }
            else { current.Forced++; ForcedBuilt++; }
        }

        private static void BeforeStateChange() => FlushAll();
        private static void BeforeStringSetup() { if (!RDString.initialized) FlushAll(); }

        internal static void FlushAll()
        {
            var current = batch;
            if (current == null || draining) return;
            var editor = scnEditor.instance;
            if (!current.Inspector || !editor || !ReferenceEquals(editor.levelEventsPanel, current.Inspector)) { Forget(); return; }
            draining = true;
            try
            {
                while (ReferenceEquals(batch, current) && current.Queue.TryTakeNext(out var panel, out var info))
                    Realize(current, panel, info, 2);
                Finish(current);
            }
            finally { draining = false; }
        }

        internal static void Tick()
        {
            var current = batch;
            if (current == null) return;
            if (!current.Inspector) { Forget(); return; }
            if (current.Queue.Count == 0 || !current.Complete || draining) return;
            if (!IdleBuild) return;   // 처음 보일 때만 만든다. 호환 검사(GetPatchInfo 6번, 할당)를 매 프레임 하지 않는다: 만들 때·Init 때 검사한다
            try
            {
                if (!Enabled || !CheckCompatibility()) { FlushAll(); return; }
                var editor = scnEditor.instance;
                if (!editor || !ReferenceEquals(editor.levelEventsPanel, current.Inspector)) { Forget(); return; }
                if (Hitch.Playing || editor.isLoading || editor.playMode) return;
                long start = Stopwatch.GetTimestamp();
                // A panel is indivisible. Always attempt one, then stop at approximately 2 ms.
                do
                {
                    if (!current.Queue.TryTakeNext(out var panel, out var info)) break;
                    Realize(current, panel, info, 1);
                }
                while (ReferenceEquals(batch, current) && (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency < 2.0);
                Finish(current);
            }
            catch (Exception ex)
            {
                Enabled = false;
                Lg.I("[편집기 패널] 여유 시간 생성 실패, 지연 생성 끔: " + ex);
                FlushAll();
            }
        }

        private static void Finish(Batch current)
        {
            if (current.Queue.Count != 0) return;
            current.Queue.Clear();
            if (current.Complete && !current.Reported)
            {
                current.Reported = true;
                Report(current, "완료");
            }
        }

        private static void Report(Batch current, string phase)
        {
            Lg.I("[편집기 패널] " + phase + " 미룸=" + current.Deferred + " 필요=" + current.Demand + " 여유=" + current.Idle
                + " 강제=" + current.Forced + " 버림=" + current.Discarded + " 남음=" + current.Queue.Count
                + (phase == "초기화" ? " 즉시=[" + string.Join(",", current.Eager) + "]" : ""));
        }

        private static void Forget()
        {
            if (batch == null) return;
            batch.Discarded += batch.Queue.Count;
            Discarded += batch.Queue.Count;
            batch.Queue.Clear();
            if (!batch.Reported) Report(batch, "목록 폐기");
            batch = null;
        }

        internal static void Uninstall()
        {
            try { FlushAll(); }
            finally
            {
                harmony?.UnpatchAll(Owner);
                harmony = null;
                initializing = null;
                Forget();
            }
        }
    }
}
