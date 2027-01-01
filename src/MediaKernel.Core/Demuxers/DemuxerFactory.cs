// MediaKernel - Demuxer Factory
// Automatically selects and creates the appropriate demuxer for a media source

using System;
using System.Buffers.Binary;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MediaKernel.Core.Codecs.AAC;
using MediaKernel.Core.Codecs.AC3;
using MediaKernel.Core.Codecs.MP3;
using MediaKernel.Core.Input;

namespace MediaKernel.Core.Demuxers;

/// <summary>
/// Result of demuxer probing.
/// </summary>
public readonly struct DemuxerProbeResult
{
    /// <summary>Whether a format was detected.</summary>
    public bool Success { get; init; }
    
    /// <summary>Detected format name.</summary>
    public string? FormatName { get; init; }
    
    /// <summary>Confidence score (0-100).</summary>
    public int Confidence { get; init; }
    
    /// <summary>Type of demuxer to use.</summary>
    public DemuxerType Type { get; init; }
}

/// <summary>
/// Supported demuxer types.
/// </summary>
public enum DemuxerType
{
    Unknown,
    Mp4,
    Matroska,
    Avi,
    Flv,
    MpegTs,
    Ogg,
    Wav,
    Aiff,
    Au,
    Caf,
    Smf,
    Voc,
    Flac,
    Tta,
    WavPack,
    Ape,
    Dsf,
    Musepack,
    Musepack8,
    Xa,
    Pva,
    Nsv,
    Cdg,
    Mjpeg,
    Smjpeg,
    Thp,
    RawAudio,
    RawVideo,
    Dv,
    Stl,
    Asf,
    MpegPs,
    VobSub,
    Hx,
    Mp3,
    Adts,
    Ac3,
    Dts,
    DtsHd,

    /// <summary>
    /// An IVF file - a 32-byte header and length-prefixed frames, which is how the VP8, VP9
    /// and AV1 test vectors are distributed and so the container most of this tree's video
    /// samples are in.
    /// </summary>
    Ivf,

    /// <summary>A raw VC-1 Advanced Profile elementary stream.</summary>
    Vc1Es,

    /// <summary>A raw Shorten stream, as a .shn holds.</summary>
    Shorten,

    /// <summary>SMPTE's RCV wrapper around a VC-1 Simple or Main Profile stream.</summary>
    Vc1Rcv,

    /// <summary>A raw MPEG-4 Part 2 elementary stream, as a .m4v holds.</summary>
    Mpeg4Video
}

/// <summary>
/// Factory for creating demuxers based on media source.
/// </summary>
public static class DemuxerFactory
{
    // Magic bytes for format detection
    private static readonly byte[] Mp4Ftyp = { 0x66, 0x74, 0x79, 0x70 }; // "ftyp" at offset 4
    private static readonly byte[] MatroskaMagic = { 0x1A, 0x45, 0xDF, 0xA3 }; // EBML header
    private static readonly byte[] AviMagic = { 0x52, 0x49, 0x46, 0x46 }; // "RIFF"
    private static readonly byte[] FlvMagic = { 0x46, 0x4C, 0x56 }; // "FLV"
    private static readonly byte[] TsSyncByte = { 0x47 }; // MPEG-TS sync
    private static readonly byte[] OggMagic = { 0x4F, 0x67, 0x67, 0x53 }; // "OggS"
    private static readonly byte[] WavMagic = { 0x52, 0x49, 0x46, 0x46 }; // "RIFF" (then "WAVE")
    private static readonly byte[] AiffMagic = { 0x46, 0x4F, 0x52, 0x4D }; // "FORM" (then "AIFF")
    private static readonly byte[] AuMagic = { 0x2E, 0x73, 0x6E, 0x64 }; // ".snd"
    private static readonly byte[] SmfMagic = { 0x4D, 0x54, 0x68, 0x64 }; // "MThd"
    private static readonly byte[] RmidMagic = { 0x52, 0x49, 0x46, 0x46 }; // "RIFF" (then "RMID")
    private static readonly byte[] FlacMagic = { 0x66, 0x4C, 0x61, 0x43 }; // "fLaC"
    private static readonly byte[] PvaMagic = { 0x41, 0x56 }; // "AV" (PVA header start)
    private static readonly byte[] NsvMagic = { 0x4E, 0x53, 0x56 }; // "NSV" (followed by 'f' or 's')
    private static readonly byte[] JpegSoiMagic = { 0xFF, 0xD8 }; // JPEG Start of Image
    private static readonly byte[] Y4MMagic = { 0x59, 0x55, 0x56, 0x34, 0x4D, 0x50, 0x45, 0x47, 0x32 }; // "YUV4MPEG2"
    private static readonly byte[] AsfMagic = { 0x30, 0x26, 0xB2, 0x75, 0x8E, 0x66, 0xCF, 0x11, 
                                                 0xA6, 0xD9, 0x00, 0xAA, 0x00, 0x62, 0xCE, 0x6C }; // ASF Header GUID
    private static readonly byte[] MpegPsMagic = { 0x00, 0x00, 0x01, 0xBA }; // MPEG PS Pack start code
    private static readonly byte[] HxvsMagic = { 0x48, 0x58, 0x56, 0x53 }; // "HXVS" (H.264 HX file)
    private static readonly byte[] HxvtMagic = { 0x48, 0x58, 0x56, 0x54 }; // "HXVT" (HEVC HX file)
    private static readonly byte[] IvfMagic = { 0x44, 0x4B, 0x49, 0x46 }; // "DKIF"

