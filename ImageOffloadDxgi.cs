using System;
using System.Runtime.InteropServices;

namespace StutterFix
{
    // Own COM references independently of diagnostic DxgiPriority (which is not in Player).
    internal sealed class ImageOffloadDxgi : IDisposable
    {
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int Query(IntPtr p, ref Guid iid, out IntPtr result);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate uint Release(IntPtr p);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate void GetDevice(IntPtr p, out IntPtr device);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int GetAdapter(IntPtr p, out IntPtr adapter);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int BudgetFn(IntPtr p, uint node, int group, out Memory info);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int OfferFn(IntPtr p, uint count, [In] IntPtr[] resources, int priority);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int ReclaimFn(IntPtr p, uint count, [In] IntPtr[] resources, [Out] int[] discarded);
        [StructLayout(LayoutKind.Sequential)] internal struct Memory { public ulong Budget, Usage, Available, Reservation; }
        static T Fn<T>(IntPtr p, int slot) => Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(p), slot * IntPtr.Size));
        static IntPtr Q(IntPtr p, string id)
        {
            if (p == IntPtr.Zero) throw new ArgumentException("null native texture/device");
            var guid = new Guid(id); int hr = Fn<Query>(p, 0)(p, ref guid, out var result);
            Check(hr); if (result == IntPtr.Zero) throw new InvalidOperationException("null DXGI interface"); return result;
        }
        internal static void Check(int hr) { if (hr < 0) Marshal.ThrowExceptionForHR(hr); }
        internal static void Drop(IntPtr p) { if (p != IntPtr.Zero) Fn<Release>(p, 2)(p); }
        IntPtr device, adapter;
        internal ImageOffloadDxgi(IntPtr texture)
        {
            if (texture == IntPtr.Zero) throw new ArgumentException("null native texture");
            IntPtr d3d = IntPtr.Zero, dxgi = IntPtr.Zero, ad = IntPtr.Zero;
            try
            {
                Fn<GetDevice>(texture, 3)(texture, out d3d);
                dxgi = Q(d3d, "54ec77fa-1377-44e6-8c32-88fd5f44c84c");
                device = Q(dxgi, "05008617-fbfd-4051-a790-144884b4f6a9");
                Check(Fn<GetAdapter>(dxgi, 7)(dxgi, out ad));
                adapter = Q(ad, "645967a4-1392-4310-a798-8053ce3e93fd");
            }
            catch { Dispose(); throw; }
            finally { Drop(ad); Drop(dxgi); Drop(d3d); }
        }
        internal Memory Budget() { Check(Fn<BudgetFn>(adapter, 14)(adapter, 0, 0, out var info)); return info; }
        internal IntPtr Resource(IntPtr texture) => Q(texture, "035f3ab4-482e-4e50-b41f-8a7f8bd8960b");
        internal void Offer(IntPtr resource) => Check(Fn<OfferFn>(device, 14)(device, 1, new[] { resource }, 2));
        internal bool Reclaim(IntPtr resource)
        {
            var discarded = new int[1]; Check(Fn<ReclaimFn>(device, 15)(device, 1, new[] { resource }, discarded)); return discarded[0] != 0;
        }
        public void Dispose() { Drop(adapter); adapter = IntPtr.Zero; Drop(device); device = IntPtr.Zero; }
    }
}
