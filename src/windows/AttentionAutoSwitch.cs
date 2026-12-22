using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace CodexHalo
{
    internal sealed class AttentionAutoSwitch
    {
        private readonly HashSet<AgentKind> waiting = new HashSet<AgentKind>();

        internal void Reset() { waiting.Clear(); }

        internal AgentKind? Observe(IEnumerable<AggregateSnapshot> observations,
            ISet<AgentKind> enabled, AgentKind focused)
        {
            waiting.IntersectWith(enabled);
            var arrived = new List<AggregateSnapshot>();
            foreach (var observation in observations)
            {
                if (observation == null || !enabled.Contains(observation.FocusedAgent)) continue;
                AgentKind agent = observation.FocusedAgent;
                if (observation.State != HaloState.Attention) waiting.Remove(agent);
                else if (waiting.Add(agent)) arrived.Add(observation);
            }
            // Consume the whole batch so simultaneous alerts cannot ping-pong.
            var next = arrived.OrderByDescending(AttentionAt).ThenBy(s => s.FocusedAgent).FirstOrDefault();
            return next == null || next.FocusedAgent == focused ? (AgentKind?)null : next.FocusedAgent;
        }

        internal static bool HasFreshResult(Task pending, DateTime scheduledUntilUtc, DateTime now)
        {
            return pending != null && pending.Status == TaskStatus.RanToCompletion &&
                scheduledUntilUtc >= now.AddSeconds(-8);
        }

        private static DateTime AttentionAt(AggregateSnapshot state)
        {
            return (state.Sessions ?? new List<SessionSnapshot>())
                .Where(s => s != null && s.State == HaloState.Attention)
                .Select(s => s.LastEventUtc).DefaultIfEmpty(DateTime.MinValue).Max();
        }
    }

    // These readers can do disk work. Keep their background state separate
    // from the focused-agent readers used by the dispatcher.
    internal sealed class BackgroundHookAttentionReader
    {
        private readonly string home;
        private readonly ClaudeHookStatusMonitor claude;
        private readonly ClaudeTranscriptSessionMonitor transcripts;
        private readonly GrokHookStatusMonitor grok;
        private readonly PiStatusMonitor pi;

        internal BackgroundHookAttentionReader(string home = null)
        {
            this.home = home ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            claude = new ClaudeHookStatusMonitor(AgentHaloPaths.ClaudeStatusLog(this.home));
            transcripts = new ClaudeTranscriptSessionMonitor(Path.Combine(this.home, ".claude", "projects"));
            grok = home == null ? new GrokHookStatusMonitor() : new GrokHookStatusMonitor(
                AgentHaloPaths.GrokStatusLog(this.home), Path.Combine(this.home, ".grok", "sessions"));
            pi = new PiStatusMonitor(AgentHaloPaths.PiStatusLog(this.home));
        }

        internal static bool CanRead(AgentKind agent)
        {
            return agent == AgentKind.ClaudeCode || agent == AgentKind.Grok || agent == AgentKind.Pi;
        }

        internal List<AggregateSnapshot> Read(IEnumerable<AgentKind> agents)
        {
            DateTime now = DateTime.UtcNow;
            var states = new List<AggregateSnapshot>();
            foreach (AgentKind agent in agents)
            {
                try
                {
                    switch (agent)
                    {
                        case AgentKind.ClaudeCode:
                            var claudeIds = ClaudeLiveSessionReader.LiveSessionIds(home);
                            if (claudeIds.Count > 0)
                            {
                                claude.Refresh();
                                transcripts.Refresh();
                            }
                            states.Add(HaloWindow.BuildClaudeAggregate(
                                ClaudeStatusSourceMerger.Merge(claude.Snapshots(), transcripts.Snapshots()), claudeIds, false, now));
                            break;
                        case AgentKind.Grok:
                            var live = GrokActiveSessionsReader.LiveSessions(home);
                            if (live.Count > 0) grok.Refresh();
                            states.Add(HaloWindow.BuildGrokAggregateForTest(grok.Snapshots(), false, live, grok.TurnStates(), now));
                            break;
                        case AgentKind.Pi:
                            pi.Refresh();
                            states.Add(HaloWindow.BuildPiAggregateForTest(pi.Snapshots(), false, pi.LiveSessionIds(), now));
                            break;
                    }
                }
                catch (Exception ex)
                {
                    SettingsStorage.Log("Background attention: " + agent + " " + ex.GetType().Name);
                }
            }
            return states;
        }
    }
}
