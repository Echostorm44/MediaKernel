// MediaKernel - the AAC encoder itself
//
// A translation of libavcodec/aacenc.c: the file that turns PCM into a frame. Everything in
// the Encoder directory so far decides WHAT to write - which scalefactor, which codebook,
// which bands to throw away - and this is what actually writes it, either side of the
// transform that gets the signal into the frequency domain in the first place.
//
// It is being translated a stage at a time, each stage gated against FFmpeg's own through
// shadow_aaccoder.dll, which now compiles aacenc.c whole. The port checklist says which
// functions are in and which are not.

using System;
using MediaKernel.Core.Dsp.Tx;

namespace MediaKernel.Core.Codecs.AAC.Encoder;

/// <summary><c>aacenc.c</c>: the encoder's own stages.</summary>
internal static partial class AacEnc
{
    /// <summary>
    /// The two lines of <c>aac_encode_init</c> that build the forward transforms.
    /// </summary>
    /// <remarks>
    /// Separated out because the rest of <c>aac_encode_init</c> is not translated yet, and
    /// these two are what every frame needs. They fold into it when it lands.
    /// </remarks>
    public static void CreateTransforms(AacEncContext s)
    {
        // aac_encode_init's own scale, and it is not cosmetic: the encoder works in sample
        // units of 32768 from here to the quantiser, and the psychoacoustic model's
        // thresholds are built on the same scale.
        const float Scale = 32768.0f;

        s.Mdct1024 = TxMdct.Create(1024, inverse: false, full: false, Scale);
        s.Mdct128 = TxMdct.Create(128, inverse: false, full: false, Scale);
    }

    /// <summary>
    /// <c>ff_sine_1024</c>. FFmpeg's table is the first half of this one, which the decoder
    /// generates at twice the length so that its filterbank can index the mirrored half.
    /// </summary>
    private static ReadOnlySpan<float> SineLong1024 => AacWindowTables.SineWindowLong.AsSpan(0, 1024);

    /// <summary><c>ff_sine_128</c>, the first half of the decoder's 256-entry table.</summary>
    private static ReadOnlySpan<float> SineShort128 => AacWindowTables.SineWindowShort.AsSpan(0, 128);

    /// <summary><c>ff_aac_kbd_long_1024</c>: the Kaiser-Bessel derived window at alpha 4.</summary>
    private static ReadOnlySpan<float> KbdLong1024 => AacWindowTables.KbdWindowLong.AsSpan(0, 1024);

    /// <summary><c>ff_aac_kbd_short_128</c>, at alpha 6.</summary>
    private static ReadOnlySpan<float> KbdShort128 => AacWindowTables.KbdWindowShort.AsSpan(0, 128);

    /// <summary><c>fdsp-&gt;vector_fmul</c>: <c>dst[i] = src[i] * win[i]</c>.</summary>
    private static void VectorFmul(Span<float> dst, ReadOnlySpan<float> src,
                                   ReadOnlySpan<float> window, int length)
    {
        for (int i = 0; i < length; i++)
            dst[i] = src[i] * window[i];
    }

    /// <summary>
    /// <c>fdsp-&gt;vector_fmul_reverse</c>: <c>dst[i] = src[i] * win[len - 1 - i]</c>, which is
    /// the second half of an MDCT window read backwards.
    /// </summary>
    private static void VectorFmulReverse(Span<float> dst, ReadOnlySpan<float> src,
                                          ReadOnlySpan<float> window, int length)
    {
        for (int i = 0; i < length; i++)
            dst[i] = src[i] * window[length - 1 - i];
    }

    /// <summary><c>WINDOW_FUNC(only_long)</c>: one 2048-sample window over the whole frame.</summary>
    public static void ApplyOnlyLongWindow(AacSingleChannelElement sce, ReadOnlySpan<float> audio)
    {
        ReadOnlySpan<float> lwindow = sce.Ics.UseKbWindow[0] != 0 ? KbdLong1024 : SineLong1024;
        ReadOnlySpan<float> pwindow = sce.Ics.UseKbWindow[1] != 0 ? KbdLong1024 : SineLong1024;
        Span<float> output = sce.RetBuf;

        VectorFmul(output, audio, lwindow, 1024);
        VectorFmulReverse(output[1024..], audio[1024..], pwindow, 1024);
    }