    /// <summary>
    /// <c>vc1t_probe</c>: an RCV file has 0xC5 as its fourth byte, a struct-C size of 4 and
    /// 0xC where the second size goes. Three fixed fields, which is what makes it a probe
    /// rather than a guess - the file starts with a 24-bit frame count and no magic.
    /// </summary>
    private static bool ProbeRcv(ReadOnlySpan<byte> header)
    {
        if (header.Length < 24 || header[3] != 0xC5)
            return false;

        uint structCSize = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
        if (structCSize < 4 || structCSize > 64)
            return false;

        // DIVERGENCE: vc1t_probe hardcodes a struct-C size of 4 and reads the 0xC at a fixed
        // offset 20, and then REJECTS a file whose size is anything else - ff_vc1t_demuxer
        // opens those by their .rcv extension instead. TestMedia/fate-suite/vc1/SMM0005.rcv
        // has a size of 5, so the fixed-offset probe says no to a file the demuxer reads
        // perfectly. This follows the size, which agrees with vc1t_probe exactly wherever
        // vc1t_probe says yes.
        int afterExtradata = 8 + (int)structCSize;
        if (header.Length < afterExtradata + 12)
            return false;

        return System.Buffers.Binary.BinaryPrimitives
            .ReadUInt32LittleEndian(header[(afterExtradata + 8)..]) == 0xC;
    }
    
    /// <summary>
    /// Probe a stream to detect its format.
    /// </summary>
    /// <summary>
    /// Bytes handed to the format probe. Large enough for MPEG-TS to check the sync byte at
    /// four 188-byte packet boundaries, for several elementary audio frames to be chained - a
    /// 320 kbps MP3 frame alone is over 1 KB and an AC-3 frame reaches 3840 bytes - and for
    /// the ported probes that read a 32-byte header before they will claim a file.
    /// </summary>
    public const int ProbeHeaderSize = 16384;

    /// <summary>
    /// Probes a stream, looking past any ID3v2 tags to what follows them, and leaves it where it
    /// was found.
    /// </summary>
    /// <param name="stream">The stream, positioned at the start of the file.</param>
    /// <param name="contentStart">
    /// Where the format begins: past the tags, or zero when there are none or nothing was
    /// recognised behind them.
    /// </param>
    /// <remarks>
    /// <para>
    /// A TAG BIGGER THAN THE PROBE WINDOW USED TO MAKE EVERY FILE AN MP3. With cover art in it a
    /// tag is a hundred kilobytes and more, so the sixteen that were probed held nothing but tag,
    /// and what a probe says of that is "MP3, probably". For an MP3 it was right. An AAC, FLAC,
    /// AC-3 or TTA file behind the same tag opened as MPEG audio, found a false frame, and played
    /// a tenth of a second of noise as the whole track. FLAC and TTA failed behind a SMALL tag
    /// too, because their magic was looked for at offset zero. And an MP3 whose tag ended inside
    /// the window but left it too little audio to score - 128 bytes, in the one the real library
    /// holds - was not recognised at all.
    /// </para>
    /// <para>
    /// FFmpeg has no such case: it reads the tag before it picks the demuxer, and every demuxer
    /// starts after it. This is that order.
    /// </para>
    /// </remarks>
    internal static DemuxerProbeResult Probe(Stream stream, out long contentStart)
    {
        contentStart = 0;
        long origin = stream.Position;
        byte[] rented = System.Buffers.ArrayPool<byte>.Shared.Rent(ProbeHeaderSize);

        try
        {
            long at = origin;

            // Ten bytes first, so a tagged file costs one window and not two.
            for (int tags = 0; tags < MaxLeadingTags; tags++)
            {
                stream.Position = at;
                int have = stream.ReadAtLeast(rented.AsSpan(0, Id3v2.HeaderSize),
                                              Id3v2.HeaderSize, throwOnEndOfStream: false);
                if (have < Id3v2.HeaderSize || !Id3v2.Match(rented.AsSpan(0, have)))
                    break;

                long next = at + Id3v2.TagLen(rented);

                // One said to run past the end of the file is not a tag. A real file has "ID3" and
                // a length of 503 MB in the padding between its tag and its audio.
                if (stream is not Input.RewindBufferStream && stream.CanSeek && next >= stream.Length)
                    break;

                // A live source can only come back as far as it remembers.
                if (stream is Input.RewindBufferStream live
                    && next - origin + ProbeHeaderSize > live.Capacity)
                    break;

                at = next;
            }

            stream.Position = at;
            int read = stream.ReadAtLeast(rented.AsSpan(0, ProbeHeaderSize), ProbeHeaderSize,
                                          throwOnEndOfStream: false);
            DemuxerProbeResult probe = ProbeByMagic(rented.AsSpan(0, read));

            if (probe.Success || at == origin)
            {
                contentStart = probe.Success ? at - origin : 0;
                return probe;
            }

            // Nothing recognised behind the tag. The tag itself still says MPEG audio more often
            // than not, which is the verdict ProbeInputFormat3Raw gives on it.
            stream.Position = origin;
            read = stream.ReadAtLeast(rented.AsSpan(0, ProbeHeaderSize), ProbeHeaderSize,
                                      throwOnEndOfStream: false);
            return ProbeByMagic(rented.AsSpan(0, read));
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(rented);
            stream.Position = origin;
        }
    }

    /// <summary>How many ID3v2 tags in a row are stepped over. Files with two exist.</summary>
    private const int MaxLeadingTags = 16;

