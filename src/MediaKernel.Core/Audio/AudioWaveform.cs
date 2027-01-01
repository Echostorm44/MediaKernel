using System.Buffers;
using System.Numerics;
using System.Runtime.InteropServices;

namespace MediaKernel.Core.Audio;

/// <summary>The outline of a file's sound, for drawing.</summary>
public sealed record AudioWaveformResult
{
    /// <summary>
    /// The highest sample in each part of the file, in any channel and without its sign: 1 is full
    /// scale, and a lossy file can be over it. Empty when there was no sound.
    /// </summary>
    public float[] Peak { get; init; } = [];

    /// <summary>The RMS of each part, over all channels, on the same scale.</summary>
    public float[] Rms { get; init; } = [];

    /// <summary>
    /// How much time all the parts together cover, each the same share of it: the exact length of a
    /// whole file, and the length of what could be decoded otherwise.
    /// </summary>
    public TimeSpan Duration { get; init; }

    /// <summary>How the reading ended. Only a whole file's outline is that of the whole file.</summary>
    public AudioLoudnessEnding Ending { get; init; }

    /// <summary>What was wrong, in English and for a log, or null for a whole file.</summary>
    public string? Reason { get; init; }
}

/// <summary>
/// Makes the outline of a file's sound in as many parts as the caller will draw, decoding it once.
/// </summary>
/// <remarks>
/// The sound is not kept, so a book of ten hours takes no more memory than a song. Each call uses
/// one thread. The file is opened so that other programs may read, write, rename and delete it
/// meanwhile, and it is closed before the call returns or throws.
/// </remarks>
public static class AudioWaveform
{
    /// <summary>The most parts that can be asked for.</summary>
    public const int MaximumParts = 16384;

