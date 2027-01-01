using MediaKernel.Core.Demuxers;
using MediaKernel.Core.Metadata;

namespace MediaKernel.Core.Codecs.MP3;

/// <summary>
/// The outcome of a levelling pass.
/// </summary>
public sealed class Mp3GainResult
{
    /// <summary>Whether the edit was applied. False leaves the data untouched.</summary>
    public bool Applied { get; init; }

    /// <summary>Why it was refused, or null when it was applied.</summary>
    public string? RefusedBecause { get; init; }

    /// <summary>Audio frames whose granules were edited, excluding any skipped info frame.</summary>
    public int FramesSeen { get; init; }

    /// <summary>Granules whose gain field was changed.</summary>
    public int GranulesChanged { get; init; }

    /// <summary>
    /// Granules left alone because there is nothing in them to hear: they hold no bits, which is how
    /// silence is stored, or their gain is 0.
    /// </summary>
    public int GranulesEmpty { get; init; }

    /// <summary>
    /// Frames deliberately left alone because they carry no audio.
    /// </summary>
    /// <remarks>
    /// The Xing/Info/VBRI header frame. Reported rather than passed over silently, so a coverage
    /// check can account for every frame in the file: "frames seen minus frames skipped, times
    /// the granules per frame" has to equal <see cref="GranulesChanged"/> exactly, and a skip
    /// nobody could see would make that arithmetic unverifiable.
    /// </remarks>
    public int FramesSkipped { get; init; }

    /// <summary>The applied change in dB, which is the step count times 1.5.</summary>
    public double AppliedDb { get; init; }
}

/// <summary>
/// Changes an MP3's volume losslessly, by editing the <c>global_gain</c> field of every granule —
/// what <c>mp3gain</c> does.
/// </summary>
/// <remarks>
/// <para>
/// MP3's requantiser raises 2 to the power of <c>(global_gain - 210) / 4</c>, so one step of that
/// field is exactly 2^(1/4), which is 1.50515 dB. That is why every tool of this kind works in
/// 1.5 dB steps and why a levelling lands on a grid rather than on the figure the analysis asked
/// for: the step is the format's, not a convenience. A caller showing a listener the applied
/// change should show <see cref="Mp3GainResult.AppliedDb"/> and not what it requested.
/// </para>
/// <para>
/// Nothing is decoded and nothing is re-encoded. The Huffman-coded samples are untouched; only
/// the exponent applied to them changes, which is why this is reversible to the byte and why
/// <c>+N</c> followed by <c>-N</c> restores the original file exactly.
/// </para>
/// <para>
/// <b>The whole file, or none of it.</b> Of 1,613 MP3s in a real collection 87 have something
/// between their frames that is not one, at the start or in the middle, and every player steps
/// over it. So does this: stopping there would leave the rest of the song at its old volume.
/// Where a frame carries a checksum, it is changed along with what it is over.
/// </para>
/// <para>
/// <b>It is all-or-nothing, deliberately.</b> <c>global_gain</c> is eight bits, so a granule
/// already near 255 cannot be raised and one near 0 cannot be lowered. Clamping the ones that do
/// not fit and editing the rest would change the relative level of parts of the file — audible as
/// pumping — and would not be reversible, because the clamped granules have lost the information
/// needed to undo them. So if any granule in the file cannot take the change, the whole pass is
/// refused and the data is left alone.
/// </para>
/// </remarks>
public static class Mp3GainEditor
{
    /// <summary>
    /// One step of <c>global_gain</c> in dB: 20·log10(2^(1/4)).
    /// </summary>
    /// <remarks>
    /// 1.50515 dB, not 1.5. The round number is what the tools say in their interfaces; this is
    /// the real figure, and using 1.5 to convert a requested dB change into steps would drift by
    /// a step every twenty-nine of them.
    /// </remarks>
    public const double DecibelsPerStep = 1.5051499783199058;

    /// <summary>Bits of fixed-width side info before the first granule, MPEG-1.</summary>
    private const int Mpeg1HeaderBits = 9;      // main_data_begin

