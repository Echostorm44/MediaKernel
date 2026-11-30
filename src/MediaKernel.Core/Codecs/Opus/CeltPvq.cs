// Licensed under the MIT License.
// Faithful port of FFmpeg's libavcodec/opus/pvq.c — CELT PVQ (Pyramid Vector Quantization) decoder.

using System;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace MediaKernel.Core.Codecs.Opus;

/// <summary>
/// CELT PVQ (Pyramid Vector Quantization) decoder.
/// Ported from FFmpeg's pvq.c — decode-only path.
/// </summary>
public sealed class CeltPvq
{
    // Work buffers (allocated once, reused across frames)
    private readonly int[] qcoeff = new int[256];
    private readonly float[] hadamardTmp = new float[256];

    /// <summary>Gets the PVQ U-table value: U(n, k) = pvq_u_row[min(n,k)][max(n,k)].</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint PvqU(int n, int k)
    {
        int mn = Math.Min(n, k);
        int mx = Math.Max(n, k);
        return CeltTables.PvqU[CeltTables.PvqURowOffset[mn] + mx];
    }

    /// <summary>V(n, k) = U(n, k) + U(n, k+1).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint PvqV(int n, int k)
    {
        return PvqU(n, k) + PvqU(n, k + 1);
    }

    /// <summary>
    /// Approximate cosine for CELT angle coding. Port of celt_cos().
    /// Input x is in Q15 (0..16384 = 0..pi/2). Returns Q15 result.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CeltCos(int x)
    {
        x = (x * x + 4096) >> 13;
        x = (32767 - x) + RoundMul16(x, -7651 + RoundMul16(x, 8277 + RoundMul16(-626, x)));
        return x + 1;
    }

    /// <summary>
    /// Log2(tan(angle)) approximation for mid/side bit allocation.
    /// Port of celt_log2tan().
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CeltLog2Tan(int isin, int icos)
    {
        int lc = OpusIlog(icos);
        int ls = OpusIlog(isin);
        icos <<= 15 - lc;
        isin <<= 15 - ls;
        return (ls << 11) - (lc << 11) +
               RoundMul16(isin, RoundMul16(isin, -2597) + 7932) -
               RoundMul16(icos, RoundMul16(icos, -2597) + 7932);
    }

    /// <summary>opus_ilog(i) = av_log2(i) + !!i</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int OpusIlog(int i)
    {
        if (i <= 0) return 0;
        return BitOperations.Log2((uint)i) + 1;
    }

    /// <summary>ROUND_MUL16(a, b) = ((a*b) + 16384) >> 15</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int RoundMul16(int a, int b)
    {
        return (a * b + 16384) >> 15;
    }

    /// <summary>
    /// Binary search to convert bits to pulse count using cache table.
    /// Port of celt_bits2pulses().
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Bits2Pulses(ReadOnlySpan<byte> cache, int bits)
    {
        int low = 0;
        int high = cache[0];
        bits--;

        for (int i = 0; i < 6; i++)
        {
            int center = (low + high + 1) >> 1;
            if (cache[center] >= bits)
                high = center;
            else
                low = center;
        }

        return (bits - (low == 0 ? -1 : cache[low]) <= cache[high] - bits) ? low : high;
    }

    /// <summary>
    /// Convert pulse count to bits using cache table.
    /// Port of celt_pulses2bits().
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Pulses2Bits(ReadOnlySpan<byte> cache, int pulses)
    {
        return pulses == 0 ? 0 : cache[pulses] + 1;
    }

    /// <summary>
    /// Normalize residual: X[i] = g * iy[i].
    /// Port of celt_normalize_residual().
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void NormalizeResidual(ReadOnlySpan<int> iy, Span<float> X, int N, float g)
    {
        for (int i = 0; i < N; i++)
            X[i] = g * iy[i];
    }

    /// <summary>
    /// <c>celt_exp_rotation</c>: the spreading rotation, in either direction.
    /// </summary>
    /// <param name="encode">
    /// The C's <c>encode</c> parameter. It is not a cosmetic flag: the two directions apply the
    /// same two rotations in the OPPOSITE ORDER and with the sine negated, because the encoder
    /// has to undo what the decoder will apply. Reusing the decode direction on the encode side
    /// produces a plausible spectrum that the decoder then rotates the wrong way twice.
    /// </param>
    internal static void ExpRotation(Span<float> X, int len, int stride, int K, CeltSpread spread,
                                    bool encode)
    {
        if (2 * K >= len || spread == CeltSpread.None)
            return;

        float gain = (float)len / (len + (20 - 5 * (int)spread) * K);

        // DOUBLE, and narrowed once at the end, because that is what the C does:
        //
        //     theta = M_PI * gain * gain / 4;
        //
        // M_PI is a double literal, so gain is promoted and the whole expression is evaluated
        // in double before being assigned to a float. Computing it in float instead - with
        // MathF.PI, which looks like the natural translation - rounds three times instead of
        // once and lands one ulp away. That is enough to move cosf/sinf and so every
        // coefficient of the band.
        float theta = (float)(Math.PI * gain * gain / 4);

        float c = MathF.Cos(theta);
        float s = MathF.Sin(theta);

        int stride2 = 0;
        if (len >= stride << 3)
        {
            stride2 = 1;
            while ((stride2 * stride2 + stride2) * stride + (stride >> 2) < len)
                stride2++;
        }

        int subLen = len / stride;
        for (int i = 0; i < stride; i++)
        {
            var sub = X.Slice(i * subLen, subLen);

            if (encode)
            {
                // stride 1 FIRST and -s, then stride2 with (s, -c).
                ExpRotationImpl(sub, subLen, 1, c, -s);
                if (stride2 > 0)
                    ExpRotationImpl(sub, subLen, stride2, s, -c);
            }
            else
            {
                if (stride2 > 0)
                    ExpRotationImpl(sub, subLen, stride2, s, c);
                ExpRotationImpl(sub, subLen, 1, c, s);
            }
        }
    }

