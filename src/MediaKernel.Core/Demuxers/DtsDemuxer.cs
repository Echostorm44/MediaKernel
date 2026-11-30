// MediaKernel - DTS (Digital Theater Systems) Elementary Stream Demuxer
// Parses raw DTS audio elementary streams (.dts files)
// Reference: VLC's demux/mpeg/es.c, ETSI TS 102 114

using System.Buffers;
using MediaKernel.Core.Packetizers;

namespace MediaKernel.Core.Demuxers;

/// <summary>
/// Result from probing a stream for DTS audio content.
/// </summary>
public readonly struct DtsProbeResult
{
    /// <summary>Whether valid DTS audio content was detected.</summary>
    public bool IsDts { get; init; }
    
    /// <summary>Confidence level 0-100.</summary>
    public int Confidence { get; init; }
    
    /// <summary>DTS profile (DTS, DTS-HD, DTS Express).</summary>
    public DtsProfile Profile { get; init; }
    
    /// <summary>Sync word type detected.</summary>
    public DtsSyncType SyncType { get; init; }
    
    /// <summary>Sample rate in Hz.</summary>
    public int SampleRate { get; init; }
    
    /// <summary>Number of audio channels (including LFE).</summary>
    public int ChannelCount { get; init; }
    
    /// <summary>Bitrate in bps.</summary>
    public int Bitrate { get; init; }
}

/// <summary>
/// Demuxer for raw DTS (Digital Theater Systems) audio elementary streams.
/// Supports DTS Core, DTS-HD Master Audio, DTS-HD High Resolution, and DTS Express.
/// </summary>
public sealed class DtsDemuxer : IDisposable
{
    private const int MaxSyncSearchSize = 16384;
    private const int MinHeaderSize = 14;
    
    private readonly Stream _stream;
    private long _streamLength;
    private DtsFrameHeader _firstFrameHeader;
    private long _currentPts;
    private long _frameDurationTicks;
    private int _frameCount;
    private long _dataStartPosition;
    private byte[] _readBuffer = new byte[8192];
    private bool _disposed;
    
    /// <summary>DTS profile type (DTS Core, DTS-HD, DTS Express).</summary>
    public DtsProfile Profile => _firstFrameHeader.Profile;
    
    /// <summary>Sync word type detected.</summary>
    public DtsSyncType SyncType => _firstFrameHeader.SyncType;
    
    /// <summary>Sample rate in Hz.</summary>
    public int SampleRate => _firstFrameHeader.SampleRate;
    
    /// <summary>Number of audio channels (including LFE).</summary>
    public int ChannelCount => _firstFrameHeader.TotalChannels;
    
    /// <summary>Bitrate in bps.</summary>
    public int Bitrate => _firstFrameHeader.Bitrate;
    
    /// <summary>Number of samples per frame.</summary>
    public int SamplesPerFrame => _firstFrameHeader.SampleCount;
    
    /// <summary>Duration of the stream.</summary>
    public TimeSpan Duration { get; private set; }
    
    /// <summary>Codec identifier.</summary>
    public string Codec => _firstFrameHeader.Profile switch
    {
        DtsProfile.DtsHd => "dtshd",
        DtsProfile.DtsExpress => "dtse",
        _ => "dts"
    };
    
    /// <summary>Creates a new DTS demuxer.</summary>
    /// <param name="stream">Source stream containing raw DTS data.</param>
    public DtsDemuxer(Stream stream)
    {
        _stream = stream ?? throw new ArgumentNullException(nameof(stream));
    }
    
