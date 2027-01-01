// Stage 2: writing tags to a file that already exists.
//
// TWO HALVES, AND ONLY ONE OF THEM IS A TRANSLATION.
//
// The first half is the tag itself, and libavformat/id3v2enc.c builds one: ff_id3v2_start,
// write_metadata, ff_id3v2_finish and the helpers under them. That is portable line for line and
// ffprobe can read back what it produces, so it has a real oracle.
//
// The second half is NOT IN FFMPEG AT ALL. ffmpeg has no in-place tag editor: its ID3v2 writer is
// a muxer component that writes a tag at the front of a file it is creating, and the way ffmpeg
// changes the tags on an existing file is to remux the whole thing (`-c copy`). Sweet's job is to
// edit metadata on 15,000 files that already exist, so the file surgery has to be designed here -
// and being our own design is exactly why it needs the strictest gate in the project rather than
// the weakest.
//
// SAFETY, WHICH COMES BEFORE CORRECTNESS HERE. This project's own rules are explicit about this
// file's existence being a hazard: "Phase 9 Stage 5b implements destructive volume levelling whose
// entire purpose is to modify audio files in place, and Stage 2 implements a tag writer. The first
// time either is pointed at a path by mistake, the mistake is unrecoverable." So:
//
//   * Nothing here takes a default path, a search root, or a directory. One file, named by the
//     caller, every time.
//   * The audio is never re-encoded and never rewritten. The bytes after the old tag are copied
//     verbatim, and the gate proves it by decoding to a PCM md5 and comparing against the md5
//     taken before the write.
//   * A FAILED WRITE MUST NOT DAMAGE THE FILE. The new file is built beside the old one and moved
//     over it only once it is complete and closed, so an exception, a full disk or a kill leaves
//     the original exactly as it was.

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace MediaKernel.Core.Metadata;

/// <summary>How a tag should be written, where the format allows a choice.</summary>
public sealed class TagWriteOptions
{
    /// <summary>
    /// The ID3v2 minor version to write: 3 or 4. Null - the default - writes the version the file
    /// already has, and 3 for a file that has no ID3v2 tag yet.
    /// </summary>
    /// <remarks>
    /// THREE FOR A NEW TAG, which is ffmpeg's default too, and the reason is compatibility rather
    /// than merit: v2.4 is the better specification - a single TDRC date instead of TYER plus
    /// TDAT, UTF-8 instead of UTF-16 - and v2.3 is what every player reads. A library tool that
    /// writes v2.4 by default will eventually meet a car stereo that shows nothing.
    ///
    /// BUT NOT FOR A FILE THAT ALREADY HAS A v2.4 TAG, and that default used to be 3 flat, which
    /// made every write to such a file a silent downgrade. Six frames measured in the user's
    /// library exist in v2.4 and not in v2.3 - TDRC in 5,012 files, TDOR in 411, TSOP in 30 among
    /// them - and a downgrade converts each into TYER, TDAT or a TXXX. Choosing the version the
    /// file already has is the only default under which saying nothing changes nothing. Setting
    /// this explicitly still converts, because then the caller has asked for a conversion.
    ///
    /// The choice is visible in the output and the gate holds both: v2.3 splits a date into TYER
    /// and TDAT and writes UTF-16+BOM for non-ASCII, v2.4 writes TDRC and UTF-8, and the frame ids
    /// are compared against the ones ffmpeg writes for the same values.
    /// </remarks>
    public int? Id3v2Version { get; init; }

    /// <summary>What to do about a trailing ID3v1 tag the file already has.</summary>
    /// <remarks>
    /// UPDATE BY DEFAULT, and the reasoning is about not surprising anyone. 15,311 of the 15,345
    /// MP3s in the user's library carry one. Leaving it is the one clearly wrong answer - the file
    /// then has a new title at the front and the old one in its last 128 bytes, and which a
    /// listener sees depends on their player. Removing it is what ffmpeg's remux does, since
    /// `-write_id3v1` defaults to 0, but silently deleting a tag 15,311 files have is also a
    /// decision made on the user's behalf. Updating it keeps the file's shape and makes the two
    /// agree, and a player that reads only ID3v1 keeps working.
    ///
    /// A file with NO ID3v1 tag never gains one, whichever this says: the option is about what to
    /// do with a tag that is there, not about adding tags nobody asked for.
    /// </remarks>
    public Id3v1Policy Id3v1 { get; init; } = Id3v1Policy.Update;

    /// <summary>
    /// Whether a new tag that fits inside the old one's region may be written in place.
    /// </summary>
    /// <remarks>
    /// On by default, because the alternative is reading and rewriting a 400MB audiobook to change
    /// a title. It is an option at all so that the safest possible behaviour - always write beside
    /// and rename - remains available to anyone who wants it, and so the gate can force the full
    /// rewrite path and compare the two results against each other.
    /// </remarks>
    public bool AllowInPlace { get; init; } = true;

    /// <summary>
    /// The most a single picture may occupy once this writer has had to re-encode it.
    /// </summary>
    /// <remarks>
    /// Applies ONLY to a picture that is being converted anyway - because the container cannot
    /// express its format, or because it is over that format's own hard ceiling. A picture the
    /// container accepts is embedded byte-for-byte whatever this says, since quietly shrinking a
    /// file the caller supplied is not a decision a tag writer makes on their behalf.
    /// </remarks>
    public long PictureBudgetBytes { get; init; } = PicturePreparer.DefaultSoftBudgetBytes;

    /// <summary>
    /// What happens to the pictures a file already has when the caller supplies none.
    /// </summary>
    /// <remarks>
    /// KEEP BY DEFAULT, and this is a data-loss guard rather than a preference. An ID3v2 tag is
    /// rebuilt from scratch on every write, so a caller who wants to fix a title and says nothing
    /// about pictures would, without this, simply not write the APIC frame the file had - and the
    /// cover art is gone, across however many files they swept, irreversibly. FLAC takes the
    /// opposite path by construction, copying blocks it has no opinion about straight through, so
    /// the same input would keep the art there. Same intent, different outcome per container, which
    /// is worse than either behaviour alone.
    ///
    /// Silence means keep, exactly as it does for a trailing ID3v1 tag and a FLAC SEEKTABLE: an
    /// option is about what to do with something that is there, not about adding or removing what
    /// nobody mentioned. Supplying pictures REPLACES whatever the file had, whichever this says -
    /// that is an instruction, not silence.
    /// </remarks>
    public PicturePolicy Pictures { get; init; } = PicturePolicy.Keep;

    /// <summary>
    /// Free space to leave after the tag so a later, slightly larger tag can be written in place.
    /// </summary>
    /// <remarks>
    /// THE SAME IDEA AS FFMPEG'S `metadata_header_padding`, and deliberately one option rather
    /// than one per container: that field lives on AVFormatContext and both of ffmpeg's muxers
    /// read it, mp3enc handing it straight to ff_id3v2_finish and flacenc turning it into a
    /// PADDING block. MP4 is ours to add, because ffmpeg's muxer writes a file rather than
    /// editing one and so never needs slack for a later write.
    ///
    /// ZERO BY DEFAULT, WHICH IS NOT FFMPEG'S DEFAULT AND IS A CONSIDERED DIFFERENCE. Unset,
    /// ffmpeg clips the value up to ten for ID3v2 and up to 8192 for FLAC. A muxer creating a
    /// file may size it however it likes; a retagger that grew every file it touched by eight
    /// kilobytes would be making a decision on the user's behalf, on files they already have. So
    /// silence here means each container's minimum - ID3v2's ten bytes, no block and no atom for
    /// the other two - and a caller who wants slack says so.
    ///
    /// 8192 IS THE NUMBER TO PASS if a file will be retagged repeatedly, for no better reason
    /// than that it is what ffmpeg picked for the same job.
    ///
    /// AND THE CASE THAT MAKES IT MATTER IS A PLAY COUNT OR A RATING. Those change a tag by a
    /// handful of bytes, over and over, for the life of a library. Without padding the arithmetic
    /// is brutal: a 300MB FLAC whose metadata chain has no slack is read and rewritten in full
    /// every single time, because the in-place path needs somewhere for the longer comment block
    /// to go. One rewrite that leaves slack turns every write after it into a few hundred bytes
    /// at a fixed offset.
    ///
    /// What it means per container, which is not the same thing in each:
    ///
    ///   ID3v2 - the tag's own padding field, so the audio simply starts later. Clipped up to
    ///           Id3v2Writer.MinimumPadding and down to what a sync-safe size can express.
    ///   FLAC  - a PADDING metadata block with this many payload bytes, written last. That block
    ///           is what the in-place path looks for, and a FLAC without one cannot be retagged
    ///           in place at all.
    ///   MP4   - a `free` atom of this total length after `moov`, which is what the second
    ///           in-place route absorbs a size change into. Only on the rewrite path: when `moov`
    ///           is already last it can grow unaided and nothing is added.
    ///   WAV, AIFF, APE, ASF, Ogg - IGNORED, and deliberately. None of them has an in-place path,
    ///           so padding in those files would be bytes that are never once used. Written down
    ///           here rather than left to be discovered, because honouring an option in three
    ///           formats and not the other five is the kind of difference a caller finds by
    ///           measuring write times and cannot explain.
    /// </remarks>
    public int PaddingBytes { get; init; }

    /// <summary>
    /// Called once per write, when everything is built and before the first byte of the file
    /// changes. Null, the default, costs nothing.
    /// </summary>
    /// <remarks>
    /// This is where a caller that offers undo saves the old bytes; <see cref="TagCommit"/> says
    /// which they are. If it throws, the file is as it was, no temporary file is left, and the
    /// exception comes out of the write unwrapped. Being called does not promise the write then
    /// succeeds: another program may be holding the file.
    /// </remarks>
    public Action<TagCommit>? BeforeCommit { get; init; }
}

/// <summary>What happens to a file's existing pictures when the caller supplies none.</summary>
public enum PicturePolicy
{
    /// <summary>Carry them forward unchanged. The default.</summary>
    Keep,

    /// <summary>Drop them. Has to be asked for.</summary>
    Remove,
}

/// <summary>What happens to a trailing ID3v1 tag when its file is rewritten.</summary>
public enum Id3v1Policy
{
    /// <summary>Rewrite it from the new tags, so both tags agree. The default.</summary>
    Update,

    /// <summary>Drop it, which is what ffmpeg's own remux produces.</summary>
    Remove,
}

/// <summary>What a write actually did.</summary>
/// <remarks>
/// Returned rather than kept internal because of a lesson this project has a rule about: a fast
/// path that never fires passes every test while doing nothing, and a green gate over an unused
/// branch is worse than no gate. The gate asserts which path each case took, so the in-place
/// branch cannot quietly stop being taken.
/// </remarks>
public readonly record struct TagWriteResult(bool WroteInPlace, long BytesWritten, long FileLength)
{
    /// <summary>
    /// A one-line account for a log: the point is the ratio, which is the whole reason the
    /// in-place path exists.
    /// </summary>
    public override string ToString() =>
        WroteInPlace
            ? $"in place, {BytesWritten} of {FileLength} bytes"
            : $"rewritten, {BytesWritten} bytes";
}

/// <summary>Replaces the tags on an existing file without disturbing its audio.</summary>
public static partial class TagWriter
{
    /// <summary>
    /// What ID3v2 and FLAC will take in a picture frame: everything in FFmpeg's MIME table.
    /// </summary>
    /// <remarks>
    /// The hard limit is the format's, not a preference. An ID3v2 tag's size is a 28-bit sync-safe
    /// integer and so is a v2.4 frame's, which caps one picture at 2^28-1 less what the rest of the
    /// tag needs; a megabyte of slack is taken off for the text frames and the padding, since a
    /// picture that fitted the frame and then pushed the TAG over the limit would produce a size
    /// field that cannot represent itself.
    /// </remarks>
    private static readonly PictureConstraints Id3v2Pictures =
        new("an ID3v2 APIC frame",
            [PictureFormat.Jpeg, PictureFormat.Png, PictureFormat.Gif, PictureFormat.Tiff,
             PictureFormat.Bmp, PictureFormat.WebPLossy, PictureFormat.WebPLossless],
            Id3v2Writer.MaximumTagLength - (1 << 20));

    /// <summary>
    /// What a FLAC METADATA_BLOCK_PICTURE will take, and the most it can hold.
    /// </summary>
    /// <remarks>
    /// The same formats as ID3v2 - the MIME type is a free string and FFmpeg's reader resolves it
    /// through the same table - but a far lower ceiling, and this is the one hard limit in the four
    /// containers that real artwork actually reaches. A metadata block's length field is 24 bits,
    /// so the WHOLE BLOCK must come under 16 MiB, and the MIME type and description count against
    /// it. A kilobyte is held back for those here so the ladder works to a limit it can actually
    /// meet; the block builder then enforces the exact figure and refuses, which is where a long
    /// description would be caught.
    ///
    /// For scale: the largest real cover in the user's library is 8 MB as a PNG. A 3000x3000 one
    /// would not fit, which is why the conversion policy exists rather than being theoretical.
    /// </remarks>
    private static readonly PictureConstraints FlacPictures =
        new("a FLAC picture block",
            [PictureFormat.Jpeg, PictureFormat.Png, PictureFormat.Gif, PictureFormat.Tiff,
             PictureFormat.Bmp, PictureFormat.WebPLossy, PictureFormat.WebPLossless],
            VorbisCommentWriter.MaximumBlockLength - 1024);

    /// <summary>
    /// What an ASF WM/Picture descriptor will take.
    /// </summary>
    /// <remarks>
    /// Every format, as with ID3v2 and FLAC: the MIME type is a UTF-16 string and ffmpeg's reader
    /// resolves it through the same table, so nothing needs converting. The hard limit is the
    /// Metadata Object's 32-bit value length - which is exactly why pictures go in that object
    /// rather than in the extended content description, whose value length is SIXTEEN bits and
    /// would cap a cover at 65,535 bytes.
    /// </remarks>
    private static readonly PictureConstraints AsfPictures =
        new("an ASF WM/Picture descriptor",
            [PictureFormat.Jpeg, PictureFormat.Png, PictureFormat.Gif, PictureFormat.Tiff,
             PictureFormat.Bmp, PictureFormat.WebPLossy, PictureFormat.WebPLossless],
            uint.MaxValue - 1024);

    /// <summary>
    /// What MP4's `covr` atom can express, which is the narrowest of the four by a long way.
    /// </summary>
    /// <remarks>
    /// THREE FORMATS, because a `covr` data atom names its format with a NUMBER rather than a MIME
    /// string: 0xD JPEG, 0xE PNG, 0x1B BMP (codec_cover_image_tags, movenc.c:2145). There is
    /// nowhere to put "image/webp", so a WebP cover is not expressible here however it is
    /// labelled - which is the whole reason the conversion policy exists. ID3v2 and FLAC take all
    /// seven formats and convert nothing.
    ///
    /// The hard limit is the atom's 32-bit size field, less the 16 bytes of data-atom header. It is
    /// not a limit real artwork approaches; what bites in MP4 is the conversion, and after it the
    /// soft budget.
    /// </remarks>
    private static readonly PictureConstraints Mp4Pictures =
        new("an MP4 covr atom",
            [PictureFormat.Jpeg, PictureFormat.Png, PictureFormat.Bmp],
            uint.MaxValue - 16);

    /// <summary>
    /// The `covr` atom an MP4 already has, whole, or empty when it has none.
    /// </summary>
    /// <remarks>
    /// Carried forward as BYTES for the same reason an APIC frame is: the atom already states each
    /// picture's format flag and carries its payload, and copying it preserves both exactly -
    /// including a format flag this writer would not itself emit. Re-deriving it would mean
    /// decoding every image to find out what it is, which is work and risk in exchange for
    /// nothing.
    ///
    /// The path is moov > udta > meta > ilst > covr, walked explicitly. `meta` carries a
    /// version-and-flags word before its children, which is why its walk starts four bytes in -
    /// a detail that, got wrong, finds no ilst at all and so silently loses the art it was meant
    /// to preserve.
    /// </remarks>
    private static byte[] ExistingCovrAtom(Stream file, MovAtomSpan moov) =>
        ExistingIlst(file, moov).Find(e => e.Type == "covr")?.Bytes ?? [];

    /// <summary>The entries of the file's <c>ilst</c>, or none when it has none.</summary>
    private static List<IlstEntry> ExistingIlst(Stream file, MovAtomSpan moov)
    {
        List<MovAtomSpan> moovChildren = MovTagWriter.ReadAtoms(file, moov.PayloadOffset, moov.End);

        if (MovTagWriter.Find(moovChildren, "udta") is not { } udta)
            return [];

        List<MovAtomSpan> udtaChildren = MovTagWriter.ReadAtoms(file, udta.PayloadOffset, udta.End);

        if (MovTagWriter.Find(udtaChildren, "meta") is not { } meta)
            return [];

        // meta's children begin after its version and flags.
        List<MovAtomSpan> metaChildren =
            MovTagWriter.ReadAtoms(file, meta.PayloadOffset + 4, meta.End);

        if (MovTagWriter.Find(metaChildren, "ilst") is not { } ilst)
            return [];

        return MovMetadata.ReadIlstEntries(file, metaChildren, ilst);
    }

    /// <summary>
    /// The new <c>ilst</c>: the file's own entries with the caller's changes made to them.
    /// </summary>
    private static byte[] MergeIlst(Stream file, MovAtomSpan moov, string filePath,
                                    Dictionary<string, string> canonical, MediaMetadata tags,
                                    List<PreparedPicture> pictures, byte[] carriedCover)
    {
        AddLyrics(canonical, tags);

        Dictionary<string, string> before = FieldsOf(filePath, rated: false);
        List<IlstEntry> entries = ExistingIlst(file, moov);

        // The cover goes last, as movenc puts it, whether it is the file's or the caller's.
        entries.RemoveAll(e => e.Type == "covr");

        // The rating atom has no field: it is in the list of ratings or it is not.
        string? rate = tags.Ratings.Find(r => r.Mechanism == RatingMechanism.Mp4Rate)?.RawValue;
        int rated = entries.FindIndex(e => e.Tags.Ratings.Count > 0);

        if (rated >= 0 && string.IsNullOrEmpty(rate))
            entries.RemoveAt(rated);
        else if (rated >= 0 && entries[rated].Tags.Ratings[0].RawValue != rate)
            entries[rated] = new IlstEntry("rate", MovTagWriter.RateAtom(rate!), new());

        string bpm = Array.Find(CanonicalTags.BpmKeys, before.ContainsKey) ?? CanonicalTags.BpmKeys[0];

        var wanted = new Dictionary<string, string>(
            canonical.OrderBy(f => MovTagWriter.IlstOrder(f.Key)), StringComparer.OrdinalIgnoreCase);

        List<IlstEntry> merged = TagCarry.Merge(
            entries,
            e => e.Tags.Bpm is not null ? bpm : e.Tags.Tags.Keys.FirstOrDefault(before.ContainsKey),
            before, wanted,
            (field, value, old) => MovTagWriter.FieldAtom(field, value, old) is { } atom
                ? new IlstEntry(old?.Type ?? "", atom, new())
                : null,
            restate: _ => false);

        byte[] cover = pictures.Count > 0 ? MovTagWriter.Cover(pictures) : carriedCover;

        return MovTagWriter.Wrap("ilst", [.. merged.SelectMany(e => e.Bytes), .. cover]);
    }

    /// <summary>What a file says now, in the names and with the rules a write uses.</summary>
    private static Dictionary<string, string> FieldsOf(string filePath, bool rated)
    {
        MediaMetadata now = new MetadataReader { ReadPictureData = false }.ReadFromFile(filePath);
        Dictionary<string, string> fields = ToCanonical(now);

        if (rated)
            AddVorbisRatings(fields, now);

        AddLyrics(fields, now);
        return fields;
    }

    /// <summary>A Vorbis comment list with the caller's changes made to it.</summary>
    private static StoredComments MergeComments(string filePath,
                                                List<KeyValuePair<string, string>> existing,
                                                Dictionary<string, string> canonical)
    {
        List<StoredComment> merged = TagCarry.Merge(
            existing.Select(e => new StoredComment(e.Key, e.Value)),
            e => VorbisComment.FieldOf(e.Name), FieldsOf(filePath, rated: true), canonical,
            (field, value, old) => new StoredComment(
                old?.Name ?? VorbisCommentWriter.ToVorbisKey(field), value),

            // A FLAC may have had some of its fields from an ID3v2 tag in front of it, which a
            // rewrite does not keep. YEAR is the one name the reader leaves beside its own field.
            restate: field => !field.Equals("YEAR", StringComparison.OrdinalIgnoreCase));

        return new StoredComments(
            merged.Select(c => new KeyValuePair<string, string>(c.Name, c.Value)));
    }

    private sealed record StoredComment(string Name, string Value);

    /// <summary>
    /// Adds the lyrics to the fields of a container that keeps them as text under a name, or takes
    /// them out when the caller has cleared them.
    /// </summary>
    /// <remarks>
    /// Not part of <see cref="ToCanonical"/>, because ID3v2 has a frame for them: see
    /// <see cref="Id3v2UnsynchronisedLyrics"/>. A file that spells the name its own way keeps it.
    /// </remarks>
    private static void AddLyrics(Dictionary<string, string> canonical, MediaMetadata tags)
    {
        List<string> spellings = canonical.Keys.Where(CanonicalTags.IsLyricsKey).ToList();

        if (!string.IsNullOrEmpty(tags.Lyrics))
        {
            canonical[spellings.Count > 0 ? spellings[0] : "lyrics"] = tags.Lyrics;
            return;
        }

        foreach (string key in spellings)
            canonical.Remove(key);
    }

    /// <summary>
    /// Turns the caller's pictures into the bytes a frame will carry, converting where it must.
    /// </summary>
    /// <remarks>
    /// WHERE THE "Pictures WINS OVER AlbumArt" RULE LIVES, in one place, so four container writers
    /// cannot each decide it differently. A non-empty list is used as given; an empty list with
    /// <see cref="MediaMetadata.AlbumArt"/> set becomes a single front cover. The two are NOT
    /// merged: a caller who set both and meant the union would get a duplicate front cover and no
    /// way to tell which one a player picked.
    ///
    /// Every picture is prepared BEFORE the file is opened for writing, which is the same
    /// discipline the rest of this writer follows - a conversion that throws must leave the file
    /// untouched, and a refusal is far more likely here than anywhere else in the tag because it
    /// depends on what the caller handed us rather than on what the file contains.
    /// </remarks>
    private static List<PreparedPicture> PreparePictures(MediaMetadata tags,
                                                         PictureConstraints constraints,
                                                         TagWriteOptions options) =>
        PreparePictures(SuppliedPictures(tags), constraints, options);

    /// <summary>
    /// The pictures a caller supplied, under the rule above and before anything is prepared from
    /// them - so a writer that can keep one of them untouched has something to compare against.
    /// </summary>
    private static List<EmbeddedPicture> SuppliedPictures(MediaMetadata tags)
    {
        if (tags.Pictures.Count > 0)
            return [.. tags.Pictures];

        return tags.AlbumArt is { Length: > 0 } art
            ?
            [
                new EmbeddedPicture
                {
                    Type = PictureType.FrontCover,
                    MimeType = tags.AlbumArtMimeType,
                    Data = art,
                },
            ]
            : [];
    }

    private static List<PreparedPicture> PreparePictures(List<EmbeddedPicture> supplied,
                                                         PictureConstraints constraints,
                                                         TagWriteOptions options)
    {
        var prepared = new List<PreparedPicture>();

        foreach (EmbeddedPicture picture in supplied)
            prepared.Add(PicturePreparer.Prepare(picture, constraints, options.PictureBudgetBytes));

        return prepared;
    }

    /// <summary>
    /// Writes <paramref name="tags"/> over whatever tags <paramref name="filePath"/> already has.
    /// </summary>
    /// <remarks>
    /// An unsupported extension THROWS rather than returning quietly. A tag writer that silently
    /// does nothing is the worst available failure: the caller believes the file was updated and
    /// the file says otherwise, and for a library tool that means a user's edit vanishing without
    /// a word. "Unknown input fails loudly" applies at least as much to a writer as to a reader.
    /// </remarks>
    public static TagWriteResult WriteToFile(string filePath, MediaMetadata tags,
                                             TagWriteOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(filePath);
        ArgumentNullException.ThrowIfNull(tags);

        options ??= new TagWriteOptions();

        if (!File.Exists(filePath))
            throw new FileNotFoundException(
                "TagWriter writes tags onto a file that already exists; it does not create one.",
                filePath);

        string extension = Path.GetExtension(filePath).ToLowerInvariant();

        switch (extension)
        {
            case ".mp3":
                return WriteId3v2(filePath, tags, options);

            case ".flac":
                return WriteFlac(filePath, tags, options);

            case ".m4a":
            case ".m4b":
            case ".mp4":
            case ".m4v":
                return WriteMov(filePath, tags, options);

            case ".wma":
            case ".asf":
            case ".wmv":
                return WriteAsf(filePath, tags, options);

            case ".ogg":
            case ".oga":
            case ".opus":
                return WriteOgg(filePath, tags, options);

            case ".wav":
            case ".wave":
                return WriteWav(filePath, tags, options);

            case ".aif":
            case ".aiff":
            case ".aifc":
                return WriteAiff(filePath, tags, options);

            // AN APE TAG IS THE NATIVE MECHANISM FOR THESE THREE, which is why they belong in the
            // dispatch where an MP3's APE tag does not: WavPack, Monkey's Audio and TTA have no
            // other tag of their own, so writing one here replaces nothing. An MP3 keeps its tags
            // in ID3v2 and ID3v1 AND an APE tag beside them, so folding that into this switch would
            // mean choosing between them - see WriteApeTag's note.
            case ".ape":
            case ".wv":
            case ".tta":
                return WriteApe(filePath, tags, options);

            default:
                throw new NotSupportedException(
                    $"Tag writing is not implemented for '{extension}'. Returning without writing " +
                    "would be indistinguishable from a successful write, which for a library tool " +
                    "means a user's edit disappearing silently. Implemented so far: .mp3 (ID3v2 " +
                    "and the trailing ID3v1), .flac (Vorbis comment), the MP4 family (ilst), " +
                    "the ASF family (Content Description and Extended Content Description), " +
                    "the Ogg family (a rebuilt logical bitstream), .wav (a LIST/INFO chunk and " +
                    "an id3 chunk), the AIFF family (an ID3 chunk) and .ape/.wv/.tta (an APE " +
                    "tag, which is those formats' native mechanism). An APE tag on a file whose " +
                    "primary mechanism is something else - an MP3, say - is written through " +
                    "WriteApeTag instead, because there it coexists with the ID3 tags rather " +
                    "than replacing them.");
        }
    }

