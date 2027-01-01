// Cutting a region out of an audio file without decoding and re-encoding it.
//
// WHAT "LOSSLESS" HAS TO MEAN HERE, BECAUSE THE OBVIOUS READING IS NOT ACHIEVABLE
//
// For an MP3 it cannot mean "the same bytes", and it cannot mean "the cut lands exactly on the
// sample you asked for" either, if the only tool is choosing which frames to copy. An MPEG audio
// frame carries 1152 samples; a request to start at sample 50,000 lands 848 samples into frame
// 43. Copy whole frames and the file starts 848 samples early. Re-encode and it is no longer
// lossless.
//
// So it means: THE DECODED SAMPLES OF THE OUTPUT ARE BIT-IDENTICAL TO THE CORRESPONDING DECODED
// SAMPLES OF THE INPUT, and the sample the caller asked for is the first one a player presents.
// Those are two different claims and both are gated. The first holds because the frames are
// copied byte for byte. The second holds because of the Xing/LAME header this writes: its
// encoder-delay field tells every decoder how many samples to throw away at the start, and its
// padding field how many at the end, so the extra samples inside the first and last copied
// frames are present in the file and never heard.
//
// FOUR MECHANISMS, BECAUSE THE CONTAINERS DIFFER IN WHAT THEY CAN EXPRESS
//
//   MP3   Copy whole frames and rewrite the LAME delay and padding. No audio is re-encoded.
//   FLAC  Decode the region and re-encode it. Lossless by the codec's definition rather than by
//         copying, so the SAMPLES are identical and the bytes are not.
//   M4A   Copy whole AAC or ALAC frames and write an edit list, which is MP4's own native way of
//         saying "present this track from here to there".
//   WAV   Copy the samples.
//
// Opus and Vorbis are refused. An Opus decoder begun part of the way comes ever closer to the
// samples of a whole decode and never has to reach them, so the promise above cannot be kept.
//
// THE ONE THAT IS EASY TO GET WRONG IS THE BIT RESERVOIR
//
// An MPEG Layer III frame does not have to contain its own audio. Its side info begins with
// `main_data_begin`, a byte count saying how far BACK in the stream its main data starts - up to
// 511 bytes, which at low bitrates is several frames. Copy from frame 43 onward and frame 43's
// main data may be sitting in frames 41 and 42, which are no longer in the file: the frame
// decodes, produces noise, and nothing reports an error.
//
// So the first frame copied is not the frame the cut lands in. This walks back from that frame
// accumulating main-data capacity until it covers `main_data_begin`, and then takes ONE MORE
// frame, because Layer III's inverse transform overlap-adds each granule with the one before it
// and the first frame after a cut has no predecessor to overlap with. Those extra frames are in
// the file and are skipped by the delay field, which is what the delay field is for.
//
// Everything above is a claim about bytes, and every one of them is checked against ffmpeg
// decoding the output and comparing it sample for sample with `atrim` of the input. See
// LosslessTrimTests.

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using MediaKernel.Core.Codecs.MP3;
using MediaKernel.Core.Demuxers;
using MediaKernel.Core.Metadata;
using MediaKernel.Core.Muxers;
using MediaKernel.Core.Ripping;

namespace MediaKernel.Core.Audio;

/// <summary>
/// Which region of a file to keep, in samples per channel at the file's own sample rate.
/// </summary>
/// <param name="StartSample">
/// The first sample to keep, counted from the first sample a player currently presents - so
/// sample 0 is the start of the audio as heard, NOT the start of the encoder's priming.
/// </param>
/// <param name="EndSample">
/// One past the last sample to keep. Past the end of the file is clamped and reported rather
/// than refused, because "to the end" is a reasonable thing to ask for without knowing the
/// length exactly.
/// </param>
public readonly record struct LosslessTrimRequest(long StartSample, long EndSample);

/// <summary>What a trim actually did, which is not always what was asked for.</summary>
/// <param name="Mechanism">
/// How the cut was made: <c>mp3-frame-copy</c>, <c>flac-reencode</c> or <c>mp4-edit-list</c>.
/// Reported because the guarantees differ - a frame copy preserves the bytes, a re-encode
/// preserves only the samples.
/// </param>
/// <param name="RequestedStartSample">What the caller asked for.</param>
/// <param name="RequestedEndSample">What the caller asked for.</param>
/// <param name="PresentedSamples">How many samples the output presents.</param>
/// <param name="FramesCopied">
/// How many whole coded frames were copied, including the ones that exist only to be skipped.
/// Zero for a mechanism that re-encodes.
/// </param>
/// <param name="ExtraFramesForReservoir">
/// How many frames before the cut had to be copied so the first audible frame has its main data
/// and a granule to overlap with. Printed by the gate, because a value of zero on a low-bitrate
/// file means the walk-back is not running.
/// </param>
/// <param name="StartSkipSamples">
/// Samples the output tells a decoder to discard at the start. The reason the cut is
/// sample-exact rather than frame-exact.
/// </param>
/// <param name="EndPaddingSamples">Samples the output tells a decoder to discard at the end.</param>
public sealed record LosslessTrimResult(string Mechanism,
                                        long RequestedStartSample,
                                        long RequestedEndSample,
                                        long PresentedSamples,
                                        int FramesCopied,
                                        int ExtraFramesForReservoir,
                                        int StartSkipSamples,
                                        int EndPaddingSamples);

/// <summary>
/// Thrown when a cut cannot be made exactly, rather than making it inexactly and saying nothing.
/// </summary>
/// <remarks>
/// EVERY REFUSAL IN THIS FILE HAPPENS BEFORE THE OUTPUT IS CREATED. A trim that discovered
/// halfway through that it could not be exact would leave a short file that looks finished, and
/// the caller's only clue would be its length.
/// </remarks>
public sealed class LosslessTrimException : Exception
{
    public LosslessTrimException(string message) : base(message) { }
}

/// <summary>Cuts a region out of an audio file without re-encoding it where the format allows.</summary>
public static partial class LosslessTrimmer
{
    /// <summary>
    /// The decoder delay every MPEG Layer III decoder has, which the LAME delay field is counted
    /// on top of.
    /// </summary>
    /// <remarks>
    /// 528 samples of synthesis filterbank plus one. It is the same constant
    /// <c>MpegAudioDemuxer.StartSkipSamples</c> adds and the same one mp3dec.c adds, and it is
    /// here because this writer has to produce a delay field that, once a decoder has added 529
    /// to it, equals the number of samples to throw away.
    /// </remarks>
    private const int Mp3DecoderDelay = 529;

