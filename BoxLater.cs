using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    // 편집기에서 장식을 클릭하는 상자(scrDecoration.editorCollider)를 켜는 때 (2026-12-29).
    //
    // 게임은 장식을 다시 설정할 때마다 상자를 켠다. 재생을 누르면 모두 켰다가 마지막에 모두 끄고(scnEditor.Play 끝의 ToggleClickableBoxCollider...(false)), 정지하면 모두 켠다.
    //  1) 재생을 누른 때: 끝에서 어차피 끄므로 켜지 않는다(Lost 에서 켜고 끄기 33ms 중 대부분). Play 가 끄기까지 못 가고 끝나면 원래대로 켠다.
    //  2) 정지한 때: 상자를 읽는 곳은 마우스를 눌렀을 때의 검사(scnEditor.ObjectsAtMouse) 하나뿐이다(디컴파일 확인). 그래서 편집 화면을 먼저 돌려주고 다음 프레임부터 나눠서 켠다
    //     (Arche 28,835개 65ms). 다 켜기 전에 누르면 그 자리에서 나머지를 모두 켠다. 누른 자리에 있는 장식의 모음은 원래와 같다(Lost 3,173곳). 같은 깊이로 겹친 것 가운데 무엇이 먼저 집히는지는
    //     물리 엔진 안의 나무 모양에 달려 있어 원래도 재생할 때마다 달라진다(원래끼리 489곳 다름). 거듭 누르면 차례로 넘어가는 것은 그대로다.
    internal static class BoxLater
    {
        internal static bool PlayOn = true, StopOn = true; internal static long Held, Spread, Rushed, Runs; internal static double FrameMs = 2.0, TopMs;
        internal static bool Hold { get { return holdPlay || holdStop; } }   // 지금은 상자를 켜지 않는다
        private static bool holdPlay, holdStop; private static long heldNow;
        private static List<scrDecoration> list; private static int next, count, frame;
        internal static bool Pending { get { return list != null; } }

        internal static void Install(Harmony h)
        {
            var at = AccessTools.Method(typeof(scnEditor), "ObjectsAtMouse"); list = null; holdPlay = holdStop = false;
            if (at == null) { StopOn = false; Lg.I("[클릭 상자] 게임 코드 모양이 달라 나눠 켜기 안 씀"); return; }
            h.Hook(at, prefix: new HarmonyMethod(typeof(BoxLater), nameof(Clicked)) { priority = Priority.First });
        }
        internal static bool Skip(bool enable) { if (!enable || !holdPlay && !holdStop) return false; Held++; heldNow++; return true; }

        internal static void PlayBegin() { list = null; heldNow = 0; holdPlay = PlayOn; holdStop = false; }   // 아직 못 켠 상자는 꺼진 채로 재생에 들어간다
        internal static void PlayOff() { holdPlay = false; heldNow = 0; }                                    // 게임이 모두 끄는 곳에 왔다
        internal static void PlayEnd()
        {
            if (!holdPlay) return; bool left = heldNow > 0; holdPlay = false; heldNow = 0;
            if (left) try { scrDecorationManager.instance.ToggleClickableBoxColliderForLevelEditor(true); } catch { }
        }
        internal static void StopBegin() { list = null; heldNow = 0; holdStop = StopOn; holdPlay = false; }
        internal static bool StopOnAll(List<scrDecoration> all)   // 게임이 모두 켜는 곳: 나눠 켜기를 시작했으면 true
        {
            if (!holdStop) return false; holdStop = false; Start(all); return true;
        }
        internal static void StopEnd()
        {
            if (!holdStop) return; holdStop = false;   // 켜는 곳까지 못 가고 끝났다
            if (heldNow > 0) try { Start(LoadFix.Decorations()); } catch { }
        }
        private static void Start(List<scrDecoration> all) { list = all; next = 0; count = all.Count; frame = Time.frameCount; Runs++; }
        internal static void Forget() { list = null; }   // 장식을 모두 지우기 직전
        internal static void Shut() { if (list != null) Finish(); holdPlay = holdStop = false; }
        public static void Clicked() { if (list != null) { Rushed++; Finish(); } }
        internal static void Finish()
        {
            list = null; var all = LoadFix.Decorations(); if (all == null) return;
            for (int i = 0; i < all.Count; i++) { var d = all[i]; if (d) LoadFix.BoxOn(d); }
        }
        internal static void Tick()
        {
            if (list == null || Time.frameCount == frame) return;
            var now = LoadFix.Decorations(); if (!ReferenceEquals(now, list) || now.Count != count) { if (now == null) list = null; else Finish(); return; }
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp(), end = t0 + (long)(FrameMs * System.Diagnostics.Stopwatch.Frequency / 1000);
            try
            {
                while (next < count)
                {
                    for (int k = 0; k < 16 && next < count; k++) { var d = list[next++]; if (d) { LoadFix.BoxOn(d); Spread++; } }
                    if (System.Diagnostics.Stopwatch.GetTimestamp() >= end) break;
                }
            }
            catch (Exception ex) { StopOn = false; Lg.W("[클릭 상자] 나눠 켜기 실패 - 한 번에 켬: " + ex.Message); Finish(); return; }
            double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency; if (ms > TopMs) TopMs = ms;
            if (next >= count) list = null;
        }
        internal static void VerifyBegin() { if (!Hold) return; holdPlay = holdStop = false; Finish(); }   // (개발자용) 원래 방식과 비교하기 전에: 켜 둘 것을 켠다. 그 뒤로는 원래대로 간다
        internal static string State() { return "재생 때 안 켜기 " + PlayOn + ", 정지 뒤 나눠 켜기 " + StopOn + ", 켜지 않은 요청 " + Held + ", 나눠 켬 " + Runs + "번 " + Spread + "개(한 프레임 최대 " + TopMs.ToString("F1") + "ms), 눌러서 바로 켬 " + Rushed + ", 남음 " + (list == null ? 0 : count - next); }
    }
}
