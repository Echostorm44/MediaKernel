// Port of FFmpeg's libavcodec/opus/enc_psy.c.
//
// The psy model decides everything the bitstream then records: where the frames break, which
// band gets how many pulses, whether a band is coded as mid/side or dual stereo, and which
// transform size the frame uses. It makes those decisions by CODING a candidate and measuring
// what it cost, which is why it needs the band quantiser, the bit allocator and the range
// coder's checkpoint before any of it can run.

using System;

namespace MediaKernel.Core.Codecs.Opus;

/// <summary>
/// The CELT encoder's psychoacoustic model - <c>enc_psy.c</c>.
/// </summary>
internal static class OpusEncPsy
{
    /// <summary>
    /// The C's stack arrays in <c>pvq_band_cost</c> are <c>float buf[176 * 2]</c> and three of
    /// <c>float[176]</c>.
    /// </summary>
    /// <remarks>
    /// 176 is the widest band at the largest frame size: <c>ff_celt_freq_range[20]</c> is 22 and
    /// the size shift reaches 3, so 22 &lt;&lt; 3. It is a fixed bound in the C and stays one
    /// here rather than becoming a rented buffer, because the whole point of the surrounding
    /// code is that it runs per band per trial.
    /// </remarks>
    private const int MaxBandSize = 176;

    /// <summary>
    /// <c>pvq_band_cost</c>: code one band, measure what it cost, and undo it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the measurement the whole model is built on. It codes the band for real - into
    /// the actual range coder, spending actual bits - then reads the cost off the checkpoint and
    /// rolls the coder back so the trial leaves no trace. The caller runs it many times per band
    /// with different candidate parameters and keeps the cheapest.
    /// </para>
    /// <para>
    /// <b>It returns a weighted product, not a cost.</b> The return value is
    /// <c>lambda * dist * cost</c> - distortion times bits times a tuning weight - which is what
    /// the caller compares between candidates. The cost in bits is handed back separately
    /// through <paramref name="bits"/>, which the caller ACCUMULATES rather than assigns.
    /// </para>
    /// <para>
    /// <b>The error accumulators are float in the C and stay float here.</b> FFmpeg declares
    /// <c>float err_x = 0.0f, err_y = 0.0f</c> and sums float products into them. Accumulating
    /// in double would be more accurate and would not match, and "more accurate" is the shape
    /// this project's bugs take - the distortion feeds a comparison between candidates, so a
    /// difference changes which candidate wins and therefore what ends up in the bitstream.
    /// </para>
    /// </remarks>
    /// <param name="f">The frame, whose coefficients are the band's original values.</param>
    /// <param name="enc">The coder being measured. Restored before returning.</param>
    /// <param name="checkpoint">
    /// Scratch for the rollback, supplied by the caller so the per-band trials do not allocate.
    /// </param>
    /// <param name="band">The band to price.</param>
    /// <param name="bits">Accumulates the cost in bits. Added to, never assigned.</param>
    /// <param name="lambda">The distortion weight.</param>
    /// <param name="pvq">The band quantiser.</param>
    /// <returns><c>lambda * dist * cost</c>, the figure the caller minimises.</returns>
    internal static float PvqBandCost(CeltFrame f, OpusRangeEncoder enc,
                                    OpusRangeEncoder.Checkpoint checkpoint, int band,
                                    ref float bits, float lambda, CeltPvq pvq)
    {
        ArgumentNullException.ThrowIfNull(f);
        ArgumentNullException.ThrowIfNull(enc);
        ArgumentNullException.ThrowIfNull(checkpoint);
        ArgumentNullException.ThrowIfNull(pvq);

        int b = 0;
        uint collapseMask = (1u << f.Blocks) - 1;
        int bandSize = CeltTables.FreqRange[band] << f.Size;

        if (bandSize > MaxBandSize)
        {
            throw new InvalidOperationException(
                $"Band {band} at size {f.Size} is {bandSize} coefficients, past the {MaxBandSize} "
                + "the C's stack arrays are declared for. That bound is the widest band at the "
                + "largest frame size, so exceeding it means the band index or the size is "
                + "wrong, not that the buffer is too small.");
        }

        Span<float> buf = stackalloc float[MaxBandSize * 2];
        Span<float> lowbandScratch = stackalloc float[MaxBandSize];
        Span<float> norm1 = stackalloc float[MaxBandSize];
        Span<float> norm2 = stackalloc float[MaxBandSize];

        Span<float> x = buf[..MaxBandSize];
        Span<float> y = f.Channels == 2 ? buf[MaxBandSize..] : default;

        int offset = CeltTables.FreqBands[band] << f.Size;
        Span<float> xOriginal = f.Block[0].Coeffs.AsSpan(offset, bandSize);
        Span<float> yOriginal = f.Channels == 2
            ? f.Block[1].Coeffs.AsSpan(offset, bandSize)
            : default;

        enc.Save(checkpoint);

        xOriginal.CopyTo(x);
        if (!y.IsEmpty) yOriginal.CopyTo(y);

        f.Remaining2 = ((f.FrameBits << 3) - f.AnticollaspeNeeded) - (int)enc.TellFrac() - 1;

        if (band <= f.CodedBands - 1)
        {
            int currentBalance = f.Remaining / Math.Min(3, f.CodedBands - band);
            b = ClipUintP2(Math.Min(f.Remaining2 + 1, f.Pulses[band] + currentBalance), 14);
        }

        if (f.DualStereo != 0)
        {
            // Each channel gets half the budget and its own normalisation buffer, and the two
            // collapse masks are passed separately rather than merged.
            pvq.QuantBandEncode(ref f, enc, band, x, default, bandSize, b / 2, f.Blocks,
                                default, f.Size, norm1, 0, 1.0f, lowbandScratch,
                                (int)collapseMask);

            pvq.QuantBandEncode(ref f, enc, band, y, default, bandSize, b / 2, f.Blocks,
                                default, f.Size, norm2, 0, 1.0f, lowbandScratch,
                                (int)collapseMask);
        }
        else
        {
            pvq.QuantBandEncode(ref f, enc, band, x, y, bandSize, b, f.Blocks, default,
                                f.Size, norm1, 0, 1.0f, lowbandScratch,
                                (int)(collapseMask | collapseMask));
        }

        // FLOAT, as the C declares them. See the remarks.
        float errorX = 0.0f, errorY = 0.0f;

        for (int i = 0; i < bandSize; i++)
        {
            errorX += (x[i] - xOriginal[i]) * (x[i] - xOriginal[i]);

            if (!y.IsEmpty)
                errorY += (y[i] - yOriginal[i]) * (y[i] - yOriginal[i]);
        }

        float distortion = MathF.Sqrt(errorX) + MathF.Sqrt(errorY);
        float cost = enc.BitsSince(checkpoint) / 8.0f;
        bits += cost;

        enc.Restore(checkpoint);

        return lambda * distortion * cost;
    }


