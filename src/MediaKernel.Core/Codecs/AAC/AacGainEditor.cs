using MediaKernel.Core.Codecs.MP3;
using MediaKernel.Core.Demuxers;

namespace MediaKernel.Core.Codecs.AAC;

/// <summary>
/// The outcome of a destructive AAC levelling.
/// </summary>
public sealed class AacGainResult
{
    /// <summary>Whether the file was modified.</summary>
    public bool Applied { get; init; }

    /// <summary>Why the adjustment was refused, or null when it was applied.</summary>
    public string? RefusedBecause { get; init; }

    /// <summary>Raw data blocks examined.</summary>
    public int FramesSeen { get; init; }

    /// <summary>Individual channel streams whose <c>global_gain</c> was rewritten.</summary>
    public int ChannelStreamsChanged { get; init; }

    /// <summary>
    /// Channel streams left alone because they code no band that a shift would reach.
    /// </summary>
    /// <remarks>
    /// A stream whose every band is zeroed, intensity-coded or noise-only has nothing for
    /// <c>global_gain</c> to scale, so rewriting the field would change the file without changing
    /// the audio. Counted rather than hidden, because "wrote 900 fields, 40 of which did nothing"
    /// and "wrote 860 fields" are different claims about the same file.
    /// </remarks>
    public int ChannelStreamsInert { get; init; }

    /// <summary>The gain actually applied, in dB — always a whole number of steps.</summary>
    public double AppliedDb { get; init; }

    /// <summary>How many steps were applied.</summary>
    public int AppliedSteps { get; init; }

    /// <summary>The least headroom any channel stream had, in steps, before the edit.</summary>
    /// <remarks>
    /// Positive upward and downward figures mean the edit had room; the smaller of the two is
    /// what a caller needs to know to pick a gain that will be accepted. Reported on a refusal as
    /// well as a success, so a caller is told what it <i>could</i> have asked for.
    /// </remarks>
    public int HeadroomUpSteps { get; init; }

    /// <summary>The least downward headroom any channel stream had, in steps.</summary>
    public int HeadroomDownSteps { get; init; }

    /// <summary>Which range stopped the shift going further up.</summary>
    /// <remarks>
    /// Reported because the three ranges are not equally likely to bind, and a reader of a gate
    /// log cannot otherwise tell which one is being exercised. On every fixture producible here
    /// it is the ordinary-scalefactor range; the noise range is correct by reading the C and has
    /// never been the tighter one, which is a fact worth printing rather than assuming.
    /// </remarks>
    public AacGainEditor.AacGainLimit UpLimit { get; init; }

    /// <summary>Which range stopped the shift going further down.</summary>
    public AacGainEditor.AacGainLimit DownLimit { get; init; }
}

/// <summary>
/// Lossless AAC volume levelling by editing <c>global_gain</c>, the way <c>aacgain</c> does.
/// </summary>
/// <remarks>
/// <para>
/// AAC's scalefactors raise <c>2^(sf/4)</c>, exactly as MP3's requantiser does, so one step of
/// <c>global_gain</c> is the same <c>2^(1/4)</c> — <see cref="Mp3GainEditor.DecibelsPerStep"/>,
/// 1.5051 dB and not 1.5. The field is 8 bits, once per individual channel stream, and the
/// decoder accumulates its ordinary scalefactors from it, so moving it moves every one of them
/// together. Nothing is re-encoded and nothing is quantised again: the spectrum is untouched and
/// the edit is exactly reversible by the opposite number of steps.
/// </para>
/// <para>
/// <b>Two of the decoder's three scalefactor offsets move with it, and the third must not.</b>
/// Ordinary scalefactors start at <c>global_gain</c> and noise energies at
/// <c>global_gain - 90</c>, so both shift. Intensity stereo positions accumulate from zero and do
/// not — which is the reason this mechanism is safe on an intensity-coded file at all. An
/// intensity "scalefactor" is a stereo position; a levelling that shifted it would swing the
/// stereo image instead of the volume, silently, and only on the files that use the tool.
/// </para>
/// <para>
/// <b>All or nothing, like the MP3 editor.</b> FFmpeg rejects a whole frame if an accumulated
/// ordinary scalefactor leaves <c>[0, 255]</c>, and clamps a noise energy outside
/// <c>[-100, 155]</c> rather than failing. A partial application would therefore either destroy
/// frames or quietly compress the noise bands of some and not others, and neither is reversible.
/// So the file is surveyed first and the adjustment is refused outright if any channel stream
/// anywhere lacks the room.
/// </para>
/// <para>
/// <b>The frames come from the caller.</b> ADTS is self-framing and
/// <see cref="EnumerateAdtsFrames"/> walks it, but the files this is for are mostly <c>.m4a</c>
/// and <c>.m4b</c>, where the frame extents live in the MP4 sample table. Taking extents as the
/// input means the container half is the demuxer's job and this class never grows a second
/// opinion about where a frame starts.
/// </para>
/// </remarks>
public static class AacGainEditor
{
    /// <summary>
    /// One step of <c>global_gain</c> in dB: <c>20·log10(2^(1/4))</c>.
    /// </summary>
    /// <remarks>
    /// The same constant as MP3's, and referenced from there rather than copied, because two
    /// spellings of one number is how they come to disagree in the ninth digit. Both formats
    /// quantise with <c>2^(sf/4)</c>; that is not a coincidence between them but the same design.
    /// </remarks>
    public const double DecibelsPerStep = Mp3GainEditor.DecibelsPerStep;

