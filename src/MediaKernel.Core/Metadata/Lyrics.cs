// The lyrics frames, synchronised and not, and the model both of them read into and write from.
//
// THERE IS NO FFMPEG SOURCE FOR HALF OF THIS, WHICH CHANGES HOW IT HAD TO BE BUILT AND GATED.
//
// `grep -rn 'SYLT' ffmpeg-master/libavformat ffmpeg-master/libavcodec` returns NOTHING. FFmpeg
// reads and writes USLT - id3v2.c has read_uslt and a conversion entry - and has never had any
// code for SYLT at all, in either direction. So the usual rule of this project, translate the C
// and gate the translation against it, has no C to translate here and no oracle to compare with:
// ffprobe cannot be asked what a SYLT frame says, because it does not look.
//
// What took its place, because "no oracle" is not the same as "no check":
//
//   * THE SPECIFICATION IS THE REFERENCE, quoted field by field in the gate's own fixtures. The
//     byte layouts below are from the published informal standards - section 4.10 of id3v2.3.0
//     and section 4.9 of id3v2.4.0-frames - and the gate builds its fixture bytes BY HAND from
//     those layouts rather than by calling this writer, so the reader is checked against the
//     document and not against the code that shares its author's misreadings.
//
//   * FFMPEG IS STILL THE REFEREE FOR THE CONTAINER, which is where the real damage would be.
//     A frame with a wrong size field, or an unsynchronisation we got wrong, does not produce
//     slightly wrong lyrics - it makes every LATER frame in the tag unreadable and can make the
//     audio unfindable. ffprobe reads the tag and the stream either way, so after every write
//     the gate asks ffmpeg for the other frames, the duration and the sample count, and a tag
//     ffmpeg can no longer walk is a failure however well we read it back ourselves.
//
//   * NEITHER CORPUS CONTAINS ONE. A read-only census of all 15,382 ID3v2-tagged files in the
//     user's two libraries found 15,382 tags, 3,073 USLT frames and ZERO SYLT frames. That is a
//     fact about the collection and nothing more - it sets no bound on how common the frame is,
//     and it is recorded here only to say why every SYLT fixture is constructed rather than
//     taken from a real file, which is the weaker position of the two and is stated as such.
//
// WHY THE UNSYNCHRONISED FRAME IS HERE TOO, WHEN READING IT ALREADY WORKED
//
// Reading it worked. Writing it never has, and the measurement is the reason this file covers
// both: of 60 real files from the user's library carrying a USLT frame, retagged through this
// project's own writer, SIXTY LOST IT. The writer rebuilds an ID3v2 tag from scratch and emits
// only the frames its canonical-name table knows; `lyrics` is not in that table, so the lyrics
// came back as a TXXX frame whose description is "lyrics-eng".
//
// The trap in that number is worth keeping, because our own reader reported the lyrics intact
// afterwards: it maps a TXXX description beginning "lyrics-" back to the same field, so a
// round-trip through this library looked lossless while every other player on earth - which
// looks for USLT and does not look at TXXX - saw the lyrics vanish. A check built from the same
// assumption as the code it checks confirms the assumption. The gate therefore asserts the FRAME
// ID in the written bytes, not the value a re-read reports.
//
// So lyrics are a modelled frame from here on, in both forms, rather than a string that happens
// to survive in a dictionary.

using System;
using System.Collections.Generic;

namespace MediaKernel.Core.Metadata;

/// <summary>
/// Which of the four text encodings an ID3v2 frame declares in its first byte.
/// </summary>
/// <remarks>
/// The byte values ARE the enum values, so a frame's declared encoding round-trips exactly
/// whether or not it is one the version in use defines. ID3v2.3 defines only
/// <see cref="Iso8859_1"/> and <see cref="Utf16WithBom"/>; ID3v2.4 adds the other two.
///
/// A READER HERE HONOURS THE BYTE WHATEVER THE VERSION SAYS, which is ffmpeg's behaviour and is
/// not a shortcut: a real file in the user's library declares UTF-8 in a v2.3 tag in one frame
/// and ISO-8859-1 two frames later, and a reader that validated the encoding against the tag
/// version would read nothing from it. The writer is the half that stays conservative - see
/// <see cref="SynchronisedLyrics.TextEncoding"/>.
/// </remarks>
public enum Id3TextEncoding : byte
{
    /// <summary>ISO-8859-1. One NUL terminates a string.</summary>
    Iso8859_1 = 0,

    /// <summary>UTF-16 with a byte-order mark on every string. Two NULs terminate.</summary>
    Utf16WithBom = 1,

    /// <summary>UTF-16 big-endian with no byte-order mark. Two NULs terminate. ID3v2.4 only.</summary>
    Utf16BigEndian = 2,

    /// <summary>UTF-8. One NUL terminates. ID3v2.4 only.</summary>
    Utf8 = 3,
}

