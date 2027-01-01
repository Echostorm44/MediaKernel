// Translated from libavformat/id3v2enc.c: the ID3v2 tag writer.
//
// This is the half of Stage 2 that IS a translation, and it is the half with an oracle - ffprobe
// reads back what it produces. The file surgery that puts the tag into an existing file is in
// TagWriter.cs and has no FFmpeg counterpart at all.
//
// WHAT FFMPEG'S WRITER CAN AND CANNOT DO, measured in Stage 1 and worth restating because it
// shapes this file. `ff_id3v2_write_metadata` picks UTF-16+BOM for v2.3 and UTF-8 for v2.4, and
// `id3v2_put_ttag` DOWNGRADES UTF-16+BOM to ISO-8859-1 when every string in the frame is ASCII -
// so a v2.3 tag of ASCII values comes out as encoding 0x00 and the same tag with one accented
// character comes out as 0x01. It cannot write ID3v2.2, cannot unsynchronise, and emits no
// v2.4 footer. Those limits are ffmpeg's and they are reproduced here rather than improved on,
// because the reader was gated against files ffmpeg wrote and the writer has to be judged by the
// same oracle.

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace MediaKernel.Core.Metadata;

/// <summary>
/// The frame a canonical tag value was READ FROM, so that writing it puts it back where it came
/// from rather than wherever the default mapping would choose.
/// </summary>
/// <param name="FrameId">The four-character id of the frame that produced the value.</param>
/// <param name="Descriptor">
/// The description a TXXX or COMM frame carried, which is also the canonical key the reader
/// derived from it. Null for a frame that has no description.
/// </param>
/// <param name="Language">The three-character language a COMM frame declared, if it was one.</param>
/// <remarks>
/// WHY THIS EXISTS. The canonical dictionary is lossy about where a value lived: a reader maps an
/// unmapped T frame to its own id, a TXXX to its description and a COMM to its description or to
/// "comment", and all three arrive as a plain key with a plain string. Written back through
/// ffmpeg's table the key is four characters beginning with 'T' or it becomes a TXXX frame, so a
/// COMM becomes TXXX:comment and a TBPM becomes TXXX:TBPM - the value survives and the frame does
/// not. Over the user's library that moved 1,801 comments and some two thousand other frames out
/// of the frames every other player reads. Carrying the origin alongside the value is what lets
/// the writer be exact instead: same id, same descriptor, same language, new text.
/// </remarks>
public sealed record Id3FrameOrigin(string FrameId, string? Descriptor, string? Language);

/// <summary>Builds an ID3v2 tag, as libavformat/id3v2enc.c does.</summary>
public static class Id3v2Writer
{
    private const byte EncodingIso8859 = 0;
    private const byte EncodingUtf16Bom = 1;
    private const byte EncodingUtf16Be = 2;
    private const byte EncodingUtf8 = 3;

    /// <summary>ID3v2_HEADER_SIZE, counted into the tag length for every frame.</summary>
    private const int HeaderSize = 10;

    /// <summary>ff_id3v2_4_tags: the text frames ID3v2.4 has and ID3v2.3 does not.</summary>
    private static readonly string[] V24OnlyTextFrames =
    [
        "TDEN", "TDOR", "TDRC", "TDRL", "TDTG", "TIPL", "TMCL", "TMOO",
        "TPRO", "TSOA", "TSOP", "TSOT", "TSST",
    ];

    /// <summary>ff_id3v2_3_tags: the text frames ID3v2.3 has and ID3v2.4 dropped.</summary>
    private static readonly string[] V23OnlyTextFrames =
    [
        "TDAT", "TIME", "TORY", "TRDA", "TSIZ", "TYER",
    ];

    /// <summary>
    /// Whether a frame id may be written into a tag of this version, which decides whether a
    /// value can go back into the frame it came from or has to take the default mapping.
    /// </summary>
    /// <remarks>
    /// FFMPEG'S OWN THREE TABLES ARE THE AUTHORITY HERE: `ff_id3v2_tags` holds the frames both
    /// versions have, and `ff_id3v2_3_tags` and `ff_id3v2_4_tags` hold the ones each version has
    /// alone. A frame listed for the OTHER version is refused - writing TDRC into a v2.3 tag or
    /// TYER into a v2.4 one produces a frame the version does not define, which is one of the
    /// perturbations the frame-for-frame gate was built to catch.
    ///
    /// An id in NEITHER table is allowed, and that is deliberate rather than lax. TCMP, TSO2,
    /// XSOP and NCON are in no specification and in no ffmpeg table, and the user's library has
    /// 1,383 files carrying XSOP; they are not version-specific, so there is nothing to get
    /// wrong by writing them back exactly where they were found.
    /// </remarks>
    public static bool FrameIdSuitsVersion(string frameId, int version)
    {
        ArgumentNullException.ThrowIfNull(frameId);

        return version == 3
            ? !V24OnlyTextFrames.Contains(frameId)
            : !V23OnlyTextFrames.Contains(frameId);
    }

