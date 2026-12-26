using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using CalradiaConnected.Common.Discovery;
using CalradiaConnected.Common.Localization;
using CalradiaConnected.Engine;
using CalradiaConnected.Mod.Services;
using LiteNetLib;
using LiteNetLib.Utils;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using TaleWorlds.Core;
using TaleWorlds.Engine.GauntletUI;
using TaleWorlds.InputSystem;
using TaleWorlds.Library;
using TaleWorlds.ScreenSystem;

namespace CalradiaConnected.Mod.UI
{
    public class ClientCredentials
    {
        public string Host { get; set; } = "127.0.0.1";
        public int Port { get; set; } = 4200;
        public string Username { get; set; } = "Oyuncu";
        public string RawPassword { get; set; } = "";
        public string PasswordHash { get; set; } = "";
        public string ServerPassword { get; set; } = "";
        public bool RememberMe { get; set; } = true;
    }

    public class DiscoveredLobbyServer
    {
        public string ServerName { get; set; } = "Calradia Connected";
        public string Host { get; set; } = "127.0.0.1";
        public int Port { get; set; } = 4200;
        public int FastDlPort { get; set; } = 4201;
        public int CurrentPlayers { get; set; }
        public int MaxPlayers { get; set; } = 16;
        public bool HasPassword { get; set; }
        public int PingMs { get; set; } = -1;
        public string ModVersion { get; set; } = "1.2.3";
        public bool EnableWarSails { get; set; }
        public List<string> ActiveModules { get; set; } = new List<string>();
        public int MissingModuleCount { get; set; }
        public string MissingModulesSummary { get; set; } = string.Empty;
        public bool IsFavorite { get; set; }
        public string SourceTag { get; set; } = "LAN";

        public string ToDisplayLine()
        {
            string favStar = IsFavorite ? "★ " : "";
            string lockTag = HasPassword ? Loc.T("[ŞİFRELİ]", "[LOCKED]") : Loc.T("[AÇIK]", "[OPEN]");
            string pingStr = PingMs >= 0 ? $"{PingMs}ms" : "—";
            string modTag = MissingModuleCount > 0
                ? Loc.F("[⚠ {0} Mod]", "[⚠ {0} Mod(s)]", MissingModuleCount)
                : (EnableWarSails ? "[✓ War Sails]" : Loc.T("[✓ Uyumlu]", "[✓ Ready]"));
            return $"{favStar}{lockTag} {ServerName} | {CurrentPlayers}/{MaxPlayers} | {pingStr} | {modTag} ({SourceTag})";
        }
    }

    public class CalradiaConnectedLoginVM : ViewModel
    {
        private readonly Action<string, int, string, string, string, bool> _onConnect;
        private readonly Action _onCancel;

        private string _serverIp;
        private string _serverPort;
        private string _username;
        private string _password;
        private string _serverPassword;
        private bool _rememberMe;
        private string _statusText;

        private bool _isLobbyVisible;
        private bool _isCreditsVisible;
        private bool _isLanguageMenuOpen;
        private int _lobbyFilterMode = 0; // 0=All, 1=OpenOnly, 2=ModCompatible, 3=Favorites
        private int _lobbyPageIndex = 0;
        private const int LobbyPageSize = 5;
        private string _lobbyStatusText = Loc.T(
            "Genel, LAN, Steam ve Favori sunucular taranıyor...",
            "Scanning Global, LAN, Steam and Favorite servers...");
        private readonly List<DiscoveredLobbyServer> _discoveredServers = new List<DiscoveredLobbyServer>();
        private readonly List<DiscoveredLobbyServer> _filteredServers = new List<DiscoveredLobbyServer>();

        public CalradiaConnectedLoginVM(
            ClientCredentials creds,
            Action<string, int, string, string, string, bool> onConnect,
            Action onCancel)
        {
            _onConnect = onConnect;
            _onCancel = onCancel;

            _serverIp = string.IsNullOrWhiteSpace(creds.Host) ? "127.0.0.1" : creds.Host.Trim();
            _serverPort = (creds.Port > 0 ? creds.Port : 4200).ToString();
            _username = creds.RememberMe && !string.IsNullOrWhiteSpace(creds.Username)
                ? creds.Username
                : (Environment.UserName ?? Loc.T("Oyuncu", "Player"));
            _password = creds.RememberMe ? (creds.RawPassword ?? "") : "";
            _serverPassword = creds.RememberMe ? (creds.ServerPassword ?? "") : "";
            _rememberMe = creds.RememberMe;
            _statusText = Loc.T(
                "Hesap şifrenizi girin (ilk girişte hesabınız otomatik oluşturulur).",
                "Enter your account password (a new account is created on first login).");
        }

        [DataSourceProperty]
        public string TitleText => _isLobbyVisible
            ? Loc.T("GENEL SUNUCU TARAYICISI", "SERVER BROWSER (GLOBAL / LAN / STEAM)")
            : Loc.T("KALRADYA'YA KATIL", "JOIN CALRADIA");

        [DataSourceProperty]
        public string DirectTabButtonText => !_isLobbyVisible
            ? Loc.T("▶ Doğrudan Bağlan", "▶ Direct Connect")
            : Loc.T("Doğrudan Bağlan", "Direct Connect");

        [DataSourceProperty]
        public string LobbyTabButtonText => _isLobbyVisible
            ? Loc.T("▶ Sunucu Tarayıcısı", "▶ Server Browser")
            : Loc.T("Sunucu Tarayıcısı", "Server Browser");

        [DataSourceProperty]
        public bool IsMainPanelVisible => !_isCreditsVisible;

        [DataSourceProperty]
        public bool IsLoginFormVisible => !_isLobbyVisible && !_isCreditsVisible;

        [DataSourceProperty]
        public bool IsLobbyVisible => _isLobbyVisible && !_isCreditsVisible;

        [DataSourceProperty]
        public bool IsCreditsVisible
        {
            get => _isCreditsVisible;
            set
            {
                if (_isCreditsVisible != value)
                {
                    _isCreditsVisible = value;
                    OnPropertyChangedWithValue(_isCreditsVisible, nameof(IsCreditsVisible));
                    OnPropertyChangedWithValue(IsMainPanelVisible, nameof(IsMainPanelVisible));
                    OnPropertyChangedWithValue(IsLoginFormVisible, nameof(IsLoginFormVisible));
                    OnPropertyChangedWithValue(IsLobbyVisible, nameof(IsLobbyVisible));
                }
            }
        }

        [DataSourceProperty]
        public string ServerIpLabel => Loc.T("Sunucu IP Adresi:", "Server IP Address:");

        [DataSourceProperty]
        public string ServerPortLabel => Loc.T("Port:", "Port:");

        [DataSourceProperty]
        public string UsernameLabel => Loc.T("Kullanıcı Adı:", "Username:");

        [DataSourceProperty]
        public string PasswordLabel => Loc.T("Hesap Şifresi:", "Account Password:");

        [DataSourceProperty]
        public string ServerPasswordLabel => Loc.T("Sunucu Şifresi (Varsa):", "Server Password (Optional):");

        [DataSourceProperty]
        public string CancelButtonText => Loc.T("İptal", "Cancel");

        [DataSourceProperty]
        public string ConnectButtonText => Loc.T("Bağlan", "Connect");

        [DataSourceProperty]
        public string RefreshLobbyButtonText => Loc.T("Sunucuları Yeniden Ara", "Rescan Servers");

