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
    internal sealed class AntigravityQuotaSnapshot
    {
        public UsageMetrics Gemini = new UsageMetrics();
        public UsageMetrics ClaudeGpt = new UsageMetrics();
    }

    internal sealed class AntigravityUsageMonitor
    {
        internal static readonly AntigravityUsageMonitor Instance = new AntigravityUsageMonitor();
        private readonly object gate = new object();
        private AntigravityQuotaSnapshot snapshot;
        private UsageFocusLease currentLease;
        private DateTime nextRefresh;
        private bool refreshing;
        private const string EndpointPath = "/exa.language_server_pb.LanguageServerService/RetrieveUserQuotaSummary";
        private const int MaxResponseChars = 512 * 1024;

        internal AntigravityQuotaSnapshot Read()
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
            AntigravityQuotaSnapshot result = null;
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
                    DateTime reset = new[] { result.Gemini, result.ClaudeGpt }
                        .SelectMany(group => new[] { group.FiveHourResetUtc, group.WeeklyResetUtc })
                        .Where(time => time > now).DefaultIfEmpty(nextRefresh).Min();
                    if (reset < nextRefresh)
                        nextRefresh = new[] { now.AddSeconds(30), reset.AddSeconds(5) }.Max();
                }
            }
        }

        private static AntigravityQuotaSnapshot Fetch(UsageFocusLease lease)
        {
            string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".gemini", "antigravity", "daemon");
            if (!Directory.Exists(folder)) return null;
            var json = new JavaScriptSerializer { MaxJsonLength = MaxResponseChars };
            var binaries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Process host in Process.GetProcessesByName("Antigravity")) using (host)
            {
                try
                {
                    var module = host.MainModule;
                    if (module != null)
                        binaries.Add(Path.Combine(Path.GetDirectoryName(module.FileName), "resources", "bin"));
                }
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
                    if (hub == null || hub.pid <= 0 || String.IsNullOrWhiteSpace(hub.csrfToken)
                        || hub.csrfToken.Length > 1024 || hub.csrfToken.Any(Char.IsControl)) continue;
                    Uri endpoint;
                    using (var process = Process.GetProcessById(hub.pid))
                    {
                        var module = process.MainModule;
                        if (!process.ProcessName.StartsWith("language_server", StringComparison.OrdinalIgnoreCase) ||
                            module == null || !binaries.Contains(Path.GetDirectoryName(module.FileName)) ||
                            file.LastWriteTimeUtc < process.StartTime.ToUniversalTime().AddSeconds(-5)) continue;
                        endpoint = SelectEndpoint(hub.httpsPort, hub.httpPort, port => OwnsLoopbackPort(hub.pid, port));
                    }
                    if (endpoint == null) continue;
                    var metrics = ReadEndpoint(endpoint, hub.csrfToken, lease);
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

        internal static Uri SelectEndpoint(int httpsPort, int httpPort, Func<int, bool> ownsLoopbackPort)
        {
            // An unset HTTPS port identifies an HTTP-only daemon. Never
            // downgrade a daemon that advertises HTTPS but fails validation.
            int port = httpsPort == 0 ? httpPort : httpsPort;
            if (!ValidPort(port) || !ownsLoopbackPort(port)) return null;
            return new UriBuilder(httpsPort == 0 ? Uri.UriSchemeHttp : Uri.UriSchemeHttps,
                "127.0.0.1", port, EndpointPath).Uri;
        }

        private static AntigravityQuotaSnapshot ReadEndpoint(Uri uri, string csrf, UsageFocusLease lease)
        {
            bool secure = uri.Scheme == Uri.UriSchemeHttps;
            if (secure) ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072; // TLS 1.2.
            var request = (HttpWebRequest)WebRequest.Create(uri);
            request.Method = "POST";
            request.AllowAutoRedirect = false;
            request.Proxy = null;
            request.Timeout = 4000;
            request.ReadWriteTimeout = 4000;
            request.ContentType = "application/json";
            // The desktop daemon uses its own localhost certificate. Scope trust
            // to this request, after verifying that Antigravity owns the port.
            if (secure)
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

        internal static AntigravityQuotaSnapshot Parse(string body)
        {
            var json = new JavaScriptSerializer { MaxJsonLength = MaxResponseChars };
            Dictionary<string, object> root;
            try { root = json.DeserializeObject(body) as Dictionary<string, object>; }
            catch (ArgumentException) { return null; }
            catch (InvalidOperationException) { return null; }
            var wrapped = Get(root, "response") as Dictionary<string, object>;
            var groups = (Get(wrapped, "groups") ?? Get(root, "groups")) as IList;
            if (groups == null) return null;
            var result = new AntigravityQuotaSnapshot();
            foreach (var group in groups)
            {
                var buckets = Get(group as Dictionary<string, object>, "buckets") as IList;
                if (buckets == null) continue;
                foreach (var entry in buckets)
                {
                    var bucket = entry as Dictionary<string, object>;
                    UsageMetrics track;
                    bool fiveHour;
                    switch (Get(bucket, "bucketId") as string)
                    {
                        case "gemini-5h": track = result.Gemini; fiveHour = true; break;
                        case "gemini-weekly": track = result.Gemini; fiveHour = false; break;
                        case "3p-5h": track = result.ClaudeGpt; fiveHour = true; break;
                        case "3p-weekly": track = result.ClaudeGpt; fiveHour = false; break;
                        default: continue;
                    }
                    object fraction = Get(bucket, "remainingFraction");
                    if (!(fraction is int || fraction is long || fraction is decimal || fraction is double)) continue;
                    double value = Convert.ToDouble(fraction, CultureInfo.InvariantCulture);
                    if (Double.IsNaN(value) || Double.IsInfinity(value) || value < 0 || value > 1) continue;
                    double used = (1 - value) * 100;
                    DateTime reset;
                    if (!DateTime.TryParse(Get(bucket, "resetTime") as string, CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out reset)) reset = DateTime.MinValue;
                    if (fiveHour && !track.HasFiveHour)
                    {
                        track.HasFiveHour = true;
                        track.FiveHourUsedPercent = used;
                        track.FiveHourResetUtc = reset;
                    }
                    if (!fiveHour && !track.HasWeekly)
                    {
                        track.HasWeekly = true;
                        track.WeeklyUsedPercent = used;
                        track.WeeklyResetUtc = reset;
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
            public int httpPort { get; set; }
            public string csrfToken { get; set; }
        }
    }
}
