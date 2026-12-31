using System.Buffers.Binary;

namespace InspectExport.Core;

/// <summary>
/// Pure-managed LZMA1 range decoder for UnityFS blocks (compressionType == 1).
/// UnityFS LZMA blocks begin with the 5-byte LZMA properties header (1 props byte + 4-byte LE dictSize)
/// without an 8-byte uncompressed size header, followed immediately by the range-coded stream.
/// Decodes directly into the caller-supplied destination span with zero dictionary buffer allocation.
/// </summary>
public static class LzmaDecoder
{
    private const int PropsHeaderSize = 5;
    private const int RangeCoderInitSize = 5;
    private const int NumStates = 12;
    private const int NumPosStatesMax = 1 << 4;
    private const int NumLenToPosStates = 4;
    private const int MatchMinLen = 2;
    private const int StartPosModelIndex = 4;
    private const int EndPosModelIndex = 14;
    private const int NumFullDistances = 1 << (EndPosModelIndex >> 1);
    private const int NumAlignBits = 4;
    private const int AlignTableSize = 1 << NumAlignBits;
    private const int NumBitModelTotalBits = 11;
    private const uint BitModelTotal = 1u << NumBitModelTotalBits;
    private const int NumMoveBits = 5;
    private const ushort ProbInit = (ushort)(BitModelTotal >> 1);
    private const uint TopValue = 1u << 24;
    private const uint MinDictSize = 4096u;
    private const uint MaxDictSize = 128u * 1024u * 1024u;

    /// <summary>
    /// Decompresses a UnityFS LZMA1 block into a newly allocated array of length <paramref name="uncompressedSize"/>.
    /// </summary>
    public static byte[] Decompress(ReadOnlySpan<byte> src, int uncompressedSize)
    {
        if (uncompressedSize < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(uncompressedSize));
        }

