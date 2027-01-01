using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using MediaKernel.Core.Audio.Wasapi;
using static MediaKernel.Core.Platform.WindowsRuntimeInterop;

namespace MediaKernel.Core.Platform;

/// <summary>
/// The media overlay of Windows: what is playing, its picture, its buttons and its timeline. The
/// keyboard's media keys come through the same buttons.
/// </summary>
/// <remarks>
/// <para>
/// Call <see cref="InitializeAsync"/> with the handle of a window of this process, enable the buttons
/// that can be answered, then report the track, the state and the position. No button is enabled to
/// begin with, and Windows shows a player only while it has a state and a button that does something
/// in it: play unless playing, pause while playing, stop unless stopped, next or previous. Windows keeps nothing up to date by itself except the position while playing, so call
/// <see cref="UpdatePosition(TimeSpan, TimeSpan)"/> every few seconds and at each jump.
/// </para>
/// <para>
/// Events are raised one at a time, on a thread of Windows' own, never the UI's. A handler should POST
/// to a UI thread and not wait for it, because <see cref="Dispose"/> waits for the handler. The
/// methods may be called from any thread, and from a handler.
/// </para>
/// <para>Windows 10 and later. There is no version for other systems.</para>
/// </remarks>
public sealed unsafe class MediaTransportControls : IDisposable
{
    private static readonly Guid IidControls = new("99FA3FF4-1742-42A6-902E-087D41F965EC");
    private static readonly Guid IidControls2 = new("EA98D2F6-7F3C-4AF2-A586-72889808EFB1");
    private static readonly Guid IidInterop = new("DDB0472D-C911-4A1F-86D9-DC3D71A95F5A");
    private static readonly Guid IidTimeline = new("5125316A-C3A2-475B-8507-93534DC88F15");
    private static readonly Guid IidMusic2 = new("00368462-97D3-44B9-B00F-008AFCEFAF18");
    private static readonly Guid IidMusic3 = new("4DB51AC1-0681-4E8C-9401-B8159D9EEFC7");
    private static readonly Guid IidButtonHandler = new("0557E996-7B23-5BAE-AA81-EA0D671143A4");
    private static readonly Guid IidPositionHandler = new("44E34F15-BDC0-50A7-ACE4-39E91FB753F1");
    private static readonly Guid IidRandomAccessStream = new("905A0FE1-BC53-11DF-8C49-001E4FC686DA");
    private static readonly Guid IidStreamReferenceStatics = new("857309DC-3FBF-4E7D-986F-EF3B1A07A964");
    private static readonly Guid IidStream = new("0000000C-0000-0000-C000-000000000046");

    // Held while an event is raised. Never taken by anything a handler may call, except Dispose.
    private readonly Lock raising = new();

    // Held while Windows is called. Never held while an event is raised.
    private readonly Lock calling = new();

    private nint controls;
    private nint controls2;
    private long buttonToken;
    private long positionToken;
    private nint mtaUsage;
    private MediaPlaybackState? lastState;
    private uint enabledButtons;
    private bool shown;
    private volatile bool disposed;

    /// <summary>Play was asked for.</summary>
    public event EventHandler? PlayRequested;

    /// <summary>Pause was asked for.</summary>
    /// <remarks>
    /// A key that is both play and pause is told apart by Windows, from the state last given to
    /// <see cref="UpdatePlaybackState"/>.
    /// </remarks>
    public event EventHandler? PauseRequested;

    /// <summary>The next track was asked for.</summary>
    public event EventHandler? NextRequested;

    /// <summary>The previous track was asked for.</summary>
    public event EventHandler? PreviousRequested;

    /// <summary>Stop was asked for.</summary>
    public event EventHandler? StopRequested;

    /// <summary>A position was chosen on the timeline.</summary>
    public event EventHandler<TimeSpan>? SeekRequested;

    /// <summary>Takes the controls that Windows keeps for a window.</summary>
    /// <param name="windowHandle">The HWND of a top-level window of this process.</param>
    /// <param name="cancellationToken">Looked at before anything is done.</param>
    /// <exception cref="PlatformNotSupportedException">Not Windows 10 or later.</exception>
    /// <exception cref="ArgumentException">There is no window handle.</exception>
    /// <exception cref="InvalidOperationException">
    /// Windows refused, for the reason in the message and the inner exception; or this has been
    /// initialized already. After a refusal it may be tried again.
    /// </exception>
    public Task InitializeAsync(nint windowHandle, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled(cancellationToken);

        try
        {
            Initialize(windowHandle);
            return Task.CompletedTask;
        }
        catch (Exception refused)
        {
            return Task.FromException(refused);
        }
    }

