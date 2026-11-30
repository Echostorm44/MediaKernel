// MediaKernel - an .mp4 writer for one H.264 video track and one MP3 audio track
//
// The layout is Mp4AudioWriter's, for the same reason: ftyp, every sample in one mdat as it arrives, then moov,
// because the sample tables are only known once the streams have ended. Each sample is its own chunk (one stsc entry,
// an offset per sample), which keeps the two tracks free to interleave in whatever order the caller writes them.
//
// H.264 goes in as Annex B, as encoders hand it over, and is stored as MP4 wants it: each NAL unit behind a four-byte
// length, the SPS and PPS out of the samples and in avcC. MP3 is stored as ffmpeg's mov muxer stores it: an mp4a
// entry whose esds names object type 0x6B (MPEG-1 audio). An edit list skips the encoder's delay at the start of the
// audio (LAME's 1105 samples), so the sound lines up with the first frame, as ffmpeg writes it from initial_padding.
// No B frames: decode order is presentation order, so there is no ctts.
//
// Tags go in as ffmpeg writes them with -movflags use_metadata_tags (mov_write_meta_tag's mdta branch): moov > udta >
// meta, holding an mdta hdlr, a keys table naming each tag and an ilst whose entries point back into it by number. Any
// name can be a key that way, where the iTunes ilst knows only its fixed four-character atoms.

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace MediaKernel.Core.Muxers;

/// <summary>The H.264 track of an <see cref="Mp4MovieWriter"/>.</summary>
public sealed class Mp4VideoTrack
{
    public required int Width { get; init; }
    public required int Height { get; init; }

    /// <summary>Frames per second as a fraction; each frame lasts <see cref="FrameDuration"/> / <see cref="Timescale"/> seconds.</summary>
    public required int Timescale { get; init; }

    public required int FrameDuration { get; init; }

    /// <summary>The SPS and PPS, Annex B (each NAL unit after a start code), as the encoder gives them.</summary>
    public required byte[] SequenceHeaders { get; init; }
}

/// <summary>The MP3 track of an <see cref="Mp4MovieWriter"/>.</summary>
public sealed class Mp4Mp3Track
{
    public required int SampleRate { get; init; }
    public required int Channels { get; init; }

    /// <summary>Samples per channel of encoder delay at the start, skipped by an edit list (LAME: 1105).</summary>
    public int EncoderDelay { get; init; } = 1105;

    /// <summary>
    /// The sound's real length in samples per channel, when known: the edit list ends there, so the encoder's padding at
    /// the end is not played either (as ffmpeg's mp3 demuxer trims it by the LAME tag).
    /// </summary>
    public long? Samples { get; init; }

    /// <summary>The bitrate written into the decoder configuration, in bits a second.</summary>
    public int Bitrate { get; init; } = 192000;
}

/// <summary>
/// Writes an .mp4 of one H.264 video track and, optionally, one MP3 audio track: <c>ftyp</c>, the samples in a
/// single <c>mdat</c>, then <c>moov</c>. The output stream must be seekable, to patch <c>mdat</c>'s size.
/// </summary>
public sealed class Mp4MovieWriter
{
    private const int MovieTimescale = 1000;

    private readonly Stream output;
    private readonly Mp4VideoTrack video;
    private readonly Mp4Mp3Track? audio;
    private readonly byte[] sps, pps;

    private readonly List<(long Offset, int Size, bool Key)> videoSamples = [];
    private readonly List<(long Offset, int Size, int Duration)> audioSamples = [];
    private long mdatHeaderPosition = -1;
    private bool started, finished;

    /// <summary>
    /// Tags, each a key and its text, written in this order into <c>moov</c> as ffmpeg's <c>use_metadata_tags</c>
    /// writes them; ffmpeg reads them back under the same keys. Settable until <see cref="Finish"/>.
    /// </summary>
    public IReadOnlyList<KeyValuePair<string, string>> Tags { get; set; } = [];

