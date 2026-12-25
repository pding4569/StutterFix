using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using UnityEngine;

namespace StutterFix
{
    /// <summary>
    /// UMM 은 어느 모드든 로그를 한 줄이라도 남기면 0.5초마다 메인 스레드에서 Log.txt 를 열고 쓰고 닫는다(Logger.WriteBuffers).
    /// HELLO 한 곡에 7번, 합계 18.2ms, 파일 함수 하나가 최장 4.1ms(2026-12-23, tools/iolog). 디스크가 바쁘면 그대로 끊김이 된다.
    /// 곡 중에는 모인 줄을 순서 그대로 다른 스레드가 같은 방법(File.AppendText)으로 쓴다. 곡 밖과 종료 때는 밀린 것을 다 쓴 뒤 원래 함수가 쓴다.
    /// 다른 스레드에서 쓰기가 실패하면 그 줄들을 도로 넣고 원래 함수로 돌아간다(오류 처리는 UMM 의 것 그대로).
    /// </summary>
    internal static class LogFile
    {
        internal static bool Enabled; internal static int Batches, Lines, Waited; internal static double LongestMs;
        private static Harmony harmony; private static List<string> buffer; private static AccessTools.FieldRef<float> timer; private static AccessTools.FieldRef<bool> errors; private static string path;
        private static readonly object gate = new object(); private static readonly Queue<string[]> waiting = new Queue<string[]>();
        private static bool busy, quitting; private static volatile bool failed; private static readonly WaitCallback work = Work;

        internal static void SetEnabled(bool on)
        {
            Enabled = on; if (!on || harmony != null) return;
            try
            {
                var t = typeof(UnityModManagerNet.UnityModManager).GetNestedType("Logger", BindingFlags.Public | BindingFlags.NonPublic); var write = AccessTools.DeclaredMethod(t, "WriteBuffers", Type.EmptyTypes);
                buffer = AccessTools.Field(t, "buffer")?.GetValue(null) as List<string>; path = AccessTools.Field(t, "filepath")?.GetValue(null) as string;
                if (write == null || buffer == null || path == null) { Lg.I("[로그 파일] UMM 로그 함수가 다름, 원래대로 둠"); return; }
                timer = AccessTools.StaticFieldRefAccess<float>(AccessTools.Field(t, "timer")); errors = AccessTools.StaticFieldRefAccess<bool>(AccessTools.Field(t, "hasErrors"));
                harmony = new Harmony("StutterFix.logfile"); quitting = false; Application.quitting += Quitting;
                harmony.Hook(write, prefix: new HarmonyMethod(typeof(LogFile), nameof(Before)));
            }
            catch (Exception e) { Lg.I("[로그 파일] 걸지 못함: " + e.Message); Shutdown(); }
        }
        internal static void Shutdown()
        {
            Enabled = false; if (harmony != null) { harmony.Unhook(harmony.Id); harmony = null; Application.quitting -= Quitting; }
            try { Finish(); } catch { }
        }
        private static void Quitting() { quitting = true; }

        private static bool Before()
        {
            if (!Enabled || failed || quitting || !Hitch.Playing || errors()) { if (busy || failed) Finish(); return true; }
            if (buffer.Count > 0)
            {
                var lines = buffer.ToArray(); buffer.Clear(); Batches++; Lines += lines.Length;
                lock (gate) { waiting.Enqueue(lines); if (!busy) { busy = true; ThreadPool.UnsafeQueueUserWorkItem(work, null); } }
            }
            timer() = 0f; return false;
        }
        // 밀린 것을 다 쓸 때까지 기다린다(곡 밖에서만). 쓰지 못한 줄은 순서대로 도로 앞에 넣는다
        private static void Finish()
        {
            lock (gate)
            {
                if (busy) { Waited++; for (int i = 0; busy && i < 100; i++) Monitor.Wait(gate, 100); if (busy) return; }   // 디스크가 10초 넘게 답이 없으면 기다리지 않는다(그 줄들은 그 스레드가 마저 쓴다)
                if (waiting.Count == 0) { failed = false; return; }
                var back = new List<string>(); while (waiting.Count > 0) back.AddRange(waiting.Dequeue()); buffer.InsertRange(0, back); failed = false;
            }
        }
        private static void Work(object _)
        {
            while (true)
            {
                string[] lines; lock (gate) { if (failed || waiting.Count == 0) { busy = false; Monitor.PulseAll(gate); return; } lines = waiting.Peek(); }
                long from = System.Diagnostics.Stopwatch.GetTimestamp(); bool ok = false;
                try { using (var w = File.AppendText(path)) for (int i = 0; i < lines.Length; i++) w.WriteLine(lines[i]); ok = true; } catch { }
                double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - from) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                lock (gate) { if (ok) waiting.Dequeue(); else failed = true; if (ms > LongestMs) LongestMs = ms; }
            }
        }
        internal static string Status => FormattableString.Invariant($"다른 스레드 쓰기 {Batches}번 {Lines}줄, 최장 {LongestMs:F2}ms, 기다림 {Waited}번{(failed ? ", 실패" : "")}");
    }
}
