using MediaKernel.Core.AudioResampling.Swr;

namespace MediaKernel.Core.Audio;

/// <summary>
/// Converts decoded audio into the format a device will actually accept: channel rematrixing and
/// resampling, in the order swresample picks.
/// </summary>
/// <remarks>
/// <para>
/// This is the stage that was missing. The player used to initialise the sink with whatever
/// format the file happened to have, which works in shared-mode WASAPI because the system mixer
/// converts behind it — and does not work in exclusive mode, which has no converter at all. So a
/// 44.1 kHz file on a device opened at 48 kHz was silent, and a 5.1 file on a stereo endpoint had
/// nowhere to put four of its channels.
/// </para>
/// <para>
/// <b>The order of the two stages is swresample's decision, not a free choice.</b>
/// <c>swresample.c:337</c> computes
/// <c>resample_first = RSC*out_ch/in_ch - RSC &lt; out_rate/(float)in_rate - 1.0</c> with
/// <c>RSC</c> 1 — and the left-hand side is <b>integer</b> division while the right is float, so
/// for 5.1 into stereo <c>1*2/6</c> is 0 rather than 0.333 and the comparison is <c>-1 &lt;
/// 0.088</c>. Reproduced verbatim, integer division included, because resampling six channels and
/// then downmixing does not give the same floats as downmixing and then resampling two.
/// </para>
/// <para>
/// Frames arrive interleaved and leave interleaved, because that is what an
/// <see cref="IAudioOutput"/> takes; the two stages work planar, because that is what the C does.
/// The de-interleaving is this class's own overhead and is the reason its buffers are held rather
/// than allocated per frame — a per-frame allocation in the audio path is a defect in this
/// project, not an inefficiency.
/// </para>
/// </remarks>
public sealed class AudioOutputChain : IDisposable
{
    private readonly SwrResampler? resampler;
    private readonly SwrRematrixContext? rematrix;
    private readonly bool resampleFirst;

    private readonly int sourceChannels;
    private readonly int destinationChannels;

    // Held, not allocated per frame.
    private float[][] sourcePlanar;
    private float[][] middlePlanar;
    private float[][] destinationPlanar;
    private int planarCapacity;

    /// <summary>The format this chain reads.</summary>
    public AudioFormat SourceFormat { get; }

    /// <summary>The format it writes, which is what the device was opened with.</summary>
    public AudioFormat DestinationFormat { get; }

    /// <summary>Whether anything at all has to be done.</summary>
    public bool IsPassThrough => resampler is null && rematrix is null;

    /// <summary>Which stage runs first, for a gate that wants to assert the order.</summary>
    public bool ResampleFirst => resampleFirst;

    public AudioOutputChain(AudioFormat source, AudioFormat destination)
    {
        SourceFormat = source;
        DestinationFormat = destination;
        sourceChannels = source.ChannelCount;
        destinationChannels = destination.ChannelCount;

        if (sourceChannels < 1 || destinationChannels < 1)
        {
            throw new ArgumentException(
                $"a chain needs at least one channel each side; got {sourceChannels} -> " +
                $"{destinationChannels}");
        }

        var inLayout = SwrChannelLayout.Default(sourceChannels);
        var outLayout = SwrChannelLayout.Default(destinationChannels);

        if (sourceChannels != destinationChannels)
            rematrix = new SwrRematrixContext(inLayout, outLayout);

        resampleFirst = ResampleFirstFor(source, destination);

        if (source.SampleRate != destination.SampleRate)
        {
            // Built for whichever channel count it will actually see, which is the source's when
            // it runs first and the destination's when the downmix has already happened.
            int resampleChannels = resampleFirst ? sourceChannels : destinationChannels;
            resampler = new SwrResampler(destination.SampleRate, source.SampleRate, resampleChannels);
        }

        sourcePlanar = [];
        middlePlanar = [];
        destinationPlanar = [];
        EnsureCapacity(4096);
    }

    /// <summary>
    /// <c>resample_first</c> from <c>swresample.c:337</c>.
    /// </summary>
    /// <remarks>
    /// The integer division on the left is in the C and is load-bearing: written as a float
    /// ratio, 5.1 into stereo gives 0.333 - 1 = -0.667 rather than 0 - 1 = -1, and for rate pairs
    /// between those two figures the decision flips. A flipped decision is not a failure — it is
    /// a different set of floats, which is the hardest kind of divergence to find later.
    /// </remarks>
    private static bool ResampleFirstFor(AudioFormat source, AudioFormat destination)
    {
        const int Rsc = 1;
        int left = Rsc * destination.ChannelCount / source.ChannelCount - Rsc;
        double right = destination.SampleRate / (double)source.SampleRate - 1.0;
        return left < right;
    }

