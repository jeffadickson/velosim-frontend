using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text;
using RailwayForge;
using Vfe.Diagnostics;

namespace Vfe.Uhdm;

/// <summary>
/// Pure .NET 11 Cap'n Proto packed stream encoder and decoder (SIMD-accelerated, zero unsafe, NativeAOT-clean).
/// Matches the standard Cap'n Proto packing format used by UHDM Serializer::Save/Restore.
/// </summary>
public static class CapnpPackedStream
{
    public const int DefaultMaxUnpackedBytes = 128 * 1024 * 1024;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte ComputeTag(ReadOnlySpan<byte> word)
    {
        if (Vector64.IsHardwareAccelerated)
        {
            var v = Vector64.Create(word);
            uint eqZero = Vector64.Equals(v, Vector64<byte>.Zero).ExtractMostSignificantBits();
            return (byte)(~eqZero & 0xFFu);
        }
        ulong u = BinaryPrimitives.ReadUInt64LittleEndian(word);
        if (u == 0UL) return 0;
        byte tag = 0;
        for (int b = 0; b < 8; b++)
        {
            if (word[b] != 0)
                tag |= (byte)(1 << b);
        }
        return tag;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte ComputeTagWord(ulong word)
    {
        if (word == 0UL) return 0;
        if (Vector64.IsHardwareAccelerated && BitConverter.IsLittleEndian)
        {
            var v = Vector64.Create(word).AsByte();
            uint eqZero = Vector64.Equals(v, Vector64<byte>.Zero).ExtractMostSignificantBits();
            return (byte)(~eqZero & 0xFFu);
        }
        byte tag = 0;
        for (int b = 0; b < 8; b++)
        {
            if (((word >> (b * 8)) & 0xFFUL) != 0)
                tag |= (byte)(1 << b);
        }
        return tag;
    }

    private static void EnsureCapacity(ref byte[] buf, int needed)
    {
        if (needed <= buf.Length) return;
        int newSize = buf.Length == 0 ? 256 : buf.Length;
        while (newSize < needed)
            newSize = newSize <= int.MaxValue / 2 ? newSize * 2 : needed;
        Array.Resize(ref buf, newSize);
    }

    /// <summary>
    /// Unpacks a Cap'n Proto packed byte stream without throwing exceptions on malformed or oversized input.
    /// </summary>
    public static Result<byte[], VfeError> TryUnpack(ReadOnlySpan<byte> packed, int maxUnpackedBytes = DefaultMaxUnpackedBytes)
    {
        if (maxUnpackedBytes <= 0 || maxUnpackedBytes > 512 * 1024 * 1024)
            return new VfeError.InvalidOption(nameof(maxUnpackedBytes), maxUnpackedBytes.ToString(), "maxUnpackedBytes must be in (0, 512 MiB].");
        if (packed.Length == 0)
            return new VfeError.CapnpFormat("Empty Cap'n Proto packed stream.");

        int initCap = Math.Min(Math.Max(packed.Length * 2, 64), maxUnpackedBytes);
        byte[] output = new byte[initCap];
        int outLen = 0;
        int i = 0;

        while (i < packed.Length)
        {
            byte tag = packed[i++];
            if (tag == 0x00)
            {
                if (i >= packed.Length)
                    return new VfeError.CapnpFormat("Truncated Cap'n Proto zero-word run count.");
                int zeroWords = packed[i++] + 1;
                long addBytes = (long)zeroWords * 8;
                if ((long)outLen + addBytes > maxUnpackedBytes)
                    return new VfeError.CapnpFormat("Cap'n Proto unpacked stream exceeds size limit.");
                int nextLen = outLen + (int)addBytes;
                EnsureCapacity(ref output, nextLen);
                output.AsSpan(outLen, (int)addBytes).Clear();
                outLen = nextLen;
            }
            else if (tag == 0xFF)
            {
                if (i + 8 >= packed.Length)
                    return new VfeError.CapnpFormat("Truncated Cap'n Proto verbatim word or count.");
                if ((long)outLen + 8 > maxUnpackedBytes)
                    return new VfeError.CapnpFormat("Cap'n Proto unpacked stream exceeds size limit.");
                int extraWords = packed[i + 8];
                long totalCopy = 8L + (long)extraWords * 8;
                if (i + 9L + (long)extraWords * 8 > packed.Length)
                    return new VfeError.CapnpFormat("Truncated Cap'n Proto verbatim run payload.");
                if ((long)outLen + totalCopy > maxUnpackedBytes)
                    return new VfeError.CapnpFormat("Cap'n Proto unpacked stream exceeds size limit.");
                EnsureCapacity(ref output, outLen + (int)totalCopy);
                packed.Slice(i, 8).CopyTo(output.AsSpan(outLen, 8));
                outLen += 8;
                i += 9;
                if (extraWords > 0)
                {
                    int extraBytes = extraWords * 8;
                    packed.Slice(i, extraBytes).CopyTo(output.AsSpan(outLen, extraBytes));
                    outLen += extraBytes;
                    i += extraBytes;
                }
            }
            else
            {
                if ((long)outLen + 8 > maxUnpackedBytes)
                    return new VfeError.CapnpFormat("Cap'n Proto unpacked stream exceeds size limit.");
                EnsureCapacity(ref output, outLen + 8);
                var dst = output.AsSpan(outLen, 8);
                int pop = BitOperations.PopCount(tag);
                if (i + pop > packed.Length)
                    return new VfeError.CapnpFormat("Truncated Cap'n Proto packed word.");
                dst.Clear();
                uint m = tag;
                while (m != 0)
                {
                    int b = BitOperations.TrailingZeroCount(m);
                    dst[b] = packed[i++];
                    m &= m - 1;
                }
                outLen += 8;
            }
        }

        if (outLen == output.Length)
            return output;
        byte[] result = GC.AllocateUninitializedArray<byte>(outLen);
        output.AsSpan(0, outLen).CopyTo(result);
        return result;
    }

    public static byte[] Unpack(ReadOnlySpan<byte> packed, int maxUnpackedBytes = DefaultMaxUnpackedBytes) =>
        TryUnpack(packed, maxUnpackedBytes).OrThrow(static err => err is VfeError.InvalidOption opt
            ? new ArgumentOutOfRangeException(opt.Option, opt.Message)
            : new InvalidDataException(err.Message));

    /// <summary>
    /// Packs an unpacked 8-byte-aligned Cap'n Proto message without throwing on invalid alignment.
    /// </summary>
    public static Result<byte[], VfeError> TryPack(ReadOnlySpan<byte> unpacked)
    {
        if (unpacked.Length == 0 || (unpacked.Length & 7) != 0)
            return new VfeError.CapnpFormat("Unpacked Cap'n Proto message must be a non-empty multiple of 8 bytes.");

        byte[] output = new byte[Math.Max(unpacked.Length / 2 + 64, 64)];
        int outLen = 0;
        int wordCount = unpacked.Length >> 3;
        int w = 0;

        while (w < wordCount)
        {
            var slice = unpacked.Slice(w << 3, 8);
            byte tag = ComputeTag(slice);
            EnsureCapacity(ref output, outLen + 10);
            output[outLen++] = tag;

            if (tag == 0x00)
            {
                int run = 0;
                w++;
                while (w < wordCount && run < 255 && BinaryPrimitives.ReadUInt64LittleEndian(unpacked.Slice(w << 3, 8)) == 0UL)
                {
                    run++;
                    w++;
                }
                output[outLen++] = (byte)run;
            }
            else if (tag == 0xFF)
            {
                slice.CopyTo(output.AsSpan(outLen, 8));
                outLen += 8;
                w++;
                int start = w;
                int run = 0;
                while (w < wordCount && run < 255 && BitOperations.PopCount(ComputeTag(unpacked.Slice(w << 3, 8))) >= 6)
                {
                    run++;
                    w++;
                }
                output[outLen++] = (byte)run;
                if (run > 0)
                {
                    int runBytes = run << 3;
                    EnsureCapacity(ref output, outLen + runBytes);
                    unpacked.Slice(start << 3, runBytes).CopyTo(output.AsSpan(outLen, runBytes));
                    outLen += runBytes;
                }
            }
            else
            {
                uint m = tag;
                while (m != 0)
                {
                    int b = BitOperations.TrailingZeroCount(m);
                    output[outLen++] = slice[b];
                    m &= m - 1;
                }
                w++;
            }
        }

        if (outLen == output.Length)
            return output;
        byte[] result = GC.AllocateUninitializedArray<byte>(outLen);
        output.AsSpan(0, outLen).CopyTo(result);
        return result;
    }

    public static byte[] Pack(ReadOnlySpan<byte> unpacked) =>
        TryPack(unpacked).OrThrow(static err => new ArgumentException(err.Message, nameof(unpacked)));

    /// <summary>Measures first, so the result is the only buffer: a large graph packs to many megabytes.</summary>
    internal static byte[] PackSingleSegmentWords(ReadOnlySpan<ulong> words)
    {
        byte[] packed = GC.AllocateUninitializedArray<byte>(PackWords(words, [], write: false));
        PackWords(words, packed, write: true);
        return packed;
    }

    /// <summary>Packs into <paramref name="output"/>, or only counts the bytes. Returns the packed length.</summary>
    private static int PackWords(ReadOnlySpan<ulong> words, Span<byte> output, bool write)
    {
        int totalWords = 1 + words.Length;
        ulong headerWord = (ulong)(uint)words.Length << 32;

        int outLen = 0;
        int w = 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static ulong GetWord(ulong hdr, ReadOnlySpan<ulong> ws, int idx) => idx == 0 ? hdr : ws[idx - 1];

        Span<byte> scratch = stackalloc byte[8];
        while (w < totalWords)
        {
            ulong cur = GetWord(headerWord, words, w);
            byte tag = ComputeTagWord(cur);
            if (write) output[outLen] = tag;
            outLen = checked(outLen + 1);

            if (tag == 0x00)
            {
                int run = 0;
                w++;
                while (w < totalWords && run < 255 && GetWord(headerWord, words, w) == 0UL)
                {
                    run++;
                    w++;
                }
                if (write) output[outLen] = (byte)run;
                outLen++;
            }
            else if (tag == 0xFF)
            {
                if (write) BinaryPrimitives.WriteUInt64LittleEndian(output.Slice(outLen, 8), cur);
                outLen += 8;
                w++;
                int start = w;
                int run = 0;
                while (w < totalWords && run < 255 && BitOperations.PopCount(ComputeTagWord(GetWord(headerWord, words, w))) >= 6)
                {
                    run++;
                    w++;
                }
                if (write) output[outLen] = (byte)run;
                outLen++;
                if (write && BitConverter.IsLittleEndian)
                    MemoryMarshal.AsBytes(words.Slice(start - 1, run)).CopyTo(output[outLen..]);
                else if (write)
                    for (int k = 0; k < run; k++)
                        BinaryPrimitives.WriteUInt64LittleEndian(output.Slice(outLen + (k << 3), 8), words[start - 1 + k]);
                outLen = checked(outLen + (run << 3));
            }
            else
            {
                if (write)
                {
                    BinaryPrimitives.WriteUInt64LittleEndian(scratch, cur);
                    int at = outLen;
                    for (uint m = tag; m != 0; m &= m - 1) output[at++] = scratch[BitOperations.TrailingZeroCount(m)];
                }
                outLen += BitOperations.PopCount(tag);
                w++;
            }
        }

        return outLen;
    }
}

/// <summary>
/// Pure .NET 11 multi-segment Cap'n Proto binary message reader with far-pointer resolution and strict limits.
/// </summary>
public sealed class CapnpMessageReader
{
    public const long DefaultTraversalLimitWords = 64L * 1024 * 1024;
    public const int DefaultNestingLimit = 128;

