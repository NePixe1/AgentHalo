using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace CodexHalo
{
    internal sealed class AntigravityUsageMonitor
    {
        internal static readonly AntigravityUsageMonitor Instance = new AntigravityUsageMonitor();
        private readonly object gate = new object();
        private UsageMetrics snapshot;
        private UsageFocusLease currentLease;
        private DateTime nextRefresh;
        private bool refreshing;
        private const string EndpointPath = "/exa.language_server_pb.LanguageServerService/RetrieveUserQuotaSummary";
        private const int MaxResponseChars = 512 * 1024;

        internal UsageMetrics Read()
        {
            UsageFocusLease lease;
            if (!UsageFocusGate.TryAcquire(AgentKind.Antigravity, out lease)) return null;
            lock (gate)
            {
                if (currentLease == null || currentLease.Generation != lease.Generation)
                {
                    currentLease = lease;
                    snapshot = null;
                    nextRefresh = DateTime.MinValue;
                    refreshing = false;
                }
                if (!refreshing && DateTime.UtcNow >= nextRefresh)
                {
                    refreshing = true;
                    Task.Run(() => Refresh(lease));
                }
                return snapshot;
            }
        }

        private void Refresh(UsageFocusLease lease)
        {
            UsageMetrics result = null;
            try { result = Fetch(lease); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { SettingsStorage.Log("Antigravity quota: " + ex.GetType().Name); }
            lock (gate)
            {
                if (currentLease.Generation != lease.Generation) return;
                refreshing = false;
                if (!UsageFocusGate.IsCurrent(lease)) return;
                snapshot = result;
                DateTime now = DateTime.UtcNow;
                nextRefresh = now.AddMinutes(result == null ? 1 : 5);
                if (result != null)
                {
                    foreach (DateTime reset in new[] { result.FiveHourResetUtc, result.WeeklyResetUtc })
                    {
                        if (reset > now && reset < nextRefresh)
                            nextRefresh = new[] { now.AddSeconds(30), reset.AddSeconds(5) }.Max();
                    }
                }
            }
        }

        private static UsageMetrics Fetch(UsageFocusLease lease)
        {
            string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".gemini", "antigravity", "daemon");
            if (!Directory.Exists(folder)) return null;
            var json = new JavaScriptSerializer { MaxJsonLength = MaxResponseChars };
            var binaries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Process host in Process.GetProcessesByName("Antigravity")) using (host)
            {
                try { binaries.Add(Path.Combine(Path.GetDirectoryName(host.MainModule.FileName), "resources", "bin")); }
                catch (System.ComponentModel.Win32Exception) { }
                catch (InvalidOperationException) { }
            }
            if (binaries.Count == 0) return null;
            foreach (var file in new DirectoryInfo(folder).EnumerateFiles("hub_*.json").OrderByDescending(f => f.LastWriteTimeUtc).Take(12))
            {
                UsageFocusGate.ThrowIfInactive(lease);
                try
                {
                    if (file.Length > 16384 || (file.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    var hub = json.Deserialize<Hub>(File.ReadAllText(file.FullName));
                    if (hub == null || hub.pid <= 0 || !ValidPort(hub.httpsPort) || String.IsNullOrWhiteSpace(hub.csrfToken)
                        || hub.csrfToken.Length > 1024 || hub.csrfToken.Any(Char.IsControl)) continue;
                    using (var process = Process.GetProcessById(hub.pid))
                    {
                        if (!process.ProcessName.StartsWith("language_server", StringComparison.OrdinalIgnoreCase) ||
                            !binaries.Contains(Path.GetDirectoryName(process.MainModule.FileName)) ||
                            file.LastWriteTimeUtc < process.StartTime.ToUniversalTime().AddSeconds(-5) ||
                            !OwnsLoopbackPort(hub.pid, hub.httpsPort)) continue;
                    }
                    var metrics = ReadEndpoint(hub.httpsPort, hub.csrfToken, lease);
                    if (metrics != null) return metrics;
                }
                catch (WebException ex)
                {
                    if (ex.Response != null) ex.Response.Close();
                    UsageFocusGate.ThrowIfInactive(lease);
                    SettingsStorage.Log("Antigravity quota transport: " + ex.Status);
                }
                catch (ArgumentException) { }
                catch (InvalidOperationException) { }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                catch (System.ComponentModel.Win32Exception) { }
            }
            return null;
        }

        private static UsageMetrics ReadEndpoint(int port, string csrf, UsageFocusLease lease)
        {
            var uri = new Uri("https://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + EndpointPath);
            ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072; // TLS 1.2, as for Codex and Grok.
            var request = (HttpWebRequest)WebRequest.Create(uri);
            request.Method = "POST";
            request.AllowAutoRedirect = false;
            request.Proxy = null;
            request.Timeout = 4000;
            request.ReadWriteTimeout = 4000;
            request.ContentType = "application/json";
            // The desktop daemon uses its own localhost certificate. Scope trust
            // to this request, after verifying that Antigravity owns the port.
            request.ServerCertificateValidationCallback = (sender, cert, chain, errors) =>
                cert != null && (errors & SslPolicyErrors.RemoteCertificateNotAvailable) == 0;
            request.Headers["Connect-Protocol-Version"] = "1";
            request.Headers["x-codeium-csrf-token"] = csrf;
            byte[] body = Encoding.UTF8.GetBytes("{\"metadata\":{\"ideName\":\"antigravity\",\"extensionName\":\"antigravity\",\"ideVersion\":\"unknown\",\"locale\":\"en\"}}");
            request.ContentLength = body.Length;
            if (!UsageFocusGate.RegisterRequest(lease, request)) return null;
            try
            {
                using (Stream stream = request.GetRequestStream()) stream.Write(body, 0, body.Length);
                using (var response = (HttpWebResponse)request.GetResponse())
                {
                    if (response.StatusCode != HttpStatusCode.OK) return null;
                    using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                    {
                        var text = new char[MaxResponseChars + 1];
                        int count = reader.ReadBlock(text, 0, text.Length);
                        return count <= MaxResponseChars ? Parse(new string(text, 0, count)) : null;
                    }
                }
            }
            finally { UsageFocusGate.UnregisterRequest(request); }
        }

        private static bool ValidPort(int port) { return port > 0 && port <= 65535; }

        internal static UsageMetrics Parse(string body)
        {
            var json = new JavaScriptSerializer { MaxJsonLength = MaxResponseChars };
            Dictionary<string, object> root;
            try { root = json.DeserializeObject(body) as Dictionary<string, object>; }
            catch (ArgumentException) { return null; }
            catch (InvalidOperationException) { return null; }
            var wrapped = Get(root, "response") as Dictionary<string, object>;
            var groups = (Get(wrapped, "groups") ?? Get(root, "groups")) as IList;
            if (groups == null) return null;
            var result = new UsageMetrics { ContextInputTokens = -1 };
            foreach (var group in groups)
            {
                var buckets = Get(group as Dictionary<string, object>, "buckets") as IList;
                if (buckets == null) continue;
                foreach (var entry in buckets)
                {
                    var bucket = entry as Dictionary<string, object>;
                    string id = Get(bucket, "bucketId") as string;
                    if (id != "gemini-5h" && id != "gemini-weekly") continue;
                    object fraction = Get(bucket, "remainingFraction");
                    if (!(fraction is int || fraction is long || fraction is decimal || fraction is double)) continue;
                    double value = Convert.ToDouble(fraction, CultureInfo.InvariantCulture);
                    if (Double.IsNaN(value) || Double.IsInfinity(value) || value < 0 || value > 1) continue;
                    double used = (1 - value) * 100;
                    DateTime reset;
                    if (!DateTime.TryParse(Get(bucket, "resetTime") as string, CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out reset)) reset = DateTime.MinValue;
                    if (id == "gemini-5h" && !result.HasFiveHour)
                    {
                        result.HasFiveHour = true;
                        result.FiveHourUsedPercent = used;
                        result.FiveHourResetUtc = reset;
                    }
                    if (id == "gemini-weekly" && !result.HasWeekly)
                    {
                        result.HasWeekly = true;
                        result.WeeklyUsedPercent = used;
                        result.WeeklyResetUtc = reset;
                    }
                }
            }
            return result;
        }

        private static object Get(Dictionary<string, object> obj, string key)
        {
            object value;
            return obj != null && obj.TryGetValue(key, out value) ? value : null;
        }

        internal static int WriteSnapshot(string path)
        {
            UsageFocusGate.Activate(AgentKind.Antigravity);
            try
            {
                UsageFocusLease lease;
                UsageFocusGate.TryAcquire(AgentKind.Antigravity, out lease);
                var metrics = Fetch(lease);
                File.WriteAllText(path, new JavaScriptSerializer().Serialize(metrics));
                return metrics == null ? 1 : 0;
            }
            finally { UsageFocusGate.DeactivateAll(); }
        }

        private static bool OwnsLoopbackPort(int pid, int port)
        {
            int bytes = 0;
            const int afInet = 2, listeners = 3;
            if (GetExtendedTcpTable(IntPtr.Zero, ref bytes, false, afInet, listeners, 0) != 122 || bytes < 4)
                return false;
            IntPtr buffer = Marshal.AllocHGlobal(bytes);
            try
            {
                if (GetExtendedTcpTable(buffer, ref bytes, false, afInet, listeners, 0) != 0) return false;
                int rows = Math.Min(Marshal.ReadInt32(buffer), (bytes - 4) / 24);
                for (int i = 0; i < rows; i++)
                {
                    int offset = 4 + i * 24;
                    if (Marshal.ReadInt32(buffer, offset + 20) != pid || Marshal.ReadInt32(buffer, offset + 4) != 0x0100007f)
                        continue;
                    int networkOrder = Marshal.ReadInt32(buffer, offset + 8);
                    if (((networkOrder & 255) << 8 | ((networkOrder >> 8) & 255)) == port) return true;
                }
                return false;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }

        [DllImport("iphlpapi.dll")]
        private static extern uint GetExtendedTcpTable(IntPtr table, ref int bytes,
            [MarshalAs(UnmanagedType.Bool)] bool sort, int family, int tableClass, uint reserved);

        private sealed class Hub
        {
            public int pid { get; set; }
            public int httpsPort { get; set; }
            public string csrfToken { get; set; }
        }
    }
}
