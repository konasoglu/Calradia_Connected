using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using CoopServerManager.Models;
using Microsoft.Win32;

namespace CoopServerManager.Services
{
    public class ModuleScannerService
    {
        private static readonly HashSet<string> CoreRequiredModuleIds = new(StringComparer.OrdinalIgnoreCase)
        {
            "Native",
            "SandBoxCore",
            "CustomBattle",
            "SandBox",
            "CalradiaConnected"
        };

        private static readonly HashSet<string> IncompatibleModuleIds = new(StringComparer.OrdinalIgnoreCase)
        {
            "BirthAndDeath",
            "FastMode",
            "Multiplayer",
            "Coop" // Legacy mod explicitly excluded
        };

        private static readonly HashSet<string> OfficialOptionalModuleIds = new(StringComparer.OrdinalIgnoreCase)
        {
            "StoryMode",
            "NavalDLC"
        };

        // Foundation framework mods that Bannerlord requires to load BEFORE Native
        private static readonly string[] FoundationPreNativeOrder =
        {
            "Bannerlord.Harmony",
            "BetterExceptionWindow",
            "Bannerlord.ButterLib",
            "Bannerlord.UIExtenderEx",
            "Bannerlord.MBOptionScreen"
        };

        private static readonly string[] StandardOfficialLoadOrder =
        {
            "Bannerlord.Harmony",
            "BetterExceptionWindow",
            "Bannerlord.ButterLib",
            "Bannerlord.UIExtenderEx",
            "Bannerlord.MBOptionScreen",
            "Native",
            "SandBoxCore",
            "CustomBattle",
            "SandBox",
            "StoryMode",
            "NavalDLC",
            "CalradiaConnected"
        };

        public static bool IsWarSailsInstalled(string bannerlordDir)
        {
            if (string.IsNullOrWhiteSpace(bannerlordDir)) return false;
            return File.Exists(Path.Combine(bannerlordDir, "Modules", "NavalDLC", "SubModule.xml"))
                   && File.Exists(Path.Combine(bannerlordDir, "Modules", "StoryMode", "SubModule.xml"));
        }