        [DataSourceProperty]
        public string BackToLoginButtonText => Loc.T("Giriş Ekranına Dön", "Back to Login");

        [DataSourceProperty]
        public string CloseCreditsButtonText => Loc.T("Kapat", "Close");

        [DataSourceProperty]
        public string LanguageButtonText => Loc.GetNativeLanguageName(Loc.CurrentLanguage);

        [DataSourceProperty]
        public bool IsLanguageMenuOpen
        {
            get => _isLanguageMenuOpen;
            set
            {
                if (_isLanguageMenuOpen != value)
                {
                    _isLanguageMenuOpen = value;
                    OnPropertyChangedWithValue(_isLanguageMenuOpen, nameof(IsLanguageMenuOpen));
                }
            }
        }

        [DataSourceProperty] public bool IsFlagTR => string.Equals(Loc.CurrentLanguage, "TR", StringComparison.OrdinalIgnoreCase);
        [DataSourceProperty] public bool IsFlagEN => string.Equals(Loc.CurrentLanguage, "EN", StringComparison.OrdinalIgnoreCase);
        [DataSourceProperty] public bool IsFlagPL => string.Equals(Loc.CurrentLanguage, "PL", StringComparison.OrdinalIgnoreCase);
        [DataSourceProperty] public bool IsFlagDE => string.Equals(Loc.CurrentLanguage, "DE", StringComparison.OrdinalIgnoreCase);
        [DataSourceProperty] public bool IsFlagRU => string.Equals(Loc.CurrentLanguage, "RU", StringComparison.OrdinalIgnoreCase);
        [DataSourceProperty] public bool IsFlagFR => string.Equals(Loc.CurrentLanguage, "FR", StringComparison.OrdinalIgnoreCase);
        [DataSourceProperty] public bool IsFlagIT => string.Equals(Loc.CurrentLanguage, "IT", StringComparison.OrdinalIgnoreCase);
        [DataSourceProperty] public bool IsFlagZH => string.Equals(Loc.CurrentLanguage, "ZH", StringComparison.OrdinalIgnoreCase);

        [DataSourceProperty]
        public string DeveloperFooterText => Loc.T("Geliştirici: konasoglu", "Developer: konasoglu");

        [DataSourceProperty]
        public string CreditsButtonText => Loc.T("Emeği Geçenler", "Credits");

        [DataSourceProperty]
        public string CreditsTitle => "Calradia Connected";

        [DataSourceProperty]
        public string CreditsDeveloperRole => Loc.T("Geliştirici", "Developer");

        [DataSourceProperty]
        public string CreditsDeveloperName => "konasoglu";

        [DataSourceProperty]
        public string GithubButtonText => "GitHub";

        [DataSourceProperty]
        public string ServerAddress
        {
            get => $"{_serverIp}:{_serverPort}";
            set
            {
                if (!string.IsNullOrWhiteSpace(value))
                {
                    var parts = value.Split(':');
                    ServerIp = parts[0].Trim();
                    if (parts.Length > 1) ServerPort = parts[1].Trim();
                }
            }
        }

        [DataSourceProperty]
        public string ServerIp
        {
            get => _serverIp;
            set
            {
                if (_serverIp != value)
                {
                    _serverIp = value ?? "";
                    OnPropertyChangedWithValue(_serverIp, nameof(ServerIp));
                    OnPropertyChangedWithValue(ServerAddress, nameof(ServerAddress));
                }
            }
        }

        [DataSourceProperty]
        public string ServerPort
        {
            get => _serverPort;
            set
            {
                if (_serverPort != value)
                {
                    _serverPort = value ?? "4200";
                    OnPropertyChangedWithValue(_serverPort, nameof(ServerPort));
                    OnPropertyChangedWithValue(ServerAddress, nameof(ServerAddress));
                }
            }
        }

        [DataSourceProperty]
        public string Username
        {
            get => _username;
            set
            {
                if (_username != value)
                {
                    _username = value ?? "";
                    OnPropertyChangedWithValue(_username, nameof(Username));
                }
            }
        }

        [DataSourceProperty]
        public string Password
        {
            get => _password;
            set
            {
                if (_password != value)
                {
                    _password = value ?? "";
                    OnPropertyChangedWithValue(_password, nameof(Password));
                }
            }
        }

        [DataSourceProperty]
        public string ServerPassword
        {
            get => _serverPassword;
            set
            {
                if (_serverPassword != value)
                {
                    _serverPassword = value ?? "";
                    OnPropertyChangedWithValue(_serverPassword, nameof(ServerPassword));
                }
            }
        }

        [DataSourceProperty]
        public bool RememberMe
        {
            get => _rememberMe;
            set
            {
                if (_rememberMe != value)
                {
                    _rememberMe = value;
                    OnPropertyChangedWithValue(_rememberMe, nameof(RememberMe));
                    OnPropertyChangedWithValue(RememberMeButtonText, nameof(RememberMeButtonText));
                }
            }
        }

        [DataSourceProperty]
        public string RememberMeButtonText => _rememberMe
            ? Loc.T("[X] Beni Hatırla", "[X] Remember Me")
            : Loc.T("[  ] Beni Hatırla", "[  ] Remember Me");

        [DataSourceProperty]
        public string FavoriteButtonText
        {
            get
            {
                bool isFav = IsCurrentEndpointFavorite();
                return isFav
                    ? Loc.T("★ Favorilerde", "★ Favorited")
                    : Loc.T("☆ Favori Ekle", "☆ Add Favorite");
            }
        }

        [DataSourceProperty]
        public string SyncModsButtonText => Loc.T("Modları Eşitle", "Sync Mods");

        [DataSourceProperty]
        public string LobbyFilterButtonText => _lobbyFilterMode switch
        {
            1 => Loc.T("Filtre: Şifresiz", "Filter: Open Only"),
            2 => Loc.T("Filtre: Mod Uyumlu", "Filter: Mod Ready"),
            3 => Loc.T("Filtre: Favoriler", "Filter: Favorites"),
            _ => Loc.T("Filtre: Tümü", "Filter: All Servers")
        };

        [DataSourceProperty]
        public bool HasMultipleLobbyPages => TotalLobbyPages > 1;

        [DataSourceProperty]
        public string LobbyPageText => Loc.F("Sayfa {0}/{1}", "Page {0}/{1}", _lobbyPageIndex + 1, Math.Max(1, TotalLobbyPages));

        private int TotalLobbyPages => Math.Max(1, (_filteredServers.Count + LobbyPageSize - 1) / LobbyPageSize);

        private bool IsCurrentEndpointFavorite()
        {
            string h = (_serverIp ?? "").Trim();
            int p = int.TryParse((_serverPort ?? "").Trim(), out int parsed) && parsed > 0 ? parsed : 4200;
            var list = MasterServerClient.LoadSavedBookmarks();
            return list.Any(b => b.IsFavorite && string.Equals(b.Host, h, StringComparison.OrdinalIgnoreCase) && b.GamePort == p);
        }

        public void ExecuteToggleLanguageMenu()
        {
            IsLanguageMenuOpen = !IsLanguageMenuOpen;
        }

