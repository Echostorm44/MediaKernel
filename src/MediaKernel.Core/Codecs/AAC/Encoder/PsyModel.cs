namespace MediaKernel.Core.Codecs.AAC.Encoder;

/// <summary>
/// <c>psymodel.c</c>: the generic wrapper every psychoacoustic model is reached through.
/// </summary>
/// <remarks>
/// <para>
/// The C splits the model in two: <c>FFPsyContext</c> holds what any model would need - the
/// channels, the groups, the band tables, the bit reservoir - and <c>model_priv_data</c> holds
/// whatever the chosen model keeps for itself, which for AAC is <c>AacPsyContext</c>. The split
/// exists so a second model could be dropped in beside the 3GPP one. None ever was:
/// <c>ff_psy_init</c>'s own switch has a single case, <c>AV_CODEC_ID_AAC</c>.
/// </para>
/// <para>
/// So the two halves are one object here - <see cref="AacPsy"/> - and this class is the three
/// functions that belong to the generic half. That is a recorded divergence, not an oversight:
/// carrying a context whose only purpose is to point at the real one would add a layer with no
/// second implementation behind it. The model dispatch table goes with it, since a table of one
/// entry chosen by a switch of one case is a direct call.
/// </para>
/// </remarks>
internal static class PsyModel
{
    /// <summary><c>PSY_MAX_BANDS</c>.</summary>
    public const int MaxBands = 128;

    /// <summary><c>PSY_MAX_CHANS</c>.</summary>
    public const int MaxChans = 20;

    /// <summary>
    /// <c>ff_psy_init</c>: assign channels to groups, keep the band tables, and hand off to the
    /// model's own initialiser.
    /// </summary>
    /// <param name="psy">The context to fill.</param>
    /// <param name="sampleRate">The stream's sample rate.</param>
    /// <param name="channels">Real channels, before the coupling doubling.</param>
    /// <param name="bitRate">The stream's total bitrate.</param>
    /// <param name="cutoff">
    /// <c>avctx->cutoff</c>: an explicit analysis lowpass, or 0 to let the model derive one.
    /// </param>
    /// <param name="bandSizesLong">The long block's scalefactor band sizes.</param>
    /// <param name="bandSizesShort">The short block's.</param>
    /// <param name="numBandsLong">How many bands the long block has.</param>
    /// <param name="numBandsShort">How many the short block has.</param>
    /// <param name="groupMap">
    /// <c>group_map</c>: one entry per group, holding the group's channel count MINUS ONE.
    /// </param>
    /// <param name="globalQuality">0 unless the caller asked for constant quality.</param>
    /// <param name="constantQuality">Whether <c>AV_CODEC_FLAG_QSCALE</c> is set.</param>
    public static void Init(AacPsy psy, int sampleRate, int channels, long bitRate, int cutoff,
                            ReadOnlySpan<byte> bandSizesLong, ReadOnlySpan<byte> bandSizesShort,
                            int numBandsLong, int numBandsShort, ReadOnlySpan<byte> groupMap,
                            int globalQuality, bool constantQuality)
    {
        if (channels <= 0)
            throw new ArgumentOutOfRangeException(nameof(channels), channels,
                "The psychoacoustic model needs at least one channel.");

        if (groupMap.Length == 0)
            throw new ArgumentException("A psychoacoustic model with no channel groups would "
                                        + "analyse nothing, which is never what the caller "
                                        + "meant.", nameof(groupMap));

        psy.Cutoff = cutoff;
        psy.NumGroups = groupMap.Length;
        psy.Bands = [bandSizesLong.ToArray(), bandSizesShort.ToArray()];
        psy.NumBandsPerLen = [numBandsLong, numBandsShort];

        // The model's init allocates the channels - twice the channel count, for the virtual
        // ones coupling uses - so it runs BEFORE the groups are wired to them.
        int bandwidth = cutoff != 0
            ? cutoff
            : AacCutoffFromBitrate(bitRate, channels, sampleRate, constantQuality);

        // The same bandwidth psy_3gpp_init uses, kept so psy_3gpp_analyze's identical
        // conditional can reach it while psy.Cutoff is still zero.
        psy.FallbackCutoff = bandwidth;

        psy.Init(sampleRate, channels, bitRate, bandwidth,
                 [numBandsLong, numBandsShort], bandSizesLong, bandSizesShort,
                 globalQuality, constantQuality);

        psy.Group = new AacPsyChannelGroup[groupMap.Length];

        // ONE IS ADDED TO EVERY ENTRY, and the C says why: the map is AAC's chan_config table
        // reused unmodified, where a 0 means a single-channel element. The side effect it notes
        // is that an all-zero map gives one channel per group, which is what a mono or
        // multi-SCE layout wants.
        int k = 0;
        for (int i = 0; i < groupMap.Length; i++)
        {
            int numCh = groupMap[i] + 1;

            if (numCh > MaxChans)
                throw new ArgumentOutOfRangeException(nameof(groupMap), numCh,
                    $"Group {i} claims {numCh} channels, past the {MaxChans} a group can hold.");

            var group = new AacPsyChannelGroup { NumCh = numCh };

            // num_ch * 2, not num_ch: the second half are the virtual channels, which is the
            // whole reason the channel array is twice as long as the channel count.
            for (int j = 0; j < numCh * 2; j++)
            {
                if (k >= psy.Ch.Length)
                    throw new InvalidOperationException(
                        $"The channel groups need {k + 1} psychoacoustic channels but only "
                        + $"{psy.Ch.Length} exist, for {channels} channel(s). The groups and the "
                        + "channel allocation disagree, which means one of the two is wrong "
                        + "rather than that this input is unusual.");

                group.Ch[j] = psy.Ch[k++];
            }

            psy.Group[i] = group;
        }
    }

