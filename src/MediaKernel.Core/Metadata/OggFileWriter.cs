// Rewriting an existing Ogg file's comment header - the container work that OggTagWriter's pages
// and packets exist to serve, and the hardest of the containers for one structural reason.
//
// WHY THIS CANNOT BE PATCHED IN PLACE, WHICH EVERY OTHER CONTAINER HERE CAN BE. APE, ID3, FLAC and
// ASF all have a tag that is a run of bytes at a known offset with a length field; a bigger tag is
// a bigger run of bytes and nothing else in the file cares. An Ogg file has no tag. It has a
// logical bitstream of PAGES, each carrying a PAGE SEQUENCE NUMBER and a CRC over its own bytes.
// If the new comment packet occupies a different number of pages than the old one - and it will,
// as soon as a comment list crosses 65,025 bytes or stops crossing it - then every page after it
// is numbered wrong, and a page numbered wrong is a page a reader reports as a hole. So the whole
// logical bitstream is re-emitted: header pages rebuilt from their packets, audio pages copied
// payload-for-payload with fresh sequence numbers and fresh checksums.
//
// THE PAGINATION RULE FOR THE HEADER PACKETS IS FFMPEG'S, NOT ONE OF OUR OWN. ogg_write_header
// (oggenc.c:642) buffers header[0] alone and flushes it; then buffers header[1] and header[2] into
// one accumulator and flushes once at the end. ogg_buffer_data (oggenc.c:223) is what fills that
// accumulator, and with header=1 it skips both of its flush heuristics - the pref_size/pref_duration
// check and the "avoid a continued page" check are both behind !header - so the ONLY thing that
// ends a header page early is reaching 255 segments. That is the whole rule, and it is why
// rewriting a file ffmpeg wrote with the comments ffmpeg wrote must reproduce the file byte for
// byte. That identity is this file's gate: it tests the pagination, the sequence numbering, the
// CRCs and the header/audio boundary at once, against an oracle that is not our own expectations.
//
// WHAT IS DELIBERATELY REFUSED RATHER THAN GUESSED. A file whose pages carry more than one serial
// number (multiplexed video+audio, or chained streams back to back); a sequence number that skips
// (which is how Ogg says a page was lost, and renumbering it would launder the damage into a file
// that looks intact); a page whose stored CRC does not match its contents, for the same reason; a
// codec whose header packets we cannot count; and a stream whose last header packet shares its
// page with audio data, because repaginating audio would move packets between pages and a page's
// granule describes the packets that END in it. Each of those throws and says which it was.
//
// THE VENDOR STRING IS PRESERVED, NOT REWRITTEN. ffmpeg's muxer puts its own identification there
// because it is writing a new file; this is editing an existing one, and the vendor string records
// what produced the stream. metaflac and vorbiscomment both leave it alone. It is also what makes
// the byte-identity gate possible at all.

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace MediaKernel.Core.Metadata;

/// <summary>Replaces the comment header of an existing Ogg file, re-emitting the bitstream.</summary>
public static class OggFileWriter
{
    /// <summary>The most payload bytes a page can hold: 255 segments of 255 bytes.</summary>
    public const int MaxPagePayload = 255 * 255;

    /// <summary>The largest a single page can be, header and lacing table included.</summary>
    public const int MaxPageBytes =
        OggTagWriter.PageHeaderBytes + OggTagWriter.MaxSegments + MaxPagePayload;

    /// <summary>
    /// Which Ogg mapping a file uses, which decides how its headers are framed.
    /// </summary>
    /// <remarks>
    /// Private, and deliberately not merged with <see cref="OggCommentCodec"/> or with the
    /// demuxer's OggCodecType: those two answer "how is a comment packet framed" and "what decodes
    /// this stream", and this one answers "how many header packets does this mapping declare and
    /// which of them is the comment". The three questions have different answers for Ogg FLAC,
    /// where the packet count is not fixed at all.
    /// </remarks>
    private enum OggMapping
    {
        /// <summary>Three header packets; the comment is packet 2, with a framing bit.</summary>
        Vorbis,

