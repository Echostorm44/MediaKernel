using MediaKernel.Core.Audio.Wasapi;

namespace MediaKernel.Core.Audio;

/// <summary>
/// An <see cref="IAudioOutput"/> that writes raw interleaved PCM to a stream instead of to a
/// device, so the output path can be asserted on rather than listened to.
/// </summary>
/// <remarks>
/// <para>
/// There was no way to test the sink path. The three real backends all need hardware, and a test
/// that renders to the default device and captures the loopback is tolerance-based,
/// machine-dependent and silent when the machine has no output — which is to say it is evidence
/// about the machine as much as about the code. Everything from the decoder to the device could
/// therefore be wrong in a way no gate would notice, and "it sounded fine" is the only check this
/// project has ever had for it.
/// </para>
/// <para>
/// This is deliberately the same interface as <see cref="WasapiAudioOutput"/> and the Core Audio
/// and PulseAudio backends, not a simplified stand-in: a gate that exercises a different contract
/// from the one playback uses proves something about the gate. The transport states are honoured,
/// so <see cref="Write"/> returns zero before <see cref="Start"/> and while paused exactly as a
/// device does, and volume and mute go through the same ramp arithmetic the WASAPI path uses —
/// <see cref="WasapiAudioOutput.ApplyGain(Span{float}, int, float, float)"/> is called rather than
/// reimplemented, so at unity gain this sink is a pure pass-through by construction and at any
/// other gain it agrees with the device to the last sample. That function stays where it is
/// because its own tests point at it there; the small oddity of a portable sink calling into the
/// WASAPI class is cheaper than relocating a tested surface for tidiness.
/// </para>
/// <para>
/// <b>It differs from a device in one way, on purpose.</b> A device accepts as many frames as its
/// ring buffer has room for and returns that count, leaving the caller to retry the rest; this
/// accepts every frame it is offered. A sink that sometimes refuses frames would make a
/// sample-exact comparison depend on retry timing, and the point here is that two runs produce
/// identical bytes. Position comes from frames written rather than from a clock for the same
/// reason, and latency is zero because there is no buffer to be behind.
/// </para>
/// </remarks>
public sealed class FileAudioOutput : IAudioOutput
{
    /// <summary>The device id this sink reports, so a caller can select it by name.</summary>
    public const string DeviceId = "mediakernel.file";

    private readonly Stream stream;
    private readonly bool leaveOpen;
    private readonly AudioOutputDevice[] devices;

    private AudioFormat format;
    private bool isInitialized;
    private bool isStarted;
    private bool isPaused;
    private bool isDisposed;

    private float volume = 1.0f;
    private bool isMuted;

    /// <summary>
    /// The gain the previous <see cref="Write"/> ended on, so the next one ramps from there
    /// instead of stepping. Mirrors <c>appliedVolume</c> in the WASAPI path.
    /// </summary>
    private float appliedVolume = 1.0f;

    private AudioOutputStatistics statistics;
    private long framesWritten;

    /// <summary>Creates a sink over a caller-owned stream.</summary>
    /// <param name="stream">Where the PCM goes. Must be writable.</param>
    /// <param name="leaveOpen">
    /// When true, disposing this sink leaves the stream open, which is what a caller wants when
    /// it means to read the bytes back.
    /// </param>
    public FileAudioOutput(Stream stream, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanWrite)
            throw new ArgumentException("The sink needs a writable stream.", nameof(stream));

