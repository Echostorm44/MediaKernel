// MediaKernel - MPEG Audio Demuxer (MP3, MP2, MP1)
// Parses raw MPEG audio elementary streams (.mp3, .mp2, .mp1)
// Reference: VLC's demux/mpeg/es.c, ISO/IEC 11172-3, ISO/IEC 13818-3

using System.Buffers;
using System.Buffers.Binary;
using MediaKernel.Core.Codecs.MP3;

namespace MediaKernel.Core.Demuxers;

/// <summary>
/// Result from probing a stream for MPEG audio content.
/// </summary>
public readonly struct MpegAudioProbeResult
{
    /// <summary>Whether valid MPEG audio content was detected.</summary>
    public bool IsMpegAudio { get; init; }
    
    /// <summary>Confidence level 0-100.</summary>
    public int Confidence { get; init; }
    
    /// <summary>MPEG version if detected.</summary>
    public MpegVersion Version { get; init; }
    
    /// <summary>Layer if detected.</summary>
    public MpegLayer Layer { get; init; }
    
    /// <summary>Sample rate in Hz.</summary>
    public int SampleRate { get; init; }
    
    /// <summary>Number of audio channels.</summary>
    public int ChannelCount { get; init; }
    
    /// <summary>Bit rate in kbps.</summary>
    public int BitRate { get; init; }
}

/// <summary>
/// Demuxer for raw MPEG audio elementary streams (MP3, MP2, MP1).
/// Handles ID3v2 tags, Xing/VBRI headers for VBR files, and frame-by-frame parsing.
/// </summary>
public sealed class MpegAudioDemuxer : IDisposable
{
    /// <summary>AVPROBE_SCORE_EXTENSION.</summary>
    internal const int AvprobeScoreExtension = 50;

    /// <summary>PROBE_BUF_MAX.</summary>
    internal const int ProbeBufMax = 1 << 20;

    /// <summary>
    /// mp3_read_probe (libavformat/mp3dec.c): scores the buffer as an MPEG audio elementary
    /// stream. Chains of frames are followed from every offset, so a stream joined mid-frame (a
    /// radio stream) scores on the frames after the first sync; a frame whose body repeats its
    /// own header more than twice is a lookalike and ends the chain.
    /// </summary>
    public static int Mp3ReadProbe(ReadOnlySpan<byte> p)
    {
        int maxFrames, firstFrames = 0;
        int wholeUsed = 0;
        int frames, ret;
        int framesizes, maxFramesizes;
        uint header;
        int buf, buf0, buf2, buf3, end;

        buf0 = 0;
        end = p.Length - sizeof(uint);
        while (buf0 < end && p[buf0] == 0)
            buf0++;

        maxFrames = 0;
        maxFramesizes = 0;
        buf = buf0;

        for (; buf < end; buf = buf2 + 1)
        {
            buf2 = buf;
            for (framesizes = frames = 0; buf2 < end; frames++)
            {
                var h = default(MpaDecodeHeader);
                int headerEmu = 0;
                int available;

                header = BinaryPrimitives.ReadUInt32BigEndian(p[buf2..]);
                ret = MpegAudioDecodeHeader.AvprivMpegaudioDecodeHeader(ref h, header);
                if (ret != 0)
                    break;

                available = Math.Min(h.FrameSize, end - buf2);
                for (buf3 = buf2 + 4; buf3 < buf2 + available; buf3++)
                {
                    uint nextSync = BinaryPrimitives.ReadUInt32BigEndian(p[buf3..]);
                    headerEmu += (nextSync & MpegAudioDecodeHeader.Mp3Mask) == (header & MpegAudioDecodeHeader.Mp3Mask) ? 1 : 0;
                }
                if (headerEmu > 2)
                    break;
                framesizes += h.FrameSize;
                if (available < h.FrameSize)
                {
                    frames++;
                    break;
                }
                buf2 += h.FrameSize;
            }
            maxFrames = Math.Max(maxFrames, frames);
            maxFramesizes = Math.Max(maxFramesizes, framesizes);
            if (buf == buf0)
            {
                firstFrames = frames;
                if (buf2 == end + sizeof(uint))
                    wholeUsed = 1;
            }
        }
        // keep this in sync with ac3 probe, both need to avoid
        // issues with MPEG-files!
        if (firstFrames >= 7) return AvprobeScoreExtension + 1;
        else if (maxFrames > 200 && p.Length < 2 * maxFramesizes) return AvprobeScoreExtension;
        else if (maxFrames >= 4 && p.Length < 2 * maxFramesizes) return AvprobeScoreExtension / 2;
        else if (buf0 < p.Length && Id3v2.Match(p[buf0..]) && 2 * Id3v2.TagLen(p[buf0..]) >= p.Length)
            return p.Length < ProbeBufMax ? AvprobeScoreExtension / 4 : AvprobeScoreExtension - 2;
        else if (firstFrames > 1 && wholeUsed != 0) return 5;
        else if (maxFrames >= 1 && p.Length < 10 * maxFramesizes) return 1;
        else return 0;
        //mpegps_mp3_unrecognized_format.mpg has max_frames=3
    }

    private const int MaxSyncSearchSize = 16384;
    private const int Id3v2HeaderSize = 10;
    
    private readonly Stream _stream;
    private long _streamOffset;  // Offset to first audio frame (after ID3 tags)
    private long _streamLength;
    private Mp3FrameHeader _firstFrameHeader;
    private long _currentPts;
    private long _frameDurationTicks;
    private int _frameCount;
    private long _emittedSamples;
    private bool _isVbr;
    private XingHeader? _xingHeader;
    private long _dataStartPosition;
    private byte[] _readBuffer = new byte[4096];

    // The clock behind _currentPts: samples since _clockBaseTicks, at _clockRate. Zero rate means
    // the next frame starts it.
    private long _clockBaseTicks;
    private long _clockSamples;
    private int _clockRate;

    /// <summary>The header of the last frame handed out, which the next one is held against.</summary>
    private Mp3FrameHeader _currentHeader;

    /// <summary>
    /// Bytes read from the stream and not yet consumed. Only a resynchronisation ever fills it.
    /// </summary>
    /// <remarks>
    /// Resynchronising means reading ahead to see whether a candidate leads anywhere, and the
    /// bytes past the frame it finds have to go somewhere. They used to be given back by moving
    /// the stream's position, which a radio stream cannot do - so on a live source every
    /// resynchronisation threw away whatever it had read past the frame it found.
    /// </remarks>
    private byte[] _ahead = [];
    private int _aheadPos;
    private int _aheadEnd;

    /// <summary>
    /// Times the stream lost its place and found it again, which is what damage looks like here.
    /// </summary>
    /// <remarks>
    /// Public so that a gate can assert the recovery ran, and so that a caller who cares can say
    /// a file is damaged: the recovery is otherwise invisible, and a repair nobody can see is
    /// worse than the fault.
    /// </remarks>
    public int ResyncCount { get; private set; }

    /// <summary>Bytes passed over while resynchronising.</summary>
    public long SkippedBytes { get; private set; }
    private bool _disposed;
    
    /// <summary>MPEG version of the stream.</summary>
    public MpegVersion Version => _firstFrameHeader.Version;
    
    /// <summary>Layer (1, 2, or 3).</summary>
    public MpegLayer Layer => _firstFrameHeader.Layer;
    
    /// <summary>Sample rate in Hz.</summary>
    public int SampleRate => _firstFrameHeader.SampleRate;
    
    /// <summary>Number of audio channels.</summary>
    public int ChannelCount => _firstFrameHeader.ChannelCount;
    
    /// <summary>Bit rate in kbps (0 for VBR).</summary>
    public int BitRate => _isVbr ? 0 : _firstFrameHeader.BitRate;
    
    /// <summary>Whether the stream is variable bit rate.</summary>
    public bool IsVbr => _isVbr;

    // ── Gapless playback: what the LAME tag says to throw away ──
    // FFmpeg's equivalents are AVStream's start_skip_samples, first_discard_sample and
    // last_discard_sample, set in mp3_parse_info_tag. They are surfaced here so the pipeline can
    // consume them and a gate can assert them; nothing trims yet.

    /// <summary>Whether this file carries a LAME encoder delay and padding.</summary>
    public bool HasGaplessInfo => _xingHeader?.HasEncoderDelay == true;

    /// <summary>Encoder priming at the start of the file, in samples per channel.</summary>
    public int EncoderStartPadding => _xingHeader?.StartPad ?? 0;

    /// <summary>Encoder padding at the end of the file, in samples per channel.</summary>
    public int EncoderEndPadding => _xingHeader?.EndPad ?? 0;

    /// <summary>
    /// Samples per channel to discard at the start: the encoder's priming plus the decoder's own
    /// delay.
    /// </summary>
    /// <remarks>
    /// The <c>+ 528 + 1</c> is FFmpeg's, copied rather than derived — it is the MP3 decoder's
    /// filterbank delay plus one, and it is the difference between gapless and a click. For a
    /// LAME file with the usual 576 of priming this is 1105, which is what ffprobe reports as
    /// <c>start_pts</c> once scaled into the stream time base.
    /// </remarks>
    public int StartSkipSamples => HasGaplessInfo ? EncoderStartPadding + 528 + 1 : 0;