    /// <summary>
    /// The smallest padding ffmpeg will write, and the comment in the C explains why it exists.
    /// </summary>
    /// <remarks>
    /// From `ff_id3v2_finish`: "The minimum of 10 is an arbitrary amount of padding at the end of
    /// the tag to fix cover art display with some software such as iTunes, Traktor, Serato, Torq."
    /// It is arbitrary and it is also load-bearing for compatibility, so it is kept at ffmpeg's
    /// value rather than tuned.
    /// </remarks>
    public const int MinimumPadding = 10;

    /// <summary>
    /// The largest tag ID3v2.3 can describe: the size field is 28 usable bits.
    /// </summary>
    public const int MaximumTagLength = 268435455;

    /// <summary>
    /// ff_id3v2_write_simple: a complete tag - header, frames, padding, and the size filled in.
    /// </summary>
    /// <param name="tags">Canonical tag names, as the readers produce them.</param>
    /// <param name="version">3 or 4. ffmpeg's writer supports no others.</param>
    /// <param name="paddingBytes">
    /// Negative for ffmpeg's default of 10. Clipped to at least <see cref="MinimumPadding"/>, which
    /// is what lets a later write reuse the space instead of moving the audio.
    /// </param>
    /// <param name="unsynchronisedLyrics">
    /// USLT frames to write. FFmpeg has no writer for this frame - see the remarks on
    /// <see cref="PutUslt"/> for what used to happen to lyrics instead and what it measured.
    /// </param>
    /// <param name="synchronisedLyrics">
    /// SYLT frames to write. FFmpeg has no code for this frame in either direction.
    /// </param>
    public static byte[] BuildTag(IReadOnlyDictionary<string, string> tags, int version,
                                  int paddingBytes = -1,
                                  IReadOnlyList<PreparedPicture>? pictures = null,
                                  IReadOnlyList<byte[]>? verbatimFrames = null,
                                  IReadOnlyList<UnsynchronisedLyrics>? unsynchronisedLyrics = null,
                                  IReadOnlyList<SynchronisedLyrics>? synchronisedLyrics = null,
                                  IReadOnlyDictionary<string, Id3FrameOrigin>? origins = null)
    {
        ArgumentNullException.ThrowIfNull(tags);

        if (version is not (3 or 4))
            throw new ArgumentOutOfRangeException(nameof(version), version,
                "ffmpeg's ID3v2 writer produces version 3 or 4 only. Unknown input fails loudly " +
                "rather than silently writing a tag no reader was promised.");

        // ff_id3v2_write_metadata: v2.3 gets UTF-16+BOM, v2.4 gets UTF-8 - and put_ttag may
        // downgrade the former per frame.
        byte encoding = version == 3 ? EncodingUtf16Bom : EncodingUtf8;

        var frames = new MemoryStream();
        var native = ToNativeFrameIds(tags, version, origins);

        foreach ((string frameId, string value, Id3FrameOrigin? origin) in native)
        {
            if (value.Length == 0)
                continue;

            if (origin is not null)
                PutOriginFrame(frames, origin, value, version, encoding);
            else if (frameId.StartsWith("TXXX:", StringComparison.Ordinal))
                PutTtag(frames, frameId["TXXX:".Length..], value, "TXXX", version, encoding);
            else
                PutTtag(frames, value, null, frameId, version, encoding);
        }

        // THE LYRICS FRAMES GO BETWEEN THE TEXT AND THE PICTURES, and the position is chosen
        // rather than inherited, because ffmpeg writes neither frame and so has no order to
        // match. After the text frames because they are text; before the pictures because an
        // APIC payload is usually the largest thing in the tag by two orders of magnitude, and
        // leaving it last keeps every small frame within the first few kilobytes for a reader
        // that stops early. When no lyrics are supplied nothing is emitted here at all, so a tag
        // written without them still compares byte for byte against one ffmpeg wrote.
        if (unsynchronisedLyrics is not null)
            foreach (UnsynchronisedLyrics lyrics in unsynchronisedLyrics)
                PutUslt(frames, lyrics, version);

        if (synchronisedLyrics is not null)
            foreach (SynchronisedLyrics lyrics in synchronisedLyrics)
                PutSylt(frames, lyrics, version);

        // AFTER the text frames, which is where ffmpeg's muxer puts them: ff_id3v2_write_metadata
        // runs at the start of muxing and ff_id3v2_write_apic is called for each attached-picture
        // packet afterwards. Order is not significant to a reader, but matching it keeps a
        // byte-comparison against ffmpeg's own output possible.
        if (pictures is not null)
            foreach (PreparedPicture picture in pictures)
                PutApic(frames, picture, version, encoding);

        // Frames carried over from the tag being replaced, complete with their headers. They are
        // appended rather than rebuilt so that everything they say about themselves survives -
        // see TagWriter.CarriedFrames for why that matters more than tidiness.
        if (verbatimFrames is not null)
            foreach (byte[] frame in verbatimFrames)
                frames.Write(frame);

        byte[] body = frames.ToArray();

        // ff_id3v2_finish: the padding is clipped into [10, 2^28-1 - len]. Written as the C writes
        // it, because the upper half of that range is what stops a caller asking for padding that
        // would make the size field unrepresentable.
        int padding = paddingBytes < 0 ? MinimumPadding : paddingBytes;
        padding = Math.Clamp(padding, MinimumPadding, Math.Max(MinimumPadding,
                                                               MaximumTagLength - body.Length));

        int length = body.Length + padding;

        var tag = new MemoryStream(HeaderSize + length);
        tag.Write("ID3"u8);
        tag.WriteByte((byte)version);
        tag.WriteByte(0);              // revision
        tag.WriteByte(0);              // flags: no unsynchronisation, no extended header, no footer
        tag.Write(SyncSafe(length));
        tag.Write(body);
        tag.Write(new byte[padding]);

        return tag.ToArray();
    }

