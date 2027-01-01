// What a playlist entry names: a path, a file address, or an address on a network.

using System.Text;

namespace MediaKernel.Core.Playlist;

/// <summary>
/// What the relative entries of a playlist start from.
/// </summary>
/// <param name="Directory">A folder, or an empty string when none is known.</param>
/// <param name="Address">A network address, which goes before the folder.</param>
internal readonly record struct PlaylistBase(string Directory, Uri? Address = null);

/// <summary>
/// Reads and writes the locations in a playlist.
/// </summary>
/// <remarks>
/// M3U, PLS, WPL and ASX hold plain paths, where <c>%20</c> is three characters of a name. XSPF
/// holds URI references (RFC 3986), where it is a space. File addresses follow RFC 8089 and may
/// stand in any of them. Network addresses are left exactly as written.
/// </remarks>
internal static class PlaylistLocation
{
    private const string FileScheme = "file:";
    private const string LongPathPrefix = @"\\?\";
    private const string LongSharePrefix = @"\\?\UNC\";

    /// <summary>
    /// The full path or the address that an entry names.
    /// </summary>
    /// <param name="written">The entry as it stands in the file.</param>
    /// <param name="start">What a relative entry starts from.</param>
    /// <param name="isReference">Whether the format holds URI references rather than paths.</param>
    /// <returns>A full path, an address, or a relative path if there is nothing to start from.</returns>
    public static string Resolve(string written, PlaylistBase start, bool isReference = false)
    {
        if (written.StartsWith(FileScheme, StringComparison.OrdinalIgnoreCase))
            return FullPath(PathOfFileAddress(written), start.Directory);

        if (HasScheme(written))
            return written;

        if (IsDrivePath(written) || written.StartsWith(@"\\", StringComparison.Ordinal))
            return FullPath(written, start.Directory);

        if (start.Address is not null)
        {
            return Uri.TryCreate(start.Address, written, out Uri? combined)
                ? combined.AbsoluteUri
                : written;
        }

        string path = isReference && CouldBeReference(written) ? PercentDecode(written) : written;
        return FullPath(path, start.Directory);
    }

    /// <summary>The base that a base given inside the playlist makes.</summary>
    /// <param name="written">The base as written.</param>
    /// <param name="start">The base outside it.</param>
    /// <param name="isReference">
    /// Whether this is an XML base, which names a document beside the entries unless it ends in a
    /// slash. An ASX base names the folder.
    /// </param>
    public static PlaylistBase Rebase(string written, PlaylistBase start, bool isReference)
    {
        string resolved = Resolve(written, start, isReference);

        if (HasScheme(resolved))
        {
            return Uri.TryCreate(resolved, UriKind.Absolute, out Uri? address)
                ? start with { Address = address }
                : start;
        }

        bool namesFolder = !isReference || resolved.EndsWith('/') || resolved.EndsWith('\\');
        string? folder = namesFolder ? resolved : Path.GetDirectoryName(resolved);
        return new PlaylistBase(string.IsNullOrEmpty(folder) ? start.Directory : folder);
    }

    /// <summary>
    /// An item as a line of M3U or PLS.
    /// </summary>
    public static string ToPlain(string uri, string baseDirectory, bool relative)
    {
        string path = PathToWrite(uri, baseDirectory, relative);

        // A line that starts with '#' is a comment, one that starts with '<' looks like markup, and
        // blanks at the start of a line are dropped. ".\" in front keeps the name whole.
        bool needsGuard = path.Length > 0 && (path[0] is '#' or '<' || char.IsWhiteSpace(path[0]));
        return needsGuard ? $".{Path.DirectorySeparatorChar}{path}" : path;
    }

    /// <summary>
    /// An item as a URI reference, for XSPF.
    /// </summary>
    public static string ToReference(string uri, string baseDirectory, bool relative)
    {
        string path = PathToWrite(uri, baseDirectory, relative);

        if (HasScheme(path))
            return EscapeIllegal(path);

        if (path.StartsWith(LongSharePrefix, StringComparison.OrdinalIgnoreCase))
            path = @"\\" + path[LongSharePrefix.Length..];
        else if (path.StartsWith(LongPathPrefix, StringComparison.Ordinal))
            path = path[LongPathPrefix.Length..];

        bool backslashes = OperatingSystem.IsWindows() || IsDrivePath(path)
            || path.StartsWith(@"\\", StringComparison.Ordinal);
        string[] segments = (backslashes ? path.Replace('\\', '/') : path).Split('/');

        if (IsDrivePath(path))
        {
            string rest = string.Join('/', segments.Skip(1).Select(Uri.EscapeDataString));
            return $"file:///{segments[0]}/{rest}";
        }

        string escaped = string.Join('/', segments.Select(Uri.EscapeDataString));

        if (escaped.StartsWith("//", StringComparison.Ordinal))
            return FileScheme + escaped;

        return Path.IsPathFullyQualified(path) ? "file://" + escaped : escaped;
    }

    private static string PathToWrite(string uri, string baseDirectory, bool relative)
    {
        if (uri.StartsWith(FileScheme, StringComparison.OrdinalIgnoreCase))
            uri = PathOfFileAddress(uri);
        else if (HasScheme(uri))
            return uri;

        // Between two drives there is no relative path, and GetRelativePath gives the full one.
        return relative && baseDirectory.Length > 0 && Path.IsPathFullyQualified(uri)
            ? Path.GetRelativePath(Path.GetFullPath(baseDirectory), uri)
            : uri;
    }