    /// <summary>
    /// <c>WINDOW_FUNC(long_start)</c>: a long rise into a short fall, which is how the encoder
    /// gets from long blocks to short ones.
    /// </summary>
    public static void ApplyLongStartWindow(AacSingleChannelElement sce, ReadOnlySpan<float> audio)
    {
        // The long window is chosen by use_kb_window[1] here and the short one by [0], the
        // opposite way round from only_long. The window that rises is the one this frame
        // shares with the PREVIOUS frame's fall, and the shapes are recorded in that order.
        ReadOnlySpan<float> lwindow = sce.Ics.UseKbWindow[1] != 0 ? KbdLong1024 : SineLong1024;
        ReadOnlySpan<float> swindow = sce.Ics.UseKbWindow[0] != 0 ? KbdShort128 : SineShort128;
        Span<float> output = sce.RetBuf;

        VectorFmul(output, audio, lwindow, 1024);
        audio.Slice(1024, 448).CopyTo(output[1024..]);
        VectorFmulReverse(output[(1024 + 448)..], audio[(1024 + 448)..], swindow, 128);
        output.Slice(1024 + 576, 448).Clear();
    }

    /// <summary><c>WINDOW_FUNC(long_stop)</c>: the mirror image, short rise into long fall.</summary>
    public static void ApplyLongStopWindow(AacSingleChannelElement sce, ReadOnlySpan<float> audio)
    {
        ReadOnlySpan<float> lwindow = sce.Ics.UseKbWindow[0] != 0 ? KbdLong1024 : SineLong1024;
        ReadOnlySpan<float> swindow = sce.Ics.UseKbWindow[1] != 0 ? KbdShort128 : SineShort128;
        Span<float> output = sce.RetBuf;

        output[..448].Clear();
        VectorFmul(output[448..], audio[448..], swindow, 128);
        audio.Slice(576, 448).CopyTo(output[576..]);
        VectorFmulReverse(output[1024..], audio[1024..], lwindow, 1024);
    }

    /// <summary>
    /// <c>WINDOW_FUNC(eight_short)</c>: eight 256-sample windows, each overlapping the next by
    /// half, laid end to end across the middle 1152 samples of the frame.
    /// </summary>
    public static void ApplyEightShortWindow(AacSingleChannelElement sce, ReadOnlySpan<float> audio)
    {
        ReadOnlySpan<float> swindow = sce.Ics.UseKbWindow[0] != 0 ? KbdShort128 : SineShort128;
        ReadOnlySpan<float> pwindow = sce.Ics.UseKbWindow[1] != 0 ? KbdShort128 : SineShort128;
        Span<float> output = sce.RetBuf;
        int inPos = 448;
        int outPos = 0;

        for (int w = 0; w < 8; w++)
        {
            // Only the FIRST window's rise can have the previous frame's shape; the seven
            // after it are inside this frame and rise against its own.
            VectorFmul(output[outPos..], audio[inPos..], w != 0 ? pwindow : swindow, 128);
            outPos += 128;
            inPos += 128;
            VectorFmulReverse(output[outPos..], audio[inPos..], swindow, 128);
            outPos += 128;
        }
    }

    /// <summary>
    /// <c>apply_window[]</c>: the window shape this frame's sequence calls for.
    /// </summary>
    /// <remarks>
    /// The C indexes an array of four function pointers with <c>window_sequence[0]</c>, which
    /// is read out of a two-bit field and so cannot be out of range. It is a switch here, with
    /// a default that throws: a fifth value would silently leave <c>ret_buf</c> holding the
    /// last frame's samples, and a frame of stale audio is the kind of fault that survives a
    /// test suite.
    /// </remarks>
    public static void ApplyWindow(AacSingleChannelElement sce, ReadOnlySpan<float> audio)
    {
        switch (sce.Ics.WindowSequence[0])
        {
            case AacWindowSequence.OnlyLong: ApplyOnlyLongWindow(sce, audio); break;
            case AacWindowSequence.LongStart: ApplyLongStartWindow(sce, audio); break;
            case AacWindowSequence.EightShort: ApplyEightShortWindow(sce, audio); break;
            case AacWindowSequence.LongStop: ApplyLongStopWindow(sce, audio); break;
            default:
                throw new ArgumentOutOfRangeException(
                    nameof(sce), sce.Ics.WindowSequence[0],
                    "aacenc: there are four window sequences and this is not one of them.");
        }
    }

