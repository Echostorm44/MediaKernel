namespace MediaKernel.Core.Audio;

/// <summary>How the measurement of a file ended.</summary>
public enum AudioLoudnessEnding
{
    /// <summary>The file was decoded to its end.</summary>
    Whole = 0,

    /// <summary>The file stops before the sound it says it holds, as an interrupted copy does.</summary>
    CutShort,

    /// <summary>Decoding failed part of the way, or part of the sound did not come out.</summary>
    Damaged,

    /// <summary>The file is not in a format that can be decoded here. There are no figures.</summary>
    Unsupported,

    /// <summary>The file was read, and there is no sound in it. There are no figures.</summary>
    NoAudio,
}

/// <summary>What to measure besides loudness.</summary>
public sealed class AudioLoudnessOptions
{
    /// <summary>
    /// Whether to measure true peak, which takes about half of the measuring time. On by default.
    /// </summary>
    public bool MeasureTruePeak { get; init; } = true;
}

/// <summary>
/// The loudness of one file. The figures are of the sound as it is played: at the file's own
/// rate, with the encoder's padding and what an edit list leaves out already gone.
/// </summary>
public sealed record AudioLoudnessResult
{
    /// <summary>
    /// Integrated loudness in LUFS, or null when no 400 ms of the file was above −70 LUFS, which
    /// is silence or a file shorter than that.
    /// </summary>
    public double? IntegratedLoudness { get; init; }

    /// <summary>
    /// Loudness range in LU, or null when there was nothing to measure one from. It is made of
    /// 3-second blocks, so a file shorter than that has none.
    /// </summary>
    public double? LoudnessRange { get; init; }

    /// <summary>True peak in dBTP, or null when it was not measured or every sample is zero.</summary>
    public double? TruePeak { get; init; }

    /// <summary>Sample peak in dBFS, or null when every sample is zero.</summary>
    public double? SamplePeak { get; init; }

    /// <summary>
    /// Samples per channel that came out, counted. This is the exact length of a file whose
    /// <see cref="Ending"/> is <see cref="AudioLoudnessEnding.Whole"/>.
    /// </summary>
    public long SamplesPerChannel { get; init; }

    /// <summary>The rate <see cref="SamplesPerChannel"/> is counted at, in Hz.</summary>
    public int SampleRate { get; init; }

    /// <summary>Channels in the decoded sound.</summary>
    public int Channels { get; init; }

    /// <summary><see cref="SamplesPerChannel"/> as a time.</summary>
    public TimeSpan Duration => SampleRate > 0
        ? TimeSpan.FromTicks((long)(SamplesPerChannel * (double)TimeSpan.TicksPerSecond / SampleRate))
        : TimeSpan.Zero;

    /// <summary>
    /// How the measurement ended. For anything but <see cref="AudioLoudnessEnding.Whole"/> the
    /// figures, where there are any, are of the part that could be decoded.
    /// </summary>
    public AudioLoudnessEnding Ending { get; init; }

    /// <summary>What was wrong, in English and for a log, or null for a whole file.</summary>
    public string? Reason { get; init; }

    /// <summary>
    /// Whether the file says how long it is, so that a missing end would have been noticed. False
    /// for an MP3 without a length header, for raw AAC, AC-3, DTS and Shorten, and for MPEG program
    /// and transport streams: one of those that was cut looks like a shorter one, and is reported
    /// as whole.
    /// </summary>
    public bool EndIsKnown { get; init; }

    /// <summary>Whether the figures are of the whole file.</summary>
    public bool IsWhole => Ending == AudioLoudnessEnding.Whole;

    internal Ebur128Blocks[] Blocks { get; init; } = [];
}

/// <summary>The loudness of several files played one after another, such as an album.</summary>
public sealed record AudioLoudnessSummary
{
    /// <summary>Integrated loudness in LUFS, or null when nothing in any file passed the gate.</summary>
    public double? IntegratedLoudness { get; init; }

    /// <summary>Loudness range in LU, or null when there was nothing to measure one from.</summary>
    public double? LoudnessRange { get; init; }

    /// <summary>The highest true peak in dBTP, or null when a file with sound in it has none.</summary>
    public double? TruePeak { get; init; }

    /// <summary>The highest sample peak in dBFS, or null when every sample is zero.</summary>
    public double? SamplePeak { get; init; }
}

