using System;
using System.Collections.Generic;
using DG.Tweening;
using DG.Tweening.Core;
using DG.Tweening.Core.Enums;
using DG.Tweening.Plugins;
using DG.Tweening.Plugins.Core;
using DG.Tweening.Plugins.Options;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.Rendering;
using FadeTween = DG.Tweening.Core.TweenerCore<UnityEngine.Color, UnityEngine.Color, DG.Tweening.Plugins.Options.ColorOptions>;
using FadePlug = DG.Tweening.Plugins.Core.ABSTweenPlugin<UnityEngine.Color, UnityEngine.Color, DG.Tweening.Plugins.Options.ColorOptions>;

namespace StutterFix
{
    // 판정 글자가 사라질 때(투명해질 때) 글자 메시 전체 대신 정점 색만 바꾼다.
    //
    // 판정 글자(scrHitTextMesh, TextMeshPro 3글자 안팎)는 띄운 뒤 0.5초부터 0.7초 동안 DOFade 로 투명해진다. TMP 는 색·투명도만 바뀌어도
    // m_havePropertiesChanged 를 세워 다음 그리기 전에 메시 전체를 다시 만든다(글자 해석·배치·정점·UV). 직접 플레이하면 판정마다 글자가
    // 떠서(자동 플레이는 띄우지 않음) 빠른 맵에서 20~25개가 매 프레임 다시 만들어진다(하나 약 10us/프레임, 게임 안 시험).
    // 색 태그·그라디언트가 없는 글자는 TMP 가 모든 글자의 네 정점에 같은 색(m_fontColor32)을 넣으므로(TMP 3 GenerateTextMesh), 투명도만
    // 바뀐 경우에는 그 색만 바꿔 넣으면 전체를 다시 만든 것과 같다. 단 다시 만들 때는 그 순간의 크기로 SDF 선명도 값(uv0.w)도 새로
    // 계산하므로, 마지막으로 전체를 만든 때와 크기(lossyScale.y)가 정확히 같을 때만 이 길을 쓴다. 다른 바뀐 것이 이미 있거나(Quartz 의
    // 판정 글꼴 바꾸기 등), 꺼져 있거나, 글자에 '<' 가 있으면 원래대로 둔다.
    // 개발자용: 이 길로 바꾼 뒤 64번에 한 번 전체를 다시 만들어 정점·UV·색을 비교한다.
    //
    // 2026-12-24: 게임 r152 의 최고 판정(XPerfect)은 같은 글자를 테두리용(xPerfectBorder)으로 하나 더 겹쳐 띄우고 같은 DOFade 로 지운다. 이 표에 본 글자만
    // 있어서 테두리는 매 프레임 전체를 다시 만들었다: HELLO 2026 (게임 화면, 자동 플레이) 10초 3,919프레임에 146,384번, 그중 테두리 145,261번(프레임당 37개),
    // WillRenderCanvases 가 프레임당 0.62ms(메인 스레드의 21%). 테두리도 같은 조건(같은 글자·같은 크기·태그 없음)이라 같은 길로 보낸다.
    //
    // 2026-12-24 (2): 그 뒤에도 HELLO 2026 은 지우기가 프레임당 0.18ms 였다(떠 있는 글자 수십 개). 트윈마다 DOTween 이 색을 읽고(getter) 새 투명도를 계산해
    // 넣으면(setter -> Harmony 를 거친 TMP color) 여기서 다시 표에서 글자를 찾는다. 시간·지연·차례·끝내기는 DOTween 에 그대로 두고, 마지막 "값 넣기" 단계(플러그인의
    // EvaluateAndApply)만 글자마다 하나씩 둔 것으로 바꿔 그 왕복을 없앤다. 식은 ColorPlugin·EaseManager 의 것 그대로다(OutQuad, 투명도만, 반복·묶음 아님일 때만. 아니면 원래 플러그인).
    // DOTween 은 트윈을 돌려받을 때 플러그인의 Reset 을 부르므로 그때 원래 플러그인으로 되돌린다(다른 곳에서 다시 쓰여도 안전).
    // 메시에 색을 넣을 때 "메시를 쓰는 쪽에 알리기"도 뺀다: 알림은 경계 상자가 달라졌을 때를 위한 것이고 정점은 그대로다.
    internal static class HitTextFade
    {
        internal static bool Enabled = true;
        internal static long Fast, Slow, SameColor, DevChecks, DevDiff; internal static string DevFirst;

