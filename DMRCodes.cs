namespace SDRSharp.DMR
{
    // FEC and checks of the DMR air interface, ETSI TS 102 361-1 annex B. Bit arrays hold one bit (0 / 1) per byte,
    // in transmission order.
    public static class DMRCodes
    {
        public const int VoiceLCHeaderMask = 0x969696; // TS 102 361-1 B.3.12
        public const int TerminatorMask = 0x999999; // TS 102 361-1 B.3.12

        // TS 102 361-1 B.3.1, table B.11
        public static readonly BlockCode Golay2008 = new BlockCode(8, 12, new int[]
        {
            0b001111011010,
            0b110110011001,
            0b011011001101,
            0b001101100111,
            0b110111000110,
            0b101010010111,
            0b100100111110,
            0b100011101011
        });

        // TS 102 361-1 B.3.2, table B.12
        public static readonly BlockCode QR1607 = new BlockCode(7, 9, new int[]
        {
            0b001001111,
            0b100011110,
            0b110110111,
            0b111100010,
            0b111001001,
            0b011100101,
            0b001110011
        });

        // TS 102 361-1 B.3.4, table B.14
        public static readonly BlockCode Hamming1309 = new BlockCode(9, 4, new int[]
        {
            0b1111, 0b1110, 0b0111, 0b1010, 0b0101, 0b1011, 0b1100, 0b0110, 0b0011
        });

        // TS 102 361-1 B.3.4, table B.15
        public static readonly BlockCode Hamming1511 = new BlockCode(11, 4, new int[]
        {
            0b1001, 0b1101, 0b1111, 0b1110, 0b0111, 0b1010, 0b0101, 0b1011, 0b1100, 0b0110, 0b0011
        });

        // TS 102 361-1 B.3.4, table B.16
        public static readonly BlockCode Hamming1611 = new BlockCode(11, 5, new int[]
        {
            0b10011, 0b11010, 0b11111, 0b11100, 0b01110, 0b10101, 0b01011, 0b10110, 0b11001, 0b01101, 0b00111
        });

        // TS 102 361-1 B.3.5, table B.17
        public static readonly BlockCode Hamming0704 = new BlockCode(4, 3, new int[]
        {
            0b101, 0b111, 0b110, 0b011
        });

        private const int BptcRows = 13;
        private const int BptcColumns = 15;
        private const int BptcPasses = 5;

        private static readonly byte[] GFExp = new byte[512];
        private static readonly int[] GFLog = new int[256];

        static DMRCodes()
        {
            // GF(2^8) with x^8 + x^4 + x^3 + x^2 + 1, TS 102 361-1 B.3.6 (B.14)
            var x = 1;
            for (var i = 0; i < 255; i++)
            {
                GFExp[i] = (byte)x;
                GFLog[x] = i;
                x <<= 1;
                if ((x & 0x100) != 0)
                {
                    x ^= 0x11D;
                }
            }
            for (var i = 255; i < 512; i++)
            {
                GFExp[i] = GFExp[i - 255];
            }
        }

        // BPTC(196,96), TS 102 361-1 B.1.1. bits: 196 received bits from offset (data burst info: 98 + 98 bits);
        // matrix: work array of 196; payload: 12 bytes out (I95 .. I0, MSB first). Returns true when every row and
        // column code checks after correction.
        public static bool DecodeBptc196(byte[] bits, int offset, byte[] matrix, byte[] payload)
        {
            for (var j = 0; j < 196; j++)
            {
                matrix[j] = bits[offset + j * 181 % 196];
            }

            var clean = false;
            for (var pass = 0; pass < BptcPasses && !clean; pass++)
            {
                clean = true;
                for (var c = 0; c < BptcColumns; c++)
                {
                    var codeword = 0;
                    for (var r = 0; r < BptcRows; r++)
                    {
                        codeword = (codeword << 1) | matrix[1 + r * BptcColumns + c];
                    }
                    var corrected = Hamming1309.CorrectSingle(codeword, out var errors);
                    if (corrected < 0)
                    {
                        clean = false;
                    }
                    else if (errors > 0)
                    {
                        clean = false;
                        for (var r = 0; r < BptcRows; r++)
                        {
                            matrix[1 + r * BptcColumns + c] = (byte)((corrected >> (BptcRows - 1 - r)) & 1);
                        }
                    }
                }
                for (var r = 0; r < 9; r++)
                {
                    var codeword = 0;
                    for (var c = 0; c < BptcColumns; c++)
                    {
                        codeword = (codeword << 1) | matrix[1 + r * BptcColumns + c];
                    }
                    var corrected = Hamming1511.CorrectSingle(codeword, out var errors);
                    if (corrected < 0)
                    {
                        clean = false;
                    }
                    else if (errors > 0)
                    {
                        clean = false;
                        for (var c = 0; c < BptcColumns; c++)
                        {
                            matrix[1 + r * BptcColumns + c] = (byte)((corrected >> (BptcColumns - 1 - c)) & 1);
                        }
                    }
                }
            }

            var bit = 0;
            for (var i = 0; i < 12; i++)
            {
                payload[i] = 0;
            }
            for (var r = 0; r < 9; r++)
            {
                for (var c = 0; c < 11; c++)
                {
                    if (r == 0 && c < 3)
                    {
                        continue;
                    }
                    if (matrix[1 + r * BptcColumns + c] != 0)
                    {
                        payload[bit >> 3] |= (byte)(0x80 >> (bit & 7));
                    }
                    bit++;
                }
            }
            return clean;
        }

        // Full LC of a Voice LC Header or Terminator: 9 LC octets + 3 RS(12,9) parity octets masked with the data type's
        // CRC mask (TS 102 361-1 B.3.6, B.3.12). Returns true when the parity matches.
        public static bool CheckFullLC(byte[] payload, int mask)
        {
            var r2 = 0;
            var r1 = 0;
            var r0 = 0;
            for (var i = 0; i < 9; i++)
            {
                var feedback = payload[i] ^ r2;
                r2 = r1 ^ GFMultiply(feedback, 0x0E);
                r1 = r0 ^ GFMultiply(feedback, 0x38);
                r0 = GFMultiply(feedback, 0x40);
            }
            var parity = (r2 << 16) | (r1 << 8) | r0;
            var received = (payload[9] << 16) | (payload[10] << 8) | payload[11];
            return (received ^ mask) == parity;
        }

        // Embedded LC: the 4 x 32 embedded bits of bursts B .. E (TS 102 361-1 B.2.1). bits: 128 received bits;
        // matrix: work array of 128; lc: 9 octets out. Returns true when the rows check and the 5-bit checksum
        // (B.3.11) matches.
        public static bool DecodeEmbeddedLC(byte[] bits, byte[] matrix, byte[] lc)
        {
            // Transmitted column by column: bit k is row k % 8, column k / 8 of the 8 x 16 encode matrix.
            for (var k = 0; k < 128; k++)
            {
                matrix[(k & 7) * 16 + (k >> 3)] = bits[k];
            }

            for (var r = 0; r < 7; r++)
            {
                var codeword = 0;
                for (var c = 0; c < 16; c++)
                {
                    codeword = (codeword << 1) | matrix[r * 16 + c];
                }
                var corrected = Hamming1611.CorrectSingle(codeword, out var errors);
                if (corrected < 0)
                {
                    return false;
                }
                if (errors > 0)
                {
                    for (var c = 0; c < 16; c++)
                    {
                        matrix[r * 16 + c] = (byte)((corrected >> (15 - c)) & 1);
                    }
                }
            }

            for (var i = 0; i < 9; i++)
            {
                lc[i] = 0;
            }
            var bit = 0;
            var checksum = 0;
            for (var r = 0; r < 7; r++)
            {
                var lcColumns = r < 2 ? 11 : 10;
                for (var c = 0; c < lcColumns; c++)
                {
                    if (matrix[r * 16 + c] != 0)
                    {
                        lc[bit >> 3] |= (byte)(0x80 >> (bit & 7));
                    }
                    bit++;
                }
                if (r >= 2)
                {
                    checksum = (checksum << 1) | matrix[r * 16 + 10];
                }
            }

            var sum = 0;
            for (var i = 0; i < 9; i++)
            {
                sum += lc[i];
            }
            return sum % 31 == checksum;
        }

        private static int GFMultiply(int a, int b)
        {
            if (a == 0 || b == 0)
            {
                return 0;
            }
            return GFExp[GFLog[a] + GFLog[b]];
        }
    }
}
