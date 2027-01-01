using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using MediaKernel.Core.Codecs.MP3;

namespace MediaKernel.Core.Muxers;

/// <summary>
/// The first frame of an MP3 file, which has no sound in it and says how long the rest is, how
/// much to leave out at either end, and where to go in order to seek.
/// </summary>
/// <remarks>
/// <c>mp3_write_xing</c>, <c>mp3_xing_add_frame</c> and <c>mp3_update_xing</c> of libavformat's
/// mp3enc.c. Write <see cref="Bytes"/> before the audio, give all of the audio to
/// <see cref="Add"/>, then call <see cref="Finish"/> and write <see cref="Bytes"/> again in the
/// same place.
/// </remarks>
internal sealed class Mp3InfoFrame
{
    private const int BagCount = 400, TocSize = 100, XingSize = 156;

    private static readonly int[] Rates = [44100, 48000, 32000];
    private static readonly int[] Mpeg1BitRates = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320];
    private static readonly int[] Mpeg2BitRates = [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160];

    private readonly byte[] frame;
    private readonly int offset;
    private readonly int samplesPerFrame;
    private readonly int[] bitRates;
    private readonly long[] bag = new long[BagCount];
    private readonly byte[] header = new byte[4];
    private int headerFill, frameLeft, frameSize;
    private int frames, want = 1, seen, position, firstBitRate;
    private long size;
    private bool variable;
    private ushort audioCrc;

    private Mp3InfoFrame(byte[] frame, int offset, bool mpeg1)
    {
        this.frame = frame;
        this.offset = offset;
        samplesPerFrame = mpeg1 ? 1152 : 576;
        bitRates = mpeg1 ? Mpeg1BitRates : Mpeg2BitRates;
        size = frame.Length;
    }

    /// <summary>The frame as it is to stand in the file.</summary>
    public ReadOnlyMemory<byte> Bytes => frame;

    /// <summary>A frame for this kind of MP3, or null when there is no such MP3.</summary>
    public static Mp3InfoFrame? TryCreate(int sampleRate, int channels, int kilobits)
    {
        int rateIndex = Array.FindIndex(Rates, r => r == sampleRate || r / 2 == sampleRate || r / 4 == sampleRate);
        if (rateIndex < 0 || channels is not (1 or 2))
            return null;

        int version = sampleRate == Rates[rateIndex] ? 3 : sampleRate == Rates[rateIndex] / 2 ? 2 : 0;
        int[] table = version == 3 ? Mpeg1BitRates : Mpeg2BitRates;
        int best = 1;

        for (int i = 1; i < table.Length; i++)
        {
            if (Math.Abs(table[i] - kilobits) < Math.Abs(table[best] - kilobits))
                best = i;
        }

        int offset = (version == 3, channels) switch { (true, 1) => 17, (true, _) => 32, (false, 1) => 9, _ => 17 } + 4;

        for (int index = best; index < table.Length; index++)
        {
            int length = (version == 3 ? 144 : 72) * table[index] * 1000 / sampleRate;
            if (offset + XingSize > length)
                continue;

            byte[] frame = new byte[length];
            frame[0] = 0xFF;
            frame[1] = (byte)(0xE0 | (version << 3) | 3);
            frame[2] = (byte)((index << 4) | (rateIndex << 2));
            frame[3] = (byte)(channels == 1 ? 3 << 6 : 0);

            Span<byte> tag = frame.AsSpan(offset);
            "Xing"u8.CopyTo(tag);
            tag[7] = 0x0F;      // frames, size, table and quality follow

            for (int i = 0; i < TocSize; i++)
                tag[16 + i] = (byte)(255 * i / TocSize);

            // Who made it. Readers believe the delay below only from a name they know.
            "LAME3.100"u8.CopyTo(tag[120..]);
            return new Mp3InfoFrame(frame, offset, version == 3);
        }

        return null;
    }

    /// <summary>Counts what the encoder has put out, which need not end where a frame does.</summary>
    public void Add(ReadOnlySpan<byte> audio)
    {
        audioCrc = Crc(audioCrc, audio);

        while (!audio.IsEmpty)
        {
            if (frameLeft == 0)
            {
                header[headerFill++] = audio[0];
                audio = audio[1..];
                if (headerFill < 4)
                    continue;

                headerFill = 0;
                frameSize = FrameSize();
                frameLeft = frameSize - 4;
                continue;
            }

            int take = Math.Min(frameLeft, audio.Length);
            audio = audio[take..];
            frameLeft -= take;

            if (frameLeft == 0)
                AddFrame(frameSize);
        }
    }

    private int FrameSize()
    {
        int bitRate = bitRates[Math.Min(header[2] >> 4, 14)];
        int rate = Rates[Math.Min((header[2] >> 2) & 3, 2)] / ((header[1] >> 3 & 3) switch { 3 => 1, 2 => 2, _ => 4 });

        if (header[0] != 0xFF || (header[1] & 0xE6) != 0xE2 || bitRate == 0)
            throw new InvalidOperationException("The MP3 encoder's output is not where a frame should begin.");

        firstBitRate = firstBitRate == 0 ? bitRate : firstBitRate;
        variable |= bitRate != firstBitRate;
        return ((samplesPerFrame / 8 * bitRate * 1000) / rate) + (header[2] >> 1 & 1);
    }

    private void AddFrame(int bytes)
    {
        frames++;
        seen++;
        size += bytes;

        if (want != seen)
            return;

        bag[position] = size;
        seen = 0;

        if (++position < BagCount)
            return;

        // Every other one goes, and each of those that stay now stands for twice as many frames.
        for (int i = 1; i < BagCount; i += 2)
            bag[i >> 1] = bag[i];

        want *= 2;
        position = BagCount / 2;
    }

    /// <summary>Fills in the figures.</summary>
    /// <param name="delay">Samples the encoder puts in front, without those of a decoder.</param>
    /// <param name="samples">Samples per channel that were encoded.</param>
    public void Finish(int delay, long samples)
    {
        Span<byte> tag = frame.AsSpan(offset);

        if (!variable)
            "Info"u8.CopyTo(tag);

        BinaryPrimitives.WriteInt32BigEndian(tag[8..], frames);
        BinaryPrimitives.WriteUInt32BigEndian(tag[12..], (uint)size);

        tag[16] = 0;
        for (int i = 1; i < TocSize; i++)
            tag[16 + i] = (byte)Math.Min(256 * bag[i * position / TocSize] / size, 255);

        int padding = (int)Math.Clamp((frames * (long)samplesPerFrame) - delay - samples, 0, 4095);
        int both = (Math.Min(delay, 4095) << 12) + padding;
        tag[141] = (byte)(both >> 16);
        tag[142] = (byte)(both >> 8);
        tag[143] = (byte)both;

        BinaryPrimitives.WriteUInt32BigEndian(tag[(XingSize - 8)..], (uint)size);
        BinaryPrimitives.WriteUInt16BigEndian(tag[(XingSize - 4)..], audioCrc);
        BinaryPrimitives.WriteUInt16BigEndian(tag[(XingSize - 2)..], Crc(0, frame.AsSpan(0, 190)));
    }

    /// <summary>CRC-16 with the polynomial 0x8005, least significant bit first.</summary>
    private static ushort Crc(ushort crc, ReadOnlySpan<byte> bytes)
    {
        foreach (byte value in bytes)
            crc = (ushort)(CrcTable[(crc ^ value) & 0xFF] ^ (crc >> 8));
        return crc;
    }

    private static readonly ushort[] CrcTable = BuildCrcTable();

    private static ushort[] BuildCrcTable()
    {
        var table = new ushort[256];
        for (int i = 0; i < 256; i++)
        {
            int crc = i;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xA001 : crc >> 1;
            table[i] = (ushort)crc;
        }
        return table;
    }
}