    /// <summary>Port of celt_exp_rotation_impl().</summary>
    private static void ExpRotationImpl(Span<float> X, int len, int stride, float c, float s)
    {
        // Forward pass
        for (int i = 0; i < len - stride; i++)
        {
            float x1 = X[i];
            float x2 = X[i + stride];
            X[i + stride] = c * x2 + s * x1;
            X[i] = c * x1 - s * x2;
        }

        // Reverse pass
        for (int i = len - 2 * stride - 1; i >= 0; i--)
        {
            float x1 = X[i];
            float x2 = X[i + stride];
            X[i + stride] = c * x2 + s * x1;
            X[i] = c * x1 - s * x2;
        }
    }

    /// <summary>
    /// Extract collapse mask from quantized vector.
    /// Port of celt_extract_collapse_mask().
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint ExtractCollapseMask(ReadOnlySpan<int> iy, int N, int B)
    {
        if (B <= 1)
            return 1;

        int N0 = N / B;
        uint mask = 0;
        for (int i = 0; i < B; i++)
            for (int j = 0; j < N0; j++)
                if (iy[i * N0 + j] != 0)
                    mask |= 1u << i;
        return mask;
    }

    /// <summary>
    /// Stereo merge: combine mid and side into left and right.
    /// Port of celt_stereo_merge().
    /// </summary>
    private static void StereoMerge(Span<float> X, Span<float> Y, float mid, int N)
    {
        float xp = 0, side = 0;
        for (int i = 0; i < N; i++)
        {
            xp += X[i] * Y[i];
            side += Y[i] * Y[i];
        }

        xp *= mid;
        float mid2 = mid;
        float e0 = mid2 * mid2 + side - 2 * xp;
        float e1 = mid2 * mid2 + side + 2 * xp;

        if (e0 < 6e-4f || e1 < 6e-4f)
        {
            X.Slice(0, N).CopyTo(Y);
            return;
        }

        float gain0 = 1.0f / MathF.Sqrt(e0);
        float gain1 = 1.0f / MathF.Sqrt(e1);

        for (int i = 0; i < N; i++)
        {
            float v0 = mid * X[i];
            float v1 = Y[i];
            X[i] = gain0 * (v0 - v1);
            Y[i] = gain1 * (v0 + v1);
        }
    }

    /// <summary>
    /// Interleave with Hadamard ordering. Port of celt_interleave_hadamard().
    /// </summary>
    private void InterleaveHadamard(Span<float> X, int N0, int stride, bool hadamard)
    {
        int N = N0 * stride;
        ReadOnlySpan<byte> order = CeltTables.HadamardOrder;
        int orderOffset = hadamard ? stride - 2 : 30;

        for (int i = 0; i < stride; i++)
            for (int j = 0; j < N0; j++)
                hadamardTmp[j * stride + i] = X[order[orderOffset + i] * N0 + j];

        hadamardTmp.AsSpan(0, N).CopyTo(X);
    }

    /// <summary>
    /// Deinterleave with Hadamard ordering. Port of celt_deinterleave_hadamard().
    /// </summary>
    private void DeinterleaveHadamard(Span<float> X, int N0, int stride, bool hadamard)
    {
        int N = N0 * stride;
        ReadOnlySpan<byte> order = CeltTables.HadamardOrder;
        int orderOffset = hadamard ? stride - 2 : 30;

        for (int i = 0; i < stride; i++)
            for (int j = 0; j < N0; j++)
                hadamardTmp[order[orderOffset + i] * N0 + j] = X[j * stride + i];

        hadamardTmp.AsSpan(0, N).CopyTo(X);
    }

    /// <summary>
    /// Haar wavelet transform for time-frequency resolution changes.
    /// Port of celt_haar1().
    /// </summary>
    private static void Haar1(Span<float> X, int N0, int stride)
    {
        // M_SQRT1_2 IS A DOUBLE LITERAL, so each product is evaluated in double and narrowed
        // once on assignment to the float array. This read MathF.Sqrt(0.5f) - a float - which
        // rounds the multiply as well as the store and lands one ulp away.
        //
        // The decoder has lived with that since it was written, because it only shows where
        // Haar1 runs at all: the recombine and time-divide paths, which need tf_change to be
        // non-zero. The encode-direction comparison reached them and named it immediately.
        // Same trap as celt_exp_rotation's theta and celt_stereo_ms_decouple, which is three
        // places in this one file where FFmpeg computes in double what looks like float work.
        const double SqrtHalf = 0.70710678118654752440;

        N0 >>= 1;
        for (int i = 0; i < stride; i++)
        {
            for (int j = 0; j < N0; j++)
            {
                float x0 = X[stride * (2 * j + 0) + i];
                float x1 = X[stride * (2 * j + 1) + i];
                X[stride * (2 * j + 0) + i] = (float)((x0 + x1) * SqrtHalf);
                X[stride * (2 * j + 1) + i] = (float)((x0 - x1) * SqrtHalf);
            }
        }
    }