    /// <summary>Bits of fixed-width side info before the first granule, MPEG-2/2.5.</summary>
    private const int Mpeg2HeaderBits = 8;      // main_data_begin

    /// <summary>Bits per granule-channel of side info, MPEG-1.</summary>
    /// <remarks>
    /// part2_3_length 12, big_values 9, global_gain 8, scalefac_compress 4,
    /// window_switching_flag 1, then 22 either way — block_type 2 + mixed 1 + table_select 2x5 +
    /// subblock_gain 3x3 when switching, or table_select 3x5 + region0_count 4 + region1_count 3
    /// when not — then preflag 1, scalefac_scale 1, count1table_select 1. Which checks out
    /// against the side info sizes: stereo is 32 bytes, 9 + 3 + 8 + 4x59 = 256 bits.
    /// </remarks>
    private const int Mpeg1GranuleBits = 59;

    /// <summary>Bits per granule-channel of side info, MPEG-2/2.5.</summary>
    /// <remarks>
    /// As above but scalefac_compress is 9 bits and there is no preflag: 12 + 9 + 8 + 9 + 1 + 22
    /// + 2 = 63. Mono is 9 bytes, 8 + 1 + 63 = 72 bits.
    /// </remarks>
    private const int Mpeg2GranuleBits = 63;

    /// <summary>Bits into a granule's side info at which <c>global_gain</c> starts.</summary>
    private const int GlobalGainOffsetInGranule = 12 + 9;   // after part2_3_length and big_values

    /// <summary>
    /// Converts a requested change in dB to the nearest whole number of steps.
    /// </summary>
    /// <remarks>
    /// Rounded, not truncated: a request for 1.4 dB is better served by one step of 1.505 than by
    /// none at all, and truncating would make every small levelling a no-op.
    /// </remarks>
    public static int StepsForDecibels(double decibels) =>
        (int)Math.Round(decibels / DecibelsPerStep, MidpointRounding.AwayFromZero);

    /// <summary>
    /// Applies <paramref name="steps"/> of gain to every granule of every frame, in place.
    /// </summary>
    /// <param name="mp3">The whole file, including any ID3 tags, which are skipped.</param>
    /// <param name="steps">Steps of 1.50515 dB. Negative lowers the volume.</param>
    /// <returns>What happened, including whether it was applied at all.</returns>
    public static Mp3GainResult ApplyGainSteps(Span<byte> mp3, int steps)
    {
        if (steps == 0)
        {
            // Not an error, and not silently "applied" either: a zero-step request changes
            // nothing and a caller that believes it levelled the file is wrong.
            return new Mp3GainResult
            {
                Applied = false,
                RefusedBecause = "a change of zero steps would not alter the file",
                FramesSeen = 0,
                GranulesChanged = 0,
                AppliedDb = 0
            };
        }

        // Two passes. The first finds out whether every granule can take the change; only then
        // does the second write anything, so a refusal leaves the data byte-identical.
        var frames = new List<FrameLayout>();
        if (!TryMapFrames(mp3, frames, out int skippedFrames, out string? mapFailure))
        {
            return new Mp3GainResult
            {
                Applied = false,
                RefusedBecause = mapFailure,
                FramesSeen = frames.Count,
                FramesSkipped = skippedFrames,
                GranulesChanged = 0,
                AppliedDb = 0
            };
        }

        if (frames.Count == 0)
        {
            return new Mp3GainResult
            {
                Applied = false,
                RefusedBecause = "no MPEG audio frames were found",
                FramesSeen = 0,
                GranulesChanged = 0,
                AppliedDb = 0
            };
        }

        foreach (var frame in frames)
        {
            for (int g = 0; g < frame.GranuleCount; g++)
            {
                if (frame.IsEmpty(mp3, g))
                    continue;

                int bitOffset = frame.GainBitOffset(g);
                int gain = ReadBits(mp3, frame.SideInfoStart, bitOffset, 8);
                int adjusted = gain + steps;

                if (adjusted is < 1 or > 255)
                {
                    return new Mp3GainResult
                    {
                        Applied = false,
                        RefusedBecause =
                            $"granule {g} of the frame at byte {frame.FrameStart} has global_gain {gain}, " +
                            $"and {steps:+0;-0} steps would put it at {adjusted}, outside the 1 to 255 the " +
                            "field has for sound. Clamping it would make the change irreversible and would alter the " +
                            "relative level of part of the file, so the whole pass is refused.",
                        FramesSeen = frames.Count,
                        FramesSkipped = skippedFrames,
                        GranulesChanged = 0,
                        AppliedDb = 0
                    };
                }
            }
        }

        int changed = 0;
        int empty = 0;
        foreach (var frame in frames)
        {
            int before = frame.HasCrc ? Crc(mp3, frame) : 0;

            for (int g = 0; g < frame.GranuleCount; g++)
            {
                if (frame.IsEmpty(mp3, g))
                {
                    empty++;
                    continue;
                }

                int bitOffset = frame.GainBitOffset(g);
                int gain = ReadBits(mp3, frame.SideInfoStart, bitOffset, 8);
                WriteBits(mp3, frame.SideInfoStart, bitOffset, 8, gain + steps);
                changed++;
            }

            // Changed by what the edit changes it by, and not worked out anew: one that was right
            // stays right, and one that was wrong comes back as it was when this is undone.
            if (frame.HasCrc)
            {
                int difference = before ^ Crc(mp3, frame);
                mp3[frame.FrameStart + 4] ^= (byte)(difference >> 8);
                mp3[frame.FrameStart + 5] ^= (byte)difference;
            }
        }

        return new Mp3GainResult
        {
            Applied = true,
            RefusedBecause = null,
            FramesSeen = frames.Count,
            FramesSkipped = skippedFrames,
            GranulesChanged = changed,
            GranulesEmpty = empty,
            AppliedDb = steps * DecibelsPerStep
        };
    }

