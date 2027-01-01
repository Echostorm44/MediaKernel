using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using MediaKernel.Core.Audio.Wasapi;

namespace MediaKernel.Core.Audio;

/// <summary>
/// Says when the list of output devices may have changed, or the default for music has.
/// </summary>
/// <remarks>
/// <para>
/// Windows calls it, through <c>IMMNotificationClient</c>, so nothing runs between changes. On other
/// systems, and where Windows audio is not running, it is made without complaint and never raises
/// anything; <see cref="IsWatching"/> says which it is.
/// </para>
/// <para>
/// To follow the default, call <see cref="TrackQueue.ChangeDevice"/> with null from
/// <see cref="Changed"/>. That does nothing when the default is already the one playing.
/// </para>
/// </remarks>
public sealed unsafe class AudioDeviceWatcher : IDisposable
{
    private readonly Lock raising = new();
    private nint enumerator;
    private nint client;
    private nint mtaUsage;
    private int pending;
    private bool disposed;

    /// <summary>
    /// An output device was added, removed, enabled, disabled or unplugged, or the default for music
    /// changed.
    /// </summary>
    /// <remarks>
    /// Raised on a thread pool thread, one call at a time. Changes that arrive together may be raised
    /// once. A handler should POST to a UI thread and not wait for it, because
    /// <see cref="Dispose"/> waits for the handler.
    /// </remarks>
    public event Action? Changed;

    /// <summary>Whether the system will report changes.</summary>
    public bool IsWatching { get; private set; }

    /// <summary>Starts watching.</summary>
    public AudioDeviceWatcher()
    {
        if (!OperatingSystem.IsWindows())
            return;

        client = NotificationClient.Create(this);

        // Not CoInitializeEx, which belongs to a thread, and this may be disposed on another.
        WasapiInterop.CoIncrementMTAUsage(out mtaUsage);

        if (WasapiInterop.CoCreateInstance(in WasapiGuids.CLSID_MMDeviceEnumerator, 0, WasapiInterop.CLSCTX_ALL,
                                           in WasapiGuids.IID_IMMDeviceEnumerator, out enumerator) < 0)
        {
            enumerator = 0;
            return;
        }

        IsWatching = new DeviceEnumeratorVtable(enumerator)
            .RegisterEndpointNotificationCallback(enumerator, client) >= 0;
    }

    /// <summary>Stops watching. Nothing is raised once this has returned.</summary>
    public void Dispose()
    {
        // Waits for a handler that is running, except when called from it.
        lock (raising)
        {
            if (disposed)
                return;
            disposed = true;
        }

        // Outside the lock: Windows waits here for a notification it is in the middle of making.
        if (enumerator != 0)
        {
            var vtable = new DeviceEnumeratorVtable(enumerator);
            if (IsWatching)
                vtable.UnregisterEndpointNotificationCallback(enumerator, client);
            vtable.Release(enumerator);
            enumerator = 0;
        }

        IsWatching = false;

        if (client != 0)
        {
            Marshal.Release(client);
            client = 0;
        }

        if (mtaUsage != 0)
        {
            WasapiInterop.CoDecrementMTAUsage(mtaUsage);
            mtaUsage = 0;
        }
    }

    /// <summary>The object Windows calls, for a test to call in its place.</summary>
    internal nint Client => client;

    /// <remarks>
    /// On another thread, because Windows does not allow its own to wait, or to unregister.
    /// </remarks>
    private void Notify()
    {
        if (Interlocked.Exchange(ref pending, 1) == 0)
            ThreadPool.UnsafeQueueUserWorkItem(static watcher => watcher.Raise(), this, preferLocal: false);
    }

    private void Raise()
    {
        // Cleared first, so that a change during the handler is raised after it.
        Volatile.Write(ref pending, 0);

        lock (raising)
        {
            if (!disposed)
                Changed?.Invoke();
        }
    }

