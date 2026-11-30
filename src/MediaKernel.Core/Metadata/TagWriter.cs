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
using System.IO;

namespace MediaKernel.Core.Metadata;

/// <summary>How a tag should be written, where the format allows a choice.</summary>
public sealed class TagWriteOptions
{
    /// <summary>
    /// The ID3v2 minor version to write: 3 or 4.
    /// </summary>
    /// <remarks>
    /// THREE BY DEFAULT, which is ffmpeg's default too, and the reason is compatibility rather than
    /// merit: v2.4 is the better specification - a single TDRC date instead of TYER plus TDAT,
    /// UTF-8 instead of UTF-16 - and v2.3 is what every player reads. A library tool that writes
    /// v2.4 by default will eventually meet a car stereo that shows nothing.
    ///
    /// The choice is visible in the output and the gate holds both: v2.3 splits a date into TYER
    /// and TDAT and writes UTF-16+BOM for non-ASCII, v2.4 writes TDRC and UTF-8, and the frame ids
    /// are compared against the ones ffmpeg writes for the same values.
    /// </remarks>
    public int Id3v2Version { get; init; } = 3;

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
public static class TagWriter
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
    private static byte[] ExistingCovrAtom(Stream file, MovAtomSpan moov)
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

        List<MovAtomSpan> entries = MovTagWriter.ReadAtoms(file, ilst.PayloadOffset, ilst.End);

