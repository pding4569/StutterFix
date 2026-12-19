#if AUTOTEST
using System;
using System.Collections;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using HarmonyLib;

namespace StutterFix
{
    // 자동 시험 전용: Harmony 가 건 모든 연결(원래 함수 입구의 점프)이 실제로 어디로 가는지 메모리에서 읽어 본다.
    // 모드를 껐다 켤 때 한 함수의 점프가 주소 0 으로 가 게임이 꺼진 일(2026-12-19, Texture2D.Apply)을 크래시 없이 찾는 용도.
    // ReadProcessMemory 로 읽어 풀린 메모리를 가리켜도 안전하다. 아무것도 바꾸지 않는다.
    internal static class DetourCheck
    {
        [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool ReadProcessMemory(IntPtr p, IntPtr a, byte[] b, IntPtr n, out IntPtr got);
        private static bool Read(long a, byte[] b) { IntPtr got; return a != 0 && ReadProcessMemory(GetCurrentProcess(), (IntPtr)a, b, (IntPtr)b.Length, out got) && got.ToInt64() == b.Length; }
        private static object Get(object o, string name)
        {
            for (var t = o.GetType(); t != null; t = t.BaseType)
            {
                var f = t.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly); if (f != null) return f.GetValue(o);
                var p = t.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly); if (p != null && p.GetIndexParameters().Length == 0) return p.GetValue(o, null);
            }
            return null;
        }
        // 돌려주는 값: 잘못된 연결 수 (-1 은 검사 자체를 못 함)
        internal static int Run(string label)
        {
            var fld = typeof(Harmony).Assembly.GetType("HarmonyLib.PatchTools")?.GetField("detours", BindingFlags.Static | BindingFlags.NonPublic);
            var all = fld?.GetValue(null) as IDictionary;
            if (all == null) { Lg.I("[detourcheck] " + label + ": 연결 목록을 못 찾음"); return -1; }
            int n = 0, zero = 0, other = 0, notJump = 0, noNative = 0, unread = 0, rel = 0, cell = 0, abs = 0; var sb = new StringBuilder();
            lock (all)
                foreach (DictionaryEntry e in all)
                {
                    n++;
                    var m = (MethodBase)e.Key; var box = e.Value != null ? Get(e.Value, "DetourBox") : null; var det = box != null ? Get(box, "Detour") : null;
                    if (det == null) { noNative++; Add(sb, m, "연결 없음"); continue; }
                    long src = ((IntPtr)Get(det, "Source")).ToInt64(), dst = ((IntPtr)Get(det, "Destination")).ToInt64(), to; var b = new byte[14];
                    if (!Read(src, b)) { unread++; Add(sb, m, "입구를 못 읽음 " + src.ToString("x")); continue; }
                    if (b[0] == 0xE9) { to = src + 5 + BitConverter.ToInt32(b, 1); rel++; }
                    else if (b[0] == 0xFF && b[1] == 0x25)
                    {
                        long at = src + 6 + BitConverter.ToInt32(b, 2); var q = new byte[8];
                        if (!Read(at, q)) { unread++; Add(sb, m, "주소 칸을 못 읽음 " + at.ToString("x")); continue; }
                        to = BitConverter.ToInt64(q, 0); if (at == src + 6) abs++; else cell++;
                    }
                    else { notJump++; Add(sb, m, "점프가 아님 " + BitConverter.ToString(b, 0, 8)); continue; }
                    if (to == 0) { zero++; Add(sb, m, "주소 0 (원래 " + dst.ToString("x") + ", 입구 " + src.ToString("x") + ")"); }
                    else if (to != dst) { other++; Add(sb, m, "다른 곳 " + to.ToString("x") + " (원래 " + dst.ToString("x") + ")"); }
                }
            int bad = zero + other + notJump + noNative + unread;
            Lg.I("[detourcheck] " + label + ": 연결 " + n + "개, 잘못 " + bad + " (주소 0 " + zero + ", 다른 곳 " + other + ", 점프 아님 " + notJump + ", 없음 " + noNative + ", 못 읽음 " + unread
                + ") 방식 가까운 " + rel + " 칸 " + cell + " 직접 " + abs + " | Harmony 보호: " + HarmonyPageGuard.State() + (bad > 0 ? " | " + sb : ""));
            return bad;
        }
        // 함수의 JIT 기계어를 파일로 (크래시 주소가 어느 호출인지 가릴 때). "형식.메서드 바이트수"
        internal static string Dump(string arg, string dir)
        {
            var p = arg.Trim().Split(' '); int dot = p[0].LastIndexOf('.'); int len = p.Length > 1 ? int.Parse(p[1]) : 4096;
            var type = AccessTools.TypeByName(p[0].Substring(0, dot)); var sb = new StringBuilder();
            foreach (var m in type.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                if (m.Name != p[0].Substring(dot + 1)) continue;
                long at = m.MethodHandle.GetFunctionPointer().ToInt64(); var b = new byte[len]; int n = len; while (n > 0 && !Read(at, b)) { n /= 2; b = new byte[n]; }
                string file = System.IO.Path.Combine(dir, "jit-" + m.Name + "-" + m.GetParameters().Length + "-" + at.ToString("x") + ".bin");
                System.IO.File.WriteAllBytes(file, b); sb.Append(m.Name).Append(" @").Append(at.ToString("x")).Append(' ').Append(n).Append("B; ");
            }
            return sb.Length > 0 ? sb.ToString() : "함수 없음";
        }
        // 모드 안의 모든 정적 bool 과, 있고 없고(null)가 뜻이 있는 참조(Harmony·델리게이트·저장소)를 찍어 둔다
        internal static System.Collections.Generic.Dictionary<string, string> Flags()
        {
            var r = new System.Collections.Generic.Dictionary<string, string>();
            foreach (var t in typeof(Main).Assembly.GetTypes())
            {
                if (t.Name[0] == '<' || t.ContainsGenericParameters || t == typeof(AutoTest) || t.DeclaringType == typeof(AutoTest)) continue;
                foreach (var f in t.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (f.IsLiteral || f.Name.Contains("<>")) continue;
                    var y = f.FieldType; bool num = y == typeof(int) || y == typeof(float) || y.IsEnum;
                    if (y != typeof(bool) && y != typeof(Harmony) && !typeof(Delegate).IsAssignableFrom(y) && f.Name != "Store" && !(num && char.IsUpper(f.Name[0]))) continue;
                    object v; try { v = f.GetValue(null); } catch { continue; }
                    r[t.Name + "." + f.Name] = y == typeof(bool) || num ? Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture) : v == null ? "없음" : "있음";
                }
            }
            return r;
        }
        internal static string FlagDiff(System.Collections.Generic.Dictionary<string, string> a, System.Collections.Generic.Dictionary<string, string> b)
        {
            var l = new System.Collections.Generic.List<string>();
            foreach (var k in a) { string v; if (b.TryGetValue(k.Key, out v) && v != k.Value) l.Add(k.Key + "=" + k.Value + ">" + v); }
            l.Sort(StringComparer.Ordinal); return l.Count + "개 " + string.Join(" ", l.ToArray());
        }
        private static int added;
        private static void Add(StringBuilder sb, MethodBase m, string why)
        {
            if (sb.Length == 0) added = 0;
            if (++added > 12) return;
            sb.Append(m.DeclaringType != null ? m.DeclaringType.Name : "?").Append('.').Append(m.Name).Append(": ").Append(why).Append("; ");
        }
    }
}
#endif
