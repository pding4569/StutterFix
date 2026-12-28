using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading.Tasks;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading;
using ADOFAI;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Experimental.Rendering;

namespace StutterFix
{
    // No hooks, scene callbacks, runner or native interfaces exist with the option off.
    internal static class ImageOffload
    {
        const string Owner = "StutterFix.ImageOffload";
        sealed class Entry
        {
            internal Texture2D Texture;
            internal string Key, Path, Excluded;
            internal double Last;
            internal double First = double.PositiveInfinity;   // earliest song time the image is needed again after a restart
            internal bool SeenBound;                            // bound at the last census: recheck rarely
            internal int Plan;                                  // plan that last described this texture
            internal int Width, Height;
            internal IntPtr Resource;
            internal IntPtr NativeTexture;
            internal bool Offered, Reclaimed, NeedsUpload;
            internal ImageOffloadRecord Record;
#if AUTOTEST
            internal byte[] VerifyHash;
            internal ulong VerifyXx;
            internal string Refilled = "kept";
            internal void VerifyHash_Clear() => VerifyHash = null;
#else
            internal void VerifyHash_Clear() { }
#endif
        }
        sealed class Replay : IDisposable
        {
            internal Exception Error;
            internal ulong Hash;
            internal ImageOffloadPngReplay.Payload Pixels;
            public void Dispose() => Pixels?.Dispose();
        }
        static Harmony hooks;
        static ImageOffloadRunner runner;
        static ImageOffloadDxgi dxgi;
        static Dictionary<Texture2D, ImageOffloadRecord> records;
        static Dictionary<Texture2D, Entry> entries;
        static Dictionary<string, int> excluded;
        static Queue<Entry> queue;
        static TextureManager holder;
        static volatile bool enabled;
        internal static bool RecordingEnabled => enabled;
        static bool roundFailed, force, verify, prepared, restoring, unsupportedReported, budgetAllows, gpuBlocked, budgetArmed;
        static float nextPoll;
        static double lastSong = double.NegativeInfinity;
        static long reclaimed, discarded, reloaded, safety, verified, different, sourceFallbacks;
        static double reloadMs, restoreMs;
        static double songMainMs, songMaxFrameMs, scanMaxMs;
        static Bindings bindings = default;
        struct Bindings
        {
            internal SpriteRenderer[] Sprites;
            internal SpriteMask[] Masks;
            internal Material[] Materials;
            internal Renderer[] Renderers;
            internal scrVisualDecoration[] Visuals;
        }

        static Bindings CaptureBindings(UnityEngine.Object[] decorations, bool combined, scrVisualDecoration[] visuals = null)
        {
            if (!combined)
                return new Bindings
                {
                    Sprites = Resources.FindObjectsOfTypeAll<SpriteRenderer>(),
                    Masks = Resources.FindObjectsOfTypeAll<SpriteMask>(),
                    Materials = Resources.FindObjectsOfTypeAll<Material>(),
                    Renderers = Resources.FindObjectsOfTypeAll<Renderer>(),
                    Visuals = Resources.FindObjectsOfTypeAll<scrVisualDecoration>()
                };

            // Resources includes inactive objects, prefab assets and objects in other scenes.
            // Keep that scope and the five separate passes of BoundTextures.
            var mats = Resources.FindObjectsOfTypeAll<Material>();
            PrepMark("bindings materials done");
            // The generic Unity API casts this same Object[] into a new typed array.
            // In the fast path, classify each renderer during that copy.
            var raw = visuals == null ? null : Resources.FindObjectsOfTypeAll(typeof(Renderer));
            var all = raw == null ? Resources.FindObjectsOfTypeAll<Renderer>() : new Renderer[raw.Length];
            PrepMark("bindings renderer search done");
            var sprites = new List<SpriteRenderer>();
            var masks = new List<SpriteMask>();
            for (int i = 0; i < all.Length; i++)
            {
                var renderer = raw == null ? all[i] : (Renderer)raw[i];
                if (raw != null) all[i] = renderer;
                if (renderer is SpriteRenderer sprite) sprites.Add(sprite);
                else if (renderer is SpriteMask mask) masks.Add(mask);
            }
            return new Bindings
            {
                Sprites = sprites.ToArray(),
                Masks = masks.ToArray(),
                Materials = mats,
                Renderers = all,
                Visuals = visuals ?? decorations.OfType<scrVisualDecoration>().ToArray()
            };
        }
        static IEnumerator<Texture> scan;
        static HashSet<Texture> scanBound;
        static int waitingTime, boundCount, liveOffers, rewinds, sceneChanges;
        static readonly IntPtr[] batch = new IntPtr[100];
        // Reclaimed textures whose content Windows discarded. They keep their lease record and are refilled before any use
        // (guards call Ensure) or ahead of time in the background. Survives plan changes; only disposal removes entries.
        static readonly Dictionary<Texture2D, Entry> dirty = new Dictionary<Texture2D, Entry>();
        static readonly List<Entry> dirtyOrder = new List<Entry>();
        static bool dirtyOrderStale;
        static readonly List<(Entry entry, Task<Replay> task)> inFlight = new List<(Entry, Task<Replay>)>();
        static float censusEnded = -1000;
        static long backgroundFills, syncFills, startFills;
        static double startFillMs;
        const double StartWindow = 15;   // images needed in the first seconds are refilled before a restart continues
        const double Ahead = 30;         // everything else comes back this long (song time) before its first use
        const int SongWorkers = 3;
        static int plan;
        static float nextAhead;
        static string reason = "off";

        // Turning the setting off stops new offers. Outstanding offers and discarded images are brought back lazily
        // (guards before use, background refill) and the hooks go away once nothing is left: refilling everything at once
        // took 98 s on PLUM MEGAMIX (2,637 discarded images). Unloading the mod (Shutdown) still restores synchronously.
        static bool draining;
        internal static void Configure(bool value)
        {
            if (value && draining) { draining = false; Lg.I("[offload] resumed"); return; }
            if (value == enabled) return;
            if (!value)
            {
                if (liveOffers > 0 || dirty.Count > 0 || inFlight.Count > 0)
                { draining = true; CancelPending(); Lg.I("[offload] draining: offered=" + liveOffers + " dirty=" + dirty.Count); return; }
                Shutdown(); return;
            }
            if (unsupportedReported) return;
            if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D11 || !SfNative.Ready
                || (SystemInfo.copyTextureSupport & CopyTextureSupport.Basic) == 0)
            { unsupportedReported = true; reason = "D3D11/readback/copy unavailable"; Lg.I("[offload] " + reason); return; }
            try
            {
                records = new Dictionary<Texture2D, ImageOffloadRecord>(); entries = new Dictionary<Texture2D, Entry>();
                excluded = new Dictionary<string, int>(); queue = new Queue<Entry>();
                hooks = new Harmony(Owner);
                Hook(typeof(scnGame), "PrepVfx", nameof(BeforePrepare), nameof(Prepared), new[] { typeof(List<scrFloor>), typeof(int), typeof(List<LevelEvent>), typeof(bool) });
                Hook(typeof(TextureManager), "LoadTexture", null, nameof(Loaded));
                Hook(typeof(TextureManager), "GetOrAddSprite", nameof(BeforeCache));
                Hook(typeof(TextureManager), "AddTexture", nameof(BeforeCache));
                foreach (var m in typeof(scrVisualDecoration).GetMethods().Where(x => x.Name == "SetSprite")) Patch(m, nameof(BeforeSprite));
                Hook(typeof(scrParticleDecoration), "SetSprite", nameof(BeforeSprite));
                Hook(typeof(scrCustomBackgroundSprite), "SetCustomBG", nameof(BeforeSprite));
                Hook(typeof(scrDecoration), "Setup", nameof(BeforeSetup));
                Hook(typeof(ffxMoveDecorationsPlus), "StartEffect", nameof(BeforeMove), args: new[] { typeof(scrPlanet) });
                Hook(typeof(FastMove), "ImageBlock", nameof(BeforeFastMove));
                Hook(typeof(LazySprite), "Defer", nameof(BeforeDeferred));
                // No UpdateShader hook: it runs for every visible decoration every frame (about 5% on Windflower), and it only
                // reads the texture already bound to the sprite renderer, which the census never offers. Setters are guarded above.
                // Restore before any alternate renderer starts reading/copying source
                // textures, including research activation during an existing round.
                Hook(typeof(DecoBake), "PrepareGpuLive", nameof(BeforeGpuOwner));
                Hook(typeof(DecoBake), "StartGpuLive", nameof(BeforeGpuOwner));
#if DEV || AUTOTEST
                Hook(typeof(LiveDecoRenderer), "Begin", nameof(BeforeGpuOwner));
                Hook(typeof(DecoGpu), "Command", nameof(BeforeGpuOwner));
                Hook(typeof(GpuSplit), "Command", nameof(BeforeGpuOwner));
#endif
                Hook(typeof(TextureManager.CustomSprite), "Dispose", nameof(BeforeDispose));
                Hook(typeof(TextureManager.CustomTexture), "Dispose", nameof(BeforeDispose));
                foreach (var pair in new[] {
                    (typeof(scrController), "QuitToMainMenu"),
                    (typeof(scrController), "LoadCustomLevel"),
                    (typeof(scnGame), "OnDestroy"),
                    (typeof(scnEditor), "OpenLevel"), (typeof(scnEditor), "QuitToMenu"),
                    })
                    foreach (var m in pair.Item1.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly).Where(x => x.Name == pair.Item2))
                        Patch(m, nameof(OnBoundary));
                Hook(typeof(scrVfxPlus), "ScrubToTime", nameof(OnScrub));
                foreach (var pair in new[] { (typeof(scnGame), "UpdateDecorationObjects"), (typeof(scnGame), "ApplyEventsToFloors"),
                    (typeof(scnEditor), "SwitchToEditMode"), (typeof(scnEditor), "Play") })
                    foreach (var m in pair.Item1.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly).Where(x => x.Name == pair.Item2))
                        Patch(m, nameof(OnReplan));
                Hook(typeof(scrController), "OnApplicationQuit", nameof(OnQuit));
                foreach (var pair in new[] { (typeof(scrController), "Restart"), (typeof(scrController), "ResetCustomLevel"), (typeof(scnGame), "ResetScene") })
                    foreach (var m in pair.Item1.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly).Where(x => x.Name == pair.Item2))
                        Patch(m, nameof(OnRestart));
                // At least these mandatory paths must exist; do not silently install a partial guard set.
                foreach (var pair in new[] { (typeof(scrController), "Restart"), (typeof(scrController), "ResetCustomLevel"),
                    (typeof(scrController), "QuitToMainMenu"), (typeof(scrController), "OnApplicationQuit"),
                    (typeof(scnEditor), "SwitchToEditMode"), (typeof(scnEditor), "Play"), (typeof(scnGame), "OnDestroy") })
                    if (AccessTools.Method(pair.Item1, pair.Item2) == null) throw new MissingMethodException(pair.Item1.Name + "." + pair.Item2);
                enabled = true; reason = "waiting for PrepVfx";
                var go = new GameObject("StutterFix.ImageOffload"); UnityEngine.Object.DontDestroyOnLoad(go);
                runner = go.AddComponent<ImageOffloadRunner>();
                Application.quitting += Quitting;
                UnityEngine.SceneManagement.SceneManager.activeSceneChanged += SceneChanged;
            }
            catch (Exception e) { reason = e.Message; Lg.I("[offload] disabled: " + reason); Shutdown(); }
        }
        static void Hook(Type type, string name, string prefix, string postfix = null, Type[] args = null)
        {
            var method = args == null ? AccessTools.Method(type, name) : AccessTools.Method(type, name, args);
            if (method == null) throw new MissingMethodException(type.Name + "." + name);
            hooks.Hook(method, prefix: prefix == null ? null : new HarmonyMethod(typeof(ImageOffload), prefix) { priority = Priority.First, before = new[] { "StutterFix" } },
                postfix: postfix == null ? null : new HarmonyMethod(typeof(ImageOffload), postfix) { priority = Priority.Last });
        }
        static void Patch(MethodBase method, string prefix) => hooks.Hook(method,
            prefix: new HarmonyMethod(typeof(ImageOffload), prefix) { priority = Priority.First, before = new[] { "StutterFix" } });
        internal static void RecordUpload(Texture2D texture, ImageOffloadRecord record)
        { if (enabled && texture) records[texture] = record; }
        static void Loaded(string filePath, Texture2D __result)
        {
            if (!__result || !records.TryGetValue(__result, out var record)) return;
            if (!string.Equals(filePath, record.Path, StringComparison.OrdinalIgnoreCase) || __result.width != record.Width
                || __result.height != record.Height || __result.format != TextureFormat.RGBA32 || __result.mipmapCount != 1)
                records.Remove(__result);
        }
        static bool GpuOwns => GpuDecoPlayer.Active
