// MediaKernel - port of av_ac3_parse_header and the part of ff_ac3_parse_header
// (libavcodec/ac3_parser.c) that decides whether a header is valid and how long its frame is.

namespace MediaKernel.Core.Codecs.AC3;

/// <summary>
/// AC-3 / E-AC-3 sync frame header parsing as libavformat's probes use it: the bitstream id and
/// frame size, or an error for a header FFmpeg would reject.
/// </summary>
public static class Ac3Parser
{
    private const int Ac3HeaderSize = 7;
    private const int Eac3MaxChannels = 16;

    private const int Eac3FrameTypeDependent = 1;
    private const int Eac3FrameTypeReserved = 3;

    // ff_ac3_frame_size_tab (ac3tab.c): 16-bit words per frame by frame size code and sample rate code.
    private static readonly ushort[,] FfAc3FrameSizeTab =
    {
        { 64, 69, 96 }, { 64, 70, 96 }, { 80, 87, 120 }, { 80, 88, 120 },
        { 96, 104, 144 }, { 96, 105, 144 }, { 112, 121, 168 }, { 112, 122, 168 },
        { 128, 139, 192 }, { 128, 140, 192 }, { 160, 174, 240 }, { 160, 175, 240 },
        { 192, 208, 288 }, { 192, 209, 288 }, { 224, 243, 336 }, { 224, 244, 336 },
        { 256, 278, 384 }, { 256, 279, 384 }, { 320, 348, 480 }, { 320, 349, 480 },
        { 384, 417, 576 }, { 384, 418, 576 }, { 448, 487, 672 }, { 448, 488, 672 },
        { 512, 557, 768 }, { 512, 558, 768 }, { 640, 696, 960 }, { 640, 697, 960 },
        { 768, 835, 1152 }, { 768, 836, 1152 }, { 896, 975, 1344 }, { 896, 976, 1344 },
        { 1024, 1114, 1536 }, { 1024, 1115, 1536 }, { 1152, 1253, 1728 }, { 1152, 1254, 1728 },
        { 1280, 1393, 1920 }, { 1280, 1394, 1920 },
    };

    // The number of channels each entry of ff_eac3_custom_channel_map_locations (ac3tab.c) adds
    // to a dependent stream's channel layout. The entries are disjoint, so the popcount of their
    // union is the sum of these.
    private static readonly byte[] EAc3CustomChannelMapCounts = [1, 1, 1, 1, 1, 2, 2, 1, 1, 2, 2, 2, 1, 2, 1, 1];

    /// <summary>
    /// av_ac3_parse_header: 0 with the bitstream id and frame size (bytes) of the sync frame at
    /// the start of <paramref name="buf"/>, or a negative value for a header FFmpeg rejects. At
    /// most 32 bytes are read, zero-padded as av_ac3_parse_header pads them.
    /// </summary>
    public static int AvAc3ParseHeader(ReadOnlySpan<byte> buf, out byte bitstreamId, out ushort frameSize)
    {
        bitstreamId = 0;
        frameSize = 0;
        Span<byte> tmp = stackalloc byte[32 + 64];
        tmp.Clear();
        buf[..Math.Min(32, buf.Length)].CopyTo(tmp);
        var gbc = new BitReader(tmp);

        int err = FfAc3ParseHeader(ref gbc, out int bsid, out int size);
        if (err < 0)
            return -1;
        bitstreamId = (byte)bsid;
        frameSize = (ushort)size;
        return 0;
    }