    /// <summary>
    /// <c>IMMNotificationClient</c>, laid out by hand so that it needs no runtime COM support.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct NotificationClient
    {
        private static readonly Guid IidUnknown = new("00000000-0000-0000-C000-000000000046");
        private static readonly Guid IidNotificationClient = new("7991EEC9-7E89-4D85-8390-6C703CEC60C0");
        private static readonly nint* Methods = CreateMethods();

        private nint* vtable;
        private nint watcher;
        private int references;

        public static nint Create(AudioDeviceWatcher watcher)
        {
            var made = (NotificationClient*)NativeMemory.Alloc((nuint)sizeof(NotificationClient));
            made->vtable = Methods;
            made->watcher = GCHandle.ToIntPtr(GCHandle.Alloc(watcher));
            made->references = 1;
            return (nint)made;
        }

        private static nint* CreateMethods()
        {
            var methods = (nint*)RuntimeHelpers.AllocateTypeAssociatedMemory(
                typeof(NotificationClient), 8 * sizeof(nint));
            methods[0] = (nint)(delegate* unmanaged[Stdcall]<NotificationClient*, Guid*, nint*, int>)&QueryInterface;
            methods[1] = (nint)(delegate* unmanaged[Stdcall]<NotificationClient*, uint>)&AddRef;
            methods[2] = (nint)(delegate* unmanaged[Stdcall]<NotificationClient*, uint>)&Release;
            methods[3] = (nint)(delegate* unmanaged[Stdcall]<NotificationClient*, char*, uint, int>)&OnDeviceStateChanged;
            methods[4] = (nint)(delegate* unmanaged[Stdcall]<NotificationClient*, char*, int>)&OnDeviceAddedOrRemoved;
            methods[5] = methods[4];
            methods[6] = (nint)(delegate* unmanaged[Stdcall]<NotificationClient*, int, int, char*, int>)&OnDefaultDeviceChanged;
            methods[7] = (nint)(delegate* unmanaged[Stdcall]<NotificationClient*, char*, PropertyKey, int>)&OnPropertyValueChanged;
            return methods;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int QueryInterface(NotificationClient* self, Guid* iid, nint* result)
        {
            if (*iid != IidUnknown && *iid != IidNotificationClient)
            {
                *result = 0;
                return unchecked((int)0x80004002);      // E_NOINTERFACE
            }

            Interlocked.Increment(ref self->references);
            *result = (nint)self;
            return 0;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static uint AddRef(NotificationClient* self) => (uint)Interlocked.Increment(ref self->references);

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static uint Release(NotificationClient* self)
        {
            int left = Interlocked.Decrement(ref self->references);
            if (left == 0)
            {
                GCHandle.FromIntPtr(self->watcher).Free();
                NativeMemory.Free(self);
            }
            return (uint)left;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int OnDeviceStateChanged(NotificationClient* self, char* id, uint state) =>
            NotifyUnlessInput(self, id);

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int OnDeviceAddedOrRemoved(NotificationClient* self, char* id) =>
            NotifyUnlessInput(self, id);

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int OnDefaultDeviceChanged(NotificationClient* self, int flow, int role, char* id)
        {
            // One change of default comes once for each role. An id of null means there is none now.
            if (flow == (int)DataFlow.Render && role == (int)Role.Multimedia)
                Notify(self);
            return 0;
        }

        /// <summary>Volume, format, names: none of them is a change of device.</summary>
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int OnPropertyValueChanged(NotificationClient* self, char* id, PropertyKey key) => 0;

        private static int NotifyUnlessInput(NotificationClient* self, char* id)
        {
            // How Windows begins the id of a microphone. It is not documented, so anything else counts
            // as an output: a change too many costs a look at the list, and one too few is missed.
            if (id is null || !MemoryMarshal.CreateReadOnlySpanFromNullTerminated(id)
                                            .StartsWith("{0.0.1.", StringComparison.Ordinal))
            {
                Notify(self);
            }
            return 0;
        }

        private static void Notify(NotificationClient* self) =>
            ((AudioDeviceWatcher)GCHandle.FromIntPtr(self->watcher).Target!).Notify();
    }
}
