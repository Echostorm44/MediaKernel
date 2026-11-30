// MediaKernel - Musepack SV8 decoder.
//
// A translation of ffmpeg-master/libavcodec/mpc8.c, over the shared dequantise-and-synthesise
// step in mpc.c and the fixed-point filterbank in MpaSynthFixed. SV8 shares that tail with SV7
// and nothing else: different extradata, different VLC scheme, different scale-factor coding,
// different quantisation, and a packet that holds many frames rather than one.
//
// Five things carry the result, and each one is silent when wrong:
//
//   * ONE PACKET HOLDS UP TO 64 FRAMES, and they are decoded by calling the frame decoder
//     repeatedly over the SAME buffer. The bit position is carried between calls: each call skips
//     `lastBitsUsed & 7` bits and the caller advances `lastBitsUsed >> 3` bytes. Decoding one
//     frame per packet yields 1,152 of every 73,728 samples.
//
//   * THE EXTRADATA IS NOT BYTE-SWAPPED. SV7's is, and is then read MSB-first; SV8's is read
//     MSB-first directly. Applying SV7's swap here reads every field from the wrong place.
//
//   * oldDSCF MEANS SOMETHING DIFFERENT FROM SV7'S. In SV7 it holds the previous frame's scale
//     index. Here it is a per-band FLAG, set to 1 on a keyframe, meaning "the next scale factor
//     is absolute". Carrying SV7's meaning over makes every band after the first scale wrongly.
//
//   * ONLY THE FIRST FRAME OF A PACKET IS A KEYFRAME. The quantised coefficients are cleared and
//     the scale-factor flags set only there; the frames after it continue from that state.
//
//   * A RESOLUTION OF -1 MEANS NOISE, from ffmpeg's lagged Fibonacci generator seeded 0xDEADBEEF,
//     exactly as in SV7 - and the generator's state runs across frames, so it cannot be reseeded
//     per frame.

using System;
using MediaKernel.Core.Codecs.AC3;
using MediaKernel.Core.Codecs.MP3;
using MediaKernel.Core.Codecs.MpegVideo;

namespace MediaKernel.Core.Codecs.Audio.Musepack;

/// <summary>
/// Musepack SV8, translated from <c>mpc8.c</c>.
/// </summary>
public sealed class Mpc8
{
    private const int Bands = 32;
    private const int SamplesPerBand = 36;

    /// <summary>Samples per channel in one <i>frame</i>, of which a packet holds several.</summary>
    public const int FrameSize = Bands * SamplesPerBand;

    /// <summary>Channels this decoder supports. ffmpeg refuses multichannel SV8 as well.</summary>
    public const int MaxChannels = 2;

    /// <summary>
    /// A built table together with <b>its own</b> root bit count.
    /// </summary>
    /// <remarks>
    /// The bit count is not a constant 9. <c>build_vlc</c> sets it to
    /// <c>FFMIN(longest code length, 9)</c>, and the C then reads each table with that table's
    /// <c>.bits</c>. Passing a fixed 9 to a table built with fewer indexes past the end of it -
    /// which is an out-of-range read, not a wrong symbol, so it surfaces immediately rather than
    /// quietly. Carrying the pair together is what makes the mismatch impossible.
    /// </remarks>
    private readonly record struct Mpc8Vlc(VLCElem[] Table, int Bits);

    // ── the VLC tables, built once from the generated specifications ──
    private static readonly Mpc8Vlc BandVlc = Build("Band");
    private static readonly Mpc8Vlc Q1Vlc = Build("Q1");
    private static readonly Mpc8Vlc Q9UpVlc = Build("Q9Up");
    private static readonly Mpc8Vlc[] ScfiVlc = [Build("Scfi0"), Build("Scfi1")];
    private static readonly Mpc8Vlc[] DscfVlc = [Build("Dscf0"), Build("Dscf1")];
    private static readonly Mpc8Vlc[] ResVlc = [Build("Res0"), Build("Res1")];
    private static readonly Mpc8Vlc[] Q2Vlc = [Build("Q2_0"), Build("Q2_1")];
    private static readonly Mpc8Vlc[] Q3Vlc = [Build("Q3_0"), Build("Q3_1")];

