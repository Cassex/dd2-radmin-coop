using System;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using LiteNetLib;
using LiteNetLib.Utils;
using Dd2RadminCoop.Core.Domain;
using Dd2RadminCoop.Core.Protocol;
using Dd2RadminCoop.Core.Serialization;

namespace Dd2RadminCoop.Core.Network
{
    public enum TransportRole : byte
    {
        Offline = 0,
        Hosting = 1,
        Connecting = 2,
        ConnectedGuest = 3
    }

    public sealed class CoopNetworkTransport : INetEventListener, IDisposable
    {
        private readonly ConcurrentQueue<Action> _mainThreadQueue = new ConcurrentQueue<Action>();
        private NetManager _net;
        private NetPeer _partnerPeer;
        private readonly Action<string> _logInfo;
        private readonly Action<string> _logWarn;

        public TransportRole Role { get; private set; } = TransportRole.Offline;
        public byte LocalPeerId => Role == TransportRole.Hosting ? SessionRules.HostPeerId : SessionRules.GuestPeerId;
        public bool IsHost => Role == TransportRole.Hosting;
        public bool IsGuest => Role == TransportRole.ConnectedGuest || Role == TransportRole.Connecting;
        public bool IsPartnerConnected => _partnerPeer != null && _partnerPeer.ConnectionState == ConnectionState.Connected;
        public int PartnerPingMs { get; private set; }
        public string PartnerName { get; private set; } = "Напарник";
        public string PartnerGameVersion { get; private set; } = string.Empty;
        public string LocalPlayerName { get; set; } = "Игрок";
        public string LocalGameVersion { get; set; } = "2.04.85095";
        public int DisconnectTimeoutMs { get; set; } = 20000;
        public int SimulatedLatencyMs { get; set; } = 0;
        public int SimulatedPacketLossPercent { get; set; } = 0;
        public int BoundPort => _net != null && _net.IsRunning ? _net.LocalPort : 0;

        public SaveChunkAssembler IncomingSaveAssembler { get; } = new SaveChunkAssembler();

        public event Action PartnerConnected;
        public event Action<string> PartnerDisconnected;
        public event Action<PacketType, NetDataReader> PacketReceived;

        public CoopNetworkTransport(Action<string> logInfo = null, Action<string> logWarn = null)
        {
            _logInfo = logInfo ?? (_ => { });
            _logWarn = logWarn ?? (_ => { });
        }

        public bool StartHost(int port = ProtocolConstants.DefaultGamePort)
        {
            Stop();
            _net = CreateNetManager();
            if (!_net.Start(port))
            {
                _logWarn($"[Net] Не удалось открыть UDP-порт {port}.");
                _net = null;
                return false;
            }

            Role = TransportRole.Hosting;
            _logInfo($"[Net] Хост запущен на UDP-порту {_net.LocalPort}.");
            return true;
        }

        public bool ConnectToHost(string hostAddress, int port = ProtocolConstants.DefaultGamePort)
        {
            if (string.IsNullOrWhiteSpace(hostAddress)) return false;
            Stop();

            _net = CreateNetManager();
            if (!_net.Start())
            {
                _logWarn("[Net] Не удалось инициализировать клиентский сокет LiteNetLib.");
                _net = null;
                return false;
            }

            Role = TransportRole.Connecting;
            var reqWriter = new NetDataWriter();
            reqWriter.Put(ProtocolConstants.ConnectionKey);
            reqWriter.Put(ProtocolConstants.ProtocolVersion);
            reqWriter.Put(LocalPlayerName ?? "Гость");
            reqWriter.Put(LocalGameVersion ?? "2.04.85095");

            _net.Connect(hostAddress.Trim(), port, reqWriter);
            _logInfo($"[Net] Подключение к хосту {hostAddress}:{port}...");
            return true;
        }

        public void Stop(string gracefulReason = null)
        {
            if (_net != null)
            {
                if (IsPartnerConnected && !string.IsNullOrEmpty(gracefulReason))
                {
                    try
                    {
                        SendReliable(PacketType.GracefulLeave, w => w.Put(gracefulReason));
                        _net.TriggerUpdate();
                    }
                    catch
                    {
                    }
                }

                try
                {
                    _net.Stop();
                }
                catch
                {
                }
            }

            _net = null;
            _partnerPeer = null;
            PartnerPingMs = 0;
            Role = TransportRole.Offline;
            IncomingSaveAssembler.Reset();
            while (_mainThreadQueue.TryDequeue(out _)) { }
        }

        public void Poll()
        {
            if (_net != null)
            {
                ApplySimulationSettings();
                _net.PollEvents();
            }

            while (_mainThreadQueue.TryDequeue(out var action))
            {
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    _logWarn($"[Net] Ошибка при обработке пакета: {ex}");
                }
            }
        }

