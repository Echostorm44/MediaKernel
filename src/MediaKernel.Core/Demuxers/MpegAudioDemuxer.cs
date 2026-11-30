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
            
            // Find first sync word
            int syncOffset = Mp3FrameParser.FindSyncWord(data);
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
        // Read frame header
        int bytesRead = _stream.ReadAtLeast(_readBuffer.AsSpan(0, 4), 4, throwOnEndOfStream: false);
        if (bytesRead < 4)
            return null;
        
        // Find sync if needed
        int syncOffset = 0;
        int bufferedBeyondHeader = 0; // Extra bytes in buffer past the 4-byte header
        
        while (!IsSyncWord(_readBuffer.AsSpan(syncOffset, 2)))
        {
            // Try to resync
            syncOffset = Mp3FrameParser.FindSyncWord(_readBuffer.AsSpan(syncOffset, bytesRead - syncOffset));
            if (syncOffset < 0)
            {
                // Try reading more data
                bytesRead = _stream.ReadAtLeast(_readBuffer, _readBuffer.Length, throwOnEndOfStream: false);
                if (bytesRead < 4)
                    return null;
                syncOffset = 0;
            }
        }
        
        // Ensure we have 4 bytes starting at sync
        if (syncOffset > 0)
        {
            // Move data from sync position to start of buffer
            int available = bytesRead - syncOffset;
            if (available > 0 && available <= bytesRead)
                Array.Copy(_readBuffer, syncOffset, _readBuffer, 0, available);
            else
                available = 0;
            // Read remaining bytes to fill 4-byte header
            int needed = 4 - available;
            if (needed > 0)
            {
                int remaining = _stream.ReadAtLeast(_readBuffer.AsSpan(available, needed), needed, throwOnEndOfStream: false);
                if (remaining < needed)
                    return null;
                bufferedBeyondHeader = 0;
            }
            else
            {
                // We already have more bytes than just the header
                bufferedBeyondHeader = available - 4;
            }
        }
        
        // Parse header
        if (!Mp3FrameParser.TryParseHeader(_readBuffer.AsSpan(0, 4), out var header))
            return null;
        
        // Read rest of frame
        int frameDataSize = header.FrameSize - 4;
        if (frameDataSize <= 0)
            return null;
        
        // Ensure buffer is large enough
        if (_readBuffer.Length < header.FrameSize)
        {
            Array.Resize(ref _readBuffer, header.FrameSize);
        }
        
        // Only read bytes we don't already have in the buffer
        int toRead = frameDataSize - bufferedBeyondHeader;
        int frameSize = header.FrameSize;
        if (toRead > 0)
        {
            bytesRead = _stream.ReadAtLeast(_readBuffer.AsSpan(4 + bufferedBeyondHeader, toRead), toRead, throwOnEndOfStream: false);
            if (bytesRead < toRead)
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
                if (bytesRead <= 0)
                    return null;

                frameSize = 4 + bufferedBeyondHeader + bytesRead;

                // The rest of the frame is absent, not zero. Clearing it keeps the decoder
                // reading a defined value rather than the previous frame's bytes, which is
                // what AV_INPUT_BUFFER_PADDING_SIZE does for the C.
                _readBuffer.AsSpan(frameSize, header.FrameSize - frameSize).Clear();
            }
        }
        
        // If we buffered data BEYOND this frame (from the sync search read-ahead),
        // seek the stream back so the next ReadFrame() picks up at the right position.
        int totalBuffered = 4 + bufferedBeyondHeader;
        int excessBytes = totalBuffered - frameSize;
        if (excessBytes > 0 && _stream.CanSeek)
        {
            _stream.Position -= excessBytes;
        }
        
        // The frame goes out as a window onto the read buffer rather than a copy: see the
        // lifetime note on DemuxerPacket.Data. The copy cost about a kilobyte of garbage per
        // packet, which over an hour of playback is a great deal of collector work for a
        // buffer nothing holds past the next read.
        var frameData = _readBuffer.AsMemory(0, frameSize);
        
        long pts = _currentPts;
        long duration = TimeSpan.TicksPerSecond * header.SamplesPerFrame / header.SampleRate;

        _currentPts += duration;
        _frameCount++;

        // The end of the audio, when the LAME tag states it. A frame decodes whole, so the last
        // one yields more audio than the file holds, and only the tag knows how much: the same
        // problem CAF solves with its 'pakt' chunk, solved through the same field. Counting here
        // rather than deriving it from the frame index because a truncated final frame still
        // goes out (see the end-of-stream note above) and the count must follow what was emitted.
        long frameEndSample = _emittedSamples + header.SamplesPerFrame;
        int endTrim = 0;
        long lastSample = LastDiscardSample;
        if (lastSample > 0 && frameEndSample > FirstDiscardSample)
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
            // Use Xing TOC
            double percent = timestamp.TotalSeconds / Duration.TotalSeconds * 100;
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
    
    private void EstimateDuration()
    {
        if (_streamLength <= 0 || _firstFrameHeader.SampleRate <= 0)
            return;
        
        long audioDataSize = _streamLength - _dataStartPosition;
        
        if (_xingHeader.HasValue && _xingHeader.Value.TotalFrames > 0)
        {
            // VBR with Xing: use frame count
            double samplesTotal = (double)_xingHeader.Value.TotalFrames * _firstFrameHeader.SamplesPerFrame;
            Duration = TimeSpan.FromSeconds(samplesTotal / _firstFrameHeader.SampleRate);
        }
        else if (_firstFrameHeader.BitRate > 0)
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
            // THREE CASES, AND ONLY ONE OF THEM COSTS ANYTHING - which is what makes being exact
            // affordable. Measured over 400 no-tag MP3s from the library: 387 are constant
            // bitrate, where the first frame's figure is already exact, and 12 are variable. So
            // the expensive path is needed by about 3% of files, and paying a sequential pass over
            // those is a trade a scanner can make.
            long exactFrames = CountFramesIfVariable(audioDataSize);

            if (exactFrames > 0)
            {
                // Genuinely variable and untagged: the frames were counted, so this is not an
                // estimate at all.
                double samples = (double)exactFrames * _firstFrameHeader.SamplesPerFrame;
                Duration = TimeSpan.FromSeconds(samples / _firstFrameHeader.SampleRate);
            }
            else
            {
                // Nothing could be sampled - a file too short to hold a second frame, or one whose
                // frames do not chain. The first frame's bitrate is then all there is, and it is
                // right for the constant-bitrate case which is what such a file usually is.
                double seconds = audioDataSize * 8.0 / (_firstFrameHeader.BitRate * 1000.0);
                Duration = TimeSpan.FromSeconds(seconds);
            }
        }
    }

    /// <summary>
    /// The exact frame count, but only for a file that needs it: untagged AND variable bitrate.
    /// </summary>
    /// <remarks>
    /// Returns zero when the first frame's bitrate is already the right answer, which is the
    /// common case and costs one sampling window to establish.
    ///
    /// WHY EXACT RATHER THAN SAMPLED, having tried sampled first. Every MPEG audio frame carries a
    /// fixed number of samples, so the duration follows from the frame COUNT - and a count
    /// estimated from a mean frame size inherits whatever bias the sample had. Eight windows
    /// across the fate-suite's mp3-conformance files still read 28% low, because those files are
    /// 95KB and the windows overlapped heavily, weighting whatever happened to sit in the overlap.
    /// A sampled mean is the wrong tool for a quantity that has to be counted.
    ///
    /// WHY IT IS AFFORDABLE. The walk reads headers and skips bodies in one sequential pass, and
    /// it only runs for a file with no Xing or VBRI header whose bitrate actually varies - about
    /// 3% of the no-tag files in the user's library, which is about 2% of the library. Every other
    /// file is answered from a header or from one window.
    ///
    /// MEASURED AGAINST THE EXACT TRUTH RATHER THAN AGAINST FFPROBE, because on this file shape
    /// ffprobe is not a usable oracle: it estimates from the bitrate its probe window measured and
    /// reports 15.56s for a file whose own packet count - 150 packets of 1152 samples at 32 kHz -
    /// says 5.40s. ffprobe contradicts itself by 2.9x there, which is why this gate's duration
    /// comparison for untagged files uses ffprobe's PACKET COUNT and not its duration field.
    /// </remarks>
    private long CountFramesIfVariable(long audioDataSize)
    {
        if (audioDataSize <= 0 || !_stream.CanSeek)
            return 0;

        // One window from the start, which is enough to tell constant from variable: an encoder
        // that varies its bitrate does so within the first few dozen frames.
        if (!LooksVariableBitrate())
            return 0;

        long position = _stream.Position;
        byte[]? buffer = null;

        try
        {
            _stream.Position = _dataStartPosition;

            // POOLED, AND SIZED BY A CONSTANT RATHER THAN BY buffer.Length. This runs once per
            // scanned file, and at fifty thousand files a buffer each is the difference between a
            // scan that allocates and one that does not - Audio-MP3.mp3 sat 1KB under the cost
            // gate's ceiling on these two buffers alone. The constant matters as much as the
            // pooling: a rented array is OVERSIZED, so filling it to its capacity would read
            // bytes left by a previous caller into the frame sizes this counts.
            const int bufferBytes = 256 * 1024;
            buffer = ArrayPool<byte>.Shared.Rent(bufferBytes);
            long frames = 0;
            int have = 0;
            int at = 0;

            while (true)
            {
                if (have - at < 4)
                {
                    // Keep the tail and refill behind it, so a frame header straddling the buffer
                    // boundary is not lost - which would desynchronise the walk and undercount
                    // every frame after it.
                    Buffer.BlockCopy(buffer, at, buffer, 0, have - at);
                    have -= at;
                    at = 0;

                    int got = _stream.Read(buffer, have, bufferBytes - have);
                    if (got <= 0)
                        break;

                    have += got;
                    if (have - at < 4)
                        break;
                }

                if (!Mp3FrameParser.TryParseHeader(new ReadOnlySpan<byte>(buffer, at, have - at),
                                                   out Mp3FrameHeader header)
                    || header.FrameSize < 4
                    || header.SampleRate != _firstFrameHeader.SampleRate)
                {
                    // Not a frame here. A single byte's advance resynchronises without assuming
                    // anything about what the stray byte was.
                    at++;
                    continue;
                }

                frames++;

                if (header.FrameSize <= have - at)
                {
                    at += header.FrameSize;
                }
                else
                {
                    // The body runs past what is buffered: skip the remainder by seeking, which
                    // is cheaper than buffering a frame nobody reads.
                    long skip = header.FrameSize - (have - at);
                    _stream.Position += skip;
                    at = 0;
                    have = 0;
                }

                // A file claiming more frames than a day of audio is malformed or hostile, and
                // walking it is the slow way to find that out.
                if (frames > 10_000_000)
                    return 0;
            }

            return frames;
        }
        catch (IOException)
        {
            return 0;
        }
        finally
        {
            if (buffer is not null)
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
    // CountFramesIfVariable replaced it by counting exactly, which is affordable because it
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
