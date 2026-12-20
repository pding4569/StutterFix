using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using DG.Tweening;
using HarmonyLib;

namespace StutterFix
{
    // 타일 색 바꾸기(ffxRecolorFloorPlus.StartEffect)가 타일마다 만드는 쓰레기 줄이기.
    //
    // 1) 움직임 정리: 원래는 타일마다 tweenTypes.ForEach(새 대리자) -> 같은 순서로 바로 끊는다. 화면 밖 색 미루기(RecolorDefer)가
    //    그 대리자 앞에서 하던 일(미룰 수 없는 색이면 밀린 것을 먼저 적용)도 여기서 한다.
    // 2) 발광 배수: 중간부터 재생에서 이미 끝난 효과(ScrubFix.PassedNow)는 애니메이션을 만들었다가 바로 완료시킨다(타일당 약 600바이트,
    //    Lost Requiem 520초부터 재생에 194MB). glowMultiplier 는 그냥 필드이고 완료 콜백이 없으며 그 사이에 읽는 곳도 없으므로
    //    DOTween 과 같은 식(시작 + 변화량 x 이징 끝점)으로 바로 쓰고, 사전에는 꺼진 애니메이션 하나를 남긴다(FloorAnim 의 길이 0 과 같음).
    internal static class RecolorLean
    {
        internal static bool Enabled = true;
        internal static long Kills, Glows;
        private static bool killOk, glowOk, fastOk;
        private static AccessTools.FieldRef<ffxRecolorFloorPlus, float> glowRef;
        private static AccessTools.FieldRef<ffxPlusBase, float> durRef;
        private static AccessTools.FieldRef<ffxPlusBase, Ease> easeRef;
        private static ffxRecolorFloorPlus lastFx; private static float lastK;

        internal static void Install(Harmony h)
        {
            killOk = glowOk = fastOk = false;
            try
            {
                glowRef = AccessTools.FieldRefAccess<ffxRecolorFloorPlus, float>("glowMult");
                durRef = AccessTools.FieldRefAccess<ffxPlusBase, float>("duration");
                easeRef = AccessTools.FieldRefAccess<ffxPlusBase, Ease>("ease");
                System.Reflection.MethodInfo se = null;
                foreach (var m in typeof(ffxRecolorFloorPlus).GetMethods(AccessTools.all))
                    if (m.Name == "StartEffect" && m.DeclaringType == typeof(ffxRecolorFloorPlus) && !m.IsAbstract) se = m;
                if (se != null) h.Patch(se, transpiler: new HarmonyMethod(typeof(RecolorLean), nameof(Il)));
                Lg.I("[타일 색] 쓰레기 줄이기: 움직임 정리 " + killOk + ", 발광 " + glowOk + ", 화면 밖 한 번에 " + fastOk);
            }
            catch (Exception ex) { Lg.I("[타일 색] 쓰레기 줄이기 설치 실패, 원래대로: " + ex.Message); }
        }

