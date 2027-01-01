namespace MediaKernel.Core.AudioResampling.Swr;

/// <summary>
/// The buffering half of swresample's resampling path: <c>resample()</c> from
/// <c>swresample.c:496</c>, with <c>invert_initial_buffer</c> and <c>multiple_resample</c> from
/// <c>resample.c</c>.
/// </summary>
/// <remarks>
/// <para>
/// Separate from <see cref="SwrResample"/> for the same reason the C separates them: the filter
/// and the loop that feeds it are different concerns, and the feeding is where the state lives —
/// a growable input buffer, an index into it, a count, and two flags. Planar per channel, as the
/// C is, rather than interleaved; callers that have interleaved samples deinterleave at the
/// boundary.
/// </para>
/// <para>
/// <b>Why the buffering is part of the port rather than something simpler.</b> The filter needs
/// <c>filter_length</c> samples of context around each output, so the first and last outputs of a
/// stream have no input to read. The C does not pad with zeros: it reflects the opening samples
/// backwards (<c>invert_initial_buffer</c>), so the lead-in is the signal continued rather than
/// silence. That choice is audible at a hard start and it is measurable — it is why FFmpeg's own
/// true-peak reading on an abruptly-starting tone came out 0.6 dB above the signal's real peak
/// while a zero pad did not. A port that pads with zeros is a different resampler at both ends of
/// every stream.
/// </para>
/// <para>
/// <c>padless</c> is 0 here. In the C it is 7 on x86 with the SIMD engine, to leave room for a
/// vector overread; the scalar path uses 0, and the scalar path is what the gate compares against
/// (<c>-cpuflags 0</c>). The condition <c>(flushed || in_count > padless)</c> therefore reads as
/// <c>in_count &gt; 0</c>, and the second <c>continue</c> that exists only to retry once padless
/// is cleared is not reachable. Both are marked below rather than silently dropped.
/// </para>
/// </remarks>
public sealed class SwrResampler
{
    private readonly SwrResampleContext context;
    private readonly int channels;

    /// <summary>
    /// The rates the context was built for. <c>get_out_samples</c> rescales by them, and the
    /// context itself does not carry them - it holds the increments they were reduced to.
    /// </summary>
    private readonly int inRate;
    private readonly int outRate;

    /// <summary>The C's <c>s->in_buffer</c>, one array per channel.</summary>
    private float[][] inBuffer;

    private int inBufferIndex;
    private int inBufferCount;
    private bool resampleInConstraint;
    private bool flushed;

    /// <summary>In the C this is 7 on x86 with the SIMD engine and 0 otherwise.</summary>
    private const int Padless = 0;

    /// <param name="filterSize">
    /// <c>filter_size</c>, 32 by default. A size of ONE, with a phase shift of zero, is what
    /// selects the nearest-sample path: there is then no filter to convolve, and
    /// <c>resample_one</c> picks an input sample per output. ffmpeg exposes both through
    /// <c>aresample</c>, and nothing else reaches that path.
    /// </param>
    /// <param name="phaseShift"><c>phase_shift</c>, 10 by default: the phase count is 1 &lt;&lt; this.</param>
    public SwrResampler(int outRate, int inRate, int channels, int filterSize = 32,
                        int phaseShift = 10)
    {
        if (channels < 1)
            throw new ArgumentOutOfRangeException(nameof(channels), channels, "at least one channel");

        this.channels = channels;
        this.inRate = inRate;
        this.outRate = outRate;
        context = SwrResample.ResampleInit(outRate, inRate, filterSize, phaseShift);

        inBuffer = new float[channels][];
        for (int ch = 0; ch < channels; ch++)
            inBuffer[ch] = new float[context.FilterLength * 2 + 1];
    }

    /// <summary>The filter geometry, for a caller sizing buffers or checking a gate's assumptions.</summary>
    public SwrResampleContext Context => context;

