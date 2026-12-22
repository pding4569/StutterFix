using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using ADOFAI;

namespace StutterFix
{
    // 맵 파일 읽기의 "이벤트로 바꾸기"(LevelData.Decode -> 이벤트마다 LevelEvent.Decode)를 빠르게.
    //
    // Arche: 이벤트 137,460개에 3.9초. 속성마다 열거형 값을 만들며 Enum.ToObject(Type, int) 를 173만 번, Enum.Parse(Type, string) 을
    // 43만 번 불렀다(개발자용 측정). 둘 다 같은 입력이면 늘 같은 값을 돌려주는 함수인데, 유니티 Mono 에서는 한 번에 리플렉션을 거쳐 느리다.
    // LevelEvent.Decode 안의 이 두 호출만 캐시를 거치게 바꾼다(트랜스파일러). 캐시에 없으면 원래 함수를 불러 그 결과를 담고,
    // 예외(없는 이름 등)는 담지 않고 그대로 던진다. 돌려주는 값은 원래와 같은 열거형 값(상자에 담긴 같은 값)이다.
    internal static class DecodeFix
    {
        internal static bool Enabled = true;
        internal static Action Progress;   // 이벤트를 읽는 동안 가끔 부른다(윈도우 멈춘 창 판정 막기, WindowGhost)
        internal static long Hits, Misses;
        private static readonly object sync = new object();
        private static readonly Dictionary<Type, Dictionary<int, object>> byInt = new Dictionary<Type, Dictionary<int, object>>();
        private static readonly Dictionary<Type, Dictionary<string, object>> byName = new Dictionary<Type, Dictionary<string, object>>();
        private static int replaced;

        internal static void Install(Harmony h)
        {
            try
            {
                var ev = AccessTools.TypeByName("ADOFAI.LevelEvent") ?? AccessTools.TypeByName("LevelEvent");
                if (ev == null) { Lg.I("[맵 파일 읽기] 이벤트 바꾸기: 게임 코드 모양이 달라 끔"); return; }
                replaced = 0;
                var pe = ParseEnumEventType();
                EventTypeCacheOk = EventTypeCache && pe != null && !Foreign(pe, h.Id);
                string fixNote = "";
                var fix = AccessTools.Method(typeof(LevelEvent), "FixDefaultValues");
                if (EventTypeCache && fix != null && !Foreign(fix, h.Id) && FixSkipShapeOk(fix))
                    h.Patch(fix, prefix: new HarmonyMethod(typeof(DecodeFix), nameof(FixDefaultValuesPrefix)) { priority = Priority.First });
                else fixNote = ", 기본값 고치기 건너뛰기 안 함";
                if (!EventTypeCacheOk) fixNote += ", 종류 기억 안 함(ParseEnum 패치: " + ForeignOwners(pe) + ")";
                foreach (var m in ev.GetMethods(AccessTools.all))
                    if (m.Name == "Decode" && m.DeclaringType == ev && !m.IsAbstract)
                        h.Patch(m, transpiler: new HarmonyMethod(typeof(DecodeFix), nameof(Transpiler)));
                // 이벤트로 바꾸기 시간 (맵 파일 읽기 로그에 함께 적는다)
                var ld = AccessTools.TypeByName("ADOFAI.LevelData");
                if (ld != null)
                    foreach (var m in ld.GetMethods(AccessTools.all))
                        if (m.Name == "Decode" && m.GetParameters().Length == 2 && m.GetParameters()[0].ParameterType == typeof(Dictionary<string, object>))
                            h.Patch(m, prefix: new HarmonyMethod(typeof(DecodeFix), nameof(TimePrefix)), finalizer: new HarmonyMethod(typeof(DecodeFix), nameof(TimeFinalizer)));
                if (replaced == 0) { Lg.I("[맵 파일 읽기] 이벤트 바꾸기: 바꿀 호출이 없어 효과 없음"); return; }
                Lg.I("[맵 파일 읽기] 이벤트로 바꾸기의 열거형 변환 캐시 설치 (바꾼 곳 " + replaced + ", 할당 줄이기 " + liteReplaced + ", 종류 기억 " + typeReplaced + fixNote + ")");
            }
            catch (Exception ex) { Lg.I("[맵 파일 읽기] 이벤트 바꾸기 설치 실패: " + ex.Message); }
        }

