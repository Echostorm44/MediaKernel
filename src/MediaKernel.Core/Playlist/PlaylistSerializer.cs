// Playlist file format serialization (M3U, M3U8, PLS, XSPF, ASX, WPL)
// Reference: VLC modules/demux/playlist/

using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace MediaKernel.Core.Playlist;

/// <summary>
/// Supported playlist file formats.
/// </summary>
public enum PlaylistFormat
{
    /// <summary>Standard M3U format (basic, no metadata).</summary>
    M3U,

    /// <summary>Extended M3U format (with EXTINF metadata).</summary>
    M3U8,

    /// <summary>PLS format (used by Winamp, etc).</summary>
    PLS,
    
    /// <summary>XSPF (XML Shareable Playlist Format).</summary>
    XSPF,
    
    /// <summary>ASX (Advanced Stream Redirector - Windows Media).</summary>
    ASX,
    
    /// <summary>WPL (Windows Media Player Playlist).</summary>
    WPL
}

/// <summary>
/// Reads and writes playlist files in various formats.
/// </summary>
/// <remarks>
/// A local entry is read as a full path whichever way the file names it, and an entry on a network
/// as the address in the file. Text that is not the format asked for is an
/// <see cref="InvalidDataException"/>; a playlist with nothing in it is an empty playlist.
/// </remarks>
public static class PlaylistSerializer
{
    /// <summary>
    /// UTF-8 without a byte order mark, which is what every format written here wants.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The BOM is forbidden, not merely untidy.</b> RFC 8216 §4.1 says a playlist file "MUST
    /// be encoded in UTF-8" and "MUST NOT contain any Byte Order Mark", and that clients SHOULD
    /// fail to parse one that does. <see cref="Encoding.UTF8"/> emits a BOM, so that is the one
    /// UTF-8 encoding this file must never use.
    /// </para>
    /// <para>
    /// It also settles a disagreement between the two <c>Save</c> overloads: the file one went
    /// through <c>File.WriteAllText</c> with <see cref="Encoding.UTF8"/> and emitted a BOM, while
    /// the stream one called <c>GetBytes</c> on the same encoding, which does not - so the same
    /// playlist came out as different bytes depending on which overload you called. One encoding
    /// used by both removes the question.
    /// </para>
    /// <para>
    /// The non-UTF-8 formats previously used <see cref="Encoding.Default"/>, which on .NET is
    /// already UTF-8 without a BOM. Naming it is not a behaviour change; it stops the file
    /// depending on a property whose value differed on .NET Framework and reads as if a system
    /// codepage were intended.
    /// </para>
    /// </remarks>
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private const string M3UHeader = "#EXTM3U";
    private const string ExtInfPrefix = "#EXTINF:";
    private const string PlaylistTitlePrefix = "#PLAYLIST:";
    private const string PlsHeader = "[playlist]";
    private static readonly XNamespace XspfNamespace = "http://xspf.org/ns/0/";

    /// <summary>
    /// Loads a playlist from a file.
    /// </summary>
    /// <param name="filePath">Path to the playlist file.</param>
    /// <returns>A new Playlist populated with items from the file.</returns>
    /// <exception cref="InvalidDataException">The file is not a playlist.</exception>
    public static Playlist Load(string filePath)
    {
        ArgumentException.ThrowIfNullOrEmpty(filePath);

        if (!File.Exists(filePath))
            throw new FileNotFoundException("Playlist file not found.", filePath);

        var content = PlaylistText.Decode(File.ReadAllBytes(filePath));
        var format = DetectFormat(content, filePath);
        var baseDir = Path.GetDirectoryName(Path.GetFullPath(filePath)) ?? string.Empty;

        return Parse(content, format, baseDir);
    }

