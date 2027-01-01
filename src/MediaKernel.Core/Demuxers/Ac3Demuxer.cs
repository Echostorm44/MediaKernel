// MediaKernel - AC-3 (Dolby Digital) Elementary Stream Demuxer
// Parses raw AC-3 audio elementary streams (.ac3, .a52 files)
// Reference: VLC's demux/mpeg/es.c, ATSC A/52

using System.Buffers;
using MediaKernel.Core.Codecs.AC3;

namespace MediaKernel.Core.Demuxers;

/// <summary>
/// Result from probing a stream for AC-3 audio content.
/// </summary>
public readonly struct Ac3ProbeResult
{
    /// <summary>Whether valid AC-3 audio content was detected.</summary>
    public bool IsAc3 { get; init; }
    
    /// <summary>Confidence level 0-100.</summary>
    public int Confidence { get; init; }
    
    /// <summary>Whether this is E-AC-3 (Enhanced AC-3).</summary>
    public bool IsEnhancedAc3 { get; init; }
    
    /// <summary>Sample rate in Hz.</summary>
    public int SampleRate { get; init; }
    
    /// <summary>Number of audio channels.</summary>
    public int ChannelCount { get; init; }
    
    /// <summary>Bitrate in bps.</summary>
    public int Bitrate { get; init; }
}

/// <summary>
/// Demuxer for raw AC-3/E-AC-3 (Dolby Digital) audio elementary streams.
/// </summary>
public sealed class Ac3Demuxer : IDisposable
{
    /// <summary>
    /// ac3_eac3_probe (libavformat/ac3dec.c), as ac3_probe (<paramref name="expectEac3"/> false)
    /// and eac3_probe (true): the longest chain of sync frames - straight or byte-swapped - each
    /// with a valid header and a frame CRC of zero, from every sync word in the buffer. Scores
    /// only when the frames are of the expected codec (any bitstream id above 10 is E-AC-3).
    /// </summary>
    public static int Ac3Eac3Probe(ReadOnlySpan<byte> p, bool expectEac3)
    {
        int maxFrames, firstFrames = 0, frames;
        int buf, buf2, end;
        bool codecIsEac3 = false;
        Span<byte> buf3 = new byte[4096];

        // AVProbeData is padded with zeros past its end; reads that run off the buffer see them.
        byte At(ReadOnlySpan<byte> data, int index) => index < data.Length ? data[index] : (byte)0;

        maxFrames = 0;
        buf = 0;
        end = p.Length;

        for (; buf < end; buf++)
        {
            if (buf > 0 && !(At(p, buf) == 0x0B && At(p, buf + 1) == 0x77)
                        && !(At(p, buf) == 0x77 && At(p, buf + 1) == 0x0B))
                continue;
            buf2 = buf;
            bool swapped = At(p, buf) == 0x77 && At(p, buf + 1) == 0x0B;

            for (frames = 0; buf2 < end; frames++)
            {
                byte bitstreamId;
                ushort frameSize;
                int i, ret;

                if (At(p, buf2) == 0x01 && At(p, buf2 + 1) == 0x10)
                {
                    if (buf2 + 16 > end)
                        break;
                    buf2 += 16;
                }
                if (swapped)
                {
                    for (i = 0; i < 8; i += 2)
                    {
                        buf3[i] = At(p, buf2 + i + 1);
                        buf3[i + 1] = At(p, buf2 + i);
                    }
                    ret = Ac3Parser.AvAc3ParseHeader(buf3[..8], out bitstreamId, out frameSize);
                }
                else
                {
                    ret = Ac3Parser.AvAc3ParseHeader(p[buf2..end], out bitstreamId, out frameSize);
                }
                if (ret < 0)
                    break;
                if (buf2 + frameSize > end)
                    break;
                if (swapped)
                {
                    for (i = 8; i < frameSize; i += 2)
                    {
                        buf3[i] = p[buf2 + i + 1];
                        buf3[i + 1] = p[buf2 + i];
                    }
                    if (MediaKernel.Core.Codecs.Audio.Flac.FlacDecoder.CalculateCrc16(buf3[2..frameSize]) != 0)
                        break;
                }
                else
                {
                    if (MediaKernel.Core.Codecs.Audio.Flac.FlacDecoder.CalculateCrc16(p.Slice(buf2 + 2, frameSize - 2)) != 0)
                        break;
                }
                if (bitstreamId > 10)
                    codecIsEac3 = true;
                buf2 += frameSize;
            }
            maxFrames = Math.Max(maxFrames, frames);
            if (buf == 0)
                firstFrames = frames;
        }
        if (codecIsEac3 != expectEac3) return 0;
        // keep this in sync with mp3 probe, both need to avoid
        // issues with MPEG-files!
        if (firstFrames >= 7) return MpegAudioDemuxer.AvprobeScoreExtension + 1;
        else if (maxFrames > 200) return MpegAudioDemuxer.AvprobeScoreExtension;
        else if (maxFrames >= 4) return MpegAudioDemuxer.AvprobeScoreExtension / 2;
        else if (maxFrames >= 1) return 1;
        else return 0;
    }

