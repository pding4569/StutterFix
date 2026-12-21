using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

namespace StutterFix
{
    // 장면 전환(게임 화면 -> 편집기)에서 유니티가 지우는 타일마다 scrFloor.OnBecameInvisible 을 부르고, 그 안에서 scrController.instance 를 읽는다.
    // 게임의 getter 는 _instance 가 지워졌으면(== null) 매번 FindAnyObjectByType 으로 장면 전체를 훑는다(Lost 타일 1만 5천 개 x 한 번 0.6ms).
    // 측정: Lost 게임 화면 -> 편집기 UnloadTime 0.2초 / 42초가 무작위로 갈림(7b512d0 에서도 같음), 표본 9.37초 중 9.35초가 이 경로.
    //
    // OnBecameInvisible 의 if 는 참이든 거짓이든 바로 다음 줄이 base.enabled = false 라 결과에 영향이 없다. 컨트롤러 조회의 남는 효과는
    // getter 가 _instance 를 채워 두는 것뿐이고, 다른 곳이 처음 읽을 때 같은 방법으로 채운다. 그래서 이 함수 안의 조회만
    // "살아 있는 _instance 가 있으면 그것, 없으면 null(훑지 않음)"으로 바꾼다. 다른 모든 곳은 원래 getter 그대로.
    // (처음 시도: getter 에서 같은 프레임 "없음"을 기억 -> 새 장면의 scnGame.Awake 가 새 컨트롤러 Awake 전에 읽어 null 예외. 버림)
    internal static class ControllerLookup
    {
        internal static bool Enabled = true;
        internal static long Skipped;
        private static AccessTools.FieldRef<scrController> instanceRef;

        internal static void Install(Harmony h)
        {
            instanceRef = AccessTools.StaticFieldRefAccess<scrController>(AccessTools.Field(typeof(scrController), "_instance"));
            var m = AccessTools.Method(typeof(scrFloor), "OnBecameInvisible");
            if (m == null) throw new MissingMethodException("scrFloor.OnBecameInvisible");
            h.Patch(m, transpiler: new HarmonyMethod(typeof(ControllerLookup), nameof(Transpiler)));
            Lg.I("[컨트롤러 찾기] 타일이 안 보이게 될 때 지워진 컨트롤러를 장면 전체에서 찾지 않음");
        }

        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
        {
            var a = AccessTools.PropertyGetter(typeof(scrController), nameof(scrController.instance));
            var b = AccessTools.PropertyGetter(typeof(ADOBase), nameof(ADOBase.controller));
            var mine = AccessTools.Method(typeof(ControllerLookup), nameof(Peek));
            int n = 0;
            var list = new List<CodeInstruction>(code);
            foreach (var ins in list)
                if ((ins.opcode == OpCodes.Call || ins.opcode == OpCodes.Callvirt) && ins.operand is MethodInfo mi && (mi == a || mi == b)) { ins.opcode = OpCodes.Call; ins.operand = mine; n++; }
            if (n == 0) throw new InvalidOperationException("scrFloor.OnBecameInvisible 모양이 다름: 컨트롤러 조회 0번");
            return list;
        }

        public static scrController Peek()
        {
            var c = instanceRef();
            if (!Enabled || !(c == null)) return Enabled ? c : scrController.instance;
            Skipped++;
            return null;
        }
    }
}
