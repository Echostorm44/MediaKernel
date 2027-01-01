using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using MediaKernel.Core.Codecs.MP3;

namespace MediaKernel.Core.Metadata;

/// <summary>What a file says about how loud it is.</summary>
/// <remarks>
/// Gains are in dB and bring the file to -18 LUFS, the ReplayGain 2 reference, in every format: an
/// Opus file's R128 gain, which is stated against -23 LUFS, is converted. A peak is a linear value
/// where 1 is full scale. Null is a figure the file does not state.
/// </remarks>
public sealed record LoudnessFigures
{
    /// <summary>The gain for this file on its own, in dB.</summary>
    public double? TrackGainDb { get; init; }

    /// <summary>The highest sample of this file.</summary>
    public double? TrackPeak { get; init; }

    /// <summary>The gain for the album it is on, in dB.</summary>
    public double? AlbumGainDb { get; init; }

    /// <summary>The highest sample of the album.</summary>
    public double? AlbumPeak { get; init; }

    /// <summary>
    /// What has to be applied to take back what MP3Gain, or a tool like it, did to the audio. A
    /// file with steps here other than zero has been levelled already.
    /// </summary>
    public Mp3GainUndoRecord? Mp3GainUndo { get; init; }

    /// <summary>The lowest and highest gain field of this file, as MP3Gain recorded them.</summary>
    public (int Lowest, int Highest)? Mp3GainMinMax { get; init; }

    /// <summary>The same over the album.</summary>
    public (int Lowest, int Highest)? Mp3GainAlbumMinMax { get; init; }
}

/// <summary>What to do with one figure. The default is to leave it alone.</summary>
public readonly record struct LoudnessField
{
    internal bool IsMentioned { get; private init; }

    internal double? Value { get; private init; }

    /// <summary>Leave whatever the file says as it is.</summary>
    public static LoudnessField Keep => default;

    /// <summary>Take the figure out of the file.</summary>
    public static LoudnessField Remove => new() { IsMentioned = true };

    /// <summary>State this figure.</summary>
    public static LoudnessField Set(double value) => new() { IsMentioned = true, Value = value };

    /// <summary>The same as <see cref="Set"/>.</summary>
    public static implicit operator LoudnessField(double value) => Set(value);
}

/// <summary>Which figures to set, which to remove and, by saying nothing, which to leave.</summary>
public sealed record LoudnessChange
{
    /// <summary>In dB, to bring this file to -18 LUFS. See <see cref="LoudnessTags.GainFor"/>.</summary>
    public LoudnessField TrackGainDb { get; init; }

    /// <summary>Linear, 1 being full scale.</summary>
    public LoudnessField TrackPeak { get; init; }

    /// <summary>In dB, to bring the album to -18 LUFS.</summary>
    public LoudnessField AlbumGainDb { get; init; }

    /// <summary>Linear, 1 being full scale.</summary>
    public LoudnessField AlbumPeak { get; init; }
}

/// <summary>What a write of loudness figures did.</summary>
/// <param name="Changed">False when the file said all of it already, and was not touched.</param>
/// <param name="Figures">What the file says now, read back from it.</param>
/// <param name="Write">How it was written, or null when it was not.</param>
public sealed record LoudnessTagResult(bool Changed, LoudnessFigures Figures, TagWriteResult? Write);

/// <summary>
/// Reads and writes the figures other players level by: REPLAYGAIN_*, R128_* and MP3GAIN_*.
/// </summary>
/// <remarks>
/// <para>
/// Only these entries are edited. Every other frame, comment, atom and item is carried as the
/// bytes it is stored as, and an entry that already says the same is not rewritten either.
/// </para>
/// <para>
/// Where each goes: TXXX frames in ID3v2 (MP3, WAV, AIFF), and beside them the APE tag when an MP3
/// has one; comments in FLAC and Ogg; freeform atoms in MP4; descriptors in ASF; the APE tag of
/// Monkey's Audio, WavPack and TTA. Opus gets R128_TRACK_GAIN and R128_ALBUM_GAIN. It has no tag
/// for a peak, so a peak is written there only over a REPLAYGAIN_*_PEAK that exists. RVA2, XRVA and
/// RGAD frames are kept in step when a file has them and are never added.
/// </para>
/// </remarks>
public static class LoudnessTags
{
    /// <summary>The level the gains in <see cref="LoudnessFigures"/> lead to.</summary>
    public const double ReferenceLufs = -18;

