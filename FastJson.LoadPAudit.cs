using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace StutterFix
{
    internal static partial class FastJson
    {
        private static bool auditLoadP;
        [ThreadStatic] private static LoadPAudit currentAudit;
        [ThreadStatic] private static LoadPAudit titleAudit;
        private static string lastAudit = "no_sample";

        private sealed class LoadPAudit
        {
            internal string Path;
            internal Request Work;
            internal long Start = Stopwatch.GetTimestamp();
            internal double ReadMs, ParseWaitMs, MainParseMs, DecodeWaitMs;
            internal bool ReadHit, DomHit, EventsHit;
        }

        private static void BeginLoadPAudit(string path)
        {
            if (!auditLoadP) return;
            currentAudit = new LoadPAudit { Path = path, Work = SamePath(pending?.Path, path) ? pending : null };
        }

        private static void BeginTitleAudit(string path)
        {
            if (auditLoadP) titleAudit = new LoadPAudit { Path = path };
        }

        private static void RecordRead(long start, bool hit, string path)
        {
            if (!auditLoadP) return;
            var audit = currentAudit ?? titleAudit;
            if (audit == null || !SamePath(audit.Path, path)) return;
            audit.ReadMs += Elapsed(start);
            audit.ReadHit |= hit;
        }

        private static void RecordParseWait(long start, bool hit, bool loading)
        {
            var audit = loading ? currentAudit : titleAudit;
            if (audit == null) return;
            audit.ParseWaitMs += Elapsed(start);
            audit.DomHit |= hit;
        }

        private static void RecordMainParse(long start)
        {
            var audit = currentAudit ?? titleAudit;
            if (audit != null) audit.MainParseMs += Elapsed(start);
        }

        internal static void RecordDecodeWait(long start, bool hit)
        {
            if (currentAudit == null) return;
            currentAudit.DecodeWaitMs += Elapsed(start);
            currentAudit.EventsHit |= hit;
        }

        private static void EndLoadPAudit(bool loaded, Exception error)
        {
            var audit = currentAudit;
            currentAudit = null;
            if (audit == null) return;
            var work = audit.Work;
            lastAudit = FormattableString.Invariant($"entry={work?.Entry ?? "none"} file={Path.GetFileName(audit.Path)} load_ms={Elapsed(audit.Start):F1} ")
                + FormattableString.Invariant($"read_ms={audit.ReadMs:F1} json_wait_ms={audit.ParseWaitMs:F1} json_main_ms={audit.MainParseMs:F1} event_wait_ms={audit.DecodeWaitMs:F1} ")
                + $"read_hit={audit.ReadHit} dom_hit={audit.DomHit} event_hit={audit.EventsHit} loaded={loaded} "
                + FormattableString.Invariant($"bg_read_ms={work?.ReadMs ?? 0:F1} bg_json_ms={work?.ParseMs ?? 0:F1} bg_event_ms={work?.EventsMs ?? 0:F1} build_why={ParallelDecode.BuildWhy} capture_why={ParallelDecode.CaptureWhy} ")
                + $"chunks={work?.Chunks ?? 0} error={error?.GetType().Name ?? "none"}";
            Lg.I("LOADP " + lastAudit);
        }

        private static void EndTitleAudit(Exception error)
        {
            var title = titleAudit;
            titleAudit = null;
            if (title == null) return;
            Lg.I(FormattableString.Invariant($"LOADP_TITLE file={Path.GetFileName(title.Path)} total_ms={Elapsed(title.Start):F1} read_ms={title.ReadMs:F1} json_wait_ms={title.ParseWaitMs:F1} json_main_ms={title.MainParseMs:F1} read_hit={title.ReadHit} dom_hit={title.DomHit} error={error?.GetType().Name ?? "none"}"));
        }

        private static void ResetLoadPAudit()
        {
            auditLoadP = false;
            currentAudit = null;
            titleAudit = null;
            lastAudit = "no_sample";
            ParallelDecode.Compare = false;
        }

        internal static string LoadPAuditCommand(string command)
        {
            switch (command)
            {
                case "audit on": auditLoadP = true; lastAudit = "no_sample"; break;
                case "audit off": auditLoadP = false; break;
                case "evcheck on": ParallelDecode.Compare = true; break;
                case "evcheck off": ParallelDecode.Compare = false; break;
                case "status": break;
                case "hash":
                    var loaded = ADOBase.customLevel;
                    if (!loaded || loaded.isLoading || loaded.levelData == null) throw new InvalidOperationException("먼저 맵을 연다");
                    var level = loaded.levelData;
                    string content = level.Encode();
                    using (var hash = SHA256.Create())
                        return $"encode_chars={content.Length} sha256={BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(content))).Replace("-", "")}";
                default: throw new ArgumentException("loadp status|audit on|audit off|evcheck on|evcheck off|hash");
            }
            return $"prefetch={WantsPrefetch} audit={auditLoadP} evcheck={ParallelDecode.Compare} " + PrefetchStatus();
        }

        internal static void PrefetchFor(string path) => StartPrefetch(path, "autotest");
        internal static string PrefetchStatus()
        {
            var request = pending;
            return $"entry={request?.Entry ?? "none"} read={request?.Text != null} " +
                $"json={request?.Dom.Task.IsCompleted ?? false} events={request?.Events.Task.IsCompleted ?? false} last={lastAudit}";
        }
    }
}