        public void ExecuteSelectLangTR() => SelectLanguageAndRefresh("TR");
        public void ExecuteSelectLangEN() => SelectLanguageAndRefresh("EN");
        public void ExecuteSelectLangPL() => SelectLanguageAndRefresh("PL");
        public void ExecuteSelectLangDE() => SelectLanguageAndRefresh("DE");
        public void ExecuteSelectLangRU() => SelectLanguageAndRefresh("RU");
        public void ExecuteSelectLangFR() => SelectLanguageAndRefresh("FR");
        public void ExecuteSelectLangIT() => SelectLanguageAndRefresh("IT");
        public void ExecuteSelectLangZH() => SelectLanguageAndRefresh("ZH");

        private void SelectLanguageAndRefresh(string langCode)
        {
            Loc.SetLanguageManually(langCode);
            IsLanguageMenuOpen = false;
            RefreshLocalizedProperties();
        }

        public void ExecuteToggleLanguage()
        {
            Loc.ToggleLanguage();
            IsLanguageMenuOpen = false;
            RefreshLocalizedProperties();
        }

        private void RefreshLocalizedProperties()
        {
            _statusText = Loc.T(
                "Hesap şifrenizi girin (ilk girişte hesabınız otomatik oluşturulur).",
                "Enter your account password (a new account is created on first login).");
            OnPropertyChangedWithValue(TitleText, nameof(TitleText));
            OnPropertyChangedWithValue(DirectTabButtonText, nameof(DirectTabButtonText));
            OnPropertyChangedWithValue(LobbyTabButtonText, nameof(LobbyTabButtonText));
            OnPropertyChangedWithValue(ServerIpLabel, nameof(ServerIpLabel));
            OnPropertyChangedWithValue(ServerPortLabel, nameof(ServerPortLabel));
            OnPropertyChangedWithValue(UsernameLabel, nameof(UsernameLabel));
            OnPropertyChangedWithValue(PasswordLabel, nameof(PasswordLabel));
            OnPropertyChangedWithValue(ServerPasswordLabel, nameof(ServerPasswordLabel));
            OnPropertyChangedWithValue(RememberMeButtonText, nameof(RememberMeButtonText));
            OnPropertyChangedWithValue(CancelButtonText, nameof(CancelButtonText));
            OnPropertyChangedWithValue(ConnectButtonText, nameof(ConnectButtonText));
            OnPropertyChangedWithValue(RefreshLobbyButtonText, nameof(RefreshLobbyButtonText));
            OnPropertyChangedWithValue(BackToLoginButtonText, nameof(BackToLoginButtonText));
            OnPropertyChangedWithValue(CloseCreditsButtonText, nameof(CloseCreditsButtonText));
            OnPropertyChangedWithValue(LanguageButtonText, nameof(LanguageButtonText));
            OnPropertyChangedWithValue(IsFlagTR, nameof(IsFlagTR));
            OnPropertyChangedWithValue(IsFlagEN, nameof(IsFlagEN));
            OnPropertyChangedWithValue(IsFlagPL, nameof(IsFlagPL));
            OnPropertyChangedWithValue(IsFlagDE, nameof(IsFlagDE));
            OnPropertyChangedWithValue(IsFlagRU, nameof(IsFlagRU));
            OnPropertyChangedWithValue(IsFlagFR, nameof(IsFlagFR));
            OnPropertyChangedWithValue(IsFlagIT, nameof(IsFlagIT));
            OnPropertyChangedWithValue(IsFlagZH, nameof(IsFlagZH));
            OnPropertyChangedWithValue(DeveloperFooterText, nameof(DeveloperFooterText));
            OnPropertyChangedWithValue(CreditsButtonText, nameof(CreditsButtonText));
            OnPropertyChangedWithValue(CreditsDeveloperRole, nameof(CreditsDeveloperRole));
            OnPropertyChangedWithValue(StatusText, nameof(StatusText));
            RefreshLobbySlotsProperties();
        }

        [DataSourceProperty]
        public string StatusText
        {
            get => _statusText;
            set
            {
                if (_statusText != value)
                {
                    _statusText = value ?? "";
                    OnPropertyChangedWithValue(_statusText, nameof(StatusText));
                }
            }
        }

        [DataSourceProperty]
        public string LobbyStatusText
        {
            get => _lobbyStatusText;
            set
            {
                if (_lobbyStatusText != value)
                {
                    _lobbyStatusText = value ?? "";
                    OnPropertyChangedWithValue(_lobbyStatusText, nameof(LobbyStatusText));
                }
            }
        }

        private DiscoveredLobbyServer? GetVisibleServerAtSlot(int slot)
        {
            int idx = _lobbyPageIndex * LobbyPageSize + slot;
            return idx >= 0 && idx < _filteredServers.Count ? _filteredServers[idx] : null;
        }

        [DataSourceProperty] public bool HasLobbySlot0 => GetVisibleServerAtSlot(0) != null;
        [DataSourceProperty] public string LobbySlot0Text => GetVisibleServerAtSlot(0)?.ToDisplayLine() ?? "";

        [DataSourceProperty] public bool HasLobbySlot1 => GetVisibleServerAtSlot(1) != null;
        [DataSourceProperty] public string LobbySlot1Text => GetVisibleServerAtSlot(1)?.ToDisplayLine() ?? "";

        [DataSourceProperty] public bool HasLobbySlot2 => GetVisibleServerAtSlot(2) != null;
        [DataSourceProperty] public string LobbySlot2Text => GetVisibleServerAtSlot(2)?.ToDisplayLine() ?? "";

        [DataSourceProperty] public bool HasLobbySlot3 => GetVisibleServerAtSlot(3) != null;
        [DataSourceProperty] public string LobbySlot3Text => GetVisibleServerAtSlot(3)?.ToDisplayLine() ?? "";

        [DataSourceProperty] public bool HasLobbySlot4 => GetVisibleServerAtSlot(4) != null;
        [DataSourceProperty] public string LobbySlot4Text => GetVisibleServerAtSlot(4)?.ToDisplayLine() ?? "";

        private void RebuildFilteredServers()
        {
            _filteredServers.Clear();
            foreach (var srv in _discoveredServers)
            {
                if (_lobbyFilterMode == 1 && srv.HasPassword) continue;
                if (_lobbyFilterMode == 2 && srv.MissingModuleCount > 0) continue;
                if (_lobbyFilterMode == 3 && !srv.IsFavorite) continue;
                _filteredServers.Add(srv);
            }

            if (_lobbyPageIndex >= TotalLobbyPages) _lobbyPageIndex = Math.Max(0, TotalLobbyPages - 1);
            RefreshLobbySlotsProperties();
        }

        private void RefreshLobbySlotsProperties()
        {
            OnPropertyChangedWithValue(LobbyFilterButtonText, nameof(LobbyFilterButtonText));
            OnPropertyChangedWithValue(HasMultipleLobbyPages, nameof(HasMultipleLobbyPages));
            OnPropertyChangedWithValue(LobbyPageText, nameof(LobbyPageText));
            OnPropertyChangedWithValue(FavoriteButtonText, nameof(FavoriteButtonText));
            OnPropertyChangedWithValue(SyncModsButtonText, nameof(SyncModsButtonText));
            OnPropertyChangedWithValue(HasLobbySlot0, nameof(HasLobbySlot0));
            OnPropertyChangedWithValue(LobbySlot0Text, nameof(LobbySlot0Text));
            OnPropertyChangedWithValue(HasLobbySlot1, nameof(HasLobbySlot1));
            OnPropertyChangedWithValue(LobbySlot1Text, nameof(LobbySlot1Text));
            OnPropertyChangedWithValue(HasLobbySlot2, nameof(HasLobbySlot2));
            OnPropertyChangedWithValue(LobbySlot2Text, nameof(LobbySlot2Text));
            OnPropertyChangedWithValue(HasLobbySlot3, nameof(HasLobbySlot3));
            OnPropertyChangedWithValue(LobbySlot3Text, nameof(LobbySlot3Text));
            OnPropertyChangedWithValue(HasLobbySlot4, nameof(HasLobbySlot4));
            OnPropertyChangedWithValue(LobbySlot4Text, nameof(LobbySlot4Text));
        }

