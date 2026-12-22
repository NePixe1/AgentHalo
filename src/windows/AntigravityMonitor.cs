using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace CodexHalo
{
    internal sealed class AntigravityMonitor
    {
        private readonly string root;
        private readonly string hookLog;
        private readonly JavaScriptSerializer json = new JavaScriptSerializer();
        private readonly Dictionary<string, AntigravityHook.Record> hooks = new Dictionary<string, AntigravityHook.Record>();
        private readonly Dictionary<string, string> models = new Dictionary<string, string>();
        private readonly Dictionary<string, AntigravityHook.Record> pendingTools = new Dictionary<string, AntigravityHook.Record>();
        private readonly HashSet<string> active = new HashSet<string>();
        private readonly Dictionary<string, DateTime> completions = new Dictionary<string, DateTime>();
        private DateTime logStamp;
        private long logLength = -1;
        private int observedPid;
        private DateTime nextPoll;
        private Task<Observation> pending;
        private Observation current = new Observation();

        private sealed class Observation
        {
            internal int Pid;
            internal List<SessionSnapshot> Sessions = new List<SessionSnapshot>();
        }

        internal AntigravityMonitor()
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            root = Path.Combine(home, ".gemini", "antigravity");
            hookLog = AntigravityHook.LogPath(home);
        }

        internal int HostPid() { return current.Pid; }

        internal AggregateSnapshot Aggregate(bool paused)
        {
            if (pending != null && pending.IsCompleted)
            {
                if (pending.Status == TaskStatus.RanToCompletion) current = pending.Result;
                pending = null;
            }
            DateTime now = DateTime.UtcNow;
            if (!paused && pending == null && now >= nextPoll)
            {
                nextPoll = now.AddMilliseconds(750);
                pending = Task.Run(() => Scan());
            }
            return BuildAggregate(current, paused, now);
        }

        internal AggregateSnapshot ReadBackgroundAttention()
        {
            bool fresh = AttentionAutoSwitch.HasFreshResult(pending, nextPoll, DateTime.UtcNow);
            var observation = Aggregate(false);
            return fresh ? observation : null;
        }

        internal int WriteSnapshot(string path)
        {
            var observation = Scan();
            var state = BuildAggregate(observation, false, DateTime.UtcNow);
            File.WriteAllText(path, json.Serialize(new { present = observation.Pid != 0, state = state.Label,
                sessions = observation.Sessions.Select(s => new { state = s.State.ToString(),
                    evidence = s.EvidenceKind, at = s.LastEventUtc, hasModel = !String.IsNullOrEmpty(s.ModelName) }) }));
            return 0;
        }

        private Observation Scan()
        {
            var result = new Observation();
            DateTime started = DateTime.MaxValue;
            foreach (var process in Process.GetProcessesByName("Antigravity")) using (process)
            {
                DateTime time;
                if (!WindowsProcessProbe.TryGetLiveStartTime(process.Id, out time) || time >= started) continue;
                started = time;
                result.Pid = process.Id;
            }
            if (observedPid != result.Pid)
            {
                observedPid = result.Pid;
                active.Clear();
                completions.Clear();
            }
            if (result.Pid == 0) return result;

            DateTime now = DateTime.UtcNow;
            ReadHooks();
            using (var db = new CodexSQLiteLogStore(Path.Combine(root, "conversation_summaries.db")))
            {
                // Limit polling to top-level sessions; child threads should not replace their parent in the panel.
                var rows = db.QueryRows("SELECT conversation_id,title,last_modified_time,status,not_fully_idle "
                    + "FROM conversation_summaries WHERE parent_conversation_id = '' "
                    + "ORDER BY not_fully_idle DESC,last_modified_time DESC LIMIT 8", 5);
                foreach (string[] row in rows)
                {
                    Guid guid;
                    DateTime modified;
                    if (!Guid.TryParse(row[0], out guid) || !DateTime.TryParse(row[2], CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out modified)) continue;
                    string id = guid.ToString("D");
                    AntigravityHook.Record hook;
                    hooks.TryGetValue(id, out hook);
                    if (hook != null && hook.At < started.AddSeconds(-2)) hook = null;
                    if (modified < started.AddSeconds(-2) && hook == null) continue;

                    bool running = row[3] == "CASCADE_RUN_STATUS_RUNNING" || row[4] == "1";
                    int step = running ? ReadStep(id) : 0;
                    AntigravityHook.Record pendingTool;
                    pendingTools.TryGetValue(id, out pendingTool);
                    if (pendingTool != null && pendingTool.At < started.AddSeconds(-2)) pendingTool = null;
                    HaloState state = ResolveState(running, step, hook, modified, now, pendingTool);
                    bool wasActive = active.Contains(id);
                    bool isActive = state == HaloState.Thinking || state == HaloState.Working || state == HaloState.Attention;
                    if (isActive)
                    {
                        active.Add(id);
                        completions.Remove(id);
                    }
                    else
                    {
                        active.Remove(id);
                        if (state == HaloState.Idle && wasActive && !running && (hook == null || !hook.Cancelled)
                            && modified >= now.AddSeconds(-8))
                            completions[id] = modified;
                    }
                    DateTime completed;
                    if (state == HaloState.Done) completed = hook.At;
                    else if (state == HaloState.Idle && !running && completions.TryGetValue(id, out completed))
                    {
                        if (completed >= now.AddSeconds(-8)) state = HaloState.Done;
                        else { completions.Remove(id); completed = DateTime.MinValue; }
                    }
                    else completed = DateTime.MinValue;
                    string model;
                    models.TryGetValue(id, out model);
                    result.Sessions.Add(new SessionSnapshot
                    {
                        Agent = AgentKind.Antigravity, ThreadId = id, ProjectName = row[1], ModelName = model,
                        State = state, Active = isActive, Action = ActionFor(state,
                            hook != null && hook.Event == "Stop" ? pendingTool : hook),
                        LastEventUtc = hook == null || modified > hook.At ? modified : hook.At,
                        CompletedUtc = completed, EvidenceSource = AgentEvidenceSource.AntigravitySession,
                        EvidenceKind = step == 9 ? "waiting_step" : hook == null ? row[3] : hook.Event
                    });
                }
                var seen = new HashSet<string>(result.Sessions.Select(session => session.ThreadId));
                active.IntersectWith(seen);
                foreach (string id in completions.Keys.Where(id => !seen.Contains(id)).ToArray()) completions.Remove(id);
            }
            return result;
        }

        private int ReadStep(string id)
        {
            using (var db = new CodexSQLiteLogStore(Path.Combine(root, "conversations", id + ".db")))
            {
                int status;
                return Int32.TryParse(db.QueryText("SELECT status FROM steps ORDER BY idx DESC LIMIT 1").FirstOrDefault(),
                    out status) ? status : 0;
            }
        }

        private void ReadHooks()
        {
            try
            {
                var info = new FileInfo(hookLog);
                if (!info.Exists) { hooks.Clear(); models.Clear(); pendingTools.Clear(); logLength = -1; return; }
                if (info.Length == logLength && info.LastWriteTimeUtc == logStamp) return;
                var records = new Dictionary<string, AntigravityHook.Record>();
                var calls = new Dictionary<string, Dictionary<string, AntigravityHook.Record>>();
                models.Clear();
                using (var file = new FileStream(hookLog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(file))
                {
                    // The writer bounds the file size; cap reads here too in case an old or external log is larger.
                    if (file.Length > AntigravityHook.MaxLogBytes) file.Seek(-AntigravityHook.MaxLogBytes, SeekOrigin.End);
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        AntigravityHook.Record hook;
                        try { hook = json.Deserialize<AntigravityHook.Record>(line); }
                        catch (ArgumentException) { continue; }
                        catch (InvalidOperationException) { continue; }
                        if (hook == null || String.IsNullOrEmpty(hook.Id)) continue;
                        if (!String.IsNullOrEmpty(hook.Model)) models[hook.Id] = hook.Model;
                        TrackTool(hook, calls);
                        AntigravityHook.Record previous;
                        if (!records.TryGetValue(hook.Id, out previous) || previous.At <= hook.At) records[hook.Id] = hook;
                    }
                }
                hooks.Clear();
                foreach (var entry in records) hooks.Add(entry.Key, entry.Value);
                pendingTools.Clear();
                foreach (var entry in calls)
                {
                    var last = entry.Value.Values.OrderByDescending(record => record.At).FirstOrDefault();
                    if (last != null) pendingTools.Add(entry.Key, last);
                }
                logStamp = info.LastWriteTimeUtc;
                logLength = info.Length;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        internal static void TrackTool(AntigravityHook.Record hook,
            Dictionary<string, Dictionary<string, AntigravityHook.Record>> calls)
        {
            if (hook.Event == "Stop" && (hook.FullyIdle || hook.Cancelled || hook.Failed)) calls.Remove(hook.Id);
            if (String.IsNullOrEmpty(hook.ToolId)) return;
            Dictionary<string, AntigravityHook.Record> tools;
            if (hook.Event == "PreToolUse")
            {
                if (!calls.TryGetValue(hook.Id, out tools))
                    calls[hook.Id] = tools = new Dictionary<string, AntigravityHook.Record>();
                tools[hook.ToolId] = hook;
            }
            else if (hook.Event == "PostToolUse" && calls.TryGetValue(hook.Id, out tools)) tools.Remove(hook.ToolId);
        }

        internal static HaloState ResolveState(bool running, int step, AntigravityHook.Record hook, DateTime modified,
            DateTime now, AntigravityHook.Record pendingTool = null)
        {
            if (running && step == 9) return HaloState.Attention;
            if (hook != null && hook.Event == "Stop" && (!running || hook.At >= modified))
            {
                if (hook.Failed && hook.At >= now.AddMinutes(-2)) return HaloState.Error;
                if (hook.FullyIdle && !hook.Cancelled && hook.At >= now.AddSeconds(-8)) return HaloState.Done;
                if (hook.FullyIdle || hook.Cancelled) return HaloState.Idle;
            }
            if (!running && (hook == null || hook.At < modified || hook.At < now.AddSeconds(-3))) return HaloState.Idle;
            if (running && hook != null && hook.Event == "Stop" && !hook.FullyIdle && !hook.Failed &&
                !hook.Cancelled && pendingTool != null && pendingTool.At >= now.AddMinutes(-5)) return HaloState.Working;
            if (hook != null && (hook.Event == "PreToolUse" && hook.At >= now.AddMinutes(-5)
                || hook.Event == "PostToolUse" && hook.At >= now.AddSeconds(-0.65))) return HaloState.Working;
            return HaloState.Thinking;
        }

        private static string ActionFor(HaloState state, AntigravityHook.Record hook)
        {
            switch (state)
            {
                case HaloState.Attention: return "Awaiting permission";
                case HaloState.Thinking: return "Thinking";
                case HaloState.Working: return hook == null || String.IsNullOrEmpty(hook.Tool)
                    ? "Using tools" : GeneratedHaloSpec.FriendlyAction(hook.Tool);
                case HaloState.Error: return L10n.Instance["status.error"];
                case HaloState.Done: return "Complete";
                default: return "Ready";
            }
        }

        private static AggregateSnapshot BuildAggregate(Observation observation, bool paused, DateTime now)
        {
            var result = new AggregateSnapshot { FocusedAgent = AgentKind.Antigravity, State = HaloState.Idle,
                Label = "OFFLINE", Detail = L10n.Instance["status.offline_antigravity"], Sessions = new List<SessionSnapshot>() };
            if (paused) { result.Label = "PAUSED"; result.Detail = L10n.Instance["status.paused"]; return result; }
            if (observation.Pid == 0) return result;
            var ordered = observation.Sessions.OrderByDescending(s => s.LastEventUtc);
            var sessions = ordered.Where(s => s.Active || s.State == HaloState.Error ||
                (s.State == HaloState.Done && s.CompletedUtc >= now.AddSeconds(-8)))
                .OrderBy(s => CodexSessionMonitor.StatePriority(s.State)).ToList();
            var primary = sessions.FirstOrDefault();
            result.Sessions = primary == null ? ordered.Take(1).ToList() : sessions;
            result.State = primary == null ? HaloState.Done : primary.State;
            result.Label = primary == null ? "STANDBY" : CodexSessionMonitor.StateLabel(result.State);
            result.Detail = primary == null ? L10n.Instance["status.standby_antigravity"] : primary.Action;
            result.Presence = primary == null ? AgentPresenceState.Standby : AgentPresenceState.Active;
            return result;
        }
    }
}
