using System;
using System.Collections.Generic;
using System.Linq;
using CalradiaConnected.Common.Localization;
using CalradiaConnected.Engine;
using CalradiaConnected.Engine.Events;
using SandBox;
using SandBox.Missions.MissionLogics;
using SandBox.Missions.MissionLogics.Arena;
using SandBox.Tournaments.MissionLogics;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.AgentOrigins;
using TaleWorlds.Core;
using TaleWorlds.Engine;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;
using TaleWorlds.MountAndBlade.Source.Missions;
using TaleWorlds.MountAndBlade.Source.Missions.Handlers;

namespace CalradiaConnected.Missions.Arena
{
    /// <summary>
    /// Dedicated MissionLogic powering Calradia Connected's two live Multiplayer Arena modes:
    /// - Mode 1 (Duel1v1): Best-of-3 live 1v1 Arena Duel with automatic corner resets, full HP/shield restore between rounds, and safe campaign HP preservation.
    /// - Mode 2 (FreeForAllContinuous): Drop-in / drop-out multi-player Free-For-All Arena Practice Brawl with Friendly Fire STRICTLY ON,
    ///   instant continuous respawn on farthest sp_arena point upon knockout, live hot-join/hot-leave player spawning, and solo warmup practice fighters.
    /// </summary>
    public sealed class MultiplayerArenaMissionController : MissionLogic
    {
        public const byte ModeNone = 0;
        public const byte ModeDuel1v1 = 1;
        public const byte ModeFreeForAll = 2;

        public static MultiplayerArenaMissionController? ActiveInstance { get; private set; }

        private byte _arenaMode;
        private string _activityId;
        private string _settlementId;
        private string _settlementName;
        private int _hostPeerId;
        private int _opponentPeerId;
        private string _opponentName;
        private byte _roundNumber;
        private readonly HashSet<int> _participantPeers = new HashSet<int>();
        private readonly List<MatrixFrame> _spawnFrames = new List<MatrixFrame>(16);
        private readonly Dictionary<int, Team> _peerTeams = new Dictionary<int, Team>();
        private readonly Dictionary<int, Agent> _spawnedRemoteAgents = new Dictionary<int, Agent>();
        private readonly List<Agent> _warmupPracticeBots = new List<Agent>(4);
        private readonly List<Team> _warmupBotTeams = new List<Team>(4);

        private int _savedCampaignHeroHp = 100;
        private float _lastRespawnMissionTime = -10f;
        private float _botMaintenanceTimer = 0f;
        private float _pendingAutoExitTimer = -1f;
        private bool _matchCompleted = false;
        private bool _exitReported = false;
        private int _localSessionKills = 0;

        public byte ArenaMode => _arenaMode;
        public bool IsFreeForAll => _arenaMode == ModeFreeForAll;
        public bool IsDuel1v1 => _arenaMode == ModeDuel1v1;
        public string ActivityId => _activityId;

        public MultiplayerArenaMissionController(MultiplayerArenaSessionUpdatedEvent initEvent)
        {
            _arenaMode = initEvent.ArenaMode;
            _activityId = initEvent.ActivityId ?? string.Empty;
            _settlementId = initEvent.SettlementId ?? string.Empty;
            _settlementName = initEvent.SettlementName ?? string.Empty;
            _hostPeerId = initEvent.HostPeerId;
            _opponentPeerId = initEvent.OpponentPeerId;
            _opponentName = initEvent.OpponentName ?? string.Empty;
            _roundNumber = Math.Max((byte)1, initEvent.RoundNumber);

            if (initEvent.ParticipantPeerIds != null)
            {
                foreach (int p in initEvent.ParticipantPeerIds)
                {
                    if (p > 0) _participantPeers.Add(p);
                }
            }
            if (_hostPeerId > 0) _participantPeers.Add(_hostPeerId);
            if (_opponentPeerId > 0) _participantPeers.Add(_opponentPeerId);
        }

