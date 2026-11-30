// Translated from libavformat/mp3enc.c: id3v1_create_tag and id3v1_set_string.
//
// WHY THIS EXISTS, given that nothing reads an ID3v1 tag while an ID3v2 tag is present. 15,311 of
// the 15,345 MP3s in the user's library carry one. A writer that updates the ID3v2 tag and leaves
// the trailing 128 bytes alone produces a file that DISAGREES WITH ITSELF - the new title at the
// front, the old one at the back - and which title a listener sees then depends on which player
// they use. ffmpeg's own remux sidesteps the question by dropping the tag (`-write_id3v1` defaults
// to 0), but silently removing a tag 15,311 files have is not a decision a tag editor should make
// on the user's behalf either.
//
// So the policy is to keep the file's shape and make the two tags agree: a file that has an ID3v1
// tag gets an updated one, a file without stays without. ID3v1 IS LOSSY and that is unavoidable -
// 30 bytes a field, four digits of year, a genre that must exist in a fixed table of 192 - so what
// it carries is a truncated version of the truth, which is what it has always been.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace MediaKernel.Core.Metadata;

/// <summary>Builds the 128-byte ID3v1 block, as libavformat/mp3enc.c does.</summary>
public static class Id3v1Writer
{
    /// <summary>ID3v1_TAG_SIZE.</summary>
    public const int TagSize = 128;

    /// <summary>
    /// id3v1_create_tag: the fixed layout, from native frame ids.
    /// </summary>
    /// <param name="native">
    /// Frame ids, not canonical names. That is the C's own interface and it is not a tidying
    /// opportunity: `id3v1_set_string` looks up "TIT2", "TPE1", "TALB", "TYER"/"TDRC"/"TDAT",
    /// "TRCK" and "TCON", because by the time the MP3 muxer calls it the ID3v2 writer has already
    /// converted the dictionary. Stage 1 measured the consequence - asking ffmpeg for
    /// `-write_id3v1 1` with no ID3v2 tag produces a block holding the COMMENT AND NOTHING ELSE,
    /// because "comment" is the one key it looks up by its canonical name.
    /// </param>
    /// <returns>
    /// The 128 bytes, or null when nothing at all would be written - matching the C's `count`,
    /// which the MP3 muxer checks before emitting the block.
    /// </returns>
    public static byte[]? BuildTag(IReadOnlyDictionary<string, string> native)
    {
        ArgumentNullException.ThrowIfNull(native);

        byte[] tag = new byte[TagSize];     // memset(buf, 0, ID3v1_TAG_SIZE) - "fail safe"
        tag[0] = (byte)'T';
        tag[1] = (byte)'A';
        tag[2] = (byte)'G';

        int count = 0;

        // av_strlcpy with a size of 30+1, which the C comments as "we knowingly overspecify each
        // tag length by one byte to compensate for the mandatory null byte added by av_strlcpy".
        // The effect is 30 usable bytes per field plus a terminator in the next field's first byte
        // when the value fills all 30.
        //
        // WRITING 30 RATHER THAN 31 IS EQUIVALENT, NOT A SIMPLIFICATION, and the sweep is what
        // established it: the perturbation that widens these to 31 stays green and will. The
        // fields are written in increasing offset order from a buffer that starts zeroed, so the
        // byte after each field is either about to be overwritten by the next field or is already
        // the zero the C would write there. There is no arrangement of values that can tell the
        // two apart. The dependency is on the ORDER of these calls, so they are kept in the C's
        // order rather than sorted or grouped - which is what a translation should do anyway.
        count += SetString(native, "TIT2", tag, 3, 30);
        count += SetString(native, "TPE1", tag, 33, 30);
        count += SetString(native, "TALB", tag, 63, 30);

        // The year, from whichever of the three date frames exists, in the C's order of
        // preference. Four bytes, so "2006-10-06" becomes "2006" by truncation rather than by
        // parsing - and TDAT, which holds DDMM, would also be truncated to its first four
        // characters if it were the only one present. That is the C's behaviour and not an
        // improvement opportunity: a file with a TDAT and no TYER is already odd.
        foreach (string key in new[] { "TYER", "TDRC", "TDAT" })
        {
            if (native.TryGetValue(key, out string? date) && date.Length > 0)
            {
                CopyAscii(date, tag, 93, 4);
                count++;
                break;
            }
        }

        // "comment" by its CANONICAL name, alone among the lookups. Not a mistake in the C and not
        // one here: it is what makes a comment the only field `-write_id3v1 1` can write without an
        // ID3v2 tag alongside.
        count += SetString(native, "comment", tag, 97, 30);

        if (native.TryGetValue("TRCK", out string? track) && track.Length > 0)
        {
            // atoi, so "5/12" is 5 - the total has nowhere to go in an ID3v1 tag. Byte 125 is left
            // zero, which is the flag that makes byte 126 a track number at all rather than the
            // 29th and 30th characters of a 30-byte comment.
            tag[125] = 0;
            tag[126] = (byte)Atoi(track);
            count++;
        }

        tag[127] = 0xFF;        // "default to unknown genre"

        if (native.TryGetValue("TCON", out string? genre) && genre.Length > 0)
        {
            // By NAME, case-insensitively, against the 192-entry table - so a genre ID3v1 has no
            // number for simply does not survive. "Jazz Fusion" is not in the table and comes out
            // as 0xFF; "Jazz" is number 8. Nothing is invented for a genre that is not there,
            // which is the right answer: a wrong number files the track under a different genre.
            for (int i = 0; i <= Id3v1.GenreMax; i++)
            {
                if (string.Equals(genre, Id3v1.GenreStr[i], StringComparison.OrdinalIgnoreCase))
                {
                    tag[127] = (byte)i;
                    count++;
                    break;
                }
            }
        }

        return count > 0 ? tag : null;
    }