    /// <summary>The 8-bit field's range.</summary>
    private const int GlobalGainMax = 255;

    /// <summary>Accumulated ordinary scalefactors must stay here or ffmpeg rejects the frame.</summary>
    private const int ScalefactorMin = 0;
    private const int ScalefactorMax = 255;

    /// <summary>Noise energies outside this are clamped, which is irreversible.</summary>
    private const int NoiseEnergyMin = -100;
    private const int NoiseEnergyMax = 155;

    /// <summary>A raw data block's position in a file.</summary>
    public readonly record struct FrameExtent(int Offset, int Length);

    /// <summary>
    /// Converts a decibel figure to whole steps, rounding away from zero.
    /// </summary>
    /// <remarks>
    /// Away from zero on purpose and identically to the MP3 editor: a request for −0.75 dB is a
    /// request to make the file quieter, and rounding it to no steps at all would report success
    /// having done nothing.
    /// </remarks>
    public static int StepsForDecibels(double decibels) => Mp3GainEditor.StepsForDecibels(decibels);

    /// <summary>
    /// Shifts every <c>global_gain</c> in the given frames by <paramref name="steps"/>.
    /// </summary>
    public static AacGainResult ApplyGainSteps(Span<byte> file, IReadOnlyList<FrameExtent> frames,
                                               int steps, AacDecoder decoder)
    {
        ArgumentNullException.ThrowIfNull(frames);
        ArgumentNullException.ThrowIfNull(decoder);

        if (steps == 0)
        {
            return new AacGainResult
            {
                Applied = false,
                RefusedBecause = "A gain of zero steps would rewrite the file without changing it.",
                FramesSeen = frames.Count
            };
        }

        // ── Survey first, write second. The survey needs the decoder, so it cannot be folded
        // into the write loop: a refusal discovered halfway through would leave the file in a
        // state that is neither the original nor the requested one, and an AAC file whose frames
        // disagree about their gain is worse than one that was never touched.
        var sites = new List<(int Frame, AacGlobalGainSite Site)>(frames.Count * 2);
        var scratchLeft = new float[decoder.SamplesPerFrame];
        var scratchRight = new float[decoder.SamplesPerFrame];

        for (int f = 0; f < frames.Count; f++)
        {
            FrameExtent extent = frames[f];
            if (extent.Offset < 0 || extent.Length <= 0 ||
                extent.Offset + extent.Length > file.Length)
            {
                return new AacGainResult
                {
                    Applied = false,
                    RefusedBecause =
                        $"Frame {f} is declared at offset {extent.Offset} for {extent.Length} "
                      + $"byte(s), which does not lie inside a {file.Length}-byte file.",
                    FramesSeen = frames.Count
                };
            }

            IReadOnlyList<AacGlobalGainSite> found;
            try
            {
                found = decoder.SurveyGlobalGains(
                    file.Slice(extent.Offset, extent.Length), scratchLeft, scratchRight);
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException
                                          or IndexOutOfRangeException)
            {
                // A frame this decoder cannot read is a frame whose gain fields cannot be
                // located, and writing to a guessed offset would corrupt the spectrum. Refusing
                // the file is the only safe answer; it is also the honest one, because the
                // alternative is a tool that silently levels most of a file.
                return new AacGainResult
                {
                    Applied = false,
                    RefusedBecause =
                        $"Frame {f} at offset {extent.Offset} could not be parsed, so its "
                      + $"global_gain fields cannot be located: {ex.Message}",
                    FramesSeen = frames.Count
                };
            }

            if (found.Count == 0)
            {
                return new AacGainResult
                {
                    Applied = false,
                    RefusedBecause =
                        $"Frame {f} at offset {extent.Offset} contains no individual channel "
                      + "stream, so it has no gain field. A file with such a frame is not one "
                      + "this mechanism understands.",
                    FramesSeen = frames.Count
                };
            }

            foreach (AacGlobalGainSite site in found)
                sites.Add((f, site));
        }

        // ── How far the whole file can move, which is as far as its tightest frame can ──
        AacGainHeadroom room = MeasureHeadroom(sites.Select(s => s.Site));

        if (room.ClampedNoiseAt >= 0)
        {
            return new AacGainResult
            {
                Applied = false,
                RefusedBecause =
                    $"Channel stream {room.ClampedNoiseAt} codes a noise energy of exactly "
                  + $"{NoiseEnergyMin} or {NoiseEnergyMax}, which the decoder clamps. A clamped "
                  + "value cannot be told from a true one after the fact, so the accumulator this "
                  + "shift would move is unknown and no adjustment to this file can be shown to "
                  + "be reversible.",
                FramesSeen = frames.Count
            };
        }

        int upRoom = room.UpSteps;
        int downRoom = room.DownSteps;
        int inert = room.InertStreams;

        int wanted = steps > 0 ? steps : -steps;
        int available = steps > 0 ? upRoom : downRoom;

        if (wanted > available)
        {
            return new AacGainResult
            {
                Applied = false,
                RefusedBecause =
                    $"A shift of {steps} step(s) ({steps * DecibelsPerStep:F2} dB) does not fit: "
                  + $"the tightest channel stream allows {upRoom} step(s) up and {downRoom} down. "
                  + "Applying it would push a scalefactor out of range, which makes ffmpeg reject "
                  + "the frame outright, so the file is left untouched.",
                FramesSeen = frames.Count,
                HeadroomUpSteps = upRoom,
                HeadroomDownSteps = downRoom,
                UpLimit = room.UpLimit,
                DownLimit = room.DownLimit
            };
        }

        // ── Write. Every refusal is behind us, so this loop cannot stop early ──
        int changed = 0;
        foreach ((int frame, AacGlobalGainSite site) in sites)
        {
            if (site.HasNoOrdinaryBands && site.HasNoNoiseBands)
                continue;

            FrameExtent extent = frames[frame];
            WriteByteAtBitOffset(file.Slice(extent.Offset, extent.Length),
                                 site.BitOffset, site.GlobalGain + steps);
            changed++;
        }

        return new AacGainResult
        {
            Applied = true,
            FramesSeen = frames.Count,
            ChannelStreamsChanged = changed,
            ChannelStreamsInert = inert,
            AppliedSteps = steps,
            AppliedDb = steps * DecibelsPerStep,
            HeadroomUpSteps = upRoom,
            HeadroomDownSteps = downRoom,
            UpLimit = room.UpLimit,
            DownLimit = room.DownLimit
        };
    }