    /// <summary>
    /// First sample per channel to discard at the end, or 0 when the file does not say.
    /// </summary>
    /// <remarks>
    /// FFmpeg: <c>-end_pad + 528 + 1 + frames * spf</c>. The negative end padding is deliberate —
    /// the discard point is that far back from the total the frame count implies.
    /// </remarks>
    public long FirstDiscardSample =>
        HasGaplessInfo && _xingHeader!.Value.TotalFrames > 0
            ? -EncoderEndPadding + 528 + 1 + (long)_xingHeader.Value.TotalFrames * _firstFrameHeader.SamplesPerFrame
            : 0;

    /// <summary>Last sample per channel the file contains, or 0 when the file does not say.</summary>
    public long LastDiscardSample =>
        HasGaplessInfo && _xingHeader!.Value.TotalFrames > 0
            ? (long)_xingHeader.Value.TotalFrames * _firstFrameHeader.SamplesPerFrame
            : 0;


    /// <summary>Duration of the stream.</summary>
    public TimeSpan Duration { get; private set; }

    /// <summary>
    /// Whether <see cref="Duration"/> was estimated rather than counted.
    /// </summary>
    /// <remarks>
    /// <para>
    /// TRUE FOR ONE FILE SHAPE ONLY: an MP3 with no Xing and no VBRI header whose bitrate actually
    /// varies, large enough that counting its frames would mean reading the whole file. Everything
    /// else is exact and free - a Xing header states the frame count, and a constant-bitrate file
    /// is answered by arithmetic on its first frame, which for that shape is not an approximation.
    /// </para>
    /// <para>
    /// IT IS NOT A CONFIDENCE FLAG, it is a request to ask again later. The estimate is sampled
    /// from windows across the file and has a measured worst case of a few percent, which is fine
    /// for a catalogue row and not fine for a seek bar; anything that reads every sample anyway
    /// gets the exact length from <c>DecodeProgress.AudioSamplesDecoded</c> and should replace the
    /// estimate with it.
    /// </para>
    /// <para>
    /// Set <see cref="CountFramesWhenUndeclared"/> to get the exact answer up front instead, at
    /// the cost of reading the file.
    /// </para>
    /// </remarks>
    public bool DurationIsEstimated { get; private set; }

    /// <summary>
    /// Count every frame for a file that declares no duration, rather than estimating.
    /// </summary>
    /// <remarks>
    /// False by default, which is a change: this demuxer used to always count. Measured over the
    /// first 200 files of the user's music library, 16 of them - 8% - had no declared duration and
    /// read 9.8 to 14.9 MB each at 38 to 56 ms, against 114 KB and 0.3 ms for a file that declares
    /// its length. A scan is the caller that cannot pay that and does not need to; a transcode or
    /// a loudness pass reads the file regardless and can set this, though it gets the exact count
    /// out of the decode for nothing anyway.
    /// </remarks>
    public bool CountFramesWhenUndeclared { get; set; }
    
    /// <summary>Codec identifier (mp1, mp2, mp3).</summary>
    public string Codec => GetCodecId(_firstFrameHeader);
    
    /// <summary>Creates a new MPEG audio demuxer.</summary>
    /// <param name="stream">Source stream containing raw MPEG audio data.</param>
    public MpegAudioDemuxer(Stream stream)
    {
        _stream = stream ?? throw new ArgumentNullException(nameof(stream));
    }
    
    /// <summary>
    /// Probes a stream to check if it contains valid MPEG audio data.
    /// </summary>
    /// <param name="stream">Stream to probe (position will be reset).</param>
    /// <returns>Probe result with detection info.</returns>
    public static MpegAudioProbeResult Probe(Stream stream)
    {
        if (!stream.CanSeek)
            return new MpegAudioProbeResult { IsMpegAudio = false };
        
        long startPosition = stream.Position;
        
        try
        {
            // Deliberately not derived from stream.Length: a live stream reports no length,
            // and Read simply returns fewer bytes when the source has fewer to give.
            int probeSize = MaxSyncSearchSize;
            if (probeSize < 4)
                return new MpegAudioProbeResult { IsMpegAudio = false };
            
            byte[] buffer = new byte[probeSize];
            int bytesRead = stream.ReadAtLeast(buffer.AsSpan(0, probeSize), probeSize, throwOnEndOfStream: false);
            if (bytesRead < 4)
                return new MpegAudioProbeResult { IsMpegAudio = false };
            
            var data = buffer.AsSpan(0, bytesRead);
            
            // Skip ID3v2 tag if present
            int offset = SkipId3v2Tag(data);
            if (offset >= bytesRead)
                return new MpegAudioProbeResult { IsMpegAudio = false };
            
            // Try to find valid MPEG audio sync
            int syncOffset = Mp3FrameParser.FindSyncWord(data[offset..]);
            if (syncOffset < 0)
                return new MpegAudioProbeResult { IsMpegAudio = false };
            
            offset += syncOffset;
            
            // Try to parse first frame
            if (!Mp3FrameParser.TryParseHeader(data[offset..], out var header))
                return new MpegAudioProbeResult { IsMpegAudio = false };
            
            int confidence = 60;
            
            // Verify by checking next frame
            int nextFrameOffset = offset + header.FrameSize;
            if (nextFrameOffset + 4 <= bytesRead)
            {
                if (Mp3FrameParser.TryParseHeader(data[nextFrameOffset..], out var nextHeader))
                {
                    // Headers should be consistent (same sample rate and channels)
                    if (nextHeader.SampleRate == header.SampleRate &&
                        nextHeader.ChannelCount == header.ChannelCount)
                    {
                        confidence = 90;
                    }
                }
            }
            
            return new MpegAudioProbeResult
            {
                IsMpegAudio = true,
                Confidence = confidence,
                Version = header.Version,
                Layer = header.Layer,
                SampleRate = header.SampleRate,
                ChannelCount = header.ChannelCount,
                BitRate = header.BitRate
            };
        }
        finally
        {
            stream.Position = startPosition;
        }
    }
    
