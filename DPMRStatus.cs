namespace SDRSharp.DMR
{
    // What the dPMR decoder found, published to the UI through a ring of these (docs\04-streams-threads.md 4.7).
    public sealed class DPMRStatus
    {
        public long Created { get; set; }

        public bool Locked { get; set; }

        // Channel Code number 0 .. 63 (TS 102 658 6.1.5); -1 = none received yet
        public int ChannelCode { get; set; }

        // Bits of the last sync patterns received in error, fraction 0 .. 1; -1 = no sync yet.
        public float SyncBitErrorRate { get; set; }

        // Bits corrected by the AMBE Golay codes per voice frame, mean over the last frames; -1 = no voice yet.
        public float VoiceCorrections { get; set; }

        public DPMRActivity Activity { get; set; }

        // Communications Mode M, TS 102 658 5.5.7; -1 = not received
        public int CommunicationsMode { get; set; }

        // Communications Format F, TS 102 658 5.5.6; -1 = not received
        public int CommunicationsFormat { get; set; }

        // 24-bit IDs; -1 = not received
        public int CalledId { get; set; }

        public int OwnId { get; set; }

        // Environment.TickCount64 of the last frame, ms; 0 = never
        public long LastHeard { get; set; }
    }

    public enum DPMRActivity
    {
        None,
        Voice,
        Data,
        End
    }
}