    /// <summary>
    /// <c>bands_dist</c>: price every band and sum the distortion.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The accumulator is an <c>int</c> in the C, and that is not a typo in this port.</b>
    /// FFmpeg declares <c>int i, tdist = 0.0f;</c> - the float literal initialises an integer -
    /// and then does <c>tdist += dist</c> with a float on the right. Every band's distortion is
    /// therefore TRUNCATED as it is added, and the total handed back is a whole number.
    /// </para>
    /// <para>
    /// It would be easy to read that as a bug and accumulate in float. The result is what the
    /// three searches below compare candidates on, so widening it changes which candidate wins
    /// and the encoder makes different decisions - a port that "fixed" this would produce
    /// valid Opus that is not FFmpeg's Opus, and would pass any test that only checked the
    /// output decodes.
    /// </para>
    /// <para>
    /// Note also that the loop covers EVERY band, not the frame's coded range: the C iterates
    /// <c>0</c> to <c>CELT_MAX_BANDS</c> regardless of start and end band, and relies on
    /// <see cref="PvqBandCost"/> pricing an uncoded band at zero.
    /// </para>
    /// </remarks>
    internal static float BandsDist(OpusPsyContext s, CeltFrame f, CeltPvq pvq,
                                   OpusRangeEncoder dump,
                                   OpusRangeEncoder.Checkpoint checkpoint)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(f);
        ArgumentNullException.ThrowIfNull(pvq);
        ArgumentNullException.ThrowIfNull(dump);

        dump.Reset();
        CeltDecoder.BitAllocEncode(f, dump);

        // INT, as the C declares it. See the remarks - this truncation is load-bearing.
        int totalDistortion = 0;

        for (int i = 0; i < OpusEncConstants.MaxBands; i++)
        {
            float bits = 0.0f;
            float distortion = PvqBandCost(f, dump, checkpoint, i, ref bits, s.Lambda, pvq);
            totalDistortion += (int)distortion;
        }