    /// <summary>
    /// <c>apply_window_and_mdct</c>: window the channel's 2048 saved samples, transform them,
    /// and shift the buffer down ready for the next frame.
    /// </summary>
    /// <param name="audio">
    /// The channel's 2048 saved input samples. The last thing this does is copy its second
    /// half over its first, so the caller's buffer is left holding what the NEXT frame has to
    /// overlap with - which means this parameter is an output as much as an input.
    /// </param>
    public static void ApplyWindowAndMdct(AacEncContext s, AacSingleChannelElement sce,
                                          Span<float> audio)
    {
        Span<float> output = sce.RetBuf;

        ApplyWindow(sce, audio);

        if (sce.Ics.WindowSequence[0] != AacWindowSequence.EightShort)
        {
            s.Mdct1024!.Transform(sce.Coeffs, output);
        }
        else
        {
            // Eight transforms of 128 coefficients each, every one reading 256 windowed
            // samples that overlap the pair either side of it.
            for (int i = 0; i < 1024; i += 128)
                s.Mdct128!.Transform(sce.Coeffs.AsSpan(i, 128), output.Slice(i * 2, 256));
        }

        audio[1024..2048].CopyTo(audio);
        sce.Coeffs.CopyTo(sce.PCoeffs, 0);
    }

    /// <summary>
    /// <c>encode_band_info</c>: settle the scalefactors the special band types carry, then run
    /// the codebook selector over each window group.
    /// </summary>
    /// <remarks>
    /// The C reaches both through the coder dispatch table, and both entries of that table
    /// name the same two functions - the table varies only in its quantiser search - so they
    /// are called directly here. The indirection arrives with <c>ff_aac_coders</c>, which is
    /// where the choice between the two searches is actually made.
    /// </remarks>
    public static void EncodeBandInfo(AacEncContext s, AacCoderTrellis.Scratch trellisScratch,
                                      AacCoder.BandCostScratch bandScratch,
                                      AacSingleChannelElement sce, float lambda)
    {
        AacCoder.SetSpecialBandScalefactors(sce);

        for (int w = 0; w < sce.Ics.NumWindows; w += sce.Ics.GroupLen[w])
            AacCoderTrellis.CodebookTrellisRate(trellisScratch, bandScratch, s.Pb!, sce, w,
                                                sce.Ics.GroupLen[w], lambda);
    }

    /// <summary>
    /// <c>encode_spectral_coeffs</c>: the coefficients themselves, band by band and then
    /// window by window inside each band.
    /// </summary>
    /// <remarks>
    /// Two things here are easy to mistranslate. The scalefactor and codebook come from the
    /// GROUP's first window, <c>w*16 + i</c>, while the coefficients come from each window in
    /// turn, <c>start + w2*128</c> - so a band of a grouped window sequence is written several
    /// times with one scalefactor. And the running offset advances once per band, outside the
    /// window loop, which is why a zeroed band still has to advance it.
    /// </remarks>
    public static void EncodeSpectralCoeffs(AacEncContext s,
                                            AacCoder.BandCostScratch bandScratch,
                                            AacSingleChannelElement sce, float lambda)
    {
        for (int w = 0; w < sce.Ics.NumWindows; w += sce.Ics.GroupLen[w])
        {
            int start = 0;
            for (int i = 0; i < sce.Ics.MaxSfb; i++)
            {
                if (sce.Zeroes[w * 16 + i] != 0)
                {
                    start += sce.Ics.SwbSizes[i];
                    continue;
                }
                for (int w2 = w; w2 < w + sce.Ics.GroupLen[w]; w2++)
                {
                    AacCoder.QuantizeAndEncodeBand(
                        bandScratch, s.Pb!, sce.Coeffs.AsSpan(start + w2 * 128), [],
                        sce.Ics.SwbSizes[i], sce.SfIdx[w * 16 + i], sce.BandType[w * 16 + i],
                        lambda, sce.Ics.WindowClipping[w] != 0);
                }
                start += sce.Ics.SwbSizes[i];
            }
        }
    }

