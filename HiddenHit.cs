using System;
using System.Reflection;
using HarmonyLib;

namespace StutterFix
{
    // Quartz 로 판정 글자를 숨기면 게임이 글자·색·애니메이션 네 개를 다 만든 다음(scrHitTextMesh.Show) Quartz 가 바로 지운다.
    // 켜졌다 꺼지는 글자 메시까지 합쳐 박자마다 드는 일이 모두 버려진다. Quartz 에게 먼저 물어 숨길 글자면 만드는 부분만 건너뛴다.
    // 지우는 쪽(Quartz 의 뒤쪽 훅)은 그대로 돌아서 끝 상태(dead, 빈 글자, 꺼진 오브젝트)는 같다.
    internal static class HiddenHit
    {
        internal const string Id = "StutterFix.HiddenHit";
        internal static bool Enabled; internal static long Skipped, Shown;
        private static Func<scrHitTextMesh, bool> hide; private static bool patched;

        internal static void Found(Assembly asm)
        {
            var t = asm.GetType("Quartz.Features.HideJudgements.JudgementPopupHider", false); if (t == null) return;
            var m = AccessTools.Method(t, "ShouldHide", new[] { typeof(scrHitTextMesh) }); if (m == null || !m.IsStatic || m.ReturnType != typeof(bool)) return;
            hide = (Func<scrHitTextMesh, bool>)Delegate.CreateDelegate(typeof(Func<scrHitTextMesh, bool>), m);
            if (patched) return; var show = AccessTools.Method(typeof(scrHitTextMesh), "Show"); if (show == null) return;
            new Harmony(Id).Patch(show, prefix: new HarmonyMethod(typeof(HiddenHit), nameof(Prefix)) { priority = Priority.Last }); patched = true;
            Lg.I("[판정 글자] Quartz 가 숨기는 글자는 만들지 않음 (" + asm.GetName().Name + ")");
        }
        // Quartz 의 뒤쪽 훅이 실제로 붙어 있을 때만 건너뛴다. 없으면 숨기는 쪽이 없는 것이라 원래대로 보여야 한다
        private static bool Prefix(scrHitTextMesh __instance)
        {
            if (!Enabled || hide == null) return true;
            try { if (attached && hide(__instance)) { Skipped++; return false; } } catch { hide = null; }
            Shown++; return true;
        }
        private static float checkedAt = -100f; private static bool attached;
        // 곡 밖에서만 5초에 한 번 다시 본다(훅 목록 읽기는 느리다)
        internal static void Recheck()
        {
            if (hide == null || !patched) return; float now = UnityEngine.Time.realtimeSinceStartup; if (now - checkedAt < 5f) return; checkedAt = now; attached = false;
            var info = Harmony.GetPatchInfo(AccessTools.Method(typeof(scrHitTextMesh), "Show")); if (info != null) foreach (var p in info.Postfixes) if (p.PatchMethod?.DeclaringType?.DeclaringType == hide.Method.DeclaringType) attached = true;
        }
        internal static void Release() { hide = null; patched = false; attached = false; Enabled = false; }   // 패치는 Main.Unload 의 HarmonyIds 로 풀린다
        internal static string State => "건너뜀 " + Skipped + " 보임 " + Shown + " 훅 " + patched + "/" + attached;
    }
}