    public static async Task<DemuxerProbeResult> ProbeAsync(
        MediaInput input, 
        CancellationToken cancellationToken = default)
    {
        if (!input.IsOpen)
            await input.OpenAsync(cancellationToken);
        
        // Check if format was detected from extension/content-type
        if (!string.IsNullOrEmpty(input.Info.DetectedFormat))
        {
            var type = FormatNameToType(input.Info.DetectedFormat);
            if (type != DemuxerType.Unknown)
            {
                return new DemuxerProbeResult
                {
                    Success = true,
                    FormatName = input.Info.DetectedFormat,
                    Confidence = 80, // High confidence from extension/content-type
                    Type = type
                };
            }
        }
        
        // TWELVE BYTES WAS NOT ENOUGH FOR THE PROBES THIS FACTORY OWNS.
        //
        // Several of them are translations of FFmpeg probe functions that read a header of 32
        // bytes or more - WavPack checks the block size, the version and the sample count after
        // the four-byte tag, which is how "wvpk" is told from any other file that happens to
        // start with those letters - and an elementary audio probe needs a chain of frame
        // headers, which for a 320 kbps MP3 frame is over a kilobyte each. With a 12-byte
        // window those probes could not fire at all, so ordinary files came back "Unknown -
        // probe failed" from the one tool whose job is to name them.
        //
        // DecodePipeline had already learned this and read 16 KB, with a comment saying 16
        // bytes had been too short; the same bound applied in one place and not the other, so
        // playback identified a file the probe said it could not. The size lives here now and
        // both read it.
        byte[] header = new byte[ProbeHeaderSize];
        long originalPosition = input.Position;
        int read = await ReadWindowAsync(input, header, cancellationToken);
        DemuxerProbeResult asFound = read < 4
            ? new DemuxerProbeResult { Success = false }
            : ProbeByMagic(header.AsSpan(0, read));

        if (!input.Info.CanSeek)
            return asFound;

        // Past any ID3v2 tags, for the reason Probe gives.
        long at = originalPosition;
        for (int tags = 0; tags < MaxLeadingTags && read >= Id3v2.HeaderSize && Id3v2.Match(header); tags++)
        {
            long next = at + Id3v2.TagLen(header);
            if (input.Info.Size > 0 && next >= input.Info.Size)
                break;

            at = next;
            await input.SeekAsync(at, cancellationToken);
            read = await ReadWindowAsync(input, header, cancellationToken);
        }

        await input.SeekAsync(originalPosition, cancellationToken);

        if (at == originalPosition || read < 4)
            return asFound;

        DemuxerProbeResult behindTags = ProbeByMagic(header.AsSpan(0, read));
        return behindTags.Success ? behindTags : asFound;
    }

    private static async ValueTask<int> ReadWindowAsync(
        MediaInput input, byte[] window, CancellationToken cancellationToken)
    {
        int have = 0;
        while (have < window.Length)
        {
            int read = await input.ReadAsync(window.AsMemory(have), cancellationToken);
            if (read <= 0)
                break;
            have += read;
        }
        return have;
    }
    

    /// <summary>
    /// <c>mov_probe</c> (<c>mov.c</c>) - walk the top-level boxes looking for one that only
    /// an ISO-BMFF file would carry.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A box is a big-endian 32-bit size and a four-character type. Size 1 means the real
    /// size is a 64-bit field after the type, and size 0 means "to the end of the file" -
    /// both of which a classic QuickTime file uses. A size below the minimum is not fatal:
    /// the C steps forward FOUR bytes and tries again, because some writers put junk at the
    /// front.
    /// </para>
    /// <para>
    /// SCOPED: the C computes a SCORE and weighs common words like <c>wide</c> and
    /// <c>free</c> lower than <c>moov</c>, because it is choosing between demuxers that all
    /// get a vote. This returns a bool from the strong tags alone - <c>moov</c>, <c>mdat</c>,
    /// <c>ftyp</c>, <c>pnot</c>, <c>udta</c> - and leaves the weak ones out rather than
    /// inventing a scoring system for a probe that has no competitors here.
    /// </para>
    /// </remarks>
    private static bool ProbeIsoBoxes(ReadOnlySpan<byte> header)
    {
        int offset = 0;

        while (offset + 8 <= header.Length)
        {
            int minSize = 8;
            long size = BinaryPrimitives.ReadUInt32BigEndian(header[offset..]);

            if (size == 1 && offset + 16 <= header.Length)
            {
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(header[(offset + 8)..]);
                minSize = 16;
            }
            else if (size == 0)
            {
                size = header.Length - offset;
            }

            if (size < minSize)
            {
                // "ignore invalid offset" - step by four and look again.
                offset += 4;
                continue;
            }

            uint tag = BinaryPrimitives.ReadUInt32BigEndian(header.Slice(offset + 4, 4));
            switch (tag)
            {
                case 0x6D6F6F76:    // 'moov'
                case 0x6D646174:    // 'mdat'
                case 0x706E6F74:    // 'pnot' - "movs with preview pics like ew.mov"
                case 0x75647461:    // 'udta'
                case 0x66747970:    // 'ftyp'
                    return true;
            }

            if (size > header.Length - offset)
                break;
            offset += (int)size;
        }

        return false;
    }