    /// <summary>
    /// Applies the closest whole-step approximation of a decibel figure.
    /// </summary>
    public static AacGainResult ApplyGainDb(Span<byte> file, IReadOnlyList<FrameExtent> frames,
                                            double decibels, AacDecoder decoder) =>
        ApplyGainSteps(file, frames, StepsForDecibels(decibels), decoder);

    /// <summary>
    /// How far a set of channel streams can be shifted, and which limit stops them.
    /// </summary>
    public readonly record struct AacGainHeadroom(
        int UpSteps,
        int DownSteps,
        int InertStreams,
        AacGainLimit UpLimit,
        AacGainLimit DownLimit,
        int ClampedNoiseAt);

    /// <summary>Which of the three ranges is the binding constraint.</summary>
    public enum AacGainLimit
    {
        /// <summary>Nothing constrains the shift, because no stream carries a live band.</summary>
        None,

        /// <summary>The 8-bit <c>global_gain</c> field itself.</summary>
        GlobalGainField,

        /// <summary>An accumulated ordinary scalefactor would leave <c>[0, 255]</c>.</summary>
        OrdinaryScalefactor,

        /// <summary>A noise energy would leave <c>[-100, 155]</c> and be clamped.</summary>
        NoiseEnergy
    }

    /// <summary>
    /// Works out how far a survey's channel streams can move, with no file and no decoder.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Separated out and made public <b>because a perturbation showed the end-to-end gate could
    /// not see it</b>. Deleting the noise-energy constraint entirely left all five levelling rows
    /// green: on every fixture that could be produced here the ordinary-scalefactor range is the
    /// tighter of the two, so the noise arithmetic is correct by reading <c>decode_scalefactors</c>
    /// and never binding in practice. Reporting which limit binds, and testing this function
    /// against constructed surveys, covers it honestly — the alternative was a comment claiming
    /// coverage that the measurement had already contradicted.
    /// </para>
    /// <para>
    /// A pure function of the survey, so it can be exercised with a stream that no encoder here
    /// will produce — a noise energy at 150, say, where only 5 steps of headroom remain.
    /// </para>
    /// </remarks>
    public static AacGainHeadroom MeasureHeadroom(IEnumerable<AacGlobalGainSite> sites)
    {
        ArgumentNullException.ThrowIfNull(sites);

        int upRoom = int.MaxValue;
        int downRoom = int.MaxValue;
        int inert = 0;
        int index = 0;
        var upLimit = AacGainLimit.None;
        var downLimit = AacGainLimit.None;

        foreach (AacGlobalGainSite site in sites)
        {
            if (site.NoiseEnergyMayBeClamped)
                return new AacGainHeadroom(0, 0, inert, AacGainLimit.NoiseEnergy,
                                           AacGainLimit.NoiseEnergy, index);

            if (site.HasNoOrdinaryBands && site.HasNoNoiseBands)
            {
                inert++;
                index++;
                continue;
            }

            Tighten(GlobalGainMax - site.GlobalGain, AacGainLimit.GlobalGainField,
                    ref upRoom, ref upLimit);
            Tighten(site.GlobalGain, AacGainLimit.GlobalGainField, ref downRoom, ref downLimit);

            if (!site.HasNoOrdinaryBands)
            {
                Tighten(ScalefactorMax - site.MaxScalefactor, AacGainLimit.OrdinaryScalefactor,
                        ref upRoom, ref upLimit);
                Tighten(site.MinScalefactor - ScalefactorMin, AacGainLimit.OrdinaryScalefactor,
                        ref downRoom, ref downLimit);
            }

            if (!site.HasNoNoiseBands)
            {
                Tighten(NoiseEnergyMax - site.MaxNoiseEnergy, AacGainLimit.NoiseEnergy,
                        ref upRoom, ref upLimit);
                Tighten(site.MinNoiseEnergy - NoiseEnergyMin, AacGainLimit.NoiseEnergy,
                        ref downRoom, ref downLimit);
            }

            index++;
        }

        if (upRoom == int.MaxValue) upRoom = 0;
        if (downRoom == int.MaxValue) downRoom = 0;

        return new AacGainHeadroom(upRoom, downRoom, inert, upLimit, downLimit, -1);
    }