        public static List<string> BuildLaunchModuleList(
            string bannerlordDir,
            IEnumerable<string>? requestedModules,
            bool enableWarSails = true)
        {
            var requested = (requestedModules ?? Enumerable.Empty<string>())
                .Where(m => !string.IsNullOrWhiteSpace(m) && !IncompatibleModuleIds.Contains(m))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            bool navalSelected = enableWarSails
                                 || requested.Contains("NavalDLC", StringComparer.OrdinalIgnoreCase);

            var finalModules = new List<string>();

            // 1. Foundation frameworks (Harmony, ButterLib, UIExtenderEx, MCM) MUST load before Native when selected
            foreach (var preMod in FoundationPreNativeOrder)
            {
                if (requested.Contains(preMod, StringComparer.OrdinalIgnoreCase) &&
                    (string.IsNullOrWhiteSpace(bannerlordDir) ||
                     File.Exists(Path.Combine(bannerlordDir, "Modules", preMod, "SubModule.xml"))))
                {
                    finalModules.Add(preMod);
                }
            }

            // 2. Official Core modules
            finalModules.Add("Native");
            finalModules.Add("SandBoxCore");
            finalModules.Add("CustomBattle");
            finalModules.Add("SandBox");

            if (navalSelected && IsWarSailsInstalled(bannerlordDir))
            {
                finalModules.Add("StoryMode");
                finalModules.Add("NavalDLC");
            }

            // 3. Gather remaining 3rd-party community modules & CalradiaConnected, sorted topologically by SubModule.xml dependencies
            var extraMods = new List<string>();
            foreach (var mod in requested)
            {
                if (string.Equals(mod, "StoryMode", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(mod, "NavalDLC", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(mod, "CalradiaConnected", StringComparison.OrdinalIgnoreCase) ||
                    finalModules.Contains(mod, StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }
                extraMods.Add(mod);
            }

            var sortedExtras = SortCommunityModulesByDependencies(bannerlordDir, extraMods, finalModules);
            foreach (var mod in sortedExtras)
            {
                if (!finalModules.Contains(mod, StringComparer.OrdinalIgnoreCase))
                {
                    finalModules.Add(mod);
                }
            }

            if (!finalModules.Contains("CalradiaConnected", StringComparer.OrdinalIgnoreCase))
            {
                finalModules.Add("CalradiaConnected");
            }

            return finalModules;
        }

        private static List<string> SortCommunityModulesByDependencies(
            string bannerlordDir,
            List<string> communityMods,
            List<string> alreadyLoaded)
        {
            if (communityMods.Count <= 1 || string.IsNullOrWhiteSpace(bannerlordDir))
            {
                return communityMods;
            }

            var depMap = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var modId in communityMods)
            {
                var deps = new List<string>();
                try
                {
                    string xmlPath = Path.Combine(bannerlordDir, "Modules", modId, "SubModule.xml");
                    if (File.Exists(xmlPath))
                    {
                        var doc = XDocument.Load(xmlPath);
                        deps = doc.Root?.Element("DependedModules")?
                            .Elements("DependedModule")
                            .Select(e => e.Attribute("Id")?.Value ?? string.Empty)
                            .Where(s => !string.IsNullOrEmpty(s))
                            .ToList() ?? new List<string>();
                    }
                }
                catch { }
                depMap[modId] = deps;
            }

            var ordered = new List<string>(communityMods.Count);
            var visited = new HashSet<string>(alreadyLoaded, StringComparer.OrdinalIgnoreCase);
            var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var candidates = new HashSet<string>(communityMods, StringComparer.OrdinalIgnoreCase);

            void Visit(string id)
            {
                if (visited.Contains(id) || visiting.Contains(id)) return;
                visiting.Add(id);
                if (depMap.TryGetValue(id, out var deps))
                {
                    foreach (var dep in deps)
                    {
                        if (candidates.Contains(dep))
                        {
                            Visit(dep);
                        }
                    }
                }
                visiting.Remove(id);
                visited.Add(id);
                ordered.Add(id);
            }

            foreach (var modId in communityMods)
            {
                Visit(modId);
            }

            return ordered;
        }

        public string DetectBannerlordDirectory()
        {
            var envDir = Environment.GetEnvironmentVariable("BANNERLORD_DIR", EnvironmentVariableTarget.Process)
                         ?? Environment.GetEnvironmentVariable("BANNERLORD_DIR", EnvironmentVariableTarget.User)
                         ?? Environment.GetEnvironmentVariable("BANNERLORD_DIR", EnvironmentVariableTarget.Machine);

            if (!string.IsNullOrWhiteSpace(envDir) && IsValidBannerlordDirectory(envDir))
            {
                return Path.GetFullPath(envDir);
            }

            var defaultSteamPath = @"C:\Program Files (x86)\Steam\steamapps\common\Mount & Blade II Bannerlord";
            if (IsValidBannerlordDirectory(defaultSteamPath))
            {
                return defaultSteamPath;
            }

            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Steam App 261550");
                if (key?.GetValue("InstallLocation") is string regPath && IsValidBannerlordDirectory(regPath))
                {
                    return regPath;
                }
            }
            catch
            {
            }

            return string.Empty;
        }

        public bool IsValidBannerlordDirectory(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
                return false;

            var exePath = Path.Combine(path, "bin", "Win64_Shipping_Client", "Bannerlord.exe");
            var modulesPath = Path.Combine(path, "Modules");
            return File.Exists(exePath) && Directory.Exists(modulesPath);
        }

        public List<ModuleInfoModel> ScanModules(string bannerlordDir)
        {
            var result = new List<ModuleInfoModel>();
            var modulesRoot = Path.Combine(bannerlordDir, "Modules");

            if (!Directory.Exists(modulesRoot))
                return result;

            foreach (var moduleDir in Directory.GetDirectories(modulesRoot))
            {
                var subModuleXml = Path.Combine(moduleDir, "SubModule.xml");
                if (!File.Exists(subModuleXml))
                    continue;

                try
                {
                    var doc = XDocument.Load(subModuleXml);
                    var root = doc.Root;
                    if (root == null) continue;

                    var id = root.Element("Id")?.Attribute("value")?.Value
                             ?? Path.GetFileName(moduleDir);

                    // Skip legacy Coop module completely
                    if (string.Equals(id, "Coop", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var name = root.Element("Name")?.Attribute("value")?.Value
                               ?? id;

                    var version = root.Element("Version")?.Attribute("value")?.Value
                                  ?? "1.0.0";

                    var deps = root.Element("DependedModules")?
                        .Elements("DependedModule")
                        .Select(e => e.Attribute("Id")?.Value ?? string.Empty)
                        .Where(s => !string.IsNullOrEmpty(s))
                        .ToList() ?? new List<string>();

                    bool isCore = CoreRequiredModuleIds.Contains(id);
                    bool isOfficialOptional = OfficialOptionalModuleIds.Contains(id);
                    bool isIncompatible = IncompatibleModuleIds.Contains(id);
                    bool isConnectedCore = string.Equals(id, "CalradiaConnected", StringComparison.OrdinalIgnoreCase);

                    var model = new ModuleInfoModel
                    {
                        Id = id,
                        Name = string.Equals(id, "NavalDLC", StringComparison.OrdinalIgnoreCase) ? "War Sails (NavalDLC)" : name,
                        Version = version,
                        DirectoryPath = moduleDir,
                        IsOfficial = isCore || isOfficialOptional || isIncompatible,
                        IsCoopCore = isConnectedCore,
                        IsCoreRequired = isCore,
                        IsIncompatible = isIncompatible,
                        Dependencies = deps,
                        IsSelected = isCore || isOfficialOptional // Core & supported official expansions (War Sails) selected by default
                    };

                    result.Add(model);
                }
                catch
                {
                }
            }

            return result
                .OrderBy(m => GetSortOrder(m.Id))
                .ThenBy(m => m.Name)
                .ToList();
        }

        private int GetSortOrder(string id)
        {
            for (int i = 0; i < StandardOfficialLoadOrder.Length; i++)
            {
                if (string.Equals(StandardOfficialLoadOrder[i], id, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
            return 1000;
        }
    }
}
