// MediaKernel - the audio conversion pipeline: decode one file, encode another.
//
// Phase 9 Stage 8's audio half. Recording/TranscodingPipeline.cs covers the video case and still
// refuses; this is the path a music player or organiser actually needs - "convert this library to
// MP3", "make FLACs of these" - and it is built on encoders that are already byte-exact against
// ffmpeg's own.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using MediaKernel.Core.Metadata;
using MediaKernel.Core.Ripping;

namespace MediaKernel.Core.Audio;

/// <summary>What to convert, to what.</summary>
public sealed class AudioConversionRequest
{
    /// <summary>The file to read.</summary>
    public required string InputPath { get; init; }

    /// <summary>The file to write. Overwritten if it exists.</summary>
    public required string OutputPath { get; init; }

    /// <summary>Which encoder to use.</summary>
    /// <remarks>
    /// <c>Ripping.AudioFormat</c>, qualified because <c>Audio</c> has a type of the same name -
    /// the encoders live in Ripping and this is the enum their factory takes.
    /// </remarks>
    public required Ripping.AudioFormat OutputFormat { get; init; }

    /// <summary>
    /// Output sample rate, or 0 to keep the input's.
    /// </summary>
    /// <remarks>
    /// Changing it means resampling, which is a separate quality decision from the codec — so it
    /// is an explicit request rather than something the pipeline decides when the numbers differ.
    /// </remarks>
    public int SampleRate { get; init; }

    /// <summary>Output channel count, or 0 to keep the input's.</summary>
    public int Channels { get; init; }

    /// <summary>Bits per sample for the formats that take one.</summary>
    public int BitsPerSample { get; init; } = 16;

    /// <summary>Target bitrate in kbps, for the lossy formats.</summary>
    public int BitrateKbps { get; init; } = 192;

    /// <summary>Encoder quality for the formats that expose one.</summary>
    public EncoderQuality Quality { get; init; } = EncoderQuality.High;

    /// <summary>Whether a lossy encoder should use variable bitrate.</summary>
    public bool UseVbr { get; init; } = true;

    /// <summary>
    /// Whether the input's tags and artwork are written onto the output.
    /// </summary>
    /// <remarks>
    /// <b>On by default, because losing them is the common complaint about converters.</b> A
    /// library organiser that drops album, artist and cover art has not converted a library, it
    /// has destroyed one — the audio survives and everything that made it findable does not. The
    /// option exists so a caller can decline, not so it has to opt in.
    /// </remarks>
    public bool CarryTags { get; init; } = true;

    /// <summary>
    /// Whether a failure to write tags fails the whole conversion.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Default <c>false</c>, and the reason is worth stating: the audio is already written and
    /// correct by the time tags are applied, so throwing it away because a comment field could
    /// not be encoded would be the wrong trade. The outcome is <b>reported</b> instead, on
    /// <see cref="AudioConversionResult.TagsCarried"/> and
    /// <see cref="AudioConversionResult.TagFailure"/> — a silent partial success is what this
    /// whole class exists to avoid, so the caller is always told.
    /// </para>
    /// <para>
    /// Set it to <c>true</c> for a library migration, where an untagged file is as good as lost.
    /// </para>
    /// </remarks>
    public bool RequireTags { get; init; }

    /// <summary>FLAC compression level, 0 to 8.</summary>
    /// <remarks>
    /// Does not change the decoded audio - FLAC is lossless - only the time taken and the size.
    /// 5 is ffmpeg's default and what the byte-exact gate compares against.
    /// </remarks>
    public int FlacCompressionLevel { get; init; } = 5;
}