    /// <summary>
    /// Narrows a running limit, recording what narrowed it.
    /// </summary>
    /// <remarks>
    /// Strictly less than, so the first of several equally tight constraints is the one reported.
    /// Which one is named matters only to a human reading the gate output, and reporting the
    /// earliest keeps it stable across runs.
    /// </remarks>
    private static void Tighten(int room, AacGainLimit limit, ref int current,
                                ref AacGainLimit currentLimit)
    {
        if (room >= current)
            return;

        current = room;
        currentLimit = limit;
    }

    /// <summary>
    /// Writes an 8-bit value at an arbitrary bit offset, leaving every other bit alone.
    /// </summary>
    /// <remarks>
    /// <c>global_gain</c> is byte-aligned only by accident — it follows the element tag and, in a
    /// channel pair, a shared <c>ics_info</c> — so the write straddles two bytes in general. The
    /// masks matter: a careless write of the whole byte would take out the bits of the element
    /// header before it and the <c>ics_info</c> after it.
    /// </remarks>
    private static void WriteByteAtBitOffset(Span<byte> frame, int bitOffset, int value)
    {
        int byteIndex = bitOffset >> 3;
        int bitInByte = bitOffset & 7;

        if (bitInByte == 0)
        {
            frame[byteIndex] = (byte)value;
            return;
        }

        int highBits = 8 - bitInByte;
        int lowBits = bitInByte;

        // The top `highBits` of the value go in the low end of the first byte.
        int highMask = (1 << highBits) - 1;
        frame[byteIndex] = (byte)((frame[byteIndex] & ~highMask) | ((value >> lowBits) & highMask));

        // The remaining `lowBits` go in the high end of the next.
        int lowMask = (1 << lowBits) - 1;
        int shift = 8 - lowBits;
        frame[byteIndex + 1] =
            (byte)((frame[byteIndex + 1] & ~(lowMask << shift)) | ((value & lowMask) << shift));
    }