    /// <summary>The four higher quantiser resolutions, each with two tables.</summary>
    private static readonly Mpc8Vlc[][] QuantVlc =
    [
        [Build("Q5_0"), Build("Q5_1")],
        [Build("Q6_0"), Build("Q6_1")],
        [Build("Q7_0"), Build("Q7_1")],
        [Build("Q8_0"), Build("Q8_1")],
    ];

    /// <summary>Reads one symbol, using the table's own bit count.</summary>
    private static int Read(ref GetBitContext gb, in Mpc8Vlc vlc, int maxDepth) =>
        gb.GetVlc2(vlc.Table, vlc.Bits, maxDepth);

    // ── per-instance state ──
    private int maxBands;
    private int channels;
    private int midSideStereo;
    private int framesPerPacket;
    private int sampleRate;
    private bool configured;

    private int currentFrame;
    private int lastBitsUsed;
    private int lastMaxBand;

    private readonly int[,] needsAbsoluteScale = new int[MaxChannels, Bands];
    private readonly MpcBand[] bands = new MpcBand[Bands + 1];
    private readonly int[][] quantised = [new int[FrameSize], new int[FrameSize]];

    private readonly Ac3Lfg random = new(0xDEADBEEF);

    /// <summary>
    /// The packet, copied once per packet and read from at increasing offsets.
    /// </summary>
    /// <remarks>
    /// The bit reader needs an array, and a packet holds up to sixty-four frames - so copying per
    /// FRAME would be sixty-four allocations of tens of kilobytes each, per packet. Copying once
    /// and using the reader's byte-offset overload is both what the C does (it does not copy at
    /// all) and what keeps this decoder at zero bytes per frame.
    /// </remarks>
    private byte[] packetBuffer = [];

    private readonly int[][] synthBuffer = [new int[512 * 2], new int[512 * 2]];
    private readonly int[] synthOffset = new int[MaxChannels];
    private readonly int[][][] subbandSamples = BuildSubbandSamples();

    /// <summary>Planar output, one array per channel, <see cref="FrameSize"/> samples each.</summary>
    public short[][] Output { get; } = [new short[FrameSize], new short[FrameSize]];

    /// <summary>Channels the stream declares.</summary>
    public int Channels => channels;

    /// <summary>The sample rate from the extradata.</summary>
    public int SampleRate => sampleRate;

    /// <summary>
    /// How many frames one packet holds.
    /// </summary>
    /// <remarks>
    /// <c>1 &lt;&lt; (exponent * 2)</c>, so 1, 4, 16 or 64 - and 64 is what every file in the
    /// corpus uses. A caller that decodes one frame per packet produces a sixty-fourth of the
    /// audio, which sounds like a stutter rather than like a broken decoder.
    /// </remarks>
    public int FramesPerPacket => framesPerPacket;

    private static int[][][] BuildSubbandSamples()
    {
        var result = new int[MaxChannels][][];

        for (int ch = 0; ch < MaxChannels; ch++)
        {
            result[ch] = new int[SamplesPerBand][];

            for (int t = 0; t < SamplesPerBand; t++)
                result[ch][t] = new int[Bands];
        }

        return result;
    }

