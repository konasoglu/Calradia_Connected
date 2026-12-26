#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Xml.Linq;
using CalradiaConnected.Common.Discovery;
using Newtonsoft.Json.Linq;

namespace CalradiaConnected.Mod.Services
{
    public sealed class ModManifestEntryInfo
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Version { get; set; } = string.Empty;
        public string Sha256 { get; set; } = string.Empty;
        public long FileSizeBytes { get; set; }
        public string DownloadUrl { get; set; } = string.Empty;
    }

    public sealed class ModProfileSyncAssessment
    {
        public string ServerName { get; set; } = string.Empty;
        public string ModVersion { get; set; } = string.Empty;
        public bool EnableWarSails { get; set; }
        public bool MissingWarSailsDlc { get; set; }
        public List<string> RequiredLoadOrder { get; set; } = new List<string>();
        public List<ModManifestEntryInfo> MissingDownloadableMods { get; set; } = new List<ModManifestEntryInfo>();
        public List<string> InstalledButDisabledMods { get; set; } = new List<string>();
        public List<string> MissingUnavailableMods { get; set; } = new List<string>();

        public bool IsFullyCompatible =>
            !MissingWarSailsDlc &&
            MissingDownloadableMods.Count == 0 &&
            InstalledButDisabledMods.Count == 0 &&
            MissingUnavailableMods.Count == 0;
    }

    /// <summary>
    /// In-game 1-click Mod Profile Verification, SHA-256 FastDL Mod Downloader,
    /// and safe Bannerlord LauncherData.xml load-order synchronizer.
    /// </summary>
    public static class InGameModProfileSyncService
    {
        public static string DetectBannerlordRootDir()
        {
            try
            {
                string asmDir = Path.GetDirectoryName(typeof(InGameModProfileSyncService).Assembly.Location) ?? string.Empty;
                // ...\Modules\CalradiaConnected\bin\Win64_Shipping_Client -> up 4 levels = Bannerlord root
                var dir = new DirectoryInfo(asmDir);
                for (int i = 0; i < 6 && dir != null; i++)
                {
                    if (Directory.Exists(Path.Combine(dir.FullName, "Modules")) &&
                        File.Exists(Path.Combine(dir.FullName, "bin", "Win64_Shipping_Client", "Bannerlord.exe")))
                    {
                        return dir.FullName;
                    }
                    dir = dir.Parent;
                }
            }
            catch { }
            return string.Empty;
        }

        public static string[] GetLoadedModuleIds()
        {
            try
            {
                var names = TaleWorlds.Engine.Utilities.GetModulesNames();
                if (names != null && names.Length > 0)
                {
                    return names.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()).ToArray();
                }
            }
            catch { }
            return Array.Empty<string>();
        }

        public static async Task<ModProfileSyncAssessment?> FetchAndAssessServerModsAsync(string host, int fastDlPort)
        {
            try
            {
                string url = $"http://{host}:{fastDlPort}/manifest";
                var req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = "GET";
                req.Timeout = 3000;
                req.ReadWriteTimeout = 3000;

                string json;
                using (var resp = (HttpWebResponse)await req.GetResponseAsync().ConfigureAwait(false))
                using (var sr = new StreamReader(resp.GetResponseStream()!, Encoding.UTF8))
                {
                    json = await sr.ReadToEndAsync().ConfigureAwait(false);
                }

                if (string.IsNullOrWhiteSpace(json)) return null;
                var root = JObject.Parse(json);

                var assessment = new ModProfileSyncAssessment
                {
                    ServerName = root["serverName"]?.ToString() ?? host,
                    ModVersion = root["modVersion"]?.ToString() ?? string.Empty,
                    EnableWarSails = root["enableWarSails"]?.Value<bool>() ?? false
                };

                if (root["requiredLoadOrder"] is JArray orderArr)
                {
                    foreach (var t in orderArr)
                    {
                        string id = t?.ToString()?.Trim() ?? string.Empty;
                        if (!string.IsNullOrEmpty(id)) assessment.RequiredLoadOrder.Add(id);
                    }
                }

                var manifestModsById = new Dictionary<string, ModManifestEntryInfo>(StringComparer.OrdinalIgnoreCase);
                if (root["modules"] is JArray modsArr)
                {
                    foreach (var m in modsArr.OfType<JObject>())
                    {
                        string id = m["id"]?.ToString()?.Trim() ?? string.Empty;
                        if (string.IsNullOrEmpty(id)) continue;
                        var info = new ModManifestEntryInfo
                        {
                            Id = id,
                            Name = m["name"]?.ToString() ?? id,
                            Version = m["version"]?.ToString() ?? "1.0.0",
                            Sha256 = m["sha256"]?.ToString() ?? string.Empty,
                            FileSizeBytes = m["fileSizeBytes"]?.Value<long>() ?? 0,
                            DownloadUrl = m["downloadUrl"]?.ToString() ?? $"http://{host}:{fastDlPort}/mods/{id}.zip"
                        };
                        // Rebase downloadUrl to the host IP the client actually reached (handles LAN/Radmin/Public NAT!)
                        info.DownloadUrl = $"http://{host}:{fastDlPort}/mods/{id}.zip";
                        manifestModsById[id] = info;
                    }
                }

                var loadedSet = new HashSet<string>(GetLoadedModuleIds(), StringComparer.OrdinalIgnoreCase);
                string rootDir = DetectBannerlordRootDir();
                string modulesRoot = !string.IsNullOrEmpty(rootDir) ? Path.Combine(rootDir, "Modules") : string.Empty;

                if (assessment.EnableWarSails && !loadedSet.Contains("NavalDLC"))
                {
                    bool installedOnDisk = !string.IsNullOrEmpty(modulesRoot) &&
                                           File.Exists(Path.Combine(modulesRoot, "NavalDLC", "SubModule.xml"));
                    if (installedOnDisk)
                    {
                        assessment.InstalledButDisabledMods.Add("NavalDLC");
                    }
                    else
                    {
                        assessment.MissingWarSailsDlc = true;
                    }
                }

                var requiredIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var id in assessment.RequiredLoadOrder) requiredIds.Add(id);
                foreach (var id in manifestModsById.Keys) requiredIds.Add(id);

                foreach (var id in requiredIds)
                {
                    if (MasterServerClient.IsBaseOrOptionalClientModule(id)) continue;
                    if (loadedSet.Contains(id)) continue;

                    bool installedOnDisk = !string.IsNullOrEmpty(modulesRoot) &&
                                           File.Exists(Path.Combine(modulesRoot, id, "SubModule.xml"));
                    if (installedOnDisk)
                    {
                        assessment.InstalledButDisabledMods.Add(id);
                    }
                    else if (manifestModsById.TryGetValue(id, out var dlEntry))
                    {
                        assessment.MissingDownloadableMods.Add(dlEntry);
                    }
                    else
                    {
                        assessment.MissingUnavailableMods.Add(id);
                    }
                }

                return assessment;
            }
            catch
            {
                return null;
            }
        }

        public static async Task<(bool Success, string Message)> SyncProfileAndApplyLoadOrderAsync(
            ModProfileSyncAssessment assessment,
            Action<string>? statusCallback = null)
        {
            string rootDir = DetectBannerlordRootDir();
            if (string.IsNullOrEmpty(rootDir))
            {
                return (false, "Bannerlord Modules klasörü otomatik bulunamadı.");
            }

            string modulesRoot = Path.Combine(rootDir, "Modules");
            Directory.CreateDirectory(modulesRoot);

            try
            {
                int idx = 0;
                int total = assessment.MissingDownloadableMods.Count;
                foreach (var mod in assessment.MissingDownloadableMods)
                {
                    idx++;
                    statusCallback?.Invoke($"İndiriliyor ({idx}/{total}): {mod.Name}...");
                    string tempZip = Path.Combine(Path.GetTempPath(), $"cc_mod_{mod.Id}_{Guid.NewGuid():N}.zip");
                    try
                    {
                        var req = (HttpWebRequest)WebRequest.Create(mod.DownloadUrl);
                        req.Method = "GET";
                        req.Timeout = 10000;
                        req.ReadWriteTimeout = 120000;

                        using (var resp = (HttpWebResponse)await req.GetResponseAsync().ConfigureAwait(false))
                        using (var src = resp.GetResponseStream()!)
                        using (var dst = new FileStream(tempZip, FileMode.Create, FileAccess.Write, FileShare.None, 81920))
                        {
                            await src.CopyToAsync(dst, 81920).ConfigureAwait(false);
                            await dst.FlushAsync().ConfigureAwait(false);
                        }

                        if (!string.IsNullOrWhiteSpace(mod.Sha256))
                        {
                            string actualHash = ComputeFileSha256(tempZip);
                            if (!string.Equals(actualHash, mod.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
                            {
                                return (false, $"'{mod.Name}' için SHA-256 doğrulaması başarısız! İndirme bozuk olabilir.");
                            }
                        }

                        statusCallback?.Invoke($"Kuruluyor ({idx}/{total}): {mod.Name}...");
                        ExtractZipOverwrite(tempZip, modulesRoot);
                    }
                    finally
                    {
                        try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { }
                    }
                }

                // Update LauncherData.xml cleanly with the server's exact load order (creating a one-time backup first!)
                if (assessment.RequiredLoadOrder.Count > 0)
                {
                    statusCallback?.Invoke("Bannerlord LauncherData.xml mod sırası eşitleniyor...");
                    TryApplyLauncherLoadOrder(assessment.RequiredLoadOrder);
                }

                return (true, "Sunucu mod profili ve yükleme sırası başarıyla eşitlendi! Yeni modların aktif olması için Bannerlord'u yeniden başlatın.");
            }
            catch (Exception ex)
            {
                return (false, $"Mod profili eşitleme hatası: {ex.Message}");
            }
        }

        public static bool TryApplyLauncherLoadOrder(IReadOnlyList<string> orderedModuleIds)
        {
            if (orderedModuleIds == null || orderedModuleIds.Count == 0) return false;

            try
            {
                string configsDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                    "Mount and Blade II Bannerlord",
                    "Configs");
                string xmlPath = Path.Combine(configsDir, "LauncherData.xml");
                if (!File.Exists(xmlPath)) return false;

                string backupPath = Path.Combine(configsDir, "LauncherData.pre-cc-sync.bak");
                if (!File.Exists(backupPath))
                {
                    try { File.Copy(xmlPath, backupPath, overwrite: false); } catch { }
                }

                var doc = XDocument.Load(xmlPath);
                var spData = doc.Root?.Element("SingleplayerData");
                var modDatas = spData?.Element("ModDatas");
                if (modDatas == null) return false;

                var requiredSet = new HashSet<string>(orderedModuleIds, StringComparer.OrdinalIgnoreCase);
                var existingById = new Dictionary<string, XElement>(StringComparer.OrdinalIgnoreCase);
                var untouchedTail = new List<XElement>();

                foreach (var elem in modDatas.Elements("UserModData").ToList())
                {
                    string id = elem.Element("Id")?.Value?.Trim() ?? string.Empty;
                    if (string.IsNullOrEmpty(id)) continue;
                    existingById[id] = elem;
                    if (!requiredSet.Contains(id))
                    {
                        // Keep optional client utilities enabled, disable conflicting non-server content mods
                        if (!MasterServerClient.IsBaseOrOptionalClientModule(id))
                        {
                            var sel = elem.Element("IsSelected");
                            if (sel != null) sel.Value = "false";
                        }
                        untouchedTail.Add(elem);
                    }
                }

                var newElements = new List<XElement>();
                foreach (var reqId in orderedModuleIds)
                {
                    if (existingById.TryGetValue(reqId, out var existing))
                    {
                        var sel = existing.Element("IsSelected");
                        if (sel != null) sel.Value = "true";
                        else existing.Add(new XElement("IsSelected", "true"));
                        newElements.Add(existing);
                    }
                    else
                    {
                        newElements.Add(new XElement("UserModData",
                            new XElement("Id", reqId),
                            new XElement("LastKnownVersion", "v1.0.0"),
                            new XElement("IsSelected", "true")));
                    }
                }

                foreach (var tail in untouchedTail)
                {
                    newElements.Add(tail);
                }

                modDatas.RemoveNodes();
                foreach (var el in newElements)
                {
                    modDatas.Add(el);
                }

                doc.Save(xmlPath);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static string ComputeFileSha256(string filePath)
        {
            using var sha = SHA256.Create();
            using var stream = File.OpenRead(filePath);
            byte[] hash = sha.ComputeHash(stream);
            var sb = new StringBuilder(hash.Length * 2);
            for (int i = 0; i < hash.Length; i++) sb.Append(hash[i].ToString("x2"));
            return sb.ToString();
        }

        private static void ExtractZipOverwrite(string zipPath, string destinationDir)
        {
            string fullDestRoot = Path.GetFullPath(destinationDir);
            // Dynamically load GAC System.IO.Compression.FileSystem v4.0.0.0 so CalradiaConnected.Mod.dll
            // never compiles a .NET Standard facade reference to System.IO.Compression v4.2.0.0.
            var zipFsAsm = Assembly.Load("System.IO.Compression.FileSystem, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089");
            var zipFileType = zipFsAsm.GetType("System.IO.Compression.ZipFile", throwOnError: true)!;
            var openReadMethod = zipFileType.GetMethod("OpenRead", new[] { typeof(string) })!;
            var zipExtType = zipFsAsm.GetType("System.IO.Compression.ZipFileExtensions", throwOnError: true)!;

            using var archive = (IDisposable)openReadMethod.Invoke(null, new object[] { zipPath })!;
            var entriesProp = archive.GetType().GetProperty("Entries")!;
            var entries = (System.Collections.IEnumerable)entriesProp.GetValue(archive)!;

            MethodInfo? extractToFileMethod = null;
            foreach (var entry in entries)
            {
                if (entry == null) continue;
                var entryType = entry.GetType();
                string fullName = entryType.GetProperty("FullName")?.GetValue(entry)?.ToString() ?? string.Empty;
                string name = entryType.GetProperty("Name")?.GetValue(entry)?.ToString() ?? string.Empty;

                string destPath = Path.GetFullPath(Path.Combine(fullDestRoot, fullName));
                if (!destPath.StartsWith(fullDestRoot, StringComparison.OrdinalIgnoreCase)) continue;

                if (string.IsNullOrEmpty(name))
                {
                    Directory.CreateDirectory(destPath);
                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
                extractToFileMethod ??= zipExtType.GetMethod("ExtractToFile", new[] { entryType, typeof(string), typeof(bool) })!;
                extractToFileMethod.Invoke(null, new object[] { entry, destPath, true });
            }
        }
    }
}
