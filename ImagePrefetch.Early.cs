using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using ADOFAI;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    public static partial class ImagePrefetch
    {
        // Use the raw chart as a hint. The authoritative plan, load order and
        // texture upload still belong to UpdateDecorationObjects.
        // 미리 풀어 둘 총량: 메모리 16GB 이상 3072MB, 12GB 이상 384MB, 그 아래 128MB. 다만 맵을 열 때 남은 실제 메모리·커밋의 1/4 을 넘지 않는다.
        // (2026-12-21, 외부 텍스처 뒤 메인 스레드가 해독을 기다림) 768MB / 긴 변 3072 -> 3072MB / 8192: DD 기다림 0.70~0.75 -> 0.26~0.30초(총량),
        // HELLO 0.20~0.33 -> 0.02~0.04초(총량+긴 변). 긴 변만 키우면 큰 그림이 총량을 먼저 차지해 HELLO 가 오히려 늦었다(0.38~0.42초)
        static readonly int earlyRam = SystemInfo.systemMemorySize;
        internal static int EarlyMB = earlyRam >= 15000 ? 3072 : earlyRam >= 11000 ? 384 : 128, EarlyThreads = 3, EarlySide = 8192;
        static long earlyBudget = 128L << 20;
        static long BudgetNow()
        {
            long cap = (long)EarlyMB << 20;
            if (MemoryBudget.Available(out var phys, out var commit)) cap = Math.Min(cap, (long)(Math.Min(phys, commit) / 4 * 1048576.0));
            return Math.Max(cap, Math.Min(128L << 20, (long)EarlyMB << 20));
        }
        internal static bool EarlyRejected = true;   // 캐시에 '화질 미달(원본 사용)' 로 적힌 그림은 원본을 미리 푼다
        static long EarlyBytes => earlyBudget;
        const int EarlyPaths = 4096;
        static EarlyBatch early, earlyForWorkers; internal static bool SkipLoaded = true; internal static int LoadedSkipped;
        static readonly List<EarlyBatch> retiringEarly = new List<EarlyBatch>();
        [ThreadStatic] static scnGame earlySource;

        static void InstallEarly(Harmony harmony)
        {
            var signature = new[] { typeof(string), typeof(LoadResult).MakeByRefType() };
            var load = AccessTools.Method(typeof(scnGame), "LoadLevel", signature);
            var decode = AccessTools.Method(typeof(LevelData), "Decode", new[] { typeof(Dictionary<string, object>), typeof(LoadResult).MakeByRefType() });
            if (load == null || decode == null) return;
            harmony.Hook(load, prefix: new HarmonyMethod(typeof(ImagePrefetch), nameof(EarlyLoadPrefix)),
                postfix: new HarmonyMethod(typeof(ImagePrefetch), nameof(EarlyLoadPostfix)),
                finalizer: new HarmonyMethod(typeof(ImagePrefetch), nameof(EarlyLoadFinalizer)));
            harmony.Hook(decode, prefix: new HarmonyMethod(typeof(ImagePrefetch), nameof(EarlyDecodePrefix)) { priority = Priority.First });
        }

        [ThreadStatic] static string earlyPath;
        static void EarlyLoadPrefix(scnGame __instance, string __0, out (scnGame Game, string Path) __state)
        {
            __state = (earlySource, earlyPath);
            earlySource = null; earlyPath = null;
            CloseEarly();
            if (!Enabled || swapped != 2 || Main.Config?.LoadBEarlyImages != true || TexCompress.Planned
                || ADOBase.isInternalLevel || ADOBase.isBundleLevel) return;
            earlySource = __instance; earlyPath = __0;
        }
        static void EarlyLoadPostfix(bool __result)
        {
            if (!__result) CloseEarly();
        }
        static Exception EarlyLoadFinalizer((scnGame Game, string Path) __state, Exception __exception)
        {
            earlySource = __state.Game; earlyPath = __state.Path;
            if (__exception != null) CloseEarly();
            return __exception;
        }

        static void EarlyDecodePrefix(LevelData __instance, Dictionary<string, object> __0)
        {
            var game = earlySource;
            if (!game || !ReferenceEquals(game.levelData, __instance) || early != null || __0 == null) return;
            try
            {
                string dir = Path.GetDirectoryName(Path.GetFullPath(earlyPath));
                if (dir == null) return;
                string prefix = dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                var paths = new List<string>();
                // 편집기 안에서 다시 열면 앞의 그림이 올라와 있다: 게임이 그대로 쓸 것(이름과 수정 시각이 같음)은 작업 스레드가 시각만 보고 건너뛴다.
                // 예전에는 같은 맵을 다시 열 때 471장을 읽고 풀었다가 하나도 안 쓰고 버렸다(버리기만 메인 스레드 161ms, Arche).
                var loaded = SkipLoaded && game.imgHolder != null ? game.imgHolder.customSprites : null; Dictionary<string, long> known = null;
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                // 같은 그림 이름 글자열은 한 번만 경로 계산(12-14 DD: 이벤트 17만 개마다 GetFullPath(Combine) 로 맵 읽기 표본의 60%). 처음 나온 순서·결과 목록 같음
                var rawSeen = new HashSet<string>(StringComparer.Ordinal);
                foreach (string key in new[] { "decorations", "actions" })
                {
                    if (!__0.TryGetValue(key, out var raw) || !(raw is IList entries)) continue;
                    foreach (var entry in entries)
                    {
                        if (paths.Count >= EarlyPaths) break;
                        if (!(entry is Dictionary<string, object> item) || !item.TryGetValue("decorationImage", out var name)
                            || !(name is string image) || image.Length == 0 || !rawSeen.Add(image) || Path.IsPathRooted(image)
                            || image.StartsWith("prefab:", StringComparison.OrdinalIgnoreCase)) continue;
                        string ext = Path.GetExtension(image);
                        if (!ext.Equals(".png", StringComparison.OrdinalIgnoreCase)
                            && !(TurboJpeg.Available && (ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) || ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)))) continue;
                        string path;
                        try { path = Path.GetFullPath(Path.Combine(dir, image)); }
                        catch { continue; }
                        if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && seen.Add(path))
                        {
                            paths.Add(path);
                            if (loaded != null && loaded.TryGetValue(image, out var have) && have != null && have.texture) (known ?? (known = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase)))[path] = have.fileLastModified.Ticks;
                        }
                    }
                }
                if (paths.Count < 8) return;
                var cache = MaxSide == Auto && Bc7CacheRead && SfNative.Bc7 && (Main.Config.ImageFitBc7 || Main.Config.ImageBc7All)
                    ? AssetDiskCache.Store : null;
                int decodeSide = MaxSide > 0 ? MaxSide : 0;
                earlyBudget = BudgetNow();
                early = new EarlyBatch(game, Path.GetFullPath(earlyPath), paths, cache, decodeSide) { Known = known };
                early.Start();
            }
            catch (Exception e)
            {
                CloseEarly();
#if AUTOTEST
                Lg.I("LOADB_IMAGE early_error=" + e.GetType().Name);
#else
                _ = e;
#endif
            }
        }

        static void AdoptEarly(scnGame game)
        {
            if (early == null) return;
            if (Main.Config?.LoadBEarlyImages != true || TexCompress.Planned || !ReferenceEquals(early.Game, game)
                || !string.Equals(early.Path, FullPath(game.levelPath), StringComparison.OrdinalIgnoreCase)) { CloseEarly(); return; }
#if AUTOTEST
            Lg.I("LOADB_IMAGE " + early.Status);
#endif
            // The original workers can pick up completed entries. They never
            // wait for speculative work and they retain the original order.
            early.Handoff();
            earlyForWorkers = early;
        }
        static void CloseEarly()
        {
            earlyForWorkers = null;
            if (early == null) return;
            early.Cancel();
            retiringEarly.Add(early);
            early = null;
        }
        internal static void TickEarly()
        {
            if (early != null && (!Enabled || Main.Config?.LoadBEarlyImages != true || Time.frameCount - early.Frame > 2)) CloseEarly();
            retiringEarly.RemoveAll(batch => batch.Finished);
        }
        internal static void StopEarly()
        {
            CloseEarly();
            foreach (var batch in retiringEarly) batch.Join();
            retiringEarly.Clear();
            earlySource = null; earlyPath = null;
#if AUTOTEST
            auditEnabled = false;
            uploadAudit?.Dispose(); uploadAudit = null;
#endif
        }