    private void EnsureCapacity(int frames)
    {
        if (frames <= planarCapacity && sourcePlanar.Length == sourceChannels)
            return;

        planarCapacity = Math.Max(frames, planarCapacity * 2);

        // Room for the resampler's output, which is larger than its input when upsampling, plus
        // the filter's own tail.
        long upper = (long)planarCapacity * Math.Max(1, DestinationFormat.SampleRate)
                   / Math.Max(1, SourceFormat.SampleRate) + 4096;
        int resampledCapacity = (int)Math.Min(int.MaxValue, upper);

        sourcePlanar = Allocate(sourceChannels, planarCapacity);
        middlePlanar = Allocate(Math.Max(sourceChannels, destinationChannels), resampledCapacity);
        destinationPlanar = Allocate(destinationChannels, resampledCapacity);
    }

    private static float[][] Allocate(int channels, int frames)
    {
        var planes = new float[channels][];
        for (int c = 0; c < channels; c++)
            planes[c] = new float[frames];
        return planes;
    }

    /// <summary>
    /// Converts one block.
    /// </summary>
    /// <param name="interleavedSource">Interleaved source samples, <c>frames * source channels</c>.</param>
    /// <param name="frames">Frames in the source block.</param>
    /// <param name="interleavedDestination">Receives interleaved output.</param>
    /// <returns>Frames written.</returns>
    public int Process(ReadOnlySpan<float> interleavedSource, int frames,
                       Span<float> interleavedDestination)
    {
        if (frames <= 0)
            return 0;

        if (IsPassThrough)
        {
            int count = frames * sourceChannels;
            interleavedSource[..count].CopyTo(interleavedDestination);
            return frames;
        }

        EnsureCapacity(frames);

        for (int c = 0; c < sourceChannels; c++)
        {
            var plane = sourcePlanar[c];
            for (int f = 0; f < frames; f++)
                plane[f] = interleavedSource[f * sourceChannels + c];
        }

        int producedFrames;
        int producedChannels;
        float[][] produced;

        if (resampleFirst)
        {
            (produced, producedFrames, producedChannels) = Resample(sourcePlanar, frames, sourceChannels);
            (produced, producedFrames, producedChannels) = Rematrix(produced, producedFrames, producedChannels);
        }
        else
        {
            (produced, producedFrames, producedChannels) = Rematrix(sourcePlanar, frames, sourceChannels);
            (produced, producedFrames, producedChannels) = Resample(produced, producedFrames, producedChannels);
        }

        int written = Math.Min(producedFrames, interleavedDestination.Length / destinationChannels);
        for (int c = 0; c < destinationChannels; c++)
        {
            var plane = produced[c];
            for (int f = 0; f < written; f++)
                interleavedDestination[f * destinationChannels + c] = plane[f];
        }

        return written;
    }

    private (float[][] Planes, int Frames, int Channels) Resample(float[][] input, int frames, int channels)
    {
        if (resampler is null)
            return (input, frames, channels);

        int capacity = middlePlanar[0].Length;
        int produced = resampler.Resample(middlePlanar, capacity, input, 0, frames);
        return (middlePlanar, produced, channels);
    }

    private (float[][] Planes, int Frames, int Channels) Rematrix(float[][] input, int frames, int channels)
    {
        if (rematrix is null)
            return (input, frames, channels);

        rematrix.Apply(destinationPlanar, input, frames);
        return (destinationPlanar, frames, destinationChannels);
    }

    /// <summary>
    /// Drains the resampler's tail, so the last few milliseconds of a stream are not lost.
    /// </summary>
    /// <remarks>
    /// The filter holds <c>(filter_length-1)/2</c> samples of context, so without this a stream
    /// ends short — 16 samples at 44.1 into 8 kHz, 69 at 44.1 into 192 kHz. Short enough to be
    /// taken for a rounding error and long enough to hear as a click at a gapless join.
    /// </remarks>
    public int Flush(Span<float> interleavedDestination)
    {
        if (resampler is null)
            return 0;

        int capacity = middlePlanar[0].Length;
        int produced = resampler.Flush(middlePlanar, capacity);
        if (produced <= 0)
            return 0;

        // The tail comes out of the resampler in whatever channel count the resampler was built
        // for, which is the source's when it runs first and the destination's when it runs
        // second. So it needs rematrixing in exactly the case where rematrixing has not happened
        // to it yet.
        float[][] planes = middlePlanar;
        if (rematrix is not null && resampleFirst)
        {
            rematrix.Apply(destinationPlanar, middlePlanar, produced);
            planes = destinationPlanar;
        }

        int written = Math.Min(produced, interleavedDestination.Length / destinationChannels);
        for (int c = 0; c < destinationChannels; c++)
        {
            var plane = planes[c];
            for (int f = 0; f < written; f++)
                interleavedDestination[f * destinationChannels + c] = plane[f];
        }

        return written;
    }

    // Nothing unmanaged is held: the planar buffers are arrays and the resampler owns only
    // arrays too. IDisposable is implemented anyway, because a chain sits in a using in the
    // player's loop and adding the interface later would change every call site.
    public void Dispose()
    {
    }
}
