using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace CodexHalo
{
    internal static class AntigravityHook
    {
        private const string Group = "agent-halo-status";
        private static readonly string[] Events = { "PreInvocation", "PostInvocation", "PreToolUse", "PostToolUse", "Stop" };
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);
        internal const int MaxLogBytes = 256 * 1024;

        internal sealed class Record
        {
            public string Id { get; set; }
            public string Event { get; set; }
            public string Model { get; set; }
            public string Tool { get; set; }
            public string ToolId { get; set; }
            public DateTime At { get; set; }
            public bool FullyIdle { get; set; }
            public bool Failed { get; set; }
            public bool Cancelled { get; set; }
        }

        internal static string LogPath(string home)
        {
            return Path.Combine(AgentHaloPaths.LogsDirectory(home), "antigravity-status.jsonl");
        }

        internal static void Configure()
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string exe = AgentHaloPaths.StatusHookExe(home);
            if (!File.Exists(exe)) return;
            try { Configure(home, exe); }
            catch (Exception ex) { SettingsStorage.Log("Antigravity hook setup: " + ex.Message); }
        }

        internal static void Configure(string home, string exe)
        {
            string folder = Path.Combine(home, ".gemini", "config");
            string path = Path.Combine(folder, "hooks.json");
            var json = new JavaScriptSerializer();
            bool exists = File.Exists(path);
            var config = exists ? json.DeserializeObject(File.ReadAllText(path)) as Dictionary<string, object>
                : new Dictionary<string, object>();
            if (config == null) return;
            var group = new Dictionary<string, object>();
            var previous = Value(config, Group) as Dictionary<string, object>;
            if (previous != null && previous.ContainsKey("enabled")) group["enabled"] = previous["enabled"];
            foreach (string name in Events)
            {
                var handler = new Dictionary<string, object> {
                    { "type", "command" }, { "command", "\"" + exe + "\" --antigravity-hook " + name }, { "timeout", 5 }
                };
                group[name] = name.EndsWith("ToolUse", StringComparison.Ordinal)
                    ? new object[] { new Dictionary<string, object> { { "matcher", "*" }, { "hooks", new[] { handler } } } }
                    : new object[] { handler };
            }
            if (previous != null && json.Serialize(previous) == json.Serialize(group)) return;
            config[Group] = group;
            Directory.CreateDirectory(folder);
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, ClaudeHookConfigurator.PrettyPrintJson(json.Serialize(config)), Utf8);
                if (exists) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }

        internal static int WriteFromStandardInput(string name)
        {
            try
            {
                Console.InputEncoding = Utf8;
                // The full hook input can contain user prompts and command output. Persist only status fields.
                var json = new JavaScriptSerializer { MaxJsonLength = 8 * 1024 * 1024 };
                var payload = json.DeserializeObject(Console.In.ReadToEnd()) as Dictionary<string, object>;
                var record = Parse(name, payload, Environment.GetEnvironmentVariable("ANTIGRAVITY_TRAJECTORY_ID")
                    ?? Environment.GetEnvironmentVariable("ANTIGRAVITY_CONVERSATION_ID"), DateTime.UtcNow);
                if (record != null)
                    Append(LogPath(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)), json.Serialize(record));
            }
            catch { /* A telemetry failure must not fail the user's turn. */ }
            return 0;
        }

        internal static Record Parse(string name, Dictionary<string, object> payload, string envId, DateTime now)
        {
            if (payload == null || Array.IndexOf(Events, name) < 0) return null;
            Guid id;
            if (!Guid.TryParse(Field(payload, "conversationId", "conversation_id", "session_id", "sessionId"), out id)
                && !Guid.TryParse(envId, out id)) return null;
            string reason = Field(payload, "terminationReason", "termination_reason");
            object fullyIdle = Value(payload, "fullyIdle") ?? Value(payload, "fully_idle");
            var call = Value(payload, "toolCall") as Dictionary<string, object>;
            return new Record
            {
                Id = id.ToString("D"), Event = name, At = now,
                Model = Field(payload, "modelName", "model_name"),
                Tool = Field(call, "name") ?? Field(payload, "toolName", "tool_name")
                    ?? Field(Value(payload, "tool") as Dictionary<string, object>, "name"),
                ToolId = Field(call, "id"),
                FullyIdle = !(fullyIdle is bool) || (bool)fullyIdle,
                Failed = name == "Stop" && (reason == "ERROR" || Object.Equals(Value(payload, "fatal"), true)),
                Cancelled = name == "Stop" && reason == "USER_CANCELED"
            };
        }

        private static object Value(Dictionary<string, object> values, string key)
        {
            object value;
            return values != null && values.TryGetValue(key, out value) ? value : null;
        }

        private static string Field(Dictionary<string, object> values, params string[] keys)
        {
            foreach (string key in keys)
            {
                string value = Value(values, key) as string;
                if (!String.IsNullOrWhiteSpace(value) && value.Length <= 200) return value;
            }
            return null;
        }

        private static void Append(string path, string line)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            using (var mutex = new Mutex(false, "Local\\AgentHalo-AntigravityStatus"))
            {
                try { if (!mutex.WaitOne(500)) return; }
                catch (AbandonedMutexException) { }
                try
                {
                    using (var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                    {
                        if (file.Length >= MaxLogBytes) file.SetLength(0);
                        file.Seek(0, SeekOrigin.End);
                        byte[] bytes = Utf8.GetBytes(line + "\n");
                        file.Write(bytes, 0, bytes.Length);
                    }
                }
                finally { mutex.ReleaseMutex(); }
            }
        }
    }
}
