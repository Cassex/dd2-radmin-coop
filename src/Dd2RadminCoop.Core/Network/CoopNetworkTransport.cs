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
        private enum IncomingEventKind : byte
        {
            Packet = 0,
            Callback = 1
        }

        private readonly struct IncomingEvent
        {
            public readonly IncomingEventKind Kind;
            public readonly byte[] Payload;
            public readonly Action Callback;

            public IncomingEvent(byte[] payload)
            {
                Kind = IncomingEventKind.Packet;
                Payload = payload;
                Callback = null;
            }

            public IncomingEvent(Action callback)
            {
                Kind = IncomingEventKind.Callback;
                Payload = null;
                Callback = callback;
            }
        }

        private readonly ConcurrentQueue<IncomingEvent> _mainThreadQueue = new ConcurrentQueue<IncomingEvent>();
        private readonly object _sendLock = new object();
        private readonly NetDataWriter _sendWriter = new NetDataWriter(true, 256);
        private readonly NetDataReader _recvReader = new NetDataReader();
        private NetManager _net;
        private NetPeer _partnerPeer;
        private readonly Action<string> _logInfo;
        private readonly Action<string> _logWarn;
        private volatile int _partnerPingMs;
        private long _lastInboundUtcTicks;
        private int _appliedSimLatency = -1;
        private int _appliedSimLoss = -1;
        private uint _hostEpochCounter;
        private volatile uint _sessionEpoch;
        private long _stalePacketsDropped;
        private string _partnerIpAddress = string.Empty;

        public TransportRole Role { get; private set; } = TransportRole.Offline;
        public byte LocalPeerId => Role == TransportRole.Hosting ? SessionRules.HostPeerId : SessionRules.GuestPeerId;
        public bool IsHost => Role == TransportRole.Hosting;
        public bool IsGuest => Role == TransportRole.ConnectedGuest || Role == TransportRole.Connecting;
        public bool IsPartnerConnected => _partnerPeer != null && _partnerPeer.ConnectionState == ConnectionState.Connected;
        public uint SessionEpoch => _sessionEpoch;
        public long StalePacketsDropped => System.Threading.Interlocked.Read(ref _stalePacketsDropped);
        public int PartnerPingMs => _partnerPingMs;
        public double SecondsSinceLastPartnerSignal
        {
            get
            {
                long ticks = System.Threading.Interlocked.Read(ref _lastInboundUtcTicks);
                if (ticks <= 0) return 0.0;
                return Math.Max(0.0, (DateTime.UtcNow.Ticks - ticks) / (double)TimeSpan.TicksPerSecond);
            }
        }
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
            _partnerIpAddress = string.Empty;
            _partnerPingMs = 0;
            _sessionEpoch = 0;
            System.Threading.Interlocked.Exchange(ref _lastInboundUtcTicks, 0);
            _appliedSimLatency = -1;
            _appliedSimLoss = -1;
            Role = TransportRole.Offline;
            IncomingSaveAssembler.Reset();
            while (_mainThreadQueue.TryDequeue(out _)) { }
        }

        public void Poll()
        {
            if (_net != null)
            {
                if (_appliedSimLatency != SimulatedLatencyMs || _appliedSimLoss != SimulatedPacketLossPercent)
                {
                    ApplySimulationSettings();
                }
                _net.PollEvents();
            }

            while (_mainThreadQueue.TryDequeue(out var ev))
            {
                try
                {
                    if (ev.Kind == IncomingEventKind.Packet)
                    {
                        DispatchPacketOnMainThread(ev.Payload);
                    }
                    else
                    {
                        ev.Callback?.Invoke();
                    }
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

        public bool IsEpochAccepted(uint packetEpoch)
        {
            uint expected = _sessionEpoch;
            if (expected == 0) return true;
            return packetEpoch == expected;
        }

        private void SendInternal(PacketType type, byte channel, DeliveryMethod method, Action<NetDataWriter> writePayload)
        {
            var peer = _partnerPeer;
            if (peer == null || peer.ConnectionState != ConnectionState.Connected) return;
            if (type != PacketType.HelloHandshake && !IsHost && _sessionEpoch == 0) return;

            lock (_sendLock)
            {
                _sendWriter.Reset();
                _sendWriter.Put((byte)type);
                if (type != PacketType.HelloHandshake)
                {
                    _sendWriter.Put(_sessionEpoch);
                }
                writePayload?.Invoke(_sendWriter);
                peer.Send(_sendWriter, channel, method);
            }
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
            _appliedSimLatency = SimulatedLatencyMs;
            _appliedSimLoss = SimulatedPacketLossPercent;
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

                string normalizedName = string.IsNullOrWhiteSpace(guestName) ? "Гость" : guestName.Trim();
                string reqIp = request.RemoteEndPoint?.Address?.ToString() ?? string.Empty;

                if (IsPartnerConnected)
                {
                    bool samePlayer = string.Equals(PartnerName, normalizedName, StringComparison.OrdinalIgnoreCase);
                    bool sameIp = !string.IsNullOrEmpty(reqIp) && string.Equals(_partnerIpAddress, reqIp, StringComparison.Ordinal);
                    bool oldPeerStale = SecondsSinceLastPartnerSignal >= 2.0;

                    if (samePlayer || sameIp || oldPeerStale)
                    {
                        var stalePeer = _partnerPeer;
                        _partnerPeer = null;
                        _partnerIpAddress = string.Empty;
                        IncomingSaveAssembler.Reset();
                        _logWarn($"[Net] Замещение предыдущего подключения ({stalePeer?.Address}:{stalePeer?.Port}) новым подключением '{normalizedName}' ({reqIp}).");
                        if (stalePeer != null)
                        {
                            try
                            {
                                var replaced = new NetDataWriter();
                                replaced.Put("Подключение замещено переподключением.");
                                stalePeer.Disconnect(replaced);
                            }
                            catch
                            {
                            }
                        }
                    }
                    else
                    {
                        var busy = new NetDataWriter();
                        busy.Put("Комната уже занята (максимум 2 игрока).");
                        request.Reject(busy);
                        return;
                    }
                }

                PartnerName = normalizedName;
                PartnerGameVersion = guestVer ?? string.Empty;
                _partnerIpAddress = reqIp;
                request.Accept();
            }
            catch
            {
                request.Reject();
            }
        }

        public void OnPeerConnected(NetPeer peer)
        {
            System.Threading.Interlocked.Exchange(ref _lastInboundUtcTicks, DateTime.UtcNow.Ticks);
            _mainThreadQueue.Enqueue(new IncomingEvent(() =>
            {
                _partnerPeer = peer;
                _partnerIpAddress = peer.Address != null ? peer.Address.ToString() : string.Empty;
                IncomingSaveAssembler.Reset();

                if (Role == TransportRole.Hosting)
                {
                    _hostEpochCounter++;
                    if (_hostEpochCounter == 0) _hostEpochCounter = 1;
                    _sessionEpoch = _hostEpochCounter;

                    SendReliable(PacketType.HelloHandshake, w =>
                    {
                        w.Put(LocalPlayerName ?? "Игрок");
                        w.Put(LocalGameVersion ?? "2.04.85095");
                        w.Put(ProtocolConstants.ProtocolVersion);
                        w.Put(_sessionEpoch);
                    });

                    _logInfo($"[Net] Подключён напарник ({peer.Address}:{peer.Port}), epoch={_sessionEpoch}.");
                    PartnerConnected?.Invoke();
                }
                else if (Role == TransportRole.Connecting)
                {
                    Role = TransportRole.ConnectedGuest;
                    _sessionEpoch = 0;

                    SendReliable(PacketType.HelloHandshake, w =>
                    {
                        w.Put(LocalPlayerName ?? "Игрок");
                        w.Put(LocalGameVersion ?? "2.04.85095");
                        w.Put(ProtocolConstants.ProtocolVersion);
                        w.Put(0u);
                    });

                    _logInfo($"[Net] Транспорт подключён к хосту ({peer.Address}:{peer.Port}), ожидаю SessionEpoch...");
                }
            }));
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

            _mainThreadQueue.Enqueue(new IncomingEvent(() =>
            {
                if (_partnerPeer == peer || (Role == TransportRole.Connecting && _partnerPeer == null))
                {
                    _partnerPeer = null;
                    _partnerIpAddress = string.Empty;
                    _partnerPingMs = 0;
                    _sessionEpoch = 0;
                    IncomingSaveAssembler.Reset();
                    if (Role == TransportRole.Connecting || Role == TransportRole.ConnectedGuest)
                    {
                        Role = TransportRole.Offline;
                    }
                    _logWarn($"[Net] Соединение с напарником разорвано ({reason}).");
                    PartnerDisconnected?.Invoke(reason);
                }
                else
                {
                    _logInfo($"[Net] Игнорирую отключение уже замещённого пира ({peer?.Address}:{peer?.Port}): {reason}.");
                }
            }));
        }

        public void OnNetworkReceive(NetPeer peer, NetPacketReader reader, byte channelNumber, DeliveryMethod deliveryMethod)
        {
            System.Threading.Interlocked.Exchange(ref _lastInboundUtcTicks, DateTime.UtcNow.Ticks);
            int len = reader.AvailableBytes;
            if (len <= 0)
            {
                reader.Recycle();
                return;
            }

            byte[] copy = new byte[len];
            reader.GetBytes(copy, len);
            reader.Recycle();

            _mainThreadQueue.Enqueue(new IncomingEvent(copy));
        }

        private void DispatchPacketOnMainThread(byte[] copy)
        {
            if (copy == null || copy.Length == 0) return;

            _recvReader.SetSource(copy);
            var pktType = (PacketType)_recvReader.GetByte();

            if (pktType == PacketType.HelloHandshake)
            {
                PartnerName = _recvReader.GetString();
                PartnerGameVersion = _recvReader.GetString();
                int proto = _recvReader.GetInt();
                uint remoteEpoch = _recvReader.AvailableBytes >= 4 ? _recvReader.GetUInt() : 0;
                bool shouldFireGuestConnected = false;
                if (!IsHost && remoteEpoch != 0)
                {
                    shouldFireGuestConnected = _sessionEpoch == 0;
                    _sessionEpoch = remoteEpoch;
                }
                _logInfo($"[Net] Рукопожатие: напарник='{PartnerName}', игра='{PartnerGameVersion}', протокол=v{proto}, epoch={_sessionEpoch}");
                if (shouldFireGuestConnected)
                {
                    PartnerConnected?.Invoke();
                }
                return;
            }

            if (_recvReader.AvailableBytes < 4)
            {
                System.Threading.Interlocked.Increment(ref _stalePacketsDropped);
                return;
            }

            uint pktEpoch = _recvReader.GetUInt();
            if (!IsEpochAccepted(pktEpoch))
            {
                System.Threading.Interlocked.Increment(ref _stalePacketsDropped);
                _logWarn($"[Net] Отброшен устаревший пакет {pktType}: pktEpoch={pktEpoch}, currentEpoch={_sessionEpoch}.");
                return;
            }

            if (pktType == PacketType.SaveTransferBegin)
            {
                var meta = new SaveBundleMetadata
                {
                    CheckpointId = _recvReader.GetInt(),
                    ProfileGuid = _recvReader.GetUInt(),
                    NextActorGuid = _recvReader.GetUInt(),
                    RunSeed = _recvReader.GetInt(),
                    HostGameMode = _recvReader.GetString(),
                    Reason = _recvReader.GetString(),
                    ContentHashHex = _recvReader.GetString(),
                    FileCount = _recvReader.GetInt()
                };
                int totalChunks = _recvReader.GetInt();
                IncomingSaveAssembler.BeginCheckpoint(meta, totalChunks);
                return;
            }

            if (pktType == PacketType.SaveTransferChunk)
            {
                int cp = _recvReader.GetInt();
                int idx = _recvReader.GetInt();
                int total = _recvReader.GetInt();
                byte[] chunk = _recvReader.GetBytesWithLength();
                IncomingSaveAssembler.PushChunk(cp, idx, total, chunk);
                return;
            }

            PacketReceived?.Invoke(pktType, _recvReader);
        }

        public void OnNetworkError(IPEndPoint endPoint, SocketError socketError)
        {
            _mainThreadQueue.Enqueue(new IncomingEvent(() => _logWarn($"[Net] Ошибка сокета ({endPoint}): {socketError}")));
        }

        public void OnNetworkReceiveUnconnected(IPEndPoint remoteEndPoint, NetPacketReader reader, UnconnectedMessageType messageType)
        {
            reader.Recycle();
        }

        public void OnNetworkLatencyUpdate(NetPeer peer, int latency)
        {
            _partnerPingMs = latency;
            System.Threading.Interlocked.Exchange(ref _lastInboundUtcTicks, DateTime.UtcNow.Ticks);
        }

        public void Dispose()
        {
            Stop();
        }
    }
}
