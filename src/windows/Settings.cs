using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using Forms = System.Windows.Forms;
using DrawingColor = System.Drawing.Color;
using MediaColor = System.Windows.Media.Color;
using MediaBrush = System.Windows.Media.Brush;
using MediaPen = System.Windows.Media.Pen;
using MediaPoint = System.Windows.Point;

namespace CodexHalo
{
public sealed class HaloSettings
    {
        public bool HasPosition { get; set; }
        public double Left { get; set; }
        public double Top { get; set; }
        public bool AlwaysOnTop { get; set; }
        public bool Paused { get; set; }
        public string InstalledAt { get; set; }
        public Dictionary<string, string> Acknowledged { get; set; }
        public string AcknowledgedErrorAt { get; set; }
        public int HaloScalePercent { get; set; }
        public string FocusedAgent { get; set; }
        public List<string> EnabledAgents { get; set; }
        public bool AutoSwitchOnAttention { get; set; }
        public string Language { get; set; }  // null = follow system

        public HaloSettings()
        {
            AlwaysOnTop = true;
            HaloScalePercent = 100;
            FocusedAgent = "codex";
            EnabledAgents = DefaultAgents().Select(AgentKey).ToList();
            AutoSwitchOnAttention = true;
            InstalledAt = DateTime.UtcNow.ToString("o");
            Acknowledged = new Dictionary<string, string>();
            Language = null;  // follow system by default
        }

        public AgentKind GetFocusedAgent()
        {
            if (String.Equals(FocusedAgent, "antigravity", StringComparison.OrdinalIgnoreCase)) return AgentKind.Antigravity;
            if (String.Equals(FocusedAgent, "deepseek", StringComparison.OrdinalIgnoreCase)) return AgentKind.DeepSeek;
            if (String.Equals(FocusedAgent, "workbuddy", StringComparison.OrdinalIgnoreCase)) return AgentKind.WorkBuddy;
            if (String.Equals(FocusedAgent, "opencode", StringComparison.OrdinalIgnoreCase)) return AgentKind.OpenCode;
            if (String.Equals(FocusedAgent, "claudeCode", StringComparison.OrdinalIgnoreCase))
            {
                return AgentKind.ClaudeCode;
            }
            if (String.Equals(FocusedAgent, "grok", StringComparison.OrdinalIgnoreCase))
            {
                return AgentKind.Grok;
            }
            if (String.Equals(FocusedAgent, "pi", StringComparison.OrdinalIgnoreCase))
            {
                return AgentKind.Pi;
            }
            return AgentKind.Codex;
        }

        public static AgentKind[] SupportedAgents()
        {
            return new[]
            {
                AgentKind.Codex,
                AgentKind.ClaudeCode,
                AgentKind.Grok,
                AgentKind.Pi,
                AgentKind.OpenCode,
                AgentKind.WorkBuddy,
                AgentKind.DeepSeek,
                AgentKind.Antigravity
            };
        }

        private static IEnumerable<AgentKind> DefaultAgents()
        {
            return SupportedAgents().Where(agent => agent != AgentKind.Antigravity);
        }

        public static string AgentKey(AgentKind agent)
        {
            if (agent == AgentKind.Antigravity) return "antigravity";
            if (agent == AgentKind.DeepSeek) return "deepseek";
            if (agent == AgentKind.WorkBuddy) return "workbuddy";
            if (agent == AgentKind.OpenCode) return "opencode";
            if (agent == AgentKind.ClaudeCode)
            {
                return "claudeCode";
            }
            if (agent == AgentKind.Grok)
            {
                return "grok";
            }
            if (agent == AgentKind.Pi)
            {
                return "pi";
            }
            return "codex";
        }

