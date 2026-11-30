using MediaKernel.Core.Demuxers;

namespace MediaKernel.Core.Audio;

/// <summary>
/// The outcome of scaling a block of PCM.
/// </summary>
public sealed class PcmVolumeResult
{
    /// <summary>Whether the samples were scaled.</summary>
    public bool Applied { get; init; }

    /// <summary>Why the scaling was refused, or null when it happened.</summary>
    public string? RefusedBecause { get; init; }

    /// <summary>Frames per channel scaled.</summary>
    public long FramesScaled { get; init; }

    /// <summary>Samples that hit the format's limit and were clamped.</summary>
    /// <remarks>
    /// Counted rather than silently allowed, because a clamp is the one part of this that is not
    /// recoverable. A caller that asked for a gain and got back a count above zero has had its
    /// audio flattened at the peaks, and ought to know before it writes the file.
    /// </remarks>
    public long SamplesClamped { get; init; }

    /// <summary>The linear factor applied.</summary>
    public double LinearGain { get; init; }
}

/// <summary>
/// Scales PCM samples by a constant gain, as <c>libavfilter/af_volume.c</c> does.
/// </summary>
/// <remarks>
/// <para>
/// A translation of the filter's <b>default</b> path, which is the one that runs and not the one
/// that looks like it would. <c>precision</c> defaults to <c>PRECISION_FLOAT</c>, and that mode
/// accepts only <c>FLT</c> and <c>FLTP</c> — so for an integer input the filter graph converts to
/// float, multiplies by a <b>float</b> scalar (<c>vector_fmul_scalar</c>:
/// <c>dst[i] = src[i] * mul</c>), and converts back. The fixed-point
/// <c>scale_samples_s16</c> family, with its <c>(x * volume_i + 128) &gt;&gt; 8</c>, runs only
/// when <c>precision=fixed</c> is asked for — reading the file and porting those because they
/// appear first would have produced a scaler that agrees with ffmpeg on nothing anybody runs.
/// </para>
/// <para>
/// <b>The conversions are part of the arithmetic, not packaging around it.</b> Round-tripping a
/// 16-bit sample through float is <c>s * (1/32768)</c> out and
/// <c>av_clip_int16(lrintf(f * 32768))</c> back, from <c>audioconvert.c</c> — so the rounding mode
/// is nearest-with-ties-to-even (<c>lrintf</c> under the default FPU mode), not truncation, and
/// the clamp is part of the conversion rather than an afterthought.
/// </para>
/// <para>
/// <b>And the decibel conversion is <c>ff_exp10</c>, not <c>pow(10, x)</c>.</b> ffmpeg's
/// expression evaluator turns a <c>dB</c> suffix into <c>ff_exp10(d / 20)</c>, which is
/// <c>exp2(M_LOG2_10 * x)</c> — a different function from <c>pow</c> in its last bits. Here that
/// matters more than it did in the biquad, because the result is narrowed to a float and then
/// multiplies every sample in the file: a last-bit difference in the gain is a last-bit
/// difference everywhere.
/// </para>
/// </remarks>
public static class PcmVolume
{
    /// <summary><c>M_LOG2_10</c>, as <c>ff_exp10</c> uses it.</summary>
    private const double Log2Of10 = 3.32192809488736234787;

    /// <summary>
    /// A gain in decibels as a linear factor, by ffmpeg's route rather than the obvious one.
    /// </summary>
    /// <remarks>
    /// <c>exp2(M_LOG2_10 * x)</c>. FFmpeg's own comment on <c>ff_exp10</c> says it is "by no
    /// means correctly rounded", with a relative error around 1e−13 — which is exactly why it has
    /// to be reproduced rather than improved upon. A more accurate conversion is a different
    /// gain, and a different gain is a different file.
    /// </remarks>
    public static double DecibelsToLinear(double decibels) =>
        double.Exp2(Log2Of10 * (decibels / 20.0));