        /// <summary>Two header packets; the comment is "OpusTags", with no framing bit.</summary>
        Opus,

        /// <summary>One packet per FLAC metadata block, ending with the last-block flag set.</summary>
        Flac,
    }

    /// <summary>
    /// Rewrites <paramref name="filePath"/> in place with a new comment header.
    /// </summary>
    /// <remarks>
    /// The whole file is rewritten to a sibling temporary and moved over the original, because
    /// every page after the comment header changes. There is no in-place path and there cannot be
    /// one: see the note at the top of this file.
    /// </remarks>
    public static void Write(string filePath, IEnumerable<KeyValuePair<string, string>> tags,
                             Action<TagCommit>? beforeCommit = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(filePath);
        ArgumentNullException.ThrowIfNull(tags);

        string temporary = filePath + ".mktmp";

        try
        {
            using (FileStream source = File.OpenRead(filePath))
            using (FileStream destination = File.Create(temporary))
            {
                Rewrite(source, destination, tags);
                destination.Flush(flushToDisk: true);
            }

            FileCommit.Replace(filePath, temporary, beforeCommit);
        }
        catch
        {
            // A half-written temporary is worse than none: the next run would find it and the user
            // would find a file they did not ask for beside the one they did.
            TemporaryFile.TryDelete(temporary);

            throw;
        }
    }

    /// <summary>
    /// Re-emits an Ogg logical bitstream from <paramref name="source"/> with a new comment header.
    /// </summary>
    /// <param name="tags">
    /// The comment list, which REPLACES the file's existing one entirely rather than merging with
    /// it - the same thing ffmpeg and vorbiscomment do. A caller that means to add one field reads
    /// the existing tags first and passes them back with the field added.
    ///
    /// A SEQUENCE OF PAIRS RATHER THAN A DICTIONARY, because a Vorbis comment list is not a map:
    /// a key may appear as many times as it likes, and <c>METADATA_BLOCK_PICTURE</c> has to, since
    /// a file with a front cover and a back cover carries two comments of that name. A dictionary
    /// parameter made that unrepresentable - the second picture would have overwritten the first
    /// or thrown - which is why writing pictures here needed this signature before it needed any
    /// picture code. <see cref="ReadComments"/> has always returned pairs for the same reason.
    /// </param>
    /// <param name="vendor">
    /// The vendor string, or null to keep the file's own - which is the default because this is an
    /// editor and the vendor string records what produced the stream.
    /// </param>
    public static void Rewrite(Stream source, Stream destination,
                               IEnumerable<KeyValuePair<string, string>> tags, string? vendor = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(tags);

        var headers = ReadHeaderPackets(source, out uint serial, out OggMapping mapping,
                                        out uint nextSourceSequence);
        int commentAt = FindCommentPacket(headers, mapping);

        if (commentAt == 0)
        {
            // Unreachable through the signature checks - no mapping's identification packet looks
            // like its comment packet - but the emission below replaces a packet at index 1 or
            // later, so a comment found at 0 would be written out UNCHANGED and the caller would
            // be told the file was updated. A tag writer that silently does nothing is the worst
            // failure available to it.
            throw new InvalidDataException(
                $"The comment header is the identification packet of this {mapping} stream, " +
                "which is not a file any encoder produces and not one this writer can edit.");
        }

        byte[] replacement = BuildComment(headers[commentAt], mapping, tags,
                                          vendor ?? ReadVendor(headers[commentAt], mapping));

        var emitter = new PageEmitter(destination, serial);

        try
        {
            // ogg_write_header's first loop: header[0] alone, then the page is flagged as the
            // beginning of the stream and flushed.
            emitter.BufferData(headers[0], packetGranule: 0);
            emitter.MarkBeginningOfStream();
            emitter.FlushPage();

            // Its second loop: every remaining header packet into one accumulator, flushed once.
            for (int i = 1; i < headers.Count; i++)
                emitter.BufferData(i == commentAt ? replacement : headers[i], packetGranule: 0);

            emitter.FlushPage();

            // And then the rest of the file, page for page, with new sequence numbers.
            CopyRemainingPages(source, emitter, serial, nextSourceSequence);
        }
        finally
        {
            emitter.Dispose();
        }
    }

