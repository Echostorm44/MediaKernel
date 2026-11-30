using MediaKernel.Core.Audio;
using MediaKernel.Core.Demuxers;
using MediaKernel.Core.Ripping;

namespace MediaKernel.Core.Codecs.Audio.Flac;

/// <summary>
/// The outcome of levelling a FLAC file.
/// </summary>
public sealed class FlacGainResult
{
    /// <summary>Whether a new file was produced.</summary>
    public bool Applied { get; init; }

    /// <summary>Why it was refused, or null when it was applied.</summary>
    public string? RefusedBecause { get; init; }

    /// <summary>The levelled file, or null on a refusal.</summary>
    public byte[]? Output { get; init; }

    /// <summary>Frames per channel re-encoded.</summary>
    public long FramesScaled { get; init; }

    /// <summary>Samples clamped at full scale, which is the irreversible part.</summary>
    public long SamplesClamped { get; init; }

    /// <summary>Metadata blocks carried across from the original, byte for byte.</summary>
    public int BlocksCarried { get; init; }

    /// <summary>
    /// Whether a seek table was dropped, and why that is the right answer.
    /// </summary>
    /// <remarks>
    /// A SEEKTABLE's points hold byte offsets into the frames, and re-encoding moves every one of
    /// them. Carrying it unchanged would leave a file whose seek table points at the wrong places,
    /// which is worse than a file with none: a decoder trusts a seek table and merely scans
    /// without one. Reported rather than done quietly.
    /// </remarks>
    public bool SeekTableDropped { get; init; }

    /// <summary>The gain applied, in dB.</summary>
    public double AppliedDb { get; init; }
}