    /// <summary>
    /// ff_ac3_parse_header, reduced to its failure conditions and the two fields
    /// av_ac3_parse_header returns. The rest of the AC-3 bsi (ac3_parse_header) cannot fail and is
    /// not read; E-AC-3's eac3_parse_header is read as far as its last failure condition.
    /// </summary>
    private static int FfAc3ParseHeader(ref BitReader gbc, out int bitstreamId, out int frameSize)
    {
        bitstreamId = 0;
        frameSize = 0;

        int syncWord = gbc.GetBits(16);
        if (syncWord != 0x0B77)
            return -1; // AC3_PARSE_ERROR_SYNC

        /* read ahead to bsid to distinguish between AC-3 and E-AC-3 */
        bitstreamId = (int)(gbc.ShowBitsLong(29) & 0x1F);
        if (bitstreamId > 16)
            return -2; // AC3_PARSE_ERROR_BSID

        if (bitstreamId <= 10)
        {
            /* Normal AC-3 */
            gbc.SkipBits(16); // crc1
            int srCode = gbc.GetBits(2);
            if (srCode == 3)
                return -3; // AC3_PARSE_ERROR_SAMPLE_RATE

            int frameSizeCode = gbc.GetBits(6);
            if (frameSizeCode > 37)
                return -4; // AC3_PARSE_ERROR_FRAME_SIZE

            frameSize = FfAc3FrameSizeTab[frameSizeCode, srCode] * 2;
        }
        else
        {
            /* Enhanced AC-3 */
            int frameType = gbc.GetBits(2);
            if (frameType == Eac3FrameTypeReserved)
                return -5; // AC3_PARSE_ERROR_FRAME_TYPE

            int substreamId = gbc.GetBits(3);

            frameSize = (gbc.GetBits(11) + 1) << 1;
            if (frameSize < Ac3HeaderSize)
                return -4; // AC3_PARSE_ERROR_FRAME_SIZE

            int srCode = gbc.GetBits(2);
            if (srCode == 3)
            {
                int srCode2 = gbc.GetBits(2);
                if (srCode2 == 3)
                    return -3; // AC3_PARSE_ERROR_SAMPLE_RATE
            }
            else
            {
                gbc.SkipBits(2); // num_blocks
            }

            int channelMode = gbc.GetBits(3);
            gbc.SkipBits(1); // lfe_on

            // eac3_parse_header
            if (substreamId != 0)
                return -5; // AC3_PARSE_ERROR_FRAME_TYPE

            gbc.SkipBits(5); // skip bitstream id

            /* volume control params */
            for (int i = 0; i < (channelMode != 0 ? 1 : 2); i++)
            {
                gbc.SkipBits(5); // dialog_normalization
                if (gbc.GetBits(1) != 0) // compression_exists
                    gbc.SkipBits(8);
            }

            /* dependent stream channel map */
            if (frameType == Eac3FrameTypeDependent && gbc.GetBits(1) != 0)
            {
                int channelMap = gbc.GetBits(16);
                int channels = 0;
                for (int i = 0; i < 16; i++)
                {
                    if ((channelMap & (1 << (Eac3MaxChannels - i - 1))) != 0)
                        channels += EAc3CustomChannelMapCounts[i];
                }
                if (channels > Eac3MaxChannels)
                    return -6; // AC3_PARSE_ERROR_CHANNEL_MAP
            }
        }
        return 0;
    }