        byte[] destination = new byte[uncompressedSize];
        Decompress(src, destination);
        return destination;
    }

    /// <summary>
    /// Decompresses a UnityFS LZMA1 block directly into <paramref name="destination"/>.
    /// </summary>
    public static void Decompress(ReadOnlySpan<byte> src, Span<byte> destination)
    {
        if (src.Length < PropsHeaderSize)
        {
            throw new InvalidDataException($"LZMA block too short ({src.Length} bytes); expected 5-byte properties header.");
        }

        byte propByte = src[0];
        if (propByte >= 9 * 5 * 5)
        {
            throw new InvalidDataException($"Invalid LZMA properties byte 0x{propByte:X2}.");
        }

        int lc = propByte % 9;
        int rem = propByte / 9;
        int lp = rem % 5;
        int pb = rem / 5;

        uint rawDictSize = BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(1, 4));
        if (rawDictSize > MaxDictSize)
        {
            throw new InvalidDataException($"LZMA dictionary size {rawDictSize} exceeds safety cap {MaxDictSize}.");
        }

        uint effectiveDictSize = Math.Max(rawDictSize, MinDictSize);

        if (destination.Length == 0)
        {
            return;
        }

        if (src.Length < PropsHeaderSize + RangeCoderInitSize)
        {
            throw new InvalidDataException($"LZMA block too short ({src.Length} bytes) for range coder initialization.");
        }

        if (src[PropsHeaderSize] != 0)
        {
            throw new InvalidDataException($"Invalid LZMA range coder leading byte 0x{src[PropsHeaderSize]:X2}.");
        }

        var rd = new RangeDecoder(src.Slice(PropsHeaderSize));

        int lpMask = (1 << lp) - 1;
        int pbMask = (1 << pb) - 1;

        ushort[] isMatch = CreateProbs(NumStates << 4);
        ushort[] isRep = CreateProbs(NumStates);
        ushort[] isRepG0 = CreateProbs(NumStates);
        ushort[] isRepG1 = CreateProbs(NumStates);
        ushort[] isRepG2 = CreateProbs(NumStates);
        ushort[] isRep0Long = CreateProbs(NumStates << 4);

        ushort[] posSlotProbs = CreateProbs(NumLenToPosStates * (1 << 6));
        ushort[] posDecoders = CreateProbs(NumFullDistances);
        ushort[] posAlignProbs = CreateProbs(AlignTableSize);
        ushort[] litProbs = CreateProbs(0x300 << (lc + lp));

        var lenDecoder = new LenDecoder();
        var repLenDecoder = new LenDecoder();

        int state = 0;
        uint rep0 = 0;
        uint rep1 = 0;
        uint rep2 = 0;
        uint rep3 = 0;
        int outPos = 0;

        while (outPos < destination.Length)
        {
            int posState = outPos & pbMask;
            if (rd.DecodeBit(ref isMatch[(state << 4) + posState]) == 0)
            {
                byte prevByte = outPos > 0 ? destination[outPos - 1] : (byte)0;
                int litState = ((outPos & lpMask) << lc) + (prevByte >> (8 - lc));
                Span<ushort> probs = litProbs.AsSpan(litState * 0x300, 0x300);

                byte lit;
                if (state < 7)
                {
                    uint symbol = 1;
                    do
                    {
                        symbol = (symbol << 1) | rd.DecodeBit(ref probs[(int)symbol]);
                    }
                    while (symbol < 0x100);
                    lit = (byte)symbol;
                }
                else
                {
                    if (rep0 >= (uint)outPos)
                    {
                        throw new InvalidDataException($"LZMA literal match byte offset {rep0} exceeds output position {outPos}.");
                    }

                    uint matchByte = destination[outPos - (int)(rep0 + 1)];
                    uint symbol = 1;
                    do
                    {
                        uint matchBit = (matchByte >> 7) & 1u;
                        matchByte <<= 1;
                        uint bit = rd.DecodeBit(ref probs[(int)(((1u + matchBit) << 8) + symbol)]);
                        symbol = (symbol << 1) | bit;
                        if (matchBit != bit)
                        {
                            while (symbol < 0x100)
                            {
                                symbol = (symbol << 1) | rd.DecodeBit(ref probs[(int)symbol]);
                            }
                            break;
                        }
                    }
                    while (symbol < 0x100);
                    lit = (byte)symbol;
                }

                destination[outPos++] = lit;
                state = state < 4 ? 0 : (state < 10 ? state - 3 : state - 6);
                continue;
            }

            int len;
            if (rd.DecodeBit(ref isRep[state]) == 1)
            {
                if (rd.DecodeBit(ref isRepG0[state]) == 0)
                {
                    if (rd.DecodeBit(ref isRep0Long[(state << 4) + posState]) == 0)
                    {
                        if (rep0 >= (uint)outPos || rep0 >= effectiveDictSize)
                        {
                            throw new InvalidDataException($"Invalid LZMA short-rep distance {rep0} at output position {outPos}.");
                        }

                        destination[outPos] = destination[outPos - (int)(rep0 + 1)];
                        outPos++;
                        state = state < 7 ? 9 : 11;
                        continue;
                    }
                }
                else
                {
                    uint dist;
                    if (rd.DecodeBit(ref isRepG1[state]) == 0)
                    {
                        dist = rep1;
                    }
                    else
                    {
                        if (rd.DecodeBit(ref isRepG2[state]) == 0)
                        {
                            dist = rep2;
                        }
                        else
                        {
                            dist = rep3;
                            rep3 = rep2;
                        }

                        rep2 = rep1;
                    }

                    rep1 = rep0;
                    rep0 = dist;
                }

                len = MatchMinLen + repLenDecoder.Decode(ref rd, posState);
                state = state < 7 ? 8 : 11;
            }
            else
            {
                rep3 = rep2;
                rep2 = rep1;
                rep1 = rep0;
                len = MatchMinLen + lenDecoder.Decode(ref rd, posState);
                state = state < 7 ? 7 : 10;

                int lenToPosState = Math.Min(len - MatchMinLen, NumLenToPosStates - 1);
                uint posSlot = rd.DecodeBitTree(posSlotProbs.AsSpan(lenToPosState * 64, 64), 6);
                if (posSlot < StartPosModelIndex)
                {
                    rep0 = posSlot;
                }
                else
                {
                    int numDirectBits = (int)((posSlot >> 1) - 1);
                    uint dist = (2u | (posSlot & 1u)) << numDirectBits;
                    if (posSlot < EndPosModelIndex)
                    {
                        dist += rd.DecodeBitTreeReverse(posDecoders, (int)(dist - posSlot), numDirectBits);
                    }
                    else
                    {
                        dist += rd.DecodeDirectBits(numDirectBits - NumAlignBits) << NumAlignBits;
                        dist += rd.DecodeBitTreeReverse(posAlignProbs, 0, NumAlignBits);
                    }

                    rep0 = dist;
                    if (rep0 == 0xFFFFFFFFu)
                    {
                        break;
                    }
                }
            }

            if (rep0 >= (uint)outPos || rep0 >= effectiveDictSize)
            {
                throw new InvalidDataException($"Invalid LZMA match distance {rep0} at output position {outPos} (dictSize={effectiveDictSize}).");
            }

            if (outPos + len > destination.Length)
            {
                throw new InvalidDataException($"LZMA match length {len} at position {outPos} exceeds uncompressed size {destination.Length}.");
            }

            int copyPos = outPos - (int)(rep0 + 1);
            for (int i = 0; i < len; i++)
            {
                destination[outPos++] = destination[copyPos++];
            }
        }

        if (outPos != destination.Length)
        {
            throw new InvalidDataException($"LZMA decompressed {outPos} bytes, expected {destination.Length}.");
        }
    }

    private static ushort[] CreateProbs(int count)
    {
        var arr = new ushort[count];
        arr.AsSpan().Fill(ProbInit);
        return arr;
    }

    private ref struct RangeDecoder
    {
        private readonly ReadOnlySpan<byte> _src;
        private int _pos;
        private uint _range;
        private uint _code;

        public RangeDecoder(ReadOnlySpan<byte> payload)
        {
            _src = payload;
            _range = 0xFFFFFFFFu;
            _code = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(1, 4));
            _pos = RangeCoderInitSize;
        }

        public uint DecodeBit(ref ushort prob)
        {
            uint bound = (_range >> NumBitModelTotalBits) * prob;
            uint bit;
            if (_code < bound)
            {
                _range = bound;
                prob = (ushort)(prob + ((BitModelTotal - prob) >> NumMoveBits));
                bit = 0;
            }
            else
            {
                _range -= bound;
                _code -= bound;
                prob = (ushort)(prob - (prob >> NumMoveBits));
                bit = 1;
            }

            Normalize();
            return bit;
        }

        public uint DecodeDirectBits(int numBits)
        {
            uint result = 0;
            for (int i = numBits; i > 0; i--)
            {
                _range >>= 1;
                result <<= 1;
                if (_code >= _range)
                {
                    _code -= _range;
                    result |= 1u;
                }

                Normalize();
            }

            return result;
        }

        public uint DecodeBitTree(Span<ushort> probs, int numBits)
        {
            uint m = 1;
            for (int i = 0; i < numBits; i++)
            {
                m = (m << 1) | DecodeBit(ref probs[(int)m]);
            }

            return m - (1u << numBits);
        }

        public uint DecodeBitTreeReverse(Span<ushort> probs, int startIndex, int numBits)
        {
            uint m = 1;
            uint symbol = 0;
            for (int i = 0; i < numBits; i++)
            {
                uint bit = DecodeBit(ref probs[startIndex + (int)m]);
                m = (m << 1) | bit;
                symbol |= bit << i;
            }

            return symbol;
        }

        private void Normalize()
        {
            if (_range < TopValue)
            {
                if (_pos >= _src.Length)
                {
                    throw new InvalidDataException("Truncated LZMA range coder stream.");
                }

                _range <<= 8;
                _code = (_code << 8) | _src[_pos++];
            }
        }
    }

    private sealed class LenDecoder
    {
        private ushort _choice = ProbInit;
        private ushort _choice2 = ProbInit;
        private readonly ushort[] _lowProbs = CreateProbs(NumPosStatesMax * 8);
        private readonly ushort[] _midProbs = CreateProbs(NumPosStatesMax * 8);
        private readonly ushort[] _highProbs = CreateProbs(256);

        public int Decode(ref RangeDecoder rd, int posState)
        {
            if (rd.DecodeBit(ref _choice) == 0)
            {
                return (int)rd.DecodeBitTree(_lowProbs.AsSpan(posState * 8, 8), 3);
            }

            if (rd.DecodeBit(ref _choice2) == 0)
            {
                return 8 + (int)rd.DecodeBitTree(_midProbs.AsSpan(posState * 8, 8), 3);
            }

            return 16 + (int)rd.DecodeBitTree(_highProbs, 8);
        }
    }
}
