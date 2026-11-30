namespace MediaKernel.Core.AudioResampling.Swr;

/// <summary>
/// The matrix applied: <c>swri_rematrix_init</c> and <c>swri_rematrix</c> from
/// <c>libswresample/rematrix.c</c>, with the float mixers from <c>rematrix_template.c</c>.
/// </summary>
/// <remarks>
/// <para>
/// Separate from <see cref="SwrRematrix"/> because the C separates them, and for a reason that
/// shows in the shape: building the matrix is arithmetic over channel layouts, while applying it
/// is a sparse dispatch over a per-output-channel contributor list. The second needs the first's
/// output and nothing else.
/// </para>
/// <para>
/// <b>The sparse structure is the algorithm, not an optimisation to skip.</b>
/// <c>matrix_ch[out][0]</c> is how many input channels contribute to that output, and
/// <c>matrix_ch[out][1..]</c> are their indices — so the dispatch has four arms: no contributor
/// (silence), one (a copy, or a scale), two (<c>sum2</c>), or more (the general loop). They are
/// not interchangeable, because each sums in a different order and float addition is not
/// associative. Writing the general loop for every case would be simpler and would not be
/// bit-exact.
/// </para>
/// </remarks>
public sealed class SwrRematrixContext
{
    private readonly float[] nativeMatrix;      // native_matrix, row-major [out * inCount + in]
    private readonly int[,] matrixCh;           // matrix_ch: [out, 0] = count, [out, 1..] = indices
    private readonly int inCount;
    private readonly int outCount;

    /// <summary>The input layout this was built for.</summary>
    public SwrChannelLayout InLayout { get; }

    /// <summary>The output layout.</summary>
    public SwrChannelLayout OutLayout { get; }

    /// <summary>The coefficients, row-major as <c>[outIndex * InChannelCount + inIndex]</c>.</summary>
    public ReadOnlySpan<float> Matrix => nativeMatrix;

    public int InChannelCount => inCount;
    public int OutChannelCount => outCount;

    /// <summary>
    /// <c>swri_rematrix_init</c>, for the float sample format.
    /// </summary>
    /// <remarks>
    /// The float branch copies the coefficients straight across and sets <c>native_one</c> to
    /// 1.0. The S16P branch does not, and it is worth knowing why in case it is ported later: it
    /// scales by 32768 and rounds with <b>error diffusion across the row</b>, carrying each
    /// coefficient's residual into the next, so a naive per-coefficient round would give a
    /// different integer matrix.
    /// </remarks>
    public SwrRematrixContext(SwrChannelLayout inLayout, SwrChannelLayout outLayout,
                              double centerMixLevel = SwrRematrix.DefaultCenterMixLevel,
                              double surroundMixLevel = SwrRematrix.DefaultSurroundMixLevel,
                              double lfeMixLevel = SwrRematrix.DefaultLfeMixLevel,
                              double maxval = int.MaxValue,
                              double rematrixVolume = SwrRematrix.DefaultRematrixVolume,
                              SwrMatrixEncoding matrixEncoding = SwrMatrixEncoding.None)
    {
        InLayout = inLayout;
        OutLayout = outLayout;
        inCount = inLayout.ChannelCount;
        outCount = outLayout.ChannelCount;

        double[] built = SwrRematrix.BuildMatrix(inLayout, outLayout, centerMixLevel,
                                                 surroundMixLevel, lfeMixLevel, maxval,
                                                 rematrixVolume, matrixEncoding);

        nativeMatrix = new float[built.Length];
        for (int i = 0; i < built.Length; i++)
            nativeMatrix[i] = (float)built[i];

        // The contributor list. A coefficient of exactly zero is not a contributor, which is how
        // a discarded LFE costs nothing at all rather than being multiplied by zero per sample.
        matrixCh = new int[outCount, inCount + 1];
        for (int o = 0; o < outCount; o++)
        {
            int contributors = 0;
            for (int i = 0; i < inCount; i++)
            {
                if (built[o * inCount + i] != 0)
                    matrixCh[o, ++contributors] = i;
            }
            matrixCh[o, 0] = contributors;
        }
    }

    /// <summary>How many input channels feed an output channel.</summary>
    public int ContributorsTo(int outChannel) => matrixCh[outChannel, 0];

    /// <summary>
    /// <c>swri_rematrix</c> — mixes <paramref name="input"/> into <paramref name="output"/>.
    /// </summary>
    /// <param name="output">One span per output channel, each at least <paramref name="length"/> long.</param>
    /// <param name="input">One span per input channel.</param>
    /// <param name="length">Samples per channel.</param>
    /// <remarks>
    /// <c>mustcopy</c> is not a parameter here. The C uses it to decide whether a one-to-one
    /// output may simply <i>alias</i> the input buffer — <c>out->ch[out_i] = in->ch[in_i]</c>,
    /// which avoids a copy inside swresample's own buffer chain. Aliasing a caller's span is not
    /// something this can do safely, so the copy is always made; that is a divergence in the
    /// buffer handling, not in the samples.
    /// </remarks>
    public void Apply(float[][] output, float[][] input, int length)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(input);

        if (input.Length < inCount)
            throw new ArgumentException($"{inCount} input channels expected, got {input.Length}", nameof(input));
        if (output.Length < outCount)
            throw new ArgumentException($"{outCount} output channels expected, got {output.Length}", nameof(output));

        for (int o = 0; o < outCount; o++)
        {
            int contributors = matrixCh[o, 0];

            switch (contributors)
            {
                case 0:
                    // Nothing reaches this output. Zeroed rather than left alone, because the
                    // caller's buffer may hold the previous block.
                    Array.Clear(output[o], 0, length);
                    break;

                case 1:
                {
                    int i1 = matrixCh[o, 1];
                    float coefficient = nativeMatrix[o * inCount + i1];

                    if (coefficient != 1.0f)
                    {
                        // copy1 from rematrix_template.c: out[i] = coeff * in[i].
                        var source = input[i1];
                        var destination = output[o];
                        for (int n = 0; n < length; n++)
                            destination[n] = coefficient * source[n];
                    }
                    else
                    {
                        Array.Copy(input[i1], output[o], length);
                    }
                    break;
                }

                case 2:
                {
                    // sum2: out[i] = coeff1*in1[i] + coeff2*in2[i], in that order.
                    int i1 = matrixCh[o, 1];
                    int i2 = matrixCh[o, 2];
                    float c1 = nativeMatrix[o * inCount + i1];
                    float c2 = nativeMatrix[o * inCount + i2];

                    var s1 = input[i1];
                    var s2 = input[i2];
                    var destination = output[o];
                    for (int n = 0; n < length; n++)
                        destination[n] = c1 * s1[n] + c2 * s2[n];
                    break;
                }

                default:
                {
                    // The general loop, accumulating in the order of the contributor list — which
                    // is ascending input-channel order, because that is how the list was built.
                    var destination = output[o];
                    for (int n = 0; n < length; n++)
                    {
                        float v = 0;
                        for (int j = 0; j < contributors; j++)
                        {
                            int i = matrixCh[o, 1 + j];
                            v += input[i][n] * nativeMatrix[o * inCount + i];
                        }
                        destination[n] = v;
                    }
                    break;
                }
            }
        }
    }
}
