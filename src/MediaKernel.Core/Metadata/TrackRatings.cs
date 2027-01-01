// The rating conventions that ride on a tag mechanism libavformat already reads.
//
// WHY THIS IS A SEPARATE FILE FROM CanonicalTags
//
// CanonicalTags maps ffmpeg's canonical tag NAMES onto fields, and every name it knows means the
// same thing in every container: "artist" is an artist whether a TPE1 frame, an (c)ART atom or an
// ARTIST comment carried it. That is what makes one mapping safe for eight formats.
//
// A rating is the opposite case. The key is spelled RATING in a Vorbis comment, in an APE item and
// in an MP4 freeform atom, and the three do not agree on what the number means - nor does
// WM/SharedUserRating, nor FMPS_RATING, which is a decimal fraction rather than a count. Folding
// them into CanonicalTags would mean either one `case "rating"` that silently averages four
// different scales into one field, or a mechanism argument threaded through seventeen call sites
// so that each can declare which scale it meant. The first is wrong and the second puts the
// container's knowledge in the wrong file.
//
// So the mechanism is named at the call site - ReadVorbis for a Vorbis comment, ReadApe for an APE
// tag - and this file is the one place where every convention is written down together, which is
// also the only way to see at a glance which containers are covered and which are not.
//
// WHAT THE ORACLE CAN AND CANNOT DO FOR THESE
//
// All of these ride generic passthrough: ffmpeg stores a Vorbis comment, an APE item and an ASF
// extended-content descriptor under whatever name the file spells, so `ffprobe -show_format`
// prints RATING, FMPS_RATING and WM/SharedUserRating for a file that has them. That makes ffprobe
// a real oracle for this file, which it is NOT for POPM, PCNT, `rate` or `Xtra` - ffmpeg has no
// code for any of those four, and they are gated by hand-built input instead. The difference is
// worth keeping straight when reading the gates: a green row here means ffmpeg and this code read
// the same bytes the same way, and a green row there means something weaker and more carefully
// constructed.

using System;
using System.Collections.Generic;
using System.Globalization;

namespace MediaKernel.Core.Metadata;

/// <summary>
/// Recognises the rating and play-count conventions carried in ordinary text-keyed tags.
/// </summary>
public static class TrackRatings
{
    // THE TWO CONTAINERS DELIBERATELY NOT COVERED HERE, written down because a gap nobody wrote
    // down is a gap nobody finds. Eight tag mechanisms once sat unread under green gates in this
    // project for exactly this reason.
    //
    // MATROSKA. A Matroska file states tags in its own Tags element, and the demuxer surfaces
    // them under the names the file spells, so a RATING simple tag would arrive looking exactly
    // like the Vorbis one handled below. It is NOT read as a VorbisRating, because Matroska's own
    // tag specification defines RATING on a scale of 0 to 5 while the Vorbis convention is
    // usually 0 to 100 - the same key, the same spelling, a scale that differs by a factor of
    // twenty, and nothing in the bytes to tell them apart. Reading it as the wrong one would turn
    // five stars into a quarter of one. It needs its own mechanism and a file that actually
    // carries one to check against; neither corpus has such a file, so it is a named gap rather
    // than a guess.
    //
    // RIFF/WAVE AND AIFF. No rating convention exists for either, in any tool surveyed. There is
    // nothing to read, which is different from not having looked.


    /// <summary>
    /// Vorbis comments: FLAC, Ogg, Opus and a Matroska CodecPrivate.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Two conventions, and they are different in both scale and type, which is why they are
    /// different mechanisms rather than one with a flag:
    /// </para>
    /// <list type="bullet">
    /// <item><b>RATING</b> is an integer written as text, and what it counts is a convention
    /// rather than a specification - 0 to 100 from most Windows tooling, 0 to 5 from some
    /// players. Handed on exactly as the file spells it.</item>
    /// <item><b>FMPS_RATING</b> is from the Free Media Player Specifications set and is a decimal
    /// fraction from 0 to 1, so "0.8" rather than "80" or "4". A reader that treats the two as
    /// one field turns four stars into no stars.</item>
    /// </list>
    /// <para>
    /// FMPS_PLAYCOUNT is read as a play count, which is the same quantity ID3v2's PCNT frame
    /// carries and so lands in the same field.
    /// </para>
    /// </remarks>
    public static void ReadVorbis(IReadOnlyDictionary<string, string> tags,
                                  MediaMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(tags);
        ArgumentNullException.ThrowIfNull(metadata);

        AddTextRating(tags, metadata, "RATING", RatingMechanism.VorbisRating);
        AddTextRating(tags, metadata, "FMPS_RATING", RatingMechanism.VorbisFmpsRating);
        AddPlayCount(tags, metadata, "FMPS_PLAYCOUNT");
    }

    /// <summary>An APE tag's RATING item.</summary>
    /// <remarks>
    /// libavformat has no conversion table for APE at all - ff_ape_parse_tag stores every key
    /// verbatim - so the key arrives spelled as the writer spelled it, and the comparison is
    /// case-insensitive for the same reason the APE dictionary is.
    /// </remarks>
    public static void ReadApe(IReadOnlyDictionary<string, string> tags, MediaMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(tags);
        ArgumentNullException.ThrowIfNull(metadata);

        AddTextRating(tags, metadata, "RATING", RatingMechanism.ApeRating);
    }