        public void SendReliable(PacketType type, Action<NetDataWriter> writePayload = null)
        {
            SendInternal(type, ProtocolConstants.ChannelReliableOrdered, DeliveryMethod.ReliableOrdered, writePayload);
        }

        public void SendSequencedCoach(CoachTransformPacket packet)
        {
            SendInternal(PacketType.CoachTransformStream, ProtocolConstants.ChannelCoachSequenced, DeliveryMethod.Sequenced, packet.Write);
        }

        public void SendSequencedCursor(CursorTelemetryPacket packet)
        {
            SendInternal(PacketType.CursorTelemetry, ProtocolConstants.ChannelCursorSequenced, DeliveryMethod.Sequenced, packet.Write);
        }

        public void SendBulkOrPing(PacketType type, Action<NetDataWriter> writePayload)
        {
            SendInternal(type, ProtocolConstants.ChannelBulkAndPings, DeliveryMethod.ReliableUnordered, writePayload);
        }

        public void StreamSaveBundle(SaveBundleMetadata meta, byte[] compressedArchive)
        {
            if (!IsPartnerConnected || meta == null || compressedArchive == null) return;

            meta.ContentHashHex = StateHasher.ComputeHex(compressedArchive);
            var chunks = SaveArchiveBundler.SplitIntoChunks(compressedArchive);

            SendReliable(PacketType.SaveTransferBegin, w =>
            {
                w.Put(meta.CheckpointId);
                w.Put(meta.ProfileGuid);
                w.Put(meta.NextActorGuid);
                w.Put(meta.RunSeed);
                w.Put(meta.HostGameMode ?? string.Empty);
                w.Put(meta.Reason ?? string.Empty);
                w.Put(meta.ContentHashHex);
                w.Put(meta.FileCount);
                w.Put(chunks.Count);
            });

            for (int i = 0; i < chunks.Count; i++)
            {
                int idx = i;
                byte[] chunk = chunks[i];
                SendReliable(PacketType.SaveTransferChunk, w =>
                {
                    w.Put(meta.CheckpointId);
                    w.Put(idx);
                    w.Put(chunks.Count);
                    w.PutBytesWithLength(chunk);
                });
            }

            _logInfo($"[Net] Отправлен чекпоинт #{meta.CheckpointId} ({compressedArchive.Length} байт в сжатом виде, {chunks.Count} частей).");
        }

        private void SendInternal(PacketType type, byte channel, DeliveryMethod method, Action<NetDataWriter> writePayload)
        {
            var peer = _partnerPeer;
            if (peer == null || peer.ConnectionState != ConnectionState.Connected) return;

            var writer = new NetDataWriter();
            writer.Put((byte)type);
            writePayload?.Invoke(writer);
            peer.Send(writer, channel, method);
        }

        private NetManager CreateNetManager()
        {
            var mgr = new NetManager(this)
            {
                AutoRecycle = false,
                ChannelsCount = ProtocolConstants.TotalChannels,
                DisconnectTimeout = DisconnectTimeoutMs,
                UpdateTime = 15,
                IPv6Enabled = false
            };
            ApplySimulationSettings(mgr);
            return mgr;
        }

        private void ApplySimulationSettings(NetManager target = null)
        {
            var mgr = target ?? _net;
            if (mgr == null) return;
            bool sim = SimulatedLatencyMs > 0 || SimulatedPacketLossPercent > 0;
            mgr.SimulateLatency = sim;
            mgr.SimulatePacketLoss = SimulatedPacketLossPercent > 0;
            if (sim)
            {
                mgr.SimulationMinLatency = Math.Max(0, SimulatedLatencyMs - 10);
                mgr.SimulationMaxLatency = SimulatedLatencyMs + 10;
                mgr.SimulationPacketLossChance = Math.Max(0, Math.Min(50, SimulatedPacketLossPercent));
            }
        }

        public void OnConnectionRequest(ConnectionRequest request)
        {
            if (Role != TransportRole.Hosting)
            {
                request.Reject();
                return;
            }

            if (IsPartnerConnected)
            {
                var busy = new NetDataWriter();
                busy.Put("Комната уже занята (максимум 2 игрока).");
                request.Reject(busy);
                return;
            }

            try
            {
                string key = request.Data.GetString();
                int proto = request.Data.GetInt();
                string guestName = request.Data.GetString();
                string guestVer = request.Data.GetString();

                if (key != ProtocolConstants.ConnectionKey || proto != ProtocolConstants.ProtocolVersion)
                {
                    var mismatch = new NetDataWriter();
                    mismatch.Put("Несовместимая версия протокола мода.");
                    request.Reject(mismatch);
                    return;
                }

                PartnerName = string.IsNullOrWhiteSpace(guestName) ? "Гость" : guestName.Trim();
                PartnerGameVersion = guestVer ?? string.Empty;
                request.Accept();
            }
            catch
            {
                request.Reject();
            }
        }

