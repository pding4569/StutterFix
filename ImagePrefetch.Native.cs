using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using System.Threading;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    public static partial class ImagePrefetch
    {
        private static bool nativeFactoryPatched, nativeSpritePatched;
        private static Harmony nativeHarmony;
        private static MethodBase nativeLoadMethod, nativeSpriteMethod;
        private static bool nativeHooks, timingHooks;
        private static NativeTextureWork nativeWork;
        private static string nativeLast = "no_sample";
        private static int nativeLoadId, nativeDrains;
        [ThreadStatic] private static int nativeSpriteDepth;

        private static void InitNativeHooks(Harmony harmony, MethodBase load)
        {
            nativeHarmony = harmony;
            nativeLoadMethod = load;
            nativeSpriteMethod = null;
            nativeHooks = timingHooks = nativeFactoryPatched = nativeSpritePatched = false;
        }

        private static void ConfigureNativeHooks(bool native, bool timing)
        {
            if (nativeHooks == native && timingHooks == timing) return;
            var load = AccessTools.Method(typeof(ImagePrefetch), nameof(NativeLoadTranspiler));
            var sprite = AccessTools.Method(typeof(ImagePrefetch), nameof(NativeSpriteTranspiler));
            if (nativeHooks || timingHooks)
            {
                if (nativeSpriteMethod != null) nativeHarmony.Unpatch(nativeSpriteMethod, sprite);
                nativeHarmony.Unpatch(nativeLoadMethod, load);
            }
            nativeFactoryPatched = nativeSpritePatched = false;
            nativeHooks = native;
            timingHooks = timing;
            if (!native && !timing) return;
            try
            {
                nativeSpriteMethod = AccessTools.Method(typeof(TextureManager), nameof(TextureManager.GetOrAddSprite));
                nativeHarmony.Patch(nativeLoadMethod, transpiler: new HarmonyMethod(load) { priority = Priority.Last });
                if (nativeSpriteMethod != null)
                    nativeHarmony.Patch(nativeSpriteMethod, transpiler: new HarmonyMethod(sprite) { priority = Priority.Last });
            }
            catch (Exception ex)
            {
                ConfigureNativeHooks(false, false);
                Lg.I("NATIVETEX patch_error=" + ex.GetType().Name);
            }
        }

        private static IEnumerable<CodeInstruction> NativeLoadTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            var code = new List<CodeInstruction>(instructions);
            var loadImage = AccessTools.Method(typeof(ImagePrefetch), nameof(LoadImage));
            int call = code.FindIndex(i => i.Calls(loadImage));
            nativeFactoryPatched = nativeHooks && call >= 0 && PatchNativeFactory(code, call);
#if AUTOTEST
            if (timingHooks)
            {
                if (!nativeFactoryPatched && TryFindTextureConstructor(code, call, out int ctor))
                {
                    code[ctor].opcode = OpCodes.Call;
                    code[ctor].operand = AccessTools.Method(typeof(ImagePrefetch), nameof(TimedTextureCtor));
                }
                PatchNativeTiming(code);
            }
#endif
            return code;
        }

        private static bool TryFindTextureConstructor(List<CodeInstruction> code, int loadImage, out int ctor)
        {
            ctor = loadImage - 4;
            return ctor >= 0 && code[ctor].opcode == OpCodes.Newobj &&
                Equals(code[ctor].operand, AccessTools.Constructor(typeof(Texture2D),
                    new[] { typeof(int), typeof(int), typeof(TextureFormat), typeof(bool) }));
        }

        // Match only the contiguous constructor/store/load/LoadImage sequence;
        // retain the game's file check, status, name, shrink, Apply and wrap code.
        private static bool PatchNativeFactory(List<CodeInstruction> code, int loadImage)
        {
            if (!TryFindTextureConstructor(code, loadImage, out int ctor)) return false;
            var store = code[ctor + 1];
            var loadTexture = code[ctor + 2];
            var loadData = code[ctor + 3];
            int slot = LocalSlot(store, true);
            int dataSlot = LocalSlot(loadData, false);
            if (slot < 0 || dataSlot < 0 || slot == dataSlot || slot != LocalSlot(loadTexture, false)) return false;
            // Harmony's Label field is compiled against the game's mscorlib.
            var labels = AccessTools.Field(typeof(CodeInstruction), "labels");
            if (labels == null) return false;
            for (int i = ctor; i <= loadImage; i++)
                if (!(labels.GetValue(code[i]) is System.Collections.IList list) || list.Count != 0 || code[i].blocks.Count != 0) return false;

            var data = new CodeInstruction(loadData.opcode, loadData.operand);
            var address = CodeInstruction.LoadLocal(slot, useAddress: true);
            var factory = AccessTools.Method(typeof(ImagePrefetch), nameof(LoadImageWithTexture));
            if (factory == null) return false;
            code[ctor] = data;
            code[ctor + 1] = address;
            code[ctor + 2] = new CodeInstruction(OpCodes.Nop);
            code[ctor + 3] = new CodeInstruction(OpCodes.Nop);
            code[loadImage].operand = factory;
            return true;
        }

        private static int LocalSlot(CodeInstruction instruction, bool store)
        {
            var op = instruction.opcode;
            if (op == (store ? OpCodes.Stloc_0 : OpCodes.Ldloc_0)) return 0;
            if (op == (store ? OpCodes.Stloc_1 : OpCodes.Ldloc_1)) return 1;
            if (op == (store ? OpCodes.Stloc_2 : OpCodes.Ldloc_2)) return 2;
            if (op == (store ? OpCodes.Stloc_3 : OpCodes.Ldloc_3)) return 3;
            if (op != (store ? OpCodes.Stloc : OpCodes.Ldloc) && op != (store ? OpCodes.Stloc_S : OpCodes.Ldloc_S)) return -1;
            switch (instruction.operand)
            {
                case System.Reflection.LocalVariableInfo local: return local.LocalIndex;
                case byte index: return index;
                case ushort index: return index;
                case int index: return index;
                default: return -1;
            }
        }

        private static IEnumerable<CodeInstruction> NativeSpriteTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            var code = new List<CodeInstruction>(instructions);
