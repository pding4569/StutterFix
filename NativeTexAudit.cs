#if AUTOTEST
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;
using UnityProfiler = UnityEngine.Profiling.Profiler;

namespace StutterFix
{
    internal static class NativeTexAudit
    {
        static bool verify;
        static bool timing;
        internal static bool TimingEnabled => timing;
        internal enum Stage { LegacyCtor, Reinitialize, RawCopy, Metadata, Filename, Name, Apply, WrapMode, SpriteCtor, Count }
        static readonly long[] stageTicks = new long[(int)Stage.Count];
        static readonly int[] stageCalls = new int[(int)Stage.Count];
        static int checkedImages, errors, imageDiffs;
        static readonly int[] checkedByFormat = new int[NativeTexCreate.Formats.Length];
        static long differentBytes, comparedBytes;
        static string last = "no_sample";
        static float closeStarted = -1, menuSince = -1;
        static IEnumerator<bool> probeRun;

        internal static bool Step(string arg)
        {
            switch (arg)
            {
                case "status":
                    Lg.I("NATIVETEX " + ImagePrefetch.NativeTexStatus + " verify=" + verify + " " + last);
                    return true;
                case "verify on":
                    verify = true;
                    last = "no_sample";
                    return true;
                case "verify off":
                    verify = false;
                    return true;
                case "timing on":
                    timing = true;
                    return true;
                case "timing off":
                    timing = false;
                    return true;
                case "check":
                    if (last != "pass") throw new InvalidOperationException("NATIVETEX_VERIFY " + last);
                    return true;
                case "probe":
                case "probe shell":
                    return ProbeStep();
                case "mode shell":
                    return true;
                case "close":
                    return CloseLevel();
            }
            const string prefix = "memory ";
            if (!arg.StartsWith(prefix, StringComparison.Ordinal)) throw new ArgumentException(
                "nativetex status|verify on|verify off|timing on|timing off|check|probe [shell]|close|memory <label>");
            Memory(arg.Substring(prefix.Length));
            return true;
        }

        static void Memory(string label)
        {
            using (var proc = Process.GetCurrentProcess())
                Lg.I(FormattableString.Invariant($"NATIVETEX_MEMORY label={label} scene={SceneManager.GetActiveScene().name} {NativeTexLeaseRunner.Status} unity_current_tex={Texture.currentTextureMemory} unity_total_tex={Texture.totalTextureMemory} unity_nonstreaming_tex={Texture.nonStreamingTextureMemory} dedicated_mb={SystemMonitor.VramGameMB:F1} shared_mb={SystemMonitor.SharedGameMB:F1} private_bytes={proc.PrivateMemorySize64} working_set_bytes={proc.WorkingSet64} managed_bytes={GC.GetTotalMemory(false)}"));
        }

        static bool CloseLevel()
        {
            float now = Time.realtimeSinceStartup;
            if (closeStarted < 0)
            {
                if (SceneManager.GetActiveScene().name != "scnGame" || !ADOBase.customLevel)
                    throw new InvalidOperationException("nativetex close: custom game scene required");
                closeStarted = now;
                ADOBase.controller.QuitToMainMenu();
                return false;
            }
            if (now - closeStarted > 60)
            {
                closeStarted = menuSince = -1;
                throw new InvalidOperationException("nativetex close timed out: " + NativeTexLeaseRunner.Status);
            }
            string scene = SceneManager.GetActiveScene().name;
            if (scene == "scnGame" || scene == "scnLoading" || scene.Length == 0 || ADOBase.customLevel) return false;
            if (menuSince < 0) menuSince = now;
            if (now - menuSince < 4) return false;   // Let destruction drain and the 1 Hz PDH poll settle.
            if (NativeTexLeaseRunner.LiveCount > 0 || ImagePrefetch.NativeTexDrains != 0) return false;
            closeStarted = menuSince = -1;
            Lg.I("NATIVETEX_CLOSE scene=" + scene + " " + NativeTexLeaseRunner.Status);
            return true;
        }

        internal static void Reset()
        {
            probeRun?.Dispose();
            probeRun = null;
            verify = false;
            timing = false;
            last = "no_sample";
            closeStarted = menuSince = -1;
        }

