using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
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

        private readonly int _discoveryPort;
        private UdpClient _udp;
        private readonly ConcurrentDictionary<string, DiscoveredLanRoom> _rooms =
            new ConcurrentDictionary<string, DiscoveredLanRoom>(StringComparer.OrdinalIgnoreCase);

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
            string safeName = SanitizePipe(hostName, "Хост");
            string safeVer = SanitizePipe(gameVersion, "2.04.85095");
            string safeStage = SanitizePipe(stageLabel, "В меню");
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
            try
            {
                while (_udp.Available > 0)
                {
                    IPEndPoint remote = new IPEndPoint(IPAddress.Any, 0);
                    byte[] bytes = _udp.Receive(ref remote);
                    string msg = Encoding.UTF8.GetString(bytes);

                    if (msg == ProbeMessage)
                    {
                        if (isHosting)
                        {
                            string safeName = SanitizePipe(hostName, "Хост");
                            string safeVer = SanitizePipe(gameVersion, "2.04.85095");
                            string safeStage = SanitizePipe(stageLabel, "В меню");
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
            }
            catch
            {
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
                HostName = parts[0],
                HostAddress = senderIp.ToString(),
                GamePort = port,
                GameVersion = parts[2],
                StageLabel = parts[3],
                IsRadminSubnet = IsRadminIpv4(senderIp),
                LastSeenUtc = DateTime.UtcNow
            };
            return true;
        }

        private void ParseBeacon(string body, IPAddress senderAddress)
        {
            if (TryParseBeaconPayload(body, senderAddress, out var room))
            {
                string key = $"{room.HostAddress}:{room.GamePort}";
                _rooms[key] = room;
            }
        }

        private static string SanitizePipe(string s, string fallback)
        {
            if (string.IsNullOrWhiteSpace(s)) return fallback;
            return s.Replace('|', '/').Trim();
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
