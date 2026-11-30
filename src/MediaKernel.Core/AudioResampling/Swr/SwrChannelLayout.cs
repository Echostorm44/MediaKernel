namespace MediaKernel.Core.AudioResampling.Swr;

/// <summary>
/// <c>enum AVChannel</c> from <c>libavutil/channel_layout.h</c>, in declared order.
/// </summary>
/// <remarks>
/// <para>
/// The ordering is the whole content of this type: a channel's position in the enum is its bit
/// in a layout mask and its index within a frame, so renaming is free and reordering is not.
/// Written out rather than derived, in the order the C declares them, including the jump to 29
/// for <c>STEREO_LEFT</c> — the gap is real and the values after it depend on it.
/// </para>
/// <para>
/// Needed because <c>Audio.AudioChannelLayout</c> is a channel <i>count</i> dressed as an enum
/// (<c>(int)layout</c> is the count, which is why `AudioResampler` derives its channel count from
/// it). A count cannot say which channels are present, and <c>rematrix.c</c> is entirely about
/// which channels are present: its whole structure is "the channels the input has that the output
/// does not". So the mask model is ported rather than approximated.
/// </para>
/// </remarks>
public enum SwrChannel
{
    None = -1,
    FrontLeft = 0,
    FrontRight,
    FrontCenter,
    LowFrequency,
    BackLeft,
    BackRight,
    FrontLeftOfCenter,
    FrontRightOfCenter,
    BackCenter,
    SideLeft,
    SideRight,
    TopCenter,
    TopFrontLeft,
    TopFrontCenter,
    TopFrontRight,
    TopBackLeft,
    TopBackCenter,
    TopBackRight,

    // The C jumps to 29 here. The gap is deliberate and the values after it are what a layout
    // mask's high bits mean, so it is reproduced rather than closed up.
    StereoLeft = 29,
    StereoRight,
    WideLeft,
    WideRight,
    SurroundDirectLeft,
    SurroundDirectRight,
    LowFrequency2,
    TopSideLeft,
    TopSideRight,
    BottomFrontCenter,
    BottomFrontLeft,
    BottomFrontRight
}

