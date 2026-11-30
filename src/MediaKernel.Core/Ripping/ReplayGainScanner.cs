// MediaKernel - ReplayGain Scanner
// Volume normalization using ITU-R BS.1770 loudness measurement

using System;
using System.Buffers;
using MediaKernel.Core.Audio;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Threading;
using System.Threading.Tasks;

namespace MediaKernel.Core.Ripping;

/// <summary>
/// ReplayGain scanner using ITU-R BS.1770 algorithm for loudness measurement.
/// Calculates track and album gain values for volume normalization.
/// </summary>
public sealed class ReplayGainScanner
{
    /// <summary>Reference loudness for ReplayGain 2.0 (EBU R128).</summary>
    private const double ReferenceLoudness = -18.0; // LUFS

    /// <summary>
    /// Scans samples and calculates ReplayGain from an EBU R128 measurement.
    /// </summary>
    /// <remarks>
    /// <para>
    /// THIS USED TO BE ITS OWN LOUDNESS IMPLEMENTATION, and it was wrong for most sample rates.
    /// It held hand-written K-weighting coefficients for 48 kHz, a second set for 44.1 kHz, and
    /// for every other rate fell through to <c>// Default to 48 kHz coefficients (approximate for
    /// other rates)</c>. They are not approximate at another rate — the filter is derived from the
    /// rate, so using 48 kHz coefficients at 22.05 kHz is a different filter and a wrong answer.
    /// The library this feeds holds 8,959 audiobook MP3s at assorted rates.
    /// </para>
    /// <para>
    /// It now delegates to <see cref="Ebur128"/>, which is a translation of
    /// <c>libavfilter/f_ebur128.c</c> and agrees with <c>ffmpeg -af ebur128</c> to within 0.05 LU
    /// at 8, 22.05, 32, 44.1, 48 and 96 kHz. The two coefficient tables that used to live here are
    /// not gone: the <c>ebur128</c> gate asserts that the rate-derived formula reproduces both of
    /// them to nine decimal places, which is how we know the formula is right and not merely
    /// self-consistent.
    /// </para>
    /// <para>
    /// Nothing called this method, in <c>src</c> or in <c>tests</c>, so the wrong answers were
    /// never observed. That is why it is being fixed rather than deleted — the gain values
    /// <see cref="Audio.ReplayGainNormalizer"/> applies have to come from somewhere, and until now
    /// nothing produced them.
    /// </para>
    /// </remarks>
    public ReplayGainResult Scan(ReadOnlySpan<float> samples, int sampleRate, int channels)
    {
        var scanner = new Ebur128(sampleRate, channels);
        scanner.Add(samples);
        scanner.Flush();

        return new ReplayGainResult
        {
            IntegratedLoudness = scanner.IntegratedLoudness,
            TrackGain = scanner.GainToReach(ReferenceLoudness),
            TrackPeak = scanner.SamplePeak
        };
    }

    /// <summary>
    /// Same measurement as <see cref="Scan"/>.
    /// </summary>
    /// <remarks>
    /// Kept because callers may name it, but it is the same call now. It used to branch to an
    /// AVX2 path that computed peaks with SIMD and then, in its own words, fell "back to scalar
    /// for loudness (K-weighting is complex)" — so it ran the whole scalar measurement anyway and
    /// the vectorised peak was thrown away. The loudness filter is a two-pole recursion with a
    /// dependency on the previous output, which does not vectorise across samples; the honest
    /// version of this method is the scalar one.
    /// </remarks>
    public ReplayGainResult ScanSimd(ReadOnlySpan<float> samples, int sampleRate, int channels) =>
        Scan(samples, sampleRate, channels);

    /// <summary>
    /// Combines per-track results into an album gain.
    /// </summary>
    /// <remarks>
    /// BS.1770 album gain is the loudness of the tracks played in sequence, which is the
    /// energy-weighted mean of their loudnesses and not the mean of their gains: a long quiet
    /// track and a short loud one do not contribute equally. Weighted by duration in frames,
    /// which the caller supplies because a result does not carry its own length.
    /// </remarks>
    public static AlbumGainResult CombineAlbum(IReadOnlyList<(ReplayGainResult Track, long Frames)> tracks)
    {
        ArgumentNullException.ThrowIfNull(tracks);
        if (tracks.Count == 0)
            throw new ArgumentException("An album with no tracks has no gain.", nameof(tracks));

        double energySum = 0;
        long frameSum = 0;
        double peak = 0;

        foreach (var (track, frames) in tracks)
        {
            if (frames <= 0)
                continue;

            // E = 10^((L + 0.691)/10), the same relation Ebur128 uses between loudness and energy.
            double energy = Math.Pow(10.0, (track.IntegratedLoudness + 0.691) / 10.0);
            energySum += energy * frames;
            frameSum += frames;
            peak = Math.Max(peak, track.TrackPeak);
        }

        if (frameSum == 0)
            throw new ArgumentException("Every track reported zero frames, so there is nothing to weight.", nameof(tracks));

        double albumLoudness = -0.691 + 10 * Math.Log10(energySum / frameSum);

        return new AlbumGainResult
        {
            AlbumGain = ReferenceLoudness - albumLoudness,
            AlbumPeak = peak
        };
    }
}

