using MediaKernel.Core.Codecs.AAC;
using MediaKernel.Core.Codecs.Audio.Alac;
using MediaKernel.Core.Codecs.Audio.Flac;
using MediaKernel.Core.Codecs.MP3;
using MediaKernel.Core.Codecs.Opus;
using MediaKernel.Core.Demuxers;
using MediaKernel.Core.Metadata;

namespace MediaKernel.Core.Audio;

/// <summary>
/// How a format's volume can be changed, and at what cost.
/// </summary>
public enum LevellingMethod
{
    /// <summary>No mechanism is known for this format.</summary>
    Unsupported = 0,

    /// <summary>
    /// A gain field in the bitstream, on a 1.50515 dB grid. Nothing is decoded; reversible to
    /// the byte. MP3 and AAC.
    /// </summary>
    BitstreamGainField,

    /// <summary>
    /// A single gain field in the container header, at any value. Nothing is decoded; reversible
    /// to the byte. Opus.
    /// </summary>
    HeaderGainField,

    /// <summary>
    /// Decode, scale the samples, encode again losslessly. No generation loss, but the stored
    /// samples change, so it is not reversible to the byte. FLAC, ALAC, WAV.
    /// </summary>
    LosslessReencode,

    /// <summary>
    /// Nothing better than a lossy re-encode exists, which degrades the audio every time.
    /// Vorbis, WMA, AC-3. Refused unless the caller explicitly accepts it.
    /// </summary>
    LossyReencode
}

/// <summary>
/// What a levelling attempt did, or why it did nothing.
/// </summary>
public sealed class LevellingOutcome
{
    public bool Applied { get; init; }
    public string? RefusedBecause { get; init; }
    public LevellingMethod Method { get; init; }

    /// <summary>The change actually applied, which may differ from the request.</summary>
    /// <remarks>
    /// A format on a 1.5 dB grid cannot apply an arbitrary figure. A caller showing a listener
    /// the result should show this and not what it asked for.
    /// </remarks>
    public double AppliedDb { get; init; }

    /// <summary>The change that was requested.</summary>
    public double RequestedDb { get; init; }

    /// <summary>
    /// Whether the file on disk was modified, or, by <see cref="AudioLevelling.WriteAsync"/>, a
    /// levelled copy written.
    /// </summary>
    public bool FileChanged { get; init; }
}

/// <summary>
/// Destructive volume levelling: changing the file so every other player hears it too.
/// </summary>
/// <remarks>
/// <para>
/// The counterpart to ReplayGain, which leaves the file alone and applies a gain at playback.
/// This changes the file, which is what a listener wants when their car stereo and their phone
/// should both play the album at the same level, and it is the one operation here that cannot be
/// undone by deleting a tag.
/// </para>
/// <para>
/// <b>The default refuses to degrade audio.</b> For MP3, AAC and Opus the change is a field edit
/// and costs nothing; for FLAC and friends it is a lossless re-encode, which changes the stored
/// samples but loses nothing. For Vorbis and WMA no such mechanism exists, and the only way to
/// change the volume is to decode and encode again — which loses quality every time it is done.
/// Re-encoding a whole library to adjust its volume is the single outcome nobody wants by
/// accident, so it takes an explicit <see cref="LevellingOptions.AcceptLossyReencode"/> and is
/// refused otherwise.
/// </para>
/// </remarks>
public static class AudioLevelling
{
    /// <summary>
    /// What can be done to a file, without doing it.
    /// </summary>
    /// <remarks>
    /// Separate from <see cref="Apply"/> so a caller can show a listener what a levelling pass
    /// would cost before starting it — which for a library of thousands of files is the
    /// difference between an informed choice and a surprise.
    /// </remarks>
    public static LevellingMethod MethodFor(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);

        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".mp3" => LevellingMethod.BitstreamGainField,
            ".opus" => LevellingMethod.HeaderGainField,

            // AAC's global_gain works the same way as MP3's and on the same 1.5 dB step, which is
            // what aacgain does — one 8-bit field per individual channel stream, edited in place
            // with no re-encode. `AacGainEditor` does it and `aac-gain` holds it to ffmpeg's own
            // decode of the result.
            //
            // An .m4a or .m4b carries the same raw data blocks and the same fields; what differs
            // is that nothing in the payload says where a frame starts, so the extents come from
            // the MP4 sample table. Only the 8-bit fields inside the sample payloads are
            // rewritten, so no sample changes length, no chunk moves, and every box size, offset
            // table, duration, tag, cover image and chapter entry in the file stays exactly as it
            // was — which is what makes a levelled audiobook still the same audiobook.
            ".aac" or ".m4a" or ".m4b" => LevellingMethod.BitstreamGainField,

            ".flac" or ".wav" or ".alac" => LevellingMethod.LosslessReencode,

            ".ogg" or ".wma" or ".ac3" => LevellingMethod.LossyReencode,

