// The parser stage FFmpeg puts between a demuxer and a decoder where the container's packets are
// not the codec's frames: libavcodec/aac_ac3_parser.c, aac_parser.c, ac3_parser.c and
// dca_parser.c, with the joining and the timestamps of parser.c.
//
// A PES packet holds several frames, or parts of them. The AAC, AC-3 and DTS decoders take one
// frame, so a transport stream played the first frame of each packet and lost the rest: 6 seconds
// of 30 for AAC and 10 for AC-3, with nothing reported.
//
// MPEG audio is not here. MpegAudioDecoderAdapter frames its own input.

using System;
using System.Collections.Generic;
using MediaKernel.Core.Codecs.AAC;
using MediaKernel.Core.Codecs.AC3;

namespace MediaKernel.Core.Codecs.Audio;

/// <summary>
/// Cuts what a container delivers into whole frames and gives them to another decoder one by one.
/// </summary>
internal sealed class FramingAudioDecoder : IAudioDecoder, IStatesMixLevels
{
    public AudioMixLevels? MixLevels => (Inner as IStatesMixLevels)?.MixLevels;

    private enum Syntax { Adts, Ac3, Dts }

    private const int HeaderSize = 7; // AC3_HEADER_SIZE and AV_AAC_ADTS_HEADER_SIZE

    private readonly Syntax syntax;

    /// <summary>The frame being collected, from its first byte, and whatever follows it.</summary>
    private byte[] buffer = new byte[1 << 13];
    private int buffered;

    /// <summary>Bytes of the stream that came before <see cref="buffer"/>.</summary>
    private long consumed;

    /// <summary>A frame that was cut off the front of the buffer and is being decoded, or 0.</summary>
    private int frameInHand;

    /// <summary>
    /// <c>remaining_size</c>, but counted from the start of the buffer: where the frame ends, or
    /// where the search for the next header goes on.
    /// </summary>
    private int frameEnd;
    private bool needNextHeader;

    /// <summary>How far the search for a header has got.</summary>
    private int searched;

    private bool endOfStream;

    /// <summary>
    /// Where each packet began and the time it stated, <c>cur_frame_offset</c> and
    /// <c>cur_frame_pts</c>. A packet's time belongs to the first frame that starts in it.
    /// </summary>
    private readonly Queue<(long Offset, long Pts)> packetTimes = new();

    // dca_parser.c
    private uint lastMarker;
    private int dtsFrameSize, dtsSize, dtsState;
    private int dtsStart;
    private ulong dtsBits = ulong.MaxValue;

    private FramingAudioDecoder(IAudioDecoder inner, Syntax syntax)
    {
        Inner = inner;
        this.syntax = syntax;
    }

    /// <summary>
    /// The decoder with framing in front of it, or the decoder itself if the codec is not one
    /// this can cut into frames.
    /// </summary>
    public static IAudioDecoder Wrap(IAudioDecoder decoder, string codecId) => codecId switch
    {
        "aac" => new FramingAudioDecoder(decoder, Syntax.Adts),
        "ac3" or "eac3" => new FramingAudioDecoder(decoder, Syntax.Ac3),
        "dts" => new FramingAudioDecoder(decoder, Syntax.Dts),
        _ => decoder,
    };

    /// <summary>The decoder that gets the frames.</summary>
    public IAudioDecoder Inner { get; }

    public string CodecId => Inner.CodecId;
    public bool IsHardwareAccelerated => Inner.IsHardwareAccelerated;
    public int SampleRate => Inner.SampleRate;
    public int Channels => Inner.Channels;
    public int BitsPerSample => Inner.BitsPerSample;
    public ulong ChannelMask => Inner.ChannelMask;

    public bool Initialize(ReadOnlySpan<byte> codecPrivate) => Inner.Initialize(codecPrivate);

    public void ConfigureAudio(
        int sampleRate, int channels, int blockAlign = 0, int bitsPerCodedSample = 0) =>
        Inner.ConfigureAudio(sampleRate, channels, blockAlign, bitsPerCodedSample);

    public void DrainPendingFrames() => endOfStream = true;

    public void Flush()
    {
        buffered = frameInHand = frameEnd = searched = 0;
        consumed = 0;
        needNextHeader = endOfStream = false;
        packetTimes.Clear();
        lastMarker = 0;
        dtsFrameSize = dtsSize = dtsState = dtsStart = 0;
        dtsBits = ulong.MaxValue;
        Inner.Flush();
    }

    public void Dispose() => Inner.Dispose();