    /// <summary>
    /// Samples in one Layer III granule, which is 576 whatever the MPEG version says.
    /// </summary>
    /// <remarks>
    /// MPEG-1 puts two granules in a frame and MPEG-2 one, so the FRAME length differs and the
    /// granule does not. The inverse transform overlap-adds across granules rather than frames,
    /// which is why the warm-up is counted in this and converted to frames afterwards.
    /// </remarks>
    private const int Mp3GranuleSamples = 576;

    /// <summary>The largest value the LAME delay and padding fields can hold: twelve bits each.</summary>
    private const int MaxLamePadding = 4095;

    /// <summary>
    /// How many coded frames before the cut to copy so the first audible one decodes.
    /// </summary>
    /// <remarks>
    /// ONE, and more does not help - measured at 1, 2 and 3, which changed nothing. AAC's
    /// inverse transform overlap-adds each frame with the one before it and an AAC frame carries
    /// its own data, so one predecessor is the whole requirement; there is no bit reservoir to
    /// walk back over as there is in MPEG Layer III.
    /// </remarks>
    private const int Mp4WarmUpFrames = 1;

    /// <summary>
    /// Cuts <paramref name="source"/> down to the requested region and writes the result.
    /// </summary>
    /// <remarks>
    /// The source is only read, and may be in use meanwhile. The result is written beside the
    /// destination, decoded, and compared with the same part of the source; only then does it get
    /// its name. So whatever goes wrong, there is nothing at the destination.
    /// </remarks>
    /// <param name="destination">A path where nothing is yet.</param>
    /// <exception cref="LosslessTrimException">The cut cannot be made exactly, and why.</exception>
    /// <exception cref="OperationCanceledException">The cutting was cancelled.</exception>
    public static LosslessTrimResult Trim(string source, string destination,
                                          LosslessTrimRequest request,
                                          CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);

        if (File.Exists(destination) || Directory.Exists(destination))
            throw new LosslessTrimException($"There is already something at '{destination}', and a cut only goes to a new path.");

