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
                Lg.I("[맵 파일 읽기] 이벤트로 바꾸기의 열거형 변환 캐시 설치 (바꾼 곳 " + replaced + ", 할당 줄이기 " + liteReplaced + ")");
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
            for (int i = 0; i < list.Count; i++)
            {
                var c = list[i];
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
