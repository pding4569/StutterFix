using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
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
        [ThreadStatic] private static int nativeSpriteDepth;

        // As in T5, only GetOrAddSprite may consume an external texture.
        // Leave both original call sites alone with LoadVTexPre disabled.
        private static void InstallDwellSprite(Harmony harmony)
        {
            nativeSpritePatched = false;
            if (Main.Config?.LoadVTexPre != true) return;
            try
            {
                var sprite = AccessTools.Method(typeof(TextureManager), nameof(TextureManager.GetOrAddSprite));
                if (sprite != null) harmony.Patch(sprite, transpiler: new HarmonyMethod(typeof(ImagePrefetch), nameof(NativeSpriteTranspiler)) { priority = Priority.Last });
            }
            catch (Exception ex) { Lg.I("[미리 하기] 스프라이트 후크 실패 " + ex.Message); }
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

        private static Texture2D LoadNativeSpriteTexture(string path, out ADOFAI.LoadResult status, int maxSide)
        {
            if (adopted == null) return TextureManager.LoadTexture(path, out status, maxSide);
            nativeSpriteDepth++;
            try { return TextureManager.LoadTexture(path, out status, maxSide); }
            finally { nativeSpriteDepth--; }
        }

        // One owner per selection. Seal publishes a fixed set of completed SRVs.
        // No loader waits for a file read, decompression or driver call.
        sealed class DwellTexture
        {
            internal NativeTexCreate.Prepared Native;
            internal TextureFormat Format;
            internal int Width, Height;
            internal long Bytes, Published;
            internal ulong Hash;
        }

        sealed class DwellBatch
        {
            internal readonly string Level;
            readonly LevelFileStamp stamp;
            readonly DwellHint hint;
            readonly int limit = SystemInfo.maxTextureSize, maxSide = MaxSide;
            readonly bool extra = ExtraFormats, pad = PadEnabled;
            readonly long capacity = (long)SystemInfo.graphicsMemorySize << 20;
            readonly CancellationTokenSource cancel = new CancellationTokenSource();
            readonly object sync = new object();
            readonly Dictionary<string, DwellTexture> ready = new Dictionary<string, DwellTexture>(StringComparer.OrdinalIgnoreCase);
            readonly Prediction plan = new Prediction { speculative = true };
            readonly long started = Stopwatch.GetTimestamp();
            internal volatile string Phase = "sample";
            internal Thread Worker;
            long opened;
            internal int Side;
            long budget, bytes;
            float usedMB;
            NativeTexCreate.Batch native;

            internal DwellBatch(string level, LevelFileStamp stamp, DwellHint hint)
            {
                Level = level; this.stamp = stamp; this.hint = hint;
                plan.cancel = cancel.Token;
            }

            internal bool Expired => opened == 0
                ? Stopwatch.GetTimestamp() - started > Stopwatch.Frequency * 180L
                : Stopwatch.GetTimestamp() - opened > Stopwatch.Frequency * 60L;
            internal string Status
            {
                get { lock (sync) return $"phase={Phase} texReady={ready.Count} bytes={bytes} budget={budget} side={Side}"; }
            }

            internal bool UnderPressure()
            {
                if (Worker == null || opened != 0) return false;
                var sample = SystemMonitor.VideoMemory;
                if (sample == null || Stopwatch.GetTimestamp() - sample.Timestamp > 3L * Stopwatch.Frequency) return true;
                // At most one third of headroom including our own allocations:
                // 3 * held <= free + held. Retire the whole selection on pressure.
                lock (sync) return bytes > (capacity - sample.UsedBytes) / 2;
            }

            internal void TryStart()
            {
                if (opened != 0 || Worker != null) return;
                var sample = SystemMonitor.VideoMemory;
                if (sample == null || sample.UsedBytes <= 0 || Stopwatch.GetTimestamp() - sample.Timestamp > 3L * Stopwatch.Frequency) return;
                usedMB = sample.UsedBytes / 1048576f;
                // T5 also checks every reservation against current headroom.
                budget = Math.Min((long)MaxPendingMB << 20, (capacity - sample.UsedBytes) / 3);
                if (budget <= 0) { Phase = "no_budget"; return; }
                native = NativeTexCreate.Open(out string reason, capacity, budget);
                if (native == null) { Phase = reason; Seal(); return; }
                try
                {
                    Phase = "plan";
                    var thread = new Thread(Work) { IsBackground = true, Name = "StutterFix.CLS.Texture", Priority = System.Threading.ThreadPriority.BelowNormal };
                    thread.Start();
                    Worker = thread;
                }
                catch { native.Dispose(); throw; }
            }

            // Compare the current usage with the pre-allocation floor. Never
            // credit textures created after the PDH sample. PDH is an estimate.
            internal float AdjustUsage(float used)
            {
                var sample = SystemMonitor.VideoMemory;
                if (sample == null || used <= usedMB) return used;
                long charge = 0;
                lock (sync) foreach (var tex in ready.Values)
                    if (tex.Published <= sample.Timestamp) charge += tex.Bytes;
                return Math.Max(usedMB, used - charge / 1048576f);
            }

            internal void Seal()
            {
                if (opened == 0) opened = Stopwatch.GetTimestamp();
                lock (sync) cancel.Cancel();
            }

            internal int Count { get { lock (sync) return ready.Count; } }
            internal bool Matches(string level)
            {
                if (Count == 0 || !SameLevel(level) || !stamp.Matches(LevelFileStamp.ReadPath(Level, false))
                    || maxSide != MaxSide || Side != sideNow || extra != ExtraFormats || limit != SystemInfo.maxTextureSize
                    || TexCompress.Planned || Resilience.SafeMode || ADOBase.isLevelEditor || ADOBase.isInternalLevel
                    || ADOBase.isBundleLevel || GCS.internalLevelName != null) return false;
                if (fitPaths == null) return plan.fitPaths == null && (maxSide != Auto
                    || plan.FitDeferred == FitDeferred && plan.FitSide == FitSide);
                if (plan.fitPaths == null || fitPaths.Count != plan.fitPaths.Count || plan.FitSide != FitSide
                    || plan.FitRejectSide != FitRejectSide || plan.FitLowGate != FitLowGate
                    || plan.FitPad != FitPad || plan.FitAllPlanned != FitAllPlanned) return false;
                foreach (string path in fitPaths)
                    if (!plan.fitPaths.Contains(FullPath(path))) return false;
                return true;
            }

            internal bool SameLevel(string path) => string.Equals(Level, FullPath(path), StringComparison.OrdinalIgnoreCase);

            internal void Attach(List<Item> list)
            {
                foreach (var item in list) ready.TryGetValue(FullPath(item.Path), out item.Dwell);
            }

            internal void Release()
            {
                Seal();
                foreach (var tex in ready.Values) tex.Native.Dispose();
                ready.Clear();
            }

            void Work()
            {
                try
                {
                    var paths = new List<string>();
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var dims = new List<long>();
                    var byPath = new List<KeyValuePair<string, long>>();
                    var header = new byte[24];
                    string dir = Path.GetDirectoryName(Level);
                    string prefix = dir.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                    long total = 0;
                    int big = 0;
                    foreach (var name in hint.Names)
                    {
                        plan.cancel.ThrowIfCancellationRequested();
                        if (Path.IsPathRooted(name)) continue;
                        string path = Path.GetFullPath(Path.Combine(dir, name));
                        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !seen.Add(path)
                            || !ReadDims(path, out int w, out int h, header)) continue;
                        long area = (long)w * h;
                        long packed = ((long)w << 32) | (uint)h;
                        dims.Add(packed);
                        byPath.Add(new KeyValuePair<string, long>(path, packed));
                        total = checked(total + area * 4);
                        if (Math.Max(w, h) > PredictSide) big++;
                        // No unbounded speculative decode or cache allocations.
                        if (area <= (64L << 20) && w <= limit && h <= limit) paths.Add(path);
                    }
                    Side = maxSide > 0 ? maxSide : 0;
                    if (maxSide == Auto)
                    {
                        int cap = VramGuard.CapFor(Level);
                        int predicted = plan.Choose(Level, capacity / 1048576.0 * 0.9 - usedMB, false, false,
                            pad && hint.DisableV15, total, big, dims.Count, dims, byPath, out _);
                        Side = cap == 0 ? predicted : plan.fitPaths != null ? plan.FitSide :
                            predicted > 0 ? Math.Min(predicted, cap) : cap;
                    }
                    Phase = "creating";
                    byte[] buffer = null;
                    foreach (var path in paths)
                    {
                        plan.cancel.ThrowIfCancellationRequested();
                        if (bytes >= budget) break;
                        try { Prepare(path, ref buffer); }
                        catch (OperationCanceledException) { throw; }
                        catch { } // Each failed image keeps its ordinary upload.
                    }
                    Phase = "ready";
                }
                catch (OperationCanceledException) { Phase = "sealed"; }
                catch (Exception ex) { Phase = ex.GetType().Name; }
                finally
                {
                    AssetDiskCache.ThreadSide = 0;
                    native.Dispose();
                    NativeInflate.FreeThread();
                    TurboJpeg.FreeThread();
                }
            }

            void Prepare(string path, ref byte[] buffer)
            {
                int side = Side;
                bool candidate = plan.fitPaths != null && plan.fitPaths.Contains(path);
                if (candidate)
                {
                    var cache = AssetDiskCache.Store;
                    if (!Bc7CacheRead || cache == null) return;
                    string key = AssetDiskCache.Bc7Key(path, plan.FitSide);
                    long length = cache.Length(key);
                    if (length <= 0 || length > (64L << 20) || !cache.TryRead(key, out var blob)
                        || !AssetDiskCache.UnpackBc7(blob, out int w, out int h, out _, out float factor, out bool res,
                            out int logicalW, out _, out int offset, out int size, out int packed)) return;
                    if (size > 0)
                    {
                        bool bc1 = size == (long)(w / 4) * (h / 4) * 8;
                        if (size > budget - bytes || size > (64L << 20) || w > limit || h > limit
                            || bc1 && !(Main.Config.ImageBc1Opaque && SfNative.Bc1)
                            || !res && ResWanted || factor < 1f && !ResWanted && plan.FitSide == 0
                            || logicalW > 0 && !plan.FitPad) return;
                        IntPtr blocks = Marshal.AllocHGlobal(size);
                        try
                        {
                            if (packed == 0) Marshal.Copy(blob, offset, blocks, size);
                            else if (!AssetDiskCache.UnRle(blob, offset, packed, blocks, size, bc1 ? 8 : 16)) return;
                            Create(path, bc1 ? TextureFormat.DXT1 : TextureFormat.BC7, w, h, blocks, size);
                        }
                        finally { Marshal.FreeHGlobal(blocks); }
                        return;
                    }
                    if (plan.FitLowGate && blob.Length != AssetDiskCache.LowRejectBlob) return;
                }
                if (!path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || new FileInfo(path).Length > (64L << 20)) return;
                if (plan.fitPaths != null && plan.FitRejectSide > 0 && (candidate || plan.FitAllPlanned)
                    && (side == 0 || side > plan.FitRejectSide)) side = plan.FitRejectSide;
                DecodedImage image = default;
                try
                {
                    if (DecodeFile(path, ref buffer, side, limit, extra, out image, false)
                        && image.Format == PngDecoder.FormatRGBA32 && !image.Jpg)
                        Create(path, TextureFormat.RGBA32, image.Width, image.Height, image.Pixels, image.Size);
                }
                finally { if (image.Pixels != IntPtr.Zero) Marshal.FreeHGlobal(image.Pixels); }
            }

            void Create(string path, TextureFormat format, int w, int h, IntPtr ptr, long size)
            {
                if (size <= 0 || size > budget - bytes || ptr == IntPtr.Zero) return;
                plan.cancel.ThrowIfCancellationRequested();
                var tex = new DwellTexture { Width = w, Height = h, Format = format, Bytes = size,
                    Hash = ImageOffloadHash.Compute(ptr, checked((int)size)) };
                plan.cancel.ThrowIfCancellationRequested();
                var result = native.Create(format, w, h, ptr, size);
                if (result == null) return;
                try
                {
                    lock (sync)
                    {
                        if (plan.cancel.IsCancellationRequested) return;
                        tex.Native = result;
                        tex.Published = Stopwatch.GetTimestamp();
                        ready.Add(path, tex);
                        bytes += size;
                        result = null;
                    }
                }
                finally { result?.Dispose(); }
            }
        }

        static DwellBatch staging, adopted;
        static readonly List<System.Threading.Tasks.Task> retiringDwell = new List<System.Threading.Tasks.Task>();
        static string dwellLast = "idle";
        static int dwellTotal;
        internal static int DwellTaken { get; private set; }
        internal static int DwellDropped => dwellTotal - DwellTaken;
        internal static bool DwellMonitoring => staging != null;
        internal static string DwellStatus =>
            $"textures=[{staging?.Status ?? dwellLast}] takenTex={DwellTaken} droppedTex={DwellDropped} retiring={retiringDwell.Count} leases={NativeTexLeaseRunner.LiveCount}";

        internal static void StartDwell(string level, LevelFileStamp stamp, DwellHint hint)
        {
            DropDwell();
            dwellTotal = DwellTaken = 0;
            if (Main.Config?.LoadVTexPre != true) return;
            dwellLast = "excluded";
            if (!Enabled || !stamp.Valid || hint.Names.Count < 8 || !nativeFactoryPatched || !nativeSpritePatched
                || Resilience.SafeMode || PcTune.Integrated || TexCompress.Planned || running || PlayTweaks.SkipMoveImagesAtLoad) return;
            try
            {
                staging = new DwellBatch(level, stamp, hint);
                SystemMonitor.Start();
            }
            catch (Exception ex) { DropDwell(); dwellLast = ex.GetType().Name; }
        }

        internal static void TickDwell(bool enabled)
        {
            if (retiringDwell.Count > 0) retiringDwell.RemoveAll(t => t.IsCompleted);
            if (staging == null) return;
            if (!enabled || !Enabled || Main.Config?.LoadVTexPre != true || staging.Expired || staging.UnderPressure()) { DropDwell(); return; }
            if (retiringDwell.Count != 0) return;
            try { staging.TryStart(); }
            catch (Exception ex) { DropDwell(); dwellLast = ex.GetType().Name; }
        }

        internal static void OpenDwell(string path, bool editor)
        {
            if (staging == null) return;
            if (editor || !staging.SameLevel(path)) DropDwell();
            else staging.Seal();
        }

        static float DwellAdjustedUsage(string path, float used) =>
            staging != null && staging.SameLevel(path) ? staging.AdjustUsage(used) : used;

        static void AdoptDwell(scnGame game)
        {
            if (staging == null) return;
            staging.Seal();
            dwellTotal = staging.Count;
            try
            {
                if (Main.Config?.LoadVTexPre == true && staging.Matches(game.levelPath))
                {
                    staging.Attach(items);
                    adopted = staging;
                    staging = null;
                    dwellLast = "matched";
                    return;
                }
            }
            catch (Exception ex) { Lg.I("[미리 하기] 계획 확인 실패 " + ex.Message); }
            DropDwell();
            dwellLast = "miss";
        }

        static void Retire(DwellBatch batch)
        {
            if (batch == null) return;
            batch.Seal();
            if (batch.Worker == null) return;
            // Release even a full queue off the menu thread. Seal prevents
            // a late create from publishing or touching the dictionary.
            retiringDwell.Add(System.Threading.Tasks.Task.Run(() =>
            {
                try { batch.Release(); }
                finally { batch.Worker.Join(); }
            }));
        }

        internal static void DropDwell()
        {
            var batch = staging;
            staging = null;
            if (batch == null) return;
            dwellLast = batch.Status;
            Retire(batch);
        }

        static void EndDwell()
        {
            if (staging != null) { dwellTotal = staging.Count; DropDwell(); }
            Retire(adopted);
            adopted = null;
        }

        internal static void StopDwell()
        {
            EndDwell();
            foreach (var task in retiringDwell) task.GetAwaiter().GetResult();
            retiringDwell.Clear();
            NativeTexCreate.Shutdown();
        }

        // The normal open still decides cache acceptance, shape, offload
        // provenance, dimensions and the exact upload bytes. Check the latter
        // on its worker, before State=2 publishes the item to the main thread.
        static void VerifyDwell(Item item, TextureFormat format, int w, int h, IntPtr ptr, long size)
        {
            var tex = item.Dwell;
            if (tex == null || tex.Format != format || tex.Width != w || tex.Height != h
                || tex.Bytes != size || size <= 0 || size > int.MaxValue || ptr == IntPtr.Zero) return;
            item.DwellVerified = tex.Hash == ImageOffloadHash.Compute(ptr, (int)size);
        }