/// <summary>
/// ReplayGain result for a single track.
/// </summary>
public sealed class ReplayGainResult
{
    /// <summary>Gain adjustment in dB.</summary>
    public double TrackGain { get; set; }
    
    /// <summary>Peak sample value (0.0 to 1.0+).</summary>
    public double TrackPeak { get; set; }
    
    /// <summary>Integrated loudness in LUFS.</summary>
    public double IntegratedLoudness { get; set; }
    
    /// <summary>Format gain for display.</summary>
    public string FormatGain() => $"{TrackGain:+0.00;-0.00;0.00} dB";
}

/// <summary>
/// Album-level ReplayGain result.
/// </summary>
public sealed class AlbumGainResult
{
    /// <summary>Album gain adjustment in dB.</summary>
    public double AlbumGain { get; set; }
    
    /// <summary>Album peak (highest peak across all tracks).</summary>
    public double AlbumPeak { get; set; }
    
    /// <summary>Format gain for display.</summary>
    public string FormatGain() => $"{AlbumGain:+0.00;-0.00;0.00} dB";
}

/// <summary>
/// High-performance peak detector using SIMD.
/// </summary>
public static class PeakDetector
{
    /// <summary>
    /// Find the peak absolute sample value.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float FindPeak(ReadOnlySpan<float> samples)
    {
        if (Avx2.IsSupported && samples.Length >= Vector256<float>.Count * 4)
        {
            return FindPeakAvx2(samples);
        }
        
        return FindPeakScalar(samples);
    }
    
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static float FindPeakAvx2(ReadOnlySpan<float> samples)
    {
        var signMask = Vector256.Create(0x7FFFFFFF).AsSingle();
        var peak0 = Vector256<float>.Zero;
        var peak1 = Vector256<float>.Zero;
        var peak2 = Vector256<float>.Zero;
        var peak3 = Vector256<float>.Zero;
        
        ref float sampleRef = ref MemoryMarshal.GetReference(samples);
        int unrollCount = samples.Length / (Vector256<float>.Count * 4);
        
        for (int i = 0; i < unrollCount; i++)
        {
            int baseIdx = i * Vector256<float>.Count * 4;
            
            var v0 = Vector256.LoadUnsafe(ref sampleRef, (nuint)(baseIdx));
            var v1 = Vector256.LoadUnsafe(ref sampleRef, (nuint)(baseIdx + 8));
            var v2 = Vector256.LoadUnsafe(ref sampleRef, (nuint)(baseIdx + 16));
            var v3 = Vector256.LoadUnsafe(ref sampleRef, (nuint)(baseIdx + 24));
            
            peak0 = Avx.Max(peak0, Avx.And(v0, signMask));
            peak1 = Avx.Max(peak1, Avx.And(v1, signMask));
            peak2 = Avx.Max(peak2, Avx.And(v2, signMask));
            peak3 = Avx.Max(peak3, Avx.And(v3, signMask));
        }
        
        // Reduce
        peak0 = Avx.Max(peak0, peak1);
        peak2 = Avx.Max(peak2, peak3);
        peak0 = Avx.Max(peak0, peak2);
        
        Span<float> peakArr = stackalloc float[8];
        peak0.CopyTo(peakArr);
        
        float peak = 0;
        for (int i = 0; i < 8; i++)
        {
            if (peakArr[i] > peak)
                peak = peakArr[i];
        }
        
        // Handle remainder
        int remainder = unrollCount * Vector256<float>.Count * 4;
        for (int i = remainder; i < samples.Length; i++)
        {
            float abs = Math.Abs(samples[i]);
            if (abs > peak)
                peak = abs;
        }
        
        return peak;
    }
    