    /// <summary>
    /// <c>build_vlc</c>: one table, from its code-length counts and its slice of a symbol stream.
    /// </summary>
    /// <remarks>
    /// The C stores how many codes exist at each length rather than the lengths themselves, and
    /// expands them <b>from length 16 downwards</b> into the per-symbol array that
    /// <c>ff_vlc_init_from_lengths</c> consumes. That direction is load-bearing: the symbols come
    /// from a flat shared stream and are matched to lengths positionally, so expanding upwards
    /// pairs every symbol with the wrong code length.
    /// </remarks>
    private static Mpc8Vlc Build(string name)
    {
        Mpc8Tables.VlcSpec spec = Array.Find(Mpc8Tables.Specs, s => s.Name == name);

        if (spec.Name is null)
            throw new ArgumentOutOfRangeException(nameof(name), name, "Musepack SV8: no such VLC.");

        byte[] counts = Mpc8Tables.LengthCounts[name];
        byte[] symbols = Mpc8Tables.StreamNamed(Mpc8Tables.Streams[name]);

        var lengths = new int[spec.Count];
        int at = 0;

        for (int length = 16; length > 0; length--)
        {
            for (int i = 0; i < counts[length - 1]; i++)
                lengths[at++] = length;
        }

        if (at != spec.Count)
        {
            throw new InvalidOperationException(
                $"Musepack SV8: {name} expands to {at} lengths but claims {spec.Count} symbols.");
        }

        int start = spec.Start;

        // The root bit count is min(longest length, 9), exactly as build_vlc computes it, and it
        // is kept with the table so every read uses the same number the table was built with.
        int bits = Math.Min(lengths[0], 9);

        VLCElem[] table = Vlc.InitFromLengths(
            bits, spec.Count,
            lengthOf: i => lengths[i],
            symbolOf: i => symbols[start + i],
            symbolOffset: spec.Offset);

        return new Mpc8Vlc(table, bits);
    }

    /// <summary>
    /// <c>mpc8_decode_init</c>: two bytes of extradata, read MSB-first and <b>not</b> byte-swapped.
    /// </summary>
    public bool Initialize(ReadOnlySpan<byte> codecPrivate)
    {
        if (codecPrivate.Length < 2)
            return false;

        var buffer = new byte[2];
        codecPrivate[..2].CopyTo(buffer);

        var reader = new GetBitContext();
        reader.InitGetBits8(buffer, 0, 2);

        int rateIndex = (int)reader.GetBits(3);

        // Four real rates and four reserved slots. A reserved index is refused rather than
        // defaulted: every other field would then be interpreted against a rate that does not
        // exist, and the file would play at the wrong speed rather than fail.
        if (rateIndex >= 4)
            return false;

        sampleRate = rateIndex switch
        {
            0 => 44100,
            1 => 48000,
            2 => 37800,
            _ => 32000,
        };

        maxBands = (int)reader.GetBits(5) + 1;

        if (maxBands >= Bands)
            return false;

        channels = (int)reader.GetBits(4) + 1;

        // ffmpeg refuses multichannel SV8 as an unimplemented feature rather than guessing at a
        // layout, and so does this. The container can state up to sixteen.
        if (channels > MaxChannels)
            return false;

        midSideStereo = (int)reader.GetBits(1);

        // THREE bits here, although ffmpeg's own demuxer masks this field to TWO when it computes
        // its time base (`extradata[1] & 3`). The two disagree for an exponent above 3; no file in
        // the corpus has one, and this follows the decoder, which is the side that reads samples.
        framesPerPacket = 1 << ((int)reader.GetBits(3) * 2);

        Array.Clear(needsAbsoluteScale);
        currentFrame = 0;
        lastBitsUsed = 0;
        lastMaxBand = 0;
        configured = true;

        return true;
    }

    /// <summary>
    /// <c>mpc8_decode_flush</c>: start the next packet as a keyframe.
    /// </summary>
    public void Flush()
    {
        currentFrame = 0;
        lastBitsUsed = 0;
        lastMaxBand = 0;

        Array.Clear(needsAbsoluteScale);
        Array.Clear(quantised[0]);
        Array.Clear(quantised[1]);

        foreach (int[] buffer in synthBuffer)
            Array.Clear(buffer);

        Array.Clear(synthOffset);
    }