    /// <summary>
    /// Parses stream headers and prepares for frame extraction.
    /// </summary>
    /// <returns>True if valid MPEG audio was found.</returns>
    public bool Parse()
    {
        _streamLength = _stream.CanSeek ? _stream.Length : 0;
        
        var buffer = ArrayPool<byte>.Shared.Rent(MaxSyncSearchSize);
        try
        {
            int bytesRead = _stream.ReadAtLeast(buffer.AsSpan(0, MaxSyncSearchSize), MaxSyncSearchSize, throwOnEndOfStream: false);
            if (bytesRead < 4)
                return false;
            
            var data = buffer.AsSpan(0, bytesRead);
            
            // Skip ID3v2 tag if present. The tag routinely runs past this buffer - embedded cover
            // art alone is often hundreds of kilobytes - so re-read from just beyond it instead of
            // indexing into a span that ends long before the audio starts.
            int tagSize = SkipId3v2Tag(data);

            // Nothing a tag says of itself makes it longer than the file. What follows is looked
            // through for frames instead, and only a run of them will do.
            bool notATag = _streamLength > 0 && tagSize >= _streamLength;
            if (notATag)
                tagSize = 0;

            long bufferBase = 0;
            if (tagSize > 0)
            {
                if (_stream.CanSeek)
                {
                    _stream.Position = tagSize;
                }
                else if (!SkipForward(tagSize - bytesRead))
                {
                    return false;
                }

                bytesRead = _stream.ReadAtLeast(buffer.AsSpan(0, MaxSyncSearchSize), MaxSyncSearchSize, throwOnEndOfStream: false);
                if (bytesRead < 4)
                    return false;
                data = buffer.AsSpan(0, bytesRead);
                bufferBase = tagSize;
            }

            int offset = 0;
            _streamOffset = tagSize;

            // THE FIRST FRAME IS FOUND BY CHAINING, NOT BY A SYNC WORD, AND THE DIFFERENCE WAS
            // WORTH 18x ON REAL FILES.
            //
            // Eleven set bits occur constantly inside compressed audio and inside the tail of an
            // ID3v2 tag, so the first sync word after the tag is frequently not a frame. This used
            // to take it anyway, and every figure derived from the first frame header - sample
            // rate, samples per frame, bitrate, and therefore the DURATION - came from a misparse.
            //
            // Measured against ffprobe on the user's own music library, where 15 of the first 200
            // files were affected:
            //
            //     Steve Winwood - Roll With It.mp3        23.0s reported, 318.0s real  (13.8x)
            //     The Police - Wrapped Around Your Fin..  23.0s reported, 311.2s real  (13.5x)
            //     Starship - Sara.mp3                     15.8s reported, 289.6s real  (18.3x)
            //     Pat Benatar - Love Is A Battlefield     75.1s reported, 248.4s real   (3.3x)
            //
            // All four are ordinary 44.1 kHz MP3s; the false header claimed 16000, 32000 and
            // 48000 Hz, and in one case a samples-per-frame of 1152 at 16 kHz, which no MPEG audio
            // layer has. An impossible pair like that is the signature.
            //
            // It hid because TestMedia contains no file of this shape - a large ID3v2 tag whose
            // tail happens to produce a false sync - so the duration comparison against ffprobe
            // passed on 354 files while 7.5% of the real library was wrong. A corpus proves
            // existence and never limits.
            //
            // THE FALLBACK IS DELIBERATE. A file with only one or two frames cannot chain, and
            // refusing it would turn a wrong duration into no playback at all, so an unvalidated
            // sync word is still accepted when nothing better exists.
            int syncOffset = FindChainedStart(data, expectedSampleRate: 0, framesToChain: 3);

            if (syncOffset < 0 && !notATag)
                syncOffset = Mp3FrameParser.FindSyncWord(data);

            if (syncOffset < 0)
                return false;

            offset += syncOffset;
            _dataStartPosition = bufferBase + offset;
            
            // Parse first frame header
            if (!Mp3FrameParser.TryParseHeader(data[offset..], out _firstFrameHeader))
                return false;
            
            // Calculate frame duration
            _frameDurationTicks = TimeSpan.TicksPerSecond * _firstFrameHeader.SamplesPerFrame / _firstFrameHeader.SampleRate;
            
            // Check for Xing/VBRI header in first frame
            _xingHeader = ParseXingHeader(
                data.Slice(offset, Math.Min(_firstFrameHeader.FrameSize, bytesRead - offset)),
                _firstFrameHeader);
            if (_xingHeader.HasValue)
            {
                _isVbr = true;
                // Skip past the Xing/Info header frame — it's metadata, not audio.
                // FFmpeg's mp3 demuxer (mp3dec.c) also skips this frame.
                _dataStartPosition += _firstFrameHeader.FrameSize;
            }
            
            // Estimate duration
            EstimateDuration();
            
            // Reset to data start (after Xing frame if present)
            if (_stream.CanSeek)
            {
                _stream.Position = _dataStartPosition;
            }
            
            _currentPts = 0;
            _frameCount = 0;
            _emittedSamples = 0;
            _clockRate = 0;
            _currentHeader = _firstFrameHeader;
            _aheadPos = _aheadEnd = 0;

            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
    
    /// <summary>
    /// Reads the next audio frame from the stream.
    /// </summary>
    /// <returns>The demuxer packet containing frame data, or null at end of stream.</returns>
    public DemuxerPacket? ReadFrame()
    {
        // ReadAtLeast, not Read: a socket returns short reads at any point, and treating one
        // as end of stream truncated a live stream at the first metadata boundary.
        if (ReadFully(_readBuffer.AsSpan(0, 4)) < 4)
            return null;

        // A HEADER THAT DOES NOT PARSE IS DAMAGE, NOT THE END OF THE FILE. This returned null for
        // one, and a null here is end of stream: "The Plaza Of Execution" in the real library has
        // 834 stray bytes at 1:53 and stopped there, 1:53 into an 8:28 track, with nothing
        // reported. ffmpeg plays all of it.
        //
        // Nor is a header that parses always a header. One that disagrees with the stream about
        // version, layer or sample rate - the C's SAME_HEADER_MASK - is either a false sync or
        // a genuine change of format in a concatenated file, and the chain test tells them apart.
        if (!Mp3FrameParser.TryParseHeader(_readBuffer.AsSpan(0, 4), out var header)
            || header.FrameSize <= 4
            || !SameStream(header, _currentHeader))
        {
            if (!Resynchronise(out header))
                return null;
        }

        _currentHeader = header;

        if (_readBuffer.Length < header.FrameSize)
            Array.Resize(ref _readBuffer, header.FrameSize);

        int frameSize = header.FrameSize;
        int body = ReadFully(_readBuffer.AsSpan(4, frameSize - 4));
        if (body < frameSize - 4)
        {
            // END OF STREAM INSIDE THE LAST FRAME, and the frame still goes out. FFmpeg
            // reaches the same place by a different route: mp3_read_packet does not parse
            // frames at all, it hands fixed-size chunks to ff_mpegaudio_parse, and at the
            // flush call (buf_size == 0) ff_combine_frame turns END_NOT_FOUND into
            // "ends here" and emits whatever it has accumulated. So a truncated final
            // frame is decoded, not dropped.
            //
            // This returned null, which cost the last frame of every MP3 whose final frame
            // is short - and that is most of them, since an encoder stops where the audio
            // does. Audio-MP3-reservoir.mp3 is 53 bytes short of its 60th frame: ffmpeg
            // decodes 60 frames of it and this demuxer produced 59. Nothing noticed,
            // because fate-mp3 compares what both decoders produce for the frames they
            // agree exist. It matters for the radio recorder, where every track's last
            // frame is this case.
            if (body <= 0)
                return null;

            // The rest of the frame is absent, not zero. Clearing it keeps the decoder
            // reading a defined value rather than the previous frame's bytes, which is
            // what AV_INPUT_BUFFER_PADDING_SIZE does for the C.
            _readBuffer.AsSpan(4 + body, frameSize - 4 - body).Clear();
            frameSize = 4 + body;
        }

        // The frame goes out as a window onto the read buffer rather than a copy: see the
        // lifetime note on DemuxerPacket.Data. The copy cost about a kilobyte of garbage per
        // packet, which over an hour of playback is a great deal of collector work for a
        // buffer nothing holds past the next read.
        var frameData = _readBuffer.AsMemory(0, frameSize);
        
        // FROM THE SAMPLE COUNT, NOT BY ADDING UP TICKS. One 44.1 kHz frame is 261,224.49 ticks,
        // so accumulating the truncated figure loses half a tick a frame - nothing at all until
        // the file is long, and 4.9 ms, 216 samples, by 43 minutes in. The pipeline's audio clock
        // follows these, so every seek deep into a long file landed that far out.
        if (header.SampleRate != _clockRate)
        {
            _clockBaseTicks = _currentPts;
            _clockSamples = 0;
            _clockRate = header.SampleRate;
        }

        long pts = _currentPts;
        _clockSamples += header.SamplesPerFrame;
        _currentPts = _clockBaseTicks + _clockSamples * TimeSpan.TicksPerSecond / _clockRate;
        long duration = _currentPts - pts;
        _frameCount++;

        // The end of the audio, when the LAME tag states it. A frame decodes whole, so the last
        // one yields more audio than the file holds, and only the tag knows how much: the same
        // problem CAF solves with its 'pakt' chunk, solved through the same field. Counting here
        // rather than deriving it from the frame index because a truncated final frame still
        // goes out (see the end-of-stream note above) and the count must follow what was emitted.
        long frameEndSample = _emittedSamples + header.SamplesPerFrame;
        int endTrim = 0;
        long lastSample = LastDiscardSample;

        // BOTH ENDS OF THE RANGE, as demux.c tests them: `end_sample >= first_discard_sample &&
        // sample < last_discard_sample`. Without the second half, a file holding more frames than
        // its tag counted - which a file with damage spliced into it does - had every frame past
        // the count thrown away as padding, when it is audio.
        if (lastSample > 0 && frameEndSample > FirstDiscardSample && _emittedSamples < lastSample)
        {
            // Samples of this frame at or past the discard point. Clamped to the frame, because
            // a file whose tag disagrees with its frame count must not ask for a negative trim
            // or for more than the frame holds.
            long keep = Math.Max(0, FirstDiscardSample - _emittedSamples);
            endTrim = (int)Math.Clamp(header.SamplesPerFrame - keep, 0, header.SamplesPerFrame);
        }
        _emittedSamples = frameEndSample;

        return new DemuxerPacket(
            trackId: 0,
            presentationTimestamp: pts,
            decodeTimestamp: pts,
            duration: duration,
            isKeyframe: true,  // All audio frames are keyframes
            data: frameData,
            endTrimSamples: endTrim
        );
    }
    
    /// <summary>
    /// Seeks to a position in the stream.
    /// </summary>
    /// <param name="timestamp">Target timestamp.</param>
    /// <returns>Result of the seek operation.</returns>
    public SeekResult Seek(TimeSpan timestamp)
    {
        if (!_stream.CanSeek)
            return SeekResult.Failed("Stream is not seekable");
        
        // For CBR, we can calculate position directly
        // For VBR with Xing TOC, use the table
        long targetPosition;
        
        if (_xingHeader?.TocData != null && Duration > TimeSpan.Zero)
        {
            // Use Xing TOC. Its hundred entries divide the WHOLE coded stream, priming and
            // padding included, so the percentage is of that length and not of Duration, which
            // leaves both out.
            double codedSeconds = _xingHeader.Value.TotalFrames > 0
                ? (double)_xingHeader.Value.TotalFrames * _firstFrameHeader.SamplesPerFrame
                    / _firstFrameHeader.SampleRate
                : Duration.TotalSeconds;
            double percent = timestamp.TotalSeconds / codedSeconds * 100;
            int tocIndex = Math.Clamp((int)percent, 0, 99);
            
            long audioDataSize = _streamLength - _dataStartPosition;
            targetPosition = _dataStartPosition + (audioDataSize * _xingHeader.Value.TocData[tocIndex] / 256);
        }
        else if (_firstFrameHeader.BitRate > 0)
        {
            // CBR: calculate position from bit rate
            double bytesPerSecond = _firstFrameHeader.BitRate * 1000.0 / 8.0;
            targetPosition = _dataStartPosition + (long)(timestamp.TotalSeconds * bytesPerSecond);
        }
        else
        {
            return SeekResult.Failed("Cannot seek in VBR stream without TOC");
        }
        
        // Seek to position
        _aheadPos = _aheadEnd = 0;
        _stream.Position = Math.Max(_dataStartPosition, Math.Min(targetPosition, _streamLength));
        
        // Find next sync word
        var buffer = ArrayPool<byte>.Shared.Rent(4096);
        try
        {
            int bytesRead = _stream.Read(buffer, 0, buffer.Length);
            int syncOffset = Mp3FrameParser.FindSyncWord(buffer.AsSpan(0, bytesRead));
            
            if (syncOffset > 0)
            {
                _stream.Position = _stream.Position - bytesRead + syncOffset;
            }
            else if (syncOffset < 0)
            {
                // Couldn't find sync, go back to start
                _stream.Position = _dataStartPosition;
                _currentPts = 0;
                return SeekResult.Failed("Could not find sync after seek");
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
        
        _currentPts = timestamp.Ticks;
        _clockRate = 0;

        // The emitted-sample count has to follow the seek, or the end trim misfires silently:
        // left at its old value it either never reaches FirstDiscardSample and the padding plays,
        // or it is already past it and real audio is trimmed. Derived from the timestamp for the
        // same reason the seek itself is approximate on a VBR file without a TOC — there is no
        // exact sample position to be had, and the trim only matters near the end, where the
        // approximation is small relative to a frame.
        _emittedSamples = timestamp.Ticks * _firstFrameHeader.SampleRate / TimeSpan.TicksPerSecond;

        return SeekResult.Succeeded(_currentPts, isApproximate: _isVbr);
    }
    
    /// <summary>
    /// Gets track information for this audio stream.
    /// </summary>
    public DemuxerTrackInfo GetTrackInfo()
    {
        return new DemuxerTrackInfo
        {
            TrackId = 0,
            TrackType = DemuxerTrackType.Audio,
            CodecId = GetCodecId(_firstFrameHeader),
            Name = GetCodecName(_firstFrameHeader),
            SampleRate = _firstFrameHeader.SampleRate,
            ChannelCount = _firstFrameHeader.ChannelCount,
            BitsPerSample = 16
        };
    }
    
    /// <inheritdoc/>
    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            // Stream is owned by caller
        }
    }
    
    /// <summary>Where in the stream the next byte to be looked at is, whatever was read ahead.</summary>
    internal long Position => _stream.Position - (_aheadEnd - _aheadPos);

    /// <summary>Fills <paramref name="destination"/> from what was read ahead, then the stream.</summary>
    /// <returns>Bytes delivered; fewer than asked for only at the end of the stream.</returns>
    private int ReadFully(Span<byte> destination)
    {
        int taken = Math.Min(destination.Length, _aheadEnd - _aheadPos);
        if (taken > 0)
        {
            _ahead.AsSpan(_aheadPos, taken).CopyTo(destination);
            _aheadPos += taken;
        }

        if (taken == destination.Length)
            return taken;

        return taken + _stream.ReadAtLeast(destination[taken..], destination.Length - taken,
                                           throwOnEndOfStream: false);
    }

    /// <summary>
    /// Whether two headers could be from one stream: <c>SAME_HEADER_MASK</c>, which is version,
    /// layer and sample rate. Bitrate and channel mode change from frame to frame legitimately.
    /// </summary>
    private static bool SameStream(in Mp3FrameHeader a, in Mp3FrameHeader b)
        => a.Version == b.Version && a.Layer == b.Layer && a.SampleRate == b.SampleRate;

    /// <summary>How much is read ahead before a candidate that leads nowhere is given up on.</summary>
    private const int ResyncBufferBytes = 16384;

    /// <summary>
    /// Finds the next real frame after the four bytes in the read buffer turned out not to be one,
    /// leaving its header in the read buffer and what follows it ready to be read.
    /// </summary>
    /// <returns>False when the stream ends first.</returns>
    /// <remarks>
    /// <para>
    /// A DELIBERATE DIVERGENCE FROM <c>ff_mpegaudio_parse</c>, which takes the first four bytes
    /// that <c>ff_mpa_decode_header</c> accepts. Damage is mostly compressed audio, where such
    /// bytes turn up every few hundred, so ffmpeg hands its decoder a run of false frames, logs
    /// "Header missing" for them and carries on. A chain of three finds the real frame without
    /// the false ones, which is the test <see cref="FindChainedStart"/> already makes for the
    /// first frame of a file.
    /// </para>
    /// <para>
    /// THE END OF THE STREAM COUNTS AS A LINK, because the last two frames of a file have nothing
    /// after them to chain to. Only for a candidate from the same stream as the frames before the
    /// damage, though: a lone match on any format at all would find one in the trailing tags.
    /// </para>
    /// </remarks>
    private bool Resynchronise(out Mp3FrameHeader header)
    {
        ResyncCount++;

        // The four bytes already read go back on the front: the real frame may start inside them.
        PushBack(_readBuffer.AsSpan(0, 4));

        int at = _aheadPos;
        bool ended = false;

        while (true)
        {
            if (_aheadEnd - at < 4)
            {
                if (ended)
                    break;
                ReadMore(ref at, ref ended);
                continue;
            }

            var candidate = _ahead.AsSpan(at, _aheadEnd - at);

            if (!Mp3FrameParser.TryParseHeader(candidate, out header) || header.FrameSize <= 4)
            {
                at++;
                continue;
            }

            int chained = 0;
            int next = 0;
            bool ranOut = false;

            while (chained < 3)
            {
                if (next + 4 > candidate.Length)
                {
                    ranOut = true;
                    break;
                }

                if (!Mp3FrameParser.TryParseHeader(candidate[next..], out var link)
                    || link.FrameSize <= 4 || !SameStream(link, header))
                    break;

                next += link.FrameSize;
                chained++;
            }

            if (ranOut && !ended && candidate.Length < ResyncBufferBytes)
            {
                // Not enough read to say. Keep the candidate and look again with more.
                ReadMore(ref at, ref ended);
                continue;
            }

            // A full chain may reach past what has been read, where there is no tag to look for.
            bool lastFrames = chained is > 0 and < 3 && SameStream(header, _currentHeader)
                              && (ranOut || StartsWithTrailingTag(candidate[next..]));

            if (chained >= 3 || lastFrames)
            {
                SkippedBytes += at - _aheadPos;
                _ahead.AsSpan(at, 4).CopyTo(_readBuffer);
                _aheadPos = at + 4;
                return true;
            }

            at++;
        }

        SkippedBytes += _aheadEnd - _aheadPos;
        _aheadPos = _aheadEnd = 0;
        header = default;
        return false;
    }

    /// <summary>Puts bytes back in front of everything not yet consumed.</summary>
    private void PushBack(ReadOnlySpan<byte> bytes)
    {
        int held = _aheadEnd - _aheadPos;
        if (_ahead.Length < ResyncBufferBytes)
            Array.Resize(ref _ahead, ResyncBufferBytes);

        _ahead.AsSpan(_aheadPos, held).CopyTo(_ahead.AsSpan(bytes.Length));
        bytes.CopyTo(_ahead);
        _aheadPos = 0;
        _aheadEnd = bytes.Length + held;
    }

    /// <summary>
    /// Reads more of the stream behind what is held, dropping everything before
    /// <paramref name="at"/> to make room. Takes whatever the source has to give rather than
    /// filling the buffer, so a live stream is not held up waiting for a second of audio.
    /// </summary>
    private void ReadMore(ref int at, ref bool ended)
    {
        SkippedBytes += at - _aheadPos;
        int held = _aheadEnd - at;
        _ahead.AsSpan(at, held).CopyTo(_ahead);
        _aheadPos = at = 0;
        _aheadEnd = held;

        int read = _stream.Read(_ahead, _aheadEnd, Math.Min(4096, _ahead.Length - _aheadEnd));
        if (read <= 0)
            ended = true;
        else
            _aheadEnd += read;
    }

    /// <summary>Whether these bytes open one of the tags that follow the audio.</summary>
    private static bool StartsWithTrailingTag(ReadOnlySpan<byte> bytes)
        => bytes.StartsWith("TAG"u8) || bytes.StartsWith("APETAGEX"u8)
        || bytes.StartsWith("LYRICSBEGIN"u8) || bytes.StartsWith("ID3"u8);

    /// <summary>
    /// Discards <paramref name="count"/> bytes from a stream that cannot seek, which is the normal
    /// case for a network stream. Returns false if the stream ends first.
    /// </summary>
    private bool SkipForward(long count)
    {
        if (count <= 0)
            return true;

        var scratch = ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            while (count > 0)
            {
                int want = (int)Math.Min(count, scratch.Length);
                int got = _stream.Read(scratch, 0, want);
                if (got == 0)
                    return false;
                count -= got;
            }
            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scratch);
        }
    }

