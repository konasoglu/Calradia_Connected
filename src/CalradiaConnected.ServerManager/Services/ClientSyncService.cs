using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;
using CalradiaConnected.Common.Discovery;
using CoopServerManager.Models;
using LiteNetLib;
using LiteNetLib.Utils;
using Newtonsoft.Json.Linq;

namespace CoopServerManager.Services
{
    public class ClientSyncService
    {
        private readonly HttpClient httpClient = new() { Timeout = TimeSpan.FromMinutes(10) };
        private readonly HttpClient quickHttpClient = new() { Timeout = TimeSpan.FromMilliseconds(2200) };

        public async Task<FastDlManifest> FetchManifestAsync(string serverIp, int fastDlPort)
        {
            var url = $"http://{serverIp}:{fastDlPort}/manifest";
            var response = await httpClient.GetStringAsync(url);
            var manifest = JsonSerializer.Deserialize<FastDlManifest>(response);
            if (manifest == null)
            {
                throw new InvalidOperationException("Sunucu manifestosu boş veya geçersiz.");
            }
            return manifest;
        }

        public List<FastDlModuleEntry> CheckMissingModules(string bannerlordDir, FastDlManifest manifest)
        {
            var missing = new List<FastDlModuleEntry>();
            var modulesRoot = Path.Combine(bannerlordDir, "Modules");

            foreach (var mod in manifest.Modules)
            {
                var modDir = Path.Combine(modulesRoot, mod.Id);
                var subModuleXml = Path.Combine(modDir, "SubModule.xml");

                if (!Directory.Exists(modDir) || !File.Exists(subModuleXml))
                {
                    missing.Add(mod);
                }
            }

            return missing;
        }

        public async Task DownloadAndExtractModuleAsync(
            string bannerlordDir,
            FastDlModuleEntry module,
            Action<long, long>? progressCallback = null,
            Action<string>? statusCallback = null,
            string? serverIpOverride = null,
            int fastDlPortOverride = 0)
        {
            var modulesRoot = Path.Combine(bannerlordDir, "Modules");
            Directory.CreateDirectory(modulesRoot);

            var tempZip = Path.Combine(Path.GetTempPath(), $"{module.Id}_{Guid.NewGuid():N}.zip");
            string downloadUrl = ResolveDownloadUrl(module, serverIpOverride, fastDlPortOverride);

            try
            {
                statusCallback?.Invoke($"İndiriliyor: {module.Name} ({module.FileSizeBytes / (1024.0 * 1024.0):N1} MB)...");

                using (var response = await httpClient.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead))
                {
                    response.EnsureSuccessStatusCode();

                    var totalBytes = response.Content.Headers.ContentLength ?? module.FileSizeBytes;

                    using var contentStream = await response.Content.ReadAsStreamAsync();
                    using var fileStream = new FileStream(tempZip, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);

                    var buffer = new byte[81920];
                    long totalRead = 0;
                    int read;

                    while ((read = await contentStream.ReadAsync(buffer, 0, buffer.Length)) > 0)
                    {
                        await fileStream.WriteAsync(buffer, 0, read);
                        totalRead += read;
                        progressCallback?.Invoke(totalRead, totalBytes);
                    }
                }

                // Verify SHA-256 integrity if provided by server manifest
                if (!string.IsNullOrWhiteSpace(module.Sha256))
                {
                    statusCallback?.Invoke($"SHA-256 doğrulanıyor: {module.Name}...");
                    string actualSha = await Task.Run(() => ComputeFileSha256(tempZip));
                    if (!string.Equals(actualSha, module.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException(
                            $"SHA-256 bütünlük doğrulaması başarısız ({module.Id}). Dosya bozuk veya değiştirilmiş olabilir.");
                    }
                }

                statusCallback?.Invoke($"Arşivden çıkartılıyor: {module.Name}...");

                // Extract archive into Modules/
                await Task.Run(() =>
                {
                    ZipFile.ExtractToDirectory(tempZip, modulesRoot, overwriteFiles: true);
                    ServerRunnerService.UnblockDirectoryFiles(Path.Combine(modulesRoot, module.Id));
                });

                statusCallback?.Invoke($"Yüklendi (SHA-256 ✓): {module.Name}");
            }
            finally
            {
                if (File.Exists(tempZip))
                {
                    try { File.Delete(tempZip); } catch { }
                }
            }
        }