        public void ExecuteCycleLobbyFilter()
        {
            _lobbyFilterMode = (_lobbyFilterMode + 1) % 4;
            _lobbyPageIndex = 0;
            RebuildFilteredServers();
        }

        public void ExecuteLobbyPrevPage()
        {
            if (_lobbyPageIndex > 0)
            {
                _lobbyPageIndex--;
                RefreshLobbySlotsProperties();
            }
        }

        public void ExecuteLobbyNextPage()
        {
            if (_lobbyPageIndex + 1 < TotalLobbyPages)
            {
                _lobbyPageIndex++;
                RefreshLobbySlotsProperties();
            }
        }

        public void ExecuteToggleFavoriteCurrent()
        {
            string h = (_serverIp ?? "").Trim();
            int p = int.TryParse((_serverPort ?? "").Trim(), out int parsed) && parsed > 0 ? parsed : 4200;
            if (string.IsNullOrWhiteSpace(h)) return;

            bool isNowFav = MasterServerClient.ToggleFavorite(h, p, p + 1);
            OnPropertyChangedWithValue(FavoriteButtonText, nameof(FavoriteButtonText));
            StatusText = isNowFav
                ? Loc.F("★ {0}:{1} favori sunuculara eklendi!", "★ Added {0}:{1} to favorite servers!", h, p)
                : Loc.F("☆ {0}:{1} favorilerden çıkarıldı.", "☆ Removed {0}:{1} from favorites.", h, p);
        }

        public void ExecuteSyncModsForCurrent()
        {
            string h = (_serverIp ?? "").Trim();
            int p = int.TryParse((_serverPort ?? "").Trim(), out int parsed) && parsed > 0 ? parsed : 4200;
            if (string.IsNullOrWhiteSpace(h))
            {
                StatusText = Loc.T("Önce bir Sunucu IP adresi girin!", "Enter a Server IP address first!");
                return;
            }
            RunOneClickModProfileCheckAndPrompt(h, p + 1);
        }

        private void RunOneClickModProfileCheckAndPrompt(string host, int fastDlPort)
        {
            StatusText = Loc.F("⟳ {0}:{1} sunucusunun mod profili kontrol ediliyor...", "⟳ Checking mod profile on {0}:{1}...", host, fastDlPort);
            Task.Run(async () =>
            {
                var assessment = await InGameModProfileSyncService.FetchAndAssessServerModsAsync(host, fastDlPort);
                ModContext.Dispatcher.Enqueue(() =>
                {
                    if (assessment == null)
                    {
                        StatusText = Loc.F("Mod manifestine ulaşılamadı ({0}:{1}).", "Could not reach server mod manifest ({0}:{1}).", host, fastDlPort);
                        return;
                    }

                    if (assessment.IsFullyCompatible)
                    {
                        StatusText = Loc.F("✓ '{0}' sunucusuyla tüm modlarınız %100 uyumlu! Bağlanabilirsiniz.", "✓ All mods match '{0}' 100%! Ready to connect.", assessment.ServerName);
                        return;
                    }

                    var lines = new List<string>();
                    if (assessment.MissingWarSailsDlc)
                    {
                        lines.Add("• " + Loc.T("War Sails (NavalDLC) DLC eksik!", "War Sails (NavalDLC) DLC is not installed!"));
                    }
                    foreach (var m in assessment.MissingDownloadableMods)
                    {
                        lines.Add($"• [FastDL İndirilebilir] {m.Name} ({m.Id}) - {m.FileSizeBytes / (1024.0 * 1024.0):N1} MB");
                    }
                    foreach (var d in assessment.InstalledButDisabledMods)
                    {
                        lines.Add($"• [{Loc.T("Yüklü ama Kapalı", "Installed but Disabled")}] {d}");
                    }
                    foreach (var u in assessment.MissingUnavailableMods)
                    {
                        lines.Add($"• [{Loc.T("Eksik Mod", "Missing Mod")}] {u}");
                    }

                    string summary = string.Join("\n", lines);
                    bool canAutoSync = assessment.MissingDownloadableMods.Count > 0 || assessment.InstalledButDisabledMods.Count > 0;

                    if (canAutoSync)
                    {
                        InformationManager.ShowInquiry(new InquiryData(
                            titleText: Loc.T("Sunucu Mod Profili Eşitleme", "Server Mod Profile Sync"),
                            text: Loc.F("'{0}' sunucusuna bağlanmak için şu mod değişiklikleri gerekiyor:\n\n{1}\n\nTek tıkla eksik modları FastDL üzerinden indirip Bannerlord mod yükleme sırasını (LauncherData.xml) otomatik eşitleyelim mi?",
                                        "The following mod changes are required for '{0}':\n\n{1}\n\nDownload missing mods via FastDL and automatically sync your Bannerlord mod load order (LauncherData.xml)?",
                                        assessment.ServerName, summary),
                            isAffirmativeOptionShown: true,
                            isNegativeOptionShown: true,
                            affirmativeText: Loc.T("Tek Tıkla Eşitle", "1-Click Sync"),
                            negativeText: Loc.T("İptal", "Cancel"),
                            affirmativeAction: () =>
                            {
                                StatusText = Loc.T("⟳ Sunucu mod profili eşitleniyor...", "⟳ Syncing server mod profile...");
                                Task.Run(async () =>
                                {
                                    var res = await InGameModProfileSyncService.SyncProfileAndApplyLoadOrderAsync(
                                        assessment,
                                        msg => ModContext.Dispatcher.Enqueue(() => StatusText = msg));
                                    ModContext.Dispatcher.Enqueue(() =>
                                    {
                                        StatusText = res.Message;
                                        InformationManager.ShowInquiry(new InquiryData(
                                            titleText: res.Success ? Loc.T("Mod Profili Eşitlendi!", "Mod Profile Synced!") : Loc.T("Eşitleme Hatası", "Sync Error"),
                                            text: res.Message,
                                            isAffirmativeOptionShown: true,
                                            isNegativeOptionShown: false,
                                            affirmativeText: Loc.T("Tamam", "OK"),
                                            negativeText: null,
                                            affirmativeAction: null,
                                            negativeAction: null));
                                    });
                                });
                            },
                            negativeAction: null));
                    }
                    else
                    {
                        StatusText = Loc.F("⚠ Mod/DLC uyumsuzluğu tespit edildi: {0}", "⚠ Mod/DLC mismatch detected: {0}", summary.Replace("\n", " | "));
                    }
                });
            });
        }

        public void ExecuteToggleRememberMe()
        {
            RememberMe = !RememberMe;
        }

