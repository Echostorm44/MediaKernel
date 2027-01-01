// The sound's way through a conversion: the part wanted, mixed, resampled, rounded and encoded.

using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using MediaKernel.Core.AudioResampling.Swr;
using MediaKernel.Core.Codecs.Audio;
using MediaKernel.Core.Demuxers;
using MediaKernel.Core.Ripping;

namespace MediaKernel.Core.Audio;

public static partial class AudioConverter
{
    /// <summary>Encodes what a file decodes to, block by block and on the decoding's own thread.</summary>
    private sealed class EncodingSink : IPartialSink, IDisposable
    {
        /// <summary>What a chunk's four bytes of length can say, less room for the tags.</summary>
        private const long LongestWav = uint.MaxValue - (256L << 20);

        private readonly IAudioEncoder encoder;
        private readonly AudioConversionPlan plan;
        private readonly CancellationToken cancellation;
        private readonly IProgress<double>? progress;
        private readonly long first, end, expected;
        private readonly bool dither;

        private SwrRematrixContext? mixer;
        private AudioMixLevels? mixLevels;
        private SwrResampler? resampler;
        private float[][] planes = [], mixed = [], resampled = [];
        private float[] interleaved = [];
        private byte[] bytes = [];
        private long position;
        private double reported;
        private uint random = 0x9E3779B9;

        public EncodingSink(Stream output, AudioConversionOptions options, AudioConversionPlan plan, byte[]? userData,
                            TimeSpan duration, IProgress<double>? progress, CancellationToken cancellation)
        {
            (this.plan, this.progress, this.cancellation) = (plan, progress, cancellation);
            first = SampleAt(options.Start ?? TimeSpan.Zero);
            end = options.End is { } stop ? SampleAt(stop) : long.MaxValue;
            expected = Math.Min(end, duration > TimeSpan.Zero ? SampleAt(duration) : long.MaxValue);
            if (expected != long.MaxValue)
                expected -= first;

            // Rounding to 16 bits is heard as a grit under quiet music unless it is made random. What
            // came from 16 bits and was not worked on fits as it is.
            dither = plan.Target.BitsPerSample == 16
                     && (plan.Source.BitsPerSample is 0 or > 16 || plan.Source.IsFloat || plan.SampleRateIsChanged || plan.ChannelsAreReduced);

            if (plan.SampleRateIsChanged)
                resampler = new SwrResampler(plan.Target.SampleRate, plan.Source.SampleRate, plan.Target.Channels);

            encoder = AudioEncoderFactory.Create(options.Format);
            encoder.InitializeAsync(output, Settings(plan.Target, options, userData), cancellation).GetAwaiter().GetResult();
        }

        /// <summary>Samples per channel taken from the source, and put into the result.</summary>
        public long SamplesIn { get; private set; }

        public long SamplesOut { get; private set; }

        public long Clipped { get; private set; }

        public bool IsPoisoned { get; private set; }

        public bool IsDone => position >= end;

        /// <summary>Whether it reports the progress itself, knowing how much there is to come.</summary>
        public bool KnowsHowFar => expected is > 0 and < long.MaxValue;

        private long SampleAt(TimeSpan time) => (long)Math.Round(time.Ticks * (double)plan.Source.SampleRate / TimeSpan.TicksPerSecond);

        // Every format that can be entered part of the way is itself again within two of its frames.
        public long StartAt(int rate, bool exact) =>
            position = exact && rate == plan.Source.SampleRate ? Math.Max(0, first - 8192) : 0;

        public void Add(ReadOnlySpan<float> samples, int channels, int rate, DecodePipeline source, DemuxerTrackInfo track)
        {
            if (rate != plan.Source.SampleRate || channels != plan.Source.Channels)
                throw new RefusalException("The sound changes its rate or its channels part of the way through.");

            int frames = samples.Length / channels;
            long from = Math.Max(first, position), to = Math.Min(end, position + frames);
            long start = position;
            position += frames;
            if (from >= to)
                return;

            ReadOnlySpan<float> wanted = samples[(int)((from - start) * channels)..(int)((to - start) * channels)];
            foreach (float value in wanted)
                IsPoisoned |= !float.IsFinite(value);

            SamplesIn += to - from;
            if (!IsPoisoned)
                Process(wanted, track, source.AudioMixLevels);
            Report();
        }

