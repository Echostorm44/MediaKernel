using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using MediaKernel.Core.Demuxers;
using MediaKernel.Core.Metadata;

namespace MediaKernel.Core.Audio;

/// <summary>Whether a cut can be made, asked before anything is written.</summary>
/// <param name="WhyNot">What stands in the way, in English, or null where nothing does.</param>
/// <param name="Result">What the cut will be, or null where there can be none.</param>
public sealed record LosslessTrimCheck(string? WhyNot, LosslessTrimResult? Result)
{
    public bool CanTrim => WhyNot is null;
}

public static partial class LosslessTrimmer
{
    /// <summary>
    /// Says whether <see cref="Trim"/> would make this cut, and what it would come to, without
    /// writing anything. The file's frames are looked at and its sound is not decoded, so this
    /// takes milliseconds; <see cref="Trim"/> can still refuse a file whose sound turns out damaged.
    /// </summary>
    /// <exception cref="IOException">The file is missing or could not be read from the disk.</exception>
    /// <exception cref="UnauthorizedAccessException">The file may not be opened.</exception>
    public static LosslessTrimCheck Check(string source, LosslessTrimRequest request)
    {
        ArgumentException.ThrowIfNullOrEmpty(source);
        try
        {
            return new(null, Plan(source, request).Result);
        }
        catch (LosslessTrimException refusal)
        {
            return new(refusal.Message, null);
        }
        catch (Exception e) when (e is InvalidDataException or NotSupportedException or EndOfStreamException)
        {
            return new($"The file could not be read: {e.Message}", null);
        }
    }

    /// <summary>A cut that has been worked out and not yet written.</summary>
    /// <param name="CopiedFrames">
    /// Where in the source the coded frames are that are copied, for a format whose sound cannot be
    /// compared: AAC's noise is drawn anew by each decode.
    /// </param>
    private sealed record Cut(LosslessTrimResult Result, Action<FileStream> Write,
                              IReadOnlyList<(long Position, int Size)>? CopiedFrames = null);

