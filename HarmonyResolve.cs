using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

namespace StutterFix
{
    // Harmony 의 Patch.PatchMethod 는 Harmony.GetPatchInfo 가 저장된 정보를 풀 때마다 새로 만든 Patch 에서
    // "모든 어셈블리의 FullName 확인 -> 모든 모듈 -> ModuleVersionId 문자열 비교" 로 모듈을 찾는다(캐시 없음).
    // 12-14 Arche 맵 열기 표본: JitWarm.PlayPostfix 1.58초 중 get_PatchMethod 1.15초(RuntimeAssembly.get_fullname·Linq First).
    // 같은 두 값(methodToken, moduleGUID)으로 한 번 만든 모듈 표에서 찾고 결과를 기억한다. 못 찾으면 원래 getter.
    internal static class HarmonyResolve
    {
        private const BindingFlags PatchFields = BindingFlags.NonPublic | BindingFlags.Instance;
        private static readonly FieldInfo tokenField = typeof(Patch).GetField("methodToken", PatchFields);
        private static readonly FieldInfo guidField = typeof(Patch).GetField("moduleGUID", PatchFields);
        private static readonly FieldInfo cachedField = typeof(Patch).GetField("patchMethod", PatchFields);
        private static Dictionary<string, Module> modules;
        private static int moduleAsmCount = -1;
        private static readonly Dictionary<long, MethodInfo> memo = new Dictionary<long, MethodInfo>();
        private static readonly Dictionary<string, int> guidIds = new Dictionary<string, int>(StringComparer.Ordinal);
        internal static long Fast, Slow;

        internal static void Reset()
        {
            modules = null;
            moduleAsmCount = -1;
            memo.Clear();
            guidIds.Clear();
            Fast = Slow = 0;
        }

        // 모듈 표에서만 찾는다. 모르면 null (원래 getter 를 부르지 않는다)
        internal static MethodInfo Known(Patch p)
        {
            try
            {
                if (tokenField?.GetValue(p) is int token && guidField?.GetValue(p) is string guid)
                {
                    if (!guidIds.TryGetValue(guid, out int gid)) { gid = guidIds.Count + 1; guidIds[guid] = gid; }
                    long key = ((long)gid << 32) | (uint)token;
                    if (!memo.TryGetValue(key, out var method)) { method = FindModule(guid)?.ResolveMethod(token) as MethodInfo; if (method != null) memo[key] = method; }
                    return method;
                }
            }
            catch { }
            return null;
        }

        internal static MethodInfo Method(Patch p)
        {
            if (p == null) return null;
            try
            {
                if (cachedField?.GetValue(p) is MethodInfo cached) { Fast++; return cached; }
                if (tokenField?.GetValue(p) is int token && guidField?.GetValue(p) is string guid)
                {
                    if (!guidIds.TryGetValue(guid, out int gid)) { gid = guidIds.Count + 1; guidIds[guid] = gid; }
                    long key = ((long)gid << 32) | (uint)token;
                    if (!memo.TryGetValue(key, out var method))
                    {
                        method = FindModule(guid)?.ResolveMethod(token) as MethodInfo;
                        if (method != null) memo[key] = method;
                    }
                    if (method != null) { Fast++; return method; }
                }
            }
            catch { }
            Slow++;
            return p.PatchMethod;
        }

        private static Module FindModule(string guid)
        {
            if (modules != null && modules.TryGetValue(guid, out var known)) return known;
            var asms = AppDomain.CurrentDomain.GetAssemblies();
            if (modules == null || asms.Length != moduleAsmCount)
            {
                modules = new Dictionary<string, Module>(StringComparer.Ordinal); moduleAsmCount = asms.Length;
                foreach (var a in asms)
                {
                    try
                    {
                        if (a.FullName.StartsWith("Microsoft.VisualStudio")) continue;   // 원래 getter 와 같은 제외
                        foreach (var md in a.GetLoadedModules()) { string g = md.ModuleVersionId.ToString(); if (!modules.ContainsKey(g)) modules[g] = md; }
                    }
                    catch { }
                }
            }
            Module r; return modules.TryGetValue(guid, out r) ? r : null;
        }
    }
}