            _ => LevellingMethod.Unsupported
        };
    }

    /// <summary>
    /// What can be done to a file, reading the file where its name is not enough.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b><c>.m4a</c> and <c>.m4b</c> name a container, not a codec</b>, and the two codecs they
    /// carry here want opposite treatments: AAC has a <c>global_gain</c> field to edit in place,
    /// Apple Lossless has no gain field at all and must be re-encoded. So for those extensions
    /// the sample entry decides, and for every other one this is <see cref="MethodFor"/>.
    /// </para>
    /// <para>
    /// Kept separate rather than folded into <see cref="MethodFor"/> because that method is
    /// documented to classify by name and is called on paths that do not exist - a caller costing
    /// a library it has only listed, and the <c>levelling-dispatch</c> gate itself. A classifier
    /// that suddenly needed the bytes would break both. This one falls back to the extension when
    /// the file cannot be read, so an unreadable file is classified rather than thrown on, and
    /// the editor it reaches refuses with a reason.
    /// </para>
    /// <para>
    /// <b>This is what makes ALAC levelling reachable at all.</b> Before it, the only extension
    /// classified as a lossless re-encode in the MP4 family was <c>.alac</c>, which essentially
    /// no file on disk uses - so a correct ALAC leveller would have sat behind a route nothing
    /// took, while every real ALAC file went to the AAC editor instead. It refused there rather
    /// than doing damage, but a refusal for a file this tree can level is still a wrong answer.
    /// </para>
    /// </remarks>
    public static LevellingMethod MethodForFile(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);

        LevellingMethod byName = MethodFor(path);

        if (Path.GetExtension(path).ToLowerInvariant() is not (".m4a" or ".m4b" or ".mp4"))
            return byName;

        return IsAppleLossless(path) ? LevellingMethod.LosslessReencode : byName;
    }

    /// <summary>
    /// Whether an MP4's audio track is Apple Lossless, read from its sample entry.
    /// </summary>
    /// <remarks>
    /// The sample entry rather than a guess from the extension or the bit rate. Anything that
    /// cannot be read is reported as not-ALAC, which routes the file to the editor it would have
    /// reached before this check existed - so a damaged file produces the refusal it always did
    /// instead of a new exception out of the classifier.
    /// </remarks>
    private static bool IsAppleLossless(string path)
    {
        const uint AlacFourCc = ((uint)'a' << 24) | ((uint)'l' << 16) | ((uint)'a' << 8) | 'c';

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var demuxer = new Mp4Demuxer(stream, metadataOnly: true);

            if (!demuxer.Initialize())
                return false;

            foreach (Mp4Track track in demuxer.Tracks)
            {
                if (track.TrackType == Mp4TrackType.Audio)
                    return track.CodecFourCC == AlacFourCc;
            }

            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                      or InvalidDataException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>
    /// Changes a file's volume by <paramref name="decibels"/>.
    /// </summary>
    /// <summary>
    /// The gain that will actually be applied to a file, which is not always the one asked for.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every gain-field mechanism has a quantum, and the editors round to it <b>away from zero</b>
    /// — so that a request for −0.75 dB is not rounded to doing nothing at all. The consequence is
    /// that the applied gain can be <i>larger</i> than the request: MP3 and AAC move in 1.5051 dB
    /// steps, so asking for 2.3 dB applies 3.0103 dB, which is 0.71 dB louder than was wanted.
    /// </para>
    /// <para>
    /// <b>That is why the clipping guard has to use this and not the request.</b> It was written
    /// against the requested figure first, which made it answer the wrong question: a file with
    /// 2.3 dB of true-peak headroom, asked for exactly 2.3 dB, was told the gain was safe and then
    /// given 3.0103 dB, which clips. The guard passed and the file was ruined — the exact failure
    /// it exists to prevent, arrived at by checking a number nobody was going to apply.
    /// </para>
    /// </remarks>
    public static double QuantisedGainDb(string path, double decibels)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);

        // MethodForFile, not MethodFor: an Apple Lossless .m4a classified by name alone lands
        // on the gain-field arm below and has its gain rounded to a 1.5051 dB step it has no
        // field for. The clipping guard runs on this figure, so that would make it forecast the
        // peak of a gain nobody was going to apply - the same fault the remarks above describe,
        // arrived at from the other direction.
        return MethodForFile(path) switch
        {
            // MP3 and AAC share the 2^(1/4) scalefactor step.
            LevellingMethod.BitstreamGainField =>
                Mp3GainEditor.StepsForDecibels(decibels) * Mp3GainEditor.DecibelsPerStep,

            // Opus writes 1/256 dB units into OpusHead, the same rounding the editor applies.
            LevellingMethod.HeaderGainField =>
                Math.Round(decibels * 256.0, MidpointRounding.AwayFromZero) / 256.0,

            // A re-encode scales the samples, so the gain is whatever was asked for — subject to
            // the output format's own quantisation, which is a property of the samples and not of
            // a gain field. WAV, FLAC and ALAC all take the request unchanged.
            _ => decibels
        };
    }

    /// <summary>
    /// Levels a file, optionally refusing first if the result would clip.
    /// </summary>
    /// <remarks>
    /// The forecast runs before anything is written, so a refusal leaves the file untouched for
    /// the same reason the editors are all-or-nothing. When
    /// <see cref="LevellingOptions.RefuseIfClippingPredicted"/> is off this is
    /// <see cref="Apply"/> with no decode, which is what a caller that already holds the file's
    /// peak should use.
    /// </remarks>
    public static async Task<LevellingOutcome> ApplyAsync(
        string path, double decibels, LevellingOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        options ??= new LevellingOptions();

        if (!options.RefuseIfClippingPredicted)
            return Apply(path, decibels, options);

        if (!File.Exists(path))
            throw new FileNotFoundException("Levelling changes a file that exists; it does not create one.", path);

        // The gain that will be APPLIED, not the one requested. The editors round away from zero
        // to a 1.5051 dB step, so the applied figure can be up to three quarters of a decibel
        // louder than the request — and a guard that checked the request would clear a gain nobody
        // was going to apply.
        double applied = QuantisedGainDb(path, decibels);

        ClippingForecast forecast =
            await ForecastClippingAsync(path, applied, cancellationToken).ConfigureAwait(false);

        if (forecast.WouldClipTruePeak)
        {
            string rounding = Math.Abs(applied - decibels) > 1e-9
                ? $" (the {decibels:+0.00;-0.00} dB requested rounds to {applied:+0.00;-0.00} dB, "
                  + "because the field moves in whole steps)"
                : string.Empty;

            return new LevellingOutcome
            {
                Applied = false,
                Method = MethodForFile(path),
                RequestedDb = decibels,
                FileChanged = false,
                RefusedBecause =
                    $"{applied:+0.00;-0.00} dB{rounding} would put the true peak at "
                  + $"{forecast.PredictedTruePeakDbfs:+0.00;-0.00} dBFS, above full scale, so "
                  + $"every integer rendering of the file would clip. The measured true peak is "
                  + $"{forecast.TruePeakDbfs:+0.00;-0.00} dBFS, so the largest gain that does not "
                  + $"distort is {forecast.LargestSafeGainDb:+0.00;-0.00} dB. The edit would have "
                  + "been perfectly reversible in the bitstream and still audibly wrong, which is "
                  + "why this is checked rather than left to the caller."
            };
        }

        // Pass a copy with the flag cleared, so the synchronous path does not refuse the option it
        // has just been satisfied on.
        var cleared = new LevellingOptions
        {
            AcceptLossyReencode = options.AcceptLossyReencode,
            ReplaceExistingGain = options.ReplaceExistingGain,
            BeforeCommit = options.BeforeCommit,
            Destination = options.Destination,
            Cancellation = options.Cancellation,
        };

        return Apply(path, decibels, cleared);
    }

    /// <summary>
    /// Measures a file's peaks and says where a gain would put them.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A full decode, because a peak is a property of the samples and no header carries it
    /// reliably. The prediction itself is arithmetic — a gain in dB adds to a peak in dBFS — so
    /// everything that can be wrong here is in the measurement, which is why the measurement is
    /// the thing the gate compares against ffmpeg.
    /// </para>
    /// <para>
    /// True peak is measured, not inferred from the sample peak. That costs a 4x oversample of
    /// every channel and is the only figure that can answer the question, since the whole point
    /// of an inter-sample peak is that no sample holds it.
    /// </para>
    /// </remarks>
    public static async Task<ClippingForecast> ForecastClippingAsync(
        string path, double decibels, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);

        if (!File.Exists(path))
            throw new FileNotFoundException("A forecast measures a file that exists.", path);

        using var pipeline = DecodePipeline.Open(path);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task running = pipeline.RunAsync(linked.Token);

        Ebur128? meter = null;
        long frames = 0;

        try
        {
            await foreach (var frame in pipeline.AudioFrames.ReadAllAsync(linked.Token))
            {
                // Built from the first frame, because the meter's filters are derived from the
                // sample rate and the channel count and neither is known before one arrives.
                meter ??= new Ebur128(frame.SampleRate, frame.Channels, channelLayout: null, measureTruePeak: true);

                meter.Add(frame.Samples.Span);
                frames += frame.SampleCount;
                frame.Dispose();
            }

            await running;
        }
        finally
        {
            linked.Cancel();
        }

        if (meter is null)
        {
            // Zero output is a failure, never a pass: a file that decoded to nothing has no peak,
            // and reporting -infinity as "plenty of headroom" would licence any gain at all.
            throw new InvalidOperationException(
                $"{path} decoded to no audio, so it has no peak to forecast against.");
        }

        meter.Flush();

        double samplePeakDb = ToDbfs(meter.SamplePeak);
        double truePeakDb = meter.MeasuresTruePeak ? ToDbfs(meter.TruePeak) : samplePeakDb;

        var forecast = new ClippingForecast
        {
            GainDb = decibels,
            SamplePeakDbfs = samplePeakDb,
            TruePeakDbfs = truePeakDb,
            PredictedSamplePeakDbfs = samplePeakDb + decibels,
            PredictedTruePeakDbfs = truePeakDb + decibels,
            FramesMeasured = frames,
            TruePeakMeasured = meter.MeasuresTruePeak
        };

        meter.Dispose();
        return forecast;
    }

    /// <summary>
    /// A linear peak as dBFS, with a floor rather than negative infinity for silence.
    /// </summary>
    /// <remarks>
    /// −200 dBFS for a digital-silent file. Returning <c>double.NegativeInfinity</c> would
    /// propagate through the prediction arithmetic and make every comparison against it false,
    /// including the clipping test — so a silent file would be reported as never clipping at any
    /// gain, which is true but by accident rather than by reasoning.
    /// </remarks>
    private static double ToDbfs(double linearPeak) =>
        linearPeak > 0 ? 20.0 * Math.Log10(linearPeak) : -200.0;

    public static LevellingOutcome Apply(string path, double decibels, LevellingOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        options ??= new LevellingOptions();

        if (!File.Exists(path))
            throw new FileNotFoundException("Levelling changes a file that exists; it does not create one.", path);

        // Fails loudly rather than ignoring the option. A caller that asked to be protected from
        // clipping and was quietly not protected is in a worse position than one that was told
        // no: it believes a check happened. Measuring the peak means decoding the file, which is
        // asynchronous here, so the protected path has to be the asynchronous one.
        if (options.RefuseIfClippingPredicted)
        {
            throw new InvalidOperationException(
                "RefuseIfClippingPredicted needs a peak measurement, which means decoding the "
              + "file. Call ApplyAsync for that; this overload cannot honour the option and will "
              + "not pretend to.");
        }

        var method = MethodForFile(path);

        switch (method)
        {
            // Two formats share this mechanism and do NOT share an editor, so the method alone is
            // not enough to dispatch on. The dispatch sent .aac to the MP3 editor for as long as
            // it took to notice, and the `levelling-dispatch` gate did not catch it because that
            // gate only ever calls MethodFor: it checks the classification and never the dispatch,
            // which are different claims.
            //
            // What the mismatch actually does, measured rather than assumed: the MP3 editor
            // reports "no MPEG audio frames were found" and changes nothing. ADTS and MPEG audio
            // cannot be confused at all, and not by luck — ADTS codes the layer field as 00,
            // which MPEG audio defines as reserved, so an MP3 frame walker rejects every ADTS
            // header on the field right after the syncword the two share. The bug was therefore a
            // file that silently failed to level while being told the wrong format's reason, not
            // a corrupted one. Worth stating precisely, because the first version of this comment
            // claimed the MP3 editor would write into the AAC spectrum and the measurement said
            // otherwise.
            case LevellingMethod.BitstreamGainField:
                return Path.GetExtension(path).ToLowerInvariant() switch
                {
                    ".mp3" => ApplyMp3(path, decibels, options, method),
                    ".aac" => ApplyAdtsAac(path, decibels, options, method),
                    ".m4a" or ".m4b" => ApplyMp4Aac(path, decibels, options, method),

                    // Unknown input fails loudly. A new extension classified as a gain-field edit
                    // without an editor behind it must stop here rather than reach one of the two
                    // above by accident.
                    var other => throw new InvalidOperationException(
                        $"{other} is classified as a bitstream gain-field edit but has no editor. "
                      + "Add one, or do not classify it that way.")
                };

            case LevellingMethod.HeaderGainField:
                return ApplyOpus(path, decibels, options, method);

            case LevellingMethod.LosslessReencode:
                return Path.GetExtension(path).ToLowerInvariant() switch
                {
                    // A WAV needs no re-encode at all: the samples ARE the file, so they are
                    // scaled where they lie and every other chunk is left alone.
                    ".wav" => ApplyWav(path, decibels, options, method),

                    ".flac" => ApplyFlac(path, decibels, options, method),

                    // Apple Lossless, reached by content rather than by name: MethodForFile
                    // classifies an alac .m4a or .m4b here, and .alac is accepted because the
                    // extension exists even if almost nothing uses it.
                    ".m4a" or ".m4b" or ".mp4" or ".alac" => ApplyAlac(path, decibels, options, method),

                    var other => throw new InvalidOperationException(
                        $"{other} is classified as a lossless re-encode but has no handler.")
                };

            case LevellingMethod.LossyReencode when !options.AcceptLossyReencode:
                return new LevellingOutcome
                {
                    Applied = false,
                    Method = method,
                    RequestedDb = decibels,
                    RefusedBecause =
                        $"{Path.GetExtension(path)} has no gain field, so changing its volume means decoding " +
                        "and encoding again, which degrades the audio every time it is done. Set " +
                        "AcceptLossyReencode to do it anyway — and note that doing it to a library is not " +
                        "reversible by deleting a tag."
                };

            case LevellingMethod.LossyReencode:
                return new LevellingOutcome
                {
                    Applied = false,
                    Method = method,
                    RequestedDb = decibels,
                    RefusedBecause =
                        "a lossy re-encode was accepted but is not implemented yet. The acknowledgement is " +
                        "honoured as a decision; the mechanism still has to be built."
                };

            case LevellingMethod.Unsupported:
                return new LevellingOutcome
                {
                    Applied = false,
                    Method = method,
                    RequestedDb = decibels,
                    RefusedBecause =
                        $"no levelling mechanism is known for {Path.GetExtension(path)}."
                };

            default:
                // Every member has a case. An unmapped one would otherwise fall through as a
                // silent no-success, which reads like a refusal and is not one.
                throw new InvalidOperationException($"Unhandled levelling method {method}.");
        }
    }

    /// <summary>
    /// Writes a levelled copy of a file to a new path and leaves the file itself alone.
    /// </summary>
    /// <param name="source">The file. It is opened for reading only, and may be playing.</param>
    /// <param name="destination">
    /// Where the copy goes. There must be nothing there yet. It is on the disk and closed when this
    /// returns, and does not exist when the change was refused, failed or was cancelled.
    /// </param>
    /// <param name="decibels">The change asked for.</param>
    /// <param name="options">
    /// As for <see cref="ApplyAsync"/>. <see cref="LevellingOptions.BeforeCommit"/> is not called,
    /// since nothing is replaced.
    /// </param>
    /// <param name="cancellationToken">Stops it before the copy is written.</param>
    /// <returns>
    /// What was applied. For MP3, AAC and Opus the same call with the negative of
    /// <see cref="LevellingOutcome.AppliedDb"/> gives back the original, byte for byte. For FLAC,
    /// ALAC and WAV it does not, and the original has to be kept to take the change back.
    /// </returns>
    /// <exception cref="IOException">There is something at the destination already.</exception>
    public static Task<LevellingOutcome> WriteAsync(
        string source, string destination, double decibels, LevellingOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(source);
        ArgumentException.ThrowIfNullOrEmpty(destination);
        options ??= new LevellingOptions();

        if (File.Exists(destination) || Directory.Exists(destination))
            throw new IOException($"'{destination}' exists already, and a levelled copy only goes to a new path.");

        return Task.Run(() => ApplyAsync(source, decibels, new LevellingOptions
        {
            RefuseIfClippingPredicted = options.RefuseIfClippingPredicted,
            AcceptLossyReencode = options.AcceptLossyReencode,
            ReplaceExistingGain = options.ReplaceExistingGain,
            Destination = destination,
            Cancellation = cancellationToken,
        }, cancellationToken), cancellationToken);
    }

    /// <summary>The whole file, shared with whoever is playing it.</summary>
    private static byte[] ReadAll(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read,
                                        FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
        if (file.Length > Array.MaxLength)
            throw new IOException($"'{path}' is over 2 GB, and levelling holds the whole file in memory.");
        var data = new byte[file.Length];
        file.ReadExactly(data);
        return data;
    }

    /// <summary>The last step: over the original, or to the new path that was asked for.</summary>
    private static void Commit(string path, byte[] contents, LevellingOptions options)
    {
        options.Cancellation.ThrowIfCancellationRequested();
        if (options.Destination is not { } destination)
        {
            FileCommit.ReplaceWith(path, contents, options.BeforeCommit);
            return;
        }

        using var file = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            file.Write(contents);
            file.Flush(flushToDisk: true);
        }
        catch
        {
            file.Dispose();
            TemporaryFile.TryDelete(destination);
            throw;
        }
    }

    private static LevellingOutcome ApplyMp3(string path, double decibels, LevellingOptions options,
                                              LevellingMethod method)
    {
        int steps = Mp3GainEditor.StepsForDecibels(decibels);

        byte[] data = ReadAll(path);
        var result = Mp3GainEditor.ApplyGainSteps(data, steps);

        if (!result.Applied)
        {
            return new LevellingOutcome
            {
                Applied = false,
                Method = method,
                RequestedDb = decibels,
                RefusedBecause = result.RefusedBecause,
                FileChanged = false
            };
        }

        // Written only after the edit has succeeded in memory, so a refusal cannot leave a
        // half-levelled file on disk.
        Commit(path, data, options);

        return new LevellingOutcome
        {
            Applied = true,
            Method = method,
            RequestedDb = decibels,
            AppliedDb = result.AppliedDb,
            FileChanged = true
        };
    }

    /// <summary>
    /// Levels a raw ADTS AAC file by editing every <c>global_gain</c> field.
    /// </summary>
    /// <remarks>
    /// The decoder is configured from the first ADTS header rather than from an
    /// <c>AudioSpecificConfig</c>, because a raw stream carries no such box — the header's
    /// profile, rate and channel configuration are the whole configuration, repeated every frame.
    /// </remarks>
    private static LevellingOutcome ApplyAdtsAac(string path, double decibels, LevellingOptions options,
                                              LevellingMethod method)
    {
        byte[] data = ReadAll(path);

        if (!AdtsParser.TryParseHeader(data, out AdtsHeader header))
        {
            return new LevellingOutcome
            {
                Applied = false,
                Method = method,
                RequestedDb = decibels,
                RefusedBecause =
                    "the file has no readable ADTS header, so its frames cannot be located. A "
                  + ".aac extension on something that is not an ADTS stream is not levelled by "
                  + "guesswork.",
                FileChanged = false
            };
        }

        var frames = AacGainEditor.EnumerateAdtsFrames(data);
        if (frames.Count == 0)
        {
            return new LevellingOutcome
            {
                Applied = false,
                Method = method,
                RequestedDb = decibels,
                RefusedBecause = "no ADTS frames were found, so there is nothing to level.",
                FileChanged = false
            };
        }

        using var decoder = new AacDecoder();
        decoder.Initialize(AdtsParser.FromAdtsHeader(in header));

        AacGainResult result = AacGainEditor.ApplyGainDb(data, frames, decibels, decoder);

        if (!result.Applied)
        {
            return new LevellingOutcome
            {
                Applied = false,
                Method = method,
                RequestedDb = decibels,
                RefusedBecause = result.RefusedBecause,
                FileChanged = false
            };
        }

        // Only once the whole edit has succeeded in memory, as with MP3: the editor is
        // all-or-nothing precisely so a refusal cannot leave a partly levelled file on disk.
        Commit(path, data, options);

        return new LevellingOutcome
        {
            Applied = true,
            Method = method,
            RequestedDb = decibels,
            AppliedDb = result.AppliedDb,
            FileChanged = true
        };
    }

    /// <summary>
    /// Levels a FLAC by decoding, scaling and encoding again, keeping its metadata verbatim.
    /// </summary>
    /// <remarks>
    /// The file is replaced only once the whole new one is in memory, for the same reason the
    /// field editors are all-or-nothing: a failure partway through a re-encode would otherwise
    /// leave a truncated file where a playable one used to be, and that is not recoverable from.
    /// </remarks>
    /// <summary>
    /// Levels an Apple Lossless file by decoding, scaling and writing a whole new MP4.
    /// </summary>
    /// <remarks>
    /// The file is replaced only once a complete output exists in memory, which matters more here
    /// than anywhere else in this class: a half-written MP4 is not quiet audio, it is a file no
    /// player will open. Every refusal path in the editor returns before a byte is written.
    /// </remarks>
    private static LevellingOutcome ApplyAlac(string path, double decibels, LevellingOptions options,
                                              LevellingMethod method)
    {
        AlacGainResult result = AlacGainEditor.ApplyGainDb(ReadAll(path), decibels);

        if (!result.Applied || result.Output is null)
        {
            return new LevellingOutcome
            {
                Applied = false,
                Method = method,
                RequestedDb = decibels,
                RefusedBecause = result.RefusedBecause,
                FileChanged = false
            };
        }

        Commit(path, result.Output, options);

        return new LevellingOutcome
        {
            Applied = true,
            Method = method,
            RequestedDb = decibels,

            // A sample scale has no step to quantise to, so what was asked for is what was done.
            AppliedDb = decibels,
            FileChanged = true
        };
    }

    private static LevellingOutcome ApplyFlac(string path, double decibels, LevellingOptions options,
                                              LevellingMethod method)
    {
        byte[] original = ReadAll(path);
        FlacGainResult result = FlacGainEditor.ApplyGainDb(original, decibels);

        if (!result.Applied || result.Output is null)
        {
            return new LevellingOutcome
            {
                Applied = false,
                Method = method,
                RequestedDb = decibels,
                RefusedBecause = result.RefusedBecause,
                FileChanged = false
            };
        }

        Commit(path, result.Output, options);

        return new LevellingOutcome
        {
            Applied = true,
            Method = method,
            RequestedDb = decibels,

            // A sample scale has no step to quantise to, so what was asked for is what was done.
            AppliedDb = decibels,
            FileChanged = true
        };
    }

    /// <summary>
    /// Levels a WAV by scaling the samples where they lie.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>This one makes a weaker claim than the field edits, and the shape of it was measured
    /// rather than assumed.</b> A field edit changes an integer and leaves the samples alone, so
    /// it is reversible byte for byte. Scaling rounds every sample onto the format's grid, so
    /// whether the inverse gain returns the original depends on which way you went first: going
    /// <i>up</i> and back down came back exactly on a 16-bit fixture — all 44,100 samples — because
    /// widening the range leaves every rounded value in the bin it came from, while going
    /// <i>down</i> by 12 dB and back discards about two bits of every sample and most of them
    /// cannot return. Clipping is never recoverable either way, which is what the clipping
    /// forecast exists for. "Lossless" here means no codec generation loss, and nothing stronger.
    /// </para>
    /// <para>
    /// Only the data chunk's bytes are written, so the format chunk, any tags, cue points or other
    /// RIFF chunks stay exactly as they were and the file does not change length.
    /// </para>
    /// </remarks>
    private static LevellingOutcome ApplyWav(string path, double decibels, LevellingOptions options,
                                              LevellingMethod method)
    {
        WavFormat format;
        long dataOffset;
        long dataSize;

        try
        {
            using var probe = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var demuxer = new WavDemuxer(probe);

            if (!demuxer.Initialize())
            {
                return new LevellingOutcome
                {
                    Applied = false,
                    Method = method,
                    RequestedDb = decibels,
                    RefusedBecause = "the file could not be read as a WAV.",
                    FileChanged = false
                };
            }

            format = demuxer.Format;
            dataOffset = demuxer.DataChunkOffset;
            dataSize = demuxer.DataChunkSize;
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException
                                      or EndOfStreamException or ArgumentException)
        {
            return new LevellingOutcome
            {
                Applied = false,
                Method = method,
                RequestedDb = decibels,
                RefusedBecause = $"the file could not be read as a WAV: {ex.Message}",
                FileChanged = false
            };
        }

        if (dataOffset <= 0 || dataSize <= 0 || dataOffset + dataSize > new FileInfo(path).Length)
        {
            return new LevellingOutcome
            {
                Applied = false,
                Method = method,
                RequestedDb = decibels,
                RefusedBecause =
                    $"the data chunk is declared at {dataOffset} for {dataSize} byte(s), which "
                  + "does not lie inside the file.",
                FileChanged = false
            };
        }

        byte[] data = ReadAll(path);
        double linear = PcmVolume.DecibelsToLinear(decibels);

        PcmVolumeResult result = PcmVolume.ScaleInPlace(
            data.AsSpan((int)dataOffset, (int)dataSize), in format, linear);

        if (!result.Applied)
        {
            return new LevellingOutcome
            {
                Applied = false,
                Method = method,
                RequestedDb = decibels,
                RefusedBecause = result.RefusedBecause,
                FileChanged = false
            };
        }

        Commit(path, data, options);

        return new LevellingOutcome
        {
            Applied = true,
            Method = method,
            RequestedDb = decibels,

            // Exactly what was asked for: a sample scale has no step to quantise to, unlike a
            // gain field. The rounding is in the samples, not in the gain.
            AppliedDb = decibels,
            FileChanged = true
        };
    }

    /// <summary>
    /// Levels an MP4-contained AAC track by editing every <c>global_gain</c> field in place.
    /// </summary>
    /// <remarks>
    /// The frame extents are read from the sample table before the file is loaded for writing,
    /// and the edit touches nothing but the 8 bits of each field — so the container is untouched
    /// and a levelled <c>.m4b</c> keeps its tags, its cover art and its chapter list.
    /// </remarks>
    private static LevellingOutcome ApplyMp4Aac(string path, double decibels, LevellingOptions options,
                                              LevellingMethod method)
    {
        AacGainEditor.Mp4AacFrames located;
        try
        {
            using var probe = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            located = AacGainEditor.FindMp4AacFrames(probe);
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException
                                      or EndOfStreamException or ArgumentException)
        {
            return new LevellingOutcome
            {
                Applied = false,
                Method = method,
                RequestedDb = decibels,
                RefusedBecause = $"the file could not be read as MP4: {ex.Message}",
                FileChanged = false
            };
        }

        if (located.RefusedBecause is not null)
        {
            return new LevellingOutcome
            {
                Applied = false,
                Method = method,
                RequestedDb = decibels,
                RefusedBecause = located.RefusedBecause,
                FileChanged = false
            };
        }

        byte[] data = ReadAll(path);

        using var decoder = new AacDecoder();
        decoder.Initialize(located.Config);

        AacGainResult result = AacGainEditor.ApplyGainDb(data, located.Frames, decibels, decoder);

        if (!result.Applied)
        {
            return new LevellingOutcome
            {
                Applied = false,
                Method = method,
                RequestedDb = decibels,
                RefusedBecause = result.RefusedBecause,
                FileChanged = false
            };
        }

        Commit(path, data, options);

        return new LevellingOutcome
        {
            Applied = true,
            Method = method,
            RequestedDb = decibels,
            AppliedDb = result.AppliedDb,
            FileChanged = true
        };
    }

    private static LevellingOutcome ApplyOpus(string path, double decibels, LevellingOptions options,
                                              LevellingMethod method)
    {
        byte[] data = ReadAll(path);

        // Accumulate by default. output_gain is absolute, so a file levelled twice with "set"
        // would lose the first change; a caller that means to replace says so.
        var result = options.ReplaceExistingGain
            ? OpusGainEditor.SetGainDb(data, decibels)
            : OpusGainEditor.AdjustGainDb(data, decibels);

        if (!result.Applied)
        {
            return new LevellingOutcome
            {
                Applied = false,
                Method = method,
                RequestedDb = decibels,
                RefusedBecause = result.RefusedBecause,
                FileChanged = false
            };
        }

        Commit(path, data, options);

        return new LevellingOutcome
        {
            Applied = true,
            Method = method,
            RequestedDb = decibels,
            // Opus stores the absolute gain, so what was "applied" is the change in the field.
            AppliedDb = (result.NewGainQ8 - result.PreviousGainQ8) / 256.0,
            FileChanged = true
        };
    }
}