    /// <summary>
    /// <c>encode_individual_channel</c>: one channel of audio, start to finish.
    /// </summary>
    /// <param name="commonWindow">
    /// Set when the pair shares one ics_info, which has then already been written for both
    /// channels and is skipped here.
    /// </param>
    public static void EncodeIndividualChannel(AacEncContext s,
                                               AacCoderTrellis.Scratch trellisScratch,
                                               AacCoder.BandCostScratch bandScratch,
                                               AacSingleChannelElement sce, bool commonWindow,
                                               float lambda)
    {
        PutBitContext pb = s.Pb!;

        // The global gain, which every scalefactor after it is coded as a difference from.
        pb.PutBits(8, (uint)sce.SfIdx[0]);
        if (!commonWindow)
            PutIcsInfo(pb, sce.Ics);
        EncodeBandInfo(s, trellisScratch, bandScratch, sce, lambda);
        EncodeScaleFactors(pb, sce);
        EncodePulses(pb, sce.Pulse);
        pb.PutBits(1, sce.Tns.Present != 0 ? 1u : 0u);
        AacEncTns.EncodeTnsInfo(pb, sce);
        pb.PutBits(1, 0);                               // SSR, which this profile never uses
        EncodeSpectralCoeffs(s, bandScratch, sce, lambda);
    }

    /// <summary>
    /// <c>copy_input_samples</c>: shift each channel's saved input down and append the frame
    /// just handed in, remapping the channels into AAC order on the way.
    /// </summary>
    /// <param name="input">
    /// The caller's channels, in ITS order - the reorder map is applied here, as the C applies
    /// it to <c>frame-&gt;extended_data</c>. Null at the end of the stream, which is not the
    /// same as a frame of zero samples: it means there is nothing to append and the tail is
    /// cleared from 2048 rather than from 2048 plus a count.
    /// </param>
    public static void CopyInputSamples(AacEncContext s, float[][]? input, int nbSamples)
    {
        int end = 2048 + (input != null ? nbSamples : 0);
        byte[] channelMap = s.ReorderMap;

        for (int ch = 0; ch < s.Channels; ch++)
        {
            float[] planar = s.PlanarSamples[ch];

            // The 1024 samples this frame transformed become the 1024 the next one overlaps
            // with. Note the destination is 1024, not 0: the first 1024 are the window's own
            // history and are shifted by apply_window_and_mdct, not here.
            Array.Copy(planar, 2048, planar, 1024, 1024);

            if (input != null)
                Array.Copy(input[channelMap[ch]], 0, planar, 2048, nbSamples);

            Array.Clear(planar, end, 3072 - end);
        }
    }

    /// <summary>
    /// <c>put_pce</c>: the program config element, for a channel layout the format has no
    /// standard configuration number for.
    /// </summary>
    /// <param name="auxData">
    /// <c>LIBAVCODEC_IDENT</c>, or the string "Lavc" when the caller asked for a bit-exact
    /// encode. It is FFmpeg's own version number otherwise, so a byte-exact comparison against
    /// a given ffmpeg build has to be handed that build's string rather than inventing one.
    /// </param>
    public static void PutPce(PutBitContext pb, AacEncContext s, string auxData)
    {
        pb.PutBits(4, 0);

        pb.PutBits(2, (uint)s.Profile);                  // avctx->profile in the C, which
                                                        // is where the context copy came from
        pb.PutBits(4, (uint)s.SamplerateIndex);

        pb.PutBits(4, (uint)s.Pce.NumEle[0]);           // front
        pb.PutBits(4, (uint)s.Pce.NumEle[1]);           // side
        pb.PutBits(4, (uint)s.Pce.NumEle[2]);           // back
        pb.PutBits(2, (uint)s.Pce.NumEle[3]);           // LFE
        pb.PutBits(3, 0);                               // associated data
        pb.PutBits(4, 0);                               // coupling channels

        pb.PutBits(1, 0);                               // stereo mixdown
        pb.PutBits(1, 0);                               // mono mixdown
        pb.PutBits(1, 0);                               // matrix mixdown

        for (int i = 0; i < 4; i++)
        {
            for (int j = 0; j < s.Pce.NumEle[i]; j++)
            {
                // LFE elements are single channels by definition, so only the first three
                // groups carry a pairing bit.
                if (i < 3)
                    pb.PutBits(1, (uint)s.Pce.Pairing[i * 8 + j]);
                pb.PutBits(4, (uint)s.Pce.Index[i * 8 + j]);
            }
        }

        pb.AlignPutBits();
        pb.PutBits(8, (uint)auxData.Length);
        PutString(pb, auxData, terminate: false);
    }