    /// <summary>
    /// id3v2_put_ttag: one frame - the encoding byte, then one or two strings.
    /// </summary>
    /// <remarks>
    /// THE DOWNGRADE IS THE SUBTLE PART and it is per frame, not per tag: UTF-16+BOM becomes
    /// ISO-8859-1 when every string in THIS frame is ASCII. So a v2.3 tag can hold an ISO-8859-1
    /// title beside a UTF-16 artist, which is exactly what Stage 1's matrix measured in files
    /// ffmpeg wrote - and a writer that decided the encoding once for the whole tag would produce
    /// a file ffprobe still reads but that does not match byte for byte what ffmpeg would write.
    ///
    /// The v2.3 frame size is PLAIN big-endian and the v2.4 size is sync-safe, from the C's
    /// comment "ID3v2.3 frame size is not sync-safe". Getting that backwards produces a tag whose
    /// first frame reads correctly and whose second lands in the middle of the first.
    /// </remarks>
    private static void PutTtag(Stream target, string first, string? second, string frameId,
                                int version, byte encoding)
    {
        if (encoding == EncodingUtf16Bom && IsAscii(first) && (second is null || IsAscii(second)))
            encoding = EncodingIso8859;

        var payload = new MemoryStream();
        payload.WriteByte(encoding);
        EncodeString(payload, first, encoding);
        if (second is not null)
            EncodeString(payload, second, encoding);

        PutFrame(target, frameId, payload.ToArray(), version);
    }

    /// <summary>
    /// ff_id3v2_write_apic: one attached picture frame.
    /// </summary>
    /// <remarks>
    /// THE MIME TYPE IS NOT WRITTEN IN THE FRAME'S ENCODING, and that is the one place this frame
    /// differs from every text frame in a way that is easy to get wrong. The C calls
    /// avio_put_str(dyn_buf, mimetype) - raw bytes and one NUL - while the DESCRIPTION goes through
    /// id3v2_encode_string, which prefixes a BOM and terminates with two NULs when the encoding is
    /// UTF-16. Putting the MIME type through the same helper produces `\xff\xfei\0m\0a\0g\0e\0...`
    /// where a reader expects `image/jpeg\0`, and a reader that then treats the whole remainder as
    /// the MIME type finds no picture at all.
    ///
    /// The encoding downgrade is decided by the DESCRIPTION ALONE, because it is the only string
    /// here the encoding applies to.
    ///
    /// THE PICTURE TYPE IS A SINGLE BYTE AND ITS VALUE IS THE INDEX in ff_id3v2_picture_types.
    /// FFmpeg reaches it by matching the stream's `comment` tag against those display strings,
    /// which is how a demuxer round-trips a type it read; we are given the type directly.
    /// </remarks>
    private static void PutApic(Stream target, PreparedPicture picture, int version,
                                byte encoding)
    {
        string desc = picture.Description ?? "";

        // string_is_ascii(desc) only: the MIME type is ASCII by construction and the image is not
        // a string at all.
        if (encoding == EncodingUtf16Bom && IsAscii(desc))
            encoding = EncodingIso8859;

        var payload = new MemoryStream();
        payload.WriteByte(encoding);

        // avio_put_str: the bytes and one NUL, never the frame's encoding.
        payload.Write(Encoding.Latin1.GetBytes(picture.MimeType));
        payload.WriteByte(0);

        payload.WriteByte((byte)picture.Type);
        EncodeString(payload, desc, encoding);
        payload.Write(picture.Data);

        PutFrame(target, "APIC", payload.ToArray(), version);
    }

