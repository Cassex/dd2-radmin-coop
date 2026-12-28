using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using Dd2RadminCoop.Core.Localization;
using Dd2RadminCoop.Core.Protocol;

namespace Dd2RadminCoop.Core.Network
{
    public sealed class DiscoveredLanRoom
    {
        public string HostName { get; set; }
        public string HostAddress { get; set; }
        public int GamePort { get; set; }
        public string GameVersion { get; set; }
        public string StageLabel { get; set; }
        public bool IsRadminSubnet { get; set; }
        public DateTime LastSeenUtc { get; set; }
    }

    public sealed class RadminLanDiscovery : IDisposable
    {
        private const string BeaconPrefix = "DD2RADMIN_ROOM|";
        private const string ProbeMessage = "DD2RADMIN_PROBE";
        private const int MaxDatagramsPerPoll = 32;
        private const int MaxDatagramBytes = 512;
        private const int MaxRoomsTotal = 64;
        private const int MaxRoomsPerIp = 2;
        private const int MaxFieldLen = 48;

        private readonly int _discoveryPort;
        private UdpClient _udp;
        private readonly ConcurrentDictionary<string, DiscoveredLanRoom> _rooms =
            new ConcurrentDictionary<string, DiscoveredLanRoom>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, DateTime> _lastProbeReplyByIp =
            new Dictionary<string, DateTime>(StringComparer.Ordinal);
        private DateTime _nextGlobalProbeReplyUtc = DateTime.MinValue;

        private List<IPEndPoint> _cachedBroadcastTargets;
        private DateTime _broadcastTargetsExpiresUtc = DateTime.MinValue;
        private DateTime _nextRoomExpiryCheckUtc = DateTime.MinValue;

        public RadminLanDiscovery(int discoveryPort = ProtocolConstants.DefaultDiscoveryPort)
        {
            _discoveryPort = discoveryPort;
        }

        public static bool IsRadminIpv4(IPAddress ip)
        {
            if (ip == null || ip.AddressFamily != AddressFamily.InterNetwork) return false;
            byte[] b = ip.GetAddressBytes();
            return b.Length == 4 && b[0] == 26;
        }

        public static List<IPAddress> GetLocalLanAddresses(out string primaryRadminIp)
        {
            primaryRadminIp = null;
            var result = new List<IPAddress>();
            try
            {
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                    var props = ni.GetIPProperties();
                    foreach (UnicastIPAddressInformation uni in props.UnicastAddresses)
                    {
                        if (uni.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        result.Add(uni.Address);
                        if (primaryRadminIp == null && IsRadminIpv4(uni.Address))
                        {
                            primaryRadminIp = uni.Address.ToString();
                        }
                    }
                }
            }
            catch
            {
                // Fallback if NIC enumeration fails on restricted setups
            }
            return result;
        }

        public static List<IPEndPoint> BuildBroadcastTargets(int discoveryPort)
        {
            var endpoints = new List<IPEndPoint>
            {
                new IPEndPoint(IPAddress.Broadcast, discoveryPort),
                new IPEndPoint(IPAddress.Loopback, discoveryPort)
            };

            string radminIp;
            foreach (IPAddress ip in GetLocalLanAddresses(out radminIp))
            {
                byte[] b = ip.GetAddressBytes();
                if (b[0] == 26)
                {
                    // Radmin VPN uses 26.0.0.0/8 virtual LAN
                    endpoints.Add(new IPEndPoint(new IPAddress(new byte[] { 26, 255, 255, 255 }), discoveryPort));
                    endpoints.Add(new IPEndPoint(new IPAddress(new byte[] { 26, b[1], b[2], 255 }), discoveryPort));
                }
                else if (b[0] == 192 && b[1] == 168)
                {
                    endpoints.Add(new IPEndPoint(new IPAddress(new byte[] { 192, 168, b[2], 255 }), discoveryPort));
                }
                else if (b[0] == 10)
                {
                    endpoints.Add(new IPEndPoint(new IPAddress(new byte[] { 10, b[1], b[2], 255 }), discoveryPort));
                }
            }

            return endpoints
                .GroupBy(e => e.Address.ToString())
                .Select(g => g.First())
                .ToList();
        }

