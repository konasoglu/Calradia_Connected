#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using CalradiaConnected.Common.Config;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CalradiaConnected.Common.Discovery
{
    /// <summary>
    /// Shared Master Server List & Bookmark Registry client used by both the Bannerlord Mod
    /// and the WPF Server Manager. Supports any deployed Cloudflare Worker / HTTP Master Server URL,
    /// graceful offline fallback, and persistent Favorite / Recent servers in saved-servers.json.
    /// </summary>
    public static class MasterServerClient
    {
        public const string EnvVarMasterUrl = "CALRADIA_MASTER_URL";

        private static readonly HashSet<string> BaseOrClientOnlyModules = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Native",
            "SandBoxCore",
            "SandBox",
            "Sandbox",
            "CustomBattle",
            "StoryMode",
            "NavalDLC",
            "CalradiaConnected",
            "Bannerlord.Harmony",
            "BetterExceptionWindow",
            "Bannerlord.ButterLib",
            "Bannerlord.UIExtenderEx",
            "Bannerlord.MBOptionScreen",
            "BnnrCheatMenu"
        };

        public static bool IsBaseOrOptionalClientModule(string? moduleId)
        {
            return string.IsNullOrWhiteSpace(moduleId) || BaseOrClientOnlyModules.Contains(moduleId!.Trim());
        }

        public static string ResolveMasterServerUrl(string? explicitUrl = null)
        {
            string? candidate = explicitUrl;
            if (string.IsNullOrWhiteSpace(candidate))
            {
                candidate = Environment.GetEnvironmentVariable(EnvVarMasterUrl);
            }
            if (string.IsNullOrWhiteSpace(candidate))
            {
                candidate = ServerRuntimeSettings.Current.MasterServerUrl;
            }
            if (string.IsNullOrWhiteSpace(candidate))
            {
                return string.Empty;
            }
            return candidate!.Trim().TrimEnd('/');
        }

        public static string GetSavedServersPath()
        {
            string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            string dir = Path.Combine(docs, "Mount and Blade II Bannerlord", "CalradiaConnectedData");
            try { Directory.CreateDirectory(dir); } catch { }
            return Path.Combine(dir, "saved-servers.json");
        }

        public static List<SavedServerBookmark> LoadSavedBookmarks()
        {
            try
            {
                string path = GetSavedServersPath();
                if (!File.Exists(path)) return new List<SavedServerBookmark>();
                string json = File.ReadAllText(path, Encoding.UTF8);
                return JsonConvert.DeserializeObject<List<SavedServerBookmark>>(json) ?? new List<SavedServerBookmark>();
            }
            catch
            {
                return new List<SavedServerBookmark>();
            }
        }

        public static void SaveBookmarks(List<SavedServerBookmark> bookmarks)
        {
            try
            {
                string path = GetSavedServersPath();
                string json = JsonConvert.SerializeObject(bookmarks, Formatting.Indented);
                File.WriteAllText(path, json, Encoding.UTF8);
            }
            catch { }
        }

        public static void RecordRecentServer(string host, int gamePort, int fastDlPort, string? serverName = null)
        {
            if (string.IsNullOrWhiteSpace(host) || gamePort <= 0) return;
            string cleanHost = host.Trim();
            var list = LoadSavedBookmarks();
            var existing = list.FirstOrDefault(b =>
                string.Equals(b.Host, cleanHost, StringComparison.OrdinalIgnoreCase) &&
                b.GamePort == gamePort);

            if (existing != null)
            {
                existing.LastConnectedUtc = DateTime.UtcNow;
                if (fastDlPort > 0) existing.FastDlPort = fastDlPort;
                if (!string.IsNullOrWhiteSpace(serverName)) existing.ServerName = serverName!.Trim();
            }
            else
            {
                list.Add(new SavedServerBookmark
                {
                    Host = cleanHost,
                    GamePort = gamePort,
                    FastDlPort = fastDlPort > 0 ? fastDlPort : gamePort + 1,
                    ServerName = string.IsNullOrWhiteSpace(serverName) ? $"{cleanHost}:{gamePort}" : serverName!.Trim(),
                    IsFavorite = false,
                    LastConnectedUtc = DateTime.UtcNow
                });
            }

            // Keep all favorites + up to 20 most recent non-favorites
            var trimmed = list
                .OrderByDescending(b => b.IsFavorite)
                .ThenByDescending(b => b.LastConnectedUtc)
                .Take(32)
                .ToList();

            SaveBookmarks(trimmed);
        }

        public static bool ToggleFavorite(string host, int gamePort, int fastDlPort, string? serverName = null)
        {
            if (string.IsNullOrWhiteSpace(host) || gamePort <= 0) return false;
            string cleanHost = host.Trim();
            var list = LoadSavedBookmarks();
            var existing = list.FirstOrDefault(b =>
                string.Equals(b.Host, cleanHost, StringComparison.OrdinalIgnoreCase) &&
                b.GamePort == gamePort);

            bool nowFav;
            if (existing != null)
            {
                existing.IsFavorite = !existing.IsFavorite;
                existing.LastConnectedUtc = DateTime.UtcNow;
                if (!string.IsNullOrWhiteSpace(serverName)) existing.ServerName = serverName!.Trim();
                nowFav = existing.IsFavorite;
            }
            else
            {
                list.Add(new SavedServerBookmark
                {
                    Host = cleanHost,
                    GamePort = gamePort,
                    FastDlPort = fastDlPort > 0 ? fastDlPort : gamePort + 1,
                    ServerName = string.IsNullOrWhiteSpace(serverName) ? $"{cleanHost}:{gamePort}" : serverName!.Trim(),
                    IsFavorite = true,
                    LastConnectedUtc = DateTime.UtcNow
                });
                nowFav = true;
            }

            SaveBookmarks(list);
            return nowFav;
        }

        public static async Task<bool> SendHeartbeatAsync(string? masterUrl, MasterServerHeartbeatDto payload)
        {
            string baseUrl = ResolveMasterServerUrl(masterUrl);
            if (string.IsNullOrEmpty(baseUrl) || payload == null) return false;

            try
            {
                string endpoint = $"{baseUrl}/api/servers/heartbeat";
                byte[] body = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(payload));
                var req = (HttpWebRequest)WebRequest.Create(endpoint);
                req.Method = "POST";
                req.ContentType = "application/json; charset=utf-8";
                req.UserAgent = "CalradiaConnected/1.2.3";
                req.Timeout = 4000;
                req.ReadWriteTimeout = 4000;
                req.ContentLength = body.Length;

                using (var reqStream = await req.GetRequestStreamAsync().ConfigureAwait(false))
                {
                    await reqStream.WriteAsync(body, 0, body.Length).ConfigureAwait(false);
                }

                using var resp = (HttpWebResponse)await req.GetResponseAsync().ConfigureAwait(false);
                return (int)resp.StatusCode >= 200 && (int)resp.StatusCode < 300;
            }
            catch
            {
                return false;
            }
        }

        public static async Task<bool> RemoveHeartbeatAsync(string? masterUrl, string serverId, int gamePort)
        {
            string baseUrl = ResolveMasterServerUrl(masterUrl);
            if (string.IsNullOrEmpty(baseUrl) || string.IsNullOrWhiteSpace(serverId)) return false;

            try
            {
                string endpoint = $"{baseUrl}/api/servers/heartbeat?serverId={Uri.EscapeDataString(serverId)}&gamePort={gamePort}";
                var req = (HttpWebRequest)WebRequest.Create(endpoint);
                req.Method = "DELETE";
                req.UserAgent = "CalradiaConnected/1.2.3";
                req.Timeout = 3000;
                req.ReadWriteTimeout = 3000;

                using var resp = (HttpWebResponse)await req.GetResponseAsync().ConfigureAwait(false);
                return (int)resp.StatusCode >= 200 && (int)resp.StatusCode < 300;
            }
            catch
            {
                return false;
            }
        }

        public static async Task<List<ServerBrowserEntry>> FetchPublicServersAsync(string? masterUrl)
        {
            var result = new List<ServerBrowserEntry>();
            string baseUrl = ResolveMasterServerUrl(masterUrl);
            if (string.IsNullOrEmpty(baseUrl)) return result;

            try
            {
                string endpoint = $"{baseUrl}/api/servers";
                var req = (HttpWebRequest)WebRequest.Create(endpoint);
                req.Method = "GET";
                req.UserAgent = "CalradiaConnected/1.2.3";
                req.Timeout = 3500;
                req.ReadWriteTimeout = 3500;

                using var resp = (HttpWebResponse)await req.GetResponseAsync().ConfigureAwait(false);
                using var sr = new StreamReader(resp.GetResponseStream()!, Encoding.UTF8);
                string json = await sr.ReadToEndAsync().ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(json)) return result;
                var token = JToken.Parse(json);
                JArray? arr = token as JArray ?? token["servers"] as JArray;
                if (arr == null) return result;

                foreach (var item in arr)
                {
                    var entry = item.ToObject<ServerBrowserEntry>();
                    if (entry != null && !string.IsNullOrWhiteSpace(entry.Host) && entry.GamePort > 0)
                    {
                        if (entry.FastDlPort <= 0) entry.FastDlPort = entry.GamePort + 1;
                        entry.SourceTag = "Global";
                        result.Add(entry);
                    }
                }
            }
            catch { }

            return result;
        }

        /// <summary>
        /// Evaluates which required server modules (including War Sails NavalDLC and community mods)
        /// are missing from the client's locally loaded/installed module set.
        /// </summary>
        public static List<string> ComputeMissingModules(IEnumerable<string>? serverModules, bool serverEnableWarSails, IEnumerable<string>? localModules)
        {
            var missing = new List<string>();
            var localSet = new HashSet<string>(
                (localModules ?? Enumerable.Empty<string>()).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()),
                StringComparer.OrdinalIgnoreCase);

            if (serverEnableWarSails && !localSet.Contains("NavalDLC"))
            {
                missing.Add("NavalDLC");
            }

            if (serverModules != null)
            {
                foreach (var raw in serverModules)
                {
                    if (string.IsNullOrWhiteSpace(raw)) continue;
                    string id = raw.Trim();
                    if (IsBaseOrOptionalClientModule(id)) continue;
                    if (!localSet.Contains(id) && !missing.Contains(id, StringComparer.OrdinalIgnoreCase))
                    {
                        missing.Add(id);
                    }
                }
            }

            return missing;
        }
    }
}
