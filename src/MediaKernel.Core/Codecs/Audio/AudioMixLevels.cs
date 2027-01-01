using MediaKernel.Core.AudioResampling.Swr;

namespace MediaKernel.Core.Codecs.Audio;

/// <summary>
/// How loud a stream wants its centre, surround and LFE channels to be when it is played over
/// fewer, which AC-3 states in every frame: <c>AVDownmixInfo</c> as af_aresample.c reads it.
/// </summary>
internal readonly record struct AudioMixLevels(double Centre, double Surround, double Lfe, SwrMatrixEncoding Encoding)
{
    /// <summary>
    /// A mixer from one layout to another, with these levels or the usual ones, scaled so that no
    /// mixture can go beyond full scale, as FFmpeg does for whole-numbered output.
    /// </summary>
    public static SwrRematrixContext Mixer(ulong from, ulong to, AudioMixLevels? levels)
    {
        AudioMixLevels use = levels ?? new AudioMixLevels(
            SwrRematrix.DefaultCenterMixLevel, SwrRematrix.DefaultSurroundMixLevel,
            SwrRematrix.DefaultLfeMixLevel, SwrMatrixEncoding.None);

        return new SwrRematrixContext(new SwrChannelLayout(from), new SwrChannelLayout(to),
            use.Centre, use.Surround, use.Lfe, maxval: 1.0, matrixEncoding: use.Encoding);
    }
}

/// <summary>A decoder whose streams say how they want to be mixed down.</summary>
internal interface IStatesMixLevels
{
    /// <summary>What the last frame said, or null.</summary>
    AudioMixLevels? MixLevels { get; }
}