    private static FileStream OpenShared(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    /// <summary>
    /// Decodes what was written and holds it against the same part of the source. Anything but the
    /// very samples asked for, and there will be no file.
    /// </summary>
    private static void Verify(string source, string written, Cut cut, CancellationToken cancellation)
    {
        long presented = cut.Result.PresentedSamples;
        using var after = new RangeSink(0, long.MaxValue);
        WholeFileOutcome decoded = WholeFileDecode.Run(written, after, null, cancellation);

        if (decoded.Ending != AudioLoudnessEnding.Whole || after.Taken != presented)
        {
            throw new LosslessTrimException(
                $"The cut was made and does not hold up: it decodes to {after.Taken} samples instead of " +
                $"{presented} ({decoded.Ending}{(decoded.Reason is null ? "" : ": " + decoded.Reason)}).");
        }

        if (cut.CopiedFrames is not null)
        {
            VerifyFrames(source, written, cut.CopiedFrames);
            return;
        }

        using var before = new RangeSink(cut.Result.RequestedStartSample, presented);
        WholeFileOutcome original = WholeFileDecode.Run(source, before, null, cancellation);

        if (before.Taken != presented)
        {
            throw new LosslessTrimException(
                $"The source itself does not decode there: {before.Taken} of {presented} samples came out" +
                $"{(original.Reason is null ? "" : ": " + original.Reason)}.");
        }

        if (before.Channels != after.Channels || before.Rate != after.Rate || !before.Hash().AsSpan().SequenceEqual(after.Hash()))
            throw new LosslessTrimException("The cut was made and does not hold up: its sound is not the source's.");
    }

    private static void VerifyFrames(string source, string written, IReadOnlyList<(long Position, int Size)> copied)
    {
        using FileStream from = OpenShared(source), to = OpenShared(written);
        using var demuxer = new Mp4Demuxer(to);
        int at = 0;

        if (demuxer.Initialize() && demuxer.Tracks is [{ } track])
        {
            while (demuxer.ReadTrackSample(track, out Mp4Packet packet))
            {
                if (at == copied.Count || packet.PayloadSize != copied[at].Size
                    || !ReadAt(from, copied[at].Position, packet.PayloadSize).AsSpan()
                        .SequenceEqual(ReadAt(to, packet.PayloadPosition, packet.PayloadSize)))
                {
                    throw new LosslessTrimException($"The cut was made and does not hold up: frame {at} is not the source's.");
                }
                at++;
            }
        }

        if (at != copied.Count)
            throw new LosslessTrimException($"The cut was made and does not hold up: it has {at} frames instead of {copied.Count}.");
    }

    private static byte[] ReadAt(FileStream file, long position, int size)
    {
        var bytes = new byte[size];
        file.Position = position;
        file.ReadExactly(bytes);
        return bytes;
    }

    /// <summary>Takes a run of samples as they are decoded, for a digest or for whoever wants them.</summary>
    private sealed class RangeSink(long first, long count, Action<float[], int, int, int>? use = null)
        : IPartialSink, IDisposable
    {
        private readonly IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private float[] buffer = [];
        private long position;

        public int Channels { get; private set; }
        public int Rate { get; private set; }
        public long Taken { get; private set; }
        public bool IsPoisoned { get; private set; }
        public bool IsDone => Taken == count && !ReadsOn;

        /// <summary>Whether to have the file decoded to its end although nothing more is wanted.</summary>
        public bool ReadsOn { get; set; }

        // Every format entered part of the way is itself again within two of its frames.
        public long StartAt(int rate, bool exact) => position = exact ? Math.Max(0, first - 8192) : 0;

        public void Add(ReadOnlySpan<float> interleaved, int channels, int rate, DecodePipeline source,
                        DemuxerTrackInfo track)
        {
            if (Rate == 0)
                (Rate, Channels) = (rate, channels);
            if (rate != Rate || channels != Channels || (position > 0 && rate != track.SampleRate))
                throw new InvalidDataException("The sound changes its rate or its channels part of the way through.");

            int frames = interleaved.Length / channels;
            long from = Math.Max(first, position);
            long to = count > long.MaxValue - first ? position + frames : Math.Min(first + count, position + frames);

            if (from < to)
            {
                ReadOnlySpan<float> wanted = interleaved[(int)((from - position) * channels)..(int)((to - position) * channels)];
                if (buffer.Length < wanted.Length)
                    buffer = new float[wanted.Length];
                for (int i = 0; i < wanted.Length; i++)
                {
                    buffer[i] = wanted[i] + 0f;     // The two zeros are one silence.
                    IsPoisoned |= !float.IsFinite(wanted[i]);
                }

                if (use is null)
                    hash.AppendData(MemoryMarshal.AsBytes(buffer.AsSpan(0, wanted.Length)));
                else
                    use(buffer, wanted.Length, channels, rate);
                Taken += to - from;
            }
            position += frames;
        }

        public byte[] Hash() => hash.GetHashAndReset();

        public void Dispose() => hash.Dispose();
    }

    // =============================================================================================
    // WAV: copy the samples
    // =============================================================================================

    private static Cut PlanWav(string source, LosslessTrimRequest request)
    {
        using FileStream file = OpenShared(source);
        byte[] head = file.Length >= 12 ? ReadAt(file, 0, 12) : [];

        if (head.Length < 12 || !head.AsSpan(0, 4).SequenceEqual("RIFF"u8) || !head.AsSpan(8, 4).SequenceEqual("WAVE"u8))
            throw new LosslessTrimException("This is not a WAV file of the ordinary kind, so there is nothing to cut.");

        // Everything but the sound goes along as it is: names, pictures, broadcast data. What
        // points into the sound by sample number would point at the wrong ones, and stays behind.
        var before = new List<(long Position, int Size)>();
        var after = new List<(long Position, int Size)>();
        byte[]? format = null;
        long dataAt = -1, dataLength = 0;

        for (long at = 12; at + 8 <= file.Length;)
        {
            byte[] chunk = ReadAt(file, at, 8);
            string id = Encoding.Latin1.GetString(chunk, 0, 4);
            long size = Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(chunk.AsSpan(4)), file.Length - at - 8);

            if (id == "data" && dataAt < 0)
                (dataAt, dataLength) = (at + 8, size);
            else if (id == "fmt " && size is >= 16 and < 4096)
                format = ReadAt(file, at + 8, (int)size);

            if (id is not ("data" or "fact" or "cue " or "plst" or "smpl" or "PEAK" or "peak" or "levl" or "slnt") && size < int.MaxValue - 9)
                (dataAt < 0 ? before : after).Add((at, (int)size + 8));

            at += 8 + size + (size & 1);
        }

        if (format is null || dataAt < 0)
            throw new LosslessTrimException("The file has no sound in it, or does not say what kind.");

        int tag = BinaryPrimitives.ReadUInt16LittleEndian(format);
        int blockAlign = BinaryPrimitives.ReadUInt16LittleEndian(format.AsSpan(12));
        if (tag == 0xFFFE && format.Length >= 26)
            tag = BinaryPrimitives.ReadUInt16LittleEndian(format.AsSpan(24));
        if (tag is not (1 or 3 or 6 or 7) || blockAlign == 0)
            throw new LosslessTrimException($"The sound in this WAV is compressed (format {tag:X4}), and only plain samples are cut here.");

        long total = dataLength / blockAlign;
        long presented = Math.Min(request.EndSample, total) - request.StartSample;
        if (presented <= 0)
            throw PastTheEnd(request, total);

        return new(Whole("wav-copy", request, presented), output =>
        {
            using FileStream input = OpenShared(source);
            output.Write("RIFF\0\0\0\0WAVE"u8);
            foreach ((long position, int size) in before)
                Copy(position, size);

            var header = new byte[8];
            "data"u8.CopyTo(header);
            long bytes = presented * blockAlign;
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), (uint)bytes);
            output.Write(header);
            Copy(dataAt + (request.StartSample * blockAlign), bytes);

            foreach ((long position, int size) in after)
                Copy(position, size);

            BinaryPrimitives.WriteUInt32LittleEndian(header, (uint)(output.Length - 8));
            output.Position = 4;
            output.Write(header, 0, 4);

            void Copy(long position, long size)
            {
                var buffer = new byte[81920];
                input.Position = position;
                for (long left = size; left > 0;)
                {
                    int read = input.Read(buffer, 0, (int)Math.Min(left, buffer.Length));
                    if (read == 0)
                        throw new EndOfStreamException("The file became shorter while it was read.");
                    output.Write(buffer, 0, read);
                    left -= read;
                }
                if ((size & 1) != 0)
                    output.WriteByte(0);
            }
        });
    }

    private static LosslessTrimResult Whole(string mechanism, LosslessTrimRequest request, long presented) =>
        new(mechanism, request.StartSample, request.EndSample, presented, FramesCopied: 0,
            ExtraFramesForReservoir: 0, StartSkipSamples: 0, EndPaddingSamples: 0);

    private static LosslessTrimException PastTheEnd(LosslessTrimRequest request, long total) =>
        new($"The region {request.StartSample} to {request.EndSample} is entirely past the end of the audio, " +
            $"which presents {total} samples.");

    // =============================================================================================
    // FLAC: decode the region and encode it again, and keep everything the file says about itself
    // =============================================================================================

    /// <summary>
    /// The samples are identical and the bytes are not: FLAC has no way to say "begin at sample 437
    /// of my first frame", so copying frames could only cut where one begins. A float holds 24 bits
    /// and loses nothing on the way. The metadata blocks are copied as they are, except those that
    /// describe the old samples: the length and digest, the seek points and the cue sheet.
    /// </summary>
    private static Cut PlanFlac(string source, LosslessTrimRequest request)
    {
        List<FlacMetadataBlock> blocks;
        byte[] info;
        using (FileStream file = OpenShared(source))
        {
            if (!VorbisCommentWriter.TryReadBlocks(file, out blocks, out _) || blocks[0] is not { Type: 0, Length: 34 })
                throw new LosslessTrimException("The file does not begin as a FLAC file does, so there is nothing to cut.");
            info = ReadAt(file, blocks[0].Offset + 4, 34);
        }

        int bits = (((info[12] & 1) << 4) | (info[13] >> 4)) + 1;
        long total = ((long)(info[13] & 0xF) << 32) | BinaryPrimitives.ReadUInt32BigEndian(info.AsSpan(14));

        if (bits is not (16 or 24))
        {
            throw new LosslessTrimException(
                $"The file has {bits} bits per sample. Only 16 and 24 are cut here, because those are what the encoder writes.");
        }

        if (total == 0)
        {
            using var count = new RangeSink(0, long.MaxValue, static (_, _, _, _) => { });
            WholeFileDecode.Run(source, count, null, default);
            total = count.Taken;
        }

        long presented = Math.Min(request.EndSample, total) - request.StartSample;
        if (presented <= 0)
            throw PastTheEnd(request, total);

        return new(Whole("flac-reencode", request, presented), output =>
        {
            string raw = output.Name + ".raw";
            try
            {
                using var encoded = new FileStream(raw, FileMode.CreateNew, FileAccess.ReadWrite);
                var encoder = new Ripping.FlacEncoder();
                bool begun = false;
                using var part = new RangeSink(request.StartSample, presented, (samples, length, channels, rate) =>
                {
                    if (!begun)
                    {
                        begun = true;
                        encoder.InitializeAsync(encoded, new Ripping.AudioEncoderSettings
                        {
                            SampleRate = rate, Channels = channels, BitsPerSample = bits,
                        }).GetAwaiter().GetResult();
                    }
                    encoder.EncodeSamplesAsync(PcmBytes(samples.AsSpan(0, length), bits)).GetAwaiter().GetResult();
                });

                // To the end of the file, because a broken FLAC frame is left out of a decode, and
                // what comes after it then has the wrong numbers. Only the length tells.
                part.ReadsOn = true;
                WholeFileOutcome outcome = WholeFileDecode.Run(source, part, null, default);
                if (part.Taken != presented || outcome.Ending == AudioLoudnessEnding.Damaged)
                {
                    throw new LosslessTrimException(
                        $"The source is damaged, so it is not certain which samples these are: {outcome.Reason}");
                }
                encoder.FinalizeAsync().GetAwaiter().GetResult();
                encoder.DisposeAsync().GetAwaiter().GetResult();

                if (!VorbisCommentWriter.TryReadBlocks(encoded, out List<FlacMetadataBlock> made, out long audioStart))
                    throw new LosslessTrimException("The encoder's output is not a FLAC file.");

                List<FlacMetadataBlock> kept = blocks.FindAll(b => b.Type is not (0 or 3 or 5 or 127));
                using FileStream original = OpenShared(source);
                output.Write("fLaC"u8);
                Block(encoded, made[0], kept.Count == 0);
                for (int i = 0; i < kept.Count; i++)
                    Block(original, kept[i], i == kept.Count - 1);
                encoded.Position = audioStart;
                encoded.CopyTo(output);

                void Block(FileStream from, FlacMetadataBlock block, bool last)
                {
                    byte[] bytes = ReadAt(from, block.Offset, block.TotalLength);
                    bytes[0] = (byte)(block.Type | (last ? 0x80 : 0));
                    output.Write(bytes);
                }
            }
            finally
            {
                TemporaryFile.TryDelete(raw);
            }
        });
    }

    // =============================================================================================
    // What an MP4 says about itself
    // =============================================================================================

    /// <summary>
    /// The contents of the file's <c>udta</c> box as they are, but for what is about the old length:
    /// iTunes's note of the encoder's delay and padding, which the edit list now states, and the
    /// chapters, which move with the start.
    /// </summary>
    private static byte[]? UserDataAfterCut(FileStream file, ChapterList chapters, double startSeconds, double seconds)
    {
        var result = new MemoryStream();

        if (MovTagWriter.Find(MovTagWriter.ReadAtoms(file, 0, file.Length), "moov") is { } moov
            && MovTagWriter.Find(MovTagWriter.ReadAtoms(file, moov.PayloadOffset, moov.Offset + moov.Length), "udta") is { } udta)
        {
            foreach (MovAtomSpan atom in MovTagWriter.ReadAtoms(file, udta.PayloadOffset, udta.Offset + udta.Length))
            {
                if (atom.Type is not ("chpl" or "hmmt"))
                    result.Write(WithoutGaplessNote(ReadAt(file, atom.Offset, (int)atom.Length)));
            }
        }

        if (chapters.Editions is [{ Chapters: { Count: > 0 } listed }, ..])
        {
            var moved = new List<Chapter>();
            var start = TimeSpan.FromSeconds(startSeconds);
            foreach (Chapter chapter in listed)
            {
                TimeSpan at = chapter.StartTime - start;
                if (at.TotalSeconds >= seconds)
                    break;
                if (at <= TimeSpan.Zero)
                    (at, _) = (TimeSpan.Zero, moved.RemoveAll(_ => true));     // The one in which the cut begins.
                moved.Add(new Chapter { StartTime = at, Title = chapter.Title });
            }

            result.Write(ChapterAtom(moved));
        }

        return result.Length > 0 ? result.ToArray() : null;
    }

    /// <summary>
    /// The atom in which an MP4 lists its chapters, as mov_write_chpl_tag writes it, or nothing when
    /// there are none or more than its one byte can count.
    /// </summary>
    internal static byte[] ChapterAtom(List<Chapter> chapters)
    {
        if (chapters.Count is 0 or > 255)
            return [];

        var list = new MemoryStream();
        list.Write([1, 0, 0, 0, 0, 0, 0, 0, (byte)chapters.Count]);
        Span<byte> time = stackalloc byte[8];
        foreach (Chapter chapter in chapters)
        {
            BinaryPrimitives.WriteInt64BigEndian(time, chapter.StartTime.Ticks);
            list.Write(time);

            // Cut between two characters, not in one.
            string name = chapter.Title;
            while (Encoding.UTF8.GetByteCount(name) > 255)
                name = name[..^(char.IsLowSurrogate(name[^1]) ? 2 : 1)];
            byte[] title = Encoding.UTF8.GetBytes(name);
            list.WriteByte((byte)title.Length);
            list.Write(title);
        }
        return MovTagWriter.Wrap("chpl", list.ToArray());
    }

    /// <summary>The atom, or for a <c>meta</c> with an iTunSMPB entry in its list the atom without it.</summary>
    private static byte[] WithoutGaplessNote(byte[] atom)
    {
        ReadOnlySpan<byte> note = "iTunSMPB"u8;
        if (atom.AsSpan().IndexOf(note) < 0 || Encoding.Latin1.GetString(atom, 4, 4) != "meta")
            return atom;

        // QuickTime's form of the atom has no version and flags before its children.
        int children = Encoding.Latin1.GetString(atom, 12, 4) == "hdlr" ? 8 : 12;
        using var bytes = new MemoryStream(atom, writable: false);
        var payload = new MemoryStream();
        payload.Write(atom, 8, children - 8);

        foreach (MovAtomSpan child in MovTagWriter.ReadAtoms(bytes, children, atom.Length))
        {
            if (child.Type != "ilst")
            {
                payload.Write(atom, (int)child.Offset, (int)child.Length);
                continue;
            }

            var entries = new MemoryStream();
            foreach (MovAtomSpan entry in MovTagWriter.ReadAtoms(bytes, child.PayloadOffset, child.Offset + child.Length))
            {
                if (entry.Type != "----" || atom.AsSpan((int)entry.Offset, (int)entry.Length).IndexOf(note) < 0)
                    entries.Write(atom, (int)entry.Offset, (int)entry.Length);
            }
            payload.Write(MovTagWriter.Wrap("ilst", entries.ToArray()));
        }

        return MovTagWriter.Wrap("meta", payload.ToArray());
    }
}
