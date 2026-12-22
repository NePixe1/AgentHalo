using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Web.Script.Serialization;

namespace CodexHalo
{
    internal static class OpenCodeChecks
    {
        internal static void Run()
        {
            DateTime started;
            using (var process = System.Diagnostics.Process.GetCurrentProcess())
                Check(OpenCodeMonitor.TryGetLiveProcessStartTime(process.Id, out started) &&
                    Math.Abs((started - process.StartTime.ToUniversalTime()).TotalSeconds) < 1,
                    "limited query validates process creation time");
            Check(!OpenCodeMonitor.TryGetLiveProcessStartTime(Int32.MaxValue, out started), "dead pid is rejected");
            var json = new JavaScriptSerializer();
            var data = json.DeserializeObject("{\"sessions\":[{\"id\":\"root\",\"title\":\"Monitor tests\",\"state\":\"thinking\",\"input\":120,\"output\":10,\"context\":400,\"contextWindow\":1000},{\"id\":\"child\",\"parentID\":\"root\",\"state\":\"done\"}]}") as Dictionary<string, object>;
            var sessions = OpenCodeMonitor.Parse(data);
            Check(sessions.Count == 1 && sessions[0].State == HaloState.Thinking, "child done does not complete root");
            Check(sessions[0].ContextWindowTokens == 1000 && sessions[0].TurnInputTokens == 120, "OpenCode metrics");
            Check(OpenCodeMonitor.BuildAggregate(sessions, false, false, DateTime.UtcNow).Label == "OFFLINE", "process exit overrides stale active");
            var connecting = OpenCodeMonitor.BuildAggregate(sessions, false, false, DateTime.UtcNow, true);
            Check(connecting.Label == "CONNECTING" && connecting.State == HaloState.Idle && connecting.Sessions.Count == 0,
                "running without plugin is unknown, not offline or fabricated standby");
            Check(DetailsWindow.FriendlyStatusDetailForTest(connecting, connecting.Sessions) == L10n.Instance["status.connecting_opencode"],
                "missing plugin subtitle must not say offline");
            Check(OpenCodeMonitor.BuildAggregate(new List<SessionSnapshot>(), true, false, DateTime.UtcNow).Label == "STANDBY", "online empty instance is standby");
            Check(OpenCodeMonitor.BuildAggregate(sessions, true, true, DateTime.UtcNow).Label == "PAUSED", "pause");
            data = json.DeserializeObject("{\"sessions\":[{\"id\":\"root\",\"state\":\"thinking\"},{\"id\":\"child\",\"parentID\":\"root\",\"state\":\"attention\"}]}") as Dictionary<string, object>;
            Check(OpenCodeMonitor.BuildAggregate(OpenCodeMonitor.Parse(data), true, false, DateTime.UtcNow).State == HaloState.Attention, "child permission reaches attention");
            HaloSettings settings = new HaloSettings();
            settings.SetFocusedAgent(AgentKind.OpenCode);
            Check(settings.GetFocusedAgent() == AgentKind.OpenCode, "OpenCode focus persistence");
            settings.EnabledAgents = new List<string> { "codex", "pi" };
            Check(!settings.IsAgentEnabled(AgentKind.OpenCode), "existing enabled agents are preserved");
            var done = new List<SessionSnapshot> { new SessionSnapshot {
                Agent = AgentKind.OpenCode, State = HaloState.Done,
                CompletedUtc = DateTime.UtcNow, Action = "Complete" } };
            Check(OpenCodeMonitor.BuildAggregate(done, true, false, DateTime.UtcNow).Label == "COMPLETE", "fresh completion");
            Check(OpenCodeMonitor.BuildAggregate(done, true, false, DateTime.UtcNow.AddSeconds(10)).Label == "STANDBY", "completion settles without losing presence");
            CheckWaitEvidence();
        }