    private static int SkipId3v2Tag(ReadOnlySpan<byte> data)
    {
        if (data.Length < Id3v2HeaderSize)
            return 0;
        
        // ID3v2 header: "ID3" + version (2 bytes) + flags (1 byte) + size (4 bytes syncsafe)
        if (data[0] == 'I' && data[1] == 'D' && data[2] == '3')
        {
            // Parse syncsafe integer (7 bits per byte)
            int size = ((data[6] & 0x7F) << 21) |
                       ((data[7] & 0x7F) << 14) |
                       ((data[8] & 0x7F) << 7) |
                       (data[9] & 0x7F);
            
            return Id3v2HeaderSize + size;
        }
        
        return 0;
    }
    
    private static bool IsSyncWord(ReadOnlySpan<byte> data)
    {
        return data.Length >= 2 && data[0] == 0xFF && (data[1] & 0xE0) == 0xE0;
    }
    
    /// <summary>
    /// Bits a second over the whole stream, given where the tags behind it begin.
    /// </summary>
    /// <remarks>
    /// Every frame's bytes over every frame's length, the encoder's priming and padding included
    /// on both sides, so a 128 kbps file says 128 and not a little more. A file that had to be
    /// counted says what its frames hold, and not the holes between them.
    /// </remarks>
    public double AverageBitRate(long audioEnd)
    {
        if (_firstFrameHeader.SampleRate <= 0)
            return 0;

        double seconds = Duration.TotalSeconds;
        long bytes = _countedBytes > 0 ? _countedBytes : audioEnd - _dataStartPosition;

        if (_xingHeader is { TotalFrames: > 0 } xing)
        {
            seconds = (double)xing.TotalFrames * _firstFrameHeader.SamplesPerFrame
                      / _firstFrameHeader.SampleRate;

            // The frame that carries the header is in its byte count and not in its frame count.
            if (xing.TotalBytes > 0)
                bytes = xing.TotalBytes - _firstFrameHeader.FrameSize;
        }

        return seconds > 0 && bytes > 0 ? bytes * 8.0 / seconds : 0;
    }

