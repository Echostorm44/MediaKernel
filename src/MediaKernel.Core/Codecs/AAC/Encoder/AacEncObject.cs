// MediaKernel - the AAC encoder's object: init, one frame, end
//
// The other half of libavcodec/aacenc.c. AacEnc.cs holds the stages a frame passes through -
// the windows, the bitstream writer, the stereo tools; this holds aac_encode_init, dsp_init,
// alloc_buffers, aac_encode_frame and aac_encode_end, which are what drive them. One C file,
// two C# files, because a single 2,000-line file is harder to read than the split and nothing
// about the translation depends on their being together.
//
// What only this half can get wrong is the ASSEMBLY. Every stage below it is already verified
// against FFmpeg's own C through a shadow DLL, one stage at a time. None of those gates can see
// the order the elements are written in, that lambda carries across frames, that the window
// decision made in the first pass is read again in the rate-control loop, or that a frame is
// re-encoded from scratch when the rate control rejects its size - and each of those produces
// plausible audio when wrong.

using System;

using MediaKernel.Core.Codecs.Audio.Flac;
using MediaKernel.Core.Dsp.Tx;

namespace MediaKernel.Core.Codecs.AAC.Encoder;

internal static partial class AacEnc
{
    /// <summary><c>TYPE_SCE</c>.</summary>
    private const int TypeSce = 0;

    /// <summary><c>TYPE_CPE</c>.</summary>
    private const int TypeCpe = 1;

    /// <summary><c>TYPE_LFE</c>.</summary>
    private const int TypeLfe = 3;

    /// <summary><c>TYPE_END</c>, the three bits that close a raw data block.</summary>
    private const int TypeEnd = 7;

    /// <summary><c>CLIP_AVOIDANCE_FACTOR</c>.</summary>
    private const float ClipAvoidanceFactor = 0.95f;

    /// <summary><c>TNS_MAX_ORDER</c>.</summary>
    private const int TnsMaxOrder = 20;

    /// <summary>
    /// <c>RESERVED_BT</c>: "band types following are encoded differently from others". A band
    /// type above it is noise or intensity stereo, which the previous frame may have left
    /// behind, so the frame loop clears those back to zero before quantising.
    /// </summary>
    private const int ReservedBt = 12;

    /// <summary><c>ff_mpeg4audio_sample_rates</c>.</summary>
    private static ReadOnlySpan<int> SampleRates =>
    [
        96000, 88200, 64000, 48000, 44100, 32000,
        24000, 22050, 16000, 12000, 11025, 8000, 7350
    ];

