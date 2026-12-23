namespace Dd2RadminCoop.Core.Domain
{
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

        public bool BothReady => CurrentStage != BarrierStage.None && HostReady && GuestReady;

        public void BeginStage(BarrierStage stage)
        {
            CurrentStage = stage;
            HostReady = false;
            GuestReady = false;
        }

        public void SetReady(byte peerId, bool ready)
        {
            if (peerId == SessionRules.HostPeerId) HostReady = ready;
            else GuestReady = ready;
        }

        public void Reset()
        {
            CurrentStage = BarrierStage.None;
            HostReady = false;
            GuestReady = false;
        }
    }
}
