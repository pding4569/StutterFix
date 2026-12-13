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
        private static readonly AccessTools.FieldRef<Patch, int> tokenRef = Field<int>("methodToken");
        private static readonly AccessTools.FieldRef<Patch, string> guidRef = Field<string>("moduleGUID");
        private static AccessTools.FieldRef<Patch, T> Field<T>(string name)
        {
            try { return AccessTools.FieldRefAccess<Patch, T>(name); } catch { return null; }
        }
        private static Dictionary<string, Module> modules;
        private static int moduleAsmCount = -1;
        private static readonly Dictionary<long, MethodInfo> memo = new Dictionary<long, MethodInfo>();
        private static readonly Dictionary<string, int> guidIds = new Dictionary<string, int>(StringComparer.Ordinal);
        internal static long Fast, Slow;

        internal static MethodInfo Method(Patch p)
        {
            if (p == null) return null;
            if (tokenRef == null || guidRef == null) { Slow++; return p.PatchMethod; }
            try
            {
                int token = tokenRef(p); string guid = guidRef(p);
                if (guid == null) { Slow++; return p.PatchMethod; }
                int gid; if (!guidIds.TryGetValue(guid, out gid)) { gid = guidIds.Count + 1; guidIds[guid] = gid; }
                long key = ((long)gid << 32) | (uint)token;
                MethodInfo m;
                if (memo.TryGetValue(key, out m)) { Fast++; return m; }
                Module mod = FindModule(guid);
                m = mod != null ? mod.ResolveMethod(token) as MethodInfo : null;
                if (m == null) { Slow++; m = p.PatchMethod; } else Fast++;
                memo[key] = m;
                return m;
            }
            catch { Slow++; return p.PatchMethod; }
        }

        private static Module FindModule(string guid)
        {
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
