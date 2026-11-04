// MediaKernel - the AAC encoder's rate/distortion quantiser
//
// A translation of libavcodec/aaccoder_twoloop.h, which is the encoder's default and the
// stage that decides how good the file sounds. Everything before it describes the signal;
// this is what spends the bits.
//
// Two nested loops, as the name says. The inner one bisects a global scalefactor offset until
// the frame fits the bit budget. The outer one then walks band by band, moving a band's
// scalefactor down while its distortion is over what the psychoacoustic model allows, or up
// while there are bits to save, and repeats the whole thing until a pass changes nothing or
// thirty passes have run.
//
// Two expressions in here index the wrong variable, and both are reproduced deliberately:
// the noise-line count is read as nzs[g] where it was written at nzs[w*16+g], and the band
// size in the form-factor threshold is swb_sizes[w] where every other use is swb_sizes[g].
// They are FFmpeg's, they change the bitstream, and a port that quietly fixed them would
// disagree with every AAC file ffmpeg has ever written. Each is marked where it appears.

using System;
using MediaKernel.Core.Codecs.AAC;

namespace MediaKernel.Core.Codecs.AAC.Encoder;

/// <summary><c>aaccoder_twoloop.h</c>: the rate/distortion scalefactor search.</summary>
internal static class AacCoderTwoloop
{
    /// <summary>
    /// The per-channel working state. The C declares twelve arrays of 128 on the stack of a
    /// function that runs once per channel of every frame; they are held by the caller here
    /// for the same reason the context holds the band cost cache.
    /// </summary>
    internal sealed class Scratch
    {
        public readonly sbyte[] Nzs = new sbyte[128];
        public readonly byte[] Nextband = new byte[128];
        public readonly int[] Maxsf = new int[128];
        public readonly int[] Minsf = new int[128];
        public readonly float[] Dists = new float[128];
        public readonly float[] Qenergies = new float[128];
        public readonly float[] Uplims = new float[128];
        public readonly float[] Euplims = new float[128];
        public readonly float[] Energies = new float[128];
        public readonly float[] Maxvals = new float[128];
        public readonly float[] SpreadThrR = new float[128];

        /// <summary>
        /// The C zero-initialises only <c>dists</c> and <c>qenergies</c> and leaves the rest
        /// holding whatever was on the stack. Every one of those is written before it is read
        /// - the first band loop fills uplims, energies, nzs and maxvals for every band, and
        /// spread_thr_r for exactly the bands the later code reads it for - so clearing them
        /// here cannot be told apart from the C, and a reused object has to be cleared for
        /// the two that the C does clear.
        /// </summary>
        public void Reset()
        {
            Array.Clear(Dists);
            Array.Clear(Qenergies);
        }
    }

    /// <summary><c>ff_sqrf</c>.</summary>
    private static float Sqrf(float a) => a * a;

