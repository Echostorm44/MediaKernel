// MediaKernel - the AAC encoder's codebook selector
//
// A translation of libavcodec/aaccoder_trellis.h. The quantiser has already chosen a
// scalefactor for every band and marked the ones it wants zeroed; this decides which of the
// fifteen coding paths each surviving band is written with, and writes the band_info section
// of the bitstream that says so.
//
// It is a Viterbi search rather than a per-band choice because the codebook is not coded per
// band: a run of bands sharing a codebook costs four bits plus one run length, so a band may
// be worth coding with a codebook that is wrong for it alone to extend a run.

using System;
using MediaKernel.Core.Codecs;

namespace MediaKernel.Core.Codecs.AAC.Encoder;

/// <summary><c>aaccoder_trellis.h</c>: the codebook run selector.</summary>
internal static class AacCoderTrellis
{
    /// <summary>
    /// <c>TrellisBandCodingPath</c>: one point of the search - what the cheapest path that
    /// reaches this band with this codebook costs, where it came from, and how long the run
    /// of this codebook ending here is.
    /// </summary>
    internal struct BandCodingPath
    {
        public int PrevIdx;
        public float Cost;
        public int Run;
    }

    /// <summary>
    /// The trellis itself and the stack the backward-linked path is unwound onto. The C
    /// declares all three on the stack of a function called once per window group of every
    /// channel of every frame; 1,800 path points is far past the size worth putting there, so
    /// the caller holds one of these for the life of the encoder.
    /// </summary>
    internal sealed class Scratch
    {
        /// <summary><c>path[120][CB_TOT_ALL]</c>, flattened: <c>[swb * CbTotAll + cb]</c>.</summary>
        public readonly BandCodingPath[] Path = new BandCodingPath[120 * AacEncTables.CbTotAll];

        public readonly int[] StackRun = new int[120];
        public readonly int[] StackCb = new int[120];
    }