    /// <summary>
    /// USLT: one block of lyrics, with its language and descriptor. No ffmpeg function to name.
    /// </summary>
    /// <remarks>
    /// FFMPEG READS THIS FRAME AND HAS NEVER WRITTEN IT, and neither had this project, which is
    /// the defect this method exists to fix rather than a feature it adds. The writer rebuilds an
    /// ID3v2 tag from scratch and emits the frames its canonical-name table knows; `lyrics` is
    /// not among them, so lyrics left through the table's default branch as a TXXX frame whose
    /// description is "lyrics-eng".
    ///
    /// MEASURED, NOT SUSPECTED: of 60 files taken from the user's library because they carry a
    /// USLT frame, copied out and retagged through this writer, SIXTY came back with no USLT
    /// frame at all. The lyrics were still in the file, as TXXX, which no player looks in.
    ///
    /// And the reason that went unnoticed for so long is worth keeping next to the fix: this
    /// project's own reader maps a TXXX description beginning "lyrics-" back to the same field,
    /// so reading the retagged file reported the lyrics present and intact. The round trip was
    /// clean and the file was broken for everything else. The gate asserts the frame id in the
    /// bytes for exactly that reason.
    ///
    /// THE FINAL TEXT IS NOT TERMINATED. The specification's layout ends the frame with
    /// "&lt;full text string according to encoding&gt;" and shows no terminator after it, unlike
    /// the descriptor above it - the lyrics run to the end of the frame. A trailing NUL would be
    /// read back correctly by this project and would be included in the string by any reader that
    /// takes the specification at its word and reads to the frame's end.
    /// </remarks>
    /// <summary>
    /// One value written back into the frame it was read from - see <see cref="Id3FrameOrigin"/>.
    /// </summary>
    /// <remarks>
    /// Three shapes reach here and no others, because the harvester only records an origin for a
    /// frame whose payload is text it can rewrite: a plain text frame, a TXXX with its
    /// description, and a COMM with its language and description. Anything else in the old tag is
    /// carried as bytes instead, which is why there is no default branch that could quietly write
    /// a frame in the wrong shape.
    /// </remarks>
    private static void PutOriginFrame(Stream target, Id3FrameOrigin origin, string value,
                                       int version, byte encoding)
    {
        switch (origin.FrameId)
        {
            case "COMM":
                PutComm(target, origin.Language, origin.Descriptor ?? "", value, version, encoding);
                break;

            case "TXXX":
                PutTtag(target, origin.Descriptor ?? "", value, "TXXX", version, encoding);
                break;

            default:
                PutTtag(target, value, null, origin.FrameId, version, encoding);
                break;
        }
    }

    /// <summary>
    /// One frame, built on its own, for a value this writer's own frame loop will not emit.
    /// </summary>
    /// <remarks>
    /// WHY ANYTHING OUTSIDE THIS CLASS NEEDS THIS. A tag may hold two frames that read as the
    /// same canonical name - TYER and TDRC together is the common case, in 5,012 files of the
    /// user's library - and the loop in <see cref="BuildTag"/> writes one frame per name, so the
    /// second frame has nothing speaking for it. The reconciliation in the tag writer keeps it by
    /// writing the current value back into that frame, and this is how it asks for the frame.
    /// The encoding is chosen exactly as <see cref="BuildTag"/> chooses it, so a frame built here
    /// cannot differ from the frames beside it.
    /// </remarks>
    public static byte[] BuildOneFrame(Id3FrameOrigin origin, string value, int version)
    {
        ArgumentNullException.ThrowIfNull(origin);
        ArgumentNullException.ThrowIfNull(value);

        byte encoding = version == 3 ? EncodingUtf16Bom : EncodingUtf8;
        var frame = new MemoryStream();
        PutOriginFrame(frame, origin, value, version, encoding);
        return frame.ToArray();
    }

    /// <summary>
    /// COMM: a comment, with its language and short description. No ffmpeg function to name.
    /// </summary>
    /// <remarks>
    /// THE SAME DEFECT AS USLT, IN THE FRAME BESIDE IT. `id3v2_check_write_tag` writes a frame
    /// only when the key is four characters beginning with 'T', so ffmpeg's writer cannot emit a
    /// COMM at all: a comment goes out as TXXX:comment and a described comment as TXXX with that
    /// description. This project inherited it, and its own reader maps both straight back, so a
    /// round trip read the comment perfectly while every player that looks in COMM found nothing.
    /// 1,801 of the 6,423 files in the user's library carry a COMM frame.
    ///
    /// The layout is USLT's exactly - encoding byte, three language bytes, a terminated short
    /// description, then the text - and the two frames differ only in their id and in what the
    /// text is for. The text IS terminated here, unlike USLT's: the specification's COMM layout
    /// ends with "&lt;the actual text string according to encoding&gt;" in the same position USLT
    /// has its unterminated lyrics, and a reader of either reads to the frame's end, so the
    /// terminator is a choice rather than a requirement. It is written because every COMM frame
    /// in the user's library has one, which makes it the shape real readers are known to accept.
    ///
    /// A null language means the frame being replaced declared none, which the specification does
    /// not allow; "XXX" is the specification's own "unknown" and is what a reader expects to see.
    /// </remarks>
    private static void PutComm(Stream target, string? language, string descriptor, string text,
                                int version, byte encoding)
    {
        if (encoding == EncodingUtf16Bom && IsAscii(descriptor) && IsAscii(text))
            encoding = EncodingIso8859;

        var payload = new MemoryStream();
        payload.WriteByte(encoding);
        PutLanguage(payload, language is { Length: 3 } ? language : "XXX");
        EncodeString(payload, descriptor, encoding);
        EncodeString(payload, text, encoding);

        PutFrame(target, "COMM", payload.ToArray(), version);
    }

