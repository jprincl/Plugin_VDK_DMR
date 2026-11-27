namespace SDRSharp.DMR
{
    // FEC, scrambling and interleaving of the dPMR air interface, ETSI TS 102 658 clause 7. Bit arrays hold one bit
    // (0 / 1) per byte, in transmission order.
    public static class DPMRCodes
    {
        // TS 102 658 7.2, table 7.2: data X7 .. 1, parity C3 .. C0
        public static readonly BlockCode Hamming1208 = new BlockCode(8, 4, new int[]
        {
            0b1110, 0b0111, 0b1010, 0b0101, 0b1011, 0b1100, 0b0110, 0b0011
        });

        // Channel Codes 0 .. 63, TS 102 658 6.1.5, table 6.1
        public static readonly int[] ChannelCodes = new int[]
        {
            0x575F77, 0x577577, 0x57DD75, 0x57F775, 0x55577D, 0x557D7D, 0x55D57F, 0x55FF7F,
            0x5F555F, 0x5F7F5F, 0x5FD75D, 0x5FFD5D, 0x5D5D55, 0x5D7755, 0x5DDF57, 0x5DF557,
            0x775DD7, 0x7777D7, 0x77DFD5, 0x77F5D5, 0x7555DD, 0x757FDD, 0x75D7DF, 0x75FDDF,
            0x7F57FF, 0x7F7DFF, 0x7FD5FD, 0x7FFFFD, 0x7D5FF5, 0x7D75F5, 0x7DDDF7, 0x7DF7F7,
            0xD755F7, 0xD77FF7, 0xD7D7F5, 0xD7FDF5, 0xD55DFD, 0xD577FD, 0xD5DFFF, 0xD5F5FF,
            0xDF5FDF, 0xDF75DF, 0xDFDDDD, 0xDFF7DD, 0xDD57D5, 0xDD7DD5, 0xDDD5D7, 0xDDFFD7,
            0xF75757, 0xF77D57, 0xF7D555, 0xF7FF55, 0xF55F5D, 0xF5755D, 0xF5DD5F, 0xF5F75F,
            0xFF5D7F, 0xFF777F, 0xFFDF7D, 0xFFF57D, 0xFD5575, 0xFD7F75, 0xFDD777, 0xFDFD77
        };

        // Descrambles count bits in place: x^9 + x^5 + 1, register preset to all ones (TS 102 658 7.3).
        public static void Descramble(byte[] bits, int offset, int count)
        {
            var register = 0x1FF;
            for (var i = 0; i < count; i++)
            {
                var feedback = ((register >> 8) ^ (register >> 4)) & 1;
                bits[offset + i] ^= (byte)feedback;
                register = ((register << 1) | feedback) & 0x1FF;
            }
        }

        // Receive de-interleaver of a 12 x columns matrix (TS 102 658 7.4): the received bits fill the rows, the
        // output reads the columns. source and destination differ.
        public static void Deinterleave(byte[] source, int offset, byte[] destination, int columns)
        {
            var count = 12 * columns;
            for (var k = 0; k < count; k++)
            {
                destination[(k % columns) * 12 + k / columns] = source[offset + k];
            }
        }

        // blocks x Hamming(12,8) codewords from bits[offset ..] into blocks bytes. Returns the blocks whose syndrome
        // matched no single error (their data is taken as received).
        public static int DecodeHamming(byte[] bits, int offset, int blocks, byte[] data)
        {
            var failures = 0;
            for (var b = 0; b < blocks; b++)
            {
                var codeword = BlockCode.Pack(bits, offset + 12 * b, 12);
                var corrected = Hamming1208.CorrectSingle(codeword, out _);
                if (corrected < 0)
                {
                    failures++;
                    corrected = codeword;
                }
                data[b] = (byte)(corrected >> 4);
            }
            return failures;
        }

        // CRC of the first count bits of data (MSB first), generator given without its x^width term, register preset 0.
        public static int Crc(byte[] data, int count, int width, int generator)
        {
            var crc = 0;
            var top = 1 << (width - 1);
            var mask = (1 << width) - 1;
            for (var i = 0; i < count; i++)
            {
                var bit = (data[i >> 3] >> (7 - (i & 7))) & 1;
                var feedback = ((crc & top) != 0 ? 1 : 0) ^ bit;
                crc = (crc << 1) & mask;
                if (feedback != 0)
                {
                    crc ^= generator;
                }
            }
            return crc;
        }

        // Reads count bits starting at bit position of data (MSB first).
        public static int Field(byte[] data, int position, int count)
        {
            var value = 0;
            for (var i = 0; i < count; i++)
            {
                var p = position + i;
                value = (value << 1) | ((data[p >> 3] >> (7 - (p & 7))) & 1);
            }
            return value;
        }
    }
}