        public void OnPeerConnected(NetPeer peer)
        {
            _mainThreadQueue.Enqueue(() =>
            {
                _partnerPeer = peer;
                if (Role == TransportRole.Connecting)
                {
                    Role = TransportRole.ConnectedGuest;
                }

                SendReliable(PacketType.HelloHandshake, w =>
                {
                    w.Put(LocalPlayerName ?? "Игрок");
                    w.Put(LocalGameVersion ?? "2.04.85095");
                    w.Put(ProtocolConstants.ProtocolVersion);
                });

                _logInfo($"[Net] Подключён напарник ({peer.Address}:{peer.Port}).");
                PartnerConnected?.Invoke();
            });
        }

        public void OnPeerDisconnected(NetPeer peer, DisconnectInfo disconnectInfo)
        {
            string reason = disconnectInfo.Reason.ToString();
            if (disconnectInfo.AdditionalData != null && disconnectInfo.AdditionalData.AvailableBytes > 0)
            {
                try
                {
                    string extra = disconnectInfo.AdditionalData.GetString();
                    if (!string.IsNullOrWhiteSpace(extra)) reason = $"{reason}: {extra}";
                }
                catch
                {
                }
            }

            _mainThreadQueue.Enqueue(() =>
            {
                if (_partnerPeer == peer || Role == TransportRole.Connecting)
                {
                    _partnerPeer = null;
                    PartnerPingMs = 0;
                    IncomingSaveAssembler.Reset();
                    if (Role == TransportRole.Connecting || Role == TransportRole.ConnectedGuest)
                    {
                        Role = TransportRole.Offline;
                    }
                    _logWarn($"[Net] Соединение с напарником разорвано ({reason}).");
                    PartnerDisconnected?.Invoke(reason);
                }
            });
        }

        public void OnNetworkReceive(NetPeer peer, NetPacketReader reader, byte channelNumber, DeliveryMethod deliveryMethod)
        {
            byte[] copy = new byte[reader.AvailableBytes];
            reader.GetBytes(copy, copy.Length);
            reader.Recycle();

            _mainThreadQueue.Enqueue(() =>
            {
                if (copy.Length == 0) return;
                var localReader = new NetDataReader(copy);
                var pktType = (PacketType)localReader.GetByte();

                if (pktType == PacketType.HelloHandshake)
                {
                    PartnerName = localReader.GetString();
                    PartnerGameVersion = localReader.GetString();
                    int proto = localReader.GetInt();
                    _logInfo($"[Net] Рукопожатие: напарник='{PartnerName}', игра='{PartnerGameVersion}', протокол=v{proto}");
                    return;
                }

                if (pktType == PacketType.SaveTransferBegin)
                {
                    var meta = new SaveBundleMetadata
                    {
                        CheckpointId = localReader.GetInt(),
                        ProfileGuid = localReader.GetUInt(),
                        NextActorGuid = localReader.GetUInt(),
                        RunSeed = localReader.GetInt(),
                        HostGameMode = localReader.GetString(),
                        Reason = localReader.GetString(),
                        ContentHashHex = localReader.GetString(),
                        FileCount = localReader.GetInt()
                    };
                    int totalChunks = localReader.GetInt();
                    IncomingSaveAssembler.BeginCheckpoint(meta, totalChunks);
                    return;
                }

                if (pktType == PacketType.SaveTransferChunk)
                {
                    int cp = localReader.GetInt();
                    int idx = localReader.GetInt();
                    int total = localReader.GetInt();
                    byte[] chunk = localReader.GetBytesWithLength();
                    IncomingSaveAssembler.PushChunk(cp, idx, total, chunk);
                    return;
                }

                PacketReceived?.Invoke(pktType, localReader);
            });
        }

        public void OnNetworkError(IPEndPoint endPoint, SocketError socketError)
        {
            _mainThreadQueue.Enqueue(() => _logWarn($"[Net] Ошибка сокета ({endPoint}): {socketError}"));
        }

        public void OnNetworkReceiveUnconnected(IPEndPoint remoteEndPoint, NetPacketReader reader, UnconnectedMessageType messageType)
        {
            reader.Recycle();
        }

        public void OnNetworkLatencyUpdate(NetPeer peer, int latency)
        {
            _mainThreadQueue.Enqueue(() => PartnerPingMs = latency);
        }

        public void Dispose()
        {
            Stop();
        }
    }
}
