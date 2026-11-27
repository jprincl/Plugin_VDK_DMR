namespace SDRSharp.DMR
{
    // What the DMR decoder found, published to the UI through a ring of these (docs\04-streams-threads.md 4.7).
    // Per-slot arrays: index 0 = TS1, 1 = TS2.
    public sealed class DMRStatus
    {
        public const int AliasBytes = 28; // 4 Talker Alias LC PDUs x 7 octets (TS 102 361-2 7.1.1.4, 7.1.1.5)

        public long Created { get; set; }

        public bool Locked { get; set; }

        public DMRSource Source { get; set; }

        // -1 = none received yet
        public int ColourCode { get; set; }

        // Bits of the last SyncWindow sync patterns received in error, fraction 0 .. 1; -1 = no sync yet.
        public float SyncBitErrorRate { get; set; }

        // Bits corrected by the AMBE Golay codes per voice frame, mean over the last frames; -1 = no voice yet.
        public float VoiceCorrections { get; set; }

        // Basic Privacy key in use, 0 = none, 1..255.
        public int BasicPrivacyKey { get; set; }

        public DMRActivity[] Activity { get; } = new DMRActivity[2];

        public DMRCallType[] CallType { get; } = new DMRCallType[2];

        // 24-bit DMR IDs; -1 = not received
        public int[] SourceId { get; } = new int[2];

        public int[] DestinationId { get; } = new int[2];

        // Environment.TickCount64 of the slot's last burst, ms; 0 = never
        public long[] LastHeard { get; } = new long[2];

        // Talker Alias: format (TS 102 361-2 7.2.18), length in code units, received PDUs (bit n = PDU n, 0 = header),
        // and the octets 2 .. 8 of each PDU.
        public int[] AliasFormat { get; } = new int[2];

        public int[] AliasLength { get; } = new int[2];

        public int[] AliasParts { get; } = new int[2];

        public byte[] AliasData { get; } = new byte[2 * AliasBytes];

        // The slot's call is flagged encrypted (Service Options privacy bit).
        public bool[] Encrypted { get; } = new bool[2];
    }

    public enum DMRSource
    {
        None,
        BaseStation,
        MobileStation,
        DirectMode
    }

    public enum DMRActivity
    {
        None,
        Voice,
        Data,
        Idle,
        End
    }

    public enum DMRCallType
    {
        None,
        Group,
        Private
    }
}