/// <summary>
/// What a SYLT frame's timestamps are counted in.
/// </summary>
/// <remarks>
/// The specification defines exactly these two and no default, in both ID3v2.3 and ID3v2.4. The
/// byte value is the enum value so that a frame declaring something else - which is a file
/// stating a format no version defines - round-trips byte for byte instead of being silently
/// rewritten as milliseconds. Code that switches on this needs a case for a value outside the
/// two, and <see cref="SynchronisedLyrics.MillisecondsOf"/> is where that case lives.
/// </remarks>
public enum SynchronisedTimestampFormat : byte
{
    /// <summary>Absolute time from the start of the file, counted in MPEG audio frames.</summary>
    MpegFrames = 1,

    /// <summary>Absolute time from the start of the file, counted in milliseconds.</summary>
    Milliseconds = 2,
}

/// <summary>
/// What a SYLT frame says its text is, from the specification's own list.
/// </summary>
/// <remarks>
/// Values 0 to 6 are in both ID3v2.3 and ID3v2.4. <see cref="WebpageUrls"/> and
/// <see cref="ImageUrls"/> were added in ID3v2.4 and are the only difference between the two
/// versions' definitions of this frame.
///
/// The byte value is the enum value, for the same round-trip reason as
/// <see cref="SynchronisedTimestampFormat"/>.
/// </remarks>
public enum SynchronisedTextType : byte
{
    /// <summary>Other.</summary>
    Other = 0,

    /// <summary>Lyrics.</summary>
    Lyrics = 1,

    /// <summary>A text transcription.</summary>
    TextTranscription = 2,

    /// <summary>A movement or part name, the specification's example being "Adagio".</summary>
    MovementOrPartName = 3,

    /// <summary>Events, the specification's example being "Don Quijote enters the stage".</summary>
    Events = 4,

    /// <summary>Chords, the specification's example being "Bb F Fsus".</summary>
    Chord = 5,

    /// <summary>Trivia or pop-up information.</summary>
    Trivia = 6,

    /// <summary>URLs to webpages. ID3v2.4 only.</summary>
    WebpageUrls = 7,

    /// <summary>URLs to images. ID3v2.4 only.</summary>
    ImageUrls = 8,
}

/// <summary>
/// One synchronisation point in a SYLT frame: a timestamp and the text it validates.
/// </summary>
/// <param name="Timestamp">
/// The stamp exactly as the file states it, in the units its frame declares - NOT normalised to
/// milliseconds. See <see cref="SynchronisedLyrics.MillisecondsOf"/> for why that conversion
/// cannot happen in a tag reader.
/// </param>
/// <param name="Text">
/// The text this stamp introduces, typically a syllable. The specification puts separating
/// whitespace and newlines at the START of the following entry rather than the end of the
/// previous one, so this string often begins with a space or a line feed, and that leading
/// character is content rather than something to trim.
/// </param>
public readonly record struct SynchronisedTextEntry(uint Timestamp, string Text);

/// <summary>
/// One SYLT frame: lyrics or text synchronised to the audio, with its timestamps.
/// </summary>
/// <remarks>
/// <para>
/// The frame's byte layout, from section 4.10 of the ID3v2.3 informal standard and section 4.9
/// of the ID3v2.4 frames document, which agree on all of it:
/// </para>
/// <code>
/// Text encoding        $xx
/// Language             $xx xx xx
/// Time stamp format    $xx
/// Content type         $xx
/// Content descriptor   &lt;text string according to encoding&gt; $00 (00)
/// </code>
/// <para>
/// then, repeated to the end of the frame, one terminated string followed by a 32-bit big-endian
/// stamp:
/// </para>
/// <code>
/// Terminated text to be synced (typically a syllable)
/// Sync identifier (terminator to above string)   $00 (00)
/// Time stamp                                     $xx xx xx xx
/// </code>
/// <para>
/// A tag may hold more than one of these frames, but only one per language and content
/// descriptor - the same uniqueness rule USLT and COMM have.
/// </para>
/// </remarks>
public sealed class SynchronisedLyrics
{
    /// <summary>
    /// The three-character language code, preferably ISO 639-2.
    /// </summary>
    /// <remarks>
    /// "XXX" is what writers use when the language is unknown, and real files in the user's
    /// library use it - 1 of the 6 USLT frames sampled from the corpus says XXX rather than eng.
    /// It is carried through as stated rather than normalised, because a reader cannot tell an
    /// unknown language from a writer that never asked.
    /// </remarks>
    public string Language { get; init; } = "XXX";

    /// <summary>
    /// The content descriptor, which distinguishes two frames sharing a language. Empty when the
    /// file entered none, which the specification spells as a bare terminator.
    /// </summary>
    public string Descriptor { get; init; } = "";

