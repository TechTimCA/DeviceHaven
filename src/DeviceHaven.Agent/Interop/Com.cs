#pragma warning disable CA1806 // HRESULTs of cleanup calls (VariantClear, CoSetProxyBlanket) are deliberately ignored
#pragma warning disable CA2201 // COMException is the natural type for COM failures here
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace DeviceHaven.Agent.Interop;

/// <summary>
/// The few COM calls the agent needs (WMI and Windows Update), made directly through
/// each interface's function table. The agent is compiled to native code, which has no
/// built-in COM support, so this replaces System.Management and C# "dynamic".
/// </summary>
[SupportedOSPlatform("windows")]
internal static unsafe partial class Com
{
    public const int S_OK = 0;
    private const uint CLSCTX_ALL = 0x17;

    public static void Check(int hr, string what)
    {
        if (hr < 0) throw new COMException($"{what} failed (0x{hr:X8})", hr);
    }

    /// <summary>Joins COM for this thread (multi-threaded). Dispose to leave.</summary>
    public static Scope Enter() => new(CoInitializeEx(null, 0) >= 0);

    public readonly struct Scope(bool joined) : IDisposable
    {
        public void Dispose() { if (joined) CoUninitialize(); }
    }

    public static nint Create(Guid clsid, Guid iid)
    {
        nint p;
        Check(CoCreateInstance(&clsid, 0, CLSCTX_ALL, &iid, &p), $"Creating COM object {clsid}");
        return p;
    }

    /// <summary>Function pointer for slot <paramref name="slot"/> of the object's function table.</summary>
    public static nint Slot(nint obj, int slot) => (*(nint**)obj)[slot];

    public static void Release(nint obj)
    {
        if (obj != 0) ((delegate* unmanaged[Stdcall]<nint, uint>)Slot(obj, 2))(obj);
    }

    public static void AddRef(nint obj) => ((delegate* unmanaged[Stdcall]<nint, uint>)Slot(obj, 1))(obj);

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(void* reserved, uint coInit);

    [LibraryImport("ole32.dll")]
    private static partial void CoUninitialize();

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(Guid* clsid, nint outer, uint context, Guid* iid, nint* result);

    [LibraryImport("ole32.dll")]
    public static partial int CoSetProxyBlanket(nint proxy, uint authnSvc, uint authzSvc, nint principal, uint authnLevel, uint impLevel, nint authInfo, uint capabilities);

    [LibraryImport("oleaut32.dll")]
    public static partial int VariantClear(Variant* v);

