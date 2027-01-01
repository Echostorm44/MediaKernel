// Turns one audio file into another of a different format, at a new path, and says what it cost.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaKernel.Core.Metadata;
using MediaKernel.Core.Ripping;

namespace MediaKernel.Core.Audio;

/// <summary>What to make of a file. Everything but the format can be left to the converter.</summary>
public sealed record AudioConversionOptions
{
    /// <summary>The format to make. AAC and ALAC go into an .m4a, Opus into an .opus.</summary>
    public required Ripping.AudioFormat Format { get; init; }

    /// <summary>
    /// Kilobits a second for MP3, AAC and Opus, or 0 for a good one: 256 for MP3 and AAC, 160 for
    /// Opus, half that for mono. MP3 takes the nearest its format has.
    /// </summary>
    public int BitrateKbps { get; init; }

    /// <summary>
    /// The sample rate wanted, or 0 for the source's where the format has it. Opus is always 48 kHz;
    /// MP3 and AAC go no higher than that unless told to.
    /// </summary>
    public int SampleRate { get; init; }

    /// <summary>1 or 2 to mix down to that, or 0 for the source's channels where the format has them.</summary>
    public int Channels { get; init; }

    /// <summary>
    /// 16 or 24, or 32 for floating point in a WAV, or 0 for the source's. Means nothing to MP3,
    /// AAC and Opus, which are given all the source has.
    /// </summary>
    public int BitsPerSample { get; init; }

    /// <summary>Where to begin, for a track that is played from somewhere else than its start.</summary>
    public TimeSpan? Start { get; init; }

    /// <summary>Where to end, or null for the end of the file.</summary>
    public TimeSpan? End { get; init; }

    /// <summary>Whether tags, pictures, ratings, lyrics, chapters and loudness figures go along.</summary>
    public bool CarryTags { get; init; } = true;

    /// <summary>
    /// Whether to convert what can be decoded of a damaged or cut short file. Without it such a
    /// source is refused, since the copy would look whole.
    /// </summary>
    public bool AcceptDamagedSource { get; init; }

    /// <summary>0 to 8: how hard to try for a small FLAC. The sound is the same.</summary>
    public int FlacCompressionLevel { get; init; } = 5;
}

/// <summary>How sound is stored, on one side of a conversion.</summary>
/// <param name="Codec">The decoder's name for the source's format, the encoder's for the result's.</param>
/// <param name="SampleRate">In hertz.</param>
/// <param name="Channels">How many.</param>
/// <param name="BitsPerSample">Bits per sample, or 0 for a format that does not store samples.</param>
/// <param name="IsFloat">Whether the samples are floating point.</param>
/// <param name="BitrateKbps">What the encoder is asked for, or 0 where there is nothing to ask.</param>
public readonly record struct AudioShape(string Codec, int SampleRate, int Channels, int BitsPerSample,
                                         bool IsFloat = false, int BitrateKbps = 0);

/// <summary>What a conversion makes of the sound.</summary>
public sealed record AudioConversionPlan(AudioShape Source, AudioShape Target)
{
    /// <summary>Whether the result stores its samples in fewer bits than the source.</summary>
    public bool BitDepthIsReduced => Source.BitsPerSample > 0 && Target.BitsPerSample > 0
                                     && Target.BitsPerSample < Source.BitsPerSample;

    /// <summary>Whether the sound is resampled.</summary>
    public bool SampleRateIsChanged => Target.SampleRate != Source.SampleRate;

    /// <summary>Whether the highest frequencies are left out, the result's sample rate being lower.</summary>
    public bool SampleRateIsReduced => Target.SampleRate < Source.SampleRate;

    /// <summary>Whether channels are mixed together.</summary>
    public bool ChannelsAreReduced => Target.Channels < Source.Channels;

    /// <summary>Whether the result has exactly the samples of the source.</summary>
    public bool IsExact => Target.BitsPerSample > 0 && Source.BitsPerSample > 0 && !BitDepthIsReduced
                           && !SampleRateIsChanged && Target.Channels == Source.Channels;
}