    public DecodedAudioFrame? Decode(ReadOnlySpan<byte> data, long presentationTimeTicks)
    {
        if (!data.IsEmpty)
        {
            // Kept without a time as well: a frame that starts in this packet has none, and must
            // not be given the one an earlier packet left unclaimed.
            packetTimes.Enqueue((consumed + buffered, presentationTimeTicks));
            Append(data);
        }

        // A frame may decode to more than one, for instance where AC-3 frames follow a header
        // the parser did not accept.
        if (frameInHand != 0)
        {
            DecodedAudioFrame? more = Inner.Decode([], DecodedAudioFrame.NoTimestamp);
            if (more != null)
                return more;
            DropFrame();
        }

        while (ParseNext(out int size))
        {
            long pts = FetchTimestamp(consumed);
            frameInHand = size;

            int skip = syntax == Syntax.Dts && size > dtsStart ? dtsStart : 0;
            dtsStart = 0;

            DecodedAudioFrame? frame = Inner.Decode(buffer.AsSpan(skip, size - skip), pts);
            if (frame != null)
                return frame;

            // One damaged frame is not the end of the stream.
            DropFrame();
        }

        return null;
    }

    private void Append(ReadOnlySpan<byte> data)
    {
        if (buffered + data.Length > buffer.Length)
            Array.Resize(ref buffer, Math.Max(buffered + data.Length, buffer.Length * 2));

        data.CopyTo(buffer.AsSpan(buffered));
        buffered += data.Length;
    }

    /// <summary>Takes the decoded frame off the buffer.</summary>
    private void DropFrame()
    {
        int count = frameInHand;
        frameInHand = 0;
        buffer.AsSpan(count, buffered - count).CopyTo(buffer);
        buffered -= count;
        consumed += count;
        frameEnd = Math.Max(0, frameEnd - count);
        searched = Math.Max(0, searched - count);
    }

    /// <summary>
    /// The size of the frame at the start of the buffer, once it is all there. At the end of the
    /// stream that is everything left.
    /// </summary>
    private bool ParseNext(out int size)
    {
        size = syntax == Syntax.Dts ? FindDtsFrameEnd() : FindFrameEnd();
        if (size <= 0 && endOfStream)
            size = buffered;
        return size > 0;
    }

    /// <summary><c>ff_aac_ac3_parse</c></summary>
    private int FindFrameEnd()
    {
        while (true)
        {
            if (frameEnd != 0 && !needNextHeader)
            {
                if (buffered < frameEnd)
                    return 0;
                int end = frameEnd;
                searched = end;
                // Counted from the start of the next frame, nothing is known of it.
                frameEnd = end;
                needNextHeader = true;
                return end;
            }

            int at = Math.Max(searched, frameEnd);
            int length = 0;
            bool startsFrame = true;
            for (; at + HeaderSize <= buffered; at++)
            {
                length = Sync(buffer.AsSpan(at, HeaderSize), out bool needNext, out startsFrame);
                if (length > 0)
                {
                    needNextHeader = needNext;
                    break;
                }
            }

            if (length <= 0)
            {
                searched = at;
                return 0;
            }

            frameEnd = at + length;
            searched = frameEnd;
            if (startsFrame && at > 0)
                return at;
        }
    }

    private int Sync(ReadOnlySpan<byte> header, out bool needNextHeader, out bool startsFrame) =>
        syntax == Syntax.Adts
            ? AacSync(header, out needNextHeader, out startsFrame)
            : Ac3Sync(header, out needNextHeader, out startsFrame);

    /// <summary><c>aac_sync</c></summary>
    private static int AacSync(ReadOnlySpan<byte> header, out bool needNextHeader, out bool startsFrame)
    {
        needNextHeader = false;
        startsFrame = true;

        if (header[0] != 0xFF || (header[1] & 0xF0) != 0xF0)
            return 0;
        if ((header[2] >> 2 & 0xF) > 12) // ff_mpeg4audio_sample_rates has 13 rates
            return 0;

        int length = (header[3] & 3) << 11 | header[4] << 3 | header[5] >> 5;
        return length < HeaderSize ? 0 : length;
    }

    private readonly byte[] swapped = new byte[HeaderSize];

    /// <summary><c>ac3_sync</c></summary>
    private int Ac3Sync(ReadOnlySpan<byte> header, out bool needNextHeader, out bool startsFrame)
    {
        needNextHeader = startsFrame = true;

        if (header[0] is not (0x0B or 0x77))
            return 0;

        if (header[0] == 0x77 && header[1] == 0x0B)
        {
            for (int i = 0; i < HeaderSize - 1; i++)
                swapped[i] = header[i ^ 1];
            swapped[HeaderSize - 1] = header[HeaderSize - 1];
            header = swapped;
        }

        var gb = new Ac3BitReader(header, HeaderSize);
        if (Ac3HeaderParser.Parse(ref gb, out Ac3HeaderInfo hdr) != 0)
            return 0;

        startsFrame = hdr.FrameType != Ac3HeaderParser.FrameTypeDependent;
        needNextHeader = startsFrame || hdr.FrameType != Ac3HeaderParser.FrameTypeAc3Convert;
        return hdr.FrameSize;
    }