    /// <summary>
    /// Reads the comment list of an Ogg file in the order it is stored, with its vendor string.
    /// </summary>
    /// <remarks>
    /// Separate from <see cref="VorbisComment.FfVorbisComment"/>, which is the READER: that one
    /// applies ffmpeg's canonical names and joins a repeated field with a semicolon, both of which
    /// are right for display and wrong for editing - a rewrite built from them would silently
    /// collapse two ARTIST lines into one. This returns the entries as they are written.
    /// </remarks>
    public static List<KeyValuePair<string, string>> ReadComments(Stream source, out string vendor)
    {
        ArgumentNullException.ThrowIfNull(source);

        var headers = ReadHeaderPackets(source, out _, out OggMapping mapping, out _);
        int commentAt = FindCommentPacket(headers, mapping);

        vendor = ReadVendor(headers[commentAt], mapping);
        return ParseComments(CommentPayload(headers[commentAt], mapping));
    }

    /// <summary>The entries of a comment block, as they are written.</summary>
    internal static List<KeyValuePair<string, string>> ParseComments(ReadOnlySpan<byte> payload)
    {
        int at = 4 + BinaryPrimitives.ReadInt32LittleEndian(payload);

        if (at < 4 || at + 4 > payload.Length)
            throw new InvalidDataException("The vendor string runs past the end of the comments.");

        int count = BinaryPrimitives.ReadInt32LittleEndian(payload[at..]);
        at += 4;

        // Four bytes of length per entry, so a count larger than what remains could describe is a
        // truncated or forged block and never a readable one.
        if (count < 0 || (long)count * 4 > payload.Length - at)
        {
            throw new InvalidDataException(
                $"The comment block declares {count} entries and has only {payload.Length - at} " +
                "bytes left to hold them.");
        }

        var entries = new List<KeyValuePair<string, string>>(count);

        for (int i = 0; i < count; i++)
        {
            int length = BinaryPrimitives.ReadInt32LittleEndian(payload[at..]);
            at += 4;

            if (length < 0 || length > payload.Length - at)
            {
                throw new InvalidDataException(
                    $"Comment entry {i} claims {length} bytes and {payload.Length - at} remain.");
            }

            string entry = Encoding.UTF8.GetString(payload.Slice(at, length));
            at += length;

            int equals = entry.IndexOf('=');

            if (equals < 0)
            {
                throw new InvalidDataException(
                    $"A comment entry has no '=' in it: '{entry}'. Every entry in a Vorbis " +
                    "comment list is NAME=value, and one without a separator cannot be edited " +
                    "without deciding what it was supposed to mean.");
            }

            entries.Add(new KeyValuePair<string, string>(entry[..equals], entry[(equals + 1)..]));
        }

        return entries;
    }