    /// <summary>
    /// Probe raw bytes for format detection.
    /// </summary>
    public static DemuxerProbeResult ProbeByMagic(ReadOnlySpan<byte> header)
    {
        if (header.Length < 4)
            return new DemuxerProbeResult { Success = false };
        
        // Check for DTS-HD (DTSHDHDR). dtshd_probe scores this AVPROBE_SCORE_MAX on the first
        // eight bytes alone, and it has to come before the DTS frame-chain heuristic further
        // down, which would otherwise find core frames in the file's BLACKOUT chunk.
        //
        // The test is DtsHdAudioSource.DtshdProbe's rather than a second copy of the magic
        // here. It was a second copy, and the registry recorded dtshd_probe as verified while
        // nothing called the method that is the translation of it.
        if (DtsHdAudioSource.DtshdProbe(header))
        {
            return new DemuxerProbeResult
            {
                Success = true,
                FormatName = "dtshd",
                Confidence = 100,
                Type = DemuxerType.DtsHd
            };
        }

        // Check for EBML (Matroska/WebM)
        if (header.StartsWith(MatroskaMagic))
        {
            return new DemuxerProbeResult
            {
                Success = true,
                FormatName = "matroska",
                Confidence = 100,
                Type = DemuxerType.Matroska
            };
        }
        
        // MP4 and QuickTime. This used to test for 'ftyp' at offset 4 and nothing else,
        // which misses every classic QuickTime file: ftyp was added by MP4, and a .mov
        // written before that starts straight in at 'moov' or 'mdat'. ProbeIsoBoxes walks
        // the top-level boxes the way mov_probe does.
        if (ProbeIsoBoxes(header))
        {
            return new DemuxerProbeResult
            {
                Success = true,
                FormatName = "mp4",
                Confidence = 100,
                Type = DemuxerType.Mp4
            };
        }
        
        // Check for FLV
        if (header.StartsWith(FlvMagic))
        {
            return new DemuxerProbeResult
            {
                Success = true,
                FormatName = "flv",
                Confidence = 100,
                Type = DemuxerType.Flv
            };
        }
        
        // Check for OGG
        if (header.StartsWith(OggMagic))
        {
            return new DemuxerProbeResult
            {
                Success = true,
                FormatName = "ogg",
                Confidence = 100,
                Type = DemuxerType.Ogg
            };
        }
        
        // Check for RIFF (AVI or WAV)
        if (header.StartsWith(AviMagic))
        {
            if (header.Length >= 12)
            {
                // Check for "AVI " or "WAVE" at offset 8
                if (header[8] == 'A' && header[9] == 'V' && header[10] == 'I' && header[11] == ' ')
                {
                    return new DemuxerProbeResult
                    {
                        Success = true,
                        FormatName = "avi",
                        Confidence = 100,
                        Type = DemuxerType.Avi
                    };
                }
                if (header[8] == 'W' && header[9] == 'A' && header[10] == 'V' && header[11] == 'E')
                {
                    return new DemuxerProbeResult
                    {
                        Success = true,
                        FormatName = "wav",
                        Confidence = 100,
                        Type = DemuxerType.Wav
                    };
                }
            }
            // Unknown RIFF type, assume AVI
            return new DemuxerProbeResult
            {
                Success = true,
                FormatName = "avi",
                Confidence = 50,
                Type = DemuxerType.Avi
            };
        }
        
        // Check for AIFF and AIFF-C, which are FORM with AIFF or AIFC at offset 8 - the same
        // shape as RIFF above, big-endian. AiffMagic was declared here and never tested, so
        // this probe could not return DemuxerType.Aiff at all and every .aiff reached the
        // pipeline as "Could not detect media format".
        if (header.StartsWith(AiffMagic) && header.Length >= 12)
        {
            bool aiff = header[8] == 'A' && header[9] == 'I' && header[10] == 'F'
                     && (header[11] == 'F' || header[11] == 'C');
            if (aiff)
            {
                return new DemuxerProbeResult
                {
                    Success = true,
                    FormatName = header[11] == 'C' ? "aiff-c" : "aiff",
                    Confidence = 100,
                    Type = DemuxerType.Aiff
                };
            }
        }
        
        // Check for AU (Sun/NeXT audio)
        if (header.StartsWith(AuMagic))
        {
            return new DemuxerProbeResult
            {
                Success = true,
                FormatName = "au",
                Confidence = 100,
                Type = DemuxerType.Au
            };
        }
        
        // Check for CAF (Core Audio Format). The port of cafdec.c owns the probe, because
        // a second copy of a magic number here is how dtshd_probe came to be translated and
        // never called.
        if (CafDec.Probe(header) > 0)
        {
            return new DemuxerProbeResult
            {
                Success = true,
                FormatName = "caf",
                Confidence = 100,
                Type = DemuxerType.Caf
            };
        }
        
        // Check for SMF/MIDI (MThd header)
        if (header.StartsWith(SmfMagic))
        {
            return new DemuxerProbeResult
            {
                Success = true,
                FormatName = "midi",
                Confidence = 100,
                Type = DemuxerType.Smf
            };
        }
        
        // Check for RIFF MIDI (RMID)
        if (header.StartsWith(RmidMagic) && header.Length >= 12 &&
            header[8] == 'R' && header[9] == 'M' && header[10] == 'I' && header[11] == 'D')
        {
            return new DemuxerProbeResult
            {
                Success = true,
                FormatName = "midi",
                Confidence = 100,
                Type = DemuxerType.Smf
            };
        }
        
        // Check for VOC (Creative Voice File)
        // The port of vocdec.c owns the probe, including the checksum over the version
        // number that separates a certain match from a merely plausible one.
        if (VocDec.Probe(header) > 0)
        {
            return new DemuxerProbeResult
            {
                Success = true,
                FormatName = "voc",
                Confidence = 100,
                Type = DemuxerType.Voc
            };
        }
        
        // Check for FLAC
        if (header.StartsWith(FlacMagic))
        {
            return new DemuxerProbeResult
            {
                Success = true,
                FormatName = "flac",
                Confidence = 100,
                Type = DemuxerType.Flac
            };
        }
        
        // Check for TTA (True Audio)
        // The port of tta.c owns the probe: the signature alone is four bytes that a
        // text file could carry, and the C also requires the format, channel count,
        // bit depth and sample rate to be non-zero before it claims the file.
        if (TtaDec.Probe(header) > 0)
        {
            return new DemuxerProbeResult
            {
                Success = true,
                FormatName = "tta",
                Confidence = 100,
                Type = DemuxerType.Tta
            };
        }

        // DSF (DSD Stream File). The port of dsfdec.c owns the probe, and as with the three below
        // the magic alone is too weak: "DSD " could begin anything, so the C also requires the
        // first chunk size to be exactly 28.
        if (DsfDemuxer.Probe(header) > 0)
        {
            return new DemuxerProbeResult
            {
                Success = true,
                FormatName = "dsf",
                Confidence = 100,
                Type = DemuxerType.Dsf
            };
        }

        // Monkey's Audio. The port of ape.c owns the probe, and like WavPack's and TTA's below,
        // the four-byte magic alone is too weak - "MAC " could begin anything - so the C also
        // requires a file version in [3800, 3990]. It returns a QUARTER score for an APE file
        // outside that range rather than zero, so such a file is still claimed as APE and then
        // refused by name, instead of falling through to a frame-scanning probe that would claim
        // it as something else.
        //
        // This block must stay AHEAD of the frame-scanning probes for that to hold. A probe
        // inserted after them, or accidentally nested inside another format's `if`, compiles and
        // is dead - which this tree has already shipped once, with an MP3 frame scan claiming
        // every WavPack file.
        if (ApeDemuxer.Probe(header) > 0)
        {
            return new DemuxerProbeResult
            {
                Success = true,
                FormatName = "ape",
                Confidence = 100,
                Type = DemuxerType.Ape
            };
        }

        // Musepack SV7. The port of mpc.c owns the probe: the "MP+" magic plus a stream version
        // of 7 or 0x17, because three bytes alone are too weak. Like APE's above, this must stay
        // AHEAD of the frame-scanning probes - an MP3 frame scan will happily claim an SV7 file.
        //
        // SV8 ("MPCK") is deliberately NOT claimed here. It is a separate demuxer and a separate
        // decoder, and claiming it with the SV7 type would turn an unsupported format into a
        // misdecoded one, which is the harder failure to diagnose.
        if (MpcDemuxer.Probe(header) > 0)
        {
            return new DemuxerProbeResult
            {
                Success = true,
                FormatName = "mpc",
                Confidence = 100,
                Type = DemuxerType.Musepack
            };
        }

        // Musepack SV8. A separate container and decoder from SV7 - MPCK rather than MP+, chunked
        // rather than bit-packed - so it gets its own type. The probe walks the chunk chain and
        // checks the stream header's length and CRC, because the four-byte magic alone is weak.
        if (Mpc8Demuxer.Probe(header) > 0)
        {
            return new DemuxerProbeResult
            {
                Success = true,
                FormatName = "mpc8",
                Confidence = 100,
                Type = DemuxerType.Musepack8
            };
        }

        // Check for WavPack
        // The port of wvdec.c owns the probe. Like TTA's, the four-byte magic alone is too
        // weak - "wvpk" could begin anything - so the C also requires the stored block size
        // to be at least 24 (it counts the header bytes that follow it), the version to be
        // in the supported range, and the sample count to be sane, before it claims the file.
        if (WvDec.Probe(header) > 0)
        {
            return new DemuxerProbeResult
            {
                Success = true,
                FormatName = "wv",
                Confidence = 100,
                Type = DemuxerType.WavPack
            };
        }
        
        // Check for XA (EA ADPCM audio)
        // The port of xa.c owns the probe. Unlike the others it scores 50, not 100: the
        // tag is three bytes and the rest of the confidence comes from the header fields
        // being sane, which is exactly what AVPROBE_SCORE_EXTENSION means.
        if (XaDec.Probe(header) > 0)
        {
            return new DemuxerProbeResult
            {
                Success = true,
                FormatName = "xa",
                Confidence = 100,
                Type = DemuxerType.Xa
            };
        }
        
        // Check for PVA (DVB recordings)
        if (PvaDemuxer.CanParse(header))
        {
            return new DemuxerProbeResult
            {
                Success = true,
                FormatName = "pva",
                Confidence = 100,
                Type = DemuxerType.Pva
            };
        }
        
        // Check for NSV (Nullsoft Streaming Video)
        if (NsvDemuxer.CanParse(header))
        {
            return new DemuxerProbeResult
            {
                Success = true,
                FormatName = "nsv",
                Confidence = 100,
                Type = DemuxerType.Nsv
            };
        }
        
        // THP. Its magic is only four bytes, so the C's probe also wants a plausible frame
        // rate at offset 16 and ThpDemuxer.Probe keeps both halves.
        if (ThpDemuxer.Probe(header))
        {
            return new DemuxerProbeResult
            {
                Success = true,
                FormatName = "thp",
                Confidence = 100,
                Type = DemuxerType.Thp
            };
        }

        // SMJPEG before MJPEG, and not only because it is the stronger magic: both use the
        // .mjpg extension, so extension-based selection cannot tell them apart and the eight
        // magic bytes are the only thing that can.
        if (SmjpegDemuxer.Probe(header))
        {
            return new DemuxerProbeResult
            {
                Success = true,
                FormatName = "smjpeg",
                Confidence = 100,
                Type = DemuxerType.Smjpeg
            };
        }

        // Check for MJPEG (JPEG SOI or MIME boundary)
        if (MjpegDemuxer.CanParse(header))
        {
            return new DemuxerProbeResult
            {
                Success = true,
                FormatName = "mjpeg",
                Confidence = 80, // Lower confidence since it could be single image
                Type = DemuxerType.Mjpeg
            };
        }
        
        // Check for DV (Digital Video)
        if (DvDemuxer.CanParse(header))
        {
            return new DemuxerProbeResult
            {
                Success = true,
                FormatName = "dv",
                Confidence = 90,
                Type = DemuxerType.Dv
            };
        }
        
        // IVF: "DKIF", a 32-byte header, then one length and timestamp per frame. The
        // codec is a fourcc inside that header, so one probe covers VP8, VP9 and AV1.
        if (header.Length >= 4 && header[..4].SequenceEqual(IvfMagic))
        {
            return new DemuxerProbeResult
            {
                Success = true,
                FormatName = "ivf",
                Confidence = 100,
                Type = DemuxerType.Ivf
            };
        }

        // Check for Y4M (YUV4MPEG2) raw video format
        if (header.Length >= 9 && header[..9].SequenceEqual(Y4MMagic))
        {
            return new DemuxerProbeResult
            {
                Success = true,
                FormatName = "y4m",
                Confidence = 100,
                Type = DemuxerType.RawVideo
            };
        }
        
        // Check for ASF/WMV/WMA (16-byte GUID header)
        if (header.Length >= 16 && header[..16].SequenceEqual(AsfMagic))
        {
            return new DemuxerProbeResult
            {
                Success = true,
                FormatName = "asf",
                Confidence = 100,
                Type = DemuxerType.Asf
            };
        }
        
        // Check for STL (EBU Subtitles)
        if (StlDemuxer.CanParse(header))
        {
            return new DemuxerProbeResult
            {
                Success = true,
                FormatName = "stl",
                Confidence = 100,
                Type = DemuxerType.Stl
            };
        }
        
        // Check for MPEG-PS (Pack start code 0x000001BA)
        // Must be checked before MPEG-TS since both can have 0x00 bytes
        if (header.Length >= 4 && header[..4].SequenceEqual(MpegPsMagic))
        {
            return new DemuxerProbeResult
            {
                Success = true,
                FormatName = "mpegps",
                Confidence = 100,
                Type = DemuxerType.MpegPs
            };
        }
        
        // Check for HX IP camera format (HXVS for H.264, HXVT for HEVC)
        if (header.Length >= 4 && (header[..4].SequenceEqual(HxvsMagic) || header[..4].SequenceEqual(HxvtMagic)))
        {
            return new DemuxerProbeResult
            {
                Success = true,
                FormatName = "hx",
                Confidence = 100,
                Type = DemuxerType.Hx
            };
        }
        
        // Check for MPEG-TS, with ffmpeg's own mpegts_probe rather than a sync-stride guess.
        // Two things the guess got wrong, both found by Blu-ray .m2ts rips: it required 0x47 at
        // offset ZERO, which a 192-byte source packet does not have because its sync byte sits
        // behind a four-byte TP_extra_header, and it only ever tried the 188-byte stride. All
        // three real .m2ts files in TestMedia were reported as "could not detect media format".
        int tsScore = MpegTsProbe(header);
        if (tsScore > 0)
        {
            return new DemuxerProbeResult
            {
                Success = true,
                FormatName = "mpegts",
                Confidence = tsScore,
                Type = DemuxerType.MpegTs
            };
        }
        
        // RAW ELEMENTARY VIDEO STREAMS, after every container probe, for the same reason
        // the audio ones below are last: the evidence is a start code three bytes long, and
        // a start code can occur inside anything. Ordering this before the transport stream
        // probe made fate-suite/mpeg2/mpeg2_field_encoding.ts detect as VC-1 - a 00 00 01 0F
        // somewhere in a TS payload is not a VC-1 sequence header - and the container-naming
        // gate said so immediately.
        //
        // The RCV probe is a fixed-field test rather than a start code, so it could sit
        // anywhere; it stays with its sibling.
        if (ProbeRcv(header))
        {
            return new DemuxerProbeResult
            {
                Success = true,
                FormatName = "vc1test",
                Confidence = 100,
                Type = DemuxerType.Vc1Rcv
            };
        }

        // Formats with no magic number - elementary MPEG-4 video and the raw audio streams
        // Shoutcast/Icecast serve with no container - are told apart only by patterns of start
        // codes and frame headers, so they are scored against each other the way
        // av_probe_input_format3 scores demuxers rather than taken first-match. They come last
        // because three bytes of start code or an 11-bit sync word would otherwise shadow real
        // container magic.
        return ProbeInputFormat3Raw(header);
    }