/// <summary>
/// A channel layout as FFmpeg's native-order bit mask, with the helpers
/// <c>rematrix.c</c> reads it through.
/// </summary>
/// <remarks>
/// <para>
/// Only the native (mask) order is modelled. FFmpeg also has custom and ambisonic orders, and
/// <c>sane_layout</c> rejects anything this would not handle anyway; a layout outside the mask
/// model throws rather than being silently treated as one, because a wrong layout produces audio
/// in the wrong speakers rather than an error.
/// </para>
/// <para>
/// The channel <b>index</b> is the position of its bit among the set bits below it, which is what
/// <c>av_channel_layout_index_from_channel</c> computes. That is the contract the matrix's stride
/// arithmetic depends on: the matrix is addressed by index, not by channel.
/// </para>
/// </remarks>
public readonly struct SwrChannelLayout : IEquatable<SwrChannelLayout>
{
    /// <summary>The native-order mask: bit <c>n</c> set means channel <c>n</c> is present.</summary>
    public ulong Mask { get; }

    public SwrChannelLayout(ulong mask) => Mask = mask;

    /// <summary>Number of channels, which is the population count of the mask.</summary>
    public int ChannelCount => System.Numerics.BitOperations.PopCount(Mask);

    /// <summary>Whether <paramref name="channel"/> is present.</summary>
    public bool Contains(SwrChannel channel) =>
        channel >= 0 && (Mask & (1UL << (int)channel)) != 0;

    /// <summary>
    /// <c>av_channel_layout_index_from_channel</c> — the channel's position within a frame, or −1.
    /// </summary>
    /// <remarks>
    /// Counts the set bits below the channel's own bit. For 5.1 that puts FRONT_LEFT at 0,
    /// FRONT_RIGHT at 1, FRONT_CENTER at 2, LOW_FREQUENCY at 3, BACK_LEFT at 4 and BACK_RIGHT at
    /// 5 — the layout's declared order, not the order a particular container happens to store.
    /// </remarks>
    public int IndexOf(SwrChannel channel)
    {
        if (!Contains(channel))
            return -1;

        ulong below = Mask & ((1UL << (int)channel) - 1);
        return System.Numerics.BitOperations.PopCount(below);
    }

    /// <summary>
    /// <c>av_channel_layout_subset</c> — the part of this layout inside <paramref name="mask"/>.
    /// </summary>
    public ulong Subset(ulong mask) => Mask & mask;

    /// <summary>The channel at a frame index, or <see cref="SwrChannel.None"/>.</summary>
    public SwrChannel ChannelAt(int index)
    {
        if (index < 0)
            return SwrChannel.None;

        ulong remaining = Mask;
        for (int i = 0; i <= index; i++)
        {
            if (remaining == 0)
                return SwrChannel.None;

            int bit = System.Numerics.BitOperations.TrailingZeroCount(remaining);
            if (i == index)
                return (SwrChannel)bit;

            remaining &= remaining - 1;
        }

        return SwrChannel.None;
    }

    // The named layouts rematrix is reachable with, as AV_CH_LAYOUT_* in the C. Spelled out from
    // the masks rather than from channel counts, because that is the point of this type.
    public const ulong FrontLeftBit = 1UL << (int)SwrChannel.FrontLeft;
    public const ulong FrontRightBit = 1UL << (int)SwrChannel.FrontRight;
    public const ulong FrontCenterBit = 1UL << (int)SwrChannel.FrontCenter;
    public const ulong LowFrequencyBit = 1UL << (int)SwrChannel.LowFrequency;
    public const ulong BackLeftBit = 1UL << (int)SwrChannel.BackLeft;
    public const ulong BackRightBit = 1UL << (int)SwrChannel.BackRight;
    public const ulong FrontLeftOfCenterBit = 1UL << (int)SwrChannel.FrontLeftOfCenter;
    public const ulong FrontRightOfCenterBit = 1UL << (int)SwrChannel.FrontRightOfCenter;
    public const ulong BackCenterBit = 1UL << (int)SwrChannel.BackCenter;
    public const ulong SideLeftBit = 1UL << (int)SwrChannel.SideLeft;
    public const ulong SideRightBit = 1UL << (int)SwrChannel.SideRight;
    public const ulong LowFrequency2Bit = 1UL << (int)SwrChannel.LowFrequency2;

    // THE HEIGHT AND BOTTOM CHANNELS. sane_layout tests the top front pair for symmetry the
    // same way it tests the fronts and sides, and swr_build_matrix2 needs the 22.2 mask to
    // recognise the layout it refuses to remix. build_matrix itself has no case for any of
    // them - it works over the first 18 named channels - which is exactly why that
    // substitution exists.
    public const ulong TopCenterBit = 1UL << (int)SwrChannel.TopCenter;
    public const ulong TopFrontLeftBit = 1UL << (int)SwrChannel.TopFrontLeft;
    public const ulong TopFrontCenterBit = 1UL << (int)SwrChannel.TopFrontCenter;
    public const ulong TopFrontRightBit = 1UL << (int)SwrChannel.TopFrontRight;
    public const ulong TopBackLeftBit = 1UL << (int)SwrChannel.TopBackLeft;
    public const ulong TopBackCenterBit = 1UL << (int)SwrChannel.TopBackCenter;
    public const ulong TopBackRightBit = 1UL << (int)SwrChannel.TopBackRight;
    public const ulong StereoLeftBit = 1UL << (int)SwrChannel.StereoLeft;
    public const ulong StereoRightBit = 1UL << (int)SwrChannel.StereoRight;
    public const ulong TopSideLeftBit = 1UL << (int)SwrChannel.TopSideLeft;
    public const ulong TopSideRightBit = 1UL << (int)SwrChannel.TopSideRight;
    public const ulong BottomFrontCenterBit = 1UL << (int)SwrChannel.BottomFrontCenter;
    public const ulong BottomFrontLeftBit = 1UL << (int)SwrChannel.BottomFrontLeft;
    public const ulong BottomFrontRightBit = 1UL << (int)SwrChannel.BottomFrontRight;

    public const ulong LayoutMono = FrontCenterBit;
    public const ulong LayoutStereo = FrontLeftBit | FrontRightBit;
    public const ulong Layout2Point1 = LayoutStereo | LowFrequencyBit;
    public const ulong Layout2_1 = LayoutStereo | BackCenterBit;
    public const ulong LayoutSurround = LayoutStereo | FrontCenterBit;
    public const ulong Layout3Point1 = LayoutSurround | LowFrequencyBit;
    public const ulong Layout4Point0 = LayoutSurround | BackCenterBit;
    public const ulong Layout4Point1 = Layout4Point0 | LowFrequencyBit;
    public const ulong Layout2_2 = LayoutStereo | SideLeftBit | SideRightBit;
    public const ulong LayoutQuad = LayoutStereo | BackLeftBit | BackRightBit;
    public const ulong Layout5Point0 = LayoutSurround | SideLeftBit | SideRightBit;
    public const ulong Layout5Point1 = Layout5Point0 | LowFrequencyBit;
    public const ulong Layout5Point0Back = LayoutSurround | BackLeftBit | BackRightBit;
    public const ulong Layout5Point1Back = Layout5Point0Back | LowFrequencyBit;
    public const ulong Layout6Point0 = Layout5Point0 | BackCenterBit;
    public const ulong Layout7Point0 = Layout5Point0 | BackLeftBit | BackRightBit;
    public const ulong Layout7Point1 = Layout5Point1 | BackLeftBit | BackRightBit;

    public static SwrChannelLayout Mono => new(LayoutMono);
    public static SwrChannelLayout Stereo => new(LayoutStereo);
    public static SwrChannelLayout FivePointOne => new(Layout5Point1);
    public static SwrChannelLayout SevenPointOne => new(Layout7Point1);

    public const ulong Layout6Point1 = Layout5Point1 | BackCenterBit;

    /// <summary><c>AV_CH_LAYOUT_STEREO_DOWNMIX</c>: Dolby Lt/Rt, not two speakers.</summary>
    public const ulong LayoutStereoDownmix = StereoLeftBit | StereoRightBit;

    /// <summary><c>AV_CH_LAYOUT_7POINT1_WIDE_BACK</c>.</summary>
    public const ulong Layout7Point1WideBack =
        Layout5Point1Back | FrontLeftOfCenterBit | FrontRightOfCenterBit;

    /// <summary><c>AV_CH_LAYOUT_5POINT1POINT2_BACK</c>, which 9.1.6 builds on.</summary>
    public const ulong Layout5Point1Point2Back =
        Layout5Point1Back | TopSideLeftBit | TopSideRightBit;

    /// <summary><c>AV_CH_LAYOUT_5POINT1POINT4_BACK</c>.</summary>
    public const ulong Layout5Point1Point4Back =
        Layout5Point1Back | TopFrontLeftBit | TopFrontRightBit
        | TopBackLeftBit | TopBackRightBit;

    /// <summary><c>AV_CH_LAYOUT_7POINT1POINT2</c>.</summary>
    public const ulong Layout7Point1Point2 =
        Layout7Point1 | TopSideLeftBit | TopSideRightBit;

    /// <summary><c>AV_CH_LAYOUT_9POINT1POINT4_BACK</c>.</summary>
    public const ulong Layout9Point1Point4Back =
        Layout7Point1WideBack | SideLeftBit | SideRightBit
        | TopFrontLeftBit | TopFrontRightBit | TopBackLeftBit | TopBackRightBit;

    /// <summary><c>AV_CH_LAYOUT_9POINT1POINT6</c>.</summary>
    public const ulong Layout9Point1Point6 =
        Layout9Point1Point4Back | TopSideLeftBit | TopSideRightBit;

    /// <summary>
    /// <c>AV_CH_LAYOUT_22POINT2</c>: twenty-four channels, and the one layout
    /// <c>swr_build_matrix2</c> refuses to remix from.
    /// </summary>
    public const ulong Layout22Point2 =
        Layout9Point1Point6 | BackCenterBit | LowFrequency2Bit | TopFrontCenterBit
        | TopCenterBit | TopBackCenterBit | BottomFrontCenterBit
        | BottomFrontLeftBit | BottomFrontRightBit;

    /// <summary>
    /// <c>channel_layout_map</c> from <c>channel_layout.c:188</c>, <b>in its declared order</b>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The order is load-bearing, which is the only reason this is a table rather than a switch.
    /// <c>av_channel_layout_default</c> walks it and takes the <b>first</b> entry whose channel
    /// count matches, so for three channels the answer is <c>2.1</c> — stereo plus LFE — and not
    /// <c>3.0</c>, and for four channels it is <c>4.0</c> and not <c>quad</c>. Both of those were
    /// written the other way round here first, from what the names suggest, and reading the table
    /// is what corrected them.
    /// </para>
    /// <para>
    /// The names are worth equal care, because two of them are the opposite of what they look
    /// like: ffmpeg's <c>"5.1"</c> is <c>5POINT1_BACK</c>, with back channels, while
    /// <c>"5.1(side)"</c> is <c>5POINT1</c>. A gate that passes the wrong one to
    /// <c>-af aresample</c> compares against a different downmix and has no way to tell.
    /// </para>
    /// </remarks>
    // A static readonly array rather than a `=> [...]` span property: a span property over
    // primitives compiles to a pointer into the assembly's data and costs nothing, but these
    // entries carry a string, so the same expression would allocate a fresh array on every
    // access. One array, built once.
    private static readonly (string Name, ulong Mask)[] LayoutMap =
    [
        ("mono",        LayoutMono),
        ("stereo",      LayoutStereo),
        ("2.1",         Layout2Point1),
        ("3.0",         LayoutSurround),
        ("3.0(back)",   Layout2_1),
        ("4.0",         Layout4Point0),
        ("quad",        LayoutQuad),
        ("quad(side)",  Layout2_2),
        ("3.1",         Layout3Point1),
        ("5.0",         Layout5Point0Back),
        ("5.0(side)",   Layout5Point0),
        ("4.1",         Layout4Point1),
        ("5.1",         Layout5Point1Back),
        ("5.1(side)",   Layout5Point1),
        ("6.0",         Layout6Point0),
        ("6.1",         Layout6Point1),
        ("7.0",         Layout7Point0),
        ("7.1",         Layout7Point1),
    ];

    /// <summary>
    /// The default layout for a channel count, as <c>av_channel_layout_default</c> gives it.
    /// </summary>
    /// <remarks>
    /// Walks <see cref="LayoutMap"/> and takes the first entry with a matching channel count,
    /// which is what the C does — rather than a switch of what each count "should" be, which is
    /// how 3 and 4 came out wrong. Throws on a count with no entry rather than inventing one: a
    /// guessed layout puts audio in the wrong speakers, which is worse than refusing.
    /// </remarks>
    public static SwrChannelLayout Default(int channelCount)
    {
        foreach (var (_, mask) in LayoutMap)
        {
            if (System.Numerics.BitOperations.PopCount(mask) == channelCount)
                return new SwrChannelLayout(mask);
        }

        throw new ArgumentOutOfRangeException(
            nameof(channelCount), channelCount,
            "No default channel layout is defined for this channel count. Pass an explicit " +
            "layout: guessing one puts audio in the wrong speakers, which is worse than refusing.");
    }

    /// <summary>The name ffmpeg accepts for this layout, for a gate's command line.</summary>
    public string FfmpegName
    {
        get
        {
            foreach (var (name, mask) in LayoutMap)
            {
                if (mask == Mask)
                    return name;
            }
            return $"0x{Mask:x}";
        }
    }

    public bool Equals(SwrChannelLayout other) => Mask == other.Mask;
    public override bool Equals(object? obj) => obj is SwrChannelLayout other && Equals(other);
    public override int GetHashCode() => Mask.GetHashCode();
    public override string ToString() => $"{FfmpegName} (0x{Mask:x}, {ChannelCount}ch)";
}
