// The encoder half of libavcodec/pcm.c.
//
// The decoder half is PcmDecoder. This is the same table of formats read the other way: one
// output byte pattern per codec id, from input samples in whatever format that codec declares.
//
// WHAT THE SHIFT AND THE OFFSET ARE FOR. The C's ENCODE macro is
// "v = (*samples++ >> shift) + offset", and both arguments carry real information:
//
//   * the SHIFT is how a 24-bit format is fed. pcm_s24le declares S32 input, so its samples
//     arrive left-aligned in 32 bits and the low 8 are dropped - shift 8. Everything else
//     shifts by nothing.
//   * the OFFSET is how an UNSIGNED format is made. pcm_u16le is pcm_s16le with 0x8000 added,
//     pcm_u32le with 0x80000000, pcm_u24le with 0x800000, and pcm_s8 is pcm_u8 with 128
//     SUBTRACTED - the C writes that one as an offset of -128 over a uint8_t input, which
//     wraps on purpose.
//
// THE HOST'S ENDIANNESS IS PART OF THE C, not an implementation detail to tidy away: under
// HAVE_BIGENDIAN the little-endian formats are the ones needing byte swaps and the big-endian
// ones fall through to a memcpy, and without it the reverse. Both arrangements are translated,
// chosen by BitConverter.IsLittleEndian, because a port that assumed one would be wrong on the
// other and silently - the bytes would still be the right LENGTH.

using System;
using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace MediaKernel.Core.Codecs.Audio.Pcm;

/// <summary>
/// <c>pcm_encode_frame</c> and <c>pcm_encode_init</c>: raw PCM in every format WAV and AIFF
/// carry, plus the companding ones.
/// </summary>
public static class PcmEncoder
{
    /// <summary>
    /// <c>pcm_encode_init</c>: the geometry a muxer needs, which the C stores on the codec
    /// context.
    /// </summary>
    /// <remarks>
    /// <c>frame_size = 0</c> in the C means "any number of samples per call", which is what
    /// makes a PCM encoder usable without buffering. The three figures returned are
    /// <c>bits_per_coded_sample</c>, <c>block_align</c> and <c>bit_rate</c>, computed exactly
    /// as the C does - the block alignment is channels times bytes per sample, and the bit rate
    /// follows from it, so a caller never derives either from a guess about the format.
    /// </remarks>
    public static (int BitsPerCodedSample, int BlockAlign, long BitRate) EncodeInit(
        PcmCodecId codec, int channels, int sampleRate)
    {
        if (channels < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(channels), channels,
                "PCM needs at least one channel.");
        }

        int bits = BitsPerCodedSample(codec);
        int blockAlign = channels * bits / 8;