    /// <summary>
    /// <c>codebook_trellis_rate</c>: choose the codebook of every band in one window group and
    /// write the band_info that codes the choice.
    /// </summary>
    /// <remarks>
    /// Writes <c>sce.BandType</c> and <c>sce.Zeroes</c> as well as the bitstream - a band the
    /// search gives codebook 0 becomes a zeroed band, whatever the quantiser thought.
    ///
    /// <paramref name="lambda"/> is carried because the C's signature carries it, and the C
    /// does not use it either: the band costs here are pure bit counts, which is what makes
    /// this a rate search rather than a rate-distortion one.
    /// </remarks>
    public static void CodebookTrellisRate(
        Scratch scratch, AacCoder.BandCostScratch bandScratch, PutBitContext pb,
        AacSingleChannelElement sce, int win, int groupLen, float lambda)
    {
        BandCodingPath[] path = scratch.Path;
        const int cbTotAll = AacEncTables.CbTotAll;

        int maxSfb = sce.Ics.MaxSfb;
        int runBits = sce.Ics.NumWindows == 1 ? 5 : 3;
        int runEsc = (1 << runBits) - 1;
        ReadOnlySpan<byte> runValueBits = AacEncTables.RunValueBits(sce.Ics.NumWindows == 8 ? 1 : 0);
        ReadOnlySpan<byte> cbOutMap = AacEncTables.CbOutMap;
        ReadOnlySpan<byte> cbInMap = AacEncTables.CbInMap;

        float nextMinBits = float.PositiveInfinity;
        int nextMinCb = 0;

        AacEncDsp.AbsPow34V(bandScratch.Scoefs, sce.Coeffs, 1024);
        int start = win * 128;
        for (int cb = 0; cb < cbTotAll; cb++)
        {
            path[cb].Cost = runBits + 4;
            path[cb].PrevIdx = -1;
            path[cb].Run = 0;
        }

        for (int swb = 0; swb < maxSfb; swb++)
        {
            int size = sce.Ics.SwbSizes[swb];
            int here = swb * cbTotAll;
            int next = (swb + 1) * cbTotAll;

            if (sce.Zeroes[win * 16 + swb] != 0)
            {
                float costStayHere = path[here].Cost;
                float costGetHere = nextMinBits + runBits + 4;
                if (runValueBits[path[here].Run] != runValueBits[path[here].Run + 1])
                    costStayHere += runBits;
                if (costGetHere < costStayHere)
                {
                    path[next].PrevIdx = nextMinCb;
                    path[next].Cost = costGetHere;
                    path[next].Run = 1;
                }
                else
                {
                    path[next].PrevIdx = 0;
                    path[next].Cost = costStayHere;
                    path[next].Run = path[here].Run + 1;
                }
                nextMinBits = path[next].Cost;
                nextMinCb = 0;
                for (int cb = 1; cb < cbTotAll; cb++)
                {
                    // 61450 rather than infinity: the costs are summed, and a run that has to
                    // pass through a zeroed band must still come out finite so the comparison
                    // below can tell two impossible paths apart.
                    path[next + cb].Cost = 61450;
                    path[next + cb].PrevIdx = -1;
                    path[next + cb].Run = 0;
                }
            }
            else
            {
                float minBits = nextMinBits;
                int minCb = nextMinCb;
                int startCb = cbInMap[sce.BandType[win * 16 + swb]];
                nextMinBits = float.PositiveInfinity;
                nextMinCb = 0;
                for (int cb = 0; cb < startCb; cb++)
                {
                    path[next + cb].Cost = 61450;
                    path[next + cb].PrevIdx = -1;
                    path[next + cb].Run = 0;
                }
                for (int cb = startCb; cb < cbTotAll; cb++)
                {
                    // From 12 up the paths are noise and intensity stereo, which carry no
                    // spectral data: they are available only to a band the earlier stages
                    // already put in exactly that mode.
                    if (cb >= 12 && sce.BandType[win * 16 + swb] != cbOutMap[cb])
                    {
                        path[next + cb].Cost = 61450;
                        path[next + cb].PrevIdx = -1;
                        path[next + cb].Run = 0;
                        continue;
                    }
                    float bits = 0.0f;
                    for (int w = 0; w < groupLen; w++)
                    {
                        bits += AacCoder.QuantizeBandCostBits(
                            bandScratch, sce.Coeffs.AsSpan(start + w * 128),
                            bandScratch.Scoefs.AsSpan(start + w * 128), size,
                            sce.SfIdx[win * 16 + swb], cbOutMap[cb], 0,
                            float.PositiveInfinity);
                    }
                    float costStayHere = path[here + cb].Cost + bits;
                    float costGetHere = minBits + bits + runBits + 4;
                    if (runValueBits[path[here + cb].Run] != runValueBits[path[here + cb].Run + 1])
                        costStayHere += runBits;
                    if (costGetHere < costStayHere)
                    {
                        path[next + cb].PrevIdx = minCb;
                        path[next + cb].Cost = costGetHere;
                        path[next + cb].Run = 1;
                    }
                    else
                    {
                        path[next + cb].PrevIdx = cb;
                        path[next + cb].Cost = costStayHere;
                        path[next + cb].Run = path[here + cb].Run + 1;
                    }
                    if (path[next + cb].Cost < nextMinBits)
                    {
                        nextMinBits = path[next + cb].Cost;
                        nextMinCb = cb;
                    }
                }
            }
            start += sce.Ics.SwbSizes[swb];
        }

        // Unwind the backward-linked list. Each point knows the length of the run ending at
        // it, so the predecessor is read at the point BEFORE that run started.
        int stackLen = 0;
        int idx = 0;
        for (int cb = 1; cb < cbTotAll; cb++)
            if (path[maxSfb * cbTotAll + cb].Cost < path[maxSfb * cbTotAll + idx].Cost)
                idx = cb;
        int ppos = maxSfb;
        while (ppos > 0)
        {
            int cb = idx;
            int run = path[ppos * cbTotAll + cb].Run;
            scratch.StackRun[stackLen] = run;
            scratch.StackCb[stackLen] = cb;
            idx = path[(ppos - run + 1) * cbTotAll + cb].PrevIdx;
            ppos -= run;
            stackLen++;
        }

        start = 0;
        for (int i = stackLen - 1; i >= 0; i--)
        {
            int cb = cbOutMap[scratch.StackCb[i]];
            pb.PutBits(4, (uint)cb);
            int count = scratch.StackRun[i];
            sce.Zeroes.AsSpan(win * 16 + start, count).Fill((byte)(cb != 0 ? 0 : 1));
            for (int j = 0; j < count; j++)
            {
                sce.BandType[win * 16 + start] = (byte)cb;
                start++;
            }
            while (count >= runEsc)
            {
                pb.PutBits(runBits, (uint)runEsc);
                count -= runEsc;
            }
            pb.PutBits(runBits, (uint)count);
        }
    }
}