    /// <summary>
    /// <c>mpc8_decode_frame</c>: one frame out of a packet that holds several.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Returns how many bytes of <paramref name="packet"/> were consumed, which the caller adds to
    /// its offset before calling again - that, plus the bit remainder this call skips on entry, is
    /// how a packet's frames are walked. Zero means the frame could not be decoded.
    /// </para>
    /// <para>
    /// <see cref="Output"/> holds the samples. <paramref name="isPacketStart"/> must be true for
    /// the first call on a new packet, because a packet boundary is where the running bit position
    /// restarts.
    /// </para>
    /// </remarks>
    public int DecodeFrame(ReadOnlySpan<byte> packet, int offset, bool isPacketStart,
                           out int produced)
    {
        produced = 0;

        if (!configured)
            throw new InvalidOperationException("Musepack SV8: DecodeFrame before Initialize.");

        if (offset < 0 || offset >= packet.Length)
            return 0;

        if (isPacketStart)
        {
            currentFrame = 0;

            // DOUBLING, for the reason Mpc8Demuxer.GrownTo states: an SV8 packet's size drifts
            // upward across a file, so growing to the exact size reallocates for every new
            // largest packet rather than O(log n) times. This grow and the demuxer's were
            // allocating the same number of bytes as each other on every new maximum, which is
            // why the no-alloc gate's two counters reported identical figures.
            if (packetBuffer.Length < packet.Length)
            {
                long doubled = (long)packetBuffer.Length * 2;
                packetBuffer = new byte[doubled > packet.Length && doubled <= int.MaxValue
                                            ? (int)doubled
                                            : packet.Length];
            }

            packet.CopyTo(packetBuffer);
        }

        int remaining = packet.Length - offset;

        // ONLY THE FIRST FRAME OF A PACKET IS A KEYFRAME. The coefficients are cleared and the
        // scale-factor flags set only here; later frames continue from that state.
        bool keyframe = currentFrame == 0;

        if (keyframe)
        {
            Array.Clear(quantised[0]);
            Array.Clear(quantised[1]);
            lastBitsUsed = 0;
        }

        var gb = new GetBitContext();
        gb.InitGetBits8(packetBuffer, offset, remaining);

        // The previous frame ended part way through a byte; the caller advanced by whole bytes, so
        // this skips the remainder.
        gb.SkipBits(lastBitsUsed & 7);

        int maxBand = keyframe
            ? GetModGolomb(ref gb, maxBands + 1)
            : lastMaxBand + Read(ref gb, BandVlc, 2);

        if (!keyframe && maxBand > 32)
            maxBand -= 33;

        // THE PACKET'S FRAMES HAVE RUN OUT. The C checks get_bits_left here and, if the read for
        // maxband went past the end, emits NO frame and reports the whole packet consumed. Without
        // it the last packet of a file yields one frame too many, built from padding - 1,951
        // frames where ffmpeg produces 1,950, which is a sample count that looks almost right.
        if (gb.GetBitsLeft() < 0)
        {
            produced = 0;
            return remaining;
        }

        if (maxBand > maxBands + 1 || maxBand < 0)
            return 0;

        lastMaxBand = maxBand;

        // THE BANDS ARE NOT CLEARED BETWEEN FRAMES, and clearing them is wrong rather than
        // merely wasteful. A non-keyframe codes its first scale factor as a delta against
        // scf_idx[ch][2] FROM THE PREVIOUS FRAME, so that value has to survive; the C zeroes only
        // the resolutions ABOVE maxband and leaves everything below untouched. Clearing the whole
        // array decoded frame 0 bit-exactly and then every frame after it wrongly, which reads
        // like a bitstream bug rather than a state one.
        if (maxBand > 0)
        {
            ReadResolutions(ref gb, maxBand);

            if (midSideStereo != 0)
                ReadMidSideMask(ref gb, maxBand);
        }

        for (int i = maxBand; i < maxBands; i++)
        {
            SetRes(ref bands[i], 0, 0);
            SetRes(ref bands[i], 1, 0);
        }

        if (keyframe)
        {
            // A FLAG, NOT A VALUE. Unlike SV7's oldDSCF this does not hold the previous scale
            // index; set to 1 it means "the next scale factor for this band is absolute".
            for (int i = 0; i < Bands; i++)
            {
                needsAbsoluteScale[0, i] = 1;
                needsAbsoluteScale[1, i] = 1;
            }
        }

        ReadScaleFactorPatterns(ref gb, maxBand);
        ReadScaleFactors(ref gb, maxBand);
        ReadQuantisedSamples(ref gb, maxBand);

        DequantizeAndSynth(maxBand - 1);

        produced = FrameSize;

        currentFrame++;

        // GetBitsCount, not Index: the reader starts at a byte offset into the packet, so Index
        // counts from the array's start and would carry the offset into the next frame's skip.
        lastBitsUsed = gb.GetBitsCount();

        if (currentFrame >= framesPerPacket)
            currentFrame = 0;

        int available = remaining << 3;

        // An overread, or only padding left at the end of a packet, consumes what is left.
        if (lastBitsUsed > available || (currentFrame == 0 && available - lastBitsUsed < 8))
            lastBitsUsed = available;

        return currentFrame != 0 ? lastBitsUsed >> 3 : remaining;
    }