        // 판정 글자 하나: 마지막으로 전체를 만들었을 때 확인한 것. 조건을 매 프레임 다시 보지 않으려고 그때 한 번만 본다
        private sealed class State
        {
            internal bool Border, Ok;          // Ok: 재질 하나, 태그 없음, 색 글꼴 아님, 보이는 글자의 정점 색이 모두 같음
            internal float Lossy, W;           // 그때의 크기와 첫 정점의 선명도 값(uv0.w). 크기가 크게 바뀌면 TMP 가 이 값에 곱해 넣으므로 다르면 원래 길
            internal Transform Tr; internal Mesh Mesh; internal Color32[] Colors; internal Color32 Now, Last; internal Color LastF = new Color(-1f, -1f, -1f, -1f);
            internal int[] Vert = new int[8]; internal int N, Count; internal FadePlugin Plug;
        }

        internal static bool Direct = true, Quiet = true; internal static long Plugged, Applied;
        private static readonly AccessTools.FieldRef<FadeTween, FadePlug> plugin = AccessTools.FieldRefAccess<FadeTween, FadePlug>("tweenPlugin");
        private static readonly AccessTools.FieldRef<Tween, Ease> easeType = AccessTools.FieldRefAccess<Tween, Ease>("easeType");
        private static readonly AccessTools.FieldRef<Tween, LoopType> loopType = AccessTools.FieldRefAccess<Tween, LoopType>("loopType");
        private static readonly AccessTools.FieldRef<Tween, bool> sequenced = AccessTools.FieldRefAccess<Tween, bool>("isSequenced");
        private sealed class FadePlugin : ColorPlugin
        {
            private readonly TMP_Text text; private readonly State state; internal FadePlug Was;
            internal FadePlugin(TMP_Text t, State s) { text = t; state = s; }
#if AUTOTEST
            private static Color Want(FadePlugin p, ColorOptions options, Tween t, bool rel, DOGetter<Color> getter, float elapsed, Color start, Color change, float duration, bool inverse, int steps, UpdateNotice notice) { Color got = default; p.Original(options, t, rel, getter, x => got = x, elapsed, start, change, duration, inverse, steps, notice); return got; }
            private void Original(ColorOptions options, Tween t, bool rel, DOGetter<Color> getter, DOSetter<Color> setter, float elapsed, Color start, Color change, float duration, bool inverse, int steps, UpdateNotice notice) { base.EvaluateAndApply(options, t, rel, getter, setter, elapsed, start, change, duration, inverse, steps, notice); }
#endif
            public override void Reset(FadeTween t) { plugin(t) = Was; Was.Reset(t); }
            public override void EvaluateAndApply(ColorOptions options, Tween t, bool isRelative, DOGetter<Color> getter, DOSetter<Color> setter, float elapsed, Color startValue, Color changeValue, float duration, bool usingInversePosition, int newCompletedSteps, UpdateNotice updateNotice)
            {
                if (!Direct || !Enabled || !options.alphaOnly || easeType(t) != Ease.OutQuad || loopType(t) == LoopType.Incremental || sequenced(t))
                { base.EvaluateAndApply(options, t, isRelative, getter, setter, elapsed, startValue, changeValue, duration, usingInversePosition, newCompletedSteps, updateNotice); return; }
#if AUTOTEST
                Color want = default; if (Verify) want = Want(this, options, t, isRelative, getter, elapsed, startValue, changeValue, duration, usingInversePosition, newCompletedSteps, updateNotice);
#endif
                float num = (0f - (elapsed /= duration)) * (elapsed - 2f);   // EaseManager.Evaluate 의 OutQuad
                Color c = fontColor(text); c.a = startValue.a + changeValue.a * num;
#if AUTOTEST
                if (Verify) { DevChecks++; if (!c.r.Equals(want.r) || !c.g.Equals(want.g) || !c.b.Equals(want.b) || !c.a.Equals(want.a)) { DevDiff++; if (DevFirst == null) DevFirst = "값 " + c.a.ToString("R") + "/" + want.a.ToString("R"); } }
#endif
                Applied++; if (!TryPut(text, state, c)) setter(c);
            }
        }
        // 다른 모드가 TMP 의 색 넣기에 끼어들어 있으면 원래 길로 (그 모드의 코드가 불려야 한다). 장면이 바뀔 때 한 번 본다
        private static bool foreignColor; private static int foreignScene = -1;
        public static void FadePostfix(TMP_Text target, FadeTween __result)
        {
            State st; if (!Direct || !Enabled || __result == null || ReferenceEquals(target, null) || !states.TryGetValue(target, out st)) return;
            if (foreignScene != lastScene)
            {
                foreignScene = lastScene; foreignColor = false; var info = Harmony.GetPatchInfo(AccessTools.PropertySetter(typeof(TMP_Text), "color"));
                if (info != null) foreach (var o in info.Owners) if (!o.StartsWith("StutterFix", StringComparison.OrdinalIgnoreCase)) foreignColor = true;
            }
            if (foreignColor) return; var was = plugin(__result); if (was == null || was.GetType() != typeof(ColorPlugin)) return;
            var p = st.Plug ?? (st.Plug = new FadePlugin(target, st)); p.Was = was; plugin(__result) = p; Plugged++;
        }
        private sealed class ByRef : IEqualityComparer<TMP_Text>
        {
            public bool Equals(TMP_Text a, TMP_Text b) { return ReferenceEquals(a, b); }
            public int GetHashCode(TMP_Text t) { return System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(t); }
        }
        private static readonly Dictionary<TMP_Text, State> states = new Dictionary<TMP_Text, State>(new ByRef());

