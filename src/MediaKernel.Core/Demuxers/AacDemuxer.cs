// MediaKernel - AAC Audio Elementary Stream Demuxer
// Parses raw AAC audio elementary streams (.aac, .m4a files with ADTS framing)
// Reference: VLC's demux/mpeg/es.c, ISO/IEC 14496-3

using System.Buffers;
using MediaKernel.Core.Codecs.AAC;

namespace MediaKernel.Core.Demuxers;

/// <summary>
/// Result from probing a stream for AAC audio content.
/// </summary>
public readonly struct AacProbeResult
{
    /// <summary>Whether valid AAC audio content was detected.</summary>
    public bool IsAac { get; init; }
    
    /// <summary>Confidence level 0-100.</summary>
    public int Confidence { get; init; }
    
    /// <summary>Audio object type if detected.</summary>
    public AudioObjectType Profile { get; init; }
    
    /// <summary>Sample rate in Hz.</summary>
    public int SampleRate { get; init; }
    
    /// <summary>Number of audio channels.</summary>
    public int ChannelCount { get; init; }
}

/// <summary>
/// Demuxer for raw AAC audio elementary streams with ADTS framing.
/// </summary>
public sealed class AacDemuxer : IDisposable
{
    /// <summary>
    /// adts_aac_probe (libavformat/aacdec.c): scores the buffer as an ADTS AAC stream by the
    /// longest chain of ADTS headers, each landing on the next. A chain that does not start at
    /// the beginning of the buffer counts only while it is unbroken to the end.
    /// </summary>
    public static int AdtsAacProbe(ReadOnlySpan<byte> p)
    {
        int maxFrames = 0, firstFrames = 0;
        int fsize, frames;
        int buf0 = 0;
        int buf2;
        int buf;
        int end = buf0 + p.Length - 7;

        buf = buf0;

        for (; buf < end; buf = buf2 + 1)
        {
            buf2 = buf;

            for (frames = 0; buf2 < end; frames++)
            {
                uint header = (uint)((p[buf2] << 8) | p[buf2 + 1]);
                if ((header & 0xFFF6) != 0xFFF0)
                {
                    if (buf != buf0)
                    {
                        // Found something that isn't an ADTS header, starting
                        // from a position other than the start of the buffer.
                        // Discard the count we've accumulated so far since it
                        // probably was a false positive.
                        frames = 0;
                    }
                    break;
                }
                fsize = (int)((System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(p[(buf2 + 3)..]) >> 13) & 0x1FFF);
                if (fsize < 7)
                    break;
                fsize = Math.Min(fsize, end - buf2);
                buf2 += fsize;
            }
            maxFrames = Math.Max(maxFrames, frames);
            if (buf == buf0)
                firstFrames = frames;
        }

        if (firstFrames >= 3)
            return MpegAudioDemuxer.AvprobeScoreExtension + 1;
        else if (maxFrames > 100)
            return MpegAudioDemuxer.AvprobeScoreExtension;
        else if (maxFrames >= 3)
            return MpegAudioDemuxer.AvprobeScoreExtension / 2;
        else if (firstFrames >= 1)
            return 1;
        else
            return 0;
    }

    private const int MaxSyncSearchSize = 16384;
    private const int Id3v2HeaderSize = 10;
    
    private readonly Stream _stream;
    private long _streamLength;
    private AdtsHeader _firstFrameHeader;
    private long _currentPts;
    private long _clockBaseTicks;
    private long _clockSamples;
    private long _frameDurationTicks;
    private int _frameCount;
    private long _dataStartPosition;

    /// <summary>Where the first frame begins, in bytes.</summary>
    public long DataStart => _dataStartPosition;
    private byte[] _readBuffer = new byte[4096];
    private bool _disposed;
    
    /// <summary>AAC audio object type/profile.</summary>
    public AudioObjectType Profile => _firstFrameHeader.Profile;
    
    /// <summary>Sample rate in Hz.</summary>
    public int SampleRate => _firstFrameHeader.SampleRate;
    
    /// <summary>Number of audio channels.</summary>
    public int ChannelCount => GetChannelCount(_firstFrameHeader.ChannelConfiguration);
    
    /// <summary>Duration of the stream.</summary>
    public TimeSpan Duration { get; private set; }
    
    /// <summary>Codec identifier.</summary>
    public string Codec => "aac";
    
