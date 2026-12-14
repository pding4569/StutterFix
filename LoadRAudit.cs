#if AUTOTEST
using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace StutterFix
{
    internal static class LoadRAudit
    {
        internal static bool Check { get; private set; }
        static bool timing;
        static int checks, mismatches, setupRows, setupDiffs, dimensions, dimensionDiffs, earlyHeaders, cacheReads, cacheDiffs;

        internal static string Command(string command)
        {
            switch (command.Trim())
            {
                case "check":
                    checks = mismatches = setupRows = setupDiffs = dimensions = dimensionDiffs = earlyHeaders = cacheReads = cacheDiffs = 0;
                    Check = true; timing = false;
                    break;
                case "time": Check = false; timing = true; break;
                case "off": Check = timing = false; break;
                case "status": break;
                default: throw new ArgumentException("loadr check|time|off|status");
            }
            return $"[loadr] check={Check} time={timing} checks={checks} diffs={mismatches} " +
                $"setup={setupRows}/{setupDiffs} dimensions={dimensions}/{dimensionDiffs} early={earlyHeaders} cache={cacheReads}/{cacheDiffs} " +
                DecoBake.LoadRSetupState();
        }

        internal static long Start() => timing ? Stopwatch.GetTimestamp() : 0;
        internal static void End(string name, long start)
        {
            if (start != 0)
                Lg.I(FormattableString.Invariant($"[loadr] time {name} ms={(Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency:F3}"));
        }

        internal static void Result(string name, int count, int differences, string detail = null)
        {
            checks++;
            mismatches += differences;
            Lg.I($"[loadr] compare {name} n={count} diffs={differences} {detail}");
        }

        internal static bool Objects<T>(string name, IReadOnlyList<T> original, IReadOnlyList<T> candidate, bool ordered = true)
            where T : UnityEngine.Object
        {
            var removed = new HashSet<T>(original);
            removed.ExceptWith(candidate);
            var added = new HashSet<T>(candidate);
            added.ExceptWith(original);
            int indexDiffs = Math.Abs(original.Count - candidate.Count);
            if (ordered)
                for (int i = 0; i < Math.Min(original.Count, candidate.Count); i++)
                    if (!ReferenceEquals(original[i], candidate[i])) indexDiffs++;
            int differences = removed.Count + added.Count + indexDiffs;
            Result(name, original.Count, differences, $"candidate={candidate.Count} missing={removed.Count} extra={added.Count} order={indexDiffs}");
            return differences == 0;
        }

        internal static void Setup(bool same) { setupRows++; if (!same) setupDiffs++; }
        internal static void Dimension(bool same, bool reused) { dimensions++; if (!same) dimensionDiffs++; if (reused) earlyHeaders++; }
        internal static void Cache(bool same) { cacheReads++; if (!same) cacheDiffs++; }
    }
}
#endif
