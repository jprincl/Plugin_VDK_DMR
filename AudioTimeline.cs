using SDRSharp.Radio;
using System;

namespace SDRSharp.DMR
{
    // Places decoded voice on a time line at 8000 S/s driven by the received samples, mixes the streams and emits it
    // Latency behind the input. The audio therefore follows the input clock: 60 ms of a slot's voice per 60 ms of
    // signal. A stream continues where its previous voice ended when it resumes within ContinuityTolerance, so the
    // rounding of burst positions never leaves gaps or overlaps. Linear buffer with rebase (docs\04-streams-threads.md
    // 4.8). Worker thread only.
    public unsafe sealed class AudioTimeline : IVoiceSink, IDisposable
    {
        public const int Streams = 2;

        private const int Latency = 1280; // samples at 8000 S/s (160 ms): longer than one decoded frame (80 ms) plus one input block
        private const int Capacity = 4096; // samples at 8000 S/s
        private const int ContinuityTolerance = 240; // samples at 8000 S/s (30 ms)

        private readonly long[] _streamEnd = new long[Streams];
        private readonly bool[] _streamSelected = new bool[Streams];
        private UnsafeBuffer _mix;
        private double _ratio;
        private long _base;
        private long _emitted;
        private long _pendingEnd;

        public AudioTimeline()
        {
            _mix = UnsafeBuffer.Create(Capacity, sizeof(float));
            _streamSelected[0] = true;
            _streamSelected[1] = true;
        }

        // historyRate: rate of the history positions, S/s.
        public void Configure(double historyRate)
        {
            _ratio = AmbeDecoder.SampleRate / historyRate;
            Reset();
        }

        public void Reset()
        {
            _mix.Clear();
            _base = 0;
            _emitted = 0;
            _pendingEnd = 0;
            for (var i = 0; i < Streams; i++)
            {
                _streamEnd[i] = long.MinValue;
            }
        }

        // Streams written while not selected are dropped (the DMR time slot choice).
        public void Select(bool stream0, bool stream1)
        {
            _streamSelected[0] = stream0;
            _streamSelected[1] = stream1;
        }

        public void WriteVoice(int stream, float* pcm, int count, long endPosition)
        {
            if (!_streamSelected[stream])
            {
                return;
            }

            var start = (long)(endPosition * _ratio) - count;
            if (Math.Abs(start - _streamEnd[stream]) <= ContinuityTolerance)
            {
                start = _streamEnd[stream];
            }
            _streamEnd[stream] = start + count;

            var mixPtr = (float*)_mix;
            var from = Math.Max(start, _emitted);
            var to = Math.Min(start + count, _base + Capacity);
            for (var position = from; position < to; position++)
            {
                mixPtr[position - _base] += pcm[position - start];
            }
            if (to > _pendingEnd)
            {
                _pendingEnd = to;
            }
        }

        // Advances the time line to the history position now. While active (a signal is locked) every sample up to
        // now - Latency is emitted, silence included; while not active only the voice still pending is emitted, and
        // the rest is skipped. output: room for at least MaxEmit(now) samples. Returns the samples written.
        public int Emit(long now, bool active, float* output)
        {
            var target = (long)(now * _ratio) - Latency;
            if (target <= _emitted)
            {
                return 0;
            }
            if (!active)
            {
                var pendingTarget = Math.Min(target, _pendingEnd);
                if (pendingTarget <= _emitted)
                {
                    Skip(target);
                    return 0;
                }
                target = pendingTarget;
            }

            var mixPtr = (float*)_mix;
            var count = 0;
            var available = Math.Min(target, _base + Capacity);
            for (var position = _emitted; position < available; position++)
            {
                output[count] = mixPtr[position - _base];
                mixPtr[position - _base] = 0.0f;
                count++;
            }
            for (var position = available; position < target; position++)
            {
                output[count] = 0.0f;
                count++;
            }
            Skip(target);
            return count;
        }

        // Upper bound of the count Emit returns for this now.
        public int MaxEmit(long now)
        {
            return (int)Math.Max(0, (long)(now * _ratio) - Latency - _emitted);
        }

        private void Skip(long target)
        {
            var mixPtr = (float*)_mix;
            var keepFrom = Math.Min(target, _base + Capacity);
            for (var position = _emitted; position < keepFrom; position++)
            {
                mixPtr[position - _base] = 0.0f;
            }
            _emitted = target;

            if (_emitted - _base >= Capacity / 2)
            {
                var shift = Math.Min(_emitted - _base, (long)Capacity);
                var keep = Capacity - (int)shift;
                if (keep > 0)
                {
                    Utils.Memmove(mixPtr, mixPtr + shift, keep * sizeof(float));
                }
                Utils.Memset(mixPtr + keep, 0, (Capacity - keep) * sizeof(float));
                _base += shift;
                if (_base < _emitted - Capacity)
                {
                    _base = _emitted;
                }
            }
        }

        public void Dispose()
        {
            if (_mix != null)
            {
                _mix.Dispose();
                _mix = null;
            }
        }
    }
}
