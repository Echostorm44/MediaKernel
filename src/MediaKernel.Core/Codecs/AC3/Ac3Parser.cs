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