    /// <summary>
    /// <c>aac_encode_init</c>, with <c>dsp_init</c> and <c>alloc_buffers</c> folded in where the
    /// C calls them.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Only the standard channel configurations are built here. The C falls back to a program
    /// config element for any layout that <c>aac_normal_chan_layouts</c> does not hold, chosen
    /// from <c>aac_pce_configs</c>; that table and the layout comparison are not translated, so
    /// a layout needing one is refused by name rather than encoded as something else. One to
    /// eight channels in their default order - which is every layout a ripper or a radio
    /// recorder produces - goes through the indexed path and needs no PCE.
    /// </para>
    /// <para>
    /// The order matters in one place: the psychoacoustic model is initialised <b>after</b> the
    /// audio specific config is written, because the C does it in that order and
    /// <c>put_audio_specific_config</c> reads <c>needs_pce</c> and the sample rate index that
    /// the lines above it set.
    /// </para>
    /// </remarks>
    public static AacEncContext Init(AacEncoderSettings settings)
    {
        var s = new AacEncContext();

        if (settings.Channels is < 1 or > 8)
        {
            throw new NotSupportedException(
                $"{settings.Channels} channels: only the standard configurations for 1 to 8 "
                + "channels are translated. Anything else needs a program config element, which "
                + "means porting aac_pce_configs and the layout comparison, and encoding it as "
                + "a standard layout instead would silently reorder the channels.");
        }

        if (settings.ForcePce)
        {
            throw new NotSupportedException(
                "A forced program config element is not translated. The C would pick a row of "
                + "aac_pce_configs here; refusing is better than writing a standard "
                + "configuration while the caller believes a PCE was written.");
        }

        if (!DefaultLayoutIsIndexable(settings.Channels))
        {
            throw new NotSupportedException(
                $"{settings.Channels} channels needs a program config element, which is not "
                + "translated. " + WhyNotIndexable(settings.Channels)
                + " Writing an indexed channel configuration instead would produce a stream "
                + "that decodes with the wrong channel assignment, which is why this refuses "
                + "rather than approximating.");
        }

        // Constants.
        s.LastFramePbCount = 0;
        s.Lambda = settings.GlobalQuality > 0 ? settings.GlobalQuality : 120;
        s.Channels = settings.Channels;

        // A standard layout, so no PCE: the maps are indexed by channel count.
        s.NeedsPce = false;
        s.ReorderMap = AacEncTables.ChanMap(s.Channels).ToArray();
        s.ChanMap = AacEncTables.ChanConfig(s.Channels).ToArray();

        long bitRate = settings.BitRate;

        if (bitRate == 0)
        {
            // The C's own guess, per ELEMENT and not per channel: a pair is worth more than two
            // single channels, and an LFE very much less.
            for (int i = 1; i <= s.ChanMap[0]; i++)
            {
                bitRate += s.ChanMap[i] switch
                {
                    TypeCpe => 128000,
                    TypeLfe => 16000,
                    _ => 69000,
                };
            }
        }

        s.SamplerateIndex = -1;

        for (int i = 0; i < SampleRates.Length; i++)
        {
            if (SampleRates[i] == settings.SampleRate)
            {
                s.SamplerateIndex = i;
                break;
            }
        }

        if (s.SamplerateIndex < 0)
        {
            throw new NotSupportedException(
                $"{settings.SampleRate} Hz is not an MPEG-4 audio sample rate. The C asserts "
                + "here (av_assert1(i < 13)) and would walk off the table in a release build.");
        }

        // The bitrate ceiling: 6144 bits per channel per frame is what the bitstream can carry.
        long ceiling = (long)(6144 * s.Channels / 1024.0 * settings.SampleRate);
        bitRate = Math.Min(ceiling, bitRate);

        s.Profile = AacProfileLow;
        s.Coder = settings.Coder;

        // "M/S introduces horrible artifacts with multichannel files, this is temporary" - and
        // it has been temporary since 2015. Translated because it changes the output.
        bool midSide = settings.MidSide && s.Channels <= 3;
        bool midSideSearch = settings.MidSideSearch && midSide;

        s.Settings = settings with
        {
            BitRate = bitRate,
            MidSide = midSide,
            MidSideSearch = midSideSearch,
        };

        DspInit(s);
        AllocBuffers(s);

        s.Extradata = PutAudioSpecificConfig(s, auxData: string.Empty);

        // The psychoacoustic model, after the config as in the C. grouping[i] says whether
        // element i is a pair, which is exactly what ff_psy_init's group map wants - its
        // entries are counts minus one.
        ReadOnlySpan<byte> sizesLong = AacEncTables.SwbSize1024(s.SamplerateIndex);
        ReadOnlySpan<byte> sizesShort = AacEncTables.SwbSize128(s.SamplerateIndex);

        var grouping = new byte[s.ChanMap[0]];

        for (int i = 0; i < s.ChanMap[0]; i++)
            grouping[i] = s.ChanMap[i + 1] == TypeCpe ? (byte)1 : (byte)0;

        PsyModel.Init(s.Psy, settings.SampleRate, s.Channels, bitRate, settings.Cutoff,
                      sizesLong, sizesShort, sizesLong.Length, sizesShort.Length,
                      grouping, settings.GlobalQuality, settings.QScale);

        s.LpcContext = new Lpc();
        s.LpcContext.Init(2 * 1024, TnsMaxOrder, LpcType.Levinson);

        // Not an arbitrary seed: the decoder reproduces the same sequence from it, so a
        // different value is a different decode.
        s.RandomState = 0x1f2e3d4c;

        // THE QUEUE STARTS AT initial_padding, NOT AT ZERO. ff_af_queue_init does
        // "remaining_samples = avctx->initial_padding", which aac_encode_init set to 1024 -
        // the encoder's one-frame delay - and aac_encode_frame's flush returns early on
        // "!s->afq.remaining_samples". So N frames in leaves 1024 still owed and the flush
        // emits one more packet: N + 1 packets for N frames.
        //
        // Starting this at 0 cost exactly that packet. FFmpeg gave 13 for 12 frames and this
        // port gave 12, with every other byte of the config already identical, which is a
        // bookkeeping constant rather than arithmetic.
        s.RemainingSamples = 1024;

        return s;
    }

    /// <summary><c>AV_PROFILE_AAC_LOW</c>.</summary>
    private const int AacProfileLow = 1;

