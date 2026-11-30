// OverDrive MediaMarkers: the chapter list in a library-lending audiobook's ID3v2 tag.
//
// THIS IS THE ONE PART OF THE TAG READERS WITH NO FFMPEG ORACLE, AND IT IS NOT A SMALL CAVEAT.
// Everything else in this directory is a translation of FFmpeg's C, checked against ffprobe on
// real files. FFmpeg does not parse OverDrive markers at all - there is no function to translate
// and nothing to compare against - so this file is written from research into other people's
// implementations, and the gate behind it says so in its own name.
//
// WHAT THE EVIDENCE ACTUALLY IS, because the difference matters when this turns out to be wrong:
//
//   There is NO official specification. Searching turns up third-party tools and forum threads
//   and nothing from OverDrive.
//
//   The frame is an ID3v2 TXXX whose description is "OverDrive MediaMarkers". Two independent
//   sources agree on this and it is the firmest fact available.
//
//   The payload is XML-ish, with <Name> and <Time> elements per marker. Agreed by both
//   implementations found.
//
//   AND THE TWO IMPLEMENTATIONS CONTRADICT EACH OTHER ON THE DOCUMENT'S SHAPE, which is the
//   decision this file had to make. The Go library `audiometa` requires a <Markers> root with
//   <Marker> children and hands the whole thing to a strict XML parser, so a document without a
//   root element fails outright. The Python script in chbrown/overdrive issue #39 instead scans
//   for <Name>...</Name><Time>...</Time> pairs and works either way. The tie-breaker is the only
//   person in any source who says they have REAL FILES in front of them: a commenter on
//   freac issue #242 reports that the documents "look like XML but don't have an opening document
//   tag". If that is right, the strict parser fails on every real file - so this one SCANS, and
//   tolerates the wrapper being present or absent. Being tolerant here cannot lose a chapter;
//   being strict can lose all of them.
//
//   The freac maintainer's own summary of the situation, which is worth keeping: "wasn't able to
//   find any [example files] online, so the current implementation is more like a best guess."
//
// MEASURED IN THE USER'S LIBRARY, read-only: of 15,400 files, ZERO carry an OverDrive marker and
// zero carry an ID3 CHAP frame either. So nothing here is exercised by a real file today. That is
// a fact about the collection and not about the format - a corpus proves existence, never limits -
// but it does mean this code has never met its subject.
//
// Sources, so a future reader can re-check rather than re-guess:
//   https://github.com/chbrown/overdrive/issues/39        (Python, scans for Name/Time pairs)
//   https://github.com/simonhull/audiometa                (Go, internal/mp3/mediamarkers.go)
//   https://github.com/enzo1982/freac/issues/242          (the only first-hand report of real files)

using System;
using System.Collections.Generic;
using System.Globalization;

namespace MediaKernel.Core.Metadata;

/// <summary>One marker: a title and the time it starts.</summary>
public readonly record struct OverDriveMarker(string Name, TimeSpan Start);

/// <summary>Reads the chapter markers OverDrive writes into a TXXX frame.</summary>
public static class OverDriveMarkers
{
    /// <summary>
    /// The TXXX description that identifies the frame, matched case-insensitively.
    /// </summary>
    /// <remarks>
    /// Case-insensitively because `audiometa` lower-cases the description before comparing, which
    /// suggests its author met files that do not use the documented capitalisation. Nothing is lost
    /// by matching loosely: no other frame is called anything like this.
    /// </remarks>
    public const string FrameDescription = "OverDrive MediaMarkers";

    /// <summary>
    /// A ceiling on the document, so a hostile frame cannot make this allocate without limit.
    /// </summary>
    /// <remarks>
    /// THIS LIMIT IS OURS, not the format's - there is no format to take one from. One mebibyte is
    /// what `audiometa` uses and it is generous: a 40-marker chapter list is a few kilobytes.
    /// </remarks>
    public const int MaxDocumentBytes = 1 << 20;

    /// <summary>A ceiling on the marker count, for the same reason.</summary>
    public const int MaxMarkers = 10_000;

    /// <summary>
    /// Parses the marker document. Returns false when it holds nothing usable.
    /// </summary>
    /// <remarks>
    /// Deliberately NOT a strict XML parse, for the reason set out at the top of this file: the one
    /// first-hand report of real files says they have no root element, and a strict parser rejects
    /// such a document entirely. This scans for &lt;Name&gt; followed by &lt;Time&gt;, which reads
    /// both shapes.
    ///
    /// A malformed marker is SKIPPED rather than failing the document. `audiometa` does the
    /// opposite - "any malformed marker fails the whole document" - and that is the wrong trade for
    /// a reader whose alternative is no chapters at all. The same reasoning applies to markers
    /// whose times go backwards: they are kept, and ordering is left to the caller, which sorts by
    /// start time anyway.
    /// </remarks>
    public static bool TryParse(string document, out List<OverDriveMarker> markers)
    {
        markers = [];

        if (string.IsNullOrEmpty(document) || document.Length > MaxDocumentBytes)
            return false;

        int pos = 0;

        while (markers.Count < MaxMarkers)
        {
            if (!TryReadElement(document, ref pos, "Name", out string name))
                break;

            int afterName = pos;
            if (!TryReadElement(document, ref pos, "Time", out string time))
            {
                // A Name with no Time after it is not a marker. Resume from just after that Name
                // rather than from where the failed Time search stopped, so one stray element
                // cannot swallow the markers behind it.
                pos = afterName;
                continue;
            }

            if (!TryParseMarkerTime(time, out TimeSpan start))
                continue;

            // Trimmed, and NOTHING ELSE. The Python script also strips surrounding quotes and
            // asterisks, trailing "(...)" sub-chapter markers, a trailing "continued", and
            // "Disc N" markers - but that script is a file splitter choosing filenames, and those
            // are its product decisions rather than facts about the format. A reader hands back
            // what the file says; what to do about an affix is the caller's call.
            markers.Add(new OverDriveMarker(name.Trim(), start));
        }

        return markers.Count > 0;
    }

