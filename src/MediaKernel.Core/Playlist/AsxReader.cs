// Advanced Stream Redirector files (.asx, .wax, .wvx).

using System.Globalization;
using System.Net;

namespace MediaKernel.Core.Playlist;

/// <summary>
/// Reads ASX playlists.
/// </summary>
/// <remarks>
/// ASX looks like XML and is not: names come in any case, ampersands stand bare in addresses,
/// attributes go unquoted and tags unclosed. An XML parser refuses the whole file for any of
/// these, so this goes through it tag by tag and takes what it knows.
/// </remarks>
internal static class AsxReader
{
    /// <exception cref="InvalidDataException">There is no ASX element in the text.</exception>
    public static Playlist Read(string content, string baseDirectory)
    {
        var playlist = new Playlist();
        var listBase = new PlaylistBase(baseDirectory);
        bool isAsx = false;
        Entry? entry = null;

        for (int at = 0; TryReadTag(content, ref at, out Tag tag);)
        {
            if (tag.IsClosing)
            {
                if (tag.Is("entry"))
                    Finish(ref entry, playlist);
                continue;
            }

            if (tag.Is("asx"))
            {
                isAsx = true;
            }
            else if (tag.Is("entry"))
            {
                Finish(ref entry, playlist); // The one before was never closed.
                entry = new Entry { Base = listBase };
            }
            else if (tag.Is("base") && tag.Attribute("href") is { Length: > 0 } address)
            {
                if (entry is null)
                    listBase = PlaylistLocation.Rebase(address, listBase, isReference: false);
                else
                    entry.Base = PlaylistLocation.Rebase(address, entry.Base, isReference: false);
            }
            else if (tag.Is("title"))
            {
                string title = TextFrom(content, at);
                if (entry is null)
                    playlist.Title ??= title;
                else
                    entry.Title ??= title;
            }
            else if (entry is null)
            {
                continue;
            }
            else if (tag.Is("ref"))
            {
                // Further references are other places to get the same thing.
                if (string.IsNullOrEmpty(entry.Location))
                    entry.Location = tag.Attribute("href");
            }
            else if (tag.Is("author"))
            {
                entry.Author ??= TextFrom(content, at);
            }
            else if (tag.Is("duration"))
            {
                entry.Duration = ParseDuration(tag.Attribute("value") ?? TextFrom(content, at));
            }
        }

        if (!isAsx)
            throw new InvalidDataException("This is not an ASX playlist: it has no ASX element.");

        Finish(ref entry, playlist);
        return playlist;
    }

    private static void Finish(ref Entry? entry, Playlist playlist)
    {
        if (entry is not null && !string.IsNullOrEmpty(entry.Location))
        {
            string uri = PlaylistLocation.Resolve(entry.Location, entry.Base);
            playlist.Add(new PlaylistItem(uri, entry.Title ?? string.Empty, entry.Duration)
            {
                Artist = entry.Author ?? string.Empty
            });
        }

        entry = null;
    }

    /// <summary>
    /// Reads the next tag and leaves <paramref name="at"/> behind it.
    /// </summary>
    private static bool TryReadTag(string text, ref int at, out Tag tag)
    {
        tag = default;

        while ((at = text.IndexOf('<', at)) >= 0)
        {
            if (string.CompareOrdinal(text, at, "<!--", 0, 4) == 0)
            {
                int end = text.IndexOf("-->", at, StringComparison.Ordinal);
                at = end < 0 ? at + 4 : end + 3;
                continue;
            }

            if (!StartsTag(text, at))
            {
                at++;
                continue;
            }

            bool closing = text[at + 1] == '/';
            int start = at + (closing ? 2 : 1);
            at = start;
            while (at < text.Length && char.IsAsciiLetterOrDigit(text[at]))
                at++;

            string name = text[start..at];
            tag = new Tag(name, closing, ReadAttributes(text, ref at));
            return true;
        }

        return false;
    }