    /// <summary>
    /// Whether this channel count's <b>default</b> layout can be coded with an indexed channel
    /// configuration, needing no program config element.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Two separate conditions in the C, and a count has to clear both. It needs a row in
    /// <c>aac_chan_configs</c> - 7 channels has <c>{0}</c>, "invalid without PCE" - and its
    /// layout has to be one of the seven in <c>aac_normal_chan_layouts</c>, or
    /// <c>needs_pce</c> stays set.
    /// </para>
    /// <para>
    /// <b>Measured against FFmpeg's own encoder on 2026-11-28, not derived.</b> This port's API
    /// takes a channel count where the C takes an <c>AVChannelLayout</c>, so what matters is
    /// whether the count's DEFAULT layout is normal - and that is a fact about
    /// <c>av_channel_layout_default</c>, not something the AAC tables state. Opening FFmpeg's
    /// encoder for each count and reading the audio specific config back gave: 1, 2, 4, 5, 6
    /// and 8 produce a plain five-byte config, while 3 produces sixteen bytes and 7 eighteen,
    /// both carrying a PCE. FFmpeg encodes all eight counts; it is this port that declines two
    /// of them.
    /// </para>
    /// </remarks>
    private static bool DefaultLayoutIsIndexable(int channels) => channels is 1 or 2 or 4 or 5 or 6 or 8;

    /// <summary>Why a count is not indexable, for the refusal's message.</summary>
    private static string WhyNotIndexable(int channels) => channels switch
    {
        3 => "Three channels default to 2.1 (front left, front right, LFE), and the seven "
             + "normal layouts hold 3.0 (front left, front right, front centre) instead - so "
             + "FFmpeg writes a PCE here, a sixteen-byte config rather than five.",

        7 => "Seven channels has no standard configuration at all - aac_chan_configs holds {0} "
             + "for it - so FFmpeg codes it through a PCE, an eighteen-byte config rather than "
             + "five.",

        _ => "The count's default layout is not one of the seven aac_normal_chan_layouts.",
    };

    /// <summary>
    /// <c>dsp_init</c>: the two forward transforms, at the encoder's scale of 32768.
    /// </summary>
    private static void DspInit(AacEncContext s) => CreateTransforms(s);

    /// <summary>
    /// <c>alloc_buffers</c>: three frames of input per channel, one element per entry the
    /// channel map declares, and the scratch every stage borrows.
    /// </summary>
    /// <remarks>
    /// Three frames of 1024, not one: the 1024 the previous frame overlapped with, the 1024
    /// being transformed, and the 1024 just handed in. The window decision then looks a further
    /// 448 + 64 samples into the newest of them, which is why the lookahead is inside the
    /// buffer rather than a separate one.
    ///
    /// The scratch is allocated here and never again. Per-frame allocation is a defect in this
    /// project and these are not small - the two-loop scratch alone is several kilobytes, and
    /// the band cost cache is 256 x 128 entries.
    /// </remarks>
    private static void AllocBuffers(AacEncContext s)
    {
        s.PlanarSamples = new float[s.Channels][];

        for (int ch = 0; ch < s.Channels; ch++)
            s.PlanarSamples[ch] = new float[3 * 1024];

        s.Cpe = new AacChannelElement[s.ChanMap[0]];

        for (int i = 0; i < s.Cpe.Length; i++)
            s.Cpe[i] = new AacChannelElement();

        s.Windows = new AacPsy.WindowInfo[s.Channels];

        s.TrellisScratch = new AacCoderTrellis.Scratch();
        s.BandScratch = new AacCoder.BandCostScratch();
        s.BandCache = new AacCoder.BandCostCache();
        s.TwoloopScratch = new AacCoderTwoloop.Scratch();

        // Fetched once: the accessor allocates, so calling it per channel per frame would
        // allocate on every frame. The per-element copy into the ICS below is a copy into an
        // array that already exists.
        s.SwbOffsetLong = AacHuffmanTables.GetSwbOffsets(s.SamplerateIndex, isShortBlock: false);
        s.SwbOffsetShort = AacHuffmanTables.GetSwbOffsets(s.SamplerateIndex, isShortBlock: true);
    }

    /// <summary><c>aac_encode_end</c>.</summary>
    public static void End(AacEncContext s)
    {
        s.Mdct1024 = null;
        s.Mdct128 = null;
        PsyModel.End(s.Psy);
        s.LpcContext?.End();
        s.LpcContext = null;
        s.PlanarSamples = [];
        s.Cpe = [];
    }