    /// <summary>
    /// Compute quantization resolution qn. Port of celt_compute_qn().
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ComputeQn(int N, int b, int offset, int pulseCap, bool stereo)
    {
        int N2 = 2 * N - 1;
        if (stereo && N == 2)
            N2--;

        int qb = Math.Min(Math.Min(b - pulseCap - (4 << 3), (b + N2 * offset) / N2), 8 << 3);
        int qn = (qb < (1 << 3 >> 1))
            ? 1
            : ((CeltTables.QnExp2[qb & 0x7] >> (14 - (qb >> 3))) + 1) >> 1 << 1;
        return qn;
    }

    /// <summary>
    /// CWRS decoding: convert index to pulse vector.
    /// Port of celt_cwrsi(). Returns squared norm.
    /// </summary>
    private static ulong Cwrsi(int N, int K, uint idx, Span<int> y)
    {
        ulong norm = 0;
        uint q, p;
        int s, val, k0;
        int yIdx = 0;

        while (N > 2)
        {
            if (K >= N)
            {
                // Lots of pulses case
                ReadOnlySpan<uint> pvqU = CeltTables.PvqU;
                int rowN = CeltTables.PvqURowOffset[N];

                p = pvqU[rowN + K + 1];
                s = idx >= p ? -1 : 0;
                idx -= p & (uint)s;

                k0 = K;
                q = pvqU[rowN + N];
                if (q > idx)
                {
                    K = N;
                    do
                    {
                        K--;
                        p = pvqU[CeltTables.PvqURowOffset[K] + N];
                    } while (p > idx);
                }
                else
                {
                    for (p = pvqU[rowN + K]; p > idx; p = pvqU[rowN + K])
                        K--;
                }

                idx -= p;
                val = (k0 - K + s) ^ s;
                norm += (ulong)(val * val);
                y[yIdx++] = val;
            }
            else
            {
                // Lots of dimensions case
                p = CeltTables.PvqU[CeltTables.PvqURowOffset[K] + N];
                q = CeltTables.PvqU[CeltTables.PvqURowOffset[K + 1] + N];

                if (p <= idx && idx < q)
                {
                    idx -= p;
                    y[yIdx++] = 0;
                }
                else
                {
                    s = idx >= q ? -1 : 0;
                    idx -= q & (uint)s;

                    k0 = K;
                    do
                    {
                        K--;
                        p = CeltTables.PvqU[CeltTables.PvqURowOffset[K] + N];
                    } while (p > idx);

                    idx -= p;
                    val = (k0 - K + s) ^ s;
                    norm += (ulong)(val * val);
                    y[yIdx++] = val;
                }
            }
            N--;
        }

        // N == 2
        p = (uint)(2 * K + 1);
        s = idx >= p ? -1 : 0;
        idx -= p & (uint)s;
        k0 = K;
        K = (int)(idx + 1) / 2;

        if (K != 0)
            idx -= (uint)(2 * K - 1);

        val = (k0 - K + s) ^ s;
        norm += (ulong)(val * val);
        y[yIdx++] = val;

        // N == 1
        s = -(int)idx;
        val = (K + s) ^ s;
        norm += (ulong)(val * val);
        y[yIdx] = val;

        return norm;
    }

    /// <summary>
    /// Decode PVQ pulses from the range coder. Returns squared norm.
    /// Port of celt_decode_pulses().
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    /// <summary>
    /// <c>celt_icwrsi</c>: the index of a pulse vector, which is <c>celt_cwrsi</c> inverted.
    /// </summary>
    /// <remarks>
    /// The decoder has only <c>cwrsi</c>, so this is new rather than shared. It walks the
    /// vector from the END, because the combinatorial index is built from the partial sums of
    /// the magnitudes above each position - reversing the loop gives a different, plausible
    /// index that decodes to a different vector.
    /// </remarks>
    internal static uint Icwrsi(int N, int K, ReadOnlySpan<int> y)
    {
        int idx = 0, sum = 0;

        for (int i = N - 1; i >= 0; i--)
        {
            uint iS = PvqU(N - i, sum + Math.Abs(y[i]) + 1);
            idx += (int)PvqU(N - i, sum) + (y[i] < 0 ? 1 : 0) * (int)iS;
            sum += Math.Abs(y[i]);
        }

        return (uint)idx;
    }

    /// <summary><c>celt_encode_pulses</c>: write the vector's index.</summary>
    private static void EncodePulses(OpusRangeEncoder rc, ReadOnlySpan<int> y, int N, int K) =>
        rc.EncodeUint(Icwrsi(N, K, y), PvqV(N, K));