    /// <summary>
    /// <c>swr_get_out_samples</c>: an upper bound on the samples <paramref name="inSamples"/> of
    /// input can produce, including what is already buffered.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>This is what a caller sizes an output buffer with, and it replaces a guess.</b> The
    /// estimate it supersedes did not account for the samples held inside the resampler, which
    /// is why the EBU R 128 true-peak path tripped over it: the oversampled run produced more
    /// than the caller had allowed for on the first call and fewer on the rest.
    /// </para>
    /// <para>
    /// The bound is deliberately loose - the C adds two twice and rounds the rescale up, and its
    /// comment says the slack is there so an implementation may be "slightly inaccurate" without
    /// breaking the guarantee. A bound that is occasionally one short is a buffer overrun in
    /// someone else's code, so the slack is kept rather than tightened.
    /// </para>
    /// </remarks>
    public long GetOutSamples(int inSamples) =>
        SwrResample.GetOutSamples(context, inBufferCount, inSamples, inRate, outRate);

    /// <summary>
    /// <c>swr_set_compensation</c>: absorb <paramref name="sampleDelta"/> samples of drift over
    /// the next <paramref name="compensationDistance"/> output samples.
    /// </summary>
    /// <remarks>
    /// <para>
    /// For holding audio against an external clock: the resampler's step is nudged rather than
    /// samples being dropped or inserted, so the correction is inaudible. A distance of zero
    /// stops compensating and restores the ideal step, which is not the same as a delta of zero.
    /// </para>
    /// <para>
    /// <b>It has to be set before the first sample is resampled</b> when a delta is given,
    /// because rebuilding the filter bank at the compensation phase count requires the
    /// fractional position to be zero - the C asserts exactly that. Calling it mid-stream with a
    /// non-zero delta throws rather than silently skewing an inconsistent bank.
    /// </para>
    /// </remarks>
    public void SetCompensation(int sampleDelta, int compensationDistance) =>
        SwrResample.SetCompensation(context, sampleDelta, compensationDistance);


    /// <summary>
    /// <c>get_delay</c> — how much input is still held, in output samples.
    /// </summary>
    /// <remarks>
    /// Subtracts <c>(filter_length-1)/2</c>, the filter's group delay. This is the figure any
    /// comparison against FFmpeg's output has to agree on before the samples can be compared at
    /// all: a correct resampler at the wrong offset reports every sample wrong.
    /// </remarks>
    public long GetDelay(long timeBase)
    {
        long num = inBufferCount - (context.FilterLength - 1) / 2;
        num *= context.PhaseCount;
        num -= context.Index;
        num *= context.SrcIncr;
        num -= context.Frac;

        long den = (long)context.SrcIncr * context.PhaseCount;
        return den == 0 ? 0 : num * timeBase / den;
    }

    /// <summary>
    /// <c>resample()</c> — converts what it can, buffering the remainder.
    /// </summary>
    /// <param name="output">One span per channel to write into.</param>
    /// <param name="outCount">Maximum output samples per channel.</param>
    /// <param name="input">One array per channel to read from.</param>
    /// <param name="inputOffset">Where in each input array to start.</param>
    /// <param name="inCount">Input samples per channel available from that offset.</param>
    /// <returns>Output samples produced per channel.</returns>
    public int Resample(float[][] output, int outCount, float[][] input, int inputOffset, int inCount)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(input);

        int returnSum = 0;
        int outOffset = 0;
        int inOffset = inputOffset;

        int border = InvertInitialBuffer(input, ref inOffset, inCount);
        if (border == int.MaxValue)
            return 0;

        if (border > 0)
        {
            inOffset += border;
            inCount -= border;
            resampleInConstraint = false;
        }