        public void Start()
        {
            if (_udp != null) return;
            try
            {
                var sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                sock.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                sock.EnableBroadcast = true;
                try
                {
                    // Prevent Windows ICMP Port Unreachable (WSAECONNRESET 10054) from aborting Poll()
                    sock.IOControl((IOControlCode)(-1744830452), new byte[] { 0 }, null);
                }
                catch
                {
                }
                sock.Bind(new IPEndPoint(IPAddress.Any, _discoveryPort));
                _udp = new UdpClient { Client = sock, EnableBroadcast = true };
            }
            catch
            {
                // Fallback ephemeral bind for guest-only probing if port is busy
                try
                {
                    _udp = new UdpClient(0) { EnableBroadcast = true };
                }
                catch
                {
                    _udp = null;
                }
            }
        }

        private List<IPEndPoint> GetCachedBroadcastTargets(bool forceRefresh = false)
        {
            DateTime now = DateTime.UtcNow;
            if (!forceRefresh && _cachedBroadcastTargets != null && now < _broadcastTargetsExpiresUtc)
            {
                return _cachedBroadcastTargets;
            }
            _cachedBroadcastTargets = BuildBroadcastTargets(_discoveryPort);
            _broadcastTargetsExpiresUtc = now.AddSeconds(25);
            return _cachedBroadcastTargets;
        }

        public void BroadcastHostBeacon(string hostName, int gamePort, string gameVersion, string stageLabel)
        {
            if (_udp == null) return;
            string safeName = SanitizePipe(hostName, ModLoc.T("Host", "Хост"));
            string safeVer = SanitizePipe(gameVersion, "2.04.85095");
            string safeStage = SanitizePipe(stageLabel, ModLoc.T("In Menu", "В меню"));
            byte[] payload = Encoding.UTF8.GetBytes($"{BeaconPrefix}{safeName}|{gamePort}|{safeVer}|{safeStage}");

            foreach (IPEndPoint ep in GetCachedBroadcastTargets())
            {
                try
                {
                    _udp.Send(payload, payload.Length, ep);
                }
                catch
                {
                    // Ignore unreachable broadcast interfaces
                }
            }
        }

        public void SendGuestProbe()
        {
            if (_udp == null) return;
            byte[] payload = Encoding.UTF8.GetBytes(ProbeMessage);
            foreach (IPEndPoint ep in GetCachedBroadcastTargets(forceRefresh: true))
            {
                try
                {
                    _udp.Send(payload, payload.Length, ep);
                }
                catch
                {
                }
            }
        }

        public void Poll(bool isHosting, string hostName, int hostGamePort, string gameVersion, string stageLabel)
        {
            if (_udp == null) return;
            int processed = 0;
            while (_udp.Available > 0 && processed < MaxDatagramsPerPoll)
            {
                processed++;
                try
                {
                    IPEndPoint remote = new IPEndPoint(IPAddress.Any, 0);
                    byte[] bytes = _udp.Receive(ref remote);
                    if (bytes == null || bytes.Length == 0 || bytes.Length > MaxDatagramBytes) continue;
                    string msg = Encoding.UTF8.GetString(bytes);

                    if (msg == ProbeMessage)
                    {
                        if (isHosting && CanSendProbeReply(remote.Address))
                        {
                            string safeName = SanitizePipe(hostName, ModLoc.T("Host", "Хост"));
                            string safeVer = SanitizePipe(gameVersion, "2.04.85095");
                            string safeStage = SanitizePipe(stageLabel, ModLoc.T("In Menu", "В меню"));
                            byte[] reply = Encoding.UTF8.GetBytes($"{BeaconPrefix}{safeName}|{hostGamePort}|{safeVer}|{safeStage}");
                            _udp.Send(reply, reply.Length, remote);
                        }
                    }
                    else if (msg.StartsWith(BeaconPrefix, StringComparison.Ordinal))
                    {
                        if (!isHosting)
                        {
                            ParseBeacon(msg.Substring(BeaconPrefix.Length), remote.Address);
                        }
                    }
                }
                catch
                {
                }
            }

            // Expire rooms silent for > 8 seconds (throttled to 1 Hz, zero alloc when empty)
            if (!_rooms.IsEmpty)
            {
                DateTime now = DateTime.UtcNow;
                if (now >= _nextRoomExpiryCheckUtc)
                {
                    _nextRoomExpiryCheckUtc = now.AddSeconds(1);
                    DateTime cutoff = now.AddSeconds(-8);
                    foreach (var kv in _rooms)
                    {
                        if (kv.Value.LastSeenUtc < cutoff)
                        {
                            _rooms.TryRemove(kv.Key, out _);
                        }
                    }
                }
            }
        }

