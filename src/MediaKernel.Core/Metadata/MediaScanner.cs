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

/// <summary>
/// One track's properties, as the container declares them.
/// </summary>
/// <remarks>
/// <para>
/// A projection of <c>DemuxerTrackInfo</c> rather than that type itself, and the omission is the
/// reason: <c>CodecPrivateData</c> is not here. It is an SPS/PPS pair or an
/// AudioSpecificConfig - bytes a decoder needs and an index never reads - and handing one back
/// per track across a 50,000-file scan is the same mistake as returning the cover art. The
/// fields that ARE here are every one a library row is built from.
/// </para>
/// <para>
/// Zero means "the container did not say" for all of these, as it does throughout the demuxers.
/// A FLAC states its sample rate and bit depth in STREAMINFO; an MP3 has no bit depth to state at
/// all, and reporting one would be inventing it.
/// </para>
/// </remarks>
/// <param name="TrackId">The container's own id for the track.</param>
/// <param name="Kind">Audio, video or subtitle.</param>
/// <param name="CodecId">The codec's short name, as the demuxers spell it - `aac`, `mp3`, `flac`.</param>
/// <param name="Language">The declared language, or null.</param>
/// <param name="IsDefault">Whether the container marks this as the default track of its kind.</param>
/// <param name="SampleRate">Samples per second, or 0.</param>
/// <param name="ChannelCount">Channels, or 0.</param>
/// <param name="BitsPerSample">Bits per sample where the container states one, or 0.</param>
/// <param name="Width">Pixel width for a video track, or 0.</param>
/// <param name="Height">Pixel height for a video track, or 0.</param>
/// <param name="FrameRate">Frames per second for a video track, or 0.</param>
/// <param name="AverageBitRate">
/// Bits per second of an audio track, averaged over its length, or 0. Counted from the audio and
/// not from the file, so tags and pictures are not in it. It is as approximate as
/// <see cref="MediaScanResult.Duration"/> where that is estimated. Always 0 in Matroska, AVI, FLV
/// and MPEG streams.
/// </param>
/// <param name="AudioDigest">
/// The <see cref="Metadata.AudioDigest"/> of the first audio track, which stays the same when the
/// file's tags change. 0 on any other track, where
/// <see cref="MediaScanOptions.ComputeAudioDigest"/> was not asked for, and in Matroska, AVI, FLV,
/// MPEG streams, fragmented MP4 and uncompressed audio in MP4.
/// </param>
/// <param name="IsCutShort">
/// The file ends before the audio its own headers declare, by more than a second, which is what an
/// interrupted download leaves. In MP4 it is a last chunk that passes the end of the file. FALSE
/// DOES NOT MEAN WHOLE: an MP3 without a Xing or VBRI header, raw AAC and AC-3, Ogg, WavPack,
/// Musepack, Shorten, Matroska, AVI, FLV and MPEG streams declare nothing this compares.
/// </param>
public readonly record struct ScannedTrack(
    int TrackId,
    DemuxerTrackType Kind,
    string CodecId,
    string? Language,
    bool IsDefault,
    int SampleRate,
    int ChannelCount,
    int BitsPerSample,
    int Width,
    int Height,
    double FrameRate,
    int AverageBitRate = 0,
    ulong AudioDigest = 0,
    bool IsCutShort = false);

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

    /// <summary>
    /// Whether <see cref="Duration"/> is an estimate rather than a counted or declared length.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A CATALOGUE SHOULD SHOW THIS AS APPROXIMATE, and then ask again. Two file shapes
    /// set it. One is a raw .aac file over 5 MB, which states no length anywhere; a smaller one is
    /// counted. The other is an MP3 carrying neither a Xing nor a VBRI header whose bitrate actually varies:
    /// its length is not written down anywhere in it, so the only exact answer is a count of every
    /// frame, which means reading the file. Measured over the first 200 files of the user's music
    /// library, 16 of them - 8% - are that shape, and they read 9.8 to 14.9 MB each against 114 KB
    /// for a file that declares its length.
    /// </para>
    /// <para>
    /// SO THE ESTIMATE IS A FIRST ANSWER AND NOT A FINAL ONE. Anything that later reads every
    /// sample - a loudness pass, a transcode, or playing the track - gets the exact length for
    /// nothing from <see cref="DecodeProgress.AudioSamplesDecoded"/>, and should replace the
    /// estimate with it. A caller that wants the exact figure from the scan itself sets
    /// <see cref="MediaScanOptions.CountFramesForUndeclaredDurations"/> and pays for it.
    /// </para>
    /// <para>
    /// False for every other file here, including every MP3 that declares its length and every
    /// constant-bitrate file, whose duration follows from its size. That arithmetic is checked
    /// against frames sampled at five places, and a file that turns out to hold something else at
    /// one of them is counted. Damage that falls between the samples is not seen, and makes the
    /// figure too long by what the damage covers.
    /// </para>
    /// </remarks>
    public bool IsDurationEstimated { get; init; }

    /// <summary>The tags, as the Stage 1 readers produce them.</summary>
    public MediaMetadata? Tags { get; init; }

    /// <summary>Whether the file carries a video track, which is how an audiobook differs from a film.</summary>
    public bool HasVideo { get; init; }

    /// <summary>Whether the file carries an audio track at all.</summary>
    public bool HasAudio { get; init; }

    /// <summary>
    /// Every track the container declares, with the properties a library index needs.
    /// </summary>
    /// <remarks>
    /// <see cref="HasAudio"/> and <see cref="HasVideo"/> are derived from this and kept because
    /// they are what most callers actually ask; this is for the ones that want the codec and the
    /// sample rate. Empty for a file that could not be opened.
    /// </remarks>
    public IReadOnlyList<ScannedTrack> Tracks { get; init; } = [];

    /// <summary>
    /// What the file says about each embedded picture, WITHOUT the pictures.
    /// </summary>
    /// <remarks>
    /// The point of the whole result object, for a caller indexing 50,000 files: a row saying
    /// "front cover, image/jpeg, 184 KB, 600x600" rather than 184 KB of JPEG. Nothing in a
    /// <see cref="MediaScanResult"/> holds image bytes, and the `scan-pictures` gate measures
    /// that rather than taking it on trust.
    ///
    /// Note that <see cref="MediaScanResult.Tags"/> DOES hold the first picture's bytes in
    /// <see cref="MediaMetadata.AlbumArt"/>, because that is what the Stage 1 readers produce and
    /// a scanner is not the place to start changing them. A caller indexing a large library
    /// should read this list and not keep <see cref="Tags"/> alive.
    /// </remarks>
    public IReadOnlyList<PictureSummary> Pictures { get; init; } = [];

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

