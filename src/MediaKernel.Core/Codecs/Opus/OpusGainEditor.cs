using System.Buffers.Binary;
using MediaKernel.Core.Metadata;

namespace MediaKernel.Core.Codecs.Opus;

/// <summary>
/// The outcome of an Opus levelling pass.
/// </summary>
public sealed class OpusGainResult
{
    /// <summary>Whether the edit was applied.</summary>
    public bool Applied { get; init; }

    /// <summary>Why it was refused, or null when it was applied.</summary>
    public string? RefusedBecause { get; init; }

    /// <summary>The <c>output_gain</c> value before the edit, in 1/256 dB units.</summary>
    public short PreviousGainQ8 { get; init; }

    /// <summary>The value after it.</summary>
    public short NewGainQ8 { get; init; }

    /// <summary>The gain the file now carries, in dB.</summary>
    public double NewGainDb => NewGainQ8 / 256.0;
}

/// <summary>
/// Changes an Opus file's volume losslessly by editing the single <c>output_gain</c> field in its
/// <c>OpusHead</c>.
/// </summary>
/// <remarks>
/// <para>
/// The cheapest levelling of any format here. Opus defines a header field that every decoder
/// applies, so there is exactly one 16-bit value to change for the whole file — no per-frame
/// edit, no grid to land on, and nothing decoded. <see cref="OpusDecoder"/> already reads and
/// applies it; this is the writer that was missing.
/// </para>
/// <para>
/// The field is signed, little-endian, in units of 1/256 dB, and it is <b>absolute rather than
/// relative</b>: it is the gain the file carries, not an adjustment to be accumulated. Writing an
/// increment on top of whatever was there is how a file ends up levelled twice, so
/// <see cref="SetGainDb"/> sets and <see cref="AdjustGainDb"/> is explicit about adding.
/// </para>
/// <para>
/// Editing the header means rewriting the first Ogg page's CRC, which covers the whole page. The
/// CRC comes from <see cref="OggTagWriter.Crc"/> — the same implementation the tag writer uses and
/// whose output is checked against ffmpeg's byte for byte — rather than a second copy of the
/// polynomial.
/// </para>
/// </remarks>
public static class OpusGainEditor
{
    /// <summary>Byte offset of <c>output_gain</c> within an OpusHead packet.</summary>
    /// <remarks>
    /// "OpusHead" (8) + version (1) + channel count (1) + pre-skip (2) + input sample rate (4)
    /// = 16.
    /// </remarks>
    private const int GainOffsetInHeader = 16;

    /// <summary>The shortest OpusHead that can carry a gain.</summary>
    private const int MinimumHeaderLength = 19;

    /// <summary>
    /// Sets the file's gain to an absolute value in dB.
    /// </summary>
    /// <param name="ogg">The whole Ogg file.</param>
    /// <param name="gainDb">
    /// The gain the file should carry. Rounded to the nearest 1/256 dB, which is the field's
    /// resolution and fine enough that the rounding is inaudible.
    /// </param>
    public static OpusGainResult SetGainDb(Span<byte> ogg, double gainDb) =>
        Edit(ogg, _ => ToQ8(gainDb));

    /// <summary>
    /// Adds to the gain the file already carries.
    /// </summary>
    /// <remarks>
    /// For a file that has been levelled before, this is the honest operation: the existing value
    /// is part of the answer. <see cref="SetGainDb"/> discards it.
    /// </remarks>
    public static OpusGainResult AdjustGainDb(Span<byte> ogg, double deltaDb) =>
        Edit(ogg, existing => ToQ8(existing / 256.0 + deltaDb));

    /// <summary>Reads the gain a file carries without changing it.</summary>
    public static bool TryReadGainDb(ReadOnlySpan<byte> ogg, out double gainDb)
    {
        gainDb = 0;
        if (!TryFindHeader(ogg, out int headerStart, out int headerLength, out _, out _, out _))
            return false;
        if (headerLength < MinimumHeaderLength)
            return false;

        short q8 = (short)(ogg[headerStart + GainOffsetInHeader]
                           | (ogg[headerStart + GainOffsetInHeader + 1] << 8));
        gainDb = q8 / 256.0;
        return true;
    }

