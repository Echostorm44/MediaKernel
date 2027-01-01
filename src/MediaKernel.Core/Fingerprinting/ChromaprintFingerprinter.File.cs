// A file's fingerprint, from as much of its beginning as is asked for.

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MediaKernel.Core.Audio;
using MediaKernel.Core.Demuxers;

namespace MediaKernel.Core.Fingerprinting;

/// <summary>A file's fingerprint, and what else a lookup at AcoustID needs.</summary>
public sealed record ChromaprintFileResult
{
    /// <summary>
    /// The fingerprint as AcoustID takes it and fpcalc prints it. Empty when there was no sound, or
    /// too little of it: the shortest that has a fingerprint is about three seconds.
    /// </summary>
    public string Text { get; init; } = "";

    /// <summary>The same as numbers.</summary>
    public uint[] Fingerprint { get; init; } = [];

    /// <summary>
    /// The length of the whole file as it states it, which AcoustID wants in whole seconds beside
    /// the fingerprint. Zero when the file does not state one.
    /// </summary>
    public TimeSpan Duration { get; init; }

    /// <summary>How much sound the fingerprint was made of.</summary>
    public TimeSpan Used { get; init; }

    /// <summary>How decoding went, as far as it was needed: damage after that part is not noticed.</summary>
    public AudioLoudnessEnding Ending { get; init; }

    /// <summary>What was wrong, or null.</summary>
    public string? Reason { get; init; }
}

public static partial class ChromaprintFingerprinter
{
    /// <summary>How much of a file AcoustID expects a fingerprint of, which is what fpcalc takes by default.</summary>
    public static readonly TimeSpan AcoustIdLength = TimeSpan.FromSeconds(120);

    /// <summary>
    /// The fingerprint of a file's beginning. Decodes no more than that, and only reads the file,
    /// which may be played or changed by others meanwhile. Keeps none of the sound, so that a longer
    /// length takes no more memory.
    /// </summary>
    /// <param name="path">Any file whose sound this library decodes.</param>
    /// <param name="length">
    /// How much, up to an hour. <see cref="AcoustIdLength"/> when left out, and a lookup needs that.
    /// </param>
    /// <param name="cancellation">Stops it.</param>
    /// <remarks>
    /// A file that cannot be decoded is not an exception but a result without a fingerprint, or with
    /// that of what could be decoded, whose <see cref="ChromaprintFileResult.Ending"/> says so.
    /// </remarks>
    public static Task<ChromaprintFileResult> ComputeFileAsync(
        string path, TimeSpan? length = null, CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        TimeSpan wanted = length ?? AcoustIdLength;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(wanted, TimeSpan.Zero, nameof(length));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(wanted, TimeSpan.FromHours(1), nameof(length));
        return Task.Run(() => ComputeFile(path, wanted, cancellation), cancellation);
    }

    private static ChromaprintFileResult ComputeFile(string path, TimeSpan length, CancellationToken cancellation)
    {
        var sink = new MonoSink(length);
        WholeFileOutcome outcome = WholeFileDecode.Run(path, sink, null, cancellation);

        uint[] fingerprint = sink.Finish();
        return new ChromaprintFileResult
        {
            Fingerprint = fingerprint,
            Text = fingerprint.Length > 0 ? ChromaprintText.Encode(fingerprint) : "",
            Duration = sink.Duration,
            Used = sink.Rate > 0 ? TimeSpan.FromSeconds(sink.Count / (double)sink.Rate) : TimeSpan.Zero,
            Ending = outcome.Ending,
            Reason = outcome.Reason,
        };
    }

    /// <summary>Hands on the beginning of a file's sound as Chromaprint mixes it: 16 bits, one channel.</summary>
    private sealed class MonoSink(TimeSpan length) : IPartialSink
    {
        private short[] mono = [], block = [];
        private Chain? chain;
        private int wanted, channelsBefore, delay;

        public int Rate { get; private set; }
        public TimeSpan Duration { get; private set; }
        public int Count { get; private set; }
        public bool IsPoisoned { get; private set; }
        public bool IsDone => Rate > 0 && Count >= wanted;
        public long StartAt(int rate, bool exact) => 0;
        public uint[] Finish() => chain?.Finish() ?? [];

        public void Add(ReadOnlySpan<float> interleaved, int channels, int rate, DecodePipeline source, DemuxerTrackInfo track)
        {
            if (interleaved.Length == 0)
                return;
            if (Rate == 0)
            {
                (Rate, channelsBefore) = (rate, channels);
                wanted = (int)Math.Min(Array.MaxLength, length.TotalSeconds * rate);
                delay = source.EncoderDelayLeftIn;
                Duration = TimeSpan.FromTicks(Math.Max(0, source.GetProgress().TotalDurationTicks));

                // Chromaprint refuses a rate as low as this, and no music has one.
                if (rate > 1000)
                    chain = new Chain(rate, ClassifiersOf(ChromaprintAlgorithm.Test2));
            }
            else if (rate != Rate || channels != channelsBefore)
            {
                throw new InvalidDataException($"The sound changes from {channelsBefore} channels at {Rate} Hz to {channels} at {rate}.");
            }

            int left = Math.Min(delay, interleaved.Length / channels);
            delay -= left;
            interleaved = interleaved[(left * channels)..];

            int frames = Math.Min(interleaved.Length / channels, wanted - Count);
            ReadOnlySpan<float> samples = interleaved[..(frames * channels)];
            if (block.Length < samples.Length)
                block = new short[samples.Length * 2];
            if (mono.Length < frames)
                mono = new short[frames * 2];

            // As FFmpeg makes 16 bits of what its decoders give: whole numbers lose their lower bits,
            // and floating point is rounded. fpcalc has its samples from there.
            bool whole = IsWhole(track.CodecId);
            for (int i = 0; i < samples.Length; i++)
            {
                float value = samples[i] * 32768f;
                IsPoisoned |= !float.IsFinite(value);
                value = whole ? MathF.Floor(value) : MathF.Round(value);
                block[i] = (short)Math.Clamp(value, short.MinValue, short.MaxValue);
            }

            ToMono(block.AsSpan(0, samples.Length), channels, mono);
            chain?.Feed(mono.AsSpan(0, frames));
            Count += frames;
        }

        private static bool IsWhole(string codec) =>
            codec is "flac" or "alac" or "ape" or "tta" or "wavpack" or "shorten" or "wmalossless" or "s302m"
            || (codec.StartsWith("pcm_", StringComparison.Ordinal) && !codec.StartsWith("pcm_f", StringComparison.Ordinal));
    }
}