        internal static double LastDecodeMs;
        private static long decodeT0;
        public static void TimePrefix() { decodeT0 = System.Diagnostics.Stopwatch.GetTimestamp(); }
        public static Exception TimeFinalizer(Exception __exception)
        {
            LastDecodeMs = (System.Diagnostics.Stopwatch.GetTimestamp() - decodeT0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            return __exception;
        }

        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> ins)
        {
            var toObj = AccessTools.Method(typeof(Enum), "ToObject", new[] { typeof(Type), typeof(int) });
            var parse = AccessTools.Method(typeof(Enum), "Parse", new[] { typeof(Type), typeof(string) });
            var myToObj = AccessTools.Method(typeof(DecodeFix), nameof(ToObject));
            var myParse = AccessTools.Method(typeof(DecodeFix), nameof(Parse));
            var list = new List<CodeInstruction>(ins);
            var toSingle = AccessTools.Method(typeof(Convert), "ToSingle", new[] { typeof(object) });
            var toInt = AccessTools.Method(typeof(Convert), "ToInt32", new[] { typeof(object) });
            var dataCtor = AccessTools.Constructor(typeof(Dictionary<string, object>), Type.EmptyTypes);
            var disCtor = AccessTools.Constructor(typeof(Dictionary<string, bool>), Type.EmptyTypes);
            var parseType = EventTypeCacheOk ? ParseEnumEventType() : null;
            for (int i = 0; i < list.Count; i++)
            {
                var c = list[i];
                if (parseType != null && c.opcode == OpCodes.Call && ReferenceEquals(c.operand, parseType))
                { c.operand = AccessTools.Method(typeof(DecodeFix), nameof(ParseEventType)); typeReplaced++; continue; }
                if (c.opcode == OpCodes.Call && toObj != null && ReferenceEquals(c.operand, toObj)) { c.operand = myToObj; replaced++; }
                else if (c.opcode == OpCodes.Call && parse != null && ReferenceEquals(c.operand, parse)) { c.operand = myParse; replaced++; }
                else if (AllocLite && c.opcode == OpCodes.Call && i + 1 < list.Count && list[i + 1].opcode == OpCodes.Box
                    && (ReferenceEquals(c.operand, toSingle) && Equals(list[i + 1].operand, typeof(float)) || ReferenceEquals(c.operand, toInt) && Equals(list[i + 1].operand, typeof(int))))
                {
                    // Convert.ToSingle(object) 뒤 상자에 담기 -> 이미 같은 형식의 상자면 그 상자를 그대로(값 같음, 상자는 바뀌지 않음)
                    c.operand = ReferenceEquals(c.operand, toSingle) ? AccessTools.Method(typeof(DecodeFix), nameof(FloatBox)) : AccessTools.Method(typeof(DecodeFix), nameof(IntBox));
                    list[i + 1].opcode = OpCodes.Nop; list[i + 1].operand = null; liteReplaced++;
                }
                else if (AllocLite && c.opcode == OpCodes.Newobj && (ReferenceEquals(c.operand, dataCtor) || ReferenceEquals(c.operand, disCtor))
                    && i + 1 < list.Count && list[i + 1].opcode == OpCodes.Stfld && i > 0 && list[i - 1].opcode == OpCodes.Ldarg_0)
                {
                    // this.data / this.disabled = new Dictionary() -> 속성 수만큼 미리 잡은 사전(넣는 순서·열거 순서 같음, 늘리기 할당만 없음)
                    bool isData = ReferenceEquals(c.operand, dataCtor);
                    var load = new CodeInstruction(OpCodes.Ldarg_0); c.MoveLabelsTo(load); c.MoveBlocksTo(load);
                    list.Insert(i, load); i++;
                    c.opcode = OpCodes.Call; c.operand = AccessTools.Method(typeof(DecodeFix), isData ? nameof(NewData) : nameof(NewDisabled)); liteReplaced++;
                }
            }
            return list;
        }
        internal static bool AllocLite = true;

