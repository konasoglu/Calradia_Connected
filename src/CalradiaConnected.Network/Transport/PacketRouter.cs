using System;
using System.Collections.Generic;
using LiteNetLib;
using LiteNetLib.Utils;
using CalradiaConnected.Common.Packets;
using CalradiaConnected.Network.Session;

namespace CalradiaConnected.Network.Transport
{
    public class PacketRouter
    {
        private const int MaxPooledWriterCapacity = 65536;

        [ThreadStatic]
        private static NetDataWriter? _threadWriter;

        private readonly NetPacketProcessor _processor = new NetPacketProcessor();

        private static NetDataWriter AcquireThreadWriter()
        {
            var writer = _threadWriter;
            if (writer == null || (writer.Data != null && writer.Data.Length > MaxPooledWriterCapacity))
            {
                writer = new NetDataWriter(true, 1024);
                _threadWriter = writer;
            }
            else
            {
                writer.Reset();
            }
            return writer;
        }

        public PacketRouter()
        {
            // Register nested serializables
            _processor.RegisterNestedType<PartySnapshotData>(() => new PartySnapshotData());
            _processor.RegisterNestedType<RosterEntryData>(() => new RosterEntryData());
            _processor.RegisterNestedType<NavalShipSnapshotData>(() => new NavalShipSnapshotData());
            _processor.RegisterNestedType<TroopUnitSnapshot>(() => new TroopUnitSnapshot());

            RegisterPacket<HandshakeRequestPacket>();
            RegisterPacket<HandshakeResponsePacket>();
            RegisterPacket<HeartbeatPacket>();
            RegisterPacket<PlayerJoinedPacket>();
            RegisterPacket<PlayerLeftPacket>();
            RegisterPacket<ChatMessagePacket>();
            RegisterPacket<PlayerMoveOrderPacket>();
            RegisterPacket<WorldStateSnapshotPacket>();
            RegisterPacket<SettlementInteractionPacket>();
            RegisterPacket<PlayerHeroCreatedPacket>();
            RegisterPacket<CampaignTimeSpeedPacket>();
            RegisterPacket<PartyRosterSyncPacket>();
            RegisterPacket<SiegeStateSyncPacket>();
            RegisterPacket<ServerAdminRewardPacket>();
            RegisterPacket<PlayerInteractionPacket>();
            RegisterPacket<BattleSessionSyncPacket>();
            RegisterPacket<MissionAgentSpawnPacket>();
            RegisterPacket<MissionAgentStatePacket>();
            RegisterPacket<MissionBlowSyncPacket>();
            RegisterPacket<P2PDialogPacket>();
            RegisterPacket<HeroExecutionPacket>();
            RegisterPacket<PartyFleetSyncPacket>();
            RegisterPacket<MissionNavalShipStatePacket>();
            RegisterPacket<MissionTroopsSyncPacket>();
            RegisterPacket<MissionDuelRequestPacket>();
            RegisterPacket<MissionDuelResponsePacket>();
            RegisterPacket<MissionDuelRoundResetPacket>();
            RegisterPacket<WorldSaveRequestPacket>();
            RegisterPacket<WorldSaveChunkPacket>();
            RegisterPacket<ServerConfigSyncPacket>();
            RegisterPacket<KingdomDiplomacySyncPacket>();
            RegisterPacket<PlayerArmySyncPacket>();
            RegisterPacket<CoopBattleSyncPacket>();
            RegisterPacket<CoopActivitySyncPacket>();
            RegisterPacket<AiPartySpawnSyncPacket>();
        }

        public void RegisterPacket<T>() where T : class, INetSerializable, new()
        {
            _processor.RegisterNestedType<T>(() => new T());
        }

        public void Subscribe<T>(Action<T, NetPeer> onReceive) where T : class, INetSerializable, new()
        {
            _processor.SubscribeNetSerializable<T, NetPeer>(onReceive);
        }

        public void Subscribe<T>(Action<T> onReceive) where T : class, INetSerializable, new()
        {
            _processor.SubscribeNetSerializable<T>(onReceive);
        }

        public void Send<T>(NetPeer peer, T packet, DeliveryMethod deliveryMethod = DeliveryMethod.ReliableOrdered) where T : class, INetSerializable
        {
            var writer = AcquireThreadWriter();
            _processor.WriteNetSerializable(writer, ref packet);
            peer.Send(writer.Data, 0, writer.Length, deliveryMethod);
        }

        public void SendAll<T>(NetManager netManager, T packet, DeliveryMethod deliveryMethod = DeliveryMethod.ReliableOrdered) where T : class, INetSerializable
        {
            var writer = AcquireThreadWriter();
            _processor.WriteNetSerializable(writer, ref packet);
            netManager.SendToAll(writer.Data, 0, writer.Length, deliveryMethod);
        }

        /// <summary>
        /// Serializes the packet strictly ONCE into a thread-local buffer and dispatches raw bytes to all connected peers except excludePeer.
        /// </summary>
        public void SendExcept<T>(IEnumerable<PlayerSession> sessions, NetPeer? excludePeer, T packet, DeliveryMethod deliveryMethod = DeliveryMethod.ReliableOrdered) where T : class, INetSerializable
        {
            var writer = AcquireThreadWriter();
            _processor.WriteNetSerializable(writer, ref packet);
            byte[] buf = writer.Data;
            int len = writer.Length;

            foreach (var session in sessions)
            {
                var peer = session.Peer;
                if (peer != null && peer != excludePeer && peer.ConnectionState == ConnectionState.Connected)
                {
                    peer.Send(buf, 0, len, deliveryMethod);
                }
            }
        }

        public void ReadPacket(NetPacketReader reader, NetPeer peer)
        {
            _processor.ReadAllPackets(reader, peer);
        }
    }
}

