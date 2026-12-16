using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace StutterFix
{
    internal static class NativeTexCreate
    {
        internal static readonly TextureFormat[] Formats = { TextureFormat.RGBA32, TextureFormat.DXT1, TextureFormat.DXT5, TextureFormat.BC7 };
        const long MiB = 1L << 20;

        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)]
        static extern IntPtr sf_nt_device(IntPtr resource);
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)]
        static extern int sf_nt_format(IntPtr resource, Device device, int format);
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)]
        static extern IntPtr sf_nt_create(Device device, int format, int dxgiFormat, int srgb,
            int width, int height, IntPtr data, long bytes);
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)]
        static extern uint sf_nt_refs(IntPtr view, out uint resource);
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)]
        static extern int sf_nt_bound(IntPtr view, IntPtr resource);
        [DllImport("sfnative", CallingConvention = CallingConvention.Cdecl)]
        static extern IntPtr sf_nt_watch(IntPtr resource);

        internal sealed class BindProbe : IDisposable
        {
            internal readonly string Label;
            IntPtr oldWatch, newWatch;
            internal bool HadOld => oldWatch != IntPtr.Zero;
            internal bool OldAlive => Alive(oldWatch);
            internal bool NewAlive => Alive(newWatch);
            internal bool Bound;
            internal int? FinalRefs;

            internal BindProbe(string label) { Label = label; }
            internal void WatchOld(IntPtr resource) => oldWatch = Watch(resource);
            internal void WatchNew(IntPtr resource) => newWatch = Watch(resource);
            static IntPtr Watch(IntPtr resource)
            {
                if (resource == IntPtr.Zero) return IntPtr.Zero;
                IntPtr watch = sf_nt_watch(resource);
                if (watch == IntPtr.Zero) throw new InvalidOperationException("resource_watch");
                return watch;
            }
            static bool Alive(IntPtr watch)
            {
                if (watch == IntPtr.Zero) return false;
                Marshal.AddRef(watch);
                return Marshal.Release(watch) > 1;  // One ref is this probe's; the other belongs to the D3D resource.
            }
            public void Dispose()
            {
                if (oldWatch != IntPtr.Zero) Marshal.Release(oldWatch);
                if (newWatch != IntPtr.Zero) Marshal.Release(newWatch);
                oldWatch = newWatch = IntPtr.Zero;
            }
        }

        internal sealed class Device : SafeHandleZeroOrMinusOneIsInvalid
        {
            internal Device(IntPtr pointer) : base(true) { SetHandle(pointer); }
            protected override bool ReleaseHandle() { Marshal.Release(handle); return true; }

            [UnmanagedFunctionPointer(CallingConvention.StdCall)]
            private delegate int CheckFeatureSupport(IntPtr device, int feature, out ThreadingCaps caps, uint bytes);
            [StructLayout(LayoutKind.Sequential)]
            private struct ThreadingCaps { internal int ConcurrentCreates, CommandLists; }

            // d3d11.h ID3D11DeviceVtbl::CheckFeatureSupport (slot 33),
            // D3D11_FEATURE_THREADING (0). Called only while Open owns the device.
            internal bool? ConcurrentCreates()
            {
                IntPtr method = Marshal.ReadIntPtr(Marshal.ReadIntPtr(handle), 33 * IntPtr.Size);
                var check = Marshal.GetDelegateForFunctionPointer<CheckFeatureSupport>(method);
                if (check(handle, 0, out var caps, (uint)Marshal.SizeOf<ThreadingCaps>()) < 0) return null;
                return caps.ConcurrentCreates != 0;
            }
        }

        internal sealed class Profile
        {
            internal int Index, Dxgi, Aniso;
            internal bool Srgb, DataSrgb;
            internal GraphicsFormat Graphics;
            internal FilterMode Filter;
            internal float Bias;
            internal bool BindingChecked, ShellOnly;
            internal volatile bool Rejected;
        }

        internal sealed class Batch : IDisposable
        {
            readonly Device device;
            readonly Profile[] profiles;
            readonly object budgetGate = new object();
            readonly long capacity, queueLimit;
            volatile bool closed;
            SystemMonitor.VideoMemorySample budgetSample;
            long allowance, window, maxWindow;
            long pending, peak, uploadTicks, wrapTicks, ctorTicks, applyTicks, updateTicks, checkTicks;
            long createdBytes, wrappedBytes, budgetMissBytes, excludedRawBytes;
            int created, wrapped, createFailed, wrapFailed, budgetMisses, noSample, pressure, unsupported, late, excludedRaw;
            int activeCalls, peakCalls;
            long driverTick, driverBusyTicks, driverOverlapTicks;
            readonly int[] byFormat = new int[Formats.Length];
            internal readonly double SetupMs;
            internal readonly bool? ConcurrentCreates;
            internal int Wrapped => wrapped;

            internal Batch(Device device, Profile[] profiles, double setupMs, long capacity, long queueLimit, bool? concurrentCreates)
            {
                this.device = device;
                this.profiles = profiles;
                this.capacity = capacity;
                this.queueLimit = queueLimit;
                SetupMs = setupMs;
                ConcurrentCreates = concurrentCreates;
            }

            // Called under budgetGate. Charge pending uploads again on a new PDH
            // sample because it may predate the actual driver allocation.
            bool RefreshBudget()
            {
                var sample = SystemMonitor.VideoMemory;
                if (sample == null || Stopwatch.GetTimestamp() - sample.Timestamp > 3 * Stopwatch.Frequency) return false;
                if (ReferenceEquals(budgetSample, sample)) return true;
                budgetSample = sample;
                long headroom = Math.Max(0, capacity - sample.UsedBytes - Math.Max(512 * MiB, capacity / 8));
                allowance = headroom - pending;
                window = Math.Min(queueLimit, headroom / 2);
                maxWindow = Math.Max(maxWindow, window);
                return true;
            }

            bool TryReserve(long bytes)
            {
                lock (budgetGate)
                {
                    if (closed) return false;
                    // Only the isolated format probe uses the small fixed budget.
                    bool sampled = capacity < 0 || RefreshBudget();
                    long limit = capacity < 0 ? queueLimit : window;
                    if (!sampled || (capacity >= 0 && bytes > allowance) || bytes > limit - pending)
                    {
                        budgetMisses++;
                        budgetMissBytes += bytes;
                        if (!sampled) noSample++;
                        else if (capacity >= 0 && (bytes > allowance || bytes > limit)) pressure++;
                        return false;
                    }
                    if (capacity >= 0) allowance -= bytes;
                    pending += bytes;
                    peak = Math.Max(peak, pending);
                    return true;
                }
            }

            internal void NoteUnityUpload(long bytes)
            {
                // A snapshot can be up to a second old. Include Unity's known
                // uploads since that sample when admitting subsequent workers.
                lock (budgetGate)
                    if (capacity >= 0 && RefreshBudget()) allowance -= bytes;
            }

            internal void NoteLate() => Interlocked.Increment(ref late);

            internal void NoteExcludedRaw(long bytes)
            {
                Interlocked.Increment(ref excludedRaw);
                Interlocked.Add(ref excludedRawBytes, bytes);
            }

            void MarkDriverCall(int delta)
            {
                lock (budgetGate)
                {
                    long now = Stopwatch.GetTimestamp();
                    if (activeCalls > 0) driverBusyTicks += now - driverTick;
                    if (activeCalls > 1) driverOverlapTicks += now - driverTick;
                    driverTick = now;
                    activeCalls += delta;
                    peakCalls = Math.Max(peakCalls, activeCalls);
                }
            }

            internal Prepared Create(TextureFormat format, int w, int h, IntPtr data, long bytes)
            {
                int index = Array.IndexOf(Formats, format);
                if (closed || index < 0 || data == IntPtr.Zero || bytes <= 0) return null;
                var profile = profiles[index];
                if (profile == null || profile.Rejected)
                {
                    Interlocked.Increment(ref unsupported);
                    return null;
                }
                if (!TryReserve(bytes)) return null;

                long start = Stopwatch.GetTimestamp();
                IntPtr view = IntPtr.Zero;
                bool handedOff = false;
                try
                {
                    // SafeHandle protects the device during an in-flight call if Stop races it.
                    MarkDriverCall(1);
                    try { view = sf_nt_create(device, index, profile.Dxgi, profile.Srgb ? 1 : 0, w, h, data, bytes); }
                    finally { MarkDriverCall(-1); }
                    if (!closed && view != IntPtr.Zero)
                    {
                        var result = new Prepared(this, profile, view, w, h, bytes);
                        view = IntPtr.Zero;
                        handedOff = true;
                        Interlocked.Increment(ref created);
                        Interlocked.Add(ref createdBytes, bytes);
                        return result;
                    }
                    if (!closed) Interlocked.Increment(ref createFailed);
                }
                catch (Exception) { if (!closed) Interlocked.Increment(ref createFailed); }
                finally
                {
                    Interlocked.Add(ref uploadTicks, Stopwatch.GetTimestamp() - start);
                    if (view != IntPtr.Zero) Marshal.Release(view);
                    if (!handedOff) ReturnReservation(bytes);
                }
                return null;
            }

            internal void ReturnReservation(long bytes) { lock (budgetGate) pending -= bytes; }
            internal void NoteWrap(int index, long bytes, long ticks, long ctor, long apply, long update, long check, bool success)
            {
                wrapTicks += ticks;
                ctorTicks += ctor;
                applyTicks += apply;
                updateTicks += update;
                checkTicks += check;
                if (success) { wrapped++; byFormat[index]++; wrappedBytes += bytes; }
                else wrapFailed++;
            }
            internal string Summary { get { lock (budgetGate) return FormattableString.Invariant(
                $"mode=ShellUpdate created={created} created_bytes={createdBytes} wrapped={wrapped} wrapped_bytes={wrappedBytes} rgba32={byFormat[0]} bc1={byFormat[1]} dxt5={byFormat[2]} bc7={byFormat[3]} excluded_raw={excludedRaw} excluded_raw_bytes={excludedRawBytes} unsupported_profile={unsupported} late={late} create_failed={createFailed} wrap_failed={wrapFailed} budget_miss={budgetMisses} budget_miss_bytes={budgetMissBytes} budget_no_sample={noSample} budget_pressure_or_oversize={pressure} pending_peak_bytes={peak} pending_bytes={pending} queue_limit_bytes={queueLimit} window_peak_bytes={maxWindow} setup_ms={SetupMs:F2} create_worker_ms={Ms(uploadTicks):F2} wrap_main_ms={Ms(wrapTicks):F2} ctor_ms={Ms(ctorTicks):F2} apply_ms={Ms(applyTicks):F2} update_ms={Ms(updateTicks):F2} binding_check_ms={Ms(checkTicks):F2} driver_concurrent_creates={ConcurrentCreates?.ToString() ?? "unknown"} driver_call_peak={peakCalls} driver_call_busy_ms={Ms(driverBusyTicks):F2} driver_call_overlap_ms={Ms(driverOverlapTicks):F2}"); } }

            public void Dispose()
            {
                closed = true;
                device.Dispose();
            }
        }

        internal sealed class Prepared : IDisposable
        {
            readonly Batch batch;
            readonly Profile profile;
            readonly int width, height;
            readonly long bytes;
            IntPtr view;
            internal TextureFormat Format => Formats[profile.Index];

            internal Prepared(Batch batch, Profile profile, IntPtr view, int width, int height, long bytes)
            {
                this.batch = batch;
                this.profile = profile;
                this.view = view;
                this.width = width;
                this.height = height;
                this.bytes = bytes;
            }

            void Track(NativeTexLeaseRunner runner, Texture2D texture, BindProbe probe)
            {
                runner.Track(texture, view, bytes, probe);
                view = IntPtr.Zero;
                batch.ReturnReservation(bytes);
            }

            internal Texture2D Wrap(BindProbe probe = null)
            {
                if (view == IntPtr.Zero || profile.Rejected) return null;
                long start = Stopwatch.GetTimestamp();
                long ctor = 0, apply = 0, update = 0, check = 0;
                Texture2D texture = null;
                bool success = false;
                bool direct = probe == null && !profile.ShellOnly;
                IntPtr candidate = view;
                try
                {
                    var runner = NativeTexLeaseRunner.Get();
                    if (probe != null) LogRefs(probe.Label, "before_bind", candidate);
                    long step = Stopwatch.GetTimestamp();
                    if (direct)
                    {
                        texture = Texture2D.CreateExternalTexture(width, height, Format, false, !profile.DataSrgb, candidate);
                        ctor = Stopwatch.GetTimestamp() - step;
                        if (!texture) return null;
                        Track(runner, texture, null);
                        // Some Unity builds return a readable external wrapper.
                        // Applying it could overwrite the worker's SRV. Reject this
                        // image and use T5 ShellUpdate for the rest of this format.
                        if (!MatchesMetadata(texture))
                        {
                            Lg.I($"[미리 하기] CreateExternalTexture incompatible format={Format} readable={texture.isReadable}, using T5");
                            return null;
                        }
                    }
                    else
                    {
                        texture = new Texture2D(width, height, Format, mipCount: 1, linear: !profile.DataSrgb, createUninitialized: true);
                        ctor = Stopwatch.GetTimestamp() - step;
                        step = Stopwatch.GetTimestamp();
                        if (texture.isReadable) texture.Apply(false, true);
                        apply = Stopwatch.GetTimestamp() - step;
                        if (!MatchesMetadata(texture)) return BadMetadata(texture);
                        if (probe != null) probe.WatchOld(texture.GetNativeTexturePtr());
                        Track(runner, texture, probe);
                        step = Stopwatch.GetTimestamp();
                        texture.UpdateExternalTexture(candidate);
                        update = Stopwatch.GetTimestamp() - step;
                    }
                    if (probe != null) LogRefs(probe.Label, "after_bind", candidate);

                    if (!MatchesMetadata(texture)) return BadMetadata(texture);
                    if (probe != null || !profile.BindingChecked)
                    {
                        // GetNativeTexturePtr may sync the render thread. Only check the
                        // first adopted image of each format, plus explicit probe images.
                        step = Stopwatch.GetTimestamp();
                        IntPtr current = texture.GetNativeTexturePtr();
                        bool bound = sf_nt_bound(candidate, current) != 0;
                        check = Stopwatch.GetTimestamp() - step;
                        if (probe != null)
                        {
                            probe.Bound = bound;
                            if (bound) probe.WatchNew(current);
                        }
                        if (!bound)
                        {
                            Lg.I($"NATIVETEX wrong_resource direct={direct} format={Format}");
                            return null;
                        }
                        profile.BindingChecked = true;
                    }
                    texture.filterMode = profile.Filter;
                    texture.anisoLevel = profile.Aniso;
                    texture.mipMapBias = profile.Bias;
                    success = true;
                    return texture;
                }
                catch (Exception ex)
                {
                    Lg.I($"NATIVETEX wrap_error={ex.GetType().Name} direct={direct} format={Format} reason={ex.Message}");
                    return null;
                }
                finally
                {
                    batch.NoteWrap(profile.Index, bytes, Stopwatch.GetTimestamp() - start, ctor, apply, update, check, success);
                    if (!success)
                    {
                        if (direct) { profile.ShellOnly = true; profile.BindingChecked = false; }
                        else profile.Rejected = true;
                        if (texture)
                        {
                            // A wrapper that failed before tracking has never been published.
                            if (view != IntPtr.Zero) Object.DestroyImmediate(texture);
                            else Object.Destroy(texture);
                        }
                    }
                }
            }

            bool MatchesMetadata(Texture2D texture) =>
                !texture.isReadable && texture.width == width && texture.height == height &&
                texture.format == Format && texture.graphicsFormat == profile.Graphics &&
                texture.isDataSRGB == profile.DataSrgb && texture.mipmapCount == 1;

            Texture2D BadMetadata(Texture2D texture)
            {
                Lg.I($"NATIVETEX wrap_metadata mode=ShellUpdate expected={width}x{height}/{Format}/{profile.Graphics}/1/False/{profile.DataSrgb} actual={texture.width}x{texture.height}/{texture.format}/{texture.graphicsFormat}/{texture.mipmapCount}/{texture.isReadable}/{texture.isDataSRGB}");
                return null;
            }

            public void Dispose()
            {
                if (view == IntPtr.Zero) return;
                Marshal.Release(view);
                view = IntPtr.Zero;
                batch.ReturnReservation(bytes);
            }
        }

        // Main thread. Measure the DXGI resource format and Unity sampler defaults on
        // the same allocation path the game uses, including Reinitialize and Apply.
        internal static Batch Open(out string reason, long capacity = -1, long queueLimit = 128 * MiB)
        {
            reason = "unavailable";
            if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D11) { reason = "not_d3d11"; return null; }
            if (!SfNative.Ready || !SfNative.NativeTexReady) { reason = "native_exports_missing"; return null; }
            long start = Stopwatch.GetTimestamp();
            Device device = null;
            try
            {
                var profiles = new Profile[Formats.Length];
                for (int i = 0; i < Formats.Length; i++)
                {
                    if (!SystemInfo.SupportsTextureFormat(Formats[i])) continue;
                    var texture = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                    try
                    {
                        if (!texture.Reinitialize(4, 4, Formats[i], false)) continue;
                        texture.Apply(false, true);
                        IntPtr resource = texture.GetNativeTexturePtr();
                        if (resource == IntPtr.Zero) continue;
                        if (device == null)
                        {
                            device = new Device(sf_nt_device(resource));
                            if (device.IsInvalid) { reason = "device_missing_or_singlethreaded"; return null; }
                        }
                        int dxgi = sf_nt_format(resource, device, i);
                        if (dxgi == 0) continue;
                        profiles[i] = new Profile
                        {
                            Index = i, Dxgi = dxgi, Graphics = texture.graphicsFormat,
                            DataSrgb = texture.isDataSRGB,
                            Srgb = QualitySettings.activeColorSpace == ColorSpace.Linear &&
                                GraphicsFormatUtility.IsSRGBFormat(texture.graphicsFormat),
                            Filter = texture.filterMode, Aniso = texture.anisoLevel, Bias = texture.mipMapBias
                        };
                    }
                    finally { Object.Destroy(texture); }
                }
                if (Array.TrueForAll(profiles, p => p == null)) { reason = "no_compatible_format"; return null; }
                var concurrentCreates = device.ConcurrentCreates();
                var batch = new Batch(device, profiles, Ms(Stopwatch.GetTimestamp() - start), capacity, queueLimit, concurrentCreates);
                device = null;
                reason = "ready";
                return batch;
            }
            catch (Exception ex) { reason = "setup_" + ex.GetType().Name; return null; }
            finally { device?.Dispose(); }
        }

        internal static double Ms(long ticks) => ticks * (1000.0 / Stopwatch.Frequency);
        internal static void LogRefs(string label, string phase, IntPtr view)
        {
            uint count = sf_nt_refs(view, out uint resource);
            Lg.I($"NATIVETEX_REF format={label} phase={phase} srv_refs={count} texture_refs={resource}");
        }

        // The game owns the Unity textures. The runner can drain surviving leases
        // after Main.Unload, including textures retained by a live map.
        internal static void Shutdown() => NativeTexLeaseRunner.Collect();
    }

    internal sealed class NativeTexLeaseRunner : MonoBehaviour
    {
        const int ReleaseDelay = 4;
        static NativeTexLeaseRunner instance;
        sealed class Lease
        {
            internal WeakReference<Texture2D> Texture;
            internal EntityId Id;
            internal IntPtr View;
            internal long Bytes;
            internal int DestroyedAt = -1;
            internal NativeTexCreate.BindProbe Probe;
        }

        readonly List<Lease> leases = new List<Lease>();
        long bytes;
        static long released, releaseWithRefs;
        internal static int LiveCount => instance ? instance.leases.Count : 0;
        internal static string Status =>
            $"live={LiveCount} live_bytes={(instance ? instance.bytes : 0)} released={released} released_srv_nonzero={releaseWithRefs}";

        internal static NativeTexLeaseRunner Get()
        {
            if (instance) return instance;
            var host = new GameObject("StutterFix.NativeTextureLeases");
            DontDestroyOnLoad(host);
            instance = host.AddComponent<NativeTexLeaseRunner>();
            return instance;
        }

        internal void Track(Texture2D texture, IntPtr view, long size, NativeTexCreate.BindProbe probe)
        {
            // We own exactly the creator's reference. A borrowed Unity binding needs
            // it while alive; any refs Unity acquired are Unity's to release. COM
            // return counts are diagnostics and can include transient render refs.
            leases.Add(new Lease
            {
                Texture = new WeakReference<Texture2D>(texture), Id = texture.GetEntityId(),
                View = view, Bytes = size, Probe = probe
            });
            bytes += size;
        }

        void Update()
        {
            int frame = Time.frameCount;
            if (frame % ReleaseDelay == 0) Sweep(frame);
        }

        internal static void Collect()
        {
            if (instance) instance.Sweep(Time.frameCount);
        }

        internal static void ProbeBeforeDestroy(Texture2D texture)
        {
            if (!instance) return;
            var id = texture.GetEntityId();
            foreach (var lease in instance.leases)
            {
                if (lease.Id != id || lease.Probe == null) continue;
                NativeTexCreate.LogRefs(lease.Probe.Label, "before_destroy", lease.View);
                break;
            }
        }

        void Sweep(int frame)
        {
            for (int i = leases.Count - 1; i >= 0; i--)
            {
                var lease = leases[i];
                if (lease.DestroyedAt < 0)
                {
                    // A collected managed wrapper alone does not imply native destruction.
                    bool alive = lease.Texture.TryGetTarget(out var texture) ? texture != null : Resources.EntityIdToObject(lease.Id) != null;
                    if (alive) continue;
                    lease.DestroyedAt = frame;
                    if (lease.Probe != null) NativeTexCreate.LogRefs(lease.Probe.Label, "destroyed", lease.View);
                    continue;
                }
                if (frame - lease.DestroyedAt < ReleaseDelay) continue;
                if (lease.Probe != null) NativeTexCreate.LogRefs(lease.Probe.Label, "before_release", lease.View);
                int refs = Marshal.Release(lease.View);
                released++;
                if (refs != 0) releaseWithRefs++;
                if (lease.Probe != null)
                {
                    lease.Probe.FinalRefs = refs;
                    Lg.I($"NATIVETEX_REF format={lease.Probe.Label} phase=released srv_refs={refs}");
                }
                bytes -= lease.Bytes;
                int last = leases.Count - 1;
                leases[i] = leases[last];
                leases.RemoveAt(last);
            }
            if (leases.Count == 0)
            {
                instance = null;
                Destroy(gameObject);
            }
        }
    }
}