    [LibraryImport("oleaut32.dll", StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint SysAllocString(string s);

    [LibraryImport("oleaut32.dll")]
    public static partial void SysFreeString(nint bstr);

    [LibraryImport("oleaut32.dll")]
    public static partial uint SysStringLen(nint bstr);

    public static string? FromBstr(nint bstr) => bstr == 0 ? null : new string((char*)bstr, 0, (int)SysStringLen(bstr));
}

/// <summary>A COM VARIANT (24 bytes on 64-bit Windows).</summary>
[StructLayout(LayoutKind.Explicit, Size = 24)]
internal unsafe struct Variant
{
    public const ushort VT_EMPTY = 0, VT_NULL = 1, VT_I2 = 2, VT_I4 = 3, VT_R4 = 4, VT_R8 = 5, VT_BSTR = 8,
        VT_DISPATCH = 9, VT_BOOL = 11, VT_I1 = 16, VT_UI1 = 17, VT_UI2 = 18, VT_UI4 = 19, VT_I8 = 20, VT_UI8 = 21,
        VT_INT = 22, VT_UINT = 23, VT_DATE = 7, VT_DECIMAL = 14;

    [FieldOffset(0)] public ushort Type;
    [FieldOffset(8)] public long I8;
    [FieldOffset(8)] public int I4;
    [FieldOffset(8)] public short I2;
    [FieldOffset(8)] public byte U1;
    [FieldOffset(8)] public double R8;
    [FieldOffset(8)] public float R4;
    [FieldOffset(8)] public nint Pointer;

    public static Variant Of(int value) => new() { Type = VT_I4, I4 = value };
    public static Variant Of(bool value) => new() { Type = VT_BOOL, I2 = (short)(value ? -1 : 0) };
#pragma warning disable CA1416 // Variants with text only exist where COM does: on Windows.
    public static Variant Of(string value) => new() { Type = VT_BSTR, Pointer = Com.SysAllocString(value) };
#pragma warning restore CA1416
    public static Variant OfDispatch(nint obj) => new() { Type = VT_DISPATCH, Pointer = obj };

    /// <summary>Plain .NET value: string, bool, number, or null for anything else (arrays, objects).</summary>
    public readonly object? ToObject() => Type switch
    {
#pragma warning disable CA1416 // Variants with text only exist where COM does: on Windows.
        VT_BSTR => Com.FromBstr(Pointer),
#pragma warning restore CA1416
        VT_BOOL => I2 != 0,
        VT_I1 => (sbyte)U1,
        VT_UI1 => U1,
        VT_I2 => I2,
        VT_UI2 => (ushort)I2,
        VT_I4 or VT_INT => I4,
        VT_UI4 or VT_UINT => (uint)I4,
        VT_I8 => I8,
        VT_UI8 => (ulong)I8,
        VT_R4 => R4,
        VT_R8 => R8,
        VT_DATE => DateTime.FromOADate(R8),
        _ => null,
    };
}

/// <summary>Runs WMI queries (the same data PowerShell's Get-CimInstance reads).</summary>
[SupportedOSPlatform("windows")]
internal static unsafe class Wmi
{
    private static readonly Guid ClsidWbemLocator = new("4590f811-1d3a-11d0-891f-00aa004b2e24");
    private static readonly Guid IidWbemLocator = new("dc12a687-737f-11cf-884d-00aa004b2e24");
    private const int WBEM_FLAG_RETURN_IMMEDIATELY = 0x10, WBEM_FLAG_FORWARD_ONLY = 0x20, WBEM_FLAG_NONSYSTEM_ONLY = 0x40;
    private const int WBEM_S_FALSE = 1, WBEM_S_TIMEDOUT = 0x40004;

    /// <summary>
    /// Every row the query returns, as property name → value. Each row also carries
    /// "__RELPATH", for ASSOCIATORS OF queries. Throws <see cref="COMException"/> on failure.
    /// </summary>
    public static List<Dictionary<string, object?>> Query(string scope, string wql, TimeSpan timeout)
    {
        using var com = Com.Enter();
        var rows = new List<Dictionary<string, object?>>();
        nint locator = 0, services = 0, results = 0;
        nint ns = Com.SysAllocString(scope), lang = Com.SysAllocString("WQL"), query = Com.SysAllocString(wql);
        try
        {
            locator = Com.Create(ClsidWbemLocator, IidWbemLocator);
            // IWbemLocator::ConnectServer
            Com.Check(((delegate* unmanaged[Stdcall]<nint, nint, nint, nint, nint, int, nint, nint, nint*, int>)Com.Slot(locator, 3))(
                locator, ns, 0, 0, 0, 0, 0, 0, &services), $"Connecting to WMI {scope}");
            Blanket(services);

            // IWbemServices::ExecQuery
            Com.Check(((delegate* unmanaged[Stdcall]<nint, nint, nint, int, nint, nint*, int>)Com.Slot(services, 20))(
                services, lang, query, WBEM_FLAG_RETURN_IMMEDIATELY | WBEM_FLAG_FORWARD_ONLY, 0, &results), wql);
            Blanket(results);

            var deadline = DateTime.UtcNow + timeout;
            while (true)
            {
                var left = (int)Math.Max(0, (deadline - DateTime.UtcNow).TotalMilliseconds);
                nint row = 0;
                uint got = 0;
                // IEnumWbemClassObject::Next
                var hr = ((delegate* unmanaged[Stdcall]<nint, int, uint, nint*, uint*, int>)Com.Slot(results, 4))(results, left, 1, &row, &got);
                if (hr == WBEM_S_TIMEDOUT) throw new TimeoutException($"WMI query timed out: {wql}");
                Com.Check(hr, wql);
                if (got == 0 || hr == WBEM_S_FALSE && row == 0) break;
                try { rows.Add(ReadRow(row)); }
                finally { Com.Release(row); }
            }
        }
        finally
        {
            Com.Release(results);
            Com.Release(services);
            Com.Release(locator);
            Com.SysFreeString(ns);
            Com.SysFreeString(lang);
            Com.SysFreeString(query);
        }
        return rows;
    }

    private static Dictionary<string, object?> ReadRow(nint row)
    {
        var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        // IWbemClassObject::BeginEnumeration / Next / EndEnumeration
        if (((delegate* unmanaged[Stdcall]<nint, int, int>)Com.Slot(row, 8))(row, WBEM_FLAG_NONSYSTEM_ONLY) >= 0)
        {
            var next = (delegate* unmanaged[Stdcall]<nint, int, nint*, Variant*, int*, int*, int>)Com.Slot(row, 9);
            while (true)
            {
                nint name = 0;
                Variant value = default;
                if (next(row, 0, &name, &value, null, null) != Com.S_OK) break;
                try { if (Com.FromBstr(name) is { } n) values[n] = value.ToObject(); }
                finally { Com.SysFreeString(name); Com.VariantClear(&value); }
            }
            ((delegate* unmanaged[Stdcall]<nint, int>)Com.Slot(row, 10))(row);
        }
        Variant path = default;
        fixed (char* relPath = "__RELPATH")
        {
            // IWbemClassObject::Get
            if (((delegate* unmanaged[Stdcall]<nint, char*, int, Variant*, int*, int*, int>)Com.Slot(row, 4))(row, relPath, 0, &path, null, null) >= 0)
                values["__RELPATH"] = path.ToObject();
        }
        Com.VariantClear(&path);
        return values;
    }

    /// <summary>Lets WMI act as the agent (needed for calls that cross into the WMI service).</summary>
    private static void Blanket(nint proxy) =>
        Com.CoSetProxyBlanket(proxy, 10 /* WINNT */, 0, 0, 3 /* CALL */, 3 /* IMPERSONATE */, 0, 0);

    public static string? Text(this Dictionary<string, object?>? row, string name) =>
        row is not null && row.TryGetValue(name, out var v) && v?.ToString()?.Trim() is { Length: > 0 } s ? s : null;

    public static long? Number(this Dictionary<string, object?>? row, string name) =>
        row is not null && row.TryGetValue(name, out var v) ? v switch
        {
            null => null,
            bool b => b ? 1 : 0,
            string s => long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null,
            IConvertible c => Convert.ToInt64(c, CultureInfo.InvariantCulture),
            _ => null,
        } : null;

    public static bool? Flag(this Dictionary<string, object?>? row, string name) =>
        row is not null && row.TryGetValue(name, out var v) && v is bool b ? b : null;
}

/// <summary>A late-bound COM object (IDispatch), used for the Windows Update Agent API.</summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe class Dispatch : IDisposable
{
    private static readonly Guid IidDispatch = new("00020400-0000-0000-C000-000000000046");
    private const ushort METHOD = 1, PROPERTYGET = 2, PROPERTYPUT = 4;
    private const int DISPID_PROPERTYPUT = -3, DISP_E_EXCEPTION = unchecked((int)0x80020009);

    private nint _ptr;
    private Dispatch(nint ptr) => _ptr = ptr;

    public static Dispatch Create(Guid clsid) => new(Com.Create(clsid, IidDispatch));

    public nint Pointer => _ptr;

    public object? Get(string name, params object[] args) => ToValue(Invoke(name, METHOD | PROPERTYGET, args));
    public Dispatch GetObject(string name, params object[] args) => ToObject(Invoke(name, METHOD | PROPERTYGET, args), name);
    public object? Call(string name, params object[] args) => ToValue(Invoke(name, METHOD, args));
    public Dispatch CallObject(string name, params object[] args) => ToObject(Invoke(name, METHOD, args), name);
    public void Set(string name, object value) { var v = Invoke(name, PROPERTYPUT, [value]); Com.VariantClear(&v); }

    public string? Text(string name) => Get(name)?.ToString();
    public int Int(string name) => Convert.ToInt32(Get(name) ?? 0, CultureInfo.InvariantCulture);

    private static object? ToValue(Variant v)
    {
        try { return v.Type == Variant.VT_DECIMAL ? null : v.ToObject(); }
        finally { Com.VariantClear(&v); }
    }

    private static Dispatch ToObject(Variant v, string name)
    {
        if (v.Type != Variant.VT_DISPATCH || v.Pointer == 0)
        {
            Com.VariantClear(&v);
            throw new COMException($"{name} returned no object");
        }
        return new Dispatch(v.Pointer);   // takes over the reference the variant held
    }

    private Variant Invoke(string name, ushort flags, object[] args)
    {
        ObjectDisposedException.ThrowIf(_ptr == 0, this);
        int id;
        var iidNull = Guid.Empty;
        fixed (char* n = name)
        {
            char* names = n;
            // IDispatch::GetIDsOfNames
            Com.Check(((delegate* unmanaged[Stdcall]<nint, Guid*, char**, uint, uint, int*, int>)Com.Slot(_ptr, 5))(_ptr, &iidNull, &names, 1, 0x0409, &id), $"Finding {name}");
        }

        // Arguments go in reverse order.
        var argv = stackalloc Variant[Math.Max(1, args.Length)];
        for (var i = 0; i < args.Length; i++)
        {
            argv[args.Length - 1 - i] = args[i] switch
            {
                int x => Variant.Of(x),
                bool b => Variant.Of(b),
                string s => Variant.Of(s),
                Dispatch d => Variant.OfDispatch(d._ptr),
                _ => throw new ArgumentException($"Unsupported argument type {args[i].GetType().Name}"),
            };
        }
        var putId = DISPID_PROPERTYPUT;
        var parameters = new DispParams
        {
            Args = argv,
            NamedArgs = flags == PROPERTYPUT ? &putId : null,
            ArgCount = (uint)args.Length,
            NamedArgCount = flags == PROPERTYPUT ? 1u : 0u,
        };
        Variant result = default;
        ExcepInfo error = default;
        uint argError = 0;
        try
        {
            // IDispatch::Invoke
            var hr = ((delegate* unmanaged[Stdcall]<nint, int, Guid*, uint, ushort, DispParams*, Variant*, ExcepInfo*, uint*, int>)Com.Slot(_ptr, 6))(
                _ptr, id, &iidNull, 0x0409, flags, &parameters, flags == PROPERTYPUT ? null : &result, &error, &argError);
            if (hr == DISP_E_EXCEPTION)
            {
                var message = Com.FromBstr(error.Description);
                var code = error.Scode != 0 ? error.Scode : hr;
                throw new COMException($"{name}: {message ?? $"0x{code:X8}"}", code);
            }
            Com.Check(hr, name);
            return result;
        }
        finally
        {
            for (var i = 0; i < args.Length; i++)
                if (argv[i].Type == Variant.VT_BSTR) Com.SysFreeString(argv[i].Pointer);   // dispatch args stay owned by their Dispatch
            Com.SysFreeString(error.Source);
            Com.SysFreeString(error.Description);
            Com.SysFreeString(error.HelpFile);
        }
    }

    public void Dispose()
    {
        Com.Release(_ptr);
        _ptr = 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DispParams
    {
        public Variant* Args;
        public int* NamedArgs;
        public uint ArgCount;
        public uint NamedArgCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExcepInfo
    {
        public ushort Code;
        public ushort Reserved;
        public nint Source;
        public nint Description;
        public nint HelpFile;
        public uint HelpContext;
        public nint ReservedPointer;
        public nint DeferredFillIn;
        public int Scode;
    }
}
