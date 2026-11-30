using System.Globalization;

namespace MediaKernel.Core.Codecs.MP3;

/// <summary>
/// A record of a levelling that has been applied, so it can be taken back.
/// </summary>
/// <remarks>
/// <c>mp3gain</c>'s own fields, because a levelling applied by one tool should be undoable by
/// another: a user who levels a library with this and later installs <c>mp3gain</c> should not
/// find their files un-undoable, and the reverse.
/// </remarks>
public readonly record struct Mp3GainUndoRecord
{
    /// <summary>Steps applied to the left channel, or to a mono file's only channel.</summary>
    public int LeftSteps { get; init; }

    /// <summary>Steps applied to the right channel.</summary>
    public int RightSteps { get; init; }

    /// <summary>
    /// Whether the original file had any granule whose gain wrapped, which mp3gain records so an
    /// undo knows it cannot restore the file exactly.
    /// </summary>
    /// <remarks>
    /// Always false for anything this library writes: <see cref="Mp3GainEditor"/> refuses a change
    /// that would not fit rather than wrapping, so there is nothing to warn about. It is read
    /// because a file levelled elsewhere may say otherwise, and in that case the undo is not
    /// reliable and a caller should be told.
    /// </remarks>
    public bool Wrapped { get; init; }

    /// <summary>The change this record would undo, in dB.</summary>
    public double AppliedDb => LeftSteps * Mp3GainEditor.DecibelsPerStep;

    /// <summary>Whether this record describes any change at all.</summary>
    public bool IsChange => LeftSteps != 0 || RightSteps != 0;
}

/// <summary>
/// Reads and writes <c>mp3gain</c>'s undo fields, which live in an APE tag at the end of the file.
/// </summary>
/// <remarks>
/// <para>
/// A lossless levelling is reversible only if something remembers what was applied. The edit
/// itself leaves no trace — that is the point of it — so the record goes in a tag, and it goes in
/// the tag <c>mp3gain</c> uses so the two tools can undo each other's work.
/// </para>
/// <para>
/// The format is <c>MP3GAIN_UNDO</c> = <c>"+004,+004,N"</c>: signed step counts for left and
/// right with an explicit sign and three digits, then <c>N</c> or <c>W</c> for whether anything
/// wrapped. Reproduced exactly, including the zero padding, because a tool that reads it with a
/// fixed-width parse would otherwise fail on ours.
/// </para>
/// </remarks>
public static class Mp3GainUndo
{
    /// <summary>The APE field name mp3gain uses.</summary>
    public const string FieldName = "MP3GAIN_UNDO";

    /// <summary>
    /// The field value for a levelling of <paramref name="steps"/>, as the undo that reverses it.
    /// </summary>
    /// <remarks>
    /// The value stored is what must be APPLIED to get back, so it is the negation of what was
    /// done — which is mp3gain's convention and the one that makes the field usable without
    /// knowing which tool wrote it.
    /// </remarks>
    public static string Format(int steps) => Format(-steps, -steps, wrapped: false);

    /// <summary>The field value for an explicit per-channel undo.</summary>
    public static string Format(int leftSteps, int rightSteps, bool wrapped) =>
        string.Create(CultureInfo.InvariantCulture,
            $"{leftSteps:+000;-000},{rightSteps:+000;-000},{(wrapped ? 'W' : 'N')}");

    /// <summary>
    /// Parses an <c>MP3GAIN_UNDO</c> value.
    /// </summary>
    /// <remarks>
    /// Tolerant of spacing and of a missing wrap flag, because the field is written by several
    /// tools, but not of a malformed step count: a value that cannot be read is reported as
    /// unparseable rather than defaulted to zero, which would present "no levelling to undo" for
    /// a file that has been levelled.
    /// </remarks>
    public static bool TryParse(string? value, out Mp3GainUndoRecord record)
    {
        record = default;
        if (string.IsNullOrWhiteSpace(value))
            return false;

        string[] parts = value.Split(',');
        if (parts.Length < 2)
            return false;

        if (!int.TryParse(parts[0].Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture,
                          out int left))
        {
            return false;
        }

        if (!int.TryParse(parts[1].Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture,
                          out int right))
        {
            return false;
        }

        bool wrapped = parts.Length > 2 &&
                       parts[2].Trim().StartsWith("W", StringComparison.OrdinalIgnoreCase);

        record = new Mp3GainUndoRecord
        {
            LeftSteps = left,
            RightSteps = right,
            Wrapped = wrapped
        };
        return true;
    }

    /// <summary>
    /// Combines an existing undo record with a further levelling.
    /// </summary>
    /// <remarks>
    /// Levelling a file twice must leave one record that undoes both, not the second one
    /// overwriting the first — otherwise the first change becomes permanent and the file can
    /// never be returned to its original volume. This is why the record is accumulated rather
    /// than replaced, and it is the same reasoning as Opus's set-versus-adjust distinction.
    /// </remarks>
    public static Mp3GainUndoRecord Accumulate(Mp3GainUndoRecord existing, int furtherSteps) =>
        new()
        {
            LeftSteps = existing.LeftSteps - furtherSteps,
            RightSteps = existing.RightSteps - furtherSteps,
            Wrapped = existing.Wrapped
        };
}