        public static bool TryParseAgentKey(string value, out AgentKind agent)
        {
            if (String.Equals(value, "antigravity", StringComparison.OrdinalIgnoreCase))
            {
                agent = AgentKind.Antigravity;
                return true;
            }
            if (String.Equals(value, "deepseek", StringComparison.OrdinalIgnoreCase))
            {
                agent = AgentKind.DeepSeek;
                return true;
            }
            if (String.Equals(value, "workbuddy", StringComparison.OrdinalIgnoreCase))
            {
                agent = AgentKind.WorkBuddy;
                return true;
            }
            if (String.Equals(value, "opencode", StringComparison.OrdinalIgnoreCase))
            {
                agent = AgentKind.OpenCode;
                return true;
            }
            if (String.Equals(value, "codex", StringComparison.OrdinalIgnoreCase))
            {
                agent = AgentKind.Codex;
                return true;
            }
            if (String.Equals(value, "claudeCode", StringComparison.OrdinalIgnoreCase))
            {
                agent = AgentKind.ClaudeCode;
                return true;
            }
            if (String.Equals(value, "grok", StringComparison.OrdinalIgnoreCase))
            {
                agent = AgentKind.Grok;
                return true;
            }
            if (String.Equals(value, "pi", StringComparison.OrdinalIgnoreCase))
            {
                agent = AgentKind.Pi;
                return true;
            }
            agent = AgentKind.Codex;
            return false;
        }

        public List<AgentKind> GetEnabledAgents()
        {
            if (EnabledAgents == null)
            {
                return DefaultAgents().ToList();
            }
            List<AgentKind> result = new List<AgentKind>();
            foreach (AgentKind candidate in SupportedAgents())
            {
                if (EnabledAgents.Any(delegate(string value)
                    {
                        AgentKind parsed;
                        return TryParseAgentKey(value, out parsed) && parsed == candidate;
                    }))
                {
                    result.Add(candidate);
                }
            }
            if (result.Count == 0)
            {
                result.Add(AgentKind.Codex);
            }
            return result;
        }

        public bool IsAgentEnabled(AgentKind agent)
        {
            return GetEnabledAgents().Contains(agent);
        }

        public bool SetAgentEnabled(AgentKind agent, bool enabled)
        {
            List<AgentKind> agents = GetEnabledAgents();
            bool currentlyEnabled = agents.Contains(agent);
            if (currentlyEnabled == enabled)
            {
                return true;
            }
            if (!enabled && agents.Count == 1)
            {
                return false;
            }
            if (enabled)
            {
                agents.Add(agent);
                agents = SupportedAgents().Where(agents.Contains).ToList();
            }
            else
            {
                agents.Remove(agent);
            }
            EnabledAgents = agents.Select(AgentKey).ToList();
            if (!agents.Contains(GetFocusedAgent()))
            {
                FocusedAgent = AgentKey(agents[0]);
            }
            return true;
        }

        internal bool ReplaceEnabledAgents(IEnumerable<AgentKind> detected)
        {
            var selected = new HashSet<AgentKind>(detected);
            var agents = SupportedAgents().Where(selected.Contains).ToList();
            if (agents.Count == 0) return false;
            EnabledAgents = agents.Select(AgentKey).ToList();
            if (!agents.Contains(GetFocusedAgent())) FocusedAgent = AgentKey(agents[0]);
            return true;
        }

        public bool NormalizeEnabledAgents()
        {
            List<AgentKind> agents = GetEnabledAgents();
            List<string> canonical = agents.Select(AgentKey).ToList();
            bool changed = EnabledAgents == null ||
                !EnabledAgents.SequenceEqual(canonical, StringComparer.Ordinal);
            EnabledAgents = canonical;
            if (!agents.Contains(GetFocusedAgent()))
            {
                FocusedAgent = AgentKey(agents[0]);
                changed = true;
            }
            return changed;
        }

        public void SetFocusedAgent(AgentKind agent)
        {
            if (IsAgentEnabled(agent))
            {
                FocusedAgent = AgentKey(agent);
            }
        }

        public DateTime GetInstalledUtc()
        {
            DateTime parsed;
            if (DateTime.TryParse(InstalledAt, CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out parsed))
            {
                return parsed.ToUniversalTime();
            }
            return DateTime.UtcNow;
        }