/// <summary>Whether a file can be converted, without converting it.</summary>
/// <param name="WhyNot">Why not, or null when it can.</param>
/// <param name="Plan">What would come of it. Null when it did not get as far as knowing.</param>
public sealed record AudioConversionCheck(string? WhyNot, AudioConversionPlan? Plan)
{
    /// <summary>Whether it can be converted, as far as the beginning of the file tells.</summary>
    public bool CanConvert => WhyNot is null;
}

/// <summary>Something the source had and the result does not.</summary>
/// <param name="What">What it is, such as "chapters" or "tag MOOD".</param>
/// <param name="Why">Why it stayed behind.</param>
public readonly record struct AudioConversionLoss(string What, string Why);

/// <summary>What a conversion came to.</summary>
public sealed record AudioConversionOutcome
{
    /// <summary>Whether the result is there.</summary>
    public bool Converted => RefusedBecause is null;

    /// <summary>Why there is no result, or null when there is one.</summary>
    public string? RefusedBecause { get; init; }

    /// <summary>What was made of the sound. Null when it did not get as far as knowing.</summary>
    public AudioConversionPlan? Plan { get; init; }

    /// <summary>Samples per channel in the result, at the result's rate.</summary>
    public long Samples { get; init; }

    /// <summary>The size of the result.</summary>
    public long BytesWritten { get; init; }

    /// <summary>
    /// Samples that were beyond full scale and had to be cut off there, which only happens to a
    /// result with whole-numbered samples made of a source with floating point or lossy ones.
    /// </summary>
    public long ClippedSamples { get; init; }

    /// <summary>
    /// How decoding the source went. Other than whole only with
    /// <see cref="AudioConversionOptions.AcceptDamagedSource"/>, or where it is the reason.
    /// </summary>
    public AudioLoudnessEnding SourceEnding { get; init; }

    /// <summary>What was wrong with the source, or null.</summary>
    public string? SourceReason { get; init; }

    /// <summary>What the source had beside its sound that the result does not, found by reading the result.</summary>
    public IReadOnlyList<AudioConversionLoss> NotCarried { get; init; } = [];
}

/// <summary>
/// Converts an audio file to FLAC, ALAC, MP3, AAC, Opus or WAV at a new path.
/// </summary>
/// <remarks>
/// <para>
/// The source is only read, and may be played meanwhile. The result is made beside the destination
/// and gets its name when it is complete, tags and all, so that after a refusal, a failure or a
/// cancel there is nothing at the destination.
/// </para>
/// <para>
/// The result decodes to as many samples as the source, or as were asked for: MP3, AAC and Opus
/// state what their encoders put before and after the sound.
/// </para>
/// </remarks>
public static partial class AudioConverter
{
    /// <summary>
    /// Whether a file can be converted and what would come of it. Decodes only its beginning, so a
    /// file that is damaged further on still passes here.
    /// </summary>
    public static Task<AudioConversionCheck> CheckAsync(string source, AudioConversionOptions options,
                                                        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(source);
        ArgumentNullException.ThrowIfNull(options);
        if (!File.Exists(source))
            throw new FileNotFoundException("There is no such file to convert.", source);

        return Task.Run(() => Prepare(source, options, out _, cancellation), cancellation);
    }

