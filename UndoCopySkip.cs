using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using ADOFAI;
using HarmonyLib;

namespace StutterFix
{
    // 에디터 되돌리기 상태 저장(scnEditor.SaveState)에서 버려질 맵 복사 건너뛰기.
    // SaveState 는 늘 levelData.Copy()(모든 이벤트·장식 복사)를 만든 뒤 new LevelState(data, ..., dataHasChanged) 에 넘기는데,
    // LevelState 생성자는 dataHasChanged 가 false 면 data 를 버린다(this.data = dataHasChanged ? data : null).
    // 타일 선택 등(SaveStateScope(dataHasChanged: false))마다 맵 전체를 복사하고 버렸다.
    // 12-14 DD(이벤트 17만 개) 에디터 타일 선택 한 번 650ms, 표본 77% 가 SaveState 의 LevelData.Copy.
    // false 일 때만 복사 대신 null(어차피 버려지는 값). 결과(되돌리기 목록)는 같다.
    internal static class UndoCopySkip
    {
        internal static bool Enabled = true;
        internal static long Skipped;
        private static bool installed;
        private static readonly MethodInfo copy = AccessTools.Method(typeof(LevelData), nameof(LevelData.Copy), Type.EmptyTypes);

        internal static void ForgetInstall() { installed = false; }
        internal static void Install(Harmony h)
        {
            if (installed) return;
            var save = AccessTools.Method(typeof(scnEditor), "SaveState", new[] { typeof(bool), typeof(bool) });
            if (save == null || copy == null) { Lg.I("[에디터 되돌리기] SaveState 를 못 찾아 적용 안 함"); return; }
            h.Hook(save, transpiler: new HarmonyMethod(typeof(UndoCopySkip), nameof(Transpiler)));
            installed = true;
        }

        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            int n = 0;
            foreach (var ins in instructions)
            {
                if ((ins.opcode == OpCodes.Callvirt || ins.opcode == OpCodes.Call) && ins.operand is MethodInfo mi && mi == copy)
                {
                    // 스택: levelData -> CopyIf(levelData, dataHasChanged)   (SaveState(bool clearRedo, bool dataHasChanged): 인스턴스라 dataHasChanged 는 ldarg.2)
                    var ld = new CodeInstruction(OpCodes.Ldarg_2);
                    ins.MoveLabelsTo(ld); ins.MoveBlocksTo(ld);
                    yield return ld;
                    yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(UndoCopySkip), nameof(CopyIf)));
                    n++;
                    continue;
                }
                yield return ins;
            }
            if (n != 1) throw new InvalidOperationException("SaveState 의 LevelData.Copy 호출 " + n + "개(1개여야 함)");
        }

        public static LevelData CopyIf(LevelData src, bool dataHasChanged)
        {
            if (dataHasChanged) return UndoShare.Copy(src);
            if (!Enabled) return src.Copy();
            Skipped++;
            return null;
        }
    }
}