        public static Mission? OpenArenaMission(MultiplayerArenaSessionUpdatedEvent session, string arenaScene)
        {
            string resolvedScene = string.IsNullOrWhiteSpace(arenaScene) ? "arena_empire_a" : arenaScene;

            // Configure CoopMissionSyncBehavior BEFORE MissionState.OpenNew so Friendly Fire is ON and PvP Ready gate does not freeze movement
            int myPeerId = ModContext.Client?.LocalPeerId ?? 0;
            if (session.ArenaMode == ModeDuel1v1)
            {
                CoopMissionSyncBehavior.ClearPendingCoopSession();
                CoopMissionSyncBehavior.PendingOpponentPeerId = 0; // Managed directly by MultiplayerArenaMissionController without OOB deployment gate
                CoopMissionSyncBehavior.PendingOpponentName = session.OpponentName ?? string.Empty;
            }
            else
            {
                CoopMissionSyncBehavior.PendingOpponentPeerId = 0;
                CoopMissionSyncBehavior.PendingOpponentName = string.Empty;
                // FriendlyFireEnabled = TRUE and empty AlliedPeers ensures ALL players in FFA Arena can damage each other freely!
                CoopMissionSyncBehavior.ConfigurePendingCoopSession(
                    sessionId: session.ActivityId,
                    isHost: session.HostPeerId == myPeerId,
                    hostPeerId: session.HostPeerId,
                    alliedPeers: Array.Empty<int>(),
                    friendlyFire: true);
            }

            var rec = SandBoxMissions.CreateSandBoxMissionInitializerRecord(
                resolvedScene,
                "",
                doNotUseLoadingScreen: false,
                DecalAtlasGroup.Town);

            return (Mission)MissionState.OpenNew(
                "MultiplayerArenaMission",
                rec,
                mission => new MissionBehavior[]
                {
                    new MissionOptionsComponent(),
                    new MultiplayerArenaMissionController(session),
                    new MissionFacialAnimationHandler(),
                    new MissionAgentPanicHandler(),
                    new AgentHumanAILogic(),
                    new ArenaAgentStateDeciderLogic(),
                    new VisualTrackerMissionBehavior(),
                    new CampaignMissionComponent(),
                    new EquipmentControllerLeaveLogic()
                });
        }

        public override void OnBehaviorInitialize()
        {
            base.OnBehaviorInitialize();
            ActiveInstance = this;
            if (Hero.MainHero != null)
            {
                _savedCampaignHeroHp = Math.Max(50, Hero.MainHero.HitPoints);
            }
            ModContext.Events.Subscribe<MultiplayerArenaSessionUpdatedEvent>(OnArenaSessionUpdated);
        }

        public override void OnRemoveBehavior()
        {
            ModContext.Events.Unsubscribe<MultiplayerArenaSessionUpdatedEvent>(OnArenaSessionUpdated);
            ReportExitOnce();
            RestoreSafeCampaignHeroHealth();

            if (ActiveInstance == this)
            {
                ActiveInstance = null;
            }
            CoopMissionSyncBehavior.ClearPendingCoopSession();
            _spawnedRemoteAgents.Clear();
            _peerTeams.Clear();
            _warmupPracticeBots.Clear();
            _warmupBotTeams.Clear();
            base.OnRemoveBehavior();
        }

        public override void AfterStart()
        {
            base.AfterStart();
            if (Mission == null) return;

            Mission.SetMissionMode(MissionMode.Battle, atStart: true);

            // 1. Keep only the melee tournament_fight arena ring props
            try
            {
                var fightSet = Mission.Scene?.FindEntityWithTag("tournament_fight");
                if (fightSet != null)
                {
                    TournamentBehavior.DeleteTournamentSetsExcept(fightSet);
                }
            }
            catch { }

            // 2. Collect all sp_arena spawn frames
            CollectArenaSpawnFrames();

            // 3. Create local player's Team (Defender) + mutual hostility teams
            uint pColor1 = Hero.MainHero?.MapFaction?.Color ?? 0xFF2B5B84u;
            uint pColor2 = Hero.MainHero?.MapFaction?.Color2 ?? 0xFFF5C242u;
            Banner? pBanner = Clan.PlayerClan?.Banner;

            var playerTeam = Mission.Teams.Add(BattleSideEnum.Defender, pColor1, pColor2, pBanner, isPlayerGeneral: true, isPlayerSergeant: false, isSettingRelations: true);
            Mission.PlayerTeam = playerTeam;

            int myPeerId = ModContext.Client?.LocalPeerId ?? 1001;
            _peerTeams[myPeerId] = playerTeam;

            // Ensure default AttackerTeam exists and is hostile to PlayerTeam
            var baseEnemyTeam = Mission.Teams.Add(BattleSideEnum.Attacker, 0xFF8B1E1Eu, 0xFFE2E8F0u, null, isPlayerGeneral: false, isPlayerSergeant: false, isSettingRelations: true);
            SetTeamHostileToAllExistingTeams(baseEnemyTeam);

            // 4. Spawn Local Player
            MatrixFrame localFrame = GetDeterministicCornerOrSafeFrame(myPeerId, isLocal: true);
            SpawnLocalPlayerAgent(playerTeam, localFrame);

            // 5. Spawn all currently present remote human players
            SyncRemoteParticipantAgents();

            // 6. Welcome HUD message
            if (_arenaMode == ModeDuel1v1)
            {
                InformationManager.DisplayMessage(new InformationMessage(
                    Loc.F("⚔ [1v1 Arena Düellosu] {0} karşısında düello başladı! (3 Raunt / İlk 2 Kazanan)",
                          "⚔ [1v1 Arena Duel] Duel started against {0}! (Best of 3 Rounds)",
                          string.IsNullOrEmpty(_opponentName) ? "Rakip" : _opponentName),
                    Colors.Magenta));
            }
            else
            {
                InformationManager.DisplayMessage(new InformationMessage(
                    Loc.T("⚔ [Genel Arena] Herkes Tek & Dost Ateşi AÇIK! Düştüğünüzde anında yeniden doğarsınız (Çıkmak için TAB).",
                          "⚔ [Free-For-All Arena] Friendly Fire ON & Continuous Respawn! Press TAB anytime to leave."),
                    Colors.Cyan));
            }
        }

