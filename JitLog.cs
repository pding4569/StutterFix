#if AUTOTEST
using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using HarmonyLib;

namespace StutterFix
{
    /// <summary>시험 전용: 곡 중에 Mono 가 컴파일하는 함수를 전부 적는다(tools/jitlog). 배포판에는 들어가지 않는다.</summary>
    internal static class JitLog
    {
        [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)] private static extern IntPtr LoadLibraryW(string path);
        [DllImport("jitlog", CallingConvention = CallingConvention.Cdecl)] private static extern int jl_begin();
        [DllImport("jitlog", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)] private static extern int jl_end([MarshalAs(UnmanagedType.LPWStr)] string path);
        [DllImport("jitlog", CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr jl_row(int i, out double at, out double own, out uint tid);
        [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();

        // JitWarm 이 다시 찾을 수 있는 모양: 형식 \t 함수 이름 \t 제네릭 인자 \t 매개변수(정의 기준)
        private static string Spec(IntPtr method)
        {
            var find = AccessTools.Method(typeof(object).Assembly.GetType("System.Reflection.RuntimeMethodInfo"), "GetMethodFromHandleNoGenericCheck", new[] { typeof(RuntimeMethodHandle) });
            var handle = AccessTools.Constructor(typeof(RuntimeMethodHandle), new[] { typeof(IntPtr) }).Invoke(new object[] { method });
            return JitWarm.Spell((MethodBase)find.Invoke(null, new[] { handle }));
        }
        private static int Specs(string path, int n)
        {
            int bad = 0; uint me = GetCurrentThreadId();
            using (var w = new StreamWriter(path))
                for (int i = 0; i < n; i++)
                {
                    IntPtr m = jl_row(i, out double at, out double own, out uint tid); if (m == IntPtr.Zero) continue;
                    string s; try { s = Spec(m); } catch (Exception e) { bad++; s = "!" + (e.InnerException ?? e).Message.Replace('\n', ' ').Replace('\t', ' '); }
                    w.WriteLine(FormattableString.Invariant($"{at:F4}\t{own:F4}\t{(tid == me ? 1 : 0)}\t{s}"));
                }
            return bad;
        }
        // 곡 중에 메인 스레드가 디스크를 건드리는 곳을 전부 적는다(tools/iolog)
        [DllImport("iolog", CallingConvention = CallingConvention.Cdecl)] private static extern int io_begin();
        [DllImport("iolog", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)] private static extern int io_end([MarshalAs(UnmanagedType.LPWStr)] string path);
        internal static string Files(string arg, string dir)
        {
            if (arg == "begin") return LoadLibraryW(@"E:\StutterFixWork\wt-v14prod\tools\iolog\iolog.dll") == IntPtr.Zero ? "DLL 없음 " + Marshal.GetLastWin32Error() : "시작, 바꾼 자리 " + io_begin();
            if (arg == "end") return "파일 접근 " + io_end(Path.Combine(dir, "iolog.tsv")) + "번 | " + LogFile.Status;
            throw new ArgumentException("iolog begin|end");
        }
        internal static string Run(string arg, string dir)
        {
            if (arg == "begin")
            {
                if (LoadLibraryW(@"E:\StutterFixWork\wt-v14prod\tools\jitlog\jitlog.dll") == IntPtr.Zero) return "DLL 없음 " + Marshal.GetLastWin32Error();
                return "시작 " + jl_begin();
            }
            if (arg == "end") { int n = jl_end(Path.Combine(dir, "jitlog.tsv")); return "함수 " + n + "개, 이름 못 만든 것 " + Specs(Path.Combine(dir, "jitspec.tsv"), n) + " | 목록 " + JitWarm.ListFound + "/" + (JitWarm.ListFound + JitWarm.ListMissing) + " 필터 " + JitWarm.FilterTypes + "종 " + JitWarm.FilterMethods + "개 | 곡 중 패치 확인 " + string.Join(",", PatchInfoCache.InPlay); }
            throw new ArgumentException("jitlog begin|end");
        }
    }
}
#endif