    private enum NoDat
    {
        NoId3,
        Id3AlmostGreaterProbe,
        Id3GreaterProbe,
        Id3GreaterMaxProbe,
    }

    /// <summary>
    /// av_probe_input_format3 (libavformat/format.c) over the demuxers with no magic number:
    /// ID3v2 tags are skipped as FFmpeg skips them before probing, each candidate's read_probe
    /// scores the rest, the highest score wins and a tie is no answer. Before this the first
    /// heuristic to match won, and a lone MPEG-4 VOL start code inside MP3 data - about one
    /// probe window in five of a 320 kbps radio stream - beat a chain of MP3 frames.
    /// DIVERGENCE: only these candidates take part (the formats with magic numbers are decided
    /// above, with certainty) and there is no filename or MIME bonus. DTS used to be the third
    /// divergence - a frame-chain test scoring AVPROBE_SCORE_EXTENSION / 2, half what every
    /// other probe in this vote can return, so it lost ties it should have won. dts_probe is
    /// ported now and scores what ffmpeg scores.
    /// </summary>
    private static DemuxerProbeResult ProbeInputFormat3Raw(ReadOnlySpan<byte> header)
    {
        var lpd = header;
        var nodat = NoDat.NoId3;
        while (lpd.Length > 10 && Id3v2.Match(lpd))
        {
            int id3len = Id3v2.TagLen(lpd);
            if (lpd.Length > id3len + 16)
            {
                if (lpd.Length < 2L * id3len + 16)
                    nodat = NoDat.Id3AlmostGreaterProbe;
                lpd = lpd[id3len..];
            }
            else if (id3len >= MpegAudioDemuxer.ProbeBufMax)
            {
                nodat = NoDat.Id3GreaterMaxProbe;
                break;
            }
            else
            {
                nodat = NoDat.Id3GreaterProbe;
                break;
            }
        }

        int scoreMax = 0;
        (string Name, DemuxerType Type)? fmt = null;
        void Consider(int score, string name, DemuxerType type)
        {
            if (score > scoreMax)
            {
                scoreMax = score;
                fmt = (name, type);
            }
            else if (score == scoreMax)
            {
                fmt = null;
            }
        }

        Consider(Mpeg4VideoDemuxer.Mpeg4videoProbe(lpd), "m4v", DemuxerType.Mpeg4Video);
        Consider(AacDemuxer.AdtsAacProbe(lpd), "aac", DemuxerType.Adts);
        Consider(Ac3Demuxer.Ac3Eac3Probe(lpd, expectEac3: false), "ac3", DemuxerType.Ac3);
        Consider(Ac3Demuxer.Ac3Eac3Probe(lpd, expectEac3: true), "eac3", DemuxerType.Ac3);
        Consider(DtsDemuxer.DtsProbe(lpd), "dts", DemuxerType.Dts);
        Consider(ShortenDemuxer.ShnProbe(lpd), "shn", DemuxerType.Shorten);
        Consider(MpegAudioDemuxer.Mp3ReadProbe(lpd), "mp3", DemuxerType.Mp3);
        Consider(Vc1EsDemuxer.Vc1Probe(lpd), "vc1", DemuxerType.Vc1Es);

        if (nodat == NoDat.Id3GreaterProbe)
            scoreMax = Math.Min(MpegAudioDemuxer.AvprobeScoreExtension / 2 - 1, scoreMax);

        if (fmt is not { } found || scoreMax <= 0)
            return new DemuxerProbeResult { Success = false };
        return new DemuxerProbeResult
        {
            Success = true,
            FormatName = found.Name,
            Confidence = scoreMax,
            Type = found.Type
        };
    }

