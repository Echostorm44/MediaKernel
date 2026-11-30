using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using MediaKernel.Core.Audio;
using MediaKernel.Core.Demuxers;
using MediaKernel.Core.Ripping;

namespace MediaKernel.Core.Codecs.Audio.Alac;

/// <summary>
/// The outcome of levelling an Apple Lossless file.
/// </summary>
public sealed class AlacGainResult
{
    /// <summary>Whether a new file was produced.</summary>
    public bool Applied { get; init; }

    /// <summary>Why it was refused, or null when it was applied.</summary>
    public string? RefusedBecause { get; init; }

    /// <summary>The levelled file, or null on a refusal.</summary>
    public byte[]? Output { get; init; }

    /// <summary>Frames per channel decoded, scaled and encoded again.</summary>
    public long FramesScaled { get; init; }

    /// <summary>Samples clamped at full scale, which is the irreversible part.</summary>
    public long SamplesClamped { get; init; }

    /// <summary>ALAC packets read out of the original.</summary>
    public int PacketsRead { get; init; }

    /// <summary>
    /// Bytes of <c>udta</c> carried onto the output verbatim, and the atoms counted in it.
    /// </summary>
    /// <remarks>
    /// Reported as a size and a count rather than as a flag, because "tags were carried" is the
    /// claim a rebuild-from-a-model also makes while dropping every atom it cannot name.
    /// </remarks>
    public int UdtaBytesCarried { get; init; }

    /// <summary>Distinct atoms found inside the carried <c>ilst</c>.</summary>
    public int IlstAtomsCarried { get; init; }

    /// <summary>Whether the original carried a Nero <c>chpl</c> chapter list, which travels.</summary>
    public bool ChapterListCarried { get; init; }

    /// <summary>The gain applied, in dB.</summary>
    public double AppliedDb { get; init; }
}

