// The part of the tag writer that changes loudness figures and nothing else. The other writers go
// through MediaMetadata; this one goes through the entries as they are stored, so what it was not
// asked about cannot change. The file surgery is shared with them.

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace MediaKernel.Core.Metadata;

public static partial class TagWriter
{
    /// <summary>Makes the change, or returns null when the file says it all already.</summary>
    internal static TagWriteResult? EditLoudness(string filePath, LoudnessEdit edit, TagWriteOptions options)
    {
        if (!File.Exists(filePath))
            throw new FileNotFoundException("There is no such file to tag.", filePath);

        switch (Path.GetExtension(filePath).ToLowerInvariant())
        {
            case ".mp3":
                return EditMp3Loudness(filePath, edit, options);

            case ".flac":
            {
                (List<FlacMetadataBlock> blocks, long audioStart) = FlacBlocks(filePath);
                List<StoredComment> comments = FlacComments(filePath, blocks, out string? vendor);

                return EditComments(comments, edit, opus: false)
                    ? CommitFlac(filePath, blocks, audioStart, Stored(comments, vendor), [], false, options)
                    : null;
            }

            case ".ogg" or ".oga" or ".opus":
            {
                List<StoredComment> comments = OggStoredComments(filePath);

                if (!EditComments(comments, edit, IsOpus(filePath)))
                    return null;

                OggFileWriter.Write(filePath, Stored(comments), options.BeforeCommit);
                long length = new FileInfo(filePath).Length;
                return new TagWriteResult(WroteInPlace: false, BytesWritten: length, FileLength: length);
            }

            case ".m4a" or ".m4b" or ".mp4" or ".m4v":
            {
                using var file = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                (List<MovAtomSpan> top, MovAtomSpan moov) = Moov(file, filePath);
                List<IlstEntry> entries = ExistingIlst(file, moov);

                if (!edit.Apply(entries, NameOf, (name, text, old) =>
                        new IlstEntry("----", MovTagWriter.FieldAtom(name, text, old)!, new()),
                        mayAdd: true, lowerCase: true))
                {
                    return null;
                }

                return CommitMov(file, filePath, top, moov,
                                 MovTagWriter.Wrap("ilst", [.. entries.SelectMany(e => e.Bytes)]), null, options);
            }

            case ".wma" or ".asf" or ".wmv":
            {
                byte[] original = File.ReadAllBytes(filePath);
                List<byte[]> children = AsfChildren(original, out long headerBytes);
                List<AsfDescriptor> descriptors = AsfDescriptors(children);

                if (!edit.Apply(descriptors, d => (d.Name, TextOf(d)),
                                (name, text, _) => AsfTagWriter.Descriptor(name, text), mayAdd: true))
                {
                    return null;
                }

                ReplaceOrAppend(children, AsfExtendedContentGuid,
                                AsfTagWriter.BuildExtendedContentDescription(descriptors));
                return CommitAsf(filePath, original, headerBytes, children, options);
            }

            case ".ape" or ".wv" or ".tta":
            {
                List<StoredItem> items = ApeStoredItems(filePath) ?? OnlyOldTag(filePath)
                    .Select(f => new StoredItem(ApeItem.Text(f.Key, f.Value))).ToList();

                return EditItems(items, edit)
                    ? WriteApeItems(filePath, items.ConvertAll(i => i.Item), options.BeforeCommit)
                    : null;
            }

            case ".wav" or ".wave":
                return EditChunkLoudness(filePath, edit, options, bigEndian: false);

            case ".aif" or ".aiff" or ".aifc":
                return EditChunkLoudness(filePath, edit, options, bigEndian: true);

            default:
                throw new NotSupportedException(
                    $"Loudness figures cannot be written to '{Path.GetExtension(filePath)}' files.");
        }
    }