        internal static void BeginLoad()
        {
            if (timing)
            {
                Array.Clear(stageTicks, 0, stageTicks.Length);
                Array.Clear(stageCalls, 0, stageCalls.Length);
            }
            if (!verify) return;
            checkedImages = errors = imageDiffs = 0;
            Array.Clear(checkedByFormat, 0, checkedByFormat.Length);
            differentBytes = comparedBytes = 0;
            last = "incomplete";
        }

        internal static void EndLoad(bool completed, int wrapped)
        {
            if (!verify) return;
            last = completed && checkedImages > 0 && checkedImages == wrapped && errors == 0 && imageDiffs == 0 ? "pass" : "fail";
            Lg.I($"NATIVETEX_VERIFY result={last} completed={completed} checked={checkedImages} wrapped={wrapped} rgba32={checkedByFormat[0]} bc1={checkedByFormat[1]} dxt5={checkedByFormat[2]} bc7={checkedByFormat[3]} bytes={comparedBytes} images_different={imageDiffs} bytes_different={differentBytes} errors={errors}");
        }

        internal static long StartStage() => timing && ImagePrefetch.Running ? Stopwatch.GetTimestamp() : 0;

        internal static void EndStage(Stage stage, long start)
        {
            if (start == 0) return;
            stageTicks[(int)stage] += Stopwatch.GetTimestamp() - start;
            stageCalls[(int)stage]++;
        }

        internal static void ReportTiming(bool completed, double put, double fallback, long load)
        {
            if (!timing) return;
            string Stat(Stage stage) => FormattableString.Invariant($"{NativeTexCreate.Ms(stageTicks[(int)stage]):F3}/{stageCalls[(int)stage]}");
            Lg.I(FormattableString.Invariant($"NATIVETEX_TIMING completed={completed} put_ms={put:F3} fallback_ms={fallback:F3} load_texture_ms={NativeTexCreate.Ms(load):F3} stage_ms/calls legacy_ctor={Stat(Stage.LegacyCtor)} reinitialize={Stat(Stage.Reinitialize)} raw_copy={Stat(Stage.RawCopy)} metadata={Stat(Stage.Metadata)} filename={Stat(Stage.Filename)} name={Stat(Stage.Name)} apply={Stat(Stage.Apply)} wrap_mode={Stat(Stage.WrapMode)} sprite_ctor={Stat(Stage.SpriteCtor)}"));
        }

        internal static void CompareImage(string path, IntPtr payload, long bytes, Texture2D external)
        {
            if (!verify) return;
            Texture2D baseline = null;
            try
            {
                var format = external.format;
                int index = Array.IndexOf(NativeTexCreate.Formats, format);
                if (index < 0) throw new InvalidOperationException("verify_format=" + format);
                int width = external.width, height = external.height;
                int length = checked((int)bytes);
                baseline = Baseline(width, height, format, payload, length, Path.GetFileName(path));
                if (!SameStorage(baseline, external)) throw new InvalidOperationException("verify_metadata");
                bool raw = format == TextureFormat.RGBA32;
                long diff = raw ? CompareReadback(baseline, external, length, "raw") : CompareSampled(baseline, external);
                checkedImages++;
                checkedByFormat[index]++;
                comparedBytes += raw ? bytes : (long)width * height * 4;
                differentBytes += diff;
                if (diff != 0)
                {
                    imageDiffs++;
                    if (imageDiffs <= 10) Lg.I($"NATIVETEX_VERIFY format={format} readback={(raw ? "raw" : "sampled")} different_bytes={diff} path={path}");
                }
            }
            catch (Exception ex)
            {
                errors++;
                if (errors <= 10) Lg.I($"NATIVETEX_VERIFY format={external.format} error={ex.Message} path={path}");
            }
            finally
            {
                // Verification runs in the opening frame. Don't retain a second
                // map's worth of reference textures until end of frame.
                if (baseline) Object.DestroyImmediate(baseline);
            }
        }