        while (true)
        {
            if (!resampleInConstraint && inBufferCount > 0)
            {
                int produced = MultipleResample(output, outOffset, outCount,
                                                inBuffer, inBufferIndex, inBufferCount,
                                                out int consumed);
                outCount -= produced;
                returnSum += produced;
                outOffset += produced;
                inBufferCount -= consumed;
                inBufferIndex += consumed;

                if (inCount == 0)
                    break;

                if (inBufferCount <= border)
                {
                    // The C rewinds the input view by what is left in the buffer and discards the
                    // buffer, because those samples are still available from the caller's input.
                    inOffset -= inBufferCount;
                    inCount += inBufferCount;
                    inBufferCount = 0;
                    inBufferIndex = 0;
                    border = 0;
                }
            }

            // (flushed || inCount > Padless) with Padless 0.
            if ((flushed || inCount > 0) && inBufferCount == 0)
            {
                inBufferIndex = 0;
                int produced = MultipleResample(output, outOffset, outCount,
                                                input, inOffset, Math.Max(inCount - Padless, 0),
                                                out int consumed);
                outCount -= produced;
                returnSum += produced;
                outOffset += produced;
                inCount -= consumed;
                inOffset += consumed;
            }

            int size = inBufferIndex + inBufferCount + inCount;
            if (size > inBuffer[0].Length && inBufferCount + inCount <= inBufferIndex)
            {
                // Enough room exists already if what is held is moved to the front. The C does
                // this before growing, to avoid a reallocation it does not need.
                for (int ch = 0; ch < channels; ch++)
                    Array.Copy(inBuffer[ch], inBufferIndex, inBuffer[ch], 0, inBufferCount);
                inBufferIndex = 0;
            }
            else if (size > inBuffer[0].Length)
            {
                Grow(size);
            }

            if (inCount > 0)
            {
                int count = inCount;

                // The C limits the copy to inBufferCount + 2 when there is already something
                // buffered and output room left, so the buffer does not grow without bound while
                // a caller feeds it faster than it drains.
                if (inBufferCount > 0 && inBufferCount + 2 < count && outCount > 0)
                    count = inBufferCount + 2;

                for (int ch = 0; ch < channels; ch++)
                    Array.Copy(input[ch], inOffset, inBuffer[ch], inBufferIndex + inBufferCount, count);

                inBufferCount += count;
                inCount -= count;
                border += count;
                inOffset += count;
                resampleInConstraint = false;

                if (inBufferCount != count || inCount > 0)
                    continue;

                // The C retries once here to clear padless. With Padless 0 there is nothing to
                // clear, so this is unreachable rather than omitted.
            }

            break;
        }