#if AUTOTEST
        static bool auditEnabled;
        static int auditCount, auditMisses, earlyDecodeHits, earlyBc7Hits;
        static string auditPath, lastAudit = "no_sample";
        static System.Security.Cryptography.IncrementalHash uploadAudit;
        internal static string LoadBAudit(string command)
        {
            if (command == "on") { auditEnabled = true; lastAudit = "no_sample"; }
            else if (command == "off") { auditEnabled = false; uploadAudit?.Dispose(); uploadAudit = null; }
            else if (command != "status") throw new ArgumentException("loadb audit on|off|status");
            return "enabled=" + auditEnabled + " " + lastAudit;
        }
        static void BeginLoadBAudit()
        {
            earlyDecodeHits = earlyBc7Hits = 0;
            if (!auditEnabled) return;
            auditPath = null; auditCount = auditMisses = 0;
            uploadAudit?.Dispose();
            uploadAudit = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        }
        static void AuditUpload(Texture2D texture, bool loaded)
        {
            if (uploadAudit == null) return;
            try
            {
                string row = auditPath + "\0" + (loaded ? "ok" : "error");
                if (loaded)
                {
                    var data = texture.GetRawTextureData<byte>();
                    var ptr = AuditBuffer(data);
                    var hash = ImageOffloadHash.Compute(ptr, data.Length);
                    shrunk.TryGetValue(texture, out var factor);
                    texLogical.TryGetValue(texture, out var logical);
                    row += FormattableString.Invariant($"\0{texture.width}/{texture.height}/{texture.format}/{texture.graphicsFormat}/{texture.mipmapCount}/{texture.isReadable}/{texture.filterMode}/{texture.wrapModeU}/{texture.wrapModeV}/{texture.anisoLevel}/{texture.mipMapBias:R}/{data.Length}/{hash:x16}/{factor:R}");
                    if (logical != null) row += "/" + string.Join("/", logical);
                }
                uploadAudit.AppendData(System.Text.Encoding.UTF8.GetBytes(row + "\n"));
                auditCount++;
            }
            catch { auditMisses++; }
        }
        static unsafe IntPtr AuditBuffer(Unity.Collections.NativeArray<byte> data)
            => (IntPtr)Unity.Collections.LowLevel.Unsafe.NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(data);
        static void EndLoadBAudit(bool completed)
        {
            if (early != null || running)
                Lg.I($"LOADB_IMAGE_USE early_decode={earlyDecodeHits} early_bc7_read={earlyBc7Hits} completed={completed}");
            if (uploadAudit == null) return;
            lastAudit = $"completed={completed} records={auditCount} missed={auditMisses} hash={BitConverter.ToString(uploadAudit.GetHashAndReset()).Replace("-", "")}";
            uploadAudit.Dispose(); uploadAudit = null;
            Lg.I("LOADB_IMAGE_AUDIT " + lastAudit);
        }