    private static float FindPeakScalar(ReadOnlySpan<float> samples)
    {
        float peak = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            float abs = Math.Abs(samples[i]);
            if (abs > peak)
                peak = abs;
        }
        return peak;
    }
    
    /// <summary>
    /// Find peak with 16-bit samples.
    /// </summary>
    public static short FindPeak16(ReadOnlySpan<short> samples)
    {
        short peak = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            short abs = Math.Abs(samples[i]);
            if (abs > peak)
                peak = abs;
        }
        return peak;
    }
}

/// <summary>
/// R128 loudness scanner (EBU R128 standard).
/// </summary>
public sealed class R128Scanner
{
    private readonly List<double> blockLoudness = [];
    private readonly int sampleRate;
    private readonly int channels;
    private double[] kWeightState;
    
    private const int BlockDurationMs = 400;
    private const int OverlapMs = 100;
    
    public R128Scanner(int sampleRate, int channels)
    {
        this.sampleRate = sampleRate;
        this.channels = channels;
        kWeightState = new double[channels * 4]; // 2 stages * 2 state vars per channel
    }
    
    /// <summary>
    /// Add samples to the scanner.
    /// </summary>
    public void AddSamples(ReadOnlySpan<float> samples)
    {
        // Process overlapping 400ms blocks with 100ms hop
        int blockSamples = sampleRate * BlockDurationMs / 1000;
        int hopSamples = sampleRate * OverlapMs / 1000;
        
        int samplesPerChannel = samples.Length / channels;
        
        for (int start = 0; start + blockSamples <= samplesPerChannel; start += hopSamples)
        {
            double blockPower = CalculateBlockPower(samples, start, blockSamples);
            blockLoudness.Add(blockPower);
        }
    }
    
    private double CalculateBlockPower(ReadOnlySpan<float> samples, int startSample, int blockSamples)
    {
        double totalPower = 0;
        
        for (int ch = 0; ch < channels; ch++)
        {
            double channelWeight = ch switch
            {
                3 => 0.0,  // LFE
                4 or 5 => 1.41, // Surround
                _ => 1.0
            };
            
            double channelPower = 0;
            
            for (int s = 0; s < blockSamples; s++)
            {
                int idx = (startSample + s) * channels + ch;
                if (idx < samples.Length)
                {
                    float sample = samples[idx];
                    // Apply K-weighting would be done here
                    channelPower += sample * sample;
                }
            }
            
            totalPower += channelWeight * channelPower / blockSamples;
        }
        
        return totalPower;
    }
    
    /// <summary>
    /// Get integrated loudness in LUFS.
    /// </summary>
    public double GetIntegratedLoudness()
    {
        if (blockLoudness.Count == 0)
            return -70.0;
        
        // Absolute gate: -70 LUFS
        double absoluteThreshold = Math.Pow(10, -7.0);
        var gated = new List<double>();
        
        foreach (double l in blockLoudness)
        {
            if (l > absoluteThreshold)
                gated.Add(l);
        }
        
        if (gated.Count == 0)
            return -70.0;
        
        // Relative gate: -10 LU below ungated mean
        double ungatedMean = 0;
        foreach (double l in gated)
            ungatedMean += l;
        ungatedMean /= gated.Count;
        
        double relativeThreshold = ungatedMean * 0.1; // -10 dB
        
        double gatedSum = 0;
        int gatedCount = 0;
        
        foreach (double l in gated)
        {
            if (l > relativeThreshold)
            {
                gatedSum += l;
                gatedCount++;
            }
        }
        
        if (gatedCount == 0)
            return -70.0;
        
        return -0.691 + 10.0 * Math.Log10(gatedSum / gatedCount);
    }
    
    /// <summary>
    /// Get short-term loudness (3s window).
    /// </summary>
    public double GetShortTermLoudness()
    {
        // Use last 30 blocks (3 seconds at 100ms hop)
        int shortTermBlocks = Math.Min(30, blockLoudness.Count);
        if (shortTermBlocks == 0)
            return -70.0;
        
        double sum = 0;
        for (int i = blockLoudness.Count - shortTermBlocks; i < blockLoudness.Count; i++)
        {
            sum += blockLoudness[i];
        }
        
        return -0.691 + 10.0 * Math.Log10(sum / shortTermBlocks);
    }
    
    /// <summary>
    /// Get momentary loudness (400ms window).
    /// </summary>
    public double GetMomentaryLoudness()
    {
        if (blockLoudness.Count == 0)
            return -70.0;
        
        double last = blockLoudness[^1];
        return -0.691 + 10.0 * Math.Log10(last);
    }
}
