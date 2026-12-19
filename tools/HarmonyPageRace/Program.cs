// MonoMod 의 주소 칸 메모리 정리(PagedMemoryAllocator.DoCleanup)가 살아 있는 칸을 해제하는지: 실제 0Harmony.dll 의 할당기를 그대로 쓴다.
using System; using System.Collections; using System.Collections.Generic; using System.Linq; using System.Reflection; using System.Runtime.InteropServices; using System.Threading;
static class P
{
    const BindingFlags A = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] static extern bool ReadProcessMemory(IntPtr p, IntPtr a, byte[] b, IntPtr n, out IntPtr got);
    static FieldInfo F(Type t, string n) { for (; t != null; t = t.BaseType) { var f = t.GetField(n, A | BindingFlags.DeclaredOnly); if (f != null) return f; } throw new Exception(n); }
    static MethodInfo M(Type t, string n) { for (; t != null; t = t.BaseType) { var f = t.GetMethods(A | BindingFlags.DeclaredOnly).FirstOrDefault(m => m.Name == n); if (f != null) return f; } throw new Exception(n); }
    static object al; static MethodInfo tryAlloc; static Type reqT, baseT; static long target;
    static object Alloc()
    {
        var b = Activator.CreateInstance(baseT, A, null, baseT.GetConstructors(A).First(c => c.GetParameters().Length > 0).GetParameters().Select((p, i) => i == 0 ? (object)8 : p.HasDefaultValue ? p.DefaultValue : p.ParameterType == typeof(bool) ? false : (object)8).ToArray(), null);
        var r = Activator.CreateInstance(reqT, A, null, new object[] { (IntPtr)target, (IntPtr)(target - 0x40000000), (IntPtr)(target + 0x40000000), b }, null);
        var a = new object[] { r, null }; if (!(bool)tryAlloc.Invoke(al, a)) throw new Exception("alloc"); return a[1];
    }
    static long Addr(object c) => ((IntPtr)c.GetType().GetProperty("BaseAddress").GetValue(c)).ToInt64();
    static int Main(string[] av)
    {
        bool fix = av.Contains("fix"); int rounds = 20000;
        var h = typeof(HarmonyLib.Harmony).Assembly; var tr = h.GetType("MonoMod.Core.Platforms.PlatformTriple").GetProperty("Current", A).GetValue(null);
        var sys = tr.GetType().GetProperty("System", A).GetValue(tr); al = sys.GetType().GetProperty("MemoryAllocator", A).GetValue(sys);
        Console.WriteLine("할당기 " + al.GetType().Name + ", 페이지 " + F(al.GetType(), "pageSize").GetValue(al) + (fix ? ", 고침 켬" : ", 원래"));
        reqT = h.GetType("MonoMod.Core.Platforms.PositionedAllocationRequest"); baseT = h.GetType("MonoMod.Core.Platforms.AllocationRequest"); tryAlloc = M(al.GetType(), "TryAllocateInRange");
        var bag = F(al.GetType(), "pagesToClean").GetValue(al); var reg = F(al.GetType(), "registeredForCleanup"); var clean = M(al.GetType(), "DoCleanup");
        target = Marshal.GetFunctionPointerForDelegate((Action)(() => { })).ToInt64() + 0x10000000;
        int dupRounds = 0, lost = 0, zero = 0; var go = new AutoResetEvent(false); var done = new AutoResetEvent(false);
        if (fix) reg.SetValue(al, 1);
        // 정리 스레드: 실제로는 GC 2세대 콜백(마무리 스레드)이 DoCleanup 을 부른다. 고침이 켜지면 콜백이 등록되지 않으므로 부르지 않는다.
        var t = new Thread(() => { while (true) { go.WaitOne(); if (!fix) clean.Invoke(al, null); done.Set(); } }) { IsBackground = true }; t.Start();
        for (int i = 0; i < rounds; i++)
        {
            for (int k = 0; k < 6; k++) ((IDisposable)Alloc()).Dispose();           // 연결을 걸었다 풀기를 되풀이한 상태
            var q = ((IEnumerable)bag).Cast<object>().ToList(); if (q.Count != q.Distinct().Count()) dupRounds++;
            go.Set(); var live = new List<object>();
            for (int k = 0; k < 12; k++) { var c = Alloc(); try { Marshal.WriteInt64((IntPtr)Addr(c), 0x1122334455667788); } catch (AccessViolationException) { } live.Add(c); }
            done.WaitOne();
            foreach (var c in live) { var b = new byte[8]; IntPtr got; if (!ReadProcessMemory(GetCurrentProcess(), (IntPtr)Addr(c), b, (IntPtr)8, out got)) lost++; else if (BitConverter.ToInt64(b, 0) != 0x1122334455667788) zero++; }
            if (lost + zero > 0 && !fix) { Console.WriteLine((i + 1) + "번째 바퀴: 살아 있는 칸 중 해제됨 " + lost + ", 값이 바뀜 " + zero); break; }
            foreach (var c in live) ((IDisposable)c).Dispose();
        }
        Console.WriteLine("같은 페이지가 두 번 이상 들어 있던 바퀴 " + dupRounds + ", 해제된 칸 " + lost + ", 값이 바뀐 칸 " + zero);
        Console.Out.Flush(); Environment.Exit(0); return 0;
    }
}
