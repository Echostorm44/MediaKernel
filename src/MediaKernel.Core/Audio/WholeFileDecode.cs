namespace MediaKernel.Core.Audio;

/// <summary>Takes the sound of a file as <see cref="WholeFileDecode"/> decodes it.</summary>
internal interface IWholeFileSink
{
    void Add(ReadOnlySpan<float> interleaved, int channels, int rate, DecodePipeline source,
             Demuxers.DemuxerTrackInfo track);

    /// <summary>Whether any of the samples were not numbers.</summary>
    bool IsPoisoned { get; }
}

/// <summary>A sink that wants only a part of the file.</summary>
internal interface IPartialSink : IWholeFileSink
{
    /// <summary>
    /// Asked once, before anything is decoded: the sample to begin at, or 0 for the beginning.
    /// </summary>
    /// <param name="rate">The sample rate the file states.</param>
    /// <param name="exact">Whether this file gives the same samples when entered part of the way.</param>
    long StartAt(int rate, bool exact);

    /// <summary>Whether it has what it wanted, so that the decoding can stop.</summary>
    bool IsDone { get; }
}

/// <summary>How decoding a file from beginning to end went.</summary>
/// <param name="Track">The track decoded, or null when it did not come to decoding.</param>
/// <param name="Samples">Samples per channel that came out.</param>
/// <param name="Seconds">The same as a time, each part of it at its own rate.</param>
internal readonly record struct WholeFileOutcome(
    AudioLoudnessEnding Ending, string? Reason, bool EndIsKnown = false,
    Demuxers.DemuxerTrackInfo? Track = null, long Samples = 0, double Seconds = 0);

/// <summary>
/// Decodes the sound of a file once from beginning to end, for whoever wants to look at all of it,
/// and says whether that was all of it.
/// </summary>
/// <remarks>
/// The file is opened so that other programs may read, write, rename and delete it meanwhile, and
/// it is closed before the call returns or throws. All of it happens on the calling thread.
/// </remarks>
internal static class WholeFileDecode
{
    /// <summary>How much of a declared length may be missing before the file counts as damaged.</summary>
    /// <remarks>
    /// A length stated in a container is rounded and may count padding. The lossless formats state
    /// the number of samples, and half of one of their frames is already less than the smaller figure.
    /// </remarks>
    private const double RoughTolerance = 1.0, ExactTolerance = 0.02;

