// Stage 2: embedded cover art, on the write side.
//
// THE PICTURE TYPES AND THE MIME TABLE ARE TRANSLATIONS; THE SIZE POLICY IS NOT.
//
// ff_id3v2_picture_types (libavformat/id3v2.c:110) is the list of 21 types, in order, and the
// numbering is the wire format for both ID3v2's APIC and FLAC's METADATA_BLOCK_PICTURE.
// ff_id3v2_mime_tags (id3v2.c:134) is the set of image formats FFmpeg will read or write in a
// picture frame. Both are copied here rather than invented.
//
// What is NOT in FFmpeg is any notion of making a picture fit. FFmpeg never re-encodes cover art:
// flac_write_picture (flacenc.c:140) refuses a block of 16 MiB or more and that is the end of it,
// and mov_write_covr (movenc.c:4724) writes whatever the attached stream held. It can afford that,
// because it is muxing a file from streams a caller already prepared. We are handed a picture and
// a container that may be unable to express it - MP4's `covr` names its format with a numeric type
// flag and knows only JPEG, PNG and BMP - so the choice is convert, refuse, or write something the
// player cannot read. That policy is ours, which is why it is written down here and gated.
//
// THE POLICY, AND THE MEASUREMENTS IT CAME FROM. Taken on the largest real cover in the user's
// library, 1802x2508, a 2,004,616-byte JPEG:
//
//     PNG as-is        8,096,953      JPEG q90           1,966,180
//     1400px box PNG   7,178,086      1400px box q90       579,127
//      600px box PNG   1,323,664       600px box q90        117,333
//
// Three things follow, and each is a rule below.
//
//   1. PNG IS THE WRONG TARGET FOR A PHOTOGRAPHIC SOURCE AT ANY SIZE. Scaling that cover to a
//      1400px box saves eleven percent, because the cost is per-pixel photographic detail and
//      resizing does not remove it. At 600px PNG is still eleven times JPEG. So a lossy source
//      converts to JPEG and a lossless source converts to PNG: match the source's compression
//      class. Re-encoding a lossy source as PNG is the one genuinely silly combination - four to
//      eleven times the bytes, spent storing the source's own compression artefacts exactly.
//   2. SCALING BEATS QUALITY REDUCTION. 1400px at q90 is 579 KB; full size at q70 is 1,096,898 -
//      twice the bytes and visibly worse. So the ladder scales first and only then touches
//      quality.
//   3. THE HARD LIMIT IS REACHABLE. That one cover as PNG is 8 MB against FLAC's 16 MiB ceiling on
//      a whole metadata block. A 3000x3000 cover would not fit. This is not hypothetical tidiness.
//
// And the rule that comes before all three: ORIGINAL BYTES ARE SACRED. If the container accepts
// the format the caller handed us and it is inside the hard limit, the bytes are embedded exactly
// as given - no decode, no re-encode, no generation loss. The soft budget never degrades a picture
// we were not already re-encoding, because quietly shrinking a file the user supplied is not a
// decision a tag writer gets to make on their behalf.

using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using SharpImage.Formats;
using SharpImage.Image;
using SharpImage.Transform;

namespace MediaKernel.Core.Metadata;

/// <summary>
/// What a picture attached to a file depicts. The numbering is the wire format.
/// </summary>
/// <remarks>
/// ff_id3v2_picture_types (libavformat/id3v2.c:110), in order, because the index IS the value
/// written into an APIC frame and into a FLAC picture block. The strings FFmpeg keeps beside these
/// are what it exposes as a stream's "comment" tag; we keep the names as identifiers instead.
///
/// MP4 has no equivalent field at all - `covr` holds a bare list of images - so a set of pictures
/// with distinct types FLATTENS when it is written to an MP4, and order is the only thing that
/// survives. That is a property of the container, not a gap here.
/// </remarks>
public enum PictureType
{
    /// <summary>Other.</summary>
    Other = 0,