/// <summary>
/// Measures how loud a file is, by EBU R128, decoding it once from beginning to end.
/// </summary>
/// <remarks>
/// <para>
/// Nothing is kept but the meter, so an audiobook of twenty hours takes no more memory than a song.
/// Each call uses one thread and shares nothing with another, so several files can be measured side
/// by side, and one while another plays. The file is opened so that other programs may read, write,
/// rename and delete it meanwhile, and it is closed before the call returns or throws.
/// </para>
/// <para>
/// Gains stored in the sound itself are part of what is measured: the output gain in an Opus header,
/// and what a tool such as MP3Gain writes into the frames. Gains in tags are not applied.
/// </para>
/// </remarks>
public static class AudioLoudness
{
    /// <summary>Measures one file.</summary>
    /// <param name="path">The file.</param>
    /// <param name="options">What to measure, or null for everything.</param>
    /// <param name="progress">
    /// Told how much is done, from 0 to 1, about a hundred times over a file. Called on the
    /// measuring thread unless it is a <see cref="Progress{T}"/>, which posts to where it was made.
    /// </param>
    /// <param name="cancellationToken">Stops the measurement, usually within a few milliseconds.</param>
    /// <returns>
    /// The figures and how the measurement ended. A file that is damaged or cannot be decoded is a
    /// result and not an exception.
    /// </returns>
    /// <exception cref="IOException">The file is missing or could not be read from the disk.</exception>
    /// <exception cref="UnauthorizedAccessException">The file may not be opened.</exception>
    /// <exception cref="OperationCanceledException">The measurement was cancelled.</exception>
    public static Task<AudioLoudnessResult> MeasureAsync(
        string path, AudioLoudnessOptions? options = null, IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        return Task.Run(() => Measure(path, options ?? new(), progress, cancellationToken), cancellationToken);
    }

    /// <summary>
    /// The loudness of several measured files as one long one. It is worked out from the blocks each
    /// measurement counted, so nothing is decoded again, and it is not an average: a quiet song
    /// among loud ones can fall below the gate, as it would in the album played through.
    /// </summary>
    /// <remarks>
    /// The files that have no figures add nothing. Whether an album with a damaged song in it should
    /// have a figure at all is for the caller to say, from <see cref="AudioLoudnessResult.IsWhole"/>.
    /// </remarks>
    public static AudioLoudnessSummary Combine(IEnumerable<AudioLoudnessResult> files)
    {
        ArgumentNullException.ThrowIfNull(files);

        AudioLoudnessResult[] all = [.. files];
        (double? integrated, double? range) = Ebur128.Pool(all.SelectMany(f => f.Blocks));
        bool missingTruePeak = all.Any(f => f.SamplePeak is not null && f.TruePeak is null);

        return new AudioLoudnessSummary
        {
            IntegratedLoudness = integrated,
            LoudnessRange = range,
            TruePeak = missingTruePeak ? null : all.Max(f => f.TruePeak),
            SamplePeak = all.Max(f => f.SamplePeak),
        };
    }

    private static AudioLoudnessResult Measure(
        string path, AudioLoudnessOptions options, IProgress<double>? progress, CancellationToken cancellation)
    {
        using var meters = new Meters(options.MeasureTruePeak);
        WholeFileOutcome outcome = WholeFileDecode.Run(path, meters, progress, cancellation);
        AudioLoudnessResult figures = outcome.Track is { } track ? meters.Result(track, outcome) : new();
        return figures with { Ending = outcome.Ending, Reason = outcome.Reason, EndIsKnown = outcome.EndIsKnown };
    }

    /// <summary>
    /// The meter, and the ones before it where a file changes its rate or channels on the way: a
    /// meter's filters are made for one rate, so a change starts another and the blocks are pooled.
    /// </summary>
    private sealed class Meters(bool measureTruePeak) : IWholeFileSink, IDisposable
    {
        private readonly List<Ebur128> meters = [];
        private Ebur128? current;
        private int channels, rate;
        private ulong mask;

        public bool IsPoisoned => meters.Exists(m => m.IsPoisoned);

        public void Add(ReadOnlySpan<float> samples, int channels, int rate, DecodePipeline source,
                        Demuxers.DemuxerTrackInfo track)
        {
            ulong mask = source.AudioChannelMask;
            if (current is null || channels != this.channels || rate != this.rate || mask != this.mask)
            {
                (this.channels, this.rate, this.mask) = (channels, rate, mask);
                current = new Ebur128(rate, channels, ChannelRoles.For(track.CodecId, channels, mask, track), measureTruePeak);
                meters.Add(current);
            }

            current.Add(samples);
        }

        public AudioLoudnessResult Result(Demuxers.DemuxerTrackInfo track, WholeFileOutcome outcome)
        {
            if (current is null)
                return new AudioLoudnessResult { SampleRate = track.SampleRate, Channels = track.ChannelCount };

            foreach (Ebur128 meter in meters)
                meter.Flush();

            Ebur128Blocks[] blocks = IsPoisoned ? [] : [.. meters.Select(m => m.Blocks())];
            (double? integrated, double? range) = Ebur128.Pool(blocks);
            bool oneRate = meters.Count == 1;

            return new AudioLoudnessResult
            {
                IntegratedLoudness = integrated,
                LoudnessRange = range,
                TruePeak = measureTruePeak ? Decibels(meters.Max(m => m.TruePeak)) : null,
                SamplePeak = Decibels(meters.Max(m => m.SamplePeak)),
                // Counted at the last rate throughout, where a file has more than one.
                SamplesPerChannel = oneRate ? outcome.Samples : (long)Math.Round(outcome.Seconds * rate),
                SampleRate = rate,
                Channels = channels,
                Blocks = blocks,
            };
        }

        private static double? Decibels(double linear) =>
            linear > 0 && double.IsFinite(linear) ? 20 * Math.Log10(linear) : null;

        public void Dispose() => meters.ForEach(m => m.Dispose());
    }
}