    /// <summary>
    /// Probes a stream to check if it contains valid DTS audio data.
    /// </summary>
    /// <param name="stream">Stream to probe (position will be reset).</param>
    /// <returns>Probe result with detection info.</returns>
    /// <summary>
    /// <c>dts_probe</c> (libavformat/dtsdec.c): how convincingly a buffer is DTS.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>It replaces a frame-chain test that scored half what ffmpeg scores</b>, which made DTS
    /// lose ties it should win: the chain test could only return
    /// <c>AVPROBE_SCORE_EXTENSION / 2</c>, while every other raw probe in the same vote can
    /// return more.
    /// </para>
    /// <para>
    /// <b>It counts markers rather than following a chain, and the counting is per sample rate.</b>
    /// The marker index is the sync-word kind plus four times the header's <c>sr_code</c>, so
    /// sixteen frames that agree on both beat sixteen scattered sync words that do not - which
    /// is what a chain test cannot tell apart.
    /// </para>
    /// <para>
    /// <b>The scan STARTS at 4096 bytes in</b>, not at zero. That is deliberate in the C and is
    /// the opposite of what a chain test does: a buffer whose DTS frames begin immediately is
    /// also a buffer whose first 4 KiB could be anything, and skipping it costs nothing when a
    /// real stream has a frame every few kilobytes.
    /// </para>
    /// <para>
    /// <b>The <c>diff</c> test is a silence rejector and it is load-bearing.</b> It sums the
    /// absolute difference between 16-bit values four bytes apart and requires an average above
    /// 600: a buffer of zeroes or of a slowly varying constant can accumulate sync words by
    /// chance, and without this it would be reported as DTS. The EXSS path has no such test
    /// because its header carries a CRC.
    /// </para>
    /// </remarks>
    public static int DtsProbe(ReadOnlySpan<byte> buf)
    {
        const int CoreFrameHeaderSize = 18;     // DCA_CORE_FRAME_HEADER_SIZE

        if (buf.Length < 6)
            return 0;

        uint state = 0xFFFFFFFFu;
        Span<int> markers = stackalloc int[4 * 16];
        markers.Clear();

        int exssMarkers = 0, exssNextPos = 0;
        long diff = 0;
        int diffCount = 1;

        var header = new byte[CoreFrameHeaderSize + 64];
        var converted = new byte[CoreFrameHeaderSize + 64];

        for (int pos = Math.Min(4096, buf.Length); pos < buf.Length - 2; pos += 2)
        {
            state = (state << 16) | (uint)((buf[pos] << 8) | buf[pos + 1]);

            if (pos >= 4)
            {
                // AV_RL16 on both, and the C only accumulates when at least one is non-zero -
                // so a run of zeroes raises neither the sum nor the count.
                int here = buf[pos] | (buf[pos + 1] << 8);
                int back = buf[pos - 4] | (buf[pos - 3] << 8);

                if (here != 0 || back != 0)
                {
                    diff += Math.Abs((short)here - (short)back);
                    diffCount++;
                }
            }

            // ── Extension substream ──────────────────────────────────────────
            if (state == MediaKernel.Core.Codecs.Audio.Dts.DcaSyncwords.Substream)
            {
                if (pos < exssNextPos)
                    continue;

                // The C reads 96 bits from buf - 2, which is where the sync word starts.
                int at = pos - 2;
                if (at < 0 || at + 12 > buf.Length)
                    continue;

                // skip_bits_long(&gb, 42), then three fields. Read inline rather than through
                // a local function, because a Span cannot be captured by one.
                int bitPos = 42;
                int wideHdr = 0, hdrSize = 0, frameSize = 0;

                for (int field = 0; field < 3; field++)
                {
                    int width = field switch
                    {
                        0 => 1,
                        1 => 8 + (4 * wideHdr),
                        _ => 16 + (4 * wideHdr),
                    };

                    int value = 0;
                    for (int i = 0; i < width; i++)
                    {
                        int byteIndex = at + ((bitPos + i) >> 3);
                        int bitIndex = 7 - ((bitPos + i) & 7);
                        int bit = byteIndex < buf.Length ? (buf[byteIndex] >> bitIndex) & 1 : 0;
                        value = (value << 1) | bit;
                    }

                    bitPos += width;

                    if (field == 0) wideHdr = value;
                    else if (field == 1) hdrSize = value + 1;
                    else frameSize = value + 1;
                }

                if ((hdrSize & 3) != 0 || (frameSize & 3) != 0)
                    continue;
                if (hdrSize < 16 || frameSize < hdrSize)
                    continue;
                if (pos - 2 + hdrSize > buf.Length)
                    continue;

                // av_crc(AV_CRC_16_CCITT, 0xffff, buf + 3, hdr_size - 5) - over the header
                // after the sync word and the CRC field itself, and it must come out zero.
                var crcRegion = new byte[hdrSize - 5];
                buf.Slice(pos + 1, hdrSize - 5).CopyTo(crcRegion);

                if (MediaKernel.Core.Codecs.Audio.Dts.DcaCore.Crc16Ccitt(crcRegion, 0,
                                                                         hdrSize - 5) != 0)
                    continue;

                // A marker only counts when it lands exactly where the last frame said it
                // would; anything else DECREMENTS, so scattered sync words cannot accumulate.
                if (pos == exssNextPos)
                    exssMarkers++;
                else
                    exssMarkers = Math.Max(1, exssMarkers - 1);

                exssNextPos = pos + frameSize;
                continue;
            }

            // ── Core, in its four framings ───────────────────────────────────
            int second = pos + 2 < buf.Length - 1
                ? (buf[pos + 2] << 8) | buf[pos + 3]
                : 0;

            int marker;
            if (state == MediaKernel.Core.Codecs.Audio.Dts.DcaSyncwords.CoreBe && (second & 0xFC00) == 0xFC00)
                marker = 0;
            else if (state == MediaKernel.Core.Codecs.Audio.Dts.DcaSyncwords.CoreLe && (second & 0x00FC) == 0x00FC)
                marker = 1;
            else if (state == MediaKernel.Core.Codecs.Audio.Dts.DcaSyncwords.Core14BBe && (second & 0xFFF0) == 0x07F0)
                marker = 2;
            else if (state == MediaKernel.Core.Codecs.Audio.Dts.DcaSyncwords.Core14BLe && (second & 0xF0FF) == 0xF007)
                marker = 3;
            else
                continue;

            if (pos - 2 + CoreFrameHeaderSize > buf.Length)
                continue;

            Array.Clear(header);
            Array.Clear(converted);
            buf.Slice(pos - 2, CoreFrameHeaderSize).CopyTo(converted);

            int ret = MediaKernel.Core.Codecs.Audio.Dts.Dca.ConvertBitstream(
                converted.AsSpan(0, CoreFrameHeaderSize), header);

            if (ret < 0)
                continue;

            var parsed = default(MediaKernel.Core.Codecs.Audio.Dts.DcaCoreFrameHeader);
            if (MediaKernel.Core.Codecs.Audio.Dts.Dca.ParseCoreFrameHeaderPublic(
                    ref parsed, header, ret)
                != MediaKernel.Core.Codecs.Audio.Dts.DcaParseError.None)
                continue;

            // The sample rate is part of the marker, so frames that disagree about it do not
            // reinforce each other.
            marker += 4 * parsed.SrCode;

            if ((uint)marker < (uint)markers.Length)
                markers[marker]++;
        }

        if (exssMarkers > 3)
            return AvprobeScoreExtension + 1;

        int sum = 0, max = 0;
        for (int i = 0; i < markers.Length; i++)
        {
            sum += markers[i];
            if (markers[max] < markers[i])
                max = i;
        }

        if (markers[max] > 3
            && buf.Length / markers[max] < 32 * 1024
            && markers[max] * 4 > sum * 3
            && diff / diffCount > 600)
        {
            return AvprobeScoreExtension + 1;
        }

        return 0;
    }