    /// <summary>
    /// <c>put_audio_specific_config</c>: the decoder configuration that goes in the container
    /// rather than in the stream.
    /// </summary>
    /// <returns>The bytes the C leaves in <c>avctx-&gt;extradata</c>.</returns>
    public static byte[] PutAudioSpecificConfig(AacEncContext s, string auxData)
    {
        // The C allocates 32 bytes and reports how many it filled.
        const int MaxSize = 32;
        var extradata = new byte[MaxSize];

        // Zero where a program config element carries the layout instead, and eight channels
        // are declared as seven, because the standard configuration for 7.1 is numbered as
        // though the pair at the back were one channel.
        int channels = s.NeedsPce ? 0 : s.Channels - (s.Channels == 8 ? 1 : 0);

        var pb = new PutBitContext(extradata, MaxSize);
        pb.PutBits(5, (uint)(s.Profile + 1));           // profile
        pb.PutBits(4, (uint)s.SamplerateIndex);
        pb.PutBits(4, (uint)channels);
        // GASpecificConfig
        pb.PutBits(1, 0);                               // frame length - 1024 samples
        pb.PutBits(1, 0);                               // does not depend on core coder
        pb.PutBits(1, 0);                               // is not extension
        if (s.NeedsPce)
            PutPce(pb, s, auxData);

        // SBR explicitly marked absent, so that a decoder does not go looking for it.
        pb.PutBits(11, 0x2b7);                          // sync extension
        pb.PutBits(5, AotSbr);
        pb.PutBits(1, 0);
        pb.Flush();

        return extradata[..pb.BytesOutput];
    }

    /// <summary><c>AOT_SBR</c>: the object type the sync extension names to deny it.</summary>
    private const int AotSbr = 5;

    /// <summary><c>TYPE_FIL</c>: the fill element, which is what carries the encoder's name.</summary>
    private const int TypeFil = 6;

    /// <summary>
    /// <c>put_bitstream_info</c>: a fill element carrying the encoder's name, written once
    /// every 256 frames and not at all for a bit-exact encode.
    /// </summary>
    /// <remarks>
    /// The length is the name plus two, and the padding arithmetic is the part worth reading
    /// twice: <c>padbits</c> is how many bits the alignment is about to insert, measured
    /// BEFORE the align, and the element then closes with <c>12 - padbits</c> zero bits. So
    /// the element's total length does not depend on where in the byte it started, which is
    /// what lets a decoder skip it by the length it declared.
    /// </remarks>
    public static void PutBitstreamInfo(PutBitContext pb, string name)
    {
        int namelen = name.Length + 2;

        pb.PutBits(3, TypeFil);
        pb.PutBits(4, (uint)Math.Min(namelen, 15));
        if (namelen >= 15)
            pb.PutBits(8, (uint)(namelen - 14));
        pb.PutBits(4, 0);                               // extension type - filler

        int padbits = -pb.BitsCount & 7;
        pb.AlignPutBits();
        for (int i = 0; i < namelen - 2; i++)
            pb.PutBits(8, name[i]);
        pb.PutBits(12 - padbits, 0);
    }

    /// <summary><c>ff_put_string</c>: the characters, and a terminator if asked for.</summary>
    private static void PutString(PutBitContext pb, string s, bool terminate)
    {
        foreach (char c in s)
            pb.PutBits(8, c);
        if (terminate)
            pb.PutBits(8, 0);
    }

    /// <summary>
    /// <c>put_ics_info</c>: the ics_info element, Table 4.6 - how this channel's spectrum is
    /// divided, written before anything that depends on the division.
    /// </summary>
    public static void PutIcsInfo(PutBitContext pb, AacIndividualChannelStream info)
    {
        pb.PutBits(1, 0);                                   // ics_reserved bit
        pb.PutBits(2, (uint)info.WindowSequence[0]);
        pb.PutBits(1, info.UseKbWindow[0]);
        if (info.WindowSequence[0] != AacWindowSequence.EightShort)
        {
            pb.PutBits(6, info.MaxSfb);
            pb.PutBits(1, 0);                               // no predictor present
        }
        else
        {
            pb.PutBits(4, info.MaxSfb);
            // One bit per window after the first, set where the window starts a NEW group -
            // which is where group_len is zero, so the flag is the negation of it.
            for (int w = 1; w < 8; w++)
                pb.PutBits(1, info.GroupLen[w] != 0 ? 0u : 1u);
        }
    }