    /// <summary>What a file says, from the same entries that would be changed.</summary>
    internal static LoudnessFigures ReadLoudness(string filePath)
    {
        var entries = new List<(string, string?)>();

        void Add((string Name, string? Text)? entry)
        {
            if (entry is { } e)
                entries.Add(e);
        }

        switch (Path.GetExtension(filePath).ToLowerInvariant())
        {
            case ".mp3":
            {
                using FileStream probe = OpenShared(filePath);
                HarvestedTag? tag = null;

                try
                {
                    tag = HarvestOldTag(probe, 3);
                }
                catch (NotSupportedException)
                {
                    // An ID3v2.2 tag, which can be read and not rewritten.
                    entries.AddRange(FromTheReader(filePath));
                }

                List<StoredFrame> frames = tag?.Frames.ConvertAll(f => new StoredFrame(f.CarriedBytes)) ?? [];
                frames.ForEach(f => Add(UserText(f, 3)));

                if (ApeTag.TryRead(probe, out ApeTags ape, stepOverTrailingTags: true))
                    ape.Items.ForEach(i => Add(TextOf(i)));

                foreach (StoredFrame frame in frames)
                    entries.AddRange(OldFrameFigures(frame.Bytes));
                break;
            }

            case ".flac":
                FlacComments(filePath, FlacBlocks(filePath).Blocks, out _).ForEach(c => Add((c.Name, c.Value)));
                break;

            case ".ogg" or ".oga" or ".opus":
                OggStoredComments(filePath).ForEach(c => Add((c.Name, c.Value)));
                break;

            case ".m4a" or ".m4b" or ".mp4" or ".m4v":
            {
                using FileStream file = OpenShared(filePath);
                ExistingIlst(file, Moov(file, filePath).Moov).ForEach(e => Add(NameOf(e)));
                break;
            }

            default:
                entries.AddRange(FromTheReader(filePath));
                break;
        }

        return LoudnessEdit.Figures(entries);
    }