        private static void CheckWaitEvidence()
        {
            DateTime now = DateTime.UtcNow;
            DateTime since = now.AddMinutes(-5);
            long at = (long)(since - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
            string stamp = at.ToString(CultureInfo.InvariantCulture);
            var row = new Dictionary<string, object> { { "id", "ses_fixture" }, { "state", "attention" },
                { "event", "form.created" }, { "waitSince", since.ToString("o") }, { "updatedAt", now.ToString("o") } };
            var snapshot = new Dictionary<string, object> { { "sessions", new[] { row } } };
            string path = Path.Combine(Path.GetTempPath(), "ah-oc-waits-" + Guid.NewGuid().ToString("N") + ".db");
            IntPtr handle;
            Check(sqlite3_open(path, out handle) == 0, "create wait fixture");
            try
            {
                Exec(handle, "CREATE TABLE session_v2(id TEXT PRIMARY KEY,time_suspended INTEGER,time_idle INTEGER);" +
                    "CREATE TABLE session_part(message_id TEXT, session_id TEXT, type TEXT, call_id TEXT, time_created INTEGER, data TEXT);" +
                    "INSERT INTO session_v2 VALUES('ses_fixture'," + stamp + "-60000,NULL);" +
                    "INSERT INTO session_part VALUES('m1','ses_fixture','tool','call_a'," + stamp +
                    "-1000,'{\"name\":\"question\",\"state\":{\"status\":\"running\"}}');");
                using (var db = new CodexSQLiteLogStore(path))
                {
                    Func<Dictionary<string, object>, DateTime, bool, OpenCodeMonitor.WaitEvidence> read =
                        (entry, sinceAt, form) => OpenCodeMonitor.ReadWaitEvidence(db, entry, sinceAt, form);
                    Check(OpenCodeMonitor.Parse(snapshot, now, read)[0].State == HaloState.Attention,
                        "confirmed OpenCode 2.4 question stays purple after the old timeout");
                    row["waitMessageId"] = null;
                    Check(OpenCodeMonitor.Parse(snapshot, now, read)[0].State == HaloState.Working,
                        "a new unbound form cannot borrow another question's running state");
                    row.Remove("waitMessageId");
                    Exec(handle, "UPDATE session_part SET data='{\"name\":\"question\",\"state\":{\"status\":\"completed\"}}';");
                    Check(OpenCodeMonitor.Parse(snapshot, now, read)[0].State == HaloState.Working,
                        "a completed question tool clears an unanswered legacy snapshot");
                    Exec(handle, "INSERT INTO session_part VALUES('m2','ses_fixture','tool','call_a'," + stamp +
                        "-2000,'{\"name\":\"question\",\"state\":{\"status\":\"running\"}}');");
                    row["waitToolId"] = "call_a";
                    row["waitMessageId"] = "m2";
                    Check(OpenCodeMonitor.Parse(snapshot, now, read)[0].State == HaloState.Attention,
                        "another message completing the same call ID cannot dismiss this question");
                    row["waitMessageId"] = null;
                    row["formVerifiedAt"] = now.ToString("o");
                    Check(OpenCodeMonitor.Parse(snapshot, now, read)[0].State == HaloState.Attention,
                        "a verified unbound form survives conflicting tool evidence");
                    row.Remove("waitMessageId");
                    Check(OpenCodeMonitor.Parse(snapshot, now, read)[0].State == HaloState.Attention,
                        "legacy snapshots ignore ambiguous tool matches");
                    row.Remove("formVerifiedAt");
                    row.Remove("waitToolId");
                    Exec(handle, "UPDATE session_v2 SET time_suspended=NULL,time_idle=" + stamp + "+1000;");
                    Check(OpenCodeMonitor.Parse(snapshot, now, read)[0].State == HaloState.Idle,
                        "a persisted turn end rejects a stale form");
                    row["event"] = "permission.asked";
                    row["waitSince"] = now.AddMilliseconds(-350).ToString("o");
                    row["fallbackState"] = "working";
                    Check(OpenCodeMonitor.Parse(snapshot, now)[0].State == HaloState.Working,
                        "a short auto-approval cannot flash purple");
                    Check(OpenCodeMonitor.Parse(snapshot, now.AddSeconds(2))[0].State == HaloState.Attention,
                        "a sustained explicit permission is still purple");
                }
            }
            finally { sqlite3_close(handle); File.Delete(path); }
        }

        private static void Exec(IntPtr db, string sql)
        {
            Check(sqlite3_exec(db, sql, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero) == 0, "seed wait fixture");
        }

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        private static extern int sqlite3_open(string path, out IntPtr db);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        private static extern int sqlite3_exec(IntPtr db, string sql, IntPtr callback, IntPtr context, IntPtr error);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_close(IntPtr db);

        private static void Check(bool ok, string detail) { if (!ok) throw new Exception("OpenCode: " + detail); }
    }
}