    /// <summary>The largest gain that is accepted, up or down. RGAD has no room for more.</summary>
    public const double MaximumGainDb = 51;

    /// <summary>The highest peak that is accepted, which is 36 dB over full scale.</summary>
    public const double MaximumPeak = 64;

    /// <summary>The gain to state for something this loud.</summary>
    public static double GainFor(double integratedLufs) => ReferenceLufs - integratedLufs;

    /// <summary>What the file says.</summary>
    /// <remarks>
    /// When an MP3 states a figure more than once, a TXXX frame counts before the APE tag, and
    /// both before RVA2, XRVA and RGAD.
    /// </remarks>
    public static LoudnessFigures Read(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        return TagWriter.ReadLoudness(path);
    }

    /// <summary>Sets and removes figures, leaving the rest of the file as it is.</summary>
    /// <param name="path">The file to change.</param>
    /// <param name="change">What to set and what to remove.</param>
    /// <param name="options">
    /// <see cref="TagWriteOptions.AllowInPlace"/>, <see cref="TagWriteOptions.PaddingBytes"/>,
    /// <see cref="TagWriteOptions.Id3v2Version"/> and <see cref="TagWriteOptions.BeforeCommit"/>
    /// count here, the last being called only when something changes.
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// A figure that is not a number, or is beyond <see cref="MaximumGainDb"/> or
    /// <see cref="MaximumPeak"/>. The file is untouched.
    /// </exception>
    public static LoudnessTagResult Write(string path, LoudnessChange change, TagWriteOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(change);
        return Apply(path, new LoudnessEdit(change), options);
    }

    /// <summary>
    /// Moves every figure the file states by what was done to its audio, for a file that has just
    /// been levelled. Figures it does not state are not added.
    /// </summary>
    /// <remarks>
    /// Gains go down by <paramref name="appliedDb"/> and peaks move with the audio. An
    /// MP3GAIN_UNDO in an MP3 is added to, so that MP3Gain can still take everything back.
    /// </remarks>
    /// <param name="path">The levelled file.</param>
    /// <param name="appliedDb">What levelling reported as applied.</param>
    /// <param name="options">As for <see cref="Write"/>.</param>
    public static LoudnessTagResult Shift(string path, double appliedDb, TagWriteOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);

        if (!double.IsFinite(appliedDb) || Math.Abs(appliedDb) > 2 * MaximumGainDb)
            throw new ArgumentOutOfRangeException(nameof(appliedDb), appliedDb, "This is not a change of level.");

        return Apply(path, new LoudnessEdit(appliedDb, Path.GetExtension(path).Equals(
            ".mp3", StringComparison.OrdinalIgnoreCase)), options);
    }

    private static LoudnessTagResult Apply(string path, LoudnessEdit edit, TagWriteOptions? options)
    {
        TagWriteResult? written = TagWriter.EditLoudness(path, edit, options ?? new TagWriteOptions());
        return new LoudnessTagResult(written is not null, Read(path), written);
    }
}

internal enum LoudnessFigure
{
    TrackGain, TrackPeak, AlbumGain, AlbumPeak,
}

/// <summary>A change of loudness figures, asked one stored entry at a time.</summary>
internal sealed class LoudnessEdit
{
    private const double R128ReferenceOffset = 5; // -18 LUFS against -23.

    private static readonly (string Name, LoudnessFigure Figure, bool R128)[] Names =
    [
        ("REPLAYGAIN_TRACK_GAIN", LoudnessFigure.TrackGain, false),
        ("REPLAYGAIN_TRACK_PEAK", LoudnessFigure.TrackPeak, false),
        ("REPLAYGAIN_ALBUM_GAIN", LoudnessFigure.AlbumGain, false),
        ("REPLAYGAIN_ALBUM_PEAK", LoudnessFigure.AlbumPeak, false),
        ("R128_TRACK_GAIN", LoudnessFigure.TrackGain, true),
        ("R128_ALBUM_GAIN", LoudnessFigure.AlbumGain, true),
    ];