    private static FileStream OpenShared(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    /// <summary>The figures as <see cref="MetadataReader"/> has them.</summary>
    private static IEnumerable<(string, string?)> FromTheReader(string path)
    {
        MediaMetadata tags = new MetadataReader { ReadPictureData = false }.ReadFromFile(path);

        (string, double?)[] figures =
        [
            ("REPLAYGAIN_TRACK_GAIN", tags.ReplayGainTrack), ("REPLAYGAIN_TRACK_PEAK", tags.ReplayGainTrackPeak),
            ("REPLAYGAIN_ALBUM_GAIN", tags.ReplayGainAlbum), ("REPLAYGAIN_ALBUM_PEAK", tags.ReplayGainAlbumPeak),
        ];

        return figures.Where(f => f.Item2 is not null)
            .Select(f => (f.Item1, f.Item2?.ToString("R", CultureInfo.InvariantCulture)))
            .Concat(tags.CustomTags.Select(t => (t.Key, (string?)t.Value)));
    }

    // ---- comments ------------------------------------------------------------------------------

    private static bool EditComments(List<StoredComment> comments, LoudnessEdit edit, bool opus) =>
        edit.Apply(comments, c => (c.Name, c.Value), (name, text, _) => new StoredComment(name, text),
                   mayAdd: true, opus: opus);

    private static StoredComments Stored(List<StoredComment> comments, string? vendor = null) =>
        new(comments.Select(c => new KeyValuePair<string, string>(c.Name, c.Value))) { Vendor = vendor };

    private static List<StoredComment> OggStoredComments(string filePath)
    {
        using FileStream probe = OpenShared(filePath);
        return OggFileWriter.ReadComments(probe, out _).ConvertAll(c => new StoredComment(c.Key, c.Value));
    }

    /// <summary>Every comment of a FLAC or Ogg file as it is stored, in order.</summary>
    internal static List<KeyValuePair<string, string>> StoredCommentsOf(Stream file, bool flac)
    {
        file.Position = 0;
        if (!flac)
            return OggFileWriter.ReadComments(file, out _);

        var comments = new List<KeyValuePair<string, string>>();
        if (VorbisCommentWriter.TryReadBlocks(file, out List<FlacMetadataBlock> blocks, out _))
        {
            foreach (FlacMetadataBlock block in blocks.Where(b => b.Type == VorbisCommentWriter.BlockTypeVorbisComment))
                comments.AddRange(OggFileWriter.ParseComments(ReadRange(file, block.Offset + 4, block.Offset + block.TotalLength)));
        }
        return comments;
    }

    private static bool IsOpus(string filePath)
    {
        using FileStream probe = OpenShared(filePath);
        byte[] page = new byte[64];
        int read = probe.ReadAtLeast(page, page.Length, throwOnEndOfStream: false);
        return page.AsSpan(0, read).IndexOf("OpusHead"u8) >= 0;
    }

    private static (List<FlacMetadataBlock> Blocks, long AudioStart) FlacBlocks(string filePath)
    {
        using FileStream probe = OpenShared(filePath);

        if (!VorbisCommentWriter.TryReadBlocks(probe, out List<FlacMetadataBlock> blocks, out long audioStart))
            throw new InvalidDataException($"'{filePath}' does not begin with a readable FLAC metadata chain.");

        return (blocks, audioStart);
    }

    private static List<StoredComment> FlacComments(string filePath, List<FlacMetadataBlock> blocks,
                                                    out string? vendor)
    {
        using FileStream source = OpenShared(filePath);
        var comments = new List<StoredComment>();
        vendor = null;

        foreach (FlacMetadataBlock block in blocks.Where(b => b.Type == VorbisCommentWriter.BlockTypeVorbisComment))
        {
            byte[] payload = ReadRange(source, block.Offset + 4, block.Offset + block.TotalLength);
            comments.AddRange(OggFileWriter.ParseComments(payload).ConvertAll(c => new StoredComment(c.Key, c.Value)));
            vendor ??= Encoding.UTF8.GetString(payload, 4, BinaryPrimitives.ReadInt32LittleEndian(payload));
        }

        return comments;
    }

    // ---- MP4 and ASF ---------------------------------------------------------------------------

    private static (string Name, string? Text)? NameOf(IlstEntry entry) =>
        entry.Type == "----" && entry.Tags.Tags.Count > 0
            ? (entry.Tags.Tags.First().Key, entry.Tags.Tags.First().Value)
            : null;

    private static (List<MovAtomSpan> Top, MovAtomSpan Moov) Moov(FileStream file, string filePath)
    {
        List<MovAtomSpan> top = MovTagWriter.ReadAtoms(file, 0, file.Length);

        return (top, MovTagWriter.Find(top, "moov")
            ?? throw new InvalidDataException(
                $"'{filePath}' has no moov atom, so there is nowhere for metadata to live and " +
                "nothing here will invent a place for it."));
    }

    private static List<AsfDescriptor> AsfDescriptors(List<byte[]> children) =>
        children.Where(c => c.AsSpan(0, 16).SequenceEqual(AsfExtendedContentGuid))
            .SelectMany(c => AsfTagWriter.ReadDescriptors(c)).ToList();

    private static string? TextOf(AsfDescriptor descriptor)
    {
        ReadOnlySpan<byte> bytes = descriptor.Bytes;
        int nameLength = BinaryPrimitives.ReadUInt16LittleEndian(bytes);
        ReadOnlySpan<byte> value = bytes[(2 + nameLength + (nameLength & 1))..];

        return BinaryPrimitives.ReadUInt16LittleEndian(value) == 0
            ? Encoding.Unicode.GetString(value[4..]).TrimEnd('\0')
            : null;
    }

    // ---- APE -----------------------------------------------------------------------------------

    private sealed record StoredItem(ApeItem Item);

    private static (string Name, string? Text)? TextOf(ApeItem item) =>
        item.IsBinary ? null : (item.Key, Encoding.UTF8.GetString(item.Value).TrimEnd('\0'));

    private static List<StoredItem>? ApeStoredItems(string filePath) =>
        ReadApeItems(filePath)?.Items.ConvertAll(i => new StoredItem(i));

    private static bool EditItems(List<StoredItem> items, LoudnessEdit edit) =>
        edit.Apply(items, i => TextOf(i.Item), (name, text, _) => new StoredItem(ApeItem.Text(name, text)),
                   mayAdd: true);

    /// <summary>
    /// The fields of a file whose only tag is an ID3v1 one. Readers look at that only while there
    /// is nothing better, so a new tag that did not repeat them would hide the title.
    /// </summary>
    private static Dictionary<string, string> OnlyOldTag(string filePath)
    {
        using (FileStream probe = OpenShared(filePath))
        {
            if (!HasId3v1(probe))
                return [];
        }

        return ToCanonical(new MetadataReader { ReadPictureData = false }.ReadFromFile(filePath));
    }

    // ---- ID3v2 ---------------------------------------------------------------------------------

    private sealed record StoredFrame(byte[] Bytes);

    private const int FrameHeaderBytes = 10;

    private static string IdOf(byte[] frame) => Encoding.ASCII.GetString(frame, 0, 4);

    /// <summary>The description and text of a TXXX frame that can be read.</summary>
    private static (string Name, string? Text)? UserText(StoredFrame frame, int version)
    {
        byte[] bytes = frame.Bytes;
        int unreadable = version == 3
            ? FrameFlagV23Compression | FrameFlagV23Encryption
            : FrameFlagV24Compression | FrameFlagV24Encryption;

        if (IdOf(bytes) != "TXXX" || bytes.Length < FrameHeaderBytes + 2 || (bytes[9] & unreadable) != 0)
            return null;

        byte encoding = bytes[FrameHeaderBytes];
        (string name, int next) = ReadString(bytes, FrameHeaderBytes + 1, encoding);
        return (name, ReadString(bytes, next, encoding).Text);
    }

    private static bool EditFrames(List<StoredFrame> frames, int version, LoudnessEdit edit, bool mayAdd)
    {
        bool changed = edit.Apply(frames, f => UserText(f, version), (name, text, _) => new StoredFrame(
            Id3v2Writer.BuildOneFrame(new Id3FrameOrigin("TXXX", name, null), text, version)), mayAdd);

        for (int i = frames.Count - 1; i >= 0; i--)
        {
            byte[]? next = IdOf(frames[i].Bytes) switch
            {
                "RVA2" or "XRVA" => NextRva2(frames[i].Bytes, edit),
                "RGAD" => NextRgad(frames[i].Bytes, edit),
                _ => frames[i].Bytes,
            };

            if (next is null)
                frames.RemoveAt(i);
            else if (!next.AsSpan().SequenceEqual(frames[i].Bytes))
                frames[i] = new StoredFrame(next);
            else
                continue;

            changed = true;
        }

        return changed;
    }

    private const double Rva2Scale = 512;

    /// <summary>
    /// Where the overall volume stands in an RVA2 frame: a gain of 16 bits, the peak's number of
    /// bits, and the peak. Null for a frame that is not understood.
    /// </summary>
    private static (bool Album, int At, int PeakBits, double Peak)? Rva2Volume(byte[] frame)
    {
        (string name, int at) = ReadString(frame, FrameHeaderBytes, 0);

        while (at + 4 <= frame.Length)
        {
            int bits = frame[at + 3], bytes = (bits + 7) / 8;
            if (at + 4 + bytes > frame.Length)
                return null;

            if (frame[at] == 1)
            {
                double peak = 0;
                for (int i = 0; i < bytes; i++)
                    peak = (peak * 256) + frame[at + 4 + i];

                return (name.Contains("album", StringComparison.OrdinalIgnoreCase), at + 1, bits,
                        bits == 0 ? 0 : peak / Math.Pow(2, bits - 1));
            }

            at += 4 + bytes;
        }

        return null;
    }

    private static byte[]? NextRva2(byte[] frame, LoudnessEdit edit)
    {
        if (Rva2Volume(frame) is not { } volume)
            return frame;

        byte[] next = [.. frame];
        double gain = BinaryPrimitives.ReadInt16BigEndian(frame.AsSpan(volume.At)) / Rva2Scale;

        if (edit.TryNext(volume.Album ? LoudnessFigure.AlbumGain : LoudnessFigure.TrackGain, gain, out double? wanted))
        {
            if (wanted is null)
                return null;

            BinaryPrimitives.WriteInt16BigEndian(next.AsSpan(volume.At), (short)Math.Round(wanted.Value * Rva2Scale));
        }

        // A peak of nought is one that was not measured, and that is what removing it leaves.
        if (volume.PeakBits is > 0 and <= 48 && volume.Peak > 0
            && edit.TryNext(volume.Album ? LoudnessFigure.AlbumPeak : LoudnessFigure.TrackPeak, volume.Peak, out wanted))
        {
            int bytes = (volume.PeakBits + 7) / 8;
            double full = Math.Pow(2, volume.PeakBits);
            ulong value = (ulong)Math.Min(full - 1, Math.Round((wanted ?? 0) * full / 2));

            for (int i = bytes - 1; i >= 0; i--, value >>= 8)
                next[volume.At + 3 + i] = (byte)value;
        }

        return next;
    }

    /// <summary>A gain of an RGAD frame: three bits of what it is for, three of whose, and tenths.</summary>
    private static double? RgadGain(ushort field) =>
        field >> 13 == 0 ? null : (field & 0x1FF) / ((field & 0x200) != 0 ? -10.0 : 10.0);

    private static byte[]? NextRgad(byte[] frame, LoudnessEdit edit)
    {
        if (frame.Length < FrameHeaderBytes + 8)
            return frame;

        byte[] next = [.. frame];
        Span<byte> body = next.AsSpan(FrameHeaderBytes);
        float peak = BinaryPrimitives.ReadSingleBigEndian(body);
        bool stated = false;

        if (peak > 0 && float.IsFinite(peak) && edit.TryNext(LoudnessFigure.TrackPeak, peak, out double? wanted))
            BinaryPrimitives.WriteSingleBigEndian(body, (float)(wanted ?? 0));

        for (int at = 4; at <= 6; at += 2)
        {
            ushort field = BinaryPrimitives.ReadUInt16BigEndian(body[at..]);

            if (RgadGain(field) is not { } gain)
                continue;

            if (edit.TryNext(at == 4 ? LoudnessFigure.TrackGain : LoudnessFigure.AlbumGain, gain, out wanted))
            {
                int tenths = (int)Math.Round((wanted ?? 0) * 10);
                field = wanted is null ? (ushort)0
                    : (ushort)((field & 0xFC00) | (tenths < 0 ? 0x200 : 0) | Math.Min(Math.Abs(tenths), 0x1FF));
                if (tenths != (int)Math.Round(gain * 10) || wanted is null)
                    BinaryPrimitives.WriteUInt16BigEndian(body[at..], field);
            }

            stated |= wanted is not null;
        }

        return stated || next.AsSpan().SequenceEqual(frame) ? next : null;
    }

    /// <summary>The figures of an RVA2, XRVA or RGAD frame, under the names the others have.</summary>
    private static IEnumerable<(string, string?)> OldFrameFigures(byte[] frame)
    {
        static string Text(double value) => value.ToString("R", CultureInfo.InvariantCulture);

        if (IdOf(frame) is "RVA2" or "XRVA" && Rva2Volume(frame) is { } volume)
        {
            string whose = volume.Album ? "ALBUM" : "TRACK";
            yield return ($"REPLAYGAIN_{whose}_GAIN",
                          Text(BinaryPrimitives.ReadInt16BigEndian(frame.AsSpan(volume.At)) / Rva2Scale));
            if (volume.Peak > 0)
                yield return ($"REPLAYGAIN_{whose}_PEAK", Text(volume.Peak));
        }
        else if (IdOf(frame) == "RGAD" && frame.Length >= FrameHeaderBytes + 8)
        {
            float peak = BinaryPrimitives.ReadSingleBigEndian(frame.AsSpan(FrameHeaderBytes));
            if (peak > 0 && float.IsFinite(peak))
                yield return ("REPLAYGAIN_TRACK_PEAK", Text(peak));
            if (RgadGain(BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(FrameHeaderBytes + 4))) is { } track)
                yield return ("REPLAYGAIN_TRACK_GAIN", Text(track));
            if (RgadGain(BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(FrameHeaderBytes + 6))) is { } album)
                yield return ("REPLAYGAIN_ALBUM_GAIN", Text(album));
        }
    }

    /// <summary>The frames of the tag at the start of a stream, refusing one that hides something.</summary>
    private static List<StoredFrame> FramesOf(Stream stream, int version, long tagBytes)
    {
        List<StoredFrame> frames = HarvestOldTag(stream, version).Frames.ConvertAll(f => new StoredFrame(f.CarriedBytes));

        if (frames.Count == 0 && tagBytes > FrameHeaderBytes)
        {
            byte[] body = new byte[tagBytes - FrameHeaderBytes];
            stream.Position = FrameHeaderBytes;
            stream.ReadExactly(body);

            if (body.AsSpan().ContainsAnyExcept((byte)0))
                throw new InvalidDataException(
                    "The ID3v2 tag of this file cannot be read, so rewriting it would lose what is in it. " +
                    "The file is untouched.");
        }

        return frames;
    }

    private static TagWriteResult? EditMp3Loudness(string filePath, LoudnessEdit edit, TagWriteOptions options)
    {
        long audioStart, length;
        int version;
        List<StoredFrame> frames;
        TrailingTags trailing;

        using (FileStream probe = OpenShared(filePath))
        {
            length = probe.Length;
            audioStart = Id3v2TagLength(probe);
            version = ResolveId3v2Version(probe, options);
            frames = FramesOf(probe, version, audioStart);
            trailing = TrailingTags.Locate(probe);
        }

        List<StoredItem>? items = ApeStoredItems(filePath);
        bool hasFrames = frames.Count > 0;

        // An ID3v2 tag that held only these figures would hide the title an APE tag states.
        bool framesChanged = EditFrames(frames, version, edit, mayAdd: hasFrames || items is null);
        bool itemsChanged = items is not null && EditItems(items, edit);

        if (!framesChanged && !itemsChanged)
            return null;

        Dictionary<string, string> fields = hasFrames || items is not null ? [] : OnlyOldTag(filePath);
        List<byte[]> carried = frames.ConvertAll(f => f.Bytes);
        byte[] tag = framesChanged ? Id3v2Writer.BuildTag(fields, version, verbatimFrames: carried) : [];

        // What follows the audio: the new APE tag, and after it what followed the old one.
        long tailStart = itemsChanged ? trailing.Ape!.Value.Start : length;
        byte[] tail = [];

        if (itemsChanged)
        {
            using FileStream source = OpenShared(filePath);
            tail = [.. ApeTagWriter.BuildTagFromItems(items!.ConvertAll(i => i.Item)),
                    .. ReadRange(source, tailStart + trailing.Ape!.Value.Length, length)];
        }

        long newLength = tailStart + tail.Length;

        if (options.AllowInPlace && tag.Length <= audioStart)
        {
            byte[] region = framesChanged
                ? Id3v2Writer.BuildTag(fields, version, verbatimFrames: carried,
                                       paddingBytes: (int)audioStart - tag.Length + Id3v2Writer.MinimumPadding)
                : [];

            // The audio stays where it is, which is what makes writing in place safe.
            if (!framesChanged || region.Length == audioStart)
            {
                var writes = new List<(long, byte[])>();
                if (framesChanged)
                    writes.Add((0, region));
                if (itemsChanged)
                    writes.Add((tailStart, tail));

                FileCommit.InPlace(filePath, options.BeforeCommit, length, newLength, [.. writes]);
                return new TagWriteResult(true, region.Length + tail.Length, newLength);
            }
        }

        string temporary = $"{Path.GetFullPath(filePath)}.mediakernel-{Guid.NewGuid():N}.tmp";

        try
        {
            using (FileStream source = OpenShared(filePath))
            using (var destination = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                long from = framesChanged ? audioStart : 0;

                if (framesChanged)
                    destination.Write(Id3v2Writer.BuildTag(fields, version, verbatimFrames: carried,
                                                           paddingBytes: options.PaddingBytes));

                source.Position = from;
                CopyExactly(source, destination, tailStart - from);
                destination.Write(tail);
                destination.Flush(flushToDisk: true);
            }

            FileCommit.Replace(filePath, temporary, options.BeforeCommit);
        }
        catch
        {
            TemporaryFile.TryDelete(temporary);
            throw;
        }

        newLength = new FileInfo(filePath).Length;
        return new TagWriteResult(false, newLength, newLength);
    }

    /// <summary>The ID3 chunk of a WAV or AIFF, put back where it was, or at the end when new.</summary>
    private static TagWriteResult? EditChunkLoudness(string filePath, LoudnessEdit edit, TagWriteOptions options,
                                                     bool bigEndian)
    {
        byte[] original = File.ReadAllBytes(filePath);
        string form = original.Length >= 12 ? ChunkedFileWalker.Id(original.AsSpan(0, 4)) : "";
        string kind = original.Length >= 12 ? ChunkedFileWalker.Id(original.AsSpan(8, 4)) : "";

        if (bigEndian ? form != "FORM" || kind is not ("AIFF" or "AIFC") : form != "RIFF" || kind != "WAVE")
            throw new InvalidDataException("This file does not begin as its name says, so there are no chunks to rewrite.");

        List<ChunkedFileEntry> chunks = ChunkedFileWalker.TopLevel(original, bigEndian);

        if (!chunks.Exists(c => c.Id == (bigEndian ? "SSND" : "data")))
            throw new InvalidDataException("No audio was found in this file, so a rewrite would be built on a bad walk.");

        int at = chunks.FindIndex(c => c.Id is "id3 " or "ID3 ");
        int version = options.Id3v2Version ?? 3;
        List<StoredFrame> frames = [];

        if (at >= 0)
        {
            using var stream = new MemoryStream(original, chunks[at].DataOffset, chunks[at].DataSize, writable: false);
            version = ResolveId3v2Version(stream, options);
            frames = FramesOf(stream, version, Id3v2TagLength(stream));
        }

        if (!EditFrames(frames, version, edit, mayAdd: true))
            return null;

        byte[] chunk = BuildId3Chunk(at >= 0 ? chunks[at].Id : bigEndian ? "ID3 " : "id3 ", [], [],
                                     frames.ConvertAll(f => f.Bytes), new Dictionary<string, Id3FrameOrigin>(),
                                     version, new MediaMetadata(), bigEndian);

        using var rebuilt = new MemoryStream(original.Length + chunk.Length);
        rebuilt.Write(original, 0, 12);

        for (int i = 0; i < chunks.Count; i++)
        {
            if (i == at)
                rebuilt.Write(chunk);
            else
                rebuilt.Write(original, chunks[i].Offset, chunks[i].TotalSize);
        }

        if (at < 0)
            rebuilt.Write(chunk);

        byte[] output = rebuilt.ToArray();

        if (bigEndian)
            BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(4, 4), (uint)(output.Length - 8));
        else
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(4, 4), (uint)(output.Length - 8));

        ReplaceFileAtomically(filePath, output, options);
        return new TagWriteResult(false, output.Length, output.Length);
    }
}