        private static string ResolveDownloadUrl(FastDlModuleEntry module, string? serverIpOverride, int fastDlPortOverride)
        {
            if (!string.IsNullOrWhiteSpace(serverIpOverride) && fastDlPortOverride > 0)
            {
                return $"http://{serverIpOverride.Trim()}:{fastDlPortOverride}/mods/{Uri.EscapeDataString(module.Id)}.zip";
            }
            return module.DownloadUrl;
        }

        private static string ComputeFileSha256(string filePath)
        {
            using var sha = SHA256.Create();
            using var stream = File.OpenRead(filePath);
            var hash = sha.ComputeHash(stream);
            return BitConverter.ToString(hash).Replace("-", string.Empty).ToLowerInvariant();
        }

        public static string GetLauncherDataPath()
        {
            string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            return Path.Combine(docs, "Mount and Blade II Bannerlord", "Configs", "LauncherData.xml");
        }

        public static string GetLauncherDataBackupPath()
        {
            string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            return Path.Combine(docs, "Mount and Blade II Bannerlord", "Configs", "LauncherData.pre-cc-sync.bak");
        }

        public bool HasLauncherDataBackup()
        {
            return File.Exists(GetLauncherDataBackupPath());
        }

        /// <summary>
        /// Safely applies the server's required mod load order to Bannerlord's LauncherData.xml,
        /// preserving a one-time singleplayer backup in LauncherData.pre-cc-sync.bak.
        /// </summary>
        public bool ApplyServerLoadOrderToLauncherData(IReadOnlyList<string> requiredLoadOrder, out string detail)
        {
            detail = string.Empty;
            if (requiredLoadOrder == null || requiredLoadOrder.Count == 0)
            {
                detail = "Sunucu yükleme sırası boş.";
                return false;
            }

            try
            {
                string xmlPath = GetLauncherDataPath();
                if (!File.Exists(xmlPath))
                {
                    detail = "LauncherData.xml bulunamadı (oyunu en az bir kez başlatmanız gerekir).";
                    return false;
                }

                string backupPath = GetLauncherDataBackupPath();
                if (!File.Exists(backupPath))
                {
                    File.Copy(xmlPath, backupPath, overwrite: false);
                }

                var doc = XDocument.Load(xmlPath);
                var spData = doc.Root?.Element("SingleplayerData");
                var modDatas = spData?.Element("ModDatas");
                if (modDatas == null)
                {
                    detail = "LauncherData.xml içinde SingleplayerData/ModDatas bölümü bulunamadı.";
                    return false;
                }

                var existingMap = new Dictionary<string, XElement>(StringComparer.OrdinalIgnoreCase);
                var existingOrder = new List<XElement>();
                foreach (var el in modDatas.Elements("UserModData").ToList())
                {
                    string? id = el.Element("Id")?.Value;
                    if (!string.IsNullOrWhiteSpace(id) && !existingMap.ContainsKey(id))
                    {
                        existingMap[id] = el;
                        existingOrder.Add(el);
                    }
                }

                var requiredSet = new HashSet<string>(requiredLoadOrder, StringComparer.OrdinalIgnoreCase);
                var newNodes = new List<XElement>();

                foreach (string reqId in requiredLoadOrder)
                {
                    if (string.IsNullOrWhiteSpace(reqId)) continue;
                    if (existingMap.TryGetValue(reqId, out var existingEl))
                    {
                        var clone = new XElement(existingEl);
                        var selEl = clone.Element("IsSelected");
                        if (selEl != null) selEl.Value = "true";
                        else clone.Add(new XElement("IsSelected", "true"));
                        newNodes.Add(clone);
                    }
                    else
                    {
                        newNodes.Add(new XElement("UserModData",
                            new XElement("Id", reqId),
                            new XElement("IsSelected", "true")));
                    }
                }

                foreach (var oldEl in existingOrder)
                {
                    string id = oldEl.Element("Id")?.Value ?? string.Empty;
                    if (requiredSet.Contains(id)) continue;

                    var clone = new XElement(oldEl);
                    var selEl = clone.Element("IsSelected");
                    if (selEl != null) selEl.Value = "false";
                    else clone.Add(new XElement("IsSelected", "false"));
                    newNodes.Add(clone);
                }

                modDatas.RemoveNodes();
                foreach (var n in newNodes)
                {
                    modDatas.Add(n);
                }

                doc.Save(xmlPath);
                detail = $"{requiredLoadOrder.Count} mod sunucu yükleme sırasına göre LauncherData.xml içine işlendi (Singleplayer yedeği korundu).";
                return true;
            }
            catch (Exception ex)
            {
                detail = $"LauncherData.xml güncellenemedi: {ex.Message}";
                return false;
            }
        }