#if AUTOTEST
            if (timingHooks)
            {
                var spriteCtor = AccessTools.Constructor(typeof(TextureManager.CustomSprite), new[] {
                    typeof(Texture2D), typeof(DateTime), typeof(bool), typeof(bool), typeof(float), typeof(SpriteMeshType) });
                foreach (var instruction in code)
                    if (instruction.opcode == OpCodes.Newobj && Equals(instruction.operand, spriteCtor))
                    {
                        instruction.opcode = OpCodes.Call;
                        instruction.operand = AccessTools.Method(typeof(ImagePrefetch), nameof(TimedSpriteCtor));
                    }
            }
#endif
            if (!nativeHooks) return code;
            var load = AccessTools.Method(typeof(TextureManager), nameof(TextureManager.LoadTexture));
            int call = -1;
            for (int i = 0; i < code.Count; i++)
            {
                if (!code[i].Calls(load)) continue;
                if (call >= 0) { nativeSpritePatched = false; return code; }
                call = i;
            }
            nativeSpritePatched = call >= 0;
            if (nativeSpritePatched)
                code[call].operand = AccessTools.Method(typeof(ImagePrefetch), nameof(LoadNativeSpriteTexture));
            return code;
        }

#if AUTOTEST
        private static Texture2D TimedTextureCtor(int width, int height, TextureFormat format, bool mipChain)
        {
            long t = NativeTexAudit.StartStage();
            var texture = new Texture2D(width, height, format, mipChain);
            NativeTexAudit.EndStage(NativeTexAudit.Stage.LegacyCtor, t);
            return texture;
        }

        private static void PatchNativeTiming(List<CodeInstruction> code)
        {
            var name = AccessTools.PropertySetter(typeof(UnityEngine.Object), nameof(UnityEngine.Object.name));
            var filename = AccessTools.Method(typeof(System.IO.Path), nameof(System.IO.Path.GetFileName), new[] { typeof(string) });
            var wrap = AccessTools.PropertySetter(typeof(Texture), nameof(Texture.wrapMode));
            var apply = AccessTools.Method(typeof(Texture2D), nameof(Texture2D.Apply), new[] { typeof(bool), typeof(bool) });
            foreach (var instruction in code)
            {
                string hook = instruction.Calls(name) ? nameof(TimedTextureName)
                    : instruction.Calls(filename) ? nameof(TimedFilename)
                    : instruction.Calls(wrap) ? nameof(TimedWrapMode)
                    : instruction.Calls(apply) ? nameof(TimedTextureApply) : null;
                if (hook == null) continue;
                instruction.opcode = OpCodes.Call;
                instruction.operand = AccessTools.Method(typeof(ImagePrefetch), hook);
            }
        }

        private static string TimedFilename(string path)
        {
            long t = NativeTexAudit.StartStage();
            string filename = System.IO.Path.GetFileName(path);
            NativeTexAudit.EndStage(NativeTexAudit.Stage.Filename, t);
            return filename;
        }

        private static void TimedTextureName(UnityEngine.Object texture, string name)
        {
            long t = NativeTexAudit.StartStage();
            texture.name = name;
            NativeTexAudit.EndStage(NativeTexAudit.Stage.Name, t);
        }

        private static void TimedWrapMode(Texture texture, TextureWrapMode mode)
        {
            long t = NativeTexAudit.StartStage();
            texture.wrapMode = mode;
            NativeTexAudit.EndStage(NativeTexAudit.Stage.WrapMode, t);
        }

        private static void TimedTextureApply(Texture2D texture, bool updateMipmaps, bool makeNoLongerReadable)
        {
            long t = NativeTexAudit.StartStage();
            texture.Apply(updateMipmaps, makeNoLongerReadable);
            NativeTexAudit.EndStage(NativeTexAudit.Stage.Apply, t);
        }

        private static TextureManager.CustomSprite TimedSpriteCtor(Texture2D texture, DateTime modified,
            bool internalLevel, bool bundle, float ppu, SpriteMeshType mesh)
        {
            long t = NativeTexAudit.StartStage();
            var sprite = new TextureManager.CustomSprite(texture, modified, internalLevel, bundle, ppu, mesh);
            NativeTexAudit.EndStage(NativeTexAudit.Stage.SpriteCtor, t);
            return sprite;
        }