    /// <summary>
    /// <c>mpegts_probe</c> (libavformat/mpegts.c): how convincingly a buffer is a transport
    /// stream, on any of its three packet strides.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Scores the buffer in blocks of a hundred packets, taking the best of the 188, 192 and 204
    /// byte strides for each block, and then combines the blocks two ways: a sum, scaled to what
    /// ten blocks' worth would have been, and the single best block. A file long enough to hold
    /// more than ten packets and a sum above six is a transport stream and nothing else, which is
    /// why that case scores above everything a magic number can return; a short buffer that still
    /// scores gets 2, enough to beat nothing and lose to a real signature.
    /// </para>
    /// <para>
    /// <b>The window each stride is offered is the stride's own</b> - block <c>i</c> of the 192
    /// test starts at <c>192 * i</c> and runs <c>192 * left</c> bytes - so the three are not
    /// looking at the same bytes. That is deliberate: each is asked whether ITS layout holds over
    /// the region that layout would cover.
    /// </para>
    /// </remarks>
    private static int MpegTsProbe(ReadOnlySpan<byte> buf)
    {
        const int CheckCount = 10;
        const int CheckBlock = 100;
        const int Ts = TsDemuxer.PacketSize;
        const int Dvhs = TsDemuxer.DvhsPacketSize;
        const int Fec = TsDemuxer.FecPacketSize;

        int checkCount = buf.Length / Fec;
        if (checkCount == 0)
            return 0;

        int maxScore = 0, sumScore = 0;

        for (int i = 0; i < checkCount; i += CheckBlock)
        {
            int left = Math.Min(checkCount - i, CheckBlock);

            int score = TsDemuxer.Analyze(Window(buf, Ts * i, Ts * left), Ts, probe: true);
            int dvhsScore = TsDemuxer.Analyze(Window(buf, Dvhs * i, Dvhs * left), Dvhs, probe: true);
            int fecScore = TsDemuxer.Analyze(Window(buf, Fec * i, Fec * left), Fec, probe: true);

            score = Math.Max(score, Math.Max(dvhsScore, fecScore));
            sumScore += score;
            maxScore = Math.Max(maxScore, score);
        }

        sumScore = sumScore * CheckCount / checkCount;
        maxScore = maxScore * CheckCount / CheckBlock;

        if (checkCount > CheckCount && sumScore > 6)
            return AvprobeScoreMax + sumScore - CheckCount;
        if (checkCount >= CheckCount && sumScore > 6)
            return (AvprobeScoreMax / 2) + sumScore - CheckCount;
        if (checkCount >= CheckCount && maxScore > 6)
            return (AvprobeScoreMax / 2) + sumScore - CheckCount;
        if (sumScore > 6)
            return 2;
        return 0;
    }

