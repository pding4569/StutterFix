using System;

namespace StutterFix
{
    // Kept free of Unity for the offline contract checks.
    internal static class ImageOffloadPolicy
    {
        internal static bool Due(double last, double now) => !double.IsNaN(last) && !double.IsInfinity(last)
            && !double.IsNaN(now) && !double.IsInfinity(now) && last < now - 10.0;
        internal static bool Ordered(bool scheduled, bool manual, bool onHit, bool conditional, string tag)
            => scheduled && !manual && !onHit && !conditional && string.IsNullOrWhiteSpace(tag);
        internal static bool Pressure(ulong usage, ulong budget) => budget > 0 && usage > budget;
        internal static bool Under(ulong usage, ulong budget) => budget > 0 && usage <= budget;
    }
}