    private static short ToQ8(double gainDb)
    {
        double scaled = Math.Round(gainDb * 256.0, MidpointRounding.AwayFromZero);
        return (short)Math.Clamp(scaled, short.MinValue, short.MaxValue);
    }

    private static OpusGainResult Edit(Span<byte> ogg, Func<short, short> compute)
    {
        if (!TryFindHeader(ogg, out int headerStart, out int headerLength,
                           out int pageStart, out int pageLength, out string? failure))
        {
            return new OpusGainResult { Applied = false, RefusedBecause = failure };
        }

        if (headerLength < MinimumHeaderLength)
        {
            return new OpusGainResult
            {
                Applied = false,
                RefusedBecause = $"the OpusHead packet is {headerLength} bytes, too short to hold an " +
                                 $"output_gain at offset {GainOffsetInHeader}"
            };
        }

        int gainAt = headerStart + GainOffsetInHeader;
        short previous = (short)(ogg[gainAt] | (ogg[gainAt + 1] << 8));
        short updated = compute(previous);

        if (updated == previous)
        {
            return new OpusGainResult
            {
                Applied = false,
                RefusedBecause = $"the file already carries {previous / 256.0:0.###} dB, so the edit " +
                                 "would change nothing",
                PreviousGainQ8 = previous,
                NewGainQ8 = updated
            };
        }

        ogg[gainAt] = (byte)(updated & 0xFF);
        ogg[gainAt + 1] = (byte)((updated >> 8) & 0xFF);

        // The page CRC covers the whole page with its own CRC field zeroed, so it is cleared
        // before the checksum is taken and written back after.
        //
        // Written BIG-endian, which looks wrong for a field the Ogg spec calls little-endian and
        // is not: OggTagWriter.Crc is av_crc with AV_CRC_32_IEEE, whose table direction yields a
        // result byte-swapped relative to the Ogg convention, so the two cancel. This mirrors
        // OggTagWriter.WritePage exactly rather than re-deriving it, because that writer's output
        // is gated against ffmpeg's byte for byte and this one is not. Writing it little-endian
        // produced a file ffmpeg refused to decode at all.
        var page = ogg.Slice(pageStart, pageLength);
        page[22..26].Clear();
        BinaryPrimitives.WriteUInt32BigEndian(page[22..26], OggTagWriter.Crc(page));

        return new OpusGainResult
        {
            Applied = true,
            PreviousGainQ8 = previous,
            NewGainQ8 = updated
        };
    }

    /// <summary>
    /// Locates the OpusHead packet and the page carrying it.
    /// </summary>
    /// <remarks>
    /// OpusHead is required to be the only packet of the first page of its logical stream, so
    /// this reads the first page rather than scanning: a file where it is anywhere else is not a
    /// file this should be editing.
    /// </remarks>
    private static bool TryFindHeader(ReadOnlySpan<byte> ogg, out int headerStart, out int headerLength,
                                      out int pageStart, out int pageLength, out string? failure)
    {
        headerStart = headerLength = pageStart = pageLength = 0;
        failure = null;

        if (ogg.Length < 27 || !ogg[..4].SequenceEqual("OggS"u8))
        {
            failure = "not an Ogg file: no OggS capture pattern at the start";
            return false;
        }

        int segmentCount = ogg[26];
        int headerSize = 27 + segmentCount;
        if (ogg.Length < headerSize)
        {
            failure = "the first Ogg page's segment table is truncated";
            return false;
        }

        int payloadLength = 0;
        for (int i = 0; i < segmentCount; i++)
            payloadLength += ogg[27 + i];

        pageStart = 0;
        pageLength = headerSize + payloadLength;
        if (ogg.Length < pageLength)
        {
            failure = "the first Ogg page is truncated";
            return false;
        }

        headerStart = headerSize;
        headerLength = payloadLength;

        if (headerLength < 8 || !ogg.Slice(headerStart, 8).SequenceEqual("OpusHead"u8))
        {
            failure = "the first Ogg page does not carry an OpusHead packet, so this is not an Opus stream";
            return false;
        }

        return true;
    }
}
