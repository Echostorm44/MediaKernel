// One entry point for reading chapters, whatever carries them.
//
// Chapters are the one piece of metadata that does not travel with the tags: they live in a
// container structure rather than a tag block, and every container does it differently - a Nero
// `chpl` atom or a QuickTime timed-text track in MP4, CHAP and CTOC frames in ID3v2, ChapterAtom
// elements in Matroska, and an XML document inside a TXXX frame in OverDrive's MP3s. A caller
// wanting a chapter list should not have to know which.

using System;
using System.Collections.Generic;
using System.IO;

namespace MediaKernel.Core.Demuxers;

/// <summary>Reads chapter lists from any container that carries them.</summary>
public static class ChapterReader
{
    /// <summary>
    /// The chapters in a file, in order, or an empty list when it has none.
    /// </summary>
    /// <remarks>
    /// An empty list means "this file has no chapters", which is a different thing from "this
    /// format is not supported" - and the two must not be conflated, because the second returned
    /// as the first is how a missing feature looks exactly like an ordinary file. Formats whose
    /// chapters are not read yet are named in <see cref="ReadFromStream"/> and throw rather than
    /// returning nothing.
    /// </remarks>
    public static List<Chapter> ReadFromFile(string filePath)
    {
        ArgumentException.ThrowIfNullOrEmpty(filePath);

        string extension = Path.GetExtension(filePath).ToLowerInvariant();
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return ReadFromStream(stream, extension);
    }

    /// <summary>
    /// The OverDrive marker document, found by its TXXX description.
    /// </summary>
    /// <remarks>
    /// Case-insensitively, because the one Go implementation lower-cases the description before
    /// comparing - which suggests its author met files that do not use the documented
    /// capitalisation. The dictionary is already case-insensitive, so this is a straight lookup;
    /// it exists as a named method so the frame description appears once rather than inline.
    /// </remarks>
    private static bool TryFindOverDriveDocument(IReadOnlyDictionary<string, string> tags,
                                                 out string document)
    {
        if (tags.TryGetValue(Metadata.OverDriveMarkers.FrameDescription, out string? found) &&
            found.Length > 0)
        {
            document = found;
            return true;
        }

        document = "";
        return false;
    }

    /// <summary>
    /// compute_chapters_end, from libavformat/demux.c: fills in the chapters that have no end.
    /// </summary>
    /// <remarks>
    /// A chapter end is often simply not stored. MP4's Nero <c>chpl</c> carries starts and nothing
    /// else, and ffmpeg records those chapters with AV_NOPTS_VALUE for the end - so without this
    /// step a chpl-only file has a chapter list with no durations at all.
    ///
    /// That is not a theoretical case and it is how this function came to be translated: the
    /// chapters gate was green across five mechanisms, and a chpl-only fixture added afterwards
    /// showed ffprobe reporting 0-2s, 2-4s and 4-6s where we reported three zero-length chapters.
    /// ffmpeg was not reading an end we had missed - it was computing one we were not.
    ///
    /// The rule: a missing end becomes the next chapter's start, provided that start is after this
    /// chapter's and before the file's end; otherwise it becomes the end of the file; and if
    /// neither is known, the chapter ends where it starts. The chapters are considered in start
    /// order, which is not necessarily the order the file lists them in - so the ordering is done
    /// over an index rather than by sorting the list a caller is about to read.
    ///
    /// <paramref name="fileDuration"/> of <see cref="TimeSpan.Zero"/> means "not known", matching
    /// the C's test of <c>s-&gt;duration &gt; 0</c>.
    /// </remarks>
    private static void ComputeChaptersEnd(List<Chapter> chapters, TimeSpan fileDuration)
    {
        if (chapters.Count == 0)
            return;

        // An end of zero stands for "absent", which is this port's AV_NOPTS_VALUE: a chapter that
        // genuinely ends at zero would be a zero-length chapter at the start of the file, and
        // Chapter.Duration already treats that as unknown.
        bool anyMissing = false;
        foreach (Chapter chapter in chapters)
            if (chapter.EndTime == TimeSpan.Zero) { anyMissing = true; break; }

        if (!anyMissing)
            return;

        int[] order = new int[chapters.Count];
        for (int i = 0; i < order.Length; i++) order[i] = i;
        Array.Sort(order, (a, b) => chapters[a].StartTime.CompareTo(chapters[b].StartTime));

        for (int i = 0; i < order.Length; i++)
        {
            Chapter chapter = chapters[order[i]];
            if (chapter.EndTime != TimeSpan.Zero)
                continue;

            TimeSpan end = fileDuration > TimeSpan.Zero ? fileDuration : TimeSpan.MaxValue;

            if (i + 1 < order.Length)
            {
                TimeSpan nextStart = chapters[order[i + 1]].StartTime;
                if (nextStart > chapter.StartTime && nextStart < end)
                    end = nextStart;
            }

            if (end == TimeSpan.MaxValue || end < chapter.StartTime)
                end = chapter.StartTime;

            // Chapter is immutable, so the filled-in one replaces it in place.
            chapters[order[i]] = new Chapter
            {
                Id = chapter.Id,
                StartTime = chapter.StartTime,
                EndTime = end,
                Title = chapter.Title,
                Language = chapter.Language,
                IsHidden = chapter.IsHidden,
                IsEnabled = chapter.IsEnabled,
                SubChapters = chapter.SubChapters,
            };
        }
    }