    /// <summary>Reads one file.</summary>
    /// <param name="path">The file.</param>
    /// <param name="parts">How many parts to divide it into, from 1 to <see cref="MaximumParts"/>.</param>
    /// <param name="progress">
    /// Told how much is done, from 0 to 1, about a hundred times over a file. Called on the reading
    /// thread unless it is a <see cref="Progress{T}"/>, which posts to where it was made.
    /// </param>
    /// <param name="cancellationToken">Stops the reading, usually within a few milliseconds.</param>
    /// <returns>
    /// The outline and how the reading ended. A file that is damaged or cannot be decoded is a
    /// result and not an exception.
    /// </returns>
    /// <exception cref="IOException">The file is missing or could not be read from the disk.</exception>
    /// <exception cref="UnauthorizedAccessException">The file may not be opened.</exception>
    /// <exception cref="OperationCanceledException">The reading was cancelled.</exception>
    public static Task<AudioWaveformResult> ReadAsync(
        string path, int parts = 2000, IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentOutOfRangeException.ThrowIfLessThan(parts, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(parts, MaximumParts);
        return Task.Run(() => Read(path, parts, progress, cancellationToken), cancellationToken);
    }

    private static AudioWaveformResult Read(
        string path, int parts, IProgress<double>? progress, CancellationToken cancellation)
    {
        using var outline = new Outline(parts);
        WholeFileOutcome outcome = WholeFileDecode.Run(path, outline, progress, cancellation);
        (float[] peak, float[] rms) = outcome.Samples > 0 ? outline.Result() : ([], []);
        return new AudioWaveformResult
        {
            Peak = peak, Rms = rms, Ending = outcome.Ending, Reason = outcome.Reason,
            Duration = TimeSpan.FromSeconds(outcome.Seconds),
        };
    }

    /// <summary>
    /// How long a file is can be known for certain only at its end. So it is gathered in small
    /// blocks of one length, and whenever there is no room for more, every two become one. At the
    /// end each part has eight blocks or more, or the blocks are single samples.
    /// </summary>
    private sealed class Outline : IWholeFileSink, IDisposable
    {
        private const int BlocksPerPart = 16;

        private struct Block
        {
            public double Energy;
            public int Values;
            public float Peak;

            public void Add(in Block other)
            {
                Energy += other.Energy;
                Values += other.Values;
                Peak = Math.Max(Peak, other.Peak);
            }
        }

        private readonly int parts;
        private readonly int capacity;
        private readonly Block[] blocks;
        private int complete;
        private Block open;
        private double filled;          // Of the open block, in frames at the first rate.
        private double length = 1;      // Of a block, in the same.
        private int firstRate;

        public Outline(int parts)
        {
            this.parts = parts;
            capacity = parts * BlocksPerPart;
            blocks = ArrayPool<Block>.Shared.Rent(capacity);
        }

        public bool IsPoisoned { get; private set; }

        public void Add(ReadOnlySpan<float> interleaved, int channels, int rate, DecodePipeline source,
                        Demuxers.DemuxerTrackInfo track)
        {
            if (firstRate == 0)
                firstRate = rate;
            double step = firstRate / (double)rate;

            while (!interleaved.IsEmpty)
            {
                int frames = Math.Min(interleaved.Length / channels, (int)Math.Ceiling((length - filled) / step));
                Measure(interleaved[..(frames * channels)]);
                interleaved = interleaved[(frames * channels)..];
                filled += frames * step;

                // More than one where the rate has gone down and a frame is longer than a block.
                while (filled >= length)
                {
                    filled -= length;
                    blocks[complete++] = open;
                    if (filled < length)
                        open = default;
                    if (complete == capacity)
                        Halve();
                }
            }
        }

        private void Halve()
        {
            for (int i = 0; i < capacity / 2; i++)
            {
                blocks[i] = blocks[2 * i];
                blocks[i].Add(blocks[(2 * i) + 1]);
            }
            complete = capacity / 2;
            length *= 2;
        }

        private void Measure(ReadOnlySpan<float> samples)
        {
            float peak = 0;
            float energy = 0;
            int at = 0;
            if (samples.Length >= Vector<float>.Count)
            {
                Vector<float> highest = Vector<float>.Zero, sum = Vector<float>.Zero;
                foreach (Vector<float> v in MemoryMarshal.Cast<float, Vector<float>>(samples))
                {
                    highest = Vector.Max(highest, Vector.Abs(v));
                    sum += v * v;
                }
                at = samples.Length / Vector<float>.Count * Vector<float>.Count;
                energy = Vector.Sum(sum);
                for (int i = 0; i < Vector<float>.Count; i++)
                    peak = Math.Max(peak, highest[i]);
            }

            for (; at < samples.Length; at++)
            {
                peak = Math.Max(peak, Math.Abs(samples[at]));
                energy += samples[at] * samples[at];
            }

            if (float.IsFinite(energy))
            {
                open.Add(new Block { Energy = energy, Values = samples.Length, Peak = peak });
                return;
            }

            // Something here is not a number, or beyond all measure: leave that out and say so.
            IsPoisoned = true;
            foreach (float sample in samples)
            {
                if (Math.Abs(sample) < 1e6f)
                    open.Add(new Block { Energy = (double)sample * sample, Values = 1, Peak = Math.Abs(sample) });
            }
        }

        public (float[] Peak, float[] Rms) Result()
        {
            if (open.Values > 0)
                blocks[complete++] = open;

            var peak = new float[parts];
            var rms = new float[parts];
            for (int i = 0; i < parts; i++)
            {
                int from = (int)((long)i * complete / parts);
                int to = Math.Max(from + 1, (int)((i + 1L) * complete / parts));
                Block all = default;
                for (int b = from; b < to; b++)
                    all.Add(blocks[b]);
                peak[i] = all.Peak;
                rms[i] = all.Values > 0 ? (float)Math.Sqrt(all.Energy / all.Values) : 0;
            }
            return (peak, rms);
        }

        public void Dispose() => ArrayPool<Block>.Shared.Return(blocks);
    }
}