    private static void PutUslt(Stream target, UnsynchronisedLyrics lyrics, int version)
    {
        byte encoding = ChooseEncoding(lyrics.TextEncoding, version,
                                       [lyrics.Descriptor, lyrics.Text]);

        var payload = new MemoryStream();
        payload.WriteByte(encoding);
        PutLanguage(payload, lyrics.Language);
        EncodeString(payload, lyrics.Descriptor, encoding);
        EncodeStringUnterminated(payload, lyrics.Text, encoding);

        PutFrame(target, "USLT", payload.ToArray(), version);
    }

    /// <summary>
    /// SYLT: synchronised lyrics or text. No ffmpeg function to name, in either direction.
    /// </summary>
    /// <remarks>
    /// Written from section 4.10 of the ID3v2.3 informal standard and section 4.9 of the ID3v2.4
    /// frames document. The header is the encoding byte, three language bytes, the timestamp
    /// format, the content type and a terminated descriptor; then each sync is a TERMINATED
    /// string followed by a 32-bit big-endian stamp.
    ///
    /// EVERY SYNC'S TEXT IS TERMINATED, unlike USLT's single text block above: here the
    /// terminator is load-bearing and the specification names it the "sync identifier", because
    /// it is what tells a reader where the text stops and the four stamp bytes begin. Under a
    /// UTF-16 encoding it is two NULs, so a writer that emitted one would put every stamp in the
    /// frame one byte out and turn the rest of the frame into noise.
    ///
    /// THE FORMAT AND CONTENT-TYPE BYTES ARE WRITTEN AS THE MODEL HOLDS THEM, including values
    /// the specification does not define and content types $07 and $08 that only ID3v2.4 lists.
    /// A frame read from a v2.4 tag and written into a v2.3 one keeps what it said; the
    /// alternative is a writer that silently restates a file's content, and a reader that trusts
    /// the byte - which is what this project's reader does, following ffmpeg - has to be matched
    /// by a writer that preserves it.
    /// </remarks>
    private static void PutSylt(Stream target, SynchronisedLyrics lyrics, int version)
    {
        var strings = new List<string>(lyrics.Entries.Count + 1) { lyrics.Descriptor };
        foreach (SynchronisedTextEntry entry in lyrics.Entries)
            strings.Add(entry.Text);

        byte encoding = ChooseEncoding(lyrics.TextEncoding, version, strings);

        var payload = new MemoryStream();
        payload.WriteByte(encoding);
        PutLanguage(payload, lyrics.Language);
        payload.WriteByte((byte)lyrics.TimestampFormat);
        payload.WriteByte((byte)lyrics.ContentType);
        EncodeString(payload, lyrics.Descriptor, encoding);

        Span<byte> stamp = stackalloc byte[4];
        foreach (SynchronisedTextEntry entry in lyrics.Entries)
        {
            EncodeString(payload, entry.Text, encoding);
            BinaryPrimitives.WriteUInt32BigEndian(stamp, entry.Timestamp);
            payload.Write(stamp);
        }

        PutFrame(target, "SYLT", payload.ToArray(), version);
    }

    /// <summary>The three language bytes every text-with-language frame starts with.</summary>
    /// <remarks>
    /// EXACTLY THREE CHARACTERS OR IT THROWS, and the refusal is deliberate rather than strict
    /// for its own sake. Every reader in this project produces a language of exactly three
    /// characters because it decodes exactly three bytes, so a value of any other length can
    /// only have been built by a caller - and the frame has no way to express it. The throw
    /// happens while the file being retagged is still untouched, which is the same reason
    /// BuildPopmFrame refuses a malformed rating up front.
    ///
    /// Latin1 rather than ASCII, so that a language a file stated as three bytes outside the
    /// ASCII range survives being written back as the same three bytes rather than as "???".
    /// </remarks>
    private static void PutLanguage(Stream target, string language)
    {
        if (language.Length != 3)
        {
            throw new ArgumentOutOfRangeException(
                nameof(language), language,
                "An ID3v2 language field is exactly three characters. The frame has nowhere to " +
                "put any other length, and silently padding or truncating one would write a " +
                "language the caller did not ask for.");
        }

        target.Write(Encoding.Latin1.GetBytes(language));
    }

    /// <summary>One frame: the id, the size in this version's format, two flag bytes, the body.</summary>
    /// <remarks>
    /// The v2.3 frame size is PLAIN big-endian and the v2.4 size is sync-safe. Extracted from the
    /// three places that had the same four lines, including the two added for the lyrics frames -
    /// getting it backwards produces a tag whose first frame reads correctly and whose second
    /// lands in the middle of the first.
    /// </remarks>
    private static void PutFrame(Stream target, string frameId, byte[] body, int version)
    {
        target.Write(Encoding.ASCII.GetBytes(frameId));
        target.Write(version == 3 ? BigEndian(body.Length) : SyncSafe(body.Length));
        target.WriteByte(0);
        target.WriteByte(0);
        target.Write(body);
    }

