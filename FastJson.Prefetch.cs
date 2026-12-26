using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ADOFAI;
using HarmonyLib;

namespace StutterFix
{
    internal static partial class FastJson
    {
        internal static bool Prefetch = true;
        internal static int PrefetchMin = 1 << 20;
        internal static int ParseWorkersMax = 4;
        internal static int ParseWorkers => Math.Max(1, Math.Min(ParseWorkersMax, Environment.ProcessorCount - 1));
        private static Request pending;
        private static readonly List<Task> retiring = new List<Task>();
        private static scnCLS selectedCls;
        private static string selectedKey, lastDisplayedKey;
        private static long selectedAt;
        private static MethodInfo readAllText, defaultRead;
        private static bool defaultFileBackend;

        [ThreadStatic] private static object adoptedDom;
        [ThreadStatic] private static Request adoptedRequest;

        private sealed class Request
        {
            internal readonly string Path, Entry;
            internal readonly long Started = Stopwatch.GetTimestamp();
            internal readonly CultureInfo Culture = CultureInfo.CurrentCulture;
            internal readonly bool Pool = FastJsonParser.PoolStrings, Numbers = FastJsonParser.NumberCache;
            internal readonly Encoding Encoding = PlayerPrefsJson.DefaultLevelEncoding;
            internal readonly CancellationTokenSource Cancel = new CancellationTokenSource();
            internal readonly ParallelDecode.Context Context;
            internal readonly TaskCompletionSource<Dictionary<string, object>> Dom =
                new TaskCompletionSource<Dictionary<string, object>>(TaskCreationOptions.RunContinuationsAsynchronously);
            internal readonly TaskCompletionSource<ParallelDecode.Batch> Events =
                new TaskCompletionSource<ParallelDecode.Batch>(TaskCreationOptions.RunContinuationsAsynchronously);
            internal volatile string Text;
            internal readonly TaskCompletionSource<bool> TextReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);   // Text 가 정해졌다(못 읽었으면 null)
            internal volatile Task<string> Title;   // 일시정지 메뉴의 곡 이름(TitleFromText)을 같은 글자로 미리
            internal LevelFileStamp Stamp;
            internal long Length, Written;
            internal Task Work;
#if AUTOTEST
            internal double ReadMs, ParseMs, EventsMs;
            internal int Chunks;
#endif

            internal Request(string path, string entry, ParallelDecode.Context context)
            { Path = path; Entry = entry; Context = context; }

