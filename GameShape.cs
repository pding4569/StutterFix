using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;

namespace StutterFix
{
    // 게임이 업데이트되어도, 어떤 기능이 기대는 게임 코드가 그대로인지 내용으로 확인한다 (2026-12-24).
    // 전에는 Assembly-CSharp 의 모듈 번호(빌드마다 바뀜)가 같을 때만 켜서, 12-23 업데이트(r150 -> r152, 재도전 메뉴·정확도·편집기 타일 끌기만 바뀜) 뒤
    // 효과 나눠 붙이기·장식 이동 미리 풀기·풀어 둔 값 남기기·타일 이동 효과 다시 쓰기가 말없이 모두 꺼졌다.
    // 직접 확인한 판이면 바로 통과. 처음 보는 판이면 관련 함수의 IL(토큰은 이름으로 풀어서)을 해시해, 확인한 판의 값과 같을 때만 통과한다.
    // 확인한 값은 tools/gameshape 가 게임 DLL 파일로 계산한다(r150 과 r152 가 같은 값).
    internal static class GameShape
    {
        private static readonly string[] Checked =
        {
            "fb63caec-cafd-4f16-b465-a2f54fd038b5",   // r150
            "162256db-7a5c-4444-8003-22fe606d4c38",   // r152 (12-23)
        };
        internal const ulong DecodeWant = 0x3DCFC2CD644AD03CUL, SplitWant = 0x4B2C84AE93C07F5DUL, MoveStartWant = 0xCA393FB5AB9754F7UL, AdvWant = 0x20438C72F556449CUL;

        internal static bool Force;   // 시험: 확인한 판이어도 내용으로 확인한다
        internal static string State = "";
        internal static Action<string> Say = s => { };

        private static bool? decode, split, moveStart, adv;
        internal static bool AdvFilter { get { return adv ?? (adv = Same("고급 필터", AdvWant, AdvHash)).Value; } }
        internal static bool Decode { get { return decode ?? (decode = Same("장식 이동 풀기", DecodeWant, DecodeHash)).Value; } }
        internal static bool Split { get { return split ?? (split = Same("효과 나눠 붙이기", SplitWant, SplitHash)).Value; } }
        internal static bool MoveStart { get { return moveStart ?? (moveStart = Same("타일 이동 시작", MoveStartWant, MoveStartHash)).Value; } }

        internal static bool Known(Module m) { return Array.IndexOf(Checked, m.ModuleVersionId.ToString()) >= 0; }

        private static bool Same(string what, ulong want, Func<Module, ulong> now)
        {
            var m = typeof(ffxPlusBase).Module;
            if (Known(m) && !Force) return true;
            var sw = Stopwatch.StartNew(); ulong got = 0; string why = "";
            try { got = now(m); } catch (Exception ex) { why = " (" + ex.GetType().Name + ": " + ex.Message + ")"; }
            bool ok = why.Length == 0 && got == want;
            string line = what + (ok ? " 같음" : " 다름 -> 끔" + why) + " " + sw.Elapsed.TotalMilliseconds.ToString("F1") + "ms";
            State += (State.Length > 0 ? ", " : "") + line;
            Say("[게임 버전] 처음 보는 게임 판(" + m.ModuleVersionId + "): " + line);
            return ok;
        }

        // ── 기능마다 기대는 코드 ──
        internal static ulong DecodeHash(Module m)
        {
            var h = new Hash(); var ev = T(m, "ADOFAI.LevelEvent"); var ut = T(m, "RDUtils"); var fx = T(m, "ffxMoveDecorationsPlus");
            h.Fields(fx); h.Fields(ev);
            h.Named(fx, "Decode");
            foreach (var n in new[] { "GetData", "get_Item", "Get", "GetFloat", "GetBool", "GetInt", "GetString", "GetColor" }) h.Named(ev, n);
            h.Named(ut, "HexToColor"); h.Named(ut, "TryHexToColor");
            return h.Value;
        }

