using System;
using System.Runtime.CompilerServices;
using CalradiaConnected.Engine.Events;
using CalradiaConnected.Engine.Threading;
using CalradiaConnected.Network.Transport;

namespace CalradiaConnected.Engine
{
    public static class ModContext
    {
        public const string CurrentModVersion = "1.2.2";

        public static IEngineDispatcher Dispatcher { get; private set; } = new GameThreadDispatcher();
        public static IEventBus Events { get; private set; } = new EventBus();

        // Direct static references eliminate 100,000+ DI ServiceProvider lookups per second in hot Harmony patches
        public static INetworkServer? Server { get; private set; }
        public static INetworkClient? Client { get; private set; }

        public static bool IsServerProcess { get; set; }
        public static bool IsClientSessionActive { get; set; }
        public static bool IsMultiplayerTestOverride { get; set; }

        public static bool IsServerRunning
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => Server != null && Server.IsRunning;
        }

        public static bool IsClientConnected
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => Client != null && Client.IsConnected;
        }

        /// <summary>
        /// True ONLY when running as the Dedicated Server, actively connected/loading into a Multiplayer server,
        /// or explicitly overridden in headless verification tests. False during normal Singleplayer gameplay
        /// so keeping CalradiaConnected enabled in the Launcher has ZERO impact on Singleplayer!
        /// </summary>
        public static bool IsMultiplayerActive
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => IsServerProcess || IsClientSessionActive || (Client != null && Client.IsConnected) || (Server != null && Server.IsRunning) || IsMultiplayerTestOverride;
        }

        public static string ActiveServerSaveName { get; set; } = "Calradia_Sunucusu";

        public static string SanitizeSaveFileName(string? serverTitle)
        {
            if (string.IsNullOrWhiteSpace(serverTitle))
                return "Calradia_Sunucusu";

            string normalized = serverTitle!.Trim()
                .Replace('ş', 's').Replace('Ş', 'S')
                .Replace('ı', 'i').Replace('İ', 'I')
                .Replace('ğ', 'g').Replace('Ğ', 'G')
                .Replace('ü', 'u').Replace('Ü', 'U')
                .Replace('ö', 'o').Replace('Ö', 'O')
                .Replace('ç', 'c').Replace('Ç', 'C');

            var sb = new System.Text.StringBuilder(normalized.Length);
            bool lastWasUnderscore = false;
            foreach (char c in normalized)
            {
                if (char.IsLetterOrDigit(c) || c == '-')
                {
                    sb.Append(c);
                    lastWasUnderscore = false;
                }
                else if (char.IsWhiteSpace(c) || c == '_')
                {
                    if (!lastWasUnderscore && sb.Length > 0)
                    {
                        sb.Append('_');
                        lastWasUnderscore = true;
                    }
                }
            }

            string result = sb.ToString().Trim('_', '-');
            if (string.IsNullOrWhiteSpace(result) ||
                result.Equals("Yeni_Oyun", StringComparison.OrdinalIgnoreCase) ||
                result.Equals("NEW_GAME", StringComparison.OrdinalIgnoreCase))
            {
                return "Calradia_Sunucusu";
            }

            return result.Length > 48 ? result.Substring(0, 48).TrimEnd('_') : result;
        }

        public static void Initialize(INetworkServer? server, INetworkClient? client, IEngineDispatcher dispatcher, IEventBus? eventBus = null)
        {
            Server = server;
            Client = client;
            Dispatcher = dispatcher;
            Events = eventBus ?? new EventBus();
        }

        public static void Shutdown()
        {
            try
            {
                IsClientSessionActive = false;
                Events.Clear();
                Server?.Stop();
                Client?.Disconnect();
            }
            catch { }
            Server = null;
            Client = null;
        }
    }
}
