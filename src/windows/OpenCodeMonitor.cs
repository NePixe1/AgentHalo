using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace CodexHalo
{
    internal static class OpenCodePluginConfigurator
    {
        internal static string Configure(string home = null)
        {
            home = home ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string config = Environment.GetEnvironmentVariable("OPENCODE_CONFIG_DIR");
            if (String.IsNullOrWhiteSpace(config))
            {
                string xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
                config = Path.Combine(String.IsNullOrWhiteSpace(xdg) ? Path.Combine(home, ".config") : xdg, "opencode");
            }
            string path = Path.Combine(config, "plugins", "agent-halo-status.js");
            try
            {
                using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("AgentHalo.OpenCodeStatusPlugin"))
                using (StreamReader reader = new StreamReader(stream, Encoding.UTF8))
                {
                    string source = reader.ReadToEnd();
                    if (File.Exists(path) && File.ReadAllText(path) == source) return path;
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    string temp = path + ".tmp";
                    File.WriteAllText(temp, source, new UTF8Encoding(false));
                    if (File.Exists(path)) File.Replace(temp, path, null);
                    else File.Move(temp, path);
                }
                return path;
            }
            catch (Exception ex) { SettingsStorage.Log("OpenCode plugin: " + ex.Message); return null; }
        }
    }

    internal sealed class OpenCodeMonitor
    {
        private readonly string root;
        private readonly string sessionDatabase;
        private static readonly DateTime UnixEpoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private readonly JavaScriptSerializer json = new JavaScriptSerializer();
        private readonly DateTime launched = DateTime.UtcNow;
        private DateTime nextPoll;
        private List<SessionSnapshot> sessions = new List<SessionSnapshot>();
        private Dictionary<string, int> pids = new Dictionary<string, int>();
        private Task<ScanResult> pending;
        private bool processPresent;
        private int desktopPid;
        private sealed class ScanResult
        {
            internal List<SessionSnapshot> Sessions = new List<SessionSnapshot>();
            internal Dictionary<string, int> Pids = new Dictionary<string, int>();
            internal bool Present;
            internal bool ProcessPresent;
            internal int DesktopPid;
        }
        internal bool Present { get; private set; }
        internal OpenCodeMonitor(string home = null)
        {
            home = home ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            root = Path.Combine(home, ".agent-halo", "cache", "opencode");
            string dataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
            sessionDatabase = Path.Combine(String.IsNullOrWhiteSpace(dataHome) ? Path.Combine(home, ".local", "share") : dataHome,
                "opencode", "opencode.db");
        }
        internal void Refresh()
        {
            DateTime now = DateTime.UtcNow;
            if (pending != null)
            {
                if (!pending.IsCompleted) return;
                if (!pending.IsFaulted)
                {
                    sessions = pending.Result.Sessions;
                    pids = pending.Result.Pids;
                    Present = pending.Result.Present;
                    processPresent = pending.Result.ProcessPresent;
                    desktopPid = pending.Result.DesktopPid;
                }
                else { Present = false; processPresent = false; desktopPid = 0; sessions.Clear(); pids.Clear(); }
                pending = null;
            }
            if (now < nextPoll) return;
            nextPoll = now.AddMilliseconds(500);
            pending = Task.Run(() => Scan(now));
        }
        private ScanResult Scan(DateTime now)
        {
            var result = new ScanResult();
            // Process presence proves only that OpenCode is running, not its task state.
            foreach (string name in new[] { "opencode", "opencode-cli" })
            foreach (Process process in Process.GetProcessesByName(name))
            {
                using (process)
                {
                    result.ProcessPresent = true;
                    try
                    {
                        if (String.Equals(process.ProcessName, "OpenCode", StringComparison.OrdinalIgnoreCase) &&
                            process.MainWindowHandle != IntPtr.Zero) result.DesktopPid = process.Id;
                    }
                    catch (InvalidOperationException) { }
                }
            }
            var next = new List<SessionSnapshot>();
            using (var db = new CodexSQLiteLogStore(sessionDatabase))
            if (Directory.Exists(root)) foreach (string file in Directory.EnumerateFiles(root, "*.json")
                .OrderByDescending(File.GetLastWriteTimeUtc).Take(128))
            {
                try
                {
                    var info = new FileInfo(file);
                    if (info.Length > 1048576 || (now - info.LastWriteTimeUtc).TotalSeconds > 15) continue;
                    var data = json.DeserializeObject(File.ReadAllText(file)) as Dictionary<string, object>;
                    if (data == null || Num(data, "version") != 1) continue;
                    int pid = (int)Num(data, "pid");
                    DateTime processStart;
                    if (!TryGetLiveProcessStartTime(pid, out processStart) ||
                        Math.Abs((processStart - Date(data, "startedAt")).TotalSeconds) > 5) continue;
                    if (Math.Abs((now - Date(data, "timestamp")).TotalSeconds) > 15) continue;
                    result.Present = true;
                    foreach (SessionSnapshot s in Parse(data, now,
                        (row, since, form) => ReadWaitEvidence(db, row, since, form)))
                    {
                        // A saved completion before this launch is standby, not a new alert.
                        if (s.State == HaloState.Done && (s.CompletedUtc < launched ||
                            !HaloWindow.IsHookActivitySessionVisible(s, now, true)))
                        { s.State = HaloState.Idle; s.CompletedUtc = DateTime.MinValue; }
                        next.Add(s); result.Pids[s.ThreadId] = pid;
                    }
                }
                catch (Exception) { /* A concurrent atomic replacement or exited process is retried next poll. */ }
            }
            result.Sessions = next.GroupBy(s => s.ThreadId).Select(g => g.OrderByDescending(s => s.LastEventUtc).First()).ToList();
            return result;
        }
        internal int HostPid()
        {
            var first = sessions.OrderBy(s => CodexSessionMonitor.StatePriority(s.State)).ThenByDescending(s => s.LastEventUtc).FirstOrDefault();
            int pid;
            return first != null && pids.TryGetValue(first.ThreadId, out pid) ? pid : desktopPid;
        }
        internal static bool TryGetLiveProcessStartTime(int pid, out DateTime started)
        {
            return WindowsProcessProbe.TryGetLiveStartTime(pid, out started);
        }
        internal AggregateSnapshot Aggregate(bool paused)
        {
            if (!paused) Refresh();
            return BuildAggregate(sessions, Present, paused, DateTime.UtcNow, processPresent);
        }
        internal AggregateSnapshot ReadBackgroundAttention()
        {
            bool fresh = AttentionAutoSwitch.HasFreshResult(pending, nextPoll, DateTime.UtcNow);
            var observation = Aggregate(false);
            return fresh ? observation : null;
        }
        internal int WriteSnapshot(string path)
        {
            DateTime now = DateTime.UtcNow;
            var scan = Scan(now);
            var state = BuildAggregate(scan.Sessions, scan.Present, false, now, scan.ProcessPresent);
            File.WriteAllText(path, json.Serialize(new { state = state.Label,
                sessions = state.Sessions.Select(s => new { state = s.State.ToString(), evidence = s.EvidenceKind, at = s.LastEventUtc }) }));
            return 0;
        }
        internal static AggregateSnapshot BuildAggregate(List<SessionSnapshot> source, bool present, bool paused, DateTime now, bool processPresent = false)
        {
            var ordered = present ? source.OrderBy(s => CodexSessionMonitor.StatePriority(s.State)).ThenByDescending(s => s.LastEventUtc).ToList() : new List<SessionSnapshot>();
            var result = new AggregateSnapshot { FocusedAgent = AgentKind.OpenCode, Sessions = ordered,
                State = HaloState.Idle, Label = "OFFLINE", Detail = L10n.Instance["status.offline_opencode"] };
            if (paused) { result.Label = "PAUSED"; result.Detail = "Monitoring paused"; return result; }
            if (!present && processPresent)
            {
                result.Label = "CONNECTING";
                result.Detail = L10n.Instance["status.connecting_opencode"];
                return result;
            }
            if (!present) return result;
            var primary = ordered.FirstOrDefault();
            bool standby = primary == null || primary.State == HaloState.Idle ||
                (primary.State == HaloState.Done && !HaloWindow.IsHookActivitySessionVisible(primary, now, true));
            result.State = standby ? HaloState.Done : primary.State;
            result.Label = standby ? "STANDBY" : CodexSessionMonitor.StateLabel(result.State);
            result.Detail = standby ? L10n.Instance["status.standby_opencode"] : primary.Action;
            result.Presence = standby ? AgentPresenceState.Standby : AgentPresenceState.Active;
            return result;
        }
        internal static List<SessionSnapshot> Parse(Dictionary<string, object> data, DateTime? now = null,
            Func<Dictionary<string, object>, DateTime, bool, WaitEvidence> readWait = null)
        {
            var result = new List<SessionSnapshot>();
            object raw;
            var rows = data.TryGetValue("sessions", out raw) ? raw as IEnumerable : null;
            if (rows == null) return result;
            var map = new Dictionary<string, Dictionary<string, object>>();
            foreach (object row in rows)
            {
                var d = row as Dictionary<string, object>;
                if (d != null && Text(d, "id") != "") map[Text(d, "id")] = d;
            }
            foreach (var d in map.Values)
            {
                string state = Text(d, "state");
                string evidence = Text(d, "event");
                DateTime updated = Date(d, "updatedAt");
                if (state == "attention") state = ResolveAttention(d, evidence, updated, now ?? DateTime.UtcNow, readWait);
                bool child = Text(d, "parentID") != "";
                // Child completion never completes the root. Child attention must remain visible.
                if (child && state != "attention") continue;
                var s = new SessionSnapshot { Agent = AgentKind.OpenCode, ThreadId = Text(d, "id"),
                    ProjectName = Text(d, "title"), WorkingDirectory = Text(d, "directory"),
                    LastEventUtc = updated, CompletedUtc = Date(d, "completedAt"),
                    ModelName = Text(d, "model"), ModelProvider = Text(d, "provider"),
                    TurnInputTokens = Num(d, "input"), TurnOutputTokens = Num(d, "output"),
                    TurnCachedInputTokens = Num(d, "cacheRead"), ContextInputTokens = Num(d, "context"),
                    ContextWindowTokens = Num(d, "contextWindow"), EvidenceKind = evidence,
                    EvidenceSource = AgentEvidenceSource.OpenCodePlugin };
                if (s.ProjectName == "") s.ProjectName = Path.GetFileName(s.WorkingDirectory.TrimEnd('\\', '/'));
                switch (state)
                {
                    case "thinking": s.State = HaloState.Thinking; s.Action = "Thinking"; break;
                    case "working": s.State = HaloState.Working; s.Action = s.EvidenceKind == "context.compacting" ? "Compressing context" : "Using tools"; break;
                    case "attention": s.State = HaloState.Attention; s.Action = "Awaiting permission or input"; break;
                    case "error": s.State = HaloState.Error; s.Action = L10n.Instance["status.error"]; break;
                    case "done": s.State = HaloState.Done; s.Action = "Complete"; break;
                    default: s.State = HaloState.Idle; s.Action = "Ready"; break;
                }
                s.Active = s.State == HaloState.Thinking || s.State == HaloState.Working || s.State == HaloState.Attention;
                result.Add(s);
            }
            return result;
        }
        internal sealed class WaitEvidence
        {
            internal bool Running;
            internal bool EndedSinceRequest;
            internal string ToolState;
        }

        internal static WaitEvidence ReadWaitEvidence(CodexSQLiteLogStore db, Dictionary<string, object> row, DateTime since, bool form)
        {
            string id = Text(row, "id"), toolId = Text(row, "waitToolId"), messageId = Text(row, "waitMessageId");
            if (String.IsNullOrEmpty(id) || id.Length > 160 || since < UnixEpoch) return null;
            long sinceMs = (long)(since - UnixEpoch).TotalMilliseconds;
            string stateQuery = "''";
            // An explicitly unbound call must be reconciled by the form list.
            bool unbound = row.ContainsKey("waitMessageId") && (toolId.Length == 0 || messageId.Length == 0);
            if (form && !unbound && messageId.Length <= 160 && toolId.Length <= 160)
            {
                // Older plugin snapshots omit the call ID. Only a question tool
                // that just started in the same session can corroborate them.
                bool matchId = !String.IsNullOrEmpty(toolId);
                string toolMatch = matchId
                    ? "(p.call_id=" + SqlText(toolId) + " OR json_extract(p.data,'$.id')=" + SqlText(toolId) + ")"
                    : "json_extract(p.data,'$.name')='question'";
                if (matchId && !String.IsNullOrEmpty(messageId)) toolMatch += " AND p.message_id=" + SqlText(messageId);
                // Older snapshots may match multiple calls; none is authoritative.
                stateQuery = "(SELECT CASE WHEN count(*)=1 THEN max(json_extract(p.data,'$.state.status')) END FROM session_part p" +
                    " WHERE p.session_id=s.id AND p.type='tool' AND " + toolMatch +
                    " AND p.time_created BETWEEN " + (sinceMs - (matchId ? 300000 : 5000)).ToString(CultureInfo.InvariantCulture) +
                    " AND " + (sinceMs + 750).ToString(CultureInfo.InvariantCulture) + ")";
            }
            var result = db.QueryRows("SELECT s.id,s.time_suspended,s.time_idle," + stateQuery +
                " FROM session_v2 s WHERE s.id=" + SqlText(id) + " LIMIT 1", 4).FirstOrDefault();
            if (result == null) return null;
            long busy, idle;
            Int64.TryParse(result[1], out busy);
            Int64.TryParse(result[2], out idle);
            return new WaitEvidence { Running = busy > idle, EndedSinceRequest = idle >= sinceMs, ToolState = result[3] };
        }

        private static string SqlText(string value) { return "'" + value.Replace("'", "''") + "'"; }

        private static string ResolveAttention(Dictionary<string, object> row, string evidence, DateTime updated, DateTime now,
            Func<Dictionary<string, object>, DateTime, bool, WaitEvidence> readWait)
        {
            string kind = Text(row, "waitKind");
            bool form = kind == "form" || (kind == "" && evidence == "form.created");
            DateTime since = Date(row, "waitSince");
            if (since == DateTime.MinValue) since = updated;
            WaitEvidence live = readWait == null ? null : readWait(row, since, form);
            string fallback = Text(row, "fallbackState");
            if (fallback != "working" && fallback != "thinking" && fallback != "idle")
                fallback = live != null && live.Running ? "working" : "idle";
            if (live != null && live.EndedSinceRequest) return live.Running ? fallback : "idle";
            // Avoid flashing purple for requests the desktop auto-approves.
            if (since > now.AddMilliseconds(-1250)) return fallback;
            if (!form) return "attention";
            if (live != null && (live.ToolState == "completed" || live.ToolState == "error" || live.ToolState == "failed"))
                return fallback;
            if (Date(row, "formVerifiedAt") >= now.AddSeconds(-15) ||
                (live != null && live.Running && live.ToolState == "running")) return "attention";
            return fallback;
        }
        private static string Text(Dictionary<string, object> d, string key) { object v; return d.TryGetValue(key, out v) && v != null ? Convert.ToString(v) : ""; }
        private static long Num(Dictionary<string, object> d, string key) { long v; return Int64.TryParse(Text(d, key), out v) ? Math.Max(0, v) : 0; }
        private static DateTime Date(Dictionary<string, object> d, string key) { DateTime v; return DateTime.TryParse(Text(d, key), null, System.Globalization.DateTimeStyles.RoundtripKind, out v) ? v.ToUniversalTime() : DateTime.MinValue; }
    }
}