    /// <summary>
    /// Which encoding to write a frame's strings in: the one the file declared, or this version's.
    /// </summary>
    /// <remarks>
    /// A DECLARED ENCODING WINS AND IS NOT SECOND-GUESSED. It is set by the reader to whatever
    /// the file said, so honouring it is what lets a frame using an encoding its tag version does
    /// not define - a real occurrence, see DecodeStr's notes - round-trip unchanged instead of
    /// being quietly converted.
    ///
    /// With nothing declared, this is ffmpeg's own rule from put_ttag, and it is PER FRAME rather
    /// than per tag: v2.3 gets UTF-16 with a BOM, downgraded to ISO-8859-1 when every string in
    /// this frame is ASCII, and v2.4 gets UTF-8. Deciding once for the whole tag would produce a
    /// file readers accept but that does not match what ffmpeg would have written.
    /// </remarks>
    private static byte ChooseEncoding(Id3TextEncoding? declared, int version,
                                       IEnumerable<string> strings)
    {
        if (declared is Id3TextEncoding fromFile)
            return (byte)fromFile;

        if (version != 3)
            return EncodingUtf8;

        foreach (string value in strings)
            if (!IsAscii(value))
                return EncodingUtf16Bom;

        return EncodingIso8859;
    }

    /// <summary>
    /// A string with no terminator, for the one field that is defined to run to the frame's end.
    /// </summary>
    /// <remarks>
    /// The BOM is still written for UTF-16, because it is part of the string's encoding rather
    /// than part of its framing - a reader has no other way to know the byte order.
    /// </remarks>
    private static void EncodeStringUnterminated(Stream target, string value, byte encoding)
    {
        switch (encoding)
        {
            case EncodingUtf16Bom:
                target.WriteByte(0xFF);
                target.WriteByte(0xFE);
                target.Write(Encoding.Unicode.GetBytes(value));
                break;

            case EncodingUtf16Be:
                target.Write(Encoding.BigEndianUnicode.GetBytes(value));
                break;

            case EncodingUtf8:
                target.Write(Encoding.UTF8.GetBytes(value));
                break;

            default:
                target.Write(Encoding.Latin1.GetBytes(value));
                break;
        }
    }

    /// <summary>id3v2_encode_string: a BOM and UTF-16LE, or a NUL-terminated byte string.</summary>
    private static void EncodeString(Stream target, string value, byte encoding)
    {
        // UTF-16 BIG-ENDIAN WITHOUT A BOM, which ffmpeg's writer never emits and which this
        // writer emits only when a frame being written back declared it. Two NULs terminate, as
        // for the BOM form - one would leave every following field in the frame one byte out.
        if (encoding == EncodingUtf16Be)
        {
            target.Write(Encoding.BigEndianUnicode.GetBytes(value));
            target.WriteByte(0);
            target.WriteByte(0);
            return;
        }

        if (encoding == EncodingUtf16Bom)
        {
            target.WriteByte(0xFF);
            target.WriteByte(0xFE);
            target.Write(Encoding.Unicode.GetBytes(value));
            target.WriteByte(0);
            target.WriteByte(0);
            return;
        }

        // avio_put_str for ISO-8859-1 and UTF-8 alike: the bytes, then one NUL. ISO-8859-1 is only
        // ever chosen when the string is ASCII, so the two agree on every byte here.
        target.Write(encoding == EncodingUtf8
            ? Encoding.UTF8.GetBytes(value)
            : Encoding.Latin1.GetBytes(value));
        target.WriteByte(0);
    }

    /// <summary>string_is_ascii: every byte below 128.</summary>
    private static bool IsAscii(string value)
    {
        foreach (char c in value)
            if (c >= 128)
                return false;

        return true;
    }

    /// <summary>
    /// The canonical-to-native mapping, which is ff_metadata_conv run backwards.
    /// </summary>
    /// <remarks>
    /// ffmpeg converts the canonical names to native frame ids and then `id3v2_check_write_tag`
    /// only writes a key that is four characters beginning with 'T' AND appears in one of its
    /// tables - everything else becomes a TXXX frame. Stage 1 measured both halves of that: a
    /// v2.4 file gets real TSOP/TSOA/TSOT frames while a v2.3 file gets TXXX for the same values,
    /// because the sort frames are in `ff_id3v2_4_tags` only.
    ///
    /// This table is the subset the writer needs for the fields MediaMetadata carries, plus the
    /// date handling. It is deliberately NOT the whole of ffmpeg's tables: a field this project
    /// cannot represent cannot be written, and listing an id we never emit would suggest otherwise.
    /// </remarks>
    public static Dictionary<string, string> NativeFrameIds(
        IReadOnlyDictionary<string, string> tags, int version)
    {
        var native = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach ((string frameId, string value, Id3FrameOrigin? _) in ToNativeFrameIds(tags, version, null))
            native.TryAdd(frameId, value);

        // The ID3v1 writer looks up "comment" by its canonical name - the one lookup in
        // id3v1_create_tag that is not a frame id - so it has to survive the conversion. It is a
        // TXXX frame as far as the ID3v2 writer is concerned, which is why it is not already here
        // under a native id.
        if (tags.TryGetValue("comment", out string? comment) && comment.Length > 0)
            native.TryAdd("comment", comment);

        return native;
    }