    /// <summary>A "&lt;" is a tag only with a name behind it; in a title it is a character.</summary>
    private static bool StartsTag(string text, int at)
    {
        int name = at + 1 < text.Length && text[at + 1] == '/' ? at + 2 : at + 1;
        return name < text.Length && char.IsAsciiLetter(text[name]);
    }

    private static List<(string Name, string Value)>? ReadAttributes(string text, ref int at)
    {
        List<(string, string)>? attributes = null;

        while (at < text.Length)
        {
            if (text[at] == '>')
            {
                at++;
                break;
            }

            // The tag was never closed and the next one begins.
            if (text[at] == '<')
                break;

            if (!char.IsAsciiLetter(text[at]))
            {
                at++;
                continue;
            }

            int start = at;
            while (at < text.Length && !char.IsWhiteSpace(text[at]) && text[at] is not ('=' or '>' or '<'))
                at++;
            string name = text[start..at];

            int equals = SkipBlanks(text, at);
            if (equals >= text.Length || text[equals] != '=')
                continue;

            at = SkipBlanks(text, equals + 1);
            (attributes ??= []).Add((name, ReadValue(text, ref at)));
        }

        return attributes;
    }

    private static string ReadValue(string text, ref int at)
    {
        int start = at;

        if (at < text.Length && text[at] is ('"' or '\''))
        {
            int close = text.IndexOf(text[at], at + 1);
            int lineEnd = text.IndexOfAny(['\r', '\n'], at + 1);

            // A quote that is not closed on its line ends with the tag instead.
            if (close >= 0 && (lineEnd < 0 || close < lineEnd))
            {
                at = close + 1;
                return Unescape(text[(start + 1)..close]);
            }

            start++;
            int tagEnd = text.IndexOf('>', start);
            at = Math.Min(tagEnd < 0 ? text.Length : tagEnd, lineEnd < 0 ? text.Length : lineEnd);
            return Unescape(text[start..at].TrimEnd('/', ' '));
        }

        while (at < text.Length && !char.IsWhiteSpace(text[at]) && text[at] != '>')
            at++;

        // <ref href=a.mp3/>
        bool selfClosing = at < text.Length && text[at] == '>' && at > start && text[at - 1] == '/';
        return Unescape(text[start..(selfClosing ? at - 1 : at)]);
    }

    private static int SkipBlanks(string text, int at)
    {
        while (at < text.Length && char.IsWhiteSpace(text[at]))
            at++;
        return at;
    }

    private static string TextFrom(string text, int at)
    {
        int end = at;
        while (end < text.Length && !(text[end] == '<' && StartsTag(text, end)))
            end++;
        return Unescape(text[at..end]);
    }

    /// <summary>Decodes the entities there are and leaves a bare ampersand alone.</summary>
    private static string Unescape(string text) => WebUtility.HtmlDecode(text).Trim();

    /// <summary>Milliseconds in [hours:]minutes:seconds[.fraction], or 0.</summary>
    private static long ParseDuration(string value)
    {
        string[] parts = value.Split(':');
        if (parts.Length is not (2 or 3))
            return 0;

        double seconds = 0;
        foreach (string part in parts)
        {
            if (!double.TryParse(part, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingWhite
                    | NumberStyles.AllowTrailingWhite, CultureInfo.InvariantCulture, out double number))
            {
                return 0;
            }

            seconds = seconds * 60 + number;
        }

        return (long)Math.Round(Math.Min(seconds, int.MaxValue) * 1000);
    }

    private sealed class Entry
    {
        public PlaylistBase Base;
        public string? Location;
        public string? Title;
        public string? Author;
        public long Duration;
    }

    private readonly record struct Tag(string Name, bool IsClosing, List<(string Name, string Value)>? Attributes)
    {
        public bool Is(string name) => Name.Equals(name, StringComparison.OrdinalIgnoreCase);

        public string? Attribute(string name)
        {
            foreach ((string key, string value) in Attributes ?? [])
            {
                if (key.Equals(name, StringComparison.OrdinalIgnoreCase))
                    return value;
            }

            return null;
        }
    }
}