    /// <summary>
    /// Whether the file holds over a second less audio than its Xing or VBRI header declares.
    /// </summary>
    /// <param name="audioEnd">Where the tags behind the audio begin.</param>
    /// <remarks>
    /// THE HEADER ONLY RAISES THE QUESTION. Some encoders count the tag in front of the audio in
    /// the size, and with a cover in it that is seconds that were never there. So a file whose
    /// header asks for more than it holds has its frames counted, and the count decides. Of 5,697
    /// library files with a header one needed it, so a scan does not pay for it. A header that
    /// states no size is always counted, because nothing else about it can be checked, except in a
    /// constant bitrate, where the frames give the size.
    /// </remarks>
    public bool IsCutShort(long audioEnd)
    {
        if (_xingHeader is not { } xing || _firstFrameHeader is not { SampleRate: > 0, FrameSize: > 0 }
            || !_stream.CanSeek)
            return false;

        double framesPerSecond = _firstFrameHeader.SampleRate / (double)_firstFrameHeader.SamplesPerFrame;
        long held = audioEnd - _dataStartPosition;
        long declared = xing.TotalBytes > 0 ? xing.TotalBytes - _firstFrameHeader.FrameSize
                      : xing.IsCbrInfoTag ? (long)xing.TotalFrames * _firstFrameHeader.FrameSize
                      : 0;

        if (xing.TotalFrames == 0)
        {
            // No frame count to compare with, so the size has to do, less a tag it may include.
            double second = _firstFrameHeader.BitRate * 1000.0 / 8;
            return declared - held - _streamOffset > second;
        }

        if (declared > 0 && declared - held <= declared / (xing.TotalFrames / framesPerSecond))
            return false;

        return xing.TotalFrames - CountFrames(held) > framesPerSecond;
    }

    /// <summary>Whether a Xing or VBRI header states how many frames the file holds.</summary>
    public bool HasLengthHeader => _xingHeader is { TotalFrames: > 0 };

    private long _countedBytes;

    /// <summary>Where the first frame of music begins, past the one that holds a Xing header.</summary>
    public long FirstAudioFrame => _dataStartPosition;

    private void EstimateDuration()
    {
        if (_streamLength <= 0 || _firstFrameHeader.SampleRate <= 0)
            return;
        
        if (_xingHeader.HasValue && _xingHeader.Value.TotalFrames > 0)
        {
            // VBR with Xing: use frame count
            long samplesTotal = (long)_xingHeader.Value.TotalFrames * _firstFrameHeader.SamplesPerFrame;

            // LESS THE PRIMING AND THE PADDING, because neither is played. Counting them made
            // every LAME file 50 to 100 ms longer than it is - 65 ms on 1,152 + 1,105 samples -
            // which is a progress bar that never reaches its end, on most of the library. ffprobe
            // subtracts both.
            if (HasGaplessInfo)
            {
                samplesTotal = Math.Max(
                    0, Math.Min(samplesTotal, FirstDiscardSample) - StartSkipSamples);
            }

            Duration = TimeSpan.FromSeconds((double)samplesTotal / _firstFrameHeader.SampleRate);
            return;
        }

        // UP TO THE TRAILING TAGS, NOT TO THE END OF THE FILE. Everything below divides a byte
        // count by a frame size, and an APE tag is bytes that are not frames: 9 KB of one on a
        // 128 kbps file is half a second that is not there. Located once, here, only for a file
        // that has to be measured this way.
        long position = _stream.Position;
        long audioEnd = Metadata.TrailingTags.Locate(_stream).AudioEnd;
        long audioDataSize = audioEnd - _dataStartPosition;
        _stream.Position = position;

        if (audioDataSize <= 0)
            return;

        if (_firstFrameHeader.BitRate > 0)
        {
            // NO Xing or VBRI header, so the frame count is not stated anywhere and the length can
            // only be estimated. THE FIRST FRAME'S BITRATE IS THE WORST POSSIBLE SAMPLE TO USE,
            // which is what this used to do:
            //
            //   Measured over 400 no-tag MP3s from the user's library, 387 are constant-bitrate -
            //   where the first frame IS the average and the old arithmetic was right - and 12 are
            //   genuinely variable. For those twelve the first frame reads 32 kbps against a mean
            //   of 55.5, a 42% underestimate, which inflates the duration by about three quarters.
            //   One file reads 32 kbps against a mean of 320: its duration came out TEN TIMES too
            //   long.
            //
            //   And the pattern is diagnostic rather than bad luck. In almost every case the first
            //   frame carries the LOWEST bitrate in the file, because an encoder opens on a near
            //   silent frame and spends nothing on it. The one sample the old code took was
            //   reliably the least representative one available.
            //
            // So the bitrate is sampled across the whole file instead. ffmpeg arrives at the same
            // place by a different route: its estimate uses the bitrate its probe window measured
            // over many frames, not the first frame's, which is why ffprobe reports 18.54s for the
            // gate's VBR fixture where this reported 4.01s.
            // FOUR CASES, AND THE FIRST QUESTION IS WHETHER THE BITRATE VARIES AT ALL.
            //
            // Asking that first is what keeps the estimated flag meaning something. Measured over
            // 400 no-tag MP3s of the library, 387 are CONSTANT bitrate - and for those the
            // arithmetic in the last branch is EXACT rather than approximate, because the first
            // frame's bitrate is the whole file's. Deciding on file size alone instead marked 142
            // of 400 files estimated with a median error of 0.00%: a flag firing on files that did
            // not need it, which would have made it mean "this MP3 has no Xing header" - 35% of
            // the library, and useless for a catalogue to show as approximate.
            //
            // One 64 KB window answers it, and the answer is passed down so no path below reads
            // that window a second time.
            // SAMPLED ACROSS THE WHOLE FILE, NOT AT ITS START, and the correction cost nothing.
            //
            // LooksVariableBitrate reads one 64 KB window at the beginning, on the stated grounds
            // that "an encoder that varies its bitrate does so within the first few dozen frames".
            // That is true of an encoder and false of a CONCATENATION, which is how most no-Xing
            // variable files actually arise - joined recordings, re-encoded compilations. A file
            // built from 15 s each at 320, 96, 256 and 128 kbps has a first window that is purely
            // 320 kbps, so it read as constant bitrate and its duration came out as
            // bytes-over-320kbps: 37.6 s for a file that is 60 s by construction, 37% low, AND
            // UNFLAGGED. ffprobe gets the same file wrong by the same amount for the same reason.
            //
            // Four 16 KB windows spread across the audio is the same 64 KB of reading and answers
            // both questions at once - whether the bitrate varies, and what the mean frame size is
            // for the estimate - so one set of reads serves both and neither costs more than the
            // single start window used to.
            BitrateSample? spread = SampleFramesAcrossFile(ref audioDataSize);

            // Falling back to the start window when the spread sample found too little: a file
            // whose windows do not chain is usually tiny, where the start window is all there is.
            bool variable = spread is { } s ? s.LooksVariable : LooksVariableBitrate();

            // COUNTING IS EXACT AND COSTS A PASS OVER THE AUDIO, so where that pass is cheap it is
            // simply the right answer. For a 95 KB file it is nothing - and it is also the only
            // method that works there, because sampling a file that small means windows that
            // overlap, which is how an earlier sampled estimator read 28% low on the fate-suite's
            // mp3-conformance files. For a 12 MB file the pass is the file, and a library scan
            // cannot pay that per file: measured over the first 200 files of the user's library,
            // 16 of them read 9.8 to 14.9 MB each at 38 to 56 ms against 114 KB and 0.3 ms for a
            // file that declares its length.
            //
            // So the threshold is where the walk stops being free AND where there is enough file
            // for the windows to be far apart. The same crossing point, which is why one constant
            // serves both.
            bool walkIsCheap = audioDataSize <= CountFramesBelowBytes;
            bool wantExact = walkIsCheap || CountFramesWhenUndeclared;

            // A FILE WITH A HOLE IN IT IS COUNTED WHATEVER ITS SIZE. "Here Comes The Sun" in the real
            // library is 187 seconds of audio followed by 5.3 MB of something else, and arithmetic
            // on its size said 562, as ffprobe does. The windows had landed in the something else
            // and found no frames there, which used to be shrugged off as a thin sample. No
            // estimate covers that case and it is rare, so it gets the walk.
            bool damaged = spread is { Damaged: true };

            long exactFrames = damaged || (variable && wantExact)
                ? CountFrames(audioDataSize)
                : 0;

            // The estimate reuses the sample already taken, so it costs no further reading.
            long? sampledFrames = exactFrames == 0 && variable && !wantExact
                ? spread?.EstimatedFrames(audioDataSize)
                : null;

            // AND IF THE ESTIMATE CANNOT BE MADE, COUNT AFTER ALL. This is the branch that matters
            // most and it is the one a first version got wrong: when the windows failed, the code
            // fell through to the constant-bitrate arithmetic for a file whose bitrate is known to
            // VARY, which is the case that reads 32 kbps against a mean of 320 and comes out ten
            // times too long - and it did so with no flag on it. A rare exact walk is the correct
            // answer at a bounded cost; a silent wrong one is not an answer at all.
            if (exactFrames == 0 && variable && sampledFrames is null or <= 0)
                exactFrames = CountFrames(audioDataSize);

            if (exactFrames > 0)
            {
                // Counted, so this is not an estimate and is not flagged as one.
                double samples = (double)exactFrames * _firstFrameHeader.SamplesPerFrame;
                Duration = TimeSpan.FromSeconds(samples / _firstFrameHeader.SampleRate);
            }
            else if (sampledFrames is { } estimatedFrames && estimatedFrames > 0)
            {
                double samples = (double)estimatedFrames * _firstFrameHeader.SamplesPerFrame;
                Duration = TimeSpan.FromSeconds(samples / _firstFrameHeader.SampleRate);

                // ONLY SET WHEN THE ESTIMATE IS WHAT CAME OUT. A file answered from a Xing header,
                // from a frame count, or from constant-bitrate arithmetic is exact, and marking
                // those estimated would make the flag mean "MP3" instead of "ask again".
                DurationIsEstimated = true;
            }
            else
            {
                // Constant bitrate, or a file too short to hold a second frame. The first frame's
                // bitrate is the file's, so the frame count follows by arithmetic.
                //
                // THE ARITHMETIC IS ON THE FRAME SIZE THE FILE USES, NOT THE ONE ITS BITRATE
                // IMPLIES. 128 kbps at 44.1 kHz is 417.96 bytes a frame, which an encoder is meant
                // to reach by padding most frames to 418 - and Xing and Blade among others never
                // did. Their files hold 417-byte frames throughout, 0.23% more of them than the
                // bitrate says: 1.05 s on a seven-minute track, on the files ffprobe gets wrong by
                // the same amount for the same reason. Every sampled frame the same size, when the
                // bitrate does not divide evenly, is that encoder.
                double frameBytes = _firstFrameHeader.SamplesPerFrame / 8.0
                                    * _firstFrameHeader.BitRate * 1000.0
                                    / _firstFrameHeader.SampleRate;

                if (spread is { Frames: >= 16 } uniform
                    && uniform.MinFrameSize == uniform.MaxFrameSize)
                {
                    frameBytes = uniform.MinFrameSize;
                }

                // WHOLE FRAMES, because a short last one is still decoded whole. The twentieth of
                // a frame is for a stray byte or two after the audio, which is not one.
                double frames = Math.Max(1, Math.Ceiling(audioDataSize / frameBytes - 0.05));
                Duration = TimeSpan.FromSeconds(
                    frames * _firstFrameHeader.SamplesPerFrame / _firstFrameHeader.SampleRate);
            }
        }
    }