        Cut cut = Plan(source, request);
        string temporary = $"{destination}.{Guid.NewGuid():N}.trimming";

        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite))
            {
                cut.Write(output);
                output.Flush(flushToDisk: true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            Verify(source, temporary, cut, cancellationToken);
            File.Move(temporary, destination, overwrite: false);
        }
        finally
        {
            TemporaryFile.TryDelete(temporary);
        }

        return cut.Result;
    }

    private static Cut Plan(string source, LosslessTrimRequest request)
    {
        if (request.StartSample < 0)
        {
            throw new LosslessTrimException(
                $"The start sample is {request.StartSample}. A negative start has no meaning " +
                "here; sample 0 is already the first sample a player presents.");
        }

        if (request.EndSample <= request.StartSample)
        {
            throw new LosslessTrimException(
                $"The region is {request.StartSample} to {request.EndSample}, which keeps " +
                "nothing. An empty output is not something to produce quietly.");
        }

        string extension = Path.GetExtension(source).ToLowerInvariant();

        // UNKNOWN INPUT FAILS LOUDLY. A trimmer that silently copied the file through for a
        // format it cannot cut would report success and change nothing, which is the worst of
        // the three possible outcomes.
        return extension switch
        {
            ".mp3" => PlanMp3(source, request),
            ".flac" => PlanFlac(source, request),
            ".m4a" or ".m4b" or ".mp4" => PlanMp4(source, request),
            ".wav" or ".wave" => PlanWav(source, request),

            _ => throw new LosslessTrimException(
                $"'{extension}' is not a format that can be cut without loss here. MP3, FLAC, WAV " +
                "and MP4 with AAC or ALAC are."),
        };
    }

    // =============================================================================================
    // MP3: copy whole frames, rewrite the delay and padding
    // =============================================================================================

    /// <summary>One MPEG audio frame as it sits in the file.</summary>
    private readonly struct Mp3Frame
    {
        /// <summary>Byte offset of the frame's first header byte.</summary>
        public int Start { get; init; }

        /// <summary>The whole frame, header and all.</summary>
        public int Length { get; init; }

        /// <summary>The first of its samples in a decode of the whole file, with nothing skipped.</summary>
        public long FirstSample { get; init; }

        /// <summary>
        /// How many bytes of this frame's main data live in EARLIER frames, from the first nine
        /// bits of the side info.
        /// </summary>
        public int MainDataBegin { get; init; }

        /// <summary>
        /// Bytes of main data this frame contributes to the reservoir - everything after the
        /// header, the optional CRC and the side info.
        /// </summary>
        public int MainDataCapacity { get; init; }
    }

    private static Cut PlanMp3(string source, LosslessTrimRequest request)
    {
        byte[] file;
        using (FileStream shared = OpenShared(source))
        {
            if (shared.Length > Array.MaxLength)
                throw new LosslessTrimException("The file is over two gigabytes, which is more than is cut here.");
            file = ReadAt(shared, 0, (int)shared.Length);
        }

        var frames = new List<Mp3Frame>();
        int samplesPerFrame = MapMp3Frames(file, frames, out int originalStartPad, out long decodedEnd);

        // What the input presents, which is not what it contains: the tail of the last frame is
        // encoder padding, and once came out of a cut as 263 samples of music.
        long originalPresentable = decodedEnd - originalStartPad;

        // Where the requested start sample lives in the DECODED stream, before any skipping.
        long decodedStart = request.StartSample + originalStartPad;
        int cutFrame = frames.FindLastIndex(f => f.FirstSample <= decodedStart);
        long intoFrame = decodedStart - frames[cutFrame].FirstSample;

        if (decodedStart >= decodedEnd || intoFrame >= samplesPerFrame)
        {
            throw new LosslessTrimException(
                $"The start sample {request.StartSample} is past the end of '{source}', which " +
                $"holds {frames.Count} frames of {samplesPerFrame} samples.");
        }

        int firstFrame = FirstFrameToCopy(frames, cutFrame, samplesPerFrame, out int extraFrames);

        // The delay field, which is what makes the cut land on the requested sample rather than
        // on a frame boundary. A decoder adds 529 of its own, so that comes off here.
        long startPad = intoFrame + (long)extraFrames * samplesPerFrame - Mp3DecoderDelay;

        // A start inside the first 529 samples of a file that carries no gapless information is
        // the one case this cannot express: there is no earlier frame to copy and the field
        // cannot be negative. Refused rather than rounded, because rounding it would shift the
        // whole output by up to 12 milliseconds and nothing would say so.
        while (startPad < 0 && firstFrame > 0)
        {
            firstFrame--;
            extraFrames++;
            startPad = intoFrame + (long)extraFrames * samplesPerFrame - Mp3DecoderDelay;
        }

        // The bit reservoir reaches further back than a delay can say, as it does at low bitrates,
        // or there is no frame in front to make room with. A silent frame put there does both: it
        // holds the reservoir's bytes where they would be, and has nothing of its own to play.
        byte[] carrier = [];
        if (startPad is < 0 or > MaxLamePadding)
        {
            firstFrame = Math.Max(0, cutFrame - WarmUpFrames(samplesPerFrame));
            extraFrames = cutFrame - firstFrame;
            carrier = BuildCarrier(file, frames, firstFrame);
            startPad = intoFrame + ((extraFrames + 1L) * samplesPerFrame) - Mp3DecoderDelay;
        }

        if (startPad < 0)
        {
            throw new LosslessTrimException(
                $"A cut at sample {request.StartSample} would need a negative encoder delay " +
                $"({startPad}). Every MPEG Layer III decoder discards {Mp3DecoderDelay} samples " +
                "of its own, and there is no earlier frame to copy to make room for them, so a " +
                "start this close to the beginning of a file with no gapless header cannot be " +
                "expressed exactly.");
        }

        if (startPad > MaxLamePadding)
        {
            throw new LosslessTrimException(
                $"A cut at sample {request.StartSample} would need a delay of {startPad} " +
                $"samples, and the LAME field holds {MaxLamePadding}. That happens when the bit " +
                $"reservoir reaches back {extraFrames} frames, which it does at low bitrates - " +
                "the frames to copy are known, but no decoder could be told how many of their " +
                "samples to throw away.");
        }

        long startSkip = startPad + Mp3DecoderDelay;
        long wanted = request.EndSample - request.StartSample;

        // NO EXTRA FRAME AT THE END, AND THE ASYMMETRY WITH THE START IS REAL RATHER THAN AN
        // OVERSIGHT. Layer III's inverse transform produces 36 values per subband and
        // overlap-adds them: the first 18 are this granule's output and the last 18 are saved
        // for the NEXT one. So a granule's own 1152 samples are complete as soon as its
        // PREDECESSOR has been decoded, and need nothing after it - which is why the walk-back
        // at the front takes an extra frame and this does not.
        //
        // Copying one anyway is not merely wasteful, it breaks short regions. With a trailing
        // frame, a request for 100 samples put the discard point two frames before the end of
        // the file, and ffmpeg decoded 981 samples instead of 100 - whole trailing packets past
        // the discard point are not dropped. Requests of 1,000 samples and up were unaffected,
        // which is exactly the shape of a bug that ships.
        int silent = carrier.Length > 0 ? 1 : 0;
        long neededFrames = (startSkip + wanted + samplesPerFrame - 1) / samplesPerFrame - silent;
        int lastFrame = (int)Math.Min(frames.Count - 1, firstFrame + neededFrames - 1);

        int copied = lastFrame - firstFrame + 1 + silent;

        // Three ceilings, and the output presents the lowest. What was asked for; what the
        // copied frames can produce once the skip has been taken off them; and what the INPUT
        // itself presents, since a request may run past the end of the audio and the samples
        // past it are the original's encoder padding.
        long available = (long)copied * samplesPerFrame - startSkip;
        long remaining = Math.Max(0, originalPresentable - request.StartSample);
        long presented = Math.Min(Math.Min(wanted, available), remaining);

        if (presented <= 0)
        {
            throw new LosslessTrimException(
                $"The region {request.StartSample} to {request.EndSample} is entirely past the " +
                $"end of the audio, which presents {originalPresentable} samples.");
        }

        if (frames[lastFrame].FirstSample - frames[cutFrame].FirstSample != (long)(lastFrame - cutFrame) * samplesPerFrame)
        {
            throw new LosslessTrimException(
                "The file holds more frames than it says, and a player leaves out part of one in the middle of " +
                "this region. A cut cannot say that.");
        }

        // THE DECODER DELAY DOES NOT APPEAR HERE, AND THAT IS THE WHOLE SUBTLETY OF THIS LINE.
        // A decoder locates the end of the audio as `-end_pad + 528 + 1 + frames * spf` and the
        // start as `start_pad + 528 + 1`, so the 529 is added to BOTH and cancels in the
        // difference: the samples it presents are `frames * spf - start_pad - end_pad`. Writing
        // the symmetrical-looking `- startSkip` instead left every output 529 samples too long,
        // and in one case the overshoot pushed the discard point past the end of the file so that
        // nothing was trimmed from the end at all. Measured against ffmpeg, not reasoned about:
        // five regions, every one exactly 529 samples long.
        long endPad = (long)copied * samplesPerFrame - startPad - presented;

        // A REGION SHORTER THAN ONE FRAME THAT DOES NOT CROSS A FRAME BOUNDARY CANNOT BE
        // EXPRESSED, and the reason is in the reference decoder rather than in the format.
        //
        // ffmpeg attaches the whole start skip to packet 0 as side data and then, in demux.c,
        // sets `skip_samples = 0` and writes it in the SAME side-data blob as any
        // `discard_padding` a later packet needs. A skip larger than one frame is still being
        // consumed when that later packet arrives, and its skip=0 cancels what is left.
        //
        // Measured, not deduced: a 100-sample region needing a 3,185-sample skip and 171 samples
        // of discard on the third packet decoded to 981 samples, which is that packet whole
        // (1152) minus the discard (171) exactly. Regions of 1,000 samples and up were correct,
        // because their discard lands on a packet after the skip has finished - which is the
        // shape of a defect that passes every plausible test and fails on the small one.
        //
        // Refused rather than written, because the file would be a decade's worth of players
        // decoding ten times the audio asked for, with nothing to indicate why.
        long skipFinishesInPacket = startSkip / samplesPerFrame;
        long discardLandsOnPacket = (startSkip + presented - 1) / samplesPerFrame;

        if (skipFinishesInPacket >= 1 && discardLandsOnPacket <= skipFinishesInPacket)
        {
            throw new LosslessTrimException(
                $"A region of {presented} samples starting at {request.StartSample} would need a " +
                $"{startSkip}-sample skip and an end discard inside the same frame that skip " +
                $"finishes in (frame {skipFinishesInPacket} of the output). A decoder is told the " +
                "skip once, on the first frame, and the frame carrying the end discard restates " +
                "it as zero - so the rest of the skip is lost and the output is a whole frame " +
                "long instead of the region asked for. Ask for a region that crosses a frame " +
                $"boundary ({samplesPerFrame} samples is always enough), or cut this one by " +
                "re-encoding.");
        }

        if (endPad > MaxLamePadding)
        {
            throw new LosslessTrimException(
                $"The output would need {endPad} samples of end padding and the LAME field holds " +
                $"{MaxLamePadding}. This is a bug in the frame arithmetic rather than a property " +
                "of the input: the last frame is chosen so the leftover is under one frame.");
        }

        byte[] infoFrame = BuildInfoFrame(file, frames, firstFrame, lastFrame,
                                          (int)startPad, (int)endPad, carrier.Length);

        return new(new LosslessTrimResult("mp3-frame-copy", request.StartSample, request.EndSample,
                                          presented, copied, extraFrames, (int)startSkip, (int)endPad),
            output =>
            {
                // THE TAG ONLY, NOT EVERYTHING BEFORE THE FIRST FRAME. A trim is not an
                // instruction to discard the file's metadata, so the ID3v2 tag goes across
                // verbatim - rebuilding it here would mean this file growing a second opinion
                // about tag writing. But the bytes BETWEEN the tag and the first frame header do
                // not travel with it.
                //
                // Most real files have some: padding, or a writer that rounded the tag up, which
                // is why the frame search above exists at all. Copying them through moved the
                // output's first frame away from the end of its tag, and ffmpeg finds the Xing
                // frame it is supposed to SKIP by seeking to the first frame's offset plus that
                // frame's declared size. The result was our header frame being parsed as a tag
                // AND decoded as audio: every real library file came out 1,152 samples - exactly
                // one frame - too long. They belong to neither the tag nor the audio, and
                // nothing reads them.
                int tagLength = Id3v2Length(file);

                if (tagLength > 0)
                    output.Write(file, 0, tagLength);

                output.Write(infoFrame);

                output.Write(carrier);

                // One by one, because there can be junk between them.
                // The last can be cut off, and a player goes on as if the rest were zeroes.
                for (int i = firstFrame; i <= lastFrame; i++)
                {
                    int there = Math.Min(frames[i].Length, file.Length - frames[i].Start);
                    output.Write(file, frames[i].Start, there);
                    output.Write(new byte[frames[i].Length - there]);
                }

                // The trailing tags - an ID3v1, an APE tag, a Lyrics3v2 block - kept for the same
                // reason as the leading tag. 15,311 of the user's MP3s carry a trailing ID3v1.
                //
                // LOCATED FROM THE END BACKWARDS RATHER THAN TAKEN AS "EVERYTHING AFTER THE LAST
                // FRAME", and the difference was a real defect. Copying everything after the
                // frame walk stopped carried 12 KB of unidentified bytes out of a real library
                // file, and ffmpeg found a sync word in them and decoded ONE MORE FRAME: the
                // output came back 1,152 samples too long, every time, on every real file tried
                // and on none of the generated ones. The extra frame also sits past the point the
                // Xing header says to stop discarding at, so nothing trims it.
                //
                // TrailingTags.Locate is the existing answer to "where does the audio end",
                // and it works backwards because that is the only direction in which each tag's
                // extent is discoverable - ID3v1 is a fixed 128 bytes, Lyrics3v2 states its
                // length before its terminator, an APE footer states its own size. Bytes between
                // the last frame and that block are neither audio nor tag, and are dropped.
                // LOCATED FROM THE END BACKWARDS RATHER THAN TAKEN AS "EVERYTHING AFTER THE LAST FRAME".
                // 12 KB of unidentified bytes behind the frames of a real file were once carried
                // along as tags, and ffmpeg found one more frame in them.
                int audioEnd;
                using (var locate = new MemoryStream(file, writable: false))
                    audioEnd = (int)TrailingTags.Locate(locate).AudioEnd;

                if (audioEnd < file.Length)
                    output.Write(file, audioEnd, file.Length - audioEnd);
            });
    }

    /// <summary>
    /// The first frame that has to be copied so the frame the cut lands in decodes correctly.
    /// </summary>
    /// <remarks>
    /// Goes back ONE frame for the inverse transform's overlap, and from there accumulates each
    /// earlier frame's main-data capacity until it covers that frame's <c>main_data_begin</c>.
    /// Both are necessary and they are necessary for different reasons: the extra frame is about
    /// the previous granule's output being available to add to, the reservoir is about the bits
    /// being present at all.
    /// </remarks>
    private static int FirstFrameToCopy(List<Mp3Frame> frames, int cutFrame, int samplesPerFrame,
                                        out int extraFrames)
    {
        // The warm-up frames need their bits as much as the one the cut is in: one that cannot be
        // decoded overlaps into it with nothing. One real cut in thirty was wrong at the start for
        // want of that. A frame further on never reaches back beyond where an earlier one begins.
        int warm = Math.Max(0, cutFrame - WarmUpFrames(samplesPerFrame));
        int needed = frames[warm].MainDataBegin;
        int at = warm;

        while (needed > 0 && at > 0)
        {
            at--;
            needed -= frames[at].MainDataCapacity;
        }

        // THE WARM-UP FRAMES, AND HOW MANY IS A CALCULATION RATHER THAN A GUESS. Two things have
        // to be in the decoder before the first audible sample: one granule for the inverse
        // transform to overlap-add against, and enough output for the synthesis filterbank to
        // have filled its window - which is what the 529-sample delay measures.
        //
        // A granule is 576 samples in Layer III whatever the version; MPEG-1 simply puts two of
        // them in a frame and MPEG-2 one. So the warm-up is 1,105 samples either way, and what
        // changes is how many FRAMES that is: one for MPEG-1's 1,152-sample frames, two for
        // MPEG-2's 576.
        //
        // One frame for both was the first attempt and it was measurably wrong for MPEG-2: a
        // 22,050Hz fixture came back with 4 samples differing in one region and 180 in another,
        // by a mean of 1 and 5 out of 32,768. Small enough to be inaudible, which is exactly why
        // it was worth chasing rather than tolerating - the claim here is bit-exactness, and a
        // tolerance would have hidden it permanently.
        extraFrames = cutFrame - at;
        return at;
    }

    private static int WarmUpFrames(int samplesPerFrame) =>
        (Mp3DecoderDelay + Mp3GranuleSamples + samplesPerFrame - 1) / samplesPerFrame;

    /// <summary>
    /// A frame of silence that ends in the bytes of main data the frame after it reaches back for.
    /// </summary>
    private static byte[] BuildCarrier(byte[] file, List<Mp3Frame> frames, int next)
    {
        int wanted = frames[next].MainDataBegin;
        Span<byte> header = file.AsSpan(frames[next].Start, 4);
        byte[] carrier = SilentFrame(header, 0, wanted, out int dataStart);

        int end = carrier.Length;
        for (int i = next - 1; i >= 0 && wanted > 0; i--)
        {
            int take = Math.Min(wanted, frames[i].MainDataCapacity);
            file.AsSpan(frames[i].Start + frames[i].Length - take, take).CopyTo(carrier.AsSpan(end - take));
            end -= take;
            wanted -= take;
        }

        return end >= dataStart ? carrier : throw new InvalidOperationException("The carrier is too small.");
    }

    /// <summary>
    /// A frame like the one with this header but with nothing to play, at the lowest bitrate from
    /// the given one upwards at which it has room for so many bytes behind its side info.
    /// </summary>
    private static byte[] SilentFrame(ReadOnlySpan<byte> like, int lowestIndex, int room, out int dataStart)
    {
        Span<byte> header = stackalloc byte[4];
        like.CopyTo(header);
        header[1] |= 1;                 // No checksum.
        header[2] &= 0xFD;              // No padding.

        for (int index = Math.Max(1, lowestIndex); index < 15; index++)
        {
            header[2] = (byte)((header[2] & 0x0F) | (index << 4));
            if (!Mp3FrameParser.TryParseHeader(header, out Mp3FrameHeader parsed))
                continue;

            bool mono = parsed.ChannelCount == 1;
            dataStart = 4 + (parsed.Version == MpegVersion.Mpeg1 ? mono ? 17 : 32 : mono ? 9 : 17);
            if (parsed.FrameSize < dataStart + room)
                continue;

            var frame = new byte[parsed.FrameSize];
            header.CopyTo(frame);
            return frame;
        }

        throw new LosslessTrimException($"No MP3 frame of this kind has room for {room} bytes.");
    }

    /// <summary>
    /// Every frame, as the reader a player uses finds them. A walk of its own here agreed with it on
    /// clean files, and on those with junk or stray frames in them counted samples nobody hears.
    /// </summary>
    /// <param name="startPad">How many samples a player leaves out at the start.</param>
    /// <param name="decodedEnd">Where the last sample it plays ends, counted like the frames' own.</param>
    /// <returns>How many samples there are in a frame.</returns>
    private static int MapMp3Frames(byte[] file, List<Mp3Frame> frames, out int startPad, out long decodedEnd)
    {
        using var stream = new MemoryStream(file, writable: false);
        using var demuxer = new MpegAudioDemuxer(stream);

        if (!demuxer.Parse())
            throw new LosslessTrimException("No MPEG audio frame was found, so this is not an MP3 whatever its name says.");

        if (demuxer.Layer != MpegLayer.Layer3)
        {
            throw new LosslessTrimException(
                $"The sound is {demuxer.Layer}. What a cut relies on belongs to Layer III, so another " +
                "layer would need a mechanism of its own.");
        }

        startPad = demuxer.StartSkipSamples;
        decodedEnd = 0;
        int samplesPerFrame = 0;

        while (demuxer.ReadFrame() is { } packet)
        {
            ReadOnlySpan<byte> data = packet.Data.Span;
            int start = (int)demuxer.Position - data.Length;

            if (data.Length < 4 || !Mp3FrameParser.TryParseHeader(data[..4], out Mp3FrameHeader header)
                || !data[..4].SequenceEqual(file.AsSpan(start, 4)))
            {
                throw new LosslessTrimException($"The frame before byte {demuxer.Position} is not where it was read from.");
            }

            if (samplesPerFrame == 0)
                samplesPerFrame = header.SamplesPerFrame;
            if (header.SamplesPerFrame != samplesPerFrame)
            {
                throw new LosslessTrimException(
                    $"The frame at byte {start} carries {header.SamplesPerFrame} samples and the first carries " +
                    $"{samplesPerFrame}. A single delay and padding pair cannot describe a file whose frames change length.");
            }

            bool isMpeg1 = header.Version == MpegVersion.Mpeg1;
            int sideInfo = header.HeaderSize + (isMpeg1 ? header.ChannelCount == 1 ? 17 : 32 : header.ChannelCount == 1 ? 9 : 17);

            // main_data_begin: the first nine bits of the side info in MPEG-1, eight in MPEG-2.
            int at = header.HeaderSize;
            int mainDataBegin = data.Length < sideInfo ? 0 : isMpeg1 ? (data[at] << 1) | (data[at + 1] >> 7) : data[at];

            frames.Add(new Mp3Frame
            {
                Start = start,
                Length = header.FrameSize,
                FirstSample = decodedEnd,
                MainDataBegin = mainDataBegin,
                MainDataCapacity = Math.Max(0, header.FrameSize - sideInfo),
            });
            decodedEnd += samplesPerFrame - packet.EndTrimSamples;
        }

        // The padding at the end can be longer than a frame, and then the last one has nothing heard in it.
        while (frames.Count > 1 && frames[^1].FirstSample >= decodedEnd)
            frames.RemoveAt(frames.Count - 1);

        return frames.Count > 0
            ? samplesPerFrame
            : throw new LosslessTrimException("There are no MPEG audio frames after the tags, so there is nothing to cut.");
    }

    /// <summary>
    /// Builds the output's Xing/Info frame: the frame count, the byte count, and the delay and
    /// padding that make the cut sample-exact.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A FRESH FRAME RATHER THAN THE ORIGINAL ONE PATCHED. Every field in a Xing header describes
    /// the whole file - how many frames, how many bytes, and a hundred-entry seek table - so
    /// after a cut not one of them is still true. Patching two fields and leaving the seek table
    /// pointing into a file that is now shorter produces a header that is worse than none.
    /// </para>
    /// <para>
    /// THE FRAME'S OWN HEADER IS THAT OF THE FIRST FRAME BEING KEPT, without a checksum and at the
    /// first bitrate with room for the tag. With a checksum the tag would be two bytes further on,
    /// where no reader looks.
    /// </para>
    /// <para>
    /// THE ENCODER STRING MUST BE ONE OF THREE. ffmpeg, and this project's own reader, only
    /// believe the delay and padding when the nine-byte version string starts with "LAME",
    /// "Lavf" or "Lavc" - a tag from anything else may carry 24 bits of something that is not a
    /// pair of paddings. "Lavf" is written here, which is the truth: libavformat's writer is what
    /// this field's layout was translated from.
    /// </para>
    /// </remarks>
    private static byte[] BuildInfoFrame(byte[] file, List<Mp3Frame> frames, int firstFrame,
                                         int lastFrame, int startPad, int endPad, int carrierLength)
    {
        int audioFrames = lastFrame - firstFrame + 1 + (carrierLength > 0 ? 1 : 0);

        long audioBytes = carrierLength;
        for (int i = firstFrame; i <= lastFrame; i++)
            audioBytes += frames[i].Length;

        // 4 tag + 4 flags + 4 frames + 4 bytes + 100 toc, then the LAME extension up to and
        // including the three delay bytes.
        const int LameExtensionToDelays = 9 + 1 + 1 + 4 + 2 + 2 + 1 + 1 + 3;
        ReadOnlySpan<byte> like = file.AsSpan(frames[firstFrame].Start, 4);
        byte[] frame = SilentFrame(like, like[2] >> 4, 4 + 4 + 4 + 4 + 100 + LameExtensionToDelays, out int tagAt);
        int frameLength = frame.Length;

        int at = tagAt;

        // "Info" rather than "Xing" when every kept frame is the same size, which is what the
        // two spellings mean: Xing says the bitrate varies, Info says it does not. Reporting the
        // wrong one does not break a decoder but it does make a player's seek bar guess.
        bool constantBitrate = carrierLength == 0 || Math.Abs(carrierLength - frames[firstFrame].Length) <= 1;
        for (int i = firstFrame; i <= lastFrame && constantBitrate; i++)
            constantBitrate = Math.Abs(frames[i].Length - frames[firstFrame].Length) <= 1;

        (constantBitrate ? "Info"u8 : "Xing"u8).CopyTo(frame.AsSpan(at));
        at += 4;

        const uint FlagFrames = 0x01;
        const uint FlagSize = 0x02;
        const uint FlagToc = 0x04;

        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(at),
                                              FlagFrames | FlagSize | FlagToc);
        at += 4;

        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(at), (uint)audioFrames);
        at += 4;

        // The byte count includes this frame, which is what makes it the size of the file's audio
        // rather than the size of its audio frames.
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(at), (uint)(audioBytes + frameLength));
        at += 4;

        {
            // A hundred entries, each the byte offset of the frame at that hundredth of the
            // duration scaled to 0-255. Built from the real frame sizes rather than assumed
            // constant, so it is usable on a variable-bitrate cut.
            long total = audioBytes + frameLength;
            for (int i = 0; i < 100; i++)
            {
                long targetFrame = (long)audioFrames * i / 100;
                long offset = frameLength;

                if (carrierLength > 0 && targetFrame > 0)
                {
                    offset += carrierLength;
                    targetFrame--;
                }

                for (long f = 0; f < targetFrame; f++)
                    offset += frames[firstFrame + (int)f].Length;

                frame[at + i] = (byte)Math.Clamp(offset * 256 / Math.Max(1, total), 0, 255);
            }

            at += 100;
        }

        // The LAME extension. Only the encoder string and the two paddings carry meaning here;
        // every other field is left zero, which is what a writer that does not measure them
        // should say rather than inventing plausible values.
        "Lavf"u8.CopyTo(frame.AsSpan(at));
        at += 9;        // the nine-byte version string, of which four are the magic
        at += 1;        // Info Tag revision and VBR method
        at += 1;        // lowpass filter value
        at += 4;        // ReplayGain peak
        at += 2;        // radio ReplayGain
        at += 2;        // audiophile ReplayGain
        at += 1;        // encoding flags and ATH type
        at += 1;        // ABR or minimal bitrate

        uint delays = ((uint)startPad << 12) | (uint)endPad;
        frame[at] = (byte)(delays >> 16);
        frame[at + 1] = (byte)(delays >> 8);
        frame[at + 2] = (byte)delays;

        return frame;
    }

    // =============================================================================================
    // M4A: copy whole AAC or ALAC frames and write an edit list
    // =============================================================================================

    /// <summary>
    /// Cuts an MP4 audio track by copying whole coded frames and writing an edit list.
    /// </summary>
    /// <remarks>
    /// <para>
    /// MP4 IS THE ONE CONTAINER THAT HAS A NATIVE WAY TO SAY THIS. An edit list entry carries a
    /// <c>media_time</c> and a <c>segment_duration</c>: "start presenting this track at media
    /// sample N and present for M samples". That is exactly a trim, expressed in the format
    /// rather than worked around, and it is already how every AAC file in existence hides its
    /// encoder priming - so every reader honours it, having had to since 2003.
    /// </para>
    /// <para>
    /// So no audio is re-encoded and no frame is cut: the frames covering the region are copied
    /// byte for byte, the frames needed to decode them are copied too, and the edit list says
    /// which samples of the result are the audio.
    /// </para>
    /// <para>
    /// ONE EXTRA FRAME AT THE FRONT, FOR THE SAME REASON AS MP3'S. AAC's inverse transform
    /// overlap-adds each frame with the one before it, so the first frame after a cut has no
    /// predecessor to overlap with and decodes wrong. There is no bit reservoir to walk back
    /// over - an AAC frame carries its own data - so one frame is the whole requirement, and
    /// unlike MP3 the delay that skips it has no twelve-bit ceiling: <c>media_time</c> is 32 or
    /// 64 bits wide, which is why the low-bitrate refusal the MP3 path needs has no counterpart
    /// here.
    /// </para>
    /// <para>
    /// THE SOURCE'S OWN EDIT LIST IS PART OF THE QUESTION, NOT A DETAIL. A request for sample 0
    /// means the first sample a player presents, and for an AAC file that is already 1,024 or
    /// 2,112 samples into the first frame. <c>Mp4Track.SkipSamples</c> is what the demuxer
    /// computed from the file's own edit list, and every offset here is counted on top of it.
    /// Ignoring it would put every cut one frame early on every file ffmpeg or iTunes wrote.
    /// </para>
    /// </remarks>
    private static Cut PlanMp4(string source, LosslessTrimRequest request)
    {
        using FileStream input = OpenShared(source);
        using var demuxer = new Mp4Demuxer(input);

        if (!demuxer.Initialize())
        {
            throw new LosslessTrimException(
                $"'{source}' could not be parsed as an MP4, so there is nothing to cut.");
        }

        Mp4Track? found = null;
        foreach (Mp4Track candidate in demuxer.Tracks)
        {
            if (candidate.TrackType == Mp4TrackType.Audio)
            {
                found = candidate;
                break;
            }
        }

        if (found is not Mp4Track audio)
        {
            throw new LosslessTrimException(
                $"'{source}' has no audio track. Cutting a video track losslessly is a different " +
                "problem - the region has to start on a keyframe or the frames that depend on " +
                "earlier ones decode to nothing - and is not this method.");
        }

        if (audio.CodecPrivate is not { Length: > 0 })
        {
            throw new LosslessTrimException(
                $"The audio track of '{source}' carries no codec configuration. A sample entry " +
                "without one names a codec and says nothing about how to decode it, so a copy " +
                "of its frames would be unplayable.");
        }

        string codec = audio.GetCodecName() ?? "";
        if (codec is not ("aac" or "alac"))
            throw new LosslessTrimException($"The sound in this file is {codec}, and in an MP4 only AAC and ALAC are cut here.");

        // An HE-AAC track may be timed at half the rate it plays at, and samples are counted here
        // as they are played.
        int scale = 1, rate = (int)audio.Timescale;
        if (codec == "aac")
        {
            AudioSamplesResult probe = AudioSamples.ReadAsync(source, 0, 1).GetAwaiter().GetResult();
            if (probe.Count == 0)
                throw new LosslessTrimException($"The sound cannot be decoded: {probe.Reason}");
            rate = probe.SampleRate;
        }
        else if (audio.AudioSampleRate > 0)
        {
            rate = (int)audio.AudioSampleRate;
        }

        if (audio.Timescale == 0 || rate % audio.Timescale != 0)
        {
            throw new LosslessTrimException(
                $"The file counts time in units of 1/{audio.Timescale} s and plays at {rate} Hz, so it cannot say where every sample is.");
        }
        scale = rate / (int)audio.Timescale;

        // Every coded frame, with the sample count taken from the DECODE TIMESTAMPS rather than
        // assumed to be 1024. AAC-LC is 1024 and HE-AAC is 2048, the last frame of a track can
        // be shorter, and a file with an stts that says otherwise means it.
        var packets = new List<(long Position, int Size, int Samples)>();
        var starts = new List<long>();
        long cumulative = 0;
        Mp4Packet previous = default;
        bool havePrevious = false;

        while (demuxer.ReadTrackSample(audio, out Mp4Packet packet))
        {
            if (havePrevious)
            {
                // THE PACKET'S TIMESTAMP IS IN TimeSpan TICKS, NOT IN SAMPLES, and taking it for
                // samples is a factor of 227 at 44,100Hz: one 1,024-sample AAC frame is 232,199
                // ticks. Every frame index came out as 0 or 1 and the writer was handed sample
                // counts in the hundreds of thousands.
                //
                // Converted back with rounding rather than truncation, because the trip out was
                // itself a rounding: 1,024 samples at 44,100Hz is 232,199.546 ticks, and
                // truncating the return journey gives 1,023. Over a single frame's delta the
                // numbers are small enough that rounding recovers the exact count.
                int samples = (int)Math.Round(
                    (packet.DecodeTimeTicks - previous.DecodeTimeTicks)
                    * audio.Timescale / (double)TimeSpan.TicksPerSecond);

                if (samples <= 0)
                {
                    throw new LosslessTrimException(
                        $"Two frames of '{source}' are {samples} samples apart according to the " +
                        "decode timestamps. The sample table cannot be walked, so nothing here " +
                        "can be trusted.");
                }

                samples *= scale;
                packets.Add((previous.PayloadPosition, previous.PayloadSize, samples));
                starts.Add(cumulative);
                cumulative += samples;
            }

            previous = packet;
            havePrevious = true;
        }

        if (!havePrevious)
        {
            throw new LosslessTrimException(
                $"The audio track of '{source}' holds no frames.");
        }

        // The last frame, whose length the timestamps cannot give because there is no frame after
        // it: as much of it as the file presents.
        int lastLength = previous.KeepUnits > 0 ? (int)previous.KeepUnits * scale
                       : packets.Count > 0 ? packets[^1].Samples
                       : (int)Math.Max(1, (long)audio.MediaDuration * scale);
        packets.Add((previous.PayloadPosition, previous.PayloadSize, lastLength));
        starts.Add(cumulative);
        cumulative += lastLength;

        long priming = Math.Max(0, audio.SkipSamples) * scale;
        long mediaStart = request.StartSample + priming;

        if (mediaStart >= cumulative)
        {
            throw new LosslessTrimException(
                $"The start sample {request.StartSample} is past the end of the audio in " +
                $"'{source}', which presents {Math.Max(0, cumulative - priming)} samples.");
        }

        int cutFrame = FrameContaining(starts, packets, mediaStart);

        // The overlap frame. One, because an AAC frame carries its own data; none for ALAC, whose
        // frames have nothing to do with each other. HE-AAC rebuilds its upper half from settings
        // that are only sent now and then, so there it is just under a second: a reader looks no further back than that.
        int warmUp = codec == "alac" ? 0
                   : packets[cutFrame].Samples > 1024 ? (rate / packets[cutFrame].Samples) - 1
                   : Mp4WarmUpFrames;
        int firstFrame = Math.Max(0, cutFrame - warmUp);
        int extraFrames = cutFrame - firstFrame;

        long newDelay = mediaStart - starts[firstFrame];

        long sourcePresentable = Math.Max(0, cumulative - priming);
        long wanted = request.EndSample - request.StartSample;
        long presented = Math.Min(wanted, sourcePresentable - request.StartSample);

        if (presented <= 0)
        {
            throw new LosslessTrimException(
                $"The region {request.StartSample} to {request.EndSample} is entirely past the " +
                $"end of the audio, which presents {sourcePresentable} samples.");
        }

        // A REGION SHORTER THAN ONE CODED FRAME IS REFUSED, for the same reason as in the MP3
        // path and with the same measurement behind it: the container states the right length and
        // ffmpeg's decoder produces NOTHING. A 100-sample region out of a 1,024-sample frame came
        // back as a file whose edit list said 100 samples and whose raw decode was empty, while
        // the same cut one frame long decoded correctly. Writing a file that every player may or
        // may not render is worse than declining to write it.
        int cutFrameSamples = packets[cutFrame].Samples;

        if (presented < cutFrameSamples)
        {
            throw new LosslessTrimException(
                $"A region of {presented} samples is shorter than one coded frame " +
                $"({cutFrameSamples} samples). MP4 expresses the cut in an edit list, which " +
                "states the length correctly, but a decoder handed a start skip and an end " +
                "duration inside the same frame produces no audio at all - measured on ffmpeg, " +
                $"which returned an empty decode. Ask for at least {cutFrameSamples} samples, or " +
                "cut this region by re-encoding.");
        }

        int lastFrame = FrameContaining(starts, packets, mediaStart + presented - 1);

        // Everything the file says about itself, not what a list of known fields has room for.
        byte[]? userData = UserDataAfterCut(input, demuxer.Chapters,
                                            request.StartSample / (double)rate, presented / (double)rate);
        List<(long Position, int Size, int Samples)> copied = packets.GetRange(firstFrame, lastFrame - firstFrame + 1);
        byte[] configuration = audio.CodecPrivate;
        int channels = Math.Max(1, audio.AudioChannels);

        return new(new LosslessTrimResult("mp4-edit-list", request.StartSample, request.EndSample,
                                          presented, copied.Count, extraFrames, (int)newDelay, EndPaddingSamples: 0),
            output =>
            {
                using FileStream coded = OpenShared(source);
                var writer = new Mp4AudioWriter(output, new Mp4AudioTrack
                {
                    // "mp4a" and an esds built from the source's own AudioSpecificConfig, so the
                    // output declares the same decoder setup the frames were encoded for. The
                    // average bitrate is computed from what actually gets written, which is what
                    // ffmpeg's muxer does and what makes the box honest about the new file.
                    // THE SOURCE'S OWN esds, COPIED RATHER THAN REBUILT. The demuxer hands over
                    // the whole box payload - version and flags, the ES descriptor, the decoder
                    // configuration and the AudioSpecificConfig inside it - and copying that is
                    // both less code and more faithful than taking the AudioSpecificConfig out
                    // and building a new descriptor around it. The frames being copied were
                    // encoded against exactly this configuration.
                    //
                    // It needs its eight-byte box header put back, because the writer appends
                    // this verbatim inside the sample entry and the demuxer stripped the header
                    // when it read the box. Rebuilding it instead produced a file whose decoder
                    // would not open at all: CodecPrivate for an MP4 AAC track is the esds
                    // payload, NOT the bare AudioSpecificConfig that Mp4Esds.Build expects, and
                    // handing a 46-byte descriptor to a function that wanted a 5-byte config
                    // produced a descriptor wrapped in a descriptor.
                    SampleEntryType = codec == "alac" ? "alac" : "mp4a",
                    CodecConfiguration = BoxAround(codec == "alac" ? "alac" : "esds", configuration),

                    EncoderDelaySamples = (int)newDelay,
                    PresentedSamples = presented,

                    SampleRate = rate,
                    Channels = channels,
                    VerbatimUdta = userData,
                });

                writer.StartAsync().GetAwaiter().GetResult();
                foreach ((long position, int size, int samples) in copied)
                    writer.WriteSampleAsync(ReadAt(coded, position, size), samples).GetAwaiter().GetResult();
                writer.FinishAsync().GetAwaiter().GetResult();
            },
            codec == "aac" ? copied.ConvertAll(p => (p.Position, p.Size)) : null);
    }

    /// <summary>A payload with its four-byte size and four-character type put back in front.</summary>
    private static byte[] BoxAround(string type, byte[] payload)
    {
        var box = new byte[8 + payload.Length];
        BinaryPrimitives.WriteInt32BigEndian(box, box.Length);
        Encoding.ASCII.GetBytes(type).CopyTo(box, 4);
        payload.CopyTo(box, 8);
        return box;
    }

    /// <summary>The index of the frame containing a media sample.</summary>
    private static int FrameContaining(List<long> starts,
                                       List<(long Position, int Size, int Samples)> packets,
                                       long sample)
    {
        // A binary search rather than a walk, because an audiobook chapter is 1.8 million frames
        // and this is called three times per cut.
        int low = 0;
        int high = starts.Count - 1;

        while (low < high)
        {
            int middle = (low + high + 1) / 2;

            if (starts[middle] <= sample)
                low = middle;
            else
                high = middle - 1;
        }

        return low;
    }

    /// <summary>
    /// Interleaved float samples as the integer PCM bytes the encoders take.
    /// </summary>
    /// <remarks>
    /// Through <see cref="AudioResampling.SampleConverter"/> rather than a multiply written here,
    /// because that is the one place in this tree whose rounding is gated against
    /// <c>audioconvert.c</c>. 24-bit is encoded as 32-bit integers, which is what
    /// <see cref="FlacEncoder"/> takes for a 24-bit stream - it reads them as <c>int</c> and
    /// passes <c>FlacSampleFormat.S32</c> with a declared depth of 24.
    /// </remarks>
    private static byte[] PcmBytes(ReadOnlySpan<float> samples, int bits)
    {
        if (bits == 16)
        {
            var shorts = new short[samples.Length];
            AudioResampling.SampleConverter.Float32ToInt16(samples, shorts);
            var bytes = new byte[samples.Length * 2];
            System.Runtime.InteropServices.MemoryMarshal.AsBytes<short>(shorts).CopyTo(bytes);
            return bytes;
        }

        // 24-BIT IS THREE BYTES, NOT FOUR, AND THIS FILE ALREADY HAD THE WARNING WRITTEN IN IT.
        // AudioConversionPipeline.ToPcmBytes refuses 24-bit outright with the note that "the
        // encoders that take it expect three-byte packing, and handing them four bytes a sample
        // would misalign the whole stream". Handing FlacEncoder four anyway produced a file
        // exactly 4/3 as long as it should be - 58,800 samples where ffmpeg's atrim gave 44,100 -
        // because the encoder divided the byte count by three and read every sample from the
        // wrong offset.
        //
        // The three bytes are the TOP three of the 32-bit value, little-endian, which is what the
        // encoder reassembles: it shifts them back by 8, 16 and 24, so what it reconstructs is
        // the sample with its bottom eight bits dropped - which is a 24-bit sample.
        var ints = new int[samples.Length];
        AudioResampling.SampleConverter.Float32ToInt32(samples, ints);

        var packed = new byte[samples.Length * 3];
        for (int i = 0; i < ints.Length; i++)
        {
            packed[3 * i] = (byte)(ints[i] >> 8);
            packed[3 * i + 1] = (byte)(ints[i] >> 16);
            packed[3 * i + 2] = (byte)(ints[i] >> 24);
        }

        return packed;
    }

    /// <summary>How many bytes of leading ID3v2 tag the file carries, including the header.</summary>
    private static int Id3v2Length(byte[] file)
    {
        if (file.Length < 10 || file[0] != 'I' || file[1] != 'D' || file[2] != '3')
            return 0;

        int size = (file[6] << 21) | (file[7] << 14) | (file[8] << 7) | file[9];

        // The footer is not counted by the size field, which is the trap that makes a reader see
        // "3DI" where it expected a frame header.
        int footer = (file[5] & 0x10) != 0 ? 10 : 0;

        return Math.Min(file.Length, 10 + size + footer);
    }
}