    /// <summary>
    /// The (id, descriptor) keys <see cref="BuildTag"/> will emit for these tags, which is what
    /// tells a caller rebuilding a tag which of the OLD frames it is about to replace.
    /// </summary>
    /// <remarks>
    /// A plain frame keys on its id; a TXXX and a COMM key on their description as well, because
    /// a tag may hold several of each and replacing one is not replacing the others. Spelled the
    /// same way <see cref="TagWriter"/> spells a harvested frame's key, so the two sets can be
    /// compared directly.
    /// </remarks>
    public static HashSet<string> EmittedFrameKeys(IReadOnlyDictionary<string, string> tags,
                                                   int version,
                                                   IReadOnlyDictionary<string, Id3FrameOrigin>? origins)
    {
        ArgumentNullException.ThrowIfNull(tags);

        var keys = new HashSet<string>(StringComparer.Ordinal);

        foreach ((string frameId, string value, Id3FrameOrigin? origin) in
                 ToNativeFrameIds(tags, version, origins))
        {
            if (value.Length == 0)
                continue;

            if (origin is not null)
                keys.Add(origin.Descriptor is null
                             ? origin.FrameId
                             : $"{origin.FrameId}:{origin.Descriptor}");
            else if (frameId.StartsWith("TXXX:", StringComparison.Ordinal))
                keys.Add($"TXXX:{frameId["TXXX:".Length..]}");
            else
                keys.Add(frameId);
        }

        return keys;
    }

    private static List<(string FrameId, string Value, Id3FrameOrigin? Origin)> ToNativeFrameIds(
        IReadOnlyDictionary<string, string> tags, int version,
        IReadOnlyDictionary<string, Id3FrameOrigin>? origins)
    {
        var native = new List<(string, string, Id3FrameOrigin?)>();

        foreach ((string key, string value) in tags)
        {
            if (value.Length == 0)
                continue;

            switch (key.ToLowerInvariant())
            {
                case "title": native.Add(("TIT2", value, null)); break;
                case "artist": native.Add(("TPE1", value, null)); break;
                case "album": native.Add(("TALB", value, null)); break;
                case "album_artist": native.Add(("TPE2", value, null)); break;
                case "composer": native.Add(("TCOM", value, null)); break;
                case "genre": native.Add(("TCON", value, null)); break;
                case "copyright": native.Add(("TCOP", value, null)); break;
                case "encoder": native.Add(("TSSE", value, null)); break;
                case "track": native.Add(("TRCK", value, null)); break;
                case "disc": native.Add(("TPOS", value, null)); break;
                case "publisher": native.Add(("TPUB", value, null)); break;
                case "language": native.Add(("TLAN", value, null)); break;
                case "performer": native.Add(("TPE3", value, null)); break;
                case "encoded_by": native.Add(("TENC", value, null)); break;

                case "date":
                    AddDate(native, value, version);
                    break;

                // Not one of the ids ffmpeg's tables hold, so ffmpeg writes it as a TXXX frame
                // whose description is the key. That is how "sort_artist" and a MusicBrainz id
                // survive a v2.3 write, and it is what Stage 1 found when it discovered that
                // `-metadata lyrics=` never produces a USLT frame either.
                //
                // THE FRAME THE VALUE CAME FROM WINS HERE AND ONLY HERE, which is the whole of
                // the provenance rule. Every case above is a key ffmpeg's own table maps to a
                // version-correct frame, so the table is already the right answer and an origin
                // could only make it wrong - a v2.4 file's TDRC retagged as v2.3 must become
                // TYER and TDAT, not a TDRC in a tag that has no such frame. This branch is the
                // one ffmpeg answers with "put it in a TXXX", and a TXXX is where a COMM, a TBPM
                // and a PRIV went to die. See Id3FrameOrigin.
                default:
                    if (origins is not null
                        && origins.TryGetValue(key, out Id3FrameOrigin? origin)
                        && FrameIdSuitsVersion(origin.FrameId, version))
                        native.Add((origin.FrameId, value, origin));
                    else
                        native.Add(($"TXXX:{key}", value, null));
                    break;
            }
        }

        return native;
    }

