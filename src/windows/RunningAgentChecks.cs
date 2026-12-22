using System;
using System.Collections.Generic;
using System.Linq;

namespace CodexHalo
{
    internal static class RunningAgentChecks
    {
        internal static void Run()
        {
            var live = RunningAgentDetection.FromProcessNames(new[] {
                "Codex.exe", "Claude.exe", "opencode-cli.exe", "WorkBuddy-app", "Antigravity",
                "DeepSeek Harness.exe", "codex-code-mode-host", "OpenCode-Updater", "node"
            }).ToArray();
            Check(live.SequenceEqual(new[] { AgentKind.Codex, AgentKind.ClaudeCode, AgentKind.OpenCode,
                AgentKind.WorkBuddy, AgentKind.DeepSeek, AgentKind.Antigravity }), "only running agents match");
            Check(!RunningAgentDetection.FromProcessNames(new[] { "Claude Desktop", "codex-code-mode-host", "OpenCode-Updater", "node" }).Any(),
                "unrelated apps and helpers don't count");
            Check(RunningAgentDetection.IsPiScriptCommand(@"node.exe C:\npm\node_modules\@mariozechner\pi-coding-agent\dist\cli.js")
                && !RunningAgentDetection.IsPiScriptCommand(@"node.exe C:\app\server.js"), "only Pi's Node launcher counts");
            var settings = new HaloSettings { FocusedAgent = "opencode" };
            Check(settings.ReplaceEnabledAgents(new[] { AgentKind.OpenCode, AgentKind.Codex }) &&
                settings.GetFocusedAgent() == AgentKind.OpenCode, "keep focus when the agent is still running");
            Check(!settings.ReplaceEnabledAgents(new AgentKind[0]) && settings.GetEnabledAgents().Count == 2,
                "no detection keeps the manual selection");
            Check(settings.ReplaceEnabledAgents(new[] { AgentKind.Pi }) && settings.GetFocusedAgent() == AgentKind.Pi,
                "automatic selection chooses an available focus and removes closed agents");

            DateTime now = DateTime.UtcNow;
            var row = new Dictionary<string, object> { { "id", "fixture" }, { "state", "attention" },
                { "event", "form.created" }, { "updatedAt", now.AddMinutes(-10).ToString("o") } };
            var snapshot = new Dictionary<string, object> { { "sessions", new[] { row } }, { "timestamp", now.ToString("o") } };
            Check(OpenCodeMonitor.Parse(snapshot, now)[0].State == HaloState.Idle, "heartbeat cannot renew an old form");
            row["formVerifiedAt"] = now.AddSeconds(-2).ToString("o");
            Check(OpenCodeMonitor.Parse(snapshot, now)[0].State == HaloState.Attention, "verified pending form keeps purple");
            row.Remove("formVerifiedAt");
            row["event"] = "permission.asked";
            Check(OpenCodeMonitor.Parse(snapshot, now)[0].State == HaloState.Attention, "real permission has no form timeout");
            row["event"] = "form.created";
            row["updatedAt"] = now.AddSeconds(-10).ToString("o");
            Check(OpenCodeMonitor.Parse(snapshot, now)[0].State == HaloState.Idle, "a create event alone is not a verified wait");
        }

        private static void Check(bool condition, string label)
        {
            if (!condition) throw new InvalidOperationException("Agent presence: " + label);
        }
    }
}