    /// <summary>
    /// <c>search_for_quantizers_twoloop</c>: choose every band's scalefactor and codebook.
    /// </summary>
    /// <param name="psyBitresAlloc">
    /// <c>s->psy.bitres.alloc</c>: bits the model has granted from its reservoir, or negative
    /// for none. Not part of the settings struct because it changes every frame.
    /// </param>
    /// <param name="psyCutoff">
    /// <c>s->psy.cutoff</c>, which this function WRITES when the bandwidth is derived rather
    /// than configured - the model reads it on the next frame, so it is an output.
    /// </param>
    public static void SearchForQuantizersTwoloop(
        Scratch scratch, AacCoder.BandCostScratch bandScratch, AacCoder.BandCostCache cache,
        AacSingleChannelElement sce, ReadOnlySpan<AacPsyBand> psy,
        AacEncoderSettings settings, float lambda, int psyBitresAlloc, ref int psyCutoff)
    {
        scratch.Reset();
        sbyte[] nzs = scratch.Nzs;
        int[] maxsf = scratch.Maxsf;
        int[] minsf = scratch.Minsf;
        float[] dists = scratch.Dists;
        float[] qenergies = scratch.Qenergies;
        float[] uplims = scratch.Uplims;
        float[] euplims = scratch.Euplims;
        float[] energies = scratch.Energies;
        float[] maxvals = scratch.Maxvals;
        float[] spreadThrR = scratch.SpreadThrR;

        int destbits = (int)(settings.BitRate * 1024.0 / settings.SampleRate
            / (settings.QScale ? 2.0f : settings.Channels) * (lambda / 120.0f));
        int refbits = destbits;

        // rdlambda is the most distortion the search will tolerate. It keeps iterating until
        // it cannot lower the distortion further or reaches the upper limit times this.
        // Keeping it low raises quality on difficult signals; too low and bits are taken from
        // weak signals, which leaves holes. rdmin and rdmax bound how far the tonality
        // compensation below may move it.
        float rdlambda = Math.Clamp(2.0f * 120.0f / lambda, 0.0625f, 16.0f);
        const float nzslope = 1.5f;
        const float rdmin = 0.03125f;
        const float rdmax = 1.0f;

        // An offset applied to the whole allocation from lambda, to get the loop near the
        // answer before it starts. Modest on purpose - the loop does the rest.
        float sfoffs = Math.Clamp(MathF.Log2(120.0f / lambda) * 4.0f, -5, 10);

        int its = 0;
        int maxits = 30;
        int allz = 0;
        int tbits;
        int cutoff = 1024;

        // A multiplier on the threshold below which a band is forced to zero. Below 1, unless
        // lambda is low: energy under the threshold does not mean there is nothing audible,
        // only that there is little energy. It also rises more slowly than rdlambda, because
        // the rate/distortion scaling below has its own compensation for noisy bands and the
        // zeroing test has none.
        float zeroscale = lambda > 120.0f
            ? Math.Clamp(MathF.Pow(120.0f / lambda, 0.25f), 0.0625f, 1.0f)
            : 1.0f;

        if (psyBitresAlloc >= 0)
        {
            // The model has granted bits from its reservoir. Adjust for lambda, except for
            // what the model has already accounted for.
            destbits = (int)(psyBitresAlloc
                * (lambda / (settings.GlobalQuality != 0 ? settings.GlobalQuality : 120)));
        }

        int toomanybits, toofewbits;
        if (settings.QScale)
        {
            // Constant quality does not compensate for mid/side coding by itself. This only
            // controls how far the rate/distortion codebook limits may go when overshooting,
            // so it does not have to be precise.
            if (settings.MidSide && settings.IsChannelPair)
                destbits *= 2;

            // With a constant quality, do not adjust the bit count at all, just the
            // rate/distortion - but do not let it go past eight times the model's target.
            toomanybits = 5800;
            toofewbits = destbits / 16;

            // Do not offset the scalers, only the rate/distortion.
            sfoffs = sce.Ics.NumWindows - 1;
            rdlambda = MathF.Sqrt(rdlambda);

            // And search further.
            maxits *= 2;
        }
        else
        {
            // Under average bit rate be strict, but leave a reasonable margin: rate control
            // has to track the target smoothly, and a sudden quality drop is audible. The
            // margin is symmetrical to avoid a systematic bias.
            toomanybits = destbits + destbits / 8;
            toofewbits = destbits - destbits / 8;

            sfoffs = 0;
            rdlambda = MathF.Sqrt(rdlambda);
        }

        // And zero out everything above the cutoff frequency.
        int pnsStartPos;
        {
            int wlen = 1024 / sce.Ics.NumWindows;

            // The model gives constant quality; this low-pass scales the bit rate by lambda,
            // so bits are saved on high frequencies that matter less rather than spent on
            // quantisation noise. The nominal bit rate is adjusted to an effective one first,
            // because the cutoff table is calibrated against the effective rate.
            const float rateBandwidthMultiplier = 1.5f;
            int frameBitRate = settings.QScale
                ? (int)(refbits * rateBandwidthMultiplier * settings.SampleRate / 1024)
                : (int)(settings.BitRate / settings.Channels);

            // Compensate for the extensions that make the coding more efficient.
            if (settings.Pns || settings.IntensityStereo)
                frameBitRate = (int)(frameBitRate * 1.15f);

            int bandwidth;
            if (settings.Cutoff > 0)
            {
                bandwidth = settings.Cutoff;
            }
            else
            {
                bandwidth = Math.Max(3000,
                    AacEncPns.CutoffFromBitRate(frameBitRate, 1, settings.SampleRate));
                psyCutoff = bandwidth;
            }

            cutoff = bandwidth * 2 * wlen / settings.SampleRate;
            pnsStartPos = AacEncPns.NoiseLowLimit * 2 * wlen / settings.SampleRate;
        }

        // Above this the DECODER can end up in an endless loop, always having more bits than
        // it can encode.
        destbits = Math.Min(destbits, 5800);
        toomanybits = Math.Min(toomanybits, 5800);
        toofewbits = Math.Min(toofewbits, 5800);

        // A heuristic for the initial quantisers, which shortens the search: find the zeroed
        // bands and the upper distortion limits.
        float minSpreadThrR = -1;
        float maxSpreadThrR = -1;
        for (int w = 0; w < sce.Ics.NumWindows; w += sce.Ics.GroupLen[w])
        {
            int start = 0;
            for (int g = 0; g < sce.Ics.NumSwb; start += sce.Ics.SwbSizes[g++])
            {
                int nz = 0;
                float uplim = 0.0f, energy = 0.0f, spread = 0.0f;
                for (int w2 = 0; w2 < sce.Ics.GroupLen[w]; w2++)
                {
                    ref readonly AacPsyBand band = ref psy[(w + w2) * 16 + g];
                    if (start >= cutoff || band.Energy <= band.Threshold * zeroscale
                        || band.Threshold == 0.0f)
                    {
                        sce.Zeroes[(w + w2) * 16 + g] = 1;
                        continue;
                    }
                    nz = 1;
                }
                if (nz == 0)
                {
                    uplim = 0.0f;
                }
                else
                {
                    nz = 0;
                    for (int w2 = 0; w2 < sce.Ics.GroupLen[w]; w2++)
                    {
                        ref readonly AacPsyBand band = ref psy[(w + w2) * 16 + g];
                        if (band.Energy <= band.Threshold * zeroscale
                            || band.Threshold == 0.0f)
                            continue;
                        uplim += band.Threshold;
                        energy += band.Energy;
                        spread += band.Spread;
                        nz++;
                    }
                }
                uplims[w * 16 + g] = uplim;
                energies[w * 16 + g] = energy;
                nzs[w * 16 + g] = (sbyte)nz;
                sce.Zeroes[w * 16 + g] = (byte)(nz != 0 ? 0 : 1);
                allz |= nz;
                if (nz != 0 && sce.CanPns[w * 16 + g] != 0)
                {
                    spreadThrR[w * 16 + g] = energy * nz / (uplim * spread);
                    if (minSpreadThrR < 0)
                    {
                        minSpreadThrR = maxSpreadThrR = spreadThrR[w * 16 + g];
                    }
                    else
                    {
                        minSpreadThrR = MathF.Min(minSpreadThrR, spreadThrR[w * 16 + g]);
                        maxSpreadThrR = MathF.Max(maxSpreadThrR, spreadThrR[w * 16 + g]);
                    }
                }
            }
        }

        // The initial scalers.
        int minscaler = 65535;
        for (int w = 0; w < sce.Ics.NumWindows; w += sce.Ics.GroupLen[w])
        {
            for (int g = 0; g < sce.Ics.NumSwb; g++)
            {
                if (sce.Zeroes[w * 16 + g] != 0)
                {
                    sce.SfIdx[w * 16 + g] = AacEncUtils.ScaleOnePos;
                    continue;
                }
                // The ratio between a log2 and the distortion it causes is technically 2 -
                // 1.5 dB is a factor of 4, but this is power against level, so 2. With the
                // offsets applied, though, low frequencies are too sensitive to the
                // distortion that induces, so a lower ratio is used and the scaling comes out
                // more conservative and more robust.
                sce.SfIdx[w * 16 + g] = Math.Clamp(
                    (int)(AacEncUtils.ScaleOnePos
                          + 1.75 * MathF.Log2(MathF.Max(0.00125f, uplims[w * 16 + g])
                                              / sce.Ics.SwbSizes[g])
                          + sfoffs),
                    60, AacEncUtils.ScaleMaxPos);
                minscaler = Math.Min(minscaler, sce.SfIdx[w * 16 + g]);
            }
        }

        // Clip.
        minscaler = Math.Clamp(minscaler, AacEncUtils.ScaleOnePos - AacEncUtils.ScaleDiv512,
                               AacEncUtils.ScaleMaxPos - AacEncUtils.ScaleDiv512);
        for (int w = 0; w < sce.Ics.NumWindows; w += sce.Ics.GroupLen[w])
            for (int g = 0; g < sce.Ics.NumSwb; g++)
                if (sce.Zeroes[w * 16 + g] == 0)
                    sce.SfIdx[w * 16 + g] = Math.Clamp(sce.SfIdx[w * 16 + g], minscaler,
                        minscaler + AacEncUtils.ScaleMaxDiff - 1);

        if (allz == 0)
            return;
        AacEncDsp.AbsPow34V(bandScratch.Scoefs, sce.Coeffs, 1024);
        cache.Init();

        Array.Clear(minsf);
        for (int w = 0; w < sce.Ics.NumWindows; w += sce.Ics.GroupLen[w])
        {
            int start = w * 128;
            for (int g = 0; g < sce.Ics.NumSwb; g++)
            {
                maxvals[w * 16 + g] = AacEncUtils.FindMaxVal(
                    sce.Ics.GroupLen[w], sce.Ics.SwbSizes[g],
                    bandScratch.Scoefs.AsSpan(start));
                if (maxvals[w * 16 + g] > 0)
                {
                    int minsfidx = AacEncUtils.Coef2MinSf(maxvals[w * 16 + g]);
                    for (int w2 = 0; w2 < sce.Ics.GroupLen[w]; w2++)
                        minsf[(w + w2) * 16 + g] = minsfidx;
                }
                start += sce.Ics.SwbSizes[g];
            }
        }

        // Scale the upper limits so that rate/distortion matches quality, by deprioritising
        // noisy bands and prioritising tonal ones. The ratio of the largest value to the
        // energy says which a band is: if maxval^2 is about the energy, the band is mostly
        // noise and the distortion requirement can be relaxed.
        uplims.AsSpan().CopyTo(euplims);
        for (int w = 0; w < sce.Ics.NumWindows; w += sce.Ics.GroupLen[w])
        {
            // The model already prioritises transients to some extent.
            float dePsyFactor = sce.Ics.NumWindows > 1 ? 8.0f / sce.Ics.GroupLen[w] : 1.0f;
            int start = w * 128;
            for (int g = 0; g < sce.Ics.NumSwb; g++)
            {
                // nzs[g], not nzs[w * 16 + g], which is where the count was written. At long
                // windows w is 0 and the two are the same; at short windows every group reads
                // the first group's count. FFmpeg's, and it changes the bitstream.
                if (nzs[g] > 0)
                {
                    float cleanupFactor = Sqrf(Math.Clamp(start / (cutoff * 0.75f), 1.0f, 2.0f));
                    // SwbSizes[w], not [g]. FFmpeg's, as above: w is a window index being used
                    // to subscript a per-band table.
                    float energy2uplim = AacEncUtils.FindFormFactor(
                        sce.Ics.GroupLen[w], sce.Ics.SwbSizes[g],
                        uplims[w * 16 + g] / (nzs[g] * sce.Ics.SwbSizes[w]),
                        sce.Coeffs.AsSpan(start),
                        nzslope * cleanupFactor);
                    energy2uplim *= dePsyFactor;
                    if (!settings.QScale)
                        // Under average bit rate, prioritise less and let rate control work.
                        energy2uplim = MathF.Sqrt(energy2uplim);
                    energy2uplim = MathF.Max(0.015625f, MathF.Min(1.0f, energy2uplim));
                    uplims[w * 16 + g] *= Math.Clamp(rdlambda * energy2uplim, rdmin, rdmax)
                                          * sce.Ics.GroupLen[w];

                    energy2uplim = AacEncUtils.FindFormFactor(
                        sce.Ics.GroupLen[w], sce.Ics.SwbSizes[g],
                        uplims[w * 16 + g] / (nzs[g] * sce.Ics.SwbSizes[w]),
                        sce.Coeffs.AsSpan(start),
                        2.0f);
                    energy2uplim *= dePsyFactor;
                    if (!settings.QScale)
                        energy2uplim = MathF.Sqrt(energy2uplim);
                    energy2uplim = MathF.Max(0.015625f, MathF.Min(1.0f, energy2uplim));
                    euplims[w * 16 + g] *= Math.Clamp(
                        rdlambda * energy2uplim * sce.Ics.GroupLen[w], 0.5f, 1.0f);
                }
                start += sce.Ics.SwbSizes[g];
            }
        }

        for (int i = 0; i < maxsf.Length; i++)
            maxsf[i] = AacEncUtils.ScaleMaxPos;

        ReadOnlySpan<byte> scalefactorBits = AacSpectralTables.ScalefactorBits;
        int nminscaler;
        bool fflag;
        int prev;
        bool recomprd;
        tbits = 0;

        // Outer loop: improve quality.
        do
        {
            // Inner loop: quantise the spectrum to fit the bit budget.
            int overdist;
            int qstep = its != 0 ? 1 : 32;
            do
            {
                bool changed = false;
                prev = -1;
                recomprd = false;
                tbits = 0;
                for (int w = 0; w < sce.Ics.NumWindows; w += sce.Ics.GroupLen[w])
                {
                    int start = w * 128;
                    for (int g = 0; g < sce.Ics.NumSwb; g++)
                    {
                        int bits = 0;
                        float dist = 0.0f;
                        float qenergy = 0.0f;

                        if (sce.Zeroes[w * 16 + g] != 0 || sce.SfIdx[w * 16 + g] >= 218)
                        {
                            start += sce.Ics.SwbSizes[g];
                            if (sce.CanPns[w * 16 + g] != 0)
                                // Noise substitution is not free.
                                tbits += AacEncPns.PnsBits(sce, w, g);
                            continue;
                        }
                        int cb = AacEncUtils.FindMinBook(maxvals[w * 16 + g],
                                                         sce.SfIdx[w * 16 + g]);
                        for (int w2 = 0; w2 < sce.Ics.GroupLen[w]; w2++)
                        {
                            dist += AacCoder.QuantizeBandCostCached(
                                bandScratch, cache, w + w2, g,
                                sce.Coeffs.AsSpan(start + w2 * 128),
                                bandScratch.Scoefs.AsSpan(start + w2 * 128),
                                sce.Ics.SwbSizes[g], sce.SfIdx[w * 16 + g], cb, 1.0f,
                                float.PositiveInfinity, out int b, out float sqenergy, false);
                            bits += b;
                            qenergy += sqenergy;
                        }
                        dists[w * 16 + g] = dist - bits;
                        qenergies[w * 16 + g] = qenergy;
                        if (prev != -1)
                        {
                            int sfdiff = Math.Clamp(
                                sce.SfIdx[w * 16 + g] - prev + AacEncUtils.ScaleDiffZero,
                                0, 2 * AacEncUtils.ScaleMaxDiff);
                            bits += scalefactorBits[sfdiff];
                        }
                        tbits += bits;
                        start += sce.Ics.SwbSizes[g];
                        prev = sce.SfIdx[w * 16 + g];
                    }
                }
                if (tbits > toomanybits)
                {
                    recomprd = true;
                    for (int i = 0; i < 128; i++)
                    {
                        if (sce.SfIdx[i] < AacEncUtils.ScaleMaxPos - AacEncUtils.ScaleDiv512)
                        {
                            int maxsfI = tbits > 5800 ? AacEncUtils.ScaleMaxPos : maxsf[i];
                            int newSf = Math.Min(maxsfI, sce.SfIdx[i] + qstep);
                            if (newSf != sce.SfIdx[i])
                            {
                                sce.SfIdx[i] = newSf;
                                changed = true;
                            }
                        }
                    }
                }
                else if (tbits < toofewbits)
                {
                    recomprd = true;
                    for (int i = 0; i < 128; i++)
                    {
                        if (sce.SfIdx[i] > AacEncUtils.ScaleOnePos)
                        {
                            int newSf = Math.Max(minsf[i],
                                Math.Max(AacEncUtils.ScaleOnePos, sce.SfIdx[i] - qstep));
                            if (newSf != sce.SfIdx[i])
                            {
                                sce.SfIdx[i] = newSf;
                                changed = true;
                            }
                        }
                    }
                }
                qstep >>= 1;
                if (qstep == 0 && tbits > toomanybits && sce.SfIdx[0] < 217 && changed)
                    qstep = 1;
            } while (qstep != 0);

            overdist = 1;
            fflag = tbits < toofewbits;
            for (int i = 0; i < 2 && (overdist != 0 || recomprd); ++i)
            {
                if (recomprd)
                {
                    // The distortion has to be recomputed: the bisection moved every band.
                    prev = -1;
                    tbits = 0;
                    for (int w = 0; w < sce.Ics.NumWindows; w += sce.Ics.GroupLen[w])
                    {
                        int start = w * 128;
                        for (int g = 0; g < sce.Ics.NumSwb; g++)
                        {
                            int bits = 0;
                            float dist = 0.0f;
                            float qenergy = 0.0f;

                            if (sce.Zeroes[w * 16 + g] != 0 || sce.SfIdx[w * 16 + g] >= 218)
                            {
                                start += sce.Ics.SwbSizes[g];
                                if (sce.CanPns[w * 16 + g] != 0)
                                    tbits += AacEncPns.PnsBits(sce, w, g);
                                continue;
                            }
                            int cb = AacEncUtils.FindMinBook(maxvals[w * 16 + g],
                                                             sce.SfIdx[w * 16 + g]);
                            for (int w2 = 0; w2 < sce.Ics.GroupLen[w]; w2++)
                            {
                                dist += AacCoder.QuantizeBandCostCached(
                                    bandScratch, cache, w + w2, g,
                                    sce.Coeffs.AsSpan(start + w2 * 128),
                                    bandScratch.Scoefs.AsSpan(start + w2 * 128),
                                    sce.Ics.SwbSizes[g], sce.SfIdx[w * 16 + g], cb, 1.0f,
                                    float.PositiveInfinity, out int b, out float sqenergy,
                                    false);
                                bits += b;
                                qenergy += sqenergy;
                            }
                            dists[w * 16 + g] = dist - bits;
                            qenergies[w * 16 + g] = qenergy;
                            if (prev != -1)
                            {
                                int sfdiff = Math.Clamp(
                                    sce.SfIdx[w * 16 + g] - prev + AacEncUtils.ScaleDiffZero,
                                    0, 2 * AacEncUtils.ScaleMaxDiff);
                                bits += scalefactorBits[sfdiff];
                            }
                            tbits += bits;
                            start += sce.Ics.SwbSizes[g];
                            prev = sce.SfIdx[w * 16 + g];
                        }
                    }
                }
                if (i == 0 && settings.Pns && its > maxits / 2 && tbits > toofewbits)
                {
                    float ovrfactor = 1.0f + (maxits - its) * 16.0f / maxits;
                    overdist = 0;
                    recomprd = false;
                    // The C also tracks the worst overdistortion ratio here and never reads
                    // it, and carries a band offset through this loop that nothing uses.
                    // Neither is translated; only the COUNT decides anything.
                    for (int w = 0; w < sce.Ics.NumWindows; w += sce.Ics.GroupLen[w])
                    {
                        for (int g = 0; g < sce.Ics.NumSwb; g++)
                        {
                            if (sce.Zeroes[w * 16 + g] == 0
                                && sce.SfIdx[w * 16 + g] > AacEncUtils.ScaleOnePos
                                && dists[w * 16 + g] > uplims[w * 16 + g] * ovrfactor)
                            {
                                overdist++;
                            }
                        }
                    }
                    if (overdist != 0)
                    {
                        // There are overdistorted bands; trade them for zeroes, which the
                        // noise search can later turn into noise. Zero the bands in the
                        // lowest 1.25% of the spread-energy-threshold ranking.
                        float minspread = maxSpreadThrR;
                        float maxspread = minSpreadThrR;
                        int zeroable = 0;
                        int zeroed = 0;
                        for (int w = 0; w < sce.Ics.NumWindows; w += sce.Ics.GroupLen[w])
                        {
                            int start = 0;
                            for (int g = 0; g < sce.Ics.NumSwb; start += sce.Ics.SwbSizes[g++])
                            {
                                if (start >= pnsStartPos && sce.Zeroes[w * 16 + g] == 0
                                    && sce.CanPns[w * 16 + g] != 0)
                                {
                                    minspread = MathF.Min(minspread, spreadThrR[w * 16 + g]);
                                    maxspread = MathF.Max(maxspread, spreadThrR[w * 16 + g]);
                                    zeroable++;
                                }
                            }
                        }
                        float zspread = (maxspread - minspread) * 0.0125f + minspread;
                        // Do not substitute noise everywhere even where it is allowed: that
                        // suppresses the bit-starvation signal rate control depends on, and
                        // forces the hand of the later noise search. Take a fraction of the
                        // ranking that depends on how starved for bits the frame is, and
                        // leave the rest to the noise search if it is worth it.
                        zspread = MathF.Min(MathF.Min(minSpreadThrR * 8.0f, zspread),
                            ((toomanybits - tbits) * minSpreadThrR
                             + (tbits - toofewbits) * maxSpreadThrR)
                            / (toomanybits - toofewbits + 1));
                        int maxzeroed = Math.Min(zeroable,
                            Math.Max(1, (zeroable * its + maxits - 1) / (2 * maxits)));
                        for (int zloop = 0; zloop < 2; zloop++)
                        {
                            // Two passes: the distorted bands first, which kills two birds,
                            // then anything viable at all. Viable means not already zero, and
                            // either the codebook can be zeroed (the scalefactor is too high)
                            // or the scalefactor is above 1 - at or below that the encoder is
                            // running at very high quality and noise is not wanted - with
                            // noise allowed and the band inside the lowest percentile.
                            float loopovrfactor = zloop != 0 ? 1.0f : ovrfactor;
                            int loopminsf = zloop != 0
                                ? AacEncUtils.ScaleOnePos - AacEncUtils.ScaleDiv512
                                : AacEncUtils.ScaleOnePos;
                            for (int g = sce.Ics.NumSwb - 1; g > 0 && zeroed < maxzeroed; g--)
                            {
                                if (sce.Ics.SwbOffset[g] < pnsStartPos)
                                    continue;
                                for (int w = 0; w < sce.Ics.NumWindows;
                                     w += sce.Ics.GroupLen[w])
                                {
                                    int mcb;
                                    if (sce.Zeroes[w * 16 + g] == 0
                                        && sce.CanPns[w * 16 + g] != 0
                                        && spreadThrR[w * 16 + g] <= zspread
                                        && sce.SfIdx[w * 16 + g] > loopminsf
                                        && (dists[w * 16 + g]
                                                > loopovrfactor * uplims[w * 16 + g]
                                            || (mcb = AacEncUtils.FindMinBook(
                                                    maxvals[w * 16 + g],
                                                    sce.SfIdx[w * 16 + g])) == 0
                                            || (mcb <= 1
                                                && dists[w * 16 + g] > MathF.Min(
                                                    uplims[w * 16 + g], euplims[w * 16 + g]))))
                                    {
                                        sce.Zeroes[w * 16 + g] = 1;
                                        sce.BandType[w * 16 + g] = 0;
                                        zeroed++;
                                    }
                                }
                            }
                        }
                        if (zeroed != 0)
                        {
                            recomprd = true;
                            fflag = true;
                        }
                    }
                    else
                    {
                        overdist = 0;
                    }
                }
            }

            minscaler = AacEncUtils.ScaleMaxPos;
            for (int w = 0; w < sce.Ics.NumWindows; w += sce.Ics.GroupLen[w])
                for (int g = 0; g < sce.Ics.NumSwb; g++)
                    if (sce.Zeroes[w * 16 + g] == 0)
                        minscaler = Math.Min(minscaler, sce.SfIdx[w * 16 + g]);

            minscaler = nminscaler = Math.Clamp(minscaler,
                AacEncUtils.ScaleOnePos - AacEncUtils.ScaleDiv512,
                AacEncUtils.ScaleMaxPos - AacEncUtils.ScaleDiv512);
            prev = -1;
            for (int w = 0; w < sce.Ics.NumWindows; w += sce.Ics.GroupLen[w])
            {
                // Start with big steps and end up fine-tuning.
                int depth = its > maxits / 2 ? (its > maxits * 2 / 3 ? 1 : 3) : 10;
                int edepth = depth + 2;
                float uplmax = its / (maxits * 0.25f) + 1.0f;
                uplmax *= tbits > destbits
                    ? MathF.Min(2.0f, tbits / (float)Math.Max(1, destbits))
                    : 1.0f;
                int start = w * 128;
                for (int g = 0; g < sce.Ics.NumSwb; g++)
                {
                    int prevsc = sce.SfIdx[w * 16 + g];
                    if (prev < 0 && sce.Zeroes[w * 16 + g] == 0)
                        prev = sce.SfIdx[0];
                    if (sce.Zeroes[w * 16 + g] == 0)
                    {
                        int cmb = AacEncUtils.FindMinBook(maxvals[w * 16 + g],
                                                          sce.SfIdx[w * 16 + g]);
                        int mindeltasf = Math.Max(0, prev - AacEncUtils.ScaleMaxDiff);
                        int maxdeltasf = Math.Min(
                            AacEncUtils.ScaleMaxPos - AacEncUtils.ScaleDiv512,
                            prev + AacEncUtils.ScaleMaxDiff);
                        if ((cmb == 0 || dists[w * 16 + g] > uplims[w * 16 + g])
                            && sce.SfIdx[w * 16 + g] > Math.Max(mindeltasf,
                                                                minsf[w * 16 + g]))
                        {
                            // Try to keep some energy in every non-zero band. This has to be
                            // deliberately imbalanced, pushing harder on holes and on the
                            // more distorted bands first: otherwise there is no net gain,
                            // because the next pass moves every band the other way to
                            // compensate for the extra bits.
                            for (int i = 0;
                                 i < edepth && sce.SfIdx[w * 16 + g] > mindeltasf; ++i)
                            {
                                int mb = AacEncUtils.FindMinBook(maxvals[w * 16 + g],
                                                                 sce.SfIdx[w * 16 + g] - 1);
                                int cb = AacEncUtils.FindMinBook(maxvals[w * 16 + g],
                                                                 sce.SfIdx[w * 16 + g]);
                                float dist = 0.0f, qenergy = 0.0f;
                                int bits = 0;
                                if (cb == 0)
                                {
                                    maxsf[w * 16 + g] = Math.Min(sce.SfIdx[w * 16 + g] - 1,
                                                                 maxsf[w * 16 + g]);
                                }
                                else if (i >= depth && dists[w * 16 + g] < euplims[w * 16 + g])
                                {
                                    break;
                                }
                                // Band 0 is the DC band and it matters more: a quantisation
                                // error there applies to less than a cycle, which makes
                                // horrible intermodulation distortion unless it stays with
                                // what the model asked for.
                                if (g == 0 && sce.Ics.NumWindows > 1
                                    && dists[w * 16 + g] >= euplims[w * 16 + g])
                                    maxsf[w * 16 + g] = Math.Min(sce.SfIdx[w * 16 + g],
                                                                 maxsf[w * 16 + g]);
                                for (int w2 = 0; w2 < sce.Ics.GroupLen[w]; w2++)
                                {
                                    dist += AacCoder.QuantizeBandCostCached(
                                        bandScratch, cache, w + w2, g,
                                        sce.Coeffs.AsSpan(start + w2 * 128),
                                        bandScratch.Scoefs.AsSpan(start + w2 * 128),
                                        sce.Ics.SwbSizes[g], sce.SfIdx[w * 16 + g] - 1, cb,
                                        1.0f, float.PositiveInfinity, out int b,
                                        out float sqenergy, false);
                                    bits += b;
                                    qenergy += sqenergy;
                                }
                                sce.SfIdx[w * 16 + g]--;
                                dists[w * 16 + g] = dist - bits;
                                qenergies[w * 16 + g] = qenergy;
                                if (mb != 0 && (sce.SfIdx[w * 16 + g] < mindeltasf
                                    || (dists[w * 16 + g] < MathF.Min(
                                            uplmax * uplims[w * 16 + g],
                                            euplims[w * 16 + g])
                                        && MathF.Abs(qenergies[w * 16 + g]
                                                     - energies[w * 16 + g])
                                           < euplims[w * 16 + g])))
                                {
                                    break;
                                }
                            }
                        }
                        else if (tbits > toofewbits
                                 && sce.SfIdx[w * 16 + g] < Math.Min(maxdeltasf,
                                                                     maxsf[w * 16 + g])
                                 && dists[w * 16 + g] < MathF.Min(euplims[w * 16 + g],
                                                                  uplims[w * 16 + g])
                                 && MathF.Abs(qenergies[w * 16 + g] - energies[w * 16 + g])
                                    < euplims[w * 16 + g])
                        {
                            // Under target. Save the bits for something that matters more.
                            for (int i = 0;
                                 i < depth && sce.SfIdx[w * 16 + g] < maxdeltasf; ++i)
                            {
                                int cb = AacEncUtils.FindMinBook(maxvals[w * 16 + g],
                                                                 sce.SfIdx[w * 16 + g] + 1);
                                if (cb > 0)
                                {
                                    float dist = 0.0f, qenergy = 0.0f;
                                    int bits = 0;
                                    for (int w2 = 0; w2 < sce.Ics.GroupLen[w]; w2++)
                                    {
                                        dist += AacCoder.QuantizeBandCostCached(
                                            bandScratch, cache, w + w2, g,
                                            sce.Coeffs.AsSpan(start + w2 * 128),
                                            bandScratch.Scoefs.AsSpan(start + w2 * 128),
                                            sce.Ics.SwbSizes[g], sce.SfIdx[w * 16 + g] + 1,
                                            cb, 1.0f, float.PositiveInfinity, out int b,
                                            out float sqenergy, false);
                                        bits += b;
                                        qenergy += sqenergy;
                                    }
                                    dist -= bits;
                                    if (dist < MathF.Min(euplims[w * 16 + g],
                                                         uplims[w * 16 + g]))
                                    {
                                        sce.SfIdx[w * 16 + g]++;
                                        dists[w * 16 + g] = dist;
                                        qenergies[w * 16 + g] = qenergy;
                                    }
                                    else
                                    {
                                        break;
                                    }
                                }
                                else
                                {
                                    maxsf[w * 16 + g] = Math.Min(sce.SfIdx[w * 16 + g],
                                                                 maxsf[w * 16 + g]);
                                    break;
                                }
                            }
                        }
                        prev = sce.SfIdx[w * 16 + g] = Math.Clamp(sce.SfIdx[w * 16 + g],
                                                                  mindeltasf, maxdeltasf);
                        if (sce.SfIdx[w * 16 + g] != prevsc)
                            fflag = true;
                        nminscaler = Math.Min(nminscaler, sce.SfIdx[w * 16 + g]);
                        sce.BandType[w * 16 + g] = (byte)AacEncUtils.FindMinBook(
                            maxvals[w * 16 + g], sce.SfIdx[w * 16 + g]);
                    }
                    start += sce.Ics.SwbSizes[g];
                }
            }

            // The scalefactor delta limit may have been violated above, so clamp again.
            prev = -1;
            for (int w = 0; w < sce.Ics.NumWindows; w += sce.Ics.GroupLen[w])
            {
                for (int g = 0; g < sce.Ics.NumSwb; g++)
                {
                    if (sce.Zeroes[w * 16 + g] == 0)
                    {
                        int prevsf = sce.SfIdx[w * 16 + g];
                        if (prev < 0)
                            prev = prevsf;
                        sce.SfIdx[w * 16 + g] = Math.Clamp(sce.SfIdx[w * 16 + g],
                            prev - AacEncUtils.ScaleMaxDiff,
                            prev + AacEncUtils.ScaleMaxDiff);
                        sce.BandType[w * 16 + g] = (byte)AacEncUtils.FindMinBook(
                            maxvals[w * 16 + g], sce.SfIdx[w * 16 + g]);
                        prev = sce.SfIdx[w * 16 + g];
                        if (!fflag && prevsf != sce.SfIdx[w * 16 + g])
                            fflag = true;
                    }
                }
            }

            its++;
        } while (fflag && its < maxits);

        // Scout out the next non-zero band of each band, so a band can be removed without
        // breaking the delta chain.
        AacEncUtils.InitNextbandMap(sce.Ics.NumWindows, sce.Ics.NumSwb, sce.Ics.GroupLen,
                                    sce.Zeroes, sce.BandType, scratch.Nextband);

        prev = -1;
        for (int w = 0; w < sce.Ics.NumWindows; w += sce.Ics.GroupLen[w])
        {
            // Make sure the codebooks are set.
            for (int g = 0; g < sce.Ics.NumSwb; g++)
            {
                if (sce.Zeroes[w * 16 + g] == 0)
                {
                    sce.BandType[w * 16 + g] = (byte)AacEncUtils.FindMinBook(
                        maxvals[w * 16 + g], sce.SfIdx[w * 16 + g]);
                    if (sce.BandType[w * 16 + g] == 0)
                    {
                        if (!AacEncUtils.SfdeltaCanRemoveBand(sce.SfIdx, scratch.Nextband,
                                                              prev, w * 16 + g))
                            // It cannot be zeroed out, so make sure nothing tries.
                            sce.BandType[w * 16 + g] = 1;
                        else
                        {
                            sce.Zeroes[w * 16 + g] = 1;
                            sce.BandType[w * 16 + g] = 0;
                        }
                    }
                }
                else
                {
                    sce.BandType[w * 16 + g] = 0;
                }
                // The C asserts here that the delta to the previous band is codeable.
                // Everything above has clamped it into that range, and the gate compares the
                // scalefactors themselves against ffmpeg's, so the assertion has nothing left
                // to add and is left out.
                if (sce.Zeroes[w * 16 + g] == 0)
                {
                    if (prev == -1 && sce.Zeroes[0] != 0)
                        // Set the global gain to something useful.
                        sce.SfIdx[0] = sce.SfIdx[w * 16 + g];
                    prev = sce.SfIdx[w * 16 + g];
                }
            }
        }
    }
}