    /// <summary>
    /// Below this much audio, counting every frame is cheaper than being clever.
    /// </summary>
    /// <remarks>
    /// One megabyte, and it is the crossing point of two separate things rather than a round
    /// number. Below it the sequential walk reads at most a megabyte, which no scan notices; and
    /// below it there is not enough file for the sampling windows to avoid overlapping, which is
    /// precisely how an earlier sampled estimator read 28% low on 95 KB files. Above it the walk
    /// is the file - 12 MB for a four-minute 320 kbps track - and the windows are far apart.
    /// </remarks>
    private const long CountFramesBelowBytes = 1024 * 1024;

    /// <summary>
    /// What a handful of windows spread across the audio say about its frames.
    /// </summary>
    /// <param name="Frames">Frames parsed across every window.</param>
    /// <param name="FrameBytes">Their total encoded size.</param>
    /// <param name="MinFrameSize">The smallest frame seen.</param>
    /// <param name="MaxFrameSize">The largest frame seen.</param>
    /// <param name="Damaged">Whether any window held something other than frames.</param>
    private readonly record struct BitrateSample(
        int Frames, long FrameBytes, int MinFrameSize, int MaxFrameSize, bool Damaged)
    {
        /// <summary>
        /// Whether the bitrate varies.
        /// </summary>
        /// <remarks>
        /// More than one byte apart, because a constant-bitrate stream's frames differ by exactly
        /// the padding byte - the slot MPEG audio uses to carry a sample rate that does not divide
        /// the frame size evenly. Treating that one byte as variation would call every file
        /// variable.
        /// </remarks>
        public bool LooksVariable => Frames >= 2 && MaxFrameSize - MinFrameSize > 1;

        /// <summary>
        /// The frame count the remaining bytes imply, at the mean frame size seen.
        /// </summary>
        /// <remarks>
        /// The mean is over frame SIZES rather than over declared bitrates, because the frame size
        /// is the quantity the audio's byte count has to be divided by. Fewer than sixteen frames
        /// is an absence of an answer rather than a small one, and returns null so the caller
        /// counts instead of dividing by a mean of three.
        /// </remarks>
        public long? EstimatedFrames(long audioDataSize)
        {
            if (Frames < 16 || FrameBytes <= 0 || audioDataSize <= 0)
                return null;

            double meanFrameBytes = FrameBytes / (double)Frames;
            return (long)Math.Round(audioDataSize / meanFrameBytes);
        }
    }

    /// <summary>
    /// Samples frames from windows spread across the audio, or null if too little chained.
    /// </summary>
    /// <remarks>
    /// <para>
    /// ONE SET OF READS, TWO ANSWERS. Whether the bitrate varies and what the mean frame size is
    /// are the same measurement, and taking them together is what makes the spread affordable:
    /// four 16 KB windows is the same 64 KB the single start window cost.
    /// </para>
    /// <para>
    /// SPREAD, BECAUSE THE START IS NOT REPRESENTATIVE AND THAT WAS MEASURED. A file of four
    /// concatenated constant-bitrate segments - 320, 96, 256 then 128 kbps, which is how joined
    /// recordings and re-encoded compilations arrive - has a first window that is purely 320 kbps.
    /// Sampled only there it reads as constant bitrate and its duration comes out 37% low with no
    /// flag on it, which is also exactly how ffprobe gets that file wrong.
    /// </para>
    /// <para>
    /// THE LAST WINDOW ENDS WHERE THE AUDIO DOES, so it also finds a tail that is not audio: a
    /// MusicMatch Jukebox tag is 8 KB between the last frame and the ID3v1 tag, half a second at
    /// 128 kbps, and no other mechanism here knows about it.
    /// <paramref name="audioDataSize"/> is brought in to the end of the last frame when nothing
    /// follows it. It used to start three quarters of the way in instead, on the grounds that a
    /// trailing tag is unrepresentative; the trailing tags are excluded before this is called now.
    /// Four windows over a file of at least a megabyte cannot overlap, which is what made an
    /// earlier estimator read 28% low on 95 KB files.
    /// </para>
    /// </remarks>
    private BitrateSample? SampleFramesAcrossFile(ref long audioDataSize)
    {
        if (audioDataSize <= 0 || !_stream.CanSeek || _firstFrameHeader.SamplesPerFrame <= 0)
            return null;

        const int windowCount = 4;
        const int windowBytes = 16 * 1024;

        long position = _stream.Position;
        byte[]? window = null;

        try
        {
            window = ArrayPool<byte>.Shared.Rent(windowBytes);

            long totalFrameBytes = 0;
            int totalFrames = 0, min = int.MaxValue, max = 0;
            bool damaged = false;
            long audioBytes = audioDataSize;

            // Four windows that each stand for a quarter of the audio, and one over its end. The
            // last is there to see where the audio stops and is left out of the mean: counting it
            // would weigh the end of the file twice.
            for (int w = 0; w <= windowCount; w++)
            {
                bool atEnd = w == windowCount;
                long offset = _dataStartPosition
                            + (long)((audioBytes - windowBytes) * (w / (double)windowCount));

                if (offset < _dataStartPosition)
                    offset = _dataStartPosition;

                _stream.Position = offset;

                int want = (int)Math.Min(windowBytes, _dataStartPosition + audioBytes - offset);
                int read = _stream.ReadAtLeast(window.AsSpan(0, want), want,
                                               throwOnEndOfStream: false);

                var span = new ReadOnlySpan<byte>(window, 0, read);

                // A SYNC WORD IS NOT A FRAME START. Eleven set bits occur constantly inside
                // compressed audio, so a window beginning mid-stream finds a false one almost at
                // once, reads a nonsense frame size from it and lands nowhere - which yielded one
                // frame instead of fifteen, put the whole sample under the minimum, and silently
                // sent files that needed an estimate down the constant-bitrate path instead. The
                // same chaining test Parse applies to the first frame fixes it.
                int at = FindChainedStart(span, _firstFrameHeader.SampleRate, framesToChain: 3);
                if (at < 0)
                {
                    // A whole window with no three frames in a row holds no audio. A short one may
                    // simply be a short file.
                    damaged |= read == windowBytes;
                    continue;
                }

                while (at + 4 <= span.Length
                       && Mp3FrameParser.TryParseHeader(span.Slice(at), out Mp3FrameHeader header)
                       && header.FrameSize >= 4
                       && header.SampleRate == _firstFrameHeader.SampleRate)
                {
                    if (!atEnd)
                    {
                        totalFrameBytes += header.FrameSize;
                        totalFrames++;
                    }

                    min = Math.Min(min, header.FrameSize);
                    max = Math.Max(max, header.FrameSize);
                    at += header.FrameSize;
                }

                // The frames ran into something else before the window did.
                if (at + 4 <= span.Length)
                {
                    bool tail = offset + read >= _dataStartPosition + audioBytes;

                    if (tail && FindChainedStart(span[at..], _firstFrameHeader.SampleRate,
                                                 framesToChain: 2) < 0)
                        audioDataSize = offset + at - _dataStartPosition;
                    else
                        damaged = true;
                }
            }

            if (totalFrames < 2)
                return null;

            return new BitrateSample(totalFrames, totalFrameBytes, min, max, damaged);
        }
        catch (IOException)
        {
            return null;
        }
        finally
        {
            if (window is not null)
                ArrayPool<byte>.Shared.Return(window);

            _stream.Position = position;
        }
    }

