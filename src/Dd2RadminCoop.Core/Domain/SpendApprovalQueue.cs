using System;
using System.Collections.Generic;
using System.Linq;
using LiteNetLib.Utils;

namespace Dd2RadminCoop.Core.Domain
{
    public enum SpendKind : byte
    {
        ShopBuy = 1,
        SkillUpgrade = 2,
        SkillUnlock = 3,
        HospitalTreatment = 4,
        AltarCandleSpend = 5
    }

    public sealed class SpendRequest
    {
        public int RequestId { get; set; }
        public SpendKind Kind { get; set; }
        public uint ActorGuid { get; set; }
        public int SlotIndex { get; set; }
        public string TargetId { get; set; }
        public string DisplayText { get; set; }
        public int CostAmount { get; set; }
        public string CurrencyLabel { get; set; }
        public DateTime CreatedUtc { get; set; }

        public void Write(NetDataWriter writer)
        {
            writer.Put(RequestId);
            writer.Put((byte)Kind);
            writer.Put(ActorGuid);
            writer.Put(SlotIndex);
            writer.Put(TargetId ?? string.Empty);
            writer.Put(DisplayText ?? string.Empty);
            writer.Put(CostAmount);
            writer.Put(CurrencyLabel ?? string.Empty);
        }

        public static SpendRequest Read(NetDataReader reader)
        {
            return new SpendRequest
            {
                RequestId = reader.GetInt(),
                Kind = (SpendKind)reader.GetByte(),
                ActorGuid = reader.GetUInt(),
                SlotIndex = reader.GetInt(),
                TargetId = reader.GetString(),
                DisplayText = reader.GetString(),
                CostAmount = reader.GetInt(),
                CurrencyLabel = reader.GetString(),
                CreatedUtc = DateTime.UtcNow
            };
        }
    }

    public sealed class SpendDecision
    {
        public int RequestId { get; set; }
        public bool Approved { get; set; }
        public string Reason { get; set; }
        public SpendRequest Request { get; set; }

        public void Write(NetDataWriter writer)
        {
            writer.Put(RequestId);
            writer.Put(Approved);
            writer.Put(Reason ?? string.Empty);
            bool hasReq = Request != null;
            writer.Put(hasReq);
            if (hasReq)
            {
                Request.Write(writer);
            }
        }

        public static SpendDecision Read(NetDataReader reader)
        {
            var dec = new SpendDecision
            {
                RequestId = reader.GetInt(),
                Approved = reader.GetBool(),
                Reason = reader.GetString()
            };
            if (reader.GetBool())
            {
                dec.Request = SpendRequest.Read(reader);
            }
            return dec;
        }
    }

    public sealed class SpendApprovalQueue
    {
        private int _nextId = 1;
        private readonly Dictionary<int, SpendRequest> _pending = new Dictionary<int, SpendRequest>();

        public IReadOnlyCollection<SpendRequest> PendingRequests => _pending.Values.OrderBy(r => r.RequestId).ToArray();

        public SpendRequest Enqueue(SpendKind kind, uint actorGuid, int slotIndex, string targetId, string displayText, int costAmount, string currencyLabel)
        {
            var req = new SpendRequest
            {
                RequestId = _nextId++,
                Kind = kind,
                ActorGuid = actorGuid,
                SlotIndex = slotIndex,
                TargetId = targetId ?? string.Empty,
                DisplayText = displayText ?? string.Empty,
                CostAmount = costAmount,
                CurrencyLabel = currencyLabel ?? string.Empty,
                CreatedUtc = DateTime.UtcNow
            };
            _pending[req.RequestId] = req;
            return req;
        }

        public void RegisterRemoteRequest(SpendRequest request)
        {
            if (request == null) return;
            request.CreatedUtc = DateTime.UtcNow;
            _pending[request.RequestId] = request;
            if (request.RequestId >= _nextId)
            {
                _nextId = request.RequestId + 1;
            }
        }

        public bool TryResolve(int requestId, bool approved, string reason, out SpendDecision decision)
        {
            decision = null;
            if (!_pending.TryGetValue(requestId, out var req))
            {
                return false;
            }

            _pending.Remove(requestId);
            decision = new SpendDecision
            {
                RequestId = requestId,
                Approved = approved,
                Reason = reason ?? string.Empty,
                Request = req
            };
            return true;
        }

        public List<SpendDecision> ExpireOlderThan(TimeSpan maxAge, DateTime nowUtc)
        {
            var expired = new List<SpendDecision>();
            foreach (var kv in _pending.Where(p => nowUtc - p.Value.CreatedUtc > maxAge).ToList())
            {
                _pending.Remove(kv.Key);
                expired.Add(new SpendDecision
                {
                    RequestId = kv.Key,
                    Approved = false,
                    Reason = "Истекло время ожидания ответа Хоста",
                    Request = kv.Value
                });
            }
            return expired;
        }

        public void Clear()
        {
            _pending.Clear();
        }
    }

    public enum BarrierStage : byte
    {
        None = 0,
        AltarEmbark = 1,
        CrossroadsEmbark = 2,
        InnEmbark = 3
    }

    public sealed class ReadyBarrier
    {
        public BarrierStage CurrentStage { get; private set; } = BarrierStage.None;
        public bool HostReady { get; private set; }
        public bool GuestReady { get; private set; }

        public void BeginStage(BarrierStage stage)
        {
            CurrentStage = stage;
            HostReady = false;
            GuestReady = false;
        }

        public void SetReady(byte peerId, bool ready)
        {
            if (peerId == SessionRules.HostPeerId) HostReady = ready;
            else if (peerId == SessionRules.GuestPeerId) GuestReady = ready;
        }

        public bool CanProceed(bool partnerConnected)
        {
            if (!partnerConnected) return true;
            return GuestReady && HostReady;
        }

        public bool IsGuestReadyOrOffline(bool partnerConnected)
        {
            return !partnerConnected || GuestReady;
        }

        public void Reset()
        {
            CurrentStage = BarrierStage.None;
            HostReady = false;
            GuestReady = false;
        }
    }
}