    private const int MaxSyncSearchSize = 16384;

    /// <summary>Bytes of a sync frame that must be present for its header to be read.</summary>
    private const int Ac3HeaderBytes = 7;

    private readonly Stream _stream;
    private long _streamLength;
    private Ac3SyncFrame _firstFrameHeader;
    private long _currentPts;
    private long _clockBaseTicks;
    private long _clockSamples;
    private int _clockRate;
    private long _lastFrameStartPts;
    private long _frameDurationTicks;
    private int _outputFrameBytes;
    private int _frameCount;
    private long _dataStartPosition;

    /// <summary>Where the first frame begins, in bytes.</summary>
    public long DataStart => _dataStartPosition;
    private byte[] _readBuffer = new byte[4096];
    private bool _disposed;
    private bool _bigEndian;
    
    /// <summary>Whether the stream is E-AC-3 (Enhanced AC-3).</summary>
    public bool IsEnhancedAc3 => _firstFrameHeader.IsEnhancedAc3;
    
    /// <summary>Sample rate in Hz.</summary>
    public int SampleRate => _firstFrameHeader.SampleRate;
    
    /// <summary>Number of audio channels (including LFE).</summary>
    public int ChannelCount => _firstFrameHeader.TotalChannels;
    
    /// <summary>Bitrate in bps.</summary>
    public int Bitrate => _firstFrameHeader.Bitrate;
    
    /// <summary>Duration of the stream.</summary>
    public TimeSpan Duration { get; private set; }
    
    /// <summary>Codec identifier.</summary>
    public string Codec => _firstFrameHeader.IsEnhancedAc3 ? "eac3" : "ac3";
    
    /// <summary>Creates a new AC-3 demuxer.</summary>
    /// <param name="stream">Source stream containing raw AC-3 data.</param>
    public Ac3Demuxer(Stream stream)
    {
        _stream = stream ?? throw new ArgumentNullException(nameof(stream));
    }
    