    /// <summary>
    /// Subband resolutions, read from the <b>top band downwards</b> and delta coded.
    /// </summary>
    /// <remarks>
    /// The direction is the opposite of SV7's and is not cosmetic: each value is a delta against
    /// the running <c>last</c> for its channel, so reading the bands upwards pairs every delta
    /// with the wrong predecessor. The table used is selected by whether that running value
    /// exceeds 2, and the result wraps at 15 by subtracting 17.
    /// </remarks>
    private void ReadResolutions(ref GetBitContext gb, int maxBand)
    {
        Span<int> last = stackalloc int[2];

        for (int i = maxBand - 1; i >= 0; i--)
        {
            for (int ch = 0; ch < 2; ch++)
            {
                last[ch] += Read(ref gb, ResVlc[last[ch] > 2 ? 1 : 0], 2);

                if (last[ch] > 15)
                    last[ch] -= 17;

                SetRes(ref bands[i], ch, last[ch]);
            }
        }
    }

    /// <summary>
    /// The mid-side flags, as a bit mask over the bands that carry anything.
    /// </summary>
    /// <remarks>
    /// Coded as a count and then an enumerative selection of which of the non-empty bands are
    /// mid-side, which is far cheaper than a bit per band. The mask is consumed from the <i>top
    /// band downwards</i>, matching the order the resolutions were read in.
    /// </remarks>
    private void ReadMidSideMask(ref GetBitContext gb, int maxBand)
    {
        int count = 0;

        for (int i = 0; i < maxBand; i++)
        {
            if (GetRes(bands[i], 0) != 0 || GetRes(bands[i], 1) != 0)
                count++;
        }

        int t = GetModGolomb(ref gb, count);
        int mask = GetMask(ref gb, count, t);

        for (int i = maxBand - 1; i >= 0; i--)
        {
            if (GetRes(bands[i], 0) == 0 && GetRes(bands[i], 1) == 0)
                continue;

            bands[i].Msf = mask & 1;
            mask >>= 1;
        }
    }

    /// <summary>
    /// Which of the four scale-factor patterns each band uses.
    /// </summary>
    /// <remarks>
    /// One symbol covers <b>both channels</b> when both carry data: the table is selected by how
    /// many channels are non-empty, and the symbol splits into two two-bit patterns. Reading one
    /// symbol per channel consumes twice as many bits as the stream contains.
    /// </remarks>
    private void ReadScaleFactorPatterns(ref GetBitContext gb, int maxBand)
    {
        for (int i = 0; i < maxBand; i++)
        {
            bool left = GetRes(bands[i], 0) != 0;
            bool right = GetRes(bands[i], 1) != 0;

            if (!left && !right)
                continue;

            int count = (left ? 1 : 0) + (right ? 1 : 0) - 1;

            if (count < 0)
                continue;

            int t = Read(ref gb, ScfiVlc[count], 1);

            if (left)
                SetScfi(ref bands[i], 0, t >> (2 * count));

            if (right)
                SetScfi(ref bands[i], 1, t & 3);
        }
    }

