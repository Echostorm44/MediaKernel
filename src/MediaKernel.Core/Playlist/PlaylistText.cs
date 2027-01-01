// The bytes of a playlist file as text.

using System.Text;
using System.Xml;

namespace MediaKernel.Core.Playlist;

/// <summary>
/// Turns the bytes of a playlist into text, and text into something a playlist line can hold.
/// </summary>
internal static class PlaylistText
{
    private const int Utf8CodePage = 65001;
    private const int WesternCodePage = 1252;

    private static readonly UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);

    /// <summary>The code page older players wrote in: the system's own, or Windows-1252.</summary>
    private static readonly Encoding Ansi = FindAnsi();

    /// <summary>
    /// Decodes a playlist file.
    /// </summary>
    /// <remarks>
    /// A byte order mark decides. Without one the text is UTF-8 if it is valid as UTF-8, which
    /// text in another encoding almost never is. After that comes the encoding an XML
    /// declaration names, and last the ANSI code page.
    /// </remarks>
    public static string Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
            return Encoding.UTF8.GetString(bytes[3..]);
        if (bytes.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE, 0, 0]))
            return Encoding.UTF32.GetString(bytes[4..]);
        if (bytes.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE]))
            return Encoding.Unicode.GetString(bytes[2..]);
        if (bytes.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF]))
            return Encoding.BigEndianUnicode.GetString(bytes[2..]);

        // UTF-16 without a mark: the first character of every format here is ASCII.
        if (bytes.Length >= 2 && bytes[0] != 0 && bytes[1] == 0)
            return Encoding.Unicode.GetString(bytes);
        if (bytes.Length >= 2 && bytes[0] == 0 && bytes[1] != 0)
            return Encoding.BigEndianUnicode.GetString(bytes);

        return DecodeUnmarked(bytes, DeclaredEncoding(bytes) ?? Ansi);
    }

    /// <summary>Decodes a run of bytes as UTF-8 if it is valid, else in the ANSI code page.</summary>
    public static string DecodeRun(ReadOnlySpan<byte> bytes) => DecodeUnmarked(bytes, Ansi);

    /// <summary>
    /// A title that stays on its line and is legal in XML.
    /// </summary>
    /// <remarks>
    /// Titles come from tags, and tags hold line breaks and NULs. A line break in an M3U or PLS
    /// title starts a new entry, and a NUL makes the XML writer refuse the whole playlist.
    /// </remarks>
    public static string OneLine(string text)
    {
        StringBuilder? cleaned = null;

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];

            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                cleaned?.Append(c).Append(text[i + 1]);
                i++;
                continue;
            }

            char kept = char.IsControl(c) ? ' ' : XmlConvert.IsXmlChar(c) ? c : '\uFFFD';
            if (kept != c)
                cleaned ??= new StringBuilder(text, 0, i, text.Length);
            cleaned?.Append(kept);
        }

        return cleaned?.ToString() ?? text;
    }

    private static string DecodeUnmarked(ReadOnlySpan<byte> bytes, Encoding fallback)
    {
        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return fallback.GetString(bytes);
        }
    }

    private static Encoding? DeclaredEncoding(ReadOnlySpan<byte> bytes)
    {
        string head = Encoding.Latin1.GetString(bytes[..Math.Min(bytes.Length, 256)]).TrimStart();
        if (!head.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase))
            return null;

        int end = head.IndexOf("?>", StringComparison.Ordinal);
        int name = head.IndexOf("encoding", StringComparison.OrdinalIgnoreCase);
        if (end < 0 || name < 0 || name > end)
            return null;

        int open = head.IndexOfAny(['"', '\''], name);
        int close = open < 0 ? -1 : head.IndexOf(head[open], open + 1);
        if (close < 0 || close > end)
            return null;

        string declared = head[(open + 1)..close].Trim();
        Encoding? encoding = CodePagesEncodingProvider.Instance.GetEncoding(declared);
        if (encoding is null)
        {
            try
            {
                encoding = Encoding.GetEncoding(declared);
            }
            catch (ArgumentException)
            {
                return null; // A name nobody knows says nothing.
            }
        }

        // Only used on bytes that are not valid UTF-8, and that hold ASCII as single bytes.
        return encoding.CodePage == Utf8CodePage || encoding.GetByteCount("<") != 1
            ? null
            : encoding;
    }

    private static Encoding FindAnsi()
    {
        // Code page 0 is the system's ANSI code page, which exists on Windows only.
        Encoding? system = OperatingSystem.IsWindows()
            ? CodePagesEncodingProvider.Instance.GetEncoding(0)
            : null;

        return system is not null && system.CodePage != Utf8CodePage
            ? system
            : CodePagesEncodingProvider.Instance.GetEncoding(WesternCodePage)!;
    }
}