    /// <summary>
    /// <c>encode_ms_info</c>: the mid/side flags, 4.6.8.1. Mode 1 is the only one that writes
    /// a mask; 0 means no band is mid/side and 2 means every band is.
    /// </summary>
    public static void EncodeMsInfo(PutBitContext pb, AacChannelElement cpe)
    {
        pb.PutBits(2, (uint)cpe.MsMode);
        if (cpe.MsMode != 1)
            return;

        AacIndividualChannelStream ics = cpe.Ch[0].Ics;
        for (int w = 0; w < ics.NumWindows; w += ics.GroupLen[w])
            for (int i = 0; i < ics.MaxSfb; i++)
                pb.PutBits(1, cpe.MsMask[w * 16 + i]);
    }

    /// <summary>
    /// <c>encode_scale_factors</c>: every coded band's scalefactor, as a Huffman-coded
    /// difference from the last one of its own kind.
    /// </summary>
    /// <remarks>
    /// Three running references, not one: ordinary bands differ from the previous ordinary
    /// band, noise bands from the previous noise band, and intensity bands from the previous
    /// intensity band - which starts at zero rather than at the global gain, because an
    /// intensity position is not a scalefactor. The first noise band is the exception: it
    /// writes a nine-bit preamble instead of a Huffman code, because its reference is the
    /// global gain less an offset and the difference is too large to code.
    /// </remarks>
    public static void EncodeScaleFactors(PutBitContext pb, AacSingleChannelElement sce)
    {
        ReadOnlySpan<byte> scalefactorBits = AacSpectralTables.ScalefactorBits;
        ReadOnlySpan<uint> scalefactorCodes = AacSpectralTables.ScalefactorCodes;

        int offSf = sce.SfIdx[0];
        int offPns = sce.SfIdx[0] - AacEncUtils.NoiseOffset;
        int offIs = 0;
        int noiseFlag = 1;

        for (int w = 0; w < sce.Ics.NumWindows; w += sce.Ics.GroupLen[w])
        {
            for (int i = 0; i < sce.Ics.MaxSfb; i++)
            {
                if (sce.Zeroes[w * 16 + i] != 0)
                    continue;

                int diff;
                if (sce.BandType[w * 16 + i] == (byte)AacBandType.Noise)
                {
                    diff = sce.SfIdx[w * 16 + i] - offPns;
                    offPns = sce.SfIdx[w * 16 + i];
                    if (noiseFlag-- > 0)
                    {
                        pb.PutBits(AacEncUtils.NoisePreBits, (uint)(diff + AacEncUtils.NoisePre));
                        continue;
                    }
                }
                else if (sce.BandType[w * 16 + i] == (byte)AacBandType.Intensity ||
                         sce.BandType[w * 16 + i] == (byte)AacBandType.Intensity2)
                {
                    diff = sce.SfIdx[w * 16 + i] - offIs;
                    offIs = sce.SfIdx[w * 16 + i];
                }
                else
                {
                    diff = sce.SfIdx[w * 16 + i] - offSf;
                    offSf = sce.SfIdx[w * 16 + i];
                }

                diff += AacEncUtils.ScaleDiffZero;
                if (diff < 0 || diff > 120)
                    throw new InvalidOperationException(
                        $"aacenc: a scalefactor difference of {diff - AacEncUtils.ScaleDiffZero} "
                      + "has no code. The quantiser is supposed to have kept every neighbouring "
                      + "pair within sixty of each other.");

                pb.PutBits(scalefactorBits[diff], scalefactorCodes[diff]);
            }
        }
    }

    /// <summary><c>encode_pulses</c>: the pulse data, which the encoder never produces.</summary>
    /// <remarks>
    /// One bit says there are none, and that is the only path <c>aac_encode_frame</c> can
    /// reach today - nothing in the encoder sets <c>num_pulse</c>. The rest is translated
    /// because the syntax element is part of the bitstream whether or not this encoder writes
    /// it, and a decoder-side change that needs it would otherwise find a stub.
    /// </remarks>
    public static void EncodePulses(PutBitContext pb, in AacPulse pulse)
    {
        pb.PutBits(1, pulse.NumPulse != 0 ? 1u : 0u);
        if (pulse.NumPulse == 0)
            return;

        pb.PutBits(2, (uint)(pulse.NumPulse - 1));
        pb.PutBits(6, (uint)pulse.Start);
        for (int i = 0; i < pulse.NumPulse; i++)
        {
            pb.PutBits(5, (uint)pulse.Pos[i]);
            pb.PutBits(4, (uint)pulse.Amp[i]);
        }
    }