        private static readonly AccessTools.FieldRef<TMP_Text, Color> fontColor = AccessTools.FieldRefAccess<TMP_Text, Color>("m_fontColor");
        private static readonly AccessTools.FieldRef<TMP_Text, Color32> fontColor32 = AccessTools.FieldRefAccess<TMP_Text, Color32>("m_fontColor32");
        private static readonly AccessTools.FieldRef<TMP_Text, bool> changed = AccessTools.FieldRefAccess<TMP_Text, bool>("m_havePropertiesChanged");
        private static readonly AccessTools.FieldRef<TMP_Text, bool> layoutDirty = AccessTools.FieldRefAccess<TMP_Text, bool>("m_isLayoutDirty");
        private static readonly AccessTools.FieldRef<TMP_Text, bool> gradient = AccessTools.FieldRefAccess<TMP_Text, bool>("m_enableVertexGradient");

        // 옛 게임 버전에는 없는 필드라 이름으로 찾는다 (없으면 본 글자만)
        private static readonly AccessTools.FieldRef<scrHitTextMesh, TextMeshPro> border = BorderRef();
        private static AccessTools.FieldRef<scrHitTextMesh, TextMeshPro> BorderRef()
        {
            try { return AccessTools.Field(typeof(scrHitTextMesh), "xPerfectBorder")?.FieldType == typeof(TextMeshPro) ? AccessTools.FieldRefAccess<scrHitTextMesh, TextMeshPro>("xPerfectBorder") : null; }
            catch { return null; }
        }
        internal static bool Border = true;   // 테두리 글자도 (시험에서 끄고 비교)
        private static void Add(scrHitTextMesh m)
        {
            if (m.text != null) states[m.text] = new State();
            var b = border != null ? border(m) : null;
            if (b != null) states[b] = new State { Border = true };
        }

