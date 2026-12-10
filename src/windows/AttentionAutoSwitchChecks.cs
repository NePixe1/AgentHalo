using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;

namespace CodexHalo
{
    internal static class AttentionAutoSwitchChecks
    {
        internal static void Run()
        {
            DateTime now = DateTime.UtcNow;
            var all = new HashSet<AgentKind>(HaloSettings.SupportedAgents());
            foreach (AgentKind agent in all)
            {
                var arbiter = new AttentionAutoSwitch();
                AgentKind other = agent == AgentKind.Codex ? AgentKind.Pi : AgentKind.Codex;
                var purple = Snapshot(agent, HaloState.Attention, now);
                Check(arbiter.Observe(new[] { purple }, all, other) == agent, "switches to " + agent);
                Check(!arbiter.Observe(new[] { purple }, all, other).HasValue, "manual return does not re-trigger");
                Check(!arbiter.Observe(new AggregateSnapshot[] { null }, all, other).HasValue, "pending poll is not a transition");
                Check(!arbiter.Observe(new[] { purple }, all, other).HasValue, "missing sample does not rearm");
                Check(!arbiter.Observe(new[] { Snapshot(agent, HaloState.Working, now.AddSeconds(1)) },
                    all, other).HasValue, "working does not auto-switch");
                Check(arbiter.Observe(new[] { Snapshot(agent, HaloState.Attention, now.AddSeconds(2)) },
                    all, other) == agent, "a later confirmation re-arms switching");
            }

            var simultaneous = new AttentionAutoSwitch();
            var both = new[] { Snapshot(AgentKind.ClaudeCode, HaloState.Attention, now),
                Snapshot(AgentKind.OpenCode, HaloState.Attention, now.AddSeconds(1)) };
            Check(simultaneous.Observe(both, all, AgentKind.Pi) == AgentKind.OpenCode, "latest concurrent request wins");
            Check(!simultaneous.Observe(both, all, AgentKind.OpenCode).HasValue, "both requests consumed without ping-pong");
            var only = new HashSet<AgentKind> { AgentKind.Pi };
            Check(!new AttentionAutoSwitch().Observe(both, only, AgentKind.Pi).HasValue, "ignore disabled agents");
            Check(!new AttentionAutoSwitch().Observe(new[] { Snapshot(AgentKind.Pi, HaloState.Attention, now) },
                all, AgentKind.Pi).HasValue, "already displayed purple does not switch");

            var settings = new JavaScriptSerializer();
            Check(settings.Deserialize<HaloSettings>("{}").AutoSwitchOnAttention &&
                !settings.Deserialize<HaloSettings>(settings.Serialize(new HaloSettings { AutoSwitchOnAttention = false }))
                    .AutoSwitchOnAttention, "defaults on and opt-out persists");
            CheckBackgroundPi(now, all);
        }

        private static void CheckBackgroundPi(DateTime now, ISet<AgentKind> all)
        {
            string home = Path.Combine(Path.GetTempPath(), "agent-halo-attention-" + Guid.NewGuid().ToString("N"));
            string path = AgentHaloPaths.PiStatusLog(home);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            try
            {
                var json = new JavaScriptSerializer();
                int pid;
                using (var self = Process.GetCurrentProcess()) pid = self.Id;
                File.WriteAllText(path, json.Serialize(new
                {
                    source = "pi-extension", sessionId = "fixture", state = "attention", @event = "ui_prompt_start",
                    timestamp = now.ToString("o"), pid
                }) + Environment.NewLine);
                var reader = new BackgroundHookAttentionReader(home);
                var sample = reader.Read(new[] { AgentKind.Pi });
                Check(sample.Single().State == HaloState.Attention &&
                    new AttentionAutoSwitch().Observe(sample, all, AgentKind.Codex) == AgentKind.Pi,
                    "live background Pi confirmation changes the selected agent");
                File.AppendAllText(path, json.Serialize(new
                {
                    source = "pi-extension", sessionId = "fixture", state = "working", @event = "ui_prompt_end",
                    timestamp = now.AddSeconds(1).ToString("o"), pid
                }) + Environment.NewLine);
                Check(reader.Read(new[] { AgentKind.Pi }).Single().State == HaloState.Working,
                    "closing that prompt removes attention from the background reader");
            }
            finally
            {
                File.Delete(path);
                Directory.Delete(AgentHaloPaths.LogsDirectory(home));
                Directory.Delete(AgentHaloPaths.Root(home));
                Directory.Delete(home);
            }
        }

        private static AggregateSnapshot Snapshot(AgentKind agent, HaloState state, DateTime now)
        {
            return new AggregateSnapshot { FocusedAgent = agent, State = state, Sessions = new List<SessionSnapshot>
                { new SessionSnapshot { Agent = agent, State = state, LastEventUtc = now, Active = true } } };
        }

        private static void Check(bool result, string message)
        {
            if (!result) throw new InvalidOperationException("Attention auto-switch: " + message);
        }
    }
}