/// <summary>
/// Levels a FLAC file by decoding, scaling the samples and encoding again.
/// </summary>
/// <remarks>
/// <para>
/// Unlike MP3, AAC and Opus this is not a field edit — there is no gain field in FLAC — and unlike
/// WAV the samples cannot be scaled where they lie, because they are entropy-coded and every
/// frame's length changes. So the audio really is decoded, scaled and encoded again. It is
/// lossless in the sense that matters, no codec generation loss, but it is <b>not</b> the
/// bit-reversible operation the field edits are: the scaling rounds each sample onto the format's
/// grid.
/// </para>
/// <para>
/// <b>The metadata is copied verbatim, not rebuilt.</b> This is the part that makes or breaks the
/// operation. A FLAC file carries its tags in a VORBIS_COMMENT block that may hold anything —
/// ReplayGain figures, MusicBrainz identifiers, whatever the ripper wrote — plus APPLICATION
/// blocks belonging to other programs, a CUESHEET, and embedded pictures. An encoder that
/// understands tags and writes them back out loses every field it does not know, which is exactly
/// the silent damage that makes a levelling tool untrustworthy. So the blocks are carried across
/// as opaque bytes, and only the two that genuinely cannot survive are touched: STREAMINFO, which
/// has to be the new encode's, and SEEKTABLE, whose byte offsets no longer point anywhere.
/// </para>
/// <para>
/// <b>Sixteen bits only, for now.</b> A 24-bit FLAC decodes to integers whose packing into the
/// encoder's input is a separate question — the same one that makes 24-bit WAV refuse — and
/// getting it wrong is a 48 dB error rather than a subtle one. Refused by name instead of
/// attempted.
/// </para>
/// </remarks>
public static class FlacGainEditor
{
    /// <summary>
    /// Levels a FLAC file, returning a new one.
    /// </summary>
    /// <remarks>
    /// A new array rather than an in-place edit, because the frames change length. The caller
    /// writes it only on success, so a refusal cannot leave a half-levelled file on disk.
    /// </remarks>
    public static FlacGainResult ApplyGainDb(ReadOnlySpan<byte> file, double decibels)
    {
        if (!FlacDemuxer.TryReadMetadataBlocks(file, out var blocks, out int audioOffset))
        {
            return new FlacGainResult
            {
                Applied = false,
                RefusedBecause =
                    "the file is not a readable FLAC stream: its metadata block chain does not "
                  + "resolve. Levelling it would mean guessing where the frames start."
            };
        }

        var decoder = new FlacDecoder();
        if (!decoder.ParseStreamHeader(file, out _) || decoder.StreamInfo is null)
        {
            return new FlacGainResult
            {
                Applied = false,
                RefusedBecause = "the file's STREAMINFO could not be parsed."
            };
        }

        FlacStreamInfo info = decoder.StreamInfo.Value;

        if (info.BitsPerSample != 16)
        {
            return new FlacGainResult
            {
                Applied = false,
                RefusedBecause =
                    $"the file is {info.BitsPerSample}-bit. Only 16-bit FLAC is levelled here: "
                  + "the wider depths decode to integers whose packing into the encoder is a "
                  + "separate question, and getting it wrong is a 48 dB error rather than a "
                  + "subtle one. It needs its own translation and its own gate row."
            };
        }

        if (info.ChannelCount is 0 or > 8)
        {
            return new FlacGainResult
            {
                Applied = false,
                RefusedBecause = $"the file declares {info.ChannelCount} channel(s)."
            };
        }

        // ── Decode every frame into one interleaved buffer ──
        if (info.TotalSamples == 0)
        {
            return new FlacGainResult
            {
                Applied = false,
                RefusedBecause =
                    "STREAMINFO declares an unknown total sample count, so there is no way to "
                  + "size the decode or to check afterwards that every frame was read. A file "
                  + "that cannot be verified is not levelled."
            };
        }

        long totalSamples = (long)info.TotalSamples * info.ChannelCount;

        // ── Decode, scale and encode one block at a time ──
        //
        // Streamed rather than buffered, and the first version was not. It decoded the whole file
        // into one int[] and guarded only the ELEMENT COUNT, at int.MaxValue/4 — which permits a
        // 101-minute 44.1 kHz stereo file and would then hold a 2.0 GB int[], a 1.0 GB byte copy
        // of it and a ~0.6 GB output stream, all live at once. A 101-minute FLAC is an entirely
        // ordinary thing: a live set, a DJ mix, an opera act. Nothing needed the whole file in
        // memory either, since scaling is per sample and the encoder takes blocks, so the buffer
        // bought nothing but the risk.
        double linear = PcmVolume.DecibelsToLinear(decibels);
        long clamped = 0;
        long written = 0;

        var blockBuffer = new int[info.MaxBlockSize * info.ChannelCount];
        var blockBytes = new byte[blockBuffer.Length * 2];
        int at = audioOffset;

        using var encodeStream = new MemoryStream();
        var encoder = new FlacEncoder();

        try
        {
            encoder.InitializeAsync(encodeStream, new AudioEncoderSettings
            {
                SampleRate = (int)info.SampleRate,
                Channels = info.ChannelCount,
                BitsPerSample = 16,
                Metadata = null
            }).GetAwaiter().GetResult();

            while (at < file.Length && written < totalSamples)
            {
                if (!decoder.DecodeFrame(file[at..], blockBuffer, out int decoded, out int consumed)
                    || consumed <= 0)
                {
                    return new FlacGainResult
                    {
                        Applied = false,
                        RefusedBecause =
                            $"a frame at byte {at} could not be decoded, so the file cannot be "
                          + "re-encoded from its samples."
                    };
                }

                int produced = decoded * info.ChannelCount;
                if (written + produced > totalSamples)
                    produced = (int)(totalSamples - written);

                var block = blockBuffer.AsSpan(0, produced);
                PcmVolumeResult scaled = PcmVolume.ScaleS16InPlace(block, info.ChannelCount, linear);
                if (!scaled.Applied)
                {
                    return new FlacGainResult
                    {
                        Applied = false,
                        RefusedBecause = scaled.RefusedBecause
                    };
                }

                clamped += scaled.SamplesClamped;

                for (int i = 0; i < produced; i++)
                {
                    short s = (short)block[i];
                    blockBytes[i * 2] = (byte)(s & 0xFF);
                    blockBytes[i * 2 + 1] = (byte)((s >> 8) & 0xFF);
                }

                encoder.EncodeSamplesAsync(blockBytes.AsMemory(0, produced * 2))
                       .GetAwaiter().GetResult();

                written += produced;
                at += consumed;
            }

            encoder.FinalizeAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException
                                      or IOException)
        {
            return new FlacGainResult
            {
                Applied = false,
                RefusedBecause = $"the scaled samples could not be re-encoded: {ex.Message}"
            };
        }
        finally
        {
            encoder.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        // Zero output is a failure, never a pass — and a short decode means the re-encode would
        // silently truncate the file.
        if (written != totalSamples)
        {
            return new FlacGainResult
            {
                Applied = false,
                RefusedBecause =
                    $"the frames decoded to {written / info.ChannelCount} sample(s) where "
                  + $"STREAMINFO declares {info.TotalSamples}. Re-encoding a short decode would "
                  + "write a file shorter than the original without saying so."
            };
        }

        byte[] encoded = encodeStream.ToArray();

        if (!FlacDemuxer.TryReadMetadataBlocks(encoded, out var newBlocks, out int newAudioOffset)
            || newBlocks.Count == 0
            || newBlocks[0].BlockType != FlacMetadataBlockType.StreamInfo)
        {
            return new FlacGainResult
            {
                Applied = false,
                RefusedBecause =
                    "the re-encode did not produce a readable FLAC header, so its STREAMINFO "
                  + "cannot be combined with the original's metadata."
            };
        }

        FlacRawMetadataBlock newStreamInfo = newBlocks[0];

        // ── Rebuild: new STREAMINFO, the original's other blocks verbatim, the new frames ──
        var carried = new List<FlacRawMetadataBlock>();
        bool droppedSeekTable = false;

        foreach (FlacRawMetadataBlock block in blocks)
        {
            if (block.BlockType == FlacMetadataBlockType.StreamInfo)
                continue;

            if (block.BlockType == FlacMetadataBlockType.SeekTable)
            {
                // Its points are byte offsets into frames that have all moved. A wrong seek table
                // is worse than none, because a decoder trusts one and merely scans without it.
                droppedSeekTable = true;
                continue;
            }

            carried.Add(block);
        }

        var output = new MemoryStream();
        output.Write("fLaC"u8);

        WriteBlock(output, FlacMetadataBlockType.StreamInfo,
                   encoded.AsSpan(newStreamInfo.PayloadOffset, newStreamInfo.PayloadLength),
                   isLast: carried.Count == 0);

        for (int i = 0; i < carried.Count; i++)
        {
            FlacRawMetadataBlock block = carried[i];
            WriteBlock(output, block.BlockType,
                       file.Slice(block.PayloadOffset, block.PayloadLength),
                       isLast: i == carried.Count - 1);
        }

        output.Write(encoded.AsSpan(newAudioOffset));

        return new FlacGainResult
        {
            Applied = true,
            Output = output.ToArray(),
            FramesScaled = written / info.ChannelCount,
            SamplesClamped = clamped,
            BlocksCarried = carried.Count,
            SeekTableDropped = droppedSeekTable,
            AppliedDb = decibels
        };
    }

    /// <summary>
    /// Writes one metadata block header and payload.
    /// </summary>
    /// <remarks>
    /// The last-block flag is a parameter rather than carried from the source, because whichever
    /// block ends up last is the one that must have it. A file whose flag sits on a block in the
    /// middle is unreadable past that point, and a file with the flag on none of them walks into
    /// the frames looking for another header.
    /// </remarks>
    private static void WriteBlock(Stream output, FlacMetadataBlockType type,
                                   ReadOnlySpan<byte> payload, bool isLast)
    {
        output.WriteByte((byte)((isLast ? 0x80 : 0x00) | (byte)type));
        output.WriteByte((byte)(payload.Length >> 16));
        output.WriteByte((byte)(payload.Length >> 8));
        output.WriteByte((byte)payload.Length);
        output.Write(payload);
    }

}