        public static IEnumerable<CodeInstruction> Il(IEnumerable<CodeInstruction> ins)
        {
            var code = new List<CodeInstruction>(ins);
            var types = AccessTools.Field(typeof(ffxRecolorFloorPlus), "tweenTypes"); var used = AccessTools.Field(typeof(ffxRecolorFloorPlus), "usedGlowMult");
            int g = -1, gn = 0, k = -1, kn = 0;
            for (int i = 0; i < code.Count; i++)
            {
                if (code[i].LoadsField(used)) { g = i; gn++; }
                if (code[i].LoadsField(types)) { k = i; kn++; }
            }
            // ldfld usedGlowMult; brfalse; ldloc 묶음; ldfld target; ldfld moveTweens
            bool gShape = gn == 1 && g + 4 < code.Count && (code[g + 1].opcode == OpCodes.Brfalse || code[g + 1].opcode == OpCodes.Brfalse_S)
                && IsLoc(code[g + 2]) && IsTarget(code[g + 3]) && code[g + 4].LoadsField(AccessTools.Field(typeof(scrFloor), "moveTweens"));
            // ldfld tweenTypes; ldloc 묶음; ldftn; newobj; callvirt ForEach
            bool kShape = gShape && kn == 1 && k + 4 < code.Count && k < g && IsLoc(code[k + 1]) && code[k + 1].opcode == code[g + 2].opcode && Equals(code[k + 1].operand, code[g + 2].operand)
                && code[k + 2].opcode == OpCodes.Ldftn && code[k + 3].opcode == OpCodes.Newobj && code[k + 4].operand is System.Reflection.MethodInfo fe && fe.Name == "ForEach";
            if (gShape)
            {
                code.InsertRange(g + 1, new[] { new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(code[g + 2].opcode, code[g + 2].operand), new CodeInstruction(OpCodes.Ldfld, code[g + 3].operand), CodeInstruction.Call(typeof(RecolorLean), nameof(Glow)) });
                glowOk = true;
            }
            // 반복문 첫머리(묶음 객체 만들기)에서 화면 밖 타일을 한 번에 처리하고 다음 타일로 (RecolorDefer.Tile)
            int head = -1, heads = 0;
            for (int i = 0; i < code.Count; i++) if (code[i].opcode == OpCodes.Newobj && gShape && code[i].operand is System.Reflection.ConstructorInfo ci && ci.DeclaringType == ((System.Reflection.FieldInfo)code[g + 4 + 3].operand).DeclaringType) { head = i; heads++; }
            CodeInstruction next = null; object to = heads == 1 ? code[g + 1 + 4].operand : null;
            if (to != null) next = code.Find(c => Labels(c).Contains(to));
            bool fShape = next != null && IsLoc(next) && Labels(code[head]).Count > 0;
            if (kShape)
            {
                code[k + 2] = new CodeInstruction(OpCodes.Ldfld, code[g + 4 + 3].operand);
                code[k + 3] = CodeInstruction.Call(typeof(RecolorLean), nameof(KillMoves));
                code.RemoveAt(k + 4); killOk = true;
            }
            if (fShape)
            {
                var first = new CodeInstruction(OpCodes.Ldarg_0); code[head].MoveLabelsTo(first);
                code.InsertRange(head, new[] { first, new CodeInstruction(next.opcode, next.operand), CodeInstruction.Call(typeof(RecolorDefer), nameof(RecolorDefer.Tile)), new CodeInstruction(OpCodes.Brtrue, to) });
                fastOk = true;
            }
            return code;
        }
        private static System.Collections.IList Labels(CodeInstruction c) { return (System.Collections.IList)labelsField.GetValue(c); }
        private static readonly System.Reflection.FieldInfo labelsField = AccessTools.Field(typeof(CodeInstruction), "labels");
        private static bool IsLoc(CodeInstruction c) { return c.opcode.Name.StartsWith("ldloc"); }
        private static bool IsTarget(CodeInstruction c) { return c.opcode == OpCodes.Ldfld && c.operand is System.Reflection.FieldInfo f && f.Name == "target" && f.FieldType == typeof(scrFloor); }

        public static void KillMoves(List<global::TweenType> types, scrFloor target)
        {
            Kills++;
            RecolorDefer.BeforeKill(target);
            for (int i = 0; i < types.Count; i++) { Tween t; if (target.moveTweens.TryGetValue(types[i], out t)) t.Kill(true); }
        }

        // 원래 길로 갈지(참) 돌려준다
        public static bool Glow(bool used, ffxRecolorFloorPlus e, scrFloor target)
        {
            if (!used || !Enabled || !ScrubFix.PassedNow || !ZeroTween.CanEase) return used;
            if (!ReferenceEquals(lastFx, e)) { lastFx = e; lastK = ZeroTween.EaseEnd(easeRef(e)); }
            float s = target.glowMultiplier, ch = glowRef(e) - s, m = ch * lastK, v = s + m;
#if AUTOTEST
            if (Verify) { Check(target); want[target] = v; return true; }
#endif
            Glows++; target.glowMultiplier = v; target.moveTweens[global::TweenType.Glow] = FloorAnim.Dead();
            return false;
        }
        internal static void EndScrub()
        {
            lastFx = null;
#if AUTOTEST
            if (Verify) { foreach (var f in new List<scrFloor>(want.Keys)) Check(f); want.Clear(); }
#endif
        }
#if AUTOTEST
        // 검증: 원래 애니메이션을 그대로 돌리고, 같은 타일을 다시 만나거나 되감기가 끝났을 때 계산한 끝값과 비트까지 비교
        internal static bool Verify; internal static long Checked, Diff; internal static string First = "";
        private static readonly Dictionary<scrFloor, float> want = new Dictionary<scrFloor, float>();
        private static void Check(scrFloor f)
        {
            float w; if (!want.TryGetValue(f, out w)) return; want.Remove(f); Checked++;
            if (!w.Equals(f.glowMultiplier)) { Diff++; if (First == "") First = " 첫 다름 타일 " + f.seqID + " " + w.ToString("R") + " / 원래 " + f.glowMultiplier.ToString("R"); }
        }
        internal static string State() { return "켬 " + Enabled + " 정리 " + Kills + " 발광 " + Glows + " 대조 " + Checked + " 다름 " + Diff + First; }
#endif
    }
}