    /// <summary>
    /// Reads pages from the start of the stream until every header packet is assembled.
    /// </summary>
    /// <remarks>
    /// This is also where the file is checked for the things we refuse rather than guess at, and
    /// it leaves the stream positioned on the first page after the headers - which is the first
    /// audio page, because the last header packet is required to end on a page boundary.
    /// </remarks>
    private static List<byte[]> ReadHeaderPackets(Stream source, out uint serial,
                                                  out OggMapping mapping,
                                                  out uint nextSourceSequence)
    {
        var packets = new List<byte[]>();
        var pending = new MemoryStream();
        OggMapping? identified = null;
        uint? streamSerial = null;
        uint expectedSequence = 0;
        bool continuing = false;

        while (true)
        {
            if (!TryReadPage(source, out SourcePage page, isFirstPage: streamSerial is null))
            {
                throw new InvalidDataException(
                    identified is null
                        ? "The stream is empty, so it is not an Ogg file."
                        : $"The file ends inside its {identified} header packets, with " +
                          $"{packets.Count} of them assembled. A truncated header is not " +
                          "something to repair by guessing.");
            }

            if (streamSerial is null)
            {
                if ((page.HeaderType & 0x02) == 0)
                {
                    throw new InvalidDataException(
                        "The first page is not flagged as the beginning of a stream. Either this " +
                        "is the middle of an Ogg file or a reader has already been seeking in it.");
                }

                streamSerial = page.Serial;
            }
            else if (page.Serial != streamSerial)
            {
                throw new InvalidDataException(
                    $"Page {page.Sequence} belongs to serial {page.Serial} and the stream began " +
                    $"with {streamSerial}. More than one logical bitstream means a multiplexed " +
                    "file (video with its audio) or a chained one (two recordings end to end), " +
                    "and rewriting one stream of several would renumber pages that belong to " +
                    "another. Refused rather than corrupted.");
            }

            if (page.Sequence != expectedSequence)
            {
                throw new InvalidDataException(
                    $"Page sequence {page.Sequence} follows {expectedSequence - 1}. A gap is how " +
                    "Ogg records that a page was lost, and renumbering the pages after it would " +
                    "turn a file a reader can see is damaged into one it cannot.");
            }

            expectedSequence++;

            bool pageContinues = (page.HeaderType & 0x01) != 0;

            if (pageContinues != continuing)
            {
                throw new InvalidDataException(
                    continuing
                        ? $"Page {page.Sequence} is not flagged as continued, but the previous " +
                          "page ended mid-packet. The flag and the lacing table disagree about " +
                          "where a packet begins."
                        : $"Page {page.Sequence} is flagged as continued, but the previous page " +
                          "ended on a packet boundary. There is nothing for it to continue.");
            }

            for (int segment = 0, at = 0; segment < page.Lacing.Length; segment++)
            {
                byte length = page.Lacing[segment];
                pending.Write(page.Payload, at, length);
                at += length;

                if (length == 255)
                    continue;

                packets.Add(pending.ToArray());
                pending.SetLength(0);

                identified ??= Identify(packets[0]);

                if (!HeadersComplete(identified.Value, packets))
                    continue;

                if (segment != page.Lacing.Length - 1)
                {
                    throw new InvalidDataException(
                        $"The last {identified} header packet ends {page.Lacing.Length - 1 - segment} " +
                        $"segments before the end of page {page.Sequence}, so audio data shares a " +
                        "page with the headers. Rewriting the comment would move those packets " +
                        "to a different page, and a page's granule position describes the " +
                        "packets that end in it - so the timing would change. Refused.");
                }

                serial = streamSerial.Value;
                mapping = identified.Value;
                nextSourceSequence = expectedSequence;
                return packets;
            }

            continuing = page.Lacing.Length > 0 && page.Lacing[^1] == 255;
        }
    }

    /// <summary>Copies every remaining page through, verbatim but renumbered.</summary>
    /// <param name="expectedSequence">
    /// The sequence number the SOURCE's next page should carry, which is NOT the number the next
    /// page will be written with. The whole reason this writer exists is that a comment header can
    /// change the number of pages the headers occupy, and from that point on the two numberings
    /// differ by exactly that change. Checking the source's numbering against the output's
    /// reported a lost page in every file whose comment header grew - which is to say, in the only
    /// case this writer was built for.
    /// </param>
    private static void CopyRemainingPages(Stream source, PageEmitter emitter, uint serial,
                                           uint expectedSequence)
    {
        bool sawEndOfStream = false;

        while (TryReadPage(source, out SourcePage page))
        {
            if (page.Serial != serial)
            {
                throw new InvalidDataException(
                    $"Page {page.Sequence} belongs to serial {page.Serial}, not the stream's " +
                    $"{serial}. More than one logical bitstream - multiplexed or chained - is " +
                    "refused rather than corrupted.");
            }

            // BEFORE the sequence check, because a chained file's second stream restarts its
            // numbering at zero - so the gap check would fire on it first and report a lost page,
            // which is a different problem with a different answer.
            if (sawEndOfStream)
            {
                throw new InvalidDataException(
                    $"Page {page.Sequence} comes after the page flagged as the end of the stream. " +
                    "That is a chained file - two logical bitstreams end to end - and its second " +
                    "stream would be renumbered into the first. Refused.");
            }

            if (page.Sequence != expectedSequence)
            {
                throw new InvalidDataException(
                    $"Page sequence {page.Sequence} follows {expectedSequence - 1}. A gap means a " +
                    "lost page, and renumbering past it would hide the damage.");
            }

            sawEndOfStream = (page.HeaderType & 0x04) != 0;
            expectedSequence++;
            emitter.CopyPage(page);
        }

        if (!sawEndOfStream)
        {
            throw new InvalidDataException(
                "No page in the file is flagged as the end of the stream, so the file is " +
                "truncated. A rewrite would produce a file that looks whole and is not.");
        }
    }

