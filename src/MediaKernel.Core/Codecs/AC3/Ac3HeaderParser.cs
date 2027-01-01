// libavcodec/ac3_parser.c: the sync and bit stream information of an AC-3 or E-AC-3 frame, with
// every field the decoder uses. Ac3Parser reads only as much as the probes need.

using System;
using System.Runtime.CompilerServices;

namespace MediaKernel.Core.Codecs.AC3;

/// <summary>
/// <c>GetBitContext</c> with the checked reader: a read past the end yields what the buffer holds
/// there, or zeroes, and the position stops eight bits past the end.
/// </summary>
internal ref struct Ac3BitReader
{
    private readonly ReadOnlySpan<byte> buffer;
    private readonly int limit;
    private int index;

    /// <param name="buffer">The data, with any padding that may be read past the end.</param>
    /// <param name="sizeInBytes">How much of it is data.</param>
    public Ac3BitReader(ReadOnlySpan<byte> buffer, int sizeInBytes)
    {
        this.buffer = buffer;
        limit = sizeInBytes * 8 + 8;
        index = 0;
    }

    public readonly uint Show(int n)
    {
        int at = index >> 3;
        ulong value = 0;

        if (at + 8 <= buffer.Length)
            value = System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(buffer[at..]);
        else
            for (int i = 0; i < 8; i++)
                value = value << 8 | (at + i < buffer.Length ? buffer[at + i] : 0u);

        return (uint)(value << (index & 7) >> (64 - n));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Get(int n)
    {
        int value = (int)Show(n);
        index = Math.Min(limit, index + n);
        return value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int GetSigned(int n)
    {
        int value = (int)Show(n) << (32 - n) >> (32 - n);
        index = Math.Min(limit, index + n);
        return value;
    }

    public bool Flag() => Get(1) != 0;

    public void Skip(int n) => index = Math.Min(limit, index + n);
}

/// <summary><c>AC3HeaderInfo</c>, without what only an encoder or a muxer reads.</summary>
internal struct Ac3HeaderInfo
{
    public int BitstreamId;
    public int SampleRateCode;
    public int SampleRateShift;
    public int SampleRate;
    public int BitRate;
    public int BitstreamMode;
    public int ChannelMode;
    public bool LfeOn;
    public int Channels;
    public int FrameSize;
    public int FrameType;
    public int SubstreamId;
    public int NumBlocks;
    public int ChannelMap;

    /// <summary>
    /// How the stream wants to be mixed to two channels: 1 for Lt/Rt, 2 for Lo/Ro, 3 for Dolby
    /// Pro Logic II, 0 when it does not say.
    /// </summary>
    public int PreferredDownmix;

    /// <summary>Indices into <c>ff_ac3_gain_levels</c>.</summary>
    public int CentreMixLevel, CentreMixLevelLtRt, SurroundMixLevel, SurroundMixLevelLtRt;

    /// <summary>Index into <c>ff_eac3_gain_levels_lfe</c>, or -1 when the LFE is left out.</summary>
    public int LfeMixLevel;
}

internal static class Ac3HeaderParser
{
    public const int HeaderSize = 7;

    public const int FrameTypeIndependent = 0;
    public const int FrameTypeDependent = 1;
    public const int FrameTypeAc3Convert = 2;
    public const int FrameTypeReserved = 3;

    // AC3_PARSE_ERROR_*, all below zero as in the C.
    public const int ErrorSync = -0x1030c0a;
    public const int ErrorBsid = -0x2030c0a;
    public const int ErrorSampleRate = -0x3030c0a;
    public const int ErrorFrameSize = -0x4030c0a;
    public const int ErrorFrameType = -0x5030c0a;
    public const int ErrorChannelMap = -0x7030c0a;

    /// <summary><c>ff_ac3_channels_tab</c></summary>
    public static ReadOnlySpan<byte> ChannelsTab => [2, 1, 2, 3, 3, 4, 4, 5];

    private static ReadOnlySpan<byte> CentreLevels => [4, 5, 6, 5];
    private static ReadOnlySpan<byte> SurroundLevels => [4, 6, 7, 6];

    /// <summary><c>ff_ac3_gain_levels</c></summary>
    public static ReadOnlySpan<float> GainLevels =>
    [
        1.4142135623730950f, 1.1892071150027209f, 1f, 0.8408964152537145f, 0.7071067811865476f,
        0.5946035575013605f, 0.5f, 0f, 0.3535533905932738f,
    ];

    /// <summary><c>ff_eac3_gain_levels_lfe</c></summary>
    public static ReadOnlySpan<float> LfeGainLevels =>
    [
        3.162275f, 2.818382f, 2.511886f, 2.238719f, 1.995261f, 1.778278f, 1.584893f,
        1.412536f, 1.258924f, 1.122018f, 1.000000f, 0.891251f, 0.794328f, 0.707946f,
        0.630957f, 0.562341f, 0.501187f, 0.446683f, 0.398107f, 0.354813f, 0.316227f,
        0.281838f, 0.251188f, 0.223872f, 0.199526f, 0.177828f, 0.158489f, 0.141253f,
        0.125892f, 0.112201f, 0.100000f, 0.089125f,
    ];

    private static ReadOnlySpan<byte> Eac3Blocks => [1, 2, 3, 6];

    private static ReadOnlySpan<int> SampleRates => [48000, 44100, 32000];

    /// <summary>
    /// <c>ff_eac3_custom_channel_map_locations</c>: the channels each bit of a dependent
    /// frame's map adds, most significant bit first.
    /// </summary>
    public static ReadOnlySpan<ulong> CustomChannelMap =>
    [
        0x1, 0x4, 0x2, 0x200, 0x400,
        0x40 | 0x80,                    // front left and right of centre
        0x10 | 0x20,                    // back left and right
        0x100, 0x800,
        1UL << 33 | 1UL << 34,          // surround direct
        1UL << 31 | 1UL << 32,          // wide
        0x1000 | 0x4000,                // top front left and right
        0x2000,
        0x8000 | 0x20000,               // top back left and right
        1UL << 35, 0x8,
    ];

    /// <summary>
    /// <c>ff_ac3_find_syncword</c>: where the first sync word is, in either byte order, or -1.
    /// </summary>
    public static int FindSyncWord(ReadOnlySpan<byte> buf)
    {
        for (int i = 1; i < buf.Length; i += 2)
        {
            if (buf[i] is not (0x77 or 0x0B))
                continue;
            if ((buf[i] ^ buf[i - 1]) == (0x77 ^ 0x0B))
                return i - 1;
            if (i + 1 < buf.Length && (buf[i] ^ buf[i + 1]) == (0x77 ^ 0x0B))
                return i;
        }

        return -1;
    }

    /// <summary>
    /// <c>ff_ac3_parse_header</c>: 0, or one of the errors above. The reader is left at the first
    /// bit after the header, where the audio blocks or E-AC-3's audio frame syntax start.
    /// </summary>
    public static int Parse(ref Ac3BitReader gb, out Ac3HeaderInfo hdr)
    {
        hdr = default;

        if (gb.Get(16) != 0x0B77)
            return ErrorSync;

        // Read ahead to bsid to distinguish between AC-3 and E-AC-3.
        hdr.BitstreamId = (int)(gb.Show(29) & 0x1F);
        if (hdr.BitstreamId > 16)
            return ErrorBsid;

        hdr.NumBlocks = 6;
        hdr.CentreMixLevel = 5;   // -4.5 dB
        hdr.SurroundMixLevel = 6; // -6 dB
        hdr.LfeMixLevel = -1;

        if (hdr.BitstreamId <= 10)
        {
            gb.Skip(16); // crc1
            hdr.SampleRateCode = gb.Get(2);
            if (hdr.SampleRateCode == 3)
                return ErrorSampleRate;

            int frameSizeCode = gb.Get(6);
            if (frameSizeCode > 37)
                return ErrorFrameSize;

            gb.Skip(5); // bsid
            hdr.BitstreamMode = gb.Get(3);
            hdr.ChannelMode = gb.Get(3);

            if (hdr.ChannelMode == 2)
            {
                gb.Skip(2); // dsurmod
            }
            else
            {
                if ((hdr.ChannelMode & 1) != 0 && hdr.ChannelMode != 1)
                    hdr.CentreMixLevel = CentreLevels[gb.Get(2)];
                if ((hdr.ChannelMode & 4) != 0)
                    hdr.SurroundMixLevel = SurroundLevels[gb.Get(2)];
            }

            hdr.LfeOn = gb.Flag();
            hdr.SampleRateShift = Math.Max(hdr.BitstreamId, 8) - 8;
            hdr.SampleRate = SampleRates[hdr.SampleRateCode] >> hdr.SampleRateShift;
            hdr.BitRate = Ac3FrameParser.BitRates[frameSizeCode >> 1] * 1000 >> hdr.SampleRateShift;
            hdr.Channels = ChannelsTab[hdr.ChannelMode] + (hdr.LfeOn ? 1 : 0);
            hdr.FrameSize = Ac3FrameParser.GetFrameSize((byte)(hdr.SampleRateCode << 6 | frameSizeCode));
            hdr.FrameType = FrameTypeAc3Convert;

            ParseAc3Bsi(ref gb, ref hdr);

            // parse_frame_header takes only the two levels out of an AC-3 header.
            hdr.PreferredDownmix = 0;
            hdr.CentreMixLevelLtRt = hdr.SurroundMixLevelLtRt = 4; // -3 dB
            return 0;
        }

        hdr.FrameType = gb.Get(2);
        if (hdr.FrameType == FrameTypeReserved)
            return ErrorFrameType;

        hdr.SubstreamId = gb.Get(3);

        hdr.FrameSize = (gb.Get(11) + 1) << 1;
        if (hdr.FrameSize < HeaderSize)
            return ErrorFrameSize;

        hdr.SampleRateCode = gb.Get(2);
        if (hdr.SampleRateCode == 3)
        {
            int code = gb.Get(2);
            if (code == 3)
                return ErrorSampleRate;
            hdr.SampleRate = SampleRates[code] / 2;
            hdr.SampleRateShift = 1;
        }
        else
        {
            hdr.NumBlocks = Eac3Blocks[gb.Get(2)];
            hdr.SampleRate = SampleRates[hdr.SampleRateCode];
        }

        hdr.ChannelMode = gb.Get(3);
        hdr.LfeOn = gb.Flag();
        hdr.BitRate = (int)(8L * hdr.FrameSize * hdr.SampleRate / (hdr.NumBlocks * 256));
        hdr.Channels = ChannelsTab[hdr.ChannelMode] + (hdr.LfeOn ? 1 : 0);

        return ParseEac3Bsi(ref gb, ref hdr);
    }

    /// <summary><c>ac3_parse_header</c>. Nothing in it can fail.</summary>
    private static void ParseAc3Bsi(ref Ac3BitReader gb, ref Ac3HeaderInfo hdr)
    {
        // Read twice for dual mono.
        for (int i = 0; i < (hdr.ChannelMode != 0 ? 1 : 2); i++)
        {
            gb.Skip(5); // dialnorm
            if (gb.Flag())
                gb.Skip(8); // compr
            if (gb.Flag())
                gb.Skip(8); // language code
            if (gb.Flag())
                gb.Skip(7); // audio production information
        }

        gb.Skip(2); // copyright and original

        if (hdr.BitstreamId != 6)
        {
            if (gb.Flag())
                gb.Skip(14); // timecode1
            if (gb.Flag())
                gb.Skip(14); // timecode2
        }
        else
        {
            // Alternate bit stream syntax.
            if (gb.Flag())
            {
                gb.Skip(8); // downmix preference and the two levels for Lt/Rt
                hdr.CentreMixLevel = gb.Get(3);
                hdr.SurroundMixLevel = Math.Max(3, gb.Get(3));
            }
            if (gb.Flag())
                gb.Skip(14); // surround EX, headphone, adconvtyp, xbsi2, encinfo
        }

        if (gb.Flag())
            gb.Skip(8 * (gb.Get(6) + 1)); // additional information
    }

    /// <summary><c>eac3_parse_header</c></summary>
    private static int ParseEac3Bsi(ref Ac3BitReader gb, ref Ac3HeaderInfo hdr)
    {
        if (hdr.SubstreamId != 0)
            return ErrorFrameType;

        int programs = hdr.ChannelMode != 0 ? 1 : 2;

        gb.Skip(5); // bsid

        for (int i = 0; i < programs; i++)
        {
            gb.Skip(5); // dialnorm
            if (gb.Flag())
                gb.Skip(8); // compr
        }

        if (hdr.FrameType == FrameTypeDependent && gb.Flag())
        {
            int map = gb.Get(16);
            ulong layout = 0;

            for (int i = 0; i < 16; i++)
                if ((map & 1 << (15 - i)) != 0)
                    layout |= CustomChannelMap[i];

            if (System.Numerics.BitOperations.PopCount(layout) > Ac3Decoder.MaxChannels)
                return ErrorChannelMap;

            hdr.ChannelMap = map;
        }

        // Mixing metadata.
        if (gb.Flag())
        {
            if (hdr.ChannelMode > 2)
            {
                hdr.PreferredDownmix = gb.Get(2);
                if ((hdr.ChannelMode & 1) != 0)
                {
                    hdr.CentreMixLevelLtRt = gb.Get(3);
                    hdr.CentreMixLevel = gb.Get(3);
                }
                if ((hdr.ChannelMode & 4) != 0)
                {
                    hdr.SurroundMixLevelLtRt = Math.Max(3, gb.Get(3));
                    hdr.SurroundMixLevel = Math.Max(3, gb.Get(3));
                }
            }

            if (hdr.LfeOn && gb.Flag())
                hdr.LfeMixLevel = gb.Get(5);

            if (hdr.FrameType == FrameTypeIndependent)
            {
                for (int i = 0; i < programs; i++)
                    if (gb.Flag())
                        gb.Skip(6); // program scale factor
                if (gb.Flag())
                    gb.Skip(6); // external program scale factor

                switch (gb.Get(2))
                {
                    case 1: gb.Skip(5); break;
                    case 2: gb.Skip(12); break;
                    case 3: gb.Skip((gb.Get(5) + 2) << 3); break;
                }

                if (hdr.ChannelMode < 2)
                    for (int i = 0; i < programs; i++)
                        if (gb.Flag())
                            gb.Skip(14); // pan information

                if (gb.Flag())
                    for (int i = 0; i < hdr.NumBlocks; i++)
                        if (hdr.NumBlocks == 1 || gb.Flag())
                            gb.Skip(5); // mixing configuration
            }
        }

        // Informational metadata.
        if (gb.Flag())
        {
            hdr.BitstreamMode = gb.Get(3);
            gb.Skip(2); // copyright and original
            if (hdr.ChannelMode == 2)
                gb.Skip(4); // surround and headphone modes
            if (hdr.ChannelMode >= 6)
                gb.Skip(2); // surround EX mode
            for (int i = 0; i < programs; i++)
                if (gb.Flag())
                    gb.Skip(8); // mix level, room type, A/D converter type
            if (hdr.SampleRateCode != 3)
                gb.Skip(1); // source sample rate code
        }

        if (hdr.FrameType == FrameTypeIndependent && hdr.NumBlocks != 6)
            gb.Skip(1); // converter synchronisation flag

        if (hdr.FrameType == FrameTypeAc3Convert && (hdr.NumBlocks == 6 || gb.Flag()))
            gb.Skip(6); // original frame size code

        if (gb.Flag())
        {
            // The C reads an Atmos flag and a complexity index out of these bytes. When the flag
            // is set it reads one byte the count has already allowed for, unless there is only
            // the one.
            int bytes = gb.Get(6) + 1;
            gb.Skip(7);
            int used = 1;
            if (gb.Flag())
            {
                gb.Skip(8);
                used = 2;
            }

            if (bytes > used)
                gb.Skip(8 * (bytes - used));
        }

        return 0;
    }
}