        // ── 이벤트 종류 글자 -> 열거형 (RDUtils.ParseEnum<LevelEventType>) 기억하기 ──
        // Enum.TryParse(ignoreCase) 는 같은 글자면 늘 같은 값. 이벤트 13~17만 개에서 한 개당 1.4us(이벤트 만들기의 13.5%, evbench 프로파일).
        // 처음 성공한 글자만 기억하고, 처음 보는 글자·실패는 원래 함수를 그대로 부른다(경고 로그 포함). 다른 모드가 ParseEnum 을 고치면 쓰지 않는다.
        internal static bool EventTypeCache = true;
        internal static int typeReplaced, fixSkipped;
        private static bool EventTypeCacheOk;
        private static volatile Dictionary<string, LevelEventType> evTypes = new Dictionary<string, LevelEventType>(StringComparer.Ordinal);
        private static System.Reflection.MethodInfo ParseEnumEventType()
        {
            var def = AccessTools.FirstMethod(typeof(RDUtils), m => m.Name == "ParseEnum" && m.IsGenericMethodDefinition && m.GetParameters().Length == 2);
            return def?.MakeGenericMethod(typeof(LevelEventType));
        }
        public static LevelEventType ParseEventType(string s, LevelEventType defaultValue)
        {
            LevelEventType t;
            if (s != null && evTypes.TryGetValue(s, out t)) return t;
            var r = RDUtils.ParseEnum(s, defaultValue);
            if (s != null && Enum.TryParse(s, true, out t) && t.Equals(r))
                lock (sync) { var n = new Dictionary<string, LevelEventType>(evTypes, StringComparer.Ordinal); n[s] = t; evTypes = n; }
            return r;
        }

        // ── FixDefaultValues 건너뛰기 ──
        // 원래 함수는 속성 이름 목록을 복사해 돌며, eventType 이 아래 다섯 종류일 때만 dict 를 고친다(나머지는 아무것도 안 함).
        // 다른 종류는 부르지 않아도 결과가 같다(이벤트 만들기의 11%). IL 에서 eventType 과 비교하는 상수가 이 다섯 밖이면(게임 업데이트) 쓰지 않는다.
        private static readonly HashSet<int> fixTypes = new HashSet<int> { (int)LevelEventType.AddDecoration, (int)LevelEventType.AddText,
            (int)LevelEventType.CustomBackground, (int)LevelEventType.BackgroundSettings, (int)LevelEventType.ScalePlanets };
        private static bool FixSkipShapeOk(System.Reflection.MethodBase m)
        {
            var evField = AccessTools.Field(typeof(LevelEvent), "eventType");
            var code = new List<KeyValuePair<OpCode, object>>(PatchProcessor.ReadMethodBody(m));
            int seen = 0;
            for (int i = 0; i + 1 < code.Count; i++)
            {
                if (!(code[i].Key == OpCodes.Ldfld && Equals(code[i].Value, evField))) continue;
                var op = code[i + 1].Key; var val = code[i + 1].Value;
                int? v = null;
                if (op == OpCodes.Ldc_I4 || op == OpCodes.Ldc_I4_S) v = Convert.ToInt32(val);
                else if (op == OpCodes.Ldc_I4_0) v = 0; else if (op == OpCodes.Ldc_I4_1) v = 1; else if (op == OpCodes.Ldc_I4_2) v = 2;
                else if (op == OpCodes.Ldc_I4_3) v = 3; else if (op == OpCodes.Ldc_I4_4) v = 4; else if (op == OpCodes.Ldc_I4_5) v = 5;
                else if (op == OpCodes.Ldc_I4_6) v = 6; else if (op == OpCodes.Ldc_I4_7) v = 7; else if (op == OpCodes.Ldc_I4_8) v = 8;
                if (v == null || !fixTypes.Contains(v.Value)) return false;
                seen++;
            }
            return seen > 0;
        }
        public static bool FixDefaultValuesPrefix(LevelEvent __instance)
        {
            if (fixTypes.Contains((int)__instance.eventType)) return true;
            fixSkipped++;
            return false;
        }
        private static bool Foreign(System.Reflection.MethodBase m, string own)
        {
            var info = Harmony.GetPatchInfo(m);
            if (info == null) return false;
            foreach (var p in info.Prefixes) if (p.owner != own && (StutterFix.Foreign.Ours(p.owner) || StutterFix.Foreign.Yield("이벤트 해석", m, p.owner))) return true;
            foreach (var p in info.Postfixes) if (p.owner != own && (StutterFix.Foreign.Ours(p.owner) || StutterFix.Foreign.Yield("이벤트 해석", m, p.owner))) return true;
            foreach (var p in info.Transpilers) if (p.owner != own && (StutterFix.Foreign.Ours(p.owner) || StutterFix.Foreign.Yield("이벤트 해석", m, p.owner))) return true;
            foreach (var p in info.Finalizers) if (p.owner != own && (StutterFix.Foreign.Ours(p.owner) || StutterFix.Foreign.Yield("이벤트 해석", m, p.owner))) return true;
            return false;
        }
        internal static string ForeignOwners(System.Reflection.MethodBase m)
        {
            var info = m == null ? null : Harmony.GetPatchInfo(m);
            return info == null ? "" : string.Join(",", info.Owners);
        }
        internal static int liteReplaced;
        public static object FloatBox(object o) => o is float ? o : (object)Convert.ToSingle(o);
        public static object IntBox(object o) => o is int ? o : (object)Convert.ToInt32(o);
        private static int Capacity(LevelEvent ev) { var p = ev?.info?.propertiesInfo; return p == null ? 0 : p.Count; }
        public static Dictionary<string, object> NewData(LevelEvent ev) => new Dictionary<string, object>(Capacity(ev));
        public static Dictionary<string, bool> NewDisabled(LevelEvent ev) => new Dictionary<string, bool>(Capacity(ev));