    private static readonly string[] MinMaxNames = ["MP3GAIN_MINMAX", "MP3GAIN_ALBUM_MINMAX"];

    private readonly LoudnessField[] fields = new LoudnessField[4];
    private readonly double shift;
    private readonly int steps;
    private readonly bool shifts;

    public LoudnessEdit(LoudnessChange change)
    {
        fields[(int)LoudnessFigure.TrackGain] = change.TrackGainDb;
        fields[(int)LoudnessFigure.TrackPeak] = change.TrackPeak;
        fields[(int)LoudnessFigure.AlbumGain] = change.AlbumGainDb;
        fields[(int)LoudnessFigure.AlbumPeak] = change.AlbumPeak;

        for (int i = 0; i < fields.Length; i++)
        {
            if (fields[i].Value is { } value)
                Check((LoudnessFigure)i, value);
        }
    }

    public LoudnessEdit(double appliedDb, bool countSteps)
    {
        shifts = true;
        shift = appliedDb;
        steps = countSteps ? Mp3GainEditor.StepsForDecibels(appliedDb) : 0;
    }

    public static bool IsAlbum(LoudnessFigure figure) => figure >= LoudnessFigure.AlbumGain;

    public static bool IsPeak(LoudnessFigure figure) =>
        figure is LoudnessFigure.TrackPeak or LoudnessFigure.AlbumPeak;

    private static void Check(LoudnessFigure figure, double value)
    {
        bool fits = IsPeak(figure)
            ? value is >= 0 and <= LoudnessTags.MaximumPeak
            : Math.Abs(value) <= LoudnessTags.MaximumGainDb;

        if (!fits)
            throw new ArgumentOutOfRangeException(figure.ToString(), value, IsPeak(figure)
                ? $"A peak is a linear value from 0 to {LoudnessTags.MaximumPeak}, 1 being full scale."
                : $"A gain is at most {LoudnessTags.MaximumGainDb} dB up or down.");
    }

    /// <summary>The value a figure is to have. False when it is to stay as it is.</summary>
    public bool TryNext(LoudnessFigure figure, double? now, out double? next)
    {
        if (!shifts)
        {
            next = fields[(int)figure].Value;
            return fields[(int)figure].IsMentioned;
        }

        next = now;
        if (now is not { } value)
            return false;

        next = IsPeak(figure) ? value * Math.Pow(10, shift / 20) : value - shift;
        Check(figure, next.Value);
        return true;
    }

