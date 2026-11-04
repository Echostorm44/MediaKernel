// MediaKernel - port of libavcodec/mpegaudiodecheader.c and mpegaudiodecheader.h
// (with the tables of mpegaudiotabs.h it reads).

using System.Runtime.CompilerServices;

namespace MediaKernel.Core.Codecs.MP3;

/// <summary>MPADecodeHeader: what <see cref="MpegAudioDecodeHeader.AvprivMpegaudioDecodeHeader"/> fills in.</summary>
public struct MpaDecodeHeader
{
    public int FrameSize;
    public int ErrorProtection;
    public int Layer;
    public int SampleRate;
    public int SampleRateIndex;
    public int BitRate;
    public int NbChannels;
    public int Mode;
    public int ModeExt;
    public int Lsf;
}

/// <summary>
/// The MPEG audio frame header decode every libavformat MPEG audio probe and parser uses, ported
/// function for function so a probe built on it sees exactly the frames FFmpeg sees.
/// </summary>
public static class MpegAudioDecodeHeader
{
    /// <summary>MP3_MASK: the header bits that stay the same from frame to frame of one stream.</summary>
    public const uint Mp3Mask = 0xFFFE0CCF;

    private const int MpaMono = 3;

    private static readonly ushort[,,] FfMpaBitrateTab =
    {
        {
            { 0, 32, 64, 96, 128, 160, 192, 224, 256, 288, 320, 352, 384, 416, 448 },
            { 0, 32, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 384 },
            { 0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320 },
        },
        {
            { 0, 32, 48, 56, 64, 80, 96, 112, 128, 144, 160, 176, 192, 224, 256 },
            { 0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160 },
            { 0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160 },
        },
    };

    private static readonly ushort[] FfMpaFreqTab = [44100, 48000, 32000];

    /// <summary>ff_mpa_check_header: 0 when the 32 bits can be an MPEG audio frame header, else -1.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int FfMpaCheckHeader(uint header)
    {
        /* header */
        if ((header & 0xffe00000) != 0xffe00000)
            return -1;
        /* version check */
        if ((header & (3 << 19)) == 1 << 19)
            return -1;
        /* layer check */
        if ((header & (3 << 17)) == 0)
            return -1;
        /* bit rate */
        if ((header & (0xf << 12)) == 0xf << 12)
            return -1;
        /* frequency */
        if ((header & (3 << 10)) == 3 << 10)
            return -1;
        return 0;
    }

    /// <summary>
    /// avpriv_mpegaudio_decode_header: decodes a checked header. Returns a negative value for an
    /// invalid header, 1 for free format (no frame size can be computed), 0 otherwise.
    /// </summary>
    public static int AvprivMpegaudioDecodeHeader(ref MpaDecodeHeader s, uint header)
    {
        int sampleRate, frameSize, mpeg25, padding;
        int sampleRateIndex, bitrateIndex;
        int ret;

        ret = FfMpaCheckHeader(header);
        if (ret < 0)
            return ret;

        if ((header & (1 << 20)) != 0)
        {
            s.Lsf = (header & (1 << 19)) != 0 ? 0 : 1;
            mpeg25 = 0;
        }
        else
        {
            s.Lsf = 1;
            mpeg25 = 1;
        }

        s.Layer = 4 - (int)((header >> 17) & 3);
        /* extract frequency */
        sampleRateIndex = (int)((header >> 10) & 3);
        if (sampleRateIndex >= FfMpaFreqTab.Length)
            sampleRateIndex = 0;
        sampleRate = FfMpaFreqTab[sampleRateIndex] >> (s.Lsf + mpeg25);
        sampleRateIndex += 3 * (s.Lsf + mpeg25);
        s.SampleRateIndex = sampleRateIndex;
        s.ErrorProtection = (int)((header >> 16) & 1) ^ 1;
        s.SampleRate = sampleRate;

        bitrateIndex = (int)((header >> 12) & 0xf);
        padding = (int)((header >> 9) & 1);
        s.Mode = (int)((header >> 6) & 3);
        s.ModeExt = (int)((header >> 4) & 3);

        s.NbChannels = s.Mode == MpaMono ? 1 : 2;

        if (bitrateIndex != 0)
        {
            frameSize = FfMpaBitrateTab[s.Lsf, s.Layer - 1, bitrateIndex];
            s.BitRate = frameSize * 1000;
            switch (s.Layer)
            {
                case 1:
                    frameSize = (frameSize * 12000) / sampleRate;
                    frameSize = (frameSize + padding) * 4;
                    break;
                case 2:
                    frameSize = (frameSize * 144000) / sampleRate;
                    frameSize += padding;
                    break;
                default:
                    frameSize = (frameSize * 144000) / (sampleRate << s.Lsf);
                    frameSize += padding;
                    break;
            }
            s.FrameSize = frameSize;
        }
        else
        {
            /* if no frame size computed, signal it */
            return 1;
        }
        return 0;
    }
}
