#if DEV || AUTOTEST || GPUDECO || DECOBAKE_FIXTURE
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace StutterFix
{
    // Pure snapshot -> immutable tracks. No Unity objects, setters or frame accumulator.
    internal static class DecoBakeCore
    {
        internal static bool ScreenFixedSupported = true;   // 화면 고정 장식을 GPU 가 맡는다(DrawCollapsePolicy.ScreenFixed 와 같이 바뀜)
        internal const int Channels = 16;
        internal const int ScaleX = 5, ScaleY = 6;
        // Stateful clock adapter only; Table.Eval remains a stateless function.
        internal sealed class SongClock
        {
            internal double Time { get; private set; } = double.NaN;
            private double rawLast;
            private bool playingLast;
            internal int Resyncs;
            internal void Reset() { Time = double.NaN; }
            internal double Step(double raw, double tweenDelta, double pitch, double tweenScale, bool playing)
            {
                if (!Finite(raw)) { Reset(); return double.NaN; }
                double delta = tweenScale > 0 ? tweenDelta * pitch / tweenScale : 0;
                double predicted = Time + Math.Max(0, delta);
                if (!playing && !playingLast && Finite(Time) && raw == rawLast) return Time;
                if (!Finite(Time) || playing != playingLast || !playing || !Finite(delta)
                    || Math.Abs(raw - predicted) > .05 || raw - rawLast < -.05)
                { Time = raw; Resyncs++; }
                else Time = Math.Max(Time, predicted + .01 * (raw - predicted));
                rawLast = raw; playingLast = playing;
                return Time;
            }
        }
        internal sealed class SnapshotChangedException : InvalidOperationException { }
        // PrepVfx owns the final ordering; ScrubToTime subsequently removes
        // started effects in place. Preserve membership before yielding.
        internal static T[] CaptureSchedule<T>(IList<T> source, int maximum)
        {
            if (source == null || source.Count > maximum) throw new InvalidOperationException("효과 목록/상한");
            var snapshot = new T[source.Count];
            source.CopyTo(snapshot, 0);
            return snapshot;
        }
        internal static bool SameInstances<T>(IList<T> current, T[] saved, int[] ids, Func<T, int> id) where T : class
        {
            if (saved == null || ids == null || current.Count != saved.Length || ids.Length != saved.Length) return false;
            for (int i = 0; i < saved.Length; i++)
                if (current[i] == null || !ReferenceEquals(current[i], saved[i]) || id(current[i]) != ids[i]) return false;
            return true;
        }
        internal static Decoration[] CloneDecorations(Decoration[] source)
        {
            var copy = new Decoration[source.Length];
            for (int i = 0; i < source.Length; i++) copy[i] = CloneOne(source[i]);
            return copy;
        }
        private static Decoration CloneOne(Decoration d)
        {
            var c = new Decoration { Id = d.Id, Initial = (float[])d.Initial.Clone(), OriginalX = d.OriginalX, OriginalY = d.OriginalY,
                GlobalX = d.GlobalX, GlobalY = d.GlobalY, ScaleUnitsX = d.ScaleUnitsX, ScaleUnitsY = d.ScaleUnitsY };
            if (d.Reasons.Count != 0) foreach (string reason in d.Reasons) c.Reasons.Add(reason);
            return c;
        }
        // A coroutine may resume after seek mutated a list in place. Check BEFORE indexing.
        internal static T SnapshotItem<T>(IList<T> list, int index, int count, int epoch, int currentEpoch)
        {
            if (epoch != currentEpoch || list.Count != count || (uint)index >= (uint)list.Count)
                throw new SnapshotChangedException();
            return list[index];
        }
        // Symmetric derivative within one continuous segment; steps/endpoints/flat spans are NA.
        internal static double Speed(Table table, int d, int channel, double time)
        {
            const double h = .0001;
            var track = table.Tracks[d * Channels + channel];
            int i = Find(track, time);
            if (i < 0 || Find(track, time - h) != i || Find(track, time + h) != i) return double.NaN;
            var s = track[i];
            double end = s.T0 + s.Duration * table.Pitch / table.TweenScale;
            if (s.Duration <= 0 || time - h <= s.T0 || time + h >= end) return double.NaN;
            double speed = Math.Abs((double)Value(s, time + h, table.Pitch, table.TweenScale, table.Ease)
                - Value(s, time - h, table.Pitch, table.TweenScale, table.Ease)) / (2 * h);
            return speed > .000001 ? speed : double.NaN;
        }
        // scrVfxPlus.Update compares this directly with songposition_minusi.
        internal static double ScheduledTime(double startTime, double startEffectOffset) => startTime - startEffectOffset;
        internal static double FitOffset(Func<double, double> loss)
        {
            double offset = 0, best = loss(0), step = .125;
            for (int i = -256; i <= 256; i++) { double candidate = i * step, error = loss(candidate);
                if (error < best) { best = error; offset = candidate; } }
            for (int pass = 0; pass < 3; pass++) { double origin = offset; step /= 10;
                for (int i = -10; i <= 10; i++) { double candidate = Math.Max(-32, Math.Min(32, origin + i * step)), error = loss(candidate);
                    if (error < best) { best = error; offset = candidate; } } }
            return offset;
        }
        internal delegate float EaseFn(int id, float t, float duration, float over, float period);
        internal sealed class Decoration
        {
            internal int Id;
            internal float[] Initial;   // 만드는 쪽이 늘 넣는다
            internal float OriginalX, OriginalY, GlobalX, GlobalY;
            // Sprite bounds * constant scale multipliers. Nominal axis extent, not final rendered pixels.
            internal float ScaleUnitsX = float.NaN, ScaleUnitsY = float.NaN;
            internal readonly HashSet<string> Reasons = new HashSet<string>();
        }
        internal sealed class Event
        {
            internal double T0;
            internal double StartTime, StartEffectOffset;
            internal float AngleOffset;
            internal float Duration, Over, Period;
            internal int Ease, Source;
            internal bool RelativePosition, ResetGlobalOrigin;
            internal int[] Targets;
            // NaN denotes an unused channel, not a value to interpolate.
            internal float[] Values = EmptyValues();
            internal string[] Reasons = Array.Empty<string>();
        }
        internal static bool SameAdoptEvent(Event a, Event b)
        {
            if (a.T0 != b.T0 || a.Duration != b.Duration || a.Ease != b.Ease || a.Over != b.Over || a.Period != b.Period
                || a.RelativePosition != b.RelativePosition || a.ResetGlobalOrigin != b.ResetGlobalOrigin
                || a.Values.Length != b.Values.Length || a.Targets.Length != b.Targets.Length || a.Reasons.Length != b.Reasons.Length) return false;
            for (int i = 0; i < a.Values.Length; i++) if (!a.Values[i].Equals(b.Values[i])) return false;
            for (int i = 0; i < a.Targets.Length; i++) if (a.Targets[i] != b.Targets[i]) return false;
            for (int i = 0; i < a.Reasons.Length; i++) if (a.Reasons[i] != b.Reasons[i]) return false;
            return true; // Source instance ID may change during a same-map seek.
        }
        internal static void ValidateAdoptRemainder(Event[] baseline, Event[] remaining, double now)
        {
            if (!Finite(now)) throw new InvalidOperationException("adopt binding clock");
            int index = 0;
            foreach (var current in remaining)
            {
                while (index < baseline.Length && !SameAdoptEvent(baseline[index], current))
                {
                    if (baseline[index].T0 > now) throw new InvalidOperationException("adopt future schedule changed");
                    index++; // The game removes already-started effects from its scheduled list.
                }
                if (index == baseline.Length) throw new InvalidOperationException("adopt unmatched scheduled effect");
                index++;
            }
            while (index < baseline.Length)
                if (baseline[index++].T0 > now) throw new InvalidOperationException("adopt future effect removed");
        }
        internal struct Segment
        {
            internal double T0;
            internal float Duration, Start, End, Target, Over, Period;
            internal int Ease, Source;
            internal bool Replacement;
            internal bool IsScale;
        }
        internal sealed class Table
        {
            internal Event[] InputEvents; // Diagnostic snapshot only; excluded from track payload.
            internal Decoration[] Decorations;
            internal Segment[][] Tracks;
            internal bool[] Replaced;
            internal int Segments, Events, Supported;
            internal double CompileMs;
            internal long PayloadBytes;
            internal float Pitch, TweenScale;
            internal EaseFn Ease;
            internal float Eval(int d, int channel, double songTime)
            {
                var track = Tracks[d * Channels + channel];
                int index = Find(track, songTime);
                return index < 0 ? Decorations[d].Initial[channel] : Value(track[index], songTime, Pitch, TweenScale, Ease);
            }
        }
        // Benchmark-only scheduler: one cursor per channel, dispatches starts in song-time order.
        // Construction and warm seek are outside measured steady frames. No Unity writes.
        internal sealed class ActiveEvaluator
        {
            private struct Start { internal int Slot, Index; internal double Time; }
            private readonly Table table;
            private readonly Start[] starts;
            private readonly int[] cursor, active, position;
            private int next, count;
            private double last = double.NegativeInfinity;
            internal int Evaluated, Dispatched;
            internal ActiveEvaluator(Table table)
            {
                this.table = table;
                cursor = new int[table.Tracks.Length]; active = new int[cursor.Length]; position = new int[cursor.Length];
                var items = new List<Start>();
                for (int slot = 0; slot < cursor.Length; slot++)
                    for (int i = 0; i < table.Tracks[slot].Length; i++)
                        items.Add(new Start { Slot = slot, Index = i, Time = table.Tracks[slot][i].T0 });
                items.Sort((a, b) => { int c = a.Time.CompareTo(b.Time); if (c != 0) return c;
                    c = a.Slot.CompareTo(b.Slot); return c != 0 ? c : a.Index.CompareTo(b.Index); });
                starts = items.ToArray(); Reset();
            }
            private void Reset() { next = count = 0; last = double.NegativeInfinity;
                for (int i = 0; i < cursor.Length; i++) { cursor[i] = -1; position[i] = -1; } }
            internal double Step(double time, Action<int, float> emit = null)
            {
                if (time < last) Reset();
                last = time; Evaluated = Dispatched = 0;
                while (next < starts.Length && starts[next].Time <= time)
                {
                    var s = starts[next++]; cursor[s.Slot] = s.Index; Dispatched++;
                    if (position[s.Slot] < 0) { position[s.Slot] = count; active[count++] = s.Slot; }
                }
                double sum = 0;
                for (int i = 0; i < count;)
                {
                    int slot = active[i]; var s = table.Tracks[slot][cursor[slot]];
                    float value = Value(s, time, table.Pitch, table.TweenScale, table.Ease);
                    sum += value; emit?.Invoke(slot, value); Evaluated++;
                    if ((time - s.T0) / table.Pitch * table.TweenScale >= s.Duration)
                    { position[slot] = -1; int moved = active[--count]; active[i] = moved; if (i < count) position[moved] = i; }
                    else i++;
                }
                return sum;
            }
        }
        // Shared by the live driver and offline fixtures. No Unity or Rec ownership.
        internal sealed class AdoptState
        {
            internal readonly Table Table;
            internal readonly bool[] Owned;
            internal readonly float[] Last;
            internal bool Enabled = true;
            private readonly ActiveEvaluator active;
            private readonly Action<int, float> receive;
            private Action<int, float> writer;
            private double lastTime = double.NaN;
            internal AdoptState(Table table)
            {
                Table = table; Owned = new bool[table.Decorations.Length]; Last = new float[table.Tracks.Length];
                for (int d = 0; d < Owned.Length; d++) Owned[d] = table.Decorations[d].Reasons.Count == 0;
                for (int s = 0; s < Last.Length; s++) Last[s] = float.NaN;
                active = new ActiveEvaluator(table); receive = Receive;
            }
            private void Receive(int slot, float value)
            {
                if (!Owned[slot / Channels]) return;
                if (!Finite(value)) throw new InvalidOperationException("adopt nonfinite slot=" + slot);
                if (Last[slot] == value) return;
                writer(slot, value); Last[slot] = value;
            }
            internal void Step(double time, bool resync, Action<int, float> write)
            {
                if (!Enabled) return;
                if (!Finite(time)) throw new InvalidOperationException("adopt clock nonfinite");
                lastTime = time;
                writer = write;
                try
                {
                    if (resync)
                        for (int d = 0; d < Owned.Length; d++) if (Owned[d])
                            for (int c = 0; c < Channels; c++)
                            {
                                int slot = d * Channels + c;
                                // A seek may have overwritten the live fields despite an identical cached value.
                                Last[slot] = float.NaN; Receive(slot, Table.Eval(d, c, time));
                            }
                    active.Step(time, receive);
                }
                finally { writer = null; }
            }
            internal void Stop(double time, Action<int, float> write)
            {
                Enabled = false; // Stop suppression even if a recovery setter throws.
                if (!Finite(time)) time = Finite(lastTime) ? lastTime : 0;
                Exception first = null;
                for (int d = 0; d < Owned.Length; d++) if (Owned[d])
                    for (int c = 0; c < Channels; c++)
                    {
                        int slot = d * Channels + c; var track = Table.Tracks[slot]; int i = Find(track, time);
                        // Resync current state, completing every in-flight channel as Kill(true) does.
                        float v = i < 0 ? Table.Decorations[d].Initial[c] : track[i].End;
                        try { if (!Finite(v)) throw new InvalidOperationException("adopt recovery nonfinite"); write(slot, v); Last[slot] = v; }
                        catch (Exception e) { if (first == null) first = e; }
                    }
                if (first != null) throw new InvalidOperationException("adopt recovery setter", first);
            }
        }
        internal static float[] EmptyValues()
        {
            var v = new float[Channels]; for (int i = 0; i < v.Length; i++) v[i] = float.NaN; return v;
        }
        internal static int Find(Segment[] track, double time)
        {
            int lo = 0, hi = track.Length;
            while (lo < hi) { int mid = lo + (hi - lo) / 2; if (track[mid].T0 <= time) lo = mid + 1; else hi = mid; }
            return lo - 1; // Last event at an identical T0 wins, in PrepVfx enumeration order.
        }
        internal static float Value(Segment s, double time, float pitch, float scale, EaseFn ease)
        {
            if (s.Duration == 0) return s.End;
            float t = (float)((time - s.T0) / pitch * scale);
            if (t >= s.Duration) return s.End;
            if (t <= 0) return s.Start;
            return s.Start + ((s.IsScale ? s.Target : s.End) - s.Start) * ease(s.Ease, t, s.Duration, s.Over, s.Period);
        }
        internal static void CopyScale(Event e, bool used, float scalar, float x, float y)
        {
            if (!used) return;
            // Legacy scalar is already decoded; modern Vector2 was divided by 100 in Decode.
            e.Values[ScaleX] = float.IsNaN(scalar) ? x : scalar;
            e.Values[ScaleY] = float.IsNaN(scalar) ? y : scalar;
            // relativeTo only affects position. There is no relative scale branch or SetRelative call.
        }
        internal static bool Finite(double x) { return !double.IsNaN(x) && !double.IsInfinity(x); }
        internal static string PlacementReason(string placement, bool stickToFloor)
        {
            // 화면 고정(Camera·CameraAspect)은 GPU 가 프레임마다 카메라 값으로 계산한다(GpuDeco.compute ParallaxWorld). 끄면 예전처럼 거부.
            if ((placement == "Camera" || placement == "CameraAspect") && !ScreenFixedSupported) return "Camera-동적 화면 투영";
            if (placement == "Tile" && stickToFloor) return "Tile-동적 바닥 추종";
            return placement == "Global" || placement == "Tile" || (ScreenFixedSupported && (placement == "Camera" || placement == "CameraAspect")) ? null : "초기 배치 미지원";
        }
        internal static string MovementReason(string placement, bool used)
        {
            if (!used || placement == "Global" || placement == "LastPosition") return null;
            if (placement == "Tile") return "Tile-동적 효과 시점 재배치";
            if (placement == "Camera" || placement == "CameraAspect") return "Camera-동적 배치 변경";
            return "Global 이외 배치 변경";
        }
        // 표 만들기 빠른 길(2026-12-23): 장식끼리는 서로 영향을 주지 않으므로 장식 번호 범위로 나눠 여러 코어로 굽는다. 구간 수를 먼저 세어
        // 배열을 정확한 크기로 한 번만 잡는다(List 를 키우며 버리는 것과 ToArray 사본이 없다). 식과 순서는 Compile 과 같다.
        internal static bool FastCompile = true, CompareCompile = false;
        internal static long CompareRuns, CompareDifferent;
        internal static Table Bake(Decoration[] source, Event[] events, float pitch, float tweenScale, EaseFn ease, CancellationToken cancel)
        {
            if (!FastCompile) return Compile(CloneDecorations(source), events, pitch, tweenScale, ease, cancel);
            var fast = CompileFast(source, events, pitch, tweenScale, ease, cancel);
            if (CompareCompile)
            {
                var slow = Compile(CloneDecorations(source), events, pitch, tweenScale, ease, cancel);
                System.Threading.Interlocked.Increment(ref CompareRuns);
                string why = Difference(slow, fast); if (why != null) System.Threading.Interlocked.Increment(ref CompareDifferent);
                CompareNote = "[GPU 장식] 표 대조: 장식 " + slow.Decorations.Length + "개, 구간 " + slow.Segments + "개, " + (why ?? "다름 0") + " (원래 " + slow.CompileMs.ToString("F0") + "ms, 새 길 " + fast.CompileMs.ToString("F0") + "ms)";
            }
            return fast;
        }
        internal static string CompareNote;
        private static string Difference(Table a, Table b)
        {
            if (a.Segments != b.Segments || a.Supported != b.Supported || a.Events != b.Events || a.PayloadBytes != b.PayloadBytes || a.Tracks.Length != b.Tracks.Length) return "합계 다름";
            for (int i = 0; i < a.Decorations.Length; i++)
            {
                if (a.Replaced[i] != b.Replaced[i]) return "교체 표시 다름 " + i;
                var x = a.Decorations[i]; var y = b.Decorations[i];
                if (x.Id != y.Id || !System.Linq.Enumerable.SequenceEqual(x.Reasons, y.Reasons) || !System.Linq.Enumerable.SequenceEqual(x.Initial, y.Initial)
                    || x.OriginalX != y.OriginalX || x.OriginalY != y.OriginalY || x.GlobalX != y.GlobalX || x.GlobalY != y.GlobalY
                    || !x.ScaleUnitsX.Equals(y.ScaleUnitsX) || !x.ScaleUnitsY.Equals(y.ScaleUnitsY)) return "장식 다름 " + i;
            }
            for (int i = 0; i < a.Tracks.Length; i++)
            {
                var x = a.Tracks[i]; var y = b.Tracks[i]; if (x.Length != y.Length) return "구간 수 다름 " + i;
                for (int k = 0; k < x.Length; k++) if (!x[k].Equals(y[k])) return "구간 다름 " + i + "/" + k;
            }
            return null;
        }
        private static Table CompileFast(Decoration[] source, Event[] events, float pitch, float tweenScale, EaseFn ease, CancellationToken cancel)
        {
            if (!Finite(pitch) || pitch <= 0 || !Finite(tweenScale) || tweenScale <= 0 || ease == null) throw new ArgumentException("clock/ease");
            var sw = Stopwatch.StartNew();
            int count = source.Length; var decorations = new Decoration[count];
            var result = new Table { InputEvents = events, Decorations = decorations, Events = events.Length, Pitch = pitch, TweenScale = tweenScale,
                Ease = ease, Replaced = new bool[count], Tracks = new Segment[count * Channels][] };
            double previous = double.NegativeInfinity; bool anyReason = false;
            foreach (var e in events)
            {
                if (!Finite(e.T0) || e.T0 < previous) throw new ArgumentException("unsorted/invalid event time");
                previous = e.T0; if (e.Reasons.Length != 0 || !Finite(e.Duration) || e.Duration < 0) anyReason = true;
            }
            int parts = Math.Max(1, Math.Min(4, Math.Min(Environment.ProcessorCount - 1, count / 256)));
            var segments = new long[parts]; var supported = new int[parts];
            // 값의 양은 장식마다 크게 다르다: 대상 참조 수가 비슷하게 나뉘도록 자른다
            var weight = new int[count]; long total = 0;
            foreach (var e in events) { foreach (int d in e.Targets) weight[d]++; total += e.Targets.Length; }
            var cut = new int[parts + 1]; { long acc = 0; int p = 1; for (int d = 0; d < count && p < parts; d++) { acc += weight[d] * 4L + 1; while (p < parts && acc >= (total * 4 + count) * p / parts) cut[p++] = d + 1; } for (; p < parts; p++) cut[p] = count; cut[parts] = count; }
            void Part(int part)
            {
                int lo = cut[part], hi = cut[part + 1]; if (lo >= hi) return;
                for (int d = lo; d < hi; d++) decorations[d] = CloneOne(source[d]);
                if (anyReason)
                    foreach (var e in events)
                    {
                        bool bad = !Finite(e.Duration) || e.Duration < 0; if (e.Reasons.Length == 0 && !bad) continue;
                        cancel.ThrowIfCancellationRequested();
                        foreach (int d in e.Targets)
                        {
                            if (d < lo || d >= hi) continue;
                            foreach (string reason in e.Reasons) decorations[d].Reasons.Add(reason);
                            if (bad) decorations[d].Reasons.Add("길이 비유한/음수");
                        }
                    }
                int slots = (hi - lo) * Channels, first = lo * Channels; var need = new int[slots]; var tracks = result.Tracks; var skip = new bool[hi - lo];
                for (int d = lo; d < hi; d++) skip[d - lo] = decorations[d].Reasons.Count != 0;
                foreach (var e in events)
                    foreach (int d in e.Targets)
                    {
                        if (d < lo || d >= hi || skip[d - lo]) continue; int slot = d * Channels - first; var values = e.Values;
                        for (int c = 0; c < Channels; c++) if (!float.IsNaN(values[c])) need[slot + c]++;
                    }
                for (int s = 0; s < slots; s++) tracks[first + s] = need[s] == 0 ? Array.Empty<Segment>() : new Segment[need[s]];
                Array.Clear(need, 0, slots); var globalOrigin = new bool[hi - lo];
                foreach (var e in events)
                {
                    cancel.ThrowIfCancellationRequested();
                    foreach (int d in e.Targets)
                    {
                        if (d < lo || d >= hi || skip[d - lo]) continue;
                        var dec = decorations[d]; if (e.ResetGlobalOrigin) globalOrigin[d - lo] = true;
                        for (int c = 0; c < Channels; c++)
                        {
                            float target = e.Values[c]; if (float.IsNaN(target)) continue;
                            if (!Finite(target)) throw new ArgumentException("nonfinite target");
                            int slot = d * Channels + c, n = need[slot - first]; var list = tracks[slot];
                            float current = n == 0 ? dec.Initial[c] : Value(list[n - 1], e.T0, pitch, tweenScale, ease);
                            if (c < 2) target += e.RelativePosition ? current : globalOrigin[d - lo]
                                ? (c == 0 ? dec.GlobalX : dec.GlobalY) : (c == 0 ? dec.OriginalX : dec.OriginalY);
                            bool replacement = n != 0 && list[n - 1].Duration > 0 && (e.T0 - list[n - 1].T0) / pitch * tweenScale < list[n - 1].Duration;
                            float start = n == 0 ? current : list[n - 1].End;
                            bool isScale = c == ScaleX || c == ScaleY || c == 12 || c == 13;
                            float end = isScale ? start + (target - start) * ease(e.Ease,
                                e.Duration == 0 ? 1 : e.Duration, e.Duration == 0 ? 1 : e.Duration, e.Over, e.Period) : target;
                            if (isScale && (!Finite(target - start) || !Finite(end)))
                            { dec.Reasons.Add("크기 산술 비유한"); skip[d - lo] = true; break; }
                            list[n] = new Segment { T0 = e.T0, Duration = e.Duration, Start = start, End = end, Target = target, IsScale = isScale,
                                Ease = e.Ease, Over = e.Over, Period = e.Period, Source = e.Source, Replacement = replacement };
                            need[slot - first] = n + 1; if (replacement) result.Replaced[d] = true;
                        }
                    }
                }
                long sum = 0; int good = 0;
                for (int d = lo; d < hi; d++)
                {
                    int slot = d * Channels;
                    if (decorations[d].Reasons.Count != 0) { for (int c = 0; c < Channels; c++) tracks[slot + c] = Array.Empty<Segment>(); continue; }
                    good++; for (int c = 0; c < Channels; c++) sum += tracks[slot + c].Length;
                }
                segments[part] = sum; supported[part] = good;
            }
            if (parts == 1) Part(0);
            else
            {
                var tasks = new System.Threading.Tasks.Task[parts - 1];
                for (int i = 1; i < parts; i++) { int part = i; tasks[i - 1] = System.Threading.Tasks.Task.Run(() => Part(part)); }
                Exception own = null; try { Part(0); } catch (Exception ex) { own = ex; }
                try { System.Threading.Tasks.Task.WaitAll(tasks); } catch (AggregateException ex) { if (own == null) own = ex.GetBaseException(); }
                if (own != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(own).Throw();
            }
            for (int i = 0; i < parts; i++) { result.Segments += (int)segments[i]; result.Supported += supported[i]; }
            result.PayloadBytes = result.Segments * 48L + result.Tracks.Length * (long)IntPtr.Size + count * (Channels * 4L + 32);
            result.CompileMs = sw.Elapsed.TotalMilliseconds;
            return result;
        }
        internal static Table Compile(Decoration[] decorations, Event[] events, float pitch, float tweenScale, EaseFn ease, CancellationToken cancel)
        {
            if (!Finite(pitch) || pitch <= 0 || !Finite(tweenScale) || tweenScale <= 0 || ease == null) throw new ArgumentException("clock/ease");
            var sw = Stopwatch.StartNew();
            var lists = new List<Segment>[decorations.Length * Channels];
            var globalOrigin = new bool[decorations.Length];
            var result = new Table { InputEvents = events, Decorations = decorations, Events = events.Length, Pitch = pitch, TweenScale = tweenScale,
                Ease = ease, Replaced = new bool[decorations.Length], Tracks = new Segment[lists.Length][] };
            // Propagate every exclusion before compiling anything: one unsupported branch excludes the entire decoration.
            double previous = double.NegativeInfinity;
            foreach (var e in events)
            {
                cancel.ThrowIfCancellationRequested();
                if (!Finite(e.T0) || e.T0 < previous) throw new ArgumentException("unsorted/invalid event time");
                previous = e.T0;
                foreach (int d in e.Targets) {
                    cancel.ThrowIfCancellationRequested();
                    foreach (string reason in e.Reasons) decorations[d].Reasons.Add(reason);
                    if (!Finite(e.Duration) || e.Duration < 0) decorations[d].Reasons.Add("길이 비유한/음수");
                }
            }
            foreach (var e in events)
            {
                cancel.ThrowIfCancellationRequested();
                foreach (int d in e.Targets)
                {
                    cancel.ThrowIfCancellationRequested();
                    var dec = decorations[d]; if (dec.Reasons.Count != 0) continue;
                    // SetPlacementType precedes forceDontTweenMovement/positionUsed checks.
                    // Once explicit Global resets startPos, omitted relativeTo retains that origin.
                    if (e.ResetGlobalOrigin) globalOrigin[d] = true;
                    for (int c = 0; c < Channels; c++)
                    {
                        float target = e.Values[c]; if (float.IsNaN(target)) continue;
                        if (!Finite(target)) throw new ArgumentException("nonfinite target");
                        int slot = d * Channels + c;
                        var list = lists[slot] ?? (lists[slot] = new List<Segment>());
                        float current = list.Count == 0 ? dec.Initial[c] : Value(list[list.Count - 1], e.T0, pitch, tweenScale, ease);
                        // Relative target is captured BEFORE Kill(true); start is read AFTER completion.
                        if (c < 2) target += e.RelativePosition ? current : globalOrigin[d]
                            ? (c == 0 ? dec.GlobalX : dec.GlobalY) : (c == 0 ? dec.OriginalX : dec.OriginalY);
                        bool replacement = list.Count != 0 && list[list.Count - 1].Duration > 0
                            && (e.T0 - list[list.Count - 1].T0) / pitch * tweenScale < list[list.Count - 1].Duration;
                        float start = list.Count == 0 ? current : list[list.Count - 1].End;
                        bool isScale = c == ScaleX || c == ScaleY || c == 12 || c == 13;
                        // Scale and parallax have no OnComplete setter: retain plugin arithmetic at the endpoint.
                        // ZeroTween's zero-duration proxy evaluates ease at time=duration=1.
                        float end = isScale ? start + (target - start) * ease(e.Ease,
                            e.Duration == 0 ? 1 : e.Duration, e.Duration == 0 ? 1 : e.Duration, e.Over, e.Period) : target;
                        if (isScale && (!Finite(target - start) || !Finite(end)))
                        { dec.Reasons.Add("크기 산술 비유한"); break; }
                        list.Add(new Segment { T0 = e.T0, Duration = e.Duration, Start = start, End = end, Target = target, IsScale = isScale,
                            Ease = e.Ease, Over = e.Over, Period = e.Period, Source = e.Source, Replacement = replacement });
                        result.Replaced[d] |= replacement; result.Segments++;
                    }
                }
            }
            // A computed scale failure also excludes this decoration's earlier/other channels.
            for (int d = 0; d < decorations.Length; d++)
                if (decorations[d].Reasons.Count != 0)
                    for (int c = 0; c < Channels; c++)
                    {
                        int slot = d * Channels + c;
                        result.Segments -= lists[slot]?.Count ?? 0; lists[slot] = null;
                    }
            for (int i = 0; i < lists.Length; i++) { cancel.ThrowIfCancellationRequested(); result.Tracks[i] = lists[i]?.ToArray() ?? Array.Empty<Segment>(); }
            foreach (var d in decorations) if (d.Reasons.Count == 0) result.Supported++;
            // Managed array/object headers, temporary lists, input snapshots and GC are measured separately by caller.
            result.PayloadBytes = result.Segments * 48L + lists.Length * (long)IntPtr.Size + decorations.Length * (Channels * 4L + 32);
            result.CompileMs = sw.Elapsed.TotalMilliseconds;
            return result;
        }
    }
}
#endif