    /// <summary>
    /// Replaces an MP3's ID3v2 tag, keeping every byte after it exactly as it was.
    /// </summary>
    /// <remarks>
    /// THE WHOLE METHOD IS ABOUT NOT LOSING THE FILE, so the order of operations is the design:
    ///
    ///   1. Read the old tag's length, so we know where the audio starts. Nothing else about the
    ///      old tag matters - it is being replaced, not merged.
    ///   2. Build the new tag completely, in memory, BEFORE touching anything. A failure here -
    ///      an impossible value, an encoding problem - happens while the file is still untouched.
    ///   3. Write the new tag and then copy the audio into a TEMPORARY file beside the original.
    ///   4. Only once that file is complete and closed, move it over the original.
    ///
    /// Step 4 is what makes a crash survivable. Writing into the original in place would mean a
    /// window in which the file is neither the old one nor the new one, and for a user's only copy
    /// of a recording that window is unacceptable at any width. The cost is temporary disk space
    /// equal to the file, which is the right thing to spend.
    ///
    /// THE AUDIO IS COPIED, NEVER RE-ENCODED OR PARSED. The bytes from the end of the old tag to
    /// the end of the file are moved across verbatim, which is why the gate's PCM md5 can be
    /// expected to match exactly rather than approximately.
    ///
    /// NOTE WHAT THIS DOES NOT YET DO: it always rewrites the whole file, even when the new tag
    /// would fit inside the old one's padding. Reusing that padding - writing the tag in place and
    /// leaving the audio where it lies - is the next increment, and it is worth having because it
    /// turns a 10-hour audiobook's retag from a 400MB copy into a 2KB write. The gate already has
    /// the grow and shrink cases that will hold it honest.
    /// </remarks>
    /// <summary>
    /// Rewrites an ASF file's Header Object with new metadata, moving the media but not reindexing.
    /// </summary>
    /// <remarks>
    /// THE DATA OBJECT MOVES, AND THAT IS SAFE HERE IN A WAY IT IS NOT FOR MP4. Changing the tags
    /// changes the Header Object's size, so everything after it shifts - and ASF's indexes survive
    /// that because they address PACKETS, not bytes: asf_write_index writes packet_number and
    /// packet_count (asfenc.c:1074) and nothing else. There is no stco here to rewrite, which is
    /// why this needs no equivalent of the MP4 writer's refusal.
    ///
    /// TWO FIELDS DESCRIBE THE FILE AND BOTH HAVE TO BE CORRECTED. The Header Object states its own
    /// size and its child count, and the File Properties object states the TOTAL FILE SIZE at
    /// offset 40 - after put_header's 24 bytes and the 16-byte File ID (asfenc.c:441-444). ffmpeg
    /// updates the same field for the same reason, by rewriting the whole header once it knows how
    /// long the file turned out to be.
    ///
    /// THE CHILD ORDER IS PRESERVED EXACTLY, because ASF does not fix one and real files disagree.
    /// Measured over the files to hand: one has Content Description LAST of eleven children,
    /// another has Extended Content Description FIRST, and a third has them adjacent at the front.
    /// Rewriting them into a canonical order would be a change no reader asked for, so a replaced
    /// object goes back exactly where the old one was and a new one is appended.
    ///
    /// NO REAL FILE HAD A PADDING OBJECT, which is worth recording because ASF defines one for
    /// precisely this purpose and the obvious design would have absorbed the delta into it. None of
    /// the three files measured has one, so the in-place trick the MP4 writer plays with a free
    /// atom has nothing to work with here and the header is rebuilt instead.
    ///
    /// WHAT THIS DOES NOT TOUCH: the Header Extension's nested Metadata and Metadata Library
    /// objects, which can also carry tags and which ffmpeg's writer does not produce. A file whose
    /// title lives there as well keeps that copy, and the gate asserts which one a reader then
    /// believes rather than leaving it to chance.
    /// </remarks>
    private static TagWriteResult WriteAsf(string filePath, MediaMetadata tags,
                                           TagWriteOptions options)
    {
        byte[] original = File.ReadAllBytes(filePath);
        List<byte[]> children = AsfChildren(original, out long oldHeaderBytes);
        Dictionary<string, string> canonical = ToCanonical(tags);

        // Built before anything is written, so a failure leaves the file alone.
        byte[] contentDescription = AsfTagWriter.BuildContentDescription(
            new AsfTagWriter.ContentDescription(
                Title: tags.Title,
                Author: tags.Artist,
                Copyright: tags.Copyright,

                // EMPTY, AS FFMPEG LEAVES IT. ff_metadata_conv renames `comment` to `Description`
                // before asf_write_header1 looks for it, so ffmpeg's own description slot is always
                // empty and the comment travels in the extended object instead. Filling it here
                // would produce a file ffmpeg would not write, and put a comment in two places that
                // can then disagree.
                Description: null,
                Rating: null));

        // THE RATING ASF ACTUALLY CARRIES, which is the one descriptor here that is not a string.
        // Written in the mechanism given and converted from nothing, exactly as the MP4 Xtra atom
        // writes the same field - see XtraAtomForRating. A rating in any other mechanism stays in
        // MediaMetadata.Ratings, readable and preserved and not reinterpreted into a scale it never
        // had.
        var asfDwords = new List<KeyValuePair<string, uint>>();
        TrackRating? asfRating = tags.Ratings.Find(
            r => r.Mechanism == RatingMechanism.WindowsSharedUserRating);

        if (asfRating is not null)
        {
            if (!uint.TryParse(asfRating.RawValue, NumberStyles.None, CultureInfo.InvariantCulture,
                               out uint stars))
            {
                throw new ArgumentException(
                    $"A Windows shared user rating is a whole number and this one reads "
                    + $"'{asfRating.RawValue}'. It is written into ASF's 32-bit integer type, so "
                    + "there is no form of it that could carry that text. The file has not been "
                    + "modified.", nameof(tags));
            }

            asfDwords.Add(new KeyValuePair<string, uint>(
                AsfTagWriter.SharedUserRatingName, stars));

            // And it must not ALSO go out as a string: a caller that read the file first has the
            // same name sitting in CustomTags, which would otherwise produce two descriptors of
            // the same name and let a reader pick either.
            canonical.Remove(AsfTagWriter.SharedUserRatingName);
        }

        List<PreparedPicture> asfPictures = PreparePictures(tags, AsfPictures, options);
        bool picturesGo = asfPictures.Count > 0 || options.Pictures == PicturePolicy.Remove;

        AddLyrics(canonical, tags);

        Dictionary<string, string> before = FieldsOf(filePath, rated: false);
        var entries = new List<AsfDescriptor>();

        foreach (byte[] child in children)
        {
            if (child.AsSpan(0, 16).SequenceEqual(AsfExtendedContentGuid))
                entries.AddRange(AsfTagWriter.ReadDescriptors(child));
        }

        // The two descriptors decided above and below rather than by their value.
        entries.RemoveAll(e => (e.Name == "WM/Picture" && picturesGo)
                            || (e.Name == AsfTagWriter.SharedUserRatingName && asfRating is not null));

        // What ffmpeg writes in this object beside the Content Description, and the comment,
        // which that object is about to stop holding.
        List<AsfDescriptor> descriptors = TagCarry.Merge(
            entries, e => AsfTagWriter.FieldOf(e.Name), before, canonical,
            (field, value, old) => AsfTagWriter.Descriptor(
                old?.Name ?? (field == "lyrics" ? "WM/Lyrics" : AsfTagWriter.ToAsfName(field)), value),
            restate: field => field is "title" or "artist" or "copyright" or "comment");

        if (asfDwords.Count > 0)
            descriptors.AddRange(AsfTagWriter.ReadDescriptors(
                AsfTagWriter.BuildExtendedContentDescription([], asfDwords)));

        ReplaceOrAppend(children, AsfCommentGuid, contentDescription);
        ReplaceOrAppend(children, AsfExtendedContentGuid,
                        AsfTagWriter.BuildExtendedContentDescription(descriptors));

        // ---- the pictures, which live in the Metadata Object rather than beside the text -------
        //
        // Its value lengths are 32-bit where the extended content description's are 16-bit, so
        // this is the only one of the two that can hold a real cover without it being scaled down
        // to satisfy an artefact of the chosen object. ffmpeg reads byte arrays from both through
        // the same path.
        bool asfCallerSupplied = tags.Pictures.Count > 0 || tags.AlbumArt is { Length: > 0 };

        if (picturesGo)
        {
            int existing = children.FindIndex(
                c => c.Length >= 16 && c.AsSpan(0, 16).SequenceEqual(AsfMetadataGuid));

            // Everything in the old object that is NOT a picture, kept verbatim. AspectRatioX and
            // AspectRatioY live here and ffmpeg reads them from exactly this object.
            List<byte[]> keep = existing >= 0
                ? AsfTagWriter.MetadataDescriptorsExcept(children[existing], "WM/Picture")
                : [];

            var values = new List<KeyValuePair<string, byte[]>>(asfPictures.Count);

            foreach (PreparedPicture picture in asfPictures)
                values.Add(new KeyValuePair<string, byte[]>(
                    "WM/Picture", AsfTagWriter.BuildPictureValue(picture)));

            byte[] metadata = AsfTagWriter.BuildMetadataObject(values, keep);

            // An object with no descriptors left is REMOVED rather than written empty: a
            // zero-length child would still be counted in the header's object count, which
            // declares more objects than the bytes contain.
            if (existing >= 0 && metadata.Length == 0)
                children.RemoveAt(existing);
            else if (existing >= 0)
                children[existing] = metadata;
            else if (metadata.Length > 0)
                children.Add(metadata);
        }
        else if (!asfCallerSupplied)
        {
            // Silence: the existing Metadata Object, pictures and all, is left exactly as it is.
        }

        return CommitAsf(filePath, original, oldHeaderBytes, children, options);
    }

    /// <summary>The objects of an ASF file's header, in order, each as its own bytes.</summary>
    private static List<byte[]> AsfChildren(byte[] original, out long oldHeaderBytes)
    {
        if (original.Length < AsfHeaderObjectBytes
            || !original.AsSpan(0, 16).SequenceEqual(AsfHeaderGuid))
        {
            throw new InvalidDataException(
                "This file does not begin with an ASF Header Object, so there is no header to " +
                "rewrite. Every offset below is read from a fixed position relative to byte zero, " +
                "so there is no search here that could lock onto the same GUID occurring inside " +
                "media data - but that also means a file whose header is anywhere else cannot be " +
                "rewritten, and saying so is better than producing a file built on a bad guess.");
        }

        oldHeaderBytes = (long)BinaryPrimitives.ReadUInt64LittleEndian(original.AsSpan(16, 8));
        uint childCount = BinaryPrimitives.ReadUInt32LittleEndian(original.AsSpan(24, 4));

        if (oldHeaderBytes < AsfHeaderObjectBytes || oldHeaderBytes > original.Length)
        {
            throw new InvalidDataException(
                $"The Header Object declares {oldHeaderBytes} bytes in a {original.Length} byte " +
                "file.");
        }

        // The children, in order, each as its own bytes.
        var children = new List<byte[]>();
        int at = AsfHeaderObjectBytes;

        for (uint i = 0; i < childCount; i++)
        {
            if (at + 24 > oldHeaderBytes)
                break;

            long size = (long)BinaryPrimitives.ReadUInt64LittleEndian(original.AsSpan(at + 16, 8));
            if (size < 24 || at + size > oldHeaderBytes)
            {
                throw new InvalidDataException(
                    $"An ASF object at offset {at} declares {size} bytes, which does not fit the " +
                    "header. Refusing rather than writing a file built on a bad walk.");
            }

            children.Add(original.AsSpan(at, (int)size).ToArray());
            at += (int)size;
        }

        return children;
    }

    /// <summary>Puts a new header in front of the media, which moves as it is.</summary>
    private static TagWriteResult CommitAsf(string filePath, byte[] original, long oldHeaderBytes,
                                            List<byte[]> children, TagWriteOptions options)
    {
        long newHeaderBytes = AsfHeaderObjectBytes;
        foreach (byte[] child in children)
            newHeaderBytes += child.Length;

        long newFileBytes = newHeaderBytes + (original.Length - oldHeaderBytes);

        // File Properties carries the total file size, which has just changed.
        foreach (byte[] child in children)
        {
            if (child.Length >= AsfFileSizeOffset + 8
                && child.AsSpan(0, 16).SequenceEqual(AsfFilePropertiesGuid))
            {
                BinaryPrimitives.WriteUInt64LittleEndian(
                    child.AsSpan(AsfFileSizeOffset, 8), (ulong)newFileBytes);
            }
        }

        string temporary = filePath + ".mktmp";

        try
        {
            using (FileStream destination = File.Create(temporary))
            {
                byte[] header = new byte[AsfHeaderObjectBytes];
                AsfHeaderGuid.CopyTo(header);
                BinaryPrimitives.WriteUInt64LittleEndian(
                    header.AsSpan(16, 8), (ulong)newHeaderBytes);
                BinaryPrimitives.WriteUInt32LittleEndian(
                    header.AsSpan(24, 4), (uint)children.Count);

                // The two bytes after the count are reserved, and one of them is required to be 2.
                // Copied from the original rather than assumed.
                header[28] = original[28];
                header[29] = original[29];
                destination.Write(header);

                foreach (byte[] child in children)
                    destination.Write(child);

                // Everything after the old header - the Data Object and any indexes - verbatim.
                destination.Write(original.AsSpan((int)oldHeaderBytes));

                destination.Flush(flushToDisk: true);
            }

            FileCommit.Replace(filePath, temporary, options.BeforeCommit);
        }
        catch
        {
            TemporaryFile.TryDelete(temporary);

            throw;
        }

        return new TagWriteResult(
            WroteInPlace: false,
            BytesWritten: newHeaderBytes,
            FileLength: new FileInfo(filePath).Length);
    }

    /// <summary>
    /// Replaces the first object with this GUID, keeping its position, or appends a new one.
    /// </summary>
    /// <remarks>
    /// Keeping the position matters because ASF fixes no child order and real files disagree about
    /// it, so a replacement that moved the object would be rewriting something the file chose.
    /// </remarks>
    private static void ReplaceOrAppend(List<byte[]> children, ReadOnlySpan<byte> guid,
                                        byte[] replacement)
    {
        for (int i = 0; i < children.Count; i++)
        {
            if (children[i].Length >= 16 && children[i].AsSpan(0, 16).SequenceEqual(guid))
            {
                children[i] = replacement;
                return;
            }
        }

        children.Add(replacement);
    }

    private const int AsfHeaderObjectBytes = 30;   // GUID, size, child count, two reserved
    private const int AsfFileSizeOffset = 40;      // 24 of object header, 16 of File ID

    private static ReadOnlySpan<byte> AsfHeaderGuid =>
    [
        0x30, 0x26, 0xB2, 0x75, 0x8E, 0x66, 0xCF, 0x11,
        0xA6, 0xD9, 0x00, 0xAA, 0x00, 0x62, 0xCE, 0x6C,
    ];

    private static ReadOnlySpan<byte> AsfCommentGuid =>
    [
        0x33, 0x26, 0xB2, 0x75, 0x8E, 0x66, 0xCF, 0x11,
        0xA6, 0xD9, 0x00, 0xAA, 0x00, 0x62, 0xCE, 0x6C,
    ];

    /// <summary>ff_asf_metadata_header (asf_tags.c:102): the Metadata Object.</summary>
    private static ReadOnlySpan<byte> AsfMetadataGuid =>
    [
        0xea, 0xcb, 0xf8, 0xc5, 0xaf, 0x5b, 0x77, 0x48,
        0x84, 0x67, 0xaa, 0x8c, 0x44, 0xfa, 0x4c, 0xca,
    ];

    private static ReadOnlySpan<byte> AsfExtendedContentGuid =>
    [
        0x40, 0xA4, 0xD0, 0xD2, 0x07, 0xE3, 0xD2, 0x11,
        0x97, 0xF0, 0x00, 0xA0, 0xC9, 0x5E, 0xA8, 0x50,
    ];

    private static ReadOnlySpan<byte> AsfFilePropertiesGuid =>
    [
        0xA1, 0xDC, 0xAB, 0x8C, 0x47, 0xA9, 0xCF, 0x11,
        0x8E, 0xE4, 0x00, 0xC0, 0x0C, 0x20, 0x53, 0x65,
    ];

    /// <summary>
    /// Writes an APE tag onto an existing file, replacing any APE tag already there.
    /// </summary>
    /// <remarks>
    /// A SEPARATE ENTRY POINT, AND DELIBERATELY NOT PART OF WriteToFile's DISPATCH. An APE tag is
    /// not "the tag mechanism for this extension" - it coexists with whatever is. The case that
    /// matters here is an MP3 whose titles live in ID3v2 and ID3v1 while MP3Gain keeps
    /// MP3GAIN_UNDO, MP3GAIN_MINMAX and REPLAYGAIN_TRACK_GAIN in an APE tag beside them; 6,216
    /// files in the user's library are in exactly that state, and Stage 5b's destructive levelling
    /// writes those same fields. Folding this into the extension switch would have meant choosing
    /// between an MP3's ID3 tags and its APE tag, which is not a choice the format asks anyone to
    /// make.
    ///
    /// WHERE THE TAG GOES, from a read-only scan of the library rather than from the specification
    /// alone: before any Lyrics3v2 tag and before any ID3v1 tag. 6,470 of 6,537 APE-tagged files
    /// are [audio][APE][ID3v1], 48 are [audio][APE][Lyrics3v2][ID3v1], and 19 are [audio][APE].
    /// ffmpeg would prefer it last - ff_ape_parse_tag seeks to exactly file_size - 32 and never
    /// steps over an ID3v1 tag, so it finds 19 of those 6,537 - but ffmpeg's MP3 demuxer never
    /// calls that function at all, and writing where ffmpeg could see it would put the tag where
    /// no other program looks.
    ///
    /// WHAT IS PRESERVED BYTE FOR BYTE: the audio, and everything that followed the old APE tag.
    /// The second half is the part that is easy to lose - truncating at the old tag's start and
    /// appending would discard the Lyrics3v2 and ID3v1 tags of the 48 files that have all three.
    /// </remarks>
    /// <param name="filePath">An existing file to tag.</param>
    /// <param name="fields">
    /// The items, in the order they are to be written. An EMPTY set removes the APE tag rather
    /// than writing an empty one, which is ffmpeg's `if (!count)` behaviour carried through to the
    /// file: a 64-byte tag holding nothing reports the file as tagged-with-nothing to every reader
    /// that finds it, which is not the same as untagged.
    /// </param>
    /// <remarks>
    /// <b>THIS CALL REPLACES THE TAG. It does not merge into it, and that is deliberate.</b> The
    /// items written are exactly the items passed, so anything the old tag held and this call does
    /// not name is GONE - including cover art, which lives in a binary item this signature cannot
    /// even express. An empty set removes the tag outright. That is ffmpeg's
    /// <c>ff_ape_write_tag</c> behaviour and it is what a caller writing a known, complete item set
    /// wants.
    ///
    /// <b>For editing a tag rather than replacing one, use <see cref="UpdateApeTag"/>,</b> which
    /// carries every item it was not asked about - binary items included - and takes pictures. A
    /// caller who means "set the rating" and reaches for this method instead will destroy the
    /// file's cover, which is not a hypothetical: it is what happened, and
    /// <see cref="UpdateApeTag"/> exists because of it.
    /// </remarks>
    public static TagWriteResult WriteApeTag(
        string filePath, IEnumerable<KeyValuePair<string, string>> fields,
        Action<TagCommit>? beforeCommit = null)
        => WriteApeItems(filePath, ApeTextItems(fields), beforeCommit);

    /// <summary>
    /// Edits a file's APE tag: the named items change, everything else is carried byte for byte.
    /// </summary>
    /// <param name="fields">
    /// The items to set. An item the caller does not name is kept; an item set to an EMPTY value is
    /// removed, because clearing a field is a thing a caller means to do.
    /// </param>
    /// <param name="pictures">
    /// The pictures to write, or null to leave the file's own art alone - which is the default,
    /// because a caller editing a rating has said nothing about the cover. An EMPTY list is not the
    /// same as null: it means "no pictures", and removes the art.
    /// </param>
    /// <param name="beforeCommit">As <see cref="TagWriteOptions.BeforeCommit"/>.</param>
    /// <remarks>
    /// <b>This is the safe counterpart to <see cref="WriteApeTag"/>,</b> and the difference between
    /// them is the whole of a defect this project shipped: writing one item through that method
    /// deleted every other item in the tag, cover art included. Both are kept because both are real
    /// operations - "write exactly this tag" has ffmpeg's behaviour and a byte-for-byte reference
    /// behind it, while "change this field" is what a tag editor actually does - but only one of
    /// them is safe to reach for by default, and it is this one.
    ///
    /// <b>APE states a picture's type in its item KEY</b> and nowhere else, so a front cover is an
    /// item named <c>Cover Art (Front)</c>. There is no type byte and no description field, which
    /// is why an <see cref="EmbeddedPicture.Description"/> cannot be written here and is dropped
    /// rather than smuggled somewhere no reader would look for it.
    ///
    /// <b>The filename inside a binary item is part of the contract, not a label.</b> ffmpeg
    /// decides whether a binary field is an image by asking <c>ff_guess_image2_codec</c> about that
    /// name, so an item whose filename has no image extension is one no other reader will treat as
    /// art. It is derived from the picture's MIME type rather than chosen.
    /// </remarks>
    public static TagWriteResult UpdateApeTag(
        string filePath, IEnumerable<KeyValuePair<string, string>> fields,
        IReadOnlyList<EmbeddedPicture>? pictures = null,
        Action<TagCommit>? beforeCommit = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(filePath);
        ArgumentNullException.ThrowIfNull(fields);

        if (!File.Exists(filePath))
            throw new FileNotFoundException(
                "TagWriter writes tags onto a file that already exists; it does not create one.",
                filePath);

        return WriteApeItems(filePath, ApeItemsToWrite(filePath, fields, pictures), beforeCommit);
    }

    /// <summary>Each pair as a text item, which is all <see cref="WriteApeTag"/> can write.</summary>
    private static List<ApeItem> ApeTextItems(IEnumerable<KeyValuePair<string, string>> fields)
    {
        var items = new List<ApeItem>();

        foreach ((string key, string value) in fields)
            items.Add(ApeItem.Text(key, value ?? string.Empty));

        return items;
    }

    /// <summary>The file surgery both APE entry points share, once the items are decided.</summary>
    private static TagWriteResult WriteApeItems(string filePath, List<ApeItem> items,
                                                Action<TagCommit>? beforeCommit)
    {
        ArgumentException.ThrowIfNullOrEmpty(filePath);

        if (!File.Exists(filePath))
            throw new FileNotFoundException(
                "TagWriter writes tags onto a file that already exists; it does not create one.",
                filePath);

        // Built before anything is opened for writing, so a failure to encode leaves the file
        // untouched - the same order of operations the ID3v2 path uses and for the same reason.
        byte[] tag = ApeTagWriter.BuildTagFromItems(items);

        TrailingTags trailing;
        long fileLength;

        using (FileStream probe = File.OpenRead(filePath))
        {
            fileLength = probe.Length;
            trailing = TrailingTags.Locate(probe);
        }

        // Everything after the old APE tag, or - when there was none - everything after the audio,
        // which is any Lyrics3v2 and ID3v1 tags the file carries. Either way the new tag goes in
        // front of it.
        long keepFrom = trailing.Ape is { } old ? old.Start + old.Length : trailing.AudioEnd;
        long keepLength = fileLength - keepFrom;

        string temporary = filePath + ".mktmp";

        try
        {
            using (FileStream source = File.OpenRead(filePath))
            using (FileStream destination = File.Create(temporary))
            {
                // The audio, unchanged and unparsed - which is why a gate can demand an exact md5
                // of it rather than a close one.
                CopyExactly(source, destination, trailing.AudioEnd);

                destination.Write(tag);

                // And whatever trailed the old tag, verbatim. Seeking rather than continuing,
                // because the old APE tag sits between the two and must not be carried over.
                if (keepLength > 0)
                {
                    source.Position = keepFrom;
                    CopyExactly(source, destination, keepLength);
                }

                destination.Flush(flushToDisk: true);
            }

            FileCommit.Replace(filePath, temporary, beforeCommit);
        }
        catch
        {
            // A failed write must not leave the half-built file beside the original, where the
            // next attempt would find it.
            TemporaryFile.TryDelete(temporary);

            throw;
        }

        return new TagWriteResult(
            WroteInPlace: false,
            BytesWritten: tag.Length,
            FileLength: new FileInfo(filePath).Length);
    }