        public override void OnAfterMissionLoadingFinished()
        {
            base.OnAfterMissionLoadingFinished();
            try { Mission?.OnInitialSpawnCompleted(); } catch { }
        }

        public override void OnMissionTick(float dt)
        {
            base.OnMissionTick(dt);
            if (Mission == null) return;

            if (_pendingAutoExitTimer > 0f)
            {
                _pendingAutoExitTimer -= dt;
                if (_pendingAutoExitTimer <= 0f)
                {
                    _pendingAutoExitTimer = -1f;
                    _exitReported = true;
                    RestoreSafeCampaignHeroHealth();
                    try { Mission.EndMission(); } catch { }
                    return;
                }
            }

            // Re-verify remote player agent bindings & maintain warmup practice fighters when solo in Free-For-All Arena
            _botMaintenanceTimer += dt;
            if (_botMaintenanceTimer >= 0.75f)
            {
                _botMaintenanceTimer = 0f;
                SyncRemoteParticipantAgents();
                if (_arenaMode == ModeFreeForAll && !_matchCompleted)
                {
                    MaintainSoloWarmupPracticeFighters();
                }
            }
        }

        public override bool MissionEnded(ref MissionResult missionResult)
        {
            // Never allow native one-side-depleted checks to prematurely close Free-For-All or multi-round 1v1 Arena!
            return _matchCompleted && _pendingAutoExitTimer < 0f;
        }

        public override InquiryData? OnEndMissionRequest(out bool canLeave)
        {
            canLeave = true;
            RestoreSafeCampaignHeroHealth();

            if (_arenaMode == ModeFreeForAll)
            {
                InformationManager.DisplayMessage(new InformationMessage(
                    Loc.F("[Genel Arena] Arenadan ayrıldınız. Bu oturumdaki toplam skorunuz: {0}",
                          "[Free-For-All Arena] Left the arena. Your total knockouts this session: {0}",
                          _localSessionKills),
                    Colors.Cyan));
            }

            ReportExitOnce();
            return null;
        }

        public override void OnAgentRemoved(Agent affectedAgent, Agent affectorAgent, AgentState agentState, KillingBlow blow)
        {
            base.OnAgentRemoved(affectedAgent, affectorAgent, agentState, blow);
            if (_arenaMode != ModeFreeForAll || affectedAgent == null) return;

            // Credit player when knocking out a solo warmup practice fighter (just like native Arena Practice!)
            if (_warmupPracticeBots.Remove(affectedAgent) && affectorAgent != null && affectorAgent.IsMainAgent)
            {
                _localSessionKills++;
                ModContext.Events.Publish(new MultiplayerArenaCombatEvent
                {
                    EventKind = 4, // FfaPracticeBotDefeated
                    ArenaMode = ModeFreeForAll,
                    ActivityId = _activityId,
                    SettlementId = _settlementId,
                    WinnerOrKillerPeerId = ModContext.Client?.LocalPeerId ?? 0
                });
            }
        }