        return returnSum;
    }

    /// <summary>
    /// Drains what the filter still holds, mirroring <c>resample_flush</c>.
    /// </summary>
    /// <remarks>
    /// The C flushes by feeding the buffered input back through with the flushed flag set, which
    /// is what lets the final outputs be produced from input that has already been consumed.
    /// Without it a stream is short by the filter's delay at the end — which is the sort of
    /// difference that shows up as "the last few milliseconds are missing" rather than as a
    /// failure.
    /// </remarks>
    public int Flush(float[][] output, int outCount)
    {
        // resample_flush, resample.c:437. The tail is REFLECTED before draining: the buffer gets
        // (min(count, filter_length) + 1) / 2 further samples, mirrored about its last one. The
        // reflection is what makes the drain possible at all — without it the filter has fewer
        // than filter_length samples of context left, so multiple_resample's bound comes out at
        // zero and the flush produces nothing, which presents as a stream a few milliseconds
        // short rather than as a failure.
        // Once: swr_convert asks s->flushed before it calls this, and a caller that drains until
        // nothing comes would otherwise be given the reflection of a reflection for ever.
        int reflection = flushed ? 0 : (Math.Min(inBufferCount, context.FilterLength) + 1) / 2;

        if (reflection > 0)
        {
            int needed = inBufferIndex + inBufferCount + reflection;
            if (inBuffer[0].Length < needed)
                Grow(needed);

            for (int ch = 0; ch < channels; ch++)
                for (int j = 0; j < reflection; j++)
                    inBuffer[ch][inBufferIndex + inBufferCount + j] =
                        inBuffer[ch][inBufferIndex + inBufferCount - j - 1];

            inBufferCount += reflection;
        }

        flushed = true;
        resampleInConstraint = false;

        // Nothing new to feed: the remaining outputs come from what is already buffered.
        var empty = new float[channels][];
        for (int ch = 0; ch < channels; ch++)
            empty[ch] = [];

        return Resample(output, outCount, empty, 0, 0);
    }

    private void Grow(int size)
    {
        int target = Math.Max(size, context.FilterLength * 2 + 1);
        for (int ch = 0; ch < channels; ch++)
        {
            var bigger = new float[target];
            Array.Copy(inBuffer[ch], bigger, Math.Min(inBuffer[ch].Length, target));
            inBuffer[ch] = bigger;
        }
    }

    /// <summary>
    /// <c>invert_initial_buffer</c> — primes the filter by reflecting the opening samples.
    /// </summary>
    /// <remarks>
    /// Returns <see cref="int.MaxValue"/> when there is not yet enough input to prime with, which
    /// the caller treats as "produced nothing, ask again with more". The reflection is the part
    /// that matters: <c>dst[filter_length - n] = dst[filter_length + n]</c> for n up to
    /// <c>filter_length</c>, so the lead-in is the signal mirrored about its first sample and not
    /// silence.
    /// </remarks>
    private int InvertInitialBuffer(float[][] src, ref int srcOffset, int inCount)
    {
        if (context.Index >= 0)
            return 0;

        int num = Math.Min(inCount + inBufferCount, context.FilterLength + 1);

        if (inBuffer[0].Length < context.FilterLength * 2 + 1)
            Grow(context.FilterLength * 2 + 1);

        for (int n = inBufferCount; n < num; n++)
            for (int ch = 0; ch < channels; ch++)
                inBuffer[ch][context.FilterLength + n] = src[ch][srcOffset + (n - inBufferCount)];

        if (num < context.FilterLength + 1)
        {
            // Not enough yet. The C keeps what it has and waits.
            inBufferCount = num;
            inBufferIndex = context.FilterLength;
            return int.MaxValue;
        }

        for (int n = 1; n <= context.FilterLength; n++)
            for (int ch = 0; ch < channels; ch++)
                inBuffer[ch][context.FilterLength - n] = inBuffer[ch][context.FilterLength + n];

        int result = num - inBufferCount;
        inBufferIndex = context.FilterLength;

        // Consume the negative index the context started with: each whole phase_count of it is
        // one input sample the filter no longer has to wait for.
        while (context.Index < 0)
        {
            --inBufferIndex;
            context.Index += context.PhaseCount;
        }

        inBufferCount = Math.Max(inBufferCount + context.FilterLength,
                                 1 + context.FilterLength * 2) - inBufferIndex;

        return Math.Max(result, 0);
    }

    /// <summary>
    /// <c>multiple_resample</c> — bounds the output and runs the filter over each channel.
    /// </summary>
    /// <remarks>
    /// The bound is the C's: the last addressable output is the one whose filter window still
    /// fits, <c>(1 + src_size - filter_length) * phase_count</c> expressed in output samples
    /// through <c>src_incr</c> and <c>dst_incr</c>. Getting it wrong reads past the input rather
    /// than producing less, which is why it is computed rather than guarded.
    /// </remarks>
    private int MultipleResample(float[][] dst, int dstOffset, int dstSize,
                                 float[][] src, int srcOffset, int srcSize, out int consumed)
    {
        consumed = 0;

        if (context.CompensationDistance > 0)
            dstSize = Math.Min(dstSize, context.CompensationDistance);

        long maxSrcSize = (long.MaxValue / 2 / context.PhaseCount) / context.SrcIncr;
        srcSize = (int)Math.Min(srcSize, maxSrcSize);

        // NO FILTER AT ALL: with a filter length of one and a single phase there is nothing
        // to convolve, so the C picks the nearest input sample per output through
        // resample_one. ffmpeg reaches it with aresample's filter_size=1 and phase_shift=0,
        // and nothing else does - the default filter size is 32.
        if (context.FilterLength == 1 && context.PhaseCount == 1)
        {
            long index2 = ((1L << 32) * context.Frac / context.SrcIncr)
                          + ((1L << 32) * context.Index) + 1;
            long increment = ((1L << 32) * context.DstIncr / context.SrcIncr) + 1;
            long newSize = (((srcSize * (long)context.SrcIncr) - context.Frac
                             + context.DstIncr - 1) / context.DstIncr);

            dstSize = (int)Math.Max(Math.Min(dstSize, newSize), 0);

            if (dstSize > 0)
            {
                for (int ch = 0; ch < channels; ch++)
                {
                    SwrResample.ResampleOne(dst[ch].AsSpan(dstOffset, dstSize),
                                            src[ch].AsSpan(srcOffset), dstSize, index2,
                                            increment);
                }

                // The context advances ONCE, after the last channel, as it does on the filtered
                // path - and consumed is read off index before it is cleared, which is the C's
                // own order.
                context.Index += dstSize * context.DstIncrDiv;
                context.Index += (int)((context.Frac
                                        + (dstSize * (long)context.DstIncrMod))
                                       / context.SrcIncr);
                consumed = context.Index;
                context.Frac = (int)((context.Frac + (dstSize * (long)context.DstIncrMod))
                                     % context.SrcIncr);
                context.Index = 0;
            }

            if (context.CompensationDistance > 0)
            {
                context.CompensationDistance -= dstSize;
                if (context.CompensationDistance == 0)
                {
                    context.DstIncr = context.IdealDstIncr;
                    context.DstIncrDiv = context.DstIncr / context.SrcIncr;
                    context.DstIncrMod = context.DstIncr % context.SrcIncr;
                }
            }

            return dstSize;
        }

        long endIndex = (1L + srcSize - context.FilterLength) * context.PhaseCount;
        long deltaFrac = (endIndex - context.Index) * context.SrcIncr - context.Frac;
        long deltaN = (deltaFrac + context.DstIncr - 1) / context.DstIncr;

        dstSize = (int)Math.Max(Math.Min(dstSize, deltaN), 0);
        if (dstSize <= 0)
            return 0;

        // resample_linear and resample_common agree when frac and dst_incr_mod are both zero,
        // which is the C's own note at multiple_resample.
        bool useLinear = context.Linear != 0 && (context.Frac != 0 || context.DstIncrMod != 0);

        // The context is updated by the last channel only, so every channel sees the same
        // starting position. Updating per channel would advance the position once per channel.
        int startIndex = context.Index;
        int startFrac = context.Frac;

        for (int ch = 0; ch < channels; ch++)
        {
            context.Index = startIndex;
            context.Frac = startFrac;

            var destination = dst[ch].AsSpan(dstOffset, dstSize);
            var source = src[ch].AsSpan(srcOffset);

            consumed = useLinear
                ? SwrResample.ResampleLinear(context, destination, source, dstSize,
                                             updateContext: ch + 1 == channels)
                : SwrResample.ResampleCommon(context, destination, source, dstSize,
                                             updateContext: ch + 1 == channels);
        }

        if (context.CompensationDistance > 0)
        {
            context.CompensationDistance -= dstSize;
            if (context.CompensationDistance == 0)
            {
                context.DstIncr = context.IdealDstIncr;
                context.DstIncrDiv = context.DstIncr / context.SrcIncr;
                context.DstIncrMod = context.DstIncr % context.SrcIncr;
            }
        }

        return dstSize;
    }
}