    /// <summary>
    /// The offset of a header whose size leads to two more valid headers, or -1.
    /// </summary>
    /// <remarks>
    /// The same test <see cref="Parse"/> applies to the first frame, done over a window that may
    /// begin anywhere. A sample rate change mid-chain is treated as a failure rather than tolerated
    /// because within one file it means the candidate was never a frame header.
    ///
    /// INTERNAL RATHER THAN PRIVATE so <c>LosslessTrimmer</c> can use the same walk. It needs to
    /// find the first real frame of a file whose ID3v2 tag size does not land exactly on one -
    /// which is most real files - and a second copy of this test is the last thing this project
    /// needs: accepting a bare sync word as a frame start is a mistake it has already made once,
    /// and it put the duration of 7.5% of the user's library out by up to 18x.
    /// </remarks>
    internal static int FindChainedStart(ReadOnlySpan<byte> span, int expectedSampleRate,
                                        int framesToChain)
    {
        int from = 0;

        while (from < span.Length)
        {
            int found = Mp3FrameParser.FindSyncWord(span.Slice(from));
            if (found < 0)
                return -1;

            int candidate = from + found;

            // THE CANDIDATE'S OWN HEADER SETS THE EXPECTATION WHEN THE CALLER HAS NONE. Parse is
            // establishing the first frame and so has no rate to compare against yet; what it
            // needs is INTERNAL consistency - a header whose declared size lands on another header
            // saying the same thing. The estimator does have a rate and passes it, which rejects a
            // chain that is self-consistent but belongs to a different stream.
            int wantRate = expectedSampleRate;
            int at = candidate;
            int chained = 0;

            while (chained < framesToChain
                   && at + 4 <= span.Length
                   && Mp3FrameParser.TryParseHeader(span.Slice(at), out Mp3FrameHeader header)
                   && header.FrameSize >= 4
                   && (wantRate == 0 || header.SampleRate == wantRate))
            {
                if (wantRate == 0)
                    wantRate = header.SampleRate;

                at += header.FrameSize;
                chained++;
            }

            if (chained >= framesToChain)
                return candidate;

            // Past this candidate's FIRST BYTE and not past the chain it claimed: a false header
            // declares a frame size that is itself nonsense, so the real frame start is very often
            // inside the region it said was its body.
            from = candidate + 1;
        }

        return -1;
    }

    /// <summary>
    /// The exact frame count, by walking the headers of the whole file.
    /// </summary>
    /// <remarks>
    /// WHY EXACT RATHER THAN SAMPLED, having tried sampled first. Every MPEG audio frame carries a
    /// fixed number of samples, so the duration follows from the frame COUNT - and a count
    /// estimated from a mean frame size inherits whatever bias the sample had. Eight windows
    /// across the fate-suite's mp3-conformance files still read 28% low, because those files are
    /// 95KB and the windows overlapped heavily, weighting whatever happened to sit in the overlap.
    /// A sampled mean is the wrong tool for a quantity that has to be counted.
    ///
    /// WHY IT IS AFFORDABLE. The walk is one sequential pass, and it only runs for a file with no
    /// Xing or VBRI header that is small, or damaged, or whose caller asked. Every other file is
    /// answered from a header or from the sampling windows.
    ///
    /// MEASURED AGAINST THE EXACT TRUTH RATHER THAN AGAINST FFPROBE, because on this file shape
    /// ffprobe is not a usable oracle: it estimates from the bitrate its probe window measured and
    /// reports 15.56s for a file whose own packet count - 150 packets of 1152 samples at 32 kHz -
    /// says 5.40s. ffprobe contradicts itself by 2.9x there, which is why this gate's duration
    /// comparison for untagged files uses ffprobe's PACKET COUNT and not its duration field.
    ///
    /// AFTER DAMAGE IT RESUMES BY CHAINING, as <see cref="Resynchronise"/> does, so that it counts
    /// the frames <see cref="ReadFrame"/> will deliver and not the false ones among the wreckage.
    /// </remarks>
    private long CountFrames(long audioDataSize)
    {
        if (audioDataSize <= 0 || !_stream.CanSeek)
            return 0;

        // POOLED, AND SIZED BY A CONSTANT RATHER THAN BY buffer.Length. A rented array is
        // OVERSIZED, so filling it to its capacity would read bytes left by a previous caller
        // into the frame sizes this counts.
        const int bufferBytes = 256 * 1024;
        const int chainBytes = 8 * 1024;

        long position = _stream.Position;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(bufferBytes);

        try
        {
            _stream.Position = _dataStartPosition;
            long left = audioDataSize;
            long frames = 0;
            _countedBytes = 0;
            Mp3FrameHeader stream = _firstFrameHeader;
            int have = 0;
            int at = 0;

            while (true)
            {
                // Refilled while there is still room for a chain in what is held, so neither a
                // header nor a resynchronisation is ever cut off by the edge of the buffer.
                if (have - at < chainBytes && left > 0)
                {
                    int held = Math.Max(0, have - at);
                    int past = Math.Max(0, at - have);
                    buffer.AsSpan(have - held, held).CopyTo(buffer);
                    at = past;

                    int want = (int)Math.Min(bufferBytes - held, left);
                    int got = _stream.ReadAtLeast(buffer.AsSpan(held, want), want,
                                                  throwOnEndOfStream: false);
                    have = held + got;
                    left = got < want ? 0 : left - got;
                }

                if (have - at < 4)
                    break;

                var rest = new ReadOnlySpan<byte>(buffer, at, have - at);

                if (Mp3FrameParser.TryParseHeader(rest, out Mp3FrameHeader header)
                    && header.FrameSize > 4 && SameStream(header, stream))
                {
                    frames++;
                    _countedBytes += header.FrameSize;
                    at += header.FrameSize;
                    continue;
                }

                // What is found may be another layer, and is followed from here on as ReadFrame
                // follows it. Its header is taken rather than looked at again against the old one,
                // which would find it, reject it and find it for ever.
                int found = FindChainedStart(rest, _firstFrameHeader.SampleRate, framesToChain: 3);
                if (found >= 0 && Mp3FrameParser.TryParseHeader(rest[found..], out header)
                    && header.FrameSize > 4)
                {
                    stream = header;
                    frames++;
                    _countedBytes += header.FrameSize;
                    at += found + header.FrameSize;
                }
                else if (left > 0)
                    at = Math.Max(at + 1, have - chainBytes + 1);
                else
                    break;
            }

            return frames;
        }
        catch (IOException)
        {
            return 0;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            _stream.Position = position;
        }
    }

    /// <summary>
    /// Whether the bitrate varies, from one window at the start of the audio.
    /// </summary>
    /// <remarks>
    /// The cheap test that keeps the exact walk off the 97% of untagged files that do not need it.
    /// A constant-bitrate file's frames are all the same size bar the padding byte, so two
    /// distinct sizes more than one byte apart is the signal.
    /// </remarks>
    private bool LooksVariableBitrate()
    {
        long position = _stream.Position;
        byte[]? window = null;

        try
        {
            _stream.Position = _dataStartPosition;

            // Pooled and constant-sized for the same reasons as the walk's buffer above.
            const int windowBytes = 64 * 1024;
            window = ArrayPool<byte>.Shared.Rent(windowBytes);

            int read = 0;
            while (read < windowBytes)
            {
                int got = _stream.Read(window, read, windowBytes - read);
                if (got <= 0) break;
                read += got;
            }

            var span = new ReadOnlySpan<byte>(window, 0, read);
            int at = 0, seen = 0, min = int.MaxValue, max = 0;

            while (seen < 64 && at + 4 <= span.Length)
            {
                if (!Mp3FrameParser.TryParseHeader(span.Slice(at), out Mp3FrameHeader header)
                    || header.FrameSize < 4
                    || header.SampleRate != _firstFrameHeader.SampleRate)
                {
                    at++;
                    continue;
                }

                min = Math.Min(min, header.FrameSize);
                max = Math.Max(max, header.FrameSize);
                seen++;
                at += header.FrameSize;
            }

            // Fewer than two frames says nothing either way, and the caller's fallback is right
            // for the constant case which such a file almost certainly is.
            return seen >= 2 && max - min > 1;
        }
        catch (IOException)
        {
            return false;
        }
        finally
        {
            if (window is not null)
                ArrayPool<byte>.Shared.Return(window);

            _stream.Position = position;
        }
    }