        /// <summary>
        /// Intercepts any fatal hit on Agent.Main BEFORE death/ragdoll so the player continuously respawns
        /// (in Free-For-All Arena) or cleanly scores & resets the round (in 1v1 Arena Duel).
        /// Returns true when handled (caller MUST skip lethal blow!).
        /// </summary>
        public bool TryInterceptFatalLocalHit(int attackerPeerId)
        {
            var main = Agent.Main;
            if (main == null || !main.IsActive() || Mission == null || _matchCompleted)
            {
                return false;
            }

            float now = Mission.CurrentTime;
            if (now - _lastRespawnMissionTime < 0.45f)
            {
                // Brief spawn protection window so double-swings on the same frame never double-score
                main.Health = main.HealthLimit;
                return true;
            }
            _lastRespawnMissionTime = now;

            int myPeerId = ModContext.Client?.LocalPeerId ?? 1001;

            if (_arenaMode == ModeDuel1v1)
            {
                // Restore full HP & shield immediately and notify server that opponent won this round
                RestoreFullHealthAndShield(main);
                MatrixFrame myCorner = GetDeterministicCornerOrSafeFrame(myPeerId, isLocal: true);
                TeleportAgentSafely(main, myCorner);
                CoopMissionSyncBehavior.ActiveInstance?.ForceImmediateArenaRespawnSync();

                int winnerPeer = attackerPeerId > 0 && attackerPeerId != myPeerId
                    ? attackerPeerId
                    : (_opponentPeerId > 0 && _opponentPeerId != myPeerId ? _opponentPeerId : _hostPeerId);

                ModContext.Events.Publish(new MultiplayerArenaCombatEvent
                {
                    EventKind = 1, // DuelRoundDefeated
                    ArenaMode = ModeDuel1v1,
                    ActivityId = _activityId,
                    SettlementId = _settlementId,
                    WinnerOrKillerPeerId = winnerPeer,
                    LoserOrVictimPeerId = myPeerId
                });
                return true;
            }

            if (_arenaMode == ModeFreeForAll)
            {
                // Continuous instant respawn at farthest safe arena spawn point!
                RestoreFullHealthAndShield(main);
                MatrixFrame safeRespawn = PickFarthestArenaSpawnFromEnemies(main);
                TeleportAgentSafely(main, safeRespawn);
                CoopMissionSyncBehavior.ActiveInstance?.ForceImmediateArenaRespawnSync();

                InformationManager.DisplayMessage(new InformationMessage(
                    Loc.T("↻ [Genel Arena] Yeniden doğdunuz! (Çıkmak için TAB)",
                          "↻ [Free-For-All Arena] Respawned! (Press TAB to leave)"),
                    Colors.Cyan));

                if (attackerPeerId > 0 && attackerPeerId != myPeerId)
                {
                    ModContext.Events.Publish(new MultiplayerArenaCombatEvent
                    {
                        EventKind = 2, // FfaPlayerRespawnedAfterKill
                        ArenaMode = ModeFreeForAll,
                        ActivityId = _activityId,
                        SettlementId = _settlementId,
                        WinnerOrKillerPeerId = attackerPeerId,
                        LoserOrVictimPeerId = myPeerId
                    });
                }
                return true;
            }

            return false;
        }

        public void IncrementLocalSessionKills()
        {
            _localSessionKills++;
        }

        private void OnArenaSessionUpdated(MultiplayerArenaSessionUpdatedEvent evt)
        {
            if (evt == null || Mission == null) return;
            if (!string.IsNullOrEmpty(_activityId) &&
                !string.IsNullOrEmpty(evt.ActivityId) &&
                !string.Equals(_activityId, evt.ActivityId, StringComparison.Ordinal))
            {
                return;
            }

            if (evt.ForceEndMission || !evt.IsActive)
            {
                _matchCompleted = true;
                _exitReported = true;
                _pendingAutoExitTimer = 2.5f;
                return;
            }

            _roundNumber = Math.Max((byte)1, evt.RoundNumber);

            // Sync participant roster for dynamic hot-join & hot-leave in Free-For-All Arena
            if (evt.ParticipantPeerIds != null && evt.ParticipantPeerIds.Length > 0)
            {
                var updatedSet = new HashSet<int>(evt.ParticipantPeerIds.Where(p => p > 0));
                int myPeerId = ModContext.Client?.LocalPeerId ?? 1001;

                // Fade out remote agents whose owners left the FFA Arena
                foreach (var kvp in _spawnedRemoteAgents.ToList())
                {
                    if (kvp.Key != myPeerId && !updatedSet.Contains(kvp.Key))
                    {
                        try
                        {
                            if (kvp.Value != null && kvp.Value.IsActive())
                            {
                                kvp.Value.FadeOut(hideInstantly: true, hideMount: true);
                            }
                        }
                        catch { }
                        _spawnedRemoteAgents.Remove(kvp.Key);
                        CoopMissionSyncBehavior.ActiveInstance?.UnbindExternalArenaRemoteAgent(kvp.Key);
                    }
                }

                _participantPeers.Clear();
                foreach (int p in updatedSet) _participantPeers.Add(p);
                SyncRemoteParticipantAgents();
            }

            // Round reset in 1v1 Arena Duel: reset local hero to starting corner at full HP + full shield!
            if (_arenaMode == ModeDuel1v1 && evt.ForceResetRound)
            {
                var main = Agent.Main;
                if (main != null && main.IsActive())
                {
                    _lastRespawnMissionTime = Mission.CurrentTime;
                    RestoreFullHealthAndShield(main);
                    int myPeerId = ModContext.Client?.LocalPeerId ?? 1001;
                    MatrixFrame myCorner = GetDeterministicCornerOrSafeFrame(myPeerId, isLocal: true);
                    TeleportAgentSafely(main, myCorner);
                    CoopMissionSyncBehavior.ActiveInstance?.ForceImmediateArenaRespawnSync();
                }
            }
        }