    public Mp4MovieWriter(Stream output, Mp4VideoTrack video, Mp4Mp3Track? audio = null)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(video);
        if (!output.CanSeek)
        {
            throw new ArgumentException("An .mp4 is written with its sample tables at the end, so the stream must be seekable.", nameof(output));
        }
        this.output = output;
        this.video = video;
        this.audio = audio;
        byte[]? foundSps = null, foundPps = null;
        foreach (ReadOnlyMemory<byte> nal in SplitAnnexB(video.SequenceHeaders))
        {
            int type = nal.Span[0] & 0x1F;
            if (type == 7) foundSps ??= nal.ToArray();
            else if (type == 8) foundPps ??= nal.ToArray();
        }
        sps = foundSps ?? throw new ArgumentException("The sequence headers hold no SPS.", nameof(video));
        pps = foundPps ?? throw new ArgumentException("The sequence headers hold no PPS.", nameof(video));
    }

    /// <summary>Writes <c>ftyp</c> and opens <c>mdat</c>.</summary>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        byte[] head = Head();
        await output.WriteAsync(head, cancellationToken);
        started = true;
    }

    /// <summary><see cref="StartAsync"/>, for callers that write synchronously.</summary>
    public void Start()
    {
        output.Write(Head());
        started = true;
    }

    // ftyp, then mdat's header with its size left zero until the end.
    private byte[] Head()
    {
        if (started) throw new InvalidOperationException("The writer has already been started.");
        var head = new MemoryStream();
        var ftyp = new MemoryStream();
        WriteFourCc(ftyp, "isom");
        WriteUInt32(ftyp, 0x200);
        WriteFourCc(ftyp, "isom");
        WriteFourCc(ftyp, "iso2");
        WriteFourCc(ftyp, "avc1");
        WriteFourCc(ftyp, "mp41");
        WriteBox(head, "ftyp", ftyp.ToArray());
        mdatHeaderPosition = output.Position + head.Length;
        WriteUInt32(head, 0);
        WriteFourCc(head, "mdat");
        return head.ToArray();
    }

    /// <summary>
    /// Appends one video frame, Annex B as the encoder made it. Parameter sets in it are dropped (they live in avcC),
    /// as are access unit delimiters; every other NAL unit is stored behind its four-byte length.
    /// </summary>
    public async Task WriteVideoAsync(ReadOnlyMemory<byte> annexB, bool keyFrame, CancellationToken cancellationToken = default)
    {
        MemoryStream sample = VideoSample(annexB, keyFrame);
        await output.WriteAsync(sample.GetBuffer().AsMemory(0, (int)sample.Length), cancellationToken);
    }

    /// <summary><see cref="WriteVideoAsync"/>, for callers that write synchronously.</summary>
    public void WriteVideo(ReadOnlySpan<byte> annexB, bool keyFrame)
    {
        MemoryStream sample = VideoSample(annexB.ToArray(), keyFrame);
        output.Write(sample.GetBuffer(), 0, (int)sample.Length);
    }

    // The frame as an MP4 sample (each NAL unit behind its length), recorded in the table where it will land.
    private MemoryStream VideoSample(ReadOnlyMemory<byte> annexB, bool keyFrame)
    {
        EnsureOpen();
        var sample = new MemoryStream();
        foreach (ReadOnlyMemory<byte> nal in SplitAnnexB(annexB))
        {
            int type = nal.Span[0] & 0x1F;
            if (type is 7 or 8 or 9) continue;
            WriteUInt32(sample, (uint)nal.Length);
            sample.Write(nal.Span);
        }
        if (sample.Length == 0) throw new ArgumentException("The frame holds no slice data.", nameof(annexB));
        videoSamples.Add((output.Position, (int)sample.Length, keyFrame));
        return sample;
    }

    /// <summary>Appends one MP3 frame and the samples per channel it carries (1152 for MPEG-1 layer III).</summary>
    public async Task WriteAudioAsync(ReadOnlyMemory<byte> frame, int sampleCount, CancellationToken cancellationToken = default)
    {
        AudioSample(frame.Length, sampleCount);
        await output.WriteAsync(frame, cancellationToken);
    }

    /// <summary><see cref="WriteAudioAsync"/>, for callers that write synchronously.</summary>
    public void WriteAudio(ReadOnlySpan<byte> frame, int sampleCount)
    {
        AudioSample(frame.Length, sampleCount);
        output.Write(frame);
    }

    private void AudioSample(int length, int sampleCount)
    {
        EnsureOpen();
        if (audio is null) throw new InvalidOperationException("This movie has no audio track.");
        if (length == 0) throw new ArgumentException("An empty frame has no place in a sample table.");
        audioSamples.Add((output.Position, length, sampleCount));
    }

    private void EnsureOpen()
    {
        if (!started || finished) throw new InvalidOperationException("The writer is not open for samples.");
    }

    /// <summary>Patches <c>mdat</c>'s size and writes <c>moov</c>.</summary>
    public async Task FinishAsync(CancellationToken cancellationToken = default)
    {
        if (Close() is not { } moov) return;
        await WriteBoxAsync("moov", moov, cancellationToken);
        await output.FlushAsync(cancellationToken);
    }

    /// <summary><see cref="FinishAsync"/>, for callers that write synchronously.</summary>
    public void Finish()
    {
        if (Close() is not { } moov) return;
        WriteBox(output, "moov", moov);
        output.Flush();
    }

    // Patches mdat's size and builds moov, or nothing when already finished.
    private byte[]? Close()
    {
        if (!started) throw new InvalidOperationException("The writer was never started.");
        if (finished) return null;
        finished = true;
        long mdatBytes = output.Position - mdatHeaderPosition;
        if (mdatBytes > uint.MaxValue) throw new NotSupportedException("The movie exceeds 4 GB, which needs a 64-bit mdat this writer does not emit.");
        long end = output.Position;
        output.Position = mdatHeaderPosition;
        var size = new byte[4];
        WriteUInt32At(size, 0, (uint)mdatBytes);
        output.Write(size);
        output.Position = end;
        return BuildMoov();
    }

    // ── moov ────────────────────────────────────────────────────────────────────

    private long VideoMediaDuration => (long)videoSamples.Count * video.FrameDuration;

    private long AudioMediaDuration
    {
        get
        {
            long total = 0;
            foreach (var s in audioSamples) total += s.Duration;
            return total;
        }
    }

    private long VideoMovieDuration => VideoMediaDuration * MovieTimescale / video.Timescale;

    private long AudioPresentedSamples => audio is null ? 0 : audio.Samples ?? Math.Max(0, AudioMediaDuration - audio.EncoderDelay);

    private long AudioMovieDuration => audio is null ? 0 : AudioPresentedSamples * MovieTimescale / audio.SampleRate;

    private byte[] BuildMoov()
    {
        var moov = new MemoryStream();
        var mvhd = new MemoryStream();
        WriteUInt32(mvhd, 0);
        WriteUInt32(mvhd, 0);
        WriteUInt32(mvhd, 0);
        WriteUInt32(mvhd, MovieTimescale);
        WriteUInt32(mvhd, (uint)Math.Max(VideoMovieDuration, AudioMovieDuration));
        WriteUInt32(mvhd, 0x00010000);
        WriteUInt16(mvhd, 0x0100);
        WriteUInt16(mvhd, 0);
        WriteUInt32(mvhd, 0);
        WriteUInt32(mvhd, 0);
        WriteUnityMatrix(mvhd);
        for (int i = 0; i < 6; i++) WriteUInt32(mvhd, 0);
        WriteUInt32(mvhd, audio is null ? 2u : 3u);
        WriteBox(moov, "mvhd", mvhd.ToArray());
        WriteBox(moov, "trak", BuildVideoTrak());
        if (audio is not null && audioSamples.Count > 0) WriteBox(moov, "trak", BuildAudioTrak(audio));
        if (Tags.Count > 0) WriteBox(moov, "udta", BuildUdta());
        return moov.ToArray();
    }

    // mov_write_udta_tag for an mp4 with FF_MOV_FLAG_USE_MDTA: just the meta box.
    private byte[] BuildUdta()
    {
        var meta = new MemoryStream();
        WriteUInt32(meta, 0);                                // version and flags
        // mov_write_mdta_hdlr_tag: a fixed 33 bytes, the name an empty string.
        var hdlr = new MemoryStream();
        WriteUInt32(hdlr, 0);
        WriteUInt32(hdlr, 0);
        WriteFourCc(hdlr, "mdta");
        WriteUInt32(hdlr, 0);
        WriteUInt32(hdlr, 0);
        WriteUInt32(hdlr, 0);
        hdlr.WriteByte(0);
        WriteBox(meta, "hdlr", hdlr.ToArray());
        // mov_write_mdta_keys_tag: each key behind its size and the mdta namespace.
        var keys = new MemoryStream();
        WriteUInt32(keys, 0);
        WriteUInt32(keys, (uint)Tags.Count);
        foreach (KeyValuePair<string, string> tag in Tags)
        {
            byte[] key = Encoding.UTF8.GetBytes(tag.Key);
            WriteUInt32(keys, (uint)(key.Length + 8));
            WriteFourCc(keys, "mdta");
            keys.Write(key);
        }
        WriteBox(meta, "keys", keys.ToArray());
        // mov_write_mdta_ilst_tag: entries numbered from 1 in the keys' order, each holding the long-style data atom
        // (mov_write_string_data_tag with long_style): type 1, UTF-8, locale 0.
        var ilst = new MemoryStream();
        for (int i = 0; i < Tags.Count; i++)
        {
            byte[] value = Encoding.UTF8.GetBytes(Tags[i].Value);
            WriteUInt32(ilst, (uint)(8 + 16 + value.Length));
            WriteUInt32(ilst, (uint)(i + 1));
            WriteUInt32(ilst, (uint)(16 + value.Length));
            WriteFourCc(ilst, "data");
            WriteUInt32(ilst, 1);
            WriteUInt32(ilst, 0);
            ilst.Write(value);
        }
        WriteBox(meta, "ilst", ilst.ToArray());
        var udta = new MemoryStream();
        WriteBox(udta, "meta", meta.ToArray());
        return udta.ToArray();
    }

    private byte[] Tkhd(uint trackId, long duration, bool isAudio)
    {
        var b = new MemoryStream();
        WriteUInt32(b, 0x0000_0003);                         // version 0; enabled, in movie
        WriteUInt32(b, 0);
        WriteUInt32(b, 0);
        WriteUInt32(b, trackId);
        WriteUInt32(b, 0);
        WriteUInt32(b, (uint)duration);
        WriteUInt32(b, 0);
        WriteUInt32(b, 0);
        WriteUInt16(b, 0);                                   // layer
        WriteUInt16(b, isAudio ? (ushort)1 : (ushort)0);     // alternate group
        WriteUInt16(b, isAudio ? (ushort)0x0100 : (ushort)0);
        WriteUInt16(b, 0);
        WriteUnityMatrix(b);
        WriteUInt32(b, isAudio ? 0 : (uint)video.Width << 16);
        WriteUInt32(b, isAudio ? 0 : (uint)video.Height << 16);
        return b.ToArray();
    }

    private static byte[] Mdhd(int timescale, long duration)
    {
        var b = new MemoryStream();
        WriteUInt32(b, 0);
        WriteUInt32(b, 0);
        WriteUInt32(b, 0);
        WriteUInt32(b, (uint)timescale);
        WriteUInt32(b, (uint)duration);
        WriteUInt16(b, 0x55C4);                              // "und"
        WriteUInt16(b, 0);
        return b.ToArray();
    }

    private static byte[] Hdlr(string type, string name)
    {
        var b = new MemoryStream();
        WriteUInt32(b, 0);
        WriteUInt32(b, 0);
        WriteFourCc(b, type);
        WriteUInt32(b, 0);
        WriteUInt32(b, 0);
        WriteUInt32(b, 0);
        WriteNullTerminated(b, name);
        return b.ToArray();
    }

    private static byte[] Dinf()
    {
        var url = new MemoryStream();
        WriteUInt32(url, 0x0000_0001);
        var dref = new MemoryStream();
        WriteUInt32(dref, 0);
        WriteUInt32(dref, 1);
        WriteBox(dref, "url ", url.ToArray());
        var dinf = new MemoryStream();
        WriteBox(dinf, "dref", dref.ToArray());
        return dinf.ToArray();
    }

    private byte[] BuildVideoTrak()
    {
        var trak = new MemoryStream();
        WriteBox(trak, "tkhd", Tkhd(1, VideoMovieDuration, false));
        var mdia = new MemoryStream();
        WriteBox(mdia, "mdhd", Mdhd(video.Timescale, VideoMediaDuration));
        WriteBox(mdia, "hdlr", Hdlr("vide", "VideoHandler"));
        var minf = new MemoryStream();
        var vmhd = new MemoryStream();
        WriteUInt32(vmhd, 1);                                // version 0, flags 1
        WriteUInt16(vmhd, 0);
        WriteUInt16(vmhd, 0);
        WriteUInt16(vmhd, 0);
        WriteUInt16(vmhd, 0);
        WriteBox(minf, "vmhd", vmhd.ToArray());
        WriteBox(minf, "dinf", Dinf());

        var stbl = new MemoryStream();
        var avcc = new MemoryStream();
        avcc.WriteByte(1);                                   // configurationVersion
        avcc.WriteByte(sps[1]);                              // profile
        avcc.WriteByte(sps[2]);                              // compatibility
        avcc.WriteByte(sps[3]);                              // level
        avcc.WriteByte(0xFF);                                // lengthSizeMinusOne = 3
        avcc.WriteByte(0xE1);                                // one SPS
        WriteUInt16(avcc, (ushort)sps.Length);
        avcc.Write(sps);
        avcc.WriteByte(1);                                   // one PPS
        WriteUInt16(avcc, (ushort)pps.Length);
        avcc.Write(pps);
        var entry = new MemoryStream();
        for (int i = 0; i < 6; i++) entry.WriteByte(0);
        WriteUInt16(entry, 1);                               // data reference index
        for (int i = 0; i < 16; i++) entry.WriteByte(0);     // predefined and reserved
        WriteUInt16(entry, (ushort)video.Width);
        WriteUInt16(entry, (ushort)video.Height);
        WriteUInt32(entry, 0x00480000);                      // 72 dpi
        WriteUInt32(entry, 0x00480000);
        WriteUInt32(entry, 0);
        WriteUInt16(entry, 1);                               // frame count
        for (int i = 0; i < 32; i++) entry.WriteByte(0);     // compressor name
        WriteUInt16(entry, 0x0018);                          // depth
        WriteUInt16(entry, 0xFFFF);                          // predefined -1
        WriteBox(entry, "avcC", avcc.ToArray());
        var stsd = new MemoryStream();
        WriteUInt32(stsd, 0);
        WriteUInt32(stsd, 1);
        WriteBox(stsd, "avc1", entry.ToArray());
        WriteBox(stbl, "stsd", stsd.ToArray());

        var stts = new MemoryStream();
        WriteUInt32(stts, 0);
        WriteUInt32(stts, 1);
        WriteUInt32(stts, (uint)videoSamples.Count);
        WriteUInt32(stts, (uint)video.FrameDuration);
        WriteBox(stbl, "stts", stts.ToArray());

        var keys = new List<int>();
        for (int i = 0; i < videoSamples.Count; i++) if (videoSamples[i].Key) keys.Add(i + 1);
        if (keys.Count < videoSamples.Count)
        {
            var stss = new MemoryStream();
            WriteUInt32(stss, 0);
            WriteUInt32(stss, (uint)keys.Count);
            foreach (int k in keys) WriteUInt32(stss, (uint)k);
            WriteBox(stbl, "stss", stss.ToArray());
        }
        WriteSampleLocations(stbl, videoSamples.ConvertAll(s => (s.Offset, s.Size)));
        WriteBox(minf, "stbl", stbl.ToArray());
        WriteBox(mdia, "minf", minf.ToArray());
        WriteBox(trak, "mdia", mdia.ToArray());
        return trak.ToArray();
    }

    private byte[] BuildAudioTrak(Mp4Mp3Track track)
    {
        var trak = new MemoryStream();
        WriteBox(trak, "tkhd", Tkhd(2, AudioMovieDuration, true));
        // The edit list: the whole presentation from the end of the encoder's delay on.
        var elst = new MemoryStream();
        WriteUInt32(elst, 0);
        WriteUInt32(elst, 1);
        WriteUInt32(elst, (uint)AudioMovieDuration);
        WriteUInt32(elst, (uint)track.EncoderDelay);
        WriteUInt32(elst, 0x00010000);
        var edts = new MemoryStream();
        WriteBox(edts, "elst", elst.ToArray());
        WriteBox(trak, "edts", edts.ToArray());

        var mdia = new MemoryStream();
        WriteBox(mdia, "mdhd", Mdhd(track.SampleRate, AudioMediaDuration));
        WriteBox(mdia, "hdlr", Hdlr("soun", "SoundHandler"));
        var minf = new MemoryStream();
        var smhd = new MemoryStream();
        WriteUInt32(smhd, 0);
        WriteUInt16(smhd, 0);
        WriteUInt16(smhd, 0);
        WriteBox(minf, "smhd", smhd.ToArray());
        WriteBox(minf, "dinf", Dinf());

        var stbl = new MemoryStream();
        // esds: ES descriptor, decoder config (object type 0x6B, MPEG-1 audio; stream type audio), SL config.
        var decoderConfig = new MemoryStream();
        decoderConfig.WriteByte(0x6B);
        decoderConfig.WriteByte(0x15);
        decoderConfig.WriteByte(0);
        decoderConfig.WriteByte(0);
        decoderConfig.WriteByte(0);                          // buffer size
        WriteUInt32(decoderConfig, (uint)track.Bitrate);     // max bitrate
        WriteUInt32(decoderConfig, (uint)track.Bitrate);     // average bitrate
        var es = new MemoryStream();
        WriteUInt16(es, 2);                                  // ES_ID: the track
        es.WriteByte(0);
        WriteDescriptor(es, 0x04, decoderConfig.ToArray());
        WriteDescriptor(es, 0x06, [0x02]);
        var esds = new MemoryStream();
        WriteUInt32(esds, 0);
        WriteDescriptor(esds, 0x03, es.ToArray());
        var entry = new MemoryStream();
        for (int i = 0; i < 6; i++) entry.WriteByte(0);
        WriteUInt16(entry, 1);
        WriteUInt32(entry, 0);
        WriteUInt32(entry, 0);
        WriteUInt16(entry, (ushort)track.Channels);
        WriteUInt16(entry, 16);
        WriteUInt16(entry, 0);
        WriteUInt16(entry, 0);
        WriteUInt32(entry, (uint)(Math.Min(track.SampleRate, 65535) << 16));
        WriteBox(entry, "esds", esds.ToArray());
        var stsd = new MemoryStream();
        WriteUInt32(stsd, 0);
        WriteUInt32(stsd, 1);
        WriteBox(stsd, "mp4a", entry.ToArray());
        WriteBox(stbl, "stsd", stsd.ToArray());

        var runs = new List<(int Count, int Duration)>();
        foreach (var s in audioSamples)
        {
            if (runs.Count > 0 && runs[^1].Duration == s.Duration) runs[^1] = (runs[^1].Count + 1, s.Duration);
            else runs.Add((1, s.Duration));
        }
        var stts = new MemoryStream();
        WriteUInt32(stts, 0);
        WriteUInt32(stts, (uint)runs.Count);
        foreach ((int count, int duration) in runs)
        {
            WriteUInt32(stts, (uint)count);
            WriteUInt32(stts, (uint)duration);
        }
        WriteBox(stbl, "stts", stts.ToArray());
        WriteSampleLocations(stbl, audioSamples.ConvertAll(s => (s.Offset, s.Size)));
        WriteBox(minf, "stbl", stbl.ToArray());
        WriteBox(mdia, "minf", minf.ToArray());
        WriteBox(trak, "mdia", mdia.ToArray());
        return trak.ToArray();
    }

    // stsc (every sample its own chunk), stsz, and stco (co64 when an offset needs it).
    private static void WriteSampleLocations(Stream stbl, List<(long Offset, int Size)> samples)
    {
        var stsc = new MemoryStream();
        WriteUInt32(stsc, 0);
        WriteUInt32(stsc, 1);
        WriteUInt32(stsc, 1);
        WriteUInt32(stsc, 1);
        WriteUInt32(stsc, 1);
        WriteBox(stbl, "stsc", stsc.ToArray());
        var stsz = new MemoryStream();
        WriteUInt32(stsz, 0);
        WriteUInt32(stsz, 0);
        WriteUInt32(stsz, (uint)samples.Count);
        foreach (var s in samples) WriteUInt32(stsz, (uint)s.Size);
        WriteBox(stbl, "stsz", stsz.ToArray());
        bool wide = samples.Count > 0 && samples[^1].Offset > uint.MaxValue;
        var stco = new MemoryStream();
        WriteUInt32(stco, 0);
        WriteUInt32(stco, (uint)samples.Count);
        foreach (var s in samples)
        {
            if (wide) { WriteUInt32(stco, (uint)(s.Offset >> 32)); }
            WriteUInt32(stco, (uint)s.Offset);
        }
        WriteBox(stbl, wide ? "co64" : "stco", stco.ToArray());
    }

    // ── plumbing ────────────────────────────────────────────────────────────────

    /// <summary>The NAL units of an Annex B stream (three- or four-byte start codes), without their start codes.</summary>
    public static List<ReadOnlyMemory<byte>> SplitAnnexB(ReadOnlyMemory<byte> data)
    {
        var units = new List<ReadOnlyMemory<byte>>();
        ReadOnlySpan<byte> span = data.Span;
        int start = -1;
        for (int i = 0; i + 2 < span.Length; i++)
        {
            if (span[i] == 0 && span[i + 1] == 0 && span[i + 2] == 1)
            {
                if (start >= 0)
                {
                    int end = i;
                    while (end > start && span[end - 1] == 0) end--;
                    if (end > start) units.Add(data[start..end]);
                }
                start = i + 3;
                i += 2;
            }
        }
        if (start >= 0 && start < span.Length) units.Add(data[start..]);
        return units;
    }

    private static void WriteDescriptor(Stream s, byte tag, byte[] payload)
    {
        s.WriteByte(tag);
        // Four-byte length, as ffmpeg's mov muxer writes it.
        int length = payload.Length;
        s.WriteByte((byte)(0x80 | (length >> 21 & 0x7F)));
        s.WriteByte((byte)(0x80 | (length >> 14 & 0x7F)));
        s.WriteByte((byte)(0x80 | (length >> 7 & 0x7F)));
        s.WriteByte((byte)(length & 0x7F));
        s.Write(payload);
    }

    private async Task WriteBoxAsync(string type, byte[] content, CancellationToken cancellationToken)
    {
        var header = new byte[8];
        WriteUInt32At(header, 0, (uint)(8 + content.Length));
        WriteFourCcAt(header, 4, type);
        await output.WriteAsync(header, cancellationToken);
        await output.WriteAsync(content, cancellationToken);
    }

    private static void WriteBox(Stream s, string type, byte[] content)
    {
        WriteUInt32(s, (uint)(8 + content.Length));
        WriteFourCc(s, type);
        s.Write(content);
    }

    private static void WriteUInt32(Stream s, uint v)
    {
        s.WriteByte((byte)(v >> 24));
        s.WriteByte((byte)(v >> 16));
        s.WriteByte((byte)(v >> 8));
        s.WriteByte((byte)v);
    }

    private static void WriteUInt16(Stream s, ushort v)
    {
        s.WriteByte((byte)(v >> 8));
        s.WriteByte((byte)v);
    }

    private static void WriteUInt32At(byte[] a, int at, uint v)
    {
        a[at] = (byte)(v >> 24);
        a[at + 1] = (byte)(v >> 16);
        a[at + 2] = (byte)(v >> 8);
        a[at + 3] = (byte)v;
    }

    private static void WriteFourCc(Stream s, string type)
    {
        foreach (char c in type) s.WriteByte((byte)c);
    }

    private static void WriteFourCcAt(byte[] a, int at, string type)
    {
        for (int i = 0; i < type.Length; i++) a[at + i] = (byte)type[i];
    }

    private static void WriteNullTerminated(Stream s, string value)
    {
        foreach (byte b in Encoding.UTF8.GetBytes(value)) s.WriteByte(b);
        s.WriteByte(0);
    }

    private static void WriteUnityMatrix(Stream s)
    {
        WriteUInt32(s, 0x00010000); WriteUInt32(s, 0); WriteUInt32(s, 0);
        WriteUInt32(s, 0); WriteUInt32(s, 0x00010000); WriteUInt32(s, 0);
        WriteUInt32(s, 0); WriteUInt32(s, 0); WriteUInt32(s, 0x40000000);
    }
}