    /// <summary>
    /// The average lambda the rate control settled on - the C's <c>Qavg</c>.
    /// </summary>
    /// <remarks>
    /// Reported rather than logged. A drifting average is the cheapest sign that the rate
    /// control is not settling, and the C prints it at close where nothing can act on it.
    /// </remarks>
    public static double AverageLambda(AacEncContext s) =>
        s.LambdaCount != 0 ? s.LambdaSum / s.LambdaCount : double.NaN;

    /// <summary>
    /// <c>aac_encode_frame</c>: one frame of planar input in, one packet out.
    /// </summary>
    /// <param name="s">The encoder.</param>
    /// <param name="input">
    /// One plane of <paramref name="nbSamples"/> floats per channel, or <c>null</c> to flush.
    /// </param>
    /// <param name="nbSamples">Samples per channel, up to 1024.</param>
    /// <param name="packet">
    /// Receives the packet. Must hold at least 8,192 bytes per channel, which is what the C
    /// allocates - the rate-control loop writes into it repeatedly and only the last attempt is
    /// kept, so it has to be big enough for the worst one.
    /// </param>
    /// <returns>The packet's length in bytes, or 0 when this call produced none.</returns>
    /// <remarks>
    /// <para>
    /// <b>The structure is two passes over the elements with a loop around the second.</b> The
    /// first pass decides each channel's window and transforms it, because the window decision
    /// needs the lookahead and must be made before anything is quantised. The second pass
    /// quantises and writes, and the whole of it runs again - from <c>init_put_bits</c> - when
    /// the rate control rejects the size it produced. That is why the window decisions live in a
    /// frame-lifetime array: they are made once and read on every attempt.
    /// </para>
    /// <para>
    /// Two deliberate copies of FFmpeg's own oddities, kept because they change the output:
    /// </para>
    /// <para>
    /// The coefficient restore after a rejected attempt reads a <b>stale</b> <c>tag</c>. The C's
    /// loop is <c>for (i = 0; i &lt; s->chan_map[0]; i++) { chans = tag == TYPE_CPE ? 2 : 1;
    /// cpe = &amp;s->cpe[i]; ... }</c> and never reassigns <c>tag</c> inside it, so every
    /// element is restored with the channel count of whichever element the pass above happened
    /// to leave in <c>tag</c> - the last one. For a uniform layout that is correct by accident;
    /// for a mixed layout it restores the wrong number of channels for every element but the
    /// last. Translated as written. "Fixing" it here would make our output differ from every
    /// FFmpeg-encoded file.
    /// </para>
    /// <para>
    /// And <c>pred_mode</c> is declared, tested in the restore condition, and never assigned -
    /// main-profile prediction is not implemented - so it is always 0. Kept as a constant so
    /// that the condition reads the same as the C's.
    /// </para>
    /// </remarks>
    public static int EncodeFrame(AacEncContext s, float[][]? input, int nbSamples, byte[] packet)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(packet);

        int needed = 8192 * s.Channels;

        if (packet.Length < needed)
        {
            throw new ArgumentException(
                $"The packet buffer holds {packet.Length} bytes where {needed} are needed "
                + $"(8,192 per channel, as ff_alloc_packet reserves). The rate-control loop "
                + "rewrites this buffer on every attempt, so it must fit the largest attempt "
                + "and not the final packet.", nameof(packet));
        }

        if (input is not null)
        {
            if (nbSamples is < 0 or > 1024)
            {
                throw new ArgumentOutOfRangeException(nameof(nbSamples), nbSamples,
                    "A frame carries at most 1024 samples per channel.");
            }

            s.RemainingSamples += nbSamples;
        }
        else if (s.RemainingSamples == 0)
        {
            // Nothing buffered and nothing handed in: the encoder is drained.
            return 0;
        }

        CopyInputSamples(s, input, nbSamples);

        // frame_num belongs to libavcodec's generic encode loop rather than to the codec, and
        // that loop counts it AFTER the callback: avcodec_send_frame calls
        // encode_send_frame_internal and only then does avctx->frame_num++ (encode.c:519).
        // So aac_encode_frame really does see zero on the first frame, and its
        // "if (!avctx->frame_num) return 0" really does fire - the first call fills the
        // overlap buffer and produces NO PACKET.
        //
        // CORRECTED 2026-11-29. This counted before the call, which made the early return
        // unreachable and the first call emit a four-to-six byte packet of the encoder's
        // zero-initialised state. The shadow harness counted it the same way, so the two
        // agreed and the byte comparison passed while BOTH differed from ffmpeg.exe by a
        // whole frame. It was found by measuring where the audio actually starts in a rip:
        // ours opened with an all-zero frame and then the priming frame, where ffmpeg.exe's
        // opens with the priming frame alone - and the extra frame at the front cost the last
        // frame of input off the end.
        bool firstFrame = s.FrameNum == 0;

