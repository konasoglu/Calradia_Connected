#nullable enable
using System;
using System.Collections.Generic;
using Newtonsoft.Json;

namespace CalradiaConnected.Common.Discovery
{
    public sealed class ServerBrowserEntry
    {
        [JsonProperty("serverId")]
        public string ServerId { get; set; } = string.Empty;

        [JsonProperty("serverName")]
        public string ServerName { get; set; } = "Calradia Connected";

        [JsonProperty("host")]
        public string Host { get; set; } = "127.0.0.1";

        [JsonProperty("gamePort")]
        public int GamePort { get; set; } = 4200;

        [JsonProperty("fastDlPort")]
        public int FastDlPort { get; set; } = 4201;

        [JsonProperty("currentPlayers")]
        public int CurrentPlayers { get; set; }

        [JsonProperty("maxPlayers")]
        public int MaxPlayers { get; set; } = 16;

        [JsonProperty("hasPassword")]
        public bool HasPassword { get; set; }

        [JsonProperty("modVersion")]
        public string ModVersion { get; set; } = "1.2.3";

        [JsonProperty("enableWarSails")]
        public bool EnableWarSails { get; set; }

        [JsonProperty("activeModules")]
        public List<string> ActiveModules { get; set; } = new List<string>();

        [JsonProperty("lastSeenUtc")]
        public DateTime LastSeenUtc { get; set; } = DateTime.UtcNow;

        [JsonIgnore]
        public int PingMs { get; set; } = -1;

        [JsonIgnore]
        public string SourceTag { get; set; } = "LAN";

        [JsonIgnore]
        public bool IsFavorite { get; set; }

        [JsonIgnore]
        public int MissingModuleCount { get; set; }

        [JsonIgnore]
        public string MissingModulesSummary { get; set; } = string.Empty;

        [JsonIgnore]
        public bool IsModCompatible => MissingModuleCount == 0;

        [JsonIgnore]
        public string EndpointKey => $"{Host}:{GamePort}";

        [JsonIgnore]
        public string PlayersDisplay => $"{CurrentPlayers}/{MaxPlayers}";

        [JsonIgnore]
        public string PingDisplay => PingMs >= 0 ? $"{PingMs} ms" : "—";

        [JsonIgnore]
        public string LockDisplay => HasPassword ? "🔒" : "🌐";

        [JsonIgnore]
        public string ModsDisplay
        {
            get
            {
                int customCount = 0;
                foreach (var m in ActiveModules)
                {
                    if (!MasterServerClient.IsBaseOrOptionalClientModule(m))
                    {
                        customCount++;
                    }
                }
                if (EnableWarSails && customCount > 0) return $"War Sails +{customCount}";
                if (EnableWarSails) return "War Sails";
                if (customCount > 0) return $"+{customCount} Mod";
                return "Vanilla";
            }
        }
    }

    public sealed class MasterServerHeartbeatDto
    {
        [JsonProperty("serverId")]
        public string ServerId { get; set; } = string.Empty;

        [JsonProperty("serverName")]
        public string ServerName { get; set; } = "Calradia Connected";

        [JsonProperty("host")]
        public string Host { get; set; } = string.Empty;

        [JsonProperty("gamePort")]
        public int GamePort { get; set; } = 4200;

        [JsonProperty("fastDlPort")]
        public int FastDlPort { get; set; } = 4201;

        [JsonProperty("currentPlayers")]
        public int CurrentPlayers { get; set; }

        [JsonProperty("maxPlayers")]
        public int MaxPlayers { get; set; } = 16;

        [JsonProperty("hasPassword")]
        public bool HasPassword { get; set; }

        [JsonProperty("modVersion")]
        public string ModVersion { get; set; } = "1.2.3";

        [JsonProperty("enableWarSails")]
        public bool EnableWarSails { get; set; }

        [JsonProperty("activeModules")]
        public List<string> ActiveModules { get; set; } = new List<string>();
    }

    public sealed class SavedServerBookmark
    {
        [JsonProperty("serverName")]
        public string ServerName { get; set; } = "Calradia Connected";

        [JsonProperty("host")]
        public string Host { get; set; } = "127.0.0.1";

        [JsonProperty("gamePort")]
        public int GamePort { get; set; } = 4200;

        [JsonProperty("fastDlPort")]
        public int FastDlPort { get; set; } = 4201;

        [JsonProperty("isFavorite")]
        public bool IsFavorite { get; set; }

        [JsonProperty("lastConnectedUtc")]
        public DateTime LastConnectedUtc { get; set; } = DateTime.UtcNow;
    }
}