        private void SyncRemoteParticipantAgents()
        {
            if (Mission == null) return;
            int myPeerId = ModContext.Client?.LocalPeerId ?? 1001;

            foreach (int peerId in _participantPeers)
            {
                if (peerId <= 0 || peerId == myPeerId) continue;

                if (_spawnedRemoteAgents.TryGetValue(peerId, out var existing) && existing != null && existing.IsActive())
                {
                    CoopMissionSyncBehavior.ActiveInstance?.BindExternalArenaRemoteAgent(peerId, existing);
                    continue;
                }

                var remoteChar = ResolveCharacterForPeer(peerId);
                if (remoteChar == null) continue;

                Team enemyTeam = GetOrCreateHostileTeamForPeer(peerId, remoteChar);
                MatrixFrame spawnFrame = GetDeterministicCornerOrSafeFrame(peerId, isLocal: false);
                var spawned = SpawnFighterAgent(remoteChar, enemyTeam, spawnFrame, isLocalPlayer: false);
                if (spawned != null)
                {
                    _spawnedRemoteAgents[peerId] = spawned;
                    CoopMissionSyncBehavior.ActiveInstance?.BindExternalArenaRemoteAgent(peerId, spawned);
                }
            }
        }

        private void MaintainSoloWarmupPracticeFighters()
        {
            if (Mission == null) return;
            int myPeerId = ModContext.Client?.LocalPeerId ?? 1001;
            int remoteHumanCount = _participantPeers.Count(p => p > 0 && p != myPeerId);

            // Clean dead bot entries
            for (int i = _warmupPracticeBots.Count - 1; i >= 0; i--)
            {
                if (_warmupPracticeBots[i] == null || !_warmupPracticeBots[i].IsActive())
                {
                    _warmupPracticeBots.RemoveAt(i);
                }
            }

            // As soon as 1+ other real players enter the Free-For-All Arena, fade out solo warmup bots for pure PvP FFA!
            if (remoteHumanCount > 0)
            {
                if (_warmupPracticeBots.Count > 0)
                {
                    foreach (var bot in _warmupPracticeBots)
                    {
                        try { if (bot != null && bot.IsActive()) bot.FadeOut(true, true); } catch { }
                    }
                    _warmupPracticeBots.Clear();
                }
                return;
            }

            // Solo warmup mode (just like vanilla Arena Practice!): maintain 3 FFA practice fighters continuously respawning
            const int desiredPracticeBots = 3;
            if (_warmupPracticeBots.Count >= desiredPracticeBots) return;

            var culture = Hero.MainHero?.Culture ?? CharacterObject.PlayerCharacter?.Culture;
            CharacterObject? botTemplate = culture?.BasicTroop
                                           ?? TaleWorlds.CampaignSystem.Campaign.Current?.ObjectManager?.GetObject<CharacterObject>("imperial_recruit")
                                           ?? CharacterObject.PlayerCharacter;
            if (botTemplate == null) return;

            while (_warmupBotTeams.Count < desiredPracticeBots)
            {
                uint c1 = 0xFF7C2D12u + (uint)(_warmupBotTeams.Count * 0x001A2B3Cu);
                var bt = Mission.Teams.Add(BattleSideEnum.Attacker, c1, 0xFFE5E7EBu, null, isPlayerGeneral: false, isPlayerSergeant: false, isSettingRelations: true);
                SetTeamHostileToAllExistingTeams(bt);
                _warmupBotTeams.Add(bt);
            }

            int slot = _warmupPracticeBots.Count;
            Team botTeam = _warmupBotTeams[slot % _warmupBotTeams.Count];
            MatrixFrame frame = PickFarthestArenaSpawnFromEnemies(Agent.Main);
            var practiceEq = BuildBalancedArenaEquipment(null);

            try
            {
                Vec2 dir = frame.rotation.f.AsVec2;
                if (dir.LengthSquared < 0.001f) dir = Vec2.Forward;
                else dir.Normalize();

                var buildData = new AgentBuildData(botTemplate)
                    .Team(botTeam)
                    .InitialPosition(in frame.origin)
                    .InitialDirection(in dir)
                    .NoHorses(true)
                    .Equipment(practiceEq)
                    .TroopOrigin(new SimpleAgentOrigin(botTemplate))
                    .Controller(AgentControllerType.AI);

                var bot = Mission.SpawnAgent(buildData);
                if (bot != null)
                {
                    bot.FadeIn();
                    bot.SetWatchState(Agent.WatchState.Alarmed);
                    bot.BaseHealthLimit = 100f;
                    bot.HealthLimit = 100f;
                    bot.Health = 100f;
                    _warmupPracticeBots.Add(bot);
                }
            }
            catch { }
        }

