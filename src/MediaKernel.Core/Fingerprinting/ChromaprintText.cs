// The form in which a Chromaprint fingerprint travels: what fpcalc prints as FINGERPRINT and
// AcoustID takes. Translated from Chromaprint's fingerprint_compressor.cpp and
// fingerprint_decompressor.cpp, with their bit packing and base64.

using System;
using System.Buffers.Text;
using System.Collections.Generic;

namespace MediaKernel.Core.Fingerprinting;

/// <summary>Writes a Chromaprint fingerprint as text, and reads it back.</summary>
/// <remarks>
/// Neighbouring subfingerprints differ in few bits, so what is stored of each is where it differs
/// from the one before: the distances from one such bit to the next in 3 bits each, ended by 0. A
/// distance of 7 or more is stored as 7, and the rest of it in 5 bits after all the others.
/// </remarks>
public static class ChromaprintText
{
    /// <summary>The most subfingerprints the 24 bits of the header can count, which is 24 days of sound.</summary>
    public const int MaximumLength = 0xFFFFFF;

    private const int Header = 4, More = 7;

    /// <summary>The text for a fingerprint, as AcoustID takes it: URL-safe base64 without padding.</summary>
    /// <param name="fingerprint">What <see cref="ChromaprintFingerprinter"/> computed. May be empty.</param>
    /// <param name="algorithm">The algorithm it was computed with.</param>
    public static string Encode(ReadOnlySpan<uint> fingerprint, ChromaprintAlgorithm algorithm = ChromaprintAlgorithm.Test2) =>
        Base64Url.EncodeToString(Compress(fingerprint, algorithm));

    /// <summary>The bytes the text stands for.</summary>
    /// <inheritdoc cref="Encode"/>
    public static byte[] Compress(ReadOnlySpan<uint> fingerprint, ChromaprintAlgorithm algorithm = ChromaprintAlgorithm.Test2)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(fingerprint.Length, MaximumLength, nameof(fingerprint));
        if (algorithm is < 0 or > (ChromaprintAlgorithm)255)
            throw new ArgumentOutOfRangeException(nameof(algorithm));

        var distances = new List<byte>(fingerprint.Length * 6);
        var rests = new List<byte>();
        uint before = 0;
        foreach (uint value in fingerprint)
        {
            int last = 0, bit = 1;
            for (uint changed = value ^ before; changed != 0; changed >>= 1, bit++)
            {
                if ((changed & 1) == 0)
                    continue;
                int distance = bit - last;
                last = bit;
                distances.Add((byte)Math.Min(distance, More));
                if (distance >= More)
                    rests.Add((byte)(distance - More));
            }
            distances.Add(0);
            before = value;
        }

        int middle = Header + PackedSize(distances.Count, 3);
        var result = new byte[middle + PackedSize(rests.Count, 5)];
        result[0] = (byte)algorithm;
        result[1] = (byte)(fingerprint.Length >> 16);
        result[2] = (byte)(fingerprint.Length >> 8);
        result[3] = (byte)fingerprint.Length;
        Pack(distances, 3, result.AsSpan(Header));
        Pack(rests, 5, result.AsSpan(middle));
        return result;
    }

    /// <summary>Reads a fingerprint back from its text.</summary>
    /// <returns>Whether it is one, whole and in this form.</returns>
    public static bool TryDecode(ReadOnlySpan<char> text, out uint[] fingerprint, out ChromaprintAlgorithm algorithm)
    {
        fingerprint = [];
        algorithm = default;

        // A stray '=' or space is not what fpcalc prints, though .NET would read past it.
        if (text.ContainsAnyExcept(Alphabet) || !Base64Url.IsValid(text))
            return false;
        ReadOnlySpan<byte> bytes = Base64Url.DecodeFromChars(text);
        if (bytes.Length < Header)
            return false;

        int count = (bytes[1] << 16) | (bytes[2] << 8) | bytes[3];
        ReadOnlySpan<byte> body = bytes[Header..];

        // Each one takes at least the three bits of its end, so this is no more than the text is long.
        if (count > body.Length * 8L / 3)
            return false;

        int distances = 0, rests = 0;
        for (int found = 0; found < count; distances++)
        {
            if ((distances + 1L) * 3 > body.Length * 8L)
                return false;
            int distance = Unpack(body, distances, 3);
            found += distance == 0 ? 1 : 0;
            rests += distance == More ? 1 : 0;
        }

        ReadOnlySpan<byte> tail = body[PackedSize(distances, 3)..];
        if (tail.Length < PackedSize(rests, 5))
            return false;

        var result = new uint[count];
        uint before = 0, changed = 0;
        for (int i = 0, n = 0, bit = 0, rest = 0; i < distances; i++)
        {
            int distance = Unpack(body, i, 3);
            if (distance == 0)
            {
                before = result[n++] = before ^ changed;
                (changed, bit) = (0, 0);
                continue;
            }
            bit += distance == More ? More + Unpack(tail, rest++, 5) : distance;
            if (bit > 32)
                return false;
            changed |= 1u << (bit - 1);
        }

        algorithm = (ChromaprintAlgorithm)bytes[0];
        fingerprint = result;
        return true;
    }

    private static readonly System.Buffers.SearchValues<char> Alphabet =
        System.Buffers.SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_");

    private static int PackedSize(int count, int width) => (int)(((long)count * width + 7) / 8);

    /// <summary>Lowest bits first, one value after the other across the bytes.</summary>
    private static void Pack(List<byte> values, int width, Span<byte> into)
    {
        int held = 0, bits = 0, at = 0;
        foreach (byte value in values)
        {
            held |= value << bits;
            for (bits += width; bits >= 8; bits -= 8, held >>= 8)
                into[at++] = (byte)held;
        }
        if (bits > 0)
            into[at] = (byte)held;
    }

    private static int Unpack(ReadOnlySpan<byte> from, int index, int width)
    {
        long bit = (long)index * width;
        int at = (int)(bit / 8), shift = (int)(bit % 8);
        int two = from[at] | (at + 1 < from.Length ? from[at + 1] << 8 : 0);
        return (two >> shift) & ((1 << width) - 1);
    }
}