    private void Initialize(nint windowHandle)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10))
            throw new PlatformNotSupportedException("Media transport controls need Windows 10 or later.");
        if (windowHandle == 0)
            throw new ArgumentException("Windows gives media transport controls to a window, and no window was given.",
                                        nameof(windowHandle));

        lock (calling)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (controls != 0)
                throw new InvalidOperationException("The media transport controls are initialized already.");

            nint interop = 0;
            try
            {
                Check(WasapiInterop.CoIncrementMTAUsage(out mtaUsage));
                interop = Factory("Windows.Media.SystemMediaTransportControls", in IidInterop);

                nint found = 0;
                fixed (Guid* iid = &IidControls)
                {
                    Check(((delegate* unmanaged[Stdcall]<nint, nint, Guid*, nint*, int>)Method(interop, 6))(
                        interop, windowHandle, iid, &found));
                }
                controls = found;
                controls2 = Query(controls, in IidControls2);

                buttonToken = Subscribe(controls, 32, in IidButtonHandler, OnButton);
                positionToken = Subscribe(controls2, 13, in IidPositionHandler, OnPosition);
            }
            catch (Exception refused)
            {
                LetGo();
                throw new InvalidOperationException(
                    $"Windows refused media transport controls for window 0x{windowHandle:X}: {refused.Message}", refused);
            }
            finally
            {
                Release(interop);
            }
        }
    }

    private static long Subscribe(nint source, int slot, in Guid iid, Action<nint> target)
    {
        nint handler = EventHandlerObject.Create(in iid, target);
        try
        {
            long token = 0;
            Check(((delegate* unmanaged[Stdcall]<nint, nint, long*, int>)Method(source, slot))(source, handler, &token));
            return token;
        }
        finally
        {
            Release(handler);
        }
    }

    /// <summary>Shows a track, in place of everything shown of the one before.</summary>
    /// <remarks>
    /// The picture is <see cref="MediaDisplayInfo.Thumbnail"/>, else the file at
    /// <see cref="MediaDisplayInfo.ThumbnailPath"/>, which is read here. If it cannot be read, that is
    /// thrown and what was shown stays.
    /// </remarks>
    public void UpdateNowPlaying(MediaDisplayInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        ArgumentOutOfRangeException.ThrowIfNegative(info.TrackNumber ?? 0, nameof(info.TrackNumber));
        ArgumentOutOfRangeException.ThrowIfNegative(info.TrackCount ?? 0, nameof(info.TrackCount));

        byte[]? picture = info.Thumbnail;
        if (picture is not { Length: > 0 })
            picture = info.ThumbnailPath is { Length: > 0 } path ? File.ReadAllBytes(path) : null;

        lock (calling)
        {
            ThrowIfNotReady();

            nint updater = 0, thumbnail = 0, properties = 0, properties2 = 0, properties3 = 0;
            try
            {
                if (picture is { Length: > 0 })
                    thumbnail = CreateStreamReference(picture);

                updater = GetObject(controls, 8);
                Call(updater, 16);                      // ClearAll

                bool video = info.MediaType == MediaType.Video;
                PutInt32(updater, 7, video ? 2 : 1);    // Type
                if (video)
                {
                    properties = GetObject(updater, 13);
                    PutString(properties, 7, info.Title);
                    PutString(properties, 9, info.Artist);
                }
                else
                {
                    properties = GetObject(updater, 12);
                    PutString(properties, 7, info.Title);
                    PutString(properties, 9, info.AlbumArtist);
                    PutString(properties, 11, info.Artist);
                    properties2 = Query(properties, in IidMusic2);
                    PutString(properties2, 7, info.Album);
                    PutInt32(properties2, 9, info.TrackNumber ?? 0);
                    properties3 = Query(properties, in IidMusic3);
                    PutInt32(properties3, 7, info.TrackCount ?? 0);
                }

                PutObject(updater, 11, thumbnail);
                Call(updater, 17);                      // Update
            }
            finally
            {
                Release(properties3);
                Release(properties2);
                Release(properties);
                Release(thumbnail);
                Release(updater);
            }
        }
    }

    /// <summary>A picture in memory, as Windows wants it. It keeps its own copy.</summary>
    private static nint CreateStreamReference(byte[] picture)
    {
        nint memory = 0, stream = 0, factory = 0;
        try
        {
            memory = Activate("Windows.Storage.Streams.InMemoryRandomAccessStream", in IidRandomAccessStream);
            Check(CreateStreamOverRandomAccessStream(memory, in IidStream, out stream));

            uint written = 0;
            fixed (byte* bytes = picture)
            {
                Check(((delegate* unmanaged[Stdcall]<nint, byte*, uint, uint*, int>)Method(stream, 4))(
                    stream, bytes, (uint)picture.Length, &written));
            }
            if (written != picture.Length)
                throw new IOException($"Windows took {written} of the {picture.Length} bytes of the picture.");
            PutInt64(memory, 11, 0);                    // Seek

            factory = Factory("Windows.Storage.Streams.RandomAccessStreamReference", in IidStreamReferenceStatics);
            return GetObject(factory, 8, memory);
        }
        finally
        {
            Release(factory);
            Release(stream);
            Release(memory);
        }
    }

    /// <summary>Shows whether it is playing.</summary>
    public void UpdatePlaybackState(MediaPlaybackState state)
    {
        int status = state switch
        {
            MediaPlaybackState.Stopped => 2,
            MediaPlaybackState.Playing => 3,
            MediaPlaybackState.Paused => 4,
            _ => throw new ArgumentOutOfRangeException(nameof(state), state, null)
        };

        lock (calling)
        {
            ThrowIfNotReady();
            Change(state, enabledButtons, 7, status);
        }
    }

    /// <summary>Shows the position in something that can be sought from end to end.</summary>
    public void UpdatePosition(TimeSpan position, TimeSpan duration) =>
        UpdatePosition(position, duration, TimeSpan.Zero, duration);

    /// <summary>Shows the position, and how much of the length can be sought.</summary>
    /// <param name="position">Taken as the length if it is past it.</param>
    /// <param name="duration">The length, or zero for something without one.</param>
    /// <param name="seekableFrom">The earliest position that can be chosen.</param>
    /// <param name="seekableTo">The latest. The same as the earliest when nothing can be sought.</param>
    public void UpdatePosition(TimeSpan position, TimeSpan duration, TimeSpan seekableFrom, TimeSpan seekableTo)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(position, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(duration, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(seekableFrom, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(seekableTo, seekableFrom);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(seekableTo, duration);

        lock (calling)
        {
            ThrowIfNotReady();

            Check(ShowTimeline(position.Ticks, duration.Ticks, seekableFrom.Ticks, seekableTo.Ticks));
        }
    }

    private int ShowTimeline(long position, long duration, long seekableFrom, long seekableTo)
    {
        nint timeline = Activate("Windows.Media.SystemMediaTransportControlsTimelineProperties", in IidTimeline);
        try
        {
            PutInt64(timeline, 7, 0);
            PutInt64(timeline, 9, duration);
            PutInt64(timeline, 11, seekableFrom);
            PutInt64(timeline, 13, seekableTo);
            PutInt64(timeline, 15, Math.Min(position, duration));
            return ((delegate* unmanaged[Stdcall]<nint, nint, int>)Method(controls2, 12))(controls2, timeline);
        }
        finally
        {
            Release(timeline);
        }
    }

    /// <summary>Enables or disables a button, and the media key that goes with it.</summary>
    /// <exception cref="NotSupportedException">
    /// The button is not play, pause, stop, next or previous. No event would say that it was pressed.
    /// </exception>
    public void SetButtonEnabled(MediaButton button, bool enabled)
    {
        int slot = button switch
        {
            MediaButton.Play => 13,
            MediaButton.Stop => 15,
            MediaButton.Pause => 17,
            MediaButton.Previous => 25,
            MediaButton.Next => 27,
            _ => throw new NotSupportedException($"There is no event for the button {button}.")
        };

        lock (calling)
        {
            ThrowIfNotReady();
            uint bit = 1u << (int)button;
            uint buttons = enabled ? enabledButtons | bit : enabledButtons & ~bit;
            Change(lastState, buttons, slot, enabled ? 1 : 0);
        }
    }

    /// <summary>Changes the state or a button, and shows or hides the player if that is what it comes to.</summary>
    private void Change(MediaPlaybackState? newState, uint newButtons, int slot, int value)
    {
        bool show = IsShown(newState, newButtons);
        if (shown && !show)
        {
            PutBoolean(controls, 11, false);            // IsEnabled
            shown = false;
        }

        if (slot == 7)
            PutInt32(controls, slot, value);
        else
            PutBoolean(controls, slot, value != 0);
        lastState = newState;
        enabledButtons = newButtons;

        if (show && !shown)
        {
            // Not once. In a process that has hidden a player before, Windows passes over an enabling
            // and then shows nothing until the next, whatever else is changed. Off and on again at once
            // is always taken, and leaves one session. Measured on build 26300, 33 of 48 against none.
            PutBoolean(controls, 11, true);
            PutBoolean(controls, 11, false);
            PutBoolean(controls, 11, true);
            shown = true;
        }
    }

    /// <summary>When Windows shows a player that is enabled.</summary>
    /// <remarks>
    /// It takes one away by itself when this stops being so, and does not bring it back. So the player is
    /// disabled first, and enabled again when there is something to show.
    /// </remarks>
    private static bool IsShown(MediaPlaybackState? state, uint buttons)
    {
        bool Has(MediaButton button) => (buttons & (1u << (int)button)) != 0;
        return state is { } now
            && (Has(MediaButton.Next) || Has(MediaButton.Previous)
                || (Has(MediaButton.Play) && now != MediaPlaybackState.Playing)
                || (Has(MediaButton.Pause) && now == MediaPlaybackState.Playing)
                || (Has(MediaButton.Stop) && now != MediaPlaybackState.Stopped));
    }

    private void ThrowIfNotReady()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (controls == 0)
            throw new InvalidOperationException("The media transport controls are not initialized.");
    }

    private void OnButton(nint arguments)
    {
        int button = GetInt32(arguments, 6);
        lock (raising)
        {
            if (disposed)
                return;
            EventHandler? asked = button switch
            {
                0 => PlayRequested,
                1 => PauseRequested,
                2 => StopRequested,
                6 => NextRequested,
                7 => PreviousRequested,
                _ => null                               // never enabled, so never pressed
            };
            asked?.Invoke(this, EventArgs.Empty);
        }
    }

    private void OnPosition(nint arguments)
    {
        long ticks = GetInt64(arguments, 6);
        lock (raising)
        {
            if (!disposed)
                SeekRequested?.Invoke(this, TimeSpan.FromTicks(ticks));
        }
    }

    /// <summary>Takes the session out of the overlay. Nothing is raised once this has returned.</summary>
    public void Dispose()
    {
        // Waits for a handler that is running, except when called from it.
        lock (raising)
        {
            if (disposed)
                return;
            disposed = true;
        }

        lock (calling)
            LetGo();
    }

    /// <remarks>The window may have gone first, so what Windows answers here is not looked at.</remarks>
    private void LetGo()
    {
        if (controls != 0)
        {
            if (buttonToken != 0)
                _ = ((delegate* unmanaged[Stdcall]<nint, long, int>)Method(controls, 33))(controls, buttonToken);
            if (positionToken != 0)
                _ = ((delegate* unmanaged[Stdcall]<nint, long, int>)Method(controls2, 14))(controls2, positionToken);

            _ = ((delegate* unmanaged[Stdcall]<nint, byte, int>)Method(controls, 11))(controls, 0);

            // Windows keeps the controls of a window for as long as the window, with all they show.
            nint updater = 0;
            if (((delegate* unmanaged[Stdcall]<nint, nint*, int>)Method(controls, 8))(controls, &updater) >= 0)
            {
                _ = ((delegate* unmanaged[Stdcall]<nint, int>)Method(updater, 16))(updater);
                _ = ((delegate* unmanaged[Stdcall]<nint, int>)Method(updater, 17))(updater);
                Release(updater);
            }
            foreach (int button in (ReadOnlySpan<int>)[13, 15, 17, 25, 27])
                _ = ((delegate* unmanaged[Stdcall]<nint, byte, int>)Method(controls, button))(controls, 0);
            _ = ((delegate* unmanaged[Stdcall]<nint, int, int>)Method(controls, 7))(controls, 0);
            if (controls2 != 0)
                _ = ShowTimeline(0, 0, 0, 0);
        }

        Release(controls2);
        Release(controls);
        controls = controls2 = 0;
        shown = false;
        buttonToken = positionToken = 0;

        if (mtaUsage != 0)
        {
            WasapiInterop.CoDecrementMTAUsage(mtaUsage);
            mtaUsage = 0;
        }
    }
}