    /// <summary>What the file says this text is.</summary>
    public SynchronisedTextType ContentType { get; init; } = SynchronisedTextType.Lyrics;

    /// <summary>What the timestamps in <see cref="Entries"/> are counted in.</summary>
    public SynchronisedTimestampFormat TimestampFormat { get; init; } =
        SynchronisedTimestampFormat.Milliseconds;

    /// <summary>
    /// The encoding to write this frame's strings in, or null to let the writer choose.
    /// </summary>
    /// <remarks>
    /// SET BY THE READER TO WHAT THE FILE DECLARED, so a frame read and written back keeps its
    /// encoding rather than being converted - which is the only way a file that uses an encoding
    /// its tag version does not define survives a round trip unchanged.
    ///
    /// NULL FROM A CALLER MEANS "whatever this version writes", and the writer then follows the
    /// same rule every other frame in this project follows: ID3v2.3 gets UTF-16 with a BOM,
    /// downgraded to ISO-8859-1 when every string in THIS frame is ASCII, and ID3v2.4 gets UTF-8.
    /// That rule is ffmpeg's, per frame rather than per tag, and matching it is what keeps a
    /// written tag byte-comparable against one ffmpeg wrote.
    /// </remarks>
    public Id3TextEncoding? TextEncoding { get; init; }

    /// <summary>The synchronisation points, in the order the file carries them.</summary>
    /// <remarks>
    /// NOT SORTED ON READ. The specification says stamps "should be sorted in chronological
    /// order", which is a statement about well-formed files and not a guarantee about the one in
    /// front of you; sorting here would hide a file that breaks the rule and would silently
    /// reorder text whose order is the content. A caller that needs them in time order can sort
    /// them, and the gate asserts that an out-of-order frame survives a round trip in the order
    /// the file stated.
    /// </remarks>
    public List<SynchronisedTextEntry> Entries { get; } = new();

    /// <summary>
    /// The entry's timestamp in milliseconds, where that can be known.
    /// </summary>
    /// <param name="entry">An entry from <see cref="Entries"/>.</param>
    /// <param name="mpegFrameDurationMilliseconds">
    /// How long one MPEG audio frame of this file lasts, needed only when
    /// <see cref="TimestampFormat"/> is <see cref="SynchronisedTimestampFormat.MpegFrames"/>.
    /// For MPEG-1 Layer III that is 1152 samples over the sample rate - 26.12ms at 44100Hz.
    /// </param>
    /// <returns>
    /// The time in milliseconds, or null when it cannot be computed: the frame counts in MPEG
    /// frames and no frame duration was supplied, or the frame declares a format the
    /// specification does not define.
    /// </returns>
    /// <remarks>
    /// A TAG READER CANNOT DO THIS CONVERSION FOR YOU, which is why the model stores raw stamps
    /// and this takes an argument. A frame counting in MPEG frames is measured in a unit that
    /// depends on the audio's sample rate and layer - facts that live in the first audio frame,
    /// not in the tag - so a reader handed only the tag has no way to turn stamp 1000 into a
    /// time. Normalising to milliseconds on read would mean either guessing 44100Hz Layer III,
    /// which is wrong for every other rate, or reporting a time the file does not state.
    ///
    /// Null is returned rather than zero or a guess. Zero is a valid timestamp - it is what the
    /// specification says to use for a sync at the very start of the sound - so it cannot also
    /// mean "unknown".
    /// </remarks>
    public double? MillisecondsOf(SynchronisedTextEntry entry,
                                  double? mpegFrameDurationMilliseconds = null)
    {
        switch (TimestampFormat)
        {
            case SynchronisedTimestampFormat.Milliseconds:
                return entry.Timestamp;

            case SynchronisedTimestampFormat.MpegFrames:
                return mpegFrameDurationMilliseconds is double d
                    ? entry.Timestamp * d
                    : null;

            // A format byte the specification does not define. The stamps are still carried and
            // still written back unchanged; what cannot be done is claim to know what they mean.
            default:
                return null;
        }
    }
}

/// <summary>
/// One USLT frame: a block of lyrics or a transcription, with no timestamps.
/// </summary>
/// <param name="Language">
/// The three-character language code, as stated. See <see cref="SynchronisedLyrics.Language"/>.
/// </param>
/// <param name="Descriptor">
/// The content descriptor, empty when the file entered none. A tag may carry several USLT frames
/// but only one per language and descriptor.
/// </param>
/// <param name="Text">The lyrics. Newlines are allowed and are content.</param>
/// <param name="TextEncoding">
/// What the file declared, or null to let the writer choose by version. See
/// <see cref="SynchronisedLyrics.TextEncoding"/>.
/// </param>
public sealed record UnsynchronisedLyrics(string Language, string Descriptor, string Text,
                                          Id3TextEncoding? TextEncoding = null);