    /// <summary>Converts a file.</summary>
    /// <param name="source">The file to convert. Only read.</param>
    /// <param name="destination">
    /// A path where nothing is yet, with an extension that suits the format.
    /// </param>
    /// <param name="options">What to make of it.</param>
    /// <param name="progress">Told how far it is, from 0 to 1. 1 means that the result is there.</param>
    /// <param name="cancellation">Stops it, leaving nothing.</param>
    /// <exception cref="IOException">There is something at the destination, or a disk failed.</exception>
    /// <exception cref="ArgumentException">The options contradict themselves or the extension.</exception>
    /// <exception cref="OperationCanceledException">It was cancelled.</exception>
    public static Task<AudioConversionOutcome> ConvertAsync(
        string source, string destination, AudioConversionOptions options,
        IProgress<double>? progress = null, CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(source);
        ArgumentException.ThrowIfNullOrEmpty(destination);
        ArgumentNullException.ThrowIfNull(options);
        if (!File.Exists(source))
            throw new FileNotFoundException("There is no such file to convert.", source);

        string[] extensions = Extensions(options.Format);
        if (!extensions.Contains(Path.GetExtension(destination), StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException($"{options.Format} goes into {string.Join(" or ", extensions)}, not '{Path.GetFileName(destination)}'.", nameof(destination));
        if (File.Exists(destination) || Directory.Exists(destination))
            throw new IOException($"There is already something at '{destination}'.");

        return Task.Run(() => Convert(source, destination, options, progress, cancellation), cancellation);
    }

    private static string[] Extensions(Ripping.AudioFormat format) => format switch
    {
        Ripping.AudioFormat.Flac => [".flac"],
        Ripping.AudioFormat.Alac or Ripping.AudioFormat.Aac => [".m4a", ".m4b", ".mp4"],
        Ripping.AudioFormat.Mp3 => [".mp3"],
        Ripping.AudioFormat.Opus => [".opus", ".ogg", ".oga"],
        Ripping.AudioFormat.Wav => [".wav"],
        _ => throw new ArgumentException($"There is no encoder for {format} here."),
    };

    private static AudioConversionOutcome Convert(string source, string destination, AudioConversionOptions options,
                                                  IProgress<double>? progress, CancellationToken cancellation)
    {
        AudioConversionCheck check = Prepare(source, options, out Beginning? beginning, cancellation);
        if (check is not { CanConvert: true, Plan: { } plan } || beginning is null)
        {
            return new AudioConversionOutcome
            {
                RefusedBecause = check.WhyNot,
                Plan = check.Plan,
                SourceEnding = beginning?.Ending ?? AudioLoudnessEnding.Whole,
                SourceReason = beginning?.Ending is null or AudioLoudnessEnding.Whole ? null : check.WhyNot,
            };
        }

        Belongings belongings = options.CarryTags
            ? Belongings.Of(source, options, plan, beginning.Duration)
            : new Belongings();

        // With the extension the tag writer goes by.
        string temporary = $"{destination}.{Guid.NewGuid():N}{Extensions(options.Format)[0]}";
        try
        {
            WholeFileOutcome read;
            long samples, clipped;

            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read, 1 << 16))
            {
                output.Write(belongings.BeforeTheSound);
                using var sink = new EncodingSink(output, options, plan, belongings.UserData,
                                                  beginning.Duration, progress, cancellation);
                try
                {
                    read = WholeFileDecode.Run(source, sink, sink.KnowsHowFar ? null : new Below(progress), cancellation);
                }
                catch (RefusalException refusal)
                {
                    return new AudioConversionOutcome { RefusedBecause = refusal.Message, Plan = plan };
                }

                bool isWhole = read.Ending == AudioLoudnessEnding.Whole;
                string? why = sink.SamplesIn == 0
                    ? read.Ending is AudioLoudnessEnding.Whole or AudioLoudnessEnding.NoAudio
                        ? "There is no sound in that part of the file." : read.Reason
                    : isWhole || options.AcceptDamagedSource ? null : read.Reason;
                if (why is not null)
                {
                    return new AudioConversionOutcome
                    {
                        RefusedBecause = why, Plan = plan, SourceEnding = read.Ending, SourceReason = read.Reason,
                    };
                }

                try
                {
                    sink.Finish();
                }
                catch (RefusalException refusal)
                {
                    return new AudioConversionOutcome { RefusedBecause = refusal.Message, Plan = plan };
                }
                (samples, clipped) = (sink.SamplesOut, sink.Clipped);
                output.Flush(flushToDisk: true);
            }

            cancellation.ThrowIfCancellationRequested();
            List<AudioConversionLoss> lost = belongings.PutInto(temporary);
            cancellation.ThrowIfCancellationRequested();

            long bytes = new FileInfo(temporary).Length;
            File.Move(temporary, destination, overwrite: false);
            progress?.Report(1);

            return new AudioConversionOutcome
            {
                Plan = plan,
                Samples = samples,
                BytesWritten = bytes,
                ClippedSamples = clipped,
                SourceEnding = read.Ending,
                SourceReason = read.Reason,
                NotCarried = lost,
            };
        }
        finally
        {
            TemporaryFile.TryDelete(temporary);
        }
    }

    // =============================================================================================
    // What it will be
    // =============================================================================================