    /// <summary>The chapters in a stream, given the container's usual extension.</summary>
    public static List<Chapter> ReadFromStream(Stream stream, string extension)
    {
        ArgumentNullException.ThrowIfNull(stream);

        switch (extension)
        {
            case ".mp4":
            case ".m4a":
            case ".m4b":
            case ".m4v":
            case ".mov":
            {
                var demuxer = new Mp4Demuxer(stream);
                if (!demuxer.Initialize())
                    return [];

                var chapters = new List<Chapter>(demuxer.Chapters.CurrentEditionChapters);
                ComputeChaptersEnd(chapters,
                    TimeSpan.FromMilliseconds(demuxer.DurationMilliseconds));
                return chapters;
            }

            case ".mka":
            case ".mkv":
            case ".webm":
            {
                var demuxer = new MatroskaDemuxer(stream);
                if (!demuxer.Initialize())
                    return [];

                var chapters = new List<Chapter>(demuxer.Chapters.CurrentEditionChapters);
                ComputeChaptersEnd(chapters, TimeSpan.Zero);
                return chapters;
            }

            case ".mp3":
            case ".aiff":
            case ".aif":
            case ".wav":
            {
                // ID3v2 CHAP frames. Note what is NOT consulted: the CTOC table of contents.
                // ffmpeg builds its chapter list from the CHAP frames in file order and ignores
                // CTOC entirely, which is why a CHAP frame no CTOC references - permitted by
                // section 4.2 of the chapter addendum - reads correctly here without a special
                // case. The times are milliseconds.
                if (!Metadata.Id3v2Metadata.TryRead(stream, out var id3))
                    return [];

                var chapters = new List<Chapter>(id3.Chapters.Count);
                for (int i = 0; i < id3.Chapters.Count; i++)
                {
                    Metadata.Id3v2Metadata.Id3Chapter c = id3.Chapters[i];
                    chapters.Add(new Chapter
                    {
                        Id = (ulong)i,
                        StartTime = TimeSpan.FromMilliseconds(c.StartMilliseconds),
                        EndTime = TimeSpan.FromMilliseconds(c.EndMilliseconds),
                        Title = c.Title,
                        IsEnabled = true,
                    });
                }

                // OverDrive MediaMarkers, and ONLY when there were no CHAP frames. That ordering
                // is the one thing the third-party implementations agree on - audiometa documents
                // its chapter source for MP3 as "ID3v2 CHAP frames, else the OverDrive
                // MediaMarkers TXXX frame" - and it is the safe way round regardless: CHAP is a
                // standard frame with a specification, and the marker document is not.
                //
                // The XML needs no special extraction. A TXXX frame is already stored under its
                // own description by read_ttag, so the document is sitting in the tag dictionary
                // under "OverDrive MediaMarkers" by the time this runs.
                //
                // NOTE WHAT THIS PATH IS: everything else in this file is a translation of
                // FFmpeg's C with ffprobe behind it. FFmpeg does not parse these markers at all,
                // so this branch has no oracle and its gate is named for that.
                if (chapters.Count == 0 &&
                    TryFindOverDriveDocument(id3.Tags, out string document) &&
                    Metadata.OverDriveMarkers.TryParse(document, out var markers))
                {
                    for (int i = 0; i < markers.Count; i++)
                    {
                        chapters.Add(new Chapter
                        {
                            Id = (ulong)i,
                            StartTime = markers[i].Start,
                            Title = markers[i].Name,
                            IsEnabled = true,
                        });
                    }
                }

                ComputeChaptersEnd(chapters, TimeSpan.Zero);
                return chapters;
            }

            // CHAPTER001=00:01:23.456 and CHAPTER001NAME=..., which is what ffmpeg reads and writes.
            case ".flac":
            case ".ogg":
            case ".oga":
            case ".opus":
            {
                List<Chapter> chapters = Metadata.VorbisComment.OgmChapters(
                    Metadata.TagWriter.StoredCommentsOf(stream, flac: extension == ".flac"));

                if (chapters.Count > 0)
                {
                    stream.Position = 0;
                    using var pipeline = DecodePipeline.Open(stream, ownsStream: false,
                                                                   new DecodePipelineOptions { AudioOnly = true });
                    ComputeChaptersEnd(chapters, TimeSpan.FromTicks(pipeline.GetProgress().TotalDurationTicks));
                }

                return chapters;
            }

            default:
                throw new NotSupportedException(
                    $"Chapter reading is not implemented for '{extension}'. Returning no chapters " +
                    "would be indistinguishable from a file that has none.");
        }
    }
}