    /// <summary>A 32x32 PNG file icon. The format and size are enforced.</summary>
    FileIcon32 = 1,

    /// <summary>A file icon of any other shape.</summary>
    OtherFileIcon = 2,

    /// <summary>The front cover. What "album art" ordinarily means.</summary>
    FrontCover = 3,

    /// <summary>The back cover.</summary>
    BackCover = 4,

    /// <summary>A leaflet page.</summary>
    LeafletPage = 5,

    /// <summary>The media itself, for example the label side of a CD.</summary>
    Media = 6,

    /// <summary>Lead artist, lead performer or soloist.</summary>
    LeadArtist = 7,

    /// <summary>Artist or performer.</summary>
    Artist = 8,

    /// <summary>Conductor.</summary>
    Conductor = 9,

    /// <summary>Band or orchestra.</summary>
    Band = 10,

    /// <summary>Composer.</summary>
    Composer = 11,

    /// <summary>Lyricist or text writer.</summary>
    Lyricist = 12,

    /// <summary>Recording location.</summary>
    RecordingLocation = 13,

    /// <summary>Taken during recording.</summary>
    DuringRecording = 14,

    /// <summary>Taken during performance.</summary>
    DuringPerformance = 15,

    /// <summary>A screen capture from a movie or video.</summary>
    ScreenCapture = 16,

    /// <summary>A bright coloured fish. This is genuinely in the specification.</summary>
    BrightColouredFish = 17,

    /// <summary>An illustration.</summary>
    Illustration = 18,

    /// <summary>Band or artist logotype.</summary>
    BandLogo = 19,

    /// <summary>Publisher or studio logotype.</summary>
    PublisherLogo = 20,
}

/// <summary>
/// An image format a picture can be stored in, with lossy and lossless WebP told apart.
/// </summary>
/// <remarks>
/// SharpImage's own <c>ImageFileFormat</c> covers thirty-odd formats and does not distinguish
/// lossy WebP from lossless WebP, and that distinction is the single most load-bearing fact in the
/// conversion policy - it decides whether a converted picture becomes JPEG or PNG. So this enum
/// exists, narrowed to what a picture frame may hold, with that one split added. It is mapped onto
/// SharpImage's enum when an image actually has to be decoded or encoded.
/// </remarks>
public enum PictureFormat
{
    /// <summary>Not a recognised image, or a format no picture frame may hold.</summary>
    Unknown = 0,

    /// <summary>JPEG. Lossy.</summary>
    Jpeg,

    /// <summary>PNG. Lossless.</summary>
    Png,

    /// <summary>GIF. Lossless, palette-indexed.</summary>
    Gif,

    /// <summary>TIFF. Lossless as written by anything that writes cover art.</summary>
    Tiff,

    /// <summary>BMP. Lossless, ordinarily uncompressed.</summary>
    Bmp,

    /// <summary>WebP carrying a VP8 frame. Lossy.</summary>
    WebPLossy,

    /// <summary>WebP carrying a VP8L frame. Lossless.</summary>
    WebPLossless,
}

/// <summary>A picture to attach to a file.</summary>
/// <remarks>
/// <see cref="Data"/> is the encoded image exactly as it will be embedded, when nothing has to be
/// adjusted. <see cref="MimeType"/> is what the caller believes it to be and is NOT trusted: the
/// format is always re-derived from the bytes, because a tag whose declared type disagrees with
/// its payload is a real thing that exists in real files, and believing the string rather than the
/// image is how a PNG ends up announced as a JPEG a second time.
/// </remarks>
public sealed class EmbeddedPicture
{
    /// <summary>What the picture depicts. Front cover unless said otherwise.</summary>
    public PictureType Type { get; init; } = PictureType.FrontCover;

    /// <summary>The caller's view of the format. Advisory; the bytes decide.</summary>
    public string? MimeType { get; init; }