    private static AudioConversionCheck Prepare(string source, AudioConversionOptions options,
                                                out Beginning? beginning, CancellationToken cancellation)
    {
        _ = Extensions(options.Format);
        ArgumentOutOfRangeException.ThrowIfNegative(options.BitrateKbps);
        ArgumentOutOfRangeException.ThrowIfNegative(options.SampleRate);
        if (options.Channels is not (0 or 1 or 2))
            throw new ArgumentException($"Sound is mixed down to 1 or 2 channels, not to {options.Channels}.");
        if (options.BitsPerSample is not (0 or 16 or 24 or 32)
            || (options.BitsPerSample == 32 && options.Format != Ripping.AudioFormat.Wav))
            throw new ArgumentException($"{options.Format} is not written with {options.BitsPerSample} bits here.");
        if (options.Start < TimeSpan.Zero || options.End <= (options.Start ?? TimeSpan.Zero))
            throw new ArgumentException("The end has to come after the start, and the start not before the file's.");

        beginning = new Beginning();
        WholeFileOutcome read = WholeFileDecode.Run(source, beginning, null, cancellation);
        beginning.Ending = read.Ending;

        if (beginning.Rate == 0)
            return new(read.Reason ?? "The file has no sound in it.", null);

        AudioShape from = SourceShape(beginning);
        var plan = new AudioConversionPlan(from, TargetShape(from, options));

        if (options.Start is { } start && beginning.Duration > TimeSpan.Zero && start >= beginning.Duration)
            return new($"The file is {beginning.Duration:g} long, and the start is after that.", plan);

        // The encoder is what knows what it takes.
        try
        {
            IAudioEncoder encoder = AudioEncoderFactory.Create(options.Format);
            using var nowhere = new MemoryStream();
            encoder.InitializeAsync(nowhere, Settings(plan.Target, options, null), cancellation).GetAwaiter().GetResult();
            encoder.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        catch (Exception e) when (e is NotSupportedException or ArgumentException or InvalidOperationException)
        {
            return new($"{options.Format} cannot hold this: {e.Message}", plan);
        }

        return new(null, plan);
    }

    private static AudioShape SourceShape(Beginning of)
    {
        string codec = of.Track!.CodecId;
        int bits = of.Track.BitsPerSample;

        if (codec.StartsWith("dsd", StringComparison.Ordinal))
            bits = 24;                      // One bit a sample, of very many; this is what decoding makes of it.
        else if (codec is "mp3" or "mp2" or "mp1" or "aac" or "vorbis" or "opus" or "ac3" or "dts" or "musepack7"
                 or "musepack8" or "gsm" or "gsm_ms" or "wmav1" or "wmav2" or "wmapro" or "wmavoice"
                 || codec.StartsWith("adpcm", StringComparison.Ordinal))
            bits = 0;
        else if (bits == 0)
            bits = 24;                      // Not stated, and too many lose nothing.

        return new AudioShape(codec, of.Rate, of.Channels, bits,
                              codec.StartsWith("pcm_f", StringComparison.Ordinal) || (codec == "wavpack" && of.IsBeyondWhole));
    }

    private static AudioShape TargetShape(AudioShape from, AudioConversionOptions options)
    {
        Ripping.AudioFormat format = options.Format;
        bool lossy = format is Ripping.AudioFormat.Mp3 or Ripping.AudioFormat.Aac or Ripping.AudioFormat.Opus;

        // MP3 and Opus have two channels. A layout with four, seven or eight means something else in
        // an .m4a than elsewhere, so the sound would come out of the wrong loudspeakers.
        bool fits = format switch
        {
            Ripping.AudioFormat.Mp3 or Ripping.AudioFormat.Opus => from.Channels <= 2,
            Ripping.AudioFormat.Aac or Ripping.AudioFormat.Alac => from.Channels is 1 or 2 or 3 or 5 or 6,
            Ripping.AudioFormat.Flac => from.Channels <= 8,
            _ => true,
        };
        int channels = options.Channels > 0 ? Math.Min(options.Channels, from.Channels) : fits ? from.Channels : 2;

        int wanted = options.SampleRate > 0 ? options.SampleRate : from.SampleRate;
        int rate = format switch
        {
            Ripping.AudioFormat.Opus => 48000,
            Ripping.AudioFormat.Mp3 => Nearest(wanted, [8000, 11025, 12000, 16000, 22050, 24000, 32000, 44100, 48000]),
            Ripping.AudioFormat.Aac => Nearest(wanted, options.SampleRate > 48000
                ? [48000, 64000, 88200, 96000]
                : [8000, 11025, 12000, 16000, 22050, 24000, 32000, 44100, 48000]),
            _ => wanted,
        };

        // A lossy source has no bits to keep, and 16 are more than its quality.
        int bits = lossy ? 0
                 : options.BitsPerSample > 0 ? options.BitsPerSample
                 : from.BitsPerSample <= 16 ? 16
                 : from.BitsPerSample > 24 && format == Ripping.AudioFormat.Wav ? 32 : 24;

        int bitrate = 0;
        if (lossy)
        {
            bitrate = options.BitrateKbps > 0 ? options.BitrateKbps
                    : (format == Ripping.AudioFormat.Opus ? 160 : 256) / (channels == 1 ? 2 : 1);
            if (channels > 2 && options.BitrateKbps == 0)
                bitrate = 128 * channels;
            if (format == Ripping.AudioFormat.Mp3)
            {
                int[] rates = rate >= 32000
                    ? [32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320]
                    : [8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160];
                if (rate <= 12000)
                    rates = [8, 16, 24, 32, 40, 48, 56, 64];
                bitrate = rates.MinBy(r => Math.Abs(r - bitrate));
            }
            else if (format == Ripping.AudioFormat.Aac)
            {
                bitrate = Math.Min(bitrate, (int)(6L * rate * channels / 1000));     // 6144 bits a frame and channel.
            }
        }

        string codec = format switch { Ripping.AudioFormat.Wav => bits == 32 ? "pcm_f32le" : $"pcm_s{bits}le",
                                       _ => format.ToString().ToLowerInvariant() };
        return new AudioShape(codec, rate, channels, bits, bits == 32, bitrate);
    }

    /// <summary>
    /// The rate itself if it is there, half or a quarter of it if that is, and otherwise the next
    /// higher, or the highest.
    /// </summary>
    private static int Nearest(int wanted, int[] rates)
    {
        for (int rate = wanted; rate >= 32000 || rate == wanted; rate /= 2)
        {
            if (rates.Contains(rate))
                return rate;
            if (rate % 2 != 0)
                break;
        }
        return rates.Where(r => r >= wanted).DefaultIfEmpty(rates[^1]).Min();
    }

    private static AudioEncoderSettings Settings(AudioShape target, AudioConversionOptions options, byte[]? userData) => new()
    {
        SampleRate = target.SampleRate,
        Channels = target.Channels,
        BitsPerSample = target.BitsPerSample == 0 ? 32 : target.BitsPerSample,
        Bitrate = target.BitrateKbps,
        FlacCompressionLevel = options.FlacCompressionLevel,
        VerbatimMp4Udta = userData,
    };

    /// <summary>A file's real rate and channels, which only its decoder knows, from its first sound.</summary>
    private sealed class Beginning : IPartialSink
    {
        public Demuxers.DemuxerTrackInfo? Track { get; private set; }
        public int Rate { get; private set; }
        public int Channels { get; private set; }
        public TimeSpan Duration { get; private set; }
        public bool IsBeyondWhole { get; private set; }
        public AudioLoudnessEnding Ending { get; set; }
        public bool IsPoisoned => false;
        public bool IsDone => Rate > 0;
        public long StartAt(int rate, bool exact) => 0;

        public void Add(ReadOnlySpan<float> interleaved, int channels, int rate, DecodePipeline source,
                        Demuxers.DemuxerTrackInfo track)
        {
            if (interleaved.Length == 0)
                return;
            (Track, Rate, Channels) = (track, rate, channels);
            Duration = TimeSpan.FromTicks(source.GetProgress().TotalDurationTicks);
            foreach (float value in interleaved)
                IsBeyondWhole |= value * 8388608f != MathF.Round(value * 8388608f);
        }
    }

    /// <summary>Says that the source and the format do not go together, from inside the decoding.</summary>
    private sealed class RefusalException(string why) : IOException(why);

    /// <summary>Leaves the last step of the progress to the caller.</summary>
    private sealed class Below(IProgress<double>? progress) : IProgress<double>
    {
        public void Report(double value) => progress?.Report(Math.Min(value, 0.99));
    }
}