    /// <summary>
    /// <c>ppp_pvq_search_c</c>: choose the pulse vector, and return its squared norm.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The scalar C, which is the reference: the C also has SSE and AVX variants selected
    /// through <c>pvq_search</c>, and its own comment says they are "slightly worse/better
    /// depending on N, K and the input vector" - so they are not bit-identical to each other
    /// and the scalar one is what a port compares against. The shadow is built with
    /// <c>ARCH_X86 0</c> for the same reason.
    /// </para>
    /// <para>
    /// <b>The projection can overshoot, and the refinement has to be able to go backwards.</b>
    /// <c>K</c> can end up negative after the first pass, in which case <c>phase</c> is -1 and
    /// the loop removes pulses. The <c>ca</c> term is what stops it removing a pulse from a
    /// position that has none - the C's comment says doing so would increase the sum rather
    /// than decrease it, and without the guard the loop does not terminate.
    /// </para>
    /// <para>
    /// The comparison <c>max_den*xy_new > y_new*max_num</c> is a cross-multiplied ratio test,
    /// kept as written: dividing instead changes the result at the ties, and the search is
    /// decided by exactly those.
    /// </para>
    /// </remarks>
    /// <summary>
    /// How many times the refinement declined to take a pulse off an empty position.
    /// </summary>
    /// <remarks>
    /// Not FFmpeg's - a counter so the <c>ca</c> guard can be ASSERTED as exercised. A control
    /// that removed the guard entirely changed nothing across every random and pathological
    /// band tried, because the condition needs the projection to have overshot AND the best
    /// position to hold no pulses. Without the guard the C's own comment says the sum would
    /// increase rather than decrease, so the loop would not terminate.
    /// </remarks>
    internal static int ZeroPositionsSkipped { get; private set; }

    internal static float PvqSearch(Span<float> X, Span<int> y, int K, int N)
    {
        int yNorm = 0;
        float res = 0.0f, xyNorm = 0.0f;

        for (int i = 0; i < N; i++)
            res += MathF.Abs(X[i]);

        // FLT_EPSILON, 1.192e-7, NOT float.Epsilon - .NET's is the smallest denormal, 1.4e-45,
        // and would leave this divide able to overflow on an all-zero band.
        res = K / (res + FltEpsilon);

        for (int i = 0; i < N; i++)
        {
            // lrintf: round half to EVEN, which is MathF.Round's default and not what a cast
            // or MidpointRounding.AwayFromZero does.
            y[i] = (int)MathF.Round(res * X[i], MidpointRounding.ToEven);
            yNorm += y[i] * y[i];
            xyNorm += y[i] * X[i];
            K -= Math.Abs(y[i]);
        }

        while (K != 0)
        {
            int maxIdx = 0;
            int phase = K > 0 ? 1 : -1;
            float maxNum = 0.0f;
            float maxDen = 1.0f;
            yNorm += 1;

            for (int i = 0; i < N; i++)
            {
                // Disregard zero positions when decrementing - see the remarks.
                int ca = 1 ^ ((y[i] == 0 ? 1 : 0) & (phase < 0 ? 1 : 0));

                if (ca == 0)
                    ZeroPositionsSkipped++;
                int yNew = yNorm + 2 * phase * Math.Abs(y[i]);
                float xyNew = xyNorm + 1 * phase * MathF.Abs(X[i]);
                xyNew *= xyNew;

                if (ca != 0 && maxDen * xyNew > yNew * maxNum)
                {
                    maxDen = yNew;
                    maxNum = xyNew;
                    maxIdx = i;
                }
            }

            K -= phase;

            phase *= X[maxIdx] > 0 ? 1 : -1;
            xyNorm += 1 * phase * X[maxIdx];
            yNorm += 2 * phase * y[maxIdx];
            y[maxIdx] += phase;
        }

        return yNorm;
    }

    /// <summary>C's <c>FLT_EPSILON</c>: the difference between 1 and the next float.</summary>
    /// <remarks>
    /// 1.19209290e-7f. <c>float.Epsilon</c> in .NET is a different quantity entirely - the
    /// smallest positive denormal, 1.4e-45 - and the two have been confused in this tree
    /// before.
    /// </remarks>
    private const float FltEpsilon = 1.19209290e-7f;

    /// <summary>
    /// <c>celt_calc_theta</c>: the stereo angle, in Q15, from the two bands' energies.
    /// </summary>
    /// <remarks>
    /// <b>The energies accumulate in float and the final scaling is in double.</b> The C
    /// declares <c>float e[2]</c>, so the sums are float however large the band - and then
    /// writes <c>lrintf(32768.0f*atan2f(...)/M_PI)</c>, where <c>M_PI</c> is a double literal,
    /// so that division alone promotes to double before <c>lrintf</c> narrows it. Accumulating
    /// in double would be "more accurate" and wrong; dividing in float would round twice.
    /// </remarks>
    internal static int CalcTheta(ReadOnlySpan<float> X, ReadOnlySpan<float> Y, bool coupling,
                                  int N)
    {
        float e0 = 0.0f, e1 = 0.0f;

        if (coupling)
        {
            for (int i = 0; i < N; i++)
            {
                e0 += (X[i] + Y[i]) * (X[i] + Y[i]);
                e1 += (X[i] - Y[i]) * (X[i] - Y[i]);
            }
        }
        else
        {
            for (int i = 0; i < N; i++)
            {
                e0 += X[i] * X[i];
                e1 += Y[i] * Y[i];
            }
        }

        return (int)Math.Round(
            32768.0f * MathF.Atan2(MathF.Sqrt(e1), MathF.Sqrt(e0)) / Math.PI,
            MidpointRounding.ToEven);
    }

    /// <summary>
    /// <c>celt_stereo_is_decouple</c>: intensity stereo, collapsing the pair into X.
    /// </summary>
    /// <remarks>
    /// <c>FLT_EPSILON</c> in the normalising denominator, not <c>float.Epsilon</c> - the two
    /// differ by thirty-eight orders of magnitude and this is the term that keeps a silent pair
    /// from dividing by zero.
    /// </remarks>
    internal static void StereoIsDecouple(Span<float> X, ReadOnlySpan<float> Y, float eL,
                                          float eR, int N)
    {
        float energyN = 1.0f / (MathF.Sqrt(eL * eL + eR * eR) + FltEpsilon);
        eL *= energyN;
        eR *= energyN;

        for (int i = 0; i < N; i++)
            X[i] = eL * X[i] + eR * Y[i];
    }