        // 작업 스레드(ParallelDecode)는 스레드마다 따로 둔 캐시를 먼저 본다(잠금 하나를 여러 스레드가 다투지 않게)
        [ThreadStatic] private static Dictionary<Type, Dictionary<int, object>> tInt;
        [ThreadStatic] private static Dictionary<Type, Dictionary<string, object>> tName;
        internal static void ClearWorkerCache() { tInt = null; tName = null; }

        public static object ToObject(Type enumType, int value)
        {
            var pg = Progress; if (pg != null) pg();
            if (!Enabled || enumType == null) return Enum.ToObject(enumType, value);
            object o;
            if (ParallelDecode.OnWorker)
            {
                if (tInt == null) tInt = new Dictionary<Type, Dictionary<int, object>>();
                Dictionary<int, object> lm;
                if (!tInt.TryGetValue(enumType, out lm)) { lm = new Dictionary<int, object>(); tInt[enumType] = lm; }
                if (lm.TryGetValue(value, out o)) return o;
                o = Enum.ToObject(enumType, value);   // 예외는 그대로
                lm[value] = o;
                return o;
            }
            lock (sync)
            {
                Dictionary<int, object> m;
                if (byInt.TryGetValue(enumType, out m) && m.TryGetValue(value, out o)) { Hits++; return o; }
            }
            o = Enum.ToObject(enumType, value);   // 예외는 그대로
            lock (sync)
            {
                Dictionary<int, object> m;
                if (!byInt.TryGetValue(enumType, out m)) { m = new Dictionary<int, object>(); byInt[enumType] = m; }
                m[value] = o; Misses++;
            }
            return o;
        }

        public static object Parse(Type enumType, string value)
        {
            var pg = Progress; if (pg != null) pg();
            if (!Enabled || enumType == null || value == null) return Enum.Parse(enumType, value);
            object o;
            if (ParallelDecode.OnWorker)
            {
                if (tName == null) tName = new Dictionary<Type, Dictionary<string, object>>();
                Dictionary<string, object> lm;
                if (!tName.TryGetValue(enumType, out lm)) { lm = new Dictionary<string, object>(); tName[enumType] = lm; }
                if (lm.TryGetValue(value, out o)) return o;
                o = Enum.Parse(enumType, value);   // 없는 이름 등의 예외는 그대로(담지 않음)
                lm[value] = o;
                return o;
            }
            lock (sync)
            {
                Dictionary<string, object> m;
                if (byName.TryGetValue(enumType, out m) && m.TryGetValue(value, out o)) { Hits++; return o; }
            }
            o = Enum.Parse(enumType, value);   // 없는 이름 등의 예외는 그대로(담지 않음)
            lock (sync)
            {
                Dictionary<string, object> m;
                if (!byName.TryGetValue(enumType, out m)) { m = new Dictionary<string, object>(StringComparer.Ordinal); byName[enumType] = m; }
                m[value] = o; Misses++;
            }
            return o;
        }
    }
}