        if (input is not null)
            s.FrameNum++;

        if (firstFrame)
            return 0;

        // ── first pass: the window decision and the transform, per channel ──

        int startCh = 0;

        for (int i = 0; i < s.ChanMap[0]; i++)
        {
            int tag = s.ChanMap[i + 1];
            int chans = tag == TypeCpe ? 2 : 1;
            AacChannelElement cpe = s.Cpe[i];

            for (int ch = 0; ch < chans; ch++)
            {
                AacSingleChannelElement sce = cpe.Ch[ch];
                AacIndividualChannelStream ics = sce.Ics;

                s.CurChannel = startCh + ch;

                float[] overlap = s.PlanarSamples[s.CurChannel];

                // samples2 = overlap + 1024, and the lookahead starts a further 448 + 64 into
                // it. Those two constants are the filter's own delay and are not round numbers
                // by accident; they put the lookahead inside the newest frame.
                Span<float> lookahead = input is not null
                    ? overlap.AsSpan(1024 + 448 + 64)
                    : [];

                ref AacPsy.WindowInfo wi = ref s.Windows[s.CurChannel];

                if (tag == TypeLfe)
                {
                    // An LFE never switches windows and never groups: the C writes the decision
                    // out by hand rather than asking the model.
                    wi.Type0 = AacWindowSequence.OnlyLong;
                    wi.Type1 = AacWindowSequence.OnlyLong;
                    wi.WindowShape = 0;
                    wi.NumWindows = 1;
                    wi.Grouping[0] = 1;
                    wi.Clipping[0] = 0;

                    // "Only the lowest 12 coefficients are used in a LFE channel" - and the
                    // expression gives 8 of them from 11.025 kHz to 16 kHz.
                    ics.NumSwb = s.SamplerateIndex >= 8 ? 1 : 3;
                }
                else
                {
                    wi = s.Psy.LameWindow(s.CurChannel, lookahead, ics.WindowSequence[0]);
                }

                ics.WindowSequence[1] = ics.WindowSequence[0];
                ics.WindowSequence[0] = wi.Type0;
                ics.UseKbWindow[1] = ics.UseKbWindow[0];
                ics.UseKbWindow[0] = (byte)wi.WindowShape;
                ics.NumWindows = wi.NumWindows;

                bool shortBlock = ics.NumWindows == 8;

                ReadOnlySpan<byte> swbSizes = shortBlock
                    ? AacEncTables.SwbSize128(s.SamplerateIndex)
                    : AacEncTables.SwbSize1024(s.SamplerateIndex);

                swbSizes.CopyTo(ics.SwbSizes);

                if (tag != TypeLfe)
                {
                    ics.NumSwb = shortBlock
                        ? AacEncTables.NumSwb128[s.SamplerateIndex]
                        : AacEncTables.NumSwb1024[s.SamplerateIndex];
                }

                ics.MaxSfb = (byte)Math.Min(ics.MaxSfb, ics.NumSwb);

                int[] swbOffset = shortBlock ? s.SwbOffsetShort : s.SwbOffsetLong;
                swbOffset.AsSpan().CopyTo(ics.SwbOffset);

                ics.TnsMaxBands = shortBlock
                    ? AacHuffmanTables.TnsMaxBandsShort[s.SamplerateIndex]
                    : AacHuffmanTables.TnsMaxBandsLong[s.SamplerateIndex];

                for (int w = 0; w < ics.NumWindows; w++)
                    ics.GroupLen[w] = (byte)wi.Grouping[w];

                // Clipping risk, measured on the MDCT's input - which is twice its output, so
                // the window length here is 2048 / num_windows and the windows step by 128.
                float clipAvoidance = 0.0f;

                for (int w = 0; w < ics.NumWindows; w++)
                {
                    int wlen = 2048 / ics.NumWindows;
                    float max = 0;

                    for (int j = 0; j < wlen; j++)
                        max = MathF.Max(max, MathF.Abs(overlap[w * 128 + j]));

                    wi.Clipping[w] = max;
                }

                for (int w = 0; w < ics.NumWindows; w++)
                {
                    if (wi.Clipping[w] > ClipAvoidanceFactor)
                    {
                        ics.WindowClipping[w] = 1;
                        clipAvoidance = MathF.Max(clipAvoidance, wi.Clipping[w]);
                    }
                    else
                    {
                        ics.WindowClipping[w] = 0;
                    }
                }

                ics.ClipAvoidanceFactor = clipAvoidance > ClipAvoidanceFactor
                    ? ClipAvoidanceFactor / clipAvoidance
                    : 1.0f;

                ApplyWindowAndMdct(s, sce, overlap);

                for (int k = 0; k < 1024; k++)
                {
                    // Headroom for the energy calculation, which squares these.
                    if (!(MathF.Abs(sce.Coeffs[k]) < 1E16f))
                    {
                        throw new ArgumentException(
                            "Input contains (near) NaN or +-Inf: coefficient " + k
                            + " of channel " + s.CurChannel + " is " + sce.Coeffs[k]
                            + ". The energy calculation squares these, so there is no value to "
                            + "clamp to that would not be a guess.", nameof(input));
                    }
                }

                AvoidClipping(sce);
            }

            startCh += chans;
        }

