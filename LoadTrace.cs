#if AUTOTEST
using System;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace StutterFix
{
    // 시험: 맵을 여는 동안 메인 스레드가 지나간 자리와 그때의 힙(곡 밖이라 GC 가 멈춰 있어 힙 = 지나온 할당량). 멈춘 판의 힙 크기로 멈춘 자리를 찾는다.
    internal static class LoadTrace
    {
        private struct Row { internal string Tag; internal int A; internal long Heap, T; }
        private static readonly Row[] rows = new Row[262144]; private static int n; internal static bool On; private static volatile string last = ""; private static volatile int lastA; private static long lastT;
        internal static void At(string tag, int a = 0)
        {
            last = tag; lastA = a; lastT = Stopwatch.GetTimestamp();
            if (On && n < rows.Length) rows[n++] = new Row { Tag = tag, A = a, Heap = GC.GetTotalMemory(false), T = lastT };
        }
        internal static string Last() { return last.Length == 0 ? "" : "| 마지막 자리 " + last + " " + lastA + " " + ((Stopwatch.GetTimestamp() - lastT) / (double)Stopwatch.Frequency).ToString("F1") + "초 전"; }
        internal static void Start() { n = 0; On = true; }
        internal static string Dump(string path)
        {
            On = false; if (n == 0) return "기록 없음"; var sb = new StringBuilder(); long t0 = rows[0].T;
            for (int i = 0; i < n; i++) sb.Append(rows[i].Tag).Append(' ').Append(rows[i].A).Append(' ').Append((rows[i].Heap / 1048576.0).ToString("F2")).Append(' ').Append(((rows[i].T - t0) * 1000.0 / Stopwatch.Frequency).ToString("F2")).Append('\n');
            File.WriteAllText(path, sb.ToString()); return n + "줄";
        }
    }
}
#else
namespace StutterFix { internal static class LoadTrace { internal static string Last() { return ""; } } }
#endif