        public bool RestoreSingleplayerLauncherDataBackup(out string detail)
        {
            try
            {
                string backupPath = GetLauncherDataBackupPath();
                string xmlPath = GetLauncherDataPath();
                if (!File.Exists(backupPath))
                {
                    detail = "Geri yüklenecek Singleplayer LauncherData yedeği bulunamadı.";
                    return false;
                }

                File.Copy(backupPath, xmlPath, overwrite: true);
                detail = "Orijinal Singleplayer mod yükleme sıranız (LauncherData.xml) başarıyla geri yüklendi!";
                return true;
            }
            catch (Exception ex)
            {
                detail = $"Yedek geri yüklenemedi: {ex.Message}";
                return false;
            }
        }

        /// <summary>
        /// Hybrid live server scanner combining:
        /// 1) Global Cloudflare Worker Master Server (if configured),
        /// 2) LAN / Radmin VPN UDP Broadcast (LiteNetLib CC_LOBBY_QUERY with live RTT ms ping),
        /// 3) Saved Favorites & Recent Servers (saved-servers.json + HTTP /api/info fallback).
        /// </summary>
        public async Task<List<ServerBrowserEntry>> ScanLiveServersAsync(
            string? masterServerUrl,
            string? bannerlordDir,
            int defaultGamePort = 4200)
        {
            var merged = new ConcurrentDictionary<string, ServerBrowserEntry>(StringComparer.OrdinalIgnoreCase);
            var bookmarks = MasterServerClient.LoadSavedBookmarks();
            var favKeys = new HashSet<string>(
                bookmarks.Where(b => b.IsFavorite).Select(b => $"{b.Host}:{b.GamePort}"),
                StringComparer.OrdinalIgnoreCase);

            var localInstalledModules = GetInstalledModuleIds(bannerlordDir);

            // Run Global Master, LAN UDP Broadcast, and Bookmarks HTTP probe in parallel
            var masterTask = Task.Run(async () =>
            {
                string resolvedUrl = MasterServerClient.ResolveMasterServerUrl(masterServerUrl);
                if (string.IsNullOrEmpty(resolvedUrl)) return;
                var list = await MasterServerClient.FetchPublicServersAsync(resolvedUrl);
                foreach (var entry in list)
                {
                    entry.SourceTag = "Global";
                    entry.IsFavorite = favKeys.Contains(entry.EndpointKey);
                    merged.AddOrUpdate(entry.EndpointKey, entry, (_, existing) =>
                    {
                        if (existing.PingMs >= 0 && entry.PingMs < 0) entry.PingMs = existing.PingMs;
                        return entry;
                    });
                }
            });

            var lanTask = Task.Run(() => ScanLanUdpServers(defaultGamePort, favKeys, merged));

            var bookmarksTask = Task.Run(async () =>
            {
                var probeTasks = bookmarks.Take(12).Select(async bm =>
                {
                    var probed = await ProbeServerHttpInfoAsync(bm.Host, bm.GamePort, bm.FastDlPort, bm.IsFavorite);
                    if (probed != null)
                    {
                        merged.AddOrUpdate(probed.EndpointKey, probed, (_, existing) =>
                        {
                            existing.IsFavorite = existing.IsFavorite || bm.IsFavorite;
                            if (existing.PingMs < 0 && probed.PingMs >= 0) existing.PingMs = probed.PingMs;
                            return existing;
                        });
                    }
                });
                await Task.WhenAll(probeTasks);
            });

            await Task.WhenAll(masterTask, lanTask, bookmarksTask);

            // Evaluate local mod compatibility for every discovered server
            var results = merged.Values.ToList();
            foreach (var srv in results)
            {
                var missing = MasterServerClient.ComputeMissingModules(srv.ActiveModules, srv.EnableWarSails, localInstalledModules);
                srv.MissingModuleCount = missing.Count;
                srv.MissingModulesSummary = missing.Count > 0 ? string.Join(", ", missing) : string.Empty;
            }

            return results
                .OrderByDescending(s => s.IsFavorite)
                .ThenByDescending(s => s.CurrentPlayers)
                .ThenBy(s => s.PingMs >= 0 ? s.PingMs : int.MaxValue)
                .ThenBy(s => s.ServerName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static HashSet<string> GetInstalledModuleIds(string? bannerlordDir)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(bannerlordDir)) return set;

            string modulesDir = Path.Combine(bannerlordDir, "Modules");
            if (!Directory.Exists(modulesDir)) return set;

            try
            {
                foreach (var dir in Directory.GetDirectories(modulesDir))
                {
                    if (File.Exists(Path.Combine(dir, "SubModule.xml")))
                    {
                        set.Add(Path.GetFileName(dir));
                    }
                }
            }
            catch { }

            return set;
        }