    // ── DTS ──────────────────────────────────────────────────────────────

    private const uint CoreBe = 0x7FFE8001, CoreLe = 0xFE7F0180;
    private const uint Core14Be = 0x1FFFE800, Core14Le = 0xFF1F00E8;
    private const uint Substream = 0x64582025;

    private static bool IsCoreMarker(ulong state) =>
        (state & 0xFFFFFFFFF0FF) == ((ulong)Core14Le << 16 | 0xF007)
        || (state & 0xFFFFFFFFFFF0) == ((ulong)Core14Be << 16 | 0x07F0)
        || (state & 0xFFFFFFFF00FC) == ((ulong)CoreLe << 16 | 0x00FC)
        || (state & 0xFFFFFFFFFC00) == ((ulong)CoreBe << 16 | 0xFC00);

    private static bool IsSubstreamMarker(ulong state) => (uint)state == Substream;

    private static ulong FromLittleEndian(ulong state) =>
        (state & 0xFF00FF00) >> 8 | (state & 0x00FF00FF) << 8;

    private static ulong From14Bits(ulong state) =>
        (state & 0x3FFF0000) >> 8 | (state & 0x00003FFF) >> 6;

    private static int CoreFrameSize(ulong state) => (int)(state >> 4 & 0x3FFF) + 1;

    private static int SubstreamFrameSize(ulong state) => (state & 0x2000000000) != 0
        ? (int)(state >> 5 & 0xFFFFF) + 1
        : (int)(state >> 13 & 0x0FFFF) + 1;

    /// <summary>
    /// <c>dca_find_frame_end</c>: a frame goes from one marker to the next of the same kind, past
    /// the size its header states, and takes in the extension substream after the core.
    /// </summary>
    private int FindDtsFrameEnd()
    {
        int i = searched;

        for (; i < buffered; i++)
        {
            dtsSize++;
            dtsBits = dtsBits << 8 | buffer[i];
            bool substream = IsSubstreamMarker(dtsBits);

            if (dtsState == 0)
            {
                bool core = IsCoreMarker(dtsBits);
                uint coreMarker = (uint)(dtsBits >> 16);
                if ((core || substream)
                    && (lastMarker == 0 || lastMarker == coreMarker || lastMarker == Substream))
                {
                    if (lastMarker == 0)
                        dtsStart = substream ? dtsSize - 4 : dtsSize - 6;
                    lastMarker = substream ? Substream : coreMarker;
                    dtsState = 1;
                    dtsSize = 0;
                }

                continue;
            }

            if (dtsState == 1)
            {
                (int at, int size) = lastMarker switch
                {
                    CoreBe => (2, CoreFrameSize(dtsBits)),
                    CoreLe => (2, CoreFrameSize(FromLittleEndian(dtsBits))),
                    Core14Be => (4, CoreFrameSize(From14Bits(dtsBits))),
                    Core14Le => (4, CoreFrameSize(From14Bits(FromLittleEndian(dtsBits)))),
                    _ => (6, SubstreamFrameSize(dtsBits)),
                };
                if (dtsSize == at)
                {
                    dtsFrameSize = size;
                    dtsState = lastMarker == CoreBe ? 2 : 4;
                }

                continue;
            }

            if (dtsState == 2 && substream && dtsFrameSize <= dtsSize + 2)
            {
                dtsFrameSize = dtsSize + 2;
                dtsState = 3;
                continue;
            }

            if (dtsState == 3)
            {
                if (dtsSize == dtsFrameSize + 4)
                {
                    dtsFrameSize += SubstreamFrameSize(dtsBits);
                    dtsState = 4;
                }

                continue;
            }

            if (dtsFrameSize > dtsSize)
                continue;

            if ((IsCoreMarker(dtsBits) || substream)
                && (lastMarker == (uint)(dtsBits >> 16) || lastMarker == Substream))
            {
                dtsState = 0;
                dtsBits = ulong.MaxValue;
                dtsSize = 0;
                return searched = substream ? i - 3 : i - 5;
            }
        }

        searched = i;
        return 0;
    }

    /// <summary>
    /// <c>ff_fetch_timestamp</c>: the time of the packet the frame starts in, if no frame before
    /// it started there.
    /// </summary>
    private long FetchTimestamp(long frameStart)
    {
        long pts = DecodedAudioFrame.NoTimestamp;

        while (packetTimes.Count > 0 && packetTimes.Peek().Offset <= frameStart)
            pts = packetTimes.Dequeue().Pts;

        return pts;
    }
}
