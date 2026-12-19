using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using UnityEngine;
using UnityEngine.Rendering;

namespace StutterFix
{
    // Offer / reclaim / budget run as plugin events on Unity's render thread (native/sfnative/offer.cpp):
    // DXGI device calls from another thread than the one using the immediate context are invalid and crashed the driver.
    internal sealed class ImageOffloadDxgi : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        struct Job
        {
            public int Op, Count, Priority, Hr, Done, Pad;
            public IntPtr Resources, Discarded;
            public ulong Usage, Budget;
        }
        const int DoneOffset = 16, HrOffset = 12;

        [DllImport("sfnative", CallingConvention = CallingConvention.StdCall)] static extern IntPtr sf_offer_event();
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int Query(IntPtr p, ref Guid iid, out IntPtr result);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate uint Release(IntPtr p);
        static T Fn<T>(IntPtr p, int slot) => Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(p), slot * IntPtr.Size));

        readonly IntPtr callback;
        readonly CommandBuffer commands = new CommandBuffer { name = "StutterFix.ImageOffload" };
        readonly List<IntPtr> pending = new List<IntPtr>();   // offer jobs not yet seen as done
        IntPtr budgetJob, budgetResource;
        internal ulong Usage, Budget;

        internal ImageOffloadDxgi()
        {
            callback = sf_offer_event();
            if (callback == IntPtr.Zero) throw new InvalidOperationException("sf_offer_event unavailable");
        }

        // QueryInterface and Release are safe from any thread.
        internal static IntPtr Resource(IntPtr texture)
        {
            if (texture == IntPtr.Zero) throw new ArgumentException("null native texture");
            var guid = new Guid("035f3ab4-482e-4e50-b41f-8a7f8bd8960b");
            int hr = Fn<Query>(texture, 0)(texture, ref guid, out var result);
            Check(hr);
            if (result == IntPtr.Zero) throw new InvalidOperationException("null DXGI resource");
            return result;
        }
        internal static void Drop(IntPtr p) { if (p != IntPtr.Zero) Fn<Release>(p, 2)(p); }
        internal static void Check(int hr) { if (hr < 0) Marshal.ThrowExceptionForHR(hr); }

        IntPtr Create(int op, IntPtr[] resources, int count)
        {
            int header = Marshal.SizeOf<Job>();
            var block = Marshal.AllocHGlobal(header + count * IntPtr.Size + count * 4);
            var job = new Job { Op = op, Count = count, Priority = 2, Resources = block + header, Discarded = block + header + count * IntPtr.Size };
            Marshal.StructureToPtr(job, block, false);
            Marshal.Copy(resources, 0, job.Resources, count);
            for (int i = 0; i < count; i++) Marshal.WriteInt32(job.Discarded, i * 4, 0);
            return block;
        }
        void Issue(IntPtr job)
        {
            commands.Clear();
            commands.IssuePluginEventAndData(callback, 0, job);
            Graphics.ExecuteCommandBuffer(commands);
        }
        static bool IsDone(IntPtr job) => Marshal.ReadInt32(job, DoneOffset) != 0;
        void Wait(IntPtr job)
        {
            if (IsDone(job)) return;
            GL.Flush();
            var watch = Stopwatch.StartNew();
            while (!IsDone(job))
            {
                if (watch.Elapsed.TotalSeconds > 10) throw new TimeoutException("render thread did not run the offload job");
                if (watch.ElapsedMilliseconds < 2) Thread.SpinWait(200); else Thread.Sleep(1);
            }
        }
        static void CheckAndFree(IntPtr job)
        {
            int hr = Marshal.ReadInt32(job, HrOffset);
            Marshal.FreeHGlobal(job);
            Check(hr);
        }

        // Copies the pixels into the texture on the render thread, in order with the draws. The pixels must stay until UploadDone.
        internal IntPtr Upload(IntPtr texture, IntPtr pixels, int width, int height)
        {
            var job = Create(4, new[] { texture }, 1);
            var header = Marshal.PtrToStructure<Job>(job);
            header.Usage = (ulong)pixels.ToInt64(); header.Budget = (uint)width | (ulong)(uint)height << 32;
            Marshal.StructureToPtr(header, job, false);
            Issue(job);
            return job;
        }
        internal bool UploadDone(IntPtr job, bool wait, out int hr)
        {
            hr = 0;
            if (wait) Wait(job);
            if (!IsDone(job)) return false;
            hr = Marshal.ReadInt32(job, HrOffset); Marshal.FreeHGlobal(job);
            return true;
        }

        // Fire and forget; completed jobs are collected by Poll. The caller keeps its resource references until reclaimed.
        internal void Offer(IntPtr[] resources, int count)
        {
            var job = Create(1, resources, count);
            pending.Add(job);
            Issue(job);
        }
        internal void Poll()
        {
            while (pending.Count > 0 && IsDone(pending[0])) { var job = pending[0]; pending.RemoveAt(0); CheckAndFree(job); }
            if (budgetJob != IntPtr.Zero && IsDone(budgetJob))
            {
                var job = budgetJob; budgetJob = IntPtr.Zero; Drop(budgetResource); budgetResource = IntPtr.Zero;
                var value = Marshal.PtrToStructure<Job>(job);
                if (value.Hr >= 0) { Usage = value.Usage; Budget = value.Budget; }
                CheckAndFree(job);
            }
        }
        internal void RequestBudget(IntPtr texture)
        {
            if (budgetJob != IntPtr.Zero) return;
            budgetResource = Resource(texture);
            budgetJob = Create(3, new[] { budgetResource }, 1);
            Issue(budgetJob);
        }
        // Blocks until the render thread has reclaimed everything; the result says which contents were discarded.
        internal bool[] Reclaim(IntPtr[] resources)
        {
            var discarded = new bool[resources.Length];
            if (resources.Length == 0) return discarded;
            var job = Create(2, resources, resources.Length);
            Issue(job);
            Wait(job);   // on timeout the job memory is leaked on purpose: the event may still run
            var at = Marshal.PtrToStructure<Job>(job).Discarded;
            for (int i = 0; i < resources.Length; i++) discarded[i] = Marshal.ReadInt32(at, i * 4) != 0;
            CheckAndFree(job);
            Poll();
            return discarded;
        }
        public void Dispose()
        {
            try { if (pending.Count > 0) Wait(pending[pending.Count - 1]); if (budgetJob != IntPtr.Zero) Wait(budgetJob); Poll(); }
            catch (Exception e) { Lg.I("[offload] dispose: " + e.Message); }
            commands.Release();
        }
    }
}
