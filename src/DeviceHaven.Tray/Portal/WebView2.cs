using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace DeviceHaven.Tray;

/// <summary>
/// Microsoft Edge WebView2, called through each interface's function table. The tray is
/// compiled to native code, which has no built-in COM support, so this replaces the
/// WebView2 SDK's .NET wrapper. The loader (WebView2LoaderStatic.lib) is linked into the
/// program; the browser itself is the WebView2 Runtime that Windows 10 and 11 keep updated.
/// Slot numbers are each method's place in the interface, from WebView2.h.
/// </summary>
internal static unsafe partial class WebView2
{
    // ICoreWebView2Environment
    public const int EnvCreateController = 3;
    // ICoreWebView2Controller
    public const int CtlPutIsVisible = 4, CtlPutBounds = 6, CtlMoveFocus = 12, CtlNotifyParentMoved = 23, CtlClose = 24, CtlGetCoreWebView2 = 25;
    // ICoreWebView2
    public const int WvGetSettings = 3, WvNavigateToString = 6, WvAddNavigationStarting = 7, WvCapturePreview = 30,
        WvPostWebMessageAsJson = 32, WvAddWebMessageReceived = 34, WvAddNewWindowRequested = 44;
    // ICoreWebView2Settings
    public const int SetScriptDialogs = 8, SetStatusBar = 10, SetDevTools = 12, SetContextMenus = 14, SetHostObjects = 16,
        SetZoomControl = 18, SetBuiltInErrorPage = 20;
    // Event args
    public const int MessageArgsGetJson = 4, NavStartingGetUri = 3, NavStartingPutCancel = 8, NewWindowPutHandled = 6;

    [LibraryImport("WebView2Loader")]
    public static partial int CreateCoreWebView2EnvironmentWithOptions(char* browserFolder, char* userDataFolder, nint options, nint handler);

    [LibraryImport("WebView2Loader")]
    public static partial int GetAvailableCoreWebView2BrowserVersionString(char* browserFolder, char** version);

    [LibraryImport("ole32.dll")]
    public static partial void CoTaskMemFree(void* p);

    [LibraryImport("ole32.dll")]
    public static partial int CoInitializeEx(nint reserved, uint coInit);