/// <summary>
/// Choices a levelling pass needs that are the caller's to make.
/// </summary>
/// <summary>
/// What a levelling would do to a file's peaks, measured before anything is written.
/// </summary>
/// <remarks>
/// <para>
/// Destructive levelling has a failure mode that the gain field itself cannot express: the edit
/// is exactly reversible in the bitstream and still ruins the audio, because the decoded signal
/// now exceeds full scale and every integer rendering of it clips. The field survives the round
/// trip; the listener hears the distortion.
/// </para>
/// <para>
/// <b>True peak is the figure that decides it, not sample peak.</b> A signal whose samples all
/// sit below full scale can still reconstruct above it between them — exactly the inter-sample
/// peak BS.1770's true peak exists to find, and the reason the 4x-oversampled measurement was
/// worth getting right. Judging clipping by sample peak alone passes files that clip in any
/// resampler, any DAC and any converter downstream.
/// </para>
/// </remarks>
public sealed class ClippingForecast
{
    /// <summary>The gain the forecast is for, in dB.</summary>
    public double GainDb { get; init; }

    /// <summary>The file's measured sample peak, in dBFS — 0 is full scale.</summary>
    public double SamplePeakDbfs { get; init; }

    /// <summary>The file's measured true peak, in dBFS.</summary>
    public double TruePeakDbfs { get; init; }