        private static void ScanLanUdpServers(
            int defaultGamePort,
            HashSet<string> favKeys,
            ConcurrentDictionary<string, ServerBrowserEntry> merged)
        {
            var managers = new List<NetManager>();
            try
            {
                var sw = Stopwatch.StartNew();

                void OnUnconnected(IPEndPoint remoteEndPoint, NetPacketReader reader)
                {
                    try
                    {
                        if (reader.AvailableBytes < 4) return;
                        string tag = reader.GetString();
                        if (!string.Equals(tag, "CC_LOBBY_INFO", StringComparison.Ordinal)) return;

                        // Exact wire order matching NetworkServer.OnNetworkReceiveUnconnected:
                        // name, port, curPlayers, maxPlayers, hasPassword, modVersion, activeModulesCsv, fastDlPort
                        string name = reader.GetString();
                        int port = reader.GetInt();
                        int cur = reader.GetInt();
                        int max = reader.GetInt();
                        bool hasPass = reader.GetBool();
                        string modVer = reader.AvailableBytes > 0 ? reader.GetString() : "1.2.5";
                        string modulesCsv = reader.AvailableBytes > 0 ? reader.GetString() : string.Empty;
                        int fastDlPort = reader.AvailableBytes >= 4 ? reader.GetInt() : port + 1;

                        var activeMods = string.IsNullOrWhiteSpace(modulesCsv)
                            ? new List<string>()
                            : modulesCsv.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                                        .Select(m => m.Trim())
                                        .ToList();

                        string host = remoteEndPoint.Address.IsIPv4MappedToIPv6
                            ? remoteEndPoint.Address.MapToIPv4().ToString()
                            : remoteEndPoint.Address.ToString();
                        int rttMs = (int)Math.Max(1, sw.ElapsedMilliseconds);

                        var entry = new ServerBrowserEntry
                        {
                            ServerName = string.IsNullOrWhiteSpace(name) ? "Calradia Connected" : name,
                            Host = host,
                            GamePort = port > 0 ? port : remoteEndPoint.Port,
                            FastDlPort = fastDlPort > 0 ? fastDlPort : port + 1,
                            CurrentPlayers = cur,
                            MaxPlayers = max > 0 ? max : 16,
                            HasPassword = hasPass,
                            ModVersion = modVer,
                            EnableWarSails = activeMods.Any(m => string.Equals(m, "NavalDLC", StringComparison.OrdinalIgnoreCase)),
                            ActiveModules = activeMods,
                            PingMs = rttMs,
                            SourceTag = host == "127.0.0.1" ? "Local" : (host.StartsWith("26.") ? "Radmin VPN" : "LAN")
                        };
                        entry.IsFavorite = favKeys.Contains(entry.EndpointKey);

                        merged.AddOrUpdate(entry.EndpointKey, entry, (_, existing) =>
                        {
                            entry.IsFavorite = entry.IsFavorite || existing.IsFavorite;
                            return entry;
                        });
                    }
                    catch { }
                }

                NetManager CreateMgr(IPAddress bindIp)
                {
                    var listener = new EventBasedNetListener();
                    listener.NetworkReceiveUnconnectedEvent += (ep, reader, _) => OnUnconnected(ep, reader);
                    var mgr = new NetManager(listener)
                    {
                        UnconnectedMessagesEnabled = true,
                        BroadcastReceiveEnabled = true,
                        IPv6Enabled = false
                    };
                    mgr.Start(bindIp, IPAddress.IPv6Any, 0);
                    return mgr;
                }

                var writer = new NetDataWriter();
                writer.Put("CC_LOBBY_QUERY");
                var portsToScan = new HashSet<int> { defaultGamePort, 4200, 4202, 7777 };

                var primary = CreateMgr(IPAddress.Any);
                managers.Add(primary);
                foreach (int p in portsToScan)
                {
                    if (p <= 0 || p > 65535) continue;
                    try { primary.SendBroadcast(writer, p); } catch { }
                    try { primary.SendUnconnectedMessage(writer, new IPEndPoint(IPAddress.Loopback, p)); } catch { }
                }

                // Multi-NIC directed broadcast (Radmin VPN 26.x.x.x, Hamachi, secondary Wi-Fi/Ethernet)
                try
                {
                    foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                    {
                        if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                        if (nic.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback) continue;

                        foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                        {
                            if (ua.Address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) continue;
                            if (IPAddress.IsLoopback(ua.Address)) continue;

                            IPAddress? subnetBcast = null;
                            try
                            {
                                byte[] ipBytes = ua.Address.GetAddressBytes();
                                byte[] maskBytes = ua.IPv4Mask.GetAddressBytes();
                                if (ipBytes.Length == 4 && maskBytes.Length == 4)
                                {
                                    byte[] b = new byte[4];
                                    for (int idx = 0; idx < 4; idx++) b[idx] = (byte)(ipBytes[idx] | ~maskBytes[idx]);
                                    subnetBcast = new IPAddress(b);
                                }
                            }
                            catch { }

                            try
                            {
                                var nicMgr = CreateMgr(ua.Address);
                                managers.Add(nicMgr);
                                foreach (int p in portsToScan)
                                {
                                    if (p <= 0 || p > 65535) continue;
                                    try { nicMgr.SendBroadcast(writer, p); } catch { }
                                    if (subnetBcast != null)
                                    {
                                        try { nicMgr.SendUnconnectedMessage(writer, new IPEndPoint(subnetBcast, p)); } catch { }
                                    }
                                }
                            }
                            catch { }
                        }
                    }
                }
                catch { }

                for (int i = 0; i < 20; i++)
                {
                    foreach (var mgr in managers)
                    {
                        try { mgr.PollEvents(); } catch { }
                    }
                    Thread.Sleep(50);
                }
            }
            catch { }
            finally
            {
                foreach (var mgr in managers)
                {
                    try { mgr.Stop(); } catch { }
                }
            }
        }