    /// <summary>
    /// Probes a stream to check if it contains valid AC-3 audio data.
    /// </summary>
    /// <param name="stream">Stream to probe (position will be reset).</param>
    /// <returns>Probe result with detection info.</returns>
    public static Ac3ProbeResult Probe(Stream stream)
    {
        if (!stream.CanSeek)
            return new Ac3ProbeResult { IsAc3 = false };
        
        long startPosition = stream.Position;
        
        try
        {
            // Deliberately not derived from stream.Length: a live stream reports no length,
            // and Read simply returns fewer bytes when the source has fewer to give.
            int probeSize = MaxSyncSearchSize;
            if (probeSize < 7)
                return new Ac3ProbeResult { IsAc3 = false };
            
            byte[] buffer = new byte[probeSize];
            int bytesRead = stream.ReadAtLeast(buffer.AsSpan(0, probeSize), probeSize, throwOnEndOfStream: false);
            if (bytesRead < 7)
                return new Ac3ProbeResult { IsAc3 = false };
            
            var data = buffer.AsSpan(0, bytesRead);
            
            // Try to find AC-3 sync (0x0B77 or byte-swapped 0x770B)
            int syncOffset = FindAc3Sync(data, out bool bigEndian);
            if (syncOffset < 0)
                return new Ac3ProbeResult { IsAc3 = false };
            
            var frameData = data[syncOffset..];
            if (bigEndian)
            {
                frameData = SwapBytes(frameData);
            }
            
            // Try to parse first frame
            if (!Ac3FrameParser.TryParseHeader(frameData, out var header))
                return new Ac3ProbeResult { IsAc3 = false };
            
            int confidence = 60;
            
            // Verify by checking next frame
            int nextFrameOffset = syncOffset + header.FrameSize;
            if (nextFrameOffset + 7 <= bytesRead)
            {
                var nextData = data[nextFrameOffset..];
                if (bigEndian)
                    nextData = SwapBytes(nextData);
                
                if (Ac3FrameParser.TryParseHeader(nextData, out var nextHeader))
                {
                    if (nextHeader.SampleRate == header.SampleRate &&
                        nextHeader.TotalChannels == header.TotalChannels)
                    {
                        confidence = 90;
                    }
                }
            }
            
            return new Ac3ProbeResult
            {
                IsAc3 = true,
                Confidence = confidence,
                IsEnhancedAc3 = header.IsEnhancedAc3,
                SampleRate = header.SampleRate,
                ChannelCount = header.TotalChannels,
                Bitrate = header.Bitrate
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
    /// <returns>True if valid AC-3 was found.</returns>
    public bool Parse()
    {
        _streamLength = _stream.CanSeek ? _stream.Length : 0;
        
        var buffer = ArrayPool<byte>.Shared.Rent(MaxSyncSearchSize);
        try
        {
            long initialPosition = _stream.CanSeek ? _stream.Position : 0;
            int bytesRead = _stream.ReadAtLeast(buffer.AsSpan(0, MaxSyncSearchSize), MaxSyncSearchSize, throwOnEndOfStream: false);
            if (bytesRead < 7)
                return false;
            
            var data = buffer.AsSpan(0, bytesRead);
            
            // Find first AC-3 sync
            int syncOffset = FindAc3Sync(data, out _bigEndian);
            if (syncOffset < 0)
                return false;
            
            _dataStartPosition = initialPosition + syncOffset;
            
            var frameData = data[syncOffset..];
            if (_bigEndian)
            {
                frameData = SwapBytes(frameData);
            }
            
            // Parse first frame header
            if (!Ac3FrameParser.TryParseHeader(frameData, out _firstFrameHeader))
                return false;

            // Samples per frame comes from the header's own block count, not a constant. Only
            // AC-3 always has six blocks.
            _frameDurationTicks = TimeSpan.TicksPerSecond * _firstFrameHeader.SamplesPerFrame
                                / _firstFrameHeader.SampleRate;

            _outputFrameBytes = MeasureOutputFrame(frameData);

            // Estimate duration
            EstimateDuration();
            
            // Reset to data start
            if (_stream.CanSeek)
            {
                _stream.Position = _dataStartPosition;
            }
            
            _currentPts = 0;
            _clockRate = 0;
            _lastFrameStartPts = 0;
            _frameCount = 0;
            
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
        // Read sync word and header
        int bytesRead = _stream.ReadAtLeast(_readBuffer.AsSpan(0, 8), 8, throwOnEndOfStream: false);
        if (bytesRead < 7)
            return null;
        
        // Check for sync word
        var headerData = _readBuffer.AsSpan(0, bytesRead);
        if (_bigEndian)
        {
            // Swap for parsing
            for (int i = 0; i < bytesRead - 1; i += 2)
            {
                (headerData[i], headerData[i + 1]) = (headerData[i + 1], headerData[i]);
            }
        }
        
        // Find sync if needed
        int attempts = 0;
        while (!HasAc3SyncWord(headerData) && attempts < 1000)
        {
            int syncOffset = FindAc3Sync(headerData, out bool newBigEndian);
            if (syncOffset > 0 && syncOffset < bytesRead - 7)
            {
                // Move to sync position
                Array.Copy(_readBuffer, syncOffset, _readBuffer, 0, bytesRead - syncOffset);
                int additional = _stream.ReadAtLeast(_readBuffer.AsSpan(bytesRead - syncOffset, syncOffset), syncOffset, throwOnEndOfStream: false);
                bytesRead = bytesRead - syncOffset + additional;
                _bigEndian = newBigEndian;
                headerData = _readBuffer.AsSpan(0, bytesRead);
                if (_bigEndian)
                {
                    for (int i = 0; i < bytesRead - 1; i += 2)
                    {
                        (headerData[i], headerData[i + 1]) = (headerData[i + 1], headerData[i]);
                    }
                }
            }
            else
            {
                bytesRead = _stream.ReadAtLeast(_readBuffer.AsSpan(0, 8), 8, throwOnEndOfStream: false);
                if (bytesRead < 7)
                    return null;
                headerData = _readBuffer.AsSpan(0, bytesRead);
                if (_bigEndian)
                {
                    for (int i = 0; i < bytesRead - 1; i += 2)
                    {
                        (headerData[i], headerData[i + 1]) = (headerData[i + 1], headerData[i]);
                    }
                }
            }
            attempts++;
        }
        
        if (!HasAc3SyncWord(headerData))
            return null;
        
        // Parse header
        if (!Ac3FrameParser.TryParseHeader(headerData, out var header))
            return null;
        
        // Ensure buffer is large enough
        if (_readBuffer.Length < header.FrameSize)
        {
            Array.Resize(ref _readBuffer, header.FrameSize);
        }
        
        // Read remaining bytes of the frame
        // A file cut inside its last frame gives what there is of it. The decoder makes up the rest,
        // as FFmpeg's does.
        int frameBytes = header.FrameSize;
        int bytesNeeded = header.FrameSize - bytesRead;
        if (bytesNeeded > 0)
        {
            frameBytes = bytesRead
                + _stream.ReadAtLeast(_readBuffer.AsSpan(bytesRead, bytesNeeded), bytesNeeded, throwOnEndOfStream: false);
        }
        
        // The frame goes out as a window onto the read buffer rather than a copy: see the
        // lifetime note on DemuxerPacket.Data. The copy cost about a kilobyte of garbage per
        // packet, which over an hour of playback is a great deal of collector work for a
        // buffer nothing holds past the next read.
        // A big-endian stream is byte-swapped in place, which it could not be when the
        // destination was a fresh array and the source was this same buffer.
        if (_bigEndian)
        {
            for (int i = 0; i < frameBytes - 1; i += 2)
                (_readBuffer[i], _readBuffer[i + 1]) = (_readBuffer[i + 1], _readBuffer[i]);
        }

        var frameData = _readBuffer.AsMemory(0, frameBytes);

        // A DEPENDENT SYNC FRAME CARRIES NO TIME OF ITS OWN. It extends the frame the independent
        // one before it began, so it repeats that frame's timestamp and claims none of the
        // timeline: advancing the clock for it would run the stream out at twice its real rate.
        // Taken from this frame's own block count rather than the opening frame's, so a stream
        // that changes geometry part way through still advances by what it actually carries.
        long frameTicks = TimeSpan.TicksPerSecond * header.SamplesPerFrame / header.SampleRate;

        if (header.StartsNewFrame)
        {
            // From the running sample count: 32 ms at 48 kHz is a whole number of ticks, and
            // 1536 samples at 44.1 kHz is not.
            if (header.SampleRate != _clockRate)
            {
                _clockBaseTicks = _currentPts;
                _clockSamples = 0;
                _clockRate = header.SampleRate;
            }

            _lastFrameStartPts = _currentPts;
            _clockSamples += header.SamplesPerFrame;
            _currentPts = _clockBaseTicks + _clockSamples * TimeSpan.TicksPerSecond / _clockRate;
            _frameCount++;
        }

        long pts = _lastFrameStartPts;

        // FFmpeg's parser hands the core and its dependents out as ONE packet (ac3_sync sets
        // new_frame_start, and the parser accumulates until the next one). We emit them
        // separately, which is visible only to something decoding E-AC-3, and nothing does yet -
        // the decoder registers for "ac3" alone. Combining them belongs with that decoder, where
        // there is a test that can tell whether it worked.
        return new DemuxerPacket(
            trackId: 0,
            presentationTimestamp: pts,
            decodeTimestamp: pts,
            duration: header.StartsNewFrame ? frameTicks : 0,
            isKeyframe: true,
            data: frameData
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
        
        if (Duration <= TimeSpan.Zero)
            return SeekResult.Failed("Duration unknown");
        
        // Calculate approximate position based on timestamp ratio
        double ratio = timestamp.TotalSeconds / Duration.TotalSeconds;
        long audioDataSize = _streamLength - _dataStartPosition;
        long targetPosition = _dataStartPosition + (long)(audioDataSize * ratio);
        
        _stream.Position = Math.Max(_dataStartPosition, Math.Min(targetPosition, _streamLength));
        
        // Find next sync
        var buffer = ArrayPool<byte>.Shared.Rent(4096);
        try
        {
            int bytesRead = _stream.Read(buffer, 0, buffer.Length);
            int syncOffset = FindAc3Sync(buffer.AsSpan(0, bytesRead), out bool bigEndian);
            
            if (syncOffset >= 0)
            {
                _stream.Position = _stream.Position - bytesRead + syncOffset;
                _bigEndian = bigEndian;
            }
            else
            {
                _stream.Position = _dataStartPosition;
                _currentPts = 0;
                _lastFrameStartPts = 0;
                return SeekResult.Failed("Could not find sync after seek");
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
        
        _currentPts = timestamp.Ticks;
        _clockRate = 0;
        _lastFrameStartPts = _currentPts;
        return SeekResult.Succeeded(_currentPts, isApproximate: true);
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
            CodecId = Codec,
            Name = _firstFrameHeader.IsEnhancedAc3 ? "E-AC-3 (Dolby Digital Plus)" : "AC-3 (Dolby Digital)",
            SampleRate = _firstFrameHeader.SampleRate,
            ChannelCount = _firstFrameHeader.TotalChannels,
            BitsPerSample = 16
        };
    }
    
    /// <inheritdoc/>
    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
        }
    }
    
    private static int FindAc3Sync(ReadOnlySpan<byte> data, out bool bigEndian)
    {
        bigEndian = false;
        
        for (int i = 0; i < data.Length - 1; i++)
        {
            // Check little-endian: 0x0B 0x77
            if (data[i] == 0x0B && data[i + 1] == 0x77)
            {
                bigEndian = false;
                return i;
            }
            // Check big-endian: 0x77 0x0B
            if (data[i] == 0x77 && data[i + 1] == 0x0B)
            {
                bigEndian = true;
                return i;
            }
        }
        
        return -1;
    }
    
    private static bool HasAc3SyncWord(ReadOnlySpan<byte> data)
    {
        if (data.Length < 2)
            return false;
        return data[0] == 0x0B && data[1] == 0x77;
    }
    
    private static Span<byte> SwapBytes(ReadOnlySpan<byte> data)
    {
        byte[] swapped = new byte[data.Length];
        for (int i = 0; i < data.Length - 1; i += 2)
        {
            swapped[i] = data[i + 1];
            swapped[i + 1] = data[i];
        }
        if ((data.Length & 1) == 1)
        {
            swapped[data.Length - 1] = data[data.Length - 1];
        }
        return swapped;
    }
    
    /// <summary>
    /// The bytes one frame of OUTPUT occupies: the independent sync frame plus every dependent one
    /// that extends it. 0 when the opening header could not be read.
    /// </summary>
    /// <remarks>
    /// This is the unit a duration estimate has to divide by, and it is not the same as a sync
    /// frame. A 7.1 E-AC-3 stream is commonly a 5.1 AC-3 core of 2,304 bytes followed by a
    /// dependent E-AC-3 frame of another 2,304 carrying the two extra channels - two sync frames,
    /// 4,608 bytes, ONE frame of 1,536 samples. Dividing by the core's size alone says twice the
    /// real length, which is how a five-second file came to be reported as ten.
    ///
    /// Only the head of the stream is walked, which makes this an estimate in exactly the way
    /// dividing by an average frame size already was: a stream whose geometry changes part way
    /// through gets the opening frame's shape applied throughout. ffprobe's own figure for these
    /// files is file size over bit rate, which makes the same assumption.
    /// </remarks>
    private int MeasureOutputFrame(ReadOnlySpan<byte> data)
    {
        if (!Ac3FrameParser.TryParseHeader(data, out Ac3SyncFrame first) || first.FrameSize <= 0)
            return 0;

        int total = first.FrameSize;

        // Every dependent sync frame immediately after it belongs to the same output frame.
        while (total + Ac3HeaderBytes <= data.Length
               && Ac3FrameParser.TryParseHeader(data[total..], out Ac3SyncFrame next)
               && next.FrameSize > 0
               && !next.StartsNewFrame)
        {
            total += next.FrameSize;
        }

        return total;
    }

    private void EstimateDuration()
    {
        if (_streamLength <= 0 || _firstFrameHeader.SampleRate <= 0)
            return;

        long audioDataSize = _streamLength - _dataStartPosition;

        if (_outputFrameBytes > 0)
        {
            // Estimate frames from the size of one whole frame of output
            double estimatedFrames = (double)audioDataSize / _outputFrameBytes;
            double samplesTotal = estimatedFrames * _firstFrameHeader.SamplesPerFrame;
            Duration = TimeSpan.FromSeconds(samplesTotal / _firstFrameHeader.SampleRate);
        }
        else if (_firstFrameHeader.Bitrate > 0)
        {
            // Fallback to bitrate calculation
            double seconds = audioDataSize * 8.0 / _firstFrameHeader.Bitrate;
            Duration = TimeSpan.FromSeconds(seconds);
        }
    }
}