        return totalDistortion;
    }

    /// <summary>
    /// <c>celt_search_for_dual_stereo</c>: price the frame both ways and keep the cheaper.
    /// </summary>
    /// <remarks>
    /// Strictly two measurements and a comparison. The C leaves <c>dual_stereo</c> set to the
    /// answer and counts how often it chose dual, which is a statistic rather than state.
    /// </remarks>
    internal static void SearchForDualStereo(OpusPsyContext s, CeltFrame f, CeltPvq pvq,
                                             OpusRangeEncoder dump,
                                             OpusRangeEncoder.Checkpoint checkpoint)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(f);

        f.DualStereo = 0;

        if (s.Channels < 2) return;

        float asJoint = BandsDist(s, f, pvq, dump, checkpoint);
        f.DualStereo = 1;
        float asDual = BandsDist(s, f, pvq, dump, checkpoint);

        f.DualStereo = asDual < asJoint ? 1 : 0;
        s.DualStereoUsed += asDual < asJoint ? 1 : 0;
    }

    /// <summary>
    /// <c>celt_search_for_intensity</c>: try every intensity stereo start band.
    /// </summary>
    /// <remarks>
    /// <para>
    /// An exhaustive search downward from the frame's end band, keeping the cheapest. It prices
    /// the whole frame once per candidate, so it is the most expensive thing the model does.
    /// </para>
    /// <para>
    /// Two oddities of the C are kept. Its loop bound is declared <c>float end_band = 0</c> -
    /// a float compared against an int counter, carrying FFmpeg's own TODO about making it a
    /// heuristic - and <c>best_band</c> is initialised to the last band although the loop always
    /// overwrites it for any sane end band. Neither changes behaviour; both are left as they
    /// are so the function still reads like its original.
    /// </para>
    /// </remarks>
    internal static void SearchForIntensity(OpusPsyContext s, CeltFrame f, CeltPvq pvq,
                                            OpusRangeEncoder dump,
                                            OpusRangeEncoder.Checkpoint checkpoint)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(f);

        int bestBand = OpusEncConstants.MaxBands - 1;
        float bestDistortion = float.MaxValue;

        // The C's "float end_band = 0", with its TODO about using lambda here.
        const float endBand = 0;

        if (s.Channels < 2) return;

        for (int i = f.EndBand; i >= endBand; i--)
        {
            f.IntensityStereo = i;
            float distortion = BandsDist(s, f, pvq, dump, checkpoint);

            if (bestDistortion > distortion)
            {
                bestDistortion = distortion;
                bestBand = i;
            }
        }

        f.IntensityStereo = bestBand;
        s.AvgIsBand = (s.AvgIsBand + f.IntensityStereo) / 2.0f;
    }

    /// <summary>
    /// <c>celt_search_for_tf</c>: choose the per-band transform resolution.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Unlike the two searches above this costs nothing to evaluate - it scores the analysed
    /// tonality and change amplitude directly rather than coding anything. Both <c>tf_select</c>
    /// options are scored over every band, each band independently picks the resolution whose
    /// score lands closest to one, and the option with the lower total wins.
    /// </para>
    /// <para>
    /// <c>mag</c> is the block length the resolution implies: the table entry is a signed shift
    /// applied to 120 on a transient frame and 960 otherwise, negative shifting down.
    /// </para>
    /// </remarks>
    internal static void SearchForTf(OpusPsyContext s, OpusPsyStep?[] start, int startOffset,
                                     CeltFrame f)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(start);
        ArgumentNullException.ThrowIfNull(f);

        var config = new int[2, OpusEncConstants.MaxBands];
        Span<float> score = stackalloc float[2] { 0.0f, 0.0f };
        Span<int> mag = stackalloc int[2];

        for (int cway = 0; cway < 2; cway++)
        {
            int base_ = f.Transient != 0 ? 120 : 960;

            for (int i = 0; i < 2; i++)
            {
                // The C's ff_celt_tf_select is [4][2][2][2]; ours is flattened, indexed
                // exactly as the decoder's tf_select lookup does.
                int c = CeltTables.TfSelect[(f.Size * 8) + (f.Transient * 4) + (cway * 2) + i];
                mag[i] = c < 0 ? base_ >> Math.Abs(c) : base_ << Math.Abs(c);
            }

            for (int i = 0; i < OpusEncConstants.MaxBands; i++)
            {
                float iscore0 = 0.0f;
                float iscore1 = 0.0f;

                for (int j = 0; j < (1 << f.Size); j++)
                {
                    OpusPsyStep step = start[startOffset + j]
                        ?? throw new InvalidOperationException(
                            $"Step {startOffset + j} has not been analysed, so scoring the "
                            + "transform resolution from it would read zeroes and pick a "
                            + "resolution for silence.");

                    for (int k = 0; k < s.Channels; k++)
                    {
                        iscore0 += step.Tone[k][i] * step.ChangeAmp[k][i] / mag[0];
                        iscore1 += step.Tone[k][i] * step.ChangeAmp[k][i] / mag[1];
                    }
                }

                config[cway, i] =
                    MathF.Abs(iscore0 - 1.0f) < MathF.Abs(iscore1 - 1.0f) ? 1 : 0;
                score[cway] += config[cway, i] != 0 ? iscore1 : iscore0;
            }
        }

        f.TfSelect = score[0] < score[1] ? 1 : 0;

        for (int i = 0; i < OpusEncConstants.MaxBands; i++)
            f.TfChange[i] = config[f.TfSelect, i];
    }

    /// <summary>
    /// <c>celt_gauge_psy_weight</c>: turn the analysis into per-band boosts and a frame budget.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is where the psy model stops measuring and starts deciding: it produces the
    /// per-band allocation boosts, the spread, and the frame's bit budget, which is what every
    /// cost measurement afterwards is weighed against.
    /// </para>
    /// <para>
    /// <b><c>weight</c> is ASSIGNED inside the frame loop, not accumulated.</b> The C writes
    /// <c>weight = start[f]-&gt;stereo[i];</c> at the top of each iteration, so everything
    /// added to it during earlier iterations is discarded and the band's score reflects only
    /// the LAST analysed frame, plus that frame's per-channel contributions.
    /// <c>tonal_contrib</c> beside it is accumulated across every iteration. Whether the
    /// asymmetry is deliberate is not this port's business; it is what FFmpeg computes, and
    /// changing it would change every allocation boost.
    /// </para>
    /// <para>
    /// <b>The rate divisor is integer division.</b> <c>s-&gt;avctx-&gt;sample_rate/frame_size</c>
    /// is int over int in the C, so the quotient is truncated before the float division that
    /// uses it - exact for the usual rates, not in general.
    /// </para>
    /// </remarks>
    internal static void GaugePsyWeight(OpusPsyContext s, OpusPsyStep?[] start, int startOffset,
                                        CeltFrame fOut)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(start);
        ArgumentNullException.ThrowIfNull(fOut);

        int frameSize = OpusBlockSize(s.Packet.FrameSize);
        float frameBits = 0;

        // Used for the global ROTATE flag.
        float tonal = 0.0f;

        Span<float> bandScore = stackalloc float[OpusEncConstants.MaxBands];
        bandScore.Clear();
        float maxScore = 1.0f;

        // Pass one - one loop around each band, computing unquantised stuff.
        for (int i = 0; i < OpusEncConstants.MaxBands; i++)
        {
            float weight = 0.0f;
            float tonalContribution = 0.0f;

            for (int fi = 0; fi < (1 << s.Packet.FrameSize); fi++)
            {
                OpusPsyStep step = start[startOffset + fi]
                    ?? throw new InvalidOperationException(
                        $"Step {startOffset + fi} has not been analysed, so the band weights "
                        + "would be computed from zeroes and every allocation boost would "
                        + "come out at zero.");

                // ASSIGNED, not accumulated. See the remarks.
                weight = step.Stereo[i];

                for (int ch = 0; ch < s.Channels; ch++)
                {
                    weight += step.ChangeAmp[ch][i] + step.Tone[ch][i] + step.Energy[ch][i];
                    tonalContribution += step.Tone[ch][i];
                }
            }

            tonal += tonalContribution;
            bandScore[i] = weight;
        }

        tonal /= OpusEncConstants.MaxBands;

        for (int i = 0; i < OpusEncConstants.MaxBands; i++)
        {
            if (bandScore[i] > maxScore) maxScore = bandScore[i];
        }

        for (int i = 0; i < OpusEncConstants.MaxBands; i++)
        {
            fOut.AllocBoost[i] = (int)(bandScore[i] / maxScore * 3.0f);
            frameBits += bandScore[i] * 8.0f;
        }

        tonal /= 1333136.0f;
        fOut.Spread = (CeltSpread)ClipUintP2((int)MathF.Round(tonal,
                                                              MidpointRounding.ToEven), 2);

        float rate = s.BitRate + (frameBits * frameSize * 16);
        rate *= s.Lambda;

        // INTEGER DIVISION in the C, truncated before this float division uses it.
        rate /= s.SampleRate / frameSize;

        fOut.FrameBits = (int)MathF.Round(rate, MidpointRounding.ToEven);
        fOut.FrameBits = Math.Min(fOut.FrameBits, MaxPacketBytes * 8);
        fOut.FrameBits = (fOut.FrameBits + 7) & ~7;
    }


    /// <summary>
    /// <c>ff_opus_psy_init</c>'s deterministic half: the filters, windows and transforms.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The C's allocation, option plumbing and failure unwinding are not here - this sets up
    /// the state the analysis reads, which is what can be compared. The rest arrives with
    /// <c>enc.c</c>.
    /// </para>
    /// <para>
    /// <b>The window is not the usual MDCT sine window.</b> FFmpeg asks
    /// <c>generate_window_func</c> for <c>WFUNC_SINE</c>, which is
    /// <c>sin(M_PI * n / (N - 1))</c> - divided by <c>N - 1</c>, with <c>n</c> from zero, so it
    /// starts at exactly zero and ends one sample short of the far end. A transform window
    /// would be <c>sin(pi * (n + 0.5) / N)</c> and is a different sequence entirely.
    /// </para>
    /// <para>
    /// <b>And it is computed in double.</b> <c>M_PI</c> is a double literal and the function
    /// calls <c>sin</c>, not <c>sinf</c>, so each sample is evaluated at double precision and
    /// narrowed once on assignment to the float table. That is the sixth place in this encoder
    /// where FFmpeg computes wider than the surrounding code reads.
    /// </para>
    /// </remarks>
    internal static void PsyInit(OpusPsyContext s)
    {
        ArgumentNullException.ThrowIfNull(s);

        s.Lambda = 1.0f;
        s.MaxSteps = (int)MathF.Ceiling(s.Options.MaxDelayMs / 2.5f);
        s.BsizeAnalysis = (int)CeltBlockSize.Block960;
        s.AvgIsBand = OpusEncConstants.MaxBands - 1;
        s.InflectionPointsCount = 0;
        s.InflectionPoints = new int[Math.Max(s.MaxSteps, 1)];

        for (int ch = 0; ch < s.Channels; ch++)
        {
            for (int i = 0; i < OpusEncConstants.MaxBands; i++)
            {
                // THE RETURN VALUE IS DISCARDED, as ff_opus_psy_init discards it. It
                // reports instability, not failure, and the coefficients are written either
                // way - and with these fixed arguments the high-pass IS flagged unstable:
                // n = 1, f0 = 19, fs = 100 gives a corner frequency of about 0.241, under the
                // 3/8 the high-pass branch tests against. FFmpeg runs it regardless, so this
                // does too. Treating the flag as an error here rejected the only
                // configuration the encoder ever uses.
                _ = s.BesselHigh[ch][i].Init(1.0f, 19.0f, 100.0f, highpass: true);
                _ = s.BesselLow[ch][i].Init(1.0f, 20.0f, 100.0f, highpass: false);
            }
        }

        for (int i = 0; i < s.MaxSteps && i < s.Steps.Length; i++)
            s.Steps[i] = new OpusPsyStep();

        for (int i = 0; i < OpusEncConstants.BlockSizeCount; i++)
        {
            int len = OpusBlockSize(i);
            float scale = 68 << (OpusEncConstants.BlockSizeCount - 1 - i);

            var window = new float[2 * len];
            int n = 2 * len;

            for (int k = 0; k < n; k++)
            {
                // DOUBLE throughout, narrowed once here. See the remarks.
                window[k] = (float)Math.Sin(Math.PI * k / (n - 1));
            }

            s.Window[i] = window;

            // 15 << (i + 3) is 120, 240, 480, 960 - every one 15 times a power of two, which
            // is the prime-factor path av_tx resolves these to and which this transform
            // already implements for AAC's 960 and 120.
            s.Mdct[i] = Dsp.Tx.TxMdct.Create(15 << (i + 3), inverse: false, full: false,
                                             scale: scale);
        }
    }

    /// <summary>
    /// <c>step_collect_psy_metrics</c>: analyse one frame on its own.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Windows the overlapping input, transforms it, and measures five things per band:
    /// energy, tonality, stereo incompatibility, whether the frame is silent, and how much the
    /// band's excitation has risen since the last frame. Everything the searches and the
    /// allocator later decide rests on these numbers.
    /// </para>
    /// <para>
    /// <b>The two gather loops do not tile the scratch buffer, and that is copied.</b> The
    /// first writes at <c>i * 120</c> for <c>i</c> from ONE, so it never touches offset zero;
    /// the second writes at <c>i * 120 + lap_size</c>, adding a count of blocks to a sample
    /// offset. The two interleave and the first few samples are never written. Whether FFmpeg
    /// means this is not this port's business - reproducing it is.
    /// </para>
    /// <para>
    /// <b><c>energy</c> and <c>tone</c> accumulate; <c>stereo</c> is assigned.</b> The first two
    /// use <c>+=</c> onto whatever the step already held, the third uses <c>=</c>, and
    /// <c>stereo</c> is only computed at all when there are two channels - so a mono step keeps
    /// whatever was there.
    /// </para>
    /// <para>
    /// <b>The silence flag is built inverted.</b> <c>silence |= !!st-&gt;energy[ch][i]</c> sets
    /// it when any band has energy, and <c>st-&gt;silence = !silence</c> flips it at the end,
    /// so the frame is silent exactly when every band is empty. It reads the energy AFTER the
    /// accumulation, not the band's own contribution.
    /// </para>
    /// </remarks>
    internal static void StepCollectPsyMetrics(OpusPsyContext s, int index)
    {
        ArgumentNullException.ThrowIfNull(s);

        int silence = 0;
        OpusPsyStep st = s.Steps[index]
            ?? throw new InvalidOperationException(
                $"Step {index} has not been created, so there is nowhere to put the analysis. "
                + "PsyInit allocates these; reaching here means the index is past max_steps.");

        st.Index = index;

        for (int ch = 0; ch < s.Channels; ch++)
        {
            int lapSize = 1 << s.BsizeAnalysis;

            // FIRST GATHER: from i = ONE, so offset zero is never written. See the remarks.
            for (int i = 1; i <= Math.Min(lapSize, index); i++)
            {
                int offset = i * 120;
                OpusInputFrame cur = s.PeekInput(index - i)
                    ?? throw new InvalidOperationException(
                        $"Input frame {index - i} is not queued, so the overlap would be read "
                        + "as silence and the step would describe silence rather than fail.");

                // nb_samples, not the buffer's length: the last frame of a stream is short.
                cur.Data[ch].AsSpan(0, cur.SampleCount).CopyTo(s.Scratch.AsSpan(offset));
            }

            // SECOND GATHER: the offset adds lapSize, a block count, to a sample position.
            for (int i = 0; i < lapSize; i++)
            {
                int offset = (i * 120) + lapSize;
                OpusInputFrame cur = s.PeekInput(index + i)
                    ?? throw new InvalidOperationException(
                        $"Input frame {index + i} is not queued, so the window would run off "
                        + "the end of the buffered input.");

                cur.Data[ch].AsSpan(0, cur.SampleCount).CopyTo(s.Scratch.AsSpan(offset));
            }

            float[] window = s.Window[s.BsizeAnalysis]
                ?? throw new InvalidOperationException(
                    "The analysis window has not been built; PsyInit creates it.");

            int windowed = OpusBlockSize(s.BsizeAnalysis) << 1;

            for (int k = 0; k < windowed; k++)
                s.Scratch[k] *= window[k];

            Dsp.Tx.TxMdct mdct = s.Mdct[s.BsizeAnalysis]
                ?? throw new InvalidOperationException(
                    "The analysis transform has not been built; PsyInit creates it.");

            // Transform(DST, SRC) - destination first, as av_tx_fn takes it. 1920 windowed
            // samples in, 960 coefficients out. The transform's own length guard caught this
            // the first time round, which is the guard earning its place.
            mdct.Transform(st.Coeffs[ch], s.Scratch.AsSpan(0, windowed));

            // The C stores a pointer per band into the coefficients; here the offset is stored
            // and the band is sliced where it is read.
            for (int i = 0; i < OpusEncConstants.MaxBands; i++)
                st.BandOffset[ch][i] = CeltTables.FreqBands[i] << s.BsizeAnalysis;
        }

        for (int ch = 0; ch < s.Channels; ch++)
        {
            for (int i = 0; i < OpusEncConstants.MaxBands; i++)
            {
                float energy = 0.0f, distributionDeviation = 0.0f;
                int range = CeltTables.FreqRange[i] << s.BsizeAnalysis;
                Span<float> coeffs = st.Coeffs[ch].AsSpan(st.BandOffset[ch][i], range);

                for (int j = 0; j < range; j++)
                    energy += coeffs[j] * coeffs[j];

                // ACCUMULATES onto what the step held. See the remarks.
                st.Energy[ch][i] += MathF.Sqrt(energy);
                silence |= st.Energy[ch][i] != 0.0f ? 1 : 0;

                float averageCoeffSquared = energy / range;

                for (int j = 0; j < range; j++)
                {
                    float coeffSquared = coeffs[j] * coeffs[j];
                    distributionDeviation += (averageCoeffSquared - coeffSquared)
                                             * (averageCoeffSquared - coeffSquared);
                }

                st.Tone[ch][i] += MathF.Sqrt(distributionDeviation);
            }
        }

        // INVERTED, then flipped. See the remarks.
        st.Silence = silence == 0;

        if (s.Channels > 1)
        {
            for (int i = 0; i < OpusEncConstants.MaxBands; i++)
            {
                float incompatibility = 0.0f;
                int range = CeltTables.FreqRange[i] << s.BsizeAnalysis;
                Span<float> left = st.Coeffs[0].AsSpan(st.BandOffset[0][i], range);
                Span<float> right = st.Coeffs[1].AsSpan(st.BandOffset[1][i], range);

                for (int j = 0; j < range; j++)
                    incompatibility += (left[j] - right[j]) * (left[j] - right[j]);

                // ASSIGNED, unlike energy and tone above.
                st.Stereo[i] = MathF.Sqrt(incompatibility);
            }
        }

        for (int ch = 0; ch < s.Channels; ch++)
        {
            for (int i = 0; i < OpusEncConstants.MaxBands; i++)
            {
                ref OpusBandExcitation ex = ref s.Excitation[ch][i];

                float bandPassEnergy = s.BesselLow[ch][i].Filter(st.Energy[ch][i]);
                bandPassEnergy = s.BesselHigh[ch][i].Filter(bandPassEnergy);
                bandPassEnergy *= bandPassEnergy;

                if (bandPassEnergy > ex.Excitation)
                {
                    st.ChangeAmp[ch][i] = bandPassEnergy - ex.Excitation;
                    st.TotalChange += st.ChangeAmp[ch][i];
                    ex.Excitation = ex.ExcitationInit = bandPassEnergy;
                    ex.ExcitationDist = 0.0f;
                }

                if (ex.Excitation > 0.0f)
                {
                    // THE UPPER BOUND IS COMPUTED IN DOUBLE. 1.09 is a double literal, so
                    // "excitation_init / 1.09" is a double division narrowed at the clamp,
                    // while "excitation_init / 20" beside it is float over int and stays
                    // float. Writing 1.09f instead moves the result by an ulp, and this
                    // value decays the excitation that every change amplitude is measured
                    // against.
                    float decay = Math.Clamp(1 / MathF.Exp(ex.ExcitationDist),
                                             ex.ExcitationInit / 20,
                                             (float)(ex.ExcitationInit / 1.09));

                    ex.Excitation -= decay;
                    ex.Excitation = MathF.Max(ex.Excitation, 0.0f);
                    ex.ExcitationDist += 1.0f;
                }
            }
        }
    }


    /// <summary>
    /// <c>search_for_change_points</c>: split the buffered steps where the energy moves most.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A recursive bisection. It walks forward accumulating each step's total change until it
    /// passes half the budget, records that step as an inflection point, and recurses into both
    /// halves with half the budget each. The points it leaves behind are what the frame
    /// initialiser later reads to decide whether a frame is transient.
    /// </para>
    /// <para>
    /// <b>The loop counter outlives the loop, and the test after it depends on that.</b> The C
    /// declares <c>i</c> at the top of the function, so after the loop it holds either the step
    /// that crossed the budget or <c>offset_e</c> - and <c>if (i == offset_e) return;</c> is how
    /// "nothing crossed" is detected. Declaring it inside the loop, as C# would normally, loses
    /// that.
    /// </para>
    /// <para>
    /// <c>level</c> is passed down and incremented and never read. It is kept because the C
    /// keeps it.
    /// </para>
    /// </remarks>
    internal static void SearchForChangePoints(OpusPsyContext s, float targetChange,
                                               int offsetStart, int offsetEnd, int resolution,
                                               int level)
    {
        ArgumentNullException.ThrowIfNull(s);

        float cumulativeChange = 0.0f;

        if (offsetEnd - offsetStart <= resolution) return;

        // DECLARED OUTSIDE, because the test below reads it after the loop. See the remarks.
        int i;

        for (i = offsetStart; i < offsetEnd; i++)
        {
            OpusPsyStep step = s.Steps[i]
                ?? throw new InvalidOperationException(
                    $"Step {i} has not been analysed, so its change would read as zero and the "
                    + "search would place its inflection points as though the audio were "
                    + "steady.");

            cumulativeChange += step.TotalChange;
            if (cumulativeChange > targetChange) break;
        }

        if (i == offsetEnd) return;

        SearchForChangePoints(s, targetChange / 2.0f, offsetStart, i + 0, resolution,
                              level + 1);
        s.InflectionPoints[s.InflectionPointsCount++] = i;
        SearchForChangePoints(s, targetChange / 2.0f, i + 1, offsetEnd, resolution, level + 1);
    }

    /// <summary>
    /// <c>flush_silent_frames</c>: emit leading silence as cheaply as the format allows.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The decrement is part of the test.</b> <c>if (--silent_frames &lt; 0) return 0;</c>
    /// reduces the count before comparing, so a run of one silent step becomes zero and no
    /// block size fits it - the function returns false and the caller sends an ordinary frame.
    /// Writing the comparison without the decrement makes it claim a packet it has no steps
    /// for.
    /// </para>
    /// <para>
    /// The loop stops ABOVE the smallest block size - <c>fsize &gt; CELT_BLOCK_120</c>, not
    /// <c>&gt;=</c> - so the 120-sample size is never chosen for silence.
    /// </para>
    /// </remarks>
    internal static bool FlushSilentFrames(OpusPsyContext s)
    {
        ArgumentNullException.ThrowIfNull(s);

        int silentFrames;

        for (silentFrames = 0; silentFrames < s.BufferedSteps; silentFrames++)
        {
            OpusPsyStep step = s.Steps[silentFrames]
                ?? throw new InvalidOperationException(
                    $"Step {silentFrames} has not been analysed, so its silence flag is "
                    + "whatever the step was last left holding.");

            if (!step.Silence) break;
        }

        // PRE-DECREMENT, then test. See the remarks.
        if (--silentFrames < 0) return false;

        for (int fsize = (int)CeltBlockSize.Block960;
             fsize > (int)CeltBlockSize.Block120;
             fsize--)
        {
            if ((1 << fsize) > silentFrames) continue;

            s.Packet.Frames = Math.Min(silentFrames / (1 << fsize), 48 >> fsize);
            s.Packet.FrameSize = fsize;
            return true;
        }

        return false;
    }

    /// <summary>
    /// <c>psy_output_groups</c>: decide the frame size and how many frames this packet carries.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The mode and bandwidth are fixed - the C says "these don't change for now" - so the
    /// decision is the block size, bounded by the configured delay, with silence taking a
    /// shortcut.
    /// </para>
    /// <para>
    /// <b>The delay converts through an integer.</b> <c>max_delay_ms</c> is a float and the
    /// product is a float, but it lands in an <c>int</c>, so the sample count is truncated
    /// before the block-size macro takes its logarithm of it.
    /// </para>
    /// </remarks>
    internal static void PsyOutputGroups(OpusPsyContext s)
    {
        ArgumentNullException.ThrowIfNull(s);

        // TRUNCATED on the way into the int, as the C truncates it.
        int maxDelaySamples = (int)(s.Options.MaxDelayMs * s.SampleRate / 1000);
        int maxBsize = Math.Min(SamplesToBlockSize(maxDelaySamples),
                                (int)CeltBlockSize.Block960);

        // These don't change for now.
        s.Packet.Mode = OpusMode.CeltOnly;
        s.Packet.Bandwidth = OpusBandwidth.Fullband;

        OpusPsyStep first = s.Steps[0]
            ?? throw new InvalidOperationException(
                "Step 0 has not been analysed, so the silence shortcut would be taken or "
                + "skipped on a stale flag.");

        // Flush silent frames as soon as possible.
        if (first.Silence && FlushSilentFrames(s)) return;

        s.Packet.FrameSize = Math.Min(maxBsize, (int)CeltBlockSize.Block960);
        s.Packet.Frames = 1;
    }

    /// <summary>
    /// <c>ff_opus_psy_process</c>: buffer a step, and when there are enough, group them.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Returns true while it wants more input. The analysis runs one window behind the newest
    /// buffered step, because <see cref="StepCollectPsyMetrics"/> reads forward as well as back
    /// - which is why the index it is given is <c>buffered_steps - awin + 1</c> rather than the
    /// step just added.
    /// </para>
    /// <para>
    /// The budget handed to the change-point search is HALF the total energy change, and the
    /// resolution is one, so it bisects down to single steps.
    /// </para>
    /// </remarks>
    internal static bool PsyProcess(OpusPsyContext s, ref OpusEncPacketInfo p)
    {
        ArgumentNullException.ThrowIfNull(s);

        float totalEnergyChange = 0.0f;

        if (s.BufferedSteps < s.MaxSteps && s.Eof == 0)
        {
            int awin = 1 << s.BsizeAnalysis;

            if (++s.StepsToProcess >= awin)
            {
                StepCollectPsyMetrics(s, s.BufferedSteps - awin + 1);
                s.StepsToProcess = 0;
            }

            if (++s.BufferedSteps < s.MaxSteps) return true;
        }

        for (int i = 0; i < s.BufferedSteps; i++)
        {
            OpusPsyStep step = s.Steps[i]
                ?? throw new InvalidOperationException($"Step {i} has not been analysed.");

            totalEnergyChange += step.TotalChange;
        }

        SearchForChangePoints(s, totalEnergyChange / 2.0f, 0, s.BufferedSteps, 1, 0);
        PsyOutputGroups(s);

        p.Frames = s.Packet.Frames;
        p.FrameSize = s.Packet.FrameSize;
        p.Mode = s.Packet.Mode;
        p.Bandwidth = s.Packet.Bandwidth;

        return false;
    }

    /// <summary>
    /// <c>ff_opus_psy_celt_frame_init</c>: set up one CELT frame from the analysis.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A silent frame stops early with a budget of zero, which the C explains: the silence flag
    /// would otherwise cost sixteen bits to code.
    /// </para>
    /// <para>
    /// <b>The second loop mixes an absolute index with a relative count, and that is copied.</b>
    /// <c>i</c> starts at <c>start_offset</c> - an index into the inflection points - while the
    /// bound is <c>FFMIN(radius, inflection_points_count - start_offset)</c>, a count. The two
    /// are only comparable when <c>start_offset</c> is zero. Whether FFmpeg means this is not
    /// this port's business; reproducing it is, because the result decides whether the frame is
    /// flagged transient and therefore how many blocks it is split into.
    /// </para>
    /// </remarks>
    internal static void PsyCeltFrameInit(OpusPsyContext s, CeltFrame f, int index)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(f);

        int neighbouringPoints = 0, startOffset = 0;
        int radius = 1 << s.Packet.FrameSize;
        int stepOffset = radius * index;
        bool silence = true;

        f.StartBand = s.Packet.Mode == OpusMode.Hybrid ? 17 : 0;
        f.EndBand = CeltTables.BandEnd[(int)s.Packet.Bandwidth];
        f.Channels = s.Channels;
        f.Size = s.Packet.FrameSize;

        for (int i = 0; i < (1 << f.Size); i++)
        {
            OpusPsyStep step = s.Steps[(index * (1 << f.Size)) + i]
                ?? throw new InvalidOperationException(
                    $"Step {(index * (1 << f.Size)) + i} has not been analysed, so the frame "
                    + "would take its silence flag from whatever that slot last held.");

            silence &= step.Silence;
        }

        f.Silence = silence ? 1 : 0;

        if (f.Silence != 0)
        {
            // Otherwise the silence flag eats up 16(!) bits.
            f.FrameBits = 0;
            return;
        }

        for (int i = 0; i < s.InflectionPointsCount; i++)
        {
            if (s.InflectionPoints[i] < stepOffset) continue;
            startOffset = i;
            break;
        }

        // ABSOLUTE INDEX AGAINST A RELATIVE COUNT. See the remarks.
        for (int i = startOffset;
             i < Math.Min(radius, s.InflectionPointsCount - startOffset);
             i++)
        {
            if (s.InflectionPoints[i] < stepOffset + radius) neighbouringPoints++;
        }

        // Transient flagging.
        f.Transient = neighbouringPoints > 0 ? 1 : 0;
        f.Blocks = f.Transient != 0
            ? OpusBlockSize(s.Packet.FrameSize) / CeltOverlap
            : 1;

        // Some sane defaults.
        f.Pfilter = 0;
        f.PfGain = 0.5f;
        f.PfOctave = 2;
        f.PfPeriod = 1;
        f.PfTapset = 2;

        // More sane defaults.
        f.TfSelect = 0;
        f.Anticollapse = 1;
        f.AllocTrim = 5;
        f.SkipBandFloor = f.EndBand;
        f.IntensityStereo = f.EndBand;
        f.DualStereo = 0;
        f.Spread = CeltSpread.Normal;
        Array.Clear(f.TfChange);
        Array.Clear(f.AllocBoost);
    }

    /// <summary>
    /// <c>ff_opus_psy_celt_frame_process</c>: run the four decisions over one frame.
    /// </summary>
    /// <remarks>
    /// Returns true when the transient flag CHANGED, which tells the caller to encode the frame
    /// again: the block count follows from it, so a frame already encoded under the old flag is
    /// wrong. A silent frame skips the lot.
    /// </remarks>
    internal static bool PsyCeltFrameProcess(OpusPsyContext s, CeltFrame f, int index,
                                             CeltPvq pvq, OpusRangeEncoder dump,
                                             OpusRangeEncoder.Checkpoint checkpoint)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(f);

        int startTransientFlag = f.Transient;
        int startOffset = index * (1 << s.Packet.FrameSize);

        if (f.Silence != 0) return false;

        GaugePsyWeight(s, s.Steps, startOffset, f);
        SearchForIntensity(s, f, pvq, dump, checkpoint);
        SearchForDualStereo(s, f, pvq, dump, checkpoint);
        SearchForTf(s, s.Steps, startOffset, f);

        if (f.Transient == startTransientFlag) return false;

        f.Blocks = f.Transient != 0
            ? OpusBlockSize(s.Packet.FrameSize) / CeltOverlap
            : 1;

        return true;
    }

    /// <summary>
    /// <c>ff_opus_psy_postencode_update</c>: consume the steps this packet used.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Zeroes the steps that were encoded, ROTATES the step array so the unused ones move to the
    /// front, renumbers their indices, and updates the rate feedback.
    /// </para>
    /// <para>
    /// <b>The rotation moves the slots, not the contents.</b> The C copies the pointers out and
    /// writes them back shifted, so the objects themselves are reused - which is what makes the
    /// zeroing above necessary and what the accumulating metrics in
    /// <see cref="StepCollectPsyMetrics"/> depend on. The shift is by <c>steps_out</c> and wraps
    /// through <c>max_steps</c>.
    /// </para>
    /// <para>
    /// <b>The ideal frame size is an integer division.</b> <c>bit_rate</c> is 64-bit and
    /// <c>sample_rate / frame_size</c> is an int division, so the whole expression is integer
    /// arithmetic and truncates BEFORE it becomes the float the rate feedback multiplies by.
    /// </para>
    /// </remarks>
    internal static void PsyPostencodeUpdate(OpusPsyContext s, CeltFrame[] frames)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(frames);

        int frameSize = OpusBlockSize(s.Packet.FrameSize);
        int stepsOut = s.Packet.Frames * (frameSize / 120);

        for (int i = 0; i < stepsOut; i++)
            s.Steps[i]?.Reset();

        var tmp = new OpusPsyStep?[s.Steps.Length];

        for (int i = 0; i < s.MaxSteps; i++)
            tmp[i] = s.Steps[i];

        for (int i = 0; i < s.MaxSteps; i++)
        {
            int newIndex = i - stepsOut;
            s.Steps[newIndex < 0 ? s.MaxSteps + newIndex : newIndex] = tmp[i];
        }

        for (int i = stepsOut; i < s.BufferedSteps; i++)
        {
            OpusPsyStep step = s.Steps[i]
                ?? throw new InvalidOperationException(
                    $"Step {i} is missing after the rotation, which means the rotation lost a "
                    + "slot rather than moved it.");

            step.Index -= stepsOut;
        }

        // INTEGER DIVISION THROUGHOUT, truncated before it becomes a float. See the remarks.
        float idealFrameBits = s.BitRate / (s.SampleRate / frameSize);

        for (int i = 0; i < s.Packet.Frames; i++)
        {
            s.AvgIsBand += frames[i].IntensityStereo;
            s.Lambda *= idealFrameBits / frames[i].FrameBits;
        }

        s.AvgIsBand /= s.Packet.Frames + 1;

        s.StepsToProcess = 0;
        s.BufferedSteps -= stepsOut;
        s.TotalPacketsOut += s.Packet.Frames;
        s.InflectionPointsCount = 0;
    }

    /// <summary><c>ff_opus_psy_signal_eof</c>.</summary>
    internal static void PsySignalEof(OpusPsyContext s)
    {
        ArgumentNullException.ThrowIfNull(s);
        s.Eof = 1;
    }

    /// <summary><c>OPUS_SAMPLES_TO_BLOCK_SIZE</c>: <c>ff_log2(x / 30) - 2</c>.</summary>
    private static int SamplesToBlockSize(int samples) =>
        Log2(samples / (2 * 15)) - 2;

    /// <summary><c>ff_log2</c>: the index of the highest set bit, and zero for zero.</summary>
    private static int Log2(int v) => v <= 0 ? 0 : 31 - System.Numerics.BitOperations.LeadingZeroCount((uint)v);

    /// <summary><c>CELT_OVERLAP</c>.</summary>
    private const int CeltOverlap = 120;

    /// <summary><c>OPUS_BLOCK_SIZE</c>: 120 &lt;&lt; the block-size index.</summary>
    private static int OpusBlockSize(int index) => 120 << index;

    /// <summary><c>OPUS_MAX_FRAME_SIZE</c>, in bytes.</summary>
    private const int MaxPacketBytes = 1275;

    /// <summary><c>av_clip_uintp2</c>.</summary>
    private static int ClipUintP2(int v, int p) => Math.Clamp(v, 0, (1 << p) - 1);
}