    /// <summary>
    /// A short description. Written as the description field where the format has one.
    /// </summary>
    public string? Description { get; init; }

    /// <summary>The encoded image.</summary>
    public required byte[] Data { get; init; }
}

/// <summary>
/// What a container will accept in a picture frame, and the most it will hold.
/// </summary>
/// <remarks>
/// <paramref name="HardLimitBytes"/> is the format's own ceiling on the ENCODED IMAGE, with room
/// for the frame's other fields already taken off by whoever builds this - a FLAC picture block
/// counts its MIME string and description against the same 16 MiB, so the limit handed here is
/// smaller than 16 MiB by exactly those.
/// </remarks>
/// <param name="Container">Named in refusals, so a message says which format refused.</param>
/// <param name="Accepted">The formats this container can express. Never empty.</param>
/// <param name="HardLimitBytes">The format's ceiling. Exceeding it is a refusal, never a resize.</param>
public readonly record struct PictureConstraints(
    string Container,
    IReadOnlyList<PictureFormat> Accepted,
    long HardLimitBytes);

/// <summary>
/// What a file says about an embedded picture, WITHOUT the picture.
/// </summary>
/// <remarks>
/// <para>
/// A library scan over 50,000 files wants to know that a track has a 600x600 JPEG front cover.
/// It does not want the JPEG. Returning one per file is half a gigabyte of images nobody asked
/// for, so this carries the description and never the bytes, and
/// <see cref="MediaMetadata.PictureSummaries"/> holds one of these for EVERY picture a file
/// carries rather than only the first.
/// </para>
/// <para>
/// THIS IS ALSO A FIDELITY FIX, NOT ONLY A NEW FEATURE. Both readers already parsed these fields
/// and threw them away: ReadApic steps over the APIC picture-type byte with a bare
/// <c>pos++</c> and decodes the description only to discard it, and FfFlacParsePicture reads the
/// type, width, height, depth and colour count and keeps none of them. ffmpeg does not drop
/// them - ff_id3v2_parse_apic puts the description on the attached-picture stream as
/// <c>title</c> and the type as <c>comment</c>, which is why `ffprobe -show_streams` prints
/// `tag:comment=Cover (front)`. So ffprobe is a real oracle for every field here, and reading
/// them is the port catching up with the C rather than inventing a surface.
/// </para>
/// </remarks>
/// <param name="Type">
/// What the picture depicts, from the container's own type field. <see cref="PictureType.Other"/>
/// when the container has no type field at all - MP4's `covr` and ASF's byte arrays do not carry
/// one - rather than a guess at front cover.
/// </param>
/// <param name="MimeType">The MIME type as the file states it, normalised the way ffmpeg's table does.</param>
/// <param name="Description">The description the file carries, or null when it carries none.</param>
/// <param name="ByteLength">
/// The encoded image's length in bytes, taken from the frame's own structure. Useful on its own:
/// it is what distinguishes a 2 KB placeholder from a 4 MB scan without reading either.
/// </param>
/// <param name="DeclaredWidth">
/// The width the CONTAINER declares, or null when it declares none.
/// </param>
/// <param name="DeclaredHeight">The height the container declares, or null.</param>
/// <param name="DeclaredBitsPerPixel">The colour depth the container declares, or null.</param>
public readonly record struct PictureSummary(
    PictureType Type,
    string MimeType,
    string? Description,
    int ByteLength,
    int? DeclaredWidth = null,
    int? DeclaredHeight = null,
    int? DeclaredBitsPerPixel = null)
{
    /// <summary>
    /// Whether the container stated the picture's pixel dimensions.
    /// </summary>
    /// <remarks>
    /// ONLY TWO MECHANISMS DO, and knowing which is the difference between a free answer and a
    /// decode per file. A FLAC PICTURE block and a Vorbis METADATA_BLOCK_PICTURE both declare
    /// width, height and depth in the block header; ID3v2's APIC, MP4's `covr`, an APE binary
    /// field and ASF's WM/Picture declare nothing but a MIME type. So for an MP3 or an M4A the
    /// dimensions are not in the file at all - they are in the JPEG - and any figure for them
    /// costs reading and decoding the image. That is a property of those formats and not a
    /// shortcoming here, which is why the field is nullable rather than zero: zero would read as
    /// a measurement of an empty image.
    ///
    /// A DECLARED DIMENSION IS WHAT THE FILE SAYS AND NOT NECESSARILY WHAT THE IMAGE IS. Nothing
    /// makes a tagger write the truth here, and ffprobe reports the dimensions of the DECODED
    /// image, so the two can disagree for a perfectly readable file.
    /// </remarks>
    public bool HasDeclaredDimensions => DeclaredWidth is not null && DeclaredHeight is not null;
}

