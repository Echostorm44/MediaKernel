// The one place that turns ffmpeg's canonical tag names into this project's metadata object.
//
// Every tag mechanism - ID3v2 frames, MP4 atoms, Vorbis comments, ASF descriptors, RIFF chunks -
// names the same handful of fields differently, and each of ffmpeg's demuxers normalises its own
// names to one shared set: TPE1, (c)ART, ARTIST and WM/AlbumArtist all come out as "artist". That
// normalisation is why one oracle can check eight containers, and it is worth having exactly once
// here for the same reason: a per-format mapping is a per-format place to get "disc" wrong.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace MediaKernel.Core.Metadata;

/// <summary>Maps ffmpeg's canonical tag names onto <see cref="MediaMetadata"/>.</summary>
public static class CanonicalTags
{
    /// <summary>
    /// Copies every tag onto the metadata object. Keys this does not recognise are kept in
    /// <see cref="MediaMetadata.CustomTags"/> rather than dropped - a file's MusicBrainz ids and
    /// its iTunes gapless block are not in the field list and are still the only copy of
    /// themselves.
    /// </summary>
    public static void Apply(IReadOnlyDictionary<string, string> tags, MediaMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(tags);
        ArgumentNullException.ThrowIfNull(metadata);

        foreach ((string key, string value) in tags)
        {
            if (value.Length == 0)
                continue;

            switch (key.ToLowerInvariant())
            {
                case "title": metadata.Title ??= value; break;
                case "artist": metadata.Artist ??= value; break;
                case "album": metadata.Album ??= value; break;
                case "album_artist": metadata.AlbumArtist ??= value; break;
                case "composer": metadata.Composer ??= value; break;
                case "genre": metadata.Genre ??= value; break;
                case "copyright": metadata.Copyright ??= value; break;
                case "encoder": metadata.Encoder ??= value; break;
                case "comment": metadata.Comment ??= value; break;
                case "lyrics": metadata.Lyrics ??= value; break;

                // The four generic names that had no field. See MediaMetadata.Publisher for the
                // corpus figures and for which of libavformat's generic names are deliberately
                // still left in CustomTags.
                case "publisher": metadata.Publisher ??= value; break;
                case "performer": metadata.Performer ??= value; break;
                case "encoded_by": metadata.EncodedBy ??= value; break;
                case "language": metadata.Language ??= value; break;

                // Verbatim, NOT truncated to a year. A v2.3 file in the corpus carries
                // "2006-10-06" and ffmpeg reports all of it; cutting it to "2006" throws away a
                // date the file actually knows, and the field is a string precisely so it can
                // hold whatever the file says.
                case "date": metadata.Year ??= value; break;

                // THE EIGHT CANONICAL EXTRAS ARE NOT CASES HERE, DELIBERATELY. They are handled
                // by ApplyCanonicalExtras below, which walks an ORDERED list of spellings per
                // field, and the order is the whole point - this switch cannot express it.
                //
                // They were cases here first, and a fixture caught it. The sort fields have two
                // canonical names each because ffmpeg's own tables disagree - id3v2.c produces
                // `artist-sort` where mov.c produces `sort_artist`, for the same field - so a
                // case for each meant whichever the dictionary happened to enumerate first won.
                // The tag matrix carries a file holding BOTH, with DIFFERENT values, written that
                // way precisely to catch a reader that conflates them: `artist-sort` is
                // "Beatles, The" and `sort_artist` is "Zappa, Frank". Nondeterministic is worse
                // than wrong, because it passes on the machine that wrote it.
                //
                // Leaving them out of the switch also leaves their keys in CustomTags, which is
                // what the second value needs: the file stated two different things under two
                // names and both survive, each under its own, rather than one being silently
                // elected and the other dropped.

                case "track":
                {
                    (int number, int total) = ParsePair(value);
                    if (metadata.TrackNumber == 0) metadata.TrackNumber = number;
                    if (metadata.TrackTotal == 0) metadata.TrackTotal = total;
                    break;
                }
                case "disc":
                {
                    (int number, int total) = ParsePair(value);
                    if (metadata.DiscNumber == 0) metadata.DiscNumber = number;
                    if (metadata.DiscTotal == 0) metadata.DiscTotal = total;
                    break;
                }

                case "replaygain_track_gain":
                    metadata.ReplayGainTrack ??= ParseGain(value);
                    break;
                case "replaygain_album_gain":
                    metadata.ReplayGainAlbum ??= ParseGain(value);
                    break;

                // The peaks, which were not read at all. Without them peak protection cannot
                // work, so a levelling gain could be applied to a track already at full scale.
                // A peak is a bare linear ratio rather than a dB figure with a unit, so it does
                // not go through ParseGain.
                case "replaygain_track_peak":
                    metadata.ReplayGainTrackPeak ??= ParsePeak(value);
                    break;
                case "replaygain_album_peak":
                    metadata.ReplayGainAlbumPeak ??= ParsePeak(value);
                    break;

                default:
                    metadata.CustomTags.TryAdd(key, value);
                    break;
            }
        }

        ApplyAliases(tags, metadata);
    }