    /// <summary>Where the sample peak lands after the gain.</summary>
    public double PredictedSamplePeakDbfs { get; init; }

    /// <summary>Where the true peak lands after the gain.</summary>
    public double PredictedTruePeakDbfs { get; init; }

    /// <summary>Whether the gain puts the sample peak above full scale.</summary>
    public bool WouldClipSamplePeak => PredictedSamplePeakDbfs > 0;

    /// <summary>Whether the gain puts the true peak above full scale.</summary>
    /// <remarks>
    /// The one to act on. A file can satisfy <see cref="WouldClipSamplePeak"/> and still clip,
    /// because the reconstruction between its samples goes higher than any of them.
    /// </remarks>
    public bool WouldClipTruePeak => PredictedTruePeakDbfs > 0;

    /// <summary>
    /// The largest gain that leaves the true peak at or below full scale, in dB.
    /// </summary>
    /// <remarks>
    /// Negative when the file already clips before any adjustment, which is a real state for a
    /// loudness-war master and not an error. A caller that clamps its request to this figure gets
    /// the loudest file that does not distort.
    /// </remarks>
    public double LargestSafeGainDb => -TruePeakDbfs;

    /// <summary>Frames per channel the measurement saw.</summary>
    public long FramesMeasured { get; init; }

    /// <summary>Whether the measurement included a true-peak figure.</summary>
    public bool TruePeakMeasured { get; init; }
}