/// <summary>A picture as it will actually be written, and what had to be done to it.</summary>
/// <remarks>
/// This carries the TYPE and DESCRIPTION as well as the bytes, rather than leaving a writer to
/// pair it back up with the <see cref="EmbeddedPicture"/> it came from. Everything a frame needs is
/// then in one value, and there is no way for a writer to attach one picture's bytes to another
/// picture's type - which, with a front cover and a back cover in the same tag, would be a fault
/// no size or format check could see.
/// </remarks>
/// <param name="Type">What the picture depicts, carried through from the caller.</param>
/// <param name="Format">The format of <paramref name="Data"/>, derived from the bytes.</param>
/// <param name="MimeType">The MIME type for that format, as FFmpeg's table spells it.</param>
/// <param name="Description">The caller's description, or null.</param>
/// <param name="Data">The encoded image to embed.</param>
/// <param name="Width">Pixel width, for formats that declare it in the frame.</param>
/// <param name="Height">Pixel height.</param>
/// <param name="BitsPerPixel">Bits per pixel of the decoded image; 0 when not computed.</param>
/// <param name="Adjustment">
/// Null when the caller's bytes were embedded untouched. Otherwise a one-line account of every
/// rung taken, which exists so a gate can assert that a given input took a given rung. A fallback
/// that does not announce itself is how a perturbation stays green.
/// </param>
public readonly record struct PreparedPicture(
    PictureType Type,
    PictureFormat Format,
    string MimeType,
    string? Description,
    byte[] Data,
    int Width,
    int Height,
    int BitsPerPixel,
    string? Adjustment)
{
    /// <summary>True when the caller's bytes go in exactly as supplied.</summary>
    public bool Untouched => Adjustment is null;
}

/// <summary>
/// Decides what bytes actually go into a picture frame: the caller's, or a conversion of them.
/// </summary>
public static class PicturePreparer
{
    /// <summary>The default ceiling on a picture this writer re-encoded, 1 MiB.</summary>
    /// <remarks>
    /// Discretionary, and chosen from the measurement at the top of this file: a 1400px box at q90
    /// of the largest real cover in the user's library is 579,127 bytes, comfortably inside it. It
    /// applies ONLY to a picture that is being re-encoded anyway. A picture the container accepts
    /// as supplied is never resized to meet it.
    /// </remarks>
    public const long DefaultSoftBudgetBytes = 1L << 20;

    /// <summary>The longest-edge boxes the ladder tries, in order.</summary>
    /// <remarks>
    /// It stops at 600 because below that a cover is visibly poor on a phone, and a tag writer that
    /// silently reduces art to a thumbnail to satisfy a budget has done something worse than
    /// refusing.
    /// </remarks>
    private static readonly int[] ScaleBoxes = [1400, 1000, 600];

    /// <summary>The JPEG qualities the ladder tries, in order, after scaling has run out.</summary>
    /// <remarks>
    /// Starts at 90 because that is where a re-encode is visually transparent and, as measured,
    /// roughly size-neutral against a typical source. Stops at 75 because below that the artefacts
    /// are plain.
    /// </remarks>
    private static readonly int[] Qualities = [90, 85, 80, 75];

