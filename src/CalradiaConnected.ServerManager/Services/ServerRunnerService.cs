using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CoopServerManager.Models;
using Newtonsoft.Json.Linq;

namespace CoopServerManager.Services
{
    public class ServerRunnerService
    {
        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("psapi.dll")]
        private static extern bool EmptyWorkingSet(IntPtr hProcess);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetProcessWorkingSetSize(IntPtr hProcess, IntPtr dwMinimumWorkingSetSize, IntPtr dwMaximumWorkingSetSize);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string? lpName);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetInformationJobObject(IntPtr hJob, int JobObjectInformationClass, IntPtr lpJobObjectInfo, uint cbJobObjectInfoLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeleteFileW(string lpFileName);

        /// <summary>
        /// Strips Windows Mark-of-the-Web (Zone.Identifier alternate data stream) from all files
        /// under a directory so .NET Framework 4.7.2 (Bannerlord) never throws 0x80131515 ("Cannot load DLL").
        /// </summary>
        public static int UnblockDirectoryFiles(string? rootDir)
        {
            if (string.IsNullOrWhiteSpace(rootDir) || !Directory.Exists(rootDir)) return 0;
            int unblocked = 0;
            try
            {
                foreach (var file in Directory.EnumerateFiles(rootDir, "*", SearchOption.AllDirectories))
                {
                    if (DeleteFileW(file + ":Zone.Identifier"))
                    {
                        unblocked++;
                    }
                }
            }
            catch { }
            return unblocked;
        }

        public static int UnblockModuleDlls(string? bannerlordDir)
        {
            if (string.IsNullOrWhiteSpace(bannerlordDir)) return 0;
            string ccDir = Path.Combine(bannerlordDir, "Modules", "CalradiaConnected");
            return UnblockDirectoryFiles(ccDir);
        }

        private static bool IsFirewallRulePresent(string ruleName)
        {
            try
            {
                using var p = Process.Start(new ProcessStartInfo
                {
                    FileName = "netsh",
                    Arguments = $"advfirewall firewall show rule name=\"{ruleName}\"",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    CreateNoWindow = true
                });
                if (p == null) return false;
                string output = p.StandardOutput.ReadToEnd();
                p.WaitForExit(3000);
                return p.ExitCode == 0 && output.IndexOf(ruleName, StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Ensures Windows Defender Firewall allows inbound UDP (game) & TCP (FastDL) across ALL profiles
        /// (including Public profile, which Windows assigns to Radmin VPN adapters!).
        /// </summary>
        public void EnsureFirewallRulesForPorts(int gamePort, int fastDlPort)
        {
            try
            {
                string udpRule = $"CalradiaConnected-UDP-{gamePort}";
                string tcpRule = $"CalradiaConnected-TCP-{fastDlPort}";
                if (IsFirewallRulePresent(udpRule) && IsFirewallRulePresent(tcpRule))
                {
                    return;
                }

                string cmd = $"/c netsh advfirewall firewall add rule name=\"{udpRule}\" dir=in action=allow protocol=UDP localport={gamePort} profile=any >nul 2>&1" +
                             $" & netsh advfirewall firewall add rule name=\"{tcpRule}\" dir=in action=allow protocol=TCP localport={fastDlPort} profile=any >nul 2>&1";

                using var proc = Process.Start(new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = cmd,
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = ProcessWindowStyle.Hidden
                });
                proc?.WaitForExit(15000);

                if (IsFirewallRulePresent(udpRule))
                {
                    OnLog?.Invoke($"[Güvenlik Duvarı] Radmin VPN / LAN için UDP {gamePort} ve TCP {fastDlPort} port izinleri eklendi (Tüm Profiller).");
                }
            }
            catch
            {
                OnLog?.Invoke($"[Güvenlik Duvarı Uyarı] Port izinleri otomatik eklenemedi. Radmin/LAN bağlantısı için 'PORT_IZNI_VER_FIREWALL.bat' dosyasını yönetici olarak çalıştırın.");
            }
        }

        private const int JobObjectExtendedLimitInformation = 9;
        private const uint JOB_OBJECT_LIMIT_PROCESS_MEMORY = 0x00000100;
        private const uint JOB_OBJECT_LIMIT_BREAKAWAY_OK = 0x00000800;
        private const uint JOB_OBJECT_LIMIT_SILENT_BREAKAWAY_OK = 0x00001000;

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IO_COUNTERS
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
            public IO_COUNTERS IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }

        private const int SW_HIDE = 0;

        private Process? serverProcess;
        private IntPtr? jobHandle;
        private CancellationTokenSource? logCts;
        private Task? logTailTask;
        private CancellationTokenSource? ramCleanCts;

        public bool IsRunning => serverProcess != null && !serverProcess.HasExited;
        public int? ProcessId => IsRunning ? serverProcess?.Id : null;
        public Process? ServerProcess => serverProcess;

        public event Action<string>? OnLog;
        public event Action<bool>? OnStateChanged;

        public bool StartServer(string bannerlordDir, IEnumerable<string> moduleIds, string? saveName, ServerConfig config)
        {
            if (IsRunning)
            {
                OnLog?.Invoke("[Uyarı] Sunucu zaten çalışıyor.");
                return false;
            }

            // Pre-flight check: Steam client MUST be running for Bannerlord (Steamworks)
            if (!EnsureSteamIsRunning())
            {
                return false;
            }

            var exePath = Path.Combine(bannerlordDir, "bin", "Win64_Shipping_Client", "Bannerlord.exe");
            if (!File.Exists(exePath))
            {
                OnLog?.Invoke($"[Hata] Bannerlord.exe bulunamadı: {exePath}");
                return false;
            }

            var workingDir = Path.GetDirectoryName(exePath) ?? string.Empty;

            // Strip any Windows Mark-of-the-Web (Zone.Identifier) from CalradiaConnected DLLs before launching
            int unblockedCount = UnblockModuleDlls(bannerlordDir);
            if (unblockedCount > 0)
            {
                OnLog?.Invoke($"[Güvenlik] {unblockedCount} mod dosyasının Windows indirme engeli (Zone.Identifier) otomatik kaldırıldı.");
            }

            // Ensure Windows Firewall allows inbound UDP (game) & TCP (FastDL) on Radmin VPN (Public) & LAN profiles
            EnsureFirewallRulesForPorts(config.ServerPort, config.FastDlPort);

            // Ensure steam_appid.txt exists in both workingDir and bannerlordDir
            EnsureSteamAppId(bannerlordDir, workingDir);

            // Ensure proper module load order: Native -> SandBoxCore -> CustomBattle -> SandBox -> (StoryMode -> NavalDLC) -> CalradiaConnected -> Custom mods
            var finalModules = ModuleScannerService.BuildLaunchModuleList(bannerlordDir, moduleIds, config.EnableWarSails);
            var moduleString = "_MODULES_*" + string.Join("*", finalModules) + "*_MODULES_";

            var arguments = new List<string>
            {
                "/singleplayer",
                "/server",
                "/autoconnect",
                moduleString
            };

            string? effectiveSave = saveName;
            var saveSvc = new SaveGameService();
            string serverTitleSaveName = SaveGameService.SanitizeSaveFileName(config.ServerName);

            if (string.IsNullOrWhiteSpace(effectiveSave) ||
                effectiveSave.StartsWith("Yeni Oyun", StringComparison.OrdinalIgnoreCase) ||
                effectiveSave.Equals("Yeni_Oyun", StringComparison.OrdinalIgnoreCase) ||
                effectiveSave.Equals("NEW_GAME", StringComparison.OrdinalIgnoreCase) ||
                effectiveSave.Equals("New Game", StringComparison.OrdinalIgnoreCase) ||
                effectiveSave.Equals("Nowa gra", StringComparison.OrdinalIgnoreCase) ||
                effectiveSave.Equals("Neues Spiel", StringComparison.OrdinalIgnoreCase) ||
                effectiveSave.Equals("Новая игра", StringComparison.OrdinalIgnoreCase) ||
                effectiveSave.Equals("Nouvelle partie", StringComparison.OrdinalIgnoreCase) ||
                effectiveSave.Equals("Nuova partita", StringComparison.OrdinalIgnoreCase) ||
                effectiveSave.Equals("新游戏", StringComparison.OrdinalIgnoreCase) ||
                effectiveSave.Contains("Bulunamadı"))
            {
                effectiveSave = "NEW_GAME";
                ClearAppliedStarterRecords();

                // Clear previous saves and hero records so server generates a fresh world and FastDL doesn't serve stale data
                try
                {
                    var primaryFolder = saveSvc.GetPrimarySavesFolder();
                    foreach (var staleFile in new[] { $"{serverTitleSaveName}.sav", "Yeni_Oyun.sav", "CalradiaConnected_World.sav" })
                    {
                        var stalePath = Path.Combine(primaryFolder, staleFile);
                        if (File.Exists(stalePath))
                        {
                            File.Delete(stalePath);
                        }
                    }

                    Common.Users.UserDatabase.Instance.ResetAllHeroInfo();
                }
                catch { }

                OnLog?.Invoke($"[Sunucu] 'Yeni Oyun' seçildi. Sunucu başlığına göre '{serverTitleSaveName}.sav' adıyla yeni kayıt oluşturuluyor...");
            }
            else
            {
                serverTitleSaveName = Path.GetFileNameWithoutExtension(effectiveSave);
                OnLog?.Invoke($"[Sunucu] Seçilen kayıt dosyası: '{effectiveSave}'");
            }

            arguments.Add("/coopsave");
            arguments.Add(effectiveSave);
            arguments.Add("/newgamesave");
            arguments.Add(serverTitleSaveName);
            arguments.Add("/port");
            arguments.Add((config.ServerPort > 0 ? config.ServerPort : 4200).ToString());
            arguments.Add("/servername");
            arguments.Add(string.IsNullOrWhiteSpace(config.ServerName) ? "Calradia Connected" : config.ServerName.Trim());
            arguments.Add("/maxplayers");
            arguments.Add((config.MaxPlayers > 0 ? config.MaxPlayers : 16).ToString());

            if (!string.IsNullOrWhiteSpace(config.ServerPassword))
            {
                arguments.Add("/cooppassword");
                arguments.Add(config.ServerPassword.Trim());
            }

            if (!string.IsNullOrWhiteSpace(config.ServerVisibility))
            {
                arguments.Add("/coopvisibility");
                arguments.Add(config.ServerVisibility.Trim());
            }

            // Apply Hardware & Game Configurations to Bannerlord config files prior to start
            ApplyConfigurationFiles(config);

            var startInfo = new ProcessStartInfo(exePath)
            {
                WorkingDirectory = workingDir,
                UseShellExecute = false,
            };

            startInfo.EnvironmentVariables["SteamAppId"] = "261550";
            startInfo.EnvironmentVariables["SteamGameId"] = "261550";

            var docFolder = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            var preferredCoopDir = Path.Combine(docFolder, "Mount and Blade II Bannerlord", "CalradiaConnectedData");
            startInfo.EnvironmentVariables["COOP_DATA_DIR"] = preferredCoopDir;
            startInfo.EnvironmentVariables["CALRADIA_CONNECTED_DATA_DIR"] = preferredCoopDir;
            startInfo.EnvironmentVariables["COOP_USER_DB"] = Common.Users.UserDatabase.Instance.DbFilePath;

            foreach (var arg in arguments)
            {
                startInfo.ArgumentList.Add(arg);
            }

            try
            {
                OnLog?.Invoke("[Başlatıcı] Bannerlord Co-op arka plan motoru yapılandırılıyor...");
                OnLog?.Invoke($"[Yüklenen Modlar] {string.Join(", ", finalModules)}");

                serverProcess = Process.Start(startInfo);

                if (serverProcess != null)
                {
                    serverProcess.EnableRaisingEvents = true;
                    serverProcess.Exited += (s, e) =>
                    {
                        OnLog?.Invoke($"[Sunucu Durumu] Sunucu işlemi kapandı (PID: {serverProcess?.Id ?? 0}).");
                        StopLogTail();
                        StopRamCleaner();
                        CloseJobHandle();
                        serverProcess = null;
                        OnStateChanged?.Invoke(false);
                    };

                    // 1. Apply Process Priority
                    try
                    {
                        serverProcess.PriorityClass = config.ProcessPriority switch
                        {
                            "AboveNormal" => ProcessPriorityClass.AboveNormal,
                            "High" => ProcessPriorityClass.High,
                            "BelowNormal" => ProcessPriorityClass.BelowNormal,
                            _ => ProcessPriorityClass.Normal
                        };
                        OnLog?.Invoke($"[İşlemci Önceliği] Öncelik seviyesi: '{serverProcess.PriorityClass}' olarak ayarlandı.");
                    }
                    catch { }

                    // 2. Apply CPU Core Affinity
                    try
                    {
                        if (config.CpuCoresAllocated > 0 && config.CpuCoresAllocated <= Environment.ProcessorCount)
                        {
                            long mask = 0;
                            for (int i = 0; i < config.CpuCoresAllocated; i++)
                            {
                                mask |= (1L << i);
                            }
                            serverProcess.ProcessorAffinity = (IntPtr)mask;
                            OnLog?.Invoke($"[CPU Tahsisi] Sunucuya {config.CpuCoresAllocated} adet mantıksal çekirdek tahsis edildi (Mask: 0x{mask:X}).");
                        }
                        else
                        {
                            OnLog?.Invoke($"[CPU Tahsisi] Tüm işlemci çekirdekleri ({Environment.ProcessorCount} çekirdek) devrede.");
                        }
                    }
                    catch (Exception ex)
                    {
                        OnLog?.Invoke($"[CPU Tahsis Uyarısı] {ex.Message}");
                    }

                    // 3. Apply RAM Memory Limit via Windows WorkingSet & Job Object
                    try
                    {
                        bool hasWarSails = config.EnableWarSails ||
                            finalModules.Any(m => string.Equals(m, "NavalDLC", StringComparison.OrdinalIgnoreCase));

                        if (ShouldApplyHardRamCap(config.MaxRamLimitGb, hasWarSails))
                        {
                            long maxBytes = (long)config.MaxRamLimitGb * 1024L * 1024L * 1024L;
                            try
                            {
                                SetProcessWorkingSetSize(serverProcess.Handle, (IntPtr)(-1), (IntPtr)maxBytes);
                            }
                            catch { }

                            // Delay Job Object assignment slightly so Steamworks and engine hooks initialize cleanly
                            var proc = serverProcess;
                            Task.Run(async () =>
                            {
                                try
                                {
                                    await Task.Delay(10000).ConfigureAwait(false);
                                    if (IsRunning && proc != null && !proc.HasExited)
                                    {
                                        ApplyJobMemoryLimit(proc.Handle, maxBytes);
                                    }
                                }
                                catch { }
                            });

                            OnLog?.Invoke($"[RAM Limiti] Maksimum RAM sınırı {config.MaxRamLimitGb} GB ({maxBytes / (1024 * 1024)} MB) olarak kilitlendi.");
                        }
                        else if (config.MaxRamLimitGb > 0 && hasWarSails)
                        {
                            OnLog?.Invoke($"[RAM Limiti] War Sails (NavalDLC) dünya kaydı sırasında bellek yetersizliği (OOM) çökmesini önlemek için {config.MaxRamLimitGb} GB katı RAM sınırı atlandı (Sınırsız / Otomatik mod).");
                        }
                        else
                        {
                            OnLog?.Invoke("[RAM Limiti] Sınırsız / Sistem Otomatik modu devrede.");
                        }
                    }
                    catch (Exception ex)
                    {
                        OnLog?.Invoke($"[RAM Limit Uyarısı] {ex.Message}");
                    }

                    // 4. Start Background RAM Cleaner if enabled
                    if (config.AutoRamCleanEnabled)
                    {
                        StartRamCleaner();
                        OnLog?.Invoke("[Bellek Optimizasyonu] Otomatik periyodik RAM temizleyici (Working Set Trimmer) devrede.");
                    }

                    OnLog?.Invoke($"[Sunucu Başarılı] PID: {serverProcess.Id} ile arka plan sunucusu hazır.");
                    OnStateChanged?.Invoke(true);

                    // Start background log tailing of Coop_server.log
                    var logFilePath = Path.Combine(workingDir, "Coop_server.log");
                    StartLogTail(logFilePath);

                    return true;
                }

                return false;
            }
            catch (Exception ex)
            {
                OnLog?.Invoke($"[Sunucu Başlatılamadı] {ex.Message}");
                serverProcess = null;
                OnStateChanged?.Invoke(false);
                return false;
            }
        }

        private void ApplyJobMemoryLimit(IntPtr processHandle, long maxBytes)
        {
            CloseJobHandle();
            try
            {
                var hJob = CreateJobObject(IntPtr.Zero, null);
                if (hJob == IntPtr.Zero) return;

                var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
                {
                    BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
                    {
                        LimitFlags = JOB_OBJECT_LIMIT_PROCESS_MEMORY | JOB_OBJECT_LIMIT_BREAKAWAY_OK | JOB_OBJECT_LIMIT_SILENT_BREAKAWAY_OK
                    },
                    ProcessMemoryLimit = new UIntPtr((ulong)maxBytes)
                };

                int length = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
                IntPtr infoPtr = Marshal.AllocHGlobal(length);
                try
                {
                    Marshal.StructureToPtr(info, infoPtr, false);
                    if (SetInformationJobObject(hJob, JobObjectExtendedLimitInformation, infoPtr, (uint)length))
                    {
                        if (AssignProcessToJobObject(hJob, processHandle))
                        {
                            jobHandle = hJob;
                            return;
                        }
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(infoPtr);
                }

                CloseHandle(hJob);
            }
            catch
            {
            }
        }

        private void CloseJobHandle()
        {
            if (jobHandle.HasValue && jobHandle.Value != IntPtr.Zero)
            {
                try
                {
                    CloseHandle(jobHandle.Value);
                }
                catch { }
                finally
                {
                    jobHandle = null;
                }
            }
        }

        public static bool ShouldApplyHardRamCap(int maxRamLimitGb, bool hasWarSails)
        {
            if (maxRamLimitGb <= 0) return false;
            return !hasWarSails || maxRamLimitGb >= 14;
        }

        private void StartRamCleaner()
        {
            StopRamCleaner();
            ramCleanCts = new CancellationTokenSource();
            var token = ramCleanCts.Token;

            Task.Run(async () =>
            {
                // Allow initial world load and startup SaveAs to finish without trimming the working set.
                await Task.Delay(90000, token).ConfigureAwait(false);

                while (!token.IsCancellationRequested && IsRunning)
                {
                    if (token.IsCancellationRequested || !IsRunning || serverProcess == null) break;

                    try
                    {
                        EmptyWorkingSet(serverProcess.Handle);
                    }
                    catch { }

                    await Task.Delay(30000, token).ConfigureAwait(false);
                }
            }, token);
        }

        public void ApplyLiveProcessSettings(ServerConfig config)
        {
            if (config == null || !IsRunning || serverProcess == null) return;
            try
            {
                if (serverProcess.HasExited) return;

                serverProcess.PriorityClass = config.ProcessPriority switch
                {
                    "AboveNormal" => ProcessPriorityClass.AboveNormal,
                    "High" => ProcessPriorityClass.High,
                    "BelowNormal" => ProcessPriorityClass.BelowNormal,
                    _ => ProcessPriorityClass.Normal
                };

                if (config.CpuCoresAllocated > 0 && config.CpuCoresAllocated <= Environment.ProcessorCount)
                {
                    long mask = 0;
                    for (int i = 0; i < config.CpuCoresAllocated; i++)
                    {
                        mask |= (1L << i);
                    }
                    serverProcess.ProcessorAffinity = (IntPtr)mask;
                }
                else
                {
                    long allMask = Environment.ProcessorCount >= 63 ? long.MaxValue : ((1L << Environment.ProcessorCount) - 1);
                    serverProcess.ProcessorAffinity = (IntPtr)allMask;
                }

                if (config.AutoRamCleanEnabled)
                {
                    if (ramCleanCts == null) StartRamCleaner();
                }
                else
                {
                    StopRamCleaner();
                }

                OnLog?.Invoke($"[Donanım] Çalışan sunucu işlem ayarları güncellendi (Öncelik: {config.ProcessPriority}, Çekirdek: {(config.CpuCoresAllocated > 0 ? config.CpuCoresAllocated.ToString() : "Tümü")}, RAM Temizleyici: {(config.AutoRamCleanEnabled ? "Açık" : "Kapalı")}).");
            }
            catch (Exception ex)
            {
                OnLog?.Invoke($"[Donanım Uyarısı] Canlı işlem ayarları güncellenemedi: {ex.Message}");
            }
        }

        private void StopRamCleaner()
        {
            try
            {
                ramCleanCts?.Cancel();
            }
            catch { }
            finally
            {
                ramCleanCts = null;
            }
        }

        public void ApplyConfigurationFiles(ServerConfig config)
        {
            try
            {
                // One-time repair if an older mod version left disable_sound=1 / max_framerate<=30 / muted volumes in engine_config.txt
                RepairLeakedEngineConfigOnce();

                // NEVER overwrite Documents\Mount and Blade II Bannerlord\Configs\engine_config.txt or BannerlordConfig.txt!
                // Writing disable_sound=1 or server battle/difficulty settings into shared vanilla config files corrupts
                // players' normal singleplayer audio & graphics settings. All server rules and performance settings are
                // stored strictly in our isolated mod-config.json and applied in-memory per session.
                SyncModConfigToDisk(config);

                OnLog?.Invoke($"[Yapılandırma] Sunucu ayarları yalıtılmış mod-config.json dosyasına yazıldı (Savaş Boyutu: {config.BattleSize}, VRAM Seviyesi: {config.VramBudgetLevel}, FPS Sınırı: {config.ServerMaxFps}).");
                OnLog?.Invoke($"[Karakter & İlerleme] Başlangıç Seviyesi: {config.StartingLevel}, Odak: {config.StartingFocusPoints}, Nitelik: {config.StartingAttributePoints}, XP Çarpanı: {config.CharacterXpMultiplier}x, Yetenek XP: {config.SkillXpMultiplier}x, Dinar: {config.StartingGold:N0}.");
            }
            catch (Exception ex)
            {
                OnLog?.Invoke($"[Yapılandırma Hatası] Dosyalar güncellenirken hata: {ex.Message}");
            }
        }

        public static void RepairLeakedEngineConfigOnce()
        {
            try
            {
                var docFolder = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                var baseDir = Path.Combine(docFolder, "Mount and Blade II Bannerlord");
                var dataDir = Path.Combine(baseDir, "CalradiaConnectedData");
                var flagPath = Path.Combine(dataDir, "engine_config_healed_v1.flag");
                if (File.Exists(flagPath)) return;

                var engineConfigPath = Path.Combine(baseDir, "Configs", "engine_config.txt");
                bool modified = false;

                if (File.Exists(engineConfigPath))
                {
                    File.SetAttributes(engineConfigPath, FileAttributes.Normal);
                    var lines = File.ReadAllLines(engineConfigPath).ToList();
                    var map = new Dictionary<string, (int Index, string Value)>(StringComparer.OrdinalIgnoreCase);

                    for (int i = 0; i < lines.Count; i++)
                    {
                        var trimmed = lines[i].Trim();
                        if (string.IsNullOrWhiteSpace(trimmed) || trimmed.StartsWith("#") || trimmed.StartsWith("//")) continue;
                        int eq = trimmed.IndexOf('=');
                        if (eq <= 0) continue;
                        map[trimmed.Substring(0, eq).Trim()] = (i, trimmed.Substring(eq + 1).Trim());
                    }

                    bool hadDisabledSound = map.TryGetValue("disable_sound", out var ds) && ds.Value == "1";
                    if (hadDisabledSound)
                    {
                        lines[ds.Index] = "disable_sound = 0";
                        modified = true;
                    }

                    if (map.TryGetValue("max_framerate", out var mf) &&
                        int.TryParse(mf.Value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int fps) &&
                        fps >= 10 && fps <= 30)
                    {
                        lines[mf.Index] = "max_framerate = 360";
                        modified = true;
                    }

                    bool IsZero(string k) => map.TryGetValue(k, out var e) &&
                        float.TryParse(e.Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float v) &&
                        v <= 0.001f;

                    bool allAudioZeroed = IsZero("master_volume") && IsZero("sound_volume") && IsZero("music_volume") && IsZero("voice_over_volume");
                    if (allAudioZeroed)
                    {
                        foreach (var k in new[] { "master_volume", "sound_volume", "music_volume", "voice_over_volume", "voice_chat_volume" })
                        {
                            if (map.TryGetValue(k, out var e)) lines[e.Index] = $"{k} = 1.0000";
                        }
                        modified = true;
                    }
                    else if (hadDisabledSound && IsZero("voice_chat_volume") && map.TryGetValue("voice_chat_volume", out var vce))
                    {
                        lines[vce.Index] = "voice_chat_volume = 1.0000";
                        modified = true;
                    }

                    if (map.TryGetValue("texture_budget", out var tb) && tb.Value == "0" && (hadDisabledSound || allAudioZeroed || modified))
                    {
                        lines[tb.Index] = "texture_budget = 2";
                        modified = true;
                    }

                    if (modified)
                    {
                        File.WriteAllLines(engineConfigPath, lines);
                    }
                }

                Directory.CreateDirectory(dataDir);
                File.WriteAllText(flagPath, $"Healed={modified};Utc={DateTime.UtcNow:O}");
            }
            catch { }
        }

        private static int MapBattleSizeToIndex(int battleSize)
        {
            if (battleSize <= 200) return 0;
            if (battleSize <= 300) return 1;
            if (battleSize <= 400) return 2;
            if (battleSize <= 500) return 3;
            if (battleSize <= 600) return 4;
            if (battleSize <= 800) return 5;
            return 6; // 1000 asker
        }

        private static int MapCorpseCountToIndex(int corpseCount)
        {
            if (corpseCount <= 0) return 0;
            if (corpseCount <= 5) return 1;
            if (corpseCount <= 20) return 2;
            if (corpseCount <= 50) return 3;
            if (corpseCount <= 100) return 4;
            return 5; // 200 ceset
        }

        private static void UpdateConfigFileWithFormat(string filePath, Dictionary<string, string> dict, string separator, bool setReadOnly)
        {
            if (!File.Exists(filePath)) return;

            try
            {
                File.SetAttributes(filePath, FileAttributes.Normal);
                var lines = File.ReadAllLines(filePath).ToList();
                var remaining = new HashSet<string>(dict.Keys, StringComparer.OrdinalIgnoreCase);

                for (int i = 0; i < lines.Count; i++)
                {
                    var line = lines[i].Trim();
                    if (string.IsNullOrWhiteSpace(line) || line.StartsWith("#") || line.StartsWith("//")) continue;

                    var eqIdx = line.IndexOf('=');
                    if (eqIdx > 0)
                    {
                        var key = line.Substring(0, eqIdx).Trim();
                        if (dict.TryGetValue(key, out var val))
                        {
                            lines[i] = $"{key}{separator}{val}";
                            remaining.Remove(key);
                        }
                    }
                }

                foreach (var rem in remaining)
                {
                    lines.Add($"{rem}{separator}{dict[rem]}");
                }

                File.WriteAllLines(filePath, lines);

                if (setReadOnly)
                {
                    File.SetAttributes(filePath, FileAttributes.ReadOnly);
                }
            }
            catch { }
        }

        public static IEnumerable<string> GetAllPossibleCoopDataDirs()
        {
            var envConnected = Environment.GetEnvironmentVariable("CALRADIA_CONNECTED_DATA_DIR");
            if (!string.IsNullOrWhiteSpace(envConnected)) yield return envConnected;

            var envCoop = Environment.GetEnvironmentVariable("COOP_DATA_DIR");
            if (!string.IsNullOrWhiteSpace(envCoop)) yield return envCoop;

            var envUser = Environment.GetEnvironmentVariable("BANNERLORD_USER_DIR");
            if (!string.IsNullOrWhiteSpace(envUser))
            {
                yield return Path.Combine(envUser, "CalradiaConnectedData");
                yield return Path.Combine(envUser, "CoopData");
            }

            var myDocs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            if (!string.IsNullOrWhiteSpace(myDocs))
            {
                yield return Path.Combine(myDocs, "Mount and Blade II Bannerlord", "CalradiaConnectedData");
                yield return Path.Combine(myDocs, "Mount and Blade II Bannerlord", "CoopData");
            }

            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(userProfile))
            {
                yield return Path.Combine(userProfile, "Documents", "Mount and Blade II Bannerlord", "CalradiaConnectedData");
                yield return Path.Combine(userProfile, "OneDrive", "Belgeler", "Mount and Blade II Bannerlord", "CalradiaConnectedData");
                yield return Path.Combine(userProfile, "OneDrive", "Documents", "Mount and Blade II Bannerlord", "CalradiaConnectedData");
                yield return Path.Combine(userProfile, "Documents", "Mount and Blade II Bannerlord", "CoopData");
                yield return Path.Combine(userProfile, "OneDrive", "Belgeler", "Mount and Blade II Bannerlord", "CoopData");
                yield return Path.Combine(userProfile, "OneDrive", "Documents", "Mount and Blade II Bannerlord", "CoopData");
            }
        }

        public static void ClearAppliedStarterRecords()
        {
            foreach (var coopDir in GetAllPossibleCoopDataDirs().Distinct(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    var appliedPath = Path.Combine(coopDir, "starter_applied.json");
                    if (File.Exists(appliedPath))
                    {
                        File.Delete(appliedPath);
                    }
                }
                catch { }
            }
        }

        public static void SyncModConfigToDisk(ServerConfig config)
        {
            if (config == null) return;

            foreach (var coopDir in GetAllPossibleCoopDataDirs().Distinct(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    if (!Directory.Exists(coopDir)) Directory.CreateDirectory(coopDir);
                    var modConfigPath = Path.Combine(coopDir, "mod-config.json");
                    UpdateModConfigJson(modConfigPath, config);
                }
                catch { }
            }
        }

        private static void UpdateModConfigJson(string filePath, ServerConfig config)
        {
            try
            {
                JObject root;
                if (File.Exists(filePath))
                {
                    File.SetAttributes(filePath, FileAttributes.Normal);
                    var text = File.ReadAllText(filePath);
                    root = JObject.Parse(text);
                }
                else
                {
                    root = new JObject();
                }

                var starter = new JObject
                {
                    ["startingLevel"] = config.StartingLevel,
                    ["startingFocusPoints"] = config.StartingFocusPoints,
                    ["startingAttributePoints"] = config.StartingAttributePoints,
                    ["startingAllSkillsLevel"] = config.StartingAllSkillsLevel,
                    ["characterXpMultiplier"] = config.CharacterXpMultiplier,
                    ["skillXpMultiplier"] = config.SkillXpMultiplier,
                    ["startingGold"] = config.StartingGold,
                    ["startingRenown"] = config.StartingRenown,
                    ["startingInfluence"] = config.StartingInfluence,
                    ["startingEquipmentPreset"] = config.StartingEquipmentPreset,
                    ["startingTroopsPreset"] = config.StartingTroopsPreset,
                    ["startingFoodSupplies"] = config.StartingFoodSupplies
                };

                root["starterProgression"] = starter;

                root["serverPerformance"] = new JObject
                {
                    ["serverMaxFps"] = config.ServerMaxFps,
                    ["serverDisableSound"] = config.ServerDisableSound,
                    ["vramBudgetLevel"] = config.VramBudgetLevel,
                    ["minimizeServerWindow"] = config.MinimizeServerWindow
                };

                root["gameRules"] = new JObject
                {
                    ["battleSize"] = config.BattleSize,
                    ["damageDifficulty"] = config.DamageDifficulty,
                    ["combatAiDifficulty"] = config.CombatAiDifficulty,
                    ["heroDeathInBattle"] = config.HeroDeathInBattle,
                    ["autoSaveIntervalMinutes"] = config.AutoSaveIntervalMinutes,
                    ["numberOfCorpses"] = config.NumberOfCorpses,
                    ["pvpEnabled"] = config.PvpEnabled,
                    ["persistentWorldTime"] = config.PersistentWorldTime,
                    ["arenaContinuousPracticeRespawn"] = config.ArenaContinuousPracticeRespawn,
                    ["arenaPvpDuelsEnabled"] = config.ArenaPvpDuelsEnabled
                };

                root["lobbySettings"] = new JObject
                {
                    ["serverName"] = config.ServerName ?? "Calradia Connected",
                    ["serverPassword"] = config.ServerPassword ?? string.Empty,
                    ["serverVisibility"] = config.ServerVisibility ?? "Public",
                    ["masterServerUrl"] = config.MasterServerUrl ?? string.Empty,
                    ["maxPlayers"] = config.MaxPlayers,
                    ["serverTickRateHz"] = config.ServerTickRateHz,
                    ["disconnectTimeoutSec"] = config.DisconnectTimeoutSec,
                    ["networkPollIntervalMs"] = config.NetworkPollIntervalMs,
                    ["maxBandwidthMbps"] = config.MaxBandwidthMbps
                };

                var modOpts = root["modOptions"] as JObject ?? new JObject();
                modOpts["battleSize"] = config.BattleSize;
                root["modOptions"] = modOpts;

                var dir = Path.GetDirectoryName(filePath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                File.WriteAllText(filePath, root.ToString(Newtonsoft.Json.Formatting.Indented));
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[UpdateModConfigJson Error] {ex}");
            }
        }

        private void StartLogTail(string logFilePath)
        {
            StopLogTail();
            logCts = new CancellationTokenSource();
            var token = logCts.Token;

            logTailTask = Task.Run(async () =>
            {
                for (int i = 0; i < 20; i++)
                {
                    if (File.Exists(logFilePath) || token.IsCancellationRequested) break;
                    await Task.Delay(500, token);
                }

                if (!File.Exists(logFilePath) || token.IsCancellationRequested) return;

                try
                {
                    using var stream = new FileStream(logFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    using var reader = new StreamReader(stream, Encoding.UTF8);

                    try
                    {
                        stream.Seek(0, SeekOrigin.End);
                    }
                    catch { }

                    while (!token.IsCancellationRequested && IsRunning)
                    {
                        var line = await reader.ReadLineAsync();
                        if (line != null)
                        {
                            if (line.Contains("[ObjectManager] Failed to get id for object") ||
                                line.Contains("Common.FpsLogger") ||
                                line.Contains("[Tournament] Broadcasting native tournament state"))
                            {
                                continue;
                            }

                            OnLog?.Invoke($"[GameLog] {line}");
                        }
                        else
                        {
                            await Task.Delay(250, token);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    OnLog?.Invoke($"[Log İzleyici Bilgi] {ex.Message}");
                }
            }, token);
        }

        private void StopLogTail()
        {
            try
            {
                logCts?.Cancel();
            }
            catch { }
            finally
            {
                logCts = null;
            }
        }

        public static void EnsureSteamAppId(string bannerlordDir, string workingDir)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(workingDir) && Directory.Exists(workingDir))
                {
                    var p1 = Path.Combine(workingDir, "steam_appid.txt");
                    File.WriteAllText(p1, "261550");
                }
                if (!string.IsNullOrWhiteSpace(bannerlordDir) && Directory.Exists(bannerlordDir))
                {
                    var p2 = Path.Combine(bannerlordDir, "steam_appid.txt");
                    File.WriteAllText(p2, "261550");
                }
            }
            catch { }
        }

        private void CheckPrivilegeMismatch()
        {
            try
            {
                using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
                var principal = new System.Security.Principal.WindowsPrincipal(identity);
                if (principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator))
                {
                    OnLog?.Invoke("[Yetki Uyarısı] Sunucu Yöneticisi Yönetici (Admin) olarak çalışıyor. Eğer Steam normal kullanıcı olarak açıksa, Windows güvenlik duvarı (UIPI) nedeniyle 'Unable to initialize Steam API' hatası alabilirsiniz. Çözüm: Steam'i de Yönetici olarak başlatın veya Sunucu Yöneticisini normal (çift tıklayarak) başlatın.");
                }
            }
            catch { }
        }

        public bool EnsureSteamIsRunning()
        {
            var steamProcesses = Process.GetProcessesByName("steam");
            if (steamProcesses.Length > 0)
            {
                CheckPrivilegeMismatch();
                return true;
            }

            OnLog?.Invoke("[Steam Kontrolü] Steam istemcisi arka planda açık değil. Bannerlord bir Steam oyunu olduğu için Steam gereklidir.");

            // Try to find Steam path from Registry or default directory
            string? steamExe = null;
            try
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
                steamExe = key?.GetValue("SteamExe") as string;
                if (string.IsNullOrWhiteSpace(steamExe))
                {
                    var steamPath = key?.GetValue("SteamPath") as string;
                    if (!string.IsNullOrWhiteSpace(steamPath))
                    {
                        var candidate = Path.Combine(steamPath, "steam.exe");
                        if (File.Exists(candidate)) steamExe = candidate;
                    }
                }
            }
            catch { }

            if (string.IsNullOrWhiteSpace(steamExe) || !File.Exists(steamExe))
            {
                var defaultPath = @"C:\Program Files (x86)\Steam\steam.exe";
                if (File.Exists(defaultPath))
                {
                    steamExe = defaultPath;
                }
            }

            if (!string.IsNullOrWhiteSpace(steamExe) && File.Exists(steamExe))
            {
                OnLog?.Invoke($"[Steam Başlatılıyor] Steam otomatik olarak açılıyor ({steamExe})...");
                try
                {
                    Process.Start(new ProcessStartInfo(steamExe, "-silent") { UseShellExecute = true });

                    // Wait up to 12 seconds for Steam process to appear
                    for (int i = 0; i < 24; i++)
                    {
                        Thread.Sleep(500);
                        if (Process.GetProcessesByName("steam").Length > 0)
                        {
                            OnLog?.Invoke("[Steam Başarılı] Steam istemcisi başarıyla başlatıldı ve arka planda devrede.");
                            Thread.Sleep(2500); // Give Steam IPC time to listen
                            CheckPrivilegeMismatch();
                            return true;
                        }
                    }
                }
                catch (Exception ex)
                {
                    OnLog?.Invoke($"[Steam Başlatma Uyarısı] {ex.Message}");
                }
            }

            OnLog?.Invoke("[Kritik Steam Hatası] Steam uygulaması (Steam.exe) bilgisayarınızda açık değil!");
            OnLog?.Invoke("[Kritik Steam Hatası] Bannerlord Steam sürümü olduğu için Steam açık olmadan açılamaz ('Unable to initialize Steam API' hatası).");
            OnLog?.Invoke("[Kritik Steam Hatası] Lütfen masaüstünüzden Steam'i açıp hesabınıza giriş yapın, ardından 'Sunucuyu Başlat'a basınız.");
            return false;
        }

        public async Task StopServerAsync()
        {
            StopLogTail();
            StopRamCleaner();
            CloseJobHandle();

            if (!IsRunning || serverProcess == null)
                return;

            try
            {
                OnLog?.Invoke("[Durdurucu] Sunucu işlemi sonlandırılıyor...");

                serverProcess.Kill(entireProcessTree: true);
                await serverProcess.WaitForExitAsync();
            }
            catch (Exception ex)
            {
                OnLog?.Invoke($"[Durdurma Hatası] {ex.Message}");
                try { serverProcess?.Kill(entireProcessTree: true); } catch { }
            }
            finally
            {
                serverProcess = null;
                OnStateChanged?.Invoke(false);
            }
        }
    }
}