    /// <summary>
    /// Scales a block of interleaved PCM in place.
    /// </summary>
    /// <remarks>
    /// In place, because the whole point of levelling a WAV this way is that every chunk around
    /// the samples — the format, the tags, the cue points, anything else a RIFF file carries —
    /// stays exactly where it was. The block is the data chunk's bytes and nothing else.
    /// </remarks>
    public static PcmVolumeResult ScaleInPlace(Span<byte> samples, in WavFormat format,
                                               double linearGain)
    {
        if (!format.IsPcm && !format.IsFloat)
        {
            return new PcmVolumeResult
            {
                Applied = false,
                RefusedBecause =
                    $"the file is {format.FormatTag}, which is not PCM. Scaling a compressed "
                  + "format means decoding and re-encoding it, which is a different mechanism."
            };
        }

        int bytesPerSample = format.BitsPerSample / 8;
        if (bytesPerSample <= 0 || format.Channels == 0)
        {
            return new PcmVolumeResult
            {
                Applied = false,
                RefusedBecause =
                    $"the format declares {format.BitsPerSample} bit(s) per sample across "
                  + $"{format.Channels} channel(s), which describes no samples."
            };
        }

        float mul = (float)linearGain;
        long clamped = 0;
        int count = samples.Length / bytesPerSample;

        switch (format.IsFloat, format.BitsPerSample)
        {
            case (false, 8):
                // u8 is offset binary: (b - 0x80) * 1/128 out, lrintf(f * 128) + 0x80 back.
                for (int i = 0; i < count; i++)
                {
                    float f = (samples[i] - 0x80) * (1.0f / (1 << 7));
                    samples[i] = (byte)ClipU8(RoundToInt(f * mul * (1 << 7)) + 0x80, ref clamped);
                }
                break;

            case (false, 16):
                for (int i = 0; i < count; i++)
                {
                    int at = i * 2;
                    short s = BitConverter.ToInt16(samples[at..]);
                    BitConverter.TryWriteBytes(samples[at..], ScaleS16(s, mul, ref clamped));
                }
                break;

            case (false, 32):
                for (int i = 0; i < count; i++)
                {
                    int at = i * 4;
                    int s = BitConverter.ToInt32(samples[at..]);
                    float f = s * (1.0f / (1U << 31));
                    int o = ClipS32(RoundToLong(f * mul * (1U << 31)), ref clamped);
                    BitConverter.TryWriteBytes(samples[at..], o);
                }
                break;

            case (true, 32):
                // No conversion at all: FLT is already the precision the filter works in, so
                // ffmpeg's whole operation here is one float multiply per sample. Nothing is
                // clamped either — float output is not limited to full scale, which is precisely
                // why clipping has to be forecast rather than discovered.
                for (int i = 0; i < count; i++)
                {
                    int at = i * 4;
                    float f = BitConverter.ToSingle(samples[at..]);
                    BitConverter.TryWriteBytes(samples[at..], f * mul);
                }
                break;

            case (false, 24):
                return new PcmVolumeResult
                {
                    Applied = false,
                    RefusedBecause =
                        "24-bit PCM is not scaled here. ffmpeg decodes it to s32 with the value "
                      + "shifted left by 8, so a correct round trip depends on that packing rule "
                      + "rather than on this arithmetic, and getting it wrong would quietly lose "
                      + "or gain 48 dB. It needs its own translation and its own gate row."
                };

            case (true, 64):
                return new PcmVolumeResult
                {
                    Applied = false,
                    RefusedBecause =
                        "64-bit float PCM is not scaled here. ffmpeg's default precision accepts "
                      + "only FLT, so it would narrow a double file to float and hand back less "
                      + "than it was given — matching that would be a lossy edit wearing the "
                      + "lossless label, and diverging from it needs its own gate."
                };

            default:
                // Unknown input fails loudly. A format that reached the arithmetic untranslated
                // would scale some bytes and leave others, which is noise rather than audio.
                return new PcmVolumeResult
                {
                    Applied = false,
                    RefusedBecause =
                        $"{format.BitsPerSample}-bit "
                      + $"{(format.IsFloat ? "float" : "integer")} PCM has no scaling path here."
                };
        }

        return new PcmVolumeResult
        {
            Applied = true,
            FramesScaled = count / format.Channels,
            SamplesClamped = clamped,
            LinearGain = linearGain
        };
    }

    /// <summary>
    /// Scales a block of 16-bit samples held as ints, as a lossless codec's decoder hands them over.
    /// </summary>
    /// <remarks>
    /// The same arithmetic as the 16-bit byte path, reached through the same helper so the two
    /// cannot drift apart. FLAC and ALAC decode to integers rather than to packed bytes, and
    /// converting them to bytes just to scale them would add a copy and an opportunity for the
    /// two paths to disagree about rounding.
    /// </remarks>
    public static PcmVolumeResult ScaleS16InPlace(Span<int> samples, int channels,
                                                  double linearGain)
    {
        if (channels <= 0)
        {
            return new PcmVolumeResult
            {
                Applied = false,
                RefusedBecause = $"{channels} channel(s) describes no samples."
            };
        }

        float mul = (float)linearGain;
        long clamped = 0;

        for (int i = 0; i < samples.Length; i++)
            samples[i] = ScaleS16((short)samples[i], mul, ref clamped);

        return new PcmVolumeResult
        {
            Applied = true,
            FramesScaled = samples.Length / channels,
            SamplesClamped = clamped,
            LinearGain = linearGain
        };
    }

    /// <summary>
    /// One 16-bit sample through the float round trip ffmpeg's filter graph performs.
    /// </summary>
    /// <remarks>
    /// <c>s * (1/32768)</c> into float, multiply by the float scalar, then
    /// <c>av_clip_int16(lrintf(f * 32768))</c> back. One copy of this, used by both the packed-byte
    /// and the integer-sample paths.
    /// </remarks>
    private static short ScaleS16(short sample, float mul, ref long clamped)
    {
        float f = sample * (1.0f / (1 << 15));
        return (short)ClipS16(RoundToInt(f * mul * (1 << 15)), ref clamped);
    }

    /// <summary>
    /// <c>lrintf</c>: nearest, ties to even, which is what the default FPU mode gives.
    /// </summary>
    /// <remarks>
    /// Not a cast, which truncates, and not <c>AwayFromZero</c>. Both have been the cause of an
    /// off-by-one against ffmpeg in this codebase before, and on a scaling pass the error is in
    /// every sample at once rather than in a corner case.
    /// </remarks>
    private static int RoundToInt(float value) =>
        (int)MathF.Round(value, MidpointRounding.ToEven);

    private static long RoundToLong(float value) =>
        (long)MathF.Round(value, MidpointRounding.ToEven);

    private static int ClipU8(int value, ref long clamped)
    {
        if (value < 0) { clamped++; return 0; }
        if (value > 255) { clamped++; return 255; }
        return value;
    }

    private static int ClipS16(int value, ref long clamped)
    {
        if (value < short.MinValue) { clamped++; return short.MinValue; }
        if (value > short.MaxValue) { clamped++; return short.MaxValue; }
        return value;
    }

    private static int ClipS32(long value, ref long clamped)
    {
        if (value < int.MinValue) { clamped++; return int.MinValue; }
        if (value > int.MaxValue) { clamped++; return int.MaxValue; }
        return (int)value;
    }
}
