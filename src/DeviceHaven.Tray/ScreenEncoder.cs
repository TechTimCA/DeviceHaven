using System.Runtime.InteropServices;

namespace DeviceHaven.Tray;

/// <summary>
/// JPEG for the parts of the screen that are moving, made with GDI+ (part of every Windows, nothing to
/// install). Reads straight from the captured picture, so nothing is copied first. Returns null if GDI+
/// can't do it, and the caller sends that part losslessly instead.
/// </summary>
internal static unsafe partial class ScreenEncoder
{
    private const int PixelFormat32bppRGB = 0x00022009;   // BGRX in memory, which is what BitBlt gives us
    private const uint EncoderParameterValueTypeLong = 4;
    private static readonly Guid JpegEncoder = new("557CF401-1A04-11D3-9A73-0000F81EF32E");
    private static readonly Guid EncoderQuality = new("1D5BE4B5-FA4A-452D-9CDD-5DB35105E7EB");

    private static readonly Lazy<bool> Started = new(() =>
    {
        var input = new GdiplusStartupInput { GdiplusVersion = 1 };
        return GdiplusStartup(out _, &input, 0) == 0;
    });

    /// <summary>JPEG of a w×h area of a top-down 32-bit picture with the given stride, or null.</summary>
    public static byte[]? Jpeg(byte* topLeft, int w, int h, int stride, int quality)
    {
        if (!Started.Value || w <= 0 || h <= 0) return null;
        nint bitmap = 0, stream = 0;
        try
        {
            if (GdipCreateBitmapFromScan0(w, h, stride, PixelFormat32bppRGB, topLeft, out bitmap) != 0) return null;
            if (CreateStreamOnHGlobal(0, 1, out stream) != 0) return null;

            long value = Math.Clamp(quality, 10, 95);
            var parameters = new EncoderParameters
            {
                Count = 1,
                Guid = EncoderQuality,
                NumberOfValues = 1,
                Type = EncoderParameterValueTypeLong,
                Value = &value,
            };
            var clsid = JpegEncoder;
            if (GdipSaveImageToStream(bitmap, stream, &clsid, &parameters) != 0) return null;

            // How much was written: the stream's position (its memory block can be bigger).
            ulong length;
            var seek = (delegate* unmanaged[Stdcall]<nint, long, uint, ulong*, int>)(*(*(void***)stream + 5));
            if (seek(stream, 0, 1 /* STREAM_SEEK_CUR */, &length) != 0 || length is 0 or > int.MaxValue) return null;
            if (GetHGlobalFromStream(stream, out var memory) != 0) return null;
            var data = (byte*)Native.GlobalLock(memory);
            if (data == null) return null;
            try
            {
                var bytes = new byte[(int)length];
                new ReadOnlySpan<byte>(data, bytes.Length).CopyTo(bytes);
                return bytes.Length > 4 && bytes[0] == 0xFF && bytes[1] == 0xD8 ? bytes : null;
            }
            finally { Native.GlobalUnlock(memory); }
        }
        finally
        {
            if (bitmap != 0) GdipDisposeImage(bitmap);
            if (stream != 0) ((delegate* unmanaged[Stdcall]<nint, uint>)(*(*(void***)stream + 2)))(stream);   // IUnknown::Release
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GdiplusStartupInput
    {
        public uint GdiplusVersion;
        public nint DebugEventCallback;
        public int SuppressBackgroundThread;
        public int SuppressExternalCodecs;
    }

    /// <summary>EncoderParameters with one EncoderParameter (x64 layout: the parameter starts at 8).</summary>
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct EncoderParameters
    {
        [FieldOffset(0)] public uint Count;
        [FieldOffset(8)] public Guid Guid;
        [FieldOffset(24)] public uint NumberOfValues;
        [FieldOffset(28)] public uint Type;
        [FieldOffset(32)] public void* Value;
    }

    [LibraryImport("gdiplus.dll")]
    private static partial int GdiplusStartup(out nuint token, GdiplusStartupInput* input, nint output);

    [LibraryImport("gdiplus.dll")]
    private static partial int GdipCreateBitmapFromScan0(int width, int height, int stride, int format, byte* scan0, out nint bitmap);

    [LibraryImport("gdiplus.dll")]
    private static partial int GdipSaveImageToStream(nint image, nint stream, Guid* encoder, EncoderParameters* parameters);

    [LibraryImport("gdiplus.dll")]
    private static partial int GdipDisposeImage(nint image);

    [LibraryImport("ole32.dll")]
    private static partial int CreateStreamOnHGlobal(nint memory, int deleteOnRelease, out nint stream);

    [LibraryImport("ole32.dll")]
    private static partial int GetHGlobalFromStream(nint stream, out nint memory);
}