        static Texture2D Baseline(int width, int height, TextureFormat format, IntPtr data, int length, string name)
        {
            var texture = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            try
            {
                if (!texture.Reinitialize(width, height, format, false)) throw new InvalidOperationException("baseline_reinitialize");
                texture.LoadRawTextureData(data, length);
                texture.name = name;
                texture.Apply(false, true);
                texture.wrapMode = TextureWrapMode.Repeat;
                return texture;
            }
            catch { Object.DestroyImmediate(texture); throw; }
        }

        static bool SameStorage(Texture2D a, Texture2D b) =>
            a.width == b.width && a.height == b.height && a.format == b.format &&
            a.graphicsFormat == b.graphicsFormat && a.mipmapCount == b.mipmapCount &&
            !a.isReadable && !b.isReadable && a.isDataSRGB == b.isDataSRGB;

        static long CompareSampled(Texture2D a, Texture2D b, string stage = "sampled")
        {
            int width = a.width, height = a.height;
            RenderTexture before = null, after = null;
            var active = RenderTexture.active;
            bool srgbWrite = GL.sRGBWrite;
            try
            {
                before = RenderTexture.GetTemporary(width, height, 0, GraphicsFormat.R8G8B8A8_UNorm);
                after = RenderTexture.GetTemporary(width, height, 0, GraphicsFormat.R8G8B8A8_UNorm);
                GL.sRGBWrite = false;
                // Different initial colors make a pair of missing blits fail.
                RenderTexture.active = before;
                GL.Clear(false, true, Color.magenta);
                Graphics.Blit(a, before);
                RenderTexture.active = after;
                GL.Clear(false, true, Color.green);
                Graphics.Blit(b, after);
                return CompareReadback(before, after, checked(width * height * 4), stage);
            }
            finally
            {
                RenderTexture.active = active;
                GL.sRGBWrite = srgbWrite;
                if (before) RenderTexture.ReleaseTemporary(before);
                if (after) RenderTexture.ReleaseTemporary(after);
            }
        }

        static long CompareReadback(Texture a, Texture b, int length, string stage)
        {
            var before = AsyncGPUReadback.Request(a, 0);
            var after = AsyncGPUReadback.Request(b, 0);
            before.WaitForCompletion();
            after.WaitForCompletion();
            if (before.hasError || after.hasError)
                throw new InvalidOperationException($"{stage}_gpu_readback baseline_error={before.hasError} candidate_error={after.hasError}");
            var x = before.GetData<byte>();
            var y = after.GetData<byte>();
            return Diff(x, y, length);
        }

