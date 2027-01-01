using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace MediaKernel.Core.Audio.Wasapi
{
    /// <summary>
    /// WASAPI audio output implementation for Windows.
    /// 
    /// Uses shared mode with event-driven callbacks for low-latency playback.
    /// Target buffer size: ~40ms for responsive A/V sync.
    /// </summary>
    public sealed class WasapiAudioOutput : IAudioOutput
    {
        /// <summary>
        /// How much audio to ask the device to hold. The default, 40 ms, suits video, where the
        /// picture has to answer to the sound; a music player that shares the machine with other
        /// work wants a few hundred, since a longer buffer rides out a longer interruption.
        /// </summary>
        /// <remarks>
        /// A request. The device may round it, and <see cref="BufferMilliseconds"/> has what it gave.
        /// </remarks>
        public int TargetBufferMilliseconds
        {
            get => targetBufferMilliseconds;
            init
            {
                ArgumentOutOfRangeException.ThrowIfLessThan(value, 10);
                ArgumentOutOfRangeException.ThrowIfGreaterThan(value, 2000);
                targetBufferMilliseconds = value;
            }
        }

        private readonly int targetBufferMilliseconds = 40;
        
        // COM interface pointers
        private nint deviceEnumerator;
        private nint audioDevice;
        private nint audioClient;
        private nint renderClient;
        private nint audioClock;
        
        // Format and buffer info
        private AudioFormat format;
        private WaveFormatExtensible waveFormat;
        private uint bufferFrameCount;
        private int bytesPerFrame;
        
        // Clock tracking
        private ulong clockFrequency;
        private long streamLatencyRefTime;
        
        // State
        private volatile bool isInitialized;
        private volatile bool isStarted;
        private volatile bool isPaused;
        private bool disposed;
        
        // Statistics
        private AudioOutputStatistics statistics;
        
        // Volume. `volume` is what the host asked for; `appliedVolume` is the gain the last sample
        // written was given. A change ramps from one to the other across the next buffer, because
        // a step in gain is a step in the waveform and is heard as a click - dragging a slider
        // would otherwise crackle at every buffer.
        private float volume = 1.0f;
        private float appliedVolume = 1.0f;
        private bool anyWritten;
        private bool isMuted;
        
        // Device list cache
        private List<AudioOutputDevice> cachedDevices = [];

        /// <summary>The endpoint SetDevice asked for, or null to follow the system default.</summary>
        private string? requestedDeviceId;

        /// <summary>The endpoint actually open, so selecting it again is a no-op rather than a reopen.</summary>
        private string? activeDeviceId;

        // Losing the device. When the endpoint goes away (unplugged, the default device changed, a
        // Remote Desktop session's audio disconnected) every call fails, or the device simply stops
        // taking samples. Write then reopens on the current default device instead of reporting
        // "nothing written" for ever, which left the player blocked in silence.
        private static readonly long ReopenInterval = Stopwatch.Frequency / 2;
        private static readonly long StallLimit = Stopwatch.Frequency * 2;
        private long nextReopen;
        private long fullSince;
        private int reopenCount;
        private volatile bool deviceLost;
        private bool restartAfterReopen;
        private bool pauseAfterReopen;

        // The device clock restarts at zero on a new endpoint; this carries the old one's position
        // across, so the position never runs backwards.
        private long positionOffsetMicroseconds;
        private long lastPositionMicroseconds;

        /// <summary>How many times the output has reopened on a new device after losing one.</summary>
        public int ReopenCount => reopenCount;

        /// <summary>
        /// Whether exclusive mode was asked for. Shared is the default, because exclusive takes
        /// the endpoint away from every other application on the machine.
        /// </summary>
        public bool ExclusiveModeRequested { get; }

        /// <summary>
        /// Whether the stream actually ended up exclusive. Not the same question as
        /// <see cref="ExclusiveModeRequested"/>, and the difference is the point: exclusive mode
        /// fails for ordinary reasons — another application holds the endpoint, the format is not
        /// natively supported, the user has switched it off in the sound control panel — and this
        /// output falls back to shared rather than refusing to play. Something has to be able to
        /// tell the two apart, or "exclusive mode" could be silently never granted and nothing
        /// would ever say so.
        /// </summary>
        public bool IsExclusive { get; private set; }

        /// <summary>
        /// Why exclusive mode was not granted, or null when it was not asked for or was granted.
        /// </summary>
        public string? ExclusiveModeFallbackReason { get; private set; }

        /// <summary>
        /// Why <see cref="Initialize"/> could not open an endpoint at all, or null when it did.
        /// </summary>
        /// <remarks>
        /// <b>"It returned false" is not a diagnosis, and this project spent an evening on
        /// that.</b> A full gate run failed on a machine with six working sound devices, and
        /// what the gate could report was <c>opened=False reason=none</c> - because the only
        /// reason this class carried was about exclusive mode, and the failure was earlier than
        /// that. The cause was that the session was a Remote Desktop one with audio redirection
        /// off, which has no render endpoint at all: <c>GetDefaultAudioEndpoint</c> answers
        /// ERROR_NOT_FOUND and enumeration returns nothing in any state. That is a fact about
        /// the session rather than a fault, and a player that cannot open audio should be able
        /// to say which of the two it is.
        /// </remarks>
        public string? InitializeFailureReason { get; private set; }

        /// <summary>
        /// Creates a new WASAPI audio output.
        /// </summary>
        /// <param name="exclusiveMode">
        /// Request exclusive use of the endpoint: no mixing with other applications, no resampling
        /// by Windows, and the lowest latency the hardware will do. The format has to be one the
        /// device supports natively, since <see cref="AudioClientStreamFlags.AutoConvertPcm"/> is
        /// not available in this mode, and the request can be refused — see
        /// <see cref="IsExclusive"/>.
        /// </param>
        public WasapiAudioOutput(bool exclusiveMode = false)
        {
            ExclusiveModeRequested = exclusiveMode;

            WasapiInterop.CoIncrementMTAUsage(out mtaUsage);
        }

        private nint mtaUsage;

        /// <inheritdoc/>
        public bool Initialize(AudioFormat audioFormat)
        {
            if (isInitialized)
                return true;
            
            format = audioFormat;
            bytesPerFrame = format.BytesPerFrame;
            waveFormat = WaveFormatExtensible.Create(format);
            InitializeFailureReason = null;
            
            try
            {
                if (!EnsureEnumerator())
                    return false;

                int hr;

                // The endpoint SetDevice chose, or the system default when nothing was chosen.
                var enumeratorVtable = new DeviceEnumeratorVtable(deviceEnumerator);

                if (requestedDeviceId is { } chosen)
                {
                    hr = enumeratorVtable.GetDevice(deviceEnumerator, chosen, out audioDevice);

                    // A chosen device that has since been unplugged falls back to the default
                    // rather than leaving the caller silent, and forgets the choice so the
                    // fallback is not re-litigated on every reopen.
                    if (hr < 0 || audioDevice == 0)
                    {
                        requestedDeviceId = null;
                        hr = enumeratorVtable.GetDefaultAudioEndpoint(
                            deviceEnumerator, DataFlow.Render, Role.Multimedia, out audioDevice);
                    }
                }
                else
                {
                    hr = enumeratorVtable.GetDefaultAudioEndpoint(
                        deviceEnumerator, DataFlow.Render, Role.Multimedia, out audioDevice);
                }

                if (hr < 0)
                {
                    InitializeFailureReason = DescribeEndpointLookup(hr);
                    return false;
                }

                // Which endpoint this actually is, so SetDevice can tell a real change from a
                // request for the one already open.
                var openedVtable = new DeviceVtable(audioDevice);
                activeDeviceId = null;
                if (openedVtable.GetId(audioDevice, out nint openedIdPtr) >= 0 && openedIdPtr != 0)
                {
                    activeDeviceId = Marshal.PtrToStringUni(openedIdPtr);
                    Marshal.FreeCoTaskMem(openedIdPtr);
                }
                
                // Activate audio client
                var deviceVtable = new DeviceVtable(audioDevice);
                hr = deviceVtable.Activate(
                    audioDevice,
                    in WasapiGuids.IID_IAudioClient,
                    WasapiInterop.CLSCTX_ALL,
                    0,
                    out audioClient);
                
                if (hr < 0)
                    return false;
                
                var clientVtable = new AudioClientVtable(audioClient);

                if (!InitializeClient(ref clientVtable))
                    return false;

                // Get actual buffer size
                hr = clientVtable.GetBufferSize(audioClient, out bufferFrameCount);
                if (hr < 0)
                    return false;
                
                // Get stream latency
                clientVtable.GetStreamLatency(audioClient, out streamLatencyRefTime);
                
                // Get render client
                hr = clientVtable.GetService(
                    audioClient,
                    in WasapiGuids.IID_IAudioRenderClient,
                    out renderClient);
                
                if (hr < 0)
                    return false;
                
                // Get audio clock
                hr = clientVtable.GetService(
                    audioClient,
                    in WasapiGuids.IID_IAudioClock,
                    out audioClock);
                
                if (hr >= 0)
                {
                    var clockVtable = new AudioClockVtable(audioClock);
                    clockVtable.GetFrequency(audioClock, out clockFrequency);
                }
                
                isInitialized = true;
                return true;
            }
            catch
            {
                Cleanup();
                return false;
            }
        }

        /// <summary>
        /// The format the default render endpoint is actually running, or null when there is no
        /// endpoint to ask.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Worth having for two reasons. Exclusive mode does no conversion, so this is the format
        /// most likely to be accepted natively and the one anything wanting exclusive use should
        /// resample to. And it makes an otherwise unanswerable question answerable: if the device
        /// refuses <b>its own mix format</b> in exclusive mode, the fault is in the caller's
        /// Initialize and not in the hardware. Without that distinction, "exclusive mode is never
        /// granted on this machine" and "exclusive mode is broken" look identical.
        /// </para>
        /// <para>
        /// A format the mixer reports that does not map onto <see cref="AudioSampleFormat"/>
        /// returns null rather than a guess: the point of asking is to learn what the device
        /// takes, and inventing an answer defeats it.
        /// </para>
        /// </remarks>
        public static AudioFormat? TryGetDefaultDeviceFormat()
        {
            if (!OperatingSystem.IsWindows())
                return null;

            WasapiInterop.CoIncrementMTAUsage(out nint mtaUsage);

            nint enumerator = 0, device = 0, client = 0, formatPtr = 0;
            try
            {
                if (WasapiInterop.CoCreateInstance(
                        in WasapiGuids.CLSID_MMDeviceEnumerator, 0, WasapiInterop.CLSCTX_ALL,
                        in WasapiGuids.IID_IMMDeviceEnumerator, out enumerator) < 0)
                    return null;

                var enumeratorVtable = new DeviceEnumeratorVtable(enumerator);
                if (enumeratorVtable.GetDefaultAudioEndpoint(
                        enumerator, DataFlow.Render, Role.Multimedia, out device) < 0)
                    return null;

                var deviceVtable = new DeviceVtable(device);
                if (deviceVtable.Activate(
                        device, in WasapiGuids.IID_IAudioClient, WasapiInterop.CLSCTX_ALL, 0,
                        out client) < 0)
                    return null;

                var clientVtable = new AudioClientVtable(client);
                if (clientVtable.GetMixFormat(client, out formatPtr) < 0 || formatPtr == 0)
                    return null;

                var header = Marshal.PtrToStructure<WaveFormatEx>(formatPtr);

                // WAVE_FORMAT_EXTENSIBLE carries the real sample type in its SubFormat GUID; the
                // tag itself only says "look further down".
                bool isFloat;
                if (header.FormatTag == WaveFormatEx.WAVE_FORMAT_EXTENSIBLE)
                {
                    var extensible = Marshal.PtrToStructure<WaveFormatExtensible>(formatPtr);
                    isFloat = extensible.SubFormat == WasapiGuids.KSDATAFORMAT_SUBTYPE_IEEE_FLOAT;
                }
                else
                {
                    isFloat = header.FormatTag == WaveFormatEx.WAVE_FORMAT_IEEE_FLOAT;
                }

                AudioSampleFormat? sampleFormat = (isFloat, header.BitsPerSample) switch
                {
                    (true, 32) => AudioSampleFormat.Float32,
                    (true, 64) => AudioSampleFormat.Float64,
                    (false, 16) => AudioSampleFormat.Int16,
                    (false, 32) => AudioSampleFormat.Int32,
                    (false, 8) => AudioSampleFormat.UInt8,
                    _ => null,
                };

                if (sampleFormat is null)
                    return null;

                return new AudioFormat(
                    (int)header.SamplesPerSec,
                    header.Channels,
                    sampleFormat.Value);
            }
            catch
            {
                return null;
            }
            finally
            {
                if (formatPtr != 0) Marshal.FreeCoTaskMem(formatPtr);
                if (client != 0) Marshal.Release(client);
                if (device != 0) Marshal.Release(device);
                if (enumerator != 0) Marshal.Release(enumerator);
                if (mtaUsage != 0) WasapiInterop.CoDecrementMTAUsage(mtaUsage);
            }
        }

        /// <summary>
        /// Calls IAudioClient::Initialize, in exclusive mode when that was asked for and granted,
        /// and in shared mode otherwise.
        /// </summary>
        /// <remarks>
        /// <para>
        /// SHARED is the ordinary path and keeps the source's own format: AutoConvertPcm has
        /// Windows resample and remix to the device's. Adopting the "closest match"
        /// IsFormatSupported offers (the device's mix rate) instead would play every sample at
        /// that rate, so a 24 kHz track ran at double speed.
        /// </para>
        /// <para>
        /// EXCLUSIVE is a different contract, not a flag on the same one. Windows does no
        /// conversion at all, so the format has to be one the hardware accepts natively —
        /// AutoConvertPcm is not available and passing it fails the call. The buffer duration has
        /// to be a whole number of device periods, and the periodicity argument must be that same
        /// duration rather than the zero shared mode wants.
        /// </para>
        /// <para>
        /// Three refusals are ordinary rather than exceptional and all three fall back to shared,
        /// with the reason recorded: another application already holds the endpoint
        /// (<c>AUDCLNT_E_DEVICE_IN_USE</c>), the user has switched exclusive mode off for the
        /// device in the sound control panel (<c>AUDCLNT_E_EXCLUSIVE_MODE_NOT_ALLOWED</c>), or the
        /// hardware will not take this format (<c>AUDCLNT_E_UNSUPPORTED_FORMAT</c>). Refusing to
        /// play at all in those cases would be worse than mixing.
        /// </para>
        /// <para>
        /// <c>AUDCLNT_E_BUFFER_SIZE_NOT_ALIGNED</c> is not a refusal and must not be treated as
        /// one. It means the duration asked for was not a whole number of periods, and the
        /// documented response is to ask the client what buffer size it would have used, convert
        /// that back to a duration, and initialise a FRESH client with it — the failed client
        /// cannot be reinitialised, which is why this releases and reactivates before retrying.
        /// Skipping that dance is why exclusive mode "does not work" in a lot of code.
        /// </para>
        /// </remarks>
        private bool InitializeClient(ref AudioClientVtable clientVtable)
        {
            long bufferDuration = WasapiInterop.MillisecondsToRefTime(TargetBufferMilliseconds);

            IsExclusive = false;
            ExclusiveModeFallbackReason = null;

            if (ExclusiveModeRequested)
            {
                // The device period is the quantum an exclusive stream has to be a multiple of.
                // Asking for the default period rather than the minimum: the minimum is the
                // lowest the hardware admits to and is not always sustainable, and a glitching
                // exclusive stream is worse than a shared one.
                long periodicity = bufferDuration;
                if (clientVtable.GetDevicePeriod(audioClient, out long defaultPeriod, out _) >= 0
                    && defaultPeriod > 0)
                {
                    long periods = Math.Max(1, bufferDuration / defaultPeriod);
                    periodicity = periods * defaultPeriod;
                }

                int hr = clientVtable.Initialize(
                    audioClient,
                    AudioClientShareMode.Exclusive,
                    AudioClientStreamFlags.None,
                    periodicity,
                    periodicity,
                    in waveFormat,
                    0);

                if (hr == WasapiInterop.AUDCLNT_E_BUFFER_SIZE_NOT_ALIGNED)
                {
                    hr = RetryExclusiveWithAlignedBuffer(ref clientVtable);
                }

                if (hr >= 0)
                {
                    IsExclusive = true;
                    return true;
                }

                ExclusiveModeFallbackReason = hr switch
                {
                    WasapiInterop.AUDCLNT_E_DEVICE_IN_USE =>
                        "another application holds the endpoint in exclusive mode",
                    WasapiInterop.AUDCLNT_E_EXCLUSIVE_MODE_NOT_ALLOWED =>
                        "exclusive mode is switched off for this device in the sound settings",
                    WasapiInterop.AUDCLNT_E_UNSUPPORTED_FORMAT =>
                        $"the device does not natively support {format.SampleRate} Hz, " +
                        $"{format.ChannelCount} channel {format.SampleFormat}",
                    _ => $"IAudioClient::Initialize returned 0x{hr:X8} in exclusive mode",
                };

                // A failed client is not reusable, so shared mode needs a new one.
                if (!ReactivateClient(out clientVtable))
                    return false;
            }

            int sharedHr = clientVtable.Initialize(
                audioClient,
                AudioClientShareMode.Shared,
                AudioClientStreamFlags.AutoConvertPcm | AudioClientStreamFlags.SrcDefaultQuality,
                bufferDuration,
                0, // Periodicity (0 for shared mode)
                in waveFormat,
                0);

            return sharedHr >= 0;
        }

        /// <summary>
        /// The documented realignment retry for exclusive mode: take the buffer size the client
        /// would have used, express it as a duration, and initialise a new client with that.
        /// </summary>
        private int RetryExclusiveWithAlignedBuffer(ref AudioClientVtable clientVtable)
        {
            // The size is the one piece of information the failed call leaves behind.
            if (clientVtable.GetBufferSize(audioClient, out uint alignedFrames) < 0 || alignedFrames == 0)
                return WasapiInterop.AUDCLNT_E_BUFFER_SIZE_NOT_ALIGNED;

            // frames -> 100 ns units, rounded up, which is what the documented formula does.
            long alignedDuration =
                (long)((WasapiInterop.REFTIMES_PER_SEC * (double)alignedFrames / format.SampleRate) + 0.5);

            if (!ReactivateClient(out clientVtable))
                return WasapiInterop.AUDCLNT_E_BUFFER_SIZE_NOT_ALIGNED;

            return clientVtable.Initialize(
                audioClient,
                AudioClientShareMode.Exclusive,
                AudioClientStreamFlags.None,
                alignedDuration,
                alignedDuration,
                in waveFormat,
                0);
        }

        /// <summary>
        /// Releases the current audio client and activates a fresh one on the same device.
        /// </summary>
        private bool ReactivateClient(out AudioClientVtable clientVtable)
        {
            clientVtable = default;

            if (audioClient != 0)
            {
                Marshal.Release(audioClient);
                audioClient = 0;
            }

            var deviceVtable = new DeviceVtable(audioDevice);
            int hr = deviceVtable.Activate(
                audioDevice,
                in WasapiGuids.IID_IAudioClient,
                WasapiInterop.CLSCTX_ALL,
                0,
                out audioClient);

            if (hr < 0 || audioClient == 0)
                return false;

            clientVtable = new AudioClientVtable(audioClient);
            return true;
        }

        /// <inheritdoc/>
        public void Start()
        {
            if (!isInitialized || isStarted)
                return;
            
            var clientVtable = new AudioClientVtable(audioClient);
            int hr = clientVtable.Start(audioClient);
            
            if (hr >= 0)
            {
                isStarted = true;
                isPaused = false;
            }
        }

        /// <inheritdoc/>
        public void Stop()
        {
            if (!isStarted)
                return;
            
            var clientVtable = new AudioClientVtable(audioClient);
            clientVtable.Stop(audioClient);
            clientVtable.Reset(audioClient);
            
            isStarted = false;
            isPaused = false;
        }

        /// <inheritdoc/>
        public void Pause()
        {
            if (!isStarted || isPaused)
                return;
            
            var clientVtable = new AudioClientVtable(audioClient);
            clientVtable.Stop(audioClient);
            isPaused = true;
        }

        /// <inheritdoc/>
        public void Resume()
        {
            if (!isStarted || !isPaused)
                return;
            
            var clientVtable = new AudioClientVtable(audioClient);
            clientVtable.Start(audioClient);
            isPaused = false;
        }

        /// <inheritdoc/>
        public unsafe int Write(in AudioBuffer buffer)
        {
            // No device since one was lost: keep trying, so the sound comes back when one does.
            if (deviceLost && !TryReopen())
                return 0;

            if (!isInitialized || !isStarted || isPaused)
                return 0;

            var clientVtable = new AudioClientVtable(audioClient);
            var renderVtable = new AudioRenderClientVtable(renderClient);

            // Get current buffer padding (frames already in buffer)
            int hr = clientVtable.GetCurrentPadding(audioClient, out uint paddingFrames);
            if (hr < 0)
            {
                TryReopen();
                return 0;
            }

            // Calculate available frames
            uint availableFrames = bufferFrameCount - paddingFrames;
            uint framesToWrite = Math.Min((uint)buffer.FrameCount, availableFrames);

            if (framesToWrite == 0)
            {
                // A full buffer that never drains is a device that stopped playing without saying so.
                long now = Stopwatch.GetTimestamp();
                if (fullSince == 0)
                    fullSince = now;
                else if (now - fullSince > StallLimit)
                    TryReopen();
                return 0;
            }
            fullSince = 0;

            // Get buffer from WASAPI
            hr = renderVtable.GetBuffer(renderClient, framesToWrite, out nint bufferPtr);
            if (hr < 0)
            {
                TryReopen();
                return 0;
            }
            
            // Copy audio data, CONVERTING the sample format when the caller's differs from the
            // device's.
            //
            // This used to be an unconditional Buffer.MemoryCopy of framesToWrite * bytesPerFrame
            // bytes, where bytesPerFrame is the DEVICE's. Hand a Float32 buffer to a device opened
            // as Int16 and that copies the first half of the float data and reinterprets each pair
            // of float bytes as two int16 samples — which is not silence but loud noise. It
            // mattered the moment exclusive mode arrived: the mixer's format is float32, so
            // shared mode agreed with the decoder by luck, while an exclusive endpoint only
            // accepts integer formats and every caller feeds float.
            //
            // The conversion belongs here rather than in AudioOutputChain because AudioBuffer
            // already carries its own format, so the sink is the one component that knows both
            // sides — and doing it here fixes every caller at once rather than the chain's
            // callers only.
            int bytesToCopy = (int)(framesToWrite * bytesPerFrame);

            if (buffer.Format.SampleFormat == format.SampleFormat)
            {
                Buffer.MemoryCopy(
                    (void*)buffer.DataPointer,
                    (void*)bufferPtr,
                    bytesToCopy,
                    bytesToCopy);
            }
            else
            {
                ConvertInto(buffer, (byte*)bufferPtr, (int)framesToWrite);
            }
            
            // Muting ramps to silence like any other change, so it does not click either.
            float startGain = appliedVolume;
            float endGain = isMuted ? 0f : volume;
            if (startGain != 1f || endGain != 1f)
            {
                ApplyGain(bufferPtr, framesToWrite, startGain, endGain);
            }
            appliedVolume = endGain;
            anyWritten = true;

            // Release buffer
            renderVtable.ReleaseBuffer(renderClient, framesToWrite, 0);
            writtenToDevice += framesToWrite;
            
            // Update statistics
            Interlocked.Add(ref statistics.FramesWritten, framesToWrite);
            statistics.BufferFillLevel = (float)(paddingFrames + framesToWrite) / bufferFrameCount;
            
            return (int)framesToWrite;
        }

        /// <summary>
        /// Converts a caller's samples into the device's format, in place in the device's buffer.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Only Float32 input is converted, because that is what every decoder in this project
        /// produces and what <c>AudioOutputChain</c> emits. Any other mismatch <b>throws</b>
        /// rather than copying raw bytes: a wrong sample format is not quiet corruption but
        /// full-scale noise, and the old code's unconditional copy is exactly how that happened.
        /// </para>
        /// <para>
        /// <c>SampleConverter.ConvertFromFloat32</c> does the work, which is a translation of
        /// <c>libswresample/audioconvert.c</c> gated against values taken from the C — including
        /// the rounding, where an earlier version truncated and was off by one toward zero on
        /// about half of all samples.
        /// </para>
        /// </remarks>
        private unsafe void ConvertInto(in AudioBuffer buffer, byte* destination, int frames)
        {
            if (buffer.Format.SampleFormat != AudioSampleFormat.Float32)
            {
                throw new NotSupportedException(
                    $"A {buffer.Format.SampleFormat} buffer cannot be converted to the device's " +
                    $"{format.SampleFormat}. Only Float32 input is handled, because that is what " +
                    "the decoders and the output chain produce; copying the bytes across instead " +
                    "would play full-scale noise.");
            }

            int samples = frames * format.ChannelCount;
            var source = new ReadOnlySpan<float>((void*)buffer.DataPointer, samples);
            var target = new Span<byte>(destination, samples * format.BytesPerSample);

            AudioResampling.SampleConverter.ConvertFromFloat32(source, target, format.SampleFormat, samples);
        }

        /// <summary>
        /// Scales the buffer from <paramref name="startGain"/> to <paramref name="endGain"/>.
        /// </summary>
        /// <exception cref="NotSupportedException">
        /// A sample format the volume is not implemented for. Ignoring the volume silently would
        /// play at full level, which is the one result a volume control must never give.
        /// </exception>
        private unsafe void ApplyGain(nint bufferPtr, uint frameCount, float startGain, float endGain)
        {
            int channels = format.ChannelCount;
            int sampleCount = (int)frameCount * channels;
            switch (format.SampleFormat)
            {
                case AudioSampleFormat.Float32:
                    ApplyGain(new Span<float>((void*)bufferPtr, sampleCount), channels, startGain, endGain);
                    break;
                case AudioSampleFormat.Int16:
                    ApplyGain(new Span<short>((void*)bufferPtr, sampleCount), channels, startGain, endGain);
                    break;
                case AudioSampleFormat.Int32:
                    ApplyGain(new Span<int>((void*)bufferPtr, sampleCount), channels, startGain, endGain);
                    break;
                default:
                    // Still loud for the formats that genuinely are not handled. Int32 was here
                    // until integer-format devices became reachable at all, at which point an
                    // Int32 endpoint plus any volume change was an exception mid-playback.
                    throw new NotSupportedException(
                        $"Volume is not implemented for {format.SampleFormat} output.");
            }
        }

        /// <summary>
        /// Scales interleaved float samples by a gain that moves linearly from
        /// <paramref name="startGain"/> to <paramref name="endGain"/> across the frames, reaching
        /// <paramref name="endGain"/> on the last one. Every channel of a frame gets the same gain.
        /// </summary>
        internal static void ApplyGain(Span<float> samples, int channels, float startGain, float endGain)
        {
            int frames = samples.Length / channels;
            if (startGain == endGain)
            {
                for (int i = 0; i < samples.Length; i++)
                    samples[i] *= endGain;
                return;
            }

            float step = (endGain - startGain) / frames;
            for (int frame = 0; frame < frames; frame++)
            {
                float gain = startGain + (step * (frame + 1));
                int first = frame * channels;
                for (int c = 0; c < channels; c++)
                    samples[first + c] *= gain;
            }
        }

        /// <inheritdoc cref="ApplyGain(Span{float}, int, float, float)"/>
        /// <remarks>
        /// <para>
        /// <b>Rounds to nearest</b>, where this truncated. A C# cast from float to short
        /// truncates toward zero, and since the gain is clamped to [0, 1] every scaled sample is
        /// smaller in magnitude than its input — so truncation biased every one of them downward:
        /// a sample of 3 at a gain of 0.5 came out 1 rather than 2. It is the same fault the
        /// audioconvert port had, where <c>lrintf</c> rounds and a cast did not, and it was off by
        /// one toward zero on about half of all samples there too.
        /// </para>
        /// <para>
        /// No clamping is needed and none is done: the gain cannot exceed 1, because the Volume
        /// setter clamps it, so the result cannot exceed the input's magnitude and cannot
        /// overflow. That is worth stating rather than guarding, since a guard here would imply a
        /// risk that does not exist.
        /// </para>
        /// </remarks>
        internal static void ApplyGain(Span<short> samples, int channels, float startGain, float endGain)
        {
            int frames = samples.Length / channels;
            float step = startGain == endGain ? 0f : (endGain - startGain) / frames;
            for (int frame = 0; frame < frames; frame++)
            {
                float gain = startGain == endGain ? endGain : startGain + (step * (frame + 1));
                int first = frame * channels;
                for (int c = 0; c < channels; c++)
                    samples[first + c] = (short)MathF.Round(samples[first + c] * gain);
            }
        }

        /// <summary>
        /// Scales interleaved 32-bit samples, ramping the gain across the frames as the other
        /// overloads do.
        /// </summary>
        /// <remarks>
        /// The arithmetic is in <b>double</b>, not float, and that is not caution: a float carries
        /// a 24-bit mantissa, so an Int32 sample above 2^24 cannot be represented exactly and
        /// multiplying it in float would quantise the sample before the gain was even applied.
        /// Int16 has no such problem, which is why its overload stays in float.
        /// </remarks>
        internal static void ApplyGain(Span<int> samples, int channels, float startGain, float endGain)
        {
            int frames = samples.Length / channels;
            double step = startGain == endGain ? 0.0 : (endGain - (double)startGain) / frames;
            for (int frame = 0; frame < frames; frame++)
            {
                double gain = startGain == endGain ? endGain : startGain + (step * (frame + 1));
                int first = frame * channels;
                for (int c = 0; c < channels; c++)
                    samples[first + c] = (int)Math.Round(samples[first + c] * gain);
            }
        }

        /// <inheritdoc/>
        public void Flush()
        {
            if (!isInitialized)
                return;
            
            var clientVtable = new AudioClientVtable(audioClient);
            
            bool wasStarted = isStarted && !isPaused;
            if (wasStarted)
                clientVtable.Stop(audioClient);
            
            clientVtable.Reset(audioClient);
            writtenToDevice = 0;
            
            if (wasStarted)
                clientVtable.Start(audioClient);
        }

        /// <inheritdoc/>
        public long GetPositionMicroseconds()
        {
            if (audioClock == 0 || clockFrequency == 0)
                return lastPositionMicroseconds;

            var clockVtable = new AudioClockVtable(audioClock);
            int hr = clockVtable.GetPosition(audioClock, out ulong position, out _);

            if (hr < 0)
                return lastPositionMicroseconds;

            // Convert position to microseconds, continuing from any device used before this one.
            lastPositionMicroseconds = positionOffsetMicroseconds + (long)(position * 1_000_000 / clockFrequency);
            return lastPositionMicroseconds;
        }

        /// <summary>
        /// Drops the current device and opens the default one with the same format, volume and
        /// state, at most twice a second. Returns whether a device is open again. While none can
        /// be opened the output stays lost and <see cref="Write"/> keeps trying.
        /// </summary>
        internal bool TryReopen()
        {
            long now = Stopwatch.GetTimestamp();
            if (now < nextReopen)
                return false;
            nextReopen = now + ReopenInterval;
            fullSince = 0;

            if (!deviceLost)
            {
                // First failure: remember what the device was doing, then let it go.
                restartAfterReopen = isStarted;
                pauseAfterReopen = isPaused;
                positionOffsetMicroseconds = GetPositionMicroseconds();
                Cleanup();
                deviceLost = true;
            }

            if (format.SampleRate <= 0 || !Initialize(format))
                return false;

            deviceLost = false;
            lastPositionMicroseconds = positionOffsetMicroseconds;
            // Ramp in from silence rather than starting mid-waveform at full level.
            appliedVolume = 0f;
            if (restartAfterReopen)
            {
                Start();
                if (pauseAfterReopen)
                    Pause();
            }
            reopenCount++;
            return true;
        }

        /// <inheritdoc/>
        /// <remarks>
        /// The buffer as well as the stream latency, because the writer keeps the buffer full and
        /// a sample waits behind all of it. The stream latency alone is what the engine adds after
        /// that, often a few milliseconds, and reporting only that put a player's position ahead
        /// of the sound by the length of the buffer.
        /// </remarks>
        public long GetLatencyMicroseconds()
        {
            long buffered = format.SampleRate > 0
                ? bufferFrameCount * 1_000_000L / format.SampleRate
                : 0;
            return buffered + WasapiInterop.RefTimeToMicroseconds(streamLatencyRefTime);
        }

        /// <summary>Frames written since the device was opened or last emptied.</summary>
        private long writtenToDevice;

        /// <summary>What the last <see cref="SetDevice"/> threw away.</summary>
        private long discardedMicroseconds;

        /// <inheritdoc/>
        public long GetHeldMicroseconds()
        {
            if (!isInitialized || format.SampleRate <= 0
                || new AudioClientVtable(audioClient).GetCurrentPadding(audioClient, out uint padding) < 0)
            {
                return 0;
            }

            long written = writtenToDevice * 1_000_000 / format.SampleRate;
            long buffered = padding * 1_000_000L / format.SampleRate;

            // BY THE DEVICE'S CLOCK AND NOT BY THE BUFFER. The engine takes audio out of the buffer ten
            // or twenty milliseconds before it is heard, and says nothing of that in its latency, so a
            // change of device lost that much more than the buffer had in it.
            if (audioClock != 0 && clockFrequency != 0
                && new AudioClockVtable(audioClock).GetPosition(audioClock, out ulong position, out _) >= 0)
            {
                long played = (long)(position * 1_000_000 / clockFrequency);
                return Math.Clamp(written - played, Math.Min(buffered, written), written);
            }

            return Math.Min(written, buffered + WasapiInterop.RefTimeToMicroseconds(streamLatencyRefTime));
        }

        /// <inheritdoc/>
        public long? GetDiscardedMicroseconds() => discardedMicroseconds;

        /// <inheritdoc/>
        public AudioOutputStatistics GetStatistics()
        {
            statistics.LatencyMicroseconds = GetLatencyMicroseconds();
            return statistics;
        }

        /// <inheritdoc/>
        public ReadOnlySpan<AudioOutputDevice> GetDevices()
        {
            // Created on demand rather than only inside Initialize. Listing the endpoints is
            // exactly what a caller does BEFORE opening one — a device picker is populated before
            // anything plays — and requiring Initialize first made GetDevices return empty at the
            // one moment it is useful. It also made SetDevice reject every id before the first
            // Initialize, since it validates against this list.
            if (!EnsureEnumerator())
                return [];

            cachedDevices.Clear();
            
            var enumeratorVtable = new DeviceEnumeratorVtable(deviceEnumerator);
            
            string? defaultDeviceId = ReadDefaultDeviceId();

            // Enumerate all render devices.
            //
            // THIS USED TO STOP HERE. It fetched the collection, left a comment saying "Simplified
            // - full implementation would use IMMDeviceCollection vtable", and returned the empty
            // list it had just cleared - so GetDevices() answered "no devices" on every machine,
            // whatever was plugged in, and SetDevice had nothing to select from. A device picker
            // built on it would have shown an empty list and nobody would have known why. It also
            // leaked the collection it had just asked for, once per call.
            int hr = enumeratorVtable.EnumAudioEndpoints(
                deviceEnumerator,
                DataFlow.Render,
                DeviceState.Active,
                out nint deviceCollection);

            if (hr < 0 || deviceCollection == 0)
                return [];

            try
            {
                var collectionVtable = new DeviceCollectionVtable(deviceCollection);
                if (collectionVtable.GetCount(deviceCollection, out uint count) < 0)
                    return [];

                for (uint i = 0; i < count; i++)
                {
                    if (collectionVtable.Item(deviceCollection, i, out nint endpoint) < 0 || endpoint == 0)
                        continue;

                    try
                    {
                        var endpointVtable = new DeviceVtable(endpoint);

                        string? id = null;
                        if (endpointVtable.GetId(endpoint, out nint idPtr) >= 0 && idPtr != 0)
                        {
                            id = Marshal.PtrToStringUni(idPtr);
                            Marshal.FreeCoTaskMem(idPtr);
                        }

                        if (id is null)
                            continue;   // Nothing can be selected by a null id, so it is not a device.

                        cachedDevices.Add(new AudioOutputDevice
                        {
                            DeviceId = id,
                            DisplayName = ReadFriendlyName(endpoint, endpointVtable) ?? id,
                            IsDefault = string.Equals(id, defaultDeviceId, StringComparison.Ordinal)
                        });
                    }
                    finally
                    {
                        Marshal.Release(endpoint);
                    }
                }
            }
            finally
            {
                Marshal.Release(deviceCollection);
            }

            return cachedDevices.ToArray();
        }

        /// <summary>The id of the default device for music, or null when there is none.</summary>
        private string? ReadDefaultDeviceId()
        {
            if (!EnsureEnumerator())
                return null;

            var enumeratorVtable = new DeviceEnumeratorVtable(deviceEnumerator);
            if (enumeratorVtable.GetDefaultAudioEndpoint(
                    deviceEnumerator, DataFlow.Render, Role.Multimedia, out nint device) < 0 || device == 0)
            {
                return null;
            }

            string? id = null;
            var deviceVtable = new DeviceVtable(device);
            if (deviceVtable.GetId(device, out nint idPtr) >= 0 && idPtr != 0)
            {
                id = Marshal.PtrToStringUni(idPtr);
                Marshal.FreeCoTaskMem(idPtr);
            }
            deviceVtable.Release(device);
            return id;
        }

        /// <summary>
        /// Creates the device enumerator if it does not exist yet.
        /// </summary>
        /// <remarks>
        /// On demand rather than once, because <see cref="Cleanup"/> releases it along with
        /// everything else — so after a device-loss teardown, or after a deliberate device switch,
        /// the next listing or Initialize needs a fresh one. Cheap enough that keeping it alive
        /// across a teardown is not worth the extra lifetime to reason about.
        /// </remarks>
        private bool EnsureEnumerator()
        {
            if (deviceEnumerator != 0)
                return true;

            int hr = WasapiInterop.CoCreateInstance(
                in WasapiGuids.CLSID_MMDeviceEnumerator,
                0,
                WasapiInterop.CLSCTX_ALL,
                in WasapiGuids.IID_IMMDeviceEnumerator,
                out deviceEnumerator);

            if (hr >= 0 && deviceEnumerator != 0)
                return true;

            InitializeFailureReason =
                $"the audio device enumerator could not be created (CoCreateInstance 0x{hr:X8})";
            return false;
        }

        /// <summary>
        /// ERROR_NOT_FOUND from an endpoint lookup, which is not an error in the usual sense.
        /// </summary>
        /// <remarks>
        /// Windows answers it when the session has no render endpoint - a Remote Desktop
        /// session with audio redirection switched off is the common case, and every output
        /// device in Sound settings being disabled is the other. Both are facts about where the
        /// process is running, and naming them is what separates them from a fault in this
        /// class.
        /// </remarks>
        internal const int ErrorNotFound = unchecked((int)0x80070490);

        private static string DescribeEndpointLookup(int hr) => hr == ErrorNotFound
            ? "this Windows session has no audio render endpoint (ERROR_NOT_FOUND). A Remote "
              + "Desktop session plays audio only when the client asks for it to be redirected, "
              + "and every output device being disabled in the sound control panel looks the "
              + "same from here."
            : $"the audio endpoint could not be opened (0x{hr:X8})";

        /// <summary>
        /// The name the sound control panel shows, or null when the property store will not say.
        /// </summary>
        /// <remarks>
        /// Falls back to the device id at the call site rather than to a placeholder: an id is ugly
        /// but selectable and true, where "Unknown device" is neither.
        /// </remarks>
        private static string? ReadFriendlyName(nint endpoint, DeviceVtable endpointVtable)
        {
            if (endpointVtable.OpenPropertyStore(endpoint, WasapiInterop.STGM_READ, out nint store) < 0
                || store == 0)
            {
                return null;
            }

            try
            {
                var storeVtable = new PropertyStoreVtable(store);
                var key = PropertyKey.FriendlyName;
                if (storeVtable.GetValue(store, in key, out PropVariant value) < 0)
                    return null;

                try
                {
                    return value.GetString();
                }
                finally
                {
                    // For VT_LPWSTR the string is a separate allocation and only this knows how to
                    // free it; without it every enumeration leaks one string per device.
                    WasapiInterop.PropVariantClear(ref value);
                }
            }
            finally
            {
                Marshal.Release(store);
            }
        }

        /// <inheritdoc/>
        public bool SetDevice(string? deviceId)
        {
            // THIS USED TO RETURN false UNCONDITIONALLY, with a comment saying "For now, just
            // return false (use default device)". Together with a GetDevices that enumerated
            // nothing, the device half of IAudioOutput did not work at all: a picker could neither
            // list the endpoints nor switch to one, and said so by reporting failure rather than
            // by appearing to work, which is the one thing it got right.
            ObjectDisposedException.ThrowIf(disposed, this);
            discardedMicroseconds = 0;

            if (deviceId is { Length: 0 })
                return false;

            // Null is the default, whichever that is now.
            string? target = deviceId ?? ReadDefaultDeviceId();
            if (target is null)
                return false;

            // Selecting the device already in use is a success that needs no work. Checked before
            // the teardown, because reopening would otherwise interrupt the audio to arrive back
            // where it started. What was asked for is kept, for when the device is lost.
            if (isInitialized && string.Equals(target, activeDeviceId, StringComparison.Ordinal))
            {
                requestedDeviceId = deviceId;
                return true;
            }

            // A device that is not in the list cannot be opened, and finding that out now is
            // better than tearing down a working endpoint to discover it.
            bool known = false;
            foreach (var candidate in GetDevices())
            {
                if (string.Equals(candidate.DeviceId, target, StringComparison.Ordinal))
                {
                    known = true;
                    break;
                }
            }

            if (!known)
                return false;

            string? previous = requestedDeviceId;
            string? previouslyActive = activeDeviceId;
            requestedDeviceId = deviceId;

            if (!isInitialized)
            {
                // Nothing open yet: the choice is remembered and Initialize will honour it.
                return true;
            }

            // Reuse the device-loss path rather than a second teardown-and-restore of its own:
            // it already remembers whether the stream was started or paused, carries the clock
            // across so the position does not run backwards, and ramps in from silence instead
            // of starting mid-waveform.
            bool wasStarted = isStarted;
            bool wasPaused = isPaused;
            discardedMicroseconds = GetHeldMicroseconds();
            positionOffsetMicroseconds = GetPositionMicroseconds();
            restartAfterReopen = wasStarted;
            pauseAfterReopen = wasPaused;
            Cleanup();
            deviceLost = true;
            nextReopen = 0;              // a deliberate switch should not wait out the retry delay

            if (TryReopen())
                return true;

            // The chosen device would not open. Go back to what was playing rather than leaving
            // the caller with silence and a true return.
            // By its id, since what was playing may be a default that is one no longer.
            requestedDeviceId = previouslyActive;
            nextReopen = 0;
            TryReopen();
            requestedDeviceId = previous;
            return false;
        }

        /// <inheritdoc/>
        /// <remarks>
        /// Set before the first buffer is written, it applies from the first sample; there is
        /// nothing playing yet to ramp from, and starting at full level and sliding down to the
        /// asked-for volume is exactly the burst a host sets the volume early to avoid. After
        /// that, a change ramps across one buffer.
        /// </remarks>
        public float Volume
        {
            get => volume;
            set
            {
                volume = Math.Clamp(value, 0.0f, 1.0f);
                if (!anyWritten)
                    appliedVolume = isMuted ? 0f : volume;
            }
        }

        /// <summary>The gain the most recently written sample was given.</summary>
        internal float AppliedVolume => appliedVolume;

        /// <inheritdoc/>
        public bool IsMuted
        {
            get => isMuted;
            set
            {
                isMuted = value;
                if (!anyWritten)
                    appliedVolume = isMuted ? 0f : volume;
            }
        }

        /// <summary>
        /// Gets the actual buffer size in frames.
        /// </summary>
        public uint BufferFrameCount => bufferFrameCount;

        /// <summary>
        /// Gets the actual buffer duration in milliseconds.
        /// </summary>
        public int BufferDurationMilliseconds => 
            format.SampleRate > 0 ? (int)(bufferFrameCount * 1000 / format.SampleRate) : 0;

        private void Cleanup()
        {
            if (audioClock != 0)
            {
                new AudioClockVtable(audioClock).Release(audioClock);
                audioClock = 0;
            }
            
            if (renderClient != 0)
            {
                new AudioRenderClientVtable(renderClient).Release(renderClient);
                renderClient = 0;
            }
            
            if (audioClient != 0)
            {
                if (isStarted)
                {
                    var clientVtable = new AudioClientVtable(audioClient);
                    clientVtable.Stop(audioClient);
                    clientVtable.Reset(audioClient);
                }
                new AudioClientVtable(audioClient).Release(audioClient);
                audioClient = 0;
            }
            
            if (audioDevice != 0)
            {
                new DeviceVtable(audioDevice).Release(audioDevice);
                audioDevice = 0;
            }
            
            if (deviceEnumerator != 0)
            {
                new DeviceEnumeratorVtable(deviceEnumerator).Release(deviceEnumerator);
                deviceEnumerator = 0;
            }
            
            isInitialized = false;
            isStarted = false;
            writtenToDevice = 0;
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            if (disposed)
                return;
            
            Cleanup();
            if (mtaUsage != 0)
                WasapiInterop.CoDecrementMTAUsage(mtaUsage);
            
            disposed = true;
        }
    }
}