    /// <summary><c>AVPROBE_SCORE_EXTENSION</c>.</summary>
    public const int AvprobeScoreExtension = 50;

    public static DtsProbeResult Probe(Stream stream)
    {
        if (!stream.CanSeek)
            return new DtsProbeResult { IsDts = false };
        
        long startPosition = stream.Position;
        
        try
        {
            int probeSize = (int)Math.Min(MaxSyncSearchSize, stream.Length - stream.Position);
            if (probeSize < MinHeaderSize)
                return new DtsProbeResult { IsDts = false };
            
            byte[] buffer = new byte[probeSize];
            int bytesRead = stream.Read(buffer, 0, probeSize);
            if (bytesRead < MinHeaderSize)
                return new DtsProbeResult { IsDts = false };
            
            var data = buffer.AsSpan(0, bytesRead);
            
            // Try to find DTS sync
            int syncOffset = DtsPacketizer.FindSyncWord(data);
            if (syncOffset < 0)
                return new DtsProbeResult { IsDts = false };
            
            var frameData = data[syncOffset..];
            
            // Try to parse first frame
            if (!DtsPacketizer.TryParseHeader(frameData, out var header))
                return new DtsProbeResult { IsDts = false };
            
            int confidence = 60;
            
            // Verify by checking next frame
            int nextFrameOffset = syncOffset + header.FrameSize;
            if (nextFrameOffset + MinHeaderSize <= bytesRead)
            {
                var nextData = data[nextFrameOffset..];
                
                if (DtsPacketizer.TryParseHeader(nextData, out var nextHeader))
                {
                    if (nextHeader.SampleRate == header.SampleRate &&
                        nextHeader.TotalChannels == header.TotalChannels)
                    {
                        confidence = 90;
                    }
                }
            }
            
            return new DtsProbeResult
            {
                IsDts = true,
                Confidence = confidence,
                Profile = header.Profile,
                SyncType = header.SyncType,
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
    /// <returns>True if valid DTS was found.</returns>
    public bool Parse()
    {
        _streamLength = _stream.CanSeek ? _stream.Length : 0;
        
        var buffer = ArrayPool<byte>.Shared.Rent(MaxSyncSearchSize);
        try
        {
            long initialPosition = _stream.CanSeek ? _stream.Position : 0;
            int bytesRead = _stream.Read(buffer, 0, MaxSyncSearchSize);
            if (bytesRead < MinHeaderSize)
                return false;
            
            var data = buffer.AsSpan(0, bytesRead);
            
            // Find first DTS sync
            int syncOffset = DtsPacketizer.FindSyncWord(data);
            if (syncOffset < 0)
                return false;
            
            _dataStartPosition = initialPosition + syncOffset;
            
            var frameData = data[syncOffset..];
            
            // Parse first frame header
            if (!DtsPacketizer.TryParseHeader(frameData, out _firstFrameHeader))
                return false;
            
            // Calculate frame duration
            if (_firstFrameHeader.SampleRate > 0 && _firstFrameHeader.SampleCount > 0)
            {
                _frameDurationTicks = TimeSpan.TicksPerSecond * _firstFrameHeader.SampleCount / _firstFrameHeader.SampleRate;
            }
            else
            {
                // Default: 512 samples per block, typically 32 blocks = 1024 samples at 48kHz
                _frameDurationTicks = TimeSpan.TicksPerSecond * 512 / 48000;
            }
            
            // Estimate duration
            EstimateDuration();
            
            // Reset to data start
            if (_stream.CanSeek)
            {
                _stream.Position = _dataStartPosition;
            }
            
            _currentPts = 0;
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
        // Read enough for header
        int bytesRead = _stream.Read(_readBuffer, 0, MinHeaderSize + 8);
        if (bytesRead < MinHeaderSize)
            return null;
        
        var headerData = _readBuffer.AsSpan(0, bytesRead);
        
        // Find sync if needed
        int attempts = 0;
        while (!DtsPacketizer.HasSyncWord(headerData) && attempts < 1000)
        {
            int syncOffset = DtsPacketizer.FindSyncWord(headerData);
            if (syncOffset > 0 && syncOffset < bytesRead - MinHeaderSize)
            {
                // Move to sync position
                Array.Copy(_readBuffer, syncOffset, _readBuffer, 0, bytesRead - syncOffset);
                int additional = _stream.Read(_readBuffer, bytesRead - syncOffset, syncOffset);
                bytesRead = bytesRead - syncOffset + additional;
                headerData = _readBuffer.AsSpan(0, bytesRead);
            }
            else
            {
                bytesRead = _stream.Read(_readBuffer, 0, MinHeaderSize + 8);
                if (bytesRead < MinHeaderSize)
                    return null;
                headerData = _readBuffer.AsSpan(0, bytesRead);
            }
            attempts++;
        }
        
        if (!DtsPacketizer.HasSyncWord(headerData))
            return null;
        
        // Parse header
        if (!DtsPacketizer.TryParseHeader(headerData, out var header))
            return null;
        
        // Validate frame size
        if (header.FrameSize < MinHeaderSize || header.FrameSize > 65536)
            return null;
        
        // Ensure buffer is large enough
        if (_readBuffer.Length < header.FrameSize)
        {
            Array.Resize(ref _readBuffer, header.FrameSize + 1024);
        }
        
        // Read remaining bytes of the frame
        int bytesNeeded = header.FrameSize - bytesRead;
        if (bytesNeeded > 0)
        {
            int remaining = _stream.Read(_readBuffer, bytesRead, bytesNeeded);
            if (remaining < bytesNeeded)
                return null;
        }
        
        // Create packet with complete frame
        byte[] frameData = new byte[header.FrameSize];
        _readBuffer.AsSpan(0, header.FrameSize).CopyTo(frameData);
        
        long pts = _currentPts;
        long duration = header.SampleRate > 0 && header.SampleCount > 0
            ? TimeSpan.TicksPerSecond * header.SampleCount / header.SampleRate
            : _frameDurationTicks;
        
        _currentPts += duration;
        _frameCount++;
        
        return new DemuxerPacket(
            trackId: 0,
            presentationTimestamp: pts,
            decodeTimestamp: pts,
            duration: duration,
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
            int syncOffset = DtsPacketizer.FindSyncWord(buffer.AsSpan(0, bytesRead));
            
            if (syncOffset >= 0)
            {
                _stream.Position = _stream.Position - bytesRead + syncOffset;
            }
            else
            {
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
        return SeekResult.Succeeded(_currentPts, isApproximate: true);
    }
    
    /// <summary>
    /// Gets track information for this audio stream.
    /// </summary>
    public DemuxerTrackInfo GetTrackInfo()
    {
        string name = _firstFrameHeader.Profile switch
        {
            DtsProfile.DtsHd => "DTS-HD Master Audio",
            DtsProfile.DtsExpress => "DTS Express (LBR)",
            _ => "DTS Digital Surround"
        };
        
        return new DemuxerTrackInfo
        {
            TrackId = 0,
            TrackType = DemuxerTrackType.Audio,
            CodecId = Codec,
            Name = name,
            SampleRate = _firstFrameHeader.SampleRate,
            ChannelCount = _firstFrameHeader.TotalChannels,
            BitsPerSample = 24  // DTS core is 24-bit, DTS-HD can be higher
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
    
    private void EstimateDuration()
    {
        if (_streamLength <= 0 || _firstFrameHeader.SampleRate <= 0)
            return;
        
        long audioDataSize = _streamLength - _dataStartPosition;
        
        if (_firstFrameHeader.FrameSize > 0 && _firstFrameHeader.SampleCount > 0)
        {
            // Estimate frames from average frame size
            double estimatedFrames = (double)audioDataSize / _firstFrameHeader.FrameSize;
            double samplesTotal = estimatedFrames * _firstFrameHeader.SampleCount;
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
