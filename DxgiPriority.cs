#if DEV || AUTOTEST
using System;
using System.Runtime.InteropServices;

namespace StutterFix
{
    // Diagnostics through the native D3D11 texture pointer (COM vtables): eviction priority, residency, video memory budget.
    internal static class DxgiPriority
    {
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int QueryInterfaceFn(IntPtr self, ref Guid iid, out IntPtr obj);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate uint ReleaseFn(IntPtr self);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int SetEvictionPriorityFn(IntPtr self, uint priority);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate void GetDeviceFn(IntPtr self, out IntPtr device);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int GetAdapterFn(IntPtr self, out IntPtr adapter);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int QueryResidencyFn(IntPtr self, [In] IntPtr[] resources, [Out] int[] status, uint count);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int QueryVideoMemoryInfoFn(IntPtr self, uint node, int group, out MemoryInfo info);
        [StructLayout(LayoutKind.Sequential)] internal struct MemoryInfo { public ulong Budget, CurrentUsage, AvailableForReservation, CurrentReservation; }
        static Guid iidDxgiResource = new Guid("035f3ab4-482e-4e50-b41f-8a7f8bd8960b");
        static Guid iidDxgiDevice = new Guid("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
        static Guid iidDxgiAdapter3 = new Guid("645967a4-1392-4310-a798-8053ce3e93fd");
        static Guid iidDxgiDevice2 = new Guid("05008617-fbfd-4051-a790-144884b4f6a9");
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int OfferFn(IntPtr self, uint count, [In] IntPtr[] resources, int priority);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int ReclaimFn(IntPtr self, uint count, [In] IntPtr[] resources, [Out] int[] discarded);
        static IntPtr dxgiDevice2;
        static IntPtr dxgiDevice, adapter3;   // kept for the lifetime of the test process
        static QueryResidencyFn residency;
        static QueryVideoMemoryInfoFn memory;

        static IntPtr Slot(IntPtr obj, int index) => Marshal.ReadIntPtr(Marshal.ReadIntPtr(obj), index * IntPtr.Size);
        static T Fn<T>(IntPtr obj, int index) => Marshal.GetDelegateForFunctionPointer<T>(Slot(obj, index));

        internal static int Set(IntPtr texture, uint priority)
        {
            if (texture == IntPtr.Zero) return unchecked((int)0x80004003);
            int hr = Fn<QueryInterfaceFn>(texture, 0)(texture, ref iidDxgiResource, out IntPtr res);
            if (hr != 0 || res == IntPtr.Zero) return hr != 0 ? hr : unchecked((int)0x80004002);
            // IUnknown 3 + IDXGIObject 4 + IDXGIDeviceSubObject 1 + GetSharedHandle, GetUsage -> SetEvictionPriority = 10
            try { return Fn<SetEvictionPriorityFn>(res, 10)(res, priority); }
            finally { Fn<ReleaseFn>(res, 2)(res); }
        }

        static void Init(IntPtr texture)
        {
            if (dxgiDevice != IntPtr.Zero) return;
            Fn<GetDeviceFn>(texture, 3)(texture, out IntPtr d3d);                 // ID3D11DeviceChild::GetDevice
            int hr = Fn<QueryInterfaceFn>(d3d, 0)(d3d, ref iidDxgiDevice, out IntPtr dev);
            Fn<ReleaseFn>(d3d, 2)(d3d);
            if (hr != 0) throw new InvalidOperationException("IDXGIDevice hr=0x" + hr.ToString("X8"));
            hr = Fn<GetAdapterFn>(dev, 7)(dev, out IntPtr ad);                     // IDXGIDevice::GetAdapter
            if (hr != 0) throw new InvalidOperationException("GetAdapter hr=0x" + hr.ToString("X8"));
            hr = Fn<QueryInterfaceFn>(ad, 0)(ad, ref iidDxgiAdapter3, out IntPtr ad3);
            Fn<ReleaseFn>(ad, 2)(ad);
            if (hr != 0) throw new InvalidOperationException("IDXGIAdapter3 hr=0x" + hr.ToString("X8"));
            dxgiDevice = dev; adapter3 = ad3;
            residency = Fn<QueryResidencyFn>(dev, 9);                              // IDXGIDevice::QueryResourceResidency
            memory = Fn<QueryVideoMemoryInfoFn>(ad3, 14);                          // IDXGIAdapter3::QueryVideoMemoryInfo
        }

        static IntPtr[] Resources(IntPtr[] textures)
        {
            var list = new IntPtr[textures.Length];
            for (int i = 0; i < textures.Length; i++)
            {
                int hr = Fn<QueryInterfaceFn>(textures[i], 0)(textures[i], ref iidDxgiResource, out list[i]);
                if (hr != 0) throw new InvalidOperationException("IDXGIResource hr=0x" + hr.ToString("X8"));
            }
            return list;
        }
        static void ReleaseAll(IntPtr[] objects) { foreach (var o in objects) Fn<ReleaseFn>(o, 2)(o); }
        static void Init2(IntPtr texture)
        {
            Init(texture);
            if (dxgiDevice2 != IntPtr.Zero) return;
            int hr = Fn<QueryInterfaceFn>(dxgiDevice, 0)(dxgiDevice, ref iidDxgiDevice2, out dxgiDevice2);
            if (hr != 0) throw new InvalidOperationException("IDXGIDevice2 hr=0x" + hr.ToString("X8"));
        }
        // IDXGIDevice2::OfferResources / ReclaimResources. An offered resource must not be used until reclaimed.
        // priority: 1 low, 2 normal, 3 high (which gets discarded first)
        internal static int Offer(IntPtr[] textures, int priority)
        {
            if (textures.Length == 0) return 0;
            Init2(textures[0]);
            var r = Resources(textures);
            try { return Fn<OfferFn>(dxgiDevice2, 14)(dxgiDevice2, (uint)r.Length, r, priority); }
            finally { ReleaseAll(r); }
        }
        internal static int Reclaim(IntPtr[] textures, int[] discarded)
        {
            if (textures.Length == 0) return 0;
            Init2(textures[0]);
            var r = Resources(textures);
            try { return Fn<ReclaimFn>(dxgiDevice2, 15)(dxgiDevice2, (uint)r.Length, r, discarded); }
            finally { ReleaseAll(r); }
        }

        // DXGI_RESIDENCY: 1 video memory, 2 shared (system) memory, 3 evicted to disk
        internal static int Residency(IntPtr[] textures, int[] status)
        {
            if (textures.Length == 0) return 0;
            Init(textures[0]);
            return residency(dxgiDevice, textures, status, (uint)textures.Length);
        }

        internal static string Budget(IntPtr anyTexture)
        {
            Init(anyTexture);
            int a = memory(adapter3, 0, 0, out MemoryInfo local);
            int b = memory(adapter3, 0, 1, out MemoryInfo shared);
            if (a != 0 || b != 0) return "budget hr=0x" + a.ToString("X8") + "/0x" + b.ToString("X8");
            return "localUse=" + (local.CurrentUsage >> 20) + " localBudget=" + (local.Budget >> 20) + " sharedUse=" + (shared.CurrentUsage >> 20) + " sharedBudget=" + (shared.Budget >> 20);
        }
    }
}
#endif