    /// <summary>
    /// ASF's WM/SharedUserRating descriptor, which is the same field Windows writes into an MP4's
    /// Xtra atom and reaches this code by a completely different route.
    /// </summary>
    /// <remarks>
    /// An extended-content descriptor states its own type, and this one is a DWORD; the ASF
    /// reader renders every numeric descriptor as a decimal string on the way in, so no byte
    /// order is decided here. That is the one real difference from the MP4 spelling of the same
    /// field, where the value is a little-endian payload inside a big-endian atom and the byte
    /// order has to be chosen - see MovMetadata.MovReadXtra.
    ///
    /// The values Windows writes are 0, 1, 25, 50, 75 and 99 for unrated through five stars.
    /// They are not normalised here: 99 is what the file says and a caller showing stars is
    /// where the decision about what 99 means belongs.
    /// </remarks>
    public static void ReadAsf(IReadOnlyDictionary<string, string> tags, MediaMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(tags);
        ArgumentNullException.ThrowIfNull(metadata);

        AddTextRating(tags, metadata, "WM/SharedUserRating",
                      RatingMechanism.WindowsSharedUserRating);
    }

    /// <summary>
    /// The MP4 freeform rating atoms, which arrive as ordinary tags because ffmpeg reads them.
    /// </summary>
    /// <remarks>
    /// <para>
    /// There are four competing conventions for a rating in an MP4 and these are two of them:
    /// <c>----:com.apple.iTunes:RATING</c>, written by EZ CD Audio Converter, foobar2000 and VLC,
    /// and a freeform <c>Rating</c>, written by dbPoweramp. The other two are the native `rate`
    /// atom and Windows' Xtra atom, both of which ffmpeg cannot see and both of which are read in
    /// MovMetadata instead.
    /// </para>
    /// <para>
    /// mov_read_custom keys a freeform atom by its NAME and discards the `mean` - so
    /// <c>com.apple.iTunes:RATING</c> and a bare <c>RATING</c> are indistinguishable by the time
    /// they get here, and that is ffmpeg's behaviour rather than a shortcut taken in this file.
    /// The key as spelled is kept in <see cref="TrackRating.Owner"/>, which is the only thing
    /// left that distinguishes dbPoweramp's spelling from iTunes'.
    /// </para>
    /// <para>
    /// Not one of the 55 MP4 files in this corpus carries either of these. That says nothing
    /// about how common they are - a corpus proves existence and never limits - so both are read
    /// and both are gated against files built for the purpose.
    /// </para>
    /// </remarks>
    public static void ReadMp4Freeform(IReadOnlyDictionary<string, string> tags,
                                       MediaMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(tags);
        ArgumentNullException.ThrowIfNull(metadata);

        // One key, case-insensitively, so "RATING" and "Rating" cannot both be added from a
        // dictionary that already treats them as the same key.
        AddTextRating(tags, metadata, "RATING", RatingMechanism.Mp4FreeformRating);
    }

    /// <summary>
    /// Adds a rating if the key is present and its value is not empty, recording the key as the
    /// owner so a caller can tell which spelling the file used.
    /// </summary>
    private static void AddTextRating(IReadOnlyDictionary<string, string> tags,
                                      MediaMetadata metadata,
                                      string key,
                                      RatingMechanism mechanism)
    {
        // Enumerated rather than looked up, and the reason is the owner. Every one of these
        // dictionaries is case-insensitive, so TryGetValue("RATING") happily matches a file that
        // spelled it "Rating" - and then hands back the key that was ASKED for, not the one the
        // file holds. Owner exists to record which spelling the file used, which is the only
        // thing distinguishing dbPoweramp's freeform `Rating` from iTunes' `RATING` once
        // mov_read_custom has thrown the `mean` away. Looking it up would make Owner a copy of
        // the constant above and the distinction would be silently gone.
        foreach ((string storedKey, string value) in tags)
        {
            if (!storedKey.Equals(key, StringComparison.OrdinalIgnoreCase))
                continue;

            if (string.IsNullOrWhiteSpace(value))
                return;

            // The same mechanism twice would mean one rating, stated once, read twice - a bug
            // here rather than something a file can do.
            if (metadata.Ratings.Exists(r => r.Mechanism == mechanism))
                return;

            metadata.Ratings.Add(new TrackRating(mechanism, value.Trim(), Owner: storedKey));
            return;
        }
    }

    /// <summary>
    /// A play count written as text. Anything that is not a non-negative integer is left unset
    /// rather than defaulted to zero, because zero plays is a real answer and inventing it would
    /// overwrite a count the file may state elsewhere.
    /// </summary>
    private static void AddPlayCount(IReadOnlyDictionary<string, string> tags,
                                     MediaMetadata metadata,
                                     string key)
    {
        if (metadata.PlayCount is not null)
            return;

        if (!tags.TryGetValue(key, out string? value))
            return;

        if (long.TryParse(value.AsSpan().Trim(), NumberStyles.Integer,
                          CultureInfo.InvariantCulture, out long count) && count >= 0)
        {
            metadata.PlayCount = count;
        }
    }
}
