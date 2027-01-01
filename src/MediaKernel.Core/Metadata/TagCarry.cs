using System.Globalization;

namespace MediaKernel.Core.Metadata;

/// <summary>
/// The rule every container that stores a flat list of named entries is rewritten by: AN ENTRY THE
/// CALLER DID NOT CHANGE KEEPS ITS OWN BYTES.
/// </summary>
/// <remarks>
/// Each of these writers used to build its list from the model alone, so whatever the model has no
/// room for was destroyed by an edit to something else: a title change took the lyrics out of
/// FLAC, Ogg, MP4 and ASF, every freeform atom and the media type out of an M4B, the ReplayGain
/// out of a FLAC, and joined two ARTIST comments into one with a semicolon between them.
///
/// The question is asked of values: what the file said before, against what the caller handed back.
/// An entry the reader makes nothing of was never shown to the caller, so they cannot have asked
/// for it to go.
/// </remarks>
internal static class TagCarry
{
    /// <summary>
    /// The new list, in the file's own order with new fields at the end.
    /// </summary>
    /// <param name="entries">What the file holds.</param>
    /// <param name="fieldOf">The canonical field an entry feeds, or null when it feeds none.</param>
    /// <param name="before">Every field, as the file states it now.</param>
    /// <param name="wanted">Every field, as the caller wants it.</param>
    /// <param name="build">
    /// A new entry for a field, given the one it replaces if there is one. Null when that entry
    /// cannot hold the value, and the field is then added at the end instead.
    /// </param>
    /// <param name="restate">
    /// Whether an unchanged field that no entry holds is still to be written, which is for a value
    /// that came from a part of the file the write discards.
    /// </param>
    public static List<T> Merge<T>(IEnumerable<T> entries, Func<T, string?> fieldOf,
                                   Dictionary<string, string> before,
                                   Dictionary<string, string> wanted,
                                   Func<string, string, T?, T?> build,
                                   Func<string, bool> restate) where T : class
    {
        var result = new List<T>();
        var stated = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (T entry in entries)
        {
            string? field = fieldOf(entry);

            if (field is null)
            {
                result.Add(entry);
                continue;
            }

            string? now = before.GetValueOrDefault(field);
            string? next = wanted.GetValueOrDefault(field);

            if (now == next)
            {
                result.Add(entry);
                stated.Add(field);
            }
            else if (next is not null && !stated.Contains(field)
                     && build(field, next, entry) is { } replacement)
            {
                result.Add(replacement);
                stated.Add(field);
            }
        }

        foreach ((string field, string value) in wanted)
        {
            if (stated.Contains(field) || value.Length == 0)
                continue;

            if ((restate(field) || before.GetValueOrDefault(field) != value)
                && build(field, value, null) is { } added)
            {
                result.Add(added);
            }
        }

        return result;
    }
}

/// <summary>
/// A Vorbis comment list whose names are already the ones to store, to be written exactly as given.
/// </summary>
internal sealed class StoredComments(IEnumerable<KeyValuePair<string, string>> comments)
    : List<KeyValuePair<string, string>>(comments)
{
    /// <summary>The vendor string to keep in a FLAC, or null for this library's own.</summary>
    public string? Vendor { get; init; }
}

/// <summary>One <c>ilst</c> atom: its bytes, and what the reader makes of it on its own.</summary>
internal sealed record IlstEntry(string Type, byte[] Bytes, MovMetadata.MovTags Tags);

/// <summary>One extended content descriptor of an ASF file, as stored.</summary>
internal sealed record AsfDescriptor(string Name, byte[] Bytes);