    private readonly byte[] buffer;
    private readonly int[] segmentOffsets;
    private readonly int[] segmentWordLengths;
    private long remainingWords;
    private readonly int nestingLimit;

    private CapnpMessageReader(byte[] buffer, int[] segmentOffsets, int[] segmentWordLengths, long traversalLimitWords, int nestingLimit)
    {
        this.buffer = buffer;
        this.segmentOffsets = segmentOffsets;
        this.segmentWordLengths = segmentWordLengths;
        remainingWords = traversalLimitWords;
        this.nestingLimit = nestingLimit;
    }

    /// <summary>
    /// Unpacks and parses a Cap'n Proto packed stream without throwing exceptions on invalid input.
    /// </summary>
    public static Result<CapnpMessageReader, VfeError> TryFromPacked(ReadOnlySpan<byte> packed, int maxUnpackedBytes = CapnpPackedStream.DefaultMaxUnpackedBytes,
        long traversalLimitWords = DefaultTraversalLimitWords, int nestingLimit = DefaultNestingLimit) =>
        CapnpPackedStream.TryUnpack(packed, maxUnpackedBytes)
            .Bind((traversalLimitWords, nestingLimit), static (unpacked, state) =>
                TryFromUnpacked(unpacked, state.traversalLimitWords, state.nestingLimit));

