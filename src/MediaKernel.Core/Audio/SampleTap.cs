// A lock-free window onto the audio that is playing, for a meter, a spectrum or a waveform.
//
// WHAT A VISUALISER ACTUALLY NEEDS, WHICH IS NOT A QUEUE
//
// A level meter wants the last few milliseconds of audio, now. It does not want the audio from
// three seconds ago that it failed to collect, and it must never make the audio thread wait while
// it decides. Those two together rule out every ordinary channel or queue: a bounded one blocks or
// fails the producer when the consumer is slow, and an unbounded one grows without limit and then
// hands the consumer a backlog it has no use for.
//
// So this OVERWRITES. The producer never blocks, never allocates and never fails; the oldest
// samples are lost when the consumer falls behind, which for a meter is the correct outcome and
// for anything that needs every sample is the wrong component entirely.
//
// AND IT SAYS WHEN IT HAS OVERWRITTEN THE READER, which is the part that is easy to leave out.
// A ring buffer that overwrites can hand a reader a window spliced out of two different moments -
// the first half from before the wrap and the second from after - and nothing about the samples
// says so. For a spectrum that is a visible glitch; for a reader deciding whether a track is
// clipping it is a wrong answer delivered confidently. Read reports the splice instead of hiding
// it, so a consumer can throw the window away, and the gate fires the fault through that check
// rather than trusting it: a bound that cannot be crossed is the same green as one that works.
//
// SINGLE PRODUCER, SINGLE CONSUMER, AND THAT IS A CONTRACT RATHER THAN A HOPE. One audio thread
// writes and one reader reads. Two writers would interleave into the same slots with no way to
// tell afterwards; two readers would each see part of a window. Neither is detectable from
// inside, so neither is guarded against - the contract is stated here and the one caller that
// matters is the audio callback, which is single-threaded by construction.

using System;
using System.Threading;

namespace MediaKernel.Core.Audio;

/// <summary>What a read produced, and whether it can be trusted.</summary>
/// <param name="Count">How many samples were copied.</param>
/// <param name="Overrun">
/// True when the producer overwrote part of the window while it was being copied, so the samples
/// are spliced from two different moments and must be discarded.
/// </param>
/// <param name="Dropped">
/// How many samples were written but never read, since the last read. Zero when the consumer kept
/// up. A meter can ignore it; anything drawing a continuous waveform needs it to know it has a
/// gap rather than a join.
/// </param>
public readonly record struct SampleTapRead(int Count, bool Overrun, long Dropped)
{
    /// <summary>True when samples were copied and they are contiguous and intact.</summary>
    public bool Usable => Count > 0 && !Overrun;
}

/// <summary>
/// A fixed-size window onto the most recent audio, written by the audio thread without locking.
/// </summary>
public sealed class SampleTap
{
    private readonly float[] buffer;
    private readonly int mask;

    // Total samples ever written. Monotonic, never reset, and the only thing shared between the
    // two threads - which is what makes the whole arrangement lock-free. A long at 192 kHz and
    // 8 channels takes 380,000 years to overflow, so the wrap case is not handled and saying so
    // is better than code nobody can test.
    private long written;

    // Total samples the producer has CLAIMED, advanced before it copies anything and therefore
    // always at or ahead of `written`.
    //
    // THIS FIELD IS THE DIFFERENCE BETWEEN A TAP THAT DETECTS SPLICES AND ONE THAT MISSES THEM,
    // and it was added because a gate caught the miss: 1,356 of 39,209 windows the tap called
    // INTACT were spliced. Checking the window against `written` alone is checking against what
    // the producer has FINISHED, and a producer dirties its slots before it finishes them. With a
    // reader asking for a full capacity, the oldest sample in its window sits in exactly the slot
    // the producer writes next - so the reader could copy a brand-new value where the oldest
    // should be while `written` had not moved at all, and nothing said so.
    //
    // Announcing the claim first closes that: a reader comparing against `claimed` sees the
    // producer's intent, not just its completed work, so a write that is in flight across the
    // reader's window is detected even though no counter of finished samples has moved.
    private long claimed;

    // The consumer's cursor. Touched only by the reader, so it needs no synchronisation at all.
    private long read;

    /// <summary>
    /// Creates a tap holding at least <paramref name="capacitySamples"/> samples.
    /// </summary>
    /// <remarks>
    /// Rounded UP to a power of two, so the index is a mask rather than a modulo and the wrap is
    /// exact. The rounding is upward because a tap smaller than asked for would drop samples the
    /// caller sized for, and silently.
    ///
    /// SIZE IT IN TIME, NOT IN SAMPLES, is the advice for a caller: a 60 Hz meter wants at least
    /// two frames' worth so a late repaint still finds its window, which at 48 kHz stereo is
    /// about 1,600 samples, and a spectrum wants its whole FFT window. The default of 16,384 is
    /// roughly 170 ms of 48 kHz stereo, which covers both with room for a stalled UI thread.
    /// </remarks>
    public SampleTap(int capacitySamples = 16384)
    {
        if (capacitySamples <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(capacitySamples), capacitySamples,
                "A tap holds a window onto the audio, so its capacity must be positive. A zero "
                + "capacity would accept every write and return nothing, which reads as a silent "
                + "stream rather than as a misconfigured tap.");
        }