        internal static void Install(Harmony h)
        {
            try
            {
                var init = AccessTools.Method(typeof(scrHitTextMesh), "Init");
                var setColor = AccessTools.PropertySetter(typeof(TMP_Text), "color");
                var setAlpha = AccessTools.PropertySetter(typeof(TMP_Text), "alpha");
                var gen = AccessTools.Method(typeof(TextMeshPro), "GenerateTextMesh");
                if (init == null || setColor == null || setAlpha == null || gen == null) { Lg.I("[판정 글자] 게임 코드 모양이 달라 끔"); return; }
                h.Hook(init, postfix: new HarmonyMethod(typeof(HitTextFade), nameof(InitPostfix)));
                h.Hook(gen, postfix: new HarmonyMethod(typeof(HitTextFade), nameof(GenPostfix)));
                h.Hook(setColor, prefix: new HarmonyMethod(typeof(HitTextFade), nameof(ColorPrefix)) { priority = Priority.Last });
                h.Hook(setAlpha, prefix: new HarmonyMethod(typeof(HitTextFade), nameof(AlphaPrefix)) { priority = Priority.Last });
                var tmpFade = TypeNames.Find("DG.Tweening.ShortcutExtensionsTMPText"); var fade = tmpFade == null ? null : AccessTools.Method(tmpFade, "DOFade", new[] { typeof(TMP_Text), typeof(float), typeof(float) });
                if (fade != null) h.Hook(fade, postfix: new HarmonyMethod(typeof(HitTextFade), nameof(FadePostfix)));
                // 이미 만들어진 판정 글자(모드를 다시 불러온 경우)
                foreach (var m in UnityEngine.Object.FindObjectsOfType<scrHitTextMesh>(true)) Add(m);
                if (border != null)
                {
                    var show = AccessTools.Method(typeof(scrHitTextMesh), "Show");
                    if (show != null) h.Hook(show, postfix: new HarmonyMethod(typeof(HitTextFade), nameof(ShowPostfix)) { priority = Priority.Last });
                }
                Lg.I("[판정 글자] 사라질 때 색만 바꾸기 설치");
            }
            catch (Exception ex) { Enabled = false; Lg.I("[판정 글자] 설치 실패: " + ex.Message); }
        }

#if AUTOTEST
        // 화면 확인용(멈춘 화면): loud = 지금 색을 알림까지 넣어 다시, poke = 투명도를 반으로 바꿔 알림 없이. 메시 배열은 끝에 되돌린다
        internal static string Resend(bool poke, bool loud = false)
        {
            int n = 0; foreach (var kv in states)
            {
                var t = kv.Key; var st = kv.Value; if (!st.Ok || !t || !t.isActiveAndEnabled || !st.Mesh) continue; n++; var c = (Color32[])st.Colors.Clone();
                if (poke) { for (int i = 0; i < c.Length; i++) c[i].a = (byte)(c[i].a / 2); if (loud) { st.Mesh.colors32 = c; continue; } st.Mesh.SetColors(c, 0, c.Length, MeshUpdateFlags.DontNotifyMeshUsers | MeshUpdateFlags.DontRecalculateBounds); } else st.Mesh.colors32 = c;
            }
            return "다시 넣음 " + n + "개";
        }
        internal static bool Verify; internal static long BorderChecks; internal static long GenAll, GenHit, GenBorder, GenFrames, SlowScale, SlowDirty; private static int genFrame, countFrom; private static float countSong;
        internal static string Counts()
        {
            string s = "바로 넣기 " + (Direct ? "켬" : "끔") + (foreignColor ? "(다른 모드가 색에 끼어듦)" : "") + " 트윈 " + Plugged + " 값 " + Applied + ", 숨은 테두리 멈춤 " + Hidden + ", 프레임 " + (Time.frameCount - countFrom) + ", 메시 새로 만듦 " + GenAll + " (본 글자 " + GenHit + ", 테두리 " + GenBorder + ") 프레임 " + GenFrames + "개, 색만 " + Fast + ", 원래 길 " + Slow + " (크기 다름 " + SlowScale + ", 이미 바뀜 " + SlowDirty + "), 전체 다시 만든 것과 비교 " + DevChecks + "(테두리 " + BorderChecks + ") 다름 " + DevDiff + (DevFirst != null ? " " + DevFirst : "");
            GenAll = GenHit = GenBorder = GenFrames = SlowScale = SlowDirty = Plugged = Applied = Fast = Slow = SameColor = 0; countFrom = Time.frameCount; return s;
        }
#endif
        internal static void Unload() { Direct = false; states.Clear(); lastScene = 0; }   // 돌고 있는 트윈은 원래 플러그인의 계산으로 끝난다

