using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using LiteNetLib.Utils;

namespace Dd2RadminCoop.Core.Domain
{
    public sealed class HeroOwnershipRegistry
    {
        private readonly Dictionary<uint, byte> _ownersByGuid = new Dictionary<uint, byte>();

        public IReadOnlyDictionary<uint, byte> Map => _ownersByGuid;

        public void Clear()
        {
            _ownersByGuid.Clear();
        }

        public void SetOwner(uint actorGuid, byte ownerPeerId)
        {
            if (actorGuid == 0) return;
            _ownersByGuid[actorGuid] = ownerPeerId <= SessionRules.GuestPeerId
                ? ownerPeerId
                : SessionRules.HostPeerId;
        }

        public void AssignFromPartyOrder(IReadOnlyList<uint> partyActorGuids, SessionRules rules)
        {
            if (partyActorGuids == null) throw new ArgumentNullException(nameof(partyActorGuids));
            if (rules == null) throw new ArgumentNullException(nameof(rules));

            rules.Normalize();
            _ownersByGuid.Clear();
            for (int i = 0; i < partyActorGuids.Count; i++)
            {
                uint guid = partyActorGuids[i];
                if (guid == 0) continue;
                _ownersByGuid[guid] = rules.GetSlotOwner(i);
            }
        }

        public bool TryGetOwner(uint actorGuid, out byte ownerPeerId)
        {
            return _ownersByGuid.TryGetValue(actorGuid, out ownerPeerId);
        }

        public byte GetOwnerOrDefault(uint actorGuid, byte fallback = SessionRules.HostPeerId)
        {
            return _ownersByGuid.TryGetValue(actorGuid, out byte owner) ? owner : fallback;
        }

        public bool CanControlHero(byte actingPeerId, uint actorGuid, SessionRules rules, bool partnerConnected)
        {
            if (!partnerConnected && actingPeerId == SessionRules.HostPeerId)
            {
                return true;
            }

            byte owner = GetOwnerOrDefault(actorGuid, SessionRules.HostPeerId);
            if (owner == actingPeerId)
            {
                return true;
            }

            if (rules == null)
            {
                return false;
            }

            if (owner == SessionRules.HostPeerId && actingPeerId == SessionRules.GuestPeerId && rules.HostAfkDelegated)
            {
                return true;
            }

            if (owner == SessionRules.GuestPeerId && actingPeerId == SessionRules.HostPeerId && rules.GuestAfkDelegated)
            {
                return true;
            }

            return false;
        }

        public void Write(NetDataWriter writer)
        {
            var entries = _ownersByGuid.OrderBy(kv => kv.Key).ToArray();
            writer.Put((ushort)entries.Length);
            foreach (var kv in entries)
            {
                writer.Put(kv.Key);
                writer.Put(kv.Value);
            }
        }

        public void Read(NetDataReader reader)
        {
            _ownersByGuid.Clear();
            ushort count = reader.GetUShort();
            for (int i = 0; i < count; i++)
            {
                uint guid = reader.GetUInt();
                byte owner = reader.GetByte();
                if (guid != 0)
                {
                    _ownersByGuid[guid] = owner;
                }
            }
        }

        public string FormatCompact()
        {
            var sb = new StringBuilder();
            bool first = true;
            foreach (var kv in _ownersByGuid.OrderBy(k => k.Key))
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append(kv.Key).Append(':').Append(kv.Value == SessionRules.GuestPeerId ? 'G' : 'H');
            }
            return sb.ToString();
        }
    }
}