        return (bits, blockAlign, (long)blockAlign * 8 * sampleRate);
    }

    /// <summary>
    /// <c>av_get_bits_per_sample</c> for the PCM ids - what a coded sample occupies, which is
    /// not always what the input sample occupies.
    /// </summary>
    public static int BitsPerCodedSample(PcmCodecId codec) => codec switch
    {
        PcmCodecId.S8 or PcmCodecId.U8 or PcmCodecId.S8Planar
            or PcmCodecId.Alaw or PcmCodecId.Mulaw or PcmCodecId.Vidc => 8,

        PcmCodecId.S16Le or PcmCodecId.S16Be or PcmCodecId.U16Le or PcmCodecId.U16Be
            or PcmCodecId.S16LePlanar or PcmCodecId.S16BePlanar => 16,

        PcmCodecId.S24Le or PcmCodecId.S24Be or PcmCodecId.U24Le or PcmCodecId.U24Be
            or PcmCodecId.S24LePlanar or PcmCodecId.S24Daud => 24,

        PcmCodecId.S32Le or PcmCodecId.S32Be or PcmCodecId.U32Le or PcmCodecId.U32Be
            or PcmCodecId.S32LePlanar or PcmCodecId.F32Le or PcmCodecId.F32Be => 32,

        PcmCodecId.S64Le or PcmCodecId.S64Be or PcmCodecId.F64Le or PcmCodecId.F64Be => 64,

        // Unknown input fails loudly: a zero here would make block_align zero and the muxer
        // would write a header describing a stream of nothing.
        _ => throw new NotSupportedException(
            $"PCM encoder: {codec} has no coded sample size here. The decoder's format list is "
            + "the scope, and a format outside it must be added deliberately rather than "
            + "defaulted to a size."),
    };

    /// <summary>The input sample size in bytes - what the codec DECLARES it takes.</summary>
    /// <remarks>
    /// Not the same as the coded size, and that is the whole reason the shift exists: pcm_s24le
    /// codes 3 bytes from a 4-byte sample. The alaw and mulaw encoders take S16 and code one
    /// byte.
    /// </remarks>
    public static int InputSampleBytes(PcmCodecId codec) => codec switch
    {
        PcmCodecId.U8 or PcmCodecId.S8 or PcmCodecId.S8Planar => 1,

        PcmCodecId.S16Le or PcmCodecId.S16Be or PcmCodecId.U16Le or PcmCodecId.U16Be
            or PcmCodecId.S16LePlanar or PcmCodecId.S16BePlanar
            or PcmCodecId.Alaw or PcmCodecId.Mulaw or PcmCodecId.Vidc
            or PcmCodecId.S24Daud => 2,

        PcmCodecId.S24Le or PcmCodecId.S24Be or PcmCodecId.U24Le or PcmCodecId.U24Be
            or PcmCodecId.S24LePlanar
            or PcmCodecId.S32Le or PcmCodecId.S32Be or PcmCodecId.U32Le or PcmCodecId.U32Be
            or PcmCodecId.S32LePlanar or PcmCodecId.F32Le or PcmCodecId.F32Be => 4,

        PcmCodecId.S64Le or PcmCodecId.S64Be or PcmCodecId.F64Le or PcmCodecId.F64Be => 8,

        _ => throw new NotSupportedException(
            $"PCM encoder: {codec} has no declared input sample size here."),
    };

    /// <summary>
    /// <c>pcm_encode_frame</c>: <paramref name="samples"/> input samples in the codec's own
    /// format, written to <paramref name="destination"/> as that codec's bytes.
    /// </summary>
    /// <param name="samples">
    /// Interleaved input in the codec's declared format, or one channel after another for a
    /// planar id. Its length must be <paramref name="count"/> times
    /// <see cref="InputSampleBytes"/>.
    /// </param>
    /// <param name="count">
    /// <c>n</c> in the C: <c>nb_samples * channels</c>, the TOTAL sample count across channels
    /// rather than per channel.
    /// </param>
    /// <returns>Bytes written.</returns>
    public static int EncodeFrame(PcmCodecId codec, ReadOnlySpan<byte> samples, int count,
                                  int channels, Span<byte> destination)
    {
        if (count < 0)
            throw new ArgumentOutOfRangeException(nameof(count), count, "a sample count");

        int sampleSize = BitsPerCodedSample(codec) / 8;
        int inputSize = InputSampleBytes(codec);
        int needed = count * sampleSize;

        if (samples.Length < count * inputSize)
        {
            throw new ArgumentException(
                $"PCM encoder: {count} sample(s) of {codec} need {count * inputSize} input "
                + $"byte(s) and {samples.Length} were given.", nameof(samples));
        }

        if (destination.Length < needed)
        {
            throw new ArgumentException(
                $"PCM encoder: {count} sample(s) of {codec} need {needed} output byte(s) and "
                + $"{destination.Length} were given. ff_get_encode_buffer sizes this exactly in "
                + "the C, so a short buffer is a caller using the wrong block alignment.",
                nameof(destination));
        }

        bool hostLittleEndian = BitConverter.IsLittleEndian;

        switch (codec)
        {
            // ── Unsigned, by offsetting the signed form ──────────────────────────
            case PcmCodecId.U32Le:
                EncodeU32(samples, count, destination, littleEndian: true, 0x80000000u);
                return needed;
            case PcmCodecId.U32Be:
                EncodeU32(samples, count, destination, littleEndian: false, 0x80000000u);
                return needed;
            case PcmCodecId.U16Le:
                EncodeU16(samples, count, destination, littleEndian: true, 0x8000);
                return needed;
            case PcmCodecId.U16Be:
                EncodeU16(samples, count, destination, littleEndian: false, 0x8000);
                return needed;

            // ── 24-bit: the shift of 8 off a 32-bit input ────────────────────────
            case PcmCodecId.S24Le:
                Encode24(samples, count, destination, littleEndian: true, 0u);
                return needed;
            case PcmCodecId.S24Be:
                Encode24(samples, count, destination, littleEndian: false, 0u);
                return needed;
            case PcmCodecId.U24Le:
                Encode24(samples, count, destination, littleEndian: true, 0x800000u);
                return needed;
            case PcmCodecId.U24Be:
                Encode24(samples, count, destination, littleEndian: false, 0x800000u);
                return needed;
            case PcmCodecId.S24LePlanar:
                EncodePlanar24(samples, count, channels, destination);
                return needed;

            // ── 8-bit. s8 is u8 with 128 subtracted, which the C writes as an offset
            //    of -128 over a uint8_t and lets wrap. ─────────────────────────────
            case PcmCodecId.U8:
                samples[..needed].CopyTo(destination);
                return needed;
            case PcmCodecId.S8:
                for (int i = 0; i < count; i++)
                    destination[i] = (byte)(samples[i] - 128);
                return needed;
            case PcmCodecId.S8Planar:
                // One channel after another, and the C divides n by the channel count first.
                for (int i = 0; i < count; i++)
                    destination[i] = (byte)(samples[i] - 128);
                return needed;

            // ── Companding: one byte from a 16-bit sample through a 16,384-entry LUT ──
            case PcmCodecId.Alaw:
                EncodeXlaw(samples, count, destination, PcmEncodeTables.LinearToAlaw);
                return needed;
            case PcmCodecId.Mulaw:
                EncodeXlaw(samples, count, destination, PcmEncodeTables.LinearToUlaw);
                return needed;
            case PcmCodecId.Vidc:
                EncodeXlaw(samples, count, destination, PcmEncodeTables.LinearToVidc);
                return needed;

            // ── D-Cinema's 24-bit, whose bits are REVERSED within each byte ──────
            case PcmCodecId.S24Daud:
                EncodeS24Daud(samples, count, destination);
                return needed;

            // ── The straight ones. On a little-endian host the LE formats are a copy
            //    and the BE formats are swapped; the C's HAVE_BIGENDIAN arms are the
            //    other way round, and both are translated. ─────────────────────────
            case PcmCodecId.S16Le or PcmCodecId.S16LePlanar:
                CopyOrSwap(samples, count, destination, 2, swap: !hostLittleEndian);
                return needed;
            case PcmCodecId.S16Be or PcmCodecId.S16BePlanar:
                CopyOrSwap(samples, count, destination, 2, swap: hostLittleEndian);
                return needed;
            case PcmCodecId.S32Le or PcmCodecId.F32Le or PcmCodecId.S32LePlanar:
                CopyOrSwap(samples, count, destination, 4, swap: !hostLittleEndian);
                return needed;
            case PcmCodecId.S32Be or PcmCodecId.F32Be:
                CopyOrSwap(samples, count, destination, 4, swap: hostLittleEndian);
                return needed;
            case PcmCodecId.S64Le or PcmCodecId.F64Le:
                CopyOrSwap(samples, count, destination, 8, swap: !hostLittleEndian);
                return needed;
            case PcmCodecId.S64Be or PcmCodecId.F64Be:
                CopyOrSwap(samples, count, destination, 8, swap: hostLittleEndian);
                return needed;

            default:
                throw new NotSupportedException(
                    $"PCM encoder: {codec} is not encoded here. The scope is what the decoder "
                    + "reads, and an unlisted format throws rather than writing bytes in some "
                    + "other format's layout - silent wrong-format output is indistinguishable "
                    + "from correct output until something plays it.");
        }
    }

    /// <summary>A straight copy, or a per-sample byte reversal when the host disagrees.</summary>
    private static void CopyOrSwap(ReadOnlySpan<byte> samples, int count, Span<byte> destination,
                                   int width, bool swap)
    {
        if (!swap)
        {
            samples[..(count * width)].CopyTo(destination);
            return;
        }

        for (int i = 0; i < count; i++)
        {
            for (int b = 0; b < width; b++)
                destination[(i * width) + b] = samples[(i * width) + width - 1 - b];
        }
    }

    private static void EncodeU16(ReadOnlySpan<byte> samples, int count, Span<byte> destination,
                                  bool littleEndian, int offset)
    {
        ReadOnlySpan<short> input = MemoryMarshal.Cast<byte, short>(samples);

        for (int i = 0; i < count; i++)
        {
            ushort v = (ushort)(input[i] + offset);
            Span<byte> at = destination.Slice(i * 2, 2);

            if (littleEndian)
                BinaryPrimitives.WriteUInt16LittleEndian(at, v);
            else
                BinaryPrimitives.WriteUInt16BigEndian(at, v);
        }
    }

    private static void EncodeU32(ReadOnlySpan<byte> samples, int count, Span<byte> destination,
                                  bool littleEndian, uint offset)
    {
        ReadOnlySpan<int> input = MemoryMarshal.Cast<byte, int>(samples);

        for (int i = 0; i < count; i++)
        {
            uint v = (uint)input[i] + offset;
            Span<byte> at = destination.Slice(i * 4, 4);

            if (littleEndian)
                BinaryPrimitives.WriteUInt32LittleEndian(at, v);
            else
                BinaryPrimitives.WriteUInt32BigEndian(at, v);
        }
    }

    /// <summary>
    /// The 24-bit forms: a shift of 8 off a 32-bit input, then three bytes.
    /// </summary>
    private static void Encode24(ReadOnlySpan<byte> samples, int count, Span<byte> destination,
                                 bool littleEndian, uint offset)
    {
        ReadOnlySpan<int> input = MemoryMarshal.Cast<byte, int>(samples);

        for (int i = 0; i < count; i++)
        {
            uint v = (uint)(input[i] >> 8) + offset;
            int at = i * 3;

            if (littleEndian)
            {
                destination[at] = (byte)v;
                destination[at + 1] = (byte)(v >> 8);
                destination[at + 2] = (byte)(v >> 16);
            }
            else
            {
                destination[at] = (byte)(v >> 16);
                destination[at + 1] = (byte)(v >> 8);
                destination[at + 2] = (byte)v;
            }
        }
    }

    /// <summary>One channel after another, which is what ENCODE_PLANAR does.</summary>
    private static void EncodePlanar24(ReadOnlySpan<byte> samples, int count, int channels,
                                       Span<byte> destination)
    {
        if (channels < 1)
            throw new ArgumentOutOfRangeException(nameof(channels), channels, "at least one");

        // "n /= avctx->ch_layout.nb_channels" - the C's own first line in the macro.
        int perChannel = count / channels;
        ReadOnlySpan<int> input = MemoryMarshal.Cast<byte, int>(samples);
        int at = 0;

        for (int c = 0; c < channels; c++)
        {
            for (int i = 0; i < perChannel; i++)
            {
                uint v = (uint)(input[(c * perChannel) + i] >> 8);
                destination[at++] = (byte)v;
                destination[at++] = (byte)(v >> 8);
                destination[at++] = (byte)(v >> 16);
            }
        }
    }

    /// <summary>
    /// <c>linear_to_xlaw[(v + 32768) >> 2]</c> - the 16,384-entry companding table.
    /// </summary>
    private static void EncodeXlaw(ReadOnlySpan<byte> samples, int count, Span<byte> destination,
                                   ReadOnlySpan<byte> table)
    {
        ReadOnlySpan<short> input = MemoryMarshal.Cast<byte, short>(samples);

        for (int i = 0; i < count; i++)
            destination[i] = table[(input[i] + 32768) >> 2];
    }

    /// <summary>
    /// D-Cinema 24-bit: the two low bytes of the sample, bit-reversed within each byte, shifted
    /// up by four.
    /// </summary>
    /// <remarks>
    /// The <c>&lt;&lt;= 4</c> is where the C's comment says "sync flags would go here", so the
    /// low nibble is deliberately left empty rather than carrying sample data.
    /// </remarks>
    private static void EncodeS24Daud(ReadOnlySpan<byte> samples, int count,
                                      Span<byte> destination)
    {
        ReadOnlySpan<short> input = MemoryMarshal.Cast<byte, short>(samples);

        for (int i = 0; i < count; i++)
        {
            int sample = input[i];
            uint tmp = (uint)(PcmEncodeTables.Reverse[(sample >> 8) & 0xFF]
                              + (PcmEncodeTables.Reverse[sample & 0xFF] << 8));
            tmp <<= 4;

            int at = i * 3;
            destination[at] = (byte)(tmp >> 16);
            destination[at + 1] = (byte)(tmp >> 8);
            destination[at + 2] = (byte)tmp;
        }
    }
}