/// <summary>How far a conversion has got, and how it knows.</summary>
/// <param name="SamplesDecoded">Samples per channel read from the input so far.</param>
/// <param name="TotalSamples">
/// Samples per channel the input is expected to hold, or 0 when the input's duration is unknown.
/// </param>
/// <param name="BytesWritten">Bytes the encoder has actually produced.</param>
/// <param name="Elapsed">Wall-clock time since the conversion started.</param>
public readonly record struct AudioConversionProgress(
    long SamplesDecoded, long TotalSamples, long BytesWritten, TimeSpan Elapsed)
{
    /// <summary>
    /// Fraction complete, 0 to 1, or <c>null</c> when the input's length is not known.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Measured from samples actually decoded</b>, against the sample count the input declares.
    /// Not from bytes written — a variable-bitrate encoder's output size is not proportional to
    /// its input — and not from a fixed step per stage, which the project's own rules call
    /// misleading for exactly the reason that it is.
    /// </para>
    /// <para>
    /// <b><c>null</c> rather than a guess when the length is unknown.</b> A stream with no
    /// duration — a pipe, a live source, a file with no header count — cannot report a
    /// percentage, and inventing one produces a bar that reaches 90% and stops. A caller that
    /// gets <c>null</c> should show an indeterminate indicator and
    /// <see cref="SamplesDecoded"/>.
    /// </para>
    /// </remarks>
    public double? Fraction => TotalSamples > 0
        ? Math.Clamp((double)SamplesDecoded / TotalSamples, 0.0, 1.0)
        : null;

    /// <summary>What the conversion is doing, for a status line.</summary>
    public string Stage { get; init; } = "converting";
}

/// <summary>What a finished conversion produced.</summary>
/// <param name="SamplesWritten">Samples per channel handed to the encoder.</param>
/// <param name="BytesWritten">Size of the output file.</param>
/// <param name="SampleRate">The output's sample rate.</param>
/// <param name="Channels">The output's channel count.</param>
/// <param name="Elapsed">How long it took.</param>
/// <param name="TagsCarried">
/// Whether the input's tags were written onto the output. <c>false</c> when none were asked for,
/// when the input had none, or when writing them failed — <paramref name="TagFailure"/> says
/// which.
/// </param>
/// <param name="TagFailure">
/// Why tags were not carried, or <c>null</c> when they were (or were not wanted). Reported rather
/// than logged, because a conversion that silently loses a library's metadata looks identical to
/// one that did not.
/// </param>
/// <param name="PicturesCarried">How many embedded pictures were written onto the output.</param>
public readonly record struct AudioConversionResult(
    long SamplesWritten, long BytesWritten, int SampleRate, int Channels, TimeSpan Elapsed,
    bool TagsCarried = false, string? TagFailure = null, int PicturesCarried = 0);

/// <summary>
/// Converts one audio file to another, reporting real progress.
/// </summary>
/// <remarks>
/// <para>
/// <b>This replaces a loop that lied.</b> What was here before slept a millisecond per iteration
/// and added 5,000 to a byte counter, then reported progress from that counter and reached
/// <c>Completed</c> — so a conversion claimed success, a sensible duration and a plausible output
/// size, having produced nothing, and the progress bar made it convincing. That is why the
/// progress here is derived from samples the decoder actually produced and bytes the encoder
/// actually wrote, and why <see cref="AudioConversionProgress.Fraction"/> is nullable rather than
/// invented.
/// </para>
/// <para>
/// <b>Resampling is not done here.</b> If the request names a sample rate or channel count that
/// differs from the input's, the conversion is <i>refused</i> rather than silently resampled: the
/// resampler is a separate, gated component and routing audio through it is a quality decision
/// the caller should make deliberately. Refusing names the two numbers, so the caller can resample
/// first and convert after.
/// </para>
/// </remarks>
public sealed class AudioConversionPipeline
{
    /// <summary>Raised as the conversion advances.</summary>
    public event EventHandler<AudioConversionProgress>? Progress;

    /// <summary>
    /// How often progress is reported, in samples per channel. Smaller is more granular.
    /// </summary>
    public int ProgressIntervalSamples { get; init; } = 16384;

