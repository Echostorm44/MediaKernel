namespace MediaKernel.Core.Audio;

/// <summary>
/// What each channel of a stream counts for in a loudness measurement, from whatever the decoder,
/// the container or the format itself says about its layout.
/// </summary>
/// <remarks>
/// A channel count alone is not enough: three channels are left, right and centre in one file and
/// left, right and LFE in another, and the LFE does not count at all. The order of preference is
/// FFmpeg's, where a decoder that knows its layout replaces the one the container stated, and a
/// stream nothing is known about gets the usual layout for its count.
/// </remarks>
internal static class ChannelRoles
{
    // WAVEFORMATEXTENSIBLE bits, which are also FFmpeg's AV_CH_* up to bit 17.
    private const ulong Stereo = 0x3, Centre = 0x4, Lfe = 0x8, BackPair = 0x30, WidePair = 0xC0;
    private const ulong BackCentre = 0x100, SidePair = 0x600;

    /// <summary><c>BACK_MASK</c> in f_ebur128.c: back, side, top back and surround direct.</summary>
    private const ulong SurroundBits = BackPair | BackCentre | SidePair | 0x38000 | (3UL << 33);

    private const ulong LfeBits = Lfe | (1UL << 35);

    /// <summary>
    /// The roles for one stream, or null where every channel counts the same.
    /// </summary>
    /// <param name="codecId">The decoder's name for the format.</param>
    /// <param name="channels">Channels in the decoded audio.</param>
    /// <param name="decoderMask">What the decoder says, zero when it says nothing.</param>
    /// <param name="track">What the container says.</param>
    public static Ebur128ChannelRole[]? For(string codecId, int channels, ulong decoderMask,
                                            Demuxers.DemuxerTrackInfo? track)
    {
        if (channels <= 2)
            return null;

        if (FromMask(decoderMask, channels) is { } decoded)
            return decoded;

        // FLAC keeps a layout the container gives, and falls back on its own.
        Ebur128ChannelRole[]? stated = track?.ChannelRoles is { } roles && roles.Length == channels ? roles : null;
        if (codecId == "flac")
            stated ??= FromMask(FlacMask(track?.CodecPrivateData), channels);

        ulong fixedMask = FormatMask(codecId, channels);
        if (codecId is "vorbis" or "opus" or "alac" or "tta")
            return FromMask(fixedMask, channels) ?? stated ?? FromMask(UsualMask(channels), channels);

        return stated ?? FromMask(fixedMask, channels) ?? FromMask(UsualMask(channels), channels);
    }

    /// <summary>The layout of a track's channels as a mask, from its format or else the usual one for their number.</summary>
    internal static ulong LayoutOf(Demuxers.DemuxerTrackInfo track, int channels)
    {
        ulong stated = track.CodecId == "flac" ? FlacMask(track.CodecPrivateData) : 0;
        if (System.Numerics.BitOperations.PopCount(stated) == channels)
            return stated;
        return channels == 1 ? Centre : channels == 2 ? Stereo
             : FormatMask(track.CodecId, channels) is > 0 and var mask ? mask : UsualMask(channels);
    }

    /// <summary>
    /// The roles of channels interleaved in mask order, or null when the mask does not describe
    /// that many.
    /// </summary>
    public static Ebur128ChannelRole[]? FromMask(ulong mask, int channels)
    {
        if (mask == 0 || System.Numerics.BitOperations.PopCount(mask) != channels)
            return null;

        var roles = new Ebur128ChannelRole[channels];
        for (int ch = 0; ch < channels; ch++)
        {
            ulong bit = mask & (~mask + 1);
            mask ^= bit;
            roles[ch] = RoleOf(bit);
        }

        return roles;
    }

    private static Ebur128ChannelRole RoleOf(ulong bit) =>
        (bit & LfeBits) != 0 ? Ebur128ChannelRole.LowFrequency
        : (bit & SurroundBits) != 0 ? Ebur128ChannelRole.Surround
        : Ebur128ChannelRole.Normal;

    /// <summary><c>av_channel_layout_default</c>: the first layout in FFmpeg's list with this count.</summary>
    private static ulong UsualMask(int channels) => channels switch
    {
        3 => Stereo | Lfe,
        4 => Stereo | Centre | BackCentre,
        5 => Stereo | Centre | BackPair,
        6 => Stereo | Centre | Lfe | BackPair,
        7 => Stereo | Centre | Lfe | BackCentre | SidePair,
        8 => Stereo | Centre | Lfe | BackPair | SidePair,
        _ => 0,
    };