    // THE SAMPLED ESTIMATOR THAT USED TO LIVE HERE IS GONE, and the reason is worth keeping.
    // It sampled frame sizes from eight windows across the file and divided to get a count,
    // which is the wrong tool for a quantity that has to be COUNTED: the estimate inherits
    // whatever bias the sample had. On the fate-suite mp3-conformance files - 95KB, so the
    // windows overlapped almost entirely - it read 28% low, and tightening its
    // resynchronising from two chained headers to eight moved the answer by half a percent.
    // The approach was the problem, not the tuning.
    //
    // CountFrames replaced it by counting exactly, which is affordable because it
    // runs only for a file that is both untagged AND variable - 12 of 400 no-tag files in the
    // library. With it, the three conformance files land on 5.40s, 10.71s and 3.60s, which is
    // their packet count to the hundredth. Deleted rather than left beside it: an estimator
    // nothing calls is an estimator someone reinstates.
    
    private static string GetCodecId(Mp3FrameHeader header)
    {
        return header.Layer switch
        {
            MpegLayer.Layer1 => "mp1",
            MpegLayer.Layer2 => "mp2",
            MpegLayer.Layer3 => "mp3",
            _ => "mpga"
        };
    }
    
    private static string GetCodecName(Mp3FrameHeader header)
    {
        var version = header.Version switch
        {
            MpegVersion.Mpeg1 => "MPEG-1",
            MpegVersion.Mpeg2 => "MPEG-2",
            MpegVersion.Mpeg25 => "MPEG-2.5",
            _ => "MPEG"
        };
        
        var layer = header.Layer switch
        {
            MpegLayer.Layer1 => "Layer 1",
            MpegLayer.Layer2 => "Layer 2",
            MpegLayer.Layer3 => "Layer 3",
            _ => "Audio"
        };
        
        return $"{version} {layer}";
    }
    
    /// <summary>Xing flag bits, from <c>mp3dec.c</c>.</summary>
    private const uint XingFlagFrames = 0x01;
    private const uint XingFlagSize   = 0x02;
    private const uint XingFlagToc    = 0x04;
    private const uint XingFlagQscale = 0x08;

    /// <summary>
    /// Side-info size in bytes, which is also the distance from the end of the four-byte frame
    /// header to the Xing/Info tag. Indexed <c>[lsf][mono]</c>, exactly as mp3dec.c's
    /// <c>xing_offtbl</c>.
    /// </summary>
    private static readonly int[][] XingOffsetTable = [[32, 17], [17, 9]];

    /// <summary>
    /// Translation of <c>mp3_parse_info_tag</c> (mp3dec.c), which is where the encoder delay and
    /// padding that gapless playback needs actually live.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This replaces a version that <b>searched</b> the frame for the bytes "Xing", "Info" or
    /// "VBRI" and parsed wherever it found them. FFmpeg does not search: it skips
    /// <c>xing_offtbl[lsf][mono]</c> bytes past the header and reads whatever is there. The
    /// difference is not cosmetic — those four bytes can occur in side info or in audio data, and
    /// a false hit makes the following four bytes a frame count and the hundred after that a seek
    /// table. Translate, do not reconstruct.
    /// </para>
    /// <para>
    /// The field walk after the flags must stay in this exact order and width even though most of
    /// the values are discarded, because the encoder delay is located by position and not by any
    /// marker: version string (9), Info Tag revision + VBR method (1), lowpass (1), ReplayGain
    /// peak (4), radio gain (2), audiophile gain (2), encoding flags + ATH type (1), bitrate (1),
    /// and then the 24 bits that hold both paddings.
    /// </para>
    /// </remarks>
    private static XingHeader? ParseXingHeader(ReadOnlySpan<byte> frameData, in Mp3FrameHeader header)
    {
        // The frame header itself is four bytes; the tag sits one side-info length past it.
        int lsf = header.Version == MpegVersion.Mpeg1 ? 0 : 1;
        int mono = header.ChannelCount == 1 ? 1 : 0;
        int tagOffset = 4 + XingOffsetTable[lsf][mono];

        // VBRI is always 32 bytes past the header regardless of version or channel count
        // (mp3_parse_vbri_tag), so it is a different fixed offset rather than a different search.
        if (frameData.Length >= 4 + 32 + 4 &&
            frameData.Slice(4 + 32, 4).SequenceEqual("VBRI"u8))
        {
            return ParseVbriHeader(frameData[(4 + 32)..]);
        }

        if (frameData.Length < tagOffset + 8)
            return null;

        var data = frameData[tagOffset..];
        bool isXing = data[..4].SequenceEqual("Xing"u8);
        bool isInfo = data[..4].SequenceEqual("Info"u8);
        if (!isXing && !isInfo)
            return null;

        uint flags = BinaryPrimitives.ReadUInt32BigEndian(data[4..8]);
        int pos = 8;

        uint totalFrames = 0;
        uint totalBytes = 0;
        byte[]? tocData = null;

        if ((flags & XingFlagFrames) != 0)
        {
            if (pos + 4 > data.Length) return null;
            totalFrames = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos, 4));
            pos += 4;
        }

        if ((flags & XingFlagSize) != 0)
        {
            if (pos + 4 > data.Length) return null;
            totalBytes = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos, 4));
            pos += 4;
        }

        if ((flags & XingFlagToc) != 0)
        {
            if (pos + 100 > data.Length) return null;
            tocData = data.Slice(pos, 100).ToArray();
            pos += 100;
        }

        if ((flags & XingFlagQscale) != 0)
            pos += 4;

        // ── The LAME extension: everything above is the Xing tag, this is what LAME adds ──
        int startPad = 0, endPad = 0;
        bool hasEncoderDelay = false;

        // 9-byte encoder short version string, then nine single-purpose fields before the delays.
        if (pos + 9 + 1 + 1 + 4 + 2 + 2 + 1 + 1 + 3 <= data.Length)
        {
            var encoder = data.Slice(pos, 4);
            pos += 9;                       // version string
            pos += 1;                       // Info Tag revision + VBR method
            pos += 1;                       // lowpass filter value
            pos += 4;                       // ReplayGain peak
            pos += 2;                       // radio ReplayGain
            pos += 2;                       // audiophile ReplayGain
            pos += 1;                       // encoding flags + ATH type
            pos += 1;                       // ABR bitrate, or minimal bitrate

            // Only these three writers are trusted to have filled the field. FFmpeg checks the
            // same three: a tag from anything else may carry 24 bits of something that is not a
            // pair of paddings, and acting on it would trim real audio.
            if (encoder.SequenceEqual("LAME"u8) ||
                encoder.SequenceEqual("Lavf"u8) ||
                encoder.SequenceEqual("Lavc"u8))
            {
                uint delays = (uint)(data[pos] << 16 | data[pos + 1] << 8 | data[pos + 2]);
                startPad = (int)(delays >> 12);
                endPad = (int)(delays & 4095);
                hasEncoderDelay = true;
            }
        }

        return new XingHeader
        {
            TotalFrames = totalFrames,
            TotalBytes = totalBytes,
            TocData = tocData,
            IsCbrInfoTag = isInfo,
            StartPad = startPad,
            EndPad = endPad,
            HasEncoderDelay = hasEncoderDelay
        };
    }
    
    private static XingHeader? ParseVbriHeader(ReadOnlySpan<byte> data)
    {
        // VBRI header format
        if (data.Length < 26)
            return null;
        
        // Skip "VBRI" tag and version (2 bytes)
        uint totalBytes = BinaryPrimitives.ReadUInt32BigEndian(data[10..14]);
        uint totalFrames = BinaryPrimitives.ReadUInt32BigEndian(data[14..18]);
        
        return new XingHeader
        {
            TotalFrames = totalFrames,
            TotalBytes = totalBytes,
            TocData = null
        };
    }
    
    /// <summary>
    /// Xing/VBRI VBR header information.
    /// </summary>
    private readonly struct XingHeader
    {
        public uint TotalFrames { get; init; }
        public uint TotalBytes { get; init; }
        public byte[]? TocData { get; init; }

        /// <summary>
        /// True when the tag was spelled "Info" rather than "Xing", which the writer uses to say
        /// the file is constant bitrate. FFmpeg keeps this as <c>mp3->is_cbr</c>. Recorded here
        /// but not yet acted on: <see cref="IsVbr"/> is currently true for either spelling, and
        /// Stage 3's duration work is built on that, so changing it is its own increment.
        /// </summary>
        public bool IsCbrInfoTag { get; init; }

        /// <summary>Samples of encoder priming at the start, from the LAME extension.</summary>
        public int StartPad { get; init; }

        /// <summary>Samples of padding at the end, from the LAME extension.</summary>
        public int EndPad { get; init; }

        /// <summary>
        /// Whether the paddings above were actually present and written by a writer we trust.
        /// Zero is a legitimate padding, so it cannot double as "absent".
        /// </summary>
        public bool HasEncoderDelay { get; init; }
    }
}