        public IReadOnlyList<DiscoveredLanRoom> GetActiveRooms()
        {
            return _rooms.Values
                .OrderByDescending(r => r.IsRadminSubnet)
                .ThenBy(r => r.HostName, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        public static bool TryParseBeaconPayload(string payloadWithoutPrefix, IPAddress senderIp, out DiscoveredLanRoom room)
        {
            room = null;
            if (string.IsNullOrWhiteSpace(payloadWithoutPrefix) || senderIp == null) return false;
            string[] parts = payloadWithoutPrefix.Split('|');
            if (parts.Length < 4) return false;
            if (!int.TryParse(parts[1], out int port) || port <= 0 || port > 65535) return false;

            room = new DiscoveredLanRoom
            {
                HostName = SanitizePipe(parts[0], ModLoc.T("Host", "Хост")),
                HostAddress = senderIp.ToString(),
                GamePort = port,
                GameVersion = SanitizePipe(parts[2], string.Empty),
                StageLabel = SanitizePipe(parts[3], string.Empty),
                IsRadminSubnet = IsRadminIpv4(senderIp),
                LastSeenUtc = DateTime.UtcNow
            };
            return true;
        }

        private bool CanSendProbeReply(IPAddress remoteIp)
        {
            DateTime now = DateTime.UtcNow;
            if (now < _nextGlobalProbeReplyUtc) return false;

            string ipStr = remoteIp?.ToString() ?? string.Empty;
            if (_lastProbeReplyByIp.TryGetValue(ipStr, out DateTime nextAllowed) && now < nextAllowed)
            {
                return false;
            }
            if (_lastProbeReplyByIp.Count > 128)
            {
                _lastProbeReplyByIp.Clear();
            }
            _lastProbeReplyByIp[ipStr] = now.AddSeconds(1);
            _nextGlobalProbeReplyUtc = now.AddMilliseconds(100);
            return true;
        }

        private void ParseBeacon(string body, IPAddress senderAddress)
        {
            if (TryParseBeaconPayload(body, senderAddress, out var room))
            {
                string key = $"{room.HostAddress}:{room.GamePort}";
                if (!_rooms.ContainsKey(key))
                {
                    if (_rooms.Count >= MaxRoomsTotal) return;
                    int sameIpCount = 0;
                    foreach (var existing in _rooms.Values)
                    {
                        if (string.Equals(existing.HostAddress, room.HostAddress, StringComparison.Ordinal))
                        {
                            sameIpCount++;
                            if (sameIpCount >= MaxRoomsPerIp) return;
                        }
                    }
                }
                _rooms[key] = room;
            }
        }

        private static string SanitizePipe(string s, string fallback)
        {
            if (string.IsNullOrWhiteSpace(s)) return fallback;
            var sb = new StringBuilder(Math.Min(s.Length, MaxFieldLen));
            for (int i = 0; i < s.Length && sb.Length < MaxFieldLen; i++)
            {
                char c = s[i];
                if (c < 0x20 || c == '<' || c == '>') continue;
                sb.Append(c == '|' ? '/' : c);
            }
            string clean = sb.ToString().Trim();
            return string.IsNullOrEmpty(clean) ? fallback : clean;
        }

        public void Dispose()
        {
            try
            {
                _udp?.Close();
            }
            catch
            {
            }
            _udp = null;
        }
    }
}