    /// <summary>
    /// The AAC frames of an MP4 file, with the configuration needed to decode them.
    /// </summary>
    public sealed class Mp4AacFrames
    {
        /// <summary>Each sample's extent in the file, in file order.</summary>
        public required IReadOnlyList<FrameExtent> Frames { get; init; }

        /// <summary>The track's <c>AudioSpecificConfig</c>, out of its <c>esds</c> box.</summary>
        public required AudioSpecificConfig Config { get; init; }

        /// <summary>Why the file cannot be levelled, or null when it can.</summary>
        public string? RefusedBecause { get; init; }

        /// <summary>A refusal carrying no frames, so a caller can return the reason.</summary>
        internal static Mp4AacFrames Refuse(string because) => new()
        {
            Frames = [],
            Config = new AudioSpecificConfig(),
            RefusedBecause = because
        };
    }

    /// <summary>
    /// Finds an MP4 file's AAC track and reads its sample extents out of the sample table.
    /// </summary>
    /// <remarks>
    /// <para>
    /// An <c>.m4a</c> or <c>.m4b</c> carries the identical <c>global_gain</c> fields in the
    /// identical raw data blocks; what differs from ADTS is only that nothing in the payload says
    /// where a frame begins. The <c>stsz</c>, <c>stsc</c> and <c>stco</c> boxes do, and the
    /// demuxer has already resolved them into one offset per sample — so the container half of
    /// this is a read of work already done rather than a second interpretation of the sample
    /// table.
    /// </para>
    /// <para>
    /// <b>Nothing outside the sample payloads is touched, which is what keeps the edit lossless
    /// in a container.</b> Each field is 8 bits rewritten in place, so no sample changes length,
    /// no chunk moves, and every box size, offset table and duration in the file stays valid.
    /// That is also why the edit cannot disturb the tags, the cover art or the chapter list an
    /// audiobook carries.
    /// </para>
    /// <para>
    /// A fragmented file is refused rather than guessed at: its sample positions live in
    /// <c>trun</c> boxes inside each <c>moof</c>, and a file whose extents were resolved from the
    /// wrong structure would have gain values written into its spectrum. The corpus this is for
    /// is plain MP4, and refusing loudly is the only safe answer for anything else.
    /// </para>
    /// </remarks>
    public static Mp4AacFrames FindMp4AacFrames(Stream mp4)
    {
        ArgumentNullException.ThrowIfNull(mp4);

        // NOT metadataOnly: that mode exists to skip stsz/stco/stsc precisely because a library
        // scan does not need them, and they are the only thing here that says where a frame is.
        // Asking for the cheap open and then reading the sample table gave "the file has no audio
        // track" — the tables were skipped and the offsets were never built.
        using var demuxer = new Mp4Demuxer(mp4);

        // The constructor only takes the stream; Initialize is what walks the boxes. Without it
        // the track list is empty and this read "the file has no audio track" for a file with a
        // perfectly good one — a refusal that names the file's contents when the fault is the
        // caller's sequencing.
        if (!demuxer.Initialize())
        {
            return Mp4AacFrames.Refuse(
                "the file could not be opened as MP4, so no sample table could be read.");
        }

        if (demuxer.IsFragmented)
        {
            return Mp4AacFrames.Refuse(
                "the file is fragmented, so its sample positions are in trun boxes rather than a "
              + "sample table. Levelling it needs those walked, and writing to offsets resolved "
              + "from the wrong structure would corrupt the spectrum.");
        }

        Mp4Track? track = null;
        foreach (Mp4Track candidate in demuxer.Tracks)
        {
            if (candidate.TrackType != Mp4TrackType.Audio)
                continue;

            if (candidate.GetCodecName() != "aac")
            {
                return Mp4AacFrames.Refuse(
                    $"the audio track is {candidate.GetCodecName()}, not AAC. The global_gain "
                  + "mechanism is AAC's; another codec in an MP4 container needs its own.");
            }

            // More than one audio track is a real shape — alternate languages — and levelling
            // only the first would leave the file inconsistent with itself.
            if (track is not null)
            {
                return Mp4AacFrames.Refuse(
                    "the file has more than one audio track. Which to level, or whether to level "
                  + "all of them to the same gain, is the caller's decision and not one to make "
                  + "silently.");
            }

            track = candidate;
        }

        if (track is null)
            return Mp4AacFrames.Refuse("the file has no audio track.");

        if (track.CodecPrivate is null || track.CodecPrivate.Length == 0)
        {
            return Mp4AacFrames.Refuse(
                "the AAC track carries no esds box, so there is no AudioSpecificConfig to "
              + "configure a decoder with — and without a decoder the gain fields cannot be "
              + "located.");
        }

        ReadOnlySpan<byte> asc =
            AdtsParser.TryExtractAudioSpecificConfig(track.CodecPrivate, out var extracted)
                ? extracted
                : track.CodecPrivate;

        AudioSpecificConfig? config = AdtsParser.ParseAudioSpecificConfig(asc);
        if (config is null)
            return Mp4AacFrames.Refuse("the track's AudioSpecificConfig could not be parsed.");

        if (track.SampleOffsets is null || track.SampleOffsets.Length == 0)
        {
            return Mp4AacFrames.Refuse(
                "the track's sample table resolved to no sample offsets, so no frame can be "
              + "located.");
        }

        var frames = new List<FrameExtent>(track.SampleOffsets.Length);
        for (int i = 0; i < track.SampleOffsets.Length; i++)
        {
            long offset = track.SampleOffsets[i];
            long size = track.SampleSizes is not null && i < track.SampleSizes.Length
                ? track.SampleSizes[i]
                : track.FixedSampleSize;

            if (size <= 0)
                continue;

            if (offset < 0 || offset > int.MaxValue || size > int.MaxValue)
            {
                return Mp4AacFrames.Refuse(
                    $"sample {i} lies at offset {offset} for {size} byte(s), which is outside the "
                  + "range this editor addresses. Levelling reads the whole file into memory, so "
                  + "a file beyond 2 GB needs a streaming edit rather than a wider cast.");
            }

            frames.Add(new FrameExtent((int)offset, (int)size));
        }

        if (frames.Count == 0)
            return Mp4AacFrames.Refuse("every sample in the track is empty.");

        return new Mp4AacFrames { Frames = frames, Config = config };
    }