        // ── second pass, with the rate control around it ──

        s.Pb ??= new PutBitContext(packet, needed);

        int frameBits = 0;
        int its = 0;
        bool msMode = false, isMode = false, tnsMode = false;
        const bool PredMode = false;   // main-profile prediction: declared in the C, never set

        var chanElCounter = new int[4];

        while (true)
        {
            s.Pb.Reset(packet, needed);

            // The C writes LIBAVCODEC_IDENT into every 256th frame unless AV_CODEC_FLAG_BITEXACT
            // is set. This port never writes it - it would stamp a libavcodec version string
            // into our output, which would be a false claim about what encoded the file - so it
            // behaves as FFmpeg does with BITEXACT, which is also how the shadow is opened.

            startCh = 0;
            int targetBits = 0;
            Array.Clear(chanElCounter);

            for (int i = 0; i < s.ChanMap[0]; i++)
            {
                int tag = s.ChanMap[i + 1];
                int chans = tag == TypeCpe ? 2 : 1;
                AacChannelElement cpe = s.Cpe[i];

                cpe.CommonWindow = 0;
                Array.Clear(cpe.IsMask);
                Array.Clear(cpe.MsMask);

                s.Pb.PutBits(3, (uint)tag);
                s.Pb.PutBits(4, (uint)chanElCounter[tag]++);

                for (int ch = 0; ch < chans; ch++)
                {
                    AacSingleChannelElement sce = cpe.Ch[ch];
                    sce.Tns.Clear();

                    for (int w = 0; w < 128; w++)
                    {
                        if (sce.BandType[w] > ReservedBt)
                            sce.BandType[w] = 0;
                    }
                }

                s.Psy.BitresAlloc = -1;
                s.Psy.BitresBits = s.LastFramePbCount / s.Channels;

                // psy_3gpp_analyze is the group loop and nothing else, so it is inlined here -
                // which is what its "diverged" entry in the port checklist records.
                for (int ch = 0; ch < chans; ch++)
                {
                    s.Psy.AnalyzeChannel(startCh + ch, s.Cpe[i].Ch[ch].Coeffs,
                                         in s.Windows[startCh + ch],
                                         AacEncTables.NumSwb1024[s.SamplerateIndex],
                                         AacEncTables.NumSwb128[s.SamplerateIndex],
                                         AacEncTables.SwbSize1024(s.SamplerateIndex),
                                         AacEncTables.SwbSize128(s.SamplerateIndex),
                                         s.Settings.SampleRate, s.Psy.Cutoff,
                                         s.Settings.QScale, s.Settings.GlobalQuality,
                                         s.Psy.Ch[startCh + ch].PsyBands);
                }

                if (s.Psy.BitresAlloc > 0)
                {
                    // "Lambda unused here on purpose, we need to take psy's unscaled allocation"
                    targetBits += (int)(s.Psy.BitresAlloc
                        * (s.Lambda / (s.Settings.GlobalQuality != 0
                                        ? s.Settings.GlobalQuality : 120)));
                    s.Psy.BitresAlloc /= chans;
                }

                s.CurType = tag;

                var elementSettings = s.Settings with { IsChannelPair = tag == TypeCpe };

                for (int ch = 0; ch < chans; ch++)
                {
                    s.CurChannel = startCh + ch;
                    AacSingleChannelElement sce = cpe.Ch[ch];
                    ReadOnlySpan<AacPsyBand> bands = s.Psy.Ch[s.CurChannel].PsyBands;

                    if (s.Settings.Pns)
                        AacEncPns.MarkPns(sce, bands, elementSettings, s.Lambda);

                    SearchForQuantizers(s, sce, bands, elementSettings);
                }

                if (chans > 1
                    && s.Windows[startCh].Type0 == s.Windows[startCh + 1].Type0
                    && s.Windows[startCh].WindowShape == s.Windows[startCh + 1].WindowShape)
                {
                    cpe.CommonWindow = 1;

                    for (int w = 0; w < s.Windows[startCh].NumWindows; w++)
                    {
                        if (s.Windows[startCh].Grouping[w] != s.Windows[startCh + 1].Grouping[w])
                        {
                            cpe.CommonWindow = 0;
                            break;
                        }
                    }
                }

                for (int ch = 0; ch < chans; ch++)
                {
                    AacSingleChannelElement sce = cpe.Ch[ch];
                    s.CurChannel = startCh + ch;
                    ReadOnlySpan<AacPsyBand> bands = s.Psy.Ch[s.CurChannel].PsyBands;

                    if (s.Settings.Tns)
                    {
                        AacEncTns.SearchForTns(s.LpcContext!, sce, bands, s.SamplerateIndex);
                        AacEncTns.ApplyTns(sce);
                    }

                    if (sce.Tns.Present != 0)
                        tnsMode = true;

                    if (s.Settings.Pns)
                    {
                        AacEncPns.SearchForPns(s.BandScratch!, sce, bands, elementSettings,
                                               s.Lambda, ref s.RandomState);
                    }
                }

                s.CurChannel = startCh;

                if (s.Settings.IntensityStereo && chans > 1)
                {
                    AacEncIs.SearchForIs(s.BandScratch!, cpe,
                                         s.Psy.Ch[startCh].PsyBands,
                                         s.Psy.Ch[startCh + 1].PsyBands,
                                         s.Lambda, s.Settings.SampleRate);

                    if (cpe.IsMode != 0)
                        isMode = true;

                    ApplyIntensityStereo(cpe);
                }

                if (s.Settings.MidSide && chans > 1)
                {
                    if (s.Settings.MidSideSearch)
                    {
                        AacCoder.SearchForMs(s.BandScratch!, cpe,
                                             s.Psy.Ch[startCh].PsyBands,
                                             s.Psy.Ch[startCh + 1].PsyBands, s.Lambda);
                    }
                    else if (cpe.CommonWindow != 0)
                    {
                        // The whole mask, not a search: a different encode rather than a
                        // cheaper route to the same one.
                        Array.Fill(cpe.MsMask, (byte)1);
                    }

                    ApplyMidSideStereo(cpe);
                }

                AdjustFrameInformation(cpe, chans);

                if (chans == 2)
                {
                    s.Pb.PutBits(1, (uint)cpe.CommonWindow);

                    if (cpe.CommonWindow != 0)
                    {
                        PutIcsInfo(s.Pb, cpe.Ch[0].Ics);
                        EncodeMsInfo(s.Pb, cpe);

                        if (cpe.MsMode != 0)
                            msMode = true;
                    }
                }

                for (int ch = 0; ch < chans; ch++)
                {
                    s.CurChannel = startCh + ch;
                    EncodeIndividualChannel(s, s.TrellisScratch!, s.BandScratch!, cpe.Ch[ch],
                                            cpe.CommonWindow != 0, s.Lambda);
                }

                startCh += chans;
            }

            if (s.Settings.QScale)
            {
                // A constant Q-scale means the caller asked for a quality, not a rate.
                break;
            }

            frameBits = s.Pb.BitsCount;

            int rateBits = (int)(s.Settings.BitRate * 1024 / s.Settings.SampleRate);
            rateBits = Math.Min(rateBits, 6144 * s.Channels - 3);

            int tooManyBits = Math.Max(targetBits, rateBits);
            tooManyBits = Math.Min(tooManyBits, 6144 * s.Channels - 3);

            int tooFewBits = Math.Min(Math.Max(rateBits - rateBits / 4, targetBits), tooManyBits);

            if (s.Settings.BitRateTolerance == 0)
            {
                // Strict bit-rate control: re-encode until it fits. FFmpeg's own default for
                // bit_rate_tolerance is 4,000,000, so this branch is only reached when a caller
                // asks for it - and with the two-loop coder it does not always terminate, which
                // is why nothing selects it by accident.
                if (rateBits < frameBits)
                {
                    float strictRatio = (float)rateBits / frameBits;
                    s.Lambda *= MathF.Min(0.9f, strictRatio);
                    continue;
                }

                s.Lambda = s.Settings.GlobalQuality > 0 ? s.Settings.GlobalQuality : 120;
                break;
            }

            // ABR: strict about increasing only.
            tooFewBits -= tooFewBits / 8;
            tooManyBits += tooManyBits / 2;

            if (its == 0
                || (its < 5 && (frameBits < tooFewBits || frameBits > tooManyBits))
                || frameBits >= 6144 * s.Channels - 3)
            {
                float ratio = (float)rateBits / frameBits;

                if (frameBits >= tooFewBits && frameBits <= tooManyBits)
                {
                    // Steady state: nudge lambda rather than jump, because large jumps in
                    // lambda are audible as artefacts.
                    ratio = MathF.Sqrt(MathF.Sqrt(ratio));
                    ratio = Math.Clamp(ratio, 0.9f, 1.1f);
                }
                else
                {
                    ratio = MathF.Sqrt(ratio);
                }

                s.Lambda = Math.Clamp(s.Lambda * ratio, float.Epsilon, 65536.0f);

                if (ratio > 0.9f && ratio < 1.1f)
                {
                    break;
                }

                if (isMode || msMode || tnsMode || PredMode)
                {
                    // The stereo tools and TNS rewrote the coefficients in place, so another
                    // attempt has to start from the spectrum as the transform produced it.
                    //
                    // AND THIS LOOP READS A STALE tag - FFmpeg's does, so this one does. The C
                    // never reassigns tag inside it, so chans comes from whichever element the
                    // pass above left in tag, which is the LAST one. For a uniform layout that
                    // is right by accident; for a mixed one it restores the wrong channel count
                    // for every element but the last. Correcting it would make our output
                    // differ from every file FFmpeg has encoded.
                    int staleTag = s.ChanMap[s.ChanMap[0]];
                    s.RateControlRestores++;

                    for (int i = 0; i < s.ChanMap[0]; i++)
                    {
                        int chans = staleTag == TypeCpe ? 2 : 1;
                        AacChannelElement cpe = s.Cpe[i];

                        for (int ch = 0; ch < chans; ch++)
                            cpe.Ch[ch].PCoeffs.CopyTo(cpe.Ch[ch].Coeffs, 0);
                    }
                }

                its++;
                s.RateControlRetries++;
            }
            else
            {
                break;
            }
        }