    /// <summary>
    /// Works out what to embed for <paramref name="picture"/> in a container with
    /// <paramref name="constraints"/>.
    /// </summary>
    /// <exception cref="InvalidDataException">
    /// The bytes are not an image this writer recognises.
    /// </exception>
    /// <exception cref="NotSupportedException">
    /// The picture cannot be made to fit without going below the floors above. The message names
    /// the limit, the size reached, and every rung tried, because "it did not fit" without those
    /// is not something a caller can act on.
    /// </exception>
    public static PreparedPicture Prepare(EmbeddedPicture picture,
                                          PictureConstraints constraints,
                                          long softBudgetBytes = DefaultSoftBudgetBytes)
    {
        ArgumentNullException.ThrowIfNull(picture);
        ArgumentNullException.ThrowIfNull(picture.Data);

        if (constraints.Accepted.Count == 0)
            throw new ArgumentException(
                "A container that accepts no image format at all cannot hold a picture, and " +
                "silently writing nothing is the failure this project has a rule against.",
                nameof(constraints));

        PictureFormat source = Identify(picture.Data);

        if (source == PictureFormat.Unknown)
            throw new InvalidDataException(
                $"The {picture.Data.Length} bytes given as a {picture.Type} picture are not an " +
                "image in any format a picture frame can hold (JPEG, PNG, GIF, TIFF, BMP or " +
                "WebP). The declared MIME type was " +
                $"{(picture.MimeType is null ? "absent" : $"'{picture.MimeType}'")}, which is not " +
                "evidence either way - the bytes decide.");

        // RULE ZERO: the container takes it as it is, so it goes in as it is. No decode, no
        // re-encode, no generation loss, and no soft budget - the caller's bytes are not ours to
        // degrade. Only the format's own ceiling can refuse here.
        if (constraints.Accepted.Contains(source) && picture.Data.LongLength <= constraints.HardLimitBytes)
        {
            (int width, int height, int bpp) = Measure(picture.Data, source);

            return new PreparedPicture(picture.Type, source, MimeTypeFor(source),
                                       picture.Description, picture.Data,
                                       width, height, bpp, Adjustment: null);
        }

        return Convert(picture, source, constraints, softBudgetBytes);
    }

    /// <summary>Re-encodes a picture until it fits, or refuses with an account of what it tried.</summary>
    private static PreparedPicture Convert(EmbeddedPicture picture, PictureFormat source,
                                           PictureConstraints constraints, long softBudgetBytes)
    {
        bool acceptedAsIs = constraints.Accepted.Contains(source);

        // The class-matched target: re-encoding a lossy picture as PNG costs four to eleven times
        // the bytes to store its own artefacts exactly, so lossy goes to JPEG and lossless to PNG.
        PictureFormat preferred = IsLossy(source) ? PictureFormat.Jpeg : PictureFormat.Png;
        bool canUsePreferred = constraints.Accepted.Contains(preferred);
        bool canUseJpeg = constraints.Accepted.Contains(PictureFormat.Jpeg);

        if (!canUsePreferred && !canUseJpeg)
            throw new NotSupportedException(
                $"A {source} picture cannot be written to {constraints.Container}, which accepts " +
                $"only {string.Join(", ", constraints.Accepted)} - and neither JPEG nor PNG is " +
                "among them, so there is nothing to convert it into.");

        // The limit this conversion is working to. The hard limit always applies; the soft budget
        // applies too, because by here we are re-encoding anyway and the budget costs nothing but
        // pixels we chose to give up.
        long limit = Math.Min(constraints.HardLimitBytes, softBudgetBytes);

        string why = acceptedAsIs
            ? $"{picture.Data.Length:N0} B exceeds {constraints.Container}'s limit of " +
              $"{constraints.HardLimitBytes:N0} B"
            : $"{constraints.Container} cannot express {source}";

        using ImageFrame decoded = Decode(picture.Data, source);
        var tried = new List<string>();

        foreach ((PictureFormat target, int box, int quality) in Ladder(preferred, canUsePreferred,
                                                                        canUseJpeg, decoded))
        {
            using ImageFrame frame = box == 0 ? decoded.Clone() : Resize.Thumbnail(decoded, box, box);
            byte[] encoded = Encode(frame, target, quality);

            tried.Add($"{(box == 0 ? "full" : $"{box}px box")} {Describe(target, quality)} " +
                      $"{encoded.Length:N0} B");

            if (encoded.LongLength > limit)
                continue;

            string what = box == 0
                ? $"converted to {Describe(target, quality)}"
                : $"scaled to {frame.Columns}x{frame.Rows} and converted to " +
                  $"{Describe(target, quality)}";

            return Result(picture, target, encoded, frame, $"{why}; {what}");
        }

        throw new NotSupportedException(
            $"A {decoded.Columns}x{decoded.Rows} {source} picture could not be fitted into " +
            $"{limit:N0} B for {constraints.Container} ({why}). Everything down to a 600 pixel " +
            "box at quality 75 was tried and is listed here; going smaller or coarser than that " +
            "would damage the artwork more than leaving it out does, so this is a refusal rather " +
            $"than a worse picture: {string.Join("; ", tried)}.");
    }