    /// <summary>
    /// The three scale indexes per band per channel.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The first is absolute when this band's flag is set - seven raw bits less six - and a delta
    /// against the <i>third index of the previous frame</i> otherwise. The two after it are either
    /// a repeat of the one before, chosen by the pattern bits, or another delta.
    /// </para>
    /// <para>
    /// Every delta is folded with <c>&amp; 0x7F</c> before the bias is removed, so a scale factor
    /// that walks off the end wraps rather than saturating. That is defined behaviour here and not
    /// a bug to clamp away.
    /// </para>
    /// </remarks>
    private void ReadScaleFactors(ref GetBitContext gb, int maxBand)
    {
        for (int i = 0; i < maxBand; i++)
        {
            for (int ch = 0; ch < 2; ch++)
            {
                if (GetRes(bands[i], ch) == 0)
                    continue;

                (int idx0, int idx1, int idx2) = GetScfIdx(bands[i], ch);

                if (needsAbsoluteScale[ch, i] != 0)
                {
                    idx0 = (int)gb.GetBits(7) - 6;
                    needsAbsoluteScale[ch, i] = 0;
                }
                else
                {
                    int t = Read(ref gb, DscfVlc[1], 2);

                    if (t == 64)
                        t += (int)gb.GetBits(6);

                    idx0 = ((idx2 + t - 25) & 0x7F) - 6;
                }

                Span<int> idx = stackalloc int[3];
                idx[0] = idx0;

                for (int j = 0; j < 2; j++)
                {
                    if (((GetScfi(bands[i], ch) << j) & 2) != 0)
                    {
                        idx[j + 1] = idx[j];
                    }
                    else
                    {
                        int t = Read(ref gb, DscfVlc[0], 2);

                        if (t == 31)
                            t = 64 + (int)gb.GetBits(6);

                        idx[j + 1] = ((idx[j] + t - 25) & 0x7F) - 6;
                    }
                }

                SetScfIdx(ref bands[i], ch, idx[0], idx[1], idx[2]);
            }
        }
    }

    /// <summary>
    /// The quantised coefficients, by resolution.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Eight different codings. Resolution -1 is noise from the PRNG; 1 is a sign per selected
    /// sample over an enumerated mask; 2 packs three five-level samples per symbol; 3 and 4 pack
    /// two per symbol in one nibble each; 5 to 8 are one symbol per sample with the table chosen
    /// by a <b>running magnitude</b>; 9 and above are a symbol plus raw low bits.
    /// </para>
    /// <para>
    /// The running magnitude in resolutions 2 and 5 to 8 is the part that cannot be reordered:
    /// <c>cnt = (cnt &gt;&gt; 1) + magnitude</c> after each symbol, and the <i>next</i> symbol's
    /// table depends on it. Decoding the symbols out of order, or forgetting to carry it, picks
    /// the wrong table from the second symbol onwards.
    /// </para>
    /// </remarks>
    private void ReadQuantisedSamples(ref GetBitContext gb, int maxBand)
    {
        for (int i = 0, off = 0; i < maxBand; i++, off += SamplesPerBand)
        {
            for (int ch = 0; ch < 2; ch++)
            {
                int res = GetRes(bands[i], ch);
                int[] q = quantised[ch];

                switch (res)
                {
                    case -1:
                        for (int j = 0; j < SamplesPerBand; j++)
                            q[off + j] = (int)(random.Next() & 0x3FC) - 510;
                        break;

                    case 0:
                        break;

                    case 1:
                        for (int j = 0; j < SamplesPerBand; j += SamplesPerBand / 2)
                        {
                            int count = Read(ref gb, Q1Vlc, 2);
                            int mask = GetMask(ref gb, 18, count);

                            for (int k = 0; k < SamplesPerBand / 2; k++)
                            {
                                bool selected =
                                    (mask & (1 << (SamplesPerBand / 2 - k - 1))) != 0;

                                q[off + j + k] = selected ? ((int)gb.GetBits(1) << 1) - 1 : 0;
                            }
                        }

                        break;

                    case 2:
                    {
                        int count = 6;      // 2 * mpc8_thres[2]

                        for (int j = 0; j < SamplesPerBand; j += 3)
                        {
                            int t = Read(ref gb, Q2Vlc[count > 3 ? 1 : 0], 2);

                            q[off + j] = Mpc8Tables.Idx50[t];
                            q[off + j + 1] = Mpc8Tables.Idx51[t];
                            q[off + j + 2] = Mpc8Tables.Idx52[t];

                            count = (count >> 1) + Mpc8Tables.HuffQ2[t];
                        }

                        break;
                    }

                    case 3:
                    case 4:
                        for (int j = 0; j < SamplesPerBand; j += 2)
                        {
                            int t = Read(ref gb, Q3Vlc[res - 3], 2);

                            q[off + j + 1] = t >> 4;
                            q[off + j] = SignExtend(t, 4);
                        }

                        break;

                    case 5:
                    case 6:
                    case 7:
                    case 8:
                    {
                        uint threshold = Mpc8Tables.Thres[res];
                        int count = (int)(2 * threshold);

                        for (int j = 0; j < SamplesPerBand; j++)
                        {
                            Mpc8Vlc table = QuantVlc[res - 5][count > threshold ? 1 : 0];

                            q[off + j] = Read(ref gb, table, 2);
                            count = (count >> 1) + Math.Abs(q[off + j]);
                        }

                        break;
                    }

                    default:
                        for (int j = 0; j < SamplesPerBand; j++)
                        {
                            int value = Read(ref gb, Q9UpVlc, 2);

                            if (res != 9)
                            {
                                value <<= res - 9;
                                value |= (int)gb.GetBits(res - 9);
                            }

                            q[off + j] = value - ((1 << (res - 2)) - 1);
                        }

                        break;
                }
            }
        }
    }