        s.Pb.PutBits(3, TypeEnd);
        s.Pb.Flush();

        s.LastFramePbCount = s.Pb.BitsCount;

        s.LambdaSum += s.Lambda;
        s.LambdaCount++;

        // One frame's worth leaves the queue, which is what lets the flush know when it is done.
        s.RemainingSamples = Math.Max(0, s.RemainingSamples - 1024);

        return s.Pb.BytesOutput;
    }

    /// <summary>
    /// <c>s->coder->search_for_quantizers</c>: all that is left of <c>ff_aac_coders</c>.
    /// </summary>
    /// <remarks>
    /// The table's two rows differ in this slot alone - see <see cref="AacCoderKind"/>. The two
    /// searches take different arguments here because an earlier increment gave each of them the
    /// context pieces it reads as explicit parameters rather than passing the whole context; in
    /// the C both have the same signature because a function pointer forces it.
    /// </remarks>
    private static void SearchForQuantizers(AacEncContext s, AacSingleChannelElement sce,
                                            ReadOnlySpan<AacPsyBand> bands,
                                            AacEncoderSettings elementSettings)
    {
        switch (s.Coder)
        {
            case AacCoderKind.Twoloop:
                int cutoff = s.Psy.Cutoff;
                AacCoderTwoloop.SearchForQuantizersTwoloop(
                    s.TwoloopScratch!, s.BandScratch!, s.BandCache!, sce, bands,
                    elementSettings, s.Lambda, s.Psy.BitresAlloc, ref cutoff);
                s.Psy.Cutoff = cutoff;
                break;

            case AacCoderKind.Fast:
                AacCoder.SearchForQuantizersFast(
                    s.BandScratch!, s.BandCache!, sce, bands, elementSettings, s.Lambda);
                break;

            default:
                throw new NotSupportedException(
                    $"Coder {(int)s.Coder} is neither AAC_CODER_TWOLOOP nor AAC_CODER_FAST. The "
                    + "C would index ff_aac_coders out of range here.");
        }
    }
}