        public void ExecuteShowDirectConnect()
        {
            _isLobbyVisible = false;
            IsCreditsVisible = false;
            OnPropertyChangedWithValue(TitleText, nameof(TitleText));
            OnPropertyChangedWithValue(DirectTabButtonText, nameof(DirectTabButtonText));
            OnPropertyChangedWithValue(LobbyTabButtonText, nameof(LobbyTabButtonText));
            OnPropertyChangedWithValue(IsLoginFormVisible, nameof(IsLoginFormVisible));
            OnPropertyChangedWithValue(IsLobbyVisible, nameof(IsLobbyVisible));
        }

        public void ExecuteOpenLobby()
        {
            _isLobbyVisible = true;
            IsCreditsVisible = false;
            OnPropertyChangedWithValue(TitleText, nameof(TitleText));
            OnPropertyChangedWithValue(DirectTabButtonText, nameof(DirectTabButtonText));
            OnPropertyChangedWithValue(LobbyTabButtonText, nameof(LobbyTabButtonText));
            OnPropertyChangedWithValue(IsLoginFormVisible, nameof(IsLoginFormVisible));
            OnPropertyChangedWithValue(IsLobbyVisible, nameof(IsLobbyVisible));
            ExecuteRefreshLobby();
        }

        public void ExecuteRefreshLobby()
        {
            LobbyStatusText = Loc.T(
                "Genel Master Server, LAN/Radmin, Steam ve Favori sunucular taranıyor...",
                "Scanning Global Master Server, LAN/Radmin, Steam and Favorite servers...");
            _discoveredServers.Clear();
            _filteredServers.Clear();
            _lobbyPageIndex = 0;
            RefreshLobbySlotsProperties();

            string currentIp = (_serverIp ?? "127.0.0.1").Trim();
            int currentPort = int.TryParse((_serverPort ?? "4200").Trim(), out int p) && p > 0 ? p : 4200;

            Task.Run(async () =>
            {
                var found = await ScanNetworkAndSteamServersAsync(currentIp, currentPort);
                ModContext.Dispatcher.Enqueue(() =>
                {
                    _discoveredServers.Clear();
                    _discoveredServers.AddRange(found);
                    RebuildFilteredServers();

                    if (_discoveredServers.Count > 0)
                    {
                        LobbyStatusText = Loc.F(
                            "{0} aktif sunucu bulundu! Katılmak veya modlarını eşitlemek için tıklayın:",
                            "{0} active server(s) found! Click a server to select or sync mods:",
                            _discoveredServers.Count);
                    }
                    else
                    {
                        LobbyStatusText = Loc.T(
                            "Açık sunucu bulunamadı. Sunucunun açık olduğundan emin olup 'Yeniden Ara'ya basın.",
                            "No open servers found. Make sure a server is running and click 'Rescan Servers'.");
                    }
                });
            });
        }

        private void SelectLobbyServerAtIndex(int slotIndex)
        {
            var srv = GetVisibleServerAtSlot(slotIndex);
            if (srv == null) return;

            ServerIp = srv.Host;
            ServerPort = srv.Port.ToString();

            ExecuteShowDirectConnect();
            OnPropertyChangedWithValue(FavoriteButtonText, nameof(FavoriteButtonText));

            if (srv.MissingModuleCount > 0)
            {
                StatusText = Loc.F(
                    "[⚠ MOD FARKI] '{0}' için eksik/kapalı modlar: {1}. Tek tıkla eşitleme açılıyor...",
                    "[⚠ MOD MISMATCH] Missing/disabled mods for '{0}': {1}. Opening 1-click sync...",
                    srv.ServerName, srv.MissingModulesSummary);
                RunOneClickModProfileCheckAndPrompt(srv.Host, srv.FastDlPort > 0 ? srv.FastDlPort : srv.Port + 1);
                return;
            }

            if (srv.HasPassword)
            {
                StatusText = Loc.F(
                    "[ŞİFRELİ SUNUCU] '{0}' seçildi. Lütfen 'Sunucu Şifresi' ve 'Hesap Şifresi' alanlarını doldurun.",
                    "[LOCKED SERVER] '{0}' selected. Enter both Server Password and Account Password.",
                    srv.ServerName);
            }
            else
            {
                ServerPassword = "";
                StatusText = Loc.F(
                    "[AÇIK SUNUCU] '{0}' ({1}:{2}) seçildi. Hesap şifrenizle Bağlan'a basabilirsiniz.",
                    "[OPEN SERVER] '{0}' ({1}:{2}) selected. Enter your Account Password and click Connect.",
                    srv.ServerName, srv.Host, srv.Port);
            }
        }

        public void ExecuteSelectLobbySlot0() => SelectLobbyServerAtIndex(0);
        public void ExecuteSelectLobbySlot1() => SelectLobbyServerAtIndex(1);
        public void ExecuteSelectLobbySlot2() => SelectLobbyServerAtIndex(2);
        public void ExecuteSelectLobbySlot3() => SelectLobbyServerAtIndex(3);
        public void ExecuteSelectLobbySlot4() => SelectLobbyServerAtIndex(4);

        public void ExecuteConnect()
        {
            string host = (_serverIp ?? "").Trim();
            if (string.IsNullOrWhiteSpace(host))
            {
                StatusText = Loc.T("HATA: Sunucu IP adresi boş bırakılamaz!", "ERROR: Server IP address cannot be empty!");
                return;
            }

            if (host.Contains(":"))
            {
                var parts = host.Split(':');
                host = parts[0].Trim();
                if (parts.Length > 1)
                {
                    ServerIp = host;
                    ServerPort = parts[1].Trim();
                }
            }

            if (!int.TryParse((_serverPort ?? "").Trim(), out int port) || port <= 0 || port > 65535)
            {
                StatusText = Loc.T("HATA: Geçerli bir Port numarası girin (Örn: 4200)!", "ERROR: Enter a valid Port number (e.g. 4200)!");
                return;
            }

            string cleanUser = (_username ?? "").Trim();
            if (string.IsNullOrWhiteSpace(cleanUser) || cleanUser.Length < 2)
            {
                StatusText = Loc.T("HATA: Kullanıcı adı en az 2 karakter olmalıdır!", "ERROR: Username must be at least 2 characters!");
                return;
            }

            string rawPass = (_password ?? "").Trim();
            if (string.IsNullOrWhiteSpace(rawPass))
            {
                StatusText = Loc.T("HATA: Hesap şifresi boş bırakılamaz! Lütfen şifrenizi girin.", "ERROR: Account password cannot be empty!");
                return;
            }

            string rawServerPass = (_serverPassword ?? "").Trim();
            StatusText = Loc.F("{0}:{1} sunucusuna bağlanılıyor ve şifre kontrol ediliyor...", "Connecting to {0}:{1} and verifying credentials...", host, port);
            _onConnect?.Invoke(host, port, cleanUser, rawPass, rawServerPass, _rememberMe);
        }

        public void ExecuteCancel()
        {
            _onCancel?.Invoke();
        }

        public void ExecuteShowCredits()
        {
            IsCreditsVisible = true;
        }

        public void ExecuteCloseCredits()
        {
            IsCreditsVisible = false;
        }