    /// <summary>The layouts a format defines for a channel count, as its decoder in FFmpeg has them.</summary>
    private static ulong FormatMask(string codecId, int channels) => (codecId, channels) switch
    {
        // flac_channel_layouts, ff_vorbis_ch_layouts, ff_alac_ch_layouts
        ("flac" or "vorbis" or "opus" or "alac", 3) => Stereo | Centre,
        ("flac" or "vorbis" or "opus", 4) => Stereo | BackPair,
        ("alac", 4) => Stereo | Centre | BackCentre,
        ("flac" or "vorbis" or "opus" or "alac", 5) => Stereo | Centre | BackPair,
        ("flac" or "vorbis" or "opus" or "alac", 6) => Stereo | Centre | Lfe | BackPair,
        ("flac" or "vorbis" or "opus" or "alac", 7) => Stereo | Centre | Lfe | BackPair | BackCentre,
        ("flac" or "vorbis" or "opus", 8) => Stereo | Centre | Lfe | BackPair | SidePair,
        ("alac", 8) => Stereo | Centre | Lfe | BackPair | WidePair,

        // tta_channel_layouts
        ("tta", 3) => Stereo | Lfe,
        ("tta", 4) => Stereo | BackPair,
        ("tta", 6) => Stereo | Centre | Lfe | BackPair,
        ("tta", 7) => Stereo | Centre | Lfe | BackPair | BackCentre,
        ("tta", 8) => Stereo | Centre | Lfe | SidePair | WidePair,
        _ => 0,
    };

    /// <summary>
    /// The WAVEFORMATEXTENSIBLE_CHANNEL_MASK comment, which is how a FLAC states a layout that is
    /// not the usual one for its channel count.
    /// </summary>
    private static ulong FlacMask(byte[]? headers)
    {
        // The chain is "fLaC" and then blocks of a type, a 24-bit length and a body.
        for (int at = 4; headers is not null && at + 4 <= headers.Length;)
        {
            int length = (headers[at + 1] << 16) | (headers[at + 2] << 8) | headers[at + 3];
            if ((headers[at] & 0x7F) == 4)
            {
                ReadOnlySpan<byte> comments = headers.AsSpan(at + 4, Math.Min(length, headers.Length - at - 4));
                ReadOnlySpan<byte> name = "WAVEFORMATEXTENSIBLE_CHANNEL_MASK="u8;
                int found = comments.IndexOf(name);
                if (found < 0)
                    return 0;

                ReadOnlySpan<byte> value = comments[(found + name.Length)..];
                bool hex = value.StartsWith("0x"u8) || value.StartsWith("0X"u8);
                bool read = hex
                    ? System.Buffers.Text.Utf8Parser.TryParse(value[2..], out uint mask, out _, 'x')
                    : System.Buffers.Text.Utf8Parser.TryParse(value, out mask, out _);
                return read && mask <= 0x3FFFF ? mask : 0;
            }

            if ((headers[at] & 0x80) != 0)
                break;
            at += 4 + length;
        }

        return 0;
    }

    /// <summary>
    /// <c>ff_mov_read_chan</c>: the channel layout chunk that CAF, AIFF and QuickTime share.
    /// </summary>
    /// <param name="chunk">The chunk's body, without the version and flags QuickTime puts first.</param>
    /// <param name="channels">Channels the track has.</param>
    /// <returns>Null where the chunk does not describe that many channels.</returns>
    public static Ebur128ChannelRole[]? FromChanBox(ReadOnlySpan<byte> chunk, int channels)
    {
        if (chunk.Length < 12 || channels <= 0)
            return null;

        uint tag = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(chunk);
        uint bitmap = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(chunk[4..]);
        uint descriptions = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(chunk[8..]);

        if (tag == 1 << 16)
            return bitmap < 0x40000 ? FromMask(bitmap, channels) : null;

        if (tag != 0)
            return (tag & 0xFFFF) == channels ? FromTag(tag, channels) : null;

        if (descriptions < channels || chunk.Length < 12 + channels * 20)
            return null;

        var roles = new Ebur128ChannelRole[channels];
        for (int ch = 0; ch < channels; ch++)
        {
            // mov_get_channel_id: a label is an AV_CHAN_* plus one, with one LFE further on.
            uint label = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(chunk[(12 + ch * 20)..]);
            roles[ch] = label is >= 1 and <= 18 ? RoleOf(1UL << (int)(label - 1))
                      : label == 37 ? Ebur128ChannelRole.LowFrequency
                      : Ebur128ChannelRole.Normal;
        }

        return roles;
    }

    private static Ebur128ChannelRole[]? FromTag(uint tag, int channels)
    {
        if (TagRoles(tag) is not { } letters)
            return null;

        var roles = new Ebur128ChannelRole[channels];
        for (int ch = 0; ch < channels; ch++)
            roles[ch] = letters[ch] switch
            {
                'L' => Ebur128ChannelRole.LowFrequency,
                'S' => Ebur128ChannelRole.Surround,
                _ => Ebur128ChannelRole.Normal,
            };

        return roles;
    }

