using System;

namespace SDRSharp.DMR
{
    // A frame synchronisation pattern made only of +3 (dibit 01) and -3 (dibit 11) symbols, as every DMR and dPMR
    // sync word is. Measures how well the demodulated samples match it, and its complement (each outer symbol
    // swapped: the DMR data syncs, dPMR FS4).
    public sealed class SyncPattern
    {
        private readonly int _symbols;
        private readonly byte[] _dibits;
        private readonly float[] _centred;
        private readonly float _norm;

        // value: the pattern, first transmitted bit in bit (2 * symbols - 1).
        public SyncPattern(ulong value, int symbols)
        {
            _symbols = symbols;
            _dibits = new byte[symbols];
            var signs = new float[symbols];
            var mean = 0.0f;
            for (var k = 0; k < symbols; k++)
            {
                var dibit = (byte)((value >> (2 * (symbols - 1 - k))) & 3);
                if (dibit != 1 && dibit != 3)
                {
                    throw new ArgumentException("A sync pattern holds outer symbols only");
                }
                _dibits[k] = dibit;
                signs[k] = dibit == 1 ? 1.0f : -1.0f;
                mean += signs[k];
            }
            mean /= symbols;

            _centred = new float[symbols];
            var norm = 0.0f;
            for (var k = 0; k < symbols; k++)
            {
                _centred[k] = signs[k] - mean;
                norm += _centred[k] * _centred[k];
            }
            _norm = MathF.Sqrt(norm);
        }

        public int Symbols => _symbols;

        // Pearson correlation of the samples at start + k * samplesPerSymbol with the pattern: +1 = the pattern,
        // -1 = its complement, whatever the level and the offset of the samples. history.Contains must hold for the span.
        public float Correlate(SampleHistory history, double start, double samplesPerSymbol)
        {
            var sum = 0.0f;
            var sumSquares = 0.0f;
            var cross = 0.0f;
            for (var k = 0; k < _symbols; k++)
            {
                var x = history.Sample(start + k * samplesPerSymbol);
                sum += x;
                sumSquares += x * x;
                cross += _centred[k] * x;
            }
            var variance = sumSquares - sum * sum / _symbols;
            if (variance <= 0.0f)
            {
                return 0.0f;
            }
            return cross / (_norm * MathF.Sqrt(variance));
        }

        // Levels of the +3 and -3 symbols measured on the pattern (complement: the pattern's +3 positions carry -3).
        public void MeasureLevels(SampleHistory history, double start, double samplesPerSymbol, bool complement, SymbolLevels levels)
        {
            var high = 0.0f;
            var low = 0.0f;
            var highCount = 0;
            var lowCount = 0;
            for (var k = 0; k < _symbols; k++)
            {
                var x = history.Sample(start + k * samplesPerSymbol);
                if ((_dibits[k] == 1) != complement)
                {
                    high += x;
                    highCount++;
                }
                else
                {
                    low += x;
                    lowCount++;
                }
            }
            if (highCount > 0 && lowCount > 0)
            {
                levels.Set(high / highCount, low / lowCount);
            }
        }

        // Bits that differ between the dibits received at offset and the pattern (or its complement).
        public int BitErrors(byte[] dibits, int offset, bool complement)
        {
            var errors = 0;
            var flip = complement ? 2 : 0;
            for (var k = 0; k < _symbols; k++)
            {
                errors += BlockCode.PopCount(dibits[offset + k] ^ _dibits[k] ^ flip);
            }
            return errors;
        }
    }
}