    /// <summary>
    /// <c>celt_stereo_ms_decouple</c>: mid/side, in place over both bands.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b><c>M_SQRT1_2</c> is a double literal</b>, so each product is evaluated in double and
    /// narrowed once on assignment. Using a float constant instead rounds the multiply as well
    /// as the store, and the pair is the input to the band quantiser.
    /// </para>
    /// <para>
    /// <b>X is saved before it is overwritten.</b> The C keeps <c>Xret</c> because the second
    /// line needs the ORIGINAL X, not the mid it has just written. Reading X[i] again there is
    /// the obvious mistranslation and it produces a side channel built from the mid.
    /// </para>
    /// </remarks>
    internal static void StereoMsDecouple(Span<float> X, Span<float> Y, int N)
    {
        const double SqrtHalf = 0.70710678118654752440;   // M_SQRT1_2

        for (int i = 0; i < N; i++)
        {
            float xret = X[i];
            X[i] = (float)((X[i] + Y[i]) * SqrtHalf);
            Y[i] = (float)((Y[i] - xret) * SqrtHalf);
        }
    }

    /// <summary>
    /// <c>celt_alg_quant</c>: search, write and reconstruct one band.
    /// </summary>
    /// <remarks>
    /// The rotation is applied in the ENCODE direction first and the decode direction after, so
    /// that <paramref name="X"/> is left holding what the decoder will reconstruct - the
    /// caller's later stages measure against that rather than against the input.
    /// </remarks>
    internal uint AlgQuant(OpusRangeEncoder rc, Span<float> X, int N, int K, CeltSpread spread,
                          int blocks, float gain)
    {
        Span<int> y = qcoeff.AsSpan(0, N);

        ExpRotation(X, N, blocks, K, spread, encode: true);
        gain /= MathF.Sqrt(PvqSearch(X, y, K, N));
        EncodePulses(rc, y, N, K);
        NormalizeResidual(y, X, N, gain);
        ExpRotation(X, N, blocks, K, spread, encode: false);
        return ExtractCollapseMask(y, N, blocks);
    }

    private float DecodePulses(ref OpusRangeDecoder rc, Span<int> y, int N, int K)
    {
        uint idx = rc.DecUint(PvqV(N, K));
        return Cwrsi(N, K, idx, y);
    }

    /// <summary>
    /// Decode and dequantize a PVQ band (no split).
    /// Port of celt_alg_unquant().
    /// </summary>
    private uint AlgUnquant(ref OpusRangeDecoder rc, Span<float> X, int N, int K,
                            CeltSpread spread, int blocks, float gain)
    {
        gain /= MathF.Sqrt(DecodePulses(ref rc, qcoeff, N, K));
        NormalizeResidual(qcoeff, X, N, gain);
        ExpRotation(X, N, blocks, K, spread, encode: false);
        return ExtractCollapseMask(qcoeff, N, blocks);
    }

    /// <summary>
    /// Renormalize vector to have given gain. Port of celt_renormalize_vector().
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RenormalizeVector(Span<float> X, int N, float gain)
    {
        float g = 1e-15f;
        for (int i = 0; i < N; i++)
            g += X[i] * X[i];
        g = gain / MathF.Sqrt(g);
        for (int i = 0; i < N; i++)
            X[i] *= g;
    }

    /// <summary>
    /// Main band quantization/dequantization function (decode path).
    /// Port of quant_band_template() with quant=0.
    /// This is the heart of the CELT PVQ decoder.
    /// </summary>
    /// <summary><c>pvq_decode_band</c>.</summary>
    public uint QuantBand(ref CeltFrame f, ref OpusRangeDecoder rc, int band,
                          Span<float> X, Span<float> Y, int N, int b,
                          int blocks, Span<float> lowband, int duration,
                          Span<float> lowbandOut, int level, float gain,
                          Span<float> lowbandScratch, int fill) =>
        QuantBand<OpusDecodeDirection>(ref f, ref rc, null, band, X, Y, N, b, blocks, lowband,
                                   duration, lowbandOut, level, gain, lowbandScratch, fill);

    /// <summary><c>pvq_encode_band</c>.</summary>
    /// <remarks>
    /// The decoder argument is a throwaway over an empty span. The template reads it only under
    /// <c>!TDir.Encode</c>, which the JIT folds away entirely for this instantiation, so it is
    /// never touched - but a <c>ref struct</c> cannot be null and cannot be a field, so it has
    /// to be a local the caller passes in. That is the cost of this tree having split the C's
    /// one OpusRangeCoder into two types, and it is paid here rather than in the hot body.
    /// </remarks>
    internal uint QuantBandEncode(ref CeltFrame f, OpusRangeEncoder enc, int band,
                                  Span<float> X, Span<float> Y, int N, int b,
                                  int blocks, Span<float> lowband, int duration,
                                  Span<float> lowbandOut, int level, float gain,
                                  Span<float> lowbandScratch, int fill)
    {
        var unused = new OpusRangeDecoder([]);
        return QuantBand<OpusEncodeDirection>(ref f, ref unused, enc, band, X, Y, N, b, blocks,
                                          lowband, duration, lowbandOut, level, gain,
                                          lowbandScratch, fill);
    }

