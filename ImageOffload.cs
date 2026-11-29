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
            internal int Width, Height;
            internal IntPtr Resource;
            internal IntPtr NativeTexture;
            internal bool Offered, Reclaimed, NeedsUpload;
            internal ImageOffloadRecord Record;
#if AUTOTEST
            internal byte[] VerifyHash;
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
        static bool roundFailed, force, verify, prepared, restoring, unsupportedReported, budgetAllows, gpuBlocked;
        static float nextPoll;
        static double lastSong = double.NegativeInfinity;
        static long reclaimed, discarded, reloaded, safety, verified, different, sourceFallbacks;
        static double reloadMs, restoreMs;
        static double songMainMs, songMaxFrameMs, scanMaxMs;
        static SpriteRenderer[] sprites;
        static SpriteMask[] masks;
        static Material[] materials;
        static Renderer[] renderers;
        static scrVisualDecoration[] visuals;
        static IEnumerator<Texture> scan;
        static HashSet<Texture> scanBound;
        static int waitingTime, boundCount, liveOffers, rewinds, sceneChanges;
        static string reason = "off";

        internal static void Configure(bool value)
        {
            if (value == enabled) return;
            if (!value) { Shutdown(); return; }
            if (unsupportedReported) return;
            if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D11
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
                Hook(typeof(scrVisualDecoration), "UpdateShader", nameof(BeforeShader));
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
                    (typeof(scrController), "Restart"), (typeof(scrController), "ResetCustomLevel"),
                    (typeof(scrController), "QuitToMainMenu"), (typeof(scrController), "OnApplicationQuit"),
                    (typeof(scrController), "LoadCustomLevel"),
                    (typeof(scnGame), "ResetScene"), (typeof(scnGame), "OnDestroy"),
                    (typeof(scnGame), "UpdateDecorationObjects"), (typeof(scnGame), "ApplyEventsToFloors"),
                    (typeof(scnEditor), "SwitchToEditMode"), (typeof(scnEditor), "Play"),
                    (typeof(scnEditor), "OpenLevel"), (typeof(scnEditor), "QuitToMenu"),
                    })
                    foreach (var m in pair.Item1.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly).Where(x => x.Name == pair.Item2))
                        Patch(m, nameof(OnBoundary));
                Hook(typeof(scrVfxPlus), "ScrubToTime", nameof(OnScrub));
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
            hooks.Patch(method, prefix: prefix == null ? null : new HarmonyMethod(typeof(ImageOffload), prefix) { priority = Priority.First, before = new[] { "StutterFix" } },
                postfix: postfix == null ? null : new HarmonyMethod(typeof(ImageOffload), postfix) { priority = Priority.Last });
        }
        static void Patch(MethodBase method, string prefix) => hooks.Patch(method,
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
            RestoreAll(); CancelPending();
        }
        static void BeforePrepare() { RestoreAll(); ClearPlan(); }
        static void Exclude(Entry entry, string why) { if (entry.Excluded == null) entry.Excluded = why; }
        static string ImageKey(ffxPlusBase fx) => fx is ffxMoveDecorationsPlus move && move.imageFilenameUsed ? move.targetImageFilename
            : fx is ffxCustomBackgroundPlus bg ? bg.filePath : null;
        static void Prepared(List<scrFloor> __0)
        {
            if (!enabled || __0 == null) return;
            try
            {
                holder = scnGame.instance?.imgHolder;
                if (holder == null) return;
                roundFailed = false; prepared = false; force = false; budgetAllows = false; gpuBlocked = false; lastSong = double.NegativeInfinity;
                songMainMs = songMaxFrameMs = scanMaxMs = 0;
                foreach (var kv in holder.customSprites)
                {
                    var t = kv.Value?.texture; if (!t) continue;
                    if (!entries.TryGetValue(t, out var e)) entries.Add(t, e = new Entry { Texture = t, Key = kv.Key, Width = t.width, Height = t.height });
                    else Exclude(e, "aliased-key");
                    records.TryGetValue(t, out e.Record); e.Path = e.Record?.Path;
                    if (t.format != TextureFormat.RGBA32 || t.mipmapCount != 1 || t.isReadable) Exclude(e, "format-mip-readable");
                    if (e.Path == null || !e.Path.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) Exclude(e, "no-PNG-provenance");
                    if (e.Excluded == null) e.NativeTexture = t.GetNativeTexturePtr();
                }
                var scheduled = new HashSet<ffxPlusBase>(scrVfxPlus.instance.effects);
                var particleTags = new Dictionary<string, bool>();
                var sourceEvents = new HashSet<LevelEvent>();
                foreach (var floor in __0)
                foreach (var fx in floor.plusEffects)
                {
                    string key = ImageKey(fx);
                    if (string.IsNullOrEmpty(key) || !holder.customSprites.TryGetValue(key, out var sprite) || !sprite.texture || !entries.TryGetValue(sprite.texture, out var e)) continue;
                    // Negative offsets can delay dispatch. Keep the later of the
                    // nominal start and the actual queue threshold conservatively.
                    e.Last = Math.Max(e.Last, Math.Max(fx.startTime, fx.startTime - fx.startEffectOffset));
                    if (double.IsNaN(e.Last) || double.IsInfinity(e.Last)) Exclude(e, "invalid-time");
                    if (fx.sourceLevelEvent == null) Exclude(e, "no-source-event");
                    if (fx.sourceLevelEvent != null && !sourceEvents.Add(fx.sourceLevelEvent)) Exclude(e, "repeat");
                    string tag = null; fx.sourceLevelEvent?.TryGet<string>("eventTag", out tag);
                    if (!ImageOffloadPolicy.Ordered(scheduled.Contains(fx), fx.runManually, fx.runOnHit,
                        fx.conditionalInfo == null || fx.conditionalInfo.Any(x => x), tag)) Exclude(e, "unordered-tag-conditional-manual");
                    if (fx is ffxCustomBackgroundPlus) Exclude(e, "background");
                    if (fx is ffxMoveDecorationsPlus m)
                    {
                        string signature = string.Join("\0", m.targetTags);
                        if (!particleTags.TryGetValue(signature, out bool hasParticle))
                            particleTags[signature] = hasParticle = m.decManager.GetTaggedDecorations(m.targetTags).Any(d => d is scrParticleDecoration);
                        if (hasParticle) Exclude(e, "particle");
                    }
                }
                // Source events also exclude tagged keys even if a repeat/input/conditional
                // removed their component from the chronological queue during preparation.
                foreach (var ev in scnGame.instance.events)
                {
                    if (!ev.TryGet<string>("decorationImage", out var key) || string.IsNullOrEmpty(key)) continue;
                    if (!holder.customSprites.TryGetValue(key, out var sprite) || !sprite.texture || !entries.TryGetValue(sprite.texture, out var e)) continue;
                    if (ev.TryGet<string>("eventTag", out var tag) && !string.IsNullOrWhiteSpace(tag)) Exclude(e, "unordered-tag-conditional-manual");
                }
                foreach (var p in Resources.FindObjectsOfTypeAll<scrParticleDecoration>())
                {
                    var ev = p.sourceLevelEvent;
                    if (ev != null && ev.TryGet<string>("decorationImage", out var key) && holder.customSprites.TryGetValue(key ?? "", out var s)
                        && s.texture && entries.TryGetValue(s.texture, out var e)) Exclude(e, "particle");
                }
                if (scnGame.instance.custBG?.baseSprite?.texture && entries.TryGetValue(scnGame.instance.custBG.baseSprite.texture, out var bgEntry)) Exclude(bgEntry, "background");
                foreach (var texture in holder.customTextures.Values)
                    if (texture?.texture && entries.TryGetValue(texture.texture, out var e)) Exclude(e, "custom-texture-alias");
                bool foreignSetter = new[] { typeof(scrVisualDecoration), typeof(scrParticleDecoration), typeof(scrCustomBackgroundSprite), typeof(ffxMoveDecorationsPlus) }
                    .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                    .Where(m => m.Name.StartsWith("Set", StringComparison.Ordinal) || m.Name == "StartEffect")
                    .Select(Harmony.GetPatchInfo).Where(p => p != null)
                    .Any(p => p.Owners.Any(o => !o.StartsWith("StutterFix", StringComparison.Ordinal)));
                if (foreignSetter) foreach (var e in entries.Values) Exclude(e, "foreign-setter");
                // GPU batching can retain independent texture bindings outside the game setters.
                if (GpuOwns || scnEditor.instance != null || ADOBase.isBundleLevel || GCS.internalLevelName != null
                    || ADOBase.isFreeroamScene || ADOBase.isCLS)
                    foreach (var e in entries.Values) Exclude(e, "editor-bundle-GPU-renderer");
                excluded.Clear();
                foreach (var e in entries.Values) if (e.Excluded != null) { excluded.TryGetValue(e.Excluded, out int n); excluded[e.Excluded] = n + 1; }
                // Enumeration/allocation belongs to map preparation, never song Tick.
                sprites = Resources.FindObjectsOfTypeAll<SpriteRenderer>(); masks = Resources.FindObjectsOfTypeAll<SpriteMask>();
                materials = Resources.FindObjectsOfTypeAll<Material>(); renderers = Resources.FindObjectsOfTypeAll<Renderer>();
                visuals = Resources.FindObjectsOfTypeAll<scrVisualDecoration>();
                // An unsuccessful GPU preparation (e.g. DD support < 50%) owns
                // nothing and must not leave the offload gate latched closed.
                gpuBlocked = GpuOwns;
                prepared = !gpuBlocked; nextPoll = 0; reason = "prepared";
                Lg.I("[offload] " + Status());
            }
            catch (Exception e) { Fail(e); }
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
        static void BeforeSetup(MethodBase __originalMethod) { Count(__originalMethod); Boundary(); }
        static void BeforeMove(ffxMoveDecorationsPlus __instance) => GuardMove(__instance);
        static void BeforeFastMove(ffxMoveDecorationsPlus __0) => GuardMove(__0);
        static void GuardMove(ffxMoveDecorationsPlus fx)
        {
            var images = scrDecorationManager.instance?.imageHolder;
            if (fx.imageFilenameUsed && images != null && images.customSprites.TryGetValue(fx.targetImageFilename ?? "", out var sprite)) Ensure(sprite?.texture);
        }
        static void BeforeDeferred(TextureManager.CustomSprite __1) => Ensure(__1?.texture);
        static void BeforeShader(scrVisualDecoration __instance) { if (__instance.spriteRenderer?.sprite) Ensure(__instance.spriteRenderer.sprite.texture); }
        static void BeforeDispose(object __instance)
        {
            Texture2D texture = (__instance as TextureManager.CustomSprite)?.texture ?? (__instance as TextureManager.CustomTexture)?.texture;
            if (texture && entries.TryGetValue(texture, out var entry)) Restore(entry, false);
            if (texture) records.Remove(texture);
        }
        static void Boundary() { RestoreAll(); prepared = false; CancelPending(); }
        static readonly Dictionary<string, long> boundaryCalls = new Dictionary<string, long>();
        static void Count(MethodBase m)
        { if (m == null) return; string k = m.DeclaringType.Name + "." + m.Name; boundaryCalls.TryGetValue(k, out long n); boundaryCalls[k] = n + 1; }
        static void OnBoundary(MethodBase __originalMethod) { Count(__originalMethod); Boundary(); }
        static void OnScrub(MethodBase __originalMethod) { Count(__originalMethod); RestoreAll(); CancelPending(); lastSong = double.NegativeInfinity; }
        static void SceneChanged(UnityEngine.SceneManagement.Scene a, UnityEngine.SceneManagement.Scene b) { sceneChanges++; Boundary(); }
        static void Quitting() => RestoreAll();
        static void Ensure(Texture2D texture)
        {
            if (restoring || !texture) return;
            // A setter can run after its renderer's scan slice. Retain that
            // binding until the next complete scan, including before first Offer.
            scanBound?.Add(texture);
            if (!entries.TryGetValue(texture, out var e) || !e.Offered) return;
            safety++; Restore(e, true);
        }
        static IEnumerable<Texture> BoundTextures()
        {
            // Arrays are captured at PrepVfx. Yield after every Unity object/API
            // unit so a 48k-renderer census is spread across many song frames.
            foreach (var v in visuals)
            {
                if (v && LazySprite.GpuPeekPending(v, out var lazy) && lazy?.texture) yield return lazy.texture;
                yield return null;
            }
            foreach (var r in sprites) { if (r && r.sprite) yield return r.sprite.texture; yield return null; }
            foreach (var m in masks) { if (m && m.sprite) yield return m.sprite.texture; yield return null; }
            foreach (var m in materials)
            {
                if (m) foreach (int id in m.GetTexturePropertyNameIDs()) yield return m.GetTexture(id);
                yield return null;
            }
            var block = new MaterialPropertyBlock(); var indexed = new MaterialPropertyBlock();
            foreach (var r in renderers)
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
            var cond = scrConductor.instance; var ctrl = scrController.instance;
            if (!cond || !ctrl || !cond.hasSongStarted || ctrl.paused || !ctrl.gameworld
                || ctrl.currentState != States.PlayerControl || scnEditor.instance != null) return;
            if (GpuOwns) { RestoreAll(); gpuBlocked = true; return; }
            gpuBlocked = false;
            double song = cond.songposition_minusi;
            // The song clock steps back by a few milliseconds between frames during normal playback.
            // Only a real rewind brings the offers back; the last-use plan stays valid either way.
            if (song < lastSong - 1) { rewinds++; RestoreAll(); CancelPending(); lastSong = song; return; }
            if (song > lastSong) lastSong = song;
            if (Time.unscaledTime >= nextPoll)
            {
                nextPoll = Time.unscaledTime + 1;
                var any = entries.Values.FirstOrDefault(e => e.Excluded == null && e.Texture);
                if (any == null) return;
                if (dxgi == null) dxgi = new ImageOffloadDxgi(any.NativeTexture);
                var memory = dxgi.Budget(); // once/second; pressure latches for this round
                budgetAllows |= force || ImageOffloadPolicy.Pressure(memory.Usage, memory.Budget);
                if (budgetAllows && scan == null && queue.Count == 0)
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
                            if (!ImageOffloadPolicy.Due(e.Last, song)) { waitingTime++; continue; }
                            if (scanBound.Contains(e.Texture)) { boundCount++; continue; }
                            queue.Enqueue(e);
                        }
                        break;
                    }
                    if (scan.Current) scanBound.Add(scan.Current);
                }
                scanMaxMs = Math.Max(scanMaxMs, (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency);
                if (scan != null) return;
            }
            for (int count = 0; count < 100 && queue.Count > 0; count++)
            {
                var e = queue.Dequeue();
                if (!e.Texture || e.Offered || e.Excluded != null || scanBound.Contains(e.Texture)) continue;
                if (!ImageOffloadPolicy.Due(e.Last, song)) continue;
                if (!DescriptorMatches(e)) { Reject(e, "texture-replaced"); continue; }
#if AUTOTEST
                if (verify)
                {
                    var read = AsyncGPUReadback.Request(e.Texture, 0); read.WaitForCompletion();
                    if (read.hasError) throw new InvalidDataException("verify capture failed");
                    e.VerifyHash = Digest(read.GetData<byte>());
                }
#endif
                e.Resource = dxgi.Resource(e.NativeTexture);
                e.Reclaimed = e.NeedsUpload = false;
                e.Offered = true; liveOffers++; // retain the lease even if the native call fails
                dxgi.Offer(e.Resource);
            }
        }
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
#endif
        static bool DescriptorMatches(Entry e) => e.Texture && e.Texture.width == e.Width && e.Texture.height == e.Height
            && e.Texture.format == TextureFormat.RGBA32 && e.Texture.mipmapCount == 1 && !e.Texture.isReadable;
        static void Reject(Entry e, string why)
        { Exclude(e, why); excluded.TryGetValue(why, out int n); excluded[why] = n + 1; }
        static void CancelPending()
        {
            queue?.Clear(); scan?.Dispose(); scan = null; scanBound = null;
        }
        static void Reclaim(Entry e)
        {
            if (!e.Offered || e.Reclaimed) return;
            e.NeedsUpload = dxgi.Reclaim(e.Resource);
            e.Reclaimed = true; reclaimed++;
            if (e.NeedsUpload) discarded++;
        }
        static void Restore(Entry e, bool refill)
        {
            if (!e.Offered) return;
            Reclaim(e);
            if (e.NeedsUpload && refill)
            {
                var watch = Stopwatch.StartNew();
                bool wasRestoring = restoring; restoring = true;
                try { using (var replay = Task.Run(() => Read(e)).GetAwaiter().GetResult()) Refill(e, replay); }
                finally { restoring = wasRestoring; reloadMs += watch.Elapsed.TotalMilliseconds; }
            }
            FinishRestore(e, refill);
        }
        static void Refill(Entry e, Replay replay)
        {
            if (replay.Error == null)
            { Upload(e, replay.Pixels); e.NeedsUpload = false; reloaded++; }
            else
            {
                sourceFallbacks++; Lg.I("[offload] original loader " + e.Key + ": " + replay.Error.Message);
                LoadChangedFile(e); e.NeedsUpload = false; reloaded++;
            }
        }
        static void FinishRestore(Entry e, bool refill)
        {
#if AUTOTEST
            if (refill && e.VerifyHash != null)
            {
                var request = AsyncGPUReadback.Request(e.Texture, 0); request.WaitForCompletion(); verified++;
                if (request.hasError || !Equal(e.VerifyHash, Digest(request.GetData<byte>())))
                { different++; throw new InvalidDataException("verify GPU bytes differ (including intentional file updates)"); }
            }
            e.VerifyHash = null;
#endif
            e.Offered = false; liveOffers--; ImageOffloadDxgi.Drop(e.Resource); e.Resource = IntPtr.Zero;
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
                foreach (var v in visuals)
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
            finally { if (fresh) { records.Remove(fresh); UnityEngine.Object.Destroy(fresh); } }
        }
        static readonly Dictionary<Texture2D, TextureManager.CustomSprite> replacements = new Dictionary<Texture2D, TextureManager.CustomSprite>();
        static void Upload(Entry e, ImageOffloadPngReplay.Payload pixels)
        {
            if (!DescriptorMatches(e)) throw new InvalidOperationException("texture changed while offered");
            var temp = new Texture2D(e.Width, e.Height, e.Texture.graphicsFormat, TextureCreationFlags.None);
            try { temp.LoadRawTextureData(pixels.Pixels, pixels.Length); temp.Apply(false, true); Graphics.CopyTexture(temp, e.Texture); }
            finally { UnityEngine.Object.Destroy(temp); }
        }
        internal static void RestoreAll()
        {
            if (entries == null || restoring) return;
            // Setup runs once per decoration at load: nothing outstanding means nothing to scan.
            if (liveOffers == 0) { CancelPending(); return; }
            var watch = Stopwatch.StartNew();
            bool wasRestoring = restoring; restoring = true; int offeredCount = 0;
            try
            {
                CancelPending();
                var offered = entries.Values.Where(e => e.Offered).ToArray(); offeredCount = offered.Length;
                foreach (var e in offered) Reclaim(e);
                var jobs = offered.Where(e => e.NeedsUpload).ToArray();
                if (jobs.Length > 0)
                {
                    long reloadStart = Stopwatch.GetTimestamp();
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
                            { var item = ready.Take(); using (item.replay) Refill(item.entry, item.replay); }
                        }
                        finally
                        {
                            cancel.Cancel(); Task.WaitAll(workers);
                            while (ready.TryTake(out var item)) item.replay.Dispose();
                            reloadMs += (Stopwatch.GetTimestamp() - reloadStart) * 1000.0 / Stopwatch.Frequency;
                        }
                    }
                }
                foreach (var e in offered) FinishRestore(e, true);
            }
            finally
            {
                restoring = wasRestoring; restoreMs = watch.Elapsed.TotalMilliseconds;
                if (offeredCount > 0) Lg.I("[offload] restore totalMs=" + restoreMs.ToString("F1") + " workers=" + ImagePrefetch.OffloadWorkerCount + " " + Status());
            }
        }
        static void ClearPlan()
        {
            if (entries != null && entries.Values.Any(e => e.Offered)) throw new InvalidOperationException("outstanding offload lease");
            entries?.Clear(); excluded?.Clear(); holder = null; prepared = budgetAllows = false;
        }
        static void Fail(Exception ex)
        {
            roundFailed = true; reason = ex.Message; Lg.I("[offload] round disabled: " + reason);
            RestoreAll();
        }
        internal static void Shutdown()
        {
            if (!enabled && hooks == null) return;
            RestoreAll(); ClearPlan();
            Application.quitting -= Quitting;
            UnityEngine.SceneManagement.SceneManager.activeSceneChanged -= SceneChanged;
            hooks?.UnpatchAll(Owner); hooks = null; enabled = false;
            force = verify = false;
            if (runner) UnityEngine.Object.Destroy(runner.gameObject); runner = null;
            dxgi?.Dispose(); dxgi = null; records?.Clear(); replacements.Clear();
        }
        internal static string Status() => "OFFLOAD enabled=" + enabled + " prepared=" + prepared + " failed=" + roundFailed
            + " offered=" + (entries?.Values.Count(e => e.Offered) ?? 0) + " MB=" + ((entries?.Values.Where(e => e.Offered).Sum(e => (long)e.Width * e.Height * 4) ?? 0) >> 20)
            + " reclaimed=" + reclaimed + " discarded=" + discarded + " reloaded=" + reloaded + " reloadMs=" + reloadMs.ToString("F1")
            + " safety=" + safety + " verified=" + verified + " different=" + different + " sourceFallback=" + sourceFallbacks
            + " restoreMs=" + restoreMs.ToString("F1") + " sourceMB=0"
            + " songMainMs=" + songMainMs.ToString("F3") + " songMaxFrameMs=" + songMaxFrameMs.ToString("F3")
            + " scanMaxMs=" + scanMaxMs.ToString("F3") + " restoreWorkers=" + ImagePrefetch.OffloadWorkerCount + " gpuOwner=" + gpuBlocked
            + " waitingTime=" + waitingTime + " bound=" + boundCount + " queued=" + (queue?.Count ?? 0)
            + " force=" + force + " verify=" + verify + " rewinds=" + rewinds + " sceneChanges=" + sceneChanges + " boundaries=[" + string.Join(",", boundaryCalls.Select(kv => kv.Key + ":" + kv.Value)) + "] excluded=[" + (excluded == null ? "" : string.Join(",", excluded.Select(kv => kv.Key + ":" + kv.Value))) + "] " + reason;
#if AUTOTEST
        internal static string Command(string command)
        {
            switch (command.Trim())
            {
                case "on": Main.Config.ImageOffload = true; Configure(true); break;
                case "off": RestoreAll(); Main.Config.ImageOffload = false; Configure(false); break;
                case "force": force = true; nextPoll = 0; break;
                case "restore": RestoreAll(); force = false; prepared = false; break;
                case "verify": verify = true; break;
                case "status": break;
                default: throw new ArgumentException("offload on|off|status|force|restore|verify");
            }
            return Status();
        }
#endif
    }
    internal sealed class ImageOffloadRunner : MonoBehaviour
    {
        IEnumerator Start() { while (true) { yield return new WaitForEndOfFrame(); ImageOffload.Tick(); } }
    }
}