#if DEV || AUTOTEST
            || LiveDecoRenderer.Active || DecoGpu.Active || GpuSplit.Active
#endif
            ;
        static void BeforeGpuOwner()
        {
            if (!enabled) return;
            RestoreAll(true); CancelPending();   // another renderer reads source textures outside the guards
        }
        static void BeforePrepare() { CancelPending(); ClearPlan(); }
        static void Exclude(Entry entry, string why) { if (entry.Excluded == null) entry.Excluded = why; }
        static string ImageKey(ffxPlusBase fx) => fx is ffxMoveDecorationsPlus move && move.imageFilenameUsed ? move.targetImageFilename
            : fx is ffxCustomBackgroundPlus bg ? bg.filePath : null;
        static void ApplyDecorationPlan(UnityEngine.Object[] decorations, IEnumerable<scrParticleDecoration> particles)
        {
            foreach (scrDecoration d in decorations)
                if (d.sourceLevelEvent != null && d.sourceLevelEvent.TryGet<string>("decorationImage", out var first) && holder.customSprites.TryGetValue(first ?? "", out var fs)
                    && fs.texture && entries.TryGetValue(fs.texture, out var fe)) fe.First = 0;
            foreach (var p in particles)
            {
                var ev = p.sourceLevelEvent;
                if (ev != null && ev.TryGet<string>("decorationImage", out var key) && holder.customSprites.TryGetValue(key ?? "", out var s)
                    && s.texture && entries.TryGetValue(s.texture, out var e)) Exclude(e, "particle");
            }
        }
        // 이 장면에서는 어떤 이미지도 맡기지 않는다
        static bool SceneNever() => GpuOwns || scnEditor.instance != null || ADOBase.isBundleLevel || GCS.internalLevelName != null
            || ADOBase.isFreeroamScene || ADOBase.isCLS;
        internal static bool PlanSkip = true;
        internal static long PlansSkipped;
        // 내려놓을 수 있는 이미지가 조금뿐이면 계획을 세우지 않는다 (2026-12-26). 같은 칸을 합친 그림은 내려놓기 대상이 아니라서, 합치기를 놓친 몇 장만
        // 대상으로 남는다. 그 몇 장 때문에 효과·장식·장면 훑기가 통째로 돌았다: DD 2,735장 중 1~4장 때문에 매번 233ms, Arche 301장 중 1장이 남는 판만 215ms.
        internal static int PlanMinMB = 128;
        internal static long PlansSmall; static int smallCount; static double smallMB;
        static bool TooSmall()
        {
            smallCount = 0; smallMB = 0; double bytes = 0;
            foreach (var e in entries.Values) if (e.Excluded == null && e.Texture) { smallCount++; bytes += 4.0 * e.Width * e.Height; }
            smallMB = bytes / 1048576;
            return smallCount > 0 && smallMB < PlanMinMB;
        }
        static readonly Bindings noBindings = new Bindings
        { Sprites = new SpriteRenderer[0], Masks = new SpriteMask[0], Materials = new Material[0], Renderers = new Renderer[0], Visuals = new scrVisualDecoration[0] };
        static void ApplySceneExclusions()
        {
            if (scnGame.instance.custBG?.baseSprite?.texture && entries.TryGetValue(scnGame.instance.custBG.baseSprite.texture, out var bgEntry)) Exclude(bgEntry, "background");
            foreach (var texture in holder.customTextures.Values)
                if (texture?.texture && entries.TryGetValue(texture.texture, out var e)) Exclude(e, "custom-texture-alias");
            bool foreignSetter = new[] { typeof(scrVisualDecoration), typeof(scrParticleDecoration), typeof(scrCustomBackgroundSprite), typeof(ffxMoveDecorationsPlus) }
                .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                .Where(m => m.Name.StartsWith("Set", StringComparison.Ordinal) || m.Name == "StartEffect")
                .Any(m => Foreign.Blocks("이미지 맡기기", m));
            if (foreignSetter) foreach (var e in entries.Values) Exclude(e, "foreign-setter");
            // GPU batching can retain independent texture bindings outside the game setters.
            if (SceneNever())
                foreach (var e in entries.Values) Exclude(e, "editor-bundle-GPU-renderer");
        }
        static void FillExclusionTable(Dictionary<string, int> table)
        {
            table.Clear();
            foreach (var e in entries.Values)
                if (e.Excluded != null) { table.TryGetValue(e.Excluded, out int n); table[e.Excluded] = n + 1; }
        }

        [Conditional("AUTOTEST")]
        static void PrepMark(string phase)
        {
#if AUTOTEST
            if (LoadTl.PrepPhases) LoadTl.Mark("ImageOffload.Prepared " + phase);
#endif
        }

        static Dictionary<string, Entry> RegisterSprites(bool indexKeys)
        {
            var sprites = holder.customSprites;
            var byKey = indexKeys ? new Dictionary<string, Entry>(sprites.Count, sprites.Comparer) : null;
            foreach (var kv in sprites)
            {
                // Let the original lookup handle a malformed cache row if an event uses it.
                if (kv.Value == null) { byKey = null; continue; }
                var t = kv.Value.texture; if (!t) continue;
                if (!entries.TryGetValue(t, out var e)) entries.Add(t, e = new Entry { Texture = t, Key = kv.Key, Width = t.width, Height = t.height, Plan = plan });
                else if (e.Plan == plan) Exclude(e, "aliased-key");
                else { e.Plan = plan; e.Key = kv.Key; e.Excluded = null; e.Last = 0; e.First = double.PositiveInfinity; e.SeenBound = false; }
                records.TryGetValue(t, out e.Record); e.Path = e.Record?.Path;
                if (t.format != TextureFormat.RGBA32 || t.mipmapCount != 1 || t.isReadable) Exclude(e, "format-mip-readable");
                if (e.Path == null || !e.Path.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) Exclude(e, "no-PNG-provenance");
                if (e.Excluded == null && e.NativeTexture == IntPtr.Zero) e.NativeTexture = t.GetNativeTexturePtr();
                byKey?.Add(kv.Key, e);
            }
            return byKey;
        }

        static bool TryImageEntry(string key, Dictionary<string, Entry> byKey, out Entry entry)
        {
            entry = null;
            if (byKey != null) return byKey.TryGetValue(key, out entry);
            return holder.customSprites.TryGetValue(key, out var sprite) && sprite.texture && entries.TryGetValue(sprite.texture, out entry);
        }

        // ── 다시 하기 재사용 (2026-12-22) ──
        // 게임 화면 다시 하기는 맵을 다시 읽지 않아 타일 효과·이벤트·장식 객체가 그대로다. 그런데 계획을 매번 처음부터 만들었다
        // (DD 다시 하기 242ms: 효과 20만 개 훑기 115ms, 장면 전체 장식 찾기 96ms). 계획에 실제로 쓰이는 것은 이미지 이름이 있는 효과와
        // 태그가 붙은 이미지 이벤트뿐이라, 지난 계획 때 그 목록(순서 그대로)을 기억해 두고, 다음에는 효과 객체 순서가 모두 같은지(참조 비교)만
        // 확인한 뒤 그 목록에만 원래 판정을 다시 한다(판정은 효과의 지금 값으로). 맵을 다시 읽거나(LevelGen) 편집기면 처음부터.
        internal static bool PlanReuse = true; internal static int LevelGen, PlanReused, PlanReuseMiss;
        static int ruGen = -1; static List<scrFloor> ruFloors; static ffxPlusBase[] ruAll; static ffxPlusBase[] ruKeyed;
        static List<LevelEvent> ruEvents; static int ruEventsCount; static string[] ruTagged;
        static UnityEngine.Object[] ruDecos; static scrDecorationManager ruMgr; static int ruMgrCount;
        static bool reuseUse, reuseDecos;
#if AUTOTEST
        internal static int PlanReuseVerified, PlanReuseDiff; internal static bool PlanReuseVerify = false;   // 시험 빌드 대조(다름 0 확인됨). 켜 두면 시험 빌드의 열기 시간을 부풀려(DD 약 0.4초) 기본 끔, sfield 로 켬