    /// <summary>
    /// A SECOND pass, for keys ffmpeg leaves exactly as the container spells them even though they
    /// name a field it has a generic name for.
    /// </summary>
    /// <remarks>
    /// It is a second pass rather than two more cases in the switch above, and the reason is
    /// precedence. <see cref="Apply"/> is first-wins over a dictionary, so whether <c>date</c> or
    /// <c>Year</c> reached <see cref="MediaMetadata.Year"/> would depend on which the container
    /// happened to store first - an ordering no format guarantees and no test would pin down.
    /// Running the aliases afterwards makes the rule explicit: a generic name always beats an
    /// alias, and an alias fills a field only if nothing generic did.
    ///
    /// The two aliases, both measured rather than guessed:
    ///
    /// <list type="bullet">
    /// <item><b>Year.</b> `Year` is a key in the APEv2 specification's own field list, and
    /// libavformat has no conversion table for APE tags - `ff_ape_parse_tag` stores every key
    /// verbatim - so it arrives spelled as the writer spelled it. Both APE-tagged files in
    /// TestMedia carry `Year` (1995 and 2001) and both read back with no year at all until this
    /// existed. A Vorbis comment writer that uses YEAR instead of DATE lands here too.</item>
    /// <item><b>Lyrics.</b> ID3v2's USLT frame is NOT stored under `lyrics`: id3v2.c builds
    /// `lyrics-[descriptor-]language`, so the bare `lyrics` case above can never fire for an MP3.
    /// The corpus scan found 3,063 files carrying `lyrics-eng` or `lyrics-XXX` whose lyrics were
    /// being dropped into CustomTags with the field left null. The first one wins, and the key
    /// stays in CustomTags as well, because a file may carry several languages and the field can
    /// only hold one - discarding the others would lose what the file knows.</item>
    /// </list>
    /// </remarks>
    private static void ApplyAliases(IReadOnlyDictionary<string, string> tags,
                                     MediaMetadata metadata)
    {
        foreach ((string key, string value) in tags)
        {
            if (value.Length == 0)
                continue;

            if (metadata.Year is null && key.Equals("year", StringComparison.OrdinalIgnoreCase))
                metadata.Year = value;
            else if (metadata.Lyrics is null &&
                     key.StartsWith("lyrics-", StringComparison.OrdinalIgnoreCase))
                metadata.Lyrics = value;
        }

        ApplyCanonicalExtras(tags, metadata);
    }

