using System;
using System.Collections.Generic;
using System.IO;
using System.Web.Script.Serialization;

namespace CodexHalo
{
    internal static class AntigravityChecks
    {
        internal static void Run()
        {
            var settings = new HaloSettings();
            Check(!settings.IsAgentEnabled(AgentKind.Antigravity), "new monitor is opt-in");
            settings.SetAgentEnabled(AgentKind.Antigravity, true);
            settings.SetFocusedAgent(AgentKind.Antigravity);
            Check(settings.FocusedAgent == "antigravity" && settings.GetFocusedAgent() == AgentKind.Antigravity,
                "persistent agent key");
            Check(DetailsWindow.ResolveAgentSwitchThumbOffsetForTest(HaloSettings.SupportedAgents(),
                AgentKind.Antigravity) == 182, "eighth slot fits the header");
            CheckQuota();
            var legacy = AntigravityUsageMonitor.SelectEndpoint(24674, 24675, port => true);
            Check(legacy.Scheme == "https" && legacy.IsLoopback && legacy.Port == 24674, "prefer the advertised HTTPS port");
            var httpOnly = AntigravityUsageMonitor.SelectEndpoint(0, 24675, port => port == 24675);
            Check(httpOnly.Scheme == "http" && httpOnly.IsLoopback && httpOnly.Port == 24675,
                "accept the live Antigravity HTTP-only daemon");
            Check(AntigravityUsageMonitor.SelectEndpoint(0, 24675, port => false) == null &&
                AntigravityUsageMonitor.SelectEndpoint(24674, 24675, port => port == 24675) == null &&
                AntigravityUsageMonitor.SelectEndpoint(0, 65536, port => true) == null,
                "reject unowned or invalid ports and do not downgrade an HTTPS daemon");

            var json = new JavaScriptSerializer();
            string id = Guid.NewGuid().ToString();
            DateTime now = DateTime.UtcNow;
            var payload = new Dictionary<string, object> { { "conversationId", id },
                { "modelName", "sample-model" }, { "lastUserInput", "private prompt" } };
            var record = AntigravityHook.Parse("PreInvocation", payload, null, now);
            Check(record != null && record.Id == id && record.Model == "sample-model", "official App payload");
            Check(!json.Serialize(record).Contains("private prompt"), "prompt stays out of status log");
            Check(AntigravityHook.Parse("unsupported", payload, null, now) == null, "ignore unsupported hooks");
            Check(AntigravityMonitor.ResolveState(true, 0, null, now, now) == HaloState.Thinking,
                "running session visible without hooks");
            Check(AntigravityMonitor.ResolveState(false, 0, null, now, now) == HaloState.Idle,
                "idle session does not appear active");
            Check(AntigravityMonitor.ResolveState(false, 0, record, now.AddSeconds(-1), now) == HaloState.Thinking,
                "prompt hook bridges the summary update");
            record.Event = "PreToolUse";
            Check(AntigravityMonitor.ResolveState(true, 2, record, now, now) == HaloState.Working, "tool start");
            Check(AntigravityMonitor.ResolveState(true, 9, record, now, now) == HaloState.Attention,
                "live permission supersedes tool execution");
            record.Event = "PostToolUse";
            Check(AntigravityMonitor.ResolveState(true, 3, record, now, now.AddMilliseconds(100)) == HaloState.Working,
                "brief tool tail");
            Check(AntigravityMonitor.ResolveState(true, 3, record, now, now.AddSeconds(1)) == HaloState.Thinking,
                "blue tail expires");
            record.Event = "PostInvocation";
            Check(AntigravityMonitor.ResolveState(true, 3, record, now, now) == HaloState.Thinking,
                "one model invocation is not turn completion");
            payload["fullyIdle"] = false;
            record = AntigravityHook.Parse("Stop", payload, null, now);
            Check(AntigravityMonitor.ResolveState(true, 3, record, now, now) != HaloState.Done,
                "background work is not a completed turn");
            payload["toolCall"] = new Dictionary<string, object> {
                { "id", "tool1" }, { "name", "run_command" }, { "args", "private tool data" }
            };
            var tool = AntigravityHook.Parse("PreToolUse", payload, null, now);
            var calls = new Dictionary<string, Dictionary<string, AntigravityHook.Record>>();
            Check(tool.Tool == "run_command" && !json.Serialize(tool).Contains("private tool data"),
                "reads the official nested tool name without logging tool arguments");
            AntigravityMonitor.TrackTool(tool, calls);
            AntigravityMonitor.TrackTool(record, calls);
            Check(AntigravityMonitor.ResolveState(true, 3, record, now, now, calls[id]["tool1"]) == HaloState.Working,
                "partial Stop keeps a still-running tool blue");
            AntigravityMonitor.TrackTool(AntigravityHook.Parse("PostToolUse", payload, null, now), calls);
            Check(calls[id].Count == 0, "tool end clears only its matching call");
            payload.Remove("toolCall");
            payload["fullyIdle"] = true;
            record = AntigravityHook.Parse("Stop", payload, null, now);
            Check(AntigravityMonitor.ResolveState(false, 3, record, now, now) == HaloState.Done,
                "fully idle Stop completes turn");
            Check(AntigravityMonitor.ResolveState(false, 3, record, now, now.AddSeconds(9)) == HaloState.Idle,
                "completion settles");
            payload["terminationReason"] = "USER_CANCELED";
            record = AntigravityHook.Parse("Stop", payload, null, now);
            Check(AntigravityMonitor.ResolveState(false, 6, record, now, now) == HaloState.Idle,
                "cancel is not completion");
            payload["terminationReason"] = "ERROR";
            record = AntigravityHook.Parse("Stop", payload, null, now);
            Check(AntigravityMonitor.ResolveState(false, 7, record, now, now) == HaloState.Error,
                "turn failure is not completion");

            string home = Path.Combine(Path.GetTempPath(), "ah-ag-" + Guid.NewGuid().ToString("N"));
            string folder = Path.Combine(home, ".gemini", "config");
            string path = Path.Combine(folder, "hooks.json");
            Directory.CreateDirectory(folder);
            try
            {
                File.WriteAllText(path, "{\"other-group\":{\"enabled\":false},\"agent-halo-status\":{\"enabled\":false}}");
                string exe = @"C:\Some Folder\status-hook.exe";
                AntigravityHook.Configure(home, exe);
                string config = File.ReadAllText(path);
                var root = (Dictionary<string, object>)json.DeserializeObject(config);
                var group = (Dictionary<string, object>)root["agent-halo-status"];
                Check(Object.Equals(((Dictionary<string, object>)root["other-group"])["enabled"], false),
                    "keeps unrelated hook group");
                Check(Object.Equals(group["enabled"], false) && group.ContainsKey("PostInvocation") && group.ContainsKey("Stop"),
                    "installs lifecycle hooks without undoing user opt-out");
                var matcher = (Dictionary<string, object>)((object[])group["PreToolUse"])[0];
                var handler = (Dictionary<string, object>)((object[])matcher["hooks"])[0];
                Check((string)matcher["matcher"] == "*" &&
                    (string)handler["command"] == "\"" + exe + "\" --antigravity-hook PreToolUse",
                    "tool hooks match all tools and quote the executable path");
                File.SetLastWriteTimeUtc(path, now.AddHours(-1));
                DateTime stamp = File.GetLastWriteTimeUtc(path);
                AntigravityHook.Configure(home, exe);
                Check(File.GetLastWriteTimeUtc(path) == stamp, "unchanged config is not rewritten");
                File.WriteAllText(path, "{not valid json");
                try { AntigravityHook.Configure(home, exe); }
                catch (ArgumentException) { }
                Check(File.ReadAllText(path) == "{not valid json", "invalid user config is not replaced");
            }
            finally
            {
                File.Delete(path);
                Directory.Delete(folder);
                Directory.Delete(Path.GetDirectoryName(folder));
                Directory.Delete(home);
            }
        }

