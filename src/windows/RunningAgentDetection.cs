using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;

namespace CodexHalo
{
    internal static class RunningAgentDetection
    {
        internal static List<AgentKind> Scan()
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int desktopSession;
            using (var self = Process.GetCurrentProcess()) desktopSession = self.SessionId;
            foreach (Process process in Process.GetProcesses()) using (process)
            {
                try { if (process.SessionId == desktopSession && !process.HasExited) names.Add(process.ProcessName); }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
            }
            var agents = new HashSet<AgentKind>(FromProcessNames(names));
            if (!agents.Contains(AgentKind.ClaudeCode) && ClaudeLiveSessionReader.HasStandbySession())
                agents.Add(AgentKind.ClaudeCode);
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!agents.Contains(AgentKind.Grok) &&
                GrokActiveSessionsReader.LiveSessions(home).Any(session => session.ProcessId > 0))
                agents.Add(AgentKind.Grok);
            if (!agents.Contains(AgentKind.Pi))
            {
                var monitor = new PiStatusMonitor();
                monitor.Refresh();
                if (monitor.LivePids().Count > 0 || HasPiScriptProcess(desktopSession)) agents.Add(AgentKind.Pi);
            }
            return HaloSettings.SupportedAgents().Where(agents.Contains).ToList();
        }

        internal static IEnumerable<AgentKind> FromProcessNames(IEnumerable<string> names)
        {
            var live = new HashSet<string>(names.Select(name => Path.GetFileNameWithoutExtension(name)),
                StringComparer.OrdinalIgnoreCase);
            if (live.Contains("codex")) yield return AgentKind.Codex;
            if (live.Contains("claude")) yield return AgentKind.ClaudeCode;
            if (live.Contains("grok") || live.Contains("grok-build")) yield return AgentKind.Grok;
            if (live.Contains("pi")) yield return AgentKind.Pi;
            if (live.Contains("opencode") || live.Contains("opencode-cli")) yield return AgentKind.OpenCode;
            if (live.Contains("workbuddy") || live.Contains("workbuddy-app")) yield return AgentKind.WorkBuddy;
            if (live.Contains("DeepSeek Harness")) yield return AgentKind.DeepSeek;
            if (live.Contains("Antigravity")) yield return AgentKind.Antigravity;
        }

        private static bool HasPiScriptProcess(int desktopSession)
        {
            // A bare Node process is not evidence that Pi is running.
            try
            {
                using (var search = new ManagementObjectSearcher(
                    "SELECT CommandLine FROM Win32_Process WHERE SessionId=" +
                    desktopSession.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                    " AND (Name='node.exe' OR Name='bun.exe')"))
                using (var rows = search.Get())
                {
                    foreach (ManagementBaseObject row in rows) using (row)
                    {
                        if (IsPiScriptCommand(row["CommandLine"] as string)) return true;
                    }
                }
            }
            catch (ManagementException) { }
            catch (System.Runtime.InteropServices.COMException) { }
            catch (UnauthorizedAccessException) { }
            return false;
        }

        internal static bool IsPiScriptCommand(string command)
        {
            if (String.IsNullOrEmpty(command)) return false;
            return command.Replace('\\', '/').IndexOf("/pi-coding-agent/dist/cli.js", StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }
}