        return MovTagWriter.Find(entries, "covr") is { } covr
            ? ReadRange(file, covr.Offset, covr.End)
            : [];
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
                                                         TagWriteOptions options)
    {
        var prepared = new List<PreparedPicture>();

        if (tags.Pictures.Count > 0)
        {
            foreach (EmbeddedPicture picture in tags.Pictures)
                prepared.Add(PicturePreparer.Prepare(picture, constraints,
                                                     options.PictureBudgetBytes));

            return prepared;
        }

        if (tags.AlbumArt is { Length: > 0 } art)
            prepared.Add(PicturePreparer.Prepare(
                new EmbeddedPicture
                {
                    Type = PictureType.FrontCover,
                    MimeType = tags.AlbumArtMimeType,
                    Data = art,
                },
                constraints, options.PictureBudgetBytes));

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
                return WriteOgg(filePath, tags);

            case ".wav":
            case ".wave":
                return WriteWav(filePath, tags, options);

            case ".aif":
            case ".aiff":
            case ".aifc":
                return WriteAiff(filePath, tags, options);

            default:
                throw new NotSupportedException(
                    $"Tag writing is not implemented for '{extension}'. Returning without writing " +
                    "would be indistinguishable from a successful write, which for a library tool " +
                    "means a user's edit disappearing silently. Implemented so far: .mp3 (ID3v2 " +
                    "and the trailing ID3v1), .flac (Vorbis comment), the MP4 family (ilst), " +
                    "the ASF family (Content Description and Extended Content Description), " +
                    "the Ogg family (a rebuilt logical bitstream), .wav (a LIST/INFO chunk and " +
                    "an id3 chunk) and the AIFF family (an ID3 chunk). An " +
                    "APE tag is written through WriteApeTag instead, because it coexists with " +
                    "whatever a file's primary mechanism is rather than replacing it.");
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

        long oldHeaderBytes = (long)BinaryPrimitives.ReadUInt64LittleEndian(original.AsSpan(16, 8));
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

        byte[] extendedContent = AsfTagWriter.BuildExtendedContentDescription(
            AsfTagWriter.ToAsfNames(canonical));

        ReplaceOrAppend(children, AsfCommentGuid, contentDescription);
        ReplaceOrAppend(children, AsfExtendedContentGuid, extendedContent);

        // ---- the pictures, which live in the Metadata Object rather than beside the text -------
        //
        // Its value lengths are 32-bit where the extended content description's are 16-bit, so
        // this is the only one of the two that can hold a real cover without it being scaled down
        // to satisfy an artefact of the chosen object. ffmpeg reads byte arrays from both through
        // the same path.
        List<PreparedPicture> asfPictures = PreparePictures(tags, AsfPictures, options);

        bool asfCallerSupplied = tags.Pictures.Count > 0 || tags.AlbumArt is { Length: > 0 };

        if (asfPictures.Count > 0 || options.Pictures == PicturePolicy.Remove)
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

            File.Move(temporary, filePath, overwrite: true);
        }
        catch
        {
            if (File.Exists(temporary))
            {
                try
                {
                    File.Delete(temporary);
                }
                catch (IOException)
                {
                    // The original is intact either way, which is the point of writing beside it.
                }
            }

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
    public static TagWriteResult WriteApeTag(
        string filePath, IEnumerable<KeyValuePair<string, string>> fields)
    {
        ArgumentException.ThrowIfNullOrEmpty(filePath);
        ArgumentNullException.ThrowIfNull(fields);

        if (!File.Exists(filePath))
            throw new FileNotFoundException(
                "TagWriter writes tags onto a file that already exists; it does not create one.",
                filePath);

        // Built before anything is opened for writing, so a failure to encode leaves the file
        // untouched - the same order of operations the ID3v2 path uses and for the same reason.
        byte[] tag = ApeTagWriter.BuildTag(fields);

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

            File.Move(temporary, filePath, overwrite: true);
        }
        catch
        {
            // A failed write must not leave the half-built file beside the original, where the
            // next attempt would find it.
            if (File.Exists(temporary))
            {
                try { File.Delete(temporary); }
                catch (IOException) { /* the original is intact either way, which is the point. */ }
            }

            throw;
        }

        return new TagWriteResult(
            WroteInPlace: false,
            BytesWritten: tag.Length,
            FileLength: new FileInfo(filePath).Length);
    }

    private static TagWriteResult WriteId3v2(string filePath, MediaMetadata tags,
                                             TagWriteOptions options)
    {
        long audioStart, audioEnd;
        bool hadId3v1;
        List<byte[]> carriedPictures = [];

        using (FileStream probe = File.OpenRead(filePath))
        {
            audioStart = Id3v2TagLength(probe);
            hadId3v1 = HasId3v1(probe);

            // Harvested from the tag about to be replaced, and only when the caller said nothing
            // about pictures. Supplying pictures is an instruction and replaces what was there;
            // saying nothing is not an instruction to delete.
            if (options.Pictures == PicturePolicy.Keep
                && tags.Pictures.Count == 0 && tags.AlbumArt is not { Length: > 0 })
            {
                carriedPictures = ExistingApicFrames(probe, options.Id3v2Version);
            }

            // The audio ENDS before a trailing ID3v1 tag, which is the other half of knowing where
            // it begins. Copying those 128 bytes along with the audio and then appending a new
            // ID3v1 block would leave the file with two of them.
            audioEnd = hadId3v1 ? probe.Length - Id3v1Writer.TagSize : probe.Length;
        }

        Dictionary<string, string> canonical = ToCanonical(tags);

        // Built before anything is opened for writing, so a failure leaves the file alone - and
        // that matters more for the pictures than for the text, because a conversion can refuse.
        List<PreparedPicture> pictures = PreparePictures(tags, Id3v2Pictures, options);

        byte[] tag = Id3v2Writer.BuildTag(canonical, options.Id3v2Version, pictures: pictures,
                                         verbatimFrames: carriedPictures);

        // The trailing tag, from the SAME native ids the ID3v2 frames were built from, so the two
        // cannot disagree about what a field is called. Only when the file already had one.
        byte[]? id3v1 = hadId3v1 && options.Id3v1 == Id3v1Policy.Update
            ? Id3v1Writer.BuildTag(Id3v2Writer.NativeFrameIds(canonical, options.Id3v2Version))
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
            byte[] region = Id3v2Writer.BuildTag(canonical, options.Id3v2Version,
                                                 paddingBytes: (int)audioStart - tag.Length
                                                               + Id3v2Writer.MinimumPadding,
                                                 pictures: pictures,
                                                 verbatimFrames: carriedPictures);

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
                using var file = new FileStream(filePath, FileMode.Open, FileAccess.Write,
                                                FileShare.None);
                file.Write(region);

                if (id3v1 is not null)
                {
                    file.Position = audioEnd;
                    file.Write(id3v1);
                }

                file.Flush(flushToDisk: true);

                return new TagWriteResult(WroteInPlace: true,
                    BytesWritten: region.Length + (id3v1?.Length ?? 0),
                    FileLength: file.Length);
            }
        }

        try
        {
            using (FileStream source = File.OpenRead(filePath))
            using (var destination = new FileStream(temporary, FileMode.CreateNew,
                                                    FileAccess.Write, FileShare.None))
            {
                destination.Write(tag);

                source.Position = audioStart;
                CopyExactly(source, destination, audioEnd - audioStart);

                if (id3v1 is not null)
                    destination.Write(id3v1);

                // Flushed to the device before the move, not just out of our buffers: the point of
                // writing beside and renaming is that a crash leaves one intact file, and that
                // only holds if the new file's contents are really on disk first.
                destination.Flush(flushToDisk: true);
            }

            File.Move(temporary, filePath, overwrite: true);

            return new TagWriteResult(WroteInPlace: false,
                BytesWritten: new FileInfo(filePath).Length,
                FileLength: new FileInfo(filePath).Length);
        }
        catch
        {
            // The original is still untouched at every point this can be reached, so cleaning up
            // the temporary is all that is left to do - and a failure to delete it must not mask
            // the error that brought us here.
            try
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }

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
    private static TagWriteResult WriteOgg(string filePath, MediaMetadata tags)
    {
        OggFileWriter.Write(filePath, ToCanonical(tags));

        long length = new FileInfo(filePath).Length;

        return new TagWriteResult(WroteInPlace: false, BytesWritten: length, FileLength: length);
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

        List<byte[]> carriedPictures = CarriedChunkPictures(
            original, chunks, "id3 ", "ID3 ", tags, options);

        List<PreparedPicture> pictures = PreparePictures(tags, Id3v2Pictures, options);

        byte[] id3Chunk = BuildId3Chunk("id3 ", canonical, pictures, carriedPictures, options,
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

        ReplaceFileAtomically(filePath, output);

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

        List<byte[]> carriedPictures = CarriedChunkPictures(
            original, chunks, "ID3 ", "id3 ", tags, options);

        List<PreparedPicture> pictures = PreparePictures(tags, Id3v2Pictures, options);

        byte[] id3Chunk = BuildId3Chunk("ID3 ", canonical, pictures, carriedPictures, options,
                                        bigEndian: true);

        using var rebuilt = new MemoryStream(original.Length + id3Chunk.Length);

        rebuilt.Write(original, 0, 12);

        foreach (ChunkedFileEntry chunk in chunks)
        {
            if (chunk.Id is "ID3 " or "id3 ")
                continue;

            rebuilt.Write(original, chunk.Offset, chunk.TotalSize);
        }

        rebuilt.Write(id3Chunk);

        byte[] output = rebuilt.ToArray();

        BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(4, 4), (uint)(output.Length - 8));

        ReplaceFileAtomically(filePath, output);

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
                                        List<byte[]> carriedPictures,
                                        TagWriteOptions options, bool bigEndian)
    {
        byte[] tag = Id3v2Writer.BuildTag(canonical, options.Id3v2Version, pictures: pictures,
                                         verbatimFrames: carriedPictures);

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
    /// The APIC frames already in the file's ID3 chunk, when the caller said nothing about
    /// pictures.
    /// </summary>
    /// <remarks>
    /// Same rule as every other container here: supplying pictures is an instruction and replaces
    /// what was there, while saying nothing is not an instruction to delete. Both spellings of the
    /// chunk name are looked for, because <c>wavdec.c</c> accepts <c>id3 </c> and <c>ID3 </c> and
    /// a file may carry either.
    /// </remarks>
    private static List<byte[]> CarriedChunkPictures(byte[] file, List<ChunkedFileEntry> chunks,
                                                     string preferred, string alternate,
                                                     MediaMetadata tags, TagWriteOptions options)
    {
        if (options.Pictures != PicturePolicy.Keep
            || tags.Pictures.Count > 0 || tags.AlbumArt is { Length: > 0 })
        {
            return [];
        }

        int index = chunks.FindIndex(c => c.Id == preferred);
        if (index < 0)
            index = chunks.FindIndex(c => c.Id == alternate);

        if (index < 0)
            return [];

        ChunkedFileEntry chunk = chunks[index];

        using var stream = new MemoryStream(file, chunk.DataOffset, chunk.DataSize,
                                            writable: false);

        return ExistingApicFrames(stream, options.Id3v2Version);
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
    private static void ReplaceFileAtomically(string filePath, byte[] contents)
    {
        string directory = Path.GetDirectoryName(Path.GetFullPath(filePath))
            ?? throw new InvalidOperationException(
                $"'{filePath}' has no containing directory, so there is nowhere to write the " +
                "temporary file that keeps this operation safe.");

        string temporary = Path.Combine(directory,
            $"{Path.GetFileName(filePath)}.mediakernel-{Guid.NewGuid():N}.tmp");

        try
        {
            using (var destination = new FileStream(temporary, FileMode.CreateNew,
                                                    FileAccess.Write, FileShare.None))
            {
                destination.Write(contents);
                destination.Flush(flushToDisk: true);
            }

            File.Move(temporary, filePath, overwrite: true);
        }
        catch
        {
            if (File.Exists(temporary))
            {
                try
                {
                    File.Delete(temporary);
                }
                catch (IOException)
                {
                    // The write already failed; losing the temporary file as well is the lesser
                    // problem and must not replace the real exception with its own.
                }
            }

            throw;
        }
    }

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

        // Prepared before anything is opened for writing, and before the in-place decision, since
        // a conversion or a 16 MiB refusal must leave the file untouched.
        List<PreparedPicture> pictures = PreparePictures(tags, FlacPictures, options);
        VorbisCommentWriter.ValidateFlacPictureSet(pictures);

        bool hasPictureBlocks = blocks.Exists(
            b => b.Type == VorbisCommentWriter.BlockTypePicture);

        // WHETHER THE PICTURE BLOCKS ARE CHANGING AT ALL, which decides whether the in-place path
        // is even allowed. Supplying pictures replaces whatever the file had, and removal drops
        // them; either way the metadata chain's shape changes and the comment region alone cannot
        // express it.
        bool picturesChanging = pictures.Count > 0
                             || (options.Pictures == PicturePolicy.Remove && hasPictureBlocks);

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
                    canonical, isLast: false);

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

                    using var file = new FileStream(filePath, FileMode.Open, FileAccess.Write,
                                                    FileShare.None);
                    file.Position = start;
                    file.Write(comment);
                    file.Write(padding);
                    file.Flush(flushToDisk: true);

                    return new TagWriteResult(WroteInPlace: true,
                        BytesWritten: comment.Length + padding.Length,
                        FileLength: file.Length);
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

                // The comment, then the pictures, with the LAST-BLOCK FLAG on whichever is
                // genuinely last. Setting it on the comment while pictures follow hides every one
                // of them; leaving it off the final picture sends readers into the audio hunting
                // for another block header. A padding block after them would be tidier for a
                // future write and is deliberately NOT written: ffmpeg's own FLAC muxer writes
                // padding only when asked, and a writer that silently grows every file it touches
                // is a writer nobody expects.
                destination.Write(VorbisCommentWriter.BuildFlacCommentBlock(
                    canonical, isLast: pictures.Count == 0));

                for (int i = 0; i < pictures.Count; i++)
                    destination.Write(VorbisCommentWriter.BuildFlacPictureBlock(
                        pictures[i], isLast: i == pictures.Count - 1));

                source.Position = audioStart;
                CopyExactly(source, destination, source.Length - audioStart);

                destination.Flush(flushToDisk: true);
            }

            File.Move(temporary, filePath, overwrite: true);

            return new TagWriteResult(WroteInPlace: false,
                BytesWritten: new FileInfo(filePath).Length,
                FileLength: new FileInfo(filePath).Length);
        }
        catch
        {
            try
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }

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

        using (var file = new FileStream(filePath, FileMode.Open, FileAccess.ReadWrite,
                                         FileShare.None))
        {
            List<MovAtomSpan> top = MovTagWriter.ReadAtoms(file, 0, file.Length);

            MovAtomSpan moov = MovTagWriter.Find(top, "moov")
                ?? throw new InvalidDataException(
                    $"'{filePath}' has no moov atom, so there is nowhere for metadata to live and " +
                    "nothing here will invent a place for it.");

            // The existing covr, carried forward whole when the caller said nothing about
            // pictures. The ilst is rebuilt from scratch, so without this an MP4 retagged for its
            // title would lose its cover art exactly as an MP3 did - the same bug, and it is
            // avoided the same way, by copying the atom rather than re-deriving it.
            byte[] carriedCover = !callerSuppliedPictures && options.Pictures == PicturePolicy.Keep
                ? ExistingCovrAtom(file, moov)
                : [];

            byte[] ilst = MovTagWriter.BuildIlst(canonical, pictures, carriedCover);

            // The new moov, built in memory from the old one with the ilst replaced. Built before
            // anything is written, so a failure leaves the file untouched.
            byte[] newMoov = RebuildMoovWithIlst(file, moov, ilst);

            long delta = newMoov.Length - moov.Length;
            bool moovIsLast = top[^1].Type == "moov";

            // ---- route 1: moov is last, so nothing follows it to push ----------------------
            if (moovIsLast)
            {
                file.Position = moov.Offset;
                file.Write(newMoov);

                // Shorter than before: the file has to end here, or the tail of the old moov
                // stays behind and a reader walks into it looking for another atom.
                if (delta < 0)
                    file.SetLength(moov.Offset + newMoov.Length);

                file.Flush(flushToDisk: true);

                return new TagWriteResult(WroteInPlace: true,
                    BytesWritten: newMoov.Length, FileLength: file.Length);
            }

            // ---- route 2: a free atom right after moov can absorb the difference ------------
            int moovIndex = top.FindIndex(a => a.Type == "moov");
            MovAtomSpan? free = moovIndex >= 0 && moovIndex + 1 < top.Count
                                && top[moovIndex + 1].Type is "free" or "skip"
                ? top[moovIndex + 1]
                : null;

            if (free is not null)
            {
                // The free atom's new length, which must still carry its own eight-byte header.
                long newFreeLength = free.Value.Length - delta;

                if (newFreeLength >= 8)
                {
                    file.Position = moov.Offset;
                    file.Write(newMoov);
                    file.Write(MovTagWriter.FreeAtom((int)newFreeLength));
                    file.Flush(flushToDisk: true);

                    return new TagWriteResult(WroteInPlace: true,
                        BytesWritten: (int)(newMoov.Length + newFreeLength),
                        FileLength: file.Length);
                }
            }

            // ---- route 3: move the media, and shift every chunk offset by exactly that ------
            return MoveMediaAndShiftOffsets(file, filePath, top, moov, newMoov, delta);
        }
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
                                                           byte[] newMoov, long delta)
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

                file.Position = oldMoovEnd;
                CopyExactly(file, destination, file.Length - oldMoovEnd);

                destination.Flush(flushToDisk: true);
            }

            long length = file.Length + delta;

            // Closed before the move, because Windows will not rename over an open file.
            file.Dispose();
            File.Move(temporary, filePath, overwrite: true);

            return new TagWriteResult(WroteInPlace: false, BytesWritten: length,
                                      FileLength: length);
        }
        catch
        {
            if (File.Exists(temporary))
                File.Delete(temporary);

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
    private static byte[] RebuildMoovWithIlst(Stream file, MovAtomSpan moov, byte[] ilst)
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
            newUdta = MovTagWriter.Wrap("udta", meta);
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
                    [.. ReadRange(file, udta.Value.PayloadOffset, udta.Value.End), .. built]);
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

                var udtaBody = new List<byte>();
                foreach (MovAtomSpan child in udtaChildren)
                {
                    udtaBody.AddRange(child.Type == "meta"
                        ? newMeta
                        : ReadRange(file, child.Offset, child.End));
                }

                newUdta = MovTagWriter.Wrap("udta", udtaBody.ToArray());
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
    /// The complete APIC frames an existing ID3v2 tag holds, as raw bytes including their headers.
    /// </summary>
    /// <remarks>
    /// CARRIED FORWARD VERBATIM RATHER THAN PARSED AND REBUILT, and that is the whole point. The
    /// frame already says what its encoding is, how its description terminates, which MIME type it
    /// declares and what its picture type byte is; copying the bytes preserves every one of those
    /// exactly, including anything this writer would not have chosen - an ID3v2.2 `PIC` frame's
    /// three-character format code, a description in an encoding we downgrade, a MIME type spelled
    /// `image/jpg`. Parsing and re-emitting would quietly normalise all of it, and each
    /// normalisation is a chance to lose a picture that was working.
    ///
    /// It is also the only approach that cannot re-encode the image. The bytes in, the bytes out.
    ///
    /// Only the frame id and its size are read, which is the least this can depend on. A frame
    /// whose declared size runs past the tag is left behind rather than copied, because a frame
    /// header that disagrees with its own tag cannot be trusted to say where the next one starts -
    /// and this walk stops there rather than guessing, since every later frame's position came from
    /// the one before it.
    /// </remarks>
    private static List<byte[]> ExistingApicFrames(Stream stream, int version)
    {
        var frames = new List<byte[]>();

        stream.Position = 0;
        Span<byte> header = stackalloc byte[10];

        if (stream.Read(header) < 10 || header[0] != 'I' || header[1] != 'D' || header[2] != '3')
            return frames;

        int major = header[3];

        // ID3v2.2 frames have a 6-byte header and three-character ids, a different shape entirely.
        // Nothing in the corpus writes one, but "the corpus proves existence, never limits" cuts
        // both ways: rather than guess at a layout this has never been tested against, a v2.2 tag
        // is left alone and its pictures are not carried forward. The caller's own pictures still
        // write normally.
        if (major != 3 && major != 4)
            return frames;

        int size = ((header[6] & 0x7F) << 21) | ((header[7] & 0x7F) << 14) |
                   ((header[8] & 0x7F) << 7) | (header[9] & 0x7F);

        byte[] body = new byte[size];

        if (stream.ReadAtLeast(body, size, throwOnEndOfStream: false) < size)
            return frames;

        int at = 0;

        // An extended header, if the flags claim one, sits before the first frame.
        if ((header[5] & 0x40) != 0 && size >= 4)
        {
            int extended = major == 4
                ? ((body[0] & 0x7F) << 21) | ((body[1] & 0x7F) << 14) |
                  ((body[2] & 0x7F) << 7) | (body[3] & 0x7F)
                : ReadBigEndian32(body, 0) + 4;

            if (extended < 0 || extended > size)
                return frames;

            at = extended;
        }

        while (at + 10 <= size)
        {
            // Padding: a NUL where a frame id should be means the frames have ended.
            if (body[at] == 0)
                break;

            int frameSize = major == 4
                ? ((body[at + 4] & 0x7F) << 21) | ((body[at + 5] & 0x7F) << 14) |
                   ((body[at + 6] & 0x7F) << 7) | (body[at + 7] & 0x7F)
                : ReadBigEndian32(body, at + 4);

            if (frameSize < 0 || at + 10 + frameSize > size)
                break;

            if (body[at] == 'A' && body[at + 1] == 'P' && body[at + 2] == 'I' && body[at + 3] == 'C')
            {
                byte[] frame = new byte[10 + frameSize];
                Array.Copy(body, at, frame, 0, frame.Length);

                // The size field is re-encoded for the version being written, since v2.3 sizes are
                // plain big-endian and v2.4's are sync-safe. Everything after the header - the
                // encoding byte, the MIME type, the type byte, the description and the image - is
                // untouched, which is what makes this a copy rather than a rebuild.
                byte[] reSized = version == 3
                    ? Id3v2Writer.BigEndianSize(frameSize)
                    : Id3v2Writer.SyncSafeSize(frameSize);

                Array.Copy(reSized, 0, frame, 4, 4);
                frames.Add(frame);
            }

            at += 10 + frameSize;
        }

        return frames;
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
    private static Dictionary<string, string> ToCanonical(MediaMetadata tags)
    {
        var canonical = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        void Add(string key, string? value)
        {
            if (!string.IsNullOrEmpty(value))
                canonical[key] = value;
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

        // "5/12" when a total is known and "5" when it is not, which is the shape the reader parses
        // and ffprobe reports. Writing "5/0" would read back as a total of zero.
        if (tags.TrackNumber > 0)
            Add("track", tags.TrackTotal > 0
                ? $"{tags.TrackNumber}/{tags.TrackTotal}"
                : tags.TrackNumber.ToString(System.Globalization.CultureInfo.InvariantCulture));

        if (tags.DiscNumber > 0)
            Add("disc", tags.DiscTotal > 0
                ? $"{tags.DiscNumber}/{tags.DiscTotal}"
                : tags.DiscNumber.ToString(System.Globalization.CultureInfo.InvariantCulture));

        foreach ((string key, string value) in tags.CustomTags)
            if (!canonical.ContainsKey(key))
                canonical[key] = value;

        return canonical;
    }
}
