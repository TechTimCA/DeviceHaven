using System.Buffers.Binary;
using DeviceHaven.Shared;

namespace DeviceHaven.Server.Tests;

/// <summary>The parts of the smooth (H.264) remote screen that don't need Windows: colours, areas, messages, key frames.</summary>
public sealed class RemoteVideoTests
{
    [Fact]
    public void Screen_colours_become_video_range_BT709()
    {
        // 4×2 picture: white, black, red, blue in the top row, the same below.
        uint[] row = [0xFFFFFFFF, 0xFF000000, 0xFFFF0000, 0xFF0000FF];
        var nv12 = Convert(4, 2, (x, _) => row[x], 1, out _, out _);
        Assert.Equal(235, nv12[0]);   // white
        Assert.Equal(16, nv12[1]);    // black
        Assert.InRange(nv12[2], 61, 65);   // red: Y ≈ 63
        Assert.InRange(nv12[3], 30, 34);   // blue: Y ≈ 32
        // Chroma for the first 2×2 block (white and black): neutral.
        Assert.Equal(128, nv12[8]);
        Assert.Equal(128, nv12[9]);
        // Second block (red and blue averaged): Cb above neutral (blue), Cr above neutral (red).
        Assert.True(nv12[10] > 128 && nv12[11] > 128);
    }

    [Fact]
    public void Odd_views_repeat_their_edge_and_big_views_go_at_half_size()
    {
        Assert.Equal((1920, 1080), RemoteVideo.EncodedSize(1920, 1080, 1));
        Assert.Equal((1366, 768), RemoteVideo.EncodedSize(1366, 768, 1));
        Assert.Equal((1280, 1024), RemoteVideo.EncodedSize(1279, 1023, 1));
        Assert.Equal(1, RemoteVideo.ScaleFor(2560, 1440));
        Assert.Equal(2, RemoteVideo.ScaleFor(3840, 2160));
        Assert.Equal(2, RemoteVideo.ScaleFor(5120, 1440));   // two 1440p screens side by side
        Assert.Equal((1920, 1080), RemoteVideo.EncodedSize(3840, 2160, 2));

        // A 3×3 grey view encodes as 4×4: the last column and row are copies.
        var nv12 = Convert(3, 3, (_, _) => 0xFF808080, 1, out var w, out var h);
        Assert.Equal((4, 4), (w, h));
        Assert.All(nv12.AsSpan(0, 16).ToArray(), y => Assert.Equal(126, y));

        // Half size: each picture pixel is the average of four screen pixels (a checkerboard → mid grey).
        var half = Convert(8, 4, (x, y) => ((x + y) & 1) == 0 ? 0xFFFFFFFF : 0xFF000000, 2, out var hw, out var hh);
        Assert.Equal((4, 2), (hw, hh));
        Assert.All(half.AsSpan(0, 8).ToArray(), y => Assert.InRange(y, 125, 127));
    }

    [Fact]
    public void Changed_tiles_become_few_rectangles()
    {
        // 4×3 tiles of 64 on a 250×150 view: the right column is narrower and the bottom row shorter.
        bool[] changed =
        [
            true,  true,  false, true,
            true,  true,  false, true,
            false, false, false, true,
        ];
        var areas = RemoteVideo.Areas(changed, 4, 3, 250, 150, 64);
        Assert.Equal(
            [new RemoteVideo.Area(0, 0, 128, 128), new RemoteVideo.Area(192, 0, 58, 150)],
            areas);

        var all = Enumerable.Repeat(true, 30 * 17).ToArray();
        Assert.Equal([new RemoteVideo.Area(0, 0, 1920, 1080)], RemoteVideo.Areas(all, 30, 17, 1920, 1080, 64));
        Assert.Empty(RemoteVideo.Areas(new bool[12], 4, 3, 250, 150, 64));
    }

    [Fact]
    public void Video_messages_carry_the_frame_size_areas_and_stream()
    {
        byte[] stream = [0, 0, 0, 1, 0x67, 0x4D, 0x00, 0x33, 0, 0, 0, 1, 0x68, 0xEE, 0, 0, 1, 0x65, 0x88];
        var message = RemoteVideo.Message(7, true, 1920, 1080, [new(0, 0, 64, 64), new(128, 64, 256, 128)], stream);
        Assert.Equal(RemoteVideo.VideoMessage, message[0]);
        Assert.Equal(7u, BinaryPrimitives.ReadUInt32LittleEndian(message.AsSpan(1)));
        Assert.Equal(RemoteVideo.KeyFrameFlag, message[5]);
        Assert.Equal(1920, BinaryPrimitives.ReadUInt16LittleEndian(message.AsSpan(6)));
        Assert.Equal(1080, BinaryPrimitives.ReadUInt16LittleEndian(message.AsSpan(8)));
        Assert.Equal(2, BinaryPrimitives.ReadUInt16LittleEndian(message.AsSpan(10)));
        Assert.Equal(128, BinaryPrimitives.ReadUInt16LittleEndian(message.AsSpan(12 + 8)));
        Assert.Equal(stream, message.AsSpan(12 + 16).ToArray());

        Assert.Equal([7, 8, 5], RemoteVideo.NalTypes(stream));
        Assert.True(RemoteVideo.IsKeyFrame(stream));
        Assert.True(RemoteVideo.HasParameterSets(stream));
        Assert.Equal("avc1.4D0033", RemoteVideo.CodecName(stream));
        byte[] delta = [0, 0, 1, 0x41, 0x9A, 0x02];
        Assert.False(RemoteVideo.IsKeyFrame(delta));
        Assert.False(RemoteVideo.HasParameterSets(delta));
        Assert.Null(RemoteVideo.CodecName(delta));
    }

    private static unsafe byte[] Convert(int width, int height, Func<int, int, uint> pixel, int scale, out int encWidth, out int encHeight)
    {
        var bgrx = new uint[width * height];
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
                bgrx[y * width + x] = pixel(x, y);
        (encWidth, encHeight) = RemoteVideo.EncodedSize(width, height, scale);
        var nv12 = new byte[RemoteVideo.Nv12Bytes(encWidth, encHeight)];
        fixed (uint* p = bgrx)
            RemoteVideo.ToNv12((byte*)p, width * 4, width, height, scale, nv12, encWidth, encHeight);
        return nv12;
    }
}