        public void ExecuteOpenGithub()
        {
            const string githubUrl = "https://github.com/konasoglu/Calradia_Connected";
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = githubUrl,
                    UseShellExecute = true
                });
                StatusText = Loc.T(
                    "GitHub sayfası tarayıcıda açıldı: github.com/konasoglu/Calradia_Connected",
                    "Opened GitHub page in browser: github.com/konasoglu/Calradia_Connected");
            }
            catch
            {
                StatusText = "GitHub: https://github.com/konasoglu/Calradia_Connected";
            }
        }

        private static async Task<List<DiscoveredLobbyServer>> ScanNetworkAndSteamServersAsync(string targetIp, int targetPort)
        {
            var results = new Dictionary<string, DiscoveredLobbyServer>(StringComparer.OrdinalIgnoreCase);
            var localModules = InGameModProfileSyncService.GetLoadedModuleIds();
            var bookmarks = MasterServerClient.LoadSavedBookmarks();
            var favoriteKeys = new HashSet<string>(
                bookmarks.Where(b => b.IsFavorite).Select(b => $"{b.Host}:{b.GamePort}"),
                StringComparer.OrdinalIgnoreCase);

            // 0. Fetch Public Global Master Server List (if configured/reachable)
            try
            {
                var publicServers = await MasterServerClient.FetchPublicServersAsync(null);
                foreach (var pub in publicServers)
                {
                    string key = $"{pub.Host}:{pub.GamePort}";
                    var missing = MasterServerClient.ComputeMissingModules(pub.ActiveModules, pub.EnableWarSails, localModules);
                    results[key] = new DiscoveredLobbyServer
                    {
                        ServerName = pub.ServerName,
                        Host = pub.Host,
                        Port = pub.GamePort,
                        FastDlPort = pub.FastDlPort > 0 ? pub.FastDlPort : pub.GamePort + 1,
                        CurrentPlayers = pub.CurrentPlayers,
                        MaxPlayers = pub.MaxPlayers,
                        HasPassword = pub.HasPassword,
                        ModVersion = pub.ModVersion,
                        EnableWarSails = pub.EnableWarSails,
                        ActiveModules = pub.ActiveModules ?? new List<string>(),
                        MissingModuleCount = missing.Count,
                        MissingModulesSummary = string.Join(", ", missing),
                        IsFavorite = favoriteKeys.Contains(key),
                        SourceTag = "Global"
                    };
                }
            }
            catch { }

            // 1. Collect candidate endpoints (Localhost, Configured IP, Saved/Favorite Bookmarks, and Steam Friends Rich Presence)
            var candidateHosts = new List<(string host, int port, string source)>
            {
                ("127.0.0.1", targetPort, Loc.T("Yerel", "Local")),
                ("127.0.0.1", 4200, Loc.T("Yerel", "Local"))
            };

            if (!string.IsNullOrWhiteSpace(targetIp) && targetIp != "127.0.0.1" && !targetIp.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            {
                candidateHosts.Add((targetIp, targetPort, Loc.T("Kaydedilen IP", "Saved IP")));
            }

            foreach (var bm in bookmarks)
            {
                if (!string.IsNullOrWhiteSpace(bm.Host) && bm.GamePort > 0)
                {
                    candidateHosts.Add((bm.Host, bm.GamePort, bm.IsFavorite ? Loc.T("Favori", "Favorite") : Loc.T("Son Sunucu", "Recent")));
                }
            }

            // Probe Steam Friends playing Bannerlord (AppId 261550) via Steamworks.NET reflection if loaded
            try
            {
                foreach (var friendHost in ProbeSteamFriendServers())
                {
                    candidateHosts.Add((friendHost.host, friendHost.port, Loc.T("Steam Ağı", "Steam Network")));
                }
            }
            catch { }

            // 2. Real LiteNetLib Multi-NIC Broadcast & Unicast Discovery (LAN + Radmin VPN 26.x.x.x + Steam + Saved IPs)
            try
            {
                var sw = Stopwatch.StartNew();
                var udpManagers = new List<LiteNetLib.NetManager>();
                var resultsLock = new object();

                void HandleUnconnectedResponse(IPEndPoint remoteEndPoint, NetPacketReader reader)
                {
                    try
                    {
                        if (reader.AvailableBytes < 4) return;
                        string magic = reader.GetString();
                        if (magic != "CC_LOBBY_INFO") return;

                        string sName = reader.GetString();
                        int sPort = reader.GetInt();
                        int curP = reader.GetInt();
                        int maxP = reader.GetInt();
                        bool hasPass = reader.GetBool();
                        string modVer = reader.AvailableBytes > 0 ? reader.GetString() : "1.2.5";
                        string modsCsv = reader.AvailableBytes > 0 ? reader.GetString() : string.Empty;
                        int fdlPort = reader.AvailableBytes >= 4 ? reader.GetInt() : sPort + 1;

                        var modList = modsCsv.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                            .Select(m => m.Trim()).ToList();
                        bool hasWarSails = modList.Any(m => string.Equals(m, "NavalDLC", StringComparison.OrdinalIgnoreCase));
                        var missing = MasterServerClient.ComputeMissingModules(modList, hasWarSails, localModules);

                        string hostStr = remoteEndPoint.Address.IsIPv4MappedToIPv6
                            ? remoteEndPoint.Address.MapToIPv4().ToString()
                            : remoteEndPoint.Address.ToString();
                        int resolvedPort = sPort > 0 ? sPort : remoteEndPoint.Port;
                        string key = $"{hostStr}:{resolvedPort}";
                        int rttMs = (int)Math.Max(1, sw.ElapsedMilliseconds);

                        lock (resultsLock)
                        {
                            bool wasGlobal = results.TryGetValue(key, out var existing) && existing.SourceTag == "Global";
                            string inferredSource = wasGlobal
                                ? "Global"
                                : (hostStr == "127.0.0.1"
                                    ? Loc.T("Bu Bilgisayar", "This PC")
                                    : (hostStr.StartsWith("26.") ? "Radmin VPN" : Loc.T("LAN / Ağ", "LAN / Network")));

                            results[key] = new DiscoveredLobbyServer
                            {
                                ServerName = sName,
                                Host = hostStr,
                                Port = resolvedPort,
                                FastDlPort = fdlPort > 0 ? fdlPort : resolvedPort + 1,
                                CurrentPlayers = curP,
                                MaxPlayers = maxP > 0 ? maxP : 16,
                                HasPassword = hasPass,
                                PingMs = rttMs,
                                ModVersion = modVer,
                                EnableWarSails = hasWarSails,
                                ActiveModules = modList,
                                MissingModuleCount = missing.Count,
                                MissingModulesSummary = string.Join(", ", missing),
                                IsFavorite = favoriteKeys.Contains(key),
                                SourceTag = inferredSource
                            };
                        }
                    }
                    catch { }
                }

                LiteNetLib.NetManager CreateScannerManager(IPAddress bindIp)
                {
                    var listener = new LiteNetLib.EventBasedNetListener();
                    listener.NetworkReceiveUnconnectedEvent += (ep, reader, _) => HandleUnconnectedResponse(ep, reader);
                    var mgr = new LiteNetLib.NetManager(listener)
                    {
                        UnconnectedMessagesEnabled = true,
                        BroadcastReceiveEnabled = true,
                        IPv6Enabled = false
                    };
                    mgr.Start(bindIp, IPAddress.IPv6Any, 0);
                    return mgr;
                }

                var queryWriter = new NetDataWriter();
                queryWriter.Put("CC_LOBBY_QUERY");
                var broadcastPorts = new[] { targetPort, 4200, 4202, 7777 }.Where(p => p > 0 && p <= 65535).Distinct().ToList();

                // Primary scanner bound to 0.0.0.0 (handles Loopback, direct unicast to Steam/Saved/Global IPs & default broadcast)
                var primaryMgr = CreateScannerManager(IPAddress.Any);
                udpManagers.Add(primaryMgr);

                foreach (int p in broadcastPorts)
                {
                    try { primaryMgr.SendBroadcast(queryWriter, p); } catch { }
                    try { primaryMgr.SendUnconnectedMessage(queryWriter, new IPEndPoint(IPAddress.Loopback, p)); } catch { }
                }

                foreach (var (h, p, _) in candidateHosts)
                {
                    if (IPAddress.TryParse(h, out var ip))
                    {
                        try { primaryMgr.SendUnconnectedMessage(queryWriter, new IPEndPoint(ip, p)); } catch { }
                    }
                }

                foreach (var pub in results.Values.ToList())
                {
                    if (IPAddress.TryParse(pub.Host, out var ip))
                    {
                        try { primaryMgr.SendUnconnectedMessage(queryWriter, new IPEndPoint(ip, pub.Port)); } catch { }
                    }
                }

                // Per-adapter directed broadcast (CRITICAL for Radmin VPN 26.x.x.x / Hamachi / secondary Wi-Fi/Ethernet NICs!)
                foreach (var (localIp, subnetBroadcast) in GetActiveIpv4BroadcastTargets())
                {
                    try
                    {
                        var nicMgr = CreateScannerManager(localIp);
                        udpManagers.Add(nicMgr);
                        foreach (int p in broadcastPorts)
                        {
                            try { nicMgr.SendBroadcast(queryWriter, p); } catch { }
                            if (subnetBroadcast != null)
                            {
                                try { nicMgr.SendUnconnectedMessage(queryWriter, new IPEndPoint(subnetBroadcast, p)); } catch { }
                            }
                        }
                    }
                    catch { }
                }

                var waitStop = DateTime.UtcNow.AddMilliseconds(900);
                while (DateTime.UtcNow < waitStop)
                {
                    foreach (var mgr in udpManagers)
                    {
                        try { mgr.PollEvents(); } catch { }
                    }
                    await Task.Delay(30);
                }

                foreach (var mgr in udpManagers)
                {
                    try { mgr.Stop(); } catch { }
                }
            }
            catch { }

            // 3. HTTP FastDL / Lobby Info Probe (Port + 1, e.g., 4201) for remaining candidates & bookmarks
            foreach (var (host, port, sourceTag) in candidateHosts.Distinct())
            {
                string key = $"{host}:{port}";
                if (results.ContainsKey(key)) continue;

                int fastDlPort = port + 1;
                foreach (string path in new[] { $"http://{host}:{fastDlPort}/api/info", $"http://{host}:{fastDlPort}/" })
                {
                    try
                    {
                        var sw = Stopwatch.StartNew();
                        var req = WebRequest.CreateHttp(path);
                        req.Timeout = 1200;
                        req.Method = "GET";
                        using (var resp = (HttpWebResponse)await req.GetResponseAsync())
                        using (var sr = new StreamReader(resp.GetResponseStream()))
                        {
                            string json = await sr.ReadToEndAsync();
                            int pingMs = (int)Math.Max(1, sw.ElapsedMilliseconds);
                            var obj = JObject.Parse(json);
                            if (obj["status"] != null)
                            {
                                string sName = obj["serverName"]?.ToString() ?? "Calradia Connected Sunucusu";
                                int gPort = obj["gamePort"]?.Value<int>() ?? port;
                                int curP = obj["currentPlayers"]?.Value<int>() ?? 0;
                                int maxP = obj["maxPlayers"]?.Value<int>() ?? 16;
                                bool hasPass = obj["hasPassword"]?.Value<bool>() ?? false;
                                bool hasWarSails = obj["enableWarSails"]?.Value<bool>() ?? false;
                                var modList = obj["activeModules"] is JArray arr
                                    ? arr.Select(t => t?.ToString()?.Trim() ?? "").Where(s => !string.IsNullOrEmpty(s)).ToList()
                                    : new List<string>();
                                var missing = MasterServerClient.ComputeMissingModules(modList, hasWarSails, localModules);
                                string resolvedKey = $"{host}:{gPort}";

                                results[resolvedKey] = new DiscoveredLobbyServer
                                {
                                    ServerName = sName,
                                    Host = host,
                                    Port = gPort,
                                    FastDlPort = fastDlPort,
                                    CurrentPlayers = curP,
                                    MaxPlayers = maxP,
                                    HasPassword = hasPass,
                                    PingMs = pingMs,
                                    ModVersion = obj["modVersion"]?.ToString() ?? "1.2.3",
                                    EnableWarSails = hasWarSails,
                                    ActiveModules = modList,
                                    MissingModuleCount = missing.Count,
                                    MissingModulesSummary = string.Join(", ", missing),
                                    IsFavorite = favoriteKeys.Contains(resolvedKey),
                                    SourceTag = sourceTag
                                };
                                break;
                            }
                        }
                    }
                    catch { }
                }
            }

            // Sort: Favorites first, then active players descending, then lowest Ping
            return results.Values
                .OrderByDescending(s => s.IsFavorite)
                .ThenByDescending(s => s.CurrentPlayers)
                .ThenBy(s => s.PingMs < 0 ? 9999 : s.PingMs)
                .ToList();
        }

        private static List<(IPAddress localIp, IPAddress? subnetBroadcast)> GetActiveIpv4BroadcastTargets()
        {
            var targets = new List<(IPAddress, IPAddress?)>();
            try
            {
                foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                    if (nic.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback) continue;

                    foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        if (IPAddress.IsLoopback(ua.Address)) continue;

                        IPAddress? bcast = null;
                        try
                        {
                            if (ua.IPv4Mask != null)
                            {
                                byte[] ipBytes = ua.Address.GetAddressBytes();
                                byte[] maskBytes = ua.IPv4Mask.GetAddressBytes();
                                if (ipBytes.Length == 4 && maskBytes.Length == 4)
                                {
                                    byte[] bcastBytes = new byte[4];
                                    for (int i = 0; i < 4; i++)
                                    {
                                        bcastBytes[i] = (byte)(ipBytes[i] | ~maskBytes[i]);
                                    }
                                    bcast = new IPAddress(bcastBytes);
                                }
                            }
                        }
                        catch { }

                        targets.Add((ua.Address, bcast));
                    }
                }
            }
            catch { }
            return targets;
        }

        private static List<(string host, int port)> ProbeSteamFriendServers()
        {
            var list = new List<(string host, int port)>();
            try
            {
                var steamAsm = AppDomain.CurrentDomain.GetAssemblies()
                    .FirstOrDefault(a => a.GetName().Name.IndexOf("Steamworks", StringComparison.OrdinalIgnoreCase) >= 0);
                if (steamAsm == null) return list;

                var friendsType = steamAsm.GetType("Steamworks.SteamFriends");
                var friendFlagsType = steamAsm.GetType("Steamworks.EFriendFlags");
                if (friendsType == null || friendFlagsType == null) return list;

                var getCount = friendsType.GetMethod("GetFriendCount", BindingFlags.Public | BindingFlags.Static);
                var getByIndex = friendsType.GetMethod("GetFriendByIndex", BindingFlags.Public | BindingFlags.Static);
                var getRichPresence = friendsType.GetMethod("GetFriendRichPresence", BindingFlags.Public | BindingFlags.Static);
                var requestRichPresence = friendsType.GetMethod("RequestFriendRichPresence", BindingFlags.Public | BindingFlags.Static);
                if (getCount == null || getByIndex == null || getRichPresence == null) return list;

                // CRITICAL: Steamworks.NET expects boxed Steamworks.EFriendFlags enum (4 = k_EFriendFlagImmediate), NOT raw int!
                object immediateFlag = Enum.ToObject(friendFlagsType, 4);
                int count = (int)getCount.Invoke(null, new object[] { immediateFlag })!;
                var friendIds = new List<object>(count);
                for (int i = 0; i < count; i++)
                {
                    object friendId = getByIndex.Invoke(null, new object[] { i, immediateFlag })!;
                    friendIds.Add(friendId);
                    try { requestRichPresence?.Invoke(null, new object[] { friendId }); } catch { }
                }

                // Brief wait so Steam client updates Rich Presence cache for friends playing Bannerlord
                if (friendIds.Count > 0)
                {
                    System.Threading.Thread.Sleep(150);
                }

                foreach (var friendId in friendIds)
                {
                    string? ccEndpoint = getRichPresence.Invoke(null, new object[] { friendId, "cc_server" }) as string;
                    if (string.IsNullOrWhiteSpace(ccEndpoint))
                    {
                        ccEndpoint = getRichPresence.Invoke(null, new object[] { friendId, "connect" }) as string;
                    }

                    if (!string.IsNullOrWhiteSpace(ccEndpoint))
                    {
                        foreach (string rawPart in ccEndpoint!.Split(new[] { '|', ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
                        {
                            string clean = rawPart.Replace("+connect", "").Trim();
                            var parts = clean.Split(':');
                            string h = parts[0].Trim();
                            int p = parts.Length > 1 && int.TryParse(parts[1].Trim(), out int parsed) ? parsed : 4200;
                            if (!string.IsNullOrEmpty(h) && h != "127.0.0.1" && !h.Equals("localhost", StringComparison.OrdinalIgnoreCase))
                            {
                                list.Add((h, p));
                            }
                        }
                    }
                }
            }
            catch { }

            return list;
        }
    }

    public class ClientLoginManager
    {
        private static ClientLoginManager? _instance;
        public static ClientLoginManager Instance => _instance ??= new ClientLoginManager();

        private readonly string _credentialsPath;
        private ClientCredentials _credentials;

        private ScreenBase? _parentScreen;
        private GauntletLayer? _gauntletLayer;
        private GauntletMovieIdentifier? _movie;
        private CalradiaConnectedLoginVM? _dataSource;

        public string CurrentUsername => _credentials?.Username ?? Environment.UserName ?? "Oyuncu";
        public bool IsOverlayOpen => _gauntletLayer != null && _dataSource != null;

        public ClientLoginManager()
        {
            string folder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "Mount and Blade II Bannerlord",
                "Configs");

            if (!Directory.Exists(folder))
            {
                try { Directory.CreateDirectory(folder); } catch { }
            }

            _credentialsPath = Path.Combine(folder, "calradiaconnected_auth.json");
            _credentials = LoadCredentials();
        }

        private ClientCredentials LoadCredentials()
        {
            try
            {
                if (File.Exists(_credentialsPath))
                {
                    string json = File.ReadAllText(_credentialsPath);
                    var creds = JsonConvert.DeserializeObject<ClientCredentials>(json);
                    if (creds != null) return creds;
                }
            }
            catch { }

            return new ClientCredentials
            {
                Username = Environment.UserName ?? "Oyuncu",
                RememberMe = true
            };
        }

        public void SaveCredentials(string host, int port, string username, string rawPassword, string passwordHash, string serverPassword, bool rememberMe)
        {
            try
            {
                _credentials.Host = host;
                _credentials.Port = port;
                _credentials.Username = username;
                _credentials.RememberMe = rememberMe;
                _credentials.RawPassword = rememberMe ? rawPassword : "";
                _credentials.PasswordHash = rememberMe ? passwordHash : "";
                _credentials.ServerPassword = rememberMe ? serverPassword : "";

                string json = JsonConvert.SerializeObject(_credentials, Formatting.Indented);
                File.WriteAllText(_credentialsPath, json);
            }
            catch { }
        }

        public static string ComputeSha256(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            using (var sha = SHA256.Create())
            {
                byte[] bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(raw));
                var sb = new StringBuilder();
                foreach (byte b in bytes)
                {
                    sb.Append(b.ToString("x2"));
                }
                return sb.ToString();
            }
        }

        public void SetStatus(string statusMessage)
        {
            if (_dataSource != null)
            {
                _dataSource.StatusText = statusMessage;
            }
        }

        public void PromptLogin(Action<string, int, string, string, string> onCredentialsReady)
        {
            CalradiaConnectedSubModule.SyncLanguageFromBannerlord();
            _credentials = LoadCredentials();
            CloseOverlay();

            var topScreen = ScreenManager.TopScreen;
            if (topScreen == null)
            {
                return;
            }

            try
            {
                _parentScreen = topScreen;
                _dataSource = new CalradiaConnectedLoginVM(
                    _credentials,
                    onConnect: (host, port, username, rawPass, serverPass, rememberMe) =>
                    {
                        string passHash = ComputeSha256(rawPass);
                        SaveCredentials(host, port, username, rawPass, passHash, serverPass, rememberMe);
                        _credentials.Username = username;

                        // Do NOT close overlay yet: keep open while connecting so password validation result is displayed!
                        onCredentialsReady?.Invoke(host, port, username, rawPass, serverPass);
                    },
                    onCancel: () =>
                    {
                        CloseOverlay();
                    });

                try { UIResourceManager.LoadSpriteCategory("ui_group1"); } catch { }

                _gauntletLayer = new GauntletLayer("CalradiaConnectedLogin", 4500, false);
                _movie = _gauntletLayer.LoadMovie("CalradiaConnectedLogin", _dataSource);
                _gauntletLayer.IsFocusLayer = true;
                _gauntletLayer.InputRestrictions.SetInputRestrictions(true, InputUsageMask.All);
                _parentScreen.AddLayer(_gauntletLayer);
                _gauntletLayer.IsFocusLayer = true;
                _gauntletLayer.InputRestrictions.SetInputRestrictions(true, InputUsageMask.All);
                ScreenManager.TrySetFocus(_gauntletLayer);
            }
            catch (Exception ex)
            {
                TaleWorlds.Library.Debug.PrintError($"[Calradia-Connected] Gauntlet Login UI yüklenemedi: {ex.Message}");
                CloseOverlay();
            }
        }

        public void CloseOverlay()
        {
            try
            {
                if (_gauntletLayer != null)
                {
                    if (_movie != null)
                    {
                        try { _gauntletLayer.ReleaseMovie(_movie); } catch { }
                        _movie = null;
                    }

                    try { _gauntletLayer.InputRestrictions.ResetInputRestrictions(); } catch { }
                    try { ScreenManager.SetSuspendLayer(_gauntletLayer, true); } catch { }

                    if (_parentScreen != null)
                    {
                        try { _parentScreen.RemoveLayer(_gauntletLayer); } catch { }
                    }
                    _gauntletLayer = null;
                }

                _dataSource?.OnFinalize();
                _dataSource = null;
                _parentScreen = null;
            }
            catch { }
        }
    }
}
