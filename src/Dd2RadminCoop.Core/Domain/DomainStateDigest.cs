using System;
using System.Collections.Generic;
using LiteNetLib.Utils;

namespace Dd2RadminCoop.Core.Domain
{
    [Flags]
    public enum SyncDomainFlags : byte
    {
        None = 0,
        RngState = 1 << 0,
        PartyState = 1 << 1,
        EconomyAndInventory = 1 << 2,
        MapAndRoadState = 1 << 3,
        CombatState = 1 << 4,
        All = RngState | PartyState | EconomyAndInventory | MapAndRoadState | CombatState
    }

    public sealed class DomainDigestPacket
    {
        public string ContextTag { get; set; } = string.Empty;
        public ulong RngHash { get; set; }
        public ulong PartyHash { get; set; }
        public ulong EconomyHash { get; set; }
        public ulong MapHash { get; set; }
        public ulong CombatHash { get; set; }

        public void Write(NetDataWriter w)
        {
            w.Put(ContextTag ?? string.Empty);
            w.Put(RngHash);
            w.Put(PartyHash);
            w.Put(EconomyHash);
            w.Put(MapHash);
            w.Put(CombatHash);
        }

        public static DomainDigestPacket Read(NetDataReader r)
        {
            return new DomainDigestPacket
            {
                ContextTag = r.GetString(),
                RngHash = r.GetULong(),
                PartyHash = r.GetULong(),
                EconomyHash = r.GetULong(),
                MapHash = r.GetULong(),
                CombatHash = r.GetULong()
            };
        }

        public SyncDomainFlags CompareTo(DomainDigestPacket other)
        {
            if (other == null) return SyncDomainFlags.All;

            SyncDomainFlags diff = SyncDomainFlags.None;
            if (RngHash != 0 && other.RngHash != 0 && RngHash != other.RngHash)
                diff |= SyncDomainFlags.RngState;
            if (PartyHash != 0 && other.PartyHash != 0 && PartyHash != other.PartyHash)
                diff |= SyncDomainFlags.PartyState;
            if (EconomyHash != 0 && other.EconomyHash != 0 && EconomyHash != other.EconomyHash)
                diff |= SyncDomainFlags.EconomyAndInventory;
            if (MapHash != 0 && other.MapHash != 0 && MapHash != other.MapHash)
                diff |= SyncDomainFlags.MapAndRoadState;
            if (CombatHash != 0 && other.CombatHash != 0 && CombatHash != other.CombatHash)
                diff |= SyncDomainFlags.CombatState;
            return diff;
        }

        public static string FormatDomains(SyncDomainFlags flags)
        {
            if (flags == SyncDomainFlags.None) return "none";
            var parts = new List<string>(5);
            if ((flags & SyncDomainFlags.RngState) != 0) parts.Add("RngState");
            if ((flags & SyncDomainFlags.PartyState) != 0) parts.Add("PartyState");
            if ((flags & SyncDomainFlags.EconomyAndInventory) != 0) parts.Add("EconomyAndInventory");
            if ((flags & SyncDomainFlags.MapAndRoadState) != 0) parts.Add("MapAndRoadState");
            if ((flags & SyncDomainFlags.CombatState) != 0) parts.Add("CombatState");
            return string.Join(",", parts);
        }

        public string FormatCompact()
        {
            return $"rng={RngHash:x16} party={PartyHash:x16} econ={EconomyHash:x16} map={MapHash:x16} combat={CombatHash:x16}";
        }
    }

    public sealed class DomainResyncRequestPacket
    {
        public string ContextTag { get; set; } = string.Empty;
        public SyncDomainFlags Domains { get; set; }

        public void Write(NetDataWriter w)
        {
            w.Put(ContextTag ?? string.Empty);
            w.Put((byte)Domains);
        }

        public static DomainResyncRequestPacket Read(NetDataReader r)
        {
            return new DomainResyncRequestPacket
            {
                ContextTag = r.GetString(),
                Domains = (SyncDomainFlags)r.GetByte()
            };
        }
    }
}