        private static readonly string[] SplitTypes =
        {
            "ffxPlusBase", "ffxMoveFloorPlus", "ffxMoveDecorationsPlus", "ffxRecolorFloorPlus", "ffxSetFilterPlus", "ffxSetFilterAdvancedPlus", "ffxBloomPlus",
            "ffxFlashPlus", "ffxCameraPlus", "ffxShakeScreenPlus", "ffxHallOfMirrorsPlus", "ffxScreenTilePlus", "ffxScreenScrollPlus", "ffxCustomBackgroundPlus",
        };
        internal static ulong SplitHash(Module m)
        {
            var h = new Hash();
            foreach (var n in SplitTypes) h.Whole(T(m, n));
            h.Named(T(m, "scnCLS"), "MoveToFloorAtPosition"); h.Named(T(m, "scrLevelMaker"), "ResetFloor");
            var g = T(m, "scnGame");
            foreach (var n in new[] { "ApplyEvent", "ApplyEventsToFloors", "FinishCustomLevelLoading", "SetFxPlusFromComponents", "ResetScene", "PrepVfx" }) h.Named(g, n);
            // 게임 전체에서 효과를 컴포넌트로 찾는 곳의 수. 새로 찾는 곳이 생기면 나눠 붙인 자식을 못 볼 수 있다.
            var plus = T(m, "ffxPlusBase"); var bytes = Bytes(m); var count = new Dictionary<int, int>();
            for (int i = 0; i + 4 < bytes.Length; i++)
                if (bytes[i + 4] == 0x2B && (bytes[i] == 0x28 || bytes[i] == 0x6F)) { int t = bytes[i + 1] | bytes[i + 2] << 8 | bytes[i + 3] << 16; int c; count.TryGetValue(t, out c); count[t] = c + 1; }
            var found = new List<string>();
            foreach (var kv in count)
            {
                MethodBase q; try { q = m.ResolveMethod(0x2B000000 | kv.Key); } catch { continue; }   // 우연히 맞은 바이트
                if (q == null || !q.IsGenericMethod || q.Name.IndexOf("Component", StringComparison.Ordinal) < 0 && q.Name.IndexOf("Find", StringComparison.Ordinal) < 0) continue;
                var a = q.GetGenericArguments()[0];
                if (a.IsGenericParameter || a == typeof(object) || !(plus.IsAssignableFrom(a) || a.IsAssignableFrom(plus))) continue;
                found.Add(Name(q) + "=" + kv.Value);
            }
            found.Sort(string.CompareOrdinal); foreach (var f in found) h.Add(f);
            return h.Value;
        }

        // ffxMoveFloorPlus.Start 는 targetScale 이 NaN 이 아닐 때만 일을 한다. 그 값을 쓰는 곳이 생성자 한 곳(NaN)뿐이면 Start 는 아무 일도 하지 않는다.
        internal static ulong MoveStartHash(Module m)
        {
            var h = new Hash(); var t = T(m, "ffxMoveFloorPlus"); h.Named(t, "Start"); h.Named(t, ".ctor");
            var f = t.GetField("targetScale", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            int tok = f.MetadataToken, n = 0; var b = Bytes(m);
            for (int i = 0; i + 4 < b.Length; i++)
                if (b[i + 4] == 0x04 && (b[i] == 0x7D || b[i] == 0x7C) && (b[i + 1] | b[i + 2] << 8 | b[i + 3] << 16) == (tok & 0xFFFFFF)) n++;
            h.Add("쓰는 곳 " + n);
            return h.Value;
        }

        // 고급 필터 효과를 되돌려 쓰는 데 기대는 함수들(FfxAdv.cs)
        internal static ulong AdvHash(Module m)
        {
            var h = new Hash(); var t = T(m, "ffxSetFilterAdvancedPlus"); h.Fields(t);
            foreach (var n in new[] { ".ctor", "Awake", "Decode", "Setup", "SetupVariables", "StartEffect", "OnDestroy", "ResetVariables", "CleanVariables" }) h.Named(t, n);
            h.Named(T(m, "ffxPlusBase"), "AdjustDurationForHardbake"); return h.Value;
        }

        private static byte[] file;
        private static byte[] Bytes(Module m) { return file ?? (file = File.ReadAllBytes(m.FullyQualifiedName)); }
        internal static void Drop() { file = null; }
        private static Type T(Module m, string n) { var t = m.GetType(n); if (t == null) throw new InvalidOperationException(n + " 없음"); return t; }

        // ── 이름으로 풀어 쓴 IL 해시 ──
        private const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        internal sealed class Hash
        {
            internal ulong Value = 14695981039346656037UL;
            internal StringBuilder Text;   // 시험 도구용: 무엇이 달라졌는지 볼 때
            internal void Add(string s) { ulong v = Value; for (int i = 0; i < s.Length; i++) v = (v ^ s[i]) * 1099511628211UL; Value = (v ^ '\n') * 1099511628211UL; Text?.Append(s).Append('\n'); }

            internal void Fields(Type t)
            {
                var l = new List<string>(); foreach (var f in t.GetFields(All)) l.Add(Name(f) + (f.IsStatic ? " static" : ""));
                l.Sort(string.CompareOrdinal); foreach (var s in l) Add(s);
            }
            // 그 이름의 함수(오버로드 모두)와, 컴파일러가 그 안에서 만든 지역 함수·람다·코루틴
            internal void Named(Type t, string name)
            {
                var l = new List<MethodBase>(); string inner = "<" + name + ">";
                Collect(t, l, x => x.Name == name || x.Name.StartsWith(inner, StringComparison.Ordinal) || x.DeclaringType != t && x.DeclaringType.Name.StartsWith(inner, StringComparison.Ordinal));
                if (l.Count == 0) throw new InvalidOperationException(t.Name + "." + name + " 없음");
                Bodies(l);
            }
            internal void Whole(Type t) { Add(Name(t) + " : " + (t.BaseType == null ? "" : Name(t.BaseType))); Fields(t); var l = new List<MethodBase>(); Collect(t, l, x => true); Bodies(l); }

            private static void Collect(Type t, List<MethodBase> into, Func<MethodBase, bool> want)
            {
                foreach (var x in t.GetMethods(All)) if (want(x)) into.Add(x);
                foreach (var x in t.GetConstructors(All)) if (want(x)) into.Add(x);
                foreach (var n in t.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic)) Collect(n, into, want);
            }
            private void Bodies(List<MethodBase> l)
            {
                var keys = new List<KeyValuePair<string, MethodBase>>(l.Count); foreach (var x in l) keys.Add(new KeyValuePair<string, MethodBase>(Name(x), x));
                keys.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key)); foreach (var k in keys) { Add(k.Key); Body(k.Value); }
            }