    /// <summary>
    /// Makes the change in a list of named entries, adding what is missing at the end.
    /// </summary>
    /// <param name="entries">What the file holds.</param>
    /// <param name="read">An entry's name and text, or null for one that is not of this kind.</param>
    /// <param name="build">An entry of this name and text, given the one it replaces.</param>
    /// <param name="mayAdd">Whether a figure the list does not have goes into it.</param>
    /// <param name="opus">Whether a gain that is added is an R128 one, and a peak is not.</param>
    /// <param name="lowerCase">How to spell a name that is added when nothing is there to go by.</param>
    /// <returns>Whether anything changed.</returns>
    public bool Apply<T>(List<T> entries, Func<T, (string Name, string? Text)?> read,
                         Func<string, string, T?, T> build, bool mayAdd,
                         bool opus = false, bool lowerCase = false) where T : class
    {
        bool changed = false;

        // A new name goes in the case of those that are there.
        string? like = entries.Select(e => read(e)?.Name)
            .FirstOrDefault(n => n is not null && Names.Any(k => k.Name.Equals(n, StringComparison.OrdinalIgnoreCase)));
        bool lower = like is null ? lowerCase : like == like.ToLowerInvariant();

        foreach (string name in Names.Select(n => n.Name).Append(Mp3GainUndo.FieldName).Concat(MinMaxNames))
        {
            List<int> at = [];
            for (int i = 0; i < entries.Count; i++)
            {
                if (read(entries[i]) is { } entry && entry.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                    at.Add(i);
            }

            string? now = at.Count > 0 ? read(entries[at[0]])!.Value.Text ?? "" : null;
            bool r128 = name.StartsWith("R128", StringComparison.Ordinal);
            bool peak = name.EndsWith("_PEAK", StringComparison.Ordinal);
            string? next = Next(name, now);

            if (next == now || (now is null && (!mayAdd || r128 != opus || (opus && peak))))
                continue;

            changed = true;

            for (int i = at.Count - 1; i > 0; i--)
                entries.RemoveAt(at[i]);

            if (at.Count == 0)
                entries.Add(build(lower ? name.ToLowerInvariant() : name, next!, null));
            else if (next is null)
                entries.RemoveAt(at[0]);
            else
                entries[at[0]] = build(read(entries[at[0]])!.Value.Name, next, entries[at[0]]);
        }

        return changed;
    }

    /// <summary>What an entry is to say, given what it says. The same text when that is right.</summary>
    private string? Next(string name, string? now)
    {
        if (name == Mp3GainUndo.FieldName)
        {
            if (steps == 0 || !Mp3GainUndo.TryParse(now, out Mp3GainUndoRecord undo))
                return now;

            undo = Mp3GainUndo.Accumulate(undo, steps);
            return Mp3GainUndo.Format(undo.LeftSteps, undo.RightSteps, undo.Wrapped);
        }

        if (MinMaxNames.Contains(name))
        {
            return steps == 0 || MinMax(now) is not { } range ? now : string.Create(
                CultureInfo.InvariantCulture, $"{range.Lowest + steps:D3},{range.Highest + steps:D3}");
        }

        (_, LoudnessFigure figure, bool r128) = Array.Find(Names, n => n.Name == name);
        double? value = Parse(now, r128);

        if (!TryNext(figure, value, out double? next))
            return now;

        if (next is null)
            return null;

        string text = Format(next.Value, IsPeak(figure), r128);
        return value is { } v && Format(v, IsPeak(figure), r128) == text ? now : text;
    }

    private static string Format(double value, bool peak, bool r128)
    {
        if (r128)
            return Math.Round((value - R128ReferenceOffset) * 256).ToString("F0", CultureInfo.InvariantCulture);

        if (peak)
            return value.ToString("F6", CultureInfo.InvariantCulture);

        // Adding zero takes the sign off a zero.
        return (Math.Round(value, 2) + 0.0).ToString("F2", CultureInfo.InvariantCulture) + " dB";
    }

    private static double? Parse(string? text, bool r128)
    {
        if (text is null)
            return null;

        text = text.Trim();
        if (text.EndsWith("dB", StringComparison.OrdinalIgnoreCase))
            text = text[..^2].Trim();

        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
            || !double.IsFinite(value))
        {
            return null;
        }

        return r128 ? (value / 256) + R128ReferenceOffset : value;
    }

    private static (int Lowest, int Highest)? MinMax(string? text) =>
        text?.Split(',') is [string low, string high]
        && int.TryParse(low, NumberStyles.Integer, CultureInfo.InvariantCulture, out int lowest)
        && int.TryParse(high, NumberStyles.Integer, CultureInfo.InvariantCulture, out int highest)
            ? (lowest, highest)
            : null;

    /// <summary>The figures in a list of entries, the first that can be read counting.</summary>
    public static LoudnessFigures Figures(List<(string Name, string? Text)> entries)
    {
        double? Of(LoudnessFigure figure) => Names.Where(n => n.Figure == figure)
            .OrderByDescending(n => n.R128)
            .SelectMany(n => All(n.Name).Select(t => Parse(t, n.R128)))
            .FirstOrDefault(v => v is not null);

        IEnumerable<string?> All(string name) =>
            entries.Where(e => e.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Select(e => e.Text);

        return new LoudnessFigures
        {
            TrackGainDb = Of(LoudnessFigure.TrackGain),
            TrackPeak = Of(LoudnessFigure.TrackPeak),
            AlbumGainDb = Of(LoudnessFigure.AlbumGain),
            AlbumPeak = Of(LoudnessFigure.AlbumPeak),
            Mp3GainUndo = All(Mp3GainUndo.FieldName).Select(t => Mp3GainUndo.TryParse(t, out var undo)
                ? undo : (Mp3GainUndoRecord?)null).FirstOrDefault(u => u is not null),
            Mp3GainMinMax = All(MinMaxNames[0]).Select(MinMax).FirstOrDefault(m => m is not null),
            Mp3GainAlbumMinMax = All(MinMaxNames[1]).Select(MinMax).FirstOrDefault(m => m is not null),
        };
    }
}