    /// <summary>
    /// <c>mov_ch_layout_map</c>, with S for a surround, L for an LFE and a dot for the rest, in
    /// the order the channels are stored.
    /// </summary>
    private static string? TagRoles(uint tag) => tag switch
    {
        0x00710003 => "...", // MPEG_3_0_A
        0x00720003 => "...", // MPEG_3_0_B
        0x00960003 => "...", // AC3_3_0
        0x00830003 => "..S", // ITU_2_1
        0x00850003 => "..L", // DVD_4
        0x006B0004 => "....", // AMBISONIC_B_FORMAT
        0x006C0004 => "..SS", // QUADRAPHONIC
        0x00730004 => "...S", // MPEG_4_0_A
        0x00740004 => "...S", // MPEG_4_0_B
        0x00970004 => "...S", // AC3_3_1
        0x00840004 => "..SS", // ITU_2_2
        0x00860004 => "..LS", // DVD_5
        0x00990004 => "..SL", // AC3_2_1_1
        0x00880004 => "...L", // DVD_10
        0x00980004 => "...L", // AC3_3_0_1
        0x00A80004 => "...L", // DTS_3_1
        0x006D0005 => "..SS.", // PENTAGONAL
        0x00750005 => "...SS", // MPEG_5_0_A
        0x00760005 => "..SS.", // MPEG_5_0_B
        0x00770005 => "...SS", // MPEG_5_0_C
        0x00780005 => "...SS", // MPEG_5_0_D
        0x00870005 => "..LSS", // DVD_6
        0x008A0005 => "..SSL", // DVD_18
        0x00890005 => "...LS", // DVD_11
        0x009A0005 => "...SL", // AC3_3_1_1
        0x00A90005 => "...SL", // DTS_4_1
        0x006E0006 => "..SS.S", // HEXAGONAL
        0x00AC0006 => ".S..SS", // DTS_6_0_C
        0x00790006 => "...LSS", // MPEG_5_1_A
        0x007A0006 => "..SS.L", // MPEG_5_1_B
        0x007B0006 => "...SSL", // MPEG_5_1_C
        0x007C0006 => "...SSL", // MPEG_5_1_D
        0x008B0006 => "..SS.S", // AUDIOUNIT_6_0
        0x008D0006 => "...SSS", // AAC_6_0
        0x009B0006 => "...SSS", // EAC3_6_0_A
        0x00AA0006 => "....SS", // DTS_6_0_A
        0x00AB0006 => "...SS.", // DTS_6_0_B
        0x007D0007 => "...LSSS", // MPEG_6_1_A
        0x008E0007 => "...SSSL", // AAC_6_1
        0x009D0007 => "...SSLS", // EAC3_6_1_A
        0x00B60007 => "...SSLS", // DTS_6_1_D
        0x008C0007 => "..SS.SS", // AUDIOUNIT_7_0
        0x008F0007 => "...SSSS", // AAC_7_0
        0x009C0007 => "...SSSS", // EAC3_7_0_A
        0x00940007 => "..SS...", // AUDIOUNIT_7_0_FRONT
        0x00B00007 => ".....SS", // DTS_7_0
        0x009E0007 => "...SSL.", // EAC3_6_1_B
        0x009F0007 => "...SSL.", // EAC3_6_1_C
        0x00AD0007 => "....SSL", // DTS_6_1_A
        0x00AE0007 => "...SS.L", // DTS_6_1_B
        0x00AF0007 => ".S..SSL", // DTS_6_1_C
        0x006F0008 => "..SS.SSS", // OCTAGONAL
        0x00900008 => "...SSSSS", // AAC_OCTAGONAL
        0x00700008 => "..SS..SS", // CUBE
        0x007E0008 => "...LSS..", // MPEG_7_1_A
        0x007F0008 => ".....SSL", // MPEG_7_1_B
        0x00810008 => "..SS.L..", // EMAGIC_DEFAULT_7_1
        0x00A10008 => "...SSL..", // EAC3_7_1_B
        0x00B10008 => ".....SSL", // DTS_7_1
        0x00800008 => "...LSSSS", // MPEG_7_1_C
        0x00A00008 => "...SSLSS", // EAC3_7_1_A
        0x00820008 => "...LSS..", // SMPTE_DTV
        0x00A20008 => "...SSLSS", // EAC3_7_1_C
        0x00A30008 => "...SSL..", // EAC3_7_1_D
        0x00A40008 => "...SSL..", // EAC3_7_1_E
        0x00A50008 => "...SSLS.", // EAC3_7_1_F
        0x00A60008 => "...SSLS.", // EAC3_7_1_G
        0x00A70008 => "...SSL..", // EAC3_7_1_H
        0x00B20008 => "....SSSS", // DTS_8_0_A
        0x00B30008 => ".....SSS", // DTS_8_0_B
        0x00B40009 => "....SSSSL", // DTS_8_1_A
        0x00B50009 => ".....SSSL", // DTS_8_1_B
        0x00910010 => "....SSSS.....SLL", // TMH_10_2_STD
        0x00920015 => "....SSSS.....SLL.....", // TMH_10_2_FULL
        _ => null,
    };
}
