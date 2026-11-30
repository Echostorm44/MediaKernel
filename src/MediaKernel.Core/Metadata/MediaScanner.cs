// Stage 3: the open a library scan does, which is not the open a player does.
//
// Sweet has to index 50,000 files. A player opens one file and builds everything it needs to turn
// it into sound; a scanner opens fifty thousand and needs a duration, a few tags and a codec name
// from each. Those are container-level facts, known before any decoder exists - so paying for a
// decoder per file is paying fifty thousand times for something nothing reads.
//
// THE CLAIM THIS MAKES IS ASSERTED, NOT INFERRED. `DecodePipelineOptions.MetadataOnly` skips
// `CreateDecoders`, which is the pipeline's only construction point for one, and the pipeline
// reports `HasDecoders` so the gate can check directly that none was built. A timing or an
// allocation figure would be a proxy, and a proxy is what lets a regression through while the
// numbers still look plausible.
//
// IT REUSES THE PIPELINE'S PROBE AND DEMUXERS RATHER THAN REPEATING THEM. The format probe and
// the per-container demuxer construction are a switch over a dozen types; a second copy would be
// a second place for a container to be forgotten - and the durations sweep already holds that
// path to ffprobe's answer across 354 files. Scanning is that same path, stopped earlier.

using System;
using System.Collections.Generic;
using System.IO;
using MediaKernel.Core.Demuxers;

namespace MediaKernel.Core.Metadata;

/// <summary>What a scan learns about one file.</summary>
public sealed class MediaScanResult
{
    /// <summary>The file this describes.</summary>
    public required string FilePath { get; init; }

    /// <summary>
    /// How long it plays, or <see cref="TimeSpan.Zero"/> when the container does not say.
    /// </summary>
    /// <remarks>
    /// Zero means "not stated", not "empty". Some formats genuinely cannot answer without reading
    /// the whole file - a VOC is a chain of blocks whose last may declare no size - and a scanner
    /// that walked every file to produce a figure nobody needs would be the wrong trade. A caller
    /// that must have one can fall back to a full open for the few files that report zero.
    /// </remarks>
    public TimeSpan Duration { get; init; }

    /// <summary>The tags, as the Stage 1 readers produce them.</summary>
    public MediaMetadata? Tags { get; init; }

    /// <summary>Whether the file carries a video track, which is how an audiobook differs from a film.</summary>
    public bool HasVideo { get; init; }

    /// <summary>Whether the file carries an audio track at all.</summary>
    public bool HasAudio { get; init; }

    /// <summary>What went wrong, for a file that could not be scanned.</summary>
    /// <remarks>
    /// A scan over a library MEETS BROKEN FILES - truncated downloads, a file still being
    /// written, something that is not media at all - and must report them rather than throwing its
    /// way out of the loop or hanging. A result with a Failure set is a row in the user's "could
    /// not read these" list, which is information; an exception that stops the scan at file 12,000
    /// is not.
    /// </remarks>
    public string? Failure { get; init; }

    public bool Succeeded => Failure is null;
}

/// <summary>Reads a file's duration and tags without constructing a decoder.</summary>
public static class MediaScanner
{
    /// <summary>
    /// Scans one file. Never throws for a file it cannot read - the reason is in the result.
    /// </summary>
    /// <remarks>
    /// NOT THROWING IS THE INTERFACE, not laziness about error handling. A scanner is a loop over
    /// a user's whole library and the interesting outcome is the list of files it could not read,
    /// not the first one. A caller that wants an exception can check
    /// <see cref="MediaScanResult.Failure"/> and throw its own, with its own context.
    ///
    /// The tags come from <see cref="MetadataReader"/> rather than from the demuxer, because the
    /// Stage 1 readers are the gated ones: 456 field comparisons against ffprobe across 43
    /// fixtures. The demuxers carry tags of their own in places and those are not held to the same
    /// standard.
    /// </remarks>
    public static MediaScanResult Scan(string filePath)
    {
        ArgumentException.ThrowIfNullOrEmpty(filePath);

        if (!File.Exists(filePath))
            return new MediaScanResult
            {
                FilePath = filePath,
                Failure = "the file does not exist",
            };

        MediaMetadata? tags = null;
        string? tagFailure = null;

        try
        {
            tags = new MetadataReader().ReadFromFile(filePath);
        }
        catch (Exception ex)
        {
            // A tag that cannot be read does not make the file unscannable: the duration is a
            // separate fact from a separate part of the file, and a library row with a duration
            // and no title is far more useful than no row.
            tagFailure = $"tags: {ex.GetType().Name}: {ex.Message}";
        }

        try
        {
            using DecodePipeline pipeline = DecodePipeline.Open(
                filePath, new DecodePipelineOptions { MetadataOnly = true });

            // The assertion this whole class exists to make. Checked here as well as in the gate,
            // because a scan that silently started building decoders would otherwise be found by
            // whoever notices their library taking an hour to index.
            if (pipeline.HasDecoders)
                throw new InvalidOperationException(
                    "A metadata-only open constructed a decoder, which is the one thing this path " +
                    "promises not to do. MetadataOnly is being ignored somewhere.");

            long ticks = pipeline.GetProgress().TotalDurationTicks;

            bool hasVideo = false, hasAudio = false;
            foreach (DemuxerTrackInfo track in pipeline.Tracks)
            {
                if (track.TrackType == DemuxerTrackType.Video) hasVideo = true;
                if (track.TrackType == DemuxerTrackType.Audio) hasAudio = true;
            }

            return new MediaScanResult
            {
                FilePath = filePath,
                Duration = ticks > 0 ? TimeSpan.FromTicks(ticks) : TimeSpan.Zero,
                Tags = tags,
                HasVideo = hasVideo,
                HasAudio = hasAudio,
                Failure = tagFailure,
            };
        }
        catch (Exception ex)
        {
            return new MediaScanResult
            {
                FilePath = filePath,
                Tags = tags,
                Failure = tagFailure is null
                    ? $"{ex.GetType().Name}: {ex.Message}"
                    : $"{tagFailure}; container: {ex.GetType().Name}: {ex.Message}",
            };
        }
    }
}
