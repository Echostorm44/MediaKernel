using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace MediaKernel.Core.Platform;

/// <summary>
/// The Windows Runtime called through its vtables, so that it needs no package and no runtime COM
/// support. Slots and ids are those of the headers of the Windows SDK, 10.0.26100.
/// </summary>
internal static unsafe partial class WindowsRuntimeInterop
{
    public const int E_NOINTERFACE = unchecked((int)0x80004002);

    [LibraryImport("combase.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int WindowsCreateString(char* text, uint length, out nint made);

    [LibraryImport("combase.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int WindowsDeleteString(nint text);

    [LibraryImport("combase.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int RoGetActivationFactory(nint className, in Guid iid, out nint factory);

    [LibraryImport("combase.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int RoActivateInstance(nint className, out nint instance);

    [LibraryImport("shcore.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static partial int CreateStreamOverRandomAccessStream(nint randomAccessStream, in Guid iid, out nint stream);

    /// <summary>Throws what Windows gave as its reason.</summary>
    public static void Check(int result)
    {
        if (result < 0)
            Marshal.ThrowExceptionForHR(result);
    }

    public static nint Factory(string className, in Guid iid)
    {
        nint name = CreateString(className);
        try
        {
            Check(RoGetActivationFactory(name, in iid, out nint factory));
            return factory;
        }
        finally
        {
            WindowsDeleteString(name);
        }
    }

    /// <summary>Makes one, as the interface asked for.</summary>
    public static nint Activate(string className, in Guid iid)
    {
        nint name = CreateString(className);
        nint made = 0;
        try
        {
            Check(RoActivateInstance(name, out made));
            return Query(made, in iid);
        }
        finally
        {
            Release(made);
            WindowsDeleteString(name);
        }
    }

    public static nint Query(nint target, in Guid iid)
    {
        Check(Marshal.QueryInterface(target, in iid, out nint found));
        return found;
    }

    public static void Release(nint target)
    {
        if (target != 0)
            Marshal.Release(target);
    }

    private static nint CreateString(string text)
    {
        fixed (char* start = text)
        {
            Check(WindowsCreateString(start, (uint)text.Length, out nint made));
            return made;
        }
    }

    // One name for each shape of argument, because the shape is all that a slot number leaves open.

    public static void Call(nint target, int slot) =>
        Check(((delegate* unmanaged[Stdcall]<nint, int>)Method(target, slot))(target));

    public static nint GetObject(nint target, int slot)
    {
        nint value = 0;
        Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Method(target, slot))(target, &value));
        return value;
    }

    public static nint GetObject(nint target, int slot, nint argument)
    {
        nint value = 0;
        Check(((delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)Method(target, slot))(target, argument, &value));
        return value;
    }

    public static int GetInt32(nint target, int slot)
    {
        int value = 0;
        Check(((delegate* unmanaged[Stdcall]<nint, int*, int>)Method(target, slot))(target, &value));
        return value;
    }

    public static long GetInt64(nint target, int slot)
    {
        long value = 0;
        Check(((delegate* unmanaged[Stdcall]<nint, long*, int>)Method(target, slot))(target, &value));
        return value;
    }

    public static void PutBoolean(nint target, int slot, bool value) =>
        Check(((delegate* unmanaged[Stdcall]<nint, byte, int>)Method(target, slot))(target, value ? (byte)1 : (byte)0));

    public static void PutInt32(nint target, int slot, int value) =>
        Check(((delegate* unmanaged[Stdcall]<nint, int, int>)Method(target, slot))(target, value));

    public static void PutInt64(nint target, int slot, long value) =>
        Check(((delegate* unmanaged[Stdcall]<nint, long, int>)Method(target, slot))(target, value));

    public static void PutObject(nint target, int slot, nint value) =>
        Check(((delegate* unmanaged[Stdcall]<nint, nint, int>)Method(target, slot))(target, value));

    public static void PutString(nint target, int slot, string? value)
    {
        nint text = CreateString(value ?? "");
        try
        {
            PutObject(target, slot, text);
        }
        finally
        {
            WindowsDeleteString(text);
        }
    }

    public static nint Method(nint target, int slot) => (*(nint**)target)[slot];

    /// <summary>
    /// A <c>TypedEventHandler</c>: Windows calls <c>Invoke</c>, and it calls <see cref="Create"/>'s
    /// target. Agile, so that it is called on Windows' own thread and never waits for a UI thread.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct EventHandlerObject
    {
        private static readonly Guid IidUnknown = new("00000000-0000-0000-C000-000000000046");
        private static readonly Guid IidAgile = new("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90");
        private static readonly nint* Methods = CreateMethods();

        private nint* vtable;
        private nint target;
        private Guid iid;
        private int references;

        /// <param name="iid">The id of the handler's own type.</param>
        /// <param name="target">Given the arguments of the event, which it must not keep.</param>
        public static nint Create(in Guid iid, Action<nint> target)
        {
            var made = (EventHandlerObject*)NativeMemory.Alloc((nuint)sizeof(EventHandlerObject));
            made->vtable = Methods;
            made->target = GCHandle.ToIntPtr(GCHandle.Alloc(target));
            made->iid = iid;
            made->references = 1;
            return (nint)made;
        }

        private static nint* CreateMethods()
        {
            var methods = (nint*)RuntimeHelpers.AllocateTypeAssociatedMemory(
                typeof(EventHandlerObject), 4 * sizeof(nint));
            methods[0] = (nint)(delegate* unmanaged[Stdcall]<EventHandlerObject*, Guid*, nint*, int>)&QueryInterface;
            methods[1] = (nint)(delegate* unmanaged[Stdcall]<EventHandlerObject*, uint>)&AddRef;
            methods[2] = (nint)(delegate* unmanaged[Stdcall]<EventHandlerObject*, uint>)&Release;
            methods[3] = (nint)(delegate* unmanaged[Stdcall]<EventHandlerObject*, nint, nint, int>)&Invoke;
            return methods;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int QueryInterface(EventHandlerObject* self, Guid* iid, nint* result)
        {
            if (*iid != IidUnknown && *iid != IidAgile && *iid != self->iid)
            {
                *result = 0;
                return E_NOINTERFACE;
            }

            Interlocked.Increment(ref self->references);
            *result = (nint)self;
            return 0;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static uint AddRef(EventHandlerObject* self) => (uint)Interlocked.Increment(ref self->references);

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static uint Release(EventHandlerObject* self)
        {
            int left = Interlocked.Decrement(ref self->references);
            if (left == 0)
            {
                GCHandle.FromIntPtr(self->target).Free();
                NativeMemory.Free(self);
            }
            return (uint)left;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int Invoke(EventHandlerObject* self, nint sender, nint arguments)
        {
            ((Action<nint>)GCHandle.FromIntPtr(self->target).Target!)(arguments);
            return 0;
        }
    }
}
