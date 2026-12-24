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
        public int Revision { get; private set; }

        public void Clear()
        {
            if (_ownersByGuid.Count > 0)
            {
                _ownersByGuid.Clear();
                Revision++;
            }
        }

        public void SetOwner(uint actorGuid, byte ownerPeerId)
        {
            if (actorGuid == 0) return;
            byte normalized = ownerPeerId <= SessionRules.GuestPeerId
                ? ownerPeerId
                : SessionRules.HostPeerId;
            if (!_ownersByGuid.TryGetValue(actorGuid, out byte existing) || existing != normalized)
            {
                _ownersByGuid[actorGuid] = normalized;
                Revision++;
            }
        }

        /// <summary>
        /// Returns the valid inclusive range [minGuest, maxGuest] of heroes controlled by Guest
        /// for a given active party size while enforcing strict 2+2 for a full 4-hero party.
        /// </summary>
        public static void GetAllowedGuestCountRange(int partyCount, out int minGuest, out int maxGuest)
        {
            if (partyCount <= 0)
            {
                minGuest = 0;
                maxGuest = 0;
            }
            else if (partyCount == 1)
            {
                minGuest = 0;
                maxGuest = 1;
            }
            else if (partyCount == 2)
            {
                minGuest = 1;
                maxGuest = 1;
            }
            else if (partyCount == 3)
            {
                // When 1 hero fell from 2+2, one player has 2 surviving heroes and the other has 1.
                minGuest = 1;
                maxGuest = 2;
            }
            else
            {
                // Full 4-hero party: strictly 2 for Host + 2 for Guest.
                minGuest = 2;
                maxGuest = 2;
            }
        }

        /// <summary>
        /// Reconciles ownership with the current active party GUIDs without disturbing existing hero owners.
        /// Removes departed/dead heroes, preserves surviving heroes regardless of party rank order,
        /// applies optional persisted hints for newly encountered heroes, and enforces strict 2+2 balance.
        /// Returns true if the ownership map changed.
        /// </summary>
        public bool ReconcileWithParty(
            IReadOnlyList<uint> activePartyGuids,
            IReadOnlyDictionary<uint, byte> savedHints = null)
        {
            var distinctActive = ExtractValidDistinctGuids(activePartyGuids);
            if (distinctActive.Count == 0)
            {
                if (_ownersByGuid.Count == 0) return false;
                _ownersByGuid.Clear();
                Revision++;
                return true;
            }

            var next = new Dictionary<uint, byte>(distinctActive.Count);
            var unassigned = new List<uint>();

            // 1. Preserve existing owners first (immune to reordering / checkpoints / deaths).
            foreach (uint guid in distinctActive)
            {
                if (_ownersByGuid.TryGetValue(guid, out byte existingOwner))
                {
                    next[guid] = NormalizeOwner(existingOwner);
                }
                else if (savedHints != null && savedHints.TryGetValue(guid, out byte hintedOwner))
                {
                    next[guid] = NormalizeOwner(hintedOwner);
                }
                else
                {
                    unassigned.Add(guid);
                }
            }

            // 2. Assign newly joined heroes (e.g. Crossroads pick or Inn replacement) to fill 2+2.
            int targetGuest = Math.Min(2, distinctActive.Count / 2);
            int targetHost = distinctActive.Count - targetGuest;
            int hostCount = next.Values.Count(v => v == SessionRules.HostPeerId);
            int guestCount = next.Values.Count(v => v == SessionRules.GuestPeerId);

            foreach (uint guid in unassigned)
            {
                if (hostCount < targetHost)
                {
                    next[guid] = SessionRules.HostPeerId;
                    hostCount++;
                }
                else
                {
                    next[guid] = SessionRules.GuestPeerId;
                    guestCount++;
                }
            }

            // 3. Enforce strict allowed range (strictly 2+2 for 4 heroes).
            GetAllowedGuestCountRange(distinctActive.Count, out int minGuest, out int maxGuest);

            if (guestCount > maxGuest)
            {
                for (int i = distinctActive.Count - 1; i >= 0 && guestCount > maxGuest; i--)
                {
                    uint guid = distinctActive[i];
                    if (next[guid] == SessionRules.GuestPeerId)
                    {
                        next[guid] = SessionRules.HostPeerId;
                        guestCount--;
                    }
                }
            }
            else if (guestCount < minGuest)
            {
                for (int i = distinctActive.Count - 1; i >= 0 && guestCount < minGuest; i--)
                {
                    uint guid = distinctActive[i];
                    if (next[guid] == SessionRules.HostPeerId)
                    {
                        next[guid] = SessionRules.GuestPeerId;
                        guestCount++;
                    }
                }
            }

            if (MapsEqual(_ownersByGuid, next))
            {
                return false;
            }

            _ownersByGuid.Clear();
            foreach (var kv in next)
            {
                _ownersByGuid[kv.Key] = kv.Value;
            }
            Revision++;
            return true;
        }

        /// <summary>
        /// Explicitly assigns which active party heroes belong to Guest (remaining belong to Host).
        /// Enforces strict 2+2 for 4-hero parties (and valid range for smaller parties).
        /// </summary>
        public bool TrySetGuestHeroes(IReadOnlyList<uint> activePartyGuids, IReadOnlyCollection<uint> guestGuids)
        {
            var distinctActive = ExtractValidDistinctGuids(activePartyGuids);
            if (distinctActive.Count == 0) return false;

            var activeSet = new HashSet<uint>(distinctActive);
            var validGuestSet = new HashSet<uint>();
            if (guestGuids != null)
            {
                foreach (uint guid in guestGuids)
                {
                    if (guid != 0 && activeSet.Contains(guid))
                    {
                        validGuestSet.Add(guid);
                    }
                }
            }

            GetAllowedGuestCountRange(distinctActive.Count, out int minGuest, out int maxGuest);
            if (validGuestSet.Count < minGuest || validGuestSet.Count > maxGuest)
            {
                return false;
            }

            var next = new Dictionary<uint, byte>(distinctActive.Count);
            foreach (uint guid in distinctActive)
            {
                next[guid] = validGuestSet.Contains(guid)
                    ? SessionRules.GuestPeerId
                    : SessionRules.HostPeerId;
            }

            if (!MapsEqual(_ownersByGuid, next))
            {
                _ownersByGuid.Clear();
                foreach (var kv in next)
                {
                    _ownersByGuid[kv.Key] = kv.Value;
                }
                Revision++;
            }

            return true;
        }

        /// <summary>
        /// Swaps Host and Guest ownership for all active party heroes.
        /// </summary>
        public bool TrySwapAllOwners(IReadOnlyList<uint> activePartyGuids)
        {
            var distinctActive = ExtractValidDistinctGuids(activePartyGuids);
            if (distinctActive.Count == 0) return false;

            ReconcileWithParty(distinctActive);
            var nextGuest = new List<uint>();
            foreach (uint guid in distinctActive)
            {
                if (GetOwnerOrDefault(guid, SessionRules.HostPeerId) == SessionRules.HostPeerId)
                {
                    nextGuest.Add(guid);
                }
            }

            return TrySetGuestHeroes(distinctActive, nextGuest);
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
            Revision++;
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

        public string SerializeHints()
        {
            if (_ownersByGuid.Count == 0) return string.Empty;
            var sb = new StringBuilder();
            bool first = true;
            foreach (var kv in _ownersByGuid.OrderBy(k => k.Key))
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append(kv.Key).Append(':').Append(kv.Value);
            }
            return sb.ToString();
        }

        public static Dictionary<uint, byte> ParseHints(string raw)
        {
            var result = new Dictionary<uint, byte>();
            if (string.IsNullOrWhiteSpace(raw)) return result;

            string[] parts = raw.Split(',', ';', ' ');
            foreach (string part in parts)
            {
                if (string.IsNullOrWhiteSpace(part)) continue;
                int sep = part.IndexOf(':');
                if (sep <= 0 || sep >= part.Length - 1) continue;

                string guidStr = part.Substring(0, sep).Trim();
                string ownerStr = part.Substring(sep + 1).Trim();
                if (!uint.TryParse(guidStr, out uint guid) || guid == 0) continue;

                if (ownerStr == "1" || ownerStr.Equals("G", StringComparison.OrdinalIgnoreCase))
                {
                    result[guid] = SessionRules.GuestPeerId;
                }
                else if (ownerStr == "0" || ownerStr.Equals("H", StringComparison.OrdinalIgnoreCase))
                {
                    result[guid] = SessionRules.HostPeerId;
                }
            }
            return result;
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

        public bool Read(NetDataReader reader)
        {
            var next = new Dictionary<uint, byte>();
            ushort count = reader.GetUShort();
            int capped = Math.Min((int)count, 32);
            for (int i = 0; i < count; i++)
            {
                uint guid = reader.GetUInt();
                byte owner = NormalizeOwner(reader.GetByte());
                if (i < capped && guid != 0)
                {
                    next[guid] = owner;
                }
            }

            bool changed = !MapsEqual(_ownersByGuid, next);
            _ownersByGuid.Clear();
            foreach (var kv in next)
            {
                _ownersByGuid[kv.Key] = kv.Value;
            }
            if (changed)
            {
                Revision++;
            }
            return changed;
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

        private static byte NormalizeOwner(byte ownerPeerId)
        {
            return ownerPeerId <= SessionRules.GuestPeerId ? ownerPeerId : SessionRules.HostPeerId;
        }

        private static List<uint> ExtractValidDistinctGuids(IReadOnlyList<uint> guids)
        {
            var list = new List<uint>();
            if (guids == null) return list;
            var seen = new HashSet<uint>();
            for (int i = 0; i < guids.Count; i++)
            {
                uint guid = guids[i];
                if (guid != 0 && seen.Add(guid))
                {
                    list.Add(guid);
                }
            }
            return list;
        }

        private static bool MapsEqual(Dictionary<uint, byte> a, Dictionary<uint, byte> b)
        {
            if (a.Count != b.Count) return false;
            foreach (var kv in a)
            {
                if (!b.TryGetValue(kv.Key, out byte other) || other != kv.Value)
                {
                    return false;
                }
            }
            return true;
        }
    }
}