    public static WholeFileOutcome Run(
        string path, IWholeFileSink sink, IProgress<double>? progress, CancellationToken cancellation,
        int audioTrack = 0)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read,
                                        FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.SequentialScan);
        using var stream = new WatchedStream(file, cancellation);

        DecodePipeline? pipeline = null;
        try
        {
            try
            {
                pipeline = DecodePipeline.Open(stream, ownsStream: false, new DecodePipelineOptions
                {
                    AudioOnly = true,
                    AudioTrackNumber = audioTrack,
                    DemuxerReadBufferSize = 256 * 1024,
                });
            }
            catch (NotSupportedException refusal)
            {
                cancellation.ThrowIfCancellationRequested();
                return new(AudioLoudnessEnding.Unsupported, refusal.Message);
            }

            if (pipeline.AudioTrack is not { } track)
            {
                return new(AudioLoudnessEnding.NoAudio, audioTrack == 0 ? "The file has no audio track."
                    : $"The file has no audio track number {audioTrack}, counted from 0.");
            }

            if (!pipeline.HasAudioDecoder)
            {
                return new(AudioLoudnessEnding.Unsupported,
                    $"There is no decoder for this file's audio ({track.CodecId}, {track.ChannelCount} channels).", Track: track);
            }

            var report = new Reporter(progress, pipeline.GetProgress().TotalDurationTicks, stream);
            DecodePipeline source = pipeline;
            string? failure = null;
            long samplesOut = 0;
            double seconds = 0;
            var partial = sink as IPartialSink;
            if (partial?.StartAt(track.SampleRate, pipeline.CanBeEnteredExactly) is long first and > 0)
            {
                pipeline.StartAudioAt(first, track.SampleRate);
                seconds = first / (double)track.SampleRate;
            }
            try
            {
                pipeline.RunAudio((samples, channels, rate) =>
                {
                    sink.Add(samples, channels, rate, source, track);
                    samplesOut += samples.Length / channels;
                    seconds += samples.Length / channels / (double)rate;
                    report.At(seconds);
                    if (partial is { IsDone: true })
                        throw new EnoughException();
                }, cancellation);
            }
            catch (EnoughException)
            {
                return new(AudioLoudnessEnding.Whole, null, pipeline.EndIsKnown, track, samplesOut, seconds);
            }
            catch (NotSupportedException refusal) when (samplesOut == 0)
            {
                cancellation.ThrowIfCancellationRequested();
                return new(AudioLoudnessEnding.Unsupported, refusal.Message);
            }
            catch (Exception e) when (IsAboutTheFile(e))
            {
                failure = $"Decoding stopped after {seconds:F1} s: {e.Message}";
            }

            cancellation.ThrowIfCancellationRequested();
            (AudioLoudnessEnding ending, string? reason) = Conclude(pipeline, track, sink, samplesOut, seconds, failure);
            if (ending == AudioLoudnessEnding.Whole)
                progress?.Report(1);
            return new(ending, failure ?? reason, pipeline.EndIsKnown, track, samplesOut, seconds);
        }
        catch (Exception e) when (IsAboutTheFile(e))
        {
            // Opening got as far as knowing the format and no further.
            cancellation.ThrowIfCancellationRequested();
            return new(AudioLoudnessEnding.Damaged, $"The file could not be opened: {e.Message}");
        }
        finally
        {
            pipeline?.Dispose();
        }
    }

    /// <summary>
    /// Whether an exception says something about what is in the file. The rest are the caller's: a
    /// cancellation, a disk that could not be read, a machine out of memory.
    /// </summary>
    private static bool IsAboutTheFile(Exception e) => e is not (OperationCanceledException or OutOfMemoryException
        or UnauthorizedAccessException) && (e is not IOException || e is EndOfStreamException);

    private static (AudioLoudnessEnding Ending, string? Reason) Conclude(
        DecodePipeline pipeline, Demuxers.DemuxerTrackInfo track, IWholeFileSink sink,
        long samples, double seconds, string? failure)
    {
        if (pipeline.EndedShort(track))
        {
            return (AudioLoudnessEnding.CutShort,
                    $"The file ends after {seconds:F1} s of sound, before the end it declares.");
        }

        if (failure is not null)
            return (AudioLoudnessEnding.Damaged, failure);

        if (pipeline.DeclaredAudioLength() is var (declared, exact)
            && declared.TotalSeconds - seconds > (exact ? ExactTolerance : RoughTolerance))
        {
            return (AudioLoudnessEnding.Damaged,
                    $"{seconds:F1} s of sound came out of a file that declares {declared.TotalSeconds:F1} s.");
        }

        if (sink.IsPoisoned)
            return (AudioLoudnessEnding.Damaged, "Some of the samples are not numbers.");

        return samples == 0
            ? (AudioLoudnessEnding.NoAudio, "The file has an audio track with no sound in it.")
            : (AudioLoudnessEnding.Whole, null);
    }

    /// <summary>Leaves the decoding once a sink has what it wanted.</summary>
    private sealed class EnoughException : Exception;

    /// <summary>Tells the caller how far along the file is, in steps worth telling.</summary>
    private sealed class Reporter(IProgress<double>? progress, long totalTicks, Stream stream)
    {
        private double reported;

        public void At(double seconds)
        {
            if (progress is null)
                return;

            // By time where the file states one, since some demuxers read well ahead of the sound.
            double done = totalTicks > 0 ? seconds * TimeSpan.TicksPerSecond / totalTicks
                        : stream.Length > 0 ? stream.Position / (double)stream.Length : 0;
            done = Math.Min(done, 0.999);
            if (done - reported < 0.01)
                return;

            reported = done;
            progress.Report(done);
        }
    }

    /// <summary>
    /// The file, refusing to be read once the caller has cancelled. Opening a file can read a great
    /// deal of it, and nothing on that way looks at a token.
    /// </summary>
    private sealed class WatchedStream(Stream inner, CancellationToken cancellation) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => inner.Length;

        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }

        public override int Read(Span<byte> buffer)
        {
            cancellation.ThrowIfCancellationRequested();
            return inner.Read(buffer);
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int ReadByte()
        {
            cancellation.ThrowIfCancellationRequested();
            return inner.ReadByte();
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            new(Read(buffer.Span));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Task.FromResult(Read(buffer, offset, count));

        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
