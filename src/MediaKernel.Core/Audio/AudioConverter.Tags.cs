// What goes along with the sound: tags, pictures, ratings, lyrics, chapters and loudness figures,
// each in the form the new format has for it, and a list of what did not make it.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using MediaKernel.Core.Demuxers;
using MediaKernel.Core.Metadata;

namespace MediaKernel.Core.Audio;

public static partial class AudioConverter
{
    /// <summary>A rating as 0 to 5 stars, or null when it says nothing.</summary>
    internal static double? StarsOf(TrackRating rating)
    {
        if (rating.Mechanism == RatingMechanism.Id3v2Popm)
        {
            // The bytes Windows writes stand for a range; the ones between are half stars.
            return rating.PopmByte switch
            {
                null or 0 => null,
                13 => 0.5, 54 => 1.5, 118 => 2.5, 186 => 3.5, 242 => 4.5,
                < 32 => 1, < 96 => 2, < 160 => 3, < 224 => 4, _ => 5,
            };
        }

        if (!double.TryParse(rating.RawValue, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
            || !double.IsFinite(value) || value <= 0)
        {
            return null;
        }

        double stars = rating.Mechanism switch
        {
            RatingMechanism.VorbisFmpsRating => value * 5,
            RatingMechanism.WindowsSharedUserRating => value < 13 ? 1 : value < 38 ? 2 : value < 63 ? 3 : value < 87 ? 4 : 5,
            RatingMechanism.Mp4Rate => value / 20,
            _ => value <= 5 ? value : value / 20,       // Both scales are in use, and neither says which it is.
        };
        return Math.Min(stars, 5);
    }

    /// <summary>What a file has beside its sound, on its way into another.</summary>
    /// <remarks>
    /// The list of what was lost comes from reading the finished file rather than from a table of
    /// what each format can hold: such a table is right until somebody changes a writer.
    /// </remarks>
    private sealed class Belongings
    {
        private readonly List<AudioConversionLoss> lost = [];
        private MediaMetadata? tags;
        private List<Chapter> chapters = [];
        private LoudnessFigures loudness = new();
        private bool isId3;

        /// <summary>For an MP3: the tag with what the tag writer has no field for, and leaves as it is.</summary>
        public byte[] BeforeTheSound { get; private set; } = [];

        /// <summary>For an .m4a: the chapters.</summary>
        public byte[]? UserData { get; private set; }

        public static Belongings Of(string source, AudioConversionOptions options, AudioConversionPlan plan, TimeSpan duration)
        {
            var all = new Belongings();
            MediaMetadata found;
            try
            {
                found = new MetadataReader().ReadFromFile(source);
            }
            catch (Exception e) when (e is not (OutOfMemoryException or UnauthorizedAccessException))
            {
                all.lost.Add(new("all tags", $"They could not be read: {e.Message}"));
                return all;
            }

            all.isId3 = options.Format is Ripping.AudioFormat.Mp3 or Ripping.AudioFormat.Wav;
            MediaMetadata tags = AudioConversionPipeline.TagsThatTravel(found);
            all.tags = tags;

            // Emptied and filled again rather than thinned out: a dictionary puts new entries where
            // old ones were removed, and a chapter's name has to come after its time.
            List<KeyValuePair<string, string>> kept = tags.CustomTags.Where(t => !IsAboutTheOldFile(t.Key, found)).ToList();
            tags.CustomTags.Clear();
            foreach ((string key, string value) in kept)
                tags.CustomTags[key] = value;

            all.TakeLoudness(source, found, plan);
            all.TakeRatings(found, options.Format);
            all.TakeLyrics(found, options);
            all.TakeChapters(source, options, duration);
            return all;
        }

        /// <summary>
        /// Whether a tag states something about the encoding that is being replaced, or is here in a
        /// form of its own.
        /// </summary>
        private static bool IsAboutTheOldFile(string key, MediaMetadata of)
        {
            string name = key.ToLowerInvariant();
            return name.StartsWith("replaygain_", StringComparison.Ordinal) || name.StartsWith("r128_", StringComparison.Ordinal)
                || name.StartsWith("mp3gain_", StringComparison.Ordinal)
                || name is "itunsmpb" or "itunnorm" or "encoder" or "encoder_options" or "encoder settings" or "encodersettings"
                    or "encoding settings" or "tsse" or "tlen" or "waveformatextensible_channel_mask"
                    or "major_brand" or "minor_version" or "compatible_brands" or "creation_time"
                    or "rating" or "fmps_rating" or "fmps_playcount" or "wm/shareduserrating" or "rate"
                || (name.StartsWith("lyrics-", StringComparison.Ordinal) && of.UnsynchronisedLyrics.Count > 0);
        }

        // =========================================================================================
        // Loudness
        // =========================================================================================

        private void TakeLoudness(string source, MediaMetadata found, AudioConversionPlan plan)
        {
            tags!.ReplayGainTrack = tags.ReplayGainAlbum = tags.ReplayGainTrackPeak = tags.ReplayGainAlbumPeak = null;
            try
            {
                loudness = LoudnessTags.Read(source);
            }
            catch (Exception e) when (e is NotSupportedException or InvalidDataException or ArgumentException)
            {
                loudness = new LoudnessFigures
                {
                    TrackGainDb = found.ReplayGainTrack, TrackPeak = found.ReplayGainTrackPeak,
                    AlbumGainDb = found.ReplayGainAlbum, AlbumPeak = found.ReplayGainAlbumPeak,
                };
            }

            if (plan.ChannelsAreReduced && loudness is not { TrackGainDb: null, AlbumGainDb: null, TrackPeak: null, AlbumPeak: null })
            {
                loudness = new LoudnessFigures();
                lost.Add(new("loudness figures", "Mixing channels together changes how loud it is."));
            }
        }

        private static LoudnessField Field(double? value, double limit) =>
            value is { } v && double.IsFinite(v) && Math.Abs(v) <= limit ? LoudnessField.Set(v) : LoudnessField.Keep;

        // =========================================================================================
        // Ratings and plays
        // =========================================================================================

        private void TakeRatings(MediaMetadata found, Ripping.AudioFormat format)
        {
            tags!.Ratings.Clear();
            long? plays = found.PlayCount ?? found.Ratings.Max(r => r.PlayCount);
            tags.PlayCount = plays;

            if (found.Ratings.Count > 0)
            {
                // The same mechanism keeps its own words: a scale is only a convention, and nobody
                // knows it better than whoever wrote the figure.
                List<TrackRating> same = found.Ratings.FindAll(r => r.Mechanism switch
                {
                    RatingMechanism.Id3v2Popm => format == Ripping.AudioFormat.Mp3,
                    RatingMechanism.VorbisRating or RatingMechanism.VorbisFmpsRating =>
                        format is Ripping.AudioFormat.Flac or Ripping.AudioFormat.Opus,
                    _ => false,
                });
                double? stars = found.Ratings.Select(StarsOf).FirstOrDefault(s => s is not null);

                if (same.Count > 0)
                    tags.Ratings.AddRange(same);
                else if (stars is { } s && format == Ripping.AudioFormat.Mp3)
                    tags.Ratings.Add(new(RatingMechanism.Id3v2Popm, PopmOf(s).ToString(CultureInfo.InvariantCulture),
                                         PopmOf(s), "Windows Media Player 9 Series", plays));
                else if (stars is { } t && format is Ripping.AudioFormat.Flac or Ripping.AudioFormat.Opus)
                    tags.Ratings.Add(new(RatingMechanism.VorbisRating, OutOfHundred(t)));
                else if (stars is { } u && format is Ripping.AudioFormat.Aac or Ripping.AudioFormat.Alac)
                    tags.CustomTags["RATING"] = OutOfHundred(stars.Value);
                else if (stars is not null)
                    lost.Add(new("rating", $"There is no way to state one in a {format} file."));

                if (same.Count == 0 && found.Ratings.Select(StarsOf).Where(x => x is not null).Distinct().Count() > 1)
                    lost.Add(new("further ratings", "The file had several that disagree, and there is room for one."));
            }

            if (plays is > 0 and var count)
            {
                if (format is Ripping.AudioFormat.Flac or Ripping.AudioFormat.Opus)
                    tags.CustomTags["FMPS_PLAYCOUNT"] = count.ToString(CultureInfo.InvariantCulture);
                else if (format != Ripping.AudioFormat.Mp3)
                    lost.Add(new("play count", $"There is no way to state one in {(format == Ripping.AudioFormat.Wav ? "a WAV" : "an .m4a")} file."));
            }
        }

        private static string OutOfHundred(double stars) => Math.Round(stars * 20).ToString(CultureInfo.InvariantCulture);

        private static int PopmOf(double stars) => (int)Math.Round(stars * 2) switch
        {
            <= 1 => 13, 2 => 1, 3 => 54, 4 => 64, 5 => 118, 6 => 128, 7 => 186, 8 => 196, 9 => 242, _ => 255,
        };

        // =========================================================================================
        // Lyrics
        // =========================================================================================

        private void TakeLyrics(MediaMetadata found, AudioConversionOptions options)
        {
            TimeSpan start = options.Start ?? TimeSpan.Zero;

            // With a different beginning the times are wrong, and they are the point of these.
            bool isTimed = found.SynchronisedLyrics.Count > 0;
            if (isTimed && (!isId3 || start > TimeSpan.Zero))
            {
                tags!.SynchronisedLyrics.Clear();
                string text = LrcOf(found.SynchronisedLyrics[0], start, options.End);
                if (text.Length > 0 && string.IsNullOrEmpty(found.Lyrics))
                    tags.Lyrics = text;         // The form in which players expect them in a plain field.
                else
                    lost.Add(new("lyrics with times", "There is one place for lyrics, and the plain ones are in it."));
                if (found.SynchronisedLyrics.Count > 1)
                    lost.Add(new("further lyrics with times", "There is one place for lyrics."));
            }

            if (!isId3 && found.UnsynchronisedLyrics.Count > 1)
                lost.Add(new("further lyrics", "There is one place for lyrics, and the first are in it."));
        }

        private static string LrcOf(SynchronisedLyrics lyrics, TimeSpan start, TimeSpan? end)
        {
            var text = new StringBuilder();
            foreach (SynchronisedTextEntry entry in lyrics.Entries)
            {
                if (lyrics.MillisecondsOf(entry) is not { } at || at < start.TotalMilliseconds || at >= end?.TotalMilliseconds)
                    continue;
                TimeSpan time = TimeSpan.FromMilliseconds(at) - start;
                text.Append(CultureInfo.InvariantCulture, $"[{(int)time.TotalMinutes:D2}:{time.Seconds:D2}.{time.Milliseconds / 10:D2}]")
                    .Append(entry.Text.Trim('\r', '\n')).Append('\n');
            }
            return text.ToString().TrimEnd('\n');
        }

        // =========================================================================================
        // Chapters
        // =========================================================================================

        private void TakeChapters(string source, AudioConversionOptions options, TimeSpan duration)
        {
            try
            {
                chapters = ChapterReader.ReadFromFile(source);
            }
            catch (NotSupportedException)
            {
                return;             // A kind of file that has none, as far as this library knows.
            }
            catch (Exception e) when (e is not (OutOfMemoryException or UnauthorizedAccessException))
            {
                lost.Add(new("chapters", $"They could not be read: {e.Message}"));
                return;
            }

            TimeSpan start = options.Start ?? TimeSpan.Zero;
            TimeSpan length = (options.End is { } end && (duration <= TimeSpan.Zero || end < duration) ? end : duration) - start;
            var moved = new List<Chapter>();
            foreach (Chapter chapter in chapters)
            {
                TimeSpan from = chapter.StartTime - start;
                TimeSpan to = (chapter.EndTime > chapter.StartTime ? chapter.EndTime : duration) - start;
                if (length > TimeSpan.Zero && to > length)
                    to = length;
                if (from < TimeSpan.Zero)
                    from = TimeSpan.Zero;
                if (to > from)
                    moved.Add(new Chapter { StartTime = from, EndTime = to, Title = chapter.Title });
            }
            chapters = moved;

            switch (options.Format)
            {
                case Ripping.AudioFormat.Aac or Ripping.AudioFormat.Alac when chapters.Count > 0:
                    UserData = LosslessTrimmer.ChapterAtom(chapters);
                    if (UserData.Length == 0)
                        UserData = null;
                    break;

                case Ripping.AudioFormat.Flac or Ripping.AudioFormat.Opus:
                    for (int i = 0; i < Math.Min(chapters.Count, 1000); i++)
                    {
                        TimeSpan at = chapters[i].StartTime;
                        string key = string.Create(CultureInfo.InvariantCulture, $"CHAPTER{i:D3}");
                        tags!.CustomTags[key] = string.Create(CultureInfo.InvariantCulture,
                            $"{(int)at.TotalHours:D2}:{at.Minutes:D2}:{at.Seconds:D2}.{at.Milliseconds:D3}");
                        if (chapters[i].Title.Length > 0)
                            tags.CustomTags[key + "NAME"] = chapters[i].Title;
                    }
                    break;

                case Ripping.AudioFormat.Mp3:
                {
                    var frames = new MemoryStream();
                    if (tags!.PlayCount is > 0 and var plays)
                        Id3v2Writer.Frame(frames, "PCNT"u8, Id3v2Writer.BigEndianSize((int)Math.Min(plays, int.MaxValue)));
                    frames.Write(Id3v2Writer.ChapterFrames(chapters));
                    if (frames.Length > 0)
                        BeforeTheSound = [.. "ID3"u8, 3, 0, 0, .. Id3v2Writer.SyncSafeSize((int)frames.Length), .. frames.ToArray()];
                    break;
                }
            }
        }

        // =========================================================================================
        // Into the new file, and what is there afterwards
        // =========================================================================================

        /// <summary>Tags the finished file.</summary>
        /// <returns>What the source had and the file now does not.</returns>
        public List<AudioConversionLoss> PutInto(string file)
        {
            if (tags is null)
                return lost;

            try
            {
                if (AudioConversionPipeline.HasAnything(tags))
                    TagWriter.WriteToFile(file, tags);
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or InvalidDataException or InvalidOperationException)
            {
                lost.Add(new("all tags", $"The file does not take them: {e.Message}"));
                return lost;
            }

            var change = new LoudnessChange
            {
                TrackGainDb = Field(loudness.TrackGainDb, LoudnessTags.MaximumGainDb),
                AlbumGainDb = Field(loudness.AlbumGainDb, LoudnessTags.MaximumGainDb),
                TrackPeak = Field(loudness.TrackPeak, LoudnessTags.MaximumPeak),
                AlbumPeak = Field(loudness.AlbumPeak, LoudnessTags.MaximumPeak),
            };
            try
            {
                if (change != new LoudnessChange())
                    LoudnessTags.Write(file, change);
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or InvalidDataException)
            {
                lost.Add(new("loudness figures", e.Message));
            }

            Compare(new MetadataReader().ReadFromFile(file), file);
            return lost;
        }

        private void Compare(MediaMetadata now, string file)
        {
            const string NoRoom = "The new format has no place for it.";
            MediaMetadata then = tags!;

            void Text(string what, string? before, string? after)
            {
                if (!string.IsNullOrWhiteSpace(before) && before.ReplaceLineEndings("\n").Trim() != after?.ReplaceLineEndings("\n").Trim())
                    lost.Add(new(what, string.IsNullOrEmpty(after) ? NoRoom : $"It is now '{(after.Length > 60 ? after[..60] + "..." : after)}'."));
            }
            void Number(string what, int before, int after) => Text(what, before > 0 ? before.ToString(CultureInfo.InvariantCulture) : null,
                                                                   after > 0 ? after.ToString(CultureInfo.InvariantCulture) : null);

            Text("title", then.Title, now.Title);
            Text("artist", then.Artist, now.Artist);
            Text("album", then.Album, now.Album);
            Text("album artist", then.AlbumArtist, now.AlbumArtist);
            Text("genre", then.Genre, now.Genre);
            Text("date", then.Year, now.Year);
            Text("composer", then.Composer, now.Composer);
            Text("comment", then.Comment, now.Comment);
            Text("copyright", then.Copyright, now.Copyright);
            Text("publisher", then.Publisher, now.Publisher);
            Text("performer", then.Performer, now.Performer);
            Text("encoded by", then.EncodedBy, now.EncodedBy);
            Text("language", then.Language, now.Language);
            Text("grouping", then.Grouping, now.Grouping);
            Text("title to sort by", then.SortTitle, now.SortTitle);
            Text("artist to sort by", then.SortArtist, now.SortArtist);
            Text("album to sort by", then.SortAlbum, now.SortAlbum);
            Text("album artist to sort by", then.SortAlbumArtist, now.SortAlbumArtist);
            Text("composer to sort by", then.SortComposer, now.SortComposer);
            Text("lyrics", then.Lyrics, now.Lyrics);
            Number("track number", then.TrackNumber, now.TrackNumber);
            Number("number of tracks", then.TrackTotal, now.TrackTotal);
            Number("disc number", then.DiscNumber, now.DiscNumber);
            Number("number of discs", then.DiscTotal, now.DiscTotal);
            Number("beats per minute", then.Bpm ?? 0, now.Bpm ?? 0);
            if (then.Compilation is true && now.Compilation is not true)
                lost.Add(new("compilation mark", NoRoom));

            if (isId3 && now.SynchronisedLyrics.Count < then.SynchronisedLyrics.Count)
                lost.Add(new("lyrics with times", NoRoom));
            if (isId3 && now.UnsynchronisedLyrics.Count < then.UnsynchronisedLyrics.Count)
                lost.Add(new("further lyrics", NoRoom));

            var after = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach ((string key, string value) in now.CustomTags)
                after[key] = value;
            foreach ((string key, string value) in then.CustomTags)
            {
                // The names of the fields above, and what is counted below.
                if (CanonicalTags.IsPromotedKey(key) || CanonicalTags.IsLyricsKey(key)
                    || key.StartsWith("CHAPTER", StringComparison.OrdinalIgnoreCase) || key is "RATING" or "FMPS_PLAYCOUNT")
                    continue;
                Text($"tag {key}", value, after.GetValueOrDefault(key));
            }

            List<byte[]> before = PicturesOf(then), there = PicturesOf(now);
            if (there.Count < before.Count)
                lost.Add(new(before.Count - there.Count == 1 ? "a picture" : $"{before.Count - there.Count} pictures", NoRoom));
            else if (before.Where((p, i) => !p.AsSpan().SequenceEqual(there[i])).Any())
                lost.Add(new("a picture's own bytes", "The new format does not take its kind of picture, so it was converted."));
            if (then.Pictures.Exists(p => p.Type != PictureType.FrontCover || !string.IsNullOrEmpty(p.Description))
                && !then.Pictures.Select(p => p.Type).SequenceEqual(now.Pictures.Select(p => p.Type)))
                lost.Add(new("what the pictures show", "The new format has pictures without saying of what."));

            if (now.Ratings.Count == 0 && (then.Ratings.Count > 0 || then.CustomTags.ContainsKey("RATING")))
                lost.Add(new("rating", NoRoom));
            if (then.PlayCount is > 0 && now.PlayCount is null && now.Ratings.TrueForAll(r => r.PlayCount is null or 0)
                && !lost.Exists(l => l.What == "play count"))
                lost.Add(new("play count", NoRoom));

            LoudnessFigures figures = new();
            try
            {
                figures = LoudnessTags.Read(file);
            }
            catch (NotSupportedException)
            {
            }
            if ((loudness.TrackGainDb is not null && figures.TrackGainDb is null) || (loudness.AlbumGainDb is not null && figures.AlbumGainDb is null))
            {
                if (!lost.Exists(l => l.What == "loudness figures"))
                    lost.Add(new("loudness figures", NoRoom));
            }
            else if ((loudness.TrackPeak is not null && figures.TrackPeak is null) || (loudness.AlbumPeak is not null && figures.AlbumPeak is null))
            {
                lost.Add(new("peaks", NoRoom));
            }

            int listed = chapters.Count == 0 ? 0 : ChapterReader.ReadFromFile(file).Count;
            if (listed < chapters.Count)
                lost.Add(new("chapters", chapters.Count > 255 ? "The new format counts them up to 255." : NoRoom));
        }

        private static List<byte[]> PicturesOf(MediaMetadata of) =>
            of.Pictures.Count > 0 ? of.Pictures.ConvertAll(p => p.Data) : of.AlbumArt is { Length: > 0 } one ? [one] : [];
    }
}