    /// <summary>
    /// Finds the next &lt;Element&gt;text&lt;/Element&gt; and returns its text.
    /// </summary>
    private static bool TryReadElement(string document, ref int pos, string element, out string text)
    {
        text = "";

        string open = $"<{element}>";
        string close = $"</{element}>";

        int start = document.IndexOf(open, pos, StringComparison.OrdinalIgnoreCase);
        if (start < 0)
            return false;

        int contentStart = start + open.Length;
        int end = document.IndexOf(close, contentStart, StringComparison.OrdinalIgnoreCase);
        if (end < 0)
            return false;

        text = document[contentStart..end];
        pos = end + close.Length;

        // The markers are reported to carry no attributes, so entity references are the only
        // escaping that could appear. The five XML predefined entities are decoded and nothing
        // else: a numeric reference is left alone rather than guessed at, because no source says
        // whether OverDrive emits them. A freac commenter asked the same question and got no answer.
        if (text.Contains('&'))
            text = text.Replace("&lt;", "<").Replace("&gt;", ">").Replace("&quot;", "\"")
                       .Replace("&apos;", "'").Replace("&amp;", "&");

        return true;
    }

    /// <summary>
    /// A marker time: <c>SS[.f]</c>, <c>M:SS[.f]</c> or <c>H:MM:SS[.f]</c>.
    /// </summary>
    /// <remarks>
    /// THE TWO SOURCES ACCEPT DIFFERENT SETS and this takes the union, because for a reader a
    /// rejected time is a lost chapter. `audiometa` requires at least one colon - it rejects a bare
    /// "5.000" - and requires exactly two digits for seconds, and for minutes too in the
    /// three-part form. The Python script accepts one, two or three colon-separated parts and
    /// is relaxed about widths. So a bare seconds value and a one-digit seconds value are both
    /// accepted here and would be refused by the Go library.
    ///
    /// What is NOT relaxed is the arithmetic. The fraction is 1 to 3 digits scaled to
    /// milliseconds, so ".5" is 500ms and not 5ms - the trap in treating the text after the point
    /// as a number rather than as a fixed-point field. Minutes and hours may exceed 59 in the
    /// leading position ("75:30.250" is 75 minutes), which is a real shape: a single-file
    /// audiobook part runs for hours and some writers never carry into an hours field.
    /// </remarks>
    public static bool TryParseMarkerTime(string value, out TimeSpan time)
    {
        time = default;

        string text = value.Trim();
        if (text.Length == 0)
            return false;

        // A SIGNED TIME IS REJECTED BY THE DIGIT CHECK BELOW, so there is no separate test for one
        // here. There was: "-1:00.000" is on audiometa's reject list and the first version of this
        // method guarded it explicitly. The perturbation that removed that guard stayed green,
        // because splitting on ':' leaves "-1" and the per-character digit loop refuses it anyway.
        //
        // Deleted rather than kept, and the asymmetry is deliberate. Three lines in the tag readers
        // are kept despite being ungateable - get_string's empty-field check, APE's unsigned size
        // wrap, ASF's empty-description check - because they are in FFmpeg's C and this is a
        // translation. There is no C here at all: this file is written from research, so a
        // redundant guard is just something this port made up, and the same rule sends it the other
        // way. The reject case stays in the gate, where it belongs.
        int milliseconds = 0;
        int point = text.IndexOf('.');

        if (point >= 0)
        {
            string fraction = text[(point + 1)..];
            if (fraction.Length is 0 or > 3)
                return false;

            foreach (char c in fraction)
                if (!char.IsAsciiDigit(c))
                    return false;

            // Fixed-point, not an integer: "5" is 500ms, "05" is 50ms, "005" is 5ms.
            milliseconds = int.Parse(fraction, CultureInfo.InvariantCulture);
            for (int i = fraction.Length; i < 3; i++)
                milliseconds *= 10;

            text = text[..point];
        }

        string[] parts = text.Split(':');
        if (parts.Length > 3)
            return false;

        long total = 0;
        foreach (string part in parts)
        {
            if (part.Length is 0 or > 9)
                return false;

            foreach (char c in part)
                if (!char.IsAsciiDigit(c))
                    return false;

            total = total * 60 + long.Parse(part, CultureInfo.InvariantCulture);
        }

        // Only the LEADING component may exceed 59; a "0:60.000" is malformed rather than one
        // minute, and reading it as 60 seconds would silently move a chapter. The check is on the
        // trailing parts, which is what lets "75:30.250" through.
        for (int i = 1; i < parts.Length; i++)
            if (long.Parse(parts[i], CultureInfo.InvariantCulture) > 59)
                return false;

        time = TimeSpan.FromMilliseconds(total * 1000 + milliseconds);
        return true;
    }
}
