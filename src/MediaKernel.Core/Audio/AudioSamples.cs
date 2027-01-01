namespace MediaKernel.Core.Audio;

/// <summary>A run of a file's samples.</summary>
public sealed record AudioSamplesResult
{
    /// <summary>The samples, channel after channel for each moment. A lossy file can go past 1.</summary>
    public float[] Samples { get; init; } = [];

    public int Channels { get; init; }

    public int SampleRate { get; init; }

    /// <summary>
    /// The first sample returned, counted per channel from the first one a player presents, as in
    /// <see cref="LosslessTrimRequest"/>.
    /// </summary>
    public long First { get; init; }

    /// <summary>How many are returned, per channel: fewer than were asked for where the file ends.</summary>
    public int Count => Channels > 0 ? Samples.Length / Channels : 0;

    /// <summary>
    /// Whether the file was decoded from its beginning to get here, so that a run late in a long
    /// file took as long as everything before it.
    /// </summary>
    public bool ReadFromTheStart { get; init; }

    /// <summary>
    /// How the reading ended. <see cref="AudioLoudnessEnding.Whole"/> when the samples are what the
    /// file holds there, which says nothing about the rest of the file.
    /// </summary>
    public AudioLoudnessEnding Ending { get; init; }

    /// <summary>What was wrong, in English and for a log, or null.</summary>
    public string? Reason { get; init; }
}

/// <summary>
/// Reads the exact samples of a short part of a file: those a whole decode of it gives there.
/// </summary>
/// <remarks>
/// <para>
/// WAV, FLAC, ALAC, MP3 and Vorbis are entered shortly before the place. AAC and Opus are decoded
/// from the beginning, because what comes out of them depends a little on all that came before:
/// AAC draws its noise from one long sequence, and Opus never quite forgets.
/// </para>
/// <para>
/// The file is opened so that other programs may read, write, rename and delete it meanwhile, and
/// it is closed before the call returns or throws. Each call uses one thread.
/// </para>
/// </remarks>
public static class AudioSamples
{
    /// <summary>The most samples, over all channels, that one call returns.</summary>
    public const int MaximumValues = 64 * 1024 * 1024;

    /// <summary>Reads by sample number.</summary>
    /// <param name="path">The file.</param>
    /// <param name="first">The first sample wanted, per channel; 0 is the first one a player presents.</param>
    /// <param name="count">How many, per channel.</param>
    /// <param name="cancellationToken">Stops the reading, usually within a few milliseconds.</param>
    /// <returns>
    /// The samples. Past the end of the file there are none, which is not an error; a file that is
    /// damaged or cannot be decoded is a result and not an exception.
    /// </returns>
    /// <exception cref="IOException">The file is missing or could not be read from the disk.</exception>
    /// <exception cref="UnauthorizedAccessException">The file may not be opened.</exception>
    /// <exception cref="OperationCanceledException">The reading was cancelled.</exception>
    public static Task<AudioSamplesResult> ReadAsync(
        string path, long first, int count, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentOutOfRangeException.ThrowIfNegative(first);
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        return Task.Run(() => Read(path, _ => (first, count), cancellationToken), cancellationToken);
    }

    /// <summary>Reads by time, from the sample nearest to it.</summary>
    /// <inheritdoc cref="ReadAsync(string, long, int, CancellationToken)"/>
    public static Task<AudioSamplesResult> ReadAsync(
        string path, TimeSpan start, TimeSpan length, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentOutOfRangeException.ThrowIfLessThan(start, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(length, TimeSpan.Zero);
        return Task.Run(() => Read(path, Range, cancellationToken), cancellationToken);

        (long, int) Range(int rate) =>
            ((long)Math.Round(start.TotalSeconds * rate),
             (int)Math.Clamp(Math.Round(length.TotalSeconds * rate), 1, int.MaxValue));
    }

    private static AudioSamplesResult Read(string path, Func<int, (long First, int Count)> range,
                                           CancellationToken cancellation)
    {
        var part = new Part(range, mayEnter: true);
        WholeFileOutcome outcome = WholeFileDecode.Run(path, part, null, cancellation);

        // Nothing where something was hoped for, or a stream that is not what the file calls it:
        // the slow way settles it.
        if (part.StartedAt > 0 && !part.IsFull && (part.IsMistaken || part.Values == 0))
        {
            part = new Part(range, mayEnter: false);
            outcome = WholeFileDecode.Run(path, part, null, cancellation);
        }

        bool whole = part.IsFull || outcome.Ending == AudioLoudnessEnding.Whole;
        return new AudioSamplesResult
        {
            Samples = part.Take(),
            Channels = part.Channels,
            SampleRate = part.Rate,
            First = part.First,
            ReadFromTheStart = part.StartedAt == 0,
            Ending = whole ? AudioLoudnessEnding.Whole : outcome.Ending,
            Reason = whole ? null : outcome.Reason,
        };
    }

    /// <summary>Keeps the samples asked for and has the decoding stop after them.</summary>
    private sealed class Part(Func<int, (long First, int Count)> range, bool mayEnter) : IPartialSink
    {
        /// <summary>
        /// How far before the place to enter. Every format allowed to is itself again after one or
        /// two of its frames, and the longest of those is 4,608 samples.
        /// </summary>
        private const int RunUp = 8192;

        private float[] samples = [];
        private long position;
        private long end;
        private int assumedRate;

        public int Channels { get; private set; }
        public int Rate { get; private set; }
        public long First { get; private set; }
        public int Values { get; private set; }
        public long StartedAt { get; private set; }

        /// <summary>Whether the sound turned out to have another rate than the file stated.</summary>
        public bool IsMistaken { get; private set; }

        public bool IsFull { get; private set; }
        public bool IsDone => IsFull || IsMistaken;
        public bool IsPoisoned { get; private set; }

        public long StartAt(int rate, bool exact)
        {
            if (!mayEnter || !exact || rate <= 0)
                return 0;

            assumedRate = rate;
            StartedAt = position = Math.Max(0, range(rate).First - RunUp);
            return StartedAt;
        }

        public void Add(ReadOnlySpan<float> interleaved, int channels, int rate, DecodePipeline source,
                        Demuxers.DemuxerTrackInfo track)
        {
            if (Rate == 0)
            {
                (First, int count) = range(rate);
                (Rate, Channels, end) = (rate, channels, First + count);
                IsMistaken = StartedAt > 0 && rate != assumedRate;
                if (!IsMistaken && (long)count * channels > MaximumValues)
                    throw new ArgumentOutOfRangeException(nameof(count), count, $"At most {MaximumValues} values are read at once.");
            }

            if (IsDone)
                return;

            if (rate != Rate || channels != Channels)
                throw new InvalidDataException($"The sound changes from {Channels} channels at {Rate} Hz to {channels} at {rate}.");

            int frames = interleaved.Length / channels;
            long from = Math.Max(First, position), to = Math.Min(end, position + frames);
            if (from < to)
            {
                ReadOnlySpan<float> wanted = interleaved[(int)((from - position) * channels)..(int)((to - position) * channels)];
                if (Values + wanted.Length > samples.Length)
                {
                    long most = (end - First) * channels;
                    Array.Resize(ref samples, (int)Math.Min(most, Math.Max(samples.Length * 2L, Values + wanted.Length)));
                }
                wanted.CopyTo(samples.AsSpan(Values));
                Values += wanted.Length;
                foreach (float sample in wanted)
                    IsPoisoned |= !float.IsFinite(sample);
            }

            position += frames;
            IsFull = position >= end;
        }

        public float[] Take() => samples.Length == Values ? samples : samples[..Values];
    }
}