        private static void CheckQuota()
        {
            var both = AntigravityUsageMonitor.Parse(
                "{\"response\":{\"groups\":[{\"buckets\":[{\"bucketId\":\"3p-5h\",\"remainingFraction\":1}," +
                "{\"bucketId\":\"3p-weekly\",\"remainingFraction\":0.88,\"resetTime\":\"2026-12-15T04:00:00Z\"}," +
                "{\"bucketId\":\"unknown\",\"remainingFraction\":0.2}," +
                "{\"bucketId\":\"gemini-weekly\",\"remainingFraction\":0.9,\"resetTime\":\"2026-12-15T08:25:38Z\"}," +
                "{\"bucketId\":\"gemini-5h\",\"remainingFraction\":0.72,\"resetTime\":\"2026-12-09T11:09:16.100Z\"}]}]}}");
            Check(both != null && both.Gemini.HasFiveHour && both.Gemini.HasWeekly &&
                Math.Abs(both.Gemini.FiveHourUsedPercent - 28) < 0.01 && Math.Abs(both.Gemini.WeeklyUsedPercent - 10) < 0.01,
                "Gemini quota buckets map by ID rather than array position");
            Check(both.ClaudeGpt.HasFiveHour && both.ClaudeGpt.HasWeekly &&
                both.ClaudeGpt.FiveHourUsedPercent == 0 && Math.Abs(both.ClaudeGpt.WeeklyUsedPercent - 12) < 0.01,
                "Claude and GPT share a separate pair, including full quota");
            Check(both.Gemini.FiveHourResetUtc == new DateTime(2026, 12, 9, 11, 9, 16, 100, DateTimeKind.Utc) &&
                both.Gemini.WeeklyResetUtc == new DateTime(2026, 12, 15, 8, 25, 38, DateTimeKind.Utc) &&
                both.ClaudeGpt.FiveHourResetUtc == DateTime.MinValue &&
                both.ClaudeGpt.WeeklyResetUtc == new DateTime(2026, 12, 15, 4, 0, 0, DateTimeKind.Utc),
                "reset times are separate and absent ones are not inferred");
            var weekly = AntigravityUsageMonitor.Parse(
                "{\"groups\":[{\"buckets\":[{\"bucketId\":\"gemini-weekly\",\"remainingFraction\":0}," +
                "{\"bucketId\":\"gemini-5h\",\"remainingFraction\":null},{\"bucketId\":\"3p-5h\",\"remainingFraction\":1}]}]}");
            Check(weekly != null && !weekly.Gemini.HasFiveHour && weekly.Gemini.HasWeekly &&
                weekly.Gemini.WeeklyUsedPercent == 100 && weekly.ClaudeGpt.HasFiveHour && !weekly.ClaudeGpt.HasWeekly,
                "missing five-hour quota and exhausted weekly quota remain distinct");
            Check(AntigravityUsageMonitor.Parse("{\"groups\":[]}").Gemini.HasWeekly == false &&
                AntigravityUsageMonitor.Parse("{\"error\":\"unavailable\"}") == null,
                "empty summaries carry no quota and errors are not parsed as usage");
        }

        private static void Check(bool condition, string label)
        {
            if (!condition) throw new InvalidOperationException("Antigravity: " + label);
        }
    }
}
