// The one place that turns ffmpeg's canonical tag names into this project's metadata object.
//
// Every tag mechanism - ID3v2 frames, MP4 atoms, Vorbis comments, ASF descriptors, RIFF chunks -
// names the same handful of fields differently, and each of ffmpeg's demuxers normalises its own
// names to one shared set: TPE1, (c)ART, ARTIST and WM/AlbumArtist all come out as "artist". That
// normalisation is why one oracle can check eight containers, and it is worth having exactly once
// here for the same reason: a per-format mapping is a per-format place to get "disc" wrong.

using System;
using System.Collections.Generic;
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
    }

    /// <summary>
    /// "5/12" or "5". The total is the half a reader loses by accident, and losing it is invisible
    /// until someone sorts an album.
    /// </summary>
    private static (int Number, int Total) ParsePair(string value)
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