    /// <summary>
    /// Walks an ADTS stream and returns each raw data block, header excluded.
    /// </summary>
    /// <remarks>
    /// The extents point <i>past</i> the ADTS header, because that is what the decoder's survey
    /// takes and what the bit offsets are relative to. The header length is 7 bytes, or 9 when
    /// the CRC is present — the <c>protection_absent</c> flag inverted, which is the bit most
    /// often read the wrong way round.
    /// </remarks>
    public static List<FrameExtent> EnumerateAdtsFrames(ReadOnlySpan<byte> file)
    {
        var frames = new List<FrameExtent>();
        int at = 0;

        while (at + 7 <= file.Length)
        {
            // syncword: 12 bits of 1
            if (file[at] != 0xFF || (file[at + 1] & 0xF0) != 0xF0)
            {
                at++;
                continue;
            }

            bool protectionAbsent = (file[at + 1] & 0x01) != 0;
            int frameLength = ((file[at + 3] & 0x03) << 11)
                            | (file[at + 4] << 3)
                            | (file[at + 5] >> 5);

            if (frameLength < 7 || at + frameLength > file.Length)
                break;

            int headerLength = protectionAbsent ? 7 : 9;
            if (frameLength > headerLength)
                frames.Add(new FrameExtent(at + headerLength, frameLength - headerLength));

            at += frameLength;
        }

        return frames;
    }
}
