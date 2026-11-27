using SDRSharp.Radio;
using System;

namespace SDRSharp.DMR
{
    // 4FSK front end: channel IQ at any rate -> IQResampler to about WorkRate -> channel filter -> FM discriminator
    // -> root-raised-cosine matched filter -> SampleHistory. Output unit: the frequency in units of the inner symbol
    // deviation (+3 / +1 / -1 / -3 at the nominal deviation). Worker thread only.
    public unsafe sealed class FskDemodulator : IDisposable
    {
        public const double WorkRate = 48000.0; // S/s

        private const int ChannelFilterOrder = 127;
        private const double RolloffFactor = 0.2; // root-raised-cosine roll-off: TS 102 361-1 10.2.2.2, TS 102 658 14.2.2.2
        private const int MatchedFilterSpan = 8; // symbols

        private IQResampler _resampler;
        private ComplexFilter _channelFilter;
        private ComplexFilter _matchedFilter;
        private UnsafeBuffer _iqBuffer;
        private UnsafeBuffer _frequencyBuffer;
        private double _inputRate;
        private double _outputRate;
        private double _symbolRate;
        private double _outerDeviation;
        private double _bandwidth;
        private float _scale;
        private Complex _previous;

        // Rate of the samples written to the history, S/s (the resampler's actual output rate).
        public double OutputRate => _outputRate;

        // inputRate: S/s; symbolRate: symbols/s; outerDeviation: Hz of the +3 symbol; bandwidth: Hz, two-sided.
        public void Configure(double inputRate, double symbolRate, double outerDeviation, double bandwidth)
        {
            DisposeFilters();

            _inputRate = inputRate;
            _symbolRate = symbolRate;
            _outerDeviation = outerDeviation;
            _bandwidth = bandwidth;
            _resampler = new IQResampler(inputRate, WorkRate);
            _outputRate = _resampler.ActualSampleRate;
            _scale = (float)(_outputRate / (2.0 * Math.PI) * 3.0 / outerDeviation);

            var channelKernel = FilterBuilder.MakeComplexKernel(_outputRate, ChannelFilterOrder, bandwidth, 0.0, WindowType.BlackmanHarris4);
            _channelFilter = new ComplexFilter(channelKernel);

            var samplesPerSymbol = _outputRate / symbolRate;
            var count = (int)(MatchedFilterSpan * samplesPerSymbol) | 1;
            var matchedKernel = FilterBuilder.MakeRootRaisedCosineKernel(count, _outputRate, symbolRate, RolloffFactor);
            FilterBuilder.Normalize(matchedKernel);
            _matchedFilter = new ComplexFilter(matchedKernel);

            _previous = new Complex(0.0f, 0.0f);
        }

        // Clears the filter and discriminator state after a gap in the input.
        public void Reset()
        {
            if (_resampler != null)
            {
                Configure(_inputRate, _symbolRate, _outerDeviation, _bandwidth);
            }
        }

        public void Process(Complex* input, int length, SampleHistory history)
        {
            var maxOutput = (int)Math.Ceiling((length + 1) * _outputRate / _inputRate) + 1;
            if (_iqBuffer == null || _iqBuffer.Length < maxOutput)
            {
                if (_iqBuffer != null)
                {
                    _iqBuffer.Dispose();
                }
                _iqBuffer = UnsafeBuffer.Create(maxOutput, sizeof(Complex));
                if (_frequencyBuffer != null)
                {
                    _frequencyBuffer.Dispose();
                }
                _frequencyBuffer = UnsafeBuffer.Create(maxOutput, sizeof(float));
            }

            var iqPtr = (Complex*)_iqBuffer;
            var frequencyPtr = (float*)_frequencyBuffer;
            var count = _resampler.Process(input, iqPtr, length);
            _channelFilter.Process(iqPtr, count);

            var previous = _previous;
            var scale = _scale;
            for (var i = 0; i < count; i++)
            {
                var sample = iqPtr[i];
                frequencyPtr[i] = (sample * ~previous).Argument() * scale;
                previous = sample;
            }
            _previous = previous;

            _matchedFilter.Process(frequencyPtr, count);
            history.Append(frequencyPtr, count);
        }

        private void DisposeFilters()
        {
            if (_resampler != null)
            {
                _resampler.Dispose();
                _resampler = null;
            }
            if (_channelFilter != null)
            {
                _channelFilter.Dispose();
                _channelFilter = null;
            }
            if (_matchedFilter != null)
            {
                _matchedFilter.Dispose();
                _matchedFilter = null;
            }
        }

        public void Dispose()
        {
            DisposeFilters();
            if (_iqBuffer != null)
            {
                _iqBuffer.Dispose();
                _iqBuffer = null;
            }
            if (_frequencyBuffer != null)
            {
                _frequencyBuffer.Dispose();
                _frequencyBuffer = null;
            }
        }
    }
}