    /// <summary>
    /// The spellings libavformat passes through untranslated, which for some fields is all of them.
    /// </summary>
    /// <remarks>
    /// <para>
    /// These are not alternative names for a canonical one. They are what arrives when ffmpeg has
    /// no conversion entry for a frame, atom, comment or descriptor and therefore stores it under
    /// the container's own spelling - so for BPM there IS no canonical name, in any container,
    /// and every spelling below is the only one a file can produce.
    /// </para>
    /// <para>
    /// WHY THIS IS A THIRD PASS AND NOT MORE SWITCH CASES. The switch runs over a dictionary in
    /// whatever order it enumerates, so with both spellings in it, which of a canonical
    /// <c>grouping</c> and a raw <c>GRP1</c> reached the field would depend on the order a
    /// container happened to store them - an ordering no format guarantees and no test pins down.
    /// Running the native spellings last makes the rule explicit and the same one the year and
    /// lyrics aliases already follow: a name from one of ffmpeg's tables always wins, and a
    /// native spelling fills a field only if nothing canonical did.
    /// </para>
    /// <para>
    /// WHERE THE NAMES COME FROM, AND HOW WELL EACH IS ESTABLISHED. ID3v2 frame ids and MP4
    /// atoms are from ffmpeg's own tables and the ID3v2 specification. The Vorbis and APE items
    /// and the ASF attributes are conventions rather than specifications, cross-checked against
    /// Mp3tag's published mapping table and the music-metadata project's, which agree.
    /// <c>WM/BeatsPerMinute</c> is better than convention - Windows reads it back out of a file
    /// written with that name and fills its own Beats-per-minute column - while the six ASF sort
    /// and grouping attributes are NOT confirmed: Windows leaves those columns empty for a .wma
    /// carrying them, though it fills Sort title and Sort album from an MP3's TSOT and TSOA, so
    /// the silence is about ASF rather than about the columns. They are read because they are the
    /// only candidates and reading costs nothing; nothing here writes them.
    /// </para>
    /// <para>
    /// The ID3v2.2 three-character ids are included although the user's library contains no
    /// ID3v2.2 file at all - what a corpus lacks is a fact about the corpus and never about the
    /// format.
    /// </para>
    /// </remarks>
    // ONE TABLE, READ BY THE READER AND BY THE WRITER. Each array is the spellings of one field
    // in precedence order, and TagWriter.ToCanonical consults the same arrays to decide which
    // name to write a field back under. A second copy in the writer is how a field ends up read
    // under one spelling and written under another, which is not a theoretical worry: before
    // these were shared, a title-only edit of a FLAC carrying TITLESORT, ALBUMARTISTSORT and BPM
    // produced a file carrying all three AND a title-sort, a TSO2 and a TBPM beside them - six
    // keys for three fields, three of them ID3v2 frame ids in a Vorbis comment.
    /// <summary>
    /// What Vorbis and ASF files call their lyrics when it is not <c>lyrics</c>. ffmpeg has no entry
    /// for either; the first is what Windows writes and the others are what Mp3tag and its
    /// followers write.
    /// </summary>
    internal static readonly string[] LyricsKeys = ["WM/Lyrics", "UNSYNCEDLYRICS", "UNSYNCED LYRICS"];