#endif
        static bool ReuseValid(List<scrFloor> floors)
        {
            if (!PlanReuse || ruGen != LevelGen || scnEditor.instance != null || !ReferenceEquals(ruFloors, floors) || ruAll == null) return false;
            var evs = scnGame.instance?.events;
            if (!ReferenceEquals(evs, ruEvents) || evs == null || evs.Count != ruEventsCount) return false;
            int i = 0, n = ruAll.Length;
            foreach (var floor in floors)
            {
                var list = floor.plusEffects; if (list == null) return false;
                int c = list.Count; if (i + c > n) return false;
                for (int k = 0; k < c; k++) if (!ReferenceEquals(list[k], ruAll[i + k])) return false;
                i += c;
            }
            return i == n;
        }
        static void UseOne(ffxPlusBase fx, string key, Dictionary<string, Entry> byKey, bool fast, HashSet<ffxPlusBase> scheduled,
            HashSet<LevelEvent> sourceEvents, Dictionary<string, bool> particleTags, Dictionary<List<string>, bool> particleLists)
        {
            if (!TryImageEntry(key, byKey, out var e)) return;
            // Negative offsets can delay dispatch. Keep the later of the
            // nominal start and the actual queue threshold conservatively.
            e.Last = Math.Max(e.Last, Math.Max(fx.startTime, fx.startTime - fx.startEffectOffset));
            e.First = Math.Min(e.First, Math.Min(fx.startTime, fx.startTime - fx.startEffectOffset));
            if (double.IsNaN(e.Last) || double.IsInfinity(e.Last)) Exclude(e, "invalid-time");
            var source = fx.sourceLevelEvent;
            if (source == null) Exclude(e, "no-source-event");
            else if (!sourceEvents.Add(source)) Exclude(e, "repeat");
            if (!fast)
            {
                string tag = null; source?.TryGet<string>("eventTag", out tag);
                if (!ImageOffloadPolicy.Ordered(scheduled.Contains(fx), fx.runManually, fx.runOnHit,
                    fx.conditionalInfo == null || fx.conditionalInfo.Any(x => x), tag)) Exclude(e, "unordered-tag-conditional-manual");
            }
            else if (e.Excluded == null)
            {
                bool ordered = ImageOffloadPolicy.Ordered(scheduled.Contains(fx), fx.runManually, fx.runOnHit,
                    fx.conditionalInfo == null || Array.IndexOf(fx.conditionalInfo, true) >= 0, null);
                if (!ordered || source.TryGet<string>("eventTag", out var tag) && !string.IsNullOrWhiteSpace(tag))
                    Exclude(e, "unordered-tag-conditional-manual");
            }
            if (fx is ffxCustomBackgroundPlus) Exclude(e, "background");
            // Populate the signature cache even for excluded entries: the first
            // move for a signature supplies its value for all subsequent moves.
            if (fx is ffxMoveDecorationsPlus move && TargetsParticle(move, particleTags, particleLists)) Exclude(e, "particle");
        }
        static void ApplyUsePlan(List<scrFloor> floors, Dictionary<string, Entry> byKey)
        {
            reuseUse = ReuseValid(floors);
#if AUTOTEST
            if (reuseUse && PlanReuseVerify)
            {
                var before = entries.Values.Select(x => (x, x.Excluded, x.First, x.Last)).ToArray();
                ApplyUsePlanCore(floors, byKey, true);
                var reused = entries.Values.ToDictionary(x => x, x => (x.Excluded, x.First, x.Last));
                foreach (var b in before) { b.x.Excluded = b.Excluded; b.x.First = b.First; b.x.Last = b.Last; }
                ApplyUsePlanCore(floors, byKey, false);
                int diff = 0;
                foreach (var x in entries.Values)
                    if (!reused.TryGetValue(x, out var r) || r.Excluded != x.Excluded || !r.First.Equals(x.First) || !r.Last.Equals(x.Last)) diff++;
                PlanReuseVerified++; PlanReuseDiff += diff;
                Lg.I("[offload] (시험) 다시 하기 계획 재사용 대조: 이미지 " + entries.Count + "개, 다름 " + diff);
                PlanReused++;
                return;
            }
#endif
            ApplyUsePlanCore(floors, byKey, reuseUse);
            if (reuseUse) PlanReused++; else PlanReuseMiss++;
        }
        static void ApplyUsePlanCore(List<scrFloor> floors, Dictionary<string, Entry> byKey, bool reuse)
        {
            bool fast = byKey != null;
            var effects = scrVfxPlus.instance.effects;
            var scheduled = fast ? new HashSet<ffxPlusBase>() : new HashSet<ffxPlusBase>(effects);
            if (fast)
                foreach (var fx in effects)
                    if (!string.IsNullOrEmpty(ImageKey(fx))) scheduled.Add(fx);
            var particleTags = new Dictionary<string, bool>();
            var particleLists = fast ? new Dictionary<List<string>, bool>() : null;
            var sourceEvents = new HashSet<LevelEvent>();
            if (reuse)
                foreach (var fx in ruKeyed) UseOne(fx, ImageKey(fx), byKey, fast, scheduled, sourceEvents, particleTags, particleLists);
            else
            {
                var all = new List<ffxPlusBase>(ruAll?.Length ?? 1024); var keyed = new List<ffxPlusBase>();
                foreach (var floor in floors)
                foreach (var fx in floor.plusEffects)
                {
                    all.Add(fx);
                    string key = ImageKey(fx);
                    if (string.IsNullOrEmpty(key)) continue;
                    keyed.Add(fx);
                    UseOne(fx, key, byKey, fast, scheduled, sourceEvents, particleTags, particleLists);
                }
                ruAll = all.ToArray(); ruKeyed = keyed.ToArray(); ruFloors = floors;
            }
            PrepMark("effects done");
            // Source events also exclude tagged keys even if a repeat/input/conditional
            // removed their component from the chronological queue during preparation.
            if (reuse)
                foreach (var key in ruTagged)
                {
                    if (!TryImageEntry(key, byKey, out var e) || fast && e.Excluded != null) continue;
                    Exclude(e, "unordered-tag-conditional-manual");
                }
            else
            {
                var tagged = new List<string>();
                var evs = scnGame.instance.events;
                foreach (var ev in evs)
                {
                    if (!ev.TryGet<string>("decorationImage", out var key) || string.IsNullOrEmpty(key)) continue;
                    if (!ev.TryGet<string>("eventTag", out var tag) || string.IsNullOrWhiteSpace(tag)) continue;
                    tagged.Add(key);
                    if (!TryImageEntry(key, byKey, out var e) || fast && e.Excluded != null) continue;
                    Exclude(e, "unordered-tag-conditional-manual");
                }
                ruTagged = tagged.ToArray(); ruEvents = evs; ruEventsCount = evs.Count; ruGen = LevelGen;
            }
            PrepMark("events done");
        }

        static bool TargetsParticle(ffxMoveDecorationsPlus move, Dictionary<string, bool> signatures, Dictionary<List<string>, bool> lists)
        {
            var tags = move.targetTags;
            // The game's concrete List<string> uses reference equality. Keep the
            // legacy signature (including its collisions) across different lists.
            bool concrete = lists != null && tags?.GetType() == typeof(List<string>);
            bool memo = concrete && tags.Count > 1;
            if (memo && lists.TryGetValue(tags, out bool cached)) return cached;
            string signature = concrete && tags.Count <= 1 ? (tags.Count == 0 ? "" : tags[0] ?? "") : string.Join("\0", tags);
            if (!signatures.TryGetValue(signature, out bool hasParticle))
                signatures[signature] = hasParticle = move.decManager.GetTaggedDecorations(tags).Any(d => d is scrParticleDecoration);
            if (memo) lists.Add(tags, hasParticle);
            return hasParticle;
        }

        static UnityEngine.Object[] BuildPlan(List<scrFloor> floors, Dictionary<string, Entry> byKey, ref bool combined,
            out scrVisualDecoration[] visuals, bool checkLoadR = false)
        {
            ApplyUsePlan(floors, byKey);
            bool fast = byKey != null && combined;
            var mgrNow = scrDecorationManager.instance; int mgrCount = mgrNow == null ? -1 : mgrNow.allDecorations.Count;
            reuseDecos = fast && reuseUse && ruDecos != null && ReferenceEquals(mgrNow, ruMgr) && mgrCount == ruMgrCount;
            UnityEngine.Object[] decorations = reuseDecos ? ruDecos : fast ? Resources.FindObjectsOfTypeAll(typeof(scrDecoration))
                : Resources.FindObjectsOfTypeAll<scrDecoration>();
#if AUTOTEST
            if (reuseDecos && PlanReuseVerify)
            {
                var fresh = new HashSet<UnityEngine.Object>(Resources.FindObjectsOfTypeAll(typeof(scrDecoration)));
                int dd = fresh.Count == ruDecos.Length ? ruDecos.Count(o => !fresh.Contains(o)) : Math.Abs(fresh.Count - ruDecos.Length) + 1000000;
                PlanReuseDiff += dd;
                Lg.I("[offload] (시험) 다시 하기 장식 목록 재사용 대조: " + ruDecos.Length + "개, 다름 " + dd);
            }
#endif
            if (fast) { ruDecos = decorations; ruMgr = mgrNow; ruMgrCount = mgrCount; }
            PrepMark("decorations search done");
#if AUTOTEST
            if (checkLoadR && LoadRAudit.Check && !AuditDecorationPlan(decorations)) combined = false;
#endif
            visuals = null;
            if (fast && combined)
            {
                // First and Excluded are independent fields. Each particle applies
                // the same reason, so the two legacy passes can share a traversal.
                var found = new List<scrVisualDecoration>();
                foreach (scrDecoration d in decorations)
                {
                    if (d is scrVisualDecoration visual) found.Add(visual);
                    if (d.sourceLevelEvent != null && d.sourceLevelEvent.TryGet<string>("decorationImage", out var key)
                        && byKey.TryGetValue(key ?? "", out var e))
                    {
                        e.First = 0;
                        if (d is scrParticleDecoration) Exclude(e, "particle");
                    }
                }
                visuals = found.ToArray();
            }
            else ApplyDecorationPlan(decorations, combined ? decorations.OfType<scrParticleDecoration>() : Resources.FindObjectsOfTypeAll<scrParticleDecoration>());
            PrepMark("decoration plan done");
            ApplySceneExclusions();
            PrepMark("scene exclusions done");
            return decorations;
        }

        static void Prepared(List<scrFloor> __0)
        {
            if (!enabled || draining || __0 == null) return;
#if AUTOTEST
            long start = LoadRAudit.Start();
#endif
            try
            {
                holder = scnGame.instance?.imgHolder;
                if (holder == null) return;
                plan++;
                roundFailed = false; prepared = false; force = false; budgetAllows = false; budgetArmed = false; gpuBlocked = false; sharedPolls = spillPolls = syncLogged = fillLogged = 0; loggedActive = loggedCensus = loggedOffers = false; lastSong = double.NegativeInfinity;
                songMainMs = songMaxFrameMs = scanMaxMs = 0;
                bool fast = Main.Config?.LoadXOffloadPrepFast == true;
                bool audit = false;
#if AUTOTEST
                audit = prepCheckArmed;
                if (audit) { prepCheckArmed = false; prepCheckResult = "incomplete"; }
#endif
                var byKey = RegisterSprites(fast || audit);
                PrepMark("sprites done");
                // 편집기에서는 마지막에 모든 이미지를 빼므로(SceneNever) 이벤트 계획과 장면 전체 훑기를 아무도 쓰지 않는다.
                // 맵의 이미지가 모두 대상 밖(압축본 등)일 때도 같다. 재생할 때마다 DD 335ms, Lost Requiem 233ms 였다(2026-12-20 표본).
                if (PlanSkip && !audit && SceneNever()) foreach (var e in entries.Values) Exclude(e, "editor-bundle-GPU-renderer");
                if (TooSmall() && PlanSkip && !audit) { PlansSmall++; foreach (var e in entries.Values) Exclude(e, "too-few-to-matter"); }
                bool skipPlan = PlanSkip && !audit && !entries.Values.Any(e => e.Excluded == null && e.Texture);
#if AUTOTEST
                if (LoadRAudit.Check) skipPlan = false;
#endif
                if (skipPlan) PlansSkipped++;
                bool combined = Main.Config?.LoadROffload == true;
                UnityEngine.Object[] decorations = null;
                scrVisualDecoration[] visuals = null;
#if AUTOTEST
                PrepComparison comparison = null;
                if (audit)
                    comparison = ComparePrepPlans(__0, byKey, fast, ref combined, out decorations, out visuals);
                else
#endif
                if (!skipPlan)
                    decorations = BuildPlan(__0, fast ? byKey : null, ref combined, out visuals, checkLoadR: true);
                censusEnded = -1000; nextAhead = 0;
                FillExclusionTable(excluded);
                // An offer kept from the previous run whose image this plan cannot reason about comes back now.
                foreach (var e in entries.Values.Where(e => e.Excluded != null && e.Texture).ToArray()) Ensure(e.Texture);
                // Enumeration/allocation belongs to map preparation, never song Tick.
#if AUTOTEST
                if (comparison != null)
                    bindings = ComparePrepBindings(comparison, combined);
                else
#endif
                    bindings = skipPlan ? noBindings : CaptureBindings(decorations, combined, visuals);
                PrepMark("bindings done");
#if AUTOTEST
                if (LoadRAudit.Check)
                {
                    var other = CaptureBindings(decorations, !combined);
                    bool same = AuditBindings(combined ? other : bindings, combined ? bindings : other);
                    if (combined && !same) bindings = other;
                }
#endif
                // An unsuccessful GPU preparation (e.g. DD support < 50%) owns
                // nothing and must not leave the offload gate latched closed.
                gpuBlocked = GpuOwns;
                prepared = !gpuBlocked; nextPoll = 0; reason = "prepared";
                Lg.I("[offload] " + (skipPlan ? "계획 건너뜀 " : "계획 세움 ") + "대상 " + smallCount + "장 " + smallMB.ToString("F0") + "MB, " + Status());
            }
            catch (Exception e) { Fail(e); }
#if AUTOTEST
            finally { LoadRAudit.End("offload.prepared", start); }
#endif
        }
        static void BeforeCache(TextureManager __instance, string key)
        {
            if (__instance.customSprites.TryGetValue(key ?? "", out var s)) Ensure(s?.texture);
            if (__instance.customTextures.TryGetValue(key ?? "", out var t)) Ensure(t?.texture);
        }
        static void BeforeSprite(object __0)
        {
            if (__0 is TextureManager.CustomSprite cs) Ensure(cs.texture);
            else if (__0 is Sprite sprite) Ensure(sprite.texture);
        }
        static long setups;
        static void BeforeSetup() { setups++; if (prepared) Replan(); }   // 장식마다 불린다: 함수 이름으로 세면 Arche 열기에 약 0.1초(MethodBase 넣기 + 이름 잇기)
        static void BeforeMove(ffxMoveDecorationsPlus __instance) => GuardMove(__instance);
        static void BeforeFastMove(ffxMoveDecorationsPlus __0) => GuardMove(__0);
        static void GuardMove(ffxMoveDecorationsPlus fx)
        {
            if (scanBound == null && liveOffers == 0 && dirty.Count == 0) return;   // 내놓은 이미지가 없으면 되찾을 것도 없다
            var images = scrDecorationManager.instance?.imageHolder;
            if (fx.imageFilenameUsed && images != null && images.customSprites.TryGetValue(fx.targetImageFilename ?? "", out var sprite)) Ensure(sprite?.texture);
        }
        // 효과 하나가 장식 수천 개에 같은 이미지를 미룬다. 효과가 도는 동안에는 내보내기·훑기가 끼어들 수 없으므로 같은 이미지는 한 번이면 된다
        static TextureManager.CustomSprite deferredLast; static long deferredRun = -1;
        static void BeforeDeferred(TextureManager.CustomSprite __1)
        {
            if (FastMove.Running && deferredRun == FastMove.Effects && ReferenceEquals(deferredLast, __1)) return;
            deferredLast = __1; deferredRun = FastMove.Effects; Ensure(__1?.texture);
        }
        static void BeforeDispose(object __instance)
        {
            if (quitting) return;
            Texture2D texture = (__instance as TextureManager.CustomSprite)?.texture ?? (__instance as TextureManager.CustomTexture)?.texture;
            if (texture && entries.TryGetValue(texture, out var entry) && entry.Offered) { Reclaim(entry); entry.VerifyHash_Clear(); entry.Offered = false; liveOffers--; ImageOffloadDxgi.Drop(entry.Resource); entry.Resource = IntPtr.Zero; }
            if (texture) { dirty.Remove(texture); dirtyOrderStale = true; records.Remove(texture); }
        }
        static void Boundary() { RestoreAll(); prepared = false; CancelPending(); }    // map unload
        static void Replan() { prepared = false; CancelPending(); }                     // same map, new schedule
        static readonly Dictionary<string, long> boundaryCalls = new Dictionary<string, long>();
        static void Count(MethodBase m)
        { if (m == null) return; string k = m.DeclaringType.Name + "." + m.Name; boundaryCalls.TryGetValue(k, out long n); boundaryCalls[k] = n + 1; }
        static void OnBoundary(MethodBase __originalMethod) { Count(__originalMethod); Boundary(); }
        static void OnReplan(MethodBase __originalMethod) { Count(__originalMethod); Replan(); }
        static void OnScrub(MethodBase __originalMethod) { Count(__originalMethod); CancelPending(); lastSong = double.NegativeInfinity; }
        static void SceneChanged(UnityEngine.SceneManagement.Scene a, UnityEngine.SceneManagement.Scene b) { sceneChanges++; Boundary(); }
        static bool quitting;
        static void Quitting() => quitting = true;
        static void OnQuit() => quitting = true;
        static void OnRestart(MethodBase __originalMethod)
        {
            Count(__originalMethod); Replan(); lastSong = double.NegativeInfinity;
            ReclaimDue(StartWindow, 0, true);  // one render-thread round trip
            FillDirty(StartWindow);   // parallel decode, before the decorations are set up again one by one
        }
        // Needed again: first use inside the window and not already past its last use (those stay offered).
        static bool Upcoming(Entry e, double before, double song) => e.First <= before && !ImageOffloadPolicy.Due(e.Last, song);
        static bool Ahead_ => Main.Config != null && Main.Config.ImageOffloadAhead;