    /// <summary>id3v1_set_string: one field, truncated to fit.</summary>
    private static int SetString(IReadOnlyDictionary<string, string> native, string key,
                                 byte[] tag, int offset, int size)
    {
        if (!native.TryGetValue(key, out string? value) || value.Length == 0)
            return 0;

        CopyAscii(value, tag, offset, size);
        return 1;
    }

    /// <summary>
    /// The bytes of a field, truncated, with the rest left as the zeros the block started as.
    /// </summary>
    /// <remarks>
    /// RAW UTF-8, WHICH IS WHAT FFMPEG WRITES. `id3v1_set_string` is `av_strlcpy` from a dictionary
    /// value that is already UTF-8, and there is no conversion anywhere in the path - so ffmpeg
    /// puts UTF-8 bytes into a field the specification describes as single-byte. Measured rather
    /// than assumed: asking ffmpeg to write "N\u00EBedle" produces 4e c3 ab 65 64 6c 65, the UTF-8
    /// sequence, and not the Latin-1 4e eb 65 64 6c 65.
    ///
    /// THIS FILE CHOSE LATIN-1 FIRST AND THAT WAS WRONG, on both of the grounds that matter. It
    /// disagreed with ffmpeg byte for byte, so the gate's oracle would have rejected it the moment
    /// a non-ASCII case existed. And it was lossy for no gain: a character outside Latin-1 became
    /// '?', where UTF-8 keeps it - and our own reader tries UTF-8 BEFORE falling back to
    /// Windows-1252, so a tag written this way reads back exactly. Out of spec, but out of spec in
    /// the same direction as ffmpeg and as the 13 files in the library that already do it.
    ///
    /// TRUNCATION IS BY BYTE and can therefore land mid-character, which is the price of a
    /// multi-byte encoding in a fixed-width field. ffmpeg's `av_strlcpy` does the same, so a title
    /// cut at 30 bytes can end in half a character - and a reader that decodes strictly sees the
    /// replacement character rather than a wrong one. Matching ffmpeg matters more here than
    /// producing a tidier truncation it would not produce.
    /// </remarks>
    private static void CopyAscii(string value, byte[] tag, int offset, int size)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        int length = Math.Min(bytes.Length, size);
        Array.Copy(bytes, 0, tag, offset, length);
    }

    /// <summary>atoi: leading digits, and anything else ends the number.</summary>
    private static int Atoi(string value)
    {
        int i = 0;
        while (i < value.Length && char.IsWhiteSpace(value[i]))
            i++;

        bool negative = i < value.Length && value[i] == '-';
        if (i < value.Length && value[i] is '-' or '+')
            i++;

        long result = 0;
        while (i < value.Length && char.IsAsciiDigit(value[i]))
        {
            result = result * 10 + (value[i] - '0');
            if (result > int.MaxValue)
                return negative ? int.MinValue : int.MaxValue;
            i++;
        }

        return (int)(negative ? -result : result);
    }
}