    /// <summary>
    /// <c>avoid_clipping</c>: pull the whole spectrum down where a window came close to full
    /// scale, so that the overlap-add in the decoder does not overshoot.
    /// </summary>
    /// <remarks>
    /// The loop walks bands rather than the 1024 coefficients directly, and stops at
    /// <c>max_sfb</c>, so everything above the last coded band is left alone. That is not an
    /// optimisation: those coefficients are about to be thrown away, and scaling them would
    /// change the energies the quantiser has already decided on.
    /// </remarks>
    public static void AvoidClipping(AacSingleChannelElement sce)
    {
        if (!(sce.Ics.ClipAvoidanceFactor < 1.0f))
            return;

        for (int w = 0; w < sce.Ics.NumWindows; w++)
        {
            int start = 0;
            for (int i = 0; i < sce.Ics.MaxSfb; i++)
            {
                Span<float> swbCoeffs = sce.Coeffs.AsSpan(start + w * 128);
                for (int j = 0; j < sce.Ics.SwbSizes[i]; j++)
                    swbCoeffs[j] *= sce.Ics.ClipAvoidanceFactor;
                start += sce.Ics.SwbSizes[i];
            }
        }
    }

    /// <summary>
    /// <c>adjust_frame_information</c>: settle what the element actually says before any of it
    /// is written - how many bands each channel codes, which of them are zero across a whole
    /// window group, and which mid/side mode the pair ends up in.
    /// </summary>
    /// <remarks>
    /// The zero flags are COLLAPSED onto each group's first window: a band is zero for the
    /// group only if it is zero in every window of it, and that answer is written back to
    /// <c>zeroes[w*16 + g]</c>, where every later stage reads it. The other windows' flags are
    /// left as they were and never read again.
    /// </remarks>
    public static void AdjustFrameInformation(AacChannelElement cpe, int chans)
    {
        for (int ch = 0; ch < chans; ch++)
        {
            AacIndividualChannelStream ics = cpe.Ch[ch].Ics;
            int maxSfb = 0;
            cpe.Ch[ch].Pulse.NumPulse = 0;

            for (int w = 0; w < ics.NumWindows; w += ics.GroupLen[w])
            {
                // The highest band this group codes, found by walking DOWN from the last band
                // the window layout has until a non-zero one appears.
                int cmaxSfb = ics.NumSwb;
                while (cmaxSfb > 0 && cpe.Ch[ch].Zeroes[w * 16 + cmaxSfb - 1] != 0)
                    cmaxSfb--;
                maxSfb = Math.Max(maxSfb, cmaxSfb);
            }
            ics.MaxSfb = (byte)maxSfb;

            // Zero bands adjusted for window groups.
            for (int w = 0; w < ics.NumWindows; w += ics.GroupLen[w])
            {
                for (int g = 0; g < ics.MaxSfb; g++)
                {
                    byte allZero = 1;
                    for (int w2 = w; w2 < w + ics.GroupLen[w]; w2++)
                    {
                        if (cpe.Ch[ch].Zeroes[w2 * 16 + g] == 0)
                        {
                            allZero = 0;
                            break;
                        }
                    }
                    cpe.Ch[ch].Zeroes[w * 16 + g] = allZero;
                }
            }
        }

        if (chans <= 1 || cpe.CommonWindow == 0)
            return;

        AacIndividualChannelStream ics0 = cpe.Ch[0].Ics;
        AacIndividualChannelStream ics1 = cpe.Ch[1].Ics;

        // A common window means one ics_info for both channels, so the pair codes as many
        // bands as the hungrier of the two.
        ics0.MaxSfb = Math.Max(ics0.MaxSfb, ics1.MaxSfb);
        ics1.MaxSfb = ics0.MaxSfb;

        int msc = 0;
        for (int w = 0; w < ics0.NumWindows * 16; w += 16)
            for (int i = 0; i < ics0.MaxSfb; i++)
                if (cpe.MsMask[w + i] != 0)
                    msc++;

        // The walk above counts over EVERY window, not over window groups, so the comparison
        // is against max_sfb times num_windows - which is what makes mode 2 mean "all of
        // them" rather than "all of the ones that get written".
        //
        // The second arm of this test can never be the one that decides, and it is kept
        // because FFmpeg has it rather than because it does anything: the count's own bound IS
        // max_sfb, so a max_sfb of zero leaves msc at zero and the first arm has already
        // fired. Removing it changes no output, which the perturbation sweep confirms; the
        // first arm on its own, and a wider bound on the count, are both caught.
        if (msc == 0 || ics0.MaxSfb == 0)
            cpe.MsMode = 0;
        else
            cpe.MsMode = msc < ics0.MaxSfb * ics0.NumWindows ? 1 : 2;
    }