    public static CapnpMessageReader FromPacked(ReadOnlySpan<byte> packed, int maxUnpackedBytes = CapnpPackedStream.DefaultMaxUnpackedBytes,
        long traversalLimitWords = DefaultTraversalLimitWords, int nestingLimit = DefaultNestingLimit) =>
        TryFromPacked(packed, maxUnpackedBytes, traversalLimitWords, nestingLimit).OrThrow(static err => err is VfeError.InvalidOption opt
            ? new ArgumentOutOfRangeException(opt.Option, opt.Message)
            : new InvalidDataException(err.Message));

    /// <summary>
    /// Parses an unpacked Cap'n Proto message buffer without throwing exceptions on malformed segment tables.
    /// </summary>
    public static Result<CapnpMessageReader, VfeError> TryFromUnpacked(byte[] unpacked, long traversalLimitWords = DefaultTraversalLimitWords, int nestingLimit = DefaultNestingLimit)
    {
        ArgumentNullException.ThrowIfNull(unpacked);
        if (traversalLimitWords <= 0)
            return new VfeError.InvalidOption(nameof(traversalLimitWords), traversalLimitWords.ToString(), "traversalLimitWords must be positive.");
        if (nestingLimit is <= 0 or > 1024)
            return new VfeError.InvalidOption(nameof(nestingLimit), nestingLimit.ToString(), "nestingLimit must be in [1, 1024].");
        if (unpacked.Length < 8 || (unpacked.Length & 7) != 0)
            return new VfeError.CapnpFormat("Cap'n Proto message must be at least 8 bytes and word-aligned.");

        uint segmentCountMinusOne = BinaryPrimitives.ReadUInt32LittleEndian(unpacked.AsSpan(0, 4));
        if (segmentCountMinusOne >= 4096)
            return new VfeError.CapnpFormat("Cap'n Proto segment count exceeds limit.");
        int segmentCount = (int)segmentCountMinusOne + 1;

        long headerInt32Count = 1L + segmentCount;
        long headerBytes = ((headerInt32Count + 1) / 2) * 8;
        if (headerBytes > unpacked.Length)
            return new VfeError.CapnpFormat("Truncated Cap'n Proto segment table.");

        var offsets = new int[segmentCount];
        var wordLengths = new int[segmentCount];
        long cursor = headerBytes;
        for (int s = 0; s < segmentCount; s++)
        {
            uint words = BinaryPrimitives.ReadUInt32LittleEndian(unpacked.AsSpan(4 + s * 4, 4));
            long byteLen = (long)words * 8;
            if (words > int.MaxValue / 8 || cursor + byteLen > unpacked.Length)
                return new VfeError.CapnpFormat($"Cap'n Proto segment {s} exceeds message bounds.");
            offsets[s] = (int)cursor;
            wordLengths[s] = (int)words;
            cursor += byteLen;
        }

        if (segmentCount == 0 || wordLengths[0] < 1)
            return new VfeError.CapnpFormat("Cap'n Proto root segment is empty.");

        return new CapnpMessageReader(unpacked, offsets, wordLengths, traversalLimitWords, nestingLimit);
    }

