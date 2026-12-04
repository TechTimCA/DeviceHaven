using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace DeviceHaven.Shared;

/// <summary>
/// Version 3 of the remote screen (consoles that send {"t":"caps","v":3} because their browser can decode H.264):
/// whatever moves is sent as H.264 video instead of JPEG pictures, so scrolling, dragging and video play smoothly.
/// Exact pixels still follow for small changes and once an area stops changing (the version 2 batches), so text
/// ends up sharp. Each video message says which areas of the frame changed; the console draws only those, so the
/// sharp areas it already has stay sharp.
///   [3][frame:u32][flags:u8][width:u16][height:u16][count:u16] then count × ([x:u16][y:u16][w:u16][h:u16]) + H.264
/// The H.264 is an Annex B access unit (start codes), with SPS and PPS before every key frame. Width and height
/// are the encoded picture's; the areas are in screen pixels (the picture may be half size on very big screens).
/// The console says it drew it with {"t":"ack","f":frame}, as for batches, and asks for a fresh key frame by
/// sending its caps again.
/// </summary>
public static class RemoteVideo
{
    public const byte VideoMessage = 3;
    public const int HeaderBytes = 12;
    public const int AreaBytes = 8;
    public const byte KeyFrameFlag = 1;

    /// <summary>The biggest picture H.264 encoders on Windows take; bigger views are encoded at half size.</summary>
    public const int MaxWidth = 4096, MaxHeight = 2304;

    /// <summary>Views with more pixels than this are encoded at half size: smooth matters more than sharp while things move.</summary>
    public const long HalfSizeAbovePixels = 2560L * 1600;

    public readonly record struct Area(int X, int Y, int W, int H);

    /// <summary>1 (full size) or 2 (half size) for a view of this size.</summary>
    public static int ScaleFor(int width, int height) =>
        (long)width * height > HalfSizeAbovePixels || width > MaxWidth || height > MaxHeight ? 2 : 1;

    /// <summary>The encoded picture's size: the view divided by the scale, rounded up to even numbers.</summary>
    public static (int Width, int Height) EncodedSize(int width, int height, int scale) =>
        (((width + scale - 1) / scale + 1) & ~1, ((height + scale - 1) / scale + 1) & ~1);