    /// <summary>
    /// A slice clamped to what the buffer actually holds. The C indexes past its own probe buffer
    /// here for the wider strides and relies on the padding AVProbeData carries; a span cannot,
    /// and an empty window simply scores nothing.
    /// </summary>
    private static ReadOnlySpan<byte> Window(ReadOnlySpan<byte> buf, int offset, int length)
    {
        if (offset >= buf.Length)
            return default;
        return buf.Slice(offset, Math.Min(length, buf.Length - offset));
    }

    /// <summary><c>AVPROBE_SCORE_MAX</c>.</summary>
    private const int AvprobeScoreMax = 100;

    // The DTS frame-chain heuristic that used to live here - ElementaryProbeFrames,
    // IsFrameChainConvincing and CountDtsFrames - is gone: DtsDemuxer.DtsProbe is the
    // translation of ffmpeg's dts_probe and does that job properly. The registry audit is
    // what noticed the leftovers, by reporting a verified entry whose named member was
    // never referenced; dead code behind a replaced heuristic is exactly what it is for.

    /// <summary>
    /// Create a demuxer for the specified type.
    /// </summary>
    public static IDisposable Create(DemuxerType type, Stream stream)
    {
        return type switch
        {
            DemuxerType.Mp4 => new Mp4Demuxer(stream),
            DemuxerType.Matroska => new MatroskaDemuxer(stream),
            DemuxerType.Avi => new AviDemuxer(stream),
            DemuxerType.Flv => new FlvDemuxer(stream),
            DemuxerType.MpegTs => new TsDemuxer(stream),
            DemuxerType.Ogg => new OggDemuxer(stream),
            DemuxerType.Wav => new WavDemuxer(stream),
            DemuxerType.MpegPs => CreateMpegPsDemuxer(stream),
            DemuxerType.Hx => new HxDemuxer(stream),
            _ => throw new NotSupportedException($"No demuxer available for type: {type}")
        };
    }
    