/// <summary>
/// Levels an Apple Lossless file by decoding, scaling the samples and encoding again.
/// </summary>
/// <remarks>
/// <para>
/// The same shape as <see cref="Flac.FlacGainEditor"/> and for the same reason — ALAC has no gain
/// field, so unlike MP3, AAC and Opus this cannot be a field edit — but with one difference that
/// makes it the most dangerous of the levelling paths: <b>its failure mode is a corrupted
/// container rather than wrong audio.</b> A FLAC with a mis-scaled sample plays quietly; an MP4
/// whose sample table disagrees with its <c>mdat</c> does not play at all, and the damage is not
/// visible until someone tries.
/// </para>
/// <para>
/// <b>So the sample table is never edited.</b> That is the whole design. Re-encoding changes the
/// length of every packet, which invalidates <c>stsz</c>, <c>stco</c>, <c>stsc</c> and
/// <c>stts</c> together, and patching four interlocking tables in place is precisely the
/// operation that produces a file that looks fine and is not. Instead the audio is decoded,
/// scaled, and handed to the ordinary ALAC encoder, which <b>writes a whole new MP4</b> whose
/// tables it computed from the packets it actually wrote. The tables are therefore correct by
/// construction rather than by arithmetic, and the <c>ripping-alac</c> gate already holds that
/// writer's output byte-identical to ffmpeg's.
/// </para>
/// <para>
/// <b>The tags are copied as opaque bytes, not rebuilt.</b> The whole <c>udta</c> box travels,
/// which carries <c>meta/ilst</c> and anything beside it. Rebuilding from
/// <see cref="AudioMetadata"/> would keep the fourteen fields this tree models and silently lose
/// the rest: measured read-only across all 55 MP4-family files in the user's libraries, they
/// hold <b>26 distinct <c>ilst</c> atoms</b>, among them 147 freeform <c>----</c> atoms,
/// <c>tmpo</c> in 46 files and <c>stik</c> — what marks a file as an audiobook rather than music
/// — in 9. Copying the box also carries the Nero <c>chpl</c> chapter list that 8 of them have,
/// which survives because <c>chpl</c> holds timestamps and this operation does not change the
/// duration.
/// </para>
/// <para>
/// <b>What is refused, and why each one would corrupt something.</b> A file with more than one
/// track, because the writer emits one and the others would vanish — a chapter or video track
/// among them. A non-ALAC track, because the gain editors are per codec and routing an AAC file
/// here would re-encode it lossily while reporting a lossless operation. A non-trivial edit list,
/// because the output carries no <c>elst</c> and the trim it describes would become audible
/// samples. A depth other than 16 bits, for the reason the FLAC path refuses it. And a fragmented
/// MP4, whose samples are described in <c>moof</c> boxes this path does not walk.
/// </para>
/// </remarks>
public static class AlacGainEditor
{
    /// <summary>
    /// Levels an Apple Lossless file, returning a new one.
    /// </summary>
    /// <remarks>
    /// A new array rather than an in-place edit. The caller writes it only on success, so a
    /// refusal cannot leave a half-levelled container on disk — which for an MP4 is the
    /// difference between a file that plays and a file that does not.
    /// </remarks>
    public static AlacGainResult ApplyGainDb(byte[] file, double decibels)
    {
        ArgumentNullException.ThrowIfNull(file);

        using var input = new MemoryStream(file, writable: false);
        using var demuxer = new Mp4Demuxer(input);

        if (!demuxer.Initialize())
        {
            return Refuse(
                "the file is not a readable MP4, so there is no sample table to decode from. "
              + "Levelling it would mean guessing where the packets are.");
        }

        if (demuxer.IsFragmented)
        {
            return Refuse(
                "the file is a fragmented MP4: its samples are described by moof boxes rather "
              + "than by one sample table, which this path does not walk. It needs its own "
              + "translation and its own gate row.");
        }

        if (demuxer.Tracks.Count != 1)
        {
            // The writer emits exactly one track. Anything else would be dropped, and a chapter
            // or video track disappearing is damage the audio gives no sign of.
            return Refuse(
                $"the file holds {demuxer.Tracks.Count} track(s). Only a single-track file is "
              + "levelled here, because the re-encode writes one track and every other one "
              + "would silently not survive it.");
        }

        Mp4Track track = demuxer.Tracks[0];

        string fourCc = FourCc(track.CodecFourCC);
        if (fourCc != "alac")
        {
            return Refuse(
                $"the track's sample entry is '{fourCc}', not 'alac'. Each codec has its own "
              + "gain editor, and re-encoding a lossy track through this one would lose a "
              + "generation of quality while reporting a lossless operation.");
        }

        if (track.CodecPrivate is null || track.CodecPrivate.Length == 0)
        {
            return Refuse(
                "the alac track carries no ALACSpecificConfig. ALAC has no in-band configuration "
              + "to fall back on, so it cannot be decoded at all.");
        }

        if (track.SampleCount <= 0)
        {
            return Refuse("the track's sample table is empty, so there is nothing to decode.");
        }

        // An edit list that trims is not decoration: the output carries no elst, so a trim
        // described there would become audible samples at the head of the levelled file.
        if (track.SkipSamples > 0 || track.EditListStartSkip > 0)
        {
            return Refuse(
                $"the track has an edit list that trims {track.SkipSamples} sample(s) "
              + $"({track.EditListStartSkip} in the movie timescale). The re-encode writes no "
              + "edit list, so that trim would become audible samples rather than staying "
              + "hidden. Refused rather than applied and reported as lossless.");
        }

        var decoder = new Alac();

        try
        {
            decoder.Initialize(NormaliseExtradata(track.CodecPrivate));
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException
                                      or IndexOutOfRangeException)
        {
            return Refuse($"the ALACSpecificConfig could not be parsed: {ex.Message}");
        }

        if (decoder.SampleSize != 16)
        {
            return Refuse(
                $"the file is {decoder.SampleSize}-bit. Only 16-bit ALAC is levelled here: the "
              + "wider depths decode to integers whose packing into the encoder is a separate "
              + "question, and getting it wrong is a 48 dB error rather than a subtle one. It "
              + "needs its own translation and its own gate row.");
        }

        int channels = decoder.Channels;
        if (channels is < 1 or > 8)
            return Refuse($"the file declares {channels} channel(s).");

        // ── The udta box, carried verbatim ──
        byte[]? udta = ReadUdtaPayload(file, out int ilstAtoms, out bool hasChapterList);

        // ── Decode, scale and encode one packet at a time ──
        //
        // Streamed, not buffered, for the reason the FLAC path is: an hour of 44.1 kHz stereo is
        // an int[] of 635 million elements, and an audiobook is ten hours. Nothing here needs
        // more than one packet at a time, since scaling is per sample and the encoder takes
        // frames.
        double linear = PcmVolume.DecibelsToLinear(decibels);
        long clamped = 0;
        long framesWritten = 0;
        int packets = 0;

        var interleaved = new int[decoder.MaxSamplesPerFrame * channels];
        var packetBytes = new byte[1 << 16];
        var pcmBytes = new byte[interleaved.Length * 2];

        using var encodeStream = new MemoryStream();
        var encoder = new AlacEncoder();

        try
        {
            encoder.InitializeAsync(encodeStream, new AudioEncoderSettings
            {
                SampleRate = decoder.SampleRate,
                Channels = channels,
                BitsPerSample = 16,
                Metadata = null,
                VerbatimMp4Udta = udta
            }).GetAwaiter().GetResult();

            while (demuxer.ReadTrackSample(track, out Mp4Packet packet))
            {
                if (packet.PayloadSize <= 0)
                {
                    return Refuse(
                        $"sample {packets} has a payload size of {packet.PayloadSize}, so the "
                      + "sample table does not describe a decodable packet.");
                }

                if (packetBytes.Length < packet.PayloadSize)
                    packetBytes = new byte[packet.PayloadSize];

                input.Position = packet.PayloadPosition;
                if (!TryReadExactly(input, packetBytes, packet.PayloadSize))
                {
                    return Refuse(
                        $"sample {packets} is declared {packet.PayloadSize} bytes at offset "
                      + $"{packet.PayloadPosition}, past the end of the file. The sample table "
                      + "and the mdat disagree, and this is exactly the damage a levelling tool "
                      + "must not add to.");
                }

                int decoded = decoder.DecodeFrame(packetBytes.AsSpan(0, packet.PayloadSize));
                if (decoded <= 0)
                {
                    return Refuse(
                        $"sample {packets} at offset {packet.PayloadPosition} did not decode, so "
                      + "the file cannot be re-encoded from its samples.");
                }

                // Interleave the decoder's planes, scale, and pack to the encoder's s16 input.
                int count = decoded * channels;
                for (int ch = 0; ch < channels; ch++)
                {
                    int[] plane = decoder.OutputPlanes[ch];
                    for (int i = 0; i < decoded; i++)
                        interleaved[i * channels + ch] = plane[i];
                }

                var block = interleaved.AsSpan(0, count);
                PcmVolumeResult scaled = PcmVolume.ScaleS16InPlace(block, channels, linear);
                if (!scaled.Applied)
                    return Refuse(scaled.RefusedBecause ?? "the samples could not be scaled.");

                clamped += scaled.SamplesClamped;

                for (int i = 0; i < count; i++)
                {
                    short s = (short)block[i];
                    pcmBytes[i * 2] = (byte)(s & 0xFF);
                    pcmBytes[i * 2 + 1] = (byte)((s >> 8) & 0xFF);
                }

                encoder.EncodeSamplesAsync(pcmBytes.AsMemory(0, count * 2))
                       .GetAwaiter().GetResult();

                framesWritten += decoded;
                packets++;
            }

            encoder.FinalizeAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException
                                      or IOException or InvalidDataException)
        {
            return Refuse($"the scaled samples could not be re-encoded: {ex.Message}");
        }
        finally
        {
            encoder.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        // Zero output is a failure, never a pass, and a short read would write a file quietly
        // shorter than the original.
        if (packets != track.SampleCount)
        {
            return Refuse(
                $"{packets} of the sample table's {track.SampleCount} packet(s) were read. "
              + "Re-encoding a short decode would write a file shorter than the original "
              + "without saying so.");
        }

        if (framesWritten <= 0)
            return Refuse("the packets decoded to no samples at all.");

        return new AlacGainResult
        {
            Applied = true,
            Output = encodeStream.ToArray(),
            FramesScaled = framesWritten,
            SamplesClamped = clamped,
            PacketsRead = packets,
            UdtaBytesCarried = udta?.Length ?? 0,
            IlstAtomsCarried = ilstAtoms,
            ChapterListCarried = hasChapterList,
            AppliedDb = decibels
        };
    }

    private static AlacGainResult Refuse(string because) =>
        new() { Applied = false, RefusedBecause = because };

    /// <summary>
    /// Normalises an ALACSpecificConfig to the 36-byte form <see cref="Alac.Initialize"/> takes.
    /// </summary>
    /// <remarks>
    /// The same two shapes <c>AlacDecoderAdapter</c> handles, and for the same reason: the
    /// demuxer hands over the atom's 28-byte payload, while ffmpeg's extradata is the whole
    /// 36-byte atom. Duplicated deliberately rather than shared, because the adapter's copy is
    /// on the decode path and this one is on a path that must refuse rather than guess.
    /// </remarks>
    private static byte[] NormaliseExtradata(byte[] codecPrivate)
    {
        var config = new byte[Alac.ExtradataSize];

        if (codecPrivate.Length >= Alac.ExtradataSize
            && codecPrivate[4] == (byte)'a' && codecPrivate[5] == (byte)'l'
            && codecPrivate[6] == (byte)'a' && codecPrivate[7] == (byte)'c')
        {
            Array.Copy(codecPrivate, config, Alac.ExtradataSize);
        }
        else if (codecPrivate.Length >= Alac.ExtradataSize - 8)
        {
            Array.Copy(codecPrivate, 0, config, 8, Alac.ExtradataSize - 8);
        }
        else
        {
            throw new InvalidDataException(
                $"an ALACSpecificConfig of {codecPrivate.Length} bytes is neither the 36-byte "
              + "atom nor its 28-byte payload.");
        }

        return config;
    }

    /// <summary>
    /// The payload of <c>moov/udta</c>, to be written onto the output unchanged.
    /// </summary>
    /// <remarks>
    /// A direct walk of the top-level boxes rather than anything the demuxer parsed, because the
    /// point is to copy bytes the parser does not understand. It also counts the atoms inside
    /// <c>ilst</c> and notices a <c>chpl</c>, so a gate can assert on what travelled instead of
    /// trusting that something did.
    /// </remarks>
    private static byte[]? ReadUdtaPayload(byte[] file, out int ilstAtoms, out bool hasChapterList)
    {
        ilstAtoms = 0;
        hasChapterList = false;

        if (!TryFindBox(file, 0, file.Length, "moov", out int moovAt, out int moovEnd))
            return null;

        if (!TryFindBox(file, moovAt, moovEnd, "udta", out int udtaAt, out int udtaEnd))
            return null;

        var payload = new byte[udtaEnd - udtaAt];
        Array.Copy(file, udtaAt, payload, 0, payload.Length);

        hasChapterList = TryFindBox(file, udtaAt, udtaEnd, "chpl", out _, out _);

        // meta carries a four-byte version/flags before its children, which is the one place an
        // MP4 box parser has to know something box-shaped is not.
        if (TryFindBox(file, udtaAt, udtaEnd, "meta", out int metaAt, out int metaEnd)
            && metaAt + 4 <= metaEnd
            && TryFindBox(file, metaAt + 4, metaEnd, "ilst", out int ilstAt, out int ilstEnd))
        {
            int at = ilstAt;
            while (at + 8 <= ilstEnd)
            {
                long size = ReadBigEndian32(file, at);
                if (size < 8 || at + size > ilstEnd) break;
                ilstAtoms++;
                at += (int)size;
            }
        }

        return payload;
    }

    /// <summary>Finds a direct child box by type, returning the span of its payload.</summary>
    private static bool TryFindBox(byte[] file, int start, int end, string type,
                                   out int payloadStart, out int payloadEnd)
    {
        payloadStart = 0;
        payloadEnd = 0;

        int at = start;
        while (at + 8 <= end)
        {
            long size = ReadBigEndian32(file, at);
            int headerSize = 8;

            if (size == 1)
            {
                // A 64-bit size. Only mdat is ever this large in practice, but a parser that
                // assumes so walks off the end of the one file that is not.
                if (at + 16 > end) return false;
                size = 0;
                for (int i = 0; i < 8; i++)
                    size = size << 8 | file[at + 8 + i];
                headerSize = 16;
            }
            else if (size == 0)
            {
                size = end - at;          // "to the end of the enclosing box"
            }

            if (size < headerSize || at + size > end) return false;

            if (Encoding.ASCII.GetString(file, at + 4, 4) == type)
            {
                payloadStart = at + headerSize;
                payloadEnd = at + (int)size;
                return true;
            }

            at += (int)size;
        }

        return false;
    }

    private static long ReadBigEndian32(byte[] file, int at) =>
        (long)file[at] << 24 | (long)file[at + 1] << 16 | (long)file[at + 2] << 8 | file[at + 3];

    private static string FourCc(uint value) => string.Create(4, value, static (span, v) =>
    {
        span[0] = (char)(byte)(v >> 24);
        span[1] = (char)(byte)(v >> 16);
        span[2] = (char)(byte)(v >> 8);
        span[3] = (char)(byte)v;
    });

    /// <summary>
    /// Reads exactly <paramref name="count"/> bytes, or reports that the file is short.
    /// </summary>
    /// <remarks>
    /// A single Read can return fewer bytes than asked for, and treating a short read as the
    /// whole packet would hand the decoder a truncated frame that it may well decode into
    /// plausible noise. See the "a file is not a socket" lesson.
    /// </remarks>
    private static bool TryReadExactly(Stream stream, byte[] buffer, int count)
    {
        int got = 0;
        while (got < count)
        {
            int n = stream.Read(buffer, got, count - got);
            if (n <= 0) return false;
            got += n;
        }

        return true;
    }
}
