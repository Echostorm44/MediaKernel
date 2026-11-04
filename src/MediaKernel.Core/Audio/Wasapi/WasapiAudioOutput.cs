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
        // Target buffer duration (40ms for low latency)
        private const int TargetBufferMilliseconds = 40;
        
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
        /// Creates a new WASAPI audio output.
        /// </summary>
        public WasapiAudioOutput()
        {
            // Initialize COM for this thread
            WasapiInterop.CoInitializeEx(0, WasapiInterop.COINIT_MULTITHREADED);
        }

        /// <inheritdoc/>
        public bool Initialize(AudioFormat audioFormat)
        {
            if (isInitialized)
                return true;
            
            format = audioFormat;
            bytesPerFrame = format.BytesPerFrame;
            waveFormat = WaveFormatExtensible.Create(format);
            
            try
            {
                // Create device enumerator
                int hr = WasapiInterop.CoCreateInstance(
                    in WasapiGuids.CLSID_MMDeviceEnumerator,
                    0,
                    WasapiInterop.CLSCTX_ALL,
                    in WasapiGuids.IID_IMMDeviceEnumerator,
                    out deviceEnumerator);
                
                if (hr < 0)
                    return false;
                
                // Get default audio endpoint
                var enumeratorVtable = new DeviceEnumeratorVtable(deviceEnumerator);
                hr = enumeratorVtable.GetDefaultAudioEndpoint(
                    deviceEnumerator,
                    DataFlow.Render,
                    Role.Multimedia,
                    out audioDevice);
                
                if (hr < 0)
                    return false;
                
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
                
                // Initialize audio client in shared mode
                var clientVtable = new AudioClientVtable(audioClient);
                
                // Initialize with target buffer duration. The stream keeps the source's own format:
                // AutoConvertPcm has Windows resample and remix it to the device's. Adopting the
                // "closest match" IsFormatSupported offers (the device's mix rate) instead would
                // play every sample at that rate, so a 24 kHz track ran at double speed.
                long bufferDuration = WasapiInterop.MillisecondsToRefTime(TargetBufferMilliseconds);

                hr = clientVtable.Initialize(
                    audioClient,
                    AudioClientShareMode.Shared,
                    AudioClientStreamFlags.AutoConvertPcm | AudioClientStreamFlags.SrcDefaultQuality,
                    bufferDuration,
                    0, // Periodicity (0 for shared mode)
                    in waveFormat,
                    0);
                
                if (hr < 0)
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
            
            // Copy audio data
            int bytesToCopy = (int)(framesToWrite * bytesPerFrame);
            Buffer.MemoryCopy(
                (void*)buffer.DataPointer,
                (void*)bufferPtr,
                bytesToCopy,
                bytesToCopy);
            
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
            
            // Update statistics
            Interlocked.Add(ref statistics.FramesWritten, framesToWrite);
            statistics.BufferFillLevel = (float)(paddingFrames + framesToWrite) / bufferFrameCount;
            
            return (int)framesToWrite;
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
                default:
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
        internal static void ApplyGain(Span<short> samples, int channels, float startGain, float endGain)
        {
            int frames = samples.Length / channels;
            float step = startGain == endGain ? 0f : (endGain - startGain) / frames;
            for (int frame = 0; frame < frames; frame++)
            {
                float gain = startGain == endGain ? endGain : startGain + (step * (frame + 1));
                int first = frame * channels;
                for (int c = 0; c < channels; c++)
                    samples[first + c] = (short)(samples[first + c] * gain);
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
        public long GetLatencyMicroseconds()
        {
            return WasapiInterop.RefTimeToMicroseconds(streamLatencyRefTime);
        }

        /// <inheritdoc/>
        public AudioOutputStatistics GetStatistics()
        {
            statistics.LatencyMicroseconds = GetLatencyMicroseconds();
            return statistics;
        }

        /// <inheritdoc/>
        public ReadOnlySpan<AudioOutputDevice> GetDevices()
        {
            if (deviceEnumerator == 0)
                return [];
            
            cachedDevices.Clear();
            
            var enumeratorVtable = new DeviceEnumeratorVtable(deviceEnumerator);
            
            // Get default device for comparison
            int hr = enumeratorVtable.GetDefaultAudioEndpoint(
                deviceEnumerator,
                DataFlow.Render,
                Role.Multimedia,
                out nint defaultDevice);
            
            string? defaultDeviceId = null;
            if (hr >= 0 && defaultDevice != 0)
            {
                var defaultVtable = new DeviceVtable(defaultDevice);
                if (defaultVtable.GetId(defaultDevice, out nint idPtr) >= 0 && idPtr != 0)
                {
                    defaultDeviceId = Marshal.PtrToStringUni(idPtr);
                    Marshal.FreeCoTaskMem(idPtr);
                }
                defaultVtable.Release(defaultDevice);
            }
            
            // Enumerate all render devices
            hr = enumeratorVtable.EnumAudioEndpoints(
                deviceEnumerator,
                DataFlow.Render,
                DeviceState.Active,
                out nint deviceCollection);
            
            if (hr < 0 || deviceCollection == 0)
                return [];
            
            // Get count and enumerate
            // Note: Simplified - full implementation would use IMMDeviceCollection vtable
            
            return cachedDevices.ToArray();
        }

        /// <inheritdoc/>
        public bool SetDevice(string deviceId)
        {
            // Would need to reinitialize with new device
            // For now, just return false (use default device)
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
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            if (disposed)
                return;
            
            Cleanup();
            WasapiInterop.CoUninitialize();
            
            disposed = true;
        }
    }
}