#if AUTOTEST
        static long VerifySkipped => verifySkipped;
#else
        static long VerifySkipped => 0;
#endif
        internal static bool NeedsMonitor => enabled && !draining && (Ahead_ || Tight);
        // 맵을 연 뒤 게임 전용 VRAM 이 80% 넘게 찬 맵: 공유(시스템 램)로 밀린 양도 본다.
        // DDONGSSADA(12-13, 압축 켬): 맵 연 뒤 공유 2.7GB 인데 DXGI 사용량은 예산 아래라 다 쓴 그림 내리기가 362초에야 켜졌고,
        // 그 전 33·51·147·183초에 30~42ms(두 판 같은 자리). 다 쓴 그림만 내리므로 되감기 전에는 다시 올릴 일이 없다.
        static string tightLevel;
        static bool Tight => tightLevel != null && tightLevel == VramGuard.Level;
        internal static void NoteOpen(float gameMB)
        {
            long total = SystemInfo.graphicsMemorySize;
            tightLevel = enabled && total > 0 && gameMB >= total * 0.80f ? VramGuard.Level : null;
        }
        static int spillPolls;
        static bool SpillPressure()
        {
            spillPolls = Tight && SystemMonitor.SharedGameMB > 1024 ? spillPolls + 1 : 0;
            return spillPolls >= 3;
        }
        // DXGI CurrentUsage can stay under Budget while the process holds gigabytes in system memory
        // (PLUM MEGAMIX at 2048: DXGI 5.3/7.2GB, counters dedicated 7.5GB + shared 10.9GB, PCIe 9GB/s, 3~22 s at 50~120 FPS).
        // The ahead mode therefore also reads the per-process GPU memory counters.
        // Only real spill counts: a full dedicated segment alone (Windflower at 2048: 7.4/7.9GB, 21MB shared) ran fine.
        static int sharedPolls;
        static bool CounterPressure()
        {
            // 1GB fired on Windflower (103 images) and its later refills added 15 small hitches at 210~230 s for no gain;
            // PLUM MEGAMIX spills 10.9GB.
            sharedPolls = SystemMonitor.SharedGameMB > 3072 ? sharedPolls + 1 : 0;
            return sharedPolls >= 3;   // polled once a second
        }
        // Offerable: used up for good, or (ahead mode) not needed for at least two horizons.
        // VRAM 이 빡빡한 맵(Tight)도 미리 맡기기. DDONGSSADA(12-13, 곡 60초 짧은 판): 다 쓴 것만 273 FPS -> 미리 맡기기 422 FPS(곡 10~40초 180~270 -> 470~560), 33ms 넘는 프레임 1 -> 0.
        // 초대형 맵(줄인 크기 BC7, ImagePrefetch.FitSide)은 미리 맡기지 않는다: 드라이버가 버린 그림을 다시 올리려면 수천 픽셀 원본 PNG 를 다시 풀어야 해
        // Finale ALPHA(12-13)에서 곡 52~55·73~75·82~83초에 메인 스레드 절반(프레임 약 22ms)을 다시 올리기에 썼다.
        static bool Offerable(Entry e, double song) => ImageOffloadPolicy.Due(e.Last, song) || (Ahead_ || Tight && ImagePrefetch.FitSide == 0) && e.First > song + 2 * Ahead;
        // Take back every offered image needed before the given song time; discarded ones become dirty.
        // 한 번에 돌려받는 양을 나눈다(먼저 필요한 것부터 프레임마다 약 32MB). DDONGSSADA(12-13): 한꺼번에 돌려받은 248.3초에 95ms.
        // 남은 것이 있으면 true(다음 프레임에 이어서).
        const long ReclaimBytesPerFrame = 32L << 20;
        static long Bytes(Entry e)
        {
            var f = e.Texture ? e.Texture.format : TextureFormat.RGBA32;
            int bits = f == TextureFormat.DXT1 || f == TextureFormat.BC4 ? 4 : f == TextureFormat.DXT5 || f == TextureFormat.BC7 || f == TextureFormat.BC5 ? 8 : 32;
            return (long)e.Width * e.Height * bits / 8;
        }
        static bool ReclaimDue(double before, double song, bool whole = false)
        {
            if (liveOffers == 0 || restoring || quitting || entries == null) return false;
            var all = entries.Values.Where(e => e.Offered && !e.Reclaimed && Upcoming(e, before, song) && e.Texture).OrderBy(e => e.First).ToArray();
            if (all.Length == 0) return false;
            int n = 0; long bytes = 0;
            while (n < all.Length && (whole || n == 0 || bytes + Bytes(all[n]) <= ReclaimBytesPerFrame)) bytes += Bytes(all[n++]);
            var due = n == all.Length ? all : all.Take(n).ToArray();
            Reclaim(due);
#if AUTOTEST
            if (!whole && Hitch.Playing) Lg.I(string.Format("[offload] reclaim song={0:F2} n={1} MB={2:F0} lost={3} left={4}", song, n, bytes / 1048576.0, due.Count(e => e.NeedsUpload), all.Length - n));
#endif
            foreach (var e in due) if (e.NeedsUpload) MarkDirty(e); else FinishRestore(e);
            return n < all.Length;
        }
        static void Ensure(Texture2D texture)
        {
            if (restoring || !texture) return;
            // A setter can run after its renderer's scan slice. Retain that
            // binding until the next complete scan, including before first Offer.
            scanBound?.Add(texture);
            long t0 = Stopwatch.GetTimestamp();
            if (dirty.TryGetValue(texture, out var pending)) { syncFills++; FillNow(pending); NoteSync("fill", pending, t0); return; }
            if (!entries.TryGetValue(texture, out var e) || !e.Offered) return;
            safety++; Restore(e, true); NoteSync("safety", e, t0);
        }
        // 뒤에서 다시 올린 양을 1초마다 모아 64MB 넘는 초만 적는다(처음 40줄). 끊김 시각과 맞춰 보기용.
        static float fillSecond = -1; static long fillSecondBytes; static int fillSecondCount, fillLogged;
        static void NoteFill(Entry e)
        {
            float now = Mathf.Floor(Time.unscaledTime);
            if (now != fillSecond)
            {
                if (fillSecondBytes > (64L << 20) && fillLogged < 40)
                {
                    fillLogged++; var cond = scrConductor.instance; double song = cond && cond.hasSongStarted ? cond.songposition_minusi : 0;
                    Lg.I(string.Format("[offload] refill second song~{0:F1} n={1} MB={2:F0}", song, fillSecondCount, fillSecondBytes / 1048576.0));
                }
                fillSecond = now; fillSecondBytes = 0; fillSecondCount = 0;
            }
            fillSecondBytes += Bytes(e); fillSecondCount++;
        }
        // 예측보다 일찍 필요해 그 자리에서 돌려받은 그림(곡 중 끊김 후보). 처음 30개만.
        static int syncLogged;
        static void NoteSync(string kind, Entry e, long t0)
        {
            if (syncLogged >= 30) return; syncLogged++;
            var cond = scrConductor.instance; double song = cond && cond.hasSongStarted ? cond.songposition_minusi : 0;
            Lg.I(string.Format("[offload] {0} song={1:F2} ms={2:F1} first={3:F1} last={4:F1} {5}x{6} {7}", kind, song, (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency, e.First, e.Last, e.Width, e.Height, e.Key));
        }
        static void MarkDirty(Entry e)
        {
            dirty[e.Texture] = e; dirtyOrderStale = true;
            e.Offered = false; liveOffers--; ImageOffloadDxgi.Drop(e.Resource); e.Resource = IntPtr.Zero;
        }
        static void FillNow(Entry e)
        {
            var watch = Stopwatch.StartNew();
            bool wasRestoring = restoring; restoring = true;
            try
            {
                int at = inFlight.FindIndex(x => x.entry == e);
                var task = at >= 0 ? inFlight[at].task : Task.Run(() => Read(e));
                if (at >= 0) inFlight.RemoveAt(at);
                using (var replay = task.GetAwaiter().GetResult()) Refill(e, replay);
                Filled(e);
            }
            finally { restoring = wasRestoring; reloadMs += watch.Elapsed.TotalMilliseconds; }
        }
        static void Filled(Entry e) { VerifyRestored(e); dirty.Remove(e.Texture); dirtyOrderStale = true; }
        // Parallel refill of every discarded image first needed before the given song time.
        static void FillDirty(double before)
        {
            if (dirty.Count == 0 || restoring) return;
            var jobs = dirty.Values.Where(e => e.First <= before && e.Texture).ToArray();
            if (jobs.Length == 0) return;
            var watch = Stopwatch.StartNew();
            bool wasRestoring = restoring; restoring = true;
            try
            {
                foreach (var e in jobs)
                {
                    int at = inFlight.FindIndex(x => x.entry == e);
                    if (at >= 0) { using (inFlight[at].task.GetAwaiter().GetResult()) { } inFlight.RemoveAt(at); }
                }
                // Bounded worker count and at most 2*N queued payloads: do not
                // materialize every discarded image (many GB) at once.
                int workerCount = Math.Min(ImagePrefetch.OffloadWorkerCount, jobs.Length);
                using (var ready = new BlockingCollection<(Entry entry, Replay replay)>(workerCount * 2))
                using (var cancel = new CancellationTokenSource())
                {
                    int index = -1;
                    var workers = new Task[workerCount];
                    for (int i = 0; i < workers.Length; i++) workers[i] = Task.Run(() =>
                    {
                        try
                        {
                            while (!cancel.IsCancellationRequested)
                            {
                                int n = Interlocked.Increment(ref index); if (n >= jobs.Length) break;
                                var replay = Read(jobs[n]);
                                try { ready.Add((jobs[n], replay), cancel.Token); }
                                catch { replay.Dispose(); throw; }
                            }
                        }
                        catch (OperationCanceledException) { }
                    });
                    try
                    {
                        for (int n = 0; n < jobs.Length; n++)
                        {
                            var item = ready.Take(); using (item.replay) Refill(item.entry, item.replay); Filled(item.entry); startFills++;
                            // Thousands of copies in one frame otherwise keep their GPU staging alive until the frame ends
                            // (PLUM MEGAMIX restore: system out of memory).
                            if ((n & 15) == 15) GL.Flush();
                        }
                    }
                    finally
                    {
                        cancel.Cancel(); Task.WaitAll(workers);
                        while (ready.TryTake(out var item)) item.replay.Dispose();
                    }
                }
            }
            finally
            {
                restoring = wasRestoring; startFillMs += watch.Elapsed.TotalMilliseconds; reloadMs += watch.Elapsed.TotalMilliseconds;
                Lg.I("[offload] filled " + jobs.Length + " ms=" + watch.Elapsed.TotalMilliseconds.ToString("F1") + " dirtyLeft=" + dirty.Count);
            }
        }
        // Background refill, soonest needed first: decode on workers, upload at most about 2 ms per frame.
        internal static void Pump()
        {
            if (uploads.Count > 0) { try { FinishUploads(false); } catch (Exception e) { Lg.I("[offload] upload: " + e.Message); } }
            if (draining && !restoring && liveOffers == 0 && dirty.Count == 0 && inFlight.Count == 0) { Lg.I("[offload] drained"); Shutdown(); return; }
            if (!enabled || restoring || quitting || liveOffers == 0 && dirty.Count == 0 && inFlight.Count == 0) return;
            try
            {
                var cond = scrConductor.instance;
                double song = prepared && cond && cond.hasSongStarted ? cond.songposition_minusi : 0, horizon = song + Ahead;
                if (prepared && liveOffers > 0 && Time.unscaledTime >= nextAhead) { if (!ReclaimDue(horizon, song)) nextAhead = Time.unscaledTime + 1; }
                if (dirtyOrderStale) { dirtyOrder.Clear(); dirtyOrder.AddRange(dirty.Values.Where(e => e.Texture).OrderByDescending(e => e.First)); dirtyOrderStale = false; }
                for (int i = dirtyOrder.Count - 1; i >= 0 && inFlight.Count < SongWorkers; i--)
                {
                    var e = dirtyOrder[i]; if (!(e.First <= horizon)) break; if (!Upcoming(e, horizon, song)) continue; dirtyOrder.RemoveAt(i);
                    if (!dirty.ContainsKey(e.Texture) || inFlight.Any(x => x.entry == e)) continue;
                    inFlight.Add((e, Task.Run(() => Read(e))));
                }
                long start = Stopwatch.GetTimestamp();
                for (int i = 0; i < inFlight.Count; i++)
                {
                    if (!inFlight[i].task.IsCompleted) continue;
                    var item = inFlight[i]; inFlight.RemoveAt(i--);
                    bool wasRestoring = restoring; restoring = true;
                    try { using (var replay = item.task.Result) { if (item.entry.Texture && dirty.ContainsKey(item.entry.Texture)) { Refill(item.entry, replay); Filled(item.entry); backgroundFills++; NoteFill(item.entry); } } }
                    finally { restoring = wasRestoring; }
                    // 큰 그림(4MB 넘음)은 한 장 올리는 데만 수 ms 라 프레임당 한 장까지
                    if ((Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency > 2 || Bytes(item.entry) > (4L << 20)) break;
                }
            }
            catch (Exception e) { Fail(e); }
        }
        static IEnumerable<Texture> BoundTextures()
        {
            // Arrays are captured at PrepVfx. Yield after every Unity object/API
            // unit so a 48k-renderer census is spread across many song frames.
            foreach (var v in bindings.Visuals)
            {
                if (v && LazySprite.GpuPeekPending(v, out var lazy) && lazy?.texture) yield return lazy.texture;
                yield return null;
            }
            foreach (var r in bindings.Sprites) { if (r && r.sprite) yield return r.sprite.texture; yield return null; }
            foreach (var m in bindings.Masks) { if (m && m.sprite) yield return m.sprite.texture; yield return null; }
            foreach (var m in bindings.Materials)
            {
                if (m) foreach (int id in m.GetTexturePropertyNameIDs()) yield return m.GetTexture(id);
                yield return null;
            }
            var block = new MaterialPropertyBlock(); var indexed = new MaterialPropertyBlock();
            foreach (var r in bindings.Renderers)
            {
                if (r && r.HasPropertyBlock())
                {
                    block.Clear(); r.GetPropertyBlock(block); yield return block.GetTexture("_MainTex");
                    var shared = r.sharedMaterials;
                    for (int slot = 0; slot < shared.Length; slot++)
                    {
                        if (!shared[slot]) continue;
                        indexed.Clear(); r.GetPropertyBlock(indexed, slot);
                        foreach (int id in shared[slot].GetTexturePropertyNameIDs())
                        { yield return block.GetTexture(id); yield return indexed.GetTexture(id); }
                        yield return null;
                    }
                }
                yield return null;
            }
        }
        internal static void Tick()
        {
            if (!enabled || !prepared || roundFailed || restoring) return;
            long start = Stopwatch.GetTimestamp();
            try { TickCore(); }
            catch (Exception e) { Fail(e); }
            finally
            {
                double ms = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
                songMainMs += ms; songMaxFrameMs = Math.Max(songMaxFrameMs, ms);
            }
        }
        static void TickCore()
        {
            if (draining) return;
            var cond = scrConductor.instance; var ctrl = scrController.instance;
            if (!cond || !ctrl || !cond.hasSongStarted || ctrl.paused || !ctrl.gameworld
                || ctrl.currentState != States.PlayerControl || scnEditor.instance != null) return;
            if (GpuOwns) { RestoreAll(true); gpuBlocked = true; return; }
            gpuBlocked = false;
            double song = cond.songposition_minusi;
            // The song clock steps back by a few milliseconds between frames during normal playback.
            // Only a real rewind brings the offers back; the last-use plan stays valid either way.
            if (song < lastSong - 1) { rewinds++; CancelPending(); lastSong = song; return; }
            if (song > lastSong) lastSong = song;
            if (Time.unscaledTime >= nextPoll)
            {
                nextPoll = Time.unscaledTime + 1;
                var any = entries.Values.FirstOrDefault(e => e.Excluded == null && e.Texture);
                if (any == null) return;
                if (dxgi == null) dxgi = new ImageOffloadDxgi();
                dxgi.Poll();
                // Act only when usage crosses the budget during the song after having been under it. A map that is over budget
                // from loading alone gets cleaned up by Windows itself (measured on PLUM: offering there only cost speed).
                budgetArmed |= ImageOffloadPolicy.Under(dxgi.Usage, dxgi.Budget);
                // Ahead mode only on a real spill to system memory: DXGI usage over budget at load alone fired on Windflower
                // (shared 12MB) and its later refills cost 15 small hitches.
                budgetAllows |= force || budgetArmed && ImageOffloadPolicy.Pressure(dxgi.Usage, dxgi.Budget)
                    || Ahead_ && CounterPressure() || SpillPressure(); // latches for this round
                if (budgetAllows && !loggedActive)
                {
                    loggedActive = true; censusStartFrame = Time.frameCount;
                    Lg.I("[offload] active song=" + song.ToString("F2") + " sharedMB=" + SystemMonitor.SharedGameMB.ToString("F0") + " usageMB=" + (dxgi.Usage >> 20) + " budgetMB=" + (dxgi.Budget >> 20));
                }
                dxgi.RequestBudget(any.NativeTexture); // once/second; read at the next poll
                float since = Time.unscaledTime - censusEnded;
                if (budgetAllows && scan == null && queue.Count == 0 && since >= 5
                    && entries.Values.Any(e => e.Excluded == null && !e.Offered && (since >= 30 || !e.SeenBound) && Offerable(e, song)))
                {
                    scanBound = new HashSet<Texture>();
                    scan = BoundTextures().GetEnumerator();
                }
            }
            if (!budgetAllows) return;
            if (scan != null)
            {
                long start = Stopwatch.GetTimestamp();
                // Stop before 1ms; one indivisible Unity API call can still
                // overshoot on a slow machine. Report actual maximum in status.
                while ((Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency < 0.75)
                {
                    if (!scan.MoveNext())
                    {
                        scan.Dispose(); scan = null;
                        waitingTime = boundCount = 0;
                        foreach (var e in entries.Values)
                        {
                            if (e.Excluded != null || e.Offered || !e.Texture) continue;
                            if (!Offerable(e, song)) { waitingTime++; continue; }
                            e.SeenBound = scanBound.Contains(e.Texture);
                            if (e.SeenBound) { boundCount++; continue; }
                            if (dirty.ContainsKey(e.Texture)) continue;
                            queue.Enqueue(e);
                        }
                        censusEnded = Time.unscaledTime;
                        if (!loggedCensus)
                        {
                            loggedCensus = true;
                            Lg.I("[offload] census song=" + song.ToString("F2") + " frames=" + (Time.frameCount - censusStartFrame) + " queued=" + queue.Count + " bound=" + boundCount + " waiting=" + waitingTime);
                        }
                        break;
                    }
                    if (scan.Current) scanBound.Add(scan.Current);
                }
                scanMaxMs = Math.Max(scanMaxMs, (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency);
                if (scan != null) return;
            }
            int batched = 0;
            for (int count = 0; count < 100 && queue.Count > 0; count++)
            {
                var e = queue.Dequeue();
                if (!e.Texture || e.Offered || e.Excluded != null || scanBound.Contains(e.Texture) || dirty.ContainsKey(e.Texture)) continue;
                if (!Offerable(e, song)) continue;
                if (!DescriptorMatches(e)) { Reject(e, "texture-replaced"); continue; }
#if AUTOTEST
                if (verify)
                {
                    var read = AsyncGPUReadback.Request(e.Texture, 0); read.WaitForCompletion();
                    if (read.hasError) throw new InvalidDataException("verify capture failed");
                    e.VerifyHash = Digest(read.GetData<byte>()); e.VerifyXx = Xx(read.GetData<byte>());
                }
#endif
                e.Resource = ImageOffloadDxgi.Resource(e.NativeTexture);
                e.Reclaimed = e.NeedsUpload = false;
                e.Offered = true; liveOffers++; // retain the lease even if the native call fails
                batch[batched++] = e.Resource;
            }
            if (batched > 0) dxgi.Offer(batch, batched);
            if (batched > 0 && queue.Count == 0 && !loggedOffers)
            { loggedOffers = true; Lg.I("[offload] offered song=" + song.ToString("F2") + " live=" + liveOffers); }
        }
        static bool loggedActive, loggedCensus, loggedOffers; static int censusStartFrame;
        static Replay Read(Entry e)
        {
            ImageOffloadPngReplay.Payload pixels = null;
            try
            {
                var r = e.Record;
                if (!r.MatchesFile()) throw new InvalidDataException("file changed or missing");
                // Encoded bytes live only inside this restore worker, never an entry.
                pixels = ImageOffloadPngReplay.DecodePixels(File.ReadAllBytes(r.Path), r.ExtraFormats, r.Side, r.Width, r.Height);
                ulong hash = ImageOffloadHash.Compute(pixels.Pixels, pixels.Length);
                if (!r.MatchesFile() || hash != r.Hash) throw new InvalidDataException("file/pixel hash changed");
                return new Replay { Pixels = pixels, Hash = hash };
            }
            catch (Exception ex) { pixels?.Dispose(); return new Replay { Error = ex }; }
        }
#if AUTOTEST
        static unsafe byte[] Digest(Unity.Collections.NativeArray<byte> data)
        {
            using (var sha = SHA256.Create())
            using (var stream = new UnmanagedMemoryStream((byte*)Unity.Collections.LowLevel.Unsafe.NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(data), data.Length))
                return sha.ComputeHash(stream);
        }
        static bool Equal(byte[] a, byte[] b) => a != null && b != null && a.SequenceEqual(b);
        static int verifyFrame = -1, verifyInFrame; static long verifySkipped;
        static unsafe ulong Xx(Unity.Collections.NativeArray<byte> data)
            => ImageOffloadHash.Compute((IntPtr)Unity.Collections.LowLevel.Unsafe.NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(data), data.Length);
#endif
        static bool DescriptorMatches(Entry e) => e.Texture && e.Texture.width == e.Width && e.Texture.height == e.Height
            && e.Texture.format == TextureFormat.RGBA32 && e.Texture.mipmapCount == 1 && !e.Texture.isReadable;
        static void Reject(Entry e, string why)
        { Exclude(e, why); excluded.TryGetValue(why, out int n); excluded[why] = n + 1; }
        static void CancelPending()
        {
            queue?.Clear(); scan?.Dispose(); scan = null; scanBound = null;
        }
        static void Reclaim(Entry e) { if (e.Offered && !e.Reclaimed) Reclaim(new[] { e }); }
        // One render-thread round trip for the whole set.
        static void Reclaim(Entry[] set)
        {
            var open = set.Where(e => e.Offered && !e.Reclaimed).ToArray();
            if (open.Length == 0) return;
            var lost = dxgi.Reclaim(open.Select(e => e.Resource).ToArray());
            for (int i = 0; i < open.Length; i++)
            {
                open[i].NeedsUpload = lost[i]; open[i].Reclaimed = true; reclaimed++;
                if (lost[i]) discarded++;
            }
        }
        static void Restore(Entry e, bool refill)
        {
            if (!e.Offered) return;
            Reclaim(e);
            if (!e.NeedsUpload) { FinishRestore(e); return; }
            MarkDirty(e);
            if (refill) FillNow(e);
        }
        static void Refill(Entry e, Replay replay)
        {
            if (replay.Error == null)
            {
                Upload(e, replay.Pixels); e.NeedsUpload = false; reloaded++;
#if AUTOTEST
                e.Refilled = "replay";
#endif
            }
            else
            {
                sourceFallbacks++; Lg.I("[offload] original loader " + e.Key + ": " + replay.Error.Message);
                LoadChangedFile(e); e.NeedsUpload = false; reloaded++;
#if AUTOTEST
                e.Refilled = "game-loader";
#endif
            }
        }
        static void FinishRestore(Entry e)
        {
            VerifyRestored(e);
            e.Offered = false; liveOffers--; ImageOffloadDxgi.Drop(e.Resource); e.Resource = IntPtr.Zero;
        }
        static void VerifyRestored(Entry e)
        {
#if AUTOTEST
            // Readback buffers live until the frame ends: check at most 64 per frame (bulk restores refill thousands at once).
            if (e.VerifyHash != null && Time.frameCount != verifyFrame) { verifyFrame = Time.frameCount; verifyInFrame = 0; }
            if (e.VerifyHash != null && ++verifyInFrame > 64) { verifySkipped++; e.VerifyHash = null; }
            if (e.VerifyHash != null)
            {
                var request = AsyncGPUReadback.Request(e.Texture, 0); request.WaitForCompletion(); verified++;
                if (request.hasError || !Equal(e.VerifyHash, Digest(request.GetData<byte>())))
                {
                    different++;
                    // Keep going so one run lists every mismatch. record = hash taken at upload, atOffer/now = GPU bytes.
                    ulong now = request.hasError ? 0 : Xx(request.GetData<byte>());
                    Lg.I("[offload] VERIFY DIFF key=" + e.Key + " size=" + e.Width + "x" + e.Height + " fmt=" + e.Texture.graphicsFormat
                        + " refilled=" + e.Refilled + " record=" + (e.Record != null ? e.Record.Hash.ToString("x16") : "none")
                        + " atOffer=" + e.VerifyXx.ToString("x16") + " now=" + now.ToString("x16") + " side=" + (e.Record?.Side ?? -2) + " extra=" + (e.Record?.ExtraFormats ?? false)
                        + " first=" + e.First.ToString("F1") + " last=" + e.Last.ToString("F1"));
                }
            }
            e.VerifyHash = null; e.Refilled = "kept";
#endif
        }
        static void LoadChangedFile(Entry e)
        {
            if (!File.Exists(e.Path))
            {
                Lg.I("[offload] missing file: " + e.Path + "; use remains blocked");
                throw new FileNotFoundException("offload restore source missing", e.Path);
            }
            Texture2D fresh = null;
            try
            {
                // The actual game loader and its normal shrink/compression patches
                // are authoritative after an edit. Never read back in product code.
                fresh = TextureManager.LoadTexture(e.Path, out var status);
                if (!fresh) throw new InvalidDataException("original LoadTexture failed: " + status);
                Reject(e, "source-updated");
                if (fresh.width == e.Width && fresh.height == e.Height && fresh.graphicsFormat == e.Texture.graphicsFormat && fresh.mipmapCount == e.Texture.mipmapCount)
                { Graphics.CopyTexture(fresh, e.Texture); return; }
                Lg.I("[offload] descriptor changed for " + e.Key + ": " + e.Width + "x" + e.Height + " -> " + fresh.width + "x" + fresh.height + "; replacing via game sprite cache");
                // Let the normal game cache construct the new CustomSprite. Evict
                // only the reclaimed old object, then rebind existing consumers.
                if (!holder.customSprites.TryGetValue(e.Key, out var old) || old.texture != e.Texture)
                    throw new InvalidOperationException("sprite cache changed during restore");
                holder.customSprites.Remove(e.Key);
                var replacement = holder.GetOrAddSprite(e.Key, e.Path, out status);
                if (replacement == null) { holder.customSprites[e.Key] = old; throw new InvalidDataException("cache reload failed: " + status); }
                foreach (var v in bindings.Visuals)
                    if (v)
                    {
                        LazySprite.Flush(v);
                        if (v.spriteRenderer?.sprite && v.spriteRenderer.sprite.texture == e.Texture)
                            v.SetSprite(replacement);
                    }
                // Setter arguments already on the call stack are redirected by the
                // guards below. Keep the old Unity object alive until map teardown.
                replacements[e.Texture] = replacement;
            }
            finally { if (fresh) { records.Remove(fresh); UnityEngine.Object.DestroyImmediate(fresh); } }
        }
        static readonly Dictionary<Texture2D, TextureManager.CustomSprite> replacements = new Dictionary<Texture2D, TextureManager.CustomSprite>();
        // Pixels are copied straight into the discarded texture on the render thread. The older way made a second texture of the same size
        // and asked both for their native pointers, which waits for the render thread (DDONGSSADA song 304: 19.5 ms), while video memory was full.
        internal static bool NativeUpload = true;
        static long nativeUploads, nativeUploadFails;
        static readonly List<(IntPtr job, Entry entry, ImageOffloadPngReplay.Payload pixels)> uploads = new List<(IntPtr, Entry, ImageOffloadPngReplay.Payload)>();
        static long uploadBytes;
        static void Upload(Entry e, ImageOffloadPngReplay.Payload pixels)
        {
            if (!DescriptorMatches(e)) throw new InvalidOperationException("texture changed while offered");
            if (NativeUpload && SfNative.ShakeReady && e.NativeTexture != IntPtr.Zero && pixels.Length == (long)e.Width * e.Height * 4)
            {
                if (dxgi == null) dxgi = new ImageOffloadDxgi();
                FinishUploads(uploadBytes > (192L << 20));
                var job = dxgi.Upload(e.NativeTexture, pixels.Pixels, e.Width, e.Height);
                uploads.Add((job, e, pixels.Detach())); uploadBytes += pixels.Length; nativeUploads++;
                return;
            }
            UploadThroughTexture(e, pixels);
        }
        // Frees the pixels of finished uploads. wait: also the ones the render thread has not reached yet.
        static void FinishUploads(bool wait)
        {
            while (uploads.Count > 0)
            {
                var u = uploads[0];
                int hr; if (!dxgi.UploadDone(u.job, wait, out hr)) return;
                uploads.RemoveAt(0); uploadBytes -= u.pixels.Length;
                using (u.pixels)
                    if (hr < 0)
                    {
                        nativeUploadFails++; NativeUpload = false;
                        Lg.I("[offload] native upload 0x" + hr.ToString("X8") + " " + u.entry.Key + ": using the texture copy");
                        if (u.entry.Texture && DescriptorMatches(u.entry)) UploadThroughTexture(u.entry, u.pixels);
                    }
            }
        }
        static void UploadThroughTexture(Entry e, ImageOffloadPngReplay.Payload pixels)
        {
            var temp = new Texture2D(e.Width, e.Height, e.Texture.graphicsFormat, TextureCreationFlags.None);
            try
            {
                temp.LoadRawTextureData(pixels.Pixels, pixels.Length); temp.Apply(false, true);
                // CopyTexture only logs when a native texture is missing; never leave discarded content behind silently.
                if (temp.GetNativeTexturePtr() == IntPtr.Zero || e.Texture.GetNativeTexturePtr() == IntPtr.Zero)
                    throw new InvalidOperationException("refill texture could not be created");
                Graphics.CopyTexture(temp, e.Texture);
            }
            // Destroy is deferred to the end of the frame: a restart or restore refills hundreds of images in one frame,
            // and the pending temporaries ran PLUM MEGAMIX out of memory (D3D E_OUTOFMEMORY, then a crash).
            finally { UnityEngine.Object.DestroyImmediate(temp); }
        }
        // fill: also refill every discarded image now (needed when the guards go away or another renderer takes over).
        internal static void RestoreAll(bool fill = false)
        {
            if (entries == null || restoring || quitting) return;
            if (fill) { RestoreAll(); FillDirty(double.PositiveInfinity); return; }
            // Setup runs once per decoration at load: nothing outstanding means nothing to scan.
            if (liveOffers == 0) { CancelPending(); return; }
            var watch = Stopwatch.StartNew();
            bool wasRestoring = restoring; restoring = true; int offeredCount = 0;
            try
            {
                CancelPending();
                var offered = entries.Values.Where(e => e.Offered).ToArray(); offeredCount = offered.Length;
                Reclaim(offered);
                foreach (var e in offered) if (e.NeedsUpload) MarkDirty(e); else FinishRestore(e);
            }
            finally
            {
                restoring = wasRestoring; restoreMs = watch.Elapsed.TotalMilliseconds;
                if (offeredCount > 0) Lg.I("[offload] restore totalMs=" + restoreMs.ToString("F1") + " workers=" + ImagePrefetch.OffloadWorkerCount + " " + Status());
            }
        }
        // Entries that still hold an offer or discarded content stay: the guards need them.
        // 맵을 새로 읽으면 지난 맵의 효과·장식을 붙잡지 않게 바로 놓는다(LeakGuard 와 같은 이유).
        internal static void LevelLoaded() { LevelGen++; DropReuse(); }
        // 맵의 장면이 지워진 뒤: 지난 맵의 효과·장식·재질 목록을 놓는다 (Boundary 와 같은 정리 뒤라 진행 중인 일은 없다)
        internal static void LeaveLevel() { if (hooks != null || enabled) Boundary(); DropReuse(); bindings = default; }
        static void DropReuse() { ruGen = -1; ruFloors = null; ruAll = ruKeyed = null; ruEvents = null; ruTagged = null; ruDecos = null; ruMgr = null; }
        static void ClearPlan()
        {
            if (entries != null)
                foreach (var key in entries.Where(kv => !kv.Value.Offered && !dirty.ContainsKey(kv.Key)).Select(kv => kv.Key).ToArray())
                    entries.Remove(key);
            excluded?.Clear(); holder = null; prepared = budgetAllows = false;
        }
        static void Fail(Exception ex)
        {
            roundFailed = true; reason = ex.Message; Lg.I("[offload] round disabled: " + reason);
            RestoreAll();   // guards stay installed, so discarded images are still refilled before use
        }
        internal static void Shutdown()
        {
#if AUTOTEST
            prepCheckArmed = false;
            prepCheckResult = "idle";
#endif
            if (!enabled && hooks == null) return;
            RestoreAll(true);
            try { FinishUploads(true); } catch (Exception e) { Lg.I("[offload] upload: " + e.Message); }
            ClearPlan(); DropReuse(); entries?.Clear();
            bindings = default;
            Application.quitting -= Quitting;
            UnityEngine.SceneManagement.SceneManager.activeSceneChanged -= SceneChanged;
            hooks?.Unhook(Owner); hooks = null; enabled = false; draining = false;
            force = verify = false;
            if (runner) UnityEngine.Object.Destroy(runner.gameObject); runner = null;
            dxgi?.Dispose(); dxgi = null; records?.Clear(); replacements.Clear();
        }
#if AUTOTEST
        // 원본으로 넣은 그림마다 기록이 있는지, 기록의 해시가 GPU 텍스처의 실제 픽셀과 같은지 대조(동기 읽기라 시험에서만)
        internal static string CheckRecords()
        {
            if (records == null) return "[offload] 기록 없음(꺼짐)";
            int n = 0, bad = 0, lost = 0; long mb = 0;
            foreach (var kv in records.ToArray())
            {
                if (!kv.Key) { lost++; continue; }
                var q = UnityEngine.Rendering.AsyncGPUReadback.Request(kv.Key, 0); q.WaitForCompletion();
                if (q.hasError) { lost++; continue; }
                n++; mb += (long)kv.Key.width * kv.Key.height * 4; if (Xx(q.GetData<byte>()) != kv.Value.Hash) bad++;
            }
            return "[offload] 기록 대조 " + n + "장 " + mb / 1048576 + "MB 다름 " + bad + " 못 읽음 " + lost + " | 원본으로 넣었는데 기록 없는 PNG " + ImagePrefetch.RawNoRecord + "장";
        }
#endif
        internal static string Status() => FormatStatus(excluded, prepared, gpuBlocked, reason, SystemMonitor.SharedGameMB, SystemMonitor.VramGameMB);
        static string FormatStatus(Dictionary<string, int> table, bool isPrepared, bool gpuOwner, string state, float sharedMB, float dedicatedMB)
            => "OFFLOAD enabled=" + enabled + " prepared=" + isPrepared + " failed=" + roundFailed
            + " offered=" + (entries?.Values.Count(e => e.Offered) ?? 0) + " MB=" + ((entries?.Values.Where(e => e.Offered).Sum(e => (long)e.Width * e.Height * 4) ?? 0) >> 20)
            + " reclaimed=" + reclaimed + " discarded=" + discarded + " reloaded=" + reloaded + " reloadMs=" + reloadMs.ToString("F1")
            + " safety=" + safety + " dirty=" + dirty.Count + " startFills=" + startFills + " startFillMs=" + startFillMs.ToString("F1") + " backgroundFills=" + backgroundFills + " syncFills=" + syncFills + " verified=" + verified + " different=" + different + " verifySkipped=" + VerifySkipped + " sourceFallback=" + sourceFallbacks
            + " nativeUploads=" + nativeUploads + " nativeUploadFails=" + nativeUploadFails + " uploadsPending=" + uploads.Count
            + " restoreMs=" + restoreMs.ToString("F1") + " sourceMB=0"
            + " songMainMs=" + songMainMs.ToString("F3") + " songMaxFrameMs=" + songMaxFrameMs.ToString("F3")
            + " scanMaxMs=" + scanMaxMs.ToString("F3") + " restoreWorkers=" + ImagePrefetch.OffloadWorkerCount + " gpuOwner=" + gpuOwner
            + " waitingTime=" + waitingTime + " bound=" + boundCount + " queued=" + (queue?.Count ?? 0)
            + " force=" + force + " draining=" + draining + " ahead=" + Ahead_ + " armed=" + budgetArmed + " active=" + budgetAllows + " sharedMB=" + sharedMB.ToString("F0") + " dedicatedMB=" + dedicatedMB.ToString("F0") + " usageMB=" + ((dxgi?.Usage ?? 0) >> 20) + " budgetMB=" + ((dxgi?.Budget ?? 0) >> 20) + " verify=" + verify + " rewinds=" + rewinds + " sceneChanges=" + sceneChanges + " boundaries=[" + string.Join(",", boundaryCalls.Select(kv => kv.Key + ":" + kv.Value)) + "] excluded=[" + (table == null ? "" : string.Join(",", table.Select(kv => kv.Key + ":" + kv.Value))) + "] " + state;
#if AUTOTEST
        static bool prepCheckArmed;
        static string prepCheckResult = "idle";

        sealed class PrepComparison
        {
            internal UnityEngine.Object[] BaselineDecorations, FastDecorations;
            internal scrVisualDecoration[] FastVisuals;
            internal bool SelectedFast, Indexed, StatusEqual;
            internal int EntryCount, EntryDiffs;
            internal string FastError;
        }

        static (Entry Entry, string Key, int Plan, double First, double Last, string Excluded)[] SnapshotPlan()
            => entries.Values.Select(e => (e, e.Key, e.Plan, e.First, e.Last, e.Excluded)).ToArray();

        static void RestorePlan((Entry Entry, string Key, int Plan, double First, double Last, string Excluded)[] rows)
        {
            foreach (var row in rows)
            {
                row.Entry.Key = row.Key;
                row.Entry.Plan = row.Plan;
                row.Entry.First = row.First;
                row.Entry.Last = row.Last;
                row.Entry.Excluded = row.Excluded;
            }
        }

        static PrepComparison ComparePrepPlans(List<scrFloor> floors, Dictionary<string, Entry> byKey, bool useFast, ref bool combined,
            out UnityEngine.Object[] decorations, out scrVisualDecoration[] visuals)
        {
            // Sprite registration, native pointer acquisition and retained leases
            // are shared. Only plan fields are written in these two passes.
            var seed = SnapshotPlan();
            var comparison = new PrepComparison { Indexed = byKey != null, EntryCount = seed.Length };
            var baselineTable = new Dictionary<string, int>();
            var fastTable = new Dictionary<string, int>();
            comparison.BaselineDecorations = BuildPlan(floors, null, ref combined, out _, checkLoadR: true);
            var baseline = SnapshotPlan();
            FillExclusionTable(baselineTable);
            RestorePlan(seed);
            try { comparison.FastDecorations = BuildPlan(floors, byKey, ref combined, out comparison.FastVisuals); }
            catch (Exception ex)
            {
                RestorePlan(baseline);
                comparison.FastError = "plan " + ex;
                decorations = comparison.BaselineDecorations;
                visuals = null;
                return comparison;
            }
            FillExclusionTable(fastTable);
            string firstDiff = null;
            foreach (var row in baseline)
            {
                var e = row.Entry;
                if (row.Key == e.Key && row.Plan == e.Plan && row.Excluded == e.Excluded
                    && BitConverter.DoubleToInt64Bits(row.First) == BitConverter.DoubleToInt64Bits(e.First)
                    && BitConverter.DoubleToInt64Bits(row.Last) == BitConverter.DoubleToInt64Bits(e.Last)) continue;
                if (comparison.EntryDiffs++ == 0)
                    firstDiff = $"key={row.Key}/{e.Key} plan={row.Plan}/{e.Plan} first={row.First:R}/{e.First:R} last={row.Last:R}/{e.Last:R} excluded={row.Excluded}/{e.Excluded}";
            }
            // Compare the full prepared status at the same runtime counters and
            // VRAM sample, before the single live restore of excluded images.
            bool gpuOwner = GpuOwns;
            float sharedMB = SystemMonitor.SharedGameMB, dedicatedMB = SystemMonitor.VramGameMB;
            string original = FormatStatus(baselineTable, !gpuOwner, gpuOwner, "prepared", sharedMB, dedicatedMB);
            string candidate = FormatStatus(fastTable, !gpuOwner, gpuOwner, "prepared", sharedMB, dedicatedMB);
            comparison.StatusEqual = string.Equals(original, candidate, StringComparison.Ordinal);
            if (!comparison.StatusEqual) Lg.I("[offload prepcheck] status baseline=" + original + " fast=" + candidate);
            if (comparison.EntryDiffs != 0) Lg.I("[offload prepcheck] first entry difference " + firstDiff);
            comparison.SelectedFast = useFast && comparison.Indexed && comparison.StatusEqual && comparison.EntryDiffs == 0;
            if (!comparison.SelectedFast) RestorePlan(baseline);
            decorations = comparison.SelectedFast ? comparison.FastDecorations : comparison.BaselineDecorations;
            visuals = comparison.SelectedFast ? comparison.FastVisuals : null;
            return comparison;
        }

        static Bindings ComparePrepBindings(PrepComparison comparison, bool combined)
        {
            var baseline = CaptureBindings(comparison.BaselineDecorations, combined);
            Bindings candidate = default;
            if (comparison.FastError == null)
            {
                try { candidate = CaptureBindings(comparison.FastDecorations, combined, comparison.FastVisuals); }
                catch (Exception ex) { comparison.FastError = "bindings " + ex; }
            }
            if (comparison.FastError != null)
            {
                prepCheckResult = "DIFF fastPlan=" + comparison.SelectedFast + " error=" + comparison.FastError;
                Lg.I("[offload prepcheck] " + prepCheckResult);
                return baseline;
            }
            int Diff<T>(T[] a, T[] b) where T : UnityEngine.Object
            {
                int n = Math.Abs(a.Length - b.Length);
                for (int i = 0; i < Math.Min(a.Length, b.Length); i++)
                    if (!ReferenceEquals(a[i], b[i])) n++;
                return n;
            }
            int sprites = Diff(baseline.Sprites, candidate.Sprites), masks = Diff(baseline.Masks, candidate.Masks);
            int materials = Diff(baseline.Materials, candidate.Materials), renderers = Diff(baseline.Renderers, candidate.Renderers);
            int visuals = Diff(baseline.Visuals, candidate.Visuals);
            bool bindingsEqual = sprites + masks + materials + renderers + visuals == 0;
            bool pass = comparison.Indexed && comparison.EntryDiffs == 0 && comparison.StatusEqual && bindingsEqual;
            prepCheckResult = (pass ? "PASS" : "DIFF") + $" entries={comparison.EntryCount} entryDiffs={comparison.EntryDiffs} statusEqual={comparison.StatusEqual}"
                + $" bindingDiffs=sprites:{sprites}/{baseline.Sprites.Length},masks:{masks}/{baseline.Masks.Length},materials:{materials}/{baseline.Materials.Length},renderers:{renderers}/{baseline.Renderers.Length},visuals:{visuals}/{baseline.Visuals.Length}"
                + $" indexed={comparison.Indexed} combined={combined} fastPlan={comparison.SelectedFast} fastBindings={comparison.SelectedFast && bindingsEqual}";
            Lg.I("[offload prepcheck] " + prepCheckResult);
            return comparison.SelectedFast && bindingsEqual ? candidate : baseline;
        }

        static bool AuditDecorationPlan(UnityEngine.Object[] decorations)
        {
            var particles = Resources.FindObjectsOfTypeAll<scrParticleDecoration>();
            var filtered = decorations.OfType<scrParticleDecoration>().ToArray();
            bool sameParticles = LoadRAudit.Objects("offload.particles", particles, filtered, ordered: false);
            var before = entries.Values.Select(e => (entry: e, first: e.First, excluded: e.Excluded)).ToArray();
            void Reset()
            {
                foreach (var x in before) { x.entry.First = x.first; x.entry.Excluded = x.excluded; }
            }
            try
            {
                ApplyDecorationPlan(decorations, particles);
                ApplySceneExclusions();
                var legacy = before.Select(x => (x.entry.First, x.entry.Excluded)).ToArray();
                var legacyTable = new Dictionary<string, int>();
                FillExclusionTable(legacyTable);
                Reset();
                ApplyDecorationPlan(decorations, filtered);
                ApplySceneExclusions();
                var candidateTable = new Dictionary<string, int>();
                FillExclusionTable(candidateTable);
                int mismatches = 0;
                string firstKey = null;
                for (int i = 0; i < before.Length; i++)
                {
                    var entry = before[i].entry;
                    if (legacy[i].Equals((entry.First, entry.Excluded))) continue;
                    mismatches++;
                    if (firstKey == null) firstKey = entry.Key;
                }
                LoadRAudit.Result("offload.decoration-plan", before.Length, mismatches, firstKey);
                bool sameTable = legacyTable.SequenceEqual(candidateTable);
                LoadRAudit.Result("offload.excluded", legacyTable.Count, sameTable ? 0 : 1,
                    string.Join(",", candidateTable.Select(x => x.Key + ":" + x.Value)));
                return mismatches == 0 && sameTable && sameParticles;
            }
            finally { Reset(); }
        }
        static bool AuditBindings(Bindings original, Bindings candidate)
        {
            bool same = LoadRAudit.Objects("offload.sprites", original.Sprites, candidate.Sprites);
            same &= LoadRAudit.Objects("offload.masks", original.Masks, candidate.Masks);
            same &= LoadRAudit.Objects("offload.materials", original.Materials, candidate.Materials);
            same &= LoadRAudit.Objects("offload.renderers", original.Renderers, candidate.Renderers);
            same &= LoadRAudit.Objects("offload.visuals", original.Visuals, candidate.Visuals);
            return same;
        }
        static string KeyDigest(string label, IEnumerable<Entry> source)
        {
            var keys = source.Select(e => e.Key).OrderBy(k => k, StringComparer.Ordinal).ToArray();
            using (var bytes = new MemoryStream())
            using (var writer = new BinaryWriter(bytes))
            using (var sha = SHA256.Create())
            {
                foreach (var key in keys) writer.Write(key ?? "");
                return label + "=" + keys.Length + "/" + BitConverter.ToString(sha.ComputeHash(bytes.ToArray())).Replace("-", "");
            }
        }

        static string OfferKeys()
        {
            var current = entries?.Values.Where(e => e.Texture) ?? Enumerable.Empty<Entry>();
            return KeyDigest("eligibleKeys", current.Where(e => e.Excluded == null)) + " "
                + KeyDigest("offeredKeys", current.Where(e => e.Offered));
        }

        // offload warm <song s> copy|prio|none: images first needed before that time and not offered.
        // Reports DXGI residency (1 video, 2 shared, 3 evicted) before/after. Diagnostic only.
        static string Warm(double sec, string mode)
        {
            var list = entries.Values.Where(e => e.Texture && !e.Offered && e.First <= sec).ToList();
            var ptr = list.Select(e => e.Texture.GetNativeTexturePtr()).ToArray();
            string Res()
            {
                var st = new int[ptr.Length]; if (ptr.Length > 0) DxgiPriority.Residency(ptr, st);
                long[] mb = new long[4]; int[] n = new int[4];
                for (int i = 0; i < st.Length; i++) { int k = st[i] >= 1 && st[i] <= 3 ? st[i] : 0; n[k]++; mb[k] += (long)list[i].Width * list[i].Height * 4; }
                return "video " + n[1] + "/" + (mb[1] >> 20) + "MB shared " + n[2] + "/" + (mb[2] >> 20) + "MB evicted " + n[3] + "/" + (mb[3] >> 20) + "MB other " + n[0];
            }
            string before = Res();
            var sw = Stopwatch.StartNew(); int done = 0;
            for (int i = 0; i < list.Count; i++)
            {
                var t = list[i].Texture;
                if (mode == "copy")
                {
                    if (!SystemInfo.IsFormatSupported(t.graphicsFormat, UnityEngine.Experimental.Rendering.FormatUsage.Sample)) continue;
                    var tmp = new Texture2D(t.width, t.height, t.graphicsFormat, UnityEngine.Experimental.Rendering.TextureCreationFlags.None);
                    if (tmp.GetNativeTexturePtr() == IntPtr.Zero) { DestroyImmediate(tmp); continue; }
                    Graphics.CopyTexture(t, 0, 0, tmp, 0, 0); DestroyImmediate(tmp);
                    if ((++done & 15) == 0) GL.Flush();
                }
                else if (mode == "prio") { DxgiPriority.Set(ptr[i], 0xC8000000u); done++; }
            }
            GL.Flush();
            return "WARM sec=" + sec + " mode=" + mode + " images=" + list.Count + " done=" + done + " ms=" + sw.Elapsed.TotalMilliseconds.ToString("F0") + " before[" + before + "] after[" + Res() + "]";
        }
        static void DestroyImmediate(UnityEngine.Object o) => UnityEngine.Object.DestroyImmediate(o);
        // Overwrites up to count images with black, refills them the product way and compares the GPU bytes with the ones before.
        static int uploadTestAt, uploadTestSame, uploadTestDiff, uploadTestBlackSame, uploadTestErrors;
        static string UploadTest(int count)
        {
            var list = entries?.Values.Where(e => e.Excluded == null && !e.Offered && e.Texture && e.NativeTexture != IntPtr.Zero && !dirty.ContainsKey(e.Texture)).OrderBy(e => e.Key, StringComparer.Ordinal).ToArray() ?? new Entry[0];
            long before = nativeUploads, bytes = 0; int end = Math.Min(list.Length, uploadTestAt + count);
            for (; uploadTestAt < end && bytes < (512L << 20); uploadTestAt++)
            {
                var e = list[uploadTestAt]; bytes += Bytes(e) * 3;
                ulong original = Gpu(e);
                using (var black = new ImageOffloadPngReplay.Payload(System.Runtime.InteropServices.Marshal.AllocHGlobal(e.Width * e.Height * 4), e.Width * e.Height * 4))
                {
                    for (int i = 0; i < black.Length; i += 8) System.Runtime.InteropServices.Marshal.WriteInt64(black.Pixels, Math.Min(i, black.Length - 8), 0);
                    Upload(e, black);
                }
                if (Gpu(e) == original) uploadTestBlackSame++;
                using (var replay = Read(e))
                {
                    if (replay.Error != null) { uploadTestErrors++; LoadChangedFile(e); continue; }
                    Upload(e, replay.Pixels);
                }
                if (Gpu(e) == original) uploadTestSame++;
                else { uploadTestDiff++; if (uploadTestDiff <= 5) Lg.I("[offload] UPLOADTEST DIFF " + e.Key + " " + e.Width + "x" + e.Height + " " + e.Texture.graphicsFormat); }
            }
            return "UPLOADTEST at=" + uploadTestAt + "/" + list.Length + " native=" + (nativeUploads - before) + " fails=" + nativeUploadFails + " same=" + uploadTestSame + " different=" + uploadTestDiff + " black_unchanged=" + uploadTestBlackSame + " read_errors=" + uploadTestErrors;
        }
        static ulong Gpu(Entry e)
        {
            var request = AsyncGPUReadback.Request(e.Texture, 0); request.WaitForCompletion();
            return request.hasError ? (ulong)DateTime.Now.Ticks : Xx(request.GetData<byte>());
        }
        internal static string Command(string command)
        {
            var words = command.Trim().Split(' ');
            if (words[0] == "warm") return Warm(double.Parse(words[1], System.Globalization.CultureInfo.InvariantCulture), words.Length > 2 ? words[2] : "none");
            if (words[0] == "uploadtest") return UploadTest(int.Parse(words[1]));
            switch (command.Trim())
            {
                case "on": Main.Config.ImageOffload = true; Configure(true); break;
                case "off": Main.Config.ImageOffload = false; Configure(false); break;
                case "force": force = true; nextPoll = 0; break;
                case "restore": RestoreAll(true); force = false; prepared = false; break;
                case "verify": verify = true; break;
                case "nativeupload on": NativeUpload = true; break;
                case "nativeupload off": NativeUpload = false; break;
                case "records": return CheckRecords();
                case "keys": return Status() + " " + OfferKeys();
                case "prepcheck": prepCheckArmed = true; prepCheckResult = "armed for next PrepVfx"; break;
                case "prepcheck status": break;
                case "status": break;
                default: throw new ArgumentException("offload on|off|status|keys|force|restore|verify|prepcheck [status]");
            }
            if (words[0] == "prepcheck") return "[offload prepcheck] " + prepCheckResult;
            return Status();
        }
#endif
    }
    internal sealed class ImageOffloadRunner : MonoBehaviour
    {
        IEnumerator Start() { while (true) { yield return new WaitForEndOfFrame(); ImageOffload.Tick(); } }
        void Update() { ImageOffload.Pump(); }
    }
}