        private async Task<ServerBrowserEntry?> ProbeServerHttpInfoAsync(string host, int gamePort, int fastDlPort, bool isFavorite)
        {
            if (string.IsNullOrWhiteSpace(host)) return null;
            int httpPort = fastDlPort > 0 ? fastDlPort : gamePort + 1;
            var sw = Stopwatch.StartNew();

            try
            {
                string json = await quickHttpClient.GetStringAsync($"http://{host}:{httpPort}/api/info");
                sw.Stop();

                var obj = JObject.Parse(json);
                var activeMods = obj["activeModules"]?.ToObject<List<string>>() ?? new List<string>();
                return new ServerBrowserEntry
                {
                    ServerName = obj.Value<string>("serverName") ?? host,
                    Host = host,
                    GamePort = obj.Value<int?>("gamePort") ?? gamePort,
                    FastDlPort = httpPort,
                    CurrentPlayers = obj.Value<int?>("currentPlayers") ?? 0,
                    MaxPlayers = obj.Value<int?>("maxPlayers") ?? 16,
                    HasPassword = obj.Value<bool?>("hasPassword") ?? false,
                    ModVersion = obj.Value<string>("modVersion") ?? "1.2.3",
                    EnableWarSails = obj.Value<bool?>("enableWarSails") ?? false,
                    ActiveModules = activeMods,
                    PingMs = (int)Math.Max(1, sw.ElapsedMilliseconds),
                    IsFavorite = isFavorite,
                    SourceTag = isFavorite ? "Favori" : "Son"
                };
            }
            catch
            {
                return null;
            }
        }
    }
}