    /// <summary>Which mapping the first header packet announces.</summary>
    private static OggMapping Identify(ReadOnlySpan<byte> first)
    {
        if (first.Length > 7 && first[0] == 0x01 && first.Slice(1, 6).SequenceEqual("vorbis"u8))
            return OggMapping.Vorbis;

        if (first.Length >= 8 && first[..8].SequenceEqual("OpusHead"u8))
            return OggMapping.Opus;

        if (first.Length >= 5 && first[0] == 0x7F && first.Slice(1, 4).SequenceEqual("FLAC"u8))
            return OggMapping.Flac;

        string shown = Encoding.ASCII.GetString(first[..Math.Min(8, first.Length)])
                               .Replace('\0', '.');

        throw new NotSupportedException(
            $"The first header packet begins '{shown}', which is not a mapping this writer " +
            "handles. Each Ogg mapping declares its own number of header packets and frames its " +
            "comment header differently - Theora takes three packets and a 0x81 prefix, Speex " +
            "two and no prefix at all, a Skeleton stream puts fishead before everything - so a " +
            "writer that guessed would produce a file that parses and means something else.");
    }

    /// <summary>Whether every header packet this mapping declares has been assembled.</summary>
    private static bool HeadersComplete(OggMapping mapping, List<byte[]> packets) => mapping switch
    {
        // Identification, comment, setup. The Vorbis specification fixes the count at three.
        OggMapping.Vorbis => packets.Count == 3,

        // OpusHead and OpusTags, both mandatory, and nothing else before the audio.
        OggMapping.Opus => packets.Count == 2,

        // One packet per FLAC metadata block, and the block header's top bit says which is last.
        // ffmpeg writes exactly two (ogg_build_flac_headers sets 0x84 on the comment), but flac's
        // own muxer writes a seektable and padding as further packets, so the flag decides.
        OggMapping.Flac => packets.Count >= 2 && (packets[^1][0] & 0x80) != 0,

        _ => throw new ArgumentOutOfRangeException(nameof(mapping), mapping, null),
    };

    /// <summary>Finds the comment packet by its signature rather than by its position.</summary>
    /// <remarks>
    /// By signature because "the second header packet" is an assumption and a signature is a fact
    /// - the same reason VorbisComment.CommentPayload checks one. For Ogg FLAC it is genuinely not
    /// the second packet whenever the encoder wrote a block before it.
    /// </remarks>
    private static int FindCommentPacket(List<byte[]> headers, OggMapping mapping)
    {
        for (int i = 0; i < headers.Count; i++)
        {
            if (IsComment(headers[i], mapping))
                return i;
        }

        throw new InvalidDataException(
            $"No comment header is present in this {mapping} stream. Every Ogg mapping requires " +
            "one, so a file without it was not written by anything that agrees with the " +
            "specification, and inserting one would change the header packet count that the " +
            "identification packet declares.");
    }

    private static bool IsComment(ReadOnlySpan<byte> packet, OggMapping mapping) => mapping switch
    {
        OggMapping.Vorbis =>
            packet.Length > 7 && packet[0] == 0x03 && packet.Slice(1, 6).SequenceEqual("vorbis"u8),

        OggMapping.Opus =>
            packet.Length >= 8 && packet[..8].SequenceEqual("OpusTags"u8),

        // Metadata block type 4 is VORBIS_COMMENT; the top bit is the last-block flag.
        OggMapping.Flac => packet.Length >= 4 && (packet[0] & 0x7F) == 4,

        _ => throw new ArgumentOutOfRangeException(nameof(mapping), mapping, null),
    };