/// <summary>
/// <c>pcm_tablegen.h</c>'s encode-direction tables, built at first use.
/// </summary>
/// <remarks>
/// <b>Built from the DECODE functions, which is how the C builds them too.</b>
/// <c>build_xlaw_table</c> walks the 127 positive codes, decodes each and the next, and fills
/// every linear value between their midpoints with the lower code - so the table is the inverse
/// of <c>alaw2linear</c> by construction rather than by a second set of constants that could
/// disagree with it.
/// </remarks>
internal static class PcmEncodeTables
{
    internal static readonly byte[] LinearToAlaw = BuildXlawTable(PcmTables.Alaw2Linear, 0xD5);
    internal static readonly byte[] LinearToUlaw = BuildXlawTable(PcmTables.Ulaw2Linear, 0xFF);
    internal static readonly byte[] LinearToVidc = BuildXlawTable(PcmTables.Vidc2Linear, 0xFF);

    /// <summary><c>ff_reverse</c> - each byte with its bits in the opposite order.</summary>
    internal static readonly byte[] Reverse = BuildReverse();

    /// <summary><c>build_xlaw_table</c>, translated as written.</summary>
    private static byte[] BuildXlawTable(Func<byte, int> xlawToLinear, int mask)
    {
        var table = new byte[16384];

        int j = 1;
        table[8192] = (byte)mask;

        for (int i = 0; i < 127; i++)
        {
            int v1 = xlawToLinear((byte)(i ^ mask));
            int v2 = xlawToLinear((byte)((i + 1) ^ mask));
            int v = (v1 + v2 + 4) >> 3;

            for (; j < v; j += 1)
            {
                table[8192 - j] = (byte)(i ^ (mask ^ 0x80));
                table[8192 + j] = (byte)(i ^ mask);
            }
        }

        for (; j < 8192; j++)
        {
            table[8192 - j] = (byte)(127 ^ (mask ^ 0x80));
            table[8192 + j] = (byte)(127 ^ mask);
        }

        table[0] = table[1];

        return table;
    }

    private static byte[] BuildReverse()
    {
        var table = new byte[256];

        for (int i = 0; i < 256; i++)
        {
            int v = 0;
            for (int b = 0; b < 8; b++)
            {
                if (((i >> b) & 1) != 0)
                    v |= 1 << (7 - b);
            }

            table[i] = (byte)v;
        }

        return table;
    }
}