    /// <summary>
    /// The items an APE rewrite goes out with: the caller's, plus everything it did not mention.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>THE DEFECT THIS FIXES WAS SILENT DATA LOSS.</b> <c>WriteApeTag</c> replaced the whole tag
    /// with exactly the fields it was passed, so writing one item to a file that carried
    /// <c>Cover Art (Front)</c> left a tag holding one item and destroyed the picture. It was
    /// reachable through the only call this project offers for writing an APE tag, and it was the
    /// call recommended to a consumer for writing a rating. <c>WriteToFile</c> on <c>.ape</c>,
    /// <c>.wv</c> and <c>.tta</c> throws rather than dispatching, so that path was never exposed -
    /// which is the only reason this was a latent defect rather than a live one.
    /// </para>
    /// <para>
    /// <b>The rule is the one every other writer here follows.</b> An item the caller named is
    /// rewritten; an item the caller did not name is carried BYTE FOR BYTE, flags included; an item
    /// the caller set to empty is dropped, because clearing a field is a thing a caller means to do.
    /// Carried items keep their original position and new ones are appended, so a file's item order
    /// survives an edit - APE attaches no meaning to order, but a diff of two tags does.
    /// </para>
    /// <para>
    /// <b>Why the carry has to work on raw bytes.</b> The decoded view cannot round-trip: a binary
    /// item's payload is not in it at all, and a value that was not valid UTF-8 came back through
    /// U+FFFD, so rewriting from decoded strings would corrupt it. <see cref="ApeTags.Items"/> holds
    /// each item as the file stores it, which is what makes "unchanged" mean unchanged.
    /// </para>
    /// <para>
    /// <b>And an item this cannot account for is a refusal, not a silent drop.</b> If the tag reads
    /// back fewer items than its own footer counted, the carry would quietly lose the remainder, so
    /// the write refuses instead and says so. A tag writer that loses a field is the worst failure
    /// available to it, and the whole reason this method exists is that it once did.
    /// </para>
    /// </remarks>
    private static List<ApeItem> ApeItemsToWrite(
        string filePath, IEnumerable<KeyValuePair<string, string>> fields,
        IReadOnlyList<EmbeddedPicture>? pictures)
    {
        // What the caller is saying something about. Case-insensitive, because APE keys are
        // conventionally title-case while a caller may well pass "title".
        var named = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();

        foreach ((string key, string value) in fields)
        {
            if (string.IsNullOrEmpty(key))
                continue;

            if (!named.ContainsKey(key))
                order.Add(key);

            named[key] = value ?? string.Empty;
        }

        ApeTags? existing = ReadApeItems(filePath);
        var items = new List<ApeItem>();
        var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (existing is not null)
        {
            foreach (ApeItem item in existing.Items)
            {
                // A picture item, when the caller has supplied pictures, is being replaced - so it
                // is dropped here and the new ones are appended below. "Supplied pictures" includes
                // an empty list, which is how a caller removes the art; null means they said
                // nothing and the file's own art is carried like any other item.
                if (pictures is not null && IsApePictureItem(item))
                    continue;

                // A BINARY ITEM IS NEVER REPLACED BY A TEXT FIELD OF THE SAME NAME, and this is
                // not a nicety - without it the carry destroys the very thing it exists to keep.
                // The reader puts a binary item's FILENAME into the tag dictionary under the item's
                // own key, which is what ffmpeg does too (it becomes the attachment stream's
                // title). So a read-modify-write hands back "Cover Art (Front)" = "cover.jpg" as an
                // ordinary field, the loop below sees the key as one the caller named, and a
                // 200 KB picture is replaced by the nine-byte string naming it. Measured, not
                // feared: this is what the ape-art carry row failed on.
                //
                // The payload is reachable only through MediaMetadata.Pictures, so a picture is
                // changed by supplying pictures - the branch above - and by nothing else.
                if (item.IsBinary)
                {
                    items.Add(item);
                    written.Add(item.Key);
                    continue;
                }

                if (named.TryGetValue(item.Key, out string? replacement))
                {
                    // Named by the caller: rewritten, or dropped if cleared. One that already says
                    // this is left alone, because the reader stops at the first of a list of
                    // values and the rest of the list is only in the item.
                    if (existing.Tags.GetValueOrDefault(item.Key) == replacement)
                        items.Add(item);
                    else if (replacement.Length > 0)
                        items.Add(ApeItem.Text(item.Key, replacement));

                    written.Add(item.Key);
                    continue;
                }

                // Not mentioned: carried exactly, whatever it holds.
                items.Add(item);
            }
        }

        // The caller's items that the file did not already have, in the order they were given.
        foreach (string key in order)
        {
            if (written.Contains(key))
                continue;

            string value = named[key];

            if (value.Length > 0)
                items.Add(ApeItem.Text(key, value));
        }

        if (pictures is not null)
        {
            foreach (EmbeddedPicture picture in pictures)
                items.Add(ApePictureItem(picture));
        }

        return items;
    }