    /// <summary>The comment payload inside a comment packet, past this mapping's framing.</summary>
    private static ReadOnlySpan<byte> CommentPayload(ReadOnlySpan<byte> packet, OggMapping mapping)
    {
        int offset = mapping switch
        {
            // The offsets ogg_write_vorbiscomment is called with: 7, 8 and 4.
            OggMapping.Vorbis => 7,
            OggMapping.Opus => 8,
            OggMapping.Flac => 4,
            _ => throw new ArgumentOutOfRangeException(nameof(mapping), mapping, null),
        };

        // Vorbis has a framing bit after the payload; the other two have nothing after it.
        int trailing = mapping == OggMapping.Vorbis ? 1 : 0;

        if (packet.Length < offset + trailing + 8)
        {
            throw new InvalidDataException(
                $"The comment packet is {packet.Length} bytes, which is not enough for a " +
                $"{mapping} framing plus a vendor length and a comment count.");
        }

        return packet[offset..(packet.Length - trailing)];
    }

    /// <summary>The vendor string a comment packet carries.</summary>
    private static string ReadVendor(ReadOnlySpan<byte> packet, OggMapping mapping)
    {
        ReadOnlySpan<byte> payload = CommentPayload(packet, mapping);
        int length = BinaryPrimitives.ReadInt32LittleEndian(payload);

        if (length < 0 || length + 4 > payload.Length)
        {
            throw new InvalidDataException(
                $"The vendor string claims {length} bytes and the comment payload is only " +
                $"{payload.Length}.");
        }

        return Encoding.UTF8.GetString(payload.Slice(4, length));
    }

    /// <summary>Builds the replacement comment packet, framed as this mapping wants it.</summary>
    private static byte[] BuildComment(byte[] original, OggMapping mapping,
                                       IEnumerable<KeyValuePair<string, string>> tags, string vendor)
    {
        switch (mapping)
        {
            case OggMapping.Vorbis:
                return OggTagWriter.BuildCommentPacket(tags, OggCommentCodec.Vorbis, vendor);

            case OggMapping.Opus:
                return OggTagWriter.BuildCommentPacket(tags, OggCommentCodec.Opus, vendor);

            case OggMapping.Flac:
            {
                // A FLAC metadata block, so the four bytes in front of the payload are a block
                // header and its 24-bit length - and the LAST-BLOCK FLAG IS THE ORIGINAL'S. It
                // says whether audio follows this block immediately, which has nothing to do with
                // the comments and everything to do with what else the encoder wrote.
                byte[] payload = VorbisCommentWriter.BuildComments(tags, vendor);
                byte[] header = VorbisCommentWriter.BlockHeader(
                    4, (original[0] & 0x80) != 0, payload.Length);

                return [.. header, .. payload];
            }

            default:
                throw new ArgumentOutOfRangeException(nameof(mapping), mapping, null);
        }
    }

    /// <summary>One page as it was found in the file.</summary>
    private readonly struct SourcePage
    {
        public byte HeaderType { get; init; }
        public long Granule { get; init; }
        public uint Serial { get; init; }
        public uint Sequence { get; init; }
        public byte[] Lacing { get; init; }
        public byte[] Payload { get; init; }
    }

    /// <summary>
    /// Reads one page, or returns false at a clean end of stream.
    /// </summary>
    /// <remarks>
    /// THE STORED CRC IS VERIFIED HERE, which matters more than it looks: every page this writer
    /// emits gets a correct checksum, so rewriting a file with a damaged page would replace a
    /// checksum that says "this page is wrong" with one that says it is fine. The damage would
    /// survive and the evidence of it would not.
    /// </remarks>
    private static bool TryReadPage(Stream source, out SourcePage page, bool isFirstPage = false)
    {
        page = default;

        Span<byte> header = stackalloc byte[OggTagWriter.PageHeaderBytes];
        int read = source.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);