    /// <summary>
    /// Converts <paramref name="request"/>'s input to its output.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The decode runs on its own task while this one reads frames, because
    /// <see cref="DecodePipeline"/> writes into a bounded channel: reading and running on the same
    /// task deadlocks as soon as the channel fills. That is not a performance choice.
    /// </para>
    /// <para>
    /// <b>A conversion that produces no samples fails.</b> Zero output is never a pass — an empty
    /// file written successfully is the exact shape of the defect this class replaces.
    /// </para>
    /// </remarks>
    public async Task<AudioConversionResult> ConvertAsync(
        AudioConversionRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!File.Exists(request.InputPath))
            throw new FileNotFoundException("input file not found", request.InputPath);

        var stopwatch = Stopwatch.StartNew();

        using var decoder = DecodePipeline.Open(request.InputPath);

        if (!decoder.HasAudioDecoder)
        {
            throw new InvalidOperationException(
                $"{request.InputPath} has no audio track this build can decode, so there is "
                + "nothing to convert. A file whose audio uses a codec with no decoder reaches "
                + "here too, which is why this says 'this build' rather than 'no audio'.");
        }

        // Start the decoder before reading: its frame channel is bounded, so reading on the same
        // task that runs it deadlocks the moment the channel fills.
        var decodeTask = Task.Run(() => decoder.RunAsync(cancellationToken), cancellationToken);

        IAudioEncoder? encoder = null;
        FileStream? output = null;
        long samplesWritten = 0;
        int outputRate = 0;
        int outputChannels = 0;
        long totalSamples = 0;
        long nextReport = 0;

