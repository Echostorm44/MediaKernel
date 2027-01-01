using System.Runtime.ExceptionServices;
using MediaKernel.Core.AudioResampling.Swr;
using MediaKernel.Core.Codecs.Audio;
using MediaKernel.Core.Demuxers;

namespace MediaKernel.Core.Audio;

/// <summary>What samples are.</summary>
/// <param name="SampleRate">Samples per second and channel.</param>
/// <param name="Channels">How many channels are interleaved.</param>
/// <param name="ChannelMask">
/// Which speakers they are for, in their order, as the bits of WAVEFORMATEXTENSIBLE.
/// </param>
public readonly record struct SoundtrackFormat(int SampleRate, int Channels, ulong ChannelMask);

/// <summary>Takes the sound of a file piece by piece.</summary>
/// <param name="samples">
/// Interleaved samples, full scale at 1. They are only there until the call returns.
/// </param>
/// <param name="format">What they are.</param>
public delegate void SoundtrackReceiver(ReadOnlySpan<float> samples, SoundtrackFormat format);

/// <summary>Which soundtrack to decode, and into what.</summary>
public sealed record SoundtrackOptions
{
    /// <summary>16 kHz and one channel, which is what speech recognition takes.</summary>
    public static SoundtrackOptions Speech { get; } = new() { SampleRate = 16000, Channels = 1 };

    /// <summary>Which of the file's audio tracks, counted from 0 in the order the file lists them.</summary>
    public int AudioTrack { get; init; }

    /// <summary>The sample rate wanted, or 0 for the file's own.</summary>
    public int SampleRate { get; init; }

    /// <summary>
    /// 1 or 2 to have the sound mixed to that many channels, or 0 for the file's own. More than
    /// that are mixed by the usual matrix, lowered so that nothing can clip.
    /// </summary>
    public int Channels { get; init; }
}

/// <summary>How decoding a soundtrack went.</summary>
public sealed record SoundtrackResult
{
    /// <summary>
    /// <see cref="AudioLoudnessEnding.Whole"/> if all of the sound was delivered. Otherwise what
    /// was delivered is what could be read, which for <see cref="AudioLoudnessEnding.NoAudio"/>
    /// and <see cref="AudioLoudnessEnding.Unsupported"/> is nothing.
    /// </summary>
    public AudioLoudnessEnding Ending { get; init; }

    /// <summary>What was wrong, in English and for a log, or null.</summary>
    public string? Reason { get; init; }

    /// <summary>
    /// Whether the file says where its sound ends. Where it does not, as in a transport stream,
    /// one that was cut off cannot be told from one that is whole.
    /// </summary>
    public bool EndIsKnown { get; init; }

    /// <summary>The name of the format the track is in, such as "aac", or null without a track.</summary>
    public string? Codec { get; init; }

    /// <summary>What the track itself is, before any change that was asked for.</summary>
    public SoundtrackFormat Source { get; init; }

    /// <summary>How long the sound is.</summary>
    public TimeSpan Length { get; init; }

    /// <summary>Samples delivered, per channel.</summary>
    public long SamplesDelivered { get; init; }
}