        private void SpawnLocalPlayerAgent(Team playerTeam, MatrixFrame frame)
        {
            var playerChar = CharacterObject.PlayerCharacter;
            if (playerChar == null || Mission == null) return;
            SpawnFighterAgent(playerChar, playerTeam, frame, isLocalPlayer: true);
        }

        private Agent? SpawnFighterAgent(CharacterObject character, Team team, MatrixFrame frame, bool isLocalPlayer)
        {
            if (Mission == null || character == null) return null;

            Vec2 dir = frame.rotation.f.AsVec2;
            if (dir.LengthSquared < 0.001f) dir = Vec2.Forward;
            else dir.Normalize();

            Equipment combatEq = BuildBalancedArenaEquipment(character.FirstBattleEquipment);

            var buildData = new AgentBuildData(character)
                .Team(team)
                .BodyProperties(character.GetBodyPropertiesMax())
                .InitialPosition(in frame.origin)
                .InitialDirection(in dir)
                .NoHorses(true)
                .Equipment(combatEq)
                .TroopOrigin(new SimpleAgentOrigin(character))
                .Controller(isLocalPlayer ? AgentControllerType.Player : AgentControllerType.AI);

            var agent = Mission.SpawnAgent(buildData);
            if (agent != null)
            {
                agent.FadeIn();
                if (!isLocalPlayer)
                {
                    agent.SetWatchState(Agent.WatchState.Alarmed);
                }
                float maxHp = Math.Max(100f, character.MaxHitPoints());
                agent.BaseHealthLimit = maxHp;
                agent.HealthLimit = maxHp;
                agent.Health = maxHp;
            }
            return agent;
        }

        /// <summary>
        /// Preserves the player's own BattleEquipment, while guaranteeing at least one melee weapon, a shield,
        /// and a tunic if any new character enters the Arena unarmed or unarmored!
        /// </summary>
        private static Equipment BuildBalancedArenaEquipment(Equipment? sourceBattleEq)
        {
            var eq = sourceBattleEq != null ? sourceBattleEq.Clone(cloneWithoutWeapons: false) : new Equipment();
            var objMgr = TaleWorlds.CampaignSystem.Campaign.Current?.ObjectManager;
            if (objMgr == null) return eq;

            bool hasWeapon = false;
            for (int i = (int)EquipmentIndex.WeaponItemBeginSlot; i < (int)EquipmentIndex.NumAllWeaponSlots; i++)
            {
                var elem = eq[(EquipmentIndex)i];
                if (!elem.IsEmpty && elem.Item != null)
                {
                    hasWeapon = true;
                    break;
                }
            }

            if (!hasWeapon)
            {
                var sword = objMgr.GetObject<ItemObject>("wooden_sword_t1")
                            ?? objMgr.GetObject<ItemObject>("empire_sword_1_t2")
                            ?? objMgr.GetObject<ItemObject>("iron_spatha_sword_t2");
                var shield = objMgr.GetObject<ItemObject>("worn_heater_shield")
                             ?? objMgr.GetObject<ItemObject>("oval_shield");
                var jav = objMgr.GetObject<ItemObject>("wooden_javelins")
                          ?? objMgr.GetObject<ItemObject>("western_javelin_1_t2");

                if (sword != null) eq[EquipmentIndex.Weapon0] = new EquipmentElement(sword);
                if (shield != null) eq[EquipmentIndex.Weapon1] = new EquipmentElement(shield);
                if (jav != null) eq[EquipmentIndex.Weapon2] = new EquipmentElement(jav);
            }

            if (eq[EquipmentIndex.Body].IsEmpty)
            {
                var tunic = objMgr.GetObject<ItemObject>("tunic_with_shoulder_pads")
                            ?? objMgr.GetObject<ItemObject>("peasant_costume");
                if (tunic != null) eq[EquipmentIndex.Body] = new EquipmentElement(tunic);
            }

            if (eq[EquipmentIndex.Leg].IsEmpty)
            {
                var boots = objMgr.GetObject<ItemObject>("leather_shoes")
                            ?? objMgr.GetObject<ItemObject>("strapped_shoes");
                if (boots != null) eq[EquipmentIndex.Leg] = new EquipmentElement(boots);
            }

            return eq;
        }