#endif

        struct DecodedImage
        {
            internal int Width, Height, Format, OrigW, OrigH;
            internal IntPtr Pixels;
            internal long Size, OriginalBytes;
            internal bool Extra, Jpg;
            internal float Factor;
        }

        static bool DecodeFile(string path, ref byte[] buffer, int side, int textureLimit, bool extra,
            out DecodedImage image, bool measure)
        {
            image = new DecodedImage { Factor = 1f };
            long start = measure ? Stopwatch.GetTimestamp() : 0;
            int length = ReadInto(path, ref buffer);
            long read = measure ? Stopwatch.GetTimestamp() : 0;
            if (measure) Interlocked.Add(ref wReadTicks, read - start);
            bool ok;
            if (TurboJpeg.IsJpg(buffer, length))
            {
                image.Jpg = true;
                image.Format = PngDecoder.FormatRGB24;
                ok = TurboJpeg.TryDecode(buffer, length, textureLimit, out image.Width, out image.Height, out image.Pixels, out image.Size);
            }
            else
            {
                ok = length > 0 && PngDecoder.TryDecode(buffer, length, extra, side, out image.Width, out image.Height,
                    out image.Format, out image.Pixels, out image.Size, out image.Extra, out image.Factor, out image.OrigW, out image.OrigH);
            }
            if (measure) Interlocked.Add(ref wDecodeTicks, Stopwatch.GetTimestamp() - read);
            image.OriginalBytes = (image.Jpg ? (long)image.Width * image.Height : (long)image.OrigW * image.OrigH) * 4;
            if (ok && image.Factor >= 1f && side > 0)
                PngDecoder.Downscale(ref image.Pixels, ref image.Width, ref image.Height, image.Format, ref image.Size, side, out image.Factor);
            return ok;
        }

        sealed class EarlyBatch
        {
            sealed class Result
            {
                internal long Ticks, Length;
                internal int HeaderWidth, HeaderHeight;
                internal string CacheKey;
                internal (long Length, long Ticks) CacheStamp;
                internal byte[] Blob;
                internal DecodedImage Decoded;
            }
            readonly object sync = new object();
            readonly Dictionary<string, Result> ready = new Dictionary<string, Result>(StringComparer.OrdinalIgnoreCase);
            readonly List<string> paths;
            readonly PersistentBlobCache cache;
            readonly int decodeSide, maxTexture;
            readonly bool extra;
            readonly bool captureDims;
            readonly List<Thread> threads = new List<Thread>();
            bool cancelled, handedOff;
            long reserved;
            int index;
            internal Dictionary<string, long> Known;
            internal readonly scnGame Game;
            internal readonly string Path;
            internal readonly int Frame;
#if AUTOTEST
            readonly long start = Stopwatch.GetTimestamp();
            int decoded, cached;
            internal string Status
            {
                get
                {
                    lock (sync) return FormattableString.Invariant($"lead_ms={(Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency:F1} candidates={paths.Count} decoded_ready={decoded} bc7_ready={cached}");
                }
            }
#endif

            internal EarlyBatch(scnGame game, string path, List<string> paths, PersistentBlobCache cache, int side)
            {
                Game = game; Path = path; Frame = Time.frameCount;
                this.paths = paths; this.cache = cache; decodeSide = side;
                maxTexture = SystemInfo.maxTextureSize; extra = ExtraFormats;
                captureDims = Main.Config?.LoadREarlyDims == true;
            }
            internal void Start()
            {
                for (int i = 0; i < Math.Min(EarlyThreads, OffloadWorkerCount); i++)
                {
                    var thread = new Thread(Work) { Name = "StutterFix.Image.Early", IsBackground = true, Priority = System.Threading.ThreadPriority.BelowNormal };
                    threads.Add(thread);
                }
                starter = StartAside(threads.ToArray(), () => { lock (sync) cancelled = true; });
            }
            Thread starter;
            internal bool Finished => (starter == null || !starter.IsAlive) && threads.TrueForAll(thread => !thread.IsAlive);
            internal void Join() { try { starter?.Join(5000); foreach (var thread in threads) thread.Join(5000); } catch (ThreadStateException) { } }
            internal void Handoff() { lock (sync) handedOff = true; }
            internal void Cancel()
            {
                Result[] left;
                lock (sync)
                {
                    cancelled = true;
                    left = ready.Count > 0 ? new List<Result>(ready.Values).ToArray() : null;
                    ready.Clear();
                }
                if (left == null) return;
                // 큰 덩어리 돌려주기는 페이지 수만큼 걸린다(471장 161ms): 다른 스레드에서
                if (left.Length < 8 || !ThreadPool.QueueUserWorkItem(_ => { foreach (var result in left) Free(result.Decoded); })) foreach (var result in left) Free(result.Decoded);
            }
            bool Reserve(long bytes)
            {
                lock (sync)
                {
                    if (cancelled || handedOff || bytes <= 0 || bytes > EarlyBytes - reserved) return false;
                    reserved += bytes;
                    return true;
                }
            }
            static void Free(DecodedImage item)
            {
                if (item.Pixels != IntPtr.Zero) Marshal.FreeHGlobal(item.Pixels);
            }
            void Work()
            {
                byte[] buffer = null;
                byte[] header = captureDims ? new byte[24] : null;
                try
                {
                    while (true)
                    {
                        string path;
                        lock (sync)
                        {
                            if (cancelled || handedOff || index == paths.Count || reserved >= EarlyBytes) return;
                            path = paths[index++];
                        }
                        Read(path, ref buffer, header);
                    }
                }
                finally { NativeInflate.FreeThread(); TurboJpeg.FreeThread(); }
            }
            void Read(string path, ref byte[] buffer, byte[] header)
            {
                long held = 0;
                var result = new Result();
                try
                {
                    var file = new FileInfo(path);
                    result.Length = file.Length; result.Ticks = file.LastWriteTimeUtc.Ticks;
                    if (Known != null && Known.TryGetValue(path, out long same) && same == result.Ticks) { Interlocked.Increment(ref LoadedSkipped); return; }
                    if (cache != null)
                    {
                        string key = AssetDiskCache.Bc7Key(path, 0);
                        var stamp = cache.Stamp(key);
                        long length = AssetDiskCache.UsableBc7Length(stamp.Length);
                        if (length > 0 && length <= 16L << 20 && Reserve(length))
                        {
                            held = length;
                            if (cache.TryRead(key, out result.Blob) && cache.Stamp(key) == stamp)
                            {
                                result.CacheKey = key;
                                result.CacheStamp = stamp;
                            }
                            else result.Blob = null;
                        }
                    }
                    bool rejected = EarlyRejected && result.Blob != null && AssetDiskCache.UnpackBc7(result.Blob, out _, out _, out _, out _, out _, out _, out _, out _, out int blocks, out _) && blocks == 0;
                    if ((result.Blob == null || rejected) && result.Length <= 32L << 20 && ReadDims(path, out int width, out int height, header))
                    {
                        if (captureDims) { result.HeaderWidth = width; result.HeaderHeight = height; }
                        long bytes = (long)width * height;
                        if (bytes > 0 && width <= EarlySide && height <= EarlySide && Reserve(bytes * 4))
                        {
                            held += bytes * 4;
                            if (!DecodeFile(path, ref buffer, decodeSide, maxTexture, extra, out result.Decoded, false))
                            {
                                Free(result.Decoded);
                                result.Decoded = default;
                            }
                        }
                    }
                    file.Refresh();
                    if (file.Length != result.Length || file.LastWriteTimeUtc.Ticks != result.Ticks || result.Blob == null && result.Decoded.Pixels == IntPtr.Zero) return;
                    lock (sync)
                    {
                        if (cancelled) return;
                        ready.Add(path, result);
#if AUTOTEST
                        if (result.Blob != null) cached++;
                        if (result.Decoded.Pixels != IntPtr.Zero) decoded++;
#endif
                        held = 0;
                        result = null;
                    }
                }
                catch { }
                finally
                {
                    if (result != null) Free(result.Decoded);
                    if (held != 0) lock (sync) reserved -= held;
                }
            }

            internal bool TryHeader(string path, out int width, out int height)
            {
                width = height = 0;
                Result result;
                lock (sync)
                    if (cancelled || !ready.TryGetValue(path, out result) || result.HeaderWidth <= 0) return false;
                try
                {
                    var file = new FileInfo(path);
                    if (file.Length != result.Length || file.LastWriteTimeUtc.Ticks != result.Ticks) return false;
                    width = result.HeaderWidth; height = result.HeaderHeight;
                    return true;
                }
                catch { return false; }
            }
            internal byte[] TakeBc7(string path, PersistentBlobCache store, string key)
            {
                if (!ReferenceEquals(cache, store)) return null;
                byte[] blob;
                (long Length, long Ticks) stamp;
                lock (sync)
                {
                    if (!ready.TryGetValue(FullPath(path), out var result) || result.CacheKey != key) return null;
                    blob = result.Blob;
                    stamp = result.CacheStamp;
                    result.Blob = null;
                }
                return blob != null && store.Stamp(key) == stamp ? blob : null;
            }
            internal bool TakeDecode(string path, int side, int limit, bool allowExtra, out DecodedImage decoded)
            {
                decoded = default;
                if (maxTexture != limit || extra != allowExtra) return false;
                try
                {
                    var file = new FileInfo(path);
                    long length = file.Length, ticks = file.LastWriteTimeUtc.Ticks;
                    lock (sync)
                    {
                        if (!ready.TryGetValue(file.FullName, out var result) || result.Decoded.Pixels == IntPtr.Zero
                            || result.Length != length || result.Ticks != ticks) return false;
                        // 한도가 달라도 양쪽 다 줄이지 않는 크기면 결과가 같다
                        if (decodeSide != side && (result.Decoded.Factor < 1f || side > 0 && Math.Max(result.Decoded.Width, result.Decoded.Height) > side)) return false;
                        decoded = result.Decoded;
                        result.Decoded = default;
                    }
                }
                catch { return false; }
                return true;
            }
        }
    }
}
