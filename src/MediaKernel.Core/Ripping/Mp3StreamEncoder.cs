// MediaKernel - MP3 encoding without a stream, for callers that write synchronously
//
// Mp3Encoder is the IAudioEncoder: async, writing into a Stream, with ID3 tags. This is the same encoder (LameApi,
// the translation of lame-3.100 the mp3enc-bitexact gate holds to libmp3lame) set up the same way, taking planar
// 16-bit samples and handing back MP3 bytes, so a muxer can split them into frames for its own container.

using System;
using MediaKernel.Core.Codecs.MP3.Encoder;

namespace MediaKernel.Core.Ripping;

/// <summary>
/// LAME at a constant bitrate, set up as <see cref="Mp3Encoder"/> sets it up (joint stereo for two channels, the
/// reservoir on, no VBR tag), synchronously: samples in, MP3 bytes out.
/// </summary>
public sealed class Mp3StreamEncoder : IDisposable
{
    private readonly LameGlobalFlags gfp;
    private readonly int channels;
    private byte[] buffer = new byte[7200];
    private bool closed;

    public Mp3StreamEncoder(int sampleRate, int channels, int bitrateKbps)
    {
        if (channels is < 1 or > 2) throw new NotSupportedException($"MP3 carries one or two channels, not {channels}.");
        this.channels = channels;
        gfp = LameApi.LameInit() ?? throw new InvalidOperationException("MP3 encoder: lame_init failed.");
        LameSetGet.SetNumChannels(gfp, channels);
        LameSetGet.SetMode(gfp, channels > 1 ? MpegMode.JointStereo : MpegMode.Mono);
        LameSetGet.SetInSamplerate(gfp, sampleRate);
        LameSetGet.SetOutSamplerate(gfp, sampleRate);
        LameSetGet.SetBrate(gfp, bitrateKbps);
        LameSetGet.SetWriteVbrTag(gfp, 0);
        LameSetGet.SetDisableReservoir(gfp, 0);
        LameSetGet.SetCopyright(gfp, 0);
        LameSetGet.SetOriginal(gfp, 1);
        int rc = LameApi.LameInitParams(gfp);
        if (rc < 0)
        {
            throw new InvalidOperationException($"MP3 encoder: lame_init_params rejected {sampleRate} Hz, {channels} channel(s) at {bitrateKbps} kbps (returned {rc}).");
        }
    }

    /// <summary>Samples of delay at the start of the decoded sound: LAME's encoder delay plus the decoder's 529.</summary>
    public int Delay => LameSetGet.GetEncoderDelay(gfp) + 529;

    /// <summary>Encodes samples (right ignored for mono); returns the MP3 bytes this produced, which may be none.</summary>
    public byte[] Encode(ReadOnlySpan<short> left, ReadOnlySpan<short> right)
    {
        if (closed) throw new InvalidOperationException("The encoder has been flushed.");
        int count = left.Length;
        int needed = 1 + (int)(1.25 * count) + 7200;
        if (buffer.Length < needed) buffer = new byte[needed];
        int written = LameApi.LameEncodeBuffer(gfp, left, channels == 2 ? right : default, count, buffer, buffer.Length);
        if (written < 0) throw new InvalidOperationException($"MP3 encoder: lame_encode_buffer returned {written}.");
        return buffer.AsSpan(0, written).ToArray();
    }

    /// <summary>Flushes what LAME still holds; returns the last MP3 bytes.</summary>
    public byte[] Flush()
    {
        if (closed) return [];
        closed = true;
        if (buffer.Length < 7200) buffer = new byte[7200];
        int written = LameApi.LameEncodeFlush(gfp, buffer, buffer.Length);
        return written > 0 ? buffer.AsSpan(0, written).ToArray() : [];
    }

    /// <summary>
    /// Ends this track's part of the bitstream so the NEXT track can continue it, with no
    /// silence at the join - <c>lame_encode_flush_nogap</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>For an album written as one continuous stream.</b> <see cref="Flush"/> makes a
    /// standalone file: it pads the last granule out to a frame boundary and encodes the
    /// padding, which is silence the decoder will play. This flushes the bit buffer where it
    /// stands and leaves the encoder usable, so the next track's samples go into the same
    /// bitstream and the join is inaudible.
    /// </para>
    /// <para>
    /// The encoder stays OPEN deliberately, which is what makes it gapless: carry on calling
    /// <see cref="Encode"/>, and call <see cref="Flush"/> once at the end of the last track.
    /// </para>
    /// </remarks>
    public byte[] FlushNogap()
    {
        if (closed)
            throw new InvalidOperationException(
                "The encoder has been flushed; a gapless flush has to come before the final one.");

        if (buffer.Length < 7200) buffer = new byte[7200];

        int written = LameApi.LameEncodeFlushNogap(gfp, buffer, buffer.Length);

        if (written < 0)
            throw new InvalidOperationException(
                $"MP3 encoder: lame_encode_flush_nogap returned {written}.");

        return written > 0 ? buffer.AsSpan(0, written).ToArray() : [];
    }

    public void Dispose() => LameApi.LameClose(gfp);
}