    /// <summary>
    /// <c>quant_band_template</c>: one band, in whichever direction <typeparamref name="TDir"/>
    /// selects.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Recursive, and the recursion is the band splitting: a band that would need more than
    /// about 1.5 bits per sample more than it can produce is halved, each half coded, and the
    /// collapse masks combined. <c>level</c> counts the depth, and the time-frequency
    /// manipulations at the top only run at level 0.
    /// </para>
    /// <para>
    /// <b>The encode side runs the stereo decoupling that the decode side does not.</b> On
    /// decode, <c>itheta</c> arrives from the bitstream and X/Y are already mid/side; on encode
    /// the angle is measured from the band and the pair has to be rotated into mid/side before
    /// anything is written. That asymmetry is in the C and it is the main reason the two
    /// directions are not mirror images.
    /// </para>
    /// </remarks>
    internal uint QuantBand<TDir>(ref CeltFrame f, ref OpusRangeDecoder rc,
                                  OpusRangeEncoder? enc, int band,
                                  Span<float> X, Span<float> Y, int N, int b,
                                  int blocks, Span<float> lowband, int duration,
                                  Span<float> lowbandOut, int level, float gain,
                                  Span<float> lowbandScratch, int fill)
        where TDir : IOpusCodeDirection
    {
        bool stereo = !Y.IsEmpty;
        bool split = stereo;
        int imid = 0, iside = 0;
        int N0 = N;
        int N_B = N / blocks;
        int N_B0 = N_B;
        int B0 = blocks;
        int timeDivide = 0;
        int recombine = 0;
        int inv = 0;
        float mid = 0, side = 0;
        bool longblocks = (B0 == 1);
        uint cm = 0;

        if (N == 1)
        {
            // Single-sample bands
            Span<float> x = X;
            for (int i = 0; i <= (stereo ? 1 : 0); i++)
            {
                int sign = 0;
                if (f.Remaining2 >= 1 << 3)
                {
                    if (TDir.Encode)
                    {
                        sign = x[0] < 0 ? 1 : 0;
                        enc!.PutRaw((uint)sign, 1);
                    }
                    else
                    {
                        sign = (int)rc.GetRaw(1);
                    }

                    f.Remaining2 -= 1 << 3;
                }
                x[0] = 1.0f - 2.0f * sign;
                x = Y;
            }
            if (!lowbandOut.IsEmpty)
                lowbandOut[0] = X[0];
            return 1;
        }

        if (!stereo && level == 0)
        {
            int tfChange = f.TfChange[band];

            if (tfChange > 0)
                recombine = tfChange;

            if (!lowband.IsEmpty &&
                (recombine != 0 || ((N_B & 1) == 0 && tfChange < 0) || B0 > 1))
            {
                for (int i = 0; i < N; i++)
                    lowbandScratch[i] = lowband[i];
                lowband = lowbandScratch;
            }

            for (int k = 0; k < recombine; k++)
            {
                // "quant || lowband", and the operand is X when encoding: the encoder has the
                // real spectrum to recombine, the decoder only has the folded lowband.
                if (TDir.Encode || !lowband.IsEmpty)
                    Haar1(TDir.Encode ? X : lowband, N >> k, 1 << k);
                fill = CeltTables.BitInterleave[fill & 0xF] | (CeltTables.BitInterleave[fill >> 4] << 2);
            }
            blocks >>= recombine;
            N_B <<= recombine;

            // Increasing time resolution
            while ((N_B & 1) == 0 && tfChange < 0)
            {
                if (TDir.Encode || !lowband.IsEmpty)
                    Haar1(TDir.Encode ? X : lowband, N_B, blocks);
                fill |= fill << blocks;
                blocks <<= 1;
                N_B >>= 1;
                timeDivide++;
                tfChange++;
            }
            B0 = blocks;
            N_B0 = N_B;

            // Reorganize time→frequency order
            if (B0 > 1 && (TDir.Encode || !lowband.IsEmpty))
            {
                DeinterleaveHadamard(TDir.Encode ? X : lowband, N_B >> recombine,
                                     B0 << recombine, longblocks);
            }
        }

        // Split the band if needed
        ReadOnlySpan<byte> cacheBits = CeltTables.CacheBits;
        ReadOnlySpan<short> cacheIndex = CeltTables.CacheIndex;
        int cacheIdx = cacheIndex[(duration + 1) * CeltDecoder.MaxBands + band];
        ReadOnlySpan<byte> cache = cacheBits.Slice(cacheIdx);

        if (!stereo && duration >= 0 && b > cache[cache[0]] + 12 && N > 2)
        {
            N >>= 1;
            Y = X.Slice(N);
            split = true;
            duration -= 1;
            if (blocks == 1)
                fill = (fill & 1) | (fill << 1);
            blocks = (blocks + 1) >> 1;
        }

        if (split)
        {
            // MEASURED on encode, read from the bitstream on decode.
            int itheta = TDir.Encode ? CalcTheta(X, Y, stereo, N) : 0;
            int mbits, sbits, delta;
            int qalloc;
            int pulseCap;
            int offset;

            pulseCap = CeltTables.LogFreqRange[band] + duration * 8;
            offset = (pulseCap >> 1) - (stereo && N == 2
                ? CeltDecoder.QthetaOffsetTwophase
                : CeltDecoder.QthetaOffset);
            int qn = (stereo && band >= f.IntensityStereo)
                ? 1
                : ComputeQn(N, b, offset, pulseCap, stereo);

            int tell = (int)(TDir.Encode ? enc!.TellFrac() : rc.TellFrac());

            if (qn != 1)
            {
                if (TDir.Encode)
                {
                    // Quantise the measured angle to qn steps BEFORE coding it, and note the
                    // rounding is "+ 8192 >> 14" rather than a divide.
                    itheta = (itheta * qn + 8192) >> 14;

                    // A uniform pdf for the time split, a step for stereo, a triangular one
                    // for the rest - the C's own comment.
                    if (stereo && N > 2)
                        enc!.EncodeUintStep((uint)itheta, qn / 2);
                    else if (stereo || B0 > 1)
                        enc!.EncodeUint((uint)itheta, (uint)(qn + 1));
                    else
                        enc!.EncodeUintTri((uint)itheta, qn);

                    itheta = itheta * 16384 / qn;

                    // THE ENCODE-ONLY STEP: rotate the pair into mid/side, or collapse it,
                    // because what gets coded below is the rotated pair. On decode these
                    // arrive already rotated.
                    if (stereo)
                    {
                        if (itheta == 0)
                        {
                            StereoIsDecouple(X, Y, f.Block[0].LinEnergy[band],
                                             f.Block[1].LinEnergy[band], N);
                        }
                        else
                        {
                            StereoMsDecouple(X, Y, N);
                        }
                    }
                }
                else
                {
                    if (stereo && N > 2)
                        itheta = (int)rc.DecUintStep(qn / 2);
                    else if (stereo || B0 > 1)
                        itheta = (int)rc.DecUint((uint)(qn + 1));
                    else
                        itheta = (int)rc.DecUintTri(qn);
                    itheta = itheta * 16384 / qn;
                }
            }
            else if (stereo)
            {
                if (TDir.Encode)
                {
                    // The decision comes FROM the measured angle here, and the bit is only
                    // written when there is budget for it - so inv is cleared again if not,
                    // after Y has already been negated. That order is the C's.
                    inv = f.ApplyPhaseInv && itheta > 8192 ? 1 : 0;

                    if (inv != 0)
                    {
                        for (int i = 0; i < N; i++)
                            Y[i] *= -1;
                    }

                    StereoIsDecouple(X, Y, f.Block[0].LinEnergy[band], f.Block[1].LinEnergy[band], N);

                    if (b > 2 << 3 && f.Remaining2 > 2 << 3)
                        enc!.EncodeLog(inv, 2);
                    else
                        inv = 0;
                }
                else
                {
                    inv = (b > 2 << 3 && f.Remaining2 > 2 << 3) ? (int)rc.DecLog(2) : 0;
                    inv = f.ApplyPhaseInv ? inv : 0;
                }

                itheta = 0;
            }

            qalloc = (int)(TDir.Encode ? enc!.TellFrac() : rc.TellFrac()) - tell;
            b -= qalloc;

            int origFill = fill;
            if (itheta == 0)
            {
                imid = 32767;
                iside = 0;
                fill = (int)(fill & ((1u << blocks) - 1));
                delta = -16384;
            }
            else if (itheta == 16384)
            {
                imid = 0;
                iside = 32767;
                fill &= (int)(((1u << blocks) - 1) << blocks);
                delta = 16384;
            }
            else
            {
                imid = CeltCos(itheta);
                iside = CeltCos(16384 - itheta);
                delta = RoundMul16((N - 1) << 7, CeltLog2Tan(iside, imid));
            }

            mid = imid / 32768.0f;
            side = iside / 32768.0f;

            if (N == 2 && stereo)
            {
                // Special N=2 stereo case
                int sign = 0;
                mbits = b;
                sbits = (itheta != 0 && itheta != 16384) ? 1 << 3 : 0;
                mbits -= sbits;
                int c = (itheta > 8192) ? 1 : 0;
                f.Remaining2 -= qalloc + sbits;

                Span<float> x2 = c != 0 ? Y : X;
                Span<float> y2 = c != 0 ? X : Y;

                if (sbits != 0)
                {
                    if (TDir.Encode)
                    {
                        // The cross product's sign IS the side bit - mid and side are
                        // orthogonal at N=2, which is what lets one bit carry the side.
                        sign = x2[0] * y2[1] - x2[1] * y2[0] < 0 ? 1 : 0;
                        enc!.PutRaw((uint)sign, 1);
                    }
                    else
                    {
                        sign = (int)rc.GetRaw(1);
                    }
                }

                sign = 1 - 2 * sign;

                cm = QuantBand<TDir>(ref f, ref rc, enc, band, x2, Span<float>.Empty, N, mbits, blocks,
                               lowband, duration, lowbandOut, level, gain, lowbandScratch, origFill);

                y2[0] = -sign * x2[1];
                y2[1] = sign * x2[0];
                X[0] *= mid;
                X[1] *= mid;
                Y[0] *= side;
                Y[1] *= side;
                float tmp = X[0];
                X[0] = tmp - Y[0];
                Y[0] = tmp + Y[0];
                tmp = X[1];
                X[1] = tmp - Y[1];
                Y[1] = tmp + Y[1];
            }
            else
            {
                // Normal split code
                Span<float> nextLowband2 = Span<float>.Empty;
                Span<float> nextLowbandOut1 = Span<float>.Empty;
                int nextLevel = 0;

                if (B0 > 1 && !stereo && (itheta & 0x3fff) != 0)
                {
                    if (itheta > 8192)
                        delta -= delta >> (4 - duration);
                    else
                        delta = Math.Min(0, delta + (N << 3 >> (5 - duration)));
                }
                mbits = Math.Clamp((b - delta) / 2, 0, b);
                sbits = b - mbits;
                f.Remaining2 -= qalloc;

                if (!lowband.IsEmpty && !stereo)
                    nextLowband2 = lowband.Slice(N);

                if (stereo)
                    nextLowbandOut1 = lowbandOut;
                else
                    nextLevel = level + 1;

                int rebalance = f.Remaining2;
                if (mbits >= sbits)
                {
                    cm = QuantBand<TDir>(ref f, ref rc, enc, band, X, Span<float>.Empty, N, mbits, blocks,
                                   lowband, duration, nextLowbandOut1, nextLevel,
                                   stereo ? 1.0f : gain * mid, lowbandScratch, fill);
                    rebalance = mbits - (rebalance - f.Remaining2);
                    if (rebalance > 3 << 3 && itheta != 0)
                        sbits += rebalance - (3 << 3);

                    uint cmt = QuantBand<TDir>(ref f, ref rc, enc, band, Y, Span<float>.Empty, N, sbits, blocks,
                                         nextLowband2, duration, Span<float>.Empty, nextLevel,
                                         gain * side, Span<float>.Empty, fill >> blocks);
                    cm |= cmt << ((B0 >> 1) & (stereo ? 0 : -1));
                }
                else
                {
                    cm = QuantBand<TDir>(ref f, ref rc, enc, band, Y, Span<float>.Empty, N, sbits, blocks,
                                   nextLowband2, duration, Span<float>.Empty, nextLevel,
                                   gain * side, Span<float>.Empty, fill >> blocks);
                    cm <<= ((B0 >> 1) & (stereo ? 0 : -1));
                    rebalance = sbits - (rebalance - f.Remaining2);
                    if (rebalance > 3 << 3 && itheta != 16384)
                        mbits += rebalance - (3 << 3);

                    cm |= QuantBand<TDir>(ref f, ref rc, enc, band, X, Span<float>.Empty, N, mbits, blocks,
                                    lowband, duration, nextLowbandOut1, nextLevel,
                                    stereo ? 1.0f : gain * mid, lowbandScratch, fill);
                }
            }
        }
        else
        {
            // No-split case: actual PVQ decode or zero-fill
            int q = Bits2Pulses(cache, b);
            int currBits = Pulses2Bits(cache, q);
            f.Remaining2 -= currBits;

            while (f.Remaining2 < 0 && q > 0)
            {
                f.Remaining2 += currBits;
                currBits = Pulses2Bits(cache, --q);
                f.Remaining2 -= currBits;
            }

            if (q != 0)
            {
                int K = (q < 8) ? q : (8 + (q & 7)) << ((q >> 3) - 1);

                cm = TDir.Encode
                    ? AlgQuant(enc!, X, N, K, f.Spread, blocks, gain)
                    : AlgUnquant(ref rc, X, N, K, f.Spread, blocks, gain);
            }
            else
            {
                // No pulses — fill with noise or folded spectrum
                uint cmMask = (uint)((1 << blocks) - 1);
                fill &= (int)cmMask;
                if (fill != 0)
                {
                    if (lowband.IsEmpty)
                    {
                        // Noise fill
                        for (int i = 0; i < N; i++)
                            X[i] = ((int)CeltRng(ref f) >> 20);
                        cm = cmMask;
                    }
                    else
                    {
                        // Folded spectrum
                        for (int i = 0; i < N; i++)
                            X[i] = lowband[i] + ((CeltRng(ref f) & 0x8000) != 0 ? 1.0f / 256 : -1.0f / 256);
                        cm = (uint)fill;
                    }
                    RenormalizeVector(X, N, gain);
                }
                else
                {
                    X.Slice(0, N).Clear();
                }
            }
        }

        // Post-processing
        if (stereo)
        {
            if (N > 2)
                StereoMerge(X, Y, mid, N);
            if (inv != 0)
            {
                for (int i = 0; i < N; i++)
                    Y[i] *= -1;
            }
        }
        else if (level == 0)
        {
            // Undo time-frequency manipulations
            if (B0 > 1)
                InterleaveHadamard(X, N_B >> recombine, B0 << recombine, longblocks);

            N_B = N_B0;
            blocks = B0;
            for (int k = 0; k < timeDivide; k++)
            {
                blocks >>= 1;
                N_B <<= 1;
                cm |= cm >> blocks;
                Haar1(X, N_B, blocks);
            }

            for (int k = 0; k < recombine; k++)
            {
                cm = CeltTables.BitDeinterleave[(int)cm];
                Haar1(X, N0 >> k, 1 << k);
            }
            blocks <<= recombine;

            // Scale output for later folding
            if (!lowbandOut.IsEmpty)
            {
                float n = MathF.Sqrt(N0);
                for (int i = 0; i < N0; i++)
                    lowbandOut[i] = n * X[i];
            }
            cm &= (uint)((1 << blocks) - 1);
        }

        return cm;
    }

    /// <summary>LCG for noise generation. Port of celt_rng().</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint CeltRng(ref CeltFrame f)
    {
        f.Seed = 1664525 * f.Seed + 1013904223;
        return f.Seed;
    }
}