    /// <summary>
    /// id3v2_3_metadata_split_date: v2.3 has no single date frame, so a date is split.
    /// </summary>
    /// <remarks>
    /// v2.4 has TDRC and takes the date whole. v2.3 has TYER for the year and TDAT for the day and
    /// month, and the C's parse is exact about the shape it accepts: digits, then either the end of
    /// the string or a '-'; and the month and day are taken only when the rest matches
    /// "-MM-DD" with the month's first digit 0 or 1 and the day's first digit 0 to 3, ending at the
    /// string's end or a space. TDAT is then written DDMM - DAY FIRST - which is the trap, because
    /// the source string is YYYY-MM-DD and copying the digits in order produces a date four months
    /// wrong for most of the year.
    ///
    /// A date that does not match leaves the key alone, so it falls through to a TXXX frame rather
    /// than being dropped.
    /// </remarks>
    private static void AddDate(List<(string, string, Id3FrameOrigin?)> native, string value, int version)
    {
        if (version == 4)
        {
            native.Add(("TDRC", value, null));
            return;
        }

        int i = 0;
        while (i < value.Length && value[i] is >= '0' and <= '9')
            i++;

        if (i == 0 || (i < value.Length && value[i] != '-'))
        {
            // Not a date shape the C recognises. It leaves the entry untouched, which means a TXXX
            // frame described "date" rather than a lost value.
            native.Add(("TXXX:date", value, null));
            return;
        }

        // av_strlcpy(year, value, sizeof(year)) with year[5], so at most four characters.
        native.Add(("TYER", value[..Math.Min(i, 4)], null));

        if (i >= value.Length || value[i] != '-')
            return;

        if (i + 5 < value.Length &&
            value[i + 1] is >= '0' and <= '1' &&
            value[i + 2] is >= '0' and <= '9' &&
            value[i + 3] == '-' &&
            value[i + 4] is >= '0' and <= '3' &&
            value[i + 5] is >= '0' and <= '9' &&
            (i + 6 >= value.Length || value[i + 6] == ' '))
        {
            // snprintf(day_month, "%.2s%.2s", value + i + 4, value + i + 1): the DAY then the
            // MONTH.
            native.Add(("TDAT", $"{value[(i + 4)..(i + 6)]}{value[(i + 1)..(i + 3)]}", null));
        }
    }

    /// <summary>id3v2_put_size: four bytes of seven bits each.</summary>
    private static byte[] SyncSafe(int size) => SyncSafeSize(size);

    private static byte[] BigEndian(int size) => BigEndianSize(size);

    /// <summary>
    /// write_ctoc and write_chapter: the table of contents and a CHAP frame for each chapter, for a
    /// version 2.3 tag, where a frame states its size plainly.
    /// </summary>
    internal static byte[] ChapterFrames(IReadOnlyList<Demuxers.Chapter> chapters)
    {
        var frames = new MemoryStream();

        if (chapters.Count is > 0 and <= 255)
        {
            var contents = new MemoryStream();
            contents.Write([.. "toc"u8, 0, 3, (byte)chapters.Count]);
            for (int i = 0; i < chapters.Count; i++)
                contents.Write([.. Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture, $"ch{i}")), 0]);
            Frame(frames, "CTOC"u8, contents.ToArray());
        }

        for (int i = 0; i < chapters.Count; i++)
        {
            var chapter = new MemoryStream();
            chapter.Write([.. Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture, $"ch{i}")), 0]);
            chapter.Write(BigEndianSize((int)chapters[i].StartTime.TotalMilliseconds));
            chapter.Write(BigEndianSize((int)chapters[i].EndTime.TotalMilliseconds));
            chapter.Write([255, 255, 255, 255, 255, 255, 255, 255]);
            if (chapters[i].Title.Length > 0)
                Frame(chapter, "TIT2"u8, [1, 0xFF, 0xFE, .. Encoding.Unicode.GetBytes(chapters[i].Title), 0, 0]);
            Frame(frames, "CHAP"u8, chapter.ToArray());
        }

        return frames.ToArray();
    }

    /// <summary>One frame of a version 2.3 tag.</summary>
    internal static void Frame(Stream output, ReadOnlySpan<byte> id, byte[] body)
    {
        output.Write(id);
        output.Write(BigEndianSize(body.Length));
        output.Write([0, 0]);
        output.Write(body);
    }

    /// <summary>
    /// id3v2_put_size: four bytes of seven bits each, which is a v2.4 frame size and every
    /// version's tag size.
    /// </summary>
    /// <remarks>
    /// Exposed because a picture frame carried forward verbatim from an existing tag keeps all of
    /// its body and needs only its SIZE FIELD re-encoded for the version being written. A frame
    /// moved from a v2.4 tag into a v2.3 one with its sync-safe size intact reads as a frame
    /// roughly an eighth too short, so the next frame is looked for inside this one's image data.
    /// </remarks>
    public static byte[] SyncSafeSize(int size) =>
    [
        (byte)((size >> 21) & 0x7F), (byte)((size >> 14) & 0x7F),
        (byte)((size >> 7) & 0x7F), (byte)(size & 0x7F),
    ];

    /// <summary>A plain big-endian 32-bit size, which is what a v2.3 FRAME uses.</summary>
    public static byte[] BigEndianSize(int size) =>
    [
        (byte)(size >> 24), (byte)(size >> 16), (byte)(size >> 8), (byte)size,
    ];
}