/// <summary>
/// Decodes one soundtrack of an audio or video file from beginning to end, without decoding the
/// pictures and without keeping the sound in memory.
/// </summary>
/// <remarks>
/// <para>
/// The samples are those a player presents: the encoder's padding and what an edit list leaves out
/// are gone. With <see cref="SoundtrackOptions.Speech"/> and <see cref="ToPcm16"/> they are what
/// <c>ffmpeg -vn -ar 16000 -ac 1 -c:a pcm_s16le</c> writes, to within its rounding.
/// </para>
/// <para>
/// The file is opened so that other programs may read, write, rename and delete it meanwhile, and
/// it is closed before the call returns or throws. Each call uses one thread.
/// </para>
/// </remarks>
public static class Soundtrack
{
    /// <summary>Decodes a soundtrack.</summary>
    /// <param name="path">The file.</param>
    /// <param name="receiver">
    /// Called for each piece in turn, on the thread that decodes. What it throws comes out of this
    /// call and ends the decoding.
    /// </param>
    /// <param name="options">Which track and into what, or null for the first one as it is.</param>
    /// <param name="progress">
    /// Told how much of the file is done, from 0 to 1, at most a hundred times or so. It reaches 1
    /// only when the sound is whole.
    /// </param>
    /// <param name="cancellationToken">Stops the decoding, usually within a few milliseconds.</param>
    /// <returns>
    /// How it ended. A file without sound, in an unsupported format or damaged is a result and not
    /// an exception.
    /// </returns>
    /// <exception cref="IOException">The file is missing or could not be read from the disk.</exception>
    /// <exception cref="UnauthorizedAccessException">The file may not be opened.</exception>
    /// <exception cref="OperationCanceledException">The decoding was cancelled.</exception>
    public static Task<SoundtrackResult> DecodeAsync(
        string path, SoundtrackReceiver receiver, SoundtrackOptions? options = null,
        IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(receiver);
        options ??= new SoundtrackOptions();
        ArgumentOutOfRangeException.ThrowIfNegative(options.AudioTrack);
        ArgumentOutOfRangeException.ThrowIfNegative(options.Channels);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(options.Channels, 2);
        ArgumentOutOfRangeException.ThrowIfNegative(options.SampleRate);
        if (options.SampleRate is > 0 and (< 1000 or > 768_000))
            throw new ArgumentOutOfRangeException(nameof(options), options.SampleRate, "The sample rate must be from 1000 to 768000.");

        return Task.Run(() => Decode(path, receiver, options, progress, cancellationToken), cancellationToken);
    }

    /// <summary>Rounds samples to 16 bits as FFmpeg does, clipping what is beyond full scale.</summary>
    /// <exception cref="ArgumentException">The target is shorter than the samples.</exception>
    public static void ToPcm16(ReadOnlySpan<float> samples, Span<short> pcm)
    {
        if (pcm.Length < samples.Length)
            throw new ArgumentException("There is less room than there are samples.", nameof(pcm));

        for (int i = 0; i < samples.Length; i++)
            pcm[i] = (short)Math.Clamp(MathF.Round(samples[i] * 32768f), -32768f, 32767f);
    }

    private static SoundtrackResult Decode(string path, SoundtrackReceiver receiver, SoundtrackOptions options,
                                           IProgress<double>? progress, CancellationToken cancellation)
    {
        var sink = new Sink(receiver, options);
        WholeFileOutcome outcome = WholeFileDecode.Run(path, sink, progress, cancellation, options.AudioTrack);
        sink.Finish();

        return new SoundtrackResult
        {
            Ending = outcome.Ending,
            Reason = outcome.Reason,
            EndIsKnown = outcome.EndIsKnown,
            Codec = outcome.Track is { } track ? DecodePipeline.CodecName(track) : null,
            Source = sink.Source,
            Length = TimeSpan.FromSeconds(outcome.Seconds),
            SamplesDelivered = sink.Delivered,
        };
    }

    /// <summary>Mixes and resamples what was asked for, and passes it on.</summary>
    private sealed class Sink(SoundtrackReceiver receiver, SoundtrackOptions options) : IPartialSink
    {
        private SoundtrackFormat source, target;
        private SwrRematrixContext? mixer;
        private AudioMixLevels? mixLevels;
        private SwrResampler? resampler;
        private float[][] planes = [], mixed = [], resampled = [];
        private float[] interleaved = [];
        private ExceptionDispatchInfo? thrown;

        /// <summary>What the sound was at its beginning.</summary>
        public SoundtrackFormat Source { get; private set; }

        public long Delivered { get; private set; }

        public bool IsPoisoned { get; private set; }

        /// <summary>Whether the receiver has thrown, which is no fault of the file's.</summary>
        public bool IsDone => thrown is not null;

        public long StartAt(int rate, bool exact) => 0;