    /// <summary>
    /// <c>apply_intensity_stereo</c>: replace a band of the pair with one scaled sum, and
    /// leave the second channel's copy of it empty.
    /// </summary>
    /// <remarks>
    /// The sign comes out of the second channel's band type: 14 and 15 are the two intensity
    /// books, out of phase and in phase, so <c>-1 + 2 * (band_type - 14)</c> is -1 for the
    /// first and +1 for the second. A mid/side flag on the same band inverts it again, because
    /// the two codings describe the same relationship from opposite ends.
    /// </remarks>
    public static void ApplyIntensityStereo(AacChannelElement cpe)
    {
        AacIndividualChannelStream ics = cpe.Ch[0].Ics;
        if (cpe.CommonWindow == 0)
            return;

        for (int w = 0; w < ics.NumWindows; w += ics.GroupLen[w])
        {
            for (int w2 = 0; w2 < ics.GroupLen[w]; w2++)
            {
                int start = (w + w2) * 128;
                for (int g = 0; g < ics.NumSwb; g++)
                {
                    int p = -1 + 2 * (cpe.Ch[1].BandType[w * 16 + g] - 14);
                    float scale = cpe.Ch[0].IsEner[w * 16 + g];
                    if (cpe.IsMask[w * 16 + g] == 0)
                    {
                        start += ics.SwbSizes[g];
                        continue;
                    }
                    if (cpe.MsMask[w * 16 + g] != 0)
                        p *= -1;

                    for (int i = 0; i < ics.SwbSizes[g]; i++)
                    {
                        float sum = (cpe.Ch[0].Coeffs[start + i]
                                     + p * cpe.Ch[1].Coeffs[start + i]) * scale;
                        cpe.Ch[0].Coeffs[start + i] = sum;
                        cpe.Ch[1].Coeffs[start + i] = 0.0f;
                    }
                    start += ics.SwbSizes[g];
                }
            }
        }
    }

    /// <summary>
    /// <c>apply_mid_side_stereo</c>: turn a band of left and right into mid and side.
    /// </summary>
    /// <remarks>
    /// Three things veto the transform even where the mid/side flag is set, and all three are
    /// FFmpeg's own comment: the flag is reused by noise substitution and by intensity stereo,
    /// so a band that either of those has claimed must be left alone. Hence the test on
    /// is_mask and on both channels' band types being below NOISE_BT.
    ///
    /// The side channel is computed as <c>L - right</c> rather than as <c>(left - right) *
    /// 0.5f</c>. Algebraically the same; numerically not, and it is the mid that was just
    /// rounded, so the two spellings differ in the last place.
    /// </remarks>
    public static void ApplyMidSideStereo(AacChannelElement cpe)
    {
        AacIndividualChannelStream ics = cpe.Ch[0].Ics;
        if (cpe.CommonWindow == 0)
            return;

        for (int w = 0; w < ics.NumWindows; w += ics.GroupLen[w])
        {
            for (int w2 = 0; w2 < ics.GroupLen[w]; w2++)
            {
                int start = (w + w2) * 128;
                for (int g = 0; g < ics.NumSwb; g++)
                {
                    if (cpe.MsMask[w * 16 + g] == 0 || cpe.IsMask[w * 16 + g] != 0
                        || cpe.Ch[0].BandType[w * 16 + g] >= (byte)AacBandType.Noise
                        || cpe.Ch[1].BandType[w * 16 + g] >= (byte)AacBandType.Noise)
                    {
                        start += ics.SwbSizes[g];
                        continue;
                    }

                    for (int i = 0; i < ics.SwbSizes[g]; i++)
                    {
                        float mid = (cpe.Ch[0].Coeffs[start + i]
                                     + cpe.Ch[1].Coeffs[start + i]) * 0.5f;
                        float side = mid - cpe.Ch[1].Coeffs[start + i];
                        cpe.Ch[0].Coeffs[start + i] = mid;
                        cpe.Ch[1].Coeffs[start + i] = side;
                    }
                    start += ics.SwbSizes[g];
                }
            }
        }
    }
}
