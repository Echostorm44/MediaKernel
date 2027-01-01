// What a write is about to do to a file, said while the file is still whole, and the one place
// that then does it.

using System;
using System.Collections.Generic;
using System.IO;

namespace MediaKernel.Core.Metadata;

/// <summary>A run of bytes in a file.</summary>
/// <param name="Offset">Where it starts, from the beginning of the file.</param>
/// <param name="Length">How many bytes it covers.</param>
public readonly record struct FileRegion(long Offset, long Length);

/// <summary>A change to a file that is ready to be made and has not been.</summary>
/// <remarks>
/// <para>
/// Handed to <see cref="TagWriteOptions.BeforeCommit"/> so a caller can put the old bytes somewhere
/// safe first. The file is unchanged and not held open while the callback runs, so it can be read.
/// </para>
/// <para>
/// To undo an in-place change, write the old bytes of every region back where they were and set
/// the file's length to <see cref="OriginalLength"/>. To undo a replacement, restore the original
/// file, or whatever part of it differs from <see cref="ReplacementPath"/>.
/// </para>
/// </remarks>
public sealed class TagCommit
{
    /// <summary>The file that is about to change.</summary>
    public required string FilePath { get; init; }

    /// <summary>
    /// Whether the file is written into where it is, rather than replaced by a finished copy.
    /// </summary>
    public bool InPlace => ReplacementPath is null;

    /// <summary>
    /// Every range of the existing file that will be overwritten or cut off, in order and not
    /// overlapping. Empty for a replacement.
    /// </summary>
    /// <remarks>
    /// These are ranges of the file as it is now, so none reaches past
    /// <see cref="OriginalLength"/>. A file that shrinks has the part it loses listed here; a file
    /// that grows has nothing here for the part it gains, and shows it in <see cref="NewLength"/>.
    /// </remarks>
    public required IReadOnlyList<FileRegion> Regions { get; init; }

    /// <summary>The finished new file, on disk and closed, or null for an in-place change.</summary>
    /// <remarks>It is renamed over the original when the callback returns. Read it; do not keep it.</remarks>
    public string? ReplacementPath { get; init; }

    /// <summary>The file's length now.</summary>
    public long OriginalLength { get; init; }

    /// <summary>The file's length once the change is made.</summary>
    public long NewLength { get; init; }
}

/// <summary>The last step of every write to a file the user already has.</summary>
/// <remarks>
/// Tag writers and levelling all finish here, so the regions a caller is told about are computed
/// from the very writes that are then made and cannot drift from them.
/// </remarks>
internal static class FileCommit
{
    /// <summary>Writes these runs of bytes into the file, and cuts it to a length if that is shorter.</summary>
    /// <param name="path">The file.</param>
    /// <param name="beforeCommit">Told about it first, or null.</param>
    /// <param name="originalLength">The length the writes were worked out against.</param>
    /// <param name="newLength">The length the file will have.</param>
    /// <param name="writes">The runs, in ascending order and not overlapping.</param>
    public static void InPlace(string path, Action<TagCommit>? beforeCommit, long originalLength,
                               long newLength, params (long Offset, byte[] Bytes)[] writes)
    {
        if (beforeCommit is not null)
        {
            beforeCommit(new TagCommit
            {
                FilePath = path,
                Regions = RegionsOf(originalLength, newLength, writes),
                OriginalLength = originalLength,
                NewLength = newLength,
            });
        }

        using var file = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None);

        // The file was not held while the callback had it.
        if (file.Length != originalLength)
            throw new IOException(
                $"'{path}' was {originalLength} bytes when this write was prepared and is " +
                $"{file.Length} now, so something else has changed it. Nothing was written.");

        foreach ((long offset, byte[] bytes) in writes)
        {
            file.Position = offset;
            file.Write(bytes);
        }

        if (newLength < originalLength)
            file.SetLength(newLength);

        file.Flush(flushToDisk: true);
    }

    /// <summary>Puts a finished file, already flushed and closed, in the place of the original.</summary>
    /// <remarks>The caller deletes the temporary file if this throws.</remarks>
    public static void Replace(string path, string temporary, Action<TagCommit>? beforeCommit)
    {
        beforeCommit?.Invoke(new TagCommit
        {
            FilePath = path,
            Regions = [],
            ReplacementPath = temporary,
            OriginalLength = new FileInfo(path).Length,
            NewLength = new FileInfo(temporary).Length,
        });

        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>Writes the whole new file beside the original and then renames it over.</summary>
    public static void ReplaceWith(string path, byte[] contents, Action<TagCommit>? beforeCommit)
    {
        string directory = Path.GetDirectoryName(Path.GetFullPath(path))
            ?? throw new InvalidOperationException(
                $"'{path}' has no containing directory, so there is nowhere to write the " +
                "temporary file that keeps this operation safe.");

        string temporary = Path.Combine(directory,
            $"{Path.GetFileName(path)}.mediakernel-{Guid.NewGuid():N}.tmp");

        try
        {
            using (var destination = new FileStream(temporary, FileMode.CreateNew,
                                                    FileAccess.Write, FileShare.None))
            {
                destination.Write(contents);
                destination.Flush(flushToDisk: true);
            }

            Replace(path, temporary, beforeCommit);
        }
        catch
        {
            TemporaryFile.TryDelete(temporary);

            throw;
        }
    }

    private static List<FileRegion> RegionsOf(long originalLength, long newLength,
                                              (long Offset, byte[] Bytes)[] writes)
    {
        var regions = new List<FileRegion>();

        void Add(long start, long end)
        {
            end = Math.Min(end, originalLength);
            if (end <= start)
                return;

            if (regions.Count > 0 && start <= regions[^1].Offset + regions[^1].Length)
            {
                FileRegion last = regions[^1];
                regions[^1] = last with { Length = Math.Max(last.Offset + last.Length, end) - last.Offset };
            }
            else
            {
                regions.Add(new FileRegion(start, end - start));
            }
        }

        foreach ((long offset, byte[] bytes) in writes)
            Add(offset, offset + bytes.Length);

        if (newLength < originalLength)
            Add(newLength, originalLength);

        return regions;
    }
}