    /// <summary><c>sign_extend</c>: take the low <paramref name="bits"/> bits as signed.</summary>
    private static int SignExtend(int value, int bits) => (value << (32 - bits)) >> (32 - bits);

    /// <summary>
    /// <c>mpc8_dec_base</c>: a code of the length the binomial table states, extended by one bit
    /// past a threshold.
    /// </summary>
    /// <remarks>
    /// This is how the enumerative coder spends a fractional number of bits: most codes are one
    /// bit shorter than the worst case, and only those at or above <c>cnk_lost</c> read the extra
    /// bit. Reading a fixed width is wrong for every value below the threshold.
    /// </remarks>
    private static int DecBase(ref GetBitContext gb, int k, int n)
    {
        int length = Mpc8Tables.CnkLen[k - 1][n - 1] - 1;
        int code = length > 0 ? (int)gb.GetBits(length) : 0;

        if (code >= Mpc8Tables.CnkLost[k - 1][n - 1])
            code = (int)(((code << 1) | (int)gb.GetBits(1)) - Mpc8Tables.CnkLost[k - 1][n - 1]);

        return code;
    }

    /// <summary>
    /// <c>mpc8_dec_enum</c>: one code to the bit mask of which of <c>n</c> positions are set.
    /// </summary>
    /// <remarks>
    /// Walks the binomial table from the top position downwards, stepping back a whole row of 32
    /// each time a position is taken. That backwards row step is why the table stays a flat
    /// [16][32] here rather than being reshaped into something tidier.
    /// </remarks>
    private static int DecEnum(ref GetBitContext gb, int k, int n)
    {
        int bits = 0;
        int row = k - 1;
        int code = DecBase(ref gb, k, n);

        do
        {
            n--;

            // RECORDED DIVERGENCE: the C's loop is `while (k > 0)` with no bound on n or on the
            // row, because on valid input the binomial table guarantees k reaches zero first. In
            // C an out-of-range step reads adjacent memory; here it would throw. So the walk
            // stops and returns what it has, which for corrupt input yields a wrong mask rather
            // than a crash - the same outcome the C reaches, by a defined route.
            if (row < 0 || n < 0)
                break;

            if (code >= Mpc8Tables.Cnk[row][n])
            {
                bits |= 1 << n;
                code -= (int)Mpc8Tables.Cnk[row][n];
                row--;
                k--;
            }
        }
        while (k > 0);

        return bits;
    }

    /// <summary><c>mpc8_get_mod_golomb</c>.</summary>
    private static int GetModGolomb(ref GetBitContext gb, int m) =>
        Mpc8Tables.CnkLen[0][m] < 1 ? 0 : DecBase(ref gb, 1, m + 1);

    /// <summary>
    /// <c>mpc8_get_mask</c>: which of <paramref name="size"/> positions are set.
    /// </summary>
    /// <remarks>
    /// <b>The mask is inverted when more than half the positions are set</b>, because the
    /// enumerative code is built over the smaller of the two counts - that is what
    /// <c>FFMIN(t, size - t)</c> is for. Dropping the inversion gives exactly the complement of
    /// the right answer whenever a band is more than half populated.
    /// </remarks>
    private static int GetMask(ref GetBitContext gb, int size, int t)
    {
        int mask = 0;

        if (t != 0 && t != size)
            mask = DecEnum(ref gb, Math.Min(t, size - t), size);

        if ((t << 1) > size)
            mask = ~mask;

        return mask;
    }

