using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    // 재생 준비·나가기에서 타일·효과마다 되풀이되는 작은 일들 (2026-12-20)
    //   포털 찾기: scrFloor.UpdateIconSprite 가 타일마다 두 번, Reset 이 한 번 자식을 훑는다(Lost 타일 1만 5천 개, 재생+나가기에 약 85ms).
    //     포털 파티클은 SpawnPortalParticles 만 타일에 붙인다. 한 번 실제로 찾아 없던 타일은 그때까지 없다고 본다.
    //   색 글자: RDUtils.TryHexToColor 가 글자를 자르고 byte.TryParse 를 세네 번 한다. 16진수 글자만 있으면 바로 계산(할당 없음), 아니면 원래 코드.
    //   고급 필터 준비: 속성 이름마다 문화권 비교 StartsWith("filter_"), 효과마다 Type.GetFields.
    internal static class TilePrep
    {
        internal static bool Enabled = true;
        internal static long PortalSkips, HexFast, Wrong;
        private static readonly HashSet<scrFloor> noPortal = new HashSet<scrFloor>(FfxReuse.RefEq<scrFloor>.I);
        private static readonly scrPortalParticles[] noParticles = new scrPortalParticles[0]; private static readonly Transform[] noTransforms = new Transform[0];
        private static readonly Dictionary<Type, FieldInfo[]> fields = new Dictionary<Type, FieldInfo[]>();
        private static MethodInfo kids, kidsT; private static int changed;

        internal static void Install(Harmony h)
        {
            changed = 0; noPortal.Clear();
            var find = typeof(Component).GetMethod("GetComponentsInChildren", Type.EmptyTypes);
            kids = find.MakeGenericMethod(typeof(scrPortalParticles)); kidsT = find.MakeGenericMethod(typeof(Transform));
            var spawn = AccessTools.Method(typeof(scrFloor), "SpawnPortalParticles");
            if (spawn != null)
            {
                h.Hook(spawn, prefix: new HarmonyMethod(typeof(TilePrep), nameof(Spawned)) { priority = Priority.First });
                h.Hook(AccessTools.Method(typeof(scrFloor), "UpdateIconSprite"), transpiler: new HarmonyMethod(typeof(TilePrep), nameof(Il)));
                h.Hook(AccessTools.Method(typeof(scrFloor), "Reset"), transpiler: new HarmonyMethod(typeof(TilePrep), nameof(Il)));
            }
            h.Hook(AccessTools.Method(typeof(RDUtils), nameof(RDUtils.TryHexToColor)), prefix: new HarmonyMethod(typeof(TilePrep), nameof(HexPrefix)));
            h.Hook(AccessTools.Method(typeof(ffxSetFilterAdvancedPlus), "Decode"), transpiler: new HarmonyMethod(typeof(TilePrep), nameof(Il)));
            h.Hook(AccessTools.Method(typeof(ffxSetFilterAdvancedPlus), "Setup"), transpiler: new HarmonyMethod(typeof(TilePrep), nameof(Il)));
            Lg.I("[재생 준비] 타일·필터 되풀이 줄이기: 바꾼 호출 " + changed + "곳");
        }

        public static IEnumerable<CodeInstruction> Il(IEnumerable<CodeInstruction> il)
        {
            var starts = AccessTools.Method(typeof(string), "StartsWith", new[] { typeof(string) });
            var getFields = AccessTools.Method(typeof(Type), "GetFields", new[] { typeof(BindingFlags) });
            foreach (var c in il)
            {
                if (c.opcode == OpCodes.Call || c.opcode == OpCodes.Callvirt)
                {
                    string to = Equals(c.operand, kids) ? nameof(Portals) : Equals(c.operand, kidsT) ? nameof(Children) : Equals(c.operand, starts) ? nameof(Starts) : Equals(c.operand, getFields) ? nameof(Fields) : null;
                    if (to != null) { c.opcode = OpCodes.Call; c.operand = AccessTools.Method(typeof(TilePrep), to); changed++; }
                }
                yield return c;
            }
        }

        // ── 포털 ──
        internal static void Forget() { noPortal.Clear(); }
        internal static bool NoPortal(scrFloor f) { return Enabled && noPortal.Contains(f); }
        public static void Spawned(scrFloor __instance) { noPortal.Remove(__instance); }
        public static scrPortalParticles[] Portals(Component floor)
        {
            var f = floor as scrFloor;
            if (Enabled && noPortal.Contains(f)) { PortalSkips++; if (Edition.Dev && (PortalSkips & 63) == 0) Check(f); return noParticles; }
            var r = floor.GetComponentsInChildren<scrPortalParticles>();
            if (r.Length == 0 && (object)f != null) noPortal.Add(f);
            return r;
        }
        // Reset: 이름이 포털 프리팹과 같은 자식을 지우는 반복. 포털이 없는 타일이면 지울 것이 없다
        public static Transform[] Children(Component floor)
        {
            var f = floor as scrFloor;
            if (Enabled && noPortal.Contains(f)) { PortalSkips++; if (Edition.Dev && (PortalSkips & 63) == 0) Check(f); return noTransforms; }
            return floor.GetComponentsInChildren<Transform>();
        }
        private static void Check(scrFloor f)
        {
            bool bad = f.GetComponentsInChildren<scrPortalParticles>().Length != 0;
            if (!bad) foreach (var t in f.GetComponentsInChildren<Transform>()) if (t.name == ADOBase.gc.animatedPortalPrefab.name) bad = true;
            if (bad) { Wrong++; Enabled = false; Lg.I("[재생 준비] 포털이 있는 타일을 없다고 봄 - 이 실행에서 끔"); }
        }

        // ── 색 글자 ──
        private static int Hex(char c) { return c >= '0' && c <= '9' ? c - '0' : c >= 'a' && c <= 'f' ? c - 'a' + 10 : c >= 'A' && c <= 'F' ? c - 'A' + 10 : -1; }
        public static bool HexPrefix(string hex, ref Color color, ref bool __result)
        {
            if (!Enabled || hex == null || hex.Length < 6) return true;
            int a = Hex(hex[0]), b = Hex(hex[1]), c = Hex(hex[2]), d = Hex(hex[3]), e = Hex(hex[4]), f = Hex(hex[5]), g = 15, i = 15;
            if (hex.Length >= 8) { g = Hex(hex[6]); i = Hex(hex[7]); }
            if ((a | b | c | d | e | f | g | i) < 0) return true;
            color = new Color32((byte)(a << 4 | b), (byte)(c << 4 | d), (byte)(e << 4 | f), (byte)(g << 4 | i));
            __result = true; return false;
        }

        // ── 고급 필터 ──
        // 영문·숫자·밑줄만 있는 이름은 문화권 비교와 글자 그대로의 비교가 같다. 그 밖의 글자가 있으면 원래 함수
        public static bool Starts(string s, string head)
        {
            if (!Enabled) return s.StartsWith(head);
            for (int i = 0; i < s.Length; i++) { char c = s[i]; if (!(c >= 'a' && c <= 'z' || c >= 'A' && c <= 'Z' || c == '_' || c >= '0' && c <= '9')) return s.StartsWith(head); }
            return s.StartsWith(head, StringComparison.Ordinal);
        }
        // 효과는 이 배열을 읽기만 한다
        public static FieldInfo[] Fields(Type t, BindingFlags flags)
        {
            if (!Enabled || flags != (BindingFlags.Instance | BindingFlags.Public)) return t.GetFields(flags);
            FieldInfo[] r;
            if (!fields.TryGetValue(t, out r)) fields[t] = r = t.GetFields(flags);
            return r;
        }

#if AUTOTEST
        // (시험) 빠른 길과 원래 길의 답을 글자 종류를 섞어 비교
        internal static string SelfTest()
        {
            var rnd = new System.Random(7); const string cs = "0123456789abcdefABCDEF0123456789abcdefABCDEF gG#-+\t"; int n = 0, bad = 0; var on = Enabled;
            for (int k = 0; k < 200000; k++)
            {
                int len = rnd.Next(0, 11); var ch = new char[len]; int lim = k % 3 == 0 ? cs.Length : 44; for (int i = 0; i < len; i++) ch[i] = cs[rnd.Next(lim)];
                var s = new string(ch); Color a, b; Enabled = true; bool ra = RDUtils.TryHexToColor(s, out a); Enabled = false; bool rb = RDUtils.TryHexToColor(s, out b);
                n++; if (ra != rb || !a.r.Equals(b.r) || !a.g.Equals(b.g) || !a.b.Equals(b.b) || !a.a.Equals(b.a)) bad++;
            }
            int m = 0;
            foreach (var t in Assembly.Load("Assembly-CSharp-firstpass").GetTypes())
                foreach (var f in t.GetFields()) foreach (var s in new[] { "filter_" + f.Name, f.Name, "Filter_" + f.Name, "-filter_" + f.Name }) { m++; Enabled = true; bool x = Starts(s, "filter_"); Enabled = false; if (x != Starts(s, "filter_")) bad++; }
            Enabled = on;
            return "색 글자 " + n + "개, 속성 이름 " + m + "개 중 다름 " + bad + " | 포털 건너뜀 " + PortalSkips;
        }
#endif
    }
}