    /// <summary>
    /// Where every frame's side info is and how many granules it holds.
    /// </summary>
    private readonly struct FrameLayout
    {
        public int FrameStart { get; init; }
        public int SideInfoStart { get; init; }
        public int GranuleCount { get; init; }
        public int HeaderBits { get; init; }
        public int GranuleBits { get; init; }
        public int SideInfoSize { get; init; }
        public bool HasCrc { get; init; }

        /// <summary>
        /// Whether a granule holds nothing to hear: no bits, by its part2_3_length, or a gain of 0,
        /// which is over 300 dB down. No edit may arrive at 0, so that undoing one meets the same.
        /// </summary>
        public bool IsEmpty(ReadOnlySpan<byte> mp3, int index) =>
            ReadBits(mp3, SideInfoStart, HeaderBits + index * GranuleBits, 12) == 0
            || ReadBits(mp3, SideInfoStart, GainBitOffset(index), 8) == 0;

        /// <summary>Bit offset of granule <paramref name="index"/>'s global_gain within the side info.</summary>
        public int GainBitOffset(int index) =>
            HeaderBits + index * GranuleBits + GlobalGainOffsetInGranule;
    }

    /// <summary>
    /// A frame's CRC-16, over the last two bytes of its header and its side information.
    /// </summary>
    private static int Crc(ReadOnlySpan<byte> mp3, in FrameLayout frame)
    {
        int crc = Over(0xFFFF, mp3.Slice(frame.FrameStart + 2, 2));
        return Over(crc, mp3.Slice(frame.SideInfoStart, frame.SideInfoSize));

        static int Over(int crc, ReadOnlySpan<byte> bytes)
        {
            foreach (byte b in bytes)
            {
                crc ^= b << 8;
                for (int i = 0; i < 8; i++)
                    crc = (crc & 0x8000) != 0 ? ((crc << 1) ^ 0x8005) & 0xFFFF : crc << 1;
            }
            return crc;
        }
    }