    /// <summary>Creates a new AAC demuxer.</summary>
    /// <param name="stream">Source stream containing raw AAC data.</param>
    public AacDemuxer(Stream stream)
    {
        _stream = stream ?? throw new ArgumentNullException(nameof(stream));
    }
    
    /// <summary>
    /// Probes a stream to check if it contains valid AAC audio data with ADTS framing.
    /// </summary>
    /// <param name="stream">Stream to probe (position will be reset).</param>
    /// <returns>Probe result with detection info.</returns>
    public static AacProbeResult Probe(Stream stream)
    {
        if (!stream.CanSeek)
            return new AacProbeResult { IsAac = false };
        
        long startPosition = stream.Position;
        
        try
        {
            // Deliberately not derived from stream.Length: a live stream reports no length,
            // and Read simply returns fewer bytes when the source has fewer to give.
            int probeSize = MaxSyncSearchSize;
            if (probeSize < 7)
                return new AacProbeResult { IsAac = false };
            
            byte[] buffer = new byte[probeSize];
            int bytesRead = stream.ReadAtLeast(buffer.AsSpan(0, probeSize), probeSize, throwOnEndOfStream: false);
            if (bytesRead < 7)
                return new AacProbeResult { IsAac = false };
            
            var data = buffer.AsSpan(0, bytesRead);
            
            // Skip ID3v2 tag if present
            int offset = SkipId3v2Tag(data);
            if (offset >= bytesRead - 7)
                return new AacProbeResult { IsAac = false };
            
            // Try to find ADTS sync
            int syncOffset = FindAdtsSync(data[offset..]);
            if (syncOffset < 0)
                return new AacProbeResult { IsAac = false };
            
            offset += syncOffset;
            
            // Try to parse first frame
            if (!AdtsParser.TryParseHeader(data[offset..], out var header))
                return new AacProbeResult { IsAac = false };
            
            int confidence = 60;
            
            // Verify by checking next frame
            int nextFrameOffset = offset + header.FrameLength;
            if (nextFrameOffset + 7 <= bytesRead)
            {
                if (AdtsParser.TryParseHeader(data[nextFrameOffset..], out var nextHeader))
                {
                    // Headers should be consistent
                    if (nextHeader.SampleRate == header.SampleRate &&
                        nextHeader.ChannelConfiguration == header.ChannelConfiguration)
                    {
                        confidence = 90;
                    }
                }
            }
            
            return new AacProbeResult
            {
                IsAac = true,
                Confidence = confidence,
                Profile = header.Profile,
                SampleRate = header.SampleRate,
                ChannelCount = GetChannelCount(header.ChannelConfiguration)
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
    /// <returns>True if valid AAC ADTS was found.</returns>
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
            
            // Skip ID3v2 tag if present. The tag routinely runs past this buffer - embedded cover
            // art alone is often hundreds of kilobytes - so re-read from just beyond it rather than
            // indexing into a span that ends before the audio starts, which threw.
            int tagSize = SkipId3v2Tag(data);
            long bufferBase = initialPosition;
            if (tagSize > 0)
            {
                if (_stream.CanSeek)
                {
                    _stream.Position = initialPosition + tagSize;
                }
                else if (!SkipForward(tagSize - bytesRead))
                {
                    return false;
                }

                bytesRead = _stream.ReadAtLeast(buffer.AsSpan(0, MaxSyncSearchSize), MaxSyncSearchSize,
                                               throwOnEndOfStream: false);
                if (bytesRead < 7)
                    return false;

                data = buffer.AsSpan(0, bytesRead);
                bufferBase = initialPosition + tagSize;
            }
            
            // Find first ADTS sync
            int syncOffset = FindAdtsSync(data);
            if (syncOffset < 0)
                return false;
            
            int offset = syncOffset;
            _dataStartPosition = bufferBase + offset;
            
            // Parse first frame header
            if (!AdtsParser.TryParseHeader(data[offset..], out _firstFrameHeader))
                return false;
            
            // Calculate frame duration (1024 samples per AAC frame)
            _frameDurationTicks = TimeSpan.TicksPerSecond * 1024 / _firstFrameHeader.SampleRate;
            
            // Estimate duration by scanning through file
            EstimateDuration(data, bytesRead, offset);
            
            // Reset to data start
            if (_stream.CanSeek)
            {
                _stream.Position = _dataStartPosition;
            }
            
            RestartClock(0);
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
        if (ReadFully(_readBuffer.AsSpan(0, FixedHeaderBytes)) < FixedHeaderBytes)
            return null;

        // Bytes that are not a header are damage, not the end of the stream. This gave up on the
        // first header that did not parse, so one bad frame ended the file or the station there.
        if ((!AdtsParser.TryParseHeader(_readBuffer, out var header)
             || !header.IsValid || header.SampleRate != _firstFrameHeader.SampleRate)
            && !Resynchronise(out header))
            return null;

        // Ensure buffer is large enough for the full frame
        if (_readBuffer.Length < header.FrameLength)
        {
            Array.Resize(ref _readBuffer, header.FrameLength);
        }

        int rest = header.FrameLength - FixedHeaderBytes;
        if (ReadFully(_readBuffer.AsSpan(FixedHeaderBytes, rest)) < rest)
            return null;

        // The frame goes out as a window onto the read buffer rather than a copy: see the
        // lifetime note on DemuxerPacket.Data. The copy cost about a kilobyte of garbage per
        // packet, which over an hour of playback is a great deal of collector work for a
        // buffer nothing holds past the next read.
        var frameData = _readBuffer.AsMemory(0, header.FrameLength);
        
        long pts = _currentPts;
        
        // From the running sample count. A 1024-sample frame at 44.1 kHz is 232199.54 ticks, and
        // adding 232199 for each one put the clock 3 ms behind the audio every hour.
        _clockSamples += 1024L * (header.RawDataBlocksInFrame + 1);
        _currentPts = _clockBaseTicks
                    + _clockSamples * TimeSpan.TicksPerSecond / _firstFrameHeader.SampleRate;
        _frameCount++;
        
        return new DemuxerPacket(
            trackId: 0,
            presentationTimestamp: pts,
            decodeTimestamp: pts,
            duration: _currentPts - pts,
            isKeyframe: true,  // All audio frames are keyframes
            data: frameData
        );
    }
    
    /// <summary>The part of an ADTS header that is always there; a CRC may follow it.</summary>
    private const int FixedHeaderBytes = 7;

    /// <summary>Room for a chain of the longest frames a 13-bit length can state.</summary>
    private const int AheadBytes = 32 * 1024;

    private byte[] _ahead = [];
    private int _aheadPos;
    private int _aheadEnd;

    /// <summary>How many times <see cref="ReadFrame"/> found something that was not a frame.</summary>
    public int ResyncCount { get; private set; }

    /// <summary>Fills <paramref name="destination"/> from what was read ahead, then the stream.</summary>
    private int ReadFully(Span<byte> destination)
    {
        int taken = Math.Min(destination.Length, _aheadEnd - _aheadPos);
        _ahead.AsSpan(_aheadPos, taken).CopyTo(destination);
        _aheadPos += taken;

        // ReadAtLeast, not Read: a socket returns short reads at any point, and treating one
        // as end of stream truncated a live stream at the first metadata boundary.
        return taken == destination.Length
            ? taken
            : taken + _stream.ReadAtLeast(destination[taken..], destination.Length - taken,
                                          throwOnEndOfStream: false);
    }

    /// <summary>
    /// Finds the next run of frames after the bytes in the read buffer turned out not to start
    /// one, leaving its header there and what follows it ready to be read.
    /// </summary>
    /// <returns>False when the stream ends first, which trailing tags lead to as well.</returns>
    private bool Resynchronise(out AdtsHeader header)
    {
        ResyncCount++;

        if (_ahead.Length == 0)
            _ahead = new byte[AheadBytes];

        // The bytes already read go back on the front: the real frame may start inside them.
        int held = _aheadEnd - _aheadPos;
        _ahead.AsSpan(_aheadPos, held).CopyTo(_ahead.AsSpan(FixedHeaderBytes));
        _readBuffer.AsSpan(0, FixedHeaderBytes).CopyTo(_ahead);
        _aheadPos = 0;
        _aheadEnd = held + FixedHeaderBytes;
        bool ended = false;

        while (true)
        {
            // A chain needs its frames in hand before it proves anything, except at the end.
            while (!ended && _aheadEnd - _aheadPos < AheadBytes / 2)
            {
                held = _aheadEnd - _aheadPos;
                _ahead.AsSpan(_aheadPos, held).CopyTo(_ahead);
                _aheadPos = 0;
                _aheadEnd = held;

                int read = _stream.Read(_ahead, held, AheadBytes / 2 - held);
                ended = read <= 0;
                _aheadEnd += Math.Max(0, read);

                // Three frames in a row settle it without waiting for more of a live stream.
                if (TryFindRun(requireWholeRun: true, out header))
                    return true;
            }

            if (TryFindRun(requireWholeRun: !ended, out header))
                return true;
            if (ended)
                return false;

            // Nothing in all of that. Keep what a frame could still start in.
            _aheadPos = Math.Max(_aheadPos, _aheadEnd - AheadBytes / 4);
        }
    }

    private bool TryFindRun(bool requireWholeRun, out AdtsHeader header)
    {
        for (int at = _aheadPos; at + FixedHeaderBytes <= _aheadEnd; at++)
        {
            var candidate = _ahead.AsSpan(at, _aheadEnd - at);
            if (!AdtsParser.TryParseHeader(candidate, out header) || !header.IsValid
                || header.SampleRate != _firstFrameHeader.SampleRate)
                continue;

            int offset = 0, frames = 0;
            while (frames < SyncChainFrames
                   && AdtsParser.TryParseHeader(candidate[offset..], out var link)
                   && link.IsValid && link.SampleRate == header.SampleRate)
            {
                frames++;
                offset += link.FrameLength;
                if (offset + FixedHeaderBytes > candidate.Length)
                    break;
            }

            bool ranOut = offset + FixedHeaderBytes > candidate.Length;
            if (frames < SyncChainFrames && (requireWholeRun || !ranOut))
                continue;

            candidate[..FixedHeaderBytes].CopyTo(_readBuffer);
            _aheadPos = at + FixedHeaderBytes;
            return true;
        }

        header = default;
        return false;
    }

    private void RestartClock(long ticks)
    {
        _currentPts = _clockBaseTicks = ticks;
        _clockSamples = 0;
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
        
        _aheadPos = _aheadEnd = 0;

        // AAC is typically CBR at the frame level (same samples/frame)
        // Calculate approximate position based on timestamp ratio
        if (Duration > TimeSpan.Zero)
        {
            double ratio = timestamp.TotalSeconds / Duration.TotalSeconds;
            long audioDataSize = _streamLength - _dataStartPosition;
            long targetPosition = _dataStartPosition + (long)(audioDataSize * ratio);
            
            _stream.Position = Math.Max(_dataStartPosition, Math.Min(targetPosition, _streamLength));
        }
        else
        {
            return SeekResult.Failed("Duration unknown");
        }
        
        // Find next sync
        var buffer = ArrayPool<byte>.Shared.Rent(4096);
        try
        {
            int bytesRead = _stream.Read(buffer, 0, buffer.Length);
            int syncOffset = FindAdtsSync(buffer.AsSpan(0, bytesRead));
            
            if (syncOffset >= 0)
            {
                _stream.Position = _stream.Position - bytesRead + syncOffset;
            }
            else
            {
                _stream.Position = _dataStartPosition;
                RestartClock(0);
                return SeekResult.Failed("Could not find sync after seek");
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
        
        RestartClock(timestamp.Ticks);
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
            CodecId = "aac",
            Name = GetProfileName(_firstFrameHeader.Profile),
            SampleRate = _firstFrameHeader.SampleRate,
            ChannelCount = GetChannelCount(_firstFrameHeader.ChannelConfiguration),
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
    
    private static int SkipId3v2Tag(ReadOnlySpan<byte> data)
    {
        if (data.Length < Id3v2HeaderSize)
            return 0;
        
        if (data[0] == 'I' && data[1] == 'D' && data[2] == '3')
        {
            int size = ((data[6] & 0x7F) << 21) |
                       ((data[7] & 0x7F) << 14) |
                       ((data[8] & 0x7F) << 7) |
                       (data[9] & 0x7F);
            
            return Id3v2HeaderSize + size;
        }
        
        return 0;
    }
    
    /// <summary>Reads and discards <paramref name="count"/> bytes, for a stream that cannot seek.</summary>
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

    /// <summary>How many frames after the first must line up before a sync is believed.</summary>
    private const int SyncChainFrames = 3;

    private static int FindAdtsSync(ReadOnlySpan<byte> data)
    {
        for (int i = 0; i < data.Length - 1; i++)
        {
            if (data[i] == 0xFF && (data[i + 1] & 0xF0) == 0xF0 &&
                i + 7 <= data.Length && AdtsParser.TryParseHeader(data[i..], out _) &&
                ChainsFromHere(data[i..]))
            {
                return i;
            }
        }
        return -1;
    }

    /// <summary>
    /// Whether a run of frames links up from this position, each one's length landing on the next
    /// header. MPEG audio shares ADTS's twelve sync bits, so a single valid-looking header is not
    /// evidence - an MP3 stream will supply one. Runs out of data rather than failing, so a short
    /// probe buffer still accepts a genuine stream.
    /// </summary>
    private static bool ChainsFromHere(ReadOnlySpan<byte> data)
    {
        int offset = 0;
        for (int frame = 0; frame < SyncChainFrames; frame++)
        {
            if (!AdtsParser.TryParseHeader(data[offset..], out var header) || !header.IsValid)
                return false;
            if (header.FrameLength <= header.HeaderSize)
                return false;

            offset += header.FrameLength;
            if (offset + 7 > data.Length)
                return true;
        }

        return true;
    }
    
    /// <summary>
    /// A file small enough to walk without anyone noticing: a five-minute track at 128 kbps.
    /// </summary>
    private const long WalkIsCheapBelow = 5 * 1024 * 1024;

    /// <summary>
    /// Whether <see cref="Duration"/> is a guess from the size of the first frames. ADTS has no
    /// header to state a length in, so only counting the frames gives the real one.
    /// </summary>
    public bool DurationIsEstimated { get; private set; }

    /// <summary>Count every frame however large the file is, instead of estimating.</summary>
    public bool CountFramesWhenUndeclared { get; init; }

    private void EstimateDuration(ReadOnlySpan<byte> initialData, int dataLength, int startOffset)
    {
        if (_streamLength <= 0 || _firstFrameHeader.SampleRate <= 0)
            return;

        long audioDataSize = _streamLength - _dataStartPosition;

        if (CountFramesWhenUndeclared || audioDataSize <= WalkIsCheapBelow)
        {
            Duration = TimeSpan.FromTicks(CountSamples() * TimeSpan.TicksPerSecond
                                          / _firstFrameHeader.SampleRate);
            return;
        }

        // The mean size of the first frames, which is all that has been read.
        int frameCount = 0;
        int totalBytes = 0;
        int offset = startOffset;

        while (offset + FixedHeaderBytes < dataLength
               && AdtsParser.TryParseHeader(initialData[offset..], out var header))
        {
            frameCount += header.RawDataBlocksInFrame + 1;
            totalBytes += header.FrameLength;
            offset += header.FrameLength;
        }

        if (frameCount > 0)
        {
            double estimatedFrames = audioDataSize * (double)frameCount / totalBytes;
            Duration = TimeSpan.FromSeconds(estimatedFrames * 1024 / _firstFrameHeader.SampleRate);
            DurationIsEstimated = true;
        }
    }

    /// <summary>Samples in the whole file, by reading it exactly as playback will.</summary>
    private long CountSamples()
    {
        _stream.Position = _dataStartPosition;
        RestartClock(0);

        while (ReadFrame() is not null)
        {
        }

        long samples = _clockSamples;
        _aheadPos = _aheadEnd = 0;
        ResyncCount = 0;
        return samples;
    }

    private static string GetProfileName(AudioObjectType profile)
    {
        return profile switch
        {
            AudioObjectType.AacMain => "AAC Main",
            AudioObjectType.AacLowComplexity => "AAC-LC",
            AudioObjectType.AacScalableSampleRate => "AAC-SSR",
            AudioObjectType.AacLongTermPrediction => "AAC-LTP",
            AudioObjectType.SpectralBandReplication => "HE-AAC (SBR)",
            AudioObjectType.AacScalable => "AAC Scalable",
            AudioObjectType.ParametricStereo => "HE-AACv2 (PS)",
            _ => "AAC"
        };
    }
    
    private static int GetChannelCount(ChannelConfiguration config)
    {
        return config switch
        {
            ChannelConfiguration.Mono => 1,
            ChannelConfiguration.Stereo => 2,
            ChannelConfiguration.ThreeChannels => 3,
            ChannelConfiguration.FourChannels => 4,
            ChannelConfiguration.FiveChannels => 5,
            ChannelConfiguration.FivePointOne => 6,
            ChannelConfiguration.SevenPointOne => 8,
            _ => 2  // Default to stereo for unknown
        };
    }
}