/// <summary>What a scan should spend, for the callers whose answer is not the default.</summary>
/// <remarks>
/// One option, because one thing turned out to be worth choosing. The rest of what a scan costs
/// is not a preference - no caller wants the file opened twice.
/// </remarks>
public sealed class MediaScanOptions
{
    /// <summary>
    /// Whether to carry each file's cover art bytes in <see cref="MediaScanResult.Tags"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// FALSE IS THE DEFAULT, AND THAT IS A CHANGE. A scan used to return the first picture's
    /// bytes in <see cref="MediaMetadata.AlbumArt"/> because that is what the tag readers
    /// produce; the class doc told callers to drop <see cref="MediaScanResult.Tags"/> rather than
    /// keep a megabyte of JPEG per row alive. That advice was the admission: a 50,000-file
    /// scanner was reading, allocating and handing back something its own documentation asked it
    /// not to keep.
    /// </para>
    /// <para>
    /// What replaces it costs nothing: <see cref="MediaScanResult.Pictures"/> still describes
    /// every picture - type, MIME type, description and byte length - so "does this file have a
    /// front cover and how big is it" is answered in full, and "is there art" is
    /// <c>Pictures.Count > 0</c>. Set this true for the one-file case where the cover is the
    /// point, and prefer <see cref="MetadataReader"/> directly over a scan for that.
    /// </para>
    /// </remarks>
    public bool ReadPictureData { get; init; }