#if AUTOTEST
        static int dwellChecked, dwellDiffs;
        static void CheckDwellUpload(Texture2D texture, DwellTexture expected)
        {
            dwellChecked++;
            try
            {
                var read = UnityEngine.Rendering.AsyncGPUReadback.Request(texture, 0);
                read.WaitForCompletion();
                if (!read.hasError)
                {
                    var data = read.GetData<byte>();
                    if (data.Length == expected.Bytes && ImageOffloadHash.Compute(AuditBuffer(data), data.Length) == expected.Hash) return;
                }
            }
            catch { }
            dwellDiffs++;
        }
#endif

        private static bool LoadImageWithTexture(int width, int height, TextureFormat format, bool mipChain,
            byte[] data, out Texture2D texture)
        {
            if (adopted != null && nativeSpriteDepth > 0 && running && loadMaxSide == -1 && !TexCompress.Planned
                && !mipChain && data != null && markers != null && markers.TryGetValue(data, out var item)
                && item.DwellVerified && !(Edition.Dev && (item.Extra || item.Jpg))
                && (item.Bc7 ? item.CachedBlocks && item.BlocksReady : item.Blocks == IntPtr.Zero))
            {
                long start = Stopwatch.GetTimestamp();
                texture = item.Dwell.Native.Wrap();
                if (texture)
                {
                    try
                    {
                        RegisterTextureMetadata(texture, item);
                        if (!item.Bc7 && ImageOffload.RecordingEnabled && item.Offload != null)
                            ImageOffload.RecordUpload(texture, item.Offload);
                    }
                    catch (Exception ex)
                    {
                        UnityEngine.Object.Destroy(texture);
                        texture = null;
                        Lg.I("[미리 하기] 등록 실패 " + ex.Message);
                    }
                    if (texture)
                    {
                        markers.Remove(data);
                        if (item.Bc7) Bc7Used++;
                        DwellTaken++;
                        used++;
                        putMs += NativeTexCreate.Ms(Stopwatch.GetTimestamp() - start);
#if AUTOTEST
                        if (LoadRAudit.Check) CheckDwellUpload(texture, item.Dwell);
                        AuditUpload(texture, true, item.Bc7 ? item.Blocks : item.Pixels, checked((int)item.Dwell.Bytes));
#endif
                        ReleaseTakenImage(item);
                        return true;
                    }
                }
            }
            texture = new Texture2D(width, height, format, mipChain);
            return LoadImage(texture, data);
        }
    }
}
