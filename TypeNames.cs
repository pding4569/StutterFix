using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

namespace StutterFix
{
    // AccessTools.TypeByName 과 같은 순서로 찾되, 못 찾을 때의 전체 훑기를 하지 않는다.
    // 원래 함수는 정확한 이름이 없으면 모든 어셈블리의 모든 형식에서 FullName 을, 그다음 Name 을 하나씩 비교한다(한 번 0.4초).
    // 없는 형식이나 이름공간을 뺀 이름을 묻는 곳이 여럿이라 모드 켜기 11초 중 4.2초가 이것이었다(2026-12-24).
    internal static class TypeNames
    {
        private static Dictionary<string, Type> shortNames;
        private static int assemblies = -1;
#if AUTOTEST
        internal static readonly List<string> Scanned = new List<string>();
#endif

        internal static Type Find(string name)
        {
            if (string.IsNullOrEmpty(name) || name.IndexOfAny(new[] { '[', ',', '\\', '&', '*' }) >= 0) return AccessTools.TypeByName(name);
            // 원래 함수의 Type.GetType 은 Harmony 와 mscorlib 에서 찾는다
            var t = typeof(Harmony).Assembly.GetType(name, false) ?? typeof(object).Assembly.GetType(name, false); if (t != null) return t;
            var all = AppDomain.CurrentDomain.GetAssemblies();
            foreach (var a in all) { t = a.GetType(name, false); if (t != null && Counts(a)) return t; }
            // 여기까지 없으면 이름공간을 뺀 이름으로 찾는다. 점이 든 이름은 그럴 수 없다
            if (name.IndexOf('.') >= 0) return null;
#if AUTOTEST
            Scanned.Add(name);
#endif
            if (shortNames == null || assemblies != all.Length)
            {
                var map = new Dictionary<string, Type>(32768, StringComparer.Ordinal);
                foreach (var a in all) if (Counts(a)) foreach (var type in AccessTools.GetTypesFromAssembly(a)) { string n = type.Name; if (!map.ContainsKey(n)) map[n] = type; }
                shortNames = map; assemblies = all.Length;
            }
            return shortNames.TryGetValue(name, out t) ? t : null;
        }

        private static bool Counts(Assembly a) => !a.FullName.StartsWith("Microsoft.VisualStudio");

        internal static void Forget() { shortNames = null; assemblies = -1; }
    }
}