    /// <summary>
    /// Loads a playlist from a stream.
    /// </summary>
    /// <param name="stream">Stream containing playlist data.</param>
    /// <param name="format">Format of the playlist data.</param>
    /// <param name="baseDirectory">
    /// The folder relative entries start from. Without one they are returned as written.
    /// </param>
    /// <returns>A new Playlist populated with items from the stream.</returns>
    /// <exception cref="InvalidDataException">The data is not in that format.</exception>
    public static Playlist Load(Stream stream, PlaylistFormat format, string baseDirectory = "")
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(baseDirectory);

        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);

        return Parse(PlaylistText.Decode(buffer.GetBuffer().AsSpan(0, (int)buffer.Length)), format, baseDirectory);
    }

    private static Playlist Parse(string content, PlaylistFormat format, string baseDirectory) => format switch
    {
        PlaylistFormat.M3U or PlaylistFormat.M3U8 => ParseM3U(content, baseDirectory),
        PlaylistFormat.PLS => ParsePLS(content, baseDirectory),
        PlaylistFormat.XSPF => ParseXSPF(content, baseDirectory),
        PlaylistFormat.ASX => AsxReader.Read(content, baseDirectory),
        PlaylistFormat.WPL => ParseWPL(content, baseDirectory),
        _ => throw new NotSupportedException($"Unsupported playlist format: {format}")
    };

    /// <summary>
    /// Saves a playlist to a file.
    /// </summary>
    /// <param name="playlist">The playlist to save.</param>
    /// <param name="filePath">Destination file path.</param>
    /// <param name="format">Format to save in (defaults to M3U8).</param>
    /// <param name="useRelativePaths">Whether to use relative paths from the playlist file location.</param>
    public static void Save(Playlist playlist, string filePath, PlaylistFormat format = PlaylistFormat.M3U8, bool useRelativePaths = false)
    {
        ArgumentNullException.ThrowIfNull(playlist);
        ArgumentException.ThrowIfNullOrEmpty(filePath);

        var baseDir = Path.GetDirectoryName(Path.GetFullPath(filePath)) ?? string.Empty;
        var content = format switch
        {
            PlaylistFormat.M3U => GenerateM3U(playlist, baseDir, useRelativePaths, extended: false),
            PlaylistFormat.M3U8 => GenerateM3U(playlist, baseDir, useRelativePaths, extended: true),
            PlaylistFormat.PLS => GeneratePLS(playlist, baseDir, useRelativePaths),
            PlaylistFormat.XSPF => GenerateXSPF(playlist, baseDir, useRelativePaths),
            _ => throw new NotSupportedException($"Unsupported playlist format: {format}")
        };

        // One encoding for every format: see Utf8NoBom.
        File.WriteAllText(filePath, content, Utf8NoBom);
    }

    /// <summary>
    /// Saves a playlist to a stream.
    /// </summary>
    public static void Save(Playlist playlist, Stream stream, PlaylistFormat format = PlaylistFormat.M3U8, string baseDirectory = "", bool useRelativePaths = false)
    {
        ArgumentNullException.ThrowIfNull(playlist);
        ArgumentNullException.ThrowIfNull(stream);

        var content = format switch
        {
            PlaylistFormat.M3U => GenerateM3U(playlist, baseDirectory, useRelativePaths, extended: false),
            PlaylistFormat.M3U8 => GenerateM3U(playlist, baseDirectory, useRelativePaths, extended: true),
            PlaylistFormat.PLS => GeneratePLS(playlist, baseDirectory, useRelativePaths),
            PlaylistFormat.XSPF => GenerateXSPF(playlist, baseDirectory, useRelativePaths),
            _ => throw new NotSupportedException($"Unsupported playlist format: {format}")
        };

        // One encoding for every format: see Utf8NoBom.
        var bytes = Utf8NoBom.GetBytes(content);
        stream.Write(bytes);
    }

    /// <summary>
    /// Detects the format of a playlist file.
    /// </summary>
    public static PlaylistFormat DetectFormat(string content, string filePath = "")
    {
        // Check by content first
        var firstLine = content.AsSpan().TrimStart();
        if (firstLine.StartsWith(M3UHeader.AsSpan(), StringComparison.OrdinalIgnoreCase))
            return PlaylistFormat.M3U8;

        if (firstLine.StartsWith(PlsHeader.AsSpan(), StringComparison.OrdinalIgnoreCase))
            return PlaylistFormat.PLS;
        
        // XML-based formats - need to distinguish between XSPF, ASX, WPL
        if (firstLine.StartsWith("<?xml".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
            firstLine.StartsWith("<".AsSpan()))
        {
            if (content.Contains("<asx", StringComparison.OrdinalIgnoreCase))
                return PlaylistFormat.ASX;
            if (content.Contains("<smil", StringComparison.OrdinalIgnoreCase))
                return PlaylistFormat.WPL;
            if (content.Contains("<playlist", StringComparison.OrdinalIgnoreCase))
                return PlaylistFormat.XSPF;
        }

        // Fallback to extension
        var extension = Path.GetExtension(filePath).ToLowerInvariant();
        return extension switch
        {
            ".m3u8" => PlaylistFormat.M3U8,
            ".m3u" => PlaylistFormat.M3U,
            ".pls" => PlaylistFormat.PLS,
            ".xspf" => PlaylistFormat.XSPF,
            ".asx" or ".wax" or ".wvx" => PlaylistFormat.ASX,
            ".wpl" => PlaylistFormat.WPL,
            _ => PlaylistFormat.M3U // Default assumption
        };
    }

    private static Playlist ParseM3U(string content, string baseDirectory)
    {
        // Any line of text is an entry, so only what cannot be one tells another kind of file.
        if (content.Contains('\0') || content.AsSpan().TrimStart().StartsWith("<"))
            throw new InvalidDataException("This is not an M3U playlist.");

        var playlist = new Playlist();
        var start = new PlaylistBase(baseDirectory);
        var lines = content.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);

        string? pendingTitle = null;
        long pendingDuration = 0;

        foreach (var rawLine in lines)
        {
            // Only these: a name may start with another kind of blank.
            var line = rawLine.Trim(' ', '\t');

            if (string.IsNullOrEmpty(line))
                continue;

            if (line.StartsWith('#'))
            {
                if (line.StartsWith(ExtInfPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    // Parse EXTINF: duration,title
                    var info = line.AsSpan(ExtInfPrefix.Length);
                    int commaIndex = info.IndexOf(',');

                    if (commaIndex >= 0)
                    {
                        pendingDuration = ParseSeconds(info[..commaIndex]);
                        pendingTitle = info[(commaIndex + 1)..].Trim().ToString();
                    }
                }
                else if (line.StartsWith(PlaylistTitlePrefix, StringComparison.OrdinalIgnoreCase))
                {
                    string title = line[PlaylistTitlePrefix.Length..].Trim();
                    if (title.Length > 0)
                        playlist.Title = title;
                }
                // Skip other comments/directives
                continue;
            }

            // This is a media URI
            string uri = PlaylistLocation.Resolve(line, start);
            var item = new PlaylistItem(uri, pendingTitle ?? string.Empty, pendingDuration);
            playlist.Add(item);

            // Reset pending metadata
            pendingTitle = null;
            pendingDuration = 0;
        }

        return playlist;
    }

    /// <summary>
    /// The milliseconds in an EXTINF length, which may have a fraction and attributes behind it.
    /// </summary>
    /// <returns>0 for the -1 that means a stream, and for anything that is not a length.</returns>
    private static long ParseSeconds(ReadOnlySpan<char> text)
    {
        text = text.Trim();
        int end = text.IndexOfAny(' ', '\t');
        if (end >= 0)
            text = text[..end];

        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds)
            && seconds > 0 && seconds < int.MaxValue
                ? (long)Math.Round(seconds * 1000)
                : 0;
    }

    private static Playlist ParsePLS(string content, string baseDirectory)
    {
        var playlist = new Playlist();
        var start = new PlaylistBase(baseDirectory);
        bool hasHeader = false;
        var lines = content.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);

        // Parse into a dictionary by entry number
        var entries = new Dictionary<int, (string? File, string? Title, long Duration)>();

        foreach (var rawLine in lines)
        {
            // Only these: a name may start with another kind of blank.
            var line = rawLine.Trim(' ', '\t');

            if (line.StartsWith('['))
            {
                hasHeader |= line.StartsWith(PlsHeader, StringComparison.OrdinalIgnoreCase);
                continue;
            }

            int equalsIndex = line.IndexOf('=');
            if (equalsIndex <= 0)
                continue;

            var key = line[..equalsIndex].Trim();
            var value = line[(equalsIndex + 1)..].Trim(' ', '\t');

            // Extract entry number from key (e.g., File1, Title1, Length1)
            if (TryParseEntryKey(key, "File", out int fileNum))
            {
                if (!entries.TryGetValue(fileNum, out var entry))
                    entry = (null, null, 0);
                entries[fileNum] = (value, entry.Title, entry.Duration);
            }
            else if (TryParseEntryKey(key, "Title", out int titleNum))
            {
                if (!entries.TryGetValue(titleNum, out var entry))
                    entry = (null, null, 0);
                entries[titleNum] = (entry.File, value, entry.Duration);
            }
            else if (TryParseEntryKey(key, "Length", out int lengthNum))
            {
                if (int.TryParse(value, out int durationSec) && durationSec > 0)
                {
                    if (!entries.TryGetValue(lengthNum, out var entry))
                        entry = (null, null, 0);
                    entries[lengthNum] = (entry.File, entry.Title, durationSec * 1000L);
                }
            }
        }

        if (!hasHeader && entries.Count == 0)
            throw new InvalidDataException($"This is not a PLS playlist: it has no {PlsHeader} section.");

        // Create playlist items in order
        foreach (var num in entries.Keys.Order())
        {
            var entry = entries[num];
            if (string.IsNullOrEmpty(entry.File))
                continue;

            string uri = PlaylistLocation.Resolve(entry.File, start);
            var item = new PlaylistItem(uri, entry.Title ?? string.Empty, entry.Duration);
            playlist.Add(item);
        }

        return playlist;
    }

    private static bool TryParseEntryKey(string key, string prefix, out int number)
    {
        number = 0;
        if (!key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;

        var numPart = key.AsSpan(prefix.Length);
        return int.TryParse(numPart, out number);
    }

    private static string GenerateM3U(Playlist playlist, string baseDirectory, bool useRelativePaths, bool extended)
    {
        var builder = new StringBuilder();

        if (extended)
        {
            builder.AppendLine(M3UHeader);
            if (!string.IsNullOrWhiteSpace(playlist.Title))
                builder.AppendLine(PlaylistTitlePrefix + PlaylistText.OneLine(playlist.Title));
        }

        foreach (var item in playlist.Items)
        {
            if (extended)
            {
                int durationSeconds = (int)(item.DurationMilliseconds / 1000);
                string title = string.IsNullOrEmpty(item.Title) ? Path.GetFileName(item.Uri) : item.Title;

                if (!string.IsNullOrEmpty(item.Artist))
                {
                    title = $"{item.Artist} - {title}";
                }

                builder.AppendLine($"{ExtInfPrefix}{durationSeconds},{PlaylistText.OneLine(title)}");
            }

            builder.AppendLine(PlaylistLocation.ToPlain(item.Uri, baseDirectory, useRelativePaths));
        }

        return builder.ToString();
    }

    private static string GeneratePLS(Playlist playlist, string baseDirectory, bool useRelativePaths)
    {
        var builder = new StringBuilder();
        builder.AppendLine(PlsHeader);

        int index = 1;
        foreach (var item in playlist.Items)
        {
            string uri = PlaylistLocation.ToPlain(item.Uri, baseDirectory, useRelativePaths);
            builder.AppendLine($"File{index}={uri}");

            string title = string.IsNullOrEmpty(item.Title) ? Path.GetFileName(item.Uri) : item.Title;
            if (!string.IsNullOrEmpty(item.Artist))
            {
                title = $"{item.Artist} - {title}";
            }
            builder.AppendLine($"Title{index}={PlaylistText.OneLine(title)}");

            int durationSeconds = (int)(item.DurationMilliseconds / 1000);
            builder.AppendLine($"Length{index}={durationSeconds}");

            index++;
        }

        builder.AppendLine($"NumberOfEntries={playlist.Count}");
        builder.AppendLine("Version=2");

        return builder.ToString();
    }

    private static Playlist ParseXSPF(string content, string baseDirectory)
    {
        XElement root = ParseXml(content, "playlist", "an XSPF");
        XNamespace ns = root.Name.Namespace;
        PlaylistBase start = WithXmlBase(root, new PlaylistBase(baseDirectory));

        var playlist = new Playlist { Title = NullIfBlank(root.Element(ns + "title")?.Value) };

        var trackList = root.Element(ns + "trackList");
        if (trackList == null)
            return playlist;

        start = WithXmlBase(trackList, start);

        foreach (var track in trackList.Elements(ns + "track"))
        {
            var location = track.Element(ns + "location");
            string written = location?.Value.Trim() ?? string.Empty;
            if (written.Length == 0)
                continue;

            PlaylistBase from = WithXmlBase(location!, WithXmlBase(track, start));
            string uri = PlaylistLocation.Resolve(written, from, isReference: true);

            _ = long.TryParse(track.Element(ns + "duration")?.Value, NumberStyles.Integer,
                CultureInfo.InvariantCulture, out long durationMs);

            playlist.Add(new PlaylistItem(uri, track.Element(ns + "title")?.Value ?? string.Empty, durationMs)
            {
                Artist = track.Element(ns + "creator")?.Value ?? string.Empty,
                Album = track.Element(ns + "album")?.Value ?? string.Empty
            });
        }

        return playlist;
    }

    /// <summary>XSPF lets any element say where the relative locations inside it start.</summary>
    private static PlaylistBase WithXmlBase(XElement element, PlaylistBase from) =>
        element.Attribute(XNamespace.Xml + "base")?.Value.Trim() is { Length: > 0 } written
            ? PlaylistLocation.Rebase(written, from, isReference: true)
            : from;

    private static string? NullIfBlank(string? text) =>
        string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    /// <summary>
    /// Parses XML and checks that it is the kind of document asked for.
    /// </summary>
    private static XElement ParseXml(string content, string rootName, string kind)
    {
        XElement root;
        try
        {
            root = XDocument.Parse(content.TrimStart()).Root!;
        }
        catch (XmlException ex)
        {
            throw new InvalidDataException($"This is not {kind} playlist: {ex.Message}", ex);
        }

        return root.Name.LocalName.Equals(rootName, StringComparison.OrdinalIgnoreCase)
            ? root
            : throw new InvalidDataException(
                $"This is not {kind} playlist: its root element is '{root.Name.LocalName}'.");
    }

    private static string GenerateXSPF(Playlist playlist, string baseDirectory, bool useRelativePaths)
    {
        var doc = new XDocument(
            new XDeclaration("1.0", "UTF-8", null),
            new XElement(XspfNamespace + "playlist",
                new XAttribute("version", "1"),
                new XAttribute(XNamespace.Xmlns + "xspf", XspfNamespace)
            )
        );
        
        var root = doc.Root!;

        // The playlist's own name. XSPF has a place for it and this did not write it, so saving
        // a named playlist and loading it back lost the name - silently, and the reader has
        // always read this element. XSPF requires title to precede trackList.
        if (!string.IsNullOrEmpty(playlist.Title))
            root.Add(new XElement(XspfNamespace + "title", PlaylistText.OneLine(playlist.Title)));

        var trackList = new XElement(XspfNamespace + "trackList");
        
        foreach (var item in playlist.Items)
        {
            string uri = PlaylistLocation.ToReference(item.Uri, baseDirectory, useRelativePaths);
            
            var track = new XElement(XspfNamespace + "track",
                new XElement(XspfNamespace + "location", uri)
            );
            
            if (!string.IsNullOrEmpty(item.Title))
                track.Add(new XElement(XspfNamespace + "title", PlaylistText.OneLine(item.Title)));
            if (!string.IsNullOrEmpty(item.Artist))
                track.Add(new XElement(XspfNamespace + "creator", PlaylistText.OneLine(item.Artist)));
            if (!string.IsNullOrEmpty(item.Album))
                track.Add(new XElement(XspfNamespace + "album", PlaylistText.OneLine(item.Album)));
            if (item.DurationMilliseconds > 0)
                track.Add(new XElement(XspfNamespace + "duration", item.DurationMilliseconds));
            
            trackList.Add(track);
        }
        
        root.Add(trackList);
        
        // A StringWriter whose Encoding is UTF-8, which is NOT a detail.
        //
        // The XDeclaration above already asks for UTF-8, and XDocument.Save(TextWriter)
        // OVERRIDES it with the writer's own encoding. A plain StringWriter holds UTF-16
        // in memory and reports Encoding.Unicode, so the file went out as UTF-8 bytes
        // carrying `encoding="utf-16"` - and every conforming XML parser refuses it:
        //
        //   .NET XDocument.Load / XmlReader: "There is no Unicode byte order mark.
        //                                     Cannot switch to Unicode."
        //   Python ElementTree:              "encoding specified in XML declaration is
        //                                     incorrect"
        //
        // So every XSPF this tree wrote was unreadable by anything but this tree, and the
        // round trip could not see it: our own reader takes the bytes through
        // File.ReadAllText, which trusts the BOM and never looks at the declaration. That
        // is why the `playlist-formats` gate parses the FILE with XmlReader rather than
        // re-reading it with us.
        using var writer = new Utf8StringWriter();
        doc.Save(writer);
        return writer.ToString();
    }

    /// <summary>
    /// A <see cref="StringWriter"/> that reports UTF-8, so a written XML declaration matches
    /// the bytes the caller will actually write.
    /// </summary>
    private sealed class Utf8StringWriter : StringWriter
    {
        public override Encoding Encoding => Utf8NoBom;
    }
    
    /// <summary>
    /// Parses a WPL (Windows Media Player Playlist) file.
    /// WPL uses SMIL-like XML structure.
    /// </summary>
    private static Playlist ParseWPL(string content, string baseDirectory)
    {
        XElement root = ParseXml(content, "smil", "a WPL");
        var start = new PlaylistBase(baseDirectory);
        var playlist = new Playlist();

        // Extract title from head/title
        if (FindElementIgnoreCase(root, "head") is { } head
            && FindElementIgnoreCase(head, "title") is { } title)
        {
            playlist.Title = title.Value.Trim();
        }

        // Find the seq element containing media items
        if (FindElementIgnoreCase(root, "body") is not { } body
            || FindElementIgnoreCase(body, "seq") is not { } seq)
        {
            return playlist;
        }

        foreach (var media in FindElementsIgnoreCase(seq, "media"))
        {
            var src = GetAttributeIgnoreCase(media, "src");
            if (!string.IsNullOrEmpty(src))
                playlist.Add(new PlaylistItem(PlaylistLocation.Resolve(src, start)));
        }

        return playlist;
    }

    // Helper methods for case-insensitive XML parsing
    private static XElement? FindElementIgnoreCase(XElement parent, string name)
    {
        return parent.Elements()
            .FirstOrDefault(e => string.Equals(e.Name.LocalName, name, StringComparison.OrdinalIgnoreCase));
    }
    
    private static IEnumerable<XElement> FindElementsIgnoreCase(XElement parent, string name)
    {
        return parent.Elements()
            .Where(e => string.Equals(e.Name.LocalName, name, StringComparison.OrdinalIgnoreCase));
    }
    
    private static string? GetAttributeIgnoreCase(XElement element, string name)
    {
        var attr = element.Attributes()
            .FirstOrDefault(a => string.Equals(a.Name.LocalName, name, StringComparison.OrdinalIgnoreCase));
        return attr?.Value;
    }
}