            private void Body(MethodBase x)
            {
                var b = x.IsAbstract ? null : x.GetMethodBody(); if (b == null) { Add("본문 없음"); return; }
                foreach (var v in b.LocalVariables) Add(Name(v.LocalType));
                foreach (var e in b.ExceptionHandlingClauses)
                    Add(e.Flags + " " + e.TryOffset + " " + e.TryLength + " " + e.HandlerOffset + " " + e.HandlerLength + (e.Flags == ExceptionHandlingClauseOptions.Clause ? " " + Name(e.CatchType) : ""));
                var il = b.GetILAsByteArray(); var m = x.Module;
                Type[] ta = x.DeclaringType.IsGenericType ? x.DeclaringType.GetGenericArguments() : null, ma = x.IsGenericMethod ? x.GetGenericArguments() : null;
                for (int i = 0; i < il.Length;)
                {
                    int at = i; OpCode op = il[i] == 0xFE ? Two[il[i + 1]] : One[il[i]]; i += op.Size;
                    int len;
                    switch (op.OperandType)
                    {
                        case OperandType.InlineNone: len = 0; break;
                        case OperandType.ShortInlineBrTarget: case OperandType.ShortInlineI: case OperandType.ShortInlineVar: len = 1; break;
                        case OperandType.InlineVar: len = 2; break;
                        case OperandType.InlineI8: case OperandType.InlineR: len = 8; break;
                        case OperandType.InlineSwitch: len = 4 + 4 * BitConverter.ToInt32(il, i); break;
                        case OperandType.InlineString: Add(at + " " + op.Name + " " + m.ResolveString(BitConverter.ToInt32(il, i))); i += 4; continue;
                        case OperandType.InlineField: case OperandType.InlineMethod: case OperandType.InlineType: case OperandType.InlineTok:
                            Add(at + " " + op.Name + " " + Name(m.ResolveMember(BitConverter.ToInt32(il, i), ta, ma))); i += 4; continue;
                        case OperandType.InlineSig: throw new NotSupportedException("calli");
                        default: len = 4; break;
                    }
                    Add(at + " " + op.Name + (len > 0 ? " " + BitConverter.ToString(il, i, len) : "")); i += len;
                }
            }

            private static readonly OpCode[] One = new OpCode[256], Two = new OpCode[256];
            static Hash()
            {
                foreach (var f in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
                { if (f.FieldType != typeof(OpCode)) continue; var o = (OpCode)f.GetValue(null); if (o.Size == 1) One[(byte)o.Value] = o; else Two[(byte)o.Value] = o; }
            }
        }

        private static string Name(MemberInfo x)
        {
            var t = x as Type;
            if (t != null)
            {
                if (t.IsGenericParameter) return (t.DeclaringMethod != null ? "!!" : "!") + t.GenericParameterPosition;
                if (t.HasElementType) return Name(t.GetElementType()) + (t.IsArray ? "[" + t.GetArrayRank() + "]" : t.IsByRef ? "&" : "*");
                if (!t.IsGenericType) return t.FullName;
                return t.GetGenericTypeDefinition().FullName + List("<", t.GetGenericArguments(), ">");
            }
            var f = x as FieldInfo; if (f != null) return Name(f.DeclaringType) + "::" + f.Name + ":" + Name(f.FieldType);
            var m = (MethodBase)x; var p = m.GetParameters(); var pt = new Type[p.Length]; for (int i = 0; i < p.Length; i++) pt[i] = p[i].ParameterType;
            return (m.DeclaringType == null ? "" : Name(m.DeclaringType)) + "::" + m.Name + (m.IsGenericMethod ? List("<", m.GetGenericArguments(), ">") : "") + List("(", pt, ")")
                + (m is MethodInfo ? ":" + Name(((MethodInfo)m).ReturnType) : "");
        }
        private static string List(string a, Type[] l, string b) { var s = new string[l.Length]; for (int i = 0; i < l.Length; i++) s[i] = Name(l[i]); return a + string.Join(",", s) + b; }
    }
}