        if (read == 0)
            return false;

        if (read < header.Length)
        {
            throw new InvalidDataException(
                $"The file ends {header.Length - read} bytes into a page header. A tag rewrite of " +
                "a truncated file would write out a file that no longer looks truncated.");
        }

        if (!header[..4].SequenceEqual("OggS"u8))
        {
            // The same missing four bytes mean two different things, and the difference is the
            // whole of what the caller can do about it: at offset zero the file is not an Ogg
            // file, and anywhere else it is one whose page boundaries have been lost.
            throw new InvalidDataException(
                isFirstPage
                    ? "The file does not begin with 'OggS', so it is not an Ogg file."
                    : "A page does not begin with 'OggS'. Either the file has data between its " +
                      "pages or an earlier page's lacing table was read wrongly, and in both " +
                      "cases the page boundaries after this point are unknown.");
        }

        if (header[4] != 0)
        {
            throw new InvalidDataException(
                $"A page declares Ogg stream structure version {header[4]}, and the only version " +
                "that exists is 0.");
        }

        byte[] lacing = new byte[header[26]];
        ReadRest(source, lacing, "lacing table");

        int payloadBytes = 0;
        foreach (byte value in lacing)
            payloadBytes += value;

        byte[] payload = new byte[payloadBytes];
        ReadRest(source, payload, "payload");

        uint stored = BinaryPrimitives.ReadUInt32BigEndian(header[22..26]);

        // The CRC is computed with its own field zeroed, so zero it before recomputing - and the
        // running value chains straight through the lacing table and payload because this CRC has
        // no final xor to undo.
        header[22..26].Clear();
        uint computed = OggTagWriter.Crc(payload, OggTagWriter.Crc(lacing, OggTagWriter.Crc(header)));

        if (computed != stored)
        {
            uint sequence = BinaryPrimitives.ReadUInt32LittleEndian(header[18..22]);

            throw new InvalidDataException(
                $"Page {sequence} stores CRC 0x{stored:x8} and its {payloadBytes} bytes " +
                $"checksum to 0x{computed:x8}. The page is damaged. Rewriting the file would " +
                "give it a correct checksum and so destroy the only evidence that it is.");
        }

        page = new SourcePage
        {
            HeaderType = header[5],
            Granule = BinaryPrimitives.ReadInt64LittleEndian(header[6..14]),
            Serial = BinaryPrimitives.ReadUInt32LittleEndian(header[14..18]),
            Sequence = BinaryPrimitives.ReadUInt32LittleEndian(header[18..22]),
            Lacing = lacing,
            Payload = payload,
        };