    /// <summary>
    /// Every (format, box, quality) the ladder will try, in order of increasing damage.
    /// </summary>
    /// <remarks>
    /// THE ORDER IS THE POLICY, and every step of it came from a measurement rather than a feeling.
    /// A box of 0 means full size.
    ///
    ///   1. The class-matched format at full size, top quality. Very often a lossy source
    ///      re-encoded as JPEG already fits and nothing is given up at all.
    ///   2. SWITCH FORMAT BEFORE GIVING UP RESOLUTION. A lossless source that will not fit as PNG
    ///      becomes a JPEG at quality 90, which is visually transparent and keeps every pixel of
    ///      resolution, where scaling throws resolution away permanently. This rung is also what
    ///      rescues the lossless path at all: PNG has no quality knob, and SCALING A PNG CAN MAKE
    ///      IT BIGGER - resampling turns flat regions into gradients, and a 1600px test image
    ///      measured 262,485 B at full size against 705,100 B in a 1400px box. Without this rung a
    ///      large lossless picture had exactly one thing to try and then refused.
    ///   3. MODERATE SCALING AT FULL QUALITY, before any quality is given up. On the reference
    ///      cover, dropping quality from 90 to 70 buys a factor of 1.8 in size; scaling from 1802
    ///      to a 1400 box buys 3.4. And for cover art, which is displayed at a few hundred pixels,
    ///      a 22 percent linear reduction is invisible where quality-70 artefacts are not. So the
    ///      1400 and 1000 boxes count as free and are spent first.
    ///   4. Then quality, at each of those sizes.
    ///   5. The 600 box LAST, whatever the quality. It is the floor because below a few hundred
    ///      pixels a cover is visibly poor on a phone, and a writer that silently reduced artwork
    ///      to a thumbnail to satisfy a budget has done something worse than refusing.
    ///
    /// PNG appears only at quality 90's position, since quality means nothing to it; emitting it
    /// four times would quadruple the encodes and the refusal message for no new candidate.
    /// </remarks>
    private static IEnumerable<(PictureFormat Target, int Box, int Quality)> Ladder(
        PictureFormat preferred, bool canUsePreferred, bool canUseJpeg, ImageFrame decoded)
    {
        int longestEdge = (int)Math.Max(decoded.Columns, decoded.Rows);

        // The formats to try, best first. A lossy source never falls back to PNG: that is the one
        // combination the measurements rule out outright.
        List<PictureFormat> targets = [];

        if (canUsePreferred)
            targets.Add(preferred);

        if (preferred != PictureFormat.Jpeg && canUseJpeg)
            targets.Add(PictureFormat.Jpeg);

        // Full size, then the boxes that cost nothing visible. 0 means full size.
        int[] roomy = [0, .. ScaleBoxes[..^1]];
        int floor = ScaleBoxes[^1];

        foreach (int quality in Qualities)
            foreach (int box in roomy)
                foreach (PictureFormat target in Usable(targets, quality))
                    if (box == 0 || longestEdge > box)
                        yield return (target, box, quality);

        foreach (int quality in Qualities)
            foreach (PictureFormat target in Usable(targets, quality))
                if (longestEdge > floor)
                    yield return (target, floor, quality);
    }

