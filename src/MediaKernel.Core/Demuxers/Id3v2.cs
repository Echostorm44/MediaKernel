// MediaKernel - port of the ID3v2 tag helpers of libavformat/id3v2.c that probing uses.

namespace MediaKernel.Core.Demuxers;

/// <summary>ID3v2 tag detection (ff_id3v2_match, ff_id3v2_tag_len).</summary>
public static class Id3v2
{
    /// <summary>ID3v2_HEADER_SIZE.</summary>
    public const int HeaderSize = 10;

    /// <summary>ff_id3v2_match with ID3v2_DEFAULT_MAGIC ("ID3"). Needs at least ten bytes.</summary>
    public static bool Match(ReadOnlySpan<byte> buf)
    {
        return buf.Length >= HeaderSize
            && buf[0] == 'I'
            && buf[1] == 'D'
            && buf[2] == '3'
            && buf[3] != 0xff
            && buf[4] != 0xff
            && (buf[6] & 0x80) == 0
            && (buf[7] & 0x80) == 0
            && (buf[8] & 0x80) == 0
            && (buf[9] & 0x80) == 0;
    }

    /// <summary>ff_id3v2_tag_len: the whole tag's length, header and footer included.</summary>
    public static int TagLen(ReadOnlySpan<byte> buf)
    {
        int len = ((buf[6] & 0x7f) << 21) +
                  ((buf[7] & 0x7f) << 14) +
                  ((buf[8] & 0x7f) << 7) +
                  (buf[9] & 0x7f) +
                  HeaderSize;
        if ((buf[5] & 0x10) != 0)
            len += HeaderSize;
        return len;
    }
}