    /// <summary>
    /// Whether to fill <see cref="ScannedTrack.AudioDigest"/>, which reads up to three windows of
    /// 64 KB spread over the file, and an MP4's sample tables.
    /// </summary>
    public bool ComputeAudioDigest { get; init; }

    /// <summary>
    /// Count every frame of a file that declares no duration, instead of estimating.
    /// </summary>
    /// <remarks>
    /// False by default, and that default is the point of the option existing at all: a library
    /// scan gets a fast estimate and <c>MediaScanResult.IsDurationEstimated</c> telling it to ask
    /// again, where it used to pay a full read of the file. Set this true to get the exact length
    /// from the scan - correct for a caller scanning one file, or one that has nothing else that
    /// will ever read the samples - and expect it to cost 9.8 to 14.9 MB for each such file.
    ///
    /// It affects only the undeclared case. A file with a Xing or VBRI header, or a
    /// constant-bitrate file, is exact either way and costs the same either way.
    /// </remarks>
    public bool CountFramesForUndeclaredDurations { get; init; }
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
    public static MediaScanResult Scan(string filePath) => Scan(filePath, null);

    /// <summary>
    /// Scans one file. Never throws for a file it cannot read - the reason is in the result.
    /// </summary>
    /// <param name="filePath">The file to scan.</param>
    /// <param name="options">What to spend, or null for the defaults a library scan wants.</param>
    public static MediaScanResult Scan(string filePath, MediaScanOptions? options)
    {
        ArgumentException.ThrowIfNullOrEmpty(filePath);

        options ??= DefaultOptions;

        if (!File.Exists(filePath))
            return new MediaScanResult
            {
                FilePath = filePath,
                Failure = "the file does not exist",
            };

        MediaMetadata? tags = null;
        string? tagFailure = null;

        // ONE OPEN FOR BOTH HALVES OF THE SCAN, which it was not.
        //
        // The tag read and the container open are separate passes over separate parts of the file
        // and each used to open it for itself. Measured on this machine, a FIRST-TOUCH open of a
        // file on the music drive costs 1.87 ms - NVMe, so that is filesystem and on-access
        // antivirus rather than seek time - against 0.06 ms once the path is warm. Two opens made
        // the open the largest single item in a cold scan, larger than both parses together, for
        // a file whose contents are then read through one handle anyway.
        //
        // SequentialScan is kept although the two passes do seek: the ID3v2 tag at the head and
        // then the audio just past it is still a forward walk, and the flag is advisory.
        FileStream? file = null;
        try
        {
            file = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                                  FileStreamBufferBytes, FileOptions.SequentialScan);
        }
        catch (Exception ex)
        {
            // A file that cannot be opened at all is one row in the user's "could not read these"
            // list, exactly like one that cannot be parsed.
            return new MediaScanResult
            {
                FilePath = filePath,
                Failure = $"{ex.GetType().Name}: {ex.Message}",
            };
        }