#endif

        private static Texture2D LoadNativeSpriteTexture(string path, out ADOFAI.LoadResult status, int maxSide)
        {
            if (nativeWork == null) return TextureManager.LoadTexture(path, out status, maxSide);
            nativeSpriteDepth++;
            try { return TextureManager.LoadTexture(path, out status, maxSide); }
            finally { nativeSpriteDepth--; }
        }

        private static NativeTextureWork StartNativeTextures()
        {
            if (Main.Config?.NativeTexCreate != true) return null;
            var batch = BeginNativeTextures();
            if (batch == null) return null;
            int workers = batch.ConcurrentCreates == true ? Math.Max(1, Math.Min(2, Main.Config.NativeTexWorkers)) : 1;
            var work = new NativeTextureWork(batch, workers);
            try
            {
                work.Start();
                return work;
            }
            catch (Exception ex)
            {
                lock (gate) { work.Close(); work.Complete(); }
                nativeLast = "worker_start_error";
                Lg.I("NATIVETEX_OPEN reason=" + nativeLast + " error=" + ex.GetType().Name);
                return null;
            }
        }

        private static NativeTexCreate.Batch BeginNativeTextures()
        {
            string reason;
            if (!nativeFactoryPatched || !nativeSpritePatched) reason = "game_il_unsupported";
            else if (ADOBase.isLevelEditor || ADOBase.isInternalLevel || ADOBase.isBundleLevel || GCS.internalLevelName != null) reason = "scene_excluded";
            else if (Resilience.SafeMode || (TexCompress.Planned && !NativeDirectDxt)) reason = "compression_or_safe_mode";
            else
            {
                var batch = NativeTexCreate.Open(out reason, (long)SystemInfo.graphicsMemorySize << 20,
                    (long)Math.Max(0, MaxPendingMB) << 20);
                if (batch != null) { nativeLast = "ready"; return batch; }
            }
            nativeLast = reason;
            Lg.I("NATIVETEX_OPEN reason=" + reason);
            return null;
        }

        private static bool LoadImageWithTexture(int width, int height, TextureFormat format, bool mipChain,
            byte[] data, out Texture2D texture)
        {
            if (nativeSpriteDepth > 0 && running && loadMaxSide == -1 && data != null &&
                markers != null && markers.TryGetValue(data, out var item) && CanWrap(item))
            {
                long t0 = Stopwatch.GetTimestamp();
                texture = item.Native.Wrap();
                if (texture)
                {
                    bool blocks = item.Native.Format != TextureFormat.RGBA32;
                    try
                    {
                        RegisterTextureMetadata(texture, item);
                        if (!blocks && item.Offload != null)
                        {
#if AUTOTEST
                            item.Offload.ExternalTexture = true;
#endif
                            ImageOffload.RecordUpload(texture, item.Offload);
                        }
                        if (blocks && !item.Bc7) TexCompress.MarkAlreadyCompressed(texture);
                    }
                    catch (Exception ex)
                    {
                        UnityEngine.Object.Destroy(texture);
                        texture = null;
                        Lg.I("NATIVETEX adopt_error=" + ex.GetType().Name);
                    }
                    if (texture)
                    {
                        markers.Remove(data);
                        try
                        {
                            if (item.Bc7) Bc7Used++;
                            used++;
                            putMs += NativeTexCreate.Ms(Stopwatch.GetTimestamp() - t0);
#if AUTOTEST
                            var payload = blocks ? item.Blocks : item.Pixels;
                            long bytes = blocks ? item.BlockSize : item.Size;
                            CaptureAuditPayload(payload, checked((int)bytes));
                            NativeTexAudit.CompareImage(item.Path, payload, bytes, texture);
#endif
                            return true;
                        }
                        finally { ReleaseTakenImage(item); }
                    }
                }
            }
#if AUTOTEST
            if (timingHooks) texture = TimedTextureCtor(width, height, format, mipChain);
            else
#endif
                texture = new Texture2D(width, height, format, mipChain);
            return LoadImage(texture, data);
        }

        private static bool NativeDirectDxt => TexCompress.OwnOption && !Compat.Pacl2 && !Compat.Pacl2Lossy;

        private static bool CanWrap(Item item)
        {
            if (item.Native == null || (Edition.Dev && (item.Extra || item.Jpg))) return false;
            if (item.Native.Format == TextureFormat.RGBA32)
                return !TexCompress.Planned;
            if (item.Bc7) return !TexCompress.Planned && item.BlocksReady;
            // Only the low-end option's already-final DXT upload qualifies.
            // PACL2 owns its Compress/Apply sequence even when it uses cached blocks.
            return NativeDirectDxt && item.BlocksReady && (item.CachedBlocks || TexCompress.DirectAllowed);
        }

        private sealed class NativeTextureWork
        {
            private const int QueueLimit = 64;
            private readonly SortedSet<Item> uploads = new SortedSet<Item>(
                Comparer<Item>.Create((a, b) => a.Index.CompareTo(b.Index)));
            private readonly Queue<(IntPtr Pixels, IntPtr Blocks, NativeTexCreate.Prepared Texture, long Bytes)> retired
                = new Queue<(IntPtr, IntPtr, NativeTexCreate.Prepared, long)>();
            private readonly int workerCount;
            private readonly int loadId = ++nativeLoadId;
            private int producers, queuePeak, queueFull, lateQueued, lateInFlight;
            private long retiredBytes, retiredPeak, freedBytes, freeTicks;
            private bool closed, cleanupComplete;
            internal readonly NativeTexCreate.Batch Batch;
            internal long RetiredBytes => retiredBytes; // gate held

            internal NativeTextureWork(NativeTexCreate.Batch batch, int workerCount)
            {
                Batch = batch;
                this.workerCount = workerCount;
            }

            internal void Start()
            {
                Interlocked.Increment(ref nativeDrains);
                try { NewThread(ReleaseLoop, "StutterFix.ImageFree").Start(); }
                catch
                {
                    Interlocked.Decrement(ref nativeDrains);
                    Batch.Dispose();
                    throw;
                }
                for (int i = 0; i < workerCount; i++)
                    StartProducer(CreateLoop, "StutterFix.ImageGpu" + i);
            }

            private static Thread NewThread(ThreadStart work, string name) => new Thread(work)
                { IsBackground = true, Name = name, Priority = System.Threading.ThreadPriority.BelowNormal };

            internal Thread StartProducer(ThreadStart work, string name)
            {
                var thread = NewThread(() =>
                {
                    try { work(); }
                    finally { lock (gate) { producers--; Monitor.PulseAll(gate); } }
                }, name);
                lock (gate)
                {
                    producers++;
                    try { thread.Start(); }
                    catch { producers--; Monitor.PulseAll(gate); throw; }
                }
                return thread;
            }

            // Queue only a reference. The payload is pinned when a GPU worker
            // claims it. Taking/skipping a queued item cancels it immediately.
            // All queue and Item transitions use ImagePrefetch.gate.
            internal void Enqueue(Item item, TextureFormat format)
            {
                if (closed || item.State != 2 || item.Requested || item.Abandoned) return;
                if (uploads.Count == QueueLimit)
                {
                    queueFull++;
                    var last = uploads.Max;
                    if (item.Index >= last.Index) return;
                    Cancel(last);
                }
                item.NativeFormat = format;
                item.NativePending = uploads.Add(item);
                queuePeak = Math.Max(queuePeak, uploads.Count);
                // The publisher pulses gate after the CPU payload is ready.
            }

            internal bool Cancel(Item item)
            {
                if (!item.NativePending || !uploads.Remove(item)) return false;
                item.NativePending = false;
                return true;
            }

            internal void Take(Item item)
            {
                if (!item.NativePending) return;
                if (Cancel(item)) lateQueued++;
                else lateInFlight++;
                Batch.NoteLate();
            }

            internal void Close()
            {
                closed = true;
                foreach (var item in uploads) item.NativePending = false;
                uploads.Clear();
                Monitor.PulseAll(gate);
            }

            internal void Complete()
            {
                cleanupComplete = true;
                Monitor.PulseAll(gate);
            }

            internal void Retire(IntPtr pixels, IntPtr blocks, NativeTexCreate.Prepared texture, long bytes)
            {
                if (pixels == IntPtr.Zero && blocks == IntPtr.Zero && texture == null) return;
                bool wake = retired.Count == 0;
                retired.Enqueue((pixels, blocks, texture, bytes));
                retiredBytes += bytes;
                retiredPeak = Math.Max(retiredPeak, retiredBytes);
                if (wake) Monitor.PulseAll(gate);
            }

            private void CreateLoop()
            {
                while (true)
                {
                    Item item;
                    TextureFormat format;
                    IntPtr data;
                    long bytes;
                    lock (gate)
                    {
                        while (!closed && uploads.Count == 0) Monitor.Wait(gate);
                        if (closed) return;
                        item = uploads.Min;
                        uploads.Remove(item);
                        format = item.NativeFormat;
                        bool blocks = format != TextureFormat.RGBA32;
                        data = blocks ? item.Blocks : item.Pixels;
                        bytes = blocks ? item.BlockSize : item.Size;
                        item.InFlight++;
                    }
                    NativeTexCreate.Prepared prepared = null;
                    try { prepared = Batch.Create(format, item.Width, item.Height, data, bytes); }
                    finally
                    {
                        lock (gate)
                        {
                            item.NativePending = false;
                            item.InFlight--;
                            if (!closed && item.State == 2 && !item.Abandoned)
                            {
                                item.Native = prepared;
                                prepared = null;
                            }
                            ReleaseIfDone(item);
                            // In-flight work can finish after the Unity fallback.
                            Retire(IntPtr.Zero, IntPtr.Zero, prepared, 0);
                        }
                    }
                }
            }

            private void ReleaseLoop()
            {
                while (true)
                {
                    (IntPtr Pixels, IntPtr Blocks, NativeTexCreate.Prepared Texture, long Bytes) entry;
                    lock (gate)
                    {
                        while (retired.Count == 0 && (!cleanupComplete || producers != 0)) Monitor.Wait(gate);
                        if (retired.Count == 0) break;
                        entry = retired.Dequeue();
                    }
                    long start = Stopwatch.GetTimestamp();
                    if (entry.Pixels != IntPtr.Zero) Marshal.FreeHGlobal(entry.Pixels);
                    if (entry.Blocks != IntPtr.Zero) Marshal.FreeHGlobal(entry.Blocks);
                    entry.Texture?.Dispose();
                    lock (gate)
                    {
                        freeTicks += Stopwatch.GetTimestamp() - start;
                        freedBytes += entry.Bytes;
                        long limit = (long)MaxPendingMB << 20;
                        bool wasFull = ReferenceEquals(nativeWork, this) && pendingBytes + retiredBytes > limit;
                        retiredBytes -= entry.Bytes;
                        if (wasFull && pendingBytes + retiredBytes <= limit) Monitor.PulseAll(gate);
                    }
                }
                try
                {
                    Batch.Dispose();
                    try { if (Main.Entry != null) Lg.I("NATIVETEX_DRAIN " + Summary); }
                    catch { }  // The mod logger can disappear while a stopped load drains.
                }
                finally { Interlocked.Decrement(ref nativeDrains); }
            }

            internal string Summary
            {
                get
                {
                    lock (gate)
                        return FormattableString.Invariant(
                            $"load_id={loadId} gpu_workers={workerCount} gpu_queue_peak={queuePeak} gpu_queue_full={queueFull} gpu_late_queued={lateQueued} gpu_late_in_flight={lateInFlight} free_peak_bytes={retiredPeak} free_pending_bytes={retiredBytes} freed_bytes={freedBytes} free_worker_ms={NativeTexCreate.Ms(freeTicks):F2} {Batch.Summary}");
                }
            }
        }

        // Called under gate. Clear the item's ownership before the background
        // releaser sees the buffers, or return the legacy buffers synchronously.
        private static void ReleaseImageStorage(Item item, bool pixels, bool blocks, bool texture = false)
        {
            var pixelPtr = pixels ? item.Pixels : IntPtr.Zero;
            var blockPtr = blocks ? item.Blocks : IntPtr.Zero;
            var prepared = texture ? item.Native : null;
            if (pixels) item.Pixels = IntPtr.Zero;
            if (blocks) item.Blocks = IntPtr.Zero;
            if (texture) item.Native = null;
            if (item.NativeOwner != null)
            {
                long bytes = (pixelPtr != IntPtr.Zero ? item.Size : 0) + (blockPtr != IntPtr.Zero ? item.BlockSize : 0);
                item.NativeOwner.Retire(pixelPtr, blockPtr, prepared, bytes);
            }
            else
            {
                if (pixelPtr != IntPtr.Zero) Marshal.FreeHGlobal(pixelPtr);
                if (blockPtr != IntPtr.Zero) Marshal.FreeHGlobal(blockPtr);
            }
        }

        private static void ReleaseTransferredBlocks(Item item, IntPtr blocks, long bytes)
        {
            lock (gate)
            {
                if (item.InFlight != 0) item.TransferredBlocks = blocks;
                else item.NativeOwner.Retire(IntPtr.Zero, blocks, null, bytes);
            }
        }

        internal static int NativeTexDrains => Volatile.Read(ref nativeDrains);

        internal static string NativeTexStatus =>
            $"enabled={Main.Config?.NativeTexCreate == true} mode=ShellUpdate exports={SfNative.NativeTexReady} factory={nativeFactoryPatched} sprite={nativeSpritePatched} drains={NativeTexDrains} last=[{nativeLast}] {NativeTexLeaseRunner.Status}";
    }
}