        internal static void Forget(scrHitTextMesh mesh)
        {
            if (!mesh || !mesh.text) return;
            states.Remove(mesh.text);
            var b = border != null ? border(mesh) : null;
            if (!ReferenceEquals(b, null)) states.Remove(b);
        }

        // Show 는 테두리를 안 보여 줄 때(최고 판정이 아니거나 게임 옵션이 꺼짐)도 테두리의 DOFade 를 만들어 1.2초 동안 매 프레임 돌린다.
        // 테두리는 Show 안에서만 켜지고 그때 색을 다시 넣으므로, 꺼진 테두리의 색은 화면에 나올 일이 없다. 바로 멈춘다.
        internal static bool SkipHidden = true; internal static long Hidden;
        public static void ShowPostfix(scrHitTextMesh __instance)
        {
            if (!Enabled || !SkipHidden || border == null) return;
            var b = border(__instance);
            if (ReferenceEquals(b, null) || b.gameObject.activeSelf) return;
            DG.Tweening.DOTween.Kill(b); Hidden++;
        }

        public static void InitPostfix(scrHitTextMesh __instance)
        {
            if (__instance != null && __instance.text != null)
            {
                PruneOnNewScene(__instance.gameObject.scene.handle);
                Add(__instance);
            }
        }

        // 판정 글자 풀(판정 종류마다 100개)은 게임 화면을 열 때마다 새로 만들어진다. 지운 장면의 글자를 이 표에 그대로 두면
        // TextMeshPro 의 관리 쪽 데이터(글자 정보·메시 배열)가 풀리지 않아 맵을 열 때마다 약 14MB 씩 쌓였다
        // (2.8.2, 같은 맵 8번: GC 뒤 힙 142→275MB, 유니티 에셋 정리 MarkObjects 33→290ms). 새 장면에서 처음 Init 될 때 지워진 것을 뺀다.
        private static int lastScene;
        internal static int Pruned;
        private static readonly List<TMP_Text> deadKeys = new List<TMP_Text>();
        private static void PruneOnNewScene(int scene)
        {
            if (scene == lastScene) return;
            lastScene = scene;
            deadKeys.Clear();
            foreach (var k in states.Keys) if (k == null) deadKeys.Add(k);
            foreach (var k in deadKeys) states.Remove(k);
            Pruned += deadKeys.Count; deadKeys.Clear();
        }

        public static void GenPostfix(TextMeshPro __instance)
        {
            State st;
            bool mine = states.TryGetValue(__instance, out st);
#if AUTOTEST
            GenAll++; if (mine) { if (st.Border) GenBorder++; else GenHit++; }
            int f = Time.frameCount; if (f != genFrame) { genFrame = f; GenFrames++; }
#endif
            if (mine) Remember(__instance, st);
        }