    [LibraryImport("shlwapi.dll", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int SHCreateStreamOnFileEx(string file, uint mode, uint attributes, [MarshalAs(UnmanagedType.Bool)] bool create, nint template, nint* stream);

    private static string? _version;
    private static bool _checked;

    /// <summary>The WebView2 Runtime's version, or null if it isn't installed (then the tray keeps its plain menu).</summary>
    public static string? RuntimeVersion()
    {
        if (_checked) return _version;
        _checked = true;
        try
        {
            char* v = null;
            if (GetAvailableCoreWebView2BrowserVersionString(null, &v) >= 0 && v != null)
            {
                _version = new string(v);
                CoTaskMemFree(v);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            _version = null;
        }
        return _version;
    }

    public static nint Slot(nint obj, int slot) => (*(nint**)obj)[slot];

    public static uint Release(nint obj) => obj == 0 ? 0 : ((delegate* unmanaged[Stdcall]<nint, uint>)Slot(obj, 2))(obj);

    public static uint AddRef(nint obj) => ((delegate* unmanaged[Stdcall]<nint, uint>)Slot(obj, 1))(obj);

    /// <summary>Calls a method that takes one int (a COM BOOL) and returns an HRESULT.</summary>
    public static int CallBool(nint obj, int slot, bool value) => ((delegate* unmanaged[Stdcall]<nint, int, int>)Slot(obj, slot))(obj, value ? 1 : 0);

    public static int CallString(nint obj, int slot, string value)
    {
        fixed (char* p = value) return ((delegate* unmanaged[Stdcall]<nint, char*, int>)Slot(obj, slot))(obj, p);
    }

    /// <summary>Calls a getter that hands back an interface pointer (already AddRef'd for us).</summary>
    public static nint GetObject(nint obj, int slot)
    {
        nint result = 0;
        ((delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(obj, slot))(obj, &result);
        return result;
    }

    /// <summary>Calls a getter that hands back a string the caller frees.</summary>
    public static string? GetString(nint obj, int slot)
    {
        char* s = null;
        if (((delegate* unmanaged[Stdcall]<nint, char**, int>)Slot(obj, slot))(obj, &s) < 0 || s == null) return null;
        try { return new string(s); }
        finally { CoTaskMemFree(s); }
    }

    /// <summary>add_Xxx(handler, &amp;token).</summary>
    public static int AddHandler(nint obj, int slot, nint handler)
    {
        long token;
        return ((delegate* unmanaged[Stdcall]<nint, nint, long*, int>)Slot(obj, slot))(obj, handler, &token);
    }
}

/// <summary>
/// Our side of WebView2's callbacks: small COM objects whose function table points at
/// static methods, each carrying a handle to the C# delegate to call. Counted like any
/// COM object, and freed when WebView2 lets go of the last reference.
/// </summary>
internal static unsafe class Callback
{
    // Layout of each object: [0] function table, [1] GCHandle of the delegate, [2] reference count.
    private static readonly nint* ResultObject = Table((nint)(delegate* unmanaged[Stdcall]<nint, int, nint, int>)&InvokeResultObject);
    private static readonly nint* Event = Table((nint)(delegate* unmanaged[Stdcall]<nint, nint, nint, int>)&InvokeEvent);
    private static readonly nint* Result = Table((nint)(delegate* unmanaged[Stdcall]<nint, int, int>)&InvokeResult);

    /// <summary>Completed handlers: Invoke(HRESULT, object) — environment and controller creation.</summary>
    public static nint ForResult(Action<int, nint> action) => Make(ResultObject, action);

    /// <summary>Event handlers: Invoke(sender, args) — messages, navigations, new windows.</summary>
    public static nint ForEvent(Action<nint, nint> action) => Make(Event, action);

    /// <summary>Completed handlers: Invoke(HRESULT) — a captured picture.</summary>
    public static nint ForDone(Action<int> action) => Make(Result, action);

    private static nint* Table(nint invoke)
    {
        var t = (nint*)NativeMemory.Alloc(4, (nuint)sizeof(nint));
        t[0] = (nint)(delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)&QueryInterface;
        t[1] = (nint)(delegate* unmanaged[Stdcall]<nint, uint>)&AddRef;
        t[2] = (nint)(delegate* unmanaged[Stdcall]<nint, uint>)&Release;
        t[3] = invoke;
        return t;
    }

    private static nint Make(nint* table, Delegate action)
    {
        var o = (nint*)NativeMemory.Alloc(3, (nuint)sizeof(nint));
        o[0] = (nint)table;
        o[1] = GCHandle.ToIntPtr(GCHandle.Alloc(action));
        o[2] = 1;
        return (nint)o;
    }

    private static long* Count(nint self) => (long*)((nint*)self + 2);   // the tray is 64-bit only

    private static T Target<T>(nint self) where T : Delegate => (T)GCHandle.FromIntPtr(((nint*)self)[1]).Target!;

    // Each handler only ever answers for itself (WebView2 asks for IUnknown or the handler's own interface).
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int QueryInterface(nint self, Guid* iid, nint* result)
    {
        *result = self;
        Interlocked.Increment(ref *Count(self));
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint AddRef(nint self) => (uint)Interlocked.Increment(ref *Count(self));

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint Release(nint self)
    {
        var left = Interlocked.Decrement(ref *Count(self));
        if (left == 0)
        {
            GCHandle.FromIntPtr(((nint*)self)[1]).Free();
            NativeMemory.Free((void*)self);
        }
        return (uint)left;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int InvokeResultObject(nint self, int hr, nint obj)
    {
        try { Target<Action<int, nint>>(self)(hr, obj); } catch (Exception) { }
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int InvokeEvent(nint self, nint sender, nint args)
    {
        try { Target<Action<nint, nint>>(self)(sender, args); } catch (Exception) { }
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int InvokeResult(nint self, int hr)
    {
        try { Target<Action<int>>(self)(hr); } catch (Exception) { }
        return 0;
    }

    /// <summary>Drops our own reference once WebView2 has been handed the object.</summary>
    public static void Done(nint handler) => WebView2.Release(handler);
}