        private void Process(ReadOnlySpan<float> samples, DemuxerTrackInfo track, AudioMixLevels? levels)
        {
            int channels = plan.Source.Channels, count = samples.Length / channels;
            if (!plan.ChannelsAreReduced && resampler is null)
            {
                Encode(samples);
                return;
            }

            Fit(ref planes, channels, count);
            for (int ch = 0; ch < channels; ch++)
            {
                float[] plane = planes[ch];
                for (int i = 0; i < count; i++)
                    plane[i] = samples[(i * channels) + ch];
            }

            float[][] ready = planes;
            if (plan.ChannelsAreReduced)
            {
                // Scaled so that no mixture can go beyond full scale, as FFmpeg does for whole-numbered output.
                if (mixer is null || levels != mixLevels)
                {
                    mixLevels = levels;
                    mixer = AudioMixLevels.Mixer(ChannelRoles.LayoutOf(track, channels),
                        plan.Target.Channels == 1 ? SwrChannelLayout.LayoutMono : SwrChannelLayout.LayoutStereo, levels);
                }
                Fit(ref mixed, plan.Target.Channels, count);
                mixer.Apply(mixed, planes, count);
                ready = mixed;
            }

            if (resampler is null)
            {
                Interleave(ready, count);
                return;
            }

            int room = (int)Math.Min(int.MaxValue / 8, resampler.GetOutSamples(count) + 64);
            Fit(ref resampled, plan.Target.Channels, room);
            Interleave(resampled, resampler.Resample(resampled, room, ready, 0, count));
        }

        /// <summary>The end of the sound, and of the file.</summary>
        public void Finish()
        {
            if (resampler is not null)
            {
                // As long as the source to the nearest sample: the filter gives one or two more.
                long total = (long)Math.Round(SamplesIn * (double)plan.Target.SampleRate / plan.Source.SampleRate);
                Fit(ref resampled, plan.Target.Channels, 8192);
                while (SamplesOut < total)
                {
                    int got = resampler.Flush(resampled, (int)Math.Min(8192, total - SamplesOut));
                    if (got == 0)
                    {
                        got = (int)Math.Min(8192, total - SamplesOut);
                        foreach (float[] plane in resampled)
                            plane.AsSpan(0, got).Clear();
                    }
                    Interleave(resampled, got);
                }
            }

            encoder.FinalizeAsync(cancellation).GetAwaiter().GetResult();
        }

        private void Interleave(float[][] from, int count)
        {
            int channels = plan.Target.Channels;
            if (interleaved.Length < count * channels)
                interleaved = new float[count * channels * 2];
            for (int ch = 0; ch < channels; ch++)
            {
                float[] plane = from[ch];
                for (int i = 0; i < count; i++)
                    interleaved[(i * channels) + ch] = plane[i];
            }
            Encode(interleaved.AsSpan(0, count * channels));
        }

        private void Encode(ReadOnlySpan<float> samples)
        {
            if (samples.Length == 0)
                return;

            int bits = plan.Target.BitsPerSample;
            int size = samples.Length * (bits == 0 ? 4 : bits / 8);
            if (bytes.Length < size)
                bytes = new byte[size * 2];

            if (bits is 0 or 32)
                MemoryMarshal.AsBytes(samples).CopyTo(bytes);
            else
                Round(samples, bits);

            SamplesOut += samples.Length / plan.Target.Channels;
            if (plan.Target.Codec.StartsWith("pcm", StringComparison.Ordinal)
                && SamplesOut * plan.Target.Channels * (bits / 8) > LongestWav)
            {
                throw new RefusalException("The sound is too long for a WAV file, which cannot be larger than 4 GB.");
            }

            encoder.EncodeSamplesAsync(bytes.AsMemory(0, size), cancellation).GetAwaiter().GetResult();
        }

        private void Round(ReadOnlySpan<float> samples, int bits)
        {
            double scale = 1 << (bits - 1);
            int width = bits / 8;

            for (int i = 0; i < samples.Length; i++)
            {
                double value = samples[i] * scale;
                if (Math.Abs(value) > scale)
                    Clipped++;
                if (dither && value != 0)
                    value += (Next() - (double)Next()) / uint.MaxValue;     // Silence stays silent.

                int whole = (int)Math.Clamp(Math.Round(value), -scale, scale - 1);
                for (int b = 0; b < width; b++)
                    bytes[(i * width) + b] = (byte)(whole >> (8 * b));
            }
        }

        private uint Next()
        {
            random ^= random << 13;
            random ^= random >> 17;
            return random ^= random << 5;
        }

        private void Report()
        {
            if (progress is null || !KnowsHowFar)
                return;
            double done = Math.Min(SamplesIn / (double)expected, 0.99);
            if (done - reported < 0.01)
                return;
            progress.Report(reported = done);
        }

        private static void Fit(ref float[][] planes, int channels, int count)
        {
            if (planes.Length == channels && planes[0].Length >= count)
                return;
            planes = new float[channels][];
            for (int ch = 0; ch < channels; ch++)
                planes[ch] = new float[count * 2];
        }

        public void Dispose() => encoder.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
