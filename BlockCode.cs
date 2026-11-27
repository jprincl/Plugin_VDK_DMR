namespace SDRSharp.DMR
{
    // Systematic binary block code (n, k) given by the parity part of its generator matrix.
    // Codeword as an int: bit n - 1 is the first transmitted bit; the k data bits come first, then the n - k parity bits.
    // parityRows[i] is the parity vector of data bit i (data bit 0 = first transmitted), first parity bit in its MSB.
    public sealed class BlockCode
    {
        private readonly int _dataBits;
        private readonly int _parityBits;
        private readonly int[] _parityRows;
        private readonly int[] _errorPatterns;
        private readonly int[] _codewords;

        public BlockCode(int dataBits, int parityBits, int[] parityRows)
        {
            _dataBits = dataBits;
            _parityBits = parityBits;
            _parityRows = parityRows;

            _errorPatterns = new int[1 << parityBits];
            for (var i = 0; i < _errorPatterns.Length; i++)
            {
                _errorPatterns[i] = -1;
            }
            _errorPatterns[0] = 0;
            for (var i = 0; i < dataBits; i++)
            {
                _errorPatterns[parityRows[i]] = 1 << (dataBits + parityBits - 1 - i);
            }
            for (var j = 0; j < parityBits; j++)
            {
                _errorPatterns[1 << j] = 1 << j;
            }

            if (dataBits <= 8)
            {
                _codewords = new int[1 << dataBits];
                for (var data = 0; data < _codewords.Length; data++)
                {
                    _codewords[data] = (data << parityBits) | Parity(data);
                }
            }
        }

        public int CodewordBits => _dataBits + _parityBits;

        // data: k bits, data bit 0 in the MSB.
        public int Parity(int data)
        {
            var parity = 0;
            for (var i = 0; i < _dataBits; i++)
            {
                if (((data >> (_dataBits - 1 - i)) & 1) != 0)
                {
                    parity ^= _parityRows[i];
                }
            }
            return parity;
        }

        public int Syndrome(int codeword)
        {
            var data = codeword >> _parityBits;
            var parity = codeword & ((1 << _parityBits) - 1);
            return Parity(data) ^ parity;
        }

        // Single-error correction by syndrome. Returns the corrected codeword, or -1 when the syndrome matches no
        // single-bit error. errors = bits corrected (0 or 1).
        public int CorrectSingle(int codeword, out int errors)
        {
            var syndrome = Syndrome(codeword);
            var pattern = _errorPatterns[syndrome];
            if (pattern < 0)
            {
                errors = 0;
                return -1;
            }
            errors = pattern == 0 ? 0 : 1;
            return codeword ^ pattern;
        }

        // Nearest codeword by exhaustive search (k <= 8). Returns the data bits, or -1 when the nearest codeword is more
        // than maxErrors bits away. errors = distance to the codeword chosen.
        public int DecodeNearest(int codeword, int maxErrors, out int errors)
        {
            var best = -1;
            var bestDistance = int.MaxValue;
            var codewords = _codewords;
            for (var data = 0; data < codewords.Length; data++)
            {
                var distance = PopCount(codewords[data] ^ codeword);
                if (distance < bestDistance)
                {
                    bestDistance = distance;
                    best = data;
                }
            }
            errors = bestDistance;
            return bestDistance <= maxErrors ? best : -1;
        }

        public static int PopCount(int x)
        {
            return System.Numerics.BitOperations.PopCount((uint)x);
        }

        // Reads count bits (values 0 / 1) from bits[offset ..] into an int, first bit in the MSB.
        public static int Pack(byte[] bits, int offset, int count)
        {
            var value = 0;
            for (var i = 0; i < count; i++)
            {
                value = (value << 1) | bits[offset + i];
            }
            return value;
        }

        public static void Unpack(int value, byte[] bits, int offset, int count)
        {
            for (var i = 0; i < count; i++)
            {
                bits[offset + i] = (byte)((value >> (count - 1 - i)) & 1);
            }
        }
    }
}