        this.stream = stream;
        this.leaveOpen = leaveOpen;
        devices =
        [
            new AudioOutputDevice
            {
                DeviceId = DeviceId,
                DisplayName = "MediaKernel file sink",
                IsDefault = true
            }
        ];
    }

    /// <summary>Creates a sink that writes to a new file at <paramref name="path"/>.</summary>
    public FileAudioOutput(string path)
        : this(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read), leaveOpen: false)
    {
    }

    /// <summary>Frames of audio handed to the stream, which is also the playback position.</summary>
    public long FramesWritten => Volatile.Read(ref framesWritten);

    /// <summary>The format this sink was initialised with.</summary>
    public AudioFormat Format => format;

    /// <inheritdoc/>
    public bool Initialize(AudioFormat format)
    {
        ObjectDisposedException.ThrowIf(isDisposed, this);

        // Loud rather than silently wrong. An AudioBuffer is one pointer and a frame count, which
        // describes interleaved audio and cannot describe planar: there is nowhere to put the
        // other channels' base addresses. The device backends have the same limitation and reach
        // it by writing the first plane and calling it stereo.
        if (format.IsPlanar)
        {
            throw new NotSupportedException(
                $"{format.SampleFormat} is planar, and AudioBuffer carries a single pointer. " +
                "Interleave before the sink.");
        }

        if (format.SampleRate <= 0 || format.ChannelCount <= 0)
        {
            throw new ArgumentException(
                $"A sink needs a real format; got {format.SampleRate} Hz and {format.ChannelCount} channel(s).",
                nameof(format));
        }

        this.format = format;
        isInitialized = true;
        return true;
    }

    /// <inheritdoc/>
    public void Start()
    {
        ObjectDisposedException.ThrowIf(isDisposed, this);
        if (!isInitialized)
            throw new InvalidOperationException("Initialize before Start, as the device backends require.");

        isStarted = true;
        isPaused = false;
    }

    /// <inheritdoc/>
    public void Stop()
    {
        isStarted = false;
        isPaused = false;
    }

    /// <inheritdoc/>
    public void Pause() => isPaused = true;

    /// <inheritdoc/>
    public void Resume() => isPaused = false;

    /// <inheritdoc/>
    /// <remarks>
    /// Returns the whole frame count or zero: see the note on the type about why this does not
    /// do partial writes.
    /// </remarks>
    public unsafe int Write(in AudioBuffer buffer)
    {
        ObjectDisposedException.ThrowIf(isDisposed, this);

        // Same order as the device: not running means nothing is consumed, and the caller is
        // expected to notice it got zero back.
        if (!isInitialized || !isStarted || isPaused)
            return 0;

        if (buffer.FrameCount <= 0 || buffer.DataPointer == 0)
            return 0;

        int bytes = buffer.FrameCount * format.BytesPerFrame;
        var span = new Span<byte>((void*)buffer.DataPointer, bytes);

        float startGain = appliedVolume;
        float endGain = isMuted ? 0f : volume;
        if (startGain != 1f || endGain != 1f)
        {
            // The device applies gain to its own mapped buffer, which it owns. This sink is
            // handed the caller's memory, so the gain goes onto a copy: scaling in place would
            // mutate a decoded frame the caller may still be holding, and at unity gain no copy
            // is made at all.
            byte[] scratch = span.ToArray();
            ApplyGainInPlace(scratch, buffer.FrameCount, startGain, endGain);
            stream.Write(scratch);
        }
        else
        {
            stream.Write(span);
        }

        appliedVolume = endGain;

        long total = Interlocked.Add(ref framesWritten, buffer.FrameCount);
        statistics.FramesWritten = total;
        statistics.BufferFillLevel = 0f;   // nothing is queued; it is already in the stream
        return buffer.FrameCount;
    }

    /// <summary>
    /// Applies the volume ramp to interleaved bytes, through the same arithmetic the WASAPI path
    /// uses so the two cannot drift apart.
    /// </summary>
    private void ApplyGainInPlace(byte[] interleaved, int frameCount, float startGain, float endGain)
    {
        int channels = format.ChannelCount;
        int sampleCount = frameCount * channels;

        switch (format.SampleFormat)
        {
            case AudioSampleFormat.Float32:
                WasapiAudioOutput.ApplyGain(
                    System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(
                        interleaved.AsSpan())[..sampleCount],
                    channels, startGain, endGain);
                break;

            case AudioSampleFormat.Int16:
                WasapiAudioOutput.ApplyGain(
                    System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(
                        interleaved.AsSpan())[..sampleCount],
                    channels, startGain, endGain);
                break;

            default:
                // The device throws here too. Writing the samples through unscaled would be worse
                // than refusing: the file would be right about the audio and silently wrong about
                // the volume that was asked for.
                throw new NotSupportedException(
                    $"Volume is not implemented for {format.SampleFormat} output.");
        }
    }

    /// <inheritdoc/>
    public void Flush() => stream.Flush();

    /// <inheritdoc/>
    /// <remarks>Derived from frames written, not from a clock, so two runs agree exactly.</remarks>
    public long GetPositionMicroseconds() =>
        format.SampleRate > 0 ? FramesWritten * 1_000_000L / format.SampleRate : 0;

    /// <inheritdoc/>
    /// <remarks>Zero: there is no ring buffer for the audio to be sitting in.</remarks>
    public long GetLatencyMicroseconds() => 0;

    /// <inheritdoc/>
    public AudioOutputStatistics GetStatistics()
    {
        var snapshot = statistics;
        snapshot.FramesWritten = FramesWritten;
        snapshot.LatencyMicroseconds = 0;
        return snapshot;
    }

    /// <inheritdoc/>
    public ReadOnlySpan<AudioOutputDevice> GetDevices() => devices;

    /// <inheritdoc/>
    /// <remarks>
    /// False for anything but <see cref="DeviceId"/>, or null, since there is only the one. A sink that accepted any id and kept
    /// writing to the same stream would report success for a device change that did not happen.
    /// </remarks>
    public bool SetDevice(string? deviceId) =>
        deviceId is null || string.Equals(deviceId, DeviceId, StringComparison.Ordinal);

    /// <inheritdoc/>
    public float Volume
    {
        get => volume;
        set => volume = Math.Clamp(value, 0.0f, 1.0f);
    }

    /// <inheritdoc/>
    public bool IsMuted
    {
        get => isMuted;
        set => isMuted = value;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (isDisposed)
            return;

        isDisposed = true;
        isStarted = false;

        try
        {
            stream.Flush();
        }
        finally
        {
            if (!leaveOpen)
                stream.Dispose();
        }
    }
}