    /// <summary>
    /// The targets worth trying at a given quality: PNG only at the top, since it has no quality.
    /// </summary>
    private static IEnumerable<PictureFormat> Usable(List<PictureFormat> targets, int quality)
    {
        foreach (PictureFormat target in targets)
            if (quality == Qualities[0] || target == PictureFormat.Jpeg)
                yield return target;
    }

    private static PreparedPicture Result(EmbeddedPicture picture, PictureFormat target,
                                          byte[] encoded, ImageFrame frame, string adjustment) =>
        new(picture.Type, target, MimeTypeFor(target), picture.Description, encoded,
            (int)frame.Columns, (int)frame.Rows, BitsPerPixel(frame), adjustment);

    private static string Describe(PictureFormat target, int quality) =>
        target == PictureFormat.Jpeg ? $"JPEG q{quality}" : "PNG";

    /// <summary>Whether a format stores an approximation of its pixels rather than the pixels.</summary>
    private static bool IsLossy(PictureFormat format) =>
        format is PictureFormat.Jpeg or PictureFormat.WebPLossy;

    /// <summary>
    /// Derives the format from the bytes, telling lossy WebP from lossless.
    /// </summary>
    /// <remarks>
    /// SharpImage identifies the container; the WebP demuxer in this project identifies which frame
    /// type is inside it, which SharpImage's enum does not express and which decides whether a
    /// conversion targets JPEG or PNG. A WebP in the extended (VP8X) layout states that only in an
    /// inner chunk, so the demuxer is parsed rather than probed.
    /// </remarks>
    internal static PictureFormat Identify(ReadOnlySpan<byte> data)
    {
        if (data.Length < 12)
            return PictureFormat.Unknown;

        ImageFileFormat detected = FormatRegistry.DetectFormat(data);

        return detected switch
        {
            ImageFileFormat.Jpeg => PictureFormat.Jpeg,
            ImageFileFormat.Png => PictureFormat.Png,
            ImageFileFormat.Gif => PictureFormat.Gif,
            ImageFileFormat.Tiff => PictureFormat.Tiff,
            ImageFileFormat.Bmp => PictureFormat.Bmp,
            ImageFileFormat.WebP => WebPKind(data),
            _ => PictureFormat.Unknown,
        };
    }

    private static PictureFormat WebPKind(ReadOnlySpan<byte> data)
    {
        using var stream = new MemoryStream(data.ToArray(), writable: false);
        using var webp = new Demuxers.WebPDemuxer(stream);

        if (!webp.Parse())
            return PictureFormat.Unknown;

        return webp.FormatType switch
        {
            Demuxers.WebPFormatType.LossyVp8 => PictureFormat.WebPLossy,
            Demuxers.WebPFormatType.LosslessVp8L => PictureFormat.WebPLossless,

            // An extended WebP whose inner frame type the demuxer could not name. Treated as lossy,
            // which is the conservative choice: it converts to JPEG, and a lossless source
            // misrouted that way loses quality once, where a lossy source misrouted to PNG costs
            // several times the bytes forever.
            _ => PictureFormat.WebPLossy,
        };
    }

