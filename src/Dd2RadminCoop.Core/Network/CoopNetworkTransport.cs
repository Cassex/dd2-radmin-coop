using System;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using LiteNetLib;
using LiteNetLib.Utils;
using Dd2RadminCoop.Core.Domain;
using Dd2RadminCoop.Core.Localization;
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
            public readonly NetPeer Peer;
            public readonly byte[] Payload;
            public readonly Action Callback;

            public IncomingEvent(NetPeer peer, byte[] payload)
            {
                Kind = IncomingEventKind.Packet;
                Peer = peer;
                Payload = payload;
                Callback = null;
            }

            public IncomingEvent(Action callback)
            {
                Kind = IncomingEventKind.Callback;
                Peer = null;
                Payload = null;
                Callback = callback;
            }
        }

        private readonly struct IncomingCoachPacket
        {
            public readonly CoachTransformPacket Packet;
            public readonly double ReceiveTimeSec;

            public IncomingCoachPacket(CoachTransformPacket packet, double receiveTimeSec)
            {
                Packet = packet;
                ReceiveTimeSec = receiveTimeSec;
            }
        }

        private readonly ConcurrentQueue<IncomingEvent> _mainThreadQueue = new ConcurrentQueue<IncomingEvent>();
        private readonly ConcurrentQueue<IncomingCoachPacket> _coachPacketQueue = new ConcurrentQueue<IncomingCoachPacket>();
        private readonly object _sendLock = new object();
        private readonly NetDataWriter _sendWriter = new NetDataWriter(true, 256);
        private readonly NetDataReader _recvReader = new NetDataReader();
        private NetManager _net;
        private NetPeer _partnerPeer;
        private NetPeer _pendingAcceptedPeer;
        private readonly Action<string> _logInfo;
        private readonly Action<string> _logWarn;
        private volatile int _partnerPingMs;
        private long _lastInboundUtcTicks;
        private int _appliedSimLatency = -1;
        private int _appliedSimLoss = -1;
        private volatile uint _sessionEpoch;
        private bool _hostHandshakeCompleted;
        private long _stalePacketsDropped;
        private string _partnerIpAddress = string.Empty;
        private static readonly RNGCryptoServiceProvider EpochRng = new RNGCryptoServiceProvider();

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
        public string PartnerName { get; private set; } = "Partner";
        public string PartnerGameVersion { get; private set; } = string.Empty;
        public string LocalPlayerName { get; set; } = "Player";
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
                _logWarn(ModLoc.T(
                    $"[Net] Failed to open UDP port {port}.",
                    $"[Net] Не удалось открыть UDP-порт {port}."));
                _net = null;
                return false;
            }

            Role = TransportRole.Hosting;
            _logInfo(ModLoc.T(
                $"[Net] Host started on UDP port {_net.LocalPort}.",
                $"[Net] Хост запущен на UDP-порту {_net.LocalPort}."));
            return true;
        }

        public bool ConnectToHost(string hostAddress, int port = ProtocolConstants.DefaultGamePort)
        {
            if (string.IsNullOrWhiteSpace(hostAddress)) return false;
            Stop();

            _net = CreateNetManager();
            if (!_net.Start())
            {
                _logWarn(ModLoc.T(
                    "[Net] Failed to initialize LiteNetLib client socket.",
                    "[Net] Не удалось инициализировать клиентский сокет LiteNetLib."));
                _net = null;
                return false;
            }

            Role = TransportRole.Connecting;
            var reqWriter = new NetDataWriter();
            reqWriter.Put(ProtocolConstants.ConnectionKey);
            reqWriter.Put(ProtocolConstants.ProtocolVersion);
            reqWriter.Put(LocalPlayerName ?? ModLoc.T("Guest", "Гость"));
            reqWriter.Put(LocalGameVersion ?? "2.04.85095");

            try
            {
                _net.Connect(hostAddress.Trim(), port, reqWriter);
                _logInfo(ModLoc.T(
                    $"[Net] Connecting to host {hostAddress}:{port}...",
                    $"[Net] Подключение к хосту {hostAddress}:{port}..."));
                return true;
            }
            catch (Exception ex)
            {
                _logWarn(ModLoc.T(
                    $"[Net] Failed to connect to {hostAddress}:{port}: {ex.Message}",
                    $"[Net] Ошибка подключения к {hostAddress}:{port}: {ex.Message}"));
                Stop();
                return false;
            }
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
                        var leaveWriter = new NetDataWriter();
                        leaveWriter.Put(gracefulReason);
                        _partnerPeer?.Disconnect(leaveWriter);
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
            _pendingAcceptedPeer = null;
            _hostHandshakeCompleted = false;
            _partnerIpAddress = string.Empty;
            _partnerPingMs = 0;
            _sessionEpoch = 0;
            System.Threading.Interlocked.Exchange(ref _lastInboundUtcTicks, 0);
            _appliedSimLatency = -1;
            _appliedSimLoss = -1;
            Role = TransportRole.Offline;
            IncomingSaveAssembler.Reset();
            while (_mainThreadQueue.TryDequeue(out _)) { }
            while (_coachPacketQueue.TryDequeue(out _)) { }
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
                        DispatchPacketOnMainThread(ev.Peer, ev.Payload);
                    }
                    else
                    {
                        ev.Callback?.Invoke();
                    }
                }
                catch (Exception ex)
                {
                    _logWarn(ModLoc.T(
                        $"[Net] Packet processing error: {ex}",
                        $"[Net] Ошибка при обработке пакета: {ex}"));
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
            _net?.TriggerUpdate();
        }

        /// <summary>
        /// Polls LiteNetLib socket events (without dispatching unrelated gameplay/UI packets)
        /// and drains all incoming stagecoach telemetry packets with their exact monotonic receive timestamps.
        /// Safe to call directly from Unity FixedUpdate so low render FPS never starves stagecoach smoothing.
        /// </summary>
        public void DrainCoachPackets(Action<CoachTransformPacket, double> onPacket)
        {
            if (_net != null)
            {
                if (_appliedSimLatency != SimulatedLatencyMs || _appliedSimLoss != SimulatedPacketLossPercent)
                {
                    ApplySimulationSettings();
                }
                _net.PollEvents();
            }

            if (onPacket == null)
            {
                while (_coachPacketQueue.TryDequeue(out _)) { }
                return;
            }

            while (_coachPacketQueue.TryDequeue(out var item))
            {
                onPacket(item.Packet, item.ReceiveTimeSec);
            }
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

            _logInfo(ModLoc.T(
                $"[Net] Sent checkpoint #{meta.CheckpointId} ({compressedArchive.Length} bytes compressed, {chunks.Count} chunks).",
                $"[Net] Отправлен чекпоинт #{meta.CheckpointId} ({compressedArchive.Length} байт в сжатом виде, {chunks.Count} частей)."));
        }

        public bool IsEpochAccepted(uint packetEpoch)
        {
            uint expected = _sessionEpoch;
            return expected != 0 && packetEpoch == expected;
        }

        private static uint GenerateNonZeroRandomEpoch()
        {
            byte[] buf = new byte[4];
            uint val = 0;
            while (val == 0)
            {
                EpochRng.GetBytes(buf);
                val = BitConverter.ToUInt32(buf, 0);
            }
            return val;
        }

        private static bool IsHostOnlyPacket(PacketType type)
        {
            return type == PacketType.SaveTransferBegin
                || type == PacketType.SaveTransferChunk
                || type == PacketType.HeroOwnershipSync
                || type == PacketType.VoteResolved
                || type == PacketType.DevCleanReloadNotice
                || type == PacketType.DevTriggerEvent
                || type == PacketType.SceneTransitionCommit;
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
                UpdateTime = 5,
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
                    mismatch.Put(ModLoc.T(
                        "Incompatible mod protocol version.",
                        "Несовместимая версия протокола мода."));
                    request.Reject(mismatch);
                    return;
                }

                string normalizedName = SanitizeDisplayName(guestName, ModLoc.T("Guest", "Гость"));
                string reqIp = request.RemoteEndPoint?.Address?.ToString() ?? string.Empty;

                if (IsPartnerConnected || _pendingAcceptedPeer != null)
                {
                    bool sameIp = !string.IsNullOrEmpty(reqIp) && string.Equals(_partnerIpAddress, reqIp, StringComparison.Ordinal);
                    bool samePlayer = string.Equals(PartnerName, normalizedName, StringComparison.OrdinalIgnoreCase);
                    bool oldPeerStale = SecondsSinceLastPartnerSignal >= 6.0;

                    if (sameIp && (samePlayer || oldPeerStale))
                    {
                        var stalePeer = _partnerPeer ?? _pendingAcceptedPeer;
                        _partnerPeer = null;
                        _pendingAcceptedPeer = null;
                        _hostHandshakeCompleted = false;
                        _partnerIpAddress = string.Empty;
                        IncomingSaveAssembler.Reset();
                        _logWarn(ModLoc.T(
                            $"[Net] Replacing stale peer ({stalePeer?.Address}:{stalePeer?.Port}) from same IP with new connection '{normalizedName}' ({reqIp}).",
                            $"[Net] Замещение подвисшего подключения ({stalePeer?.Address}:{stalePeer?.Port}) с того же IP новым подключением '{normalizedName}' ({reqIp})."));
                        if (stalePeer != null)
                        {
                            try
                            {
                                var replaced = new NetDataWriter();
                                replaced.Put(ModLoc.T(
                                    "Connection replaced by reconnect.",
                                    "Подключение замещено переподключением."));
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
                        busy.Put(ModLoc.T(
                            "Room is already full (max 2 players).",
                            "Комната уже занята (максимум 2 игрока)."));
                        request.Reject(busy);
                        return;
                    }
                }

                PartnerName = normalizedName;
                PartnerGameVersion = guestVer ?? string.Empty;
                _partnerIpAddress = reqIp;
                _pendingAcceptedPeer = request.Accept();
            }
            catch
            {
                request.Reject();
            }
        }

        public void OnPeerConnected(NetPeer peer)
        {
            if (Role == TransportRole.Hosting && _pendingAcceptedPeer != null && !ReferenceEquals(peer, _pendingAcceptedPeer))
            {
                try { peer.Disconnect(); } catch { }
                return;
            }
            System.Threading.Interlocked.Exchange(ref _lastInboundUtcTicks, DateTime.UtcNow.Ticks);
            _mainThreadQueue.Enqueue(new IncomingEvent(() =>
            {
                if (Role == TransportRole.Hosting && _partnerPeer != null && !ReferenceEquals(_partnerPeer, peer))
                {
                    try { peer.Disconnect(); } catch { }
                    return;
                }
                _pendingAcceptedPeer = null;
                _partnerPeer = peer;
                _partnerIpAddress = peer.Address != null ? peer.Address.ToString() : string.Empty;
                _hostHandshakeCompleted = false;
                IncomingSaveAssembler.Reset();
                while (_coachPacketQueue.TryDequeue(out _)) { }

                if (Role == TransportRole.Hosting)
                {
                    uint prevEpoch = _sessionEpoch;
                    uint nextEpoch = GenerateNonZeroRandomEpoch();
                    if (nextEpoch == prevEpoch)
                    {
                        nextEpoch = (nextEpoch ^ 0x9E3779B9u);
                        if (nextEpoch == 0u) nextEpoch = 1u;
                    }
                    _sessionEpoch = nextEpoch;

                    SendReliable(PacketType.HelloHandshake, w =>
                    {
                        w.Put(LocalPlayerName ?? ModLoc.T("Player", "Игрок"));
                        w.Put(LocalGameVersion ?? "2.04.85095");
                        w.Put(ProtocolConstants.ProtocolVersion);
                        w.Put(_sessionEpoch);
                    });

                    _logInfo(ModLoc.T(
                        $"[Net] Partner connected ({peer.Address}:{peer.Port}), epoch={_sessionEpoch}.",
                        $"[Net] Подключён напарник ({peer.Address}:{peer.Port}), epoch={_sessionEpoch}."));
                    PartnerConnected?.Invoke();
                }
                else if (Role == TransportRole.Connecting)
                {
                    Role = TransportRole.ConnectedGuest;
                    _sessionEpoch = 0;

                    SendReliable(PacketType.HelloHandshake, w =>
                    {
                        w.Put(LocalPlayerName ?? ModLoc.T("Player", "Игрок"));
                        w.Put(LocalGameVersion ?? "2.04.85095");
                        w.Put(ProtocolConstants.ProtocolVersion);
                        w.Put(0u);
                    });

                    _logInfo(ModLoc.T(
                        $"[Net] Transport connected to host ({peer.Address}:{peer.Port}), awaiting SessionEpoch...",
                        $"[Net] Транспорт подключён к хосту ({peer.Address}:{peer.Port}), ожидаю SessionEpoch..."));
                }
            }));
        }

        public void OnPeerDisconnected(NetPeer peer, DisconnectInfo disconnectInfo)
        {
            string reason = disconnectInfo.Reason.ToString();
            try
            {
                if (disconnectInfo.AdditionalData != null && disconnectInfo.AdditionalData.AvailableBytes > 0)
                {
                    string extra = disconnectInfo.AdditionalData.GetString();
                    if (!string.IsNullOrWhiteSpace(extra)) reason = $"{reason}: {extra}";
                }
            }
            catch
            {
            }
            finally
            {
                disconnectInfo.AdditionalData?.Recycle();
            }

            _mainThreadQueue.Enqueue(new IncomingEvent(() =>
            {
                if (ReferenceEquals(_pendingAcceptedPeer, peer))
                {
                    _pendingAcceptedPeer = null;
                }
                if (ReferenceEquals(_partnerPeer, peer) || (Role == TransportRole.Connecting && _partnerPeer == null))
                {
                    _partnerPeer = null;
                    _partnerIpAddress = string.Empty;
                    _partnerPingMs = 0;
                    _sessionEpoch = 0;
                    _hostHandshakeCompleted = false;
                    IncomingSaveAssembler.Reset();
                    while (_coachPacketQueue.TryDequeue(out _)) { }
                    if (Role == TransportRole.Connecting || Role == TransportRole.ConnectedGuest)
                    {
                        Role = TransportRole.Offline;
                    }
                    _logWarn(ModLoc.T(
                        $"[Net] Partner disconnected ({reason}).",
                        $"[Net] Соединение с напарником разорвано ({reason})."));
                    PartnerDisconnected?.Invoke(reason);
                }
                else
                {
                    _logInfo(ModLoc.T(
                        $"[Net] Ignoring disconnect of already replaced peer ({peer?.Address}:{peer?.Port}): {reason}.",
                        $"[Net] Игнорирую отключение уже замещённого пира ({peer?.Address}:{peer?.Port}): {reason}."));
                }
            }));
        }

        public void OnNetworkReceive(NetPeer peer, NetPacketReader reader, byte channelNumber, DeliveryMethod deliveryMethod)
        {
            if (_partnerPeer != null && !ReferenceEquals(peer, _partnerPeer))
            {
                reader.Recycle();
                return;
            }
            System.Threading.Interlocked.Exchange(ref _lastInboundUtcTicks, DateTime.UtcNow.Ticks);
            int len = reader.AvailableBytes;
            if (len <= 0)
            {
                reader.Recycle();
                return;
            }

            // Fast-path stagecoach telemetry directly into the dedicated FixedUpdate queue (zero byte[] allocation)
            if (channelNumber == ProtocolConstants.ChannelCoachSequenced
                && _partnerPeer != null
                && ReferenceEquals(peer, _partnerPeer)
                && len >= 66
                && reader.RawData != null
                && reader.Position < reader.RawDataSize
                && reader.RawData[reader.Position] == (byte)PacketType.CoachTransformStream)
            {
                try
                {
                    reader.GetByte(); // PacketType.CoachTransformStream
                    uint pktEpoch = reader.GetUInt();
                    if (IsEpochAccepted(pktEpoch))
                    {
                        var coachPkt = CoachTransformPacket.Read(reader);
                        _coachPacketQueue.Enqueue(new IncomingCoachPacket(coachPkt, CoachMotionSmoother.GetMonotonicSeconds()));
                    }
                    else
                    {
                        System.Threading.Interlocked.Increment(ref _stalePacketsDropped);
                    }
                }
                catch
                {
                }
                reader.Recycle();
                return;
            }

            byte[] copy = new byte[len];
            reader.GetBytes(copy, len);
            reader.Recycle();

            _mainThreadQueue.Enqueue(new IncomingEvent(peer, copy));
        }

        private void DispatchPacketOnMainThread(NetPeer peer, byte[] copy)
        {
            if (copy == null || copy.Length == 0) return;
            if (!ReferenceEquals(peer, _partnerPeer))
            {
                System.Threading.Interlocked.Increment(ref _stalePacketsDropped);
                return;
            }

            _recvReader.SetSource(copy);
            var pktType = (PacketType)_recvReader.GetByte();

            if (pktType == PacketType.HelloHandshake)
            {
                if (IsHost && _hostHandshakeCompleted)
                {
                    System.Threading.Interlocked.Increment(ref _stalePacketsDropped);
                    return;
                }
                if (!IsHost && _sessionEpoch != 0)
                {
                    System.Threading.Interlocked.Increment(ref _stalePacketsDropped);
                    return;
                }

                string incomingName = _recvReader.GetString();
                string incomingVer = _recvReader.GetString();
                int proto = _recvReader.GetInt();
                uint remoteEpoch = _recvReader.AvailableBytes >= 4 ? _recvReader.GetUInt() : 0;

                if (proto != ProtocolConstants.ProtocolVersion)
                {
                    _logWarn(ModLoc.T(
                        $"[Net] Incompatible protocol version in handshake: v{proto} != v{ProtocolConstants.ProtocolVersion}.",
                        $"[Net] Несовместимая версия протокола в рукопожатии: v{proto} != v{ProtocolConstants.ProtocolVersion}."));
                    try { peer?.Disconnect(); } catch { }
                    return;
                }

                PartnerName = SanitizeDisplayName(incomingName, ModLoc.T("Partner", "Напарник"));
                PartnerGameVersion = SanitizeDisplayName(incomingVer, string.Empty);

                bool shouldFireGuestConnected = false;
                if (IsHost)
                {
                    _hostHandshakeCompleted = true;
                }
                else if (remoteEpoch != 0)
                {
                    shouldFireGuestConnected = _sessionEpoch == 0;
                    _sessionEpoch = remoteEpoch;
                }
                _logInfo(ModLoc.T(
                    $"[Net] Handshake: partner='{PartnerName}', game='{PartnerGameVersion}', protocol=v{proto}, epoch={_sessionEpoch}",
                    $"[Net] Рукопожатие: напарник='{PartnerName}', игра='{PartnerGameVersion}', протокол=v{proto}, epoch={_sessionEpoch}"));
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
                _logWarn(ModLoc.T(
                    $"[Net] Dropped stale packet {pktType}: pktEpoch={pktEpoch}, currentEpoch={_sessionEpoch}.",
                    $"[Net] Отброшен устаревший пакет {pktType}: pktEpoch={pktEpoch}, currentEpoch={_sessionEpoch}."));
                return;
            }

            if (IsHost && IsHostOnlyPacket(pktType))
            {
                System.Threading.Interlocked.Increment(ref _stalePacketsDropped);
                _logWarn(ModLoc.T(
                    $"[Net] Dropped Host-only packet {pktType} from Guest.",
                    $"[Net] Отброшен Host-only пакет {pktType} от Гостя."));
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
            _mainThreadQueue.Enqueue(new IncomingEvent(() => _logWarn(ModLoc.T(
                $"[Net] Socket error ({endPoint}): {socketError}",
                $"[Net] Ошибка сокета ({endPoint}): {socketError}"))));
        }

        public void OnNetworkReceiveUnconnected(IPEndPoint remoteEndPoint, NetPacketReader reader, UnconnectedMessageType messageType)
        {
            reader.Recycle();
        }

        public void OnNetworkLatencyUpdate(NetPeer peer, int latency)
        {
            if (_partnerPeer == null || !ReferenceEquals(peer, _partnerPeer)) return;
            _partnerPingMs = latency;
            System.Threading.Interlocked.Exchange(ref _lastInboundUtcTicks, DateTime.UtcNow.Ticks);
        }

        private static string SanitizeDisplayName(string raw, string fallback)
        {
            if (string.IsNullOrWhiteSpace(raw)) return fallback;
            string s = raw.Replace("<", "").Replace(">", "").Replace("\r", "").Replace("\n", "").Trim();
            if (s.Length > 32) s = s.Substring(0, 32).Trim();
            return string.IsNullOrEmpty(s) ? fallback : s;
        }

        public void Dispose()
        {
            Stop();
        }
    }
}