        public void Add(ReadOnlySpan<float> samples, int channels, int rate, DecodePipeline pipeline, DemuxerTrackInfo track)
        {
            ulong mask = pipeline.AudioChannelMask;
            if (System.Numerics.BitOperations.PopCount(mask) != channels)
                mask = ChannelRoles.LayoutOf(track, channels);

            // A broadcast goes from stereo to 5.1 and back between programmes.
            var format = new SoundtrackFormat(rate, channels, mask);
            if (format != source)
                Begin(format);

            // The stream can say how it wants to be mixed, and can change its mind.
            if (target.ChannelMask != format.ChannelMask && (mixer is null || pipeline.AudioMixLevels != mixLevels))
            {
                mixLevels = pipeline.AudioMixLevels;
                mixer = AudioMixLevels.Mixer(format.ChannelMask, target.ChannelMask, mixLevels);
            }

            foreach (float value in samples)
                IsPoisoned |= !float.IsFinite(value);

            if (mixer is null && resampler is null)
            {
                Deliver(samples);
                return;
            }

            int count = samples.Length / channels;
            Fit(ref planes, channels, count);
            for (int ch = 0; ch < channels; ch++)
            {
                float[] plane = planes[ch];
                for (int i = 0; i < count; i++)
                    plane[i] = samples[(i * channels) + ch];
            }

            float[][] ready = planes;
            if (mixer is not null)
            {
                Fit(ref mixed, target.Channels, count);
                mixer.Apply(mixed, planes, count);
                ready = mixed;
            }

            if (resampler is null)
            {
                Interleave(ready, count);
                return;
            }

            int room = (int)Math.Min(int.MaxValue / 8, resampler.GetOutSamples(count) + 64);
            Fit(ref resampled, target.Channels, room);
            Interleave(resampled, resampler.Resample(resampled, room, ready, 0, count));
        }

        private void Begin(SoundtrackFormat format)
        {
            Drain();

            if (source.Channels == 0)
                Source = format;
            source = format;

            int channels = options.Channels == 0 ? format.Channels : options.Channels;
            int rate = options.SampleRate == 0 ? format.SampleRate : options.SampleRate;
            ulong mask = options.Channels switch
            {
                0 => format.ChannelMask,
                1 => SwrChannelLayout.LayoutMono,
                _ => SwrChannelLayout.LayoutStereo,
            };
            target = new SoundtrackFormat(rate, channels, mask);
            planes = mixed = resampled = [];

            mixer = null;
            resampler = rate == format.SampleRate ? null : new SwrResampler(rate, format.SampleRate, channels);
        }

        /// <summary>What the resampler still holds.</summary>
        private void Drain()
        {
            if (resampler is null)
                return;

            Fit(ref resampled, target.Channels, 8192);
            while (!IsDone && resampler.Flush(resampled, 8192) is > 0 and var got)
                Interleave(resampled, got);
        }

        /// <summary>The end of the sound.</summary>
        public void Finish()
        {
            Drain();
            thrown?.Throw();
        }

        private void Interleave(float[][] from, int count)
        {
            int channels = target.Channels;
            if (channels == 1)
            {
                Deliver(from[0].AsSpan(0, count));
                return;
            }

            if (interleaved.Length < count * channels)
                interleaved = new float[count * channels * 2];
            for (int ch = 0; ch < channels; ch++)
            {
                float[] plane = from[ch];
                for (int i = 0; i < count; i++)
                    interleaved[(i * channels) + ch] = plane[i];
            }
            Deliver(interleaved.AsSpan(0, count * channels));
        }

        private void Deliver(ReadOnlySpan<float> samples)
        {
            if (samples.IsEmpty || IsDone)
                return;

            // Kept apart, because what is thrown while decoding is taken for a damaged file.
            try
            {
                receiver(samples, target);
            }
            catch (Exception e)
            {
                thrown = ExceptionDispatchInfo.Capture(e);
                return;
            }

            Delivered += samples.Length / target.Channels;
        }

        private static void Fit(ref float[][] planes, int channels, int count)
        {
            if (planes.Length == channels && planes[0].Length >= count)
                return;
            planes = new float[channels][];
            for (int ch = 0; ch < channels; ch++)
                planes[ch] = new float[count * 2];
        }
    }
}