    /// <summary>
    /// The E-AC-3 arm of ff_ac3_parse_header (ac3_parser.c:352-386) plus the part of
    /// eac3_parse_header that cannot fail, as an <see cref="Ac3SyncFrame"/>. False for a header
    /// FFmpeg would reject, and for a plain AC-3 one - that is the other arm's job.
    /// </summary>
    /// <remarks>
    /// This exists because <see cref="Ac3FrameParser.TryParseHeader"/> had no E-AC-3 arm at all.
    /// It read fscod and frmsizecod out of byte 4 and indexed the AC-3 frame size table with them
    /// whatever the bitstream id, and since those bits are the middle of E-AC-3's 11-bit frmsiz,
    /// every field it produced for an E-AC-3 frame was wrong. One 48 kHz 5.1 stream of 1,024-byte
    /// frames read as 448-byte ones, which is how a half-second file came to be reported as seven
    /// seconds long. The bits are in different places in the two layouts and the only thing that
    /// says which is which - the bitstream id - sits at the same offset in both, 40 bits in, by
    /// design.
    /// </remarks>
    public static bool TryParseEnhancedHeader(ReadOnlySpan<byte> data, out Ac3SyncFrame frame)
    {
        frame = default;

        // Padded, because the bit reader walks past the fields it is given and a short tail at the
        // end of a file must read as zeroes rather than throw.
        Span<byte> padded = stackalloc byte[32 + 64];
        padded.Clear();
        data[..Math.Min(32, data.Length)].CopyTo(padded);

        var gbc = new BitReader(padded);

        if (gbc.GetBits(16) != Ac3SyncFrame.SyncWord)
            return false;

        // Read ahead to bsid, which sits 40 bits in whichever layout follows.
        int bitstreamId = (int)(gbc.ShowBitsLong(29) & 0x1F);
        if (bitstreamId > 16)
            return false;
        if (bitstreamId <= 10)
            return false; // Plain AC-3. Ac3FrameParser's own arm reads this.

        int frameType = gbc.GetBits(2);
        if (frameType == Eac3FrameTypeReserved)
            return false;

        int substreamId = gbc.GetBits(3);

        int frameSize = (gbc.GetBits(11) + 1) << 1;
        if (frameSize < Ac3HeaderSize)
            return false;

        // num_blocks is 6 unless numblkscod says otherwise, and at a reduced sample rate those two
        // bits carry the second sample rate code instead, so 6 is what stands.
        int numBlocks = 6;
        int srCode = gbc.GetBits(2);
        int sampleRate;

        if (srCode == 3)
        {
            int srCode2 = gbc.GetBits(2);
            if (srCode2 == 3)
                return false;

            sampleRate = SampleRateTab[srCode2] / 2;
        }
        else
        {
            numBlocks = Eac3Blocks[gbc.GetBits(2)];
            sampleRate = SampleRateTab[srCode];
        }

        int channelMode = gbc.GetBits(3);
        bool lfeOn = gbc.GetBits(1) != 0;

        // ff_ac3_parse_header: 8 * frame_size * sample_rate / (num_blocks * 256). This is the
        // whole reason num_blocks has to be right - it is the divisor, so taking 6 for 1 states a
        // sixth of the real bit rate.
        int bitRate = (int)(8L * frameSize * sampleRate / (numBlocks * 256));

        // eac3_parse_header's two rejections, in its order.
        if (substreamId != 0)
            return false;

        gbc.SkipBits(5); // bitstream id, already read above

        // Volume control params. Two sets when channel_mode is 0 (dual mono), one otherwise.
        int dialogNormalization = 0;

        for (int i = 0; i < (channelMode != 0 ? 1 : 2); i++)
        {
            int dialnorm = -gbc.GetBits(5);
            if (i == 0)
                dialogNormalization = dialnorm;

            if (gbc.GetBits(1) != 0) // compression_exists
                gbc.SkipBits(8);     // heavy_dynamic_range
        }

        if (frameType == Eac3FrameTypeDependent && gbc.GetBits(1) != 0)
        {
            int channelMap = gbc.GetBits(16);
            int channels = 0;

            for (int i = 0; i < 16; i++)
            {
                if ((channelMap & (1 << (Eac3MaxChannels - i - 1))) != 0)
                    channels += EAc3CustomChannelMapCounts[i];
            }

            if (channels > Eac3MaxChannels)
                return false;
        }

        frame = new Ac3SyncFrame(
            frameSize,
            sampleRate,
            bitRate,
            bitstreamId,
            // bsmod is read only by the AC-3 arm; FFmpeg leaves bitstream_mode at the zero its
            // caller allocated for an E-AC-3 header, which is CompleteMain.
            Ac3BitstreamMode.CompleteMain,
            (Ac3AudioCodingMode)channelMode,
            lfeOn,
            // There is no frame size code in this layout - frmsiz states the size directly - so
            // this is FFmpeg's own "not applicable" for the neighbouring ac3_bit_rate_code rather
            // than a zero that would read as a real code.
            frameSizeCode: -1,
            sampleRateCode: srCode,
            dialogNormalization,
            numBlocks,
            (Ac3FrameType)frameType,
            substreamId);

        return true;
    }

    /// <summary>eac3_blocks (ac3_parser.c:41): audio blocks per frame by numblkscod.</summary>
    private static readonly int[] Eac3Blocks = [1, 2, 3, 6];

    /// <summary>ff_ac3_sample_rate_tab (ac3tab.c), by sample rate code.</summary>
    private static readonly int[] SampleRateTab = [48000, 44100, 32000];

    /// <summary>The subset of GetBitContext the header parse needs, MSB first over a padded buffer.</summary>
    private ref struct BitReader(ReadOnlySpan<byte> buffer)
    {
        private readonly ReadOnlySpan<byte> buffer = buffer;
        private int index;

        public uint ShowBitsLong(int n)
        {
            uint value = 0;
            for (int i = 0; i < n; i++)
            {
                int bit = index + i;
                value = (value << 1) | (uint)((buffer[bit >> 3] >> (7 - (bit & 7))) & 1);
            }
            return value;
        }

        public int GetBits(int n)
        {
            int value = (int)ShowBitsLong(n);
            index += n;
            return value;
        }

        public void SkipBits(int n) => index += n;
    }
}