    /// <summary>
    /// <c>ff_psy_find_group</c>: the group a channel belongs to, by walking the groups' channel
    /// counts until they cover it.
    /// </summary>
    /// <remarks>
    /// The C walks with no bound and would read past the array for a channel no group covers.
    /// That cannot be reached from a correctly built context, so the check here is not a
    /// behaviour change: it turns an out-of-range read into a statement of what went wrong.
    /// </remarks>
    public static AacPsyChannelGroup FindGroup(AacPsy psy, int channel)
    {
        int i = 0, ch = 0;

        while (ch <= channel)
        {
            if (i >= psy.NumGroups)
                throw new ArgumentOutOfRangeException(nameof(channel), channel,
                    $"No channel group covers channel {channel}; the {psy.NumGroups} group(s) "
                    + $"cover {ch} channel(s).");

            ch += psy.Group[i++].NumCh;
        }

        return psy.Group[i - 1];
    }

    /// <summary>
    /// <c>ff_psy_end</c>: release the context. Nothing here owns unmanaged memory, so this
    /// drops the references the C frees and leaves the object reusable.
    /// </summary>
    public static void End(AacPsy psy)
    {
        psy.Bands = [];
        psy.NumBandsPerLen = [];
        psy.Group = [];
        psy.NumGroups = 0;
        psy.Ch = [];
        psy.Entropy = [];
    }

    /// <summary>
    /// <c>AAC_CUTOFF</c> and <c>AAC_CUTOFF_FROM_BITRATE</c> from <c>psymodel.h</c>: the analysis
    /// bandwidth when the caller named none.
    /// </summary>
    /// <remarks>
    /// Integer arithmetic throughout, as the macro is - <c>bit_rate/channels*15/32 - 5500</c>
    /// truncates at each step, and writing it in floating point moves the cutoff by enough
    /// bands to change the output. The constant-quality case takes half the sample rate
    /// outright: the comment in the C is that lowpass filtering hinders VBR rather than helping.
    /// </remarks>
    public static int AacCutoffFromBitrate(long bitRate, int channels, int sampleRate,
                                           bool constantQuality)
    {
        if (constantQuality)
            return sampleRate / 2;

        if (bitRate == 0)
            return sampleRate / 2;

        long perChannel = bitRate / channels;

        long a = Math.Max(perChannel / 5, perChannel * 15 / 32 - 5500);
        long b = 3000 + perChannel / 4;
        long c = 12000 + perChannel / 16;

        long cutoff = Math.Min(Math.Min(Math.Min(a, b), c), Math.Min(22000, sampleRate / 2));

        return (int)cutoff;
    }
}

/// <summary>
/// <c>FFPsyChannelGroup</c>: the channels coded together as one element, plus the per-band
/// permission to couple them.
/// </summary>
internal sealed class AacPsyChannelGroup
{
    /// <summary>
    /// <c>ch[PSY_MAX_CHANS]</c>: the group's channels, the second half of them virtual. These
    /// are references into <see cref="AacPsy.Ch"/>, as the C's are pointers into
    /// <c>ctx->ch</c> - writing through one here is meant to be visible through the other.
    /// </summary>
    public readonly AacPsyChannel?[] Ch = new AacPsyChannel?[PsyModel.MaxChans];

    /// <summary><c>num_ch</c>: the real channels, so 2 for a pair and 1 for anything else.</summary>
    public int NumCh;

    /// <summary><c>coupling[PSY_MAX_BANDS]</c>: whether the group may couple in each band.</summary>
    public readonly byte[] Coupling = new byte[PsyModel.MaxBands];
}