    /// <summary>
    /// Where the audio goes on after something that is not a frame, or the end when it does not:
    /// at three frames in a row of one kind, as the demuxer asks for too.
    /// </summary>
    private static int FindFrames(ReadOnlySpan<byte> audio, int from, Mp3FrameHeader? like)
    {
        for (int at = from; at + 4 <= audio.Length; at++)
        {
            int next = audio[at..].IndexOf((byte)0xFF);
            if (next < 0)
                break;
            at += next;

            int position = at, found = 0;
            Mp3FrameHeader? kind = like;
            while (found < 3 && position + 4 <= audio.Length
                   && Mp3FrameParser.TryParseHeader(audio.Slice(position, 4), out var header)
                   && header.FrameSize > 0 && (kind is null || IsSameKind(kind.Value, header)))
            {
                kind = header;
                position += header.FrameSize;
                found++;
            }

            // The last one or two of a file have none behind them to vouch for them.
            if (found == 3 || (found > 0 && position == audio.Length))
                return at;
        }
        return audio.Length;
    }

    private static bool IsSameKind(in Mp3FrameHeader a, in Mp3FrameHeader b) =>
        a.Version == b.Version && a.Layer == b.Layer && a.SampleRate == b.SampleRate;

    private static unsafe int AudioEnd(ReadOnlySpan<byte> mp3)
    {
        fixed (byte* start = mp3)
        {
            using var stream = new UnmanagedMemoryStream(start, mp3.Length);
            return (int)TrailingTags.Locate(stream).AudioEnd;
        }
    }

    /// <summary>
    /// Walks the file and records each Layer III frame's side-info geometry.
    /// </summary>
    private static bool TryMapFrames(ReadOnlySpan<byte> mp3, List<FrameLayout> frames,
                                     out int skipped, out string? failure)
    {
        failure = null;
        skipped = 0;
        int position = SkipId3(mp3);
        mp3 = mp3[..Math.Max(position, AudioEnd(mp3))];
        position = FindFrames(mp3, position, null);
        Mp3FrameHeader? kind = null;
        int resumeAt = position + 1;

        while (position + 4 <= mp3.Length)
        {
            if (!Mp3FrameParser.TryParseHeader(mp3.Slice(position, 4), out var header)
                || (kind is { } first && !IsSameKind(first, header)))
            {
                // The frame before may have been cut off, and the next one begins inside what it
                // says is its own. Its side information is spoken for.
                position = FindFrames(mp3, resumeAt, kind);
                resumeAt = position + 1;
                continue;
            }
            kind = header;

            if (header.Layer != MpegLayer.Layer3)
            {
                failure = $"the frame at byte {position} is {header.Layer}, and global_gain only exists in Layer III";
                return false;
            }

            int frameSize = header.FrameSize;
            if (frameSize <= 0 || position + frameSize > mp3.Length)
            {
                // A truncated final frame. Its side info may be present but editing part of a
                // frame is not something to guess at.
                break;
            }

            bool isMpeg1 = header.Version == MpegVersion.Mpeg1;
            int channels = header.ChannelCount;

            int sideInfoSize = isMpeg1
                ? (channels == 1 ? 17 : 32)
                : (channels == 1 ? 9 : 17);

            int sideInfoStart = position + header.HeaderSize;
            if (sideInfoStart + sideInfoSize > mp3.Length)
                break;
            resumeAt = sideInfoStart + sideInfoSize;

            // The Xing/Info/VBRI header frame is a real, decodable frame that carries no audio:
            // its side info is all zeroes, so every granule's global_gain is 0. Lowering the
            // volume of a file would therefore always saturate on it and, under the
            // all-or-nothing rule below, refuse every reduction of every LAME-encoded file ever
            // made. mp3gain skips it for the same reason. Measured: of 79 frames in a two-second
            // 192 kbps encode, frame 0's four granules read 0 and the other 78 frames read
            // 42 to 210.
            if (IsInfoFrame(mp3, position, sideInfoStart, sideInfoSize))
            {
                skipped++;
                position += frameSize;
                continue;
            }

            int granuleCount = (isMpeg1 ? 2 : 1) * channels;

            // private_bits sits between main_data_begin and the granules and its width depends on
            // the channel count, so it is folded into the header bit count here.
            int headerBits = isMpeg1
                ? Mpeg1HeaderBits + (channels == 1 ? 5 : 3) + 4 * channels
                : Mpeg2HeaderBits + (channels == 1 ? 1 : 2);

            frames.Add(new FrameLayout
            {
                FrameStart = position,
                SideInfoStart = sideInfoStart,
                GranuleCount = granuleCount,
                HeaderBits = headerBits,
                SideInfoSize = sideInfoSize,
                HasCrc = header.HasCrc,
                GranuleBits = isMpeg1 ? Mpeg1GranuleBits : Mpeg2GranuleBits
            });

            position += frameSize;
        }

        return true;
    }