    /// <summary>The MIME type FFmpeg's own table spells for a format (id3v2.c:134).</summary>
    internal static string MimeTypeFor(PictureFormat format) => format switch
    {
        PictureFormat.Jpeg => "image/jpeg",
        PictureFormat.Png => "image/png",
        PictureFormat.Gif => "image/gif",
        PictureFormat.Tiff => "image/tiff",
        PictureFormat.Bmp => "image/bmp",
        PictureFormat.WebPLossy or PictureFormat.WebPLossless => "image/webp",

        _ => throw new ArgumentOutOfRangeException(
            nameof(format), format,
            "There is no MIME type for a format this writer does not recognise, and inventing one " +
            "would put a lie in the tag."),
    };

    /// <summary>Reads the dimensions of an image without converting it.</summary>
    /// <remarks>
    /// Needed because a FLAC picture block DECLARES width and height, so even a picture that is
    /// embedded untouched has to be measured. The image is decoded to do it, which is the honest
    /// way: parsing six formats' headers here would be a second, worse implementation of something
    /// SharpImage already does, and a dimension read from a header this project parsed itself could
    /// disagree with what every decoder actually produces.
    /// </remarks>
    private static (int Width, int Height, int BitsPerPixel) Measure(byte[] data, PictureFormat format)
    {
        using ImageFrame frame = Decode(data, format);
        return ((int)frame.Columns, (int)frame.Rows, BitsPerPixel(frame));
    }

    /// <summary>
    /// Bits per pixel for a FLAC picture block's colour-depth field.
    /// </summary>
    /// <remarks>
    /// THERE IS NO ORACLE FOR THIS FIELD AND IT IS NOT READ BY ANYTHING. FFmpeg's own reader skips
    /// it: flac_picture.c takes width and height and then does bytestream2_skipu(&amp;g, 8) straight
    /// over colour depth and the palette size. On the writing side flacenc.c computes
    /// av_get_bits_per_pixel of the pixel format it happened to DECODE to, which is a property of
    /// the decode rather than of the file - a baseline JPEG gives 12 there, through yuvj420p, and
    /// nothing in the JPEG says 12.
    ///
    /// So every available answer describes a decode, and ours describes SharpImage's: eight bits
    /// per channel times the channels the frame carries. SharpImage stores at sixteen bits per
    /// channel regardless of the source (ImageFrame.Depth is Quantum.Depth, a storage property, not
    /// the source's), so its Depth is the one value that would certainly be wrong.
    /// </remarks>
    private static int BitsPerPixel(ImageFrame frame) => frame.NumberOfChannels * 8;

    private static ImageFrame Decode(byte[] data, PictureFormat format) =>
        FormatRegistry.Decode(data, ToSharpImage(format));

    private static byte[] Encode(ImageFrame frame, PictureFormat target, int quality)
    {
        if (target != PictureFormat.Jpeg)
            return FormatRegistry.Encode(frame, ToSharpImage(target));

        // FormatRegistry.Encode has no quality parameter, and quality is the whole point of the
        // lower rungs, so JPEG goes through the coder directly.
        using var buffer = new MemoryStream();
        JpegCoder.Write(frame, buffer, quality);

        return buffer.ToArray();
    }

    private static ImageFileFormat ToSharpImage(PictureFormat format) => format switch
    {
        PictureFormat.Jpeg => ImageFileFormat.Jpeg,
        PictureFormat.Png => ImageFileFormat.Png,
        PictureFormat.Gif => ImageFileFormat.Gif,
        PictureFormat.Tiff => ImageFileFormat.Tiff,
        PictureFormat.Bmp => ImageFileFormat.Bmp,
        PictureFormat.WebPLossy or PictureFormat.WebPLossless => ImageFileFormat.WebP,

        _ => throw new ArgumentOutOfRangeException(
            nameof(format), format, "No image library format corresponds to this."),
    };
}