    public static byte[] Message(uint frame, bool key, int width, int height, IReadOnlyList<Area> areas, ReadOnlySpan<byte> video)
    {
        var bytes = new byte[HeaderBytes + areas.Count * AreaBytes + video.Length];
        var span = bytes.AsSpan();
        span[0] = VideoMessage;
        BinaryPrimitives.WriteUInt32LittleEndian(span[1..], frame);
        span[5] = key ? KeyFrameFlag : (byte)0;
        BinaryPrimitives.WriteUInt16LittleEndian(span[6..], (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(span[8..], (ushort)height);
        BinaryPrimitives.WriteUInt16LittleEndian(span[10..], (ushort)areas.Count);
        var p = HeaderBytes;
        foreach (var a in areas)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(span[p..], (ushort)a.X);
            BinaryPrimitives.WriteUInt16LittleEndian(span[(p + 2)..], (ushort)a.Y);
            BinaryPrimitives.WriteUInt16LittleEndian(span[(p + 4)..], (ushort)a.W);
            BinaryPrimitives.WriteUInt16LittleEndian(span[(p + 6)..], (ushort)a.H);
            p += AreaBytes;
        }
        video.CopyTo(span[p..]);
        return bytes;
    }

    /// <summary>
    /// The changed tiles as few rectangles: runs along each row of tiles, and a run that continues one with the
    /// same columns in the row above makes that one taller.
    /// </summary>
    public static List<Area> Areas(ReadOnlySpan<bool> changed, int tilesX, int tilesY, int width, int height, int tile)
    {
        var areas = new List<Area>();
        var open = new Dictionary<(int X, int W), int>();   // runs in the row above → index in areas
        var next = new Dictionary<(int X, int W), int>();
        for (var ty = 0; ty < tilesY; ty++)
        {
            var y = ty * tile;
            var h = Math.Min(tile, height - y);
            next.Clear();
            var tx = 0;
            while (tx < tilesX)
            {
                if (!changed[ty * tilesX + tx]) { tx++; continue; }
                var start = tx;
                while (tx < tilesX && changed[ty * tilesX + tx]) tx++;
                var x = start * tile;
                var w = Math.Min(tx * tile, width) - x;
                if (open.TryGetValue((x, w), out var above))
                {
                    var a = areas[above];
                    areas[above] = a with { H = a.H + h };
                    next[(x, w)] = above;
                }
                else
                {
                    next[(x, w)] = areas.Count;
                    areas.Add(new Area(x, y, w, h));
                }
            }
            (open, next) = (next, open);
        }
        return areas;
    }

    /// <summary>Bytes of an NV12 picture: a full-size brightness plane, then colour at quarter size.</summary>
    public static int Nv12Bytes(int width, int height) => width * height * 3 / 2;

    /// <summary>
    /// Turns a top-down BGRX screen picture into NV12 (BT.709, video range) for the encoder, at full or half size.
    /// Edges are repeated when the encoded size is a pixel bigger than the view. Rows are done in parallel.
    /// </summary>
    public static unsafe void ToNv12(byte* bgrx, int stride, int width, int height, int scale, Span<byte> nv12, int encWidth, int encHeight)
    {
        if (scale is not (1 or 2)) throw new ArgumentOutOfRangeException(nameof(scale));
        if (nv12.Length < Nv12Bytes(encWidth, encHeight)) throw new ArgumentException("The NV12 buffer is too small.", nameof(nv12));
        fixed (byte* outp = nv12)
        {
            var src = (nint)bgrx;
            var dst = (nint)outp;
            var pairs = encHeight / 2;
            // A band of row pairs per task: enough work each to be worth it, few enough to keep cores busy.
            var bands = Math.Max(1, Math.Min(Environment.ProcessorCount, pairs / 16));
            Parallel.For(0, bands, band =>
            {
                var from = (int)((long)pairs * band / bands);
                var to = (int)((long)pairs * (band + 1) / bands);
                for (var pair = from; pair < to; pair++)
                    ConvertPair((byte*)src, stride, width, height, scale, (byte*)dst, encWidth, encHeight, pair);
            });
        }
    }

    private static unsafe void ConvertPair(byte* src, int stride, int width, int height, int scale, byte* dst, int encWidth, int encHeight, int pair)
    {
        var y0 = dst + (pair * 2) * encWidth;
        var y1 = y0 + encWidth;
        var uv = dst + encWidth * encHeight + pair * encWidth;
        for (var cx = 0; cx < encWidth / 2; cx++)
        {
            int sumR = 0, sumG = 0, sumB = 0;
            for (var dy = 0; dy < 2; dy++)
            {
                var row = dy == 0 ? y0 : y1;
                for (var dx = 0; dx < 2; dx++)
                {
                    var ex = cx * 2 + dx;
                    var ey = pair * 2 + dy;
                    int r, g, b;
                    if (scale == 1)
                    {
                        Read(src, stride, width, height, ex, ey, out r, out g, out b);
                    }
                    else
                    {
                        // Half size: the average of the 2×2 screen pixels this one covers.
                        Read(src, stride, width, height, ex * 2, ey * 2, out var r0, out var g0, out var b0);
                        Read(src, stride, width, height, ex * 2 + 1, ey * 2, out var r1, out var g1, out var b1);
                        Read(src, stride, width, height, ex * 2, ey * 2 + 1, out var r2, out var g2, out var b2);
                        Read(src, stride, width, height, ex * 2 + 1, ey * 2 + 1, out var r3, out var g3, out var b3);
                        r = (r0 + r1 + r2 + r3 + 2) >> 2;
                        g = (g0 + g1 + g2 + g3 + 2) >> 2;
                        b = (b0 + b1 + b2 + b3 + 2) >> 2;
                    }
                    row[ex] = Luma(r, g, b);
                    sumR += r; sumG += g; sumB += b;
                }
            }
            int ar = (sumR + 2) >> 2, ag = (sumG + 2) >> 2, ab = (sumB + 2) >> 2;
            uv[cx * 2] = (byte)(128 + ((-26 * ar - 87 * ag + 112 * ab + 128) >> 8));
            uv[cx * 2 + 1] = (byte)(128 + ((112 * ar - 102 * ag - 10 * ab + 128) >> 8));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void Read(byte* src, int stride, int width, int height, int x, int y, out int r, out int g, out int b)
    {
        if (x >= width) x = width - 1;
        if (y >= height) y = height - 1;
        var p = src + (long)y * stride + x * 4;
        b = p[0]; g = p[1]; r = p[2];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte Luma(int r, int g, int b) => (byte)(16 + ((47 * r + 157 * g + 16 * b + 128) >> 8));

    /// <summary>The NAL unit types in an Annex B access unit, in order.</summary>
    public static List<int> NalTypes(ReadOnlySpan<byte> data)
    {
        var types = new List<int>();
        for (var i = 0; i + 3 < data.Length; i++)
        {
            if (data[i] != 0 || data[i + 1] != 0) continue;
            if (data[i + 2] == 1) { types.Add(data[i + 3] & 0x1F); i += 3; }
            else if (data[i + 2] == 0 && i + 4 < data.Length && data[i + 3] == 1) { types.Add(data[i + 4] & 0x1F); i += 4; }
        }
        return types;
    }

    /// <summary>True when the access unit holds an IDR picture (one the decoder can start from).</summary>
    public static bool IsKeyFrame(ReadOnlySpan<byte> data) => NalTypes(data).Contains(5);

    /// <summary>True when it carries both SPS (7) and PPS (8), which a decoder needs before the first picture.</summary>
    public static bool HasParameterSets(ReadOnlySpan<byte> data)
    {
        var types = NalTypes(data);
        return types.Contains(7) && types.Contains(8);
    }

    /// <summary>The WebCodecs codec name ("avc1.PPCCLL") from the SPS in an access unit, or null.</summary>
    public static string? CodecName(ReadOnlySpan<byte> data)
    {
        for (var i = 0; i + 6 < data.Length; i++)
        {
            if (data[i] != 0 || data[i + 1] != 0 || data[i + 2] != 1) continue;
            if ((data[i + 3] & 0x1F) != 7) continue;
            return $"avc1.{data[i + 4]:X2}{data[i + 5]:X2}{data[i + 6]:X2}";
        }
        return null;
    }
}