        public DateTime GetAcknowledgedUtc(string threadId)
        {
            string value;
            DateTime parsed;
            if (Acknowledged != null && Acknowledged.TryGetValue(threadId, out value) &&
                DateTime.TryParse(value, CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind, out parsed))
            {
                return parsed.ToUniversalTime();
            }
            return DateTime.MinValue;
        }

        public void Acknowledge(string threadId, DateTime completedUtc)
        {
            if (Acknowledged == null)
            {
                Acknowledged = new Dictionary<string, string>();
            }
            Acknowledged[threadId] = completedUtc.ToUniversalTime().ToString("o");
        }

        public DateTime GetAcknowledgedErrorUtc()
        {
            DateTime parsed;
            return DateTime.TryParse(AcknowledgedErrorAt, CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out parsed)
                ? parsed.ToUniversalTime() : DateTime.MinValue;
        }
    }

public static class SettingsStorage
    {
        private static readonly JavaScriptSerializer Serializer = new JavaScriptSerializer();

        public static string AppDirectory
        {
            get
            {
                string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                return Path.Combine(root, "CodexHalo");
            }
        }

        public static string SettingsPath
        {
            get { return Path.Combine(AppDirectory, "settings.json"); }
        }

        public static HaloSettings Load()
        {
            try
            {
                if (File.Exists(SettingsPath))
                {
                    HaloSettings result = Serializer.Deserialize<HaloSettings>(
                        File.ReadAllText(SettingsPath, Encoding.UTF8));
                    if (result != null)
                    {
                        bool repaired = false;
                        if (result.Acknowledged == null)
                        {
                            result.Acknowledged = new Dictionary<string, string>();
                            repaired = true;
                        }
                        if (String.IsNullOrEmpty(result.InstalledAt))
                        {
                            result.InstalledAt = DateTime.UtcNow.ToString("o");
                            repaired = true;
                        }
                        if (result.Paused)
                        {
                            // Pause is a temporary runtime control. Persisting it
                            // makes the next launch look like a broken monitor.
                            result.Paused = false;
                            repaired = true;
                        }
                        if (!HaloWindow.IsValidScalePercent(result.HaloScalePercent))
                        {
                            result.HaloScalePercent = 100;
                            repaired = true;
                        }
                        AgentKind parsedFocusedAgent;
                        if (!TryParseFocusedAgent(result.FocusedAgent,
                                out parsedFocusedAgent))
                        {
                            result.FocusedAgent = "codex";
                            repaired = true;
                        }
                        repaired = result.NormalizeEnabledAgents() || repaired;
                        if (repaired)
                        {
                            Save(result);
                        }
                        return result;
                    }
                }
            }
            catch (Exception ex)
            {
                Log("Settings load failed: " + ex.Message);
            }
            return new HaloSettings();
        }

        private static bool TryParseFocusedAgent(string value, out AgentKind agent)
        {
            return HaloSettings.TryParseAgentKey(value, out agent);
        }

        public static void Save(HaloSettings settings)
        {
            try
            {
                Directory.CreateDirectory(AppDirectory);
                string temp = SettingsPath + ".tmp";
                bool runtimePaused = settings.Paused;
                settings.Paused = false;
                string json;
                try
                {
                    json = Serializer.Serialize(settings);
                }
                finally
                {
                    settings.Paused = runtimePaused;
                }
                File.WriteAllText(temp, json, Encoding.UTF8);
                if (File.Exists(SettingsPath))
                {
                    File.Delete(SettingsPath);
                }
                File.Move(temp, SettingsPath);
            }
            catch (Exception ex)
            {
                Log("Settings save failed: " + ex.Message);
            }
        }

        public static void Log(string text)
        {
            try
            {
                Directory.CreateDirectory(AppDirectory);
                File.AppendAllText(Path.Combine(AppDirectory, "halo.log"),
                    DateTime.Now.ToString("s") + " " + text + Environment.NewLine);
            }
            catch
            {
            }
        }
    }
}