        static unsafe long Diff(Unity.Collections.NativeArray<byte> a, Unity.Collections.NativeArray<byte> b, int length)
        {
            if (a.Length != length || b.Length != length) throw new InvalidOperationException($"readback_size={a.Length}/{b.Length} want={length}");
            byte* first = (byte*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(a);
            byte* second = (byte*)NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(b);
            if (UnsafeUtility.MemCmp(first, second, length) == 0) return 0;
            long diff = 0;
            for (int i = 0; i < length; i++) if (first[i] != second[i]) diff++;
            return diff;
        }

        static bool ProbeStep()
        {
            probeRun ??= Probe().GetEnumerator();
            try
            {
                if (probeRun.MoveNext()) return false;
            }
            catch
            {
                probeRun.Dispose();
                probeRun = null;
                throw;
            }
            probeRun.Dispose();
            probeRun = null;
            return true;
        }

        sealed class Sample
        {
            internal readonly NativeTexCreate.BindProbe Probe;
            internal Texture2D Texture;
            internal bool Equal;

            internal Sample(string label) { Probe = new NativeTexCreate.BindProbe(label); }

            internal void DestroyTexture()
            {
                if (!Texture) return;
                NativeTexLeaseRunner.ProbeBeforeDestroy(Texture);
                Object.Destroy(Texture);
                Texture = null;
            }
        }

        // Keep the replacement alive across frames to detect an old resource
        // that survives the swap and is released only at Unity-object destruction.
        static IEnumerable<bool> Probe()
        {
            if (NativeTexLeaseRunner.LiveCount != 0 || SceneManager.GetActiveScene().name == "scnGame" || ADOBase.customLevel)
                throw new InvalidOperationException("nativetex probe: settled menu and zero existing leases required");
            using var batch = NativeTexCreate.Open(out var reason);
            if (batch == null) throw new InvalidOperationException("NATIVETEX_PROBE " + reason);
            var cases = new List<Sample>();
            Memory("probe-ShellUpdate-before");
            try
            {
                foreach (TextureFormat format in NativeTexCreate.Formats)
                {
                    var sample = new Sample($"{format}/ShellUpdate");
                    cases.Add(sample);
                    ProbeFormat(batch, format, sample);
                }
                Lg.I("NATIVETEX_PROBE_TIMING " + batch.Summary);
                float until = Time.realtimeSinceStartup + 4;
                while (Time.realtimeSinceStartup < until) yield return false;
                Memory("probe-ShellUpdate-live");
                foreach (var sample in cases)
                {
                    var bind = sample.Probe;
                    bool oldAlive = bind.OldAlive;
                    bool newAlive = bind.NewAlive;
                    Lg.I($"NATIVETEX_SWAP format={bind.Label} phase=live bound={bind.Bound} old_present={bind.HadOld} old_alive={oldAlive} new_alive={newAlive}");
                    sample.Equal &= bind.Bound && !oldAlive && newAlive;
                    sample.DestroyTexture();
                }
                until = Time.realtimeSinceStartup + 4;
                while (Time.realtimeSinceStartup < until || NativeTexLeaseRunner.LiveCount != 0)
                {
                    if (Time.realtimeSinceStartup > until + 10)
                        throw new TimeoutException("NATIVETEX_PROBE drain " + NativeTexLeaseRunner.Status);
                    yield return false;
                }
                Memory("probe-ShellUpdate-drained");
                int failed = 0;
                foreach (var sample in cases)
                {
                    var bind = sample.Probe;
                    bool oldAlive = bind.OldAlive;
                    bool newAlive = bind.NewAlive;
                    Lg.I($"NATIVETEX_SWAP format={bind.Label} phase=drained old_alive={oldAlive} new_alive={newAlive} final_srv_refs={bind.FinalRefs}");
                    if (!sample.Equal || oldAlive || newAlive || bind.FinalRefs != 0) failed++;
                }
                if (failed != 0) throw new InvalidOperationException($"NATIVETEX_PROBE mode=ShellUpdate failed={failed}; inspect per-format results");
                Lg.I("NATIVETEX_PROBE mode=ShellUpdate result=pass");
            }
            finally
            {
                foreach (var sample in cases)
                {
                    sample.DestroyTexture();
                    sample.Probe.Dispose();
                }
            }
        }

        static unsafe void ProbeFormat(NativeTexCreate.Batch batch, TextureFormat format, Sample sample)
        {
            const int w = 1024, h = 768;
            int size = format == TextureFormat.RGBA32 ? w * h * 4 : format == TextureFormat.DXT1 ? w * h / 2 : w * h;
            var pixels = new byte[size];
            new System.Random(1215).NextBytes(pixels);
            if (format == TextureFormat.BC7)
                for (int i = 0; i < size; i += 16) pixels[i] = 64;   // BC7 mode 6

            Texture2D baseline = null;
            try
            {
                double baselineMs;
                fixed (byte* pin = pixels)
                {
                    var address = (IntPtr)pin;
                    long start = Stopwatch.GetTimestamp();
                    baseline = Baseline(w, h, format, address, size, "NATIVETEX probe");
                    baselineMs = NativeTexCreate.Ms(Stopwatch.GetTimestamp() - start);
                    using var prepared = Task.Run(() => batch.Create(format, w, h, address, size)).GetAwaiter().GetResult();
                    sample.Texture = prepared?.Wrap(sample.Probe);
                }
                var external = sample.Texture;
                if (!external) throw new InvalidOperationException("wrap");
                external.name = baseline.name;
                external.wrapMode = TextureWrapMode.Repeat;
                bool metadata = baseline.name == external.name && SameStorage(baseline, external) &&
                    baseline.filterMode == external.filterMode && baseline.wrapModeU == external.wrapModeU &&
                    baseline.wrapModeV == external.wrapModeV && baseline.wrapModeW == external.wrapModeW &&
                    baseline.anisoLevel == external.anisoLevel && baseline.mipMapBias == external.mipMapBias;
                long baselineBytes = UnityProfiler.GetRuntimeMemorySizeLong(baseline);
                long externalBytes = UnityProfiler.GetRuntimeMemorySizeLong(external);
                Lg.I(FormattableString.Invariant($"NATIVETEX_ACCOUNTING format={sample.Probe.Label} payload_bytes={size} baseline_unity_bytes={baselineBytes} candidate_unity_bytes={externalBytes} unity_delta_bytes={externalBytes - baselineBytes} baseline_main_ms={baselineMs:F3}"));
                long? raw = format == TextureFormat.RGBA32 ? CompareReadback(baseline, external, size, "raw") : (long?)null;
                long sampled = CompareSampled(baseline, external);
                long copy = CompareArrayCopies(baseline, external, size);
                long? refill = format == TextureFormat.RGBA32 ? ProbeRefill(baseline, external, size) : (long?)null;
                Lg.I($"NATIVETEX_PROBE format={sample.Probe.Label} metadata_equal={metadata} raw_diff={raw?.ToString() ?? "na"} array_diff={copy} sampled_diff={sampled} refill_diff={refill?.ToString() ?? "na"}");
                sample.Equal = metadata && raw.GetValueOrDefault() == 0 && copy == 0 && sampled == 0 && refill.GetValueOrDefault() == 0;
            }
            catch (Exception ex) { Lg.I($"NATIVETEX_PROBE format={sample.Probe.Label} error={ex.Message}"); }
            finally
            {
                if (baseline) Object.Destroy(baseline);
            }
        }

        static unsafe long ProbeRefill(Texture2D baseline, Texture2D external, int length)
        {
            var zero = new byte[length];
            Texture2D blank;
            fixed (byte* pixels = zero)
                blank = Baseline(baseline.width, baseline.height, TextureFormat.RGBA32, (IntPtr)pixels, length, "NATIVETEX refill control");
            try
            {
                Graphics.CopyTexture(blank, external);
                if (CompareReadback(blank, external, length, "refill_control") != 0)
                    throw new InvalidOperationException("refill_write_did_not_replace_texture");
                Graphics.CopyTexture(baseline, external);
                return CompareReadback(baseline, external, length, "refill");
            }
            finally { Object.DestroyImmediate(blank); }
        }

        static unsafe long CompareArrayCopies(Texture2D baseline, Texture2D candidate, int length)
        {
            int width = baseline.width, height = baseline.height;
            var blank = new byte[length];
            if (baseline.format == TextureFormat.BC7)
                for (int i = 0; i < length; i += 16) blank[i] = 64;

            long diff = 0;
            foreach (bool gpuOnly in new[] { false, true })
            {
                var array = new Texture2DArray(width, height, 2, baseline.graphicsFormat, TextureCreationFlags.None, 1);
                try
                {
                    if (gpuOnly) array.Apply(false, true);
                    Graphics.CopyTexture(baseline, 0, 0, 0, 0, width, height, array, 0, 0, 0, 0);
                    Graphics.CopyTexture(candidate, 0, 0, 0, 0, width, height, array, 1, 0, 0, 0);
                    for (int slice = 0; slice < 2; slice++)
                    {
                        // Use a fresh, different image for each round trip so a failed
                        // copy cannot leave the previous slice's matching pixels here.
                        Texture2D scratch;
                        fixed (byte* pin = blank)
                            scratch = Baseline(width, height, baseline.format, (IntPtr)pin, length, "NATIVETEX array scratch");
                        try
                        {
                            if (!gpuOnly && slice == 0 && CompareSampled(baseline, scratch, "control") == 0)
                                throw new InvalidOperationException("array_control_matches_baseline");
                            Graphics.CopyTexture(array, slice, 0, 0, 0, width, height, scratch, 0, 0, 0, 0);
                            diff += CompareSampled(baseline, scratch, "array");
                        }
                        finally { Object.Destroy(scratch); }
                    }
                }
                finally { Object.Destroy(array); }
            }
            return diff;
        }
    }
}
#endif