        using (file)
        {
        try
        {
            tags = new MetadataReader { ReadPictureData = options.ReadPictureData }
                .ReadFromStream(file, Path.GetExtension(filePath).ToLowerInvariant());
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
            // Rewound, because the tag read leaves the position wherever it stopped and the
            // container probe starts from zero. The pipeline does not own this stream: the scan
            // opened it and the `using` above closes it.
            file.Position = 0;

            using DecodePipeline pipeline = DecodePipeline.Open(
                file, ownsStream: false, new DecodePipelineOptions
                {
                    MetadataOnly = true,
                    CountFramesForUndeclaredDurations = options.CountFramesForUndeclaredDurations,
                });

            // The assertion this whole class exists to make. Checked here as well as in the gate,
            // because a scan that silently started building decoders would otherwise be found by
            // whoever notices their library taking an hour to index.
            if (pipeline.HasDecoders)
                throw new InvalidOperationException(
                    "A metadata-only open constructed a decoder, which is the one thing this path " +
                    "promises not to do. MetadataOnly is being ignored somewhere.");

            long ticks = pipeline.GetProgress().TotalDurationTicks;

            bool hasVideo = false, hasAudio = false;
            var tracks = new List<ScannedTrack>();

            foreach (DemuxerTrackInfo track in pipeline.Tracks)
            {
                if (track.TrackType == DemuxerTrackType.Video) hasVideo = true;

                bool firstAudio = track.TrackType == DemuxerTrackType.Audio && !hasAudio;
                if (track.TrackType == DemuxerTrackType.Audio) hasAudio = true;

                tracks.Add(new ScannedTrack(
                    track.TrackId,
                    track.TrackType,
                    track.CodecId,
                    track.Language,
                    track.IsDefault,
                    track.SampleRate,
                    track.ChannelCount,
                    track.BitsPerSample,
                    track.Width,
                    track.Height,
                    track.FrameRate,
                    (int)Math.Round(pipeline.AverageAudioBitRate(track)),
                    options.ComputeAudioDigest && firstAudio ? pipeline.ComputeAudioDigest(track) : 0,
                    pipeline.IsCutShort(track)));
            }

            return new MediaScanResult
            {
                FilePath = filePath,
                Duration = ticks > 0 ? TimeSpan.FromTicks(ticks) : TimeSpan.Zero,
                IsDurationEstimated = pipeline.DurationIsEstimated,
                Tags = tags,
                HasVideo = hasVideo,
                HasAudio = hasAudio,
                Tracks = tracks,

                // COPIED OUT OF THE TAGS, so the summaries survive a caller that drops Tags to
                // get rid of the album art it is carrying. Sharing the list would tie the one
                // thing a scan is supposed to be cheap about to the one object holding a
                // megabyte of JPEG.
                Pictures = tags is null ? [] : tags.PictureSummaries.ToArray(),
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

    /// <summary>
    /// The one options object a scan with no options uses, so a 50,000-file loop does not allocate
    /// one per file to say "the defaults".
    /// </summary>
    private static readonly MediaScanOptions DefaultOptions = new();

    /// <summary>
    /// UNBUFFERED. One, not 65,536, and the two obvious sizes were both measured first.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A scan makes about SIX reads per file and every one of them is large - the ID3v2 tag in one
    /// go, 32 KB of format probe, a 64 KB bitrate window. A <see cref="FileStream"/> buffer earns
    /// its keep on many small reads by turning them into few large ones; against six large reads
    /// it only adds a copy, and it costs a 64 KB array per scan that .NET allocates LAZILY on the
    /// first read - which is why it hid: an open-and-close measured 0.2 KB and an open-and-one-read
    /// measured 64.3 KB. On a 6,500-file library that buffer alone was 416 MB of garbage.
    /// </para>
    /// <para>
    /// 16 KB WAS TRIED FIRST AND WAS WORSE THAN EITHER, which is the part worth keeping. It made
    /// one file in <c>TestMedia</c> allocate 4,869,160 bytes instead of 871,864 -
    /// <c>bond_sample_dtshdma.m2ts</c>, a 10 MB MPEG-TS - and turned the `scan-throughput` gate
    /// red. Every other file was unaffected and no ANSWER changed, so it is allocation and not
    /// correctness.
    /// </para>
    /// <para>
    /// The cause is NOT in this class and is NOT established: a 16 KB handle returns a short read
    /// where a larger one returns a full buffer, and something on the TS path answers a short read
    /// by growing a buffer. That is a fault shape this project has a note about - a demuxer tested
    /// only on files has never seen a short read, while a socket returns them at any point - so
    /// the 4.8 MB is recorded here rather than tuned away. Finding it needs a short-read stress
    /// over the demuxers, which is not this change.
    /// </para>
    /// <para>
    /// An unbuffered handle sidesteps it rather than fixing it, and the distinction matters: every
    /// read goes straight to the OS at the size asked for, so a scan sees no short reads from
    /// buffering. Measured, it is the best of the three - that same file now costs 773,416 bytes,
    /// better than the 871,864 of the 64 KB version AND better than the two-handle version this
    /// replaced. The `scan-cost` figures were all taken with it.
    /// </para>
    /// </remarks>
    private const int FileStreamBufferBytes = 1;
}