        return true;
    }

    /// <summary>
    /// Fills <paramref name="destination"/> or says which part of which page ran out.
    /// </summary>
    /// <remarks>
    /// ReadExactly would do the reading and throw "Unable to read beyond the end of the stream",
    /// which is true and tells the caller nothing about what it was holding. A tag writer handed a
    /// truncated file should name the truncation, because the alternative a user will reach for is
    /// to try again.
    /// </remarks>
    private static void ReadRest(Stream source, Span<byte> destination, string what)
    {
        int read = source.ReadAtLeast(destination, destination.Length, throwOnEndOfStream: false);

        if (read < destination.Length)
        {
            throw new InvalidDataException(
                $"The file ends {destination.Length - read} bytes short of a page's {what}, so it " +
                "is truncated. Rewriting it would produce a file that no longer looks truncated.");
        }
    }

    /// <summary>
    /// Accumulates packets into pages and writes them - a translation of ogg_buffer_data and
    /// ogg_buffer_page with the non-header paths removed.
    /// </summary>
    /// <remarks>
    /// The removed paths are the two flush heuristics, both of which sit behind !header in the C
    /// (oggenc.c:248 and :286): a header page is ended by nothing but reaching 255 segments and by
    /// the explicit flush at the end of ogg_write_header. Keeping only that is not a divergence,
    /// it is the branch the C takes for exactly these packets.
    /// </remarks>
    private sealed class PageEmitter : IDisposable
    {
        private readonly Stream destination;
        private readonly uint serial;
        private readonly byte[] pageBuffer = ArrayPool<byte>.Shared.Rent(MaxPageBytes);
        private readonly byte[] payload = new byte[MaxPagePayload];
        private readonly byte[] lacing = new byte[OggTagWriter.MaxSegments];

        private int payloadBytes;
        private int segments;
        private long granule = -1;
        private byte flags;

        public PageEmitter(Stream destination, uint serial)
        {
            this.destination = destination;
            this.serial = serial;
        }

        /// <summary>The sequence number the next page will carry.</summary>
        public uint Sequence { get; private set; }

        /// <summary>ogg_buffer_data, for a header packet.</summary>
        public void BufferData(ReadOnlySpan<byte> packet, long packetGranule)
        {
            // size / 255 + 1, which is where the trailing zero at exact multiples of 255 comes
            // from: 255 bytes is two segments, [255, 0].
            int totalSegments = packet.Length / 255 + 1;
            int offset = 0;
            int remaining = packet.Length;

            for (int i = 0; i < totalSegments;)
            {
                int run = Math.Min(totalSegments - i, OggTagWriter.MaxSegments - segments);

                // A page that opens in the middle of a packet says so.
                if (i > 0 && segments == 0)
                    flags |= 0x01;

                for (int k = 0; k < run - 1; k++)
                    lacing[segments + k] = 255;

                segments += run - 1;

                int length = Math.Min(remaining, run * 255);
                lacing[segments++] = (byte)(length - ((run - 1) * 255));

                packet.Slice(offset, length).CopyTo(payload.AsSpan(payloadBytes));
                offset += length;
                remaining -= length;
                payloadBytes += length;
                i += run;

                // The granule belongs to the page where the packet ENDS, and a page flushed mid
                // packet keeps -1 - which is stored as 0xffffffffffffffff and means "no position".
                if (i == totalSegments)
                    granule = packetGranule;

                if (segments == OggTagWriter.MaxSegments)
                    FlushPage();
            }
        }

        /// <summary>
        /// Flags the page under construction as the beginning of the stream.
        /// </summary>
        /// <remarks>
        /// ogg_write_header sets this AFTER buffering header[0] rather than before, so if that
        /// packet ever needed more than 255 segments the flag would land on its last page instead
        /// of its first. No identification packet is 65KB, so the C's behaviour and the sensible
        /// behaviour are the same file - but this is a translation, so it is the C's.
        /// </remarks>
        public void MarkBeginningOfStream() => flags |= 0x02;

        /// <summary>ogg_buffer_page: emits the page under construction and resets it.</summary>
        public void FlushPage()
        {
            if (segments == 0)
            {
                throw new InvalidOperationException(
                    "There is nothing buffered to flush. The C queues an empty page here, which " +
                    "is unreachable for every mapping this writer accepts because each of them " +
                    "has at least two header packets - so rather than emit a zero-segment page " +
                    "that no encoder produces, this says so.");
            }

            int written = OggTagWriter.WritePage(pageBuffer, payload.AsSpan(0, payloadBytes),
                                                 lacing.AsSpan(0, segments), flags, granule,
                                                 serial, Sequence++);

            destination.Write(pageBuffer, 0, written);

            payloadBytes = 0;
            segments = 0;
            granule = -1;
            flags = 0;
        }

        /// <summary>
        /// Writes a page from the source file through unchanged, except its sequence and checksum.
        /// </summary>
        public void CopyPage(SourcePage page)
        {
            if (segments != 0)
            {
                throw new InvalidOperationException(
                    "A page is still under construction. Copying a source page now would put it " +
                    "before data that belongs ahead of it.");
            }

            int written = OggTagWriter.WritePage(pageBuffer, page.Payload, page.Lacing,
                                                 page.HeaderType, page.Granule, serial,
                                                 Sequence++);

            destination.Write(pageBuffer, 0, written);
        }

        public void Dispose() => ArrayPool<byte>.Shared.Return(pageBuffer);
    }
}