        int size = 1;
        while (size < capacitySamples)
        {
            size <<= 1;

            if (size <= 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(capacitySamples), capacitySamples,
                    "A capacity that rounds up past int.MaxValue cannot be allocated.");
            }
        }

        buffer = new float[size];
        mask = size - 1;
    }

    /// <summary>The number of samples the tap holds, which is the requested capacity rounded up.</summary>
    public int Capacity => buffer.Length;

    /// <summary>Total samples handed to <see cref="Write"/> since the tap was created.</summary>
    public long TotalWritten => Volatile.Read(ref written);

    /// <summary>
    /// Copies samples in. Called on the audio thread; never blocks, allocates or throws.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A write longer than the capacity keeps only its TAIL, because that is what every consumer
    /// of this class wants - the most recent audio - and because copying the part that is about
    /// to be overwritten anyway would be work done to produce a value nothing can read.
    /// </para>
    /// <para>
    /// THE COUNTER IS PUBLISHED LAST, with a release write, and the order is the whole
    /// correctness argument: the samples are in the array before the counter says they are, so a
    /// reader that sees the new counter is guaranteed to see the samples it describes. Publishing
    /// the counter first would let a reader copy slots the producer had not filled yet, and the
    /// result would be a window of stale audio that passes every check.
    /// </para>
    /// </remarks>
    public void Write(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty)
            return;

        if (samples.Length > buffer.Length)
            samples = samples[^buffer.Length..];

        long at = written;                      // only this thread writes it, so a plain read

        // THE CLAIM GOES UP FIRST, BEFORE A SINGLE SLOT IS TOUCHED. A reader checks its window
        // against this, so announcing the intent is what lets it notice a write that is in
        // flight across the window it is copying - see the field's own note for the splices that
        // got through when the check had only `written` to go on.
        Volatile.Write(ref claimed, at + samples.Length);

        int start = (int)(at & mask);
        int first = Math.Min(samples.Length, buffer.Length - start);

        samples[..first].CopyTo(buffer.AsSpan(start, first));

        if (first < samples.Length)
            samples[first..].CopyTo(buffer.AsSpan(0, samples.Length - first));

        // Release: everything above is visible to a consumer that reads this value.
        Volatile.Write(ref written, at + samples.Length);
    }

    /// <summary>
    /// Copies out up to <paramref name="destination"/>.Length of the most recent unread samples.
    /// </summary>
    /// <remarks>
    /// <para>
    /// THE OVERRUN CHECK IS WHY THIS IS NOT A FEW LINES. The counter is read, the samples are
    /// copied, and then the counter is read AGAIN: if the producer has advanced far enough in
    /// between that the oldest sample copied has been overwritten, the window is spliced from two
    /// moments and <see cref="SampleTapRead.Overrun"/> says so. Checking before the copy instead
    /// would be checking a condition that the copy itself can invalidate, which is the classic
    /// shape of a race that holds under test and fails under load.
    /// </para>
    /// <para>
    /// A reader that has fallen more than a capacity behind is given the most recent window
    /// rather than the oldest unread one, and the samples it skipped are reported in
    /// <see cref="SampleTapRead.Dropped"/>. The alternative - handing back audio from several
    /// seconds ago because that is where the cursor happened to be - is how a meter ends up
    /// showing the previous track.
    /// </para>
    /// </remarks>
    public SampleTapRead Read(Span<float> destination)
    {
        if (destination.IsEmpty)
            return new SampleTapRead(0, Overrun: false, Dropped: 0);

        long available = Volatile.Read(ref written);     // acquire
        long unread = available - read;

        if (unread <= 0)
            return new SampleTapRead(0, Overrun: false, Dropped: 0);

        long dropped = 0;

        // Fallen further behind than the tap can hold: the oldest unread samples are gone, so
        // skip to the oldest that still exists rather than copying slots the producer has reused.
        if (unread > buffer.Length)
        {
            dropped = unread - buffer.Length;
            read = available - buffer.Length;
            unread = buffer.Length;
        }

        int count = (int)Math.Min(unread, destination.Length);

        // The most recent `count` of the unread run, not the oldest, so a consumer that asks for
        // less than is waiting sees the present rather than the past. What it skips over is part
        // of the drop count.
        long from = available - count;

        if (from > read)
        {
            dropped += from - read;
            read = from;
        }

        int start = (int)(from & mask);
        int first = Math.Min(count, buffer.Length - start);

        buffer.AsSpan(start, first).CopyTo(destination[..first]);

        if (first < count)
            buffer.AsSpan(0, count - first).CopyTo(destination[first..count]);

        read = from + count;

        // THE SECOND READ, AND IT READS THE CLAIM RATHER THAN THE PUBLISHED COUNT. The window
        // just copied spans [from, from + count). It is intact only if the producer has not
        // begun writing past the point where `from` lived, which it has done exactly when its
        // claim is more than a whole capacity beyond `from`.
        //
        // Reading `written` here instead is the bug this is the fix for: that is what the
        // producer has FINISHED, and a producer dirties slots before finishing them, so a write
        // in flight across the window went undetected and the reader accepted a spliced result.
        long after = Volatile.Read(ref claimed);
        bool overrun = after - from > buffer.Length;

        return new SampleTapRead(count, overrun, dropped);
    }
}