            internal void Run()
            {
                ParallelDecode.Batch events = null;
                var previousCulture = CultureInfo.CurrentCulture;
                try
                {
                    CultureInfo.CurrentCulture = Culture;
                    var cancellation = Cancel.Token;
                    cancellation.ThrowIfCancellationRequested();
#if AUTOTEST
                    long readStart = Stopwatch.GetTimestamp();
#endif
                    var info = new FileInfo(Path);
                    Length = info.Length;
                    Written = info.LastWriteTimeUtc.Ticks;
                    string text = null;
                    using (var file = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.SequentialScan))
                    {
                        Stamp = LevelFileStamp.Read(file, checkVolume: true);
                        text = ReadWhole(file, Length, Encoding, cancellation);
                        if (Stamp.Valid && !Stamp.Matches(LevelFileStamp.Read(file, checkVolume: false))) return;
                    }
                    if (text == null)
                    using (var file = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.SequentialScan))
                    {
                        Stamp = LevelFileStamp.Read(file, checkVolume: true);
                        using (var reader = new StreamReader(file, Encoding, true, 4096, leaveOpen: true))
                        {
                            var buffer = new char[16 * 1024];
                            var builder = new StringBuilder();
                            int n;
                            while ((n = reader.Read(buffer, 0, buffer.Length)) != 0)
                            {
                                cancellation.ThrowIfCancellationRequested();
                                builder.Append(buffer, 0, n);
                            }
                            text = builder.ToString();
                        }
                        if (Stamp.Valid && !Stamp.Matches(LevelFileStamp.Read(file, checkVolume: false))) return;
                    }
                    if (!SameMetadata() || text.Length < MinLength) return;
                    cancellation.ThrowIfCancellationRequested();
#if AUTOTEST
                    ReadMs = Elapsed(readStart);
                    long parseStart = Stopwatch.GetTimestamp();
#endif
                    if (TitleEarly) Title = Task.Run(() => TitleFromText(text, out string nm) ? nm : null);
                    Text = text;
                    TextReady.TrySetResult(true);
                    var dom = FastJsonParser.ParseParallel(text, ParseWorkers, Pool, Numbers, cancellation, out int chunks)
                        as Dictionary<string, object>;
#if AUTOTEST
                    Chunks = chunks;
                    ParseMs = Elapsed(parseStart);
                    long eventStart = Stopwatch.GetTimestamp();
#endif
                    Dom.TrySetResult(dom);
                    events = ParallelDecode.Build(dom, Context, cancellation, allowModernTarget: true);
#if AUTOTEST
                    EventsMs = Elapsed(eventStart);
#endif
                }
                catch { }   // the game reads/parses/decodes normally on a miss
                finally
                {
                    CultureInfo.CurrentCulture = previousCulture;
                    TextReady.TrySetResult(false);
                    Dom.TrySetResult(null);
                    Events.TrySetResult(events);
                }
            }

            internal bool SameMetadata()
            {
                var info = new FileInfo(Path);
                return info.Exists && info.Length == Length && info.LastWriteTimeUtc.Ticks == Written;
            }

            internal bool SameFile()
                => Stamp.Valid && Stamp.Matches(LevelFileStamp.ReadPath(Path, checkVolume: false));
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
        private static extern unsafe bool ReadFile(Microsoft.Win32.SafeHandles.SafeFileHandle file, byte* to, int want, out int got, IntPtr overlapped);
        internal static bool WholeRead = true;
        // 파일 전체를 한 번에 읽어 네이티브로 글자로 바꾼다(StreamReader + StringBuilder 는 같은 글자를 두 번 복사하고 맵 하나에 수백 MB 를 더 잡았다).
        // UTF-8 이 아니거나 잘못된 바이트가 있으면 null: 부르는 쪽이 원래 방식으로 읽는다. 결과는 StreamReader 와 같은 글자(맨 앞 BOM 하나는 뺀다)
        internal static unsafe string ReadWhole(FileStream file, long length, Encoding encoding, CancellationToken cancellation)
        {
            if (!WholeRead || !SfNative.CanUtf8 || encoding == null || encoding.CodePage != 65001 || length < 4 || length > 1L << 30) return null;
            var buffer = IntPtr.Zero;
            try
            {
                buffer = System.Runtime.InteropServices.Marshal.AllocHGlobal((IntPtr)length);
                byte* p = (byte*)buffer; long at = 0; int got;
                while (at < length)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (!ReadFile(file.SafeFileHandle, p + at, (int)Math.Min(8 << 20, length - at), out got, IntPtr.Zero) || got <= 0) return null;
                    at += got;
                }
                byte more; if (!ReadFile(file.SafeFileHandle, &more, 1, out got, IntPtr.Zero) || got != 0) return null;   // 읽는 동안 길어졌다
                if (p[0] == 0xEF && p[1] == 0xBB && p[2] == 0xBF) { p += 3; at -= 3; }
                long units = SfNative.sf_utf8_units(p, at); if (units <= 0 || units > at) return null;
                cancellation.ThrowIfCancellationRequested();
                var text = new string('\0', (int)units);
                fixed (char* d = text) if (SfNative.sf_utf8_decode(p, at, d, units) != units) return null;
                return text;
            }
            finally { if (buffer != IntPtr.Zero) System.Runtime.InteropServices.Marshal.FreeHGlobal(buffer); }
        }

        private static bool WantsPrefetch => Enabled && Prefetch && !(Snapshot && AssetDiskCache.Store != null);
        private static double Elapsed(long start) => (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
        private static bool SamePath(string a, string b)
        {
            if (a == null || b == null) return false;
            try { return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.Ordinal); }
            catch { return false; }
        }

        private static void InstallPrefetch(Harmony h)
        {
            void Hook(MethodBase target, string prefix = null, string postfix = null, string transpiler = null)
            {
                HarmonyMethod Patch(string method) => method == null ? null : new HarmonyMethod(typeof(FastJson), method);
                try
                {
                    if (target == null) throw new MissingMethodException(prefix ?? postfix ?? transpiler);
                    h.Hook(target, prefix: Patch(prefix), postfix: Patch(postfix), transpiler: Patch(transpiler));
                }
                catch (Exception ex) { Lg.I("[맵 미리 읽기] 후크 설치 실패: " + ex.Message); }
            }

            readAllText = AccessTools.Method(typeof(RDFile), "ReadAllText", new[] { typeof(string), typeof(Encoding) });
            var backend = AccessTools.Field(typeof(RDFile), "Instance")?.GetValue(null);
            defaultFileBackend = backend?.GetType().Name == "RDFile_Default";
            if (defaultFileBackend)
                defaultRead = AccessTools.Method(backend.GetType(), "InternalReadAllText", new[] { typeof(string), typeof(Encoding) });
            Hook(AccessTools.Method(typeof(LevelData), "GetCustomLevelName", new[] { typeof(string) }), transpiler: nameof(ReadTextTranspiler));
            Hook(AccessTools.Method(typeof(LevelData), "LoadLevel", new[] { typeof(string), typeof(LoadResult).MakeByRefType() }),
                transpiler: nameof(ReadTextTranspiler));
            Hook(AccessTools.Method(typeof(scnCLS), "DisplayLevel", new[] { typeof(string) }), postfix: nameof(DisplayLevelPostfix));
            Hook(AccessTools.Method(typeof(scnCLS), "EnterLevel", Type.EmptyTypes), prefix: nameof(EnterLevelPrefix));
            Hook(AccessTools.Method(typeof(scrController), "LoadCustomLevel", new[] { typeof(string), typeof(string), typeof(bool) }),
                prefix: nameof(CustomLevelPrefix));
            Hook(AccessTools.Method(typeof(scrController), "LoadCustomWorld", new[] { typeof(string), typeof(bool), typeof(string), typeof(bool) }),
                prefix: nameof(CustomWorldPrefix), transpiler: nameof(CustomWorldTranspiler));
            Hook(AccessTools.Method(typeof(scnGame), "LoadLevel", new[] { typeof(string), typeof(LoadResult).MakeByRefType() }),
                prefix: nameof(GameLoadPrefix));
            var open = AccessTools.Method(typeof(scnEditor), "OpenLevelCo", new[] { typeof(string) });
            Hook(open, prefix: nameof(EditorOpenPrefix));
            Hook(open == null ? null : AccessTools.EnumeratorMoveNext(open), transpiler: nameof(EditorOpenTranspiler));
        }

        public static IEnumerable<CodeInstruction> ReadTextTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            var replacement = AccessTools.Method(typeof(FastJson), nameof(ReadLevelText));
            foreach (var c in instructions)
            {
                if (readAllText != null && c.Calls(readAllText)) { c.opcode = OpCodes.Call; c.operand = replacement; }
                yield return c;
            }
        }

        public static string ReadLevelText(string path, Encoding encoding)
        {
#if AUTOTEST
            long start = Stopwatch.GetTimestamp();
            bool hit = false;
            try
            {
#endif
                var request = pending;
                if (WantsPrefetch && request != null && SamePath(request.Path, path)
                    && defaultRead != null && !Foreign.Blocks("맵 파일 미리 읽기", readAllText)
                    && !Foreign.Blocks("맵 파일 미리 읽기", defaultRead) && (encoding == null || ReferenceEquals(encoding, request.Encoding)))
                {
                    bool stale = false;
                    try
                    {
                        // 편집기에서는 고르자마자 열어서 미리 읽기가 아직 도는 중이다. 여기서 또 읽으면 두 번 읽고 글자 전체를 비교까지 했다(DD 0.36초)
                        if (WaitForText) WaitFor(request.TextReady.Task);
                        var text = request.Text;
                        if (text != null && request.Stamp.Valid)   // 확인값이 없는 드라이브(NTFS 아님)는 다시 읽어 글자로 비교한다(TakePrefetched)
                        {
                            stale = !request.SameFile();
#if AUTOTEST
                            hit = !stale;
#endif
                            if (!stale) return text;
                        }
                    }
                    catch { stale = true; }
                    if (stale) ForgetRequest();
                }
                return RDFile.ReadAllText(path, encoding);
#if AUTOTEST
            }
            finally { RecordRead(start, hit, path); }
#endif
        }

        public static void DisplayLevelPostfix(scnCLS __instance, string __0)
        {
            if (!WantsPrefetch || __0 == null) return;
            if (ReferenceEquals(selectedCls, __instance) && lastDisplayedKey == __0) return;
            if (pending?.Entry == "cls_display") ForgetRequest();
            ForgetHandOff();
            selectedCls = __instance;
            selectedKey = lastDisplayedKey = __0;
            selectedAt = Stopwatch.GetTimestamp();
        }

        private static AccessTools.FieldRef<scnCLS, Dictionary<string, string>> clsDirs;
        private static string ResolveClsPath(scnCLS cls, string key)
        {
            if (!cls || key == null || cls.loadedLevels == null
                || !cls.loadedLevels.TryGetValue(key, out var level) || level == null || level.isFolder) return null;
            if (clsDirs == null) clsDirs = AccessTools.FieldRefAccess<scnCLS, Dictionary<string, string>>("loadedLevelDirs");
            if (!clsDirs(cls).TryGetValue(key, out var dir) || string.IsNullOrEmpty(dir)) return null;
            return AdoPackageInstaller.FindLevelFile(dir)?.Value;
        }

        public static void EnterLevelPrefix(scnCLS __instance, string ___levelToSelect)
        {
            if (!WantsPrefetch) return;
            try
            {
                string path = ResolveClsPath(__instance, ___levelToSelect);
                if (path == null) return;
                var level = __instance.loadedLevels[___levelToSelect];
                bool main = __instance.optionsPanels.speedTrial || Persistence.GetCustomWorldAttempts(level.Hash) > 0;
                StartPrefetch(main ? path : FirstWorldPath(path), "cls_enter");
            }
            catch { }
        }

        private static string FirstWorldPath(string main)
        {
            string sub = Path.Combine(Path.GetDirectoryName(main), "sub1.adofai");
            return File.Exists(sub) ? sub : main;
        }

        public static void CustomLevelPrefix(string __0, bool __2)
        {
            if (!__2) StartPrefetch(__0, "game_level");
            else ForgetRequest();
        }

        public static void CustomWorldPrefix(string __0, bool __1, bool __3)
        {
            if (__3) { ForgetRequest(); return; }
            if (!WantsPrefetch) return;
            try { StartPrefetch(__1 ? __0 : FirstWorldPath(__0), "game_world"); }
            catch { }
        }

        public static IEnumerable<CodeInstruction> CustomWorldTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            var load = AccessTools.Method(typeof(scrController), "StartLoadingScene");
            var confirm = AccessTools.Method(typeof(FastJson), nameof(ConfirmWorldPath));
            foreach (var c in instructions)
            {
                if (load != null && c.Calls(load) && c.blocks.Count == 0)
                {
                    var call = new CodeInstruction(OpCodes.Call, confirm);
                    c.MoveLabelsTo(call);
                    yield return call;
                }
                yield return c;
            }
        }

        public static void ConfirmWorldPath()
        {
            if (!WantsPrefetch || GCS.loadCustomFromBundle) return;
            var paths = GCS.customLevelPaths;
            int index = GCS.customLevelIndex;
            if (paths != null && index >= 0 && index < paths.Length) StartPrefetch(paths[index], "game_world");
        }

        public static void GameLoadPrefix(string __0)
        {
            if (!ADOBase.isInternalLevel && !ADOBase.isBundleLevel && !ADOBase.isLevelEditor)
                StartPrefetch(__0, "game_load");
        }

        public static void EditorOpenPrefix(string __0)
        {
            if (__0 != null) StartPrefetch(__0, "editor_path");
        }

        public static void EditorPicked(string path)
        {
            if (!WantsPrefetch || string.IsNullOrEmpty(path)) return;
            try { StartPrefetch(Uri.UnescapeDataString(path.Replace("file:", "")), "editor_pick"); }
            catch { }
        }

        public static void EditorResolved(string path) => StartPrefetch(path, "editor_resolved");

        public static IEnumerable<CodeInstruction> EditorOpenTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            var picked = AccessTools.Method(typeof(FastJson), nameof(EditorPicked));
            var resolved = AccessTools.Method(typeof(FastJson), nameof(EditorResolved));
            var update = AccessTools.Method(typeof(Persistence), "UpdateLastUsedFolder", new[] { typeof(string) });
            foreach (var c in instructions)
            {
                if (update != null && c.Calls(update) && c.blocks.Count == 0)
                {
                    var dup = new CodeInstruction(OpCodes.Dup);
                    c.MoveLabelsTo(dup);
                    yield return dup;
                    yield return new CodeInstruction(OpCodes.Call, resolved);
                }
                yield return c;
                if (c.opcode == OpCodes.Call && c.operand is MethodInfo method && method.Name == "PickFile"
                    && method.DeclaringType?.FullName == "UnityFileDialog.FileBrowser" && method.ReturnType == typeof(string))
                {
                    yield return new CodeInstruction(OpCodes.Dup);
                    yield return new CodeInstruction(OpCodes.Call, picked);
                }
            }
        }

        internal static void PrefetchTick()
        {
            if (!WantsPrefetch)
            {
                if (lastDisplayedKey != null || pending != null) ForgetPrefetch();
                return;
            }
            if (retiring.Count != 0) retiring.RemoveAll(work => work.IsCompleted);
            if (pending != null && Elapsed(pending.Started) > 180000) ForgetRequest();
            if (selectedKey == null || Elapsed(selectedAt) < 1000) return;
            var cls = selectedCls;
            var key = selectedKey;
            selectedKey = null;
            try { StartPrefetch(ResolveClsPath(cls, key), "cls_display"); }
            catch { }
        }

        private static void ClearSelection() { selectedCls = null; selectedKey = lastDisplayedKey = null; }

        private static void StartPrefetch(string path, string entry)
        {
            if (!WantsPrefetch || string.IsNullOrEmpty(path)) return;
            if (entry != "cls_display") ClearSelection();
            try
            {
                path = Path.GetFullPath(path);
                WarmFiles.Begin(path);   // 이미지 캐시 파일도 미리 읽어 둔다
                if (pending != null && SamePath(pending.Path, path)
                    && (pending.Text == null ? !pending.Work.IsCompleted : pending.SameMetadata())) return;
                ForgetRequest();
                var info = new FileInfo(path);
                if (!(info.Extension.Equals(".adofai", StringComparison.OrdinalIgnoreCase) || info.Extension.Length == 0)
                    || !info.Exists || info.Length < PrefetchMin) return;
                ParallelDecode.Context context = null;
                try { context = ParallelDecode.Capture(customDestination: true); }
                catch (Exception ex) { ParallelDecode.CaptureWhy = "throw " + ex.GetType().Name + " " + ex.Message; }
#if AUTOTEST
                Lg.I("[LOADP] 요청 " + entry + " context " + (context != null) + " " + ParallelDecode.CaptureWhy);
#endif
                var request = new Request(path, entry, context);
                request.Work = Task.Run(request.Run);
                pending = request;
            }
            catch { }
        }

        private static bool TakePrefetched(string path, string text, bool loading, out object dom)
        {
            dom = null;
            if (loading) { adoptedDom = null; adoptedRequest = null; }
            var request = pending;
            if (!WantsPrefetch || request == null || path == null || !SamePath(request.Path, path)) return false;
            var stagedText = request.Text;
            if (stagedText == null) return false;
            try
            {
                if (!ReferenceEquals(request.Culture, CultureInfo.CurrentCulture) || request.Pool != FastJsonParser.PoolStrings
                    || request.Numbers != FastJsonParser.NumberCache || !string.Equals(stagedText, text, StringComparison.Ordinal)
                    || (!ReferenceEquals(stagedText, text) && !(request.Stamp.Valid ? request.SameFile() : request.SameMetadata())))
                {
                    ForgetRequest();
                    return false;
                }
#if AUTOTEST
                long start = Stopwatch.GetTimestamp();
#endif
                dom = WaitFor(request.Dom.Task);
#if AUTOTEST
                RecordParseWait(start, dom != null, loading);
#endif
                if (loading && dom != null)
                {
                    adoptedDom = dom;
                    adoptedRequest = request;
                }
                return dom != null;
            }
            catch { return false; }
        }

        internal static bool WaitForText = true, QuietWait = true;
        internal static T WaitFor<T>(Task<T> work)
        {
            while (!work.IsCompleted)
            {
                WindowGhost.Tick();
                if (JitWarm.WaitStep(2f)) continue;
                if (QuietWait) ((IAsyncResult)work).AsyncWaitHandle.WaitOne(5);   // Task.Wait 는 매번 먼저 헛돌아서, 일하는 스레드가 쓸 코어를 뺏는다
                else work.Wait(5);
            }
            return work.GetAwaiter().GetResult();
        }

        internal static bool TakePreparedEvents(Dictionary<string, object> dom, ParallelDecode.Context actual, bool currentLevel,
            out ParallelDecode.Batch batch)
        {
            batch = null;
            var request = adoptedRequest;
            if (!WantsPrefetch || request == null || !ReferenceEquals(dom, adoptedDom)) return false;
            adoptedDom = null;
            adoptedRequest = null;
            if (!actual.Matches(request.Context))
            {
                if (ReferenceEquals(request, pending)) ForgetRequest();
                return false;
            }
#if AUTOTEST
            long start = Stopwatch.GetTimestamp();
#endif
            batch = WaitFor(request.Events.Task);
            if (batch?.RequiresCurrentLevel == true && !currentLevel) batch = null;
#if AUTOTEST
            RecordDecodeWait(start, batch != null);
#endif
            return true;
        }

        private static void FinishPrefetch(string path)
        {
            adoptedDom = null;
            adoptedRequest = null;
            if (pending != null && SamePath(pending.Path, path)) ForgetRequest();
        }

        private static void ForgetRequest()
        {
            var old = pending;
            pending = null;
            if (old == null) return;
            old.Cancel.Cancel();
            if (!old.Work.IsCompleted) retiring.Add(old.Work);
        }

        private static void ForgetPrefetch()
        {
            ClearSelection();
            ForgetRequest();
        }

        internal static void StopPrefetch()
        {
            WarmFiles.Cancel();
            ForgetPrefetch();
            adoptedDom = null;
            adoptedRequest = null;
            foreach (var task in retiring) task.GetAwaiter().GetResult();
            retiring.Clear();
            memoPath = memoSong = memoArtist = null;
            memoReadStamp = default;
#if AUTOTEST
            ResetLoadPAudit();
#endif
        }
    }
}