    private static MpegPsDemuxer CreateMpegPsDemuxer(Stream stream)
    {
        var demuxer = new MpegPsDemuxer();
        demuxer.Initialize(stream);
        return demuxer;
    }
    
    /// <summary>
    /// Create an MP4 demuxer if the probe detects MP4 format.
    /// </summary>
    public static async Task<Mp4Demuxer?> CreateMp4DemuxerAsync(
        MediaInput input,
        CancellationToken cancellationToken = default)
    {
        var probe = await ProbeAsync(input, cancellationToken);
        if (probe.Type != DemuxerType.Mp4)
            return null;
        return new Mp4Demuxer(input.AsStream());
    }
    
    /// <summary>
    /// Create a Matroska demuxer if the probe detects MKV/WebM format.
    /// </summary>
    public static async Task<MatroskaDemuxer?> CreateMatroskaDemuxerAsync(
        MediaInput input,
        CancellationToken cancellationToken = default)
    {
        var probe = await ProbeAsync(input, cancellationToken);
        if (probe.Type != DemuxerType.Matroska)
            return null;
        return new MatroskaDemuxer(input.AsStream());
    }
    
    /// <summary>
    /// Create a demuxer by probing the input.
    /// </summary>
    public static async Task<IDisposable> CreateAsync(
        MediaInput input,
        CancellationToken cancellationToken = default)
    {
        var probe = await ProbeAsync(input, cancellationToken);
        
        if (!probe.Success)
            throw new NotSupportedException("Could not detect media format");
        
        return Create(probe.Type, input.AsStream());
    }
    
    /// <summary>
    /// Create a demuxer for a URI (file path or URL).
    /// </summary>
    public static async Task<(IDisposable demuxer, MediaInput input)> CreateFromUriAsync(
        string uri,
        CancellationToken cancellationToken = default)
    {
        var input = MediaInput.Create(uri);
        await input.OpenAsync(cancellationToken);
        
        var demuxer = await CreateAsync(input, cancellationToken);
        return (demuxer, input);
    }
    
    private static DemuxerType FormatNameToType(string format)
    {
        return format.ToLowerInvariant() switch
        {
            "mp4" or "mov" or "m4a" or "m4v" => DemuxerType.Mp4,
            "matroska" or "mkv" or "webm" => DemuxerType.Matroska,
            "avi" => DemuxerType.Avi,
            "flv" => DemuxerType.Flv,
            "mpegts" or "ts" or "mts" or "m2ts" => DemuxerType.MpegTs,
            "ogg" or "ogv" or "oga" => DemuxerType.Ogg,
            "wav" or "wave" => DemuxerType.Wav,
            "midi" or "mid" or "kar" or "rmi" => DemuxerType.Smf,
            "voc" => DemuxerType.Voc,
            "flac" => DemuxerType.Flac,
            "dtshd" => DemuxerType.DtsHd,
            "dts" or "cpt" => DemuxerType.Dts,
            "shn" => DemuxerType.Shorten,
            "tta" => DemuxerType.Tta,
            "wv" => DemuxerType.WavPack,
            "xa" => DemuxerType.Xa,
            "pva" => DemuxerType.Pva,
            "nsv" => DemuxerType.Nsv,
            "cdg" => DemuxerType.Cdg,
            "smjpeg" => DemuxerType.Smjpeg,
            "thp" => DemuxerType.Thp,
            "mjpeg" or "mjpg" => DemuxerType.Mjpeg,
            "rawaud" or "pcm" or "raw" => DemuxerType.RawAudio,
            "rawvid" or "yuv" or "y4m" => DemuxerType.RawVideo,
            "ivf" => DemuxerType.Ivf,
            "vc1" => DemuxerType.Vc1Es,
            "vc1test" or "rcv" => DemuxerType.Vc1Rcv,
            "m4v" or "mpeg4video" => DemuxerType.Mpeg4Video,
            "dv" or "dif" => DemuxerType.Dv,
            "stl" => DemuxerType.Stl,
            "asf" or "wmv" or "wma" => DemuxerType.Asf,
            "mpegps" or "ps" or "vob" or "mpeg" or "mpg" => DemuxerType.MpegPs,
            "vobsub" or "idx" => DemuxerType.VobSub,
            "hx" => DemuxerType.Hx,
            _ => DemuxerType.Unknown
        };
    }
}