    /// <summary>
    /// Replaces the tags of a file whose NATIVE mechanism is an APE tag: WavPack, Monkey's Audio
    /// and TTA.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The keys go out as this project's canonical names, lower case, and that is ffmpeg's
    /// behaviour rather than a shortcut.</b> <c>apetag.c</c> has no <c>AVMetadataConv</c> in either
    /// direction - <c>ff_ape_write_tag</c> writes an AVDictionary's keys verbatim and
    /// <c>ape_tag_read_field</c> reads them verbatim - so there is no table to apply and no
    /// "correct" spelling to apply it to. Writing <c>title</c> where a tagger would write
    /// <c>Title</c> costs nothing: the specification makes APE keys case-insensitive, our reader's
    /// dictionary is <see cref="StringComparer.OrdinalIgnoreCase"/>, and ffmpeg compares the same
    /// way.
    /// </para>
    /// <para>
    /// <b>Pictures are passed explicitly, including when there are none.</b> A caller who supplied
    /// no pictures and did not ask for removal has said nothing about the art, so null goes down and
    /// the existing items are carried; <see cref="PicturePolicy.Remove"/> sends an empty list, which
    /// means "no pictures" and drops them. The distinction is the whole of the difference between
    /// editing a title and deleting a cover.
    /// </para>
    /// <para>
    /// <b>There is no in-place path and no reference output.</b> An APE tag sits at the end of the
    /// file, so a longer one does not move the audio - but ffmpeg has no APE tag editor to compare
    /// against, and the tag is rebuilt rather than patched because the carry has to re-emit every
    /// item anyway.
    /// </para>
    /// </remarks>
    private static TagWriteResult WriteApe(string filePath, MediaMetadata tags,
                                           TagWriteOptions options)
    {
        Dictionary<string, string> canonical = ToCanonical(tags);

        // THE WRITE HALF OF THE "Album Artist" RULE, and without it the read half duplicates the
        // field. A file that already spells the album artist the foreign way gets the new value
        // back under THAT key: the reader translated it to album_artist, so writing the canonical
        // name while the carry kept the original item would leave the album artist stated twice,
        // under two spellings, in one tag. The same rule ToCanonical already follows for the sort
        // fields and BPM - the file decides the name - applied to APE's one foreign spelling.
        List<string> existingKeys = ApeExistingKeys(filePath);

        AddLyrics(canonical, tags);

        // The year is a field, and this is the item it was read from. Left in, the old value
        // would be written after the new one and under the same name.
        canonical.Remove(ApeKeyConversion.YearKey);
        ClearApeFields(filePath, canonical);

        foreach (string canonicalKey in canonical.Keys.ToList())
        {
            List<string> names = ApeKeyConversion.NamesToWrite(canonicalKey, existingKeys);

            // Nothing to do when the file already uses the canonical spelling and only that.
            if (names.Count == 1
                && string.Equals(names[0], canonicalKey, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // EVERY spelling the file uses gets the value, which is what stops one of them going
            // stale. See ApeKeyConversion.NamesToWrite: updating only the first let the other be
            // carried forward at its old value and then WIN on the next read, so the edit vanished.
            string value = canonical[canonicalKey];
            canonical.Remove(canonicalKey);

            foreach (string name in names)
                canonical[name] = value;
        }

        // A rating belongs in an APE tag under the key the mechanism spells, as it does everywhere
        // else: written back in the mechanism it arrived in, with no scale converted.
        TrackRating? rating = tags.Ratings.Find(r => r.Mechanism == RatingMechanism.ApeRating);

        if (rating is not null)
        {
            if (string.IsNullOrEmpty(rating.RawValue))
            {
                throw new ArgumentException(
                    "An ApeRating with no value cannot be written: an APE item holding an empty " +
                    "string is a field every reader reports as present and blank, which is not " +
                    "the same as a file with no rating.",
                    nameof(tags));
            }

            canonical["RATING"] = rating.RawValue;
        }

        // Prepared before the file is opened, as everywhere else: a conversion or a refusal must
        // leave it untouched.
        List<PreparedPicture> prepared = PreparePictures(tags, FlacPictures, options);

        List<EmbeddedPicture>? pictures = null;

        if (prepared.Count > 0)
        {
            pictures = [];

            foreach (PreparedPicture picture in prepared)
            {
                pictures.Add(new EmbeddedPicture
                {
                    Type = picture.Type,
                    MimeType = picture.MimeType,
                    Description = picture.Description,
                    Data = picture.Data,
                });
            }
        }
        else if (options.Pictures == PicturePolicy.Remove)
        {
            pictures = [];
        }

        return UpdateApeTag(filePath, canonical, pictures, options.BeforeCommit);
    }

    /// <summary>
    /// Adds an empty value for every field the file states and the caller has blanked, which is how
    /// <see cref="UpdateApeTag"/> is told to remove an item.
    /// </summary>
    /// <remarks>
    /// An APE write carries every item it is not told about, and a blanked field is one it was not
    /// told about: it is simply missing from the names. So the file is read the way the caller read
    /// it, and a field that is there now and not in what they gave back is one they cleared. ONLY
    /// FIELDS. An item with no field of its own stays unless <see cref="UpdateApeTag"/> is asked to
    /// remove it, because MP3Gain's undo record and a cue sheet are among them.
    /// </remarks>
    private static void ClearApeFields(string filePath, Dictionary<string, string> canonical)
    {
        using FileStream stream = File.OpenRead(filePath);

        if (!ApeTag.TryRead(stream, out ApeTags ape, stepOverTrailingTags: true))
            return;

        var now = new MediaMetadata();
        CanonicalTags.Apply(ApeKeyConversion.Rename(ape.Tags), now);

        Dictionary<string, string> before = ToCanonical(now);
        AddLyrics(before, now);

        foreach (string key in before.Keys)
        {
            bool isField = !now.CustomTags.ContainsKey(key) || CanonicalTags.IsPromotedKey(key);

            if (isField && !canonical.ContainsKey(key))
                canonical[key] = string.Empty;
        }
    }

    /// <summary>The keys of the file's existing APE items, or none when it has no APE tag.</summary>
    /// <remarks>
    /// Read with the same <c>stepOverTrailingTags</c> as the writer uses, so it looks where this
    /// writer puts the tag. A file with no APE tag gives an empty list and every field is then
    /// written under its canonical name, which is what a new tag should carry.
    /// </remarks>
    private static List<string> ApeExistingKeys(string filePath)
    {
        using FileStream stream = File.OpenRead(filePath);

        if (!ApeTag.TryRead(stream, out ApeTags tags, stepOverTrailingTags: true))
            return [];

        return tags.Items.ConvertAll(i => i.Key);
    }

    /// <summary>The existing APE tag's items, or null when the file has no APE tag.</summary>
    /// <remarks>
    /// A tag that reads back fewer items than its footer counted is REFUSED rather than carried
    /// from. ApeTag.TryRead breaks out of its field loop on a malformed item, exactly as the C
    /// does, which is right for reading - a partial tag is better than none - and wrong for
    /// rewriting, because the items after the break would be dropped without anybody being told.
    /// </remarks>
    private static ApeTags? ReadApeItems(string filePath)
    {
        using FileStream stream = File.OpenRead(filePath);

        // STEPPING OVER THE TRAILING TAGS, because that is where this writer puts the APE tag:
        // before any Lyrics3v2 and before any ID3v1. Reading with the default would look at exactly
        // file_size - 32, find an ID3v1 tag there on 6,470 of the user's 6,537 APE-tagged files, and
        // conclude there was no APE tag to carry - which would destroy the whole tag rather than
        // just its binary items.
        if (!ApeTag.TryRead(stream, out ApeTags tags, stepOverTrailingTags: true))
            return null;

        if (tags.Items.Count != tags.FieldsDeclared)
        {
            throw new InvalidDataException(
                $"'{filePath}' has an APE tag whose footer counts {tags.FieldsDeclared} item(s) and " +
                $"only {tags.Items.Count} could be read, so the rest cannot be carried forward. " +
                "Rewriting it would silently drop them - including any cover art - so this " +
                "refuses instead. The file is untouched.");
        }

        return tags;
    }

    /// <summary>Whether an item is cover art: binary, and named the way the convention names art.</summary>
    private static bool IsApePictureItem(ApeItem item)
        => item.IsBinary
           && item.Key.StartsWith("Cover Art", StringComparison.OrdinalIgnoreCase);

    /// <summary>One picture as the APE item that carries it.</summary>
    private static ApeItem ApePictureItem(EmbeddedPicture picture)
    {
        string mime = string.IsNullOrEmpty(picture.MimeType) ? "image/jpeg" : picture.MimeType;

        string extension = mime.ToLowerInvariant() switch
        {
            "image/png" => "png",
            "image/gif" => "gif",
            "image/bmp" => "bmp",
            "image/webp" => "webp",
            _ => "jpg",
        };

        // The key is where APE states the type, and the only place it does.
        string what = picture.Type switch
        {
            PictureType.FrontCover => "Front",
            PictureType.BackCover => "Back",
            PictureType.Artist => "Artist",
            PictureType.BandLogo => "Band",
            PictureType.Composer => "Composer",
            PictureType.Conductor => "Conductor",
            PictureType.Lyricist => "Lyricist",
            PictureType.Media => "Media",
            PictureType.LeafletPage => "Leaflet",
            PictureType.FileIcon32 => "Icon",
            PictureType.Illustration => "Illustration",
            _ => "Other",
        };

        return ApeItem.Binary($"Cover Art ({what})", $"cover.{extension}", picture.Data);
    }

    private static TagWriteResult WriteId3v2(string filePath, MediaMetadata tags,
                                             TagWriteOptions options)
    {
        long audioStart, audioEnd;
        bool hadId3v1;
        int version;
        HarvestedTag old;

        using (FileStream probe = File.OpenRead(filePath))
        {
            audioStart = Id3v2TagLength(probe);
            hadId3v1 = HasId3v1(probe);

            // THE VERSION BEFORE THE HARVEST, because a carried frame's size field and its flag
            // bits are both written for the version being produced. See TagWriteOptions.
            version = ResolveId3v2Version(probe, options);

            // The whole of the tag about to be replaced, read before anything is written. See
            // HarvestOldTag: this writer rebuilds the tag from scratch, so a frame it neither
            // writes nor carries is a frame the file no longer has, and a caller fixing a title
            // has said nothing about the other thirty frames the file may hold.
            old = HarvestOldTag(probe, version);

            // The audio ENDS before a trailing ID3v1 tag, which is the other half of knowing where
            // it begins. Copying those 128 bytes along with the audio and then appending a new
            // ID3v1 block would leave the file with two of them.
            audioEnd = hadId3v1 ? probe.Length - Id3v1Writer.TagSize : probe.Length;
        }

        Dictionary<string, string> canonical = ToCanonical(tags);

        // A PICTURE THE FILE ALREADY HAS IS CARRIED, NOT RE-EMBEDDED. The same rule as every other
        // frame here, applied to the one frame that was exempt from it. See PicturesAlreadyInTheTag
        // for the defect that made it necessary - 13 files of the user's library could not be
        // retagged AT ALL - and for what counts as the same picture.
        List<byte[]> carriedPictures =
            PicturesAlreadyInTheTag(old, tags, options, version, out List<EmbeddedPicture> toEmbed);

        // Built before anything is opened for writing, so a failure leaves the file alone - and
        // that matters more for the pictures than for the text, because a conversion can refuse.
        List<PreparedPicture> pictures = PreparePictures(toEmbed, Id3v2Pictures, options);

        // THE CALLER'S RATINGS, built before anything is opened for writing for the same reason
        // the pictures are: BuildPopmFrame refuses a rating with no byte, a negative counter or a
        // NUL in its owner, and a refusal has to happen while the file is still untouched.
        //
        // They cannot collide with the carried frames: a POPM supplied here puts "POPM" among the
        // frames the writer is emitting, which is exactly what stops the old ones being carried.
        // Only ratings whose mechanism is POPM are written - a Vorbis or MP4 rating handed to the
        // MP3 writer is not silently reinterpreted into a scale it does not belong to.
        var builtFrames = new List<byte[]>();

        foreach (TrackRating rating in tags.Ratings)
        {
            if (rating.Mechanism == RatingMechanism.Id3v2Popm)
                builtFrames.Add(BuildPopmFrame(rating, version));
        }

        // THE LYRICS, AS REAL FRAMES RATHER THAN AS A TXXX WITH A CLEVER DESCRIPTION. Built here
        // for the same reason the pictures and the ratings are: PutLanguage refuses a language
        // that is not three characters, and a refusal has to happen while the file is untouched.
        List<UnsynchronisedLyrics> unsynchronised = Id3v2UnsynchronisedLyrics(tags);

        // THE OLD TAG, RECONCILED WITH WHAT THE CALLER ASKED FOR: the frames carried forward
        // byte for byte, the values put back into the frames they came from, and the canonical
        // names removed for both of the reasons a name has to go. See ReconcileOldTag.
        List<byte[]> carriedFrames = ReconcileOldTag(old, canonical, tags, options, version,
                                                     out Dictionary<string, Id3FrameOrigin> origins);

        carriedFrames.AddRange(builtFrames);
        carriedFrames.AddRange(carriedPictures);

        byte[] tag = Id3v2Writer.BuildTag(canonical, version, pictures: pictures,
                                         verbatimFrames: carriedFrames,
                                         unsynchronisedLyrics: unsynchronised,
                                         synchronisedLyrics: tags.SynchronisedLyrics,
                                         origins: origins);

        // The trailing tag, from the SAME native ids the ID3v2 frames were built from, so the two
        // cannot disagree about what a field is called. Only when the file already had one.
        byte[]? id3v1 = hadId3v1 && options.Id3v1 == Id3v1Policy.Update
            ? Id3v1Writer.BuildTag(Id3v2Writer.NativeFrameIds(canonical, version))
            : null;

        string directory = Path.GetDirectoryName(Path.GetFullPath(filePath))
            ?? throw new InvalidOperationException(
                $"'{filePath}' has no containing directory, so there is nowhere to write the " +
                "temporary file that keeps this operation safe.");

        // Beside the original, so the move at the end is within one volume and therefore atomic
        // as far as the filesystem is concerned. A temp directory elsewhere would turn it into a
        // copy, which is the thing step 4 exists to avoid.
        string temporary = Path.Combine(directory,
            $"{Path.GetFileName(filePath)}.mediakernel-{Guid.NewGuid():N}.tmp");

        // ---- the in-place path, when the new tag fits where the old one was -----------------
        //
        // WORTH HAVING FOR A REASON THAT IS NOT MICRO-OPTIMISATION: retagging a 10-hour audiobook
        // is otherwise a 400MB read and a 400MB write to change a title. The library has 54 such
        // files and 8,959 audiobook MP3s.
        //
        // AND IT IS SAFE FOR A SPECIFIC REASON, not merely a likely one. The region written is
        // EXACTLY the old tag's length - the new frames plus zero padding out to the same total -
        // so the header's size field holds the same value it already held, and THE AUDIO'S OFFSET
        // NEVER CHANGES. The audio is not read, not moved, and not even opened for writing. A
        // crash midway therefore leaves a file whose tag may be garbled and whose audio is exactly
        // where every reader will look for it; the worst case is wrong metadata, which rewriting
        // the tag fixes, rather than a file that will not play.
        //
        // That is the whole argument for departing from write-beside-and-rename here, and it only
        // holds while the region length is unchanged - which is why the check below is on fitting
        // INSIDE the old region rather than on being smaller than it.
        // REMOVING A TRAILING ID3v1 TAG CANNOT BE DONE IN PLACE, because removal shortens the
        // file and the in-place path's entire safety argument is that it changes no length at all.
        // Found by the gate: with this missing, Id3v1Policy.Remove on a file small enough to take
        // the in-place path left the old 128 bytes exactly where they were and reported success.
        bool lengthMustChange = hadId3v1 && options.Id3v1 == Id3v1Policy.Remove;

        // `tag.Length <= audioStart` is a CHEAP EARLY-OUT AND NOT THE GUARD. The guard is the
        // region-length check below, and the sweep proved it: removing this condition leaves the
        // gate green, because a tag that does not fit produces a region longer than the old one
        // and that check rejects it. This exists so the common case of a much larger tag does not
        // build a second copy of the region before discovering it cannot be used - a reason of
        // cost, not of correctness, which is why it is written down rather than left to look
        // load-bearing.
        if (audioStart > 0 && tag.Length <= audioStart && options.AllowInPlace && !lengthMustChange)
        {
            // THE SAME PICTURES, not a fresh preparation: re-preparing would decode and re-encode
            // every image a second time, and if a conversion were ever non-deterministic the two
            // tags would differ in length and this path's whole promise - that the audio does not
            // move - would rest on a coincidence.
            byte[] region = Id3v2Writer.BuildTag(canonical, version,
                                                 paddingBytes: (int)audioStart - tag.Length
                                                               + Id3v2Writer.MinimumPadding,
                                                 pictures: pictures,
                                                 verbatimFrames: carriedFrames,
                                                 unsynchronisedLyrics: unsynchronised,
                                                 synchronisedLyrics: tags.SynchronisedLyrics,
                                                 origins: origins);

            // BuildTag clips its padding, so the result is not guaranteed to be the length asked
            // for. Checked rather than assumed: a region of the wrong length would move the audio,
            // which is the one thing this path promises not to do.
            //
            // EQUALITY RATHER THAN `<=`, and the sweep showed the difference is currently
            // unreachable: relaxing it leaves the gate green, because the padding above is
            // computed to land exactly on audioStart and only the clip could make it shorter -
            // which needs a tag near the 2^28 limit. The strict form stays because what it
            // protects is not a style preference: a region SHORTER than the old one declares a
            // smaller size in its header, so a reader would start the audio early and read the old
            // tag's tail as samples. A guard against the unreachable is worth keeping when the
            // reachable version of it corrupts a file.
            if (region.Length == audioStart)
            {
                long length = new FileInfo(filePath).Length;

                FileCommit.InPlace(filePath, options.BeforeCommit, length, length,
                                   id3v1 is null ? [(0, region)] : [(0, region), (audioEnd, id3v1)]);

                return new TagWriteResult(WroteInPlace: true,
                    BytesWritten: region.Length + (id3v1?.Length ?? 0),
                    FileLength: length);
            }
        }

        try
        {
            using (FileStream source = File.OpenRead(filePath))
            using (var destination = new FileStream(temporary, FileMode.CreateNew,
                                                    FileAccess.Write, FileShare.None))
            {
                // THE PADDED TAG, and `tag` stays unpadded on purpose: it is what the in-place
                // early-out measures against the old tag's region, and padding it would make a
                // caller who asked for a kilobyte of slack stop taking the in-place path on every
                // file whose old tag had less than that. The decision is made on the tag the file
                // needs; the padding goes on the copy that is written.
                destination.Write(options.PaddingBytes > 0
                    ? Id3v2Writer.BuildTag(canonical, version,
                                           paddingBytes: options.PaddingBytes,
                                           pictures: pictures,
                                           verbatimFrames: carriedFrames,
                                           unsynchronisedLyrics: unsynchronised,
                                           synchronisedLyrics: tags.SynchronisedLyrics,
                                           origins: origins)
                    : tag);

                source.Position = audioStart;
                CopyExactly(source, destination, audioEnd - audioStart);

                if (id3v1 is not null)
                    destination.Write(id3v1);

                // Flushed to the device before the move, not just out of our buffers: the point of
                // writing beside and renaming is that a crash leaves one intact file, and that
                // only holds if the new file's contents are really on disk first.
                destination.Flush(flushToDisk: true);
            }

            FileCommit.Replace(filePath, temporary, options.BeforeCommit);

            return new TagWriteResult(WroteInPlace: false,
                BytesWritten: new FileInfo(filePath).Length,
                FileLength: new FileInfo(filePath).Length);
        }
        catch
        {
            // The original is still untouched at every point this can be reached, so cleaning up
            // the temporary is all that is left to do - and a failure to delete it must not mask
            // the error that brought us here.
            TemporaryFile.TryDelete(temporary);

            throw;
        }
    }

    /// <summary>
    /// Replaces a FLAC file's Vorbis comment block, keeping every audio frame as it was.
    /// </summary>
    /// <remarks>
    /// The same two-path shape as the MP3 writer and for the same reasons, but the geometry is
    /// different in a way that matters. A FLAC file is "fLaC" and then a CHAIN of metadata blocks,
    /// each with a 7-bit type and a LAST-BLOCK FLAG, and the audio begins after the block whose
    /// flag is set. So "where the tag is" is not one offset but a region inside a chain, and
    /// replacing a block means maintaining that flag on whichever block ends up last.
    ///
    /// THE IN-PLACE PATH rewrites the comment block together with any PADDING blocks adjacent to
    /// it, padding the remainder back out so the region's total length is unchanged - which keeps
    /// the audio's offset fixed, exactly as for ID3v2. FLAC is unusually friendly here: the format
    /// has a padding block type whose stated purpose is to reserve room for metadata to grow, so
    /// a file written by a tagger usually has somewhere to put a longer comment.
    ///
    /// NOTE WHICH BLOCKS ARE PRESERVED. STREAMINFO must stay first and is never touched. A PICTURE
    /// block is left exactly where it is: cover art is often the largest thing in the file and
    /// moving it would mean rewriting megabytes to change a title. Anything else - SEEKTABLE,
    /// CUESHEET, APPLICATION - is copied through untouched, because a writer that drops a block it
    /// does not understand is a writer that silently discards a cue sheet.
    /// </remarks>
    /// <summary>
    /// Replaces an Ogg file's comment header, re-emitting the whole logical bitstream.
    /// </summary>
    /// <remarks>
    /// THERE IS NO IN-PLACE PATH HERE AND THERE CANNOT BE ONE, so TagWriteOptions.AllowInPlace is
    /// not consulted - which is worth saying out loud, because every other format in this file has
    /// one and the asymmetry looks like an omission. An Ogg file has no tag at a known offset: it
    /// has pages, each numbered and each checksummed over its own bytes, and a comment header that
    /// changes page count renumbers every page after it. See OggFileWriter.
    /// </remarks>
    private static TagWriteResult WriteOgg(string filePath, MediaMetadata tags,
                                           TagWriteOptions options)
    {
        Dictionary<string, string> canonical = ToCanonical(tags);

        // The same two comments a FLAC gets, for the same reason: an Ogg Vorbis or Opus stream
        // carries RATING and FMPS_RATING in exactly the block a FLAC does. See AddVorbisRatings.
        AddVorbisRatings(canonical, tags);
        AddLyrics(canonical, tags);

        OggFileWriter.Write(filePath, OggComments(filePath, canonical, tags, options),
                            options.BeforeCommit);

        long length = new FileInfo(filePath).Length;

        return new TagWriteResult(WroteInPlace: false, BytesWritten: length, FileLength: length);
    }

    /// <summary>
    /// The comment list an Ogg Vorbis or Opus file is rewritten with: the fields, then the
    /// pictures as <c>METADATA_BLOCK_PICTURE</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>A list rather than a dictionary, because the pictures need it.</b> One key, several
    /// values: a front cover and a back cover are two comments both named
    /// <c>METADATA_BLOCK_PICTURE</c>. The fields go out first and the pictures after them, which
    /// is where every encoder puts them and keeps the interesting part of a comment header
    /// readable in a hex dump.
    /// </para>
    /// <para>
    /// <b>An unchanged picture is carried as its original base64 string, not re-encoded.</b> This
    /// is the one place where "unchanged" can be honoured exactly rather than approximately: the
    /// file's own comment value is a string we already hold, so handing it straight back makes the
    /// bytes identical by construction instead of by hoping the preparer is deterministic. The
    /// FLAC path compares and then rebuilds; here there is nothing to rebuild.
    /// </para>
    /// <para>
    /// <b>And the three cases are the same three every other writer has.</b> Pictures supplied and
    /// different: they replace what the file had. Pictures supplied and identical: the same
    /// instruction as saying nothing, so the originals are carried. Nothing supplied: the
    /// originals are carried unless the policy is <see cref="PicturePolicy.Remove"/>, which drops
    /// them. Without the carry, every Ogg retag would silently strip the art - a tag edit is not
    /// an instruction to delete a cover.
    /// </para>
    /// </remarks>
    private static List<KeyValuePair<string, string>> OggComments(
        string filePath, Dictionary<string, string> canonical, MediaMetadata tags,
        TagWriteOptions options)
    {
        // The file's own picture comments, as strings, before anything is decoded from them.
        List<string> existing = [];
        var fields = new List<KeyValuePair<string, string>>();

        using (FileStream probe = File.OpenRead(filePath))
        {
            foreach ((string key, string value) in OggFileWriter.ReadComments(probe, out _))
            {
                if (string.Equals(key, VorbisCommentWriter.PictureCommentKey,
                                  StringComparison.OrdinalIgnoreCase))
                {
                    existing.Add(value);
                }
                else
                {
                    fields.Add(new KeyValuePair<string, string>(key, value));
                }
            }
        }

        // Prepared before the file is touched, as everywhere else: a conversion or a refusal must
        // leave it alone.
        List<PreparedPicture> pictures = PreparePictures(tags, FlacPictures, options);
        VorbisCommentWriter.ValidateFlacPictureSet(pictures);

        if (pictures.Count > 0 && OggPicturesUnchanged(existing, pictures))
            pictures = [];

        StoredComments comments = MergeComments(filePath, fields, canonical);

        if (pictures.Count > 0)
        {
            foreach (PreparedPicture picture in pictures)
            {
                comments.Add(new KeyValuePair<string, string>(
                    VorbisCommentWriter.PictureCommentKey,
                    VorbisCommentWriter.PictureComment(picture)));
            }
        }
        else if (options.Pictures != PicturePolicy.Remove)
        {
            foreach (string value in existing)
            {
                comments.Add(new KeyValuePair<string, string>(
                    VorbisCommentWriter.PictureCommentKey, value));
            }
        }

        return comments;
    }

    /// <summary>
    /// Whether the supplied pictures are exactly the ones the file's comments already carry.
    /// </summary>
    /// <remarks>
    /// The same question and the same answer as <see cref="FlacPicturesUnchanged"/> - identical
    /// bytes, the same type, the same description, in the same order and the same number of them -
    /// asked of base64 comment values instead of metadata blocks, and through the same reader, so
    /// the two containers cannot drift apart on what "the same picture" means. The declared MIME
    /// type is deliberately not part of it, for the reason given there.
    ///
    /// A value that will not decode counts as different rather than throwing: it is art this
    /// writer did not produce and cannot vouch for, and the honest response to being handed a
    /// replacement for it is to write the replacement.
    /// </remarks>
    private static bool OggPicturesUnchanged(List<string> existing,
                                             List<PreparedPicture> pictures)
    {
        if (existing.Count != pictures.Count)
            return false;

        for (int i = 0; i < existing.Count; i++)
        {
            byte[] body;

            try
            {
                body = Convert.FromBase64String(existing[i]);
            }
            catch (FormatException)
            {
                return false;
            }

            var parsed = new VorbisComment.VorbisTags();
            VorbisComment.FfFlacParsePicture(body, parsed);

            if (parsed.Pictures.Count != 1)
                return false;

            EmbeddedPicture was = parsed.Pictures[0];
            PreparedPicture now = pictures[i];

            if (was.Type != now.Type
                || !string.Equals(was.Description ?? "", now.Description ?? "",
                                  StringComparison.Ordinal)
                || !was.Data.AsSpan().SequenceEqual(now.Data))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Replaces a WAV's tags, in BOTH of the two mechanisms its readers consult.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Two chunks, because neither alone is the answer.</b> A WAV's native mechanism is a
    /// <c>LIST</c>/<c>INFO</c> chunk, which is what ffmpeg's muxer writes and therefore the only
    /// part of this that has a byte-for-byte reference. But INFO's chunk list has no name for an
    /// album artist, a disc number, a composer or a picture - thirty-five chunks and not one of
    /// those four - so a library that wrote INFO alone would lose exactly the fields it groups by.
    /// <c>wavdec.c</c> also reads an <c>id3 </c> chunk, so the rest goes there, in an ordinary
    /// ID3v2 tag built by the same writer an MP3 gets.
    /// </para>
    /// <para>
    /// <b>The two carry the same values wherever both can express a field, and that is a decision
    /// rather than a convenience.</b> ffmpeg reads INFO with a plain <c>av_dict_set</c> under the
    /// raw chunk name and the ID3 chunk with <c>DONT_OVERWRITE</c> inside itself, with the
    /// conversion to generic names happening afterwards - so which one wins a collision is a
    /// question about chunk order and table application order that no specification answers.
    /// Writing identical values means the question cannot be asked: whichever ffmpeg prefers, the
    /// answer is the same. A writer that put the title in one and the artist in the other would
    /// work until somebody reordered the chunks.
    /// </para>
    /// <para>
    /// <b>Placement follows ffmpeg for the INFO chunk and the format for the ID3 one.</b>
    /// <c>wav_write_header</c> emits LIST before <c>data</c>, so that is where a replacement goes
    /// - which means the audio moves, as it does for an MP3 whose tag grew. The ID3 chunk goes
    /// after the last chunk, where <c>aiffenc.c</c> puts its own and where it costs nothing to
    /// extend.
    /// </para>
    /// <para>
    /// Every other chunk is copied through verbatim, in its original order and with its original
    /// pad byte. A WAV carries <c>fmt </c>, <c>fact</c>, <c>cue </c>, <c>LIST</c>/<c>adtl</c> cue
    /// labels, a broadcast <c>bext</c> block and a peak envelope, and a writer that dropped what
    /// it did not understand is a writer that loses data - the same rule as a FLAC SEEKTABLE. Only
    /// the two chunks being replaced are removed, and a <c>LIST</c> is removed only when its form
    /// type is <c>INFO</c>: the <c>adtl</c> list holds chapter titles.
    /// </para>
    /// </remarks>
    private static TagWriteResult WriteWav(string filePath, MediaMetadata tags,
                                           TagWriteOptions options)
    {
        byte[] original = File.ReadAllBytes(filePath);

        if (original.Length < 12
            || ChunkedFileWalker.Id(original.AsSpan(0, 4)) != "RIFF"
            || ChunkedFileWalker.Id(original.AsSpan(8, 4)) != "WAVE")
        {
            throw new InvalidDataException(
                "This file does not begin with a RIFF/WAVE header, so there are no chunks to " +
                "rewrite. Refusing rather than guessing: a file whose RIFF chunk is not at byte " +
                "zero is one ffmpeg itself will not open - wav_read_header rejects it with " +
                "\"invalid start code in RIFF header\" - so there is nothing to be compatible with.");
        }

        List<ChunkedFileEntry> chunks = ChunkedFileWalker.TopLevel(original, bigEndian: false);

        int dataChunk = chunks.FindIndex(c => c.Id is "data");
        if (dataChunk < 0)
        {
            throw new InvalidDataException(
                "This WAV has no 'data' chunk, which means either that it is truncated or that " +
                "the walk went wrong. Either way the audio cannot be identified, and a rewrite " +
                "would be built on a bad walk.");
        }

        Dictionary<string, string> canonical = ToCanonical(tags);

        // Built before anything is opened for writing, so a refusal - an impossible picture, say -
        // happens while the file is still untouched.
        byte[] infoChunk = RiffInfoWriter.Build(canonical);

        List<byte[]> carriedFrames = CarriedChunkFrames(
            original, chunks, "id3 ", "ID3 ", canonical, tags, options,
            out int id3Version, out Dictionary<string, Id3FrameOrigin> origins);

        List<PreparedPicture> pictures = PreparePictures(tags, Id3v2Pictures, options);

        byte[] id3Chunk = BuildId3Chunk("id3 ", canonical, pictures, carriedFrames, origins, id3Version, tags,
                                        bigEndian: false);

        using var rebuilt = new MemoryStream(original.Length + infoChunk.Length + id3Chunk.Length);

        rebuilt.Write(original, 0, 12);

        for (int i = 0; i < chunks.Count; i++)
        {
            ChunkedFileEntry chunk = chunks[i];

            if (IsReplacedWavChunk(original, chunk))
                continue;

            if (i == dataChunk && infoChunk.Length > 0)
                rebuilt.Write(infoChunk);

            rebuilt.Write(original, chunk.Offset, chunk.TotalSize);
        }

        rebuilt.Write(id3Chunk);

        byte[] output = rebuilt.ToArray();

        // The RIFF size counts everything after its own size field, which is the whole file less
        // the eight bytes of "RIFF" and the field itself.
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(4, 4), (uint)(output.Length - 8));

        ReplaceFileAtomically(filePath, output, options);

        return new TagWriteResult(WroteInPlace: false, BytesWritten: output.Length,
                                  FileLength: output.Length);
    }

    /// <summary>
    /// Replaces an AIFF's tags, in the <c>ID3 </c> chunk ffmpeg writes and reads.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Simpler than the WAV case because there is only one mechanism worth writing.
    /// <c>aiffdec.c</c> reads an <c>ID3 </c> chunk and <c>aiffenc.c</c> writes one under
    /// <c>-write_id3v2 1</c>, carrying a whole ID3v2 tag with its APIC frames - so everything a
    /// library needs fits, and the result is byte-comparable against ffmpeg's own output.
    /// </para>
    /// <para>
    /// The chunk goes at the END of the file, which is where <c>put_id3v2_tags</c> puts it: it is
    /// called from <c>aiff_write_trailer</c> after the sound data, and the FORM size is then
    /// rewritten. The NAME, AUTH, <c>(c) </c> and ANNO chunks an AIFF can also carry are left
    /// exactly as they are rather than rewritten, because ffmpeg writes those from the same
    /// metadata at header time and a file retagged here would otherwise carry two answers; the
    /// ID3 chunk is the one both readers agree about, and <see cref="RiffAiffMetadata"/> prefers
    /// it on the way back in.
    /// </para>
    /// </remarks>
    private static TagWriteResult WriteAiff(string filePath, MediaMetadata tags,
                                            TagWriteOptions options)
    {
        byte[] original = File.ReadAllBytes(filePath);

        string form = original.Length >= 12 ? ChunkedFileWalker.Id(original.AsSpan(8, 4)) : "";

        if (original.Length < 12
            || ChunkedFileWalker.Id(original.AsSpan(0, 4)) != "FORM"
            || (form != "AIFF" && form != "AIFC"))
        {
            throw new InvalidDataException(
                "This file does not begin with a FORM/AIFF or FORM/AIFC header, so there are no " +
                "chunks to rewrite.");
        }

        List<ChunkedFileEntry> chunks = ChunkedFileWalker.TopLevel(original, bigEndian: true);

        if (!chunks.Exists(c => c.Id is "SSND"))
        {
            throw new InvalidDataException(
                "This AIFF has no 'SSND' chunk, so either it is truncated or the walk went " +
                "wrong, and a rewrite would be built on a bad walk.");
        }

        Dictionary<string, string> canonical = ToCanonical(tags);
        var asked = new Dictionary<string, string>(canonical, StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string> before = FieldsOf(filePath, rated: false);

        List<byte[]> carriedFrames = CarriedChunkFrames(
            original, chunks, "ID3 ", "id3 ", canonical, tags, options,
            out int id3Version, out Dictionary<string, Id3FrameOrigin> origins);

        List<PreparedPicture> pictures = PreparePictures(tags, Id3v2Pictures, options);

        byte[] id3Chunk = BuildId3Chunk("ID3 ", canonical, pictures, carriedFrames, origins, id3Version, tags,
                                        bigEndian: true);

        using var rebuilt = new MemoryStream(original.Length + id3Chunk.Length);

        rebuilt.Write(original, 0, 12);

        foreach (ChunkedFileEntry chunk in chunks)
        {
            if (chunk.Id is "ID3 " or "id3 ")
                continue;

            // AIFF's own text chunks come before the ID3 one and are read first, so one that
            // still said the old title would hide the new one.
            string? field = chunk.Id switch
            {
                "NAME" => "title",
                "AUTH" => "author",
                "(c) " => "copyright",
                "ANNO" => "comment",
                _ => null,
            };

            if (field is not null && before.GetValueOrDefault(field) != asked.GetValueOrDefault(field))
                continue;

            rebuilt.Write(original, chunk.Offset, chunk.TotalSize);
        }

        rebuilt.Write(id3Chunk);

        byte[] output = rebuilt.ToArray();

        BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(4, 4), (uint)(output.Length - 8));

        ReplaceFileAtomically(filePath, output, options);

        return new TagWriteResult(WroteInPlace: false, BytesWritten: output.Length,
                                  FileLength: output.Length);
    }

    /// <summary>
    /// Whether a WAV chunk is one of the two this writer replaces.
    /// </summary>
    /// <remarks>
    /// A <c>LIST</c> is replaced ONLY when its form type is <c>INFO</c>. The other list a WAV
    /// carries is <c>adtl</c>, which holds the labels <c>wavdec.c</c> turns into chapter titles,
    /// and dropping it would delete a file's chapter names as a side effect of editing its title.
    /// </remarks>
    private static bool IsReplacedWavChunk(byte[] file, ChunkedFileEntry chunk)
    {
        if (chunk.Id is "id3 " or "ID3 ")
            return true;

        if (chunk.Id is not ("LIST" or "list"))
            return false;

        return chunk.DataSize >= 4
            && ChunkedFileWalker.Id(file.AsSpan(chunk.DataOffset, 4)) is "INFO";
    }

    /// <summary>
    /// An <c>id3 </c> or <c>ID3 </c> chunk holding a whole ID3v2 tag, padded to an even length.
    /// </summary>
    /// <remarks>
    /// THE PAD BYTE IS NOT COUNTED BY THE SIZE, in both formats. <c>put_id3v2_tags</c> writes the
    /// size and then <c>if (size &amp; 1) avio_w8(pb, 0)</c>, and every reader recovers the pad
    /// from the parity of the size. Counting it would make the next chunk start one byte late -
    /// here, where the chunk is last, it would instead make the declared size run one byte past
    /// the end of the file.
    /// </remarks>
    private static byte[] BuildId3Chunk(string chunkId, Dictionary<string, string> canonical,
                                        List<PreparedPicture> pictures,
                                        List<byte[]> carriedFrames,
                                        IReadOnlyDictionary<string, Id3FrameOrigin> origins,
                                        int version, MediaMetadata tags, bool bigEndian)
    {
        // Lyrics are frames of their own here, exactly as in an MP3.
        foreach (string key in canonical.Keys.Where(IsLyricsKey).ToList())
            canonical.Remove(key);

        byte[] tag = Id3v2Writer.BuildTag(canonical, version, pictures: pictures,
                                         verbatimFrames: carriedFrames,
                                         unsynchronisedLyrics: Id3v2UnsynchronisedLyrics(tags),
                                         synchronisedLyrics: tags.SynchronisedLyrics,
                                         origins: origins);

        byte[] chunk = new byte[8 + tag.Length + (tag.Length & 1)];

        for (int i = 0; i < 4; i++)
            chunk[i] = (byte)chunkId[i];

        if (bigEndian)
            BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(4, 4), (uint)tag.Length);
        else
            BinaryPrimitives.WriteUInt32LittleEndian(chunk.AsSpan(4, 4), (uint)tag.Length);

        tag.CopyTo(chunk, 8);

        return chunk;
    }

    /// <summary>
    /// What survives of the ID3 chunk a WAV or AIFF already carried, reconciled the same way an
    /// MP3's own tag is.
    /// </summary>
    /// <remarks>
    /// THE SAME RULE AS THE MP3 PATH, because the frame that gets destroyed does not care which
    /// container it was in: a WAV's ID3 chunk holds ordinary ID3v2 frames, and rebuilding it
    /// loses whatever the writer cannot express. This used to carry APIC frames alone, so a WAV
    /// with a comment, a play count or a MusicBrainz id lost it on every write while the same
    /// file as an MP3 kept it. Both spellings of the chunk name are looked for, because
    /// <c>wavdec.c</c> accepts <c>id3 </c> and <c>ID3 </c> and a file may carry either.
    /// </remarks>
    private static List<byte[]> CarriedChunkFrames(byte[] file, List<ChunkedFileEntry> chunks,
                                                   string preferred, string alternate,
                                                   Dictionary<string, string> canonical,
                                                   MediaMetadata tags, TagWriteOptions options,
                                                   out int version,
                                                   out Dictionary<string, Id3FrameOrigin> origins)
    {
        int index = chunks.FindIndex(c => c.Id == preferred);
        if (index < 0)
            index = chunks.FindIndex(c => c.Id == alternate);

        if (index < 0)
        {
            version = options.Id3v2Version ?? 3;
            origins = new Dictionary<string, Id3FrameOrigin>(StringComparer.Ordinal);
            return [];
        }

        ChunkedFileEntry chunk = chunks[index];

        using var stream = new MemoryStream(file, chunk.DataOffset, chunk.DataSize,
                                            writable: false);

        version = ResolveId3v2Version(stream, options);

        HarvestedTag old = HarvestOldTag(stream, version);

        return ReconcileOldTag(old, canonical, tags, options, version, out origins);
    }

    /// <summary>
    /// Writes the whole file beside the original and then moves it over, so a crash cannot leave
    /// a file that is neither the old one nor the new one.
    /// </summary>
    /// <remarks>
    /// The same order of operations the ID3v2 and ASF paths spell out at length: build everything
    /// in memory first, write it to a temporary file IN THE SAME DIRECTORY so the move is within
    /// one volume and therefore atomic as far as the filesystem is concerned, flush to disk, and
    /// only then replace. A temporary directory elsewhere would turn the move into a copy, which
    /// is the one thing this exists to avoid - for a user's only copy of a recording, the window
    /// in which neither file is complete is unacceptable at any width.
    ///
    /// There is no in-place path here, and that is a statement about these two formats rather
    /// than an omission. A chunked file's tag sits among chunks whose sizes are declared by the
    /// container header, so changing one changes a length the header states; the MP3 path can
    /// write in place only because an ID3v2 tag can be padded back to exactly its old length
    /// while the audio's offset never moves. The AIFF case could be made to work that way - the
    /// chunk is last - and is not, because the saving is one file copy on a format the corpus
    /// holds none of.
    /// </remarks>
    private static void ReplaceFileAtomically(string filePath, byte[] contents,
                                              TagWriteOptions options)
        => FileCommit.ReplaceWith(filePath, contents, options.BeforeCommit);

    private static TagWriteResult WriteFlac(string filePath, MediaMetadata tags,
                                            TagWriteOptions options)
    {
        List<FlacMetadataBlock> blocks;
        long audioStart;

        using (FileStream probe = File.OpenRead(filePath))
        {
            if (!VorbisCommentWriter.TryReadBlocks(probe, out blocks, out audioStart))
                throw new InvalidDataException(
                    $"'{filePath}' does not begin with a readable FLAC metadata chain, so there is " +
                    "no comment block to replace and nothing here will guess at one.");
        }

        Dictionary<string, string> canonical = ToCanonical(tags);

        // A Vorbis comment is the one place RATING and FMPS_RATING belong, so this is where they
        // are added. See AddVorbisRatings: no scale is converted and no mechanism is reinterpreted.
        AddVorbisRatings(canonical, tags);
        AddLyrics(canonical, tags);

        // Prepared before anything is opened for writing, and before the in-place decision, since
        // a conversion or a 16 MiB refusal must leave the file untouched.
        List<PreparedPicture> pictures = PreparePictures(tags, FlacPictures, options);
        VorbisCommentWriter.ValidateFlacPictureSet(pictures);

        bool hasPictureBlocks = blocks.Exists(
            b => b.Type == VorbisCommentWriter.BlockTypePicture);

        // THE PICTURES THE FILE ALREADY HAS ARE NOT A CHANGE, so supplying exactly them is the
        // same instruction as saying nothing about pictures at all - and saying nothing is what
        // every path below already handles.
        //
        // WHY IT IS NEEDED: since the reader began reporting every PICTURE block in
        // MediaMetadata.Pictures, a plain read-modify-write arrives here carrying the file's own
        // art. Without this, `pictures.Count > 0` is true for every FLAC retag, so the in-place
        // path is never taken again and every cover is decoded and re-embedded to change a title -
        // and worse, the full rewrite KEEPS the old blocks when the pictures are not changing while
        // still writing the supplied ones below, which would leave a file with each picture twice.
        // The same question PicturesAlreadyInTheTag asks for ID3v2, with the same answer: identical
        // bytes, type and description mean nothing is changing.
        if (pictures.Count > 0 && FlacPicturesUnchanged(filePath, blocks, pictures))
            pictures = [];

        // WHETHER THE PICTURE BLOCKS ARE CHANGING AT ALL, which decides whether the in-place path
        // is even allowed. Supplying DIFFERENT pictures replaces whatever the file had, and
        // removal drops them; either way the metadata chain's shape changes and the comment region
        // alone cannot express it.
        bool picturesChanging = pictures.Count > 0
                             || (options.Pictures == PicturePolicy.Remove && hasPictureBlocks);

        var fields = new List<KeyValuePair<string, string>>();

        using (FileStream source = File.OpenRead(filePath))
        {
            foreach (FlacMetadataBlock block in blocks)
            {
                if (block.Type == VorbisCommentWriter.BlockTypeVorbisComment)
                    fields.AddRange(OggFileWriter.ParseComments(
                        ReadRange(source, block.Offset + 4, block.Offset + block.TotalLength)));
            }
        }

        // A picture kept in a comment, as an Ogg file keeps it, follows the picture blocks.
        if (pictures.Count > 0 || options.Pictures == PicturePolicy.Remove)
            fields.RemoveAll(f => f.Key.Equals(VorbisCommentWriter.PictureCommentKey,
                                               StringComparison.OrdinalIgnoreCase));

        StoredComments comments = MergeComments(filePath, fields, canonical);

        return CommitFlac(filePath, blocks, audioStart, comments, pictures, picturesChanging, options);
    }

    /// <summary>Writes a FLAC's comments, and its pictures when those change.</summary>
    private static TagWriteResult CommitFlac(string filePath, List<FlacMetadataBlock> blocks, long audioStart,
                                             StoredComments comments, List<PreparedPicture> pictures,
                                             bool picturesChanging, TagWriteOptions options)
    {
        // ---- the in-place path: the comment block plus the padding beside it ------------------
        //
        // The region is the existing comment block together with any padding blocks that touch it,
        // which is where a longer comment can go without moving anything. A file with no comment
        // block at all still has a region if it has padding - which is how an untagged FLAC gains
        // tags without a rewrite.
        //
        // NOT TAKEN WHEN THE PICTURES ARE CHANGING. This path writes the comment region and
        // nothing else, so a new picture block would simply not be written while the call reported
        // success - the silent no-op this project has a rule against. The full rewrite handles it.
        if (options.AllowInPlace && !picturesChanging)
        {
            (long start, int length, bool regionEndsMetadata) = FindFlacCommentRegion(blocks);

            if (length > 0)
            {
                byte[] comment = VorbisCommentWriter.BuildFlacCommentBlock(
                    comments, isLast: false);

                // What is left after the comment, which becomes a padding block. It needs its own
                // four-byte header, so the comment has to leave at least that much room.
                int slack = length - comment.Length;

                if (slack >= 4)
                {
                    // The LAST-BLOCK FLAG goes on whichever of the two is genuinely last, and only
                    // when this region ends the metadata chain. Getting it wrong either hides
                    // every block after the region or sends a reader into the audio looking for
                    // another block header.
                    byte[] padding = VorbisCommentWriter.BuildFlacPaddingBlock(
                        slack - 4, isLast: regionEndsMetadata);

                    long fileLength = new FileInfo(filePath).Length;

                    FileCommit.InPlace(filePath, options.BeforeCommit, fileLength, fileLength,
                                       (start, comment), (start + comment.Length, padding));

                    return new TagWriteResult(WroteInPlace: true,
                        BytesWritten: comment.Length + padding.Length,
                        FileLength: fileLength);
                }
            }
        }

        // ---- the full rewrite ------------------------------------------------------------------
        string directory = Path.GetDirectoryName(Path.GetFullPath(filePath))
            ?? throw new InvalidOperationException(
                $"'{filePath}' has no containing directory, so there is nowhere to write the " +
                "temporary file that keeps this operation safe.");

        string temporary = Path.Combine(directory,
            $"{Path.GetFileName(filePath)}.mediakernel-{Guid.NewGuid():N}.tmp");

        try
        {
            using (FileStream source = File.OpenRead(filePath))
            using (var destination = new FileStream(temporary, FileMode.CreateNew,
                                                    FileAccess.Write, FileShare.None))
            {
                destination.Write("fLaC"u8);

                // Which blocks survive, in order, with the comment replacing whatever comment and
                // padding was there. Built as a list first so the LAST one can be marked without
                // having to know in advance how many there will be.
                var keep = new List<FlacMetadataBlock>();
                foreach (FlacMetadataBlock block in blocks)
                {
                    if (block.Type is VorbisCommentWriter.BlockTypeVorbisComment
                                   or VorbisCommentWriter.BlockTypePadding)
                        continue;

                    // A PICTURE block survives only when the caller said nothing about pictures
                    // and did not ask for removal - the same rule as an APIC frame, decided in the
                    // same place. When they DID supply pictures, the old blocks go and the new
                    // ones are written below; keeping both would leave a file with two front
                    // covers and no way to say which a player should show.
                    if (block.Type == VorbisCommentWriter.BlockTypePicture && picturesChanging)
                        continue;

                    keep.Add(block);
                }

                for (int i = 0; i < keep.Count; i++)
                {
                    FlacMetadataBlock block = keep[i];

                    // The comment and the pictures go last, so nothing kept here can be the last
                    // block - the flag is rewritten rather than copied.
                    destination.Write(VorbisCommentWriter.BlockHeader(block.Type, isLast: false,
                                                                      block.Length));

                    source.Position = block.Offset + 4;
                    CopyExactly(source, destination, block.Length);
                }

                // The comment, then the pictures, then padding if it was asked for, with the
                // LAST-BLOCK FLAG on whichever of the three is genuinely last. Setting it on the
                // comment while pictures follow hides every one of them; leaving it off the final
                // block sends readers into the audio hunting for another block header.
                //
                // NOTHING IS PADDED UNLESS THE CALLER ASKS. ffmpeg's own FLAC muxer writes padding
                // only when asked, and a writer that silently grows every file it touches is a
                // writer nobody expects. But asking is worth it, and this is the path where it
                // counts: with no padding block anywhere in the chain the in-place path above
                // finds a region of length zero, so the NEXT write rewrites the whole file again,
                // and so does the one after that. For a file whose rating or play count changes
                // that is a 300MB copy per play. One padded rewrite ends it.
                bool padded = options.PaddingBytes > 0;

                destination.Write(VorbisCommentWriter.BuildFlacCommentBlock(
                    comments, isLast: pictures.Count == 0 && !padded));

                for (int i = 0; i < pictures.Count; i++)
                    destination.Write(VorbisCommentWriter.BuildFlacPictureBlock(
                        pictures[i], isLast: i == pictures.Count - 1 && !padded));

                if (padded)
                    destination.Write(VorbisCommentWriter.BuildFlacPaddingBlock(
                        options.PaddingBytes, isLast: true));

                source.Position = audioStart;
                CopyExactly(source, destination, source.Length - audioStart);

                destination.Flush(flushToDisk: true);
            }

            FileCommit.Replace(filePath, temporary, options.BeforeCommit);

            return new TagWriteResult(WroteInPlace: false,
                BytesWritten: new FileInfo(filePath).Length,
                FileLength: new FileInfo(filePath).Length);
        }
        catch
        {
            TemporaryFile.TryDelete(temporary);

            throw;
        }
    }

    /// <summary>
    /// The comment block and the padding immediately touching it, as one overwritable region.
    /// </summary>
    /// <remarks>
    /// Returns a zero length when there is nothing usable, which sends the caller to the full
    /// rewrite. The region includes padding on BOTH sides of the comment, because a tagger that
    /// shrank a comment leaves its slack as padding right beside it and a later write should be
    /// able to reclaim that rather than rewriting the file for want of bytes it already owns.
    ///
    /// THE RULE THAT MATTERS, and the one the first version of this method got wrong: the region
    /// must CONTAIN the existing comment block, or there must be no comment block at all. Anything
    /// else leaves the old comment in the file beside the new one - and the gate showed exactly
    /// what that looks like, because ffmpeg's reader does not pick one, it APPENDS duplicate keys
    /// with a semicolon. The fixture read back
    /// `title=Separated;The Old Title;The Old Title`.
    ///
    /// The first version scanned for the first RUN of comment-or-padding blocks, which on a file
    /// ordered STREAMINFO, PADDING, PICTURE, COMMENT selected the padding alone - a region that
    /// did not contain the comment it was replacing. Finding the comment first and growing
    /// outwards from it cannot make that mistake, and a padding-only region is now accepted only
    /// when the file genuinely has no comment block, which is how an untagged FLAC gains tags
    /// without a rewrite.
    ///
    /// `EndsMetadata` says whether the region runs to the end of the chain, which decides where
    /// the last-block flag belongs. It comes from the block list rather than from comparing
    /// offsets, because that is exact.
    /// </remarks>
    private static (long Start, int Length, bool EndsMetadata) FindFlacCommentRegion(
        List<FlacMetadataBlock> blocks)
    {
        int comment = blocks.FindIndex(
            b => b.Type == VorbisCommentWriter.BlockTypeVorbisComment);

        int first, last;

        if (comment >= 0)
        {
            // Grow outwards from the comment over adjacent padding only.
            first = comment;
            last = comment;

            while (first > 0 && blocks[first - 1].Type == VorbisCommentWriter.BlockTypePadding)
                first--;

            while (last + 1 < blocks.Count
                   && blocks[last + 1].Type == VorbisCommentWriter.BlockTypePadding)
                last++;
        }
        else
        {
            // No comment block at all: a run of padding will do, since there is no old comment
            // anywhere to be left behind. The first run is as good as any.
            first = blocks.FindIndex(b => b.Type == VorbisCommentWriter.BlockTypePadding);
            if (first < 0)
                return (0, 0, false);

            last = first;
            while (last + 1 < blocks.Count
                   && blocks[last + 1].Type == VorbisCommentWriter.BlockTypePadding)
                last++;
        }

        // A second comment block anywhere outside the region would be left behind, so the region
        // is refused rather than used. ffmpeg's writer never produces two, but this writer is not
        // the only thing that has ever touched the user's files.
        //
        // THESE TWO GUARDS COVER EACH OTHER, AND NEITHER IS REDUNDANT - which is worth stating
        // plainly, because "the sweep says removing this changes nothing" is exactly the argument
        // someone will use to delete one. Finding the region from the COMMENT means it always
        // contains the comment, so this loop never fires; and this loop would catch a region that
        // did not contain it even if the search went back to scanning for padding. The sweep
        // confirms both halves: removing either one alone leaves the gate green, and removing BOTH
        // reproduces the original bug exactly, duplicate comment block and all.
        //
        // One of them is the rule and the other is the proof that the rule held. Keep both.
        for (int i = 0; i < blocks.Count; i++)
        {
            if ((i < first || i > last)
                && blocks[i].Type == VorbisCommentWriter.BlockTypeVorbisComment)
                return (0, 0, false);
        }

        long start = blocks[first].Offset;
        int length = 0;
        for (int i = first; i <= last; i++)
            length += blocks[i].TotalLength;

        return (start, length, blocks[last].IsLast);
    }

    /// <summary>
    /// Replaces an MP4 file's `ilst` metadata, keeping every chunk offset valid.
    /// </summary>
    /// <remarks>
    /// THE HAZARD HERE IS NOT THE TAG, IT IS THE OFFSETS. An MP4 tag sits at the bottom of
    /// moov > udta > meta > ilst, so resizing it changes four atom lengths rather than one - and
    /// if `moov` precedes `mdat`, growing it pushes the media data later in the file, at which
    /// point every chunk offset in every track's `stco` or `co64` is wrong. A file whose offsets
    /// are wrong looks fine until it is played.
    ///
    /// So this writer does not move `mdat`. It takes one of two safe routes and refuses the rest:
    ///
    ///   MOOV IS THE LAST TOP-LEVEL ATOM - rewrite it at any size, because nothing follows it to
    ///   push. This is ffmpeg's own default layout (ftyp/free/mdat/moov).
    ///
    ///   MOOV PRECEDES MDAT WITH A `free` ATOM AFTER IT - absorb the difference in that free atom
    ///   so the total is unchanged and `mdat` stays exactly where it is. Measured across all 55
    ///   MP4 files in the user's library: every one is this layout, every one has a free atom, and
    ///   the smallest is 2,051 bytes. iTunes leaves that room so tags can be edited.
    ///
    ///   NEITHER - `mdat` HAS TO MOVE, so the file is rewritten and every chunk offset in every
    ///   track's `stco` or `co64` is shifted by exactly the amount the media moved. This is the
    ///   route `ffmpeg -movflags +faststart` output needs, because faststart leaves no slack: it
    ///   shifts the media by exactly the size of the moov it then writes.
    ///
    /// Route 3 used to be a refusal, and the refusal was right until it had a gate. Rewriting
    /// every chunk offset is the one operation here that can produce a file that looks fine and
    /// does not play, so it waited for its own increment - `mov-mdat`, where the claim is not that
    /// the offsets look plausible but that ffmpeg decodes the rewritten file to THE SAME SAMPLES,
    /// and that every offset lands on the byte it used to land on.
    ///
    /// Two things route 3 still refuses, both named in MovTagWriter.ShiftChunkOffsets: a 32-bit
    /// `stco` entry that would pass 4 GB, because promoting it to `co64` grows moov and moves the
    /// media again, and reaching that case needs a file this project is not allowed to create; and
    /// a fragmented file, whose offsets live in `tfhd` and `tfra` as well.
    ///
    /// UNLIKE ROUTES 1 AND 2, ROUTE 3 WRITES A TEMPORARY AND MOVES IT OVER THE ORIGINAL. That is
    /// not a detail: routes 1 and 2 write into the file in place, so an interruption leaves a file
    /// with a half-written moov, while route 3's original is untouched until the whole new file
    /// exists. The route that can do the most damage is the one with the safest failure.
    /// </remarks>
    private static TagWriteResult WriteMov(string filePath, MediaMetadata tags,
                                           TagWriteOptions options)
    {
        Dictionary<string, string> canonical = ToCanonical(tags);

        // Prepared before the file is opened at all, because this is where a WebP or a GIF cover
        // gets converted - MP4's covr names its format with a number and knows three - and a
        // conversion that refuses must leave the file untouched.
        List<PreparedPicture> pictures = PreparePictures(tags, Mp4Pictures, options);

        bool callerSuppliedPictures = tags.Pictures.Count > 0
                                   || tags.AlbumArt is { Length: > 0 };

        using (var file = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            (List<MovAtomSpan> top, MovAtomSpan moov) = Moov(file, filePath);

            // The existing covr, carried forward whole when the caller said nothing about
            // pictures. The ilst is rebuilt from scratch, so without this an MP4 retagged for its
            // title would lose its cover art exactly as an MP3 did - the same bug, and it is
            // avoided the same way, by copying the atom rather than re-deriving it.
            byte[] carriedCover = !callerSuppliedPictures && options.Pictures == PicturePolicy.Keep
                ? ExistingCovrAtom(file, moov)
                : [];

            byte[] ilst = MergeIlst(file, moov, filePath, canonical, tags, pictures, carriedCover);

            // The `Xtra` atom, which is where a rating goes - NOT the ilst, and not `rate`. Null
            // when the caller supplied no Windows rating, and null means "leave whatever is
            // there alone" rather than "write an empty one": an Xtra atom carries WM/SubTitle,
            // WM/Mood and the Zune ids as well, and a retag for a title must not drop those.
            byte[]? xtra = XtraAtomForRating(file, moov, tags);

            return CommitMov(file, filePath, top, moov, ilst, xtra, options);
        }
    }

    /// <summary>Writes an MP4 with a new <c>ilst</c>, by the cheapest route that is safe.</summary>
    private static TagWriteResult CommitMov(FileStream file, string filePath, List<MovAtomSpan> top,
                                            MovAtomSpan moov, byte[] ilst, byte[]? xtra,
                                            TagWriteOptions options)
    {
        // The new moov, built in memory from the old one with the ilst replaced. Built before
        // anything is written, so a failure leaves the file untouched.
        byte[] newMoov = RebuildMoovWithIlst(file, moov, ilst, xtra);

        long delta = newMoov.Length - moov.Length;
        bool moovIsLast = top[^1].Type == "moov";

        // ---- route 1: moov is last, so nothing follows it to push ----------------------
        //
        // NOT SUBJECT TO AllowInPlace, and this is the one path where that option has no
        // meaning rather than being overlooked. With moov last there is nothing after the
        // metadata to move, so route 3 has no chunk offset to shift and refuses outright -
        // honouring the option here would turn "write the safest way you can" into a
        // failure. Route 2 below does honour it, because route 3 can do that work instead.
        if (moovIsLast)
        {
            // Shorter than before and the file ends sooner, or the tail of the old moov would
            // stay behind and a reader walk into it looking for another atom.
            long oldLength = file.Length;
            long newLength = moov.Offset + newMoov.Length;

            // Closed first: the caller's callback reads the file, and then it is written to.
            file.Dispose();
            FileCommit.InPlace(filePath, options.BeforeCommit, oldLength, newLength,
                               (moov.Offset, newMoov));

            return new TagWriteResult(WroteInPlace: true,
                BytesWritten: newMoov.Length, FileLength: newLength);
        }

        // ---- route 2: a free atom right after moov can absorb the difference ------------
        int moovIndex = top.FindIndex(a => a.Type == "moov");
        MovAtomSpan? free = moovIndex >= 0 && moovIndex + 1 < top.Count
                            && top[moovIndex + 1].Type is "free" or "skip"
            ? top[moovIndex + 1]
            : null;

        // AllowInPlace IS HONOURED HERE, unlike route 1, because there is a working
        // alternative: route 3 rewrites the file and shifts the offsets. It was missing, and
        // the consequence was that no caller and no gate could force an MP4 down the rewrite
        // path - the option's own documentation says it exists "so the gate can force the
        // full rewrite path and compare the two results against each other", and for MP4 it
        // could not.
        if (free is not null && options.AllowInPlace)
        {
            // The free atom's new length, which must still carry its own eight-byte header.
            long newFreeLength = free.Value.Length - delta;

            if (newFreeLength >= 8)
            {
                long length = file.Length;

                file.Dispose();
                FileCommit.InPlace(filePath, options.BeforeCommit, length, length,
                                   (moov.Offset, newMoov),
                                   (moov.Offset + newMoov.Length,
                                    MovTagWriter.FreeAtom((int)newFreeLength)));

                return new TagWriteResult(WroteInPlace: true,
                    BytesWritten: (int)(newMoov.Length + newFreeLength),
                    FileLength: length);
            }
        }

        // ---- route 3: move the media, and shift every chunk offset by exactly that ------
        //
        // THE ONE ROUTE WHERE PADDING IS WORTH ADDING. Route 1 needs none - a moov that is
        // last can grow into the end of the file forever - and route 2 is already absorbing
        // a size change into a free atom that exists. This route is the expensive one, and a
        // free atom written here is what sends the next write down route 2 instead.
        //
        // BELOW EIGHT BYTES THERE IS NOTHING TO WRITE: a free atom is its own eight-byte
        // header plus slack, so a request for fewer than eight cannot be expressed as one
        // and is not quietly rounded up into one either.
        int freeAtomLength = options.PaddingBytes >= 8 ? options.PaddingBytes : 0;

        return MoveMediaAndShiftOffsets(file, filePath, top, moov, newMoov,
                                        delta + freeAtomLength, freeAtomLength,
                                        options.BeforeCommit);
    }

    /// <summary>
    /// Rewrites the file with a resized moov, shifting every chunk offset by the amount the
    /// media moved.
    /// </summary>
    /// <remarks>
    /// The order of operations is the design, as it is for the ID3 writer:
    ///
    ///   1. REFUSE A FRAGMENTED FILE FIRST. A `moof`-based file carries offsets in `tfhd`'s
    ///      base_data_offset and in the `tfra` index as well as in `stco`, and shifting only the
    ///      sample tables would leave the rest pointing into the middle of a sample.
    ///   2. Shift the offsets in the NEW moov, which is in memory - so an overflow or a
    ///      nonsensical offset throws before a single byte of the file has been touched.
    ///   3. Write everything to a temporary beside the original: the head up to moov, the new
    ///      moov, then the tail from the end of the old moov, copied through a pooled buffer
    ///      because the tail is the whole of the media and an audiobook's is hundreds of
    ///      megabytes.
    ///   4. Move the temporary over the original, which is the only destructive step and is
    ///      atomic as far as the file system can make it.
    /// </remarks>
    private static TagWriteResult MoveMediaAndShiftOffsets(FileStream file, string filePath,
                                                           List<MovAtomSpan> top, MovAtomSpan moov,
                                                           byte[] newMoov, long delta,
                                                           int freeAtomLength,
                                                           Action<TagCommit>? beforeCommit)
    {
        foreach (MovAtomSpan atom in top)
        {
            if (atom.Type is "moof" or "mfra" or "sidx")
            {
                throw new NotSupportedException(
                    $"'{Path.GetFileName(filePath)}' is a fragmented MP4 - it has a " +
                    $"'{atom.Type}' atom - and its media data would have to move. A fragmented " +
                    "file states offsets in tfhd and tfra as well as in the sample tables, so " +
                    "shifting only the sample tables would leave the rest pointing into the " +
                    "middle of a sample. The file has not been modified.");
            }
        }

        long oldMoovEnd = moov.Offset + moov.Length;
        int shifted = MovTagWriter.ShiftChunkOffsets(newMoov, delta, moov.Offset, oldMoovEnd);

        if (shifted == 0)
        {
            throw new InvalidDataException(
                $"'{Path.GetFileName(filePath)}' has media data after its moov atom and not one " +
                "chunk offset points there. Either the sample tables are not describing this " +
                "file or they were not found, and in both cases moving the media would be a " +
                "guess. The file has not been modified.");
        }

        string temporary = filePath + ".mktmp";

        try
        {
            using (FileStream destination = File.Create(temporary))
            {
                file.Position = 0;
                CopyExactly(file, destination, moov.Offset);

                destination.Write(newMoov);

                // THE SLACK, between the new moov and the media it describes. `delta` already
                // counts it, so the offsets in newMoov were shifted by moov's growth AND this
                // atom's length together - shifting by one and writing the other would put every
                // chunk offset wrong by exactly the padding, which is the kind of error that
                // produces a file that plays silence from the first sample.
                if (freeAtomLength > 0)
                    destination.Write(MovTagWriter.FreeAtom(freeAtomLength));

                file.Position = oldMoovEnd;
                CopyExactly(file, destination, file.Length - oldMoovEnd);

                destination.Flush(flushToDisk: true);
            }

            long length = file.Length + delta;

            // Closed before the move, because Windows will not rename over an open file.
            file.Dispose();
            FileCommit.Replace(filePath, temporary, beforeCommit);

            return new TagWriteResult(WroteInPlace: false, BytesWritten: length,
                                      FileLength: length);
        }
        catch
        {
            TemporaryFile.TryDelete(temporary);

            throw;
        }
    }

    /// <summary>
    /// The moov atom with its `ilst` replaced, every enclosing length corrected.
    /// </summary>
    /// <remarks>
    /// The nest is moov > udta > meta > ilst and each level states its own length, so replacing
    /// the innermost atom means rewriting four of them. The copy is done by splicing byte ranges
    /// rather than by re-serialising the tree: everything that is not on the path to `ilst` -
    /// `trak`, `mvhd`, a chapter track, anything this writer has never heard of - comes through
    /// untouched, which is the only way to be sure nothing is lost.
    ///
    /// A file with no `udta` at all gets one, which is how an untagged MP4 gains tags. `meta` is
    /// the awkward one: it carries a four-byte VERSION AND FLAGS field before its children, which
    /// `udta` and `ilst` do not, and a writer that forgets it produces a `meta` whose first child
    /// appears to start four bytes early.
    /// </remarks>
    private static byte[] RebuildMoovWithIlst(Stream file, MovAtomSpan moov, byte[] ilst,
                                              byte[]? xtra = null)
    {
        List<MovAtomSpan> moovChildren = MovTagWriter.ReadAtoms(file, moov.PayloadOffset, moov.End);
        MovAtomSpan? udta = MovTagWriter.Find(moovChildren, "udta");

        byte[] newUdta;

        if (udta is null)
        {
            // No udta: build the whole nest. meta carries a version/flags word and an hdlr that
            // says the metadata is iTunes-style; without the hdlr, players that look for it
            // ignore the ilst entirely.
            byte[] meta = MovTagWriter.MetaAtom(ilst);
            newUdta = MovTagWriter.Wrap("udta", xtra is null ? meta : [.. meta, .. xtra]);
        }
        else
        {
            List<MovAtomSpan> udtaChildren =
                MovTagWriter.ReadAtoms(file, udta.Value.PayloadOffset, udta.Value.End);
            MovAtomSpan? meta = MovTagWriter.Find(udtaChildren, "meta");

            if (meta is null)
            {
                byte[] built = MovTagWriter.MetaAtom(ilst);
                newUdta = MovTagWriter.Wrap("udta",
                    [.. UdtaChildrenWithXtra(file, udta.Value, udtaChildren, null, xtra),
                     .. built]);
            }
            else
            {
                // meta's children start four bytes in, after its version and flags.
                long metaChildrenStart = meta.Value.PayloadOffset + 4;
                List<MovAtomSpan> metaChildren =
                    MovTagWriter.ReadAtoms(file, metaChildrenStart, meta.Value.End);
                MovAtomSpan? oldIlst = MovTagWriter.Find(metaChildren, "ilst");

                var metaBody = new List<byte>();
                metaBody.AddRange(ReadRange(file, meta.Value.PayloadOffset, metaChildrenStart));

                bool replaced = false;
                foreach (MovAtomSpan child in metaChildren)
                {
                    if (child.Type == "ilst")
                    {
                        metaBody.AddRange(ilst);
                        replaced = true;
                    }
                    else
                    {
                        metaBody.AddRange(ReadRange(file, child.Offset, child.End));
                    }
                }

                if (!replaced)
                    metaBody.AddRange(ilst);

                byte[] newMeta = MovTagWriter.Wrap("meta", metaBody.ToArray());

                newUdta = MovTagWriter.Wrap("udta",
                    UdtaChildrenWithXtra(file, udta.Value, udtaChildren, newMeta, xtra)
                        .ToArray());
            }
        }

        var moovBody = new List<byte>();
        bool wroteUdta = false;

        foreach (MovAtomSpan child in moovChildren)
        {
            if (child.Type == "udta")
            {
                moovBody.AddRange(newUdta);
                wroteUdta = true;
            }
            else
            {
                moovBody.AddRange(ReadRange(file, child.Offset, child.End));
            }
        }

        if (!wroteUdta)
            moovBody.AddRange(newUdta);

        return MovTagWriter.Wrap("moov", moovBody.ToArray());
    }

    /// <summary>
    /// The new `Xtra` atom for this write, or null when the caller supplied no Windows rating.
    /// </summary>
    /// <remarks>
    /// <para>
    /// FOUR CONVENTIONS CAN CARRY A RATING IN AN MP4 AND THIS WRITER WRITES ONE OF THEM, by the
    /// user's decision: `Xtra` with WM/SharedUserRating at VARTYPE 19, eight little-endian bytes.
    /// It is the only one the operating system these files live on will display, and that was
    /// measured against the Windows shell rather than cited - see MovTagWriter.XtraAtom and the
    /// block comment above MovMetadata.MovReadXtra for the three rows of that measurement.
    /// </para>
    /// <para>
    /// ONLY A RATING THAT ALREADY NAMES THIS MECHANISM IS WRITTEN, exactly as the ID3 writer only
    /// writes a rating whose mechanism is POPM. A rating arrives with the scale of the field it
    /// came out of: POPM is one byte from 0 to 255 with no specified mapping to stars, Vorbis
    /// RATING is a convention at 0 to 100, FMPS is a fraction from 0 to 1, and this field is 0,
    /// 1, 25, 50, 75, 99. Converting between them is a decision about what the user meant, and
    /// <see cref="TrackRatings"/> exists to record that nothing in the bytes supports making it.
    /// So a FLAC rated 80 converted to M4A arrives with its rating in
    /// <see cref="MediaMetadata.Ratings"/>, readable and preserved, and not written into the MP4
    /// - a gap stated out loud rather than papered over with an invented scale factor.
    /// </para>
    /// <para>
    /// The old atom is read first and its other entries are carried through. A file retagged for
    /// its title keeps its WM/SubTitle and its ZuneCollectionID, for the same reason it keeps its
    /// cover art: this writer rebuilds what it understands and copies what it does not.
    /// </para>
    /// </remarks>
    private static byte[]? XtraAtomForRating(Stream file, MovAtomSpan moov, MediaMetadata tags)
    {
        TrackRating? rating = tags.Ratings.Find(
            r => r.Mechanism == RatingMechanism.WindowsSharedUserRating);

        if (rating is null)
            return null;

        if (!ulong.TryParse(rating.RawValue, NumberStyles.None, CultureInfo.InvariantCulture,
                            out ulong value))
        {
            throw new ArgumentException(
                $"A Windows shared user rating is a whole number from 0 to 99 and this one reads "
                + $"'{rating.RawValue}'. The value is written into an eight-byte integer field, "
                + "so there is no form of it that could carry that text. The file has not been "
                + "modified.", nameof(tags));
        }

        return MovTagWriter.XtraAtom(ExistingXtraAtom(file, moov), value);
    }

    /// <summary>The `Xtra` atom the file already has, whole, or empty when it has none.</summary>
    /// <remarks>
    /// A child of `udta` directly, beside `meta` rather than inside it - which is worth stating
    /// because every other tag this writer touches is three levels deeper, and looking for this
    /// one in `ilst` finds nothing and silently writes a first rating into a file that had one.
    /// </remarks>
    private static byte[] ExistingXtraAtom(Stream file, MovAtomSpan moov)
    {
        List<MovAtomSpan> moovChildren = MovTagWriter.ReadAtoms(file, moov.PayloadOffset, moov.End);

        if (MovTagWriter.Find(moovChildren, "udta") is not { } udta)
            return [];

        List<MovAtomSpan> udtaChildren = MovTagWriter.ReadAtoms(file, udta.PayloadOffset, udta.End);

        return MovTagWriter.Find(udtaChildren, "Xtra") is { } xtra
            ? ReadRange(file, xtra.Offset, xtra.End)
            : [];
    }

    /// <summary>
    /// A `udta` payload rebuilt from its children, with `meta` and `Xtra` substituted.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Byte ranges, not a re-serialised tree. A `udta` holds whatever the thing that wrote the
    /// file put there - a `chpl` chapter list, `©nam`, `Xtra`, atoms this writer has never heard
    /// of - and every child that is not being substituted comes through as the bytes it already
    /// was.
    /// </para>
    /// <para>
    /// THE GAPS BETWEEN CHILDREN COME THROUGH TOO, and so does anything after the last one. A
    /// `udta` is conventionally terminated by a four-byte zero, which is not an atom and which
    /// the atom walker stops before; copying only the children it found would quietly delete
    /// that, and the previous version of this code did.
    /// </para>
    /// <para>
    /// A substitute that is null means "leave this child as it is", which is how the no-meta
    /// branch above reuses this to carry a rating without also rebuilding a `meta` it is about to
    /// append. An `Xtra` the file does not have is appended, because the whole point of being
    /// handed one is that a rating has to end up somewhere.
    /// </para>
    /// </remarks>
    private static List<byte> UdtaChildrenWithXtra(Stream file, MovAtomSpan udta,
                                                   List<MovAtomSpan> udtaChildren,
                                                   byte[]? newMeta, byte[]? xtra)
    {
        var body = new List<byte>();
        long cursor = udta.PayloadOffset;
        bool wroteXtra = false;

        foreach (MovAtomSpan child in udtaChildren)
        {
            if (child.Offset > cursor)
                body.AddRange(ReadRange(file, cursor, child.Offset));

            if (child.Type == "meta" && newMeta is not null)
            {
                body.AddRange(newMeta);
            }
            else if (child.Type == "Xtra" && xtra is not null)
            {
                body.AddRange(xtra);
                wroteXtra = true;
            }
            else
            {
                body.AddRange(ReadRange(file, child.Offset, child.End));
            }

            cursor = child.End;
        }

        if (cursor < udta.End)
            body.AddRange(ReadRange(file, cursor, udta.End));

        if (xtra is not null && !wroteXtra)
            body.AddRange(xtra);

        return body;
    }

    private static byte[] ReadRange(Stream file, long start, long end)
    {
        byte[] buffer = new byte[end - start];
        file.Position = start;

        int read = 0;
        while (read < buffer.Length)
        {
            int n = file.Read(buffer, read, buffer.Length - read);
            if (n <= 0)
                throw new EndOfStreamException(
                    $"Expected {buffer.Length} bytes at {start} and the file ended early. " +
                    "Refusing to write a tag built from a truncated read.");
            read += n;
        }

        return buffer;
    }

    /// <summary>Whether the last 128 bytes are an ID3v1 tag.</summary>
    private static bool HasId3v1(Stream stream)
    {
        if (stream.Length <= Id3v1Writer.TagSize)
            return false;

        stream.Position = stream.Length - Id3v1Writer.TagSize;

        Span<byte> magic = stackalloc byte[3];
        return stream.Read(magic) == 3 && magic[0] == 'T' && magic[1] == 'A' && magic[2] == 'G';
    }

    /// <summary>
    /// Copies exactly <paramref name="count"/> bytes, or throws.
    /// </summary>
    /// <remarks>
    /// Not <see cref="Stream.CopyTo(Stream)"/>, because the audio no longer runs to the end of the
    /// file once a trailing ID3v1 tag is in play - and a copy that overshot would carry the old
    /// tag into the new file beside the new one. Throwing on a short read matters for the same
    /// reason the whole method writes beside and renames: a truncated copy must fail loudly while
    /// the original is still intact, not quietly produce a shorter file.
    /// </remarks>
    private static void CopyExactly(Stream source, Stream destination, long count)
    {
        if (count < 0)
            throw new InvalidDataException(
                $"A copy of {count} bytes was asked for, which means two offsets in the file " +
                "overlap - usually an ID3v2 tag length and a trailing ID3v1 tag, each insisting " +
                "the other's bytes are theirs. Refusing to write rather than guessing which to " +
                "believe.");

        byte[] buffer = new byte[81920];
        long remaining = count;

        while (remaining > 0)
        {
            int want = (int)Math.Min(buffer.Length, remaining);
            int read = source.Read(buffer, 0, want);

            if (read <= 0)
                throw new EndOfStreamException(
                    $"Expected {count} bytes of audio and the file ended {remaining} bytes early. " +
                    "Refusing to write a truncated copy.");

            destination.Write(buffer, 0, read);
            remaining -= read;
        }
    }

    /// <summary>
    /// The length of the ID3v2 tag at the start of a file, or zero when there is none.
    /// </summary>
    /// <remarks>
    /// Deliberately a plain header read rather than a full parse: the only question is where the
    /// audio begins. The footer flag matters, because a v2.4 tag may carry a 10-byte footer that
    /// the size field does not count - and a reader that ignores it leaves ten bytes of tag at the
    /// front of what it thinks is audio.
    /// </remarks>
    private static long Id3v2TagLength(Stream stream)
    {
        Span<byte> header = stackalloc byte[10];

        stream.Position = 0;
        if (stream.Read(header) < 10)
            return 0;

        if (header[0] != 'I' || header[1] != 'D' || header[2] != '3')
            return 0;

        int size = ((header[6] & 0x7F) << 21) | ((header[7] & 0x7F) << 14) |
                   ((header[8] & 0x7F) << 7) | (header[9] & 0x7F);

        bool hasFooter = (header[5] & 0x10) != 0;

        return 10 + size + (hasFooter ? 10 : 0);
    }

    /// <summary>
    /// One POPM frame, complete with its header, ready to go in as a verbatim frame.
    /// </summary>
    /// <remarks>
    /// <para>
    /// NOTHING IN FFMPEG TO TRANSLATE - libavformat never mentions POPM - so this is written from
    /// the ID3v2 specification, and it goes in through <c>verbatimFrames</c> rather than through
    /// the tag dictionary because the frame is not text: an owner string, one byte, and a binary
    /// counter cannot be expressed as a name and a value without inventing an encoding for it.
    /// </para>
    /// <para>
    /// THE COUNTER IS ALWAYS WRITTEN, AND ALWAYS FOUR BYTES, and that is the decision that makes
    /// repeated writes cheap. The specification allows the counter to be omitted and allows it to
    /// grow a byte at a time as it fills. Four bytes reach 4,294,967,295 plays, so a frame written
    /// once never changes length again - which means a play-count bump stays inside the tag's
    /// existing region and the in-place path applies from the very first write rather than the
    /// second. Omitting it when the count is zero would save four bytes and then change the
    /// frame's length on the first play, forcing a full rewrite of the file at exactly the moment
    /// a listener is least expecting one.
    /// </para>
    /// <para>
    /// Every one of the 2,857 POPM frames in the user's library carries a four-byte counter, and
    /// every one of those counters is zero - so this shape is also what the files already have.
    /// </para>
    /// <para>
    /// A count that does not fit four bytes widens the field, as the specification says to, and
    /// the frame does change length that once, and never again: a counter this library will accept
    /// at all is a non-negative 64-bit integer, which eight bytes always hold.
    /// </para>
    /// </remarks>
    private static byte[] BuildPopmFrame(TrackRating rating, int version)
    {
        string owner = rating.Owner ?? "";

        // THE OWNER TERMINATES THE FIELD, so a NUL inside it would make everything after the NUL
        // look like the rating byte and the counter. Refused by name rather than silently
        // truncated, because a caller who put one there has a bug and a quietly shortened owner
        // key would make the rating unfindable rather than visibly wrong.
        if (owner.Contains('\0'))
        {
            throw new ArgumentException(
                "A POPM owner identifier cannot contain a NUL: the NUL is what ends the field, so "
              + "the rating byte and counter would be read out of the middle of the owner string.",
                nameof(rating));
        }

        if (rating.PopmByte is not { } value || value is < 0 or > 255)
        {
            string stated = rating.PopmByte is null ? "absent" : $"{rating.PopmByte}";

            throw new ArgumentException(
                $"A POPM rating is one byte from 0 to 255 and this one is {stated}. The raw byte "
              + "is what this library carries, so there is nothing here to derive it from - 0 "
              + "means unrated and has to be asked for explicitly.",
                nameof(rating));
        }

        long count = rating.PlayCount ?? 0;

        if (count < 0)
        {
            throw new ArgumentException(
                $"A POPM play counter cannot be negative and this one is {count}.", nameof(rating));
        }

        var payload = new MemoryStream();

        // ISO-8859-1 and one NUL, as the specification says and as PRIV's owner is written: the
        // field is not subject to the frame's text encoding, because POPM has no encoding byte.
        payload.Write(Encoding.Latin1.GetBytes(owner));
        payload.WriteByte(0);
        payload.WriteByte((byte)value);

        // Four bytes while it fits, widening a byte at a time after that.
        int width = 4;
        while (width < 8 && count > (1L << (width * 8)) - 1)
            width++;

        for (int shift = (width - 1) * 8; shift >= 0; shift -= 8)
            payload.WriteByte((byte)(count >> shift));

        byte[] bytes = payload.ToArray();

        var frame = new MemoryStream();
        frame.Write("POPM"u8);
        frame.Write(version == 3
            ? Id3v2Writer.BigEndianSize(bytes.Length)
            : Id3v2Writer.SyncSafeSize(bytes.Length));
        frame.WriteByte(0);
        frame.WriteByte(0);
        frame.Write(bytes);

        return frame.ToArray();
    }

    /// <summary>
    /// One frame of the tag being replaced: what it holds, and the bytes to carry it forward with.
    /// </summary>
    /// <param name="FrameId">Its four-character id.</param>
    /// <param name="CanonicalKey">
    /// The canonical key this frame produced when it was read, or null for a frame the reader
    /// never turned into a key. Null is what marks a frame the model cannot hold, and therefore
    /// one that must be carried or lost.
    /// </param>
    /// <param name="Origin">
    /// Set when the frame's value can be written back into the same frame with a new value. Null
    /// for a frame carried as bytes.
    /// </param>
    /// <param name="ValueIsLossy">
    /// True when the model holds a value for this frame that cannot be turned back into the
    /// frame's bytes - PRIV, whose payload reaches the model hex-escaped. The canonical key is
    /// dropped and the frame is carried instead, because the bytes are the only faithful copy.
    /// </param>
    /// <param name="Value">
    /// The text the frame decoded to, for the three shapes whose payload is text, and null for
    /// everything else. It answers one question and only one: whether the value the model now
    /// holds for this frame's canonical name is still the value the tag itself said. When it is,
    /// a frame the writer will not emit can be carried exactly as it stands; when it is not, the
    /// caller has edited the field and the frame has to be rewritten rather than carried.
    /// </param>
    /// <param name="CarriedBytes">The whole frame, header included, ready for the new tag.</param>
    private sealed record HarvestedFrame(string FrameId, string? CanonicalKey,
                                         Id3FrameOrigin? Origin, bool ValueIsLossy,
                                         string? Value, byte[] CarriedBytes);

    /// <summary>The tag being replaced, as the writer needs to see it.</summary>
    private sealed class HarvestedTag
    {
        public int SourceMajorVersion { get; set; }

        /// <summary>The date the reader makes of this tag, from however many frames state one.</summary>
        public string? Date { get; set; }
        public List<HarvestedFrame> Frames { get; } = [];
    }

    /// <summary>
    /// How a harvested frame names itself for comparison against the frames being emitted.
    /// </summary>
    /// <remarks>
    /// A TXXX and a COMM key on their description as well as their id, because a tag may hold
    /// several of each and emitting one is not emitting the others. Spelled exactly as
    /// <see cref="Id3v2Writer.EmittedFrameKeys"/> spells it.
    /// </remarks>
    /// <summary>
    /// The ID3v2 version to write: the caller's if they named one, otherwise the version the file
    /// already carries, and 3 for a file with no ID3v2 tag.
    /// </summary>
    /// <remarks>
    /// MATCHING THE FILE IS THE DEFAULT BECAUSE THE ALTERNATIVE SILENTLY DOWNGRADES. A fixed
    /// default of 3 meant that writing to any of the 1,021 ID3v2.4 files in the user's library
    /// converted the tag, and six frame ids exist in v2.4 and not in v2.3 - TDRC in 5,012 files
    /// among them - so each conversion turned real frames into TYER, TDAT or a TXXX. An unknown
    /// major version falls back to 3 rather than being echoed back: this writer emits 3 or 4, and
    /// a tag claiming to be v2.5 is not a reason to try.
    /// </remarks>
    private static int ResolveId3v2Version(Stream stream, TagWriteOptions options)
    {
        if (options.Id3v2Version is int chosen)
            return chosen;

        long resume = stream.Position;

        try
        {
            stream.Position = 0;
            Span<byte> header = stackalloc byte[4];

            if (stream.Read(header) == 4
                && header[0] == 'I' && header[1] == 'D' && header[2] == '3'
                && header[3] is 3 or 4)
            {
                return header[3];
            }

            return 3;
        }
        finally
        {
            stream.Position = resume;
        }
    }

    /// <summary>
    /// Whether a TXXX description is one of the four ReplayGain values the model parses into a
    /// number and therefore cannot write back as the text the file held.
    /// </summary>
    /// <remarks>
    /// Matched case-insensitively because the spelling in the wild is not consistent - the user's
    /// library holds both <c>replaygain_track_gain</c> and <c>REPLAYGAIN_TRACK_GAIN</c> - and
    /// CanonicalTags.Apply lowercases before it switches, so a reader that is case-insensitive
    /// and a writer that is not would carry the frame AND write a duplicate.
    /// </remarks>
    private static bool IsReplayGainKey(string description) =>
        description.Equals("replaygain_track_gain", StringComparison.OrdinalIgnoreCase)
        || description.Equals("replaygain_album_gain", StringComparison.OrdinalIgnoreCase)
        || description.Equals("replaygain_track_peak", StringComparison.OrdinalIgnoreCase)
        || description.Equals("replaygain_album_peak", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether the pictures supplied are exactly the PICTURE blocks the FLAC already holds.
    /// </summary>
    /// <remarks>
    /// Compared on the image bytes, the picture type and the description - the same three things
    /// <see cref="PicturesAlreadyInTheTag"/> compares for ID3v2, and for the same reason. The
    /// declared MIME type is not among them: a carried block keeps whatever the file said, and a
    /// retag that was not asked to touch the picture has no business rewriting the declaration.
    ///
    /// ORDER AND COUNT BOTH MATTER HERE, unlike the ID3v2 case where each frame is decided on its
    /// own. The answer is used to say "nothing about the pictures is changing", so a caller who
    /// supplied the same images in a different order, or two of the file's three, HAS asked for a
    /// change and gets the full rewrite that performs it.
    /// </remarks>
    private static bool FlacPicturesUnchanged(string filePath, List<FlacMetadataBlock> blocks,
                                              List<PreparedPicture> pictures)
    {
        List<FlacMetadataBlock> existing =
            blocks.FindAll(b => b.Type == VorbisCommentWriter.BlockTypePicture);

        if (existing.Count != pictures.Count)
            return false;

        using FileStream file = File.OpenRead(filePath);

        for (int i = 0; i < existing.Count; i++)
        {
            byte[] body = new byte[existing[i].Length];
            file.Position = existing[i].Offset + 4;
            file.ReadExactly(body);

            var parsed = new VorbisComment.VorbisTags();
            VorbisComment.FfFlacParsePicture(body, parsed);

            if (parsed.Pictures.Count != 1)
                return false;

            EmbeddedPicture was = parsed.Pictures[0];
            PreparedPicture now = pictures[i];

            if (was.Type != now.Type
                || !string.Equals(was.Description ?? "", now.Description ?? "",
                                  StringComparison.Ordinal)
                || !was.Data.AsSpan().SequenceEqual(now.Data))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// The picture frames of the old tag that the caller has not changed, carried forward exactly,
    /// with <paramref name="toEmbed"/> left holding only the pictures that really are new.
    /// </summary>
    /// <remarks>
    /// THE DEFECT THIS FIXES: 13 FILES OF THE USER'S LIBRARY COULD NOT BE RETAGGED AT ALL. A
    /// retag read the file's cover, handed it straight back to the writer, and the writer tried to
    /// re-embed it - so a picture in a format this project has no encoder for threw
    /// InvalidDataException and the write refused, on a file whose tags the caller only wanted to
    /// edit. Censused by sniffing the bytes rather than trusting the declared MIME type: of 4,993
    /// music files with a picture, 10 carry AVIF declared image/jpeg - one album, 1.4 MB a track -
    /// two carry something declared image/ico and one something else again. The audiobooks carry
    /// none. Measured against the package from before any of the carry work, which throws
    /// identically, so this was never a regression and had simply never been reached.
    ///
    /// AND IT IS THE RULE THE REST OF THIS FILE ALREADY FOLLOWS. A frame whose value the model
    /// cannot express is carried byte for byte; a picture the caller did not touch is exactly
    /// that. Carrying it also means a retag stops re-encoding every cover it was never asked to
    /// change, which for a 10-hour audiobook with a 200 KB cover is work nobody asked for.
    ///
    /// WHAT COUNTS AS THE SAME PICTURE: identical bytes, the same picture type, and the same
    /// description. The declared MIME type is deliberately NOT part of it - a carried frame keeps
    /// whatever the file declared, including the 10 files that call AVIF a JPEG, because a retag
    /// that was not asked to touch the picture should not rewrite what the file says about it.
    /// Change the type or the description and the picture is re-embedded, which is what makes
    /// those edits possible at all.
    ///
    /// Each old frame is claimed at most once, so a tag holding the same image twice keeps both
    /// and a caller who removed one of them removes one of them.
    /// </remarks>
    private static List<byte[]> PicturesAlreadyInTheTag(HarvestedTag? old, MediaMetadata tags,
                                                        TagWriteOptions options, int version,
                                                        out List<EmbeddedPicture> toEmbed)
    {
        toEmbed = SuppliedPictures(tags);
        var carried = new List<byte[]>();

        // Nothing to compare against, or a caller who asked for the pictures to go: then every
        // supplied picture is new and the old frames are ReconcileOldTag's business.
        if (old is null || options.Pictures != PicturePolicy.Keep || toEmbed.Count == 0)
            return carried;

        List<HarvestedFrame> oldPictures =
            old.Frames.FindAll(f => f.FrameId is "APIC" or "PIC");

        if (oldPictures.Count == 0)
            return carried;

        var claimed = new bool[oldPictures.Count];
        var keep = new List<EmbeddedPicture>();

        foreach (EmbeddedPicture picture in toEmbed)
        {
            int match = -1;

            for (int i = 0; i < oldPictures.Count && match < 0; i++)
            {
                if (claimed[i])
                    continue;

                if (ParseApic(oldPictures[i].CarriedBytes, version) is not
                    (byte type, string description, byte[] image))
                {
                    continue;
                }

                if (type == (byte)picture.Type
                    && string.Equals(description, picture.Description ?? "", StringComparison.Ordinal)
                    && image.AsSpan().SequenceEqual(picture.Data))
                {
                    match = i;
                }
            }

            if (match < 0)
            {
                keep.Add(picture);
                continue;
            }

            claimed[match] = true;
            carried.Add(oldPictures[match].CarriedBytes);
        }

        toEmbed = keep;
        return carried;
    }

    /// <summary>
    /// An APIC frame's picture type, description and image bytes, or null when the payload is too
    /// short to be one.
    /// </summary>
    /// <remarks>
    /// The layout is the encoding byte, a NUL-terminated ISO-8859-1 MIME type - never the frame's
    /// encoding, it is avio_put_str in the C - then the one type byte, then the description in the
    /// frame's encoding, then the image. The description's terminator is two bytes wide for the
    /// UTF-16 encodings, which is the detail that decides whether the image begins where this says
    /// it does.
    /// </remarks>
    private static (byte Type, string Description, byte[] Image)? ParseApic(byte[] frame,
                                                                            int version)
    {
        const int header = 10;

        if (frame.Length < header + 4)
            return null;

        byte[] payload = frame[header..];
        byte encoding = payload[0];

        int mimeEnd = Array.IndexOf(payload, (byte)0, 1);

        if (mimeEnd < 0 || mimeEnd + 2 >= payload.Length)
            return null;

        byte type = payload[mimeEnd + 1];
        int at = mimeEnd + 2;
        int step = encoding is 1 or 2 ? 2 : 1;

        while (at + step <= payload.Length)
        {
            bool terminator = step == 2
                ? payload[at] == 0 && payload[at + 1] == 0
                : payload[at] == 0;

            if (!terminator)
            {
                at += step;
                continue;
            }

            int start = mimeEnd + 2;
            string description = encoding switch
            {
                1 => DecodeUtf16WithBom(payload, start, at - start),
                2 => Encoding.BigEndianUnicode.GetString(payload, start, at - start),
                3 => Encoding.UTF8.GetString(payload, start, at - start),
                _ => Encoding.Latin1.GetString(payload, start, at - start),
            };

            return (type, description, payload[(at + step)..]);
        }

        return null;
    }

    /// <summary>
    /// Whether a frame's own value is one the model reads as no value at all, so that its absence
    /// from the canonical names means the caller never had it rather than that the caller cleared
    /// it.
    /// </summary>
    /// <remarks>
    /// Both shapes have real files behind them, found by retagging copies of the user's library
    /// and counting:
    ///
    ///   EMPTY - nine files in one 200-file sample. A TXXX:MusicBrainz Album Artist Id written by
    ///           Picard with a description and no value, and a TYER of a single byte - an encoding
    ///           and no digits. ToCanonical adds nothing for an empty string, so the key was
    ///           absent, so the frame read as cleared and went.
    ///   NO NUMBER IN IT - a TRCK of "0", or a TPOS of "???", which is what one tagger writes for
    ///           a disc number it does not know and what a 646 MB audiobook in the user's library
    ///           carries. <see cref="MediaMetadata.TrackNumber"/> is an int and zero means absent,
    ///           so a file stating either states something the model has no way to hold.
    ///
    /// THE TEST IS THE READER'S OWN PARSE, not a guess at which characters count. The first
    /// version of this listed the characters a zero pair may contain - '0', '/' and space - and a
    /// real file came back a frame short because its disc number was three question marks. What
    /// decides whether the model holds anything is what <see cref="CanonicalTags.ParsePair"/> makes
    /// of the text, so that is what is asked, and there is one parse rather than two answers.
    ///
    /// Nothing else in ToCanonical drops a value it could read: a TBPM of "0" survives because the
    /// BPM is in CustomTags as text beside the typed field, and a TYER of "0000" is four digits
    /// and becomes a date.
    /// </remarks>
    private static bool ModelHoldsNothingFor(string key, string? value)
    {
        if (string.IsNullOrEmpty(value))
            return true;

        if (key is not ("track" or "disc"))
            return false;

        (int number, int total) = CanonicalTags.ParsePair(value);
        return number == 0 && total == 0;
    }

    private static string FrameKeyOf(HarvestedFrame frame) =>
        frame.Origin?.Descriptor is string descriptor
            ? $"{frame.FrameId}:{descriptor}"
            : frame.FrameId;

    /// <summary>
    /// Reconciles the tag being replaced with what the caller asked for: which frames are carried
    /// forward byte for byte, and which values go back into the frames they came from.
    /// </summary>
    /// <remarks>
    /// <paramref name="canonical"/> IS MUTATED, and both removals are the point rather than
    /// housekeeping. A lossy frame's canonical name goes, so its value does not also leave as a
    /// TXXX beside the carried original; and the flat lyrics keys go, so lyrics leave as USLT
    /// frames alone - a file read and written back used to carry its lyrics twice, once correctly
    /// and once as the frame that caused the data loss in the first place.
    ///
    /// THE FOUR STRUCTURED FRAMES ARE NAMED HERE because the model holds them as fields rather
    /// than as canonical names, so nothing in the dictionary can speak for them:
    ///
    ///   APIC - emitted when the caller supplied pictures or asked for removal. Silence means the
    ///          old ones are carried, which is the data loss this carry began as.
    ///   POPM - emitted when the caller supplied a POPM rating. Supplying one is an instruction
    ///          and replaces what was there, exactly as a picture does.
    ///   USLT - always, so the modelled list is authoritative: clearing it removes the frame.
    ///   SYLT - the same, for the synchronised list.
    ///
    /// PCNT is deliberately not among them: this writer never creates one, so carrying it is the
    /// only way a file's play count survives a retag, and no caller input can conflict with it.
    /// </remarks>
    private static List<byte[]> ReconcileOldTag(HarvestedTag old,
                                                Dictionary<string, string> canonical,
                                                MediaMetadata tags, TagWriteOptions options,
                                                int version,
                                                out Dictionary<string, Id3FrameOrigin> origins)
    {
        // First frame wins, matching the reader's own TryAdd: a tag with two TIT2 frames read the
        // first one, so that is the frame the value belongs to. The local exists because the
        // local function at the bottom cannot read an out parameter.
        var frameOrigins = new Dictionary<string, Id3FrameOrigin>(StringComparer.Ordinal);
        origins = frameOrigins;

        foreach (HarvestedFrame frame in old.Frames)
        {
            if (frame is { CanonicalKey: not null, Origin: not null })
                frameOrigins.TryAdd(frame.CanonicalKey, frame.Origin);
        }

        foreach (HarvestedFrame frame in old.Frames)
        {
            if (frame is { ValueIsLossy: true, CanonicalKey: not null })
                canonical.Remove(frame.CanonicalKey);
        }

        foreach (string key in canonical.Keys.Where(IsLyricsKey).ToList())
            canonical.Remove(key);

        // The old frames a canonical name speaks for, grouped by that name. A tag may hold more
        // than one frame per name and the writer emits one frame per name, so the group is how
        // the frames it will not emit are found.
        var byKey = new Dictionary<string, List<HarvestedFrame>>(StringComparer.Ordinal);

        foreach (HarvestedFrame frame in old.Frames)
        {
            if (frame is { CanonicalKey: string key, ValueIsLossy: false })
            {
                if (!byKey.TryGetValue(key, out List<HarvestedFrame>? group))
                    byKey[key] = group = [];

                group.Add(frame);
            }
        }

        HashSet<string> emitted = Emitted();

        // WHETHER A FRAME THE TARGET VERSION DOES NOT DEFINE IS KEPT AS ITSELF depends on who
        // asked for the version. A retag keeps the file's own version, and then a TDRC in a v2.3
        // tag is a fact about the file: the id is in use at this version, whatever the standard
        // says, and keeping it is keeping what was there. A caller who NAMES a different version
        // has asked for a conversion, and answering with the frames of the version they converted
        // away from would be ignoring the instruction - so there the writer's version-correct
        // answer stands and the frame is converted, exactly as it was before.
        bool sameVersion = old.SourceMajorVersion == version;

        bool KeepsItsOwnId(HarvestedFrame frame) =>
            sameVersion || Id3v2Writer.FrameIdSuitsVersion(frame.FrameId, version);

        // A NAME THE WRITER CAN ONLY RE-EXPRESS AS A TXXX, where the tag already holds the real
        // frame, is taken away from the writer and handled below instead. TDOR is the measured
        // case: it is in ffmpeg's ID3v2.4-only table, so writing a v2.3 tag the writer falls back
        // to TXXX:TDOR - a frame no other tool reads - while the TDOR frame the file came with
        // says plainly that the id is in use at this version. Without this the frame would be
        // both carried and re-expressed, which is the duplication the gate was blind to once
        // already.
        var writerCannotName = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach ((string key, List<HarvestedFrame> group) in byKey)
        {
            if (!canonical.TryGetValue(key, out string? value))
                continue;

            if (group.Exists(f => emitted.Contains(FrameKeyOf(f))))
                continue;

            if (!emitted.Contains($"TXXX:{key}"))
                continue;

            if (!group.Exists(KeepsItsOwnId))
                continue;

            writerCannotName[key] = value;
        }

        if (writerCannotName.Count > 0)
        {
            foreach (string key in writerCannotName.Keys)
                canonical.Remove(key);

            emitted = Emitted();
        }

        var carried = new List<byte[]>();

        // The frame keys already conceded to the writer, so that a second frame of the same id
        // is not conceded along with the first.
        var spokenFor = new HashSet<string>(StringComparer.Ordinal);

        foreach (HarvestedFrame frame in old.Frames)
        {
            if (frame is { CanonicalKey: string key, ValueIsLossy: false })
            {
                // The writer is emitting this very frame, so it is not this method's business.
                // ONCE, THOUGH: the writer emits one frame per name, so where a tag holds the
                // same id twice - a real file in the user's library holds two TYER frames - only
                // the first of them is the writer's, and the second still needs keeping. Letting
                // every frame of the id match left that file one TYER short.
                if (emitted.Contains(FrameKeyOf(frame)) && spokenFor.Add(FrameKeyOf(frame)))
                    continue;

                // A frame the target version does not define, where the caller asked for that
                // version: the writer's conversion of it stands.
                if (!KeepsItsOwnId(frame))
                    continue;

                // A SECOND FRAME FOR THE SAME NAME, which the writer will not emit because it
                // writes one frame per name. TYER and TDRC together is the common case - 5,012
                // files of the user's library carry both - and each retag used to delete
                // whichever of the two the version being written does not call for. The frame is
                // kept, with the value the caller now holds:
                //
                //   unchanged - the bytes are carried exactly, which keeps a precision the model
                //               does not have. A TDRC of "1989-06-17" beside a TYER of "1989"
                //               reads as date="1989", so rewriting it would throw the day away.
                //   changed   - the frame is written again with the new value, so the two frames
                //               cannot disagree about the date.
                //   cleared   - the frame goes, which is the whole reason a frame the model
                //               speaks for is never carried blindly.
                string? wanted = canonical.TryGetValue(key, out string? current)
                    ? current
                    : writerCannotName.GetValueOrDefault(key);

                if (wanted is null)
                {
                    // A FRAME THE MODEL READS AS NOTHING WAS NOT CLEARED BY THE CALLER either.
                    // The model cannot tell the two apart - ToCanonical adds nothing for a value
                    // it read as nothing, and neither does this writer emit one - so the frame's
                    // own value is what settles it. See ModelHoldsNothingFor for the two shapes
                    // and the files behind them.
                    if (ModelHoldsNothingFor(key, frame.Value))
                        carried.Add(frame.CarriedBytes);

                    continue;
                }

                bool unchanged = byKey[key].Exists(f => f.Value == wanted);

                // A DATE IS ASKED ABOUT WHOLE. One frame of several can hold just what is wanted
                // while the others say more: a year cut from "1985-08-23" to "1985" still matches
                // TYER, and the TDAT and TDRC beside it would put the day straight back.
                if (key == "date")
                {
                    unchanged = wanted == old.Date;

                    if (!unchanged && frame.Origin is null)
                    {
                        if (StaleDatePart(frame, wanted, version) is { } part)
                            carried.Add(part);

                        continue;
                    }
                }

                if (!unchanged && frame.Origin is Id3FrameOrigin origin)
                    carried.Add(Id3v2Writer.BuildOneFrame(origin, wanted, version));
                else
                    carried.Add(frame.CarriedBytes);

                continue;
            }

            if (emitted.Contains(FrameKeyOf(frame)))
                continue;

            carried.Add(frame.CarriedBytes);
        }

        return carried;

        HashSet<string> Emitted()
        {
            HashSet<string> keys = Id3v2Writer.EmittedFrameKeys(canonical, version, frameOrigins);

            if (options.Pictures != PicturePolicy.Keep
                || tags.Pictures.Count > 0 || tags.AlbumArt is { Length: > 0 })
            {
                keys.Add("APIC");
            }

            if (tags.Ratings.Exists(r => r.Mechanism == RatingMechanism.Id3v2Popm))
                keys.Add("POPM");

            keys.Add("USLT");
            keys.Add("SYLT");
            return keys;
        }
    }

    // ID3v2.3 frame flags. The status bits are the high byte and the format bits the low one.
    private const int FrameFlagV23Compression = 0x0080;
    private const int FrameFlagV23Encryption = 0x0040;
    private const int FrameFlagV23Grouping = 0x0020;

    // ID3v2.4's, which are DIFFERENT BITS for the same meanings - the trap this file now has a
    // translation for rather than a verbatim copy.
    private const int FrameFlagV24Grouping = 0x0040;
    private const int FrameFlagV24Compression = 0x0008;
    private const int FrameFlagV24Encryption = 0x0004;
    private const int FrameFlagV24Unsynchronised = 0x0002;
    private const int FrameFlagV24DataLength = 0x0001;

    /// <summary>
    /// Every frame the existing ID3v2 tag holds, read far enough to say whether the model already
    /// holds its value and ready to be carried forward if it does not.
    /// </summary>
    /// <remarks>
    /// THIS REPLACED AN ALLOWLIST AND THE CENSUS IS WHY. The old design named the frames to KEEP -
    /// PCNT always, APIC and POPM when the caller had said nothing about them - so every frame not
    /// on that list was destroyed by any write. Censused over the user's whole library, 6,423
    /// files: RGAD in 6,230 of them, PRIV in 4,189, COMM in 1,801, UFID in 1,488, XSOP in 1,383,
    /// and twenty-odd further ids down to WCOM in 3. Every one of them went on every retag. The
    /// user's decision, taken 2026-12-09, was "keep them all".
    ///
    /// THE RULE IS PROVENANCE, NOT A LIST. Each frame is read far enough to say which canonical
    /// key the reader derived from it, and that key is handed to the writer with the frame beside
    /// it, so a value goes back into THE FRAME IT CAME FROM. One rule then covers what would
    /// otherwise be four special cases: a comment returns as a COMM instead of becoming
    /// TXXX:comment, a TBPM as a TBPM, a TXXX described "TBPM" as a TXXX, and an opaque RGAD,
    /// UFID or PRIV is carried whole because no canonical key can express it. A value with no
    /// frame behind it still takes ffmpeg's own mapping, which is what keeps the frame-for-frame
    /// comparison against ffmpeg's writer meaningful for a file tagged for the first time.
    ///
    /// AND THE CONVERSE MATTERS AS MUCH: a frame whose value the model DOES hold is never
    /// carried. Carrying one would make clearing a field impossible - the old frame would come
    /// straight back out of the tag being replaced - which is why CanonicalKey being null, rather
    /// than a list of ids, is what marks a frame as carriable.
    ///
    /// TWO THINGS A CARRIED FRAME NEEDS DONE TO IT, neither visible in the bytes. Unsynchronisation
    /// is undone, because the tag this writer emits does not set the flag and an escaped payload
    /// copied into it would read with its 0xFF 0x00 pairs intact; one file in the user's 6,423 has
    /// an unsynchronised tag, and until now its carried APIC went out still escaped. And the flag
    /// bits move between versions, so a frame copied straight from a v2.3 tag into a v2.4 one
    /// makes false claims about itself - 6,944 frames in the library have a bit set.
    ///
    /// A frame whose declared size runs past the tag ends the walk rather than being guessed at,
    /// because every later frame's position came from the one before it.
    /// </remarks>
    private static HarvestedTag HarvestOldTag(Stream stream, int version)
    {
        var harvest = new HarvestedTag();

        stream.Position = 0;
        Span<byte> header = stackalloc byte[10];

        if (stream.Read(header) < 10 || header[0] != 'I' || header[1] != 'D' || header[2] != '3')
            return harvest;

        int major = header[3];
        harvest.SourceMajorVersion = major;

        if (major is not (2 or 3 or 4))
            return harvest;

        bool tagUnsynchronised = (header[5] & 0x80) != 0;

        int size = ((header[6] & 0x7F) << 21) | ((header[7] & 0x7F) << 14) |
                   ((header[8] & 0x7F) << 7) | (header[9] & 0x7F);

        byte[] stored = new byte[size];

        if (stream.ReadAtLeast(stored, size, throwOnEndOfStream: false) < size)
            return harvest;

        // ── WHICH READING OF AN UNSYNCHRONISED TAG, AND WHY THERE ARE TWO ──────────────────
        //
        // ID3v2.4 is explicit that unsynchronisation is per frame and that a frame's size counts
        // the escape bytes, and ffmpeg reads every version that way - id3v2.c reads tlen bytes
        // and de-escapes them in place. ID3v2.3 says only that the scheme is applied to the whole
        // tag, and the encoder of the one unsynchronised file in the user's 6,423 took the other
        // reading: its sizes describe the data with the escapes REMOVED.
        //
        // Measured on that file: walked as stored, the walk meets an escape byte where a frame id
        // should be and stops after 6 frames of 2,534 bytes; walked over the whole body
        // de-escaped first, it reads 15 frames and ends on padding. TRCK, TPOS, TYER, TDRC, TCON,
        // RGAD and three ReplayGain TXXX frames are in the nine it could not see.
        //
        // So both readings are tried and the one that accounts for more of the tag wins. The
        // frames the ffmpeg-compatible reading could NOT reach are exactly the frames our reader
        // did not see either, so the model holds nothing for them: they are marked unseen below
        // and therefore always carried, never rewritten from a canonical name that does not
        // exist. This is the carry path only - the read path still matches ffmpeg, and the
        // divergence is recorded in the port checklist.
        byte[] resynchronised = tagUnsynchronised
            ? Resynchronise(stored, 0, size)
            : stored;

        int storedReach = FrameWalkReach(stored, major, (header[5] & 0x40) != 0);
        int resynchronisedReach = tagUnsynchronised
            ? FrameWalkReach(resynchronised, major, (header[5] & 0x40) != 0)
            : storedReach;

        bool wholeTagEscaped = tagUnsynchronised && resynchronisedReach > storedReach;
        byte[] body = wholeTagEscaped ? resynchronised : stored;
        size = body.Length;

        // How many frames the reader - and therefore the model - could see. Everything past this
        // many is a frame nothing in the model knows about.
        int framesTheReaderSaw = wholeTagEscaped
            ? FrameWalkCount(stored, major, (header[5] & 0x40) != 0)
            : int.MaxValue;

        int at = 0;

        // An extended header, if the flags claim one, sits before the first frame. v2.4 counts its
        // own length field in the size and v2.3 does not, which is why this is read and not assumed.
        if (major != 2 && (header[5] & 0x40) != 0 && size >= 4)
        {
            int extended = major == 4
                ? ((body[0] & 0x7F) << 21) | ((body[1] & 0x7F) << 14) |
                  ((body[2] & 0x7F) << 7) | (body[3] & 0x7F)
                : ReadBigEndian32(body, 0) + 4;

            if (extended < 0 || extended > size)
                return harvest;

            at = extended;
        }

        int idLength = major == 2 ? 3 : 4;
        int frameHeaderLength = major == 2 ? 6 : 10;

        while (at + frameHeaderLength <= size)
        {
            // Padding: a NUL where a frame id should be means the frames have ended.
            if (body[at] == 0)
                break;

            int frameSize = major switch
            {
                2 => (body[at + 3] << 16) | (body[at + 4] << 8) | body[at + 5],
                4 => ((body[at + 4] & 0x7F) << 21) | ((body[at + 5] & 0x7F) << 14) |
                     ((body[at + 6] & 0x7F) << 7) | (body[at + 7] & 0x7F),
                _ => ReadBigEndian32(body, at + 4),
            };

            if (frameSize < 0 || at + frameHeaderLength + frameSize > size)
                break;

            string frameId = Encoding.ASCII.GetString(body, at, idLength);
            int frameFlags = major == 2 ? 0 : (body[at + 8] << 8) | body[at + 9];

            // Already de-escaped in one go when the whole tag was escaped, so the per-frame pass
            // must not run again - a second pass would eat a genuine 0xFF 0x00 in the payload.
            harvest.Frames.Add(HarvestFrame(frameId, frameFlags, body,
                                            at + frameHeaderLength, frameSize,
                                            major, version,
                                            tagUnsynchronised && !wholeTagEscaped,
                                            unseenByTheReader: harvest.Frames.Count
                                                               >= framesTheReaderSaw));

            at += frameHeaderLength + frameSize;
        }

        // ID3v2.2 has three-character ids drawn from a DIFFERENT table rather than v2.3's with a
        // letter removed, and 6-byte frame headers. Converting one into a frame this writer can
        // emit is work that has not been done, so the write refuses while the file is still
        // untouched. Returning early - which is what this used to do - silently destroyed every
        // frame in the tag instead, and that is the behaviour the user's decision rules out.
        if (major == 2 && harvest.Frames.Count > 0)
            throw new NotSupportedException(
                $"This file carries an ID3v2.2 tag with {harvest.Frames.Count} frames (" +
                string.Join(", ", harvest.Frames.Select(f => f.FrameId).Distinct().Order()) +
                "). This writer emits ID3v2.3 and ID3v2.4, whose frame ids come from a different " +
                "table rather than these with a letter added, so rewriting the tag would drop " +
                "every frame it could not map. Refusing is the only option that does not lose " +
                "tags the file already has.");

        FixUpDateFrames(harvest);

        stream.Position = 0;
        if (Id3v2Metadata.TryRead(stream, out Id3v2Metadata.Id3Tags read, readPictureData: false))
            harvest.Date = read.Tags.GetValueOrDefault("date");

        return harvest;
    }

    /// <summary>
    /// What the reader did with TYER, TDAT and TIME, which cannot be answered one frame at a time.
    /// </summary>
    /// <remarks>
    /// merge_date READS THE THREE FRAMES AS A CHAIN, and whether a frame reached the model at all
    /// depends on the frames before it. TYER is consumed whatever it says; TDAT only if TYER was
    /// four digits; TIME only if TDAT was four digits as well. So the same TIME frame is part of
    /// the date in one file and a leftover key named "TIME" in another, and asking
    /// <see cref="Id3v2Metadata.ConvertedKey"/> - which sees one id and no tag - gives the first
    /// answer both times.
    ///
    /// The measured cost of that: a file whose TIME frame said "2:44", a track length somebody put
    /// in the wrong frame, kept its TIME frame AND grew a TXXX:TIME beside it, because the model
    /// held the leftover key and nothing claimed the frame.
    ///
    /// A frame the chain DID consume gets no origin, which is what stops it being rewritten. The
    /// model holds one date string assembled from three frames and cannot split it back up:
    /// ffmpeg's writer emits TYER and TDAT and has no TIME at all, so a consumed TIME frame is
    /// carried exactly as it stands rather than rewritten with a date that is not a time.
    /// </remarks>
    private static void FixUpDateFrames(HarvestedTag harvest)
    {
        bool FourDigits(string id) =>
            harvest.Frames.FirstOrDefault(f => f.FrameId == id)?.Value is { Length: 4 } v
            && v.All(char.IsAsciiDigit);

        bool yearTaken = harvest.Frames.Exists(f => f.FrameId is "TYER" or "TYE");
        bool dayMonthTaken = yearTaken && (FourDigits("TYER") || FourDigits("TYE"));
        bool timeTaken = dayMonthTaken && (FourDigits("TDAT") || FourDigits("TDA"));

        for (int i = 0; i < harvest.Frames.Count; i++)
        {
            HarvestedFrame frame = harvest.Frames[i];

            bool consumed = frame.FrameId switch
            {
                "TYER" or "TYE" => yearTaken,
                "TDAT" or "TDA" => dayMonthTaken,
                "TIME" or "TIM" => timeTaken,
                _ => false,
            };

            if (frame.FrameId is not ("TYER" or "TYE" or "TDAT" or "TDA" or "TIME" or "TIM"))
                continue;

            if (frame.CanonicalKey is null)
                continue;

            harvest.Frames[i] = consumed
                ? frame with { CanonicalKey = "date", Origin = null }
                : frame with
                {
                    CanonicalKey = frame.FrameId,
                    Origin = new Id3FrameOrigin(frame.FrameId, null, null),
                };
        }
    }

    /// <summary>
    /// What becomes of a TYER, TDAT or TIME the writer is not replacing when the date has changed:
    /// the year is brought up to date, and a day or a time stays only if the new date still says it.
    /// </summary>
    private static byte[]? StaleDatePart(HarvestedFrame frame, string date, int version)
    {
        string year = date.Length >= 4 ? date[..4] : "";

        switch (frame.FrameId)
        {
            case "TYER" or "TYE":
                return year.Length == 4 && year.All(char.IsAsciiDigit)
                    ? Id3v2Writer.BuildOneFrame(new Id3FrameOrigin(frame.FrameId, null, null), year, version)
                    : null;

            case "TDAT" or "TDA":
                return frame.Value is { Length: 4 } d && date.Length >= 10
                       && date[4..10] == $"-{d[2..]}-{d[..2]}"
                    ? frame.CarriedBytes
                    : null;

            default:
                return frame.Value is { Length: 4 } t && date.Length >= 16
                       && date[11..16] == $"{t[..2]}:{t[2..]}"
                    ? frame.CarriedBytes
                    : null;
        }
    }

    /// <summary>
    /// How far a frame walk gets through a tag body before it meets padding or a size it cannot
    /// believe - the measurement that decides which reading of an unsynchronised tag is right.
    /// </summary>
    private static int FrameWalkReach(byte[] body, int major, bool extendedHeader)
    {
        Id3v2Metadata.WalkFrames(body, major, extendedHeader, out int reach, out int _);
        return reach;
    }

    /// <summary>How many frames that same walk reads.</summary>
    private static int FrameWalkCount(byte[] body, int major, bool extendedHeader)
    {
        Id3v2Metadata.WalkFrames(body, major, extendedHeader, out int _, out int count);
        return count;
    }

    /// <summary>
    /// One frame: its canonical key if the model holds its value, and its bytes either way.
    /// </summary>
    private static HarvestedFrame HarvestFrame(string frameId, int frameFlags, byte[] body,
                                               int payloadAt, int payloadLength,
                                               int sourceMajor, int version,
                                               bool tagUnsynchronised, bool unseenByTheReader)
    {
        bool frameUnsynchronised = sourceMajor == 4
                                   && (frameFlags & FrameFlagV24Unsynchronised) != 0;

        bool dataLengthIndicator = sourceMajor == 4 && (frameFlags & FrameFlagV24DataLength) != 0;

        // A compressed or encrypted payload cannot be read and must not be rewritten, so it is
        // carried exactly as found - flags and all - and contributes no canonical key.
        bool opaquePayload = sourceMajor == 4
            ? (frameFlags & (FrameFlagV24Compression | FrameFlagV24Encryption)) != 0
            : (frameFlags & (FrameFlagV23Compression | FrameFlagV23Encryption)) != 0;

        int contentAt = payloadAt;
        int contentLength = payloadLength;

        // The data length indicator is four bytes in front of the payload stating its length once
        // the escaping is undone. Undoing the escaping makes it both wrong and unnecessary.
        bool dropIndicator = dataLengthIndicator && !opaquePayload && payloadLength >= 4;

        if (dropIndicator)
        {
            contentAt += 4;
            contentLength -= 4;
        }

        bool escaped = tagUnsynchronised || frameUnsynchronised;

        byte[] content = escaped && !opaquePayload
            ? Resynchronise(body, contentAt, contentLength)
            : body.AsSpan(contentAt, contentLength).ToArray();

        int carriedFlags = opaquePayload
            ? TranslateFrameFlags(frameId, frameFlags, sourceMajor, version, false, false)
            : TranslateFrameFlags(frameId, frameFlags, sourceMajor, version, escaped, dropIndicator);

        var carried = new MemoryStream(10 + content.Length);
        carried.Write(Encoding.ASCII.GetBytes(frameId));
        carried.Write(version == 3
            ? Id3v2Writer.BigEndianSize(content.Length)
            : Id3v2Writer.SyncSafeSize(content.Length));
        carried.WriteByte((byte)(carriedFlags >> 8));
        carried.WriteByte((byte)carriedFlags);
        carried.Write(content);

        // A frame our reader could not reach contributed nothing to the model, so it has no
        // canonical key to reconcile against and the bytes are all there is. Claiming a key for
        // it would get it DROPPED - the writer would believe some canonical name spoke for it.
        //
        // AN OPAQUE FRAME IS THE OPPOSITE CASE AND STILL NEEDS ITS KEY, which is the one the
        // gate caught. Our reader follows ffmpeg in using ID3v2.4's flag bit positions for every
        // version, so a v2.3 frame marked compressed at 0x0080 - a bit v2.4 does not define -
        // is read as ordinary text and DOES produce a canonical name, while this harvester reads
        // the same bits per the version and calls the frame opaque. Both readings are defensible
        // and the disagreement is the problem: with no key the frame was carried AND the value
        // went out again as a fresh frame, so the file ended with two. Reporting the key makes
        // the canonical name drop out and the bytes carry, which is what an unreadable payload
        // needs either way.
        (string? key, Id3FrameOrigin? origin, bool lossy, string? value) = unseenByTheReader
            ? (null, null, false, null)
            : ClassifyFrame(frameId, content);

        if (opaquePayload)
            (origin, lossy, value) = (null, true, null);

        return new HarvestedFrame(frameId, key, origin, lossy, value, carried.ToArray());
    }

    /// <summary>
    /// Which canonical key a frame produced when it was read, and whether its value can be
    /// written back into the same frame.
    /// </summary>
    /// <remarks>
    /// This is <see cref="Id3v2Metadata"/>'s key derivation run forwards over one frame, and the
    /// three shapes that can be rewritten are the three whose payload is text: a plain text
    /// frame, a TXXX with its description, and a COMM with its language and description.
    ///
    /// PRIV IS THE ONE THAT HAS A KEY AND STILL CANNOT BE REWRITTEN. Its payload is arbitrary
    /// bytes and reaches the model as a hex-escaped string, so the only faithful copy is the
    /// bytes: it reports its key so the writer can DROP it from the canonical names - otherwise
    /// the value would also go out as a TXXX described "id3v2_priv.something" - and is carried.
    ///
    /// UFID is the same shape and is treated the same way, under "id3v2_ufid.".
    ///
    /// Everything else - RGAD, MCDI, GEOB, WXXX, USER, NCON, XSOP, APIC, POPM, PCNT, CHAP -
    /// has no canonical key at all. For the first group that is the end of it and they are
    /// carried. The last four are held in the model as structured fields rather than as keys, and
    /// the caller's own input decides whether the writer emits them, which is why
    /// <see cref="WriteId3v2"/> names those four explicitly rather than inferring them here.
    /// </remarks>
    private static (string? Key, Id3FrameOrigin? Origin, bool ValueIsLossy, string? Value)
        ClassifyFrame(string frameId, byte[] content)
    {
        switch (frameId)
        {
            case "TXXX":
            {
                (string? description, string? text, string? _) =
                    DecodeStrings(content, hasLanguage: false);

                if (description is null)
                    return (null, null, false, null);

                // REPLAYGAIN IS PARSED AND CANNOT BE UNPARSED, which makes these four frames
                // lossy in the same way PRIV is. CanonicalTags.Apply turns "-3.22 dB" into a
                // double and the key does not survive into CustomTags, so ToCanonical has
                // nothing to write back and every retag destroyed the frame - measured, 4 TXXX
                // frames before and 0 after, on a file from a real library of 6,216
                // MP3Gain-levelled files. Reformatting the number would be worse than carrying
                // it: the text is what MP3Gain, foobar2000 and every other tool reads, and
                // nothing in the model records how many decimal places it had. Carrying the
                // bytes keeps it exactly. A caller that means to CHANGE the gain is writing
                // ReplayGain deliberately rather than retagging, and that path has to put the
                // frame in itself.
                return IsReplayGainKey(description)
                    ? (description, null, true, null)
                    : (description, new Id3FrameOrigin("TXXX", description, null), false, text);
            }

            case "COMM":
            {
                (string? description, string? text, string? language) =
                    DecodeStrings(content, hasLanguage: true);

                if (description is null)
                    return (null, null, false, null);

                // read_comment: the key is the description, or "comment" when it has none.
                string key = description.Length > 0 ? description : "comment";
                return (key, new Id3FrameOrigin("COMM", description, language), false, text);
            }

            case "PRIV":
            case "UFID":
            {
                // PRIV HAS NO ENCODING BYTE, which is the one thing that makes it unlike every
                // other frame read here: the payload is a NUL-terminated ISO-8859-1 owner and
                // then arbitrary bytes. Decoding it as though it had one took 'W' for an
                // encoding and returned the owner a character short, so the key did not match
                // the reader's and was never removed - and the value went out as a
                // TXXX:id3v2_priv.<owner> frame BESIDE the carried PRIV. Caught by dumping the
                // written frames rather than by the gate, which only required that nothing was
                // lost; the row now counts duplicates too.
                int end = Array.IndexOf(content, (byte)0);
                string owner = Encoding.Latin1.GetString(content, 0,
                                                         end < 0 ? content.Length : end);

                return ((frameId == "PRIV" ? "id3v2_priv." : "id3v2_ufid.") + owner, null, true, null);
            }

            default:
            {
                // A text frame, which is every id beginning with 'T' except TXXX. Its key is the
                // conversion tables' answer, or the frame id itself when they have no entry.
                if (frameId.Length != 4 || frameId[0] != 'T')
                    return (null, null, false, null);

                (string? text, string? _, string? _) = DecodeStrings(content, hasLanguage: false);

                return (Id3v2Metadata.ConvertedKey(frameId),
                        new Id3FrameOrigin(frameId, null, null), false, text);
            }
        }
    }

    /// <summary>
    /// The two strings of a frame payload - a description and the text after it, or for a plain
    /// text frame just the text - and the language in front of them when there is one.
    /// </summary>
    /// <remarks>
    /// THE SECOND STRING IS READ ONLY TO BE COMPARED, never to be written back: what goes into a
    /// rewritten frame is the canonical value, which is what lets a caller's edit reach the
    /// frame. Reading it here says whether the model's value is still the one the tag itself
    /// carried, which decides between carrying a frame exactly as it stands and rewriting it.
    ///
    /// The encoding byte decides the width of the terminator, and a UTF-16 string ends at the
    /// first pair of NULs on an even boundary - stepping one byte at a time would end a UTF-16
    /// description at its first ASCII character.
    ///
    /// A plain text frame has no description, so its one string comes back as <c>First</c> and
    /// <c>Second</c> is whatever follows a NUL inside it: ID3v2.4 separates multiple values that
    /// way, and the caller wanting a single value reads <c>First</c> alone.
    /// </remarks>
    private static (string? First, string? Second, string? Language) DecodeStrings(
        byte[] content, bool hasLanguage)
    {
        int at = 0;

        if (content.Length < 1)
            return (null, null, null);

        byte encoding = content[at++];
        string? language = null;

        if (hasLanguage)
        {
            if (content.Length < at + 3)
                return (null, null, null);

            language = Encoding.ASCII.GetString(content, at, 3);
            at += 3;
        }

        (string first, int afterFirst) = ReadString(content, at, encoding);

        string? second = afterFirst < content.Length
            ? ReadString(content, afterFirst, encoding).Text
            : null;

        return (first, second, language);
    }

    /// <summary>One NUL-terminated string of a frame payload, and where the next one begins.</summary>
    private static (string Text, int Next) ReadString(byte[] content, int at, byte encoding)
    {
        bool wide = encoding is 1 or 2;
        int step = wide ? 2 : 1;
        int end = -1;

        for (int i = at; i + step <= content.Length; i += step)
        {
            bool terminator = wide ? content[i] == 0 && content[i + 1] == 0 : content[i] == 0;

            if (terminator)
            {
                end = i;
                break;
            }
        }

        bool terminated = end >= 0;

        if (!terminated)
            end = content.Length;

        string text = encoding switch
        {
            1 => DecodeUtf16WithBom(content, at, end - at),
            2 => Encoding.BigEndianUnicode.GetString(content, at, end - at),
            3 => Encoding.UTF8.GetString(content, at, end - at),
            _ => Encoding.Latin1.GetString(content, at, end - at),
        };

        return (text, terminated ? end + step : content.Length);
    }

    private static string DecodeUtf16WithBom(byte[] content, int at, int length)
    {
        if (length >= 2 && content[at] == 0xFE && content[at + 1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(content, at + 2, length - 2);

        if (length >= 2 && content[at] == 0xFF && content[at + 1] == 0xFE)
            return Encoding.Unicode.GetString(content, at + 2, length - 2);

        return Encoding.Unicode.GetString(content, at, length);
    }

    /// <summary>
    /// The de-escaping half of unsynchronisation: every 0xFF 0x00 becomes 0xFF.
    /// </summary>
    private static byte[] Resynchronise(byte[] body, int at, int length)
    {
        var output = new List<byte>(length);

        for (int i = 0; i < length; i++)
        {
            byte b = body[at + i];
            output.Add(b);

            if (b == 0xFF && i + 1 < length && body[at + i + 1] == 0x00)
                i++;
        }

        return output.ToArray();
    }

    /// <summary>
    /// A frame's flag bits, moved to the positions the version being written uses for them.
    /// </summary>
    /// <remarks>
    /// THE BITS ARE NOT IN THE SAME PLACES. v2.3's status flags are tag-alter-preserve 0x80,
    /// file-alter-preserve 0x40 and read-only 0x20; v2.4's are 0x40, 0x20 and 0x10. Its format
    /// flags are compression 0x80, encryption 0x40 and grouping 0x20 where v2.4 has grouping
    /// 0x40, compression 0x08, encryption 0x04, unsynchronisation 0x02 and a data length
    /// indicator 0x01. A frame copied from one version's tag into the other's with its flags
    /// intact therefore claims things about itself that are not true, and 6,944 frames in the
    /// user's library have at least one bit set.
    ///
    /// A COMPRESSED OR ENCRYPTED FRAME CANNOT CROSS VERSIONS and the write refuses rather than
    /// guessing. v2.3 states a decompressed size in the payload and v2.4 states it in a data
    /// length indicator governed by a flag, so translating one into the other means rewriting the
    /// payload - and encryption cannot be touched at all. The three honest outcomes are to drop
    /// the frame, to write a header that lies, or to refuse; only the third keeps the user's data
    /// and says so.
    /// </remarks>
    private static int TranslateFrameFlags(string frameId, int frameFlags, int sourceMajor,
                                           int version, bool clearedUnsynchronisation,
                                           bool clearedDataLengthIndicator)
    {
        if (frameFlags == 0 || sourceMajor == version)
        {
            // Same version, so the bits already mean what they say - except for the two this
            // writer has just resolved, which must not keep claiming to apply.
            int kept = frameFlags;

            if (clearedUnsynchronisation && version == 4)
                kept &= ~FrameFlagV24Unsynchronised;

            if (clearedDataLengthIndicator && version == 4)
                kept &= ~FrameFlagV24DataLength;

            return kept;
        }

        bool compressed = sourceMajor == 4
            ? (frameFlags & FrameFlagV24Compression) != 0
            : (frameFlags & FrameFlagV23Compression) != 0;

        bool encrypted = sourceMajor == 4
            ? (frameFlags & FrameFlagV24Encryption) != 0
            : (frameFlags & FrameFlagV23Encryption) != 0;

        if (compressed || encrypted)
            throw new NotSupportedException(
                $"The {frameId} frame in this file's ID3v2.{sourceMajor} tag is " +
                (compressed ? "compressed" : "encrypted") +
                $" and the tag being written is ID3v2.{version}, which states that differently. " +
                "Rewriting the frame would mean rewriting a payload this writer cannot read, and " +
                "the alternatives are to drop the frame or to write a header that misdescribes " +
                "it. Write the tag in version " + sourceMajor + " to keep the frame as it is.");

        // The three status bits, in their new positions.
        int translated = 0;

        if (sourceMajor == 3)
        {
            if ((frameFlags & 0x8000) != 0) translated |= 0x4000;   // tag alter preserve
            if ((frameFlags & 0x4000) != 0) translated |= 0x2000;   // file alter preserve
            if ((frameFlags & 0x2000) != 0) translated |= 0x1000;   // read only
            if ((frameFlags & FrameFlagV23Grouping) != 0) translated |= FrameFlagV24Grouping;
        }
        else
        {
            if ((frameFlags & 0x4000) != 0) translated |= 0x8000;
            if ((frameFlags & 0x2000) != 0) translated |= 0x4000;
            if ((frameFlags & 0x1000) != 0) translated |= 0x2000;
            if ((frameFlags & FrameFlagV24Grouping) != 0) translated |= FrameFlagV23Grouping;
        }

        return translated;
    }

    private static int ReadBigEndian32(byte[] data, int at) =>
        (data[at] << 24) | (data[at + 1] << 16) | (data[at + 2] << 8) | data[at + 3];

    /// <summary>
    /// <see cref="MediaMetadata"/> as the canonical names the readers and the writer share.
    /// </summary>
    /// <remarks>
    /// The inverse of <see cref="CanonicalTags.Apply"/>, and it has to be: the gate's third claim
    /// is that our own reader round-trips what our writer produced, so the two must agree on the
    /// name of every field. A field left out here is a field the writer cannot write, so the
    /// omissions are the interesting part - CustomTags carries everything the mapping layer did not
    /// recognise, and it is written back out under those same names.
    /// </remarks>
    /// <summary>
    /// The three-character code the specification gives for "the language is not known".
    /// </summary>
    private const string UnknownLanguage = "XXX";

    /// <summary>
    /// Whether a canonical key is one of the names a USLT frame arrives under.
    /// </summary>
    /// <remarks>
    /// id3v2.c builds "lyrics-[descriptor-]language" rather than a bare "lyrics", because FFmpeg
    /// has no hierarchical metadata and concatenates the parts instead - so the prefix test is
    /// the one that matters and the bare name is included for the containers that do use it.
    /// </remarks>
    private static bool IsLyricsKey(string key) =>
        key.Equals("lyrics", StringComparison.OrdinalIgnoreCase)
        || key.StartsWith("lyrics-", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The USLT frames to write, reconciling the modelled list with the single-value field.
    /// </summary>
    /// <remarks>
    /// <para>
    /// TWO INPUTS DESCRIBE ONE THING, which is the same shape as <c>AlbumArt</c> beside
    /// <c>Pictures</c> and needs the same stated rule.
    /// <see cref="MediaMetadata.UnsynchronisedLyrics"/> carries the language, the descriptor and
    /// the declared encoding; <see cref="MediaMetadata.Lyrics"/> carries the text alone and is
    /// what almost every caller actually touches. A read fills both.
    /// </para>
    /// <para>
    /// THE LIST IS THE AUTHORITY, WITH ONE EXCEPTION THAT EXISTS TO STOP A SILENT WRONG ANSWER.
    /// A caller who reads a file, assigns <c>Lyrics</c> and writes it back has plainly asked for
    /// the lyrics to change; if the list simply won, their edit would be dropped and the OLD
    /// lyrics written, which is worse than an error. So when <c>Lyrics</c> holds text that no
    /// frame in the list holds, it is treated as an edit of the first frame - keeping that
    /// frame's language and descriptor, which the field has no room for.
    /// </para>
    /// <para>
    /// CLEARING <c>Lyrics</c> DELETES NOTHING, deliberately, and clearing the list is how lyrics
    /// are removed. The field is null on plenty of objects that were never read from a file, and
    /// treating absence as an instruction to delete is how a caller fixing a title loses the
    /// lyrics - which is the exact failure this whole file is correcting.
    /// </para>
    /// <para>
    /// A FILE WITH NO MODELLED FRAME AND A BARE <c>Lyrics</c> GETS LANGUAGE "XXX", which is the
    /// specification's own code for an unknown language. That case is a lyric that came from a
    /// container which does not record one - MP4's `©lyr` and a Vorbis LYRICS comment are both
    /// language-free - so "eng" would be this method inventing a fact about the file.
    /// </para>
    /// </remarks>
    private static List<UnsynchronisedLyrics> Id3v2UnsynchronisedLyrics(MediaMetadata tags)
    {
        var frames = new List<UnsynchronisedLyrics>(tags.UnsynchronisedLyrics);

        if (frames.Count == 0)
        {
            if (!string.IsNullOrEmpty(tags.Lyrics))
                frames.Add(new UnsynchronisedLyrics(UnknownLanguage, "", tags.Lyrics));

            return frames;
        }

        if (!string.IsNullOrEmpty(tags.Lyrics) && !frames.Exists(f => f.Text == tags.Lyrics))
            frames[0] = frames[0] with { Text = tags.Lyrics };

        return frames;
    }

    /// <summary>
    /// The ratings a Vorbis comment can carry, added to the canonical names under the key the
    /// convention spells - or under the spelling the file already used.
    /// </summary>
    /// <remarks>
    /// WRITTEN IN THE MECHANISM GIVEN, WITH NO SCALE CONVERSION, which is the whole of the rule.
    /// A rating arrives with the scale of the field it came out of: POPM is a byte from 0 to 255
    /// with no specified mapping to stars, Vorbis RATING is a convention at 0 to 100, FMPS is a
    /// fraction from 0 to 1. Converting between them is a decision about what the user meant and
    /// nothing in the bytes supports making it, so each goes back only into the field it belongs
    /// to and a mechanism this container cannot hold is left in
    /// <see cref="MediaMetadata.Ratings"/>, readable and preserved and not invented into a scale
    /// it never had. That is the same rule <see cref="XtraAtomForRating"/> follows for MP4 and ASF.
    ///
    /// THE SPELLING THE FILE USED WINS, and it comes free: the canonical dictionary is
    /// case-insensitive, so assigning "RATING" over a file's existing "Rating" updates the value
    /// and keeps the stored key. A file tagged by something that writes "Rating" therefore keeps
    /// writing "Rating" and ends with ONE item rather than two spellings of one rating.
    ///
    /// The first rating of a mechanism wins, matching the reader's own TryAdd: a model carrying
    /// two VorbisRatings has a caller bug, and writing both would produce a comment block with two
    /// RATING items whose reader takes the first anyway.
    /// </remarks>
    private static void AddVorbisRatings(Dictionary<string, string> canonical, MediaMetadata tags)
    {
        Put(RatingMechanism.VorbisRating, "RATING");
        Put(RatingMechanism.VorbisFmpsRating, "FMPS_RATING");

        void Put(RatingMechanism mechanism, string key)
        {
            TrackRating? rating = tags.Ratings.Find(r => r.Mechanism == mechanism);

            if (rating is null)
                return;

            // A rating with no value is not a rating. Refused rather than written as an empty
            // comment, which reads back as a rating of nothing and is worse than its absence.
            if (string.IsNullOrEmpty(rating.RawValue))
            {
                throw new ArgumentException(
                    $"A {mechanism} rating carries its value as text and this one is empty. The "
                    + "raw value is what this library writes - there is nothing here to derive a "
                    + "rating from - so an empty one has no form that could be written. The file "
                    + "has not been modified.", nameof(tags));
            }

            canonical[key] = rating.RawValue;
        }
    }

    private static Dictionary<string, string> ToCanonical(MediaMetadata tags)
    {
        var canonical = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        void Add(string key, string? value)
        {
            if (!string.IsNullOrEmpty(value))
                canonical[key] = value;
        }

        // A FIELD WHOSE NAME DEPENDS ON WHAT THE FILE ALREADY CALLS IT.
        //
        // The twelve fields above this method have one canonical name each, shared by every
        // container, so writing that name back is lossless. BPM, grouping, compilation and the
        // five sort fields do not: ffmpeg's own tables give the sort fields TWO canonical names
        // (`title-sort` from id3v2.c, `sort_name` from mov.c), give BPM none at all, and leave
        // TSO2 and TSOC unmapped - so there is no single name that is right everywhere.
        //
        // Writing a fixed name produced duplicates, measured rather than feared. A title-only
        // edit of a FLAC carrying TITLESORT, ALBUMARTISTSORT and BPM came back carrying all three
        // AND a title-sort, a TSO2 and a TBPM - six keys for three fields, three of them ID3v2
        // frame ids sitting in a Vorbis comment, because the native keys pass through CustomTags
        // untouched while the field was emitted under a name of this method's choosing.
        //
        // So the file decides. If it already spells the field, the value goes back under THAT
        // key - no second key, no rename, and a caller that changed the field still overwrites
        // the stale value rather than being ignored. Only a file that does not mention the field
        // gets the first name in the list, which is ffmpeg's canonical one wherever ffmpeg has
        // one.
        //
        // A FILE THAT HAS NEVER HAD A SORT NAME GETS `title-sort`, NOT `TITLESORT`, and that is
        // the user's decision rather than this method's default. It is the divergence from every
        // other tagger, and it is taken deliberately: every other spelling in this project is
        // the one ffmpeg's own table gives, the readers find all of them whoever wrote the file,
        // and a port that writes what ffmpeg writes can be checked against ffmpeg.
        //
        // The cost is real and is stated rather than hidden: a FLAC newly given a sort name
        // here will not sort in a tagger that looks only for TITLESORT. It is also bounded,
        // because a file that already spells the field keeps its own spelling by the rule
        // above - so this applies only to a field the file did not have at all.
        // CanonicalExtrasTests asserts both halves of that, in both directions.
        void AddPromoted(string[] keys, string? value)
        {
            if (string.IsNullOrEmpty(value))
                return;

            foreach (string key in keys)
            {
                if (tags.CustomTags.ContainsKey(key))
                {
                    canonical[key] = value;
                    return;
                }
            }

            canonical[keys[0]] = value;
        }

        Add("title", tags.Title);
        Add("artist", tags.Artist);
        Add("album", tags.Album);
        Add("album_artist", tags.AlbumArtist);
        Add("composer", tags.Composer);
        Add("genre", tags.Genre);
        Add("date", tags.Year);
        Add("comment", tags.Comment);
        Add("copyright", tags.Copyright);
        Add("encoder", tags.Encoder);

        // THE FOUR PROMOTED FIELDS HAVE TO BE ADDED HERE TOO, and the reason is worth stating
        // because it is the hazard of promoting a field at all. Before they were fields, a
        // publisher read out of a file sat in CustomTags, and the loop at the bottom of this
        // method copied CustomTags through - so a read-modify-write kept it without anybody
        // writing code for it. Mapping them to fields takes them out of that dictionary, so the
        // same round trip would have DROPPED them: a user who edited a title would have lost the
        // label. Id3v2Writer already knew all four names - TPUB, TPE3, TENC, TLAN - and was
        // simply never handed them.
        Add("publisher", tags.Publisher);
        Add("performer", tags.Performer);
        Add("encoded_by", tags.EncodedBy);
        Add("language", tags.Language);

        // THE SAME HAZARD AS THE FOUR ABOVE, EIGHT MORE TIMES. These were all in CustomTags
        // until they became fields, so a read-modify-write carried them through the loop at the
        // bottom of this method without anybody writing code for it; promoting them takes them
        // out of that dictionary, so leaving them out here would mean a user who edited a title
        // lost the album's sort name. The comment above records that exact loss happening once
        // already.
        //
        // WHICH SPELLING TO WRITE, where ffmpeg's own tables disagree with each other. The
        // ID3v2 spellings are used - `title-sort` rather than `sort_name` - because the
        // per-container writers convert canonical to native and ID3v2's table is the one that
        // has entries for these; an unrecognised key becomes a TXXX frame, which is also what
        // ffmpeg does with it. The MP4 spelling is read as well as written (see
        // CanonicalTags.Apply, where both are cases) so a file written here and read back
        // through any container round-trips whichever name its writer chose.
        // UNDER THE SPELLING THE FILE ALREADY USES, which is the whole of AddPromoted below.
        AddPromoted(CanonicalTags.GroupingKeys, tags.Grouping);
        AddPromoted(CanonicalTags.SortTitleKeys, tags.SortTitle);
        AddPromoted(CanonicalTags.SortArtistKeys, tags.SortArtist);
        AddPromoted(CanonicalTags.SortAlbumKeys, tags.SortAlbum);
        AddPromoted(CanonicalTags.SortAlbumArtistKeys, tags.SortAlbumArtist);
        AddPromoted(CanonicalTags.SortComposerKeys, tags.SortComposer);

        if (tags.Bpm is int bpm)
        {
            AddPromoted(CanonicalTags.BpmKeys,
                        bpm.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        // 1 or absent, never 0, which is iTunes' own rule for this flag and the reason the field
        // is nullable: writing 0 would turn "this file declines to say" into a stated no.
        if (tags.Compilation is not null)
            AddPromoted(CanonicalTags.CompilationKeys, tags.Compilation is true ? "1" : "0");

        // "5/12" when a total is known and "5" when it is not, which is the shape the reader parses
        // and ffprobe reports. Writing "5/0" would read back as a total of zero.
        //
        // A TOTAL WITH NO NUMBER IS A REAL CASE AND USED TO BE DROPPED. Requiring the number to be
        // non-zero meant that a file whose TPOS says "/1" - a disc total of one on a release that
        // never numbered its discs, which is what one of the user's own files holds - round-tripped
        // to nothing at all, and the frame was then destroyed by the write. The shape the reader
        // parses for that is "/1", so that is what goes back.
        if (tags.TrackNumber > 0 || tags.TrackTotal > 0)
            Add("track", Pair(tags.TrackNumber, tags.TrackTotal));

        if (tags.DiscNumber > 0 || tags.DiscTotal > 0)
            Add("disc", Pair(tags.DiscNumber, tags.DiscTotal));

        foreach ((string key, string value) in tags.CustomTags)
            if (!canonical.ContainsKey(key))
                canonical[key] = value;

        return canonical;

        // "5/12", "5", or "/12" when only a total is known. Never "5/0", which reads back as a
        // total of zero rather than as a total nobody stated.
        static string Pair(int number, int total)
        {
            string left = number > 0
                ? number.ToString(System.Globalization.CultureInfo.InvariantCulture)
                : string.Empty;

            return total > 0
                ? $"{left}/{total.ToString(System.Globalization.CultureInfo.InvariantCulture)}"
                : left;
        }
    }
}