        private Team GetOrCreateHostileTeamForPeer(int peerId, CharacterObject remoteChar)
        {
            if (_peerTeams.TryGetValue(peerId, out var existingTeam) && existingTeam != null)
            {
                return existingTeam;
            }

            uint color1 = remoteChar.Culture?.Color ?? (0xFF991B1Bu + (uint)(peerId * 977));
            uint color2 = remoteChar.Culture?.Color2 ?? 0xFFFDE68Au;
            var team = Mission!.Teams.Add(BattleSideEnum.Attacker, color1, color2, null, isPlayerGeneral: false, isPlayerSergeant: false, isSettingRelations: true);
            SetTeamHostileToAllExistingTeams(team);
            _peerTeams[peerId] = team;
            return team;
        }

        private void SetTeamHostileToAllExistingTeams(Team newTeam)
        {
            if (Mission?.Teams == null || newTeam == null) return;
            foreach (var t in Mission.Teams)
            {
                if (t != null && t != newTeam)
                {
                    newTeam.SetIsEnemyOf(t, true);
                    t.SetIsEnemyOf(newTeam, true);
                }
            }
        }

        private static CharacterObject? ResolveCharacterForPeer(int peerId)
        {
            var campaign = TaleWorlds.CampaignSystem.Campaign.Current;
            if (campaign == null) return null;

            string heroId = $"cc_hero_{peerId}";
            var hero = campaign.CampaignObjectManager?.Find<Hero>(heroId);
            if (hero == null && campaign.AliveHeroes != null)
            {
                for (int i = 0; i < campaign.AliveHeroes.Count; i++)
                {
                    var h = campaign.AliveHeroes[i];
                    if (h != null && string.Equals(h.StringId, heroId, StringComparison.Ordinal))
                    {
                        hero = h;
                        break;
                    }
                }
            }
            return hero?.CharacterObject;
        }

        private void CollectArenaSpawnFrames()
        {
            _spawnFrames.Clear();
            var scene = Mission?.Scene;
            if (scene != null)
            {
                try
                {
                    foreach (var entity in scene.FindEntitiesWithTag("sp_arena"))
                    {
                        if (entity == null) continue;
                        MatrixFrame gf = entity.GetGlobalFrame();
                        gf.rotation.OrthonormalizeAccordingToForwardAndKeepUpAsZAxis();
                        if (gf.origin.IsValid)
                        {
                            _spawnFrames.Add(gf);
                        }
                    }
                }
                catch { }
            }

            // Fallback circle if custom scene lacks enough sp_arena tags
            if (_spawnFrames.Count < 4)
            {
                Vec3 center = _spawnFrames.Count > 0 ? _spawnFrames[0].origin : new Vec3(100f, 100f, 0f);
                for (int i = 0; i < 8; i++)
                {
                    double angle = (Math.PI * 2.0 * i) / 8.0;
                    Vec3 pos = center + new Vec3((float)Math.Cos(angle) * 10f, (float)Math.Sin(angle) * 10f, 0f);
                    if (scene != null)
                    {
                        float groundZ = 0f;
                        if (scene.GetHeightAtPoint(pos.AsVec2, BodyFlags.CommonCollisionExcludeFlagsForCombat, ref groundZ))
                        {
                            pos.z = groundZ;
                        }
                    }
                    Mat3 rot = Mat3.Identity;
                    rot.f = (center - pos).NormalizedCopy();
                    rot.OrthonormalizeAccordingToForwardAndKeepUpAsZAxis();
                    _spawnFrames.Add(new MatrixFrame(in rot, in pos));
                }
            }
        }