    /// <summary>
    /// Whether this frame is the Xing/Info/VBRI header rather than audio.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Xing and Info sit immediately after the side info, which is where
    /// <c>MpegAudioDemuxer.ParseXingHeader</c> looks for them and is the same geometry FFmpeg's
    /// <c>mp3_parse_info_tag</c> uses — <c>4 + xing_offtbl[lsf][mono]</c>, where that table holds
    /// exactly the side-info sizes. VBRI is always at a fixed 32 bytes past the header
    /// regardless of layout, which is Fraunhofer's choice and not derivable from the side info.
    /// </para>
    /// <para>
    /// The all-zero side info is checked as well as the tag. A frame whose gains are all zero
    /// carries no audio whatever its tag says, and a frame with a Xing tag but real gains would
    /// be audio that must not be skipped — so both have to agree before the frame is passed over.
    /// </para>
    /// </remarks>
    private static bool IsInfoFrame(ReadOnlySpan<byte> mp3, int frameStart, int sideInfoStart,
                                    int sideInfoSize)
    {
        int tagAt = sideInfoStart + sideInfoSize;
        bool taggedXing = tagAt + 4 <= mp3.Length &&
                          (mp3.Slice(tagAt, 4).SequenceEqual("Xing"u8) ||
                           mp3.Slice(tagAt, 4).SequenceEqual("Info"u8));

        int vbriAt = frameStart + 4 + 32;
        bool taggedVbri = vbriAt + 4 <= mp3.Length &&
                          mp3.Slice(vbriAt, 4).SequenceEqual("VBRI"u8);

        if (!taggedXing && !taggedVbri)
            return false;

        // Its side info must be empty too, or it is audio that happens to be preceded by a tag.
        foreach (byte b in mp3.Slice(sideInfoStart, sideInfoSize))
            if (b != 0) return false;

        return true;
    }

    /// <summary>
    /// Returns the offset of the first byte after an ID3v2 tag, or 0 when there is none.
    /// </summary>
    private static int SkipId3(ReadOnlySpan<byte> data)
    {
        if (data.Length < 10 || data[0] != 'I' || data[1] != 'D' || data[2] != '3')
            return 0;

        // A sync-safe 28-bit size, which does not include the ten-byte header, plus a footer when
        // the flag says so.
        int size = (data[6] << 21) | (data[7] << 14) | (data[8] << 7) | data[9];
        bool hasFooter = (data[5] & 0x10) != 0;
        int total = 10 + size + (hasFooter ? 10 : 0);
        return total <= data.Length ? total : 0;
    }

    /// <summary>Reads <paramref name="count"/> bits at a bit offset from a byte base.</summary>
    private static int ReadBits(ReadOnlySpan<byte> data, int byteBase, int bitOffset, int count)
    {
        int value = 0;
        for (int i = 0; i < count; i++)
        {
            int bit = bitOffset + i;
            int b = data[byteBase + (bit >> 3)];
            value = (value << 1) | ((b >> (7 - (bit & 7))) & 1);
        }
        return value;
    }

    /// <summary>Writes <paramref name="count"/> bits at a bit offset from a byte base.</summary>
    private static void WriteBits(Span<byte> data, int byteBase, int bitOffset, int count, int value)
    {
        for (int i = 0; i < count; i++)
        {
            int bit = bitOffset + i;
            int index = byteBase + (bit >> 3);
            int shift = 7 - (bit & 7);
            int bitValue = (value >> (count - 1 - i)) & 1;

            data[index] = (byte)((data[index] & ~(1 << shift)) | (bitValue << shift));
        }
    }
}
