#if AUTOTEST
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using UnityEngine;

namespace StutterFix
{
    // 시험: 맵을 여는 동안 메인 스레드가 다른 스레드를 기다리는 자리만 빠르게 되풀이한다(2026-12-25, Exit 열기가 한 번 영원히 멈춘 것을 찾으려고).
    // waitrace inst|put|ext <초>
    internal static unsafe class WaitRace
    {
        internal static long Inst, Put, Ext, Merged; private static uint r = 2463534242u;
        private static int Rnd(int n) { r ^= r << 13; r ^= r >> 17; r ^= r << 5; return (int)(r % (uint)n); }
        private static void Spin(int us) { long t = Stopwatch.GetTimestamp() + us * Stopwatch.Frequency / 1000000; while (Stopwatch.GetTimestamp() < t) { } }
        internal static string Run(string a)
        {
            var p = a.Split(' '); double secs = p.Length > 1 ? double.Parse(p[1], System.Globalization.CultureInfo.InvariantCulture) : 2; long end = Stopwatch.GetTimestamp() + (long)(secs * Stopwatch.Frequency);
            if (p[0] == "inst") Clone(end); else if (p[0] == "put") Copy(end); else if (p[0] == "ext") Outside(end); else return "모르는 시험";
            return "복제 " + Inst + " 넣기 " + Put + " 바깥 텍스처 " + Ext + " (칸 합침 " + Merged + ")";
        }

        private static void Clone(long end)
        {
            var m = scrDecorationManager.instance; var prefab = m ? m.prefab_visualDecoration : null; if (!prefab) throw new InvalidOperationException("장식 관리자가 없음");
            var parent = new GameObject("waitrace"); parent.SetActive(false); AsyncInstantiateOperation<GameObject> ahead = null; var line = new Queue<AsyncInstantiateOperation<GameObject>>();
            try
            {
                while (Stopwatch.GetTimestamp() < end)
                {
                    if (Rnd(4) == 0)
                    {
                        // 타일처럼: 여러 묶음을 미리 줄 세우고 하나씩 푼다
                        if (ahead != null) { ahead.Cancel(); ahead = null; }
                        for (int i = 2 + Rnd(4); i > 0; i--) { var q = UnityEngine.Object.InstantiateAsync(prefab, 2 + Rnd(24), parent.transform); q.allowSceneActivation = false; line.Enqueue(q); }
                        while (line.Count > 0) { Spin(Rnd(150)); var q = line.Dequeue(); q.allowSceneActivation = true; q.WaitForCompletion(); Drop(q); Inst++; }
                        continue;
                    }
                    var op = ahead; ahead = null; bool prepared = op != null; if (!prepared) op = UnityEngine.Object.InstantiateAsync(prefab, 2 + Rnd(40), parent.transform);
                    if (prepared) op.allowSceneActivation = true;
                    op.WaitForCompletion(); Inst++;
                    ahead = UnityEngine.Object.InstantiateAsync(prefab, 2 + Rnd(40), parent.transform); ahead.allowSceneActivation = false;
                    Spin(Rnd(2) == 0 ? Rnd(60) : Rnd(1200)); Drop(op);
                }
                if (ahead != null) { if (!ahead.isDone) ahead.Cancel(); else Drop(ahead); }
            }
            finally { UnityEngine.Object.DestroyImmediate(parent); }
        }
        private static void Drop(AsyncInstantiateOperation<GameObject> op) { foreach (var g in op.Result) if (g) UnityEngine.Object.DestroyImmediate(g); }

        private static void Copy(long end)
        {
            var tex = new Texture2D(4, 4, TextureFormat.RGBA32, false);
            try
            {
                while (Stopwatch.GetTimestamp() < end)
                {
                    int w = 256 << Rnd(4), h = 256 << Rnd(4); long n = (long)w * h * 4; IntPtr px = Marshal.AllocHGlobal((IntPtr)n); for (long i = 0; i < n; i += 4096) ((byte*)px)[i] = 1;
                    TexPut.Put(tex, w, h, TextureFormat.RGBA32, px, n); TexPut.Free(px, n); Put++;
                }
            }
            finally { UnityEngine.Object.DestroyImmediate(tex); }
        }

        private sealed class Item { internal IntPtr P, Ext, Job; internal int W, H; internal long Size; internal bool Busy, Tried, Used; }
        private static void Outside(long end)
        {
            if (!ExtTex.Ready() || !ExtTex.Prepare()) throw new InvalidOperationException("외부 텍스처를 못 씀");
            var gate = new object(); var items = new List<Item>(); bool stop = false; const int Big = 1280 * 1280, Small = 512 * 512; IntPtr same = Marshal.AllocHGlobal(Big), noise = Marshal.AllocHGlobal(Small);
            for (int i = 0; i < Big / 8; i++) ((ulong*)same)[i] = 0x40; for (int i = 0; i < Small / 4; i++) ((uint*)noise)[i] = (uint)Rnd(int.MaxValue) | 0x40;
            var ts = new Thread[3];
            for (int k = 0; k < 3; k++)
            {
                ts[k] = new Thread(() =>
                {
                    while (true)
                    {
                        Item it = null;
                        lock (gate)
                        {
                            while (!stop) { foreach (var x in items) if (!x.Tried && !x.Used) { it = x; break; } if (it != null) break; Monitor.Wait(gate, 20); }
                            if (stop) return; it.Busy = it.Tried = true;
                        }
                        IntPtr nat = IntPtr.Zero, job = IntPtr.Zero; try { job = ExtTex.PrepareMerged(it.W, it.H, 16, it.P, it.Size); nat = job != IntPtr.Zero ? IntPtr.Zero : ExtTex.CreateNative(it.W, it.H, false, it.P, it.Size); } catch { }
                        lock (gate) { it.Ext = nat; it.Job = job; it.Busy = false; Monitor.PulseAll(gate); }
                    }
                }) { IsBackground = true }; ts[k].Start();
            }
            var made = new List<Texture2D>();
            try
            {
                while (Stopwatch.GetTimestamp() < end && made.Count < 1500)
                {
                    Item it; lock (gate) { items.RemoveAll(x => x.Used); while (items.Count < 12) { bool big = Rnd(5) == 0; items.Add(new Item { P = big ? same : noise, W = big ? 1280 : 512, H = big ? 1280 : 512, Size = big ? Big : Small }); } it = items[0]; Monitor.PulseAll(gate); }
                    Spin(Rnd(300)); ExtTex.PumpMerged();
                    lock (gate) { it.Used = true; while (it.Busy) Monitor.Wait(gate); }
                    if (it.Job != IntPtr.Zero) { it.Ext = ExtTex.TakeMerged(it.Job); Merged++; }
                    if (it.Ext != IntPtr.Zero) { var t = ExtTex.Wrap(it.W, it.H, TextureFormat.BC7, it.Ext); if (t) made.Add(t); }
                    Ext++;
                }
            }
            finally
            {
                lock (gate) { stop = true; Monitor.PulseAll(gate); } foreach (var t in ts) t.Join(); foreach (var x in items) if (!x.Used) { if (x.Job != IntPtr.Zero) ExtTex.DropMerged(x.Job); if (x.Ext != IntPtr.Zero) ExtTex.ReleaseNative(x.Ext); }
                ExtTex.PumpMerged(); foreach (var t in made) UnityEngine.Object.DestroyImmediate(t); ExtTex.Flush(); Marshal.FreeHGlobal(same); Marshal.FreeHGlobal(noise);
            }
        }
    }
}
#endif
