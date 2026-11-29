using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using StutterFix;

static class DxgiFixture
{
    static readonly List<Delegate> callbacks = new List<Delegate>();
    static readonly List<IntPtr> allocations = new List<IntPtr>();
    static IntPtr texture, d3d, dxgi, device2, adapter, adapter3, resource;
    static int releases, offers, reclaims, budgets;
    static bool failAdapter, failOffer, failReclaim;
    static IntPtr Object(params (int slot, string type, string method)[] slots)
    {
        IntPtr table = Marshal.AllocHGlobal(16 * IntPtr.Size), obj = Marshal.AllocHGlobal(IntPtr.Size);
        allocations.Add(table); allocations.Add(obj); Marshal.WriteIntPtr(obj, table);
        for (int i = 0; i < 16; i++) Marshal.WriteIntPtr(table, i * IntPtr.Size, IntPtr.Zero);
        foreach (var slot in slots)
        {
            var type = typeof(ImageOffloadDxgi).GetNestedType(slot.type, BindingFlags.NonPublic);
            var method = typeof(DxgiFixture).GetMethod(slot.method, BindingFlags.Static | BindingFlags.NonPublic);
            var callback = Delegate.CreateDelegate(type, method); callbacks.Add(callback);
            Marshal.WriteIntPtr(table, slot.slot * IntPtr.Size, Marshal.GetFunctionPointerForDelegate(callback));
        }
        return obj;
    }
    static int Query(IntPtr p, ref Guid guid, out IntPtr result)
    {
        result = guid.ToString() switch {
            "54ec77fa-1377-44e6-8c32-88fd5f44c84c" => dxgi,
            "05008617-fbfd-4051-a790-144884b4f6a9" => device2,
            "645967a4-1392-4310-a798-8053ce3e93fd" => adapter3,
            "035f3ab4-482e-4e50-b41f-8a7f8bd8960b" => resource,
            _ => IntPtr.Zero };
        return result == IntPtr.Zero ? unchecked((int)0x80004002) : 0;
    }
    static uint Release(IntPtr p) { releases++; return 1; }
    static void Device(IntPtr p, out IntPtr result) { result = d3d; }
    static int Adapter(IntPtr p, out IntPtr result) { result = failAdapter ? IntPtr.Zero : adapter; return failAdapter ? unchecked((int)0x80004005) : 0; }
    static int Budget(IntPtr p, uint node, int group, out ImageOffloadDxgi.Memory memory)
    { Program.Check(p == adapter3 && node == 0 && group == 0, "local adapter budget ABI"); budgets++; memory = new ImageOffloadDxgi.Memory { Budget = 10, Usage = 11 }; return 0; }
    static int Offer(IntPtr p, uint count, IntPtr[] resources, int priority)
    { Program.Check(p == device2 && count == 1 && resources[0] == resource && priority == 2, "Offer NORMAL slot 14 ABI"); offers++; return failOffer ? unchecked((int)0x80004005) : 0; }
    static int Reclaim(IntPtr p, uint count, IntPtr[] resources, int[] discarded)
    { Program.Check(p == device2 && count == 1 && resources[0] == resource, "Reclaim slot 15 ABI"); reclaims++; discarded[0] = reclaims % 2; return failReclaim ? unchecked((int)0x80004005) : 0; }
    static void Fails(Action action, string name)
    { bool threw = false; try { action(); } catch (COMException) { threw = true; } Program.Check(threw, name); }
    internal static void Run()
    {
        try
        {
            bool rejectedNull = false;
            try { using var invalid = new ImageOffloadDxgi(IntPtr.Zero); } catch (ArgumentException) { rejectedNull = true; }
            Program.Check(rejectedNull, "null texture rejected before vtable access");
            Program.Check(Marshal.SizeOf<ImageOffloadDxgi.Memory>() == 32, "DXGI budget struct ABI size");
            var baseSlots = new[] { (0, "Query", nameof(Query)), (2, "Release", nameof(Release)) };
            d3d = Object(baseSlots); dxgi = Object((0,"Query",nameof(Query)),(2,"Release",nameof(Release)),(7,"GetAdapter",nameof(Adapter)));
            device2 = Object((2,"Release",nameof(Release)),(14,"OfferFn",nameof(Offer)),(15,"ReclaimFn",nameof(Reclaim)));
            adapter = Object(baseSlots); adapter3 = Object((2,"Release",nameof(Release)),(14,"BudgetFn",nameof(Budget)));
            resource = Object(baseSlots); texture = Object((0,"Query",nameof(Query)),(3,"GetDevice",nameof(Device)));
            using (var native = new ImageOffloadDxgi(texture))
            {
                Program.Check(releases == 3, "temporary COM references released after init");
                var memory = native.Budget(); Program.Check(budgets == 1 && ImageOffloadPolicy.Pressure(memory.Usage, memory.Budget), "budget result");
                var res = native.Resource(texture); native.Offer(res);
                Program.Check(native.Reclaim(res), "discarded BOOL returned"); Program.Check(!native.Reclaim(res), "retained BOOL returned");
                failOffer = true; Fails(() => native.Offer(res), "Offer failure propagates"); failOffer = false;
                failReclaim = true; Fails(() => native.Reclaim(res), "Reclaim failure propagates"); failReclaim = false;
                ImageOffloadDxgi.Drop(res);
            }
            Program.Check(releases == 6, "balanced COM references");
            failAdapter = true; Fails(() => new ImageOffloadDxgi(texture), "partial initialization fails closed");
            Program.Check(releases == 9, "partial initialization releases device2 and temporary COM references");
        }
        finally { foreach (var p in allocations) Marshal.FreeHGlobal(p); callbacks.Clear(); }
    }
}