    internal static bool IsLyricsKey(string key) =>
        key.Equals("lyrics", StringComparison.OrdinalIgnoreCase)
        || key.StartsWith("lyrics-", StringComparison.OrdinalIgnoreCase)
        || LyricsKeys.Contains(key, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Fills the lyrics from one of <see cref="LyricsKeys"/>. Not done for ID3v2, where the same
    /// name on a TXXX frame is something other than the file's lyrics frame.
    /// </summary>
    internal static void ApplyLyricsAliases(MediaMetadata metadata)
    {
        if (metadata.Lyrics is null
            && metadata.CustomTags.Keys.FirstOrDefault(IsLyricsKey) is { } key)
        {
            metadata.Lyrics = metadata.CustomTags[key];
        }
    }

    /// <summary>Whether a key is a spelling of a field that is also kept in CustomTags.</summary>
    internal static bool IsPromotedKey(string key) =>
        new[] { BpmKeys, GroupingKeys, CompilationKeys, SortTitleKeys, SortArtistKeys,
                SortAlbumKeys, SortAlbumArtistKeys, SortComposerKeys }
            .Any(keys => keys.Contains(key, StringComparer.OrdinalIgnoreCase));

    internal static readonly string[] BpmKeys =
        ["TBPM", "TBP", "BPM", "WM/BeatsPerMinute", "tmpo"];

    internal static readonly string[] GroupingKeys =
        ["grouping", "GRP1", "GP1", "TT1", "GROUPING", "WM/ContentGroupDescription"];

    internal static readonly string[] CompilationKeys =
        ["compilation", "COMPILATION", "WM/IsCompilation"];

    internal static readonly string[] SortTitleKeys =
        ["title-sort", "sort_name", "TITLESORT", "WM/TitleSortOrder"];

    internal static readonly string[] SortArtistKeys =
        ["artist-sort", "sort_artist", "ARTISTSORT", "WM/ArtistSortOrder"];

    internal static readonly string[] SortAlbumKeys =
        ["album-sort", "sort_album", "ALBUMSORT", "WM/AlbumSortOrder"];

    internal static readonly string[] SortAlbumArtistKeys =
        ["sort_album_artist", "TSO2", "ALBUMARTISTSORT", "WM/AlbumArtistSortOrder"];

    internal static readonly string[] SortComposerKeys =
        ["sort_composer", "TSOC", "COMPOSERSORT", "WM/ComposerSortOrder"];

    private static void ApplyCanonicalExtras(IReadOnlyDictionary<string, string> tags,
                                             MediaMetadata metadata)
    {
        // BPM has no canonical name anywhere: TBPM has no conversion entry, `tmpo` is an atom
        // ffmpeg writes and cannot read, and the rest are conventions. A value that is not an
        // integer is left unset and stays in CustomTags - "900" is kept because the file says it,
        // but "fast" is not a number and inventing one would be worse than leaving it unread.
        if (metadata.Bpm is null
            && TryFind(tags, out string? bpm, BpmKeys)
            && int.TryParse(bpm.AsSpan().Trim(), NumberStyles.Integer,
                            CultureInfo.InvariantCulture, out int beats))
        {
            metadata.Bpm = beats;
        }

        // GRP1 is what iTunes writes and ffmpeg has no entry for it; TIT1 reaches the canonical
        // `grouping` above, and GP1/TT1 are the ID3v2.2 pair.
        if (metadata.Grouping is null
            && TryFind(tags, out string? grouping, GroupingKeys))
        {
            metadata.Grouping = grouping;
        }

        if (metadata.Compilation is null
            && TryFind(tags, out string? compilation, CompilationKeys))
        {
            metadata.Compilation = ParseFlag(compilation);
        }

        if (metadata.SortTitle is null
            && TryFind(tags, out string? sortTitle, SortTitleKeys))
        {
            metadata.SortTitle = sortTitle;
        }

        if (metadata.SortArtist is null
            && TryFind(tags, out string? sortArtist, SortArtistKeys))
        {
            metadata.SortArtist = sortArtist;
        }

        if (metadata.SortAlbum is null
            && TryFind(tags, out string? sortAlbum, SortAlbumKeys))
        {
            metadata.SortAlbum = sortAlbum;
        }

        // TSO2 AND TSOC ARE IN NEITHER OF ffmpeg'S TABLES, and TSO2 is not rare: 16 of the
        // user's MP3s carry one against 9 carrying the TSOA that ffmpeg does map, and one file
        // carries a canonical `artist-sort` beside a raw `TSO2` in the same tag.
        if (metadata.SortAlbumArtist is null
            && TryFind(tags, out string? sortAlbumArtist, SortAlbumArtistKeys))
        {
            metadata.SortAlbumArtist = sortAlbumArtist;
        }

        if (metadata.SortComposer is null
            && TryFind(tags, out string? sortComposer, SortComposerKeys))
        {
            metadata.SortComposer = sortComposer;
        }
    }

    /// <summary>
    /// The first of the given keys the file carries, in the order given, with a non-empty value.
    /// </summary>
    /// <remarks>
    /// The order is the precedence, so the container's own frame id comes before a convention
    /// borrowed from another format. Every dictionary reaching here is case-insensitive, so a
    /// file that spelled it <c>Albumsort</c> is found by <c>ALBUMSORT</c>.
    /// </remarks>
    private static bool TryFind(IReadOnlyDictionary<string, string> tags,
                                [NotNullWhen(true)] out string? value,
                                params string[] keys)
    {
        foreach (string key in keys)
        {
            if (tags.TryGetValue(key, out string? found) && found.Length > 0)
            {
                value = found;
                return true;
            }
        }

        value = null;
        return false;
    }

    /// <summary>
    /// A flag as the various writers state it, or null when the value is not a flag at all.
    /// </summary>
    /// <remarks>
    /// Null rather than false, because the two are different facts: iTunes' own guidance for the
    /// compilation flag is to write 1 or delete the field, so a file that says nothing is the
    /// normal case and must not read as a stated no. MP4's cpil and ASF's VT_BOOL both arrive as
    /// "1" or "0" through their readers; a Vorbis comment or an APE item is whatever text the
    /// writer chose.
    /// </remarks>
    internal static bool? ParseFlag(string value)
    {
        ReadOnlySpan<char> text = value.AsSpan().Trim();

        if (text.Equals("1", StringComparison.Ordinal)
            || text.Equals("true", StringComparison.OrdinalIgnoreCase)
            || text.Equals("yes", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (text.Equals("0", StringComparison.Ordinal)
            || text.Equals("false", StringComparison.OrdinalIgnoreCase)
            || text.Equals("no", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return null;
    }

    /// <summary>
    /// "5/12" or "5". The total is the half a reader loses by accident, and losing it is invisible
    /// until someone sorts an album.
    /// </summary>
    /// <summary>
    /// A "number/total" pair as the model reads one. INTERNAL BECAUSE THE WRITER ASKS THE SAME
    /// QUESTION: whether a track or disc frame carries anything the model can hold. A second copy
    /// of this parse would be a second answer, and the writer uses the answer to decide whether a
    /// frame is one the caller cleared or one the model never held - which is the difference
    /// between deleting a frame and keeping it.
    /// </summary>
    internal static (int Number, int Total) ParsePair(string value)
    {
        int slash = value.IndexOf('/');

        string first = slash < 0 ? value : value[..slash];
        int number = int.TryParse(first.Trim(), NumberStyles.Integer,
                                  CultureInfo.InvariantCulture, out int parsed) ? parsed : 0;

        if (slash < 0 || slash + 1 >= value.Length)
            return (number, 0);

        int total = int.TryParse(value[(slash + 1)..].Trim(), NumberStyles.Integer,
                                 CultureInfo.InvariantCulture, out int parsedTotal) ? parsedTotal : 0;

        return (number, total);
    }

    /// <summary>
    /// ReplayGain is written as a number with a unit - "-3.50 dB" - and sometimes with a leading
    /// plus. The number is taken and the unit ignored; a value that is not a number at all is left
    /// unset rather than defaulted to zero, because zero gain is a real value that means
    /// "no change" and inventing it would silently disable the correction.
    /// </summary>
    private static double? ParseGain(string value)
    {
        ReadOnlySpan<char> span = value.AsSpan().Trim();

        int end = 0;
        while (end < span.Length &&
               (char.IsAsciiDigit(span[end]) || span[end] is '-' or '+' or '.'))
            end++;

        return double.TryParse(span[..end], NumberStyles.Float, CultureInfo.InvariantCulture,
                               out double gain)
            ? gain
            : null;
    }

    /// <summary>
    /// A ReplayGain peak: a bare linear ratio where 1.0 is full scale.
    /// </summary>
    /// <remarks>
    /// Deliberately not <see cref="ParseGain"/>. A gain is "-3.50 dB" and that method stops at
    /// the unit; a peak is "0.988131" with no unit, and while ParseGain would happen to read it,
    /// the two are different quantities and conflating them invites a dB value being used as a
    /// ratio. A negative peak is meaningless and is rejected; a peak above 1.0 is not, and is
    /// kept — a file whose true peak exceeds full scale is exactly what peak protection is for.
    /// </remarks>
    private static double? ParsePeak(string value)
    {
        return double.TryParse(value.AsSpan().Trim(), NumberStyles.Float, CultureInfo.InvariantCulture,
                               out double peak) && peak >= 0
            ? peak
            : null;
    }
}