public sealed class LevellingOptions
{
    /// <summary>
    /// Refuse a levelling whose true peak would exceed full scale.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Off by default, and deliberately so: turning it on means decoding the whole file before
    /// deciding, which turns a levelling pass over fifty thousand files from a field edit into a
    /// full decode of the library. A caller that has already scanned — which a library player has,
    /// because that is where the ReplayGain figures came from — knows the peak already and does
    /// not need this to re-measure it.
    /// </para>
    /// <para>
    /// A caller that has <i>not</i> scanned and is applying a gain to an unknown file should set
    /// it. The cost is a decode; what it buys is not shipping a file that is bit-exactly
    /// reversible and audibly distorted.
    /// </para>
    /// </remarks>
    public bool RefuseIfClippingPredicted { get; init; }

    /// <summary>
    /// Permit a lossy re-encode for a format that has no gain field.
    /// </summary>
    /// <remarks>
    /// Off by default, and it should stay off for anything that runs over a library unattended.
    /// The audio is degraded every time it is done, and unlike the field edits there is no way
    /// back.
    /// </remarks>
    public bool AcceptLossyReencode { get; init; }

    /// <summary>
    /// For formats storing an absolute gain, replace it rather than adding to it.
    /// </summary>
    /// <remarks>
    /// Opus keeps the gain the file carries, not a history of adjustments. Adding is right when
    /// nudging a file that has already been levelled; replacing is right when applying a figure
    /// computed from the original audio, because that figure already accounts for everything.
    /// </remarks>
    public bool ReplaceExistingGain { get; init; }

    /// <summary>
    /// Called once, when the levelled file is ready and before the original is replaced. As
    /// <see cref="TagWriteOptions.BeforeCommit"/>; levelling always replaces, never in place.
    /// </summary>
    public Action<TagCommit>? BeforeCommit { get; init; }

    /// <summary>The new path to write to, and null to replace the file.</summary>
    internal string? Destination { get; init; }

    internal CancellationToken Cancellation { get; init; }
}