        private static void Remember(TextMeshPro t, State st)
        {
            st.Ok = false; st.N = 0;
            try
            {
                var info = t.textInfo; string text = t.text; var font = t.font;
                if (info == null || info.characterCount <= 0 || info.materialCount != 1 || gradient(t) || font == null || ((int)font.atlasRenderMode & 65536) != 0
                    || text != null && text.IndexOf('<') >= 0) return;
                var colors = info.meshInfo[0].colors32; var uv = info.meshInfo[0].uvs0; var chars = info.characterInfo; int count = info.characterCount;
                if (colors == null || uv == null) return;
                if (st.Vert.Length < count) st.Vert = new int[count * 2];
                for (int i = 0; i < count; i++)
                {
                    if (!chars[i].isVisible) continue;
                    int v = chars[i].vertexIndex;
                    if (v < 0 || v + 3 >= colors.Length || v >= uv.Length) return;
                    if (st.N == 0) { st.Now = colors[v]; st.W = uv[v].w; }
                    for (int k = 0; k < 4; k++) if (!Same(colors[v + k], st.Now)) return;
                    st.Vert[st.N++] = v;
                }
                if (st.N == 0) return;
                st.Tr = t.transform; st.Lossy = st.Tr.lossyScale.y; st.Mesh = t.mesh; st.Colors = colors; st.Count = count;
                st.Ok = st.Mesh != null;
            }
            catch { st.Ok = false; }
        }
        private static bool Same(Color32 a, Color32 b) { return a.r == b.r && a.g == b.g && a.b == b.b && a.a == b.a; }

        public static bool ColorPrefix(TMP_Text __instance, Color value) { return !TryFast(__instance, value); }

        public static bool AlphaPrefix(TMP_Text __instance, float value)
        {
            Color c = fontColor(__instance); c.a = value;
            return !TryFast(__instance, c);
        }

        // true = 정점 색만 바꿨다 (원래 setter 는 건너뜀)
        private static bool TryFast(TMP_Text t, Color value)
        {
            State st;
            if (!Enabled || ReferenceEquals(t, null) || !states.TryGetValue(t, out st)) return false;
            return TryPut(t, st, value);
        }
        private static bool TryPut(TMP_Text t, State st, Color value)
        {
#if AUTOTEST
            if (!Border && st.Border) return false;
#endif
            bool put = false;
            try
            {
                if (fontColor(t) == value) return false;   // 원래도 아무것도 안 한다
                var info = t.textInfo;
                if (!st.Ok || changed(t) || layoutDirty(t) || info.materialCount != 1 || info.characterCount != st.Count
                    || !ReferenceEquals(info.meshInfo[0].colors32, st.Colors) || info.meshInfo[0].uvs0[st.Vert[0]].w != st.W
                    || !t.isActiveAndEnabled || st.Tr.lossyScale.y != st.Lossy)
                {
#if AUTOTEST
                    if (changed(t) || layoutDirty(t)) SlowDirty++; else if (st.Ok && st.Lossy != t.transform.lossyScale.y) SlowScale++;
#endif
                    Slow++; return false;
                }

                fontColor(t) = value; put = true;
                // Color -> Color32 는 네 값을 따로 반올림한다. 사라지는 동안 빨강·초록·파랑은 그대로라 투명도만 같은 식으로 바꾼다
                Color32 c; if (value.r == st.LastF.r && value.g == st.LastF.g && value.b == st.LastF.b) { c = st.Last; c.a = (byte)Mathf.Round(Mathf.Clamp01(value.a) * 255f); } else { c = value; st.LastF = value; }
                st.Last = c;
                fontColor32(t) = c;
                Fast++;
                // 화면에 들어가는 값은 0~255 단계라 빠른 프레임에서는 바뀌지 않은 때가 많다. 같으면 메시도 그대로다
                if (Same(c, st.Now)) { SameColor++; }
                else
                {
                    // characterInfo 의 정점 색은 TMP 가 메시를 새로 만들 때 스스로 다시 쓰고 그 밖에는 아무도 읽지 않는다(TMP·게임 코드 확인). 글자마다 400바이트 가까운 구조체라 쓰는 것만으로 느리다
                    var colors = st.Colors; var vert = st.Vert; for (int i = 0; i < st.N; i++) { int v = vert[i]; colors[v] = c; colors[v + 1] = c; colors[v + 2] = c; colors[v + 3] = c; }
                    st.Now = c;
                    if (Quiet) st.Mesh.SetColors(colors, 0, colors.Length, MeshUpdateFlags.DontNotifyMeshUsers | MeshUpdateFlags.DontRecalculateBounds);
                    else st.Mesh.colors32 = colors;   // UpdateVertexData 는 경계 상자까지 다시 재지만 정점이 그대로라 같은 값이다
                }
                if (Edition.Dev && (Fast & 63) == 0) DevCompare(t);
#if AUTOTEST
                if (Verify && Fast % 15 == 0) { DevCompare(t); if (st.Border) BorderChecks++; }
#endif
                return true;
            }
            catch
            {
                st.Ok = false; if (!put) return false;
                try { changed(t) = true; t.SetVerticesDirty(); } catch { }   // 색은 이미 바꿨으니 원래처럼 전체를 다시 만들게
                return true;
            }
        }

