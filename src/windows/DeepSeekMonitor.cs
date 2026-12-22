using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace CodexHalo
{
    internal sealed class DeepSeekMonitor
    {
        private readonly string home;
        private readonly string root;
        private readonly DateTime launched = DateTime.UtcNow;
        private readonly JavaScriptSerializer json = new JavaScriptSerializer();
        private Task<Observation> pending;
        private Observation current = new Observation();
        private DateTime nextPoll;
        private string previousFiles;
        private List<SessionSnapshot> decoded = new List<SessionSnapshot>();
        private static readonly Lazy<string> Reader = new Lazy<string>(() =>
        {
            using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("AgentHalo.DeepSeekReader"))
            using (var text = new StreamReader(stream)) return Encode(text.ReadToEnd());
        });

        private sealed class Observation
        {
            internal int Pid;
            internal bool Connected;
            internal List<SessionSnapshot> Sessions = new List<SessionSnapshot>();
        }

        internal sealed class Record
        {
            public string Id { get; set; }
            public string Title { get; set; }
            public string Directory { get; set; }
            public string State { get; set; }
            public string Model { get; set; }
            public string Event { get; set; }
            public long UpdatedAt { get; set; }
            public long Input { get; set; }
            public long Output { get; set; }
            public long Context { get; set; }
            public long ContextWindow { get; set; }
        }

        internal DeepSeekMonitor()
        {
            home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string configured = Environment.GetEnvironmentVariable("DSH_HOME");
            root = String.IsNullOrWhiteSpace(configured) ? Path.Combine(home, ".dsh") : configured;
        }

        internal int HostPid() { return current.Pid; }

        internal int WriteSnapshot(string path)
        {
            DateTime now = DateTime.UtcNow;
            Observation observation = Scan(now);
            var output = new { present = observation.Pid != 0, connected = observation.Connected,
                sessions = observation.Sessions.Select(s => new { state = s.State.ToString(), evidence = s.EvidenceKind,
                    updatedAt = s.LastEventUtc, model = s.ModelName, input = s.TurnInputTokens,
                    output = s.TurnOutputTokens, context = s.ContextInputTokens, contextWindow = s.ContextWindowTokens }) };
            File.WriteAllText(path, json.Serialize(output), new UTF8Encoding(false));
            return observation.Connected ? 0 : 1;
        }

        internal AggregateSnapshot Aggregate(bool paused)
        {
            if (pending != null && pending.IsCompleted)
            {
                current = pending.Status == TaskStatus.RanToCompletion ? pending.Result : new Observation();
                pending = null;
            }
            DateTime now = DateTime.UtcNow;
            if (!paused && pending == null && now >= nextPoll)
            {
                nextPoll = now.AddMilliseconds(850);
                pending = Task.Run(() => Scan(now));
            }
            return BuildAggregate(current, paused, now);
        }

        internal AggregateSnapshot ReadBackgroundAttention()
        {
            bool fresh = AttentionAutoSwitch.HasFreshResult(pending, nextPoll, DateTime.UtcNow);
            var observation = Aggregate(false);
            return fresh ? observation : null;
        }

        private Observation Scan(DateTime now)
        {
            var result = new Observation();
            DateTime started = DateTime.MaxValue;
            foreach (var process in Process.GetProcessesByName("DeepSeek Harness")) using (process)
            {
                DateTime time;
                if (!WindowsProcessProbe.TryGetLiveStartTime(process.Id, out time) || time >= started) continue;
                started = time;
                result.Pid = process.Id;
            }
            if (result.Pid == 0) return result;

            string node = Path.Combine(root, "dsh-runtimes", "dsh-primary-runtime", "dependencies", "node", "bin", "node.exe");
            string folder = Path.Combine(root, "sessions");
            if (!File.Exists(node) || !Directory.Exists(folder)) return result;
            try
            {
                var files = Directory.EnumerateDirectories(folder).SelectMany(Directory.EnumerateDirectories)
                    .SelectMany(dir => Directory.EnumerateFiles(dir, "session*.jsonl*"))
                    .Where(path => path.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".jsonl.zstd", StringComparison.OrdinalIgnoreCase))
                    .Select(path => new FileInfo(path)).Where(file => file.Length <= 8 * 1024 * 1024)
                    .GroupBy(file => file.DirectoryName, StringComparer.OrdinalIgnoreCase)
                    .Select(group => group.OrderByDescending(file => file.LastWriteTimeUtc).First())
                    .OrderByDescending(file => file.LastWriteTimeUtc).Take(8).ToArray();
                string fingerprint = String.Join("\n", files.Select(file => file.FullName + "|" + file.Length + "|" + file.LastWriteTimeUtc.Ticks));
                if (previousFiles != fingerprint)
                {
                    var records = files.Length == 0 ? new Record[0] : Read(node, files.Select(file => file.FullName));
                    if (records == null) return result;
                    decoded = records.Where(record => record != null).Select(Parse).Where(snapshot => snapshot != null).ToList();
                    previousFiles = fingerprint;
                }
                result.Connected = files.Length == 0 || decoded.Count != 0;
                result.Sessions = decoded.Where(s => s.LastEventUtc >= started.AddSeconds(-2) &&
                    (!s.Active || s.State == HaloState.Attention || s.LastEventUtc >= now.AddMinutes(-30)))
                    .OrderBy(s => CodexSessionMonitor.StatePriority(s.State)).ThenByDescending(s => s.LastEventUtc).ToList();
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return result;
        }

        private Record[] Read(string node, IEnumerable<string> paths)
        {
            var info = new ProcessStartInfo(node,
                "-e \"eval(Buffer.from(process.argv[1],'base64').toString())\" " + Reader.Value + " " + Encode(json.Serialize(paths.ToArray())))
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
                RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8
            };
            info.EnvironmentVariables.Remove("NODE_OPTIONS");
            using (var process = Process.Start(info))
            {
                var output = process.StandardOutput.ReadToEndAsync();
                var errors = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(4000)) { process.Kill(); return null; }
                Task.WaitAll(output, errors);
                return process.ExitCode == 0 ? json.Deserialize<Record[]>(output.Result) : null;
            }
        }

        private static string Encode(string text) { return Convert.ToBase64String(Encoding.UTF8.GetBytes(text)); }

        internal static SessionSnapshot Parse(Record record)
        {
            if (String.IsNullOrEmpty(record.Id) || record.UpdatedAt <= 0 || record.UpdatedAt >= 253402300799999L) return null;
            var s = new SessionSnapshot
            {
                Agent = AgentKind.DeepSeek, ThreadId = record.Id, ProjectName = record.Title, WorkingDirectory = record.Directory,
                ModelName = record.Model, LastEventUtc = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(record.UpdatedAt),
                TurnInputTokens = record.Input, TurnOutputTokens = record.Output,
                ContextInputTokens = record.Context, ContextWindowTokens = record.ContextWindow,
                EvidenceSource = AgentEvidenceSource.DeepSeekSession, EvidenceKind = record.Event
            };
            switch (record.State)
            {
                case "thinking": s.State = HaloState.Thinking; s.Action = "Thinking"; break;
                case "working": s.State = HaloState.Working; s.Action = "Using tools"; break;
                case "attention": s.State = HaloState.Attention; s.Action = "Awaiting permission"; break;
                case "done": s.State = HaloState.Done; s.Action = "Complete"; s.CompletedUtc = s.LastEventUtc; break;
                case "error": s.State = HaloState.Error; s.Action = L10n.Instance["status.error"]; break;
                default: s.State = HaloState.Idle; s.Action = "Ready"; break;
            }
            s.Active = s.State == HaloState.Thinking || s.State == HaloState.Working || s.State == HaloState.Attention;
            return s;
        }

        private AggregateSnapshot BuildAggregate(Observation observation, bool paused, DateTime now)
        {
            var result = new AggregateSnapshot { FocusedAgent = AgentKind.DeepSeek, State = HaloState.Idle,
                Label = "OFFLINE", Detail = L10n.Instance["status.offline_deepseek"], Sessions = new List<SessionSnapshot>() };
            if (paused) { result.Label = "PAUSED"; result.Detail = L10n.Instance["status.paused"]; return result; }
            if (observation.Pid == 0) return result;
            if (!observation.Connected)
            {
                result.Label = "CONNECTING"; result.Detail = L10n.Instance["status.connecting_deepseek"]; return result;
            }
            var sessions = observation.Sessions.Where(s => s.Active ||
                (s.State == HaloState.Done && s.CompletedUtc >= launched && s.CompletedUtc >= now.AddSeconds(-8)) ||
                (s.State == HaloState.Error && s.LastEventUtc >= launched && s.LastEventUtc >= now.AddMinutes(-5))).ToList();
            var primary = sessions.FirstOrDefault();
            result.Sessions = primary == null ? observation.Sessions.OrderByDescending(s => s.LastEventUtc).Take(1).ToList() : sessions;
            result.State = primary == null ? HaloState.Done : primary.State;
            result.Label = primary == null ? "STANDBY" : CodexSessionMonitor.StateLabel(result.State);
            result.Detail = primary == null ? L10n.Instance["status.standby_deepseek"] : primary.Action;
            result.Presence = primary == null ? AgentPresenceState.Standby : AgentPresenceState.Active;
            return result;
        }
    }
}