    /// <summary>
    /// <c>ff_mpc_dequantize_and_synth</c>, shared with SV7.
    /// </summary>
    /// <remarks>
    /// Identical to SV7's: the multiply is <b>float</b> and saturated into int32 before the
    /// fixed-point filterbank, <c>CC</c> is indexed from -1, the scale index is masked to a byte,
    /// and the dither state is reset per frame but carried across both channels within it.
    /// </remarks>
    private void DequantizeAndSynth(int maxBand)
    {
        foreach (int[][] channel in subbandSamples)
        {
            foreach (int[] slot in channel)
                Array.Clear(slot);
        }

        for (int i = 0, off = 0; i <= maxBand; i++, off += SamplesPerBand)
        {
            for (int ch = 0; ch < 2; ch++)
            {
                int res = GetRes(bands[i], ch);
                if (res == 0)
                    continue;

                (int idx0, int idx1, int idx2) = GetScfIdx(bands[i], ch);
                int[] q = quantised[ch];

                for (int third = 0; third < 3; third++)
                {
                    int scfIdx = third == 0 ? idx0 : third == 1 ? idx1 : idx2;
                    float mul = MpcTables.CC[res + 1] * MpcTables.SCF[scfIdx & 0xFF];

                    for (int j = third * 12; j < (third + 1) * 12; j++)
                    {
                        float value = mul * q[j + off];
                        subbandSamples[ch][j][i] =
                            (int)Math.Clamp(value, int.MinValue, int.MaxValue);
                    }
                }
            }

            if (bands[i].Msf == 0)
                continue;

            for (int j = 0; j < SamplesPerBand; j++)
            {
                uint t1 = (uint)subbandSamples[0][j][i];
                uint t2 = (uint)subbandSamples[1][j][i];
                subbandSamples[0][j][i] = (int)(t1 + t2);
                subbandSamples[1][j][i] = (int)(t1 - t2);
            }
        }

        Synth();
    }

    /// <summary><c>mpc_synth</c>: the filterbank, with the dither state shared across channels.</summary>
    private void Synth()
    {
        int ditherState = 0;

        for (int ch = 0; ch < channels; ch++)
        {
            for (int i = 0; i < SamplesPerBand; i++)
            {
                MpaSynthFixed.SynthFilter(
                    synthBuffer[ch], ref synthOffset[ch], MpaSynthFixed.Window,
                    ref ditherState, Output[ch].AsSpan(32 * i, 32), 1,
                    subbandSamples[ch][i]);
            }
        }
    }

    // ── the Band struct's per-channel fields, shared in shape with SV7's ──

    private static int GetRes(in MpcBand band, int channel) => channel == 0 ? band.Res0 : band.Res1;

    private static void SetRes(ref MpcBand band, int channel, int value)
    {
        if (channel == 0) band.Res0 = value;
        else band.Res1 = value;
    }

    private static int GetScfi(in MpcBand band, int channel) =>
        channel == 0 ? band.Scfi0 : band.Scfi1;

    private static void SetScfi(ref MpcBand band, int channel, int value)
    {
        if (channel == 0) band.Scfi0 = value;
        else band.Scfi1 = value;
    }

    private static (int, int, int) GetScfIdx(in MpcBand band, int channel) =>
        channel == 0
            ? (band.ScfIdx00, band.ScfIdx01, band.ScfIdx02)
            : (band.ScfIdx10, band.ScfIdx11, band.ScfIdx12);

    private static void SetScfIdx(ref MpcBand band, int channel, int a, int b, int c)
    {
        if (channel == 0)
        {
            band.ScfIdx00 = a;
            band.ScfIdx01 = b;
            band.ScfIdx02 = c;
        }
        else
        {
            band.ScfIdx10 = a;
            band.ScfIdx11 = b;
            band.ScfIdx12 = c;
        }
    }
}