        // 개발자용: 지금 메시를 복사해 두고 전체를 다시 만들어 비교
        private static void DevCompare(TMP_Text t)
        {
            try
            {
                var m = t.textInfo.meshInfo[0];
                var v = (Vector3[])m.vertices.Clone(); var u0 = (Vector4[])m.uvs0.Clone(); var u2 = (Vector2[])m.uvs2.Clone(); var c = (Color32[])m.colors32.Clone();
                var gm = t.mesh; var gv = gm.vertices; var gc = gm.colors32; var gu = new List<Vector4>(); gm.GetUVs(0, gu); var gb = gm.bounds;   // 진짜 그리는 메시
                t.ForceMeshUpdate();
                var n = t.textInfo.meshInfo[0];
                int count = Math.Min(t.textInfo.characterCount * 4, Math.Min(v.Length, n.vertices.Length));
                DevChecks++;
                {
                    var hm = t.mesh; var hv = hm.vertices; var hc = hm.colors32; var hu = new List<Vector4>(); hm.GetUVs(0, hu); string bad = null;
                    if (!ReferenceEquals(gm, hm) || gv.Length != hv.Length || gc.Length != hc.Length || gu.Count != hu.Count) bad = "메시 모양";
                    else if (!gb.center.Equals(hm.bounds.center) || !gb.extents.Equals(hm.bounds.extents)) bad = "경계 상자";
                    else for (int i = 0; i < count && bad == null; i++) if (!gv[i].Equals(hv[i]) || !gu[i].Equals(hu[i]) || !gc[i].Equals(hc[i])) bad = "메시 #" + i + " " + gc[i] + "/" + hc[i];
                    if (bad != null) { DevDiff++; if (DevFirst == null) DevFirst = bad; return; }
                }
                for (int i = 0; i < count; i++)
                {
                    string why = null;
                    if (v[i] != n.vertices[i]) why = "정점";
                    else if (u0[i] != n.uvs0[i]) why = "UV0";
                    else if (u2[i] != n.uvs2[i]) why = "UV2";
                    else if (!c[i].Equals(n.colors32[i])) why = "색 " + c[i] + "/" + n.colors32[i];
                    if (why != null) { DevDiff++; if (DevFirst == null) DevFirst = why + " #" + i; break; }
                }
            }
            catch (Exception ex) { DevDiff++; if (DevFirst == null) DevFirst = "비교 실패: " + ex.Message; }
        }

        internal static string Summary()
        {
            if (Fast + Slow == 0) return "";
            string s = string.Format("판정 글자 사라질 때 색만 바꿈 {0}번 (원래대로 {1}번)", Fast, Slow);
            if (Edition.Dev) s += string.Format(", 전체 다시 만든 것과 비교 {0}번 다름 {1}{2}", DevChecks, DevDiff, DevFirst != null ? " (" + DevFirst + ")" : "");
            Fast = Slow = SameColor = 0;
            return s;
        }
    }
}