        private MatrixFrame GetDeterministicCornerOrSafeFrame(int peerId, bool isLocal)
        {
            if (_spawnFrames.Count == 0)
            {
                return MatrixFrame.Identity;
            }

            if (_arenaMode == ModeDuel1v1 && _spawnFrames.Count >= 2)
            {
                // Pick the two most distant arena spawn points as opposite duel corners!
                int idxA = 0;
                int idxB = 1;
                float bestDistSq = -1f;
                for (int i = 0; i < _spawnFrames.Count; i++)
                {
                    for (int j = i + 1; j < _spawnFrames.Count; j++)
                    {
                        float dSq = (_spawnFrames[i].origin - _spawnFrames[j].origin).LengthSquared;
                        if (dSq > bestDistSq)
                        {
                            bestDistSq = dSq;
                            idxA = i;
                            idxB = j;
                        }
                    }
                }

                bool useFirst = peerId <= (_opponentPeerId > 0 && _opponentPeerId != peerId ? _opponentPeerId : _hostPeerId);
                MatrixFrame chosen = useFirst ? _spawnFrames[idxA] : _spawnFrames[idxB];
                MatrixFrame opposite = useFirst ? _spawnFrames[idxB] : _spawnFrames[idxA];
                Vec3 faceDir = opposite.origin - chosen.origin;
                if (faceDir.LengthSquared > 0.01f)
                {
                    chosen.rotation.f = faceDir.NormalizedCopy();
                    chosen.rotation.OrthonormalizeAccordingToForwardAndKeepUpAsZAxis();
                }
                return chosen;
            }

            if (isLocal && Agent.Main != null)
            {
                return PickFarthestArenaSpawnFromEnemies(Agent.Main);
            }

            int idx = Math.Abs(peerId) % _spawnFrames.Count;
            return _spawnFrames[idx];
        }

        private MatrixFrame PickFarthestArenaSpawnFromEnemies(Agent? referenceAgent)
        {
            if (_spawnFrames.Count == 0) return MatrixFrame.Identity;
            if (Mission == null || Mission.Agents == null || Mission.Agents.Count <= 1)
            {
                int rndIdx = MBRandom.RandomInt(_spawnFrames.Count);
                return _spawnFrames[rndIdx];
            }

            int bestIdx = 0;
            float bestMinEnemyDistSq = -1f;

            for (int i = 0; i < _spawnFrames.Count; i++)
            {
                Vec3 candidate = _spawnFrames[i].origin;
                float nearestEnemySq = float.MaxValue;

                foreach (var ag in Mission.Agents)
                {
                    if (ag == null || !ag.IsActive() || !ag.IsHuman || ag == referenceAgent) continue;
                    float dSq = (ag.Position - candidate).LengthSquared;
                    if (dSq < nearestEnemySq)
                    {
                        nearestEnemySq = dSq;
                    }
                }

                if (nearestEnemySq > bestMinEnemyDistSq)
                {
                    bestMinEnemyDistSq = nearestEnemySq;
                    bestIdx = i;
                }
            }

            return _spawnFrames[bestIdx];
        }

        private static void RestoreFullHealthAndShield(Agent agent)
        {
            agent.Health = agent.HealthLimit;
            try
            {
                for (int i = (int)EquipmentIndex.WeaponItemBeginSlot; i < (int)EquipmentIndex.NumAllWeaponSlots; i++)
                {
                    var slot = (EquipmentIndex)i;
                    var w = agent.Equipment[slot];
                    if (!w.IsEmpty && w.CurrentUsageItem != null && w.CurrentUsageItem.IsShield)
                    {
                        short maxHp = w.ModifiedMaxHitPoints;
                        if (maxHp > 0 && w.HitPoints < maxHp)
                        {
                            agent.ChangeWeaponHitPoints(slot, maxHp);
                        }
                    }
                }
            }
            catch { }
        }

        private static void TeleportAgentSafely(Agent agent, MatrixFrame frame)
        {
            try
            {
                if (frame.origin.IsValid && frame.origin.LengthSquared > 0.5f)
                {
                    agent.TeleportToPosition(frame.origin);
                }
            }
            catch { }
        }

        private void RestoreSafeCampaignHeroHealth()
        {
            try
            {
                if (Hero.MainHero != null && Hero.MainHero.IsAlive)
                {
                    Hero.MainHero.HitPoints = Math.Max(_savedCampaignHeroHp, Hero.MainHero.HitPoints);
                }
            }
            catch { }
        }

        private void ReportExitOnce()
        {
            if (_exitReported) return;
            _exitReported = true;

            ModContext.Events.Publish(new MultiplayerArenaCombatEvent
            {
                EventKind = 3, // LocalPlayerExitedArena
                ArenaMode = _arenaMode,
                ActivityId = _activityId,
                SettlementId = _settlementId,
                LoserOrVictimPeerId = ModContext.Client?.LocalPeerId ?? 0
            });
        }
    }
}
