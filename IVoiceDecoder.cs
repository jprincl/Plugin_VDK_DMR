namespace SDRSharp.DMR
{
    // A digital voice protocol on top of the 4FSK front end: finds its frames in the demodulated samples, decodes
    // them, and hands the voice to the sink. Called on the worker thread only, except Locked (any thread).
    public interface IVoiceDecoder
    {
        // symbols/s
        double SymbolRate { get; }

        // Hz of the +3 symbol
        double OuterDeviation { get; }

        // Hz, two-sided width of the channel filter
        double ChannelBandwidth { get; }

        // true while the decoder follows the frames of a signal
        bool Locked { get; }

        // sampleRate: rate of the history, S/s. Clears every state.
        void Configure(double sampleRate);

        // The input has a gap: drop the lock and the frames in progress.
        void Reset();

        // New samples were appended to the history.
        void Process(SampleHistory history, IVoiceSink sink);
    }

    public unsafe interface IVoiceSink
    {
        // pcm: count samples at AmbeDecoder.SampleRate; stream: voice stream (DMR time slot 0 / 1, dPMR 0);
        // endPosition: history index where this voice ends on air.
        void WriteVoice(int stream, float* pcm, int count, long endPosition);
    }
}