/// <summary>What is shown of a track.</summary>
public sealed class MediaDisplayInfo
{
    public string Title { get; init; } = "";

    /// <summary>For a video, shown as its subtitle.</summary>
    public string? Artist { get; init; }

    /// <summary>Not shown for a video, and neither are the album artist and the track.</summary>
    public string? Album { get; init; }
    public string? AlbumArtist { get; init; }

    /// <summary>An image file, whole, in a format that Windows can show.</summary>
    public byte[]? Thumbnail { get; init; }

    /// <summary>An image file to use when there is no <see cref="Thumbnail"/>.</summary>
    public string? ThumbnailPath { get; init; }
    public MediaType MediaType { get; init; } = MediaType.Music;
    public int? TrackNumber { get; init; }
    public int? TrackCount { get; init; }
}

/// <summary>
/// Media playback state.
/// </summary>
public enum MediaPlaybackState
{
    Stopped,
    Playing,
    Paused
}

/// <summary>
/// Media type for display. Windows knows music and video; the others are shown as music.
/// </summary>
public enum MediaType
{
    Music,
    Video,
    Podcast,
    Audiobook
}

/// <summary>
/// Media transport buttons.
/// </summary>
public enum MediaButton
{
    Play,
    Pause,
    Stop,
    Next,
    Previous,
    FastForward,
    Rewind,
    Shuffle,
    Repeat
}