        try
        {
            await foreach (var frame in decoder.AudioFrames.ReadAllAsync(cancellationToken))
            {
                using (frame)
                {
                    if (frame.SampleCount <= 0)
                        continue;

                    if (encoder is null)
                    {
                        // The first frame is what tells us the real geometry: a container's
                        // header can disagree with what the decoder produces, and the encoder
                        // has to be configured from what is actually arriving.
                        outputRate = frame.SampleRate;
                        outputChannels = frame.Channels;

                        RefuseIfResamplingWasAsked(request, outputRate, outputChannels);

                        totalSamples = EstimateTotalSamples(decoder, outputRate);

                        output = new FileStream(request.OutputPath, FileMode.Create,
                                                FileAccess.Write, FileShare.None);
                        encoder = AudioEncoderFactory.Create(request.OutputFormat);

                        await encoder.InitializeAsync(output, new AudioEncoderSettings
                        {
                            SampleRate = outputRate,
                            Channels = outputChannels,
                            BitsPerSample = request.BitsPerSample,
                            Bitrate = request.BitrateKbps,
                            Quality = request.Quality,
                            UseVbr = request.UseVbr,
                            FlacCompressionLevel = request.FlacCompressionLevel
                        }, cancellationToken);
                    }

                    if (frame.SampleRate != outputRate || frame.Channels != outputChannels)
                    {
                        throw new InvalidOperationException(
                            $"the input changes format mid-file: it began at {outputRate} Hz "
                            + $"/{outputChannels}ch and a later frame is {frame.SampleRate} Hz "
                            + $"/{frame.Channels}ch. Converting that needs a resampler in the "
                            + "chain, which this pipeline deliberately does not have.");
                    }

                    int frames = frame.SampleCount;
                    await encoder.EncodeSamplesAsync(
                        ToPcmBytes(frame.Samples.Span, frames * outputChannels,
                                   request.BitsPerSample),
                        cancellationToken);

                    samplesWritten += frames;

                    if (samplesWritten >= nextReport)
                    {
                        nextReport = samplesWritten + ProgressIntervalSamples;
                        Progress?.Invoke(this, new AudioConversionProgress(
                            samplesWritten, totalSamples, output!.Position, stopwatch.Elapsed)
                        {
                            Stage = "converting"
                        });
                    }
                }
            }

            await decodeTask;

            if (encoder is null)
            {
                throw new InvalidOperationException(
                    $"{request.InputPath} decoded no audio frames at all, so nothing was "
                    + "written. Zero output is a failure and never a pass - an empty file "
                    + "written successfully is the exact defect this pipeline replaced.");
            }

            Progress?.Invoke(this, new AudioConversionProgress(
                samplesWritten, totalSamples, output!.Position, stopwatch.Elapsed)
            {
                Stage = "finalising"
            });

            await encoder.FinalizeAsync(cancellationToken);
            long bytes = output!.Position;

            await encoder.DisposeAsync();
            encoder = null;
            await output.DisposeAsync();
            output = null;

            if (samplesWritten <= 0)
            {
                throw new InvalidOperationException(
                    "the conversion wrote no samples, which is a failure and not an empty file");
            }

            stopwatch.Stop();

            Progress?.Invoke(this, new AudioConversionProgress(
                samplesWritten, totalSamples > 0 ? totalSamples : samplesWritten,
                bytes, stopwatch.Elapsed)
            {
                Stage = "done"
            });

            // Tags LAST, onto a file that is already complete and correct. TagWriter writes
            // onto an existing file rather than creating one, and doing it before the encoder
            // finalised would mean writing into a stream the encoder still owns.
            var (carried, failure, pictures) = CarryTags(request);

            if (!carried && failure is not null && request.RequireTags)
            {
                throw new InvalidOperationException(
                    $"the audio converted correctly but its tags could not be carried across: "
                    + $"{failure}. RequireTags was set, so this is a failure - for a library "
                    + "migration an untagged file is as good as lost.");
            }

            return new AudioConversionResult(samplesWritten, bytes, outputRate, outputChannels,
                                             stopwatch.Elapsed, carried, failure, pictures);
        }
        finally
        {
            if (encoder is not null)
                await encoder.DisposeAsync();

            if (output is not null)
                await output.DisposeAsync();
        }
    }

    /// <summary>
    /// Reads the input's tags and writes them onto the finished output.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The duration is deliberately not carried.</b> It belongs to the input's encoding, and a
    /// converted file's own header states its own - copying the old one across produces a file
    /// whose tag and whose audio disagree, which players resolve inconsistently and which makes
    /// seeking wrong in whichever of them trusts the tag.
    /// </para>
    /// <para>
    /// Nor is <c>Encoder</c>: it names what produced the file, and after a conversion that is no
    /// longer the input's encoder. Leaving the input's value would be a false statement about
    /// provenance in a field tools read to decide how to handle a file.
    /// </para>
    /// </remarks>
    private (bool Carried, string? Failure, int Pictures) CarryTags(
        AudioConversionRequest request)
    {
        if (!request.CarryTags)
            return (false, null, 0);

        MediaMetadata source;

        try
        {
            source = new MetadataReader().ReadFromFile(request.InputPath);
        }
        catch (Exception ex)
        {
            return (false, $"the input's tags could not be read: {ex.Message}", 0);
        }

        if (!HasAnything(source))
            return (false, null, 0);

        Progress?.Invoke(this, new AudioConversionProgress(0, 0, 0, TimeSpan.Zero)
        {
            Stage = "writing tags"
        });

        MediaMetadata destination = TagsThatTravel(source);

        try
        {
            var result = TagWriter.WriteToFile(request.OutputPath, destination);

            // TagWriter throws on failure and reports what it wrote, so the figure is the check:
            // a return of zero bytes means it found nothing to write and the tags did NOT travel,
            // which must not be reported as success.
            if (result.BytesWritten <= 0)
            {
                return (false,
                        $"the tag writer wrote {result.BytesWritten} bytes onto a "
                        + $"{result.FileLength}-byte file, so the tags did not travel",
                        0);
            }

            return (true, null, CountArtwork(destination));
        }
        catch (Exception ex)
        {
            return (false, $"writing tags onto the output failed: {ex.Message}", 0);
        }
    }

    /// <summary>
    /// How many distinct pieces of artwork the metadata carries.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Counting <c>Pictures</c> alone reported zero while artwork was travelling.</b> The
    /// readers in this tree populate either <c>Pictures</c> or the single <c>AlbumArt</c> field
    /// depending on the container, and an ID3 cover arrives in the latter — so the first version
    /// of this said "0 picture(s) written" for a conversion whose cover art demonstrably survived,
    /// 364 bytes in and 364 out. A result figure that understates the work is the same class of
    /// defect as one that overstates it, and this whole pipeline exists because a progress figure
    /// was not telling the truth.
    /// </para>
    /// <para>
    /// The single field is counted only when the list is empty, so a reader that fills both does
    /// not double-count.
    /// </para>
    /// </remarks>
    private static int CountArtwork(MediaMetadata tags)
    {
        if (tags.Pictures.Count > 0)
            return tags.Pictures.Count;

        return tags.AlbumArt is { Length: > 0 } ? 1 : 0;
    }

    /// <summary>
    /// The tags that follow a work into a converted file, as distinct from facts about the old
    /// file.
    /// </summary>
    /// <remarks>
    /// <para>
    /// THE THIRD FIELD-BY-FIELD COPY OF MediaMetadata IN THIS PROJECT, and the third to be
    /// silently wrong when the object grew. The other two are MetadataReader.MergeMetadata and
    /// TagWriter.ToCanonical, and all three carried a comment saying a copy like this is correct
    /// only until somebody adds a field. Being right about the failure mode three times over
    /// without catching an instance of it is what finally bought the audit: the `tags-extras`
    /// gate reflects over every property of MediaMetadata and requires each one either to travel
    /// or to appear in the exclusion list below, so a fourth omission fails a test instead of
    /// quietly dropping a user's sort names on the way to an MP3.
    /// </para>
    /// <para>
    /// Extracted from the middle of the conversion for that reason alone - it was an object
    /// initialiser inline in a method, which no gate can reach. It is `internal` so the audit
    /// can call it; InternalsVisibleTo for the test project already existed.
    /// </para>
    /// <para>
    /// WHAT DELIBERATELY DOES NOT TRAVEL, which the audit asserts rather than merely tolerates:
    /// <c>Encoder</c>, because the new file was encoded by something else and carrying the old
    /// encoder's name forward is a lie about the bytes - while <c>EncodedBy</c> does travel,
    /// since it names who produced the recording and is as much the work's as its publisher is.
    /// <c>DurationMilliseconds</c> is not a tag and comes from the demuxer.
    /// </para>
    /// <para>
    /// RATINGS AND THE PLAY COUNT TRAVEL, which they did not before this method existed. They
    /// are the user's relationship to the work rather than a property of the file, they survive
    /// a conversion in every tagger surveyed, and a library that loses its stars on a format
    /// change has lost something nothing can reconstruct. The raw value goes across untouched -
    /// the mechanism is recorded in each rating, so a POPM byte stays a POPM byte and is not
    /// rescaled into whatever the destination container happens to prefer.
    /// </para>
    /// </remarks>
    internal static MediaMetadata TagsThatTravel(MediaMetadata source)
    {
        ArgumentNullException.ThrowIfNull(source);

        var destination = new MediaMetadata
        {
            Title = source.Title,
            Artist = source.Artist,
            Album = source.Album,
            AlbumArtist = source.AlbumArtist,
            Genre = source.Genre,
            Year = source.Year,
            TrackNumber = source.TrackNumber,
            TrackTotal = source.TrackTotal,
            DiscNumber = source.DiscNumber,
            DiscTotal = source.DiscTotal,
            Composer = source.Composer,
            Comment = source.Comment,
            Lyrics = source.Lyrics,
            Copyright = source.Copyright,

            // The four generic names promoted from CustomTags, which travel for exactly the
            // reason the rest do: they describe the WORK, not the file.
            Publisher = source.Publisher,
            Performer = source.Performer,
            EncodedBy = source.EncodedBy,
            Language = source.Language,

            AlbumArt = source.AlbumArt,
            AlbumArtMimeType = source.AlbumArtMimeType,

            // ReplayGain travels, because it describes the AUDIO's loudness and the conversion
            // did not change it - for a lossless target the samples are identical, and for a
            // lossy one they are close enough that the measured gain still applies far better
            // than no value at all.
            ReplayGainTrack = source.ReplayGainTrack,
            ReplayGainAlbum = source.ReplayGainAlbum,
            ReplayGainTrackPeak = source.ReplayGainTrackPeak,
            ReplayGainAlbumPeak = source.ReplayGainAlbumPeak,

            // The canonical extras. Every one describes the work or the listener's view of it,
            // and none of them describes the old file.
            Bpm = source.Bpm,
            Grouping = source.Grouping,
            Compilation = source.Compilation,
            SortTitle = source.SortTitle,
            SortArtist = source.SortArtist,
            SortAlbum = source.SortAlbum,
            SortAlbumArtist = source.SortAlbumArtist,
            SortComposer = source.SortComposer,

            PlayCount = source.PlayCount,
        };

        foreach (EmbeddedPicture picture in source.Pictures)
            destination.Pictures.Add(picture);

        destination.Ratings.AddRange(source.Ratings);


        destination.PictureSummaries.AddRange(source.PictureSummaries);

        // THE LYRICS FRAMES TRAVEL, both forms. They are the work's words, which is as much the
        // work's as its title is, and the conversion did not change them. The bare Lyrics field
        // above has always travelled; these carry the language, the descriptor and - for SYLT -
        // the timestamps, which the field has no room for, so leaving them behind would turn a
        // converted file's synchronised lyrics into a flat block of text at best and nothing at
        // all at worst.
        //
        // The frames go across unchanged rather than being reinterpreted for the destination.
        // SYLT is an ID3v2 frame and a Vorbis comment has no equivalent, so a conversion to FLAC
        // carries them in the model and the FLAC writer has nowhere to put them - that is a
        // writer's gap, recorded as one, and it is still strictly better than discarding them
        // here, because an MP3-to-MP3 conversion keeps them and nothing is lost that was not
        // already unrepresentable.
        destination.UnsynchronisedLyrics.AddRange(source.UnsynchronisedLyrics);
        destination.SynchronisedLyrics.AddRange(source.SynchronisedLyrics);

        foreach (KeyValuePair<string, string> pair in source.CustomTags)
            destination.CustomTags[pair.Key] = pair.Value;

        return destination;
    }

    /// <summary>Whether the metadata carries anything worth writing.</summary>
    /// <remarks>
    /// Checked so that an untagged input does not cause a tag write at all - rewriting a freshly
    /// encoded file to add nothing is pointless work and one more chance to corrupt it.
    /// </remarks>
    internal static bool HasAnything(MediaMetadata tags) =>
        !string.IsNullOrEmpty(tags.Title)
        || !string.IsNullOrEmpty(tags.Artist)
        || !string.IsNullOrEmpty(tags.Album)
        || !string.IsNullOrEmpty(tags.AlbumArtist)
        || !string.IsNullOrEmpty(tags.Genre)
        || !string.IsNullOrEmpty(tags.Year)
        || !string.IsNullOrEmpty(tags.Composer)
        || !string.IsNullOrEmpty(tags.Comment)
        || !string.IsNullOrEmpty(tags.Lyrics)
        || !string.IsNullOrEmpty(tags.Copyright)
        || !string.IsNullOrEmpty(tags.Publisher)
        || !string.IsNullOrEmpty(tags.Performer)
        || !string.IsNullOrEmpty(tags.EncodedBy)
        || !string.IsNullOrEmpty(tags.Language)
        || !string.IsNullOrEmpty(tags.Grouping)
        || !string.IsNullOrEmpty(tags.SortTitle)
        || !string.IsNullOrEmpty(tags.SortArtist)
        || !string.IsNullOrEmpty(tags.SortAlbum)
        || !string.IsNullOrEmpty(tags.SortAlbumArtist)
        || !string.IsNullOrEmpty(tags.SortComposer)
        || tags.Bpm is not null
        || tags.Compilation is not null
        || tags.TrackTotal > 0
        || tags.DiscTotal > 0
        || tags.Ratings.Count > 0
        || tags.UnsynchronisedLyrics.Count > 0
        || tags.SynchronisedLyrics.Count > 0
        || tags.TrackNumber > 0
        || tags.DiscNumber > 0
        || tags.AlbumArt is { Length: > 0 }
        || tags.Pictures.Count > 0
        || tags.CustomTags.Count > 0;

    /// <summary>
    /// Refuses a request that asks for a rate or channel count the input does not have.
    /// </summary>
    /// <remarks>
    /// Named rather than silent, and both numbers are in the message, because "it converted but
    /// at the wrong rate" is far harder to notice than a refusal — and because resampling is a
    /// quality decision the caller should make with the resampler, not a side effect of asking
    /// for an output format.
    /// </remarks>
    private static void RefuseIfResamplingWasAsked(AudioConversionRequest request,
                                                   int inputRate, int inputChannels)
    {
        if (request.SampleRate != 0 && request.SampleRate != inputRate)
        {
            throw new NotSupportedException(
                $"the request asks for {request.SampleRate} Hz and the input is {inputRate} Hz. "
                + "This pipeline does not resample: run the audio through the resampler first, "
                + "which is gated separately, and convert the result. Silently converting at the "
                + "input's rate would be worse than refusing.");
        }

        if (request.Channels != 0 && request.Channels != inputChannels)
        {
            throw new NotSupportedException(
                $"the request asks for {request.Channels} channels and the input has "
                + $"{inputChannels}. Changing the channel count means downmixing or upmixing, "
                + "which is a separate gated component and a decision the caller should make.");
        }
    }

    /// <summary>
    /// How many samples per channel the input is expected to hold, or 0 when unknown.
    /// </summary>
    /// <remarks>
    /// <b>Zero is a real answer here.</b> A stream with no declared duration cannot be given a
    /// percentage, and the alternative - guessing from the file size and a bitrate - produces a
    /// bar that reaches ninety per cent and stops. <see cref="AudioConversionProgress.Fraction"/>
    /// returns <c>null</c> for it instead.
    /// </remarks>
    private static long EstimateTotalSamples(DecodePipeline decoder, int sampleRate)
    {
        // The pipeline reports duration through its progress snapshot rather than a property,
        // because it is discovered while demuxing and can still be zero when the first frame
        // arrives - which is exactly the case Fraction returns null for.
        long ticks = decoder.GetProgress().TotalDurationTicks;

        if (ticks <= 0 || sampleRate <= 0)
            return 0;

        return (long)(TimeSpan.FromTicks(ticks).TotalSeconds * sampleRate);
    }

    /// <summary>
    /// Interleaved float samples as the PCM bytes the encoders take.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The encoders take bytes rather than floats, so the conversion happens here — and it uses
    /// <see cref="MediaKernel.Core.AudioResampling.SampleConverter"/> rather than its own
    /// arithmetic, because that is the one place in this tree whose rounding is gated against
    /// <c>audioconvert.c</c>. Writing the multiply here by hand is how a port ends up truncating
    /// where ffmpeg rounds.
    /// </para>
    /// <para>
    /// Only 16- and 32-bit are produced. 24-bit is refused by name rather than approximated,
    /// because the encoders that accept it expect three-byte packing and silently feeding them
    /// four would misalign every sample.
    /// </para>
    /// </remarks>
    private static ReadOnlyMemory<byte> ToPcmBytes(ReadOnlySpan<float> samples, int count,
                                                   int bitsPerSample)
    {
        count = Math.Min(count, samples.Length);

        switch (bitsPerSample)
        {
            case 16:
            {
                var shorts = new short[count];
                AudioResampling.SampleConverter.Float32ToInt16(samples[..count], shorts);
                var bytes = new byte[count * 2];
                MemoryMarshal.AsBytes<short>(shorts).CopyTo(bytes);
                return bytes;
            }

            case 32:
            {
                // The encoders that take 32 bits take them as floats. Integers here made a WAV that
                // said float and was noise.
                return MemoryMarshal.AsBytes(samples[..count]).ToArray();
            }

            default:
                // Unknown input fails loudly, as every format switch in this tree must.
                throw new NotSupportedException(
                    $"{bitsPerSample}-bit output is not produced here. 24-bit in particular is "
                    + "refused rather than approximated: the encoders that take it expect "
                    + "three-byte packing, and handing them four bytes a sample would misalign "
                    + "the whole stream.");
        }
    }
}