    private static string FullPath(string path, string directory)
    {
        // A Windows path means nothing to another system, and a NUL is in no path at all.
        bool foreign = !OperatingSystem.IsWindows()
            && (IsDrivePath(path) || path.StartsWith(@"\\", StringComparison.Ordinal));
        if (path.Length == 0 || foreign || path.Contains('\0'))
            return path;

        try
        {
            if (Path.IsPathFullyQualified(path))
                return Path.GetFullPath(path);

            return directory.Length == 0
                ? path
                : Path.GetFullPath(path, Path.GetFullPath(directory));
        }
        catch (PathTooLongException)
        {
            return path;
        }
    }

    /// <summary>
    /// The path in a file address, in any of the forms programs write.
    /// </summary>
    /// <remarks>
    /// Not left to <see cref="Uri"/>, which ends the path at a <c>#</c> that a careless writer
    /// did not encode.
    /// </remarks>
    private static string PathOfFileAddress(string address)
    {
        string rest = address[FileScheme.Length..].Replace('\\', '/');

        if (rest.StartsWith("//", StringComparison.Ordinal))
        {
            rest = rest[2..];
            int slash = rest.IndexOf('/');
            string host = slash < 0 ? rest : rest[..slash];

            if (host.Length == 0 || host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            {
                rest = rest[host.Length..];
                // file:////server/share and file://///server/share both name a share.
                if (rest.StartsWith("//", StringComparison.Ordinal))
                    rest = "//" + rest.TrimStart('/');
            }
            else if (!IsDrive(host))
            {
                rest = "//" + rest;
            }
        }

        string path = PercentDecode(rest);

        if (path.Length >= 3 && path[0] == '/' && IsDrive(path.AsSpan(1, 2)))
            path = path[1..];
        if (path.Length >= 2 && IsDrive(path.AsSpan(0, 2)))
            path = $"{path[0]}:{path[2..]}";

        return OperatingSystem.IsWindows() ? path.Replace('/', '\\') : path;
    }

    /// <summary>"D:", or the "D|" of old browsers.</summary>
    private static bool IsDrive(ReadOnlySpan<char> text) =>
        text.Length == 2 && char.IsAsciiLetter(text[0]) && text[1] is (':' or '|');

    private static bool IsDrivePath(string text) =>
        text.Length >= 2 && char.IsAsciiLetter(text[0]) && text[1] == ':';

    /// <summary>Whether this is an address. One letter and a colon is a drive.</summary>
    private static bool HasScheme(string text)
    {
        int colon = text.IndexOf(':');
        if (colon < 2 || !char.IsAsciiLetter(text[0]))
            return false;

        foreach (char c in text.AsSpan(0, colon))
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('+' or '-' or '.'))
                return false;
        }

        // Windows allows no colon in a name; elsewhere "Live: 1999.mp3" is a file.
        return OperatingSystem.IsWindows()
            || text.AsSpan(colon + 1).StartsWith("//", StringComparison.Ordinal);
    }

    /// <summary>
    /// Whether every character may stand in a URI reference.
    /// </summary>
    /// <remarks>
    /// Many programs, this library's earlier versions among them, wrote plain paths into XSPF. A
    /// blank, a backslash or a stray percent sign gives those away. Letters outside ASCII do not:
    /// programs leave them unencoded in addresses that are otherwise right.
    /// </remarks>
    private static bool CouldBeReference(string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c <= ' ' || c is '\\' or '"' or '<' or '>' or '^' or '`' or '{' or '|' or '}')
                return false;
            if (c == '%' && !IsEscape(text, i))
                return false;
        }

        return true;
    }

    private static bool IsEscape(string text, int index) =>
        index + 2 < text.Length
        && char.IsAsciiHexDigit(text[index + 1]) && char.IsAsciiHexDigit(text[index + 2]);

    /// <summary>
    /// Decodes escapes as UTF-8, or as ANSI where they are not UTF-8. A stray percent sign stays.
    /// </summary>
    private static string PercentDecode(string text)
    {
        if (!text.Contains('%'))
            return text;

        var decoded = new StringBuilder(text.Length);
        var run = new List<byte>();

        for (int i = 0; i < text.Length;)
        {
            if (!IsEscape(text, i) || text[i] != '%')
            {
                decoded.Append(text[i++]);
                continue;
            }

            run.Clear();
            for (; i < text.Length && text[i] == '%' && IsEscape(text, i); i += 3)
                run.Add(Convert.ToByte(text.Substring(i + 1, 2), 16));
            decoded.Append(PlaylistText.DecodeRun(run.ToArray()));
        }

        return decoded.ToString();
    }

    /// <summary>Escapes what no URI may hold, and leaves a correct address untouched.</summary>
    private static string EscapeIllegal(string address)
    {
        var escaped = new StringBuilder(address.Length);

        for (int i = 0; i < address.Length; i++)
        {
            char c = address[i];
            bool legal = char.IsAsciiLetterOrDigit(c)
                || "-._~:/?#[]@!$&'()*+,;=".Contains(c)
                || c == '%' && IsEscape(address, i);

            if (legal)
            {
                escaped.Append(c);
                continue;
            }

            int length = i + 1 < address.Length && char.IsSurrogatePair(c, address[i + 1]) ? 2 : 1;
            escaped.Append(Uri.EscapeDataString(address.Substring(i, length)));
            i += length - 1;
        }

        return escaped.ToString();
    }
}