    public static CapnpMessageReader FromUnpacked(byte[] unpacked, long traversalLimitWords = DefaultTraversalLimitWords, int nestingLimit = DefaultNestingLimit) =>
        TryFromUnpacked(unpacked, traversalLimitWords, nestingLimit).OrThrow(static err => err is VfeError.InvalidOption opt
            ? new ArgumentOutOfRangeException(opt.Option, opt.Message)
            : new InvalidDataException(err.Message));

    public CapnpStruct GetRootStruct() => ReadStructAtPointer(0, 0, 0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ulong ReadWord(int segment, int wordIndex)
    {
        if ((uint)segment >= (uint)segmentOffsets.Length)
            throw new InvalidDataException("Cap'n Proto segment index out of range.");
        if ((uint)wordIndex >= (uint)segmentWordLengths[segment])
            throw new InvalidDataException("Cap'n Proto word index out of range.");
        return BinaryPrimitives.ReadUInt64LittleEndian(buffer.AsSpan(segmentOffsets[segment] + (wordIndex << 3), 8));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ReadOnlySpan<byte> SliceBytes(int segment, int startWord, int byteLength)
    {
        if ((uint)segment >= (uint)segmentOffsets.Length)
            throw new InvalidDataException("Cap'n Proto segment index out of range.");
        if (startWord < 0 || byteLength < 0)
            throw new InvalidDataException("Cap'n Proto negative slice offset or length.");
        long segBytes = (long)segmentWordLengths[segment] * 8;
        long startByte = (long)startWord * 8;
        if (startByte + byteLength > segBytes)
            throw new InvalidDataException("Cap'n Proto slice exceeds segment bounds.");
        return buffer.AsSpan(segmentOffsets[segment] + (int)startByte, byteLength);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void AccountWords(long words)
    {
        if (words < 0) throw new InvalidDataException("Negative Cap'n Proto word count.");
        if (Interlocked.Add(ref remainingWords, -Math.Max(1, words)) < 0)
            throw new InvalidDataException("Cap'n Proto traversal word budget exceeded.");
    }

    private (int Segment, int TargetWord, ulong PointerWord) ResolveFar(int segment, int pointerWordIndex)
    {
        ulong raw = ReadWord(segment, pointerWordIndex);
        int kind = (int)(raw & 0x3);
        if (kind != 2) return (segment, pointerWordIndex, raw);

        bool isDoubleFar = ((raw >> 2) & 1) != 0;
        int padOffset = (int)((raw >> 3) & 0x1FFFFFFF);
        uint targetSegU = (uint)(raw >> 32);
        if (targetSegU >= (uint)segmentOffsets.Length)
            throw new InvalidDataException("Cap'n Proto far pointer segment index out of range.");
        int targetSegment = (int)targetSegU;

        if (!isDoubleFar)
        {
            AccountWords(1);
            ulong landing = ReadWord(targetSegment, padOffset);
            if ((landing & 0x3) == 2)
                throw new InvalidDataException("Nested Cap'n Proto far pointer is invalid.");
            return (targetSegment, padOffset, landing);
        }

        AccountWords(2);
        ulong farToContent = ReadWord(targetSegment, padOffset);
        ulong tagWord = ReadWord(targetSegment, padOffset + 1);
        if ((farToContent & 0x3) != 2 || ((farToContent >> 2) & 1) != 0)
            throw new InvalidDataException("Invalid Cap'n Proto double-far landing pad.");
        if ((tagWord & 0x3) is not (0 or 1) || (tagWord & 0xFFFFFFFCUL) != 0)
            throw new InvalidDataException("Invalid Cap'n Proto double-far tag word.");
        int contentWord = (int)((farToContent >> 3) & 0x1FFFFFFF);
        uint contentSegU = (uint)(farToContent >> 32);
        if (contentSegU >= (uint)segmentOffsets.Length)
            throw new InvalidDataException("Cap'n Proto double-far content segment out of range.");
        return ((int)contentSegU, contentWord - 1, tagWord);
    }

    internal CapnpStruct ReadStructAtPointer(int segment, int pointerWordIndex, int depth)
    {
        if (depth >= nestingLimit)
            throw new InvalidDataException("Cap'n Proto nesting limit exceeded.");
        var (seg, ptrWordIdx, raw) = ResolveFar(segment, pointerWordIndex);
        if (raw == 0) return CapnpStruct.Empty(this, depth + 1);
        if ((raw & 0x3) != 0)
            throw new InvalidDataException($"Expected Cap'n Proto struct pointer, got kind {raw & 0x3}.");

        int offset = ((int)(uint)raw) >> 2;
        int dataWords = (ushort)(raw >> 32);
        int pointerCount = (ushort)(raw >> 48);
        long targetWord = (long)ptrWordIdx + 1 + offset;
        long totalWords = (long)dataWords + pointerCount;
        if (targetWord < 0 || targetWord + totalWords > segmentWordLengths[seg])
            throw new InvalidDataException("Cap'n Proto struct extends outside segment bounds.");
        AccountWords(totalWords);
        return new CapnpStruct(this, seg, (int)targetWord, dataWords, pointerCount, depth + 1);
    }

    internal CapnpList ReadListAtPointer(int segment, int pointerWordIndex, int depth)
    {
        if (depth >= nestingLimit)
            throw new InvalidDataException("Cap'n Proto nesting limit exceeded.");
        var (seg, ptrWordIdx, raw) = ResolveFar(segment, pointerWordIndex);
        if (raw == 0) return CapnpList.Empty(this, depth + 1);
        if ((raw & 0x3) != 1)
            throw new InvalidDataException($"Expected Cap'n Proto list pointer, got kind {raw & 0x3}.");

        int offset = ((int)(uint)raw) >> 2;
        int elementSize = (int)((raw >> 32) & 0x7);
        int elementCount = (int)((raw >> 35) & 0x1FFFFFFF);
        long targetWord = (long)ptrWordIdx + 1 + offset;

        if (elementSize == 7)
        {
            if (targetWord < 0 || targetWord >= segmentWordLengths[seg])
                throw new InvalidDataException("Cap'n Proto composite list tag word out of bounds.");
            ulong tag = ReadWord(seg, (int)targetWord);
            if ((tag & 0x3) != 0)
                throw new InvalidDataException("Invalid Cap'n Proto composite list tag word.");
            int count = (int)((tag >> 2) & 0x3FFFFFFF);
            int dataWords = (ushort)(tag >> 32);
            int pointerCount = (ushort)(tag >> 48);
            long wordsRequired = (long)count * (dataWords + pointerCount);
            if (wordsRequired != elementCount)
                throw new InvalidDataException("Cap'n Proto composite list word count mismatch.");
            long firstElementWord = targetWord + 1;
            if (firstElementWord < 0 || firstElementWord + wordsRequired > segmentWordLengths[seg])
                throw new InvalidDataException("Cap'n Proto composite list exceeds segment bounds.");
            AccountWords(1 + wordsRequired);
            return new CapnpList(this, seg, (int)firstElementWord, elementSize, count, dataWords, pointerCount, depth + 1);
        }

        long listWords = elementSize switch
        {
            0 => 0,
            1 => ((long)elementCount + 63) / 64,
            2 => ((long)elementCount + 7) / 8,
            3 => ((long)elementCount + 3) / 4,
            4 => ((long)elementCount + 1) / 2,
            5 or 6 => elementCount,
            _ => throw new InvalidDataException("Unknown Cap'n Proto list element size.")
        };
        if (targetWord < 0 || targetWord + listWords > segmentWordLengths[seg])
            throw new InvalidDataException("Cap'n Proto list exceeds segment bounds.");
        AccountWords(listWords);
        return new CapnpList(this, seg, (int)targetWord, elementSize, elementCount, 0, 0, depth + 1);
    }
}

public readonly struct CapnpStruct
{
    private readonly CapnpMessageReader? reader;
    private readonly int segment;
    private readonly int dataWordStart;
    public int DataWords { get; }
    public int PointerCount { get; }
    private readonly int depth;
    public bool IsNull => reader is null || (DataWords == 0 && PointerCount == 0 && dataWordStart < 0);

    internal CapnpStruct(CapnpMessageReader reader, int segment, int dataWordStart, int dataWords, int pointerCount, int depth)
    {
        this.reader = reader;
        this.segment = segment;
        this.dataWordStart = dataWordStart;
        DataWords = dataWords;
        PointerCount = pointerCount;
        this.depth = depth;
    }

    internal static CapnpStruct Empty(CapnpMessageReader reader, int depth) => new(reader, 0, -1, 0, 0, depth);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool ReadBool(int bitOffset)
    {
        if (reader is null || bitOffset < 0) return false;
        int word = bitOffset >> 6;
        if (word >= DataWords) return false;
        ulong w = reader.ReadWord(segment, dataWordStart + word);
        return ((w >> (bitOffset & 63)) & 1UL) != 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort ReadUInt16(int byteOffset)
    {
        if (reader is null || byteOffset < 0 || byteOffset + 2 > DataWords * 8) return 0;
        return BinaryPrimitives.ReadUInt16LittleEndian(reader.SliceBytes(segment, dataWordStart, DataWords * 8).Slice(byteOffset, 2));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint ReadUInt32(int byteOffset)
    {
        if (reader is null || byteOffset < 0 || byteOffset + 4 > DataWords * 8) return 0;
        return BinaryPrimitives.ReadUInt32LittleEndian(reader.SliceBytes(segment, dataWordStart, DataWords * 8).Slice(byteOffset, 4));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ulong ReadUInt64(int byteOffset)
    {
        if (reader is null || byteOffset < 0 || byteOffset + 8 > DataWords * 8) return 0;
        return BinaryPrimitives.ReadUInt64LittleEndian(reader.SliceBytes(segment, dataWordStart, DataWords * 8).Slice(byteOffset, 8));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long ReadInt64(int byteOffset) => unchecked((long)ReadUInt64(byteOffset));

    public CapnpStruct ReadStruct(int pointerIndex)
    {
        if (reader is null || pointerIndex < 0 || pointerIndex >= PointerCount)
            return reader is null ? default : Empty(reader, depth + 1);
        return reader.ReadStructAtPointer(segment, dataWordStart + DataWords + pointerIndex, depth);
    }

    public CapnpList ReadList(int pointerIndex)
    {
        if (reader is null || pointerIndex < 0 || pointerIndex >= PointerCount)
            return reader is null ? default : CapnpList.Empty(reader, depth + 1);
        return reader.ReadListAtPointer(segment, dataWordStart + DataWords + pointerIndex, depth);
    }

    public string ReadText(int pointerIndex) => ReadList(pointerIndex).AsText();
}

public readonly struct CapnpList
{
    private readonly CapnpMessageReader? reader;
    private readonly int segment;
    private readonly int firstWord;
    private readonly int elementSize;
    private readonly int structDataWords;
    private readonly int structPointerCount;
    private readonly int depth;

    public int Count { get; }

    internal CapnpList(CapnpMessageReader reader, int segment, int firstWord, int elementSize, int count, int structDataWords, int structPointerCount, int depth)
    {
        this.reader = reader;
        this.segment = segment;
        this.firstWord = firstWord;
        this.elementSize = elementSize;
        Count = count;
        this.structDataWords = structDataWords;
        this.structPointerCount = structPointerCount;
        this.depth = depth;
    }

    internal static CapnpList Empty(CapnpMessageReader reader, int depth) => new(reader, 0, 0, 0, 0, 0, 0, depth);

    public string AsText()
    {
        if (reader is null || Count == 0) return string.Empty;
        if (elementSize != 2) throw new InvalidDataException($"Expected byte list for Cap'n Proto Text, got {elementSize}.");
        var bytes = reader.SliceBytes(segment, firstWord, Count);
        int len = bytes.Length > 0 && bytes[^1] == 0 ? bytes.Length - 1 : bytes.Length;
        return Encoding.UTF8.GetString(bytes.Slice(0, len));
    }

    public ulong ReadUInt64(int index)
    {
        if (reader is null || (uint)index >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));
        if (elementSize != 5) throw new InvalidDataException($"Expected 8-byte Cap'n Proto list, got {elementSize}.");
        return reader.ReadWord(segment, firstWord + index);
    }

    public string ReadText(int index)
    {
        if (reader is null || (uint)index >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));
        if (elementSize != 6) throw new InvalidDataException($"Expected pointer list for List(Text), got {elementSize}.");
        return reader.ReadListAtPointer(segment, firstWord + index, depth).AsText();
    }

    public CapnpStruct ReadStruct(int index)
    {
        if (reader is null || (uint)index >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));
        if (elementSize == 7)
        {
            int stride = structDataWords + structPointerCount;
            return new CapnpStruct(reader, segment, firstWord + index * stride, structDataWords, structPointerCount, depth);
        }
        if (elementSize == 6) return reader.ReadStructAtPointer(segment, firstWord + index, depth);
        if (elementSize == 0) return CapnpStruct.Empty(reader, depth);
        if (elementSize == 5) return new CapnpStruct(reader, segment, firstWord + index, 1, 0, depth);
        throw new InvalidDataException($"Unsupported Cap'n Proto struct list element size {elementSize}.");
    }
}

/// <summary>
/// Pure .NET 11 single-segment Cap'n Proto binary message writer for serializing UHDM databases.
/// Uses CollectionsMarshal.SetCount + MemoryMarshal for zero-intermediate-copy packing.
/// </summary>
public sealed class CapnpMessageWriter
{
    private readonly List<ulong> words;

    public CapnpMessageWriter(int initialWordCapacity = 4096)
    {
        words = [with(capacity: Math.Max(initialWordCapacity, 16)), 0UL];
    }

    /// <summary>Makes room for this many more words, so that writing them does not resize the buffer.</summary>
    public void Reserve(long more)
    {
        long needed = Math.Min(words.Count + more, Array.MaxLength);
        if (needed > words.Capacity) words.Capacity = (int)needed;
    }

    /// <summary>Words that <see cref="WriteText"/> uses for this text, with its terminating zero.</summary>
    public static int TextWords(ReadOnlySpan<char> text) => (checked(Encoding.UTF8.GetByteCount(text) + 1) + 7) >> 3;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int AllocZeroWords(int count)
    {
        int start = words.Count;
        int next = checked(start + count);
        CollectionsMarshal.SetCount(words, next);
        CollectionsMarshal.AsSpan(words).Slice(start, count).Clear();
        return start;
    }

    public int AllocateStruct(int pointerWordIndex, int dataWords, int pointerCount)
    {
        int startWord = AllocZeroWords(dataWords + pointerCount);
        WriteStructPointer(pointerWordIndex, startWord, dataWords, pointerCount);
        return startWord;
    }

    public int AllocateCompositeStructList(int pointerWordIndex, int count, int dataWords, int pointerCount)
    {
        if (count == 0) { words[pointerWordIndex] = 0UL; return -1; }
        int totalElementWords = checked(count * (dataWords + pointerCount));
        int tagWordIndex = AllocZeroWords(1 + totalElementWords);
        ulong tag = ((ulong)(uint)count << 2) | ((ulong)(ushort)dataWords << 32) | ((ulong)(ushort)pointerCount << 48);
        words[tagWordIndex] = tag;
        WriteListPointer(pointerWordIndex, tagWordIndex, 7, totalElementWords);
        return tagWordIndex + 1;
    }

    public int AllocateUInt64List(int pointerWordIndex, ReadOnlySpan<ulong> values)
    {
        if (values.Length == 0) { words[pointerWordIndex] = 0UL; return -1; }
        int startWord = words.Count;
        CollectionsMarshal.SetCount(words, checked(startWord + values.Length));
        values.CopyTo(CollectionsMarshal.AsSpan(words).Slice(startWord, values.Length));
        WriteListPointer(pointerWordIndex, startWord, 5, values.Length);
        return startWord;
    }

    public int AllocatePointerList(int pointerWordIndex, int count)
    {
        if (count == 0) { words[pointerWordIndex] = 0UL; return -1; }
        int startWord = AllocZeroWords(count);
        WriteListPointer(pointerWordIndex, startWord, 6, count);
        return startWord;
    }

    public void WriteText(int pointerWordIndex, ReadOnlySpan<char> text)
    {
        int utf8Len = Encoding.UTF8.GetByteCount(text);
        int byteCount = checked(utf8Len + 1);
        int wordCount = (byteCount + 7) >> 3;
        int startWord = AllocZeroWords(wordCount);
        if (utf8Len > 0)
        {
            if (BitConverter.IsLittleEndian)
            {
                var dstBytes = MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(words).Slice(startWord, wordCount));
                Encoding.UTF8.GetBytes(text, dstBytes);
            }
            else
            {
                byte[] utf8 = utf8Len <= 256 ? [] : new byte[utf8Len];
                Span<byte> buf = utf8Len <= 256 ? stackalloc byte[utf8Len] : utf8;
                Encoding.UTF8.GetBytes(text, buf);
                Span<byte> wbuf = stackalloc byte[8];
                for (int w = 0; w < wordCount; w++)
                {
                    wbuf.Clear();
                    int srcOffset = w << 3;
                    int copy = Math.Clamp(utf8Len - srcOffset, 0, 8);
                    if (copy > 0) buf.Slice(srcOffset, copy).CopyTo(wbuf);
                    words[startWord + w] = BinaryPrimitives.ReadUInt64LittleEndian(wbuf);
                }
            }
        }
        WriteListPointer(pointerWordIndex, startWord, 2, byteCount);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetBool(int structDataWordStart, int bitOffset, bool value)
    {
        if (!value) return;
        int wordIdx = structDataWordStart + (bitOffset >> 6);
        words[wordIdx] |= 1UL << (bitOffset & 63);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetUInt16(int structDataWordStart, int byteOffset, ushort value)
    {
        int wordIdx = structDataWordStart + (byteOffset >> 3);
        int shift = (byteOffset & 7) << 3;
        words[wordIdx] = (words[wordIdx] & ~(0xFFFFUL << shift)) | ((ulong)value << shift);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetUInt32(int structDataWordStart, int byteOffset, uint value)
    {
        int wordIdx = structDataWordStart + (byteOffset >> 3);
        int shift = (byteOffset & 7) << 3;
        words[wordIdx] = (words[wordIdx] & ~(0xFFFFFFFFUL << shift)) | ((ulong)value << shift);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetUInt64(int structDataWordStart, int byteOffset, ulong value) =>
        words[structDataWordStart + (byteOffset >> 3)] = value;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetInt64(int structDataWordStart, int byteOffset, long value) =>
        SetUInt64(structDataWordStart, byteOffset, unchecked((ulong)value));

    private void WriteStructPointer(int pointerWordIndex, int targetWord, int dataWords, int pointerCount)
    {
        long offset = (long)targetWord - (pointerWordIndex + 1L);
        if (offset < -(1L << 29) || offset >= (1L << 29))
            throw new InvalidOperationException("Cap'n Proto struct pointer offset exceeds 30-bit signed range.");
        ulong low = unchecked((uint)(int)offset << 2);
        words[pointerWordIndex] = low | ((ulong)(ushort)dataWords << 32) | ((ulong)(ushort)pointerCount << 48);
    }

    private void WriteListPointer(int pointerWordIndex, int targetWord, int elementSize, int elementCount)
    {
        long offset = (long)targetWord - (pointerWordIndex + 1L);
        if (offset < -(1L << 29) || offset >= (1L << 29))
            throw new InvalidOperationException("Cap'n Proto list pointer offset exceeds 30-bit signed range.");
        if ((uint)elementCount >= (1u << 29))
            throw new InvalidOperationException("Cap'n Proto list element count exceeds 29-bit limit.");
        ulong low = 1UL | unchecked((uint)(int)offset << 2);
        words[pointerWordIndex] = low | ((ulong)(uint)elementSize << 32) | ((ulong)(uint)elementCount << 35);
    }

    public byte[] ToUnpackedBytes()
    {
        byte[] result = GC.AllocateUninitializedArray<byte>((1 + words.Count) * 8);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(0, 4), 0U);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4, 4), (uint)words.Count);
        var span = CollectionsMarshal.AsSpan(words);
        if (BitConverter.IsLittleEndian)
        {
            MemoryMarshal.AsBytes(span).CopyTo(result.AsSpan(8));
        }
        else
        {
            for (int i = 0; i < span.Length; i++)
                BinaryPrimitives.WriteUInt64LittleEndian(result.AsSpan((1 + i) * 8, 8), span[i]);
        }
        return result;
    }

    public byte[] ToPackedBytes() =>
        CapnpPackedStream.PackSingleSegmentWords(CollectionsMarshal.AsSpan(words));
}
