using System.IO.Compression;
using System.Text;

namespace DeviceHaven.Server.Imaging;

/// <summary>
/// Reads one file out of a Microsoft cabinet (.cab), stored or MS-ZIP compressed: enough for the driver
/// catalogs Dell and HP publish. LZX and Quantum cabinets aren't read.
/// </summary>
public static class Cab
{
    private const int Window = 32 * 1024;

    /// <summary>The bytes of <paramref name="name"/> (or of the only file, when null). Throws InvalidDataException if it can't.</summary>
    public static byte[] Extract(byte[] cab, string? name = null)
    {
        var r = new Reader(cab);
        if (r.Bytes(4) is not [(byte)'M', (byte)'S', (byte)'C', (byte)'F']) throw new InvalidDataException("Not a cabinet file.");
        r.Skip(4);
        r.U32();                 // cbCabinet
        r.Skip(4);
        var filesAt = (int)r.U32();
        r.Skip(4);
        r.Skip(2);               // version
        var folderCount = r.U16();
        var fileCount = r.U16();
        var flags = r.U16();
        r.Skip(4);               // setID, iCabinet
        int folderReserve = 0, dataReserve = 0;
        if ((flags & 4) != 0)
        {
            var headerReserve = r.U16();
            folderReserve = r.U8();
            dataReserve = r.U8();
            r.Skip(headerReserve);
        }
        if ((flags & 1) != 0) { r.Text(); r.Text(); }
        if ((flags & 2) != 0) { r.Text(); r.Text(); }

        var folders = new List<(int Start, int Blocks, int Type)>();
        for (var i = 0; i < folderCount; i++)
        {
            folders.Add(((int)r.U32(), r.U16(), r.U16()));
            r.Skip(folderReserve);
        }

        r.Seek(filesAt);
        (uint Size, uint Offset, int Folder, string Name)? wanted = null;
        for (var i = 0; i < fileCount; i++)
        {
            var size = r.U32();
            var offset = r.U32();
            var folder = r.U16();
            r.Skip(6);           // date, time, attributes
            var fileName = r.Text();
            if (name is null ? fileCount == 1 : fileName.Equals(name, StringComparison.OrdinalIgnoreCase)) wanted = (size, offset, folder, fileName);
        }
        if (wanted is not { } file || file.Folder >= folders.Count) throw new InvalidDataException(name is null ? "The cabinet holds more than one file." : $"The cabinet has no {name}.");

        var (start, blocks, type) = folders[file.Folder];
        var kind = type & 0x0F;
        if (kind is not (0 or 1)) throw new InvalidDataException("The cabinet is compressed in a way DeviceHaven can't read.");

        // The folder's whole uncompressed stream, block by block; MS-ZIP blocks share a 32 KB history.
        var needed = (long)file.Offset + file.Size;
        if (needed > 512L * 1024 * 1024) throw new InvalidDataException("The file in the cabinet is too big.");
        using var output = new MemoryStream();
        r.Seek(start);
        for (var b = 0; b < blocks && output.Length < needed; b++)
        {
            r.Skip(4);           // checksum
            var packed = r.U16();
            var plain = r.U16();
            r.Skip(dataReserve);
            var data = r.Bytes(packed);
            if (kind == 0) { output.Write(data); continue; }
            if (data.Length < 2 || data[0] != 'C' || data[1] != 'K') throw new InvalidDataException("A compressed block is damaged.");
            output.Write(Inflate(data.AsSpan(2), output, plain));
        }
        if (output.Length < needed) throw new InvalidDataException("The cabinet ends early.");
        return output.GetBuffer().AsSpan((int)file.Offset, (int)file.Size).ToArray();
    }

    /// <summary>One MS-ZIP block, given what came before it: the history goes in front as a stored deflate block.</summary>
    private static byte[] Inflate(ReadOnlySpan<byte> block, MemoryStream before, int plain)
    {
        var historyLength = (int)Math.Min(Window, before.Length);
        var history = before.GetBuffer().AsSpan((int)before.Length - historyLength, historyLength);
        var input = new byte[5 + historyLength + block.Length];
        input[0] = 0;   // not the last block, stored
        input[1] = (byte)historyLength; input[2] = (byte)(historyLength >> 8);
        input[3] = (byte)~historyLength; input[4] = (byte)(~historyLength >> 8);
        history.CopyTo(input.AsSpan(5));
        block.CopyTo(input.AsSpan(5 + historyLength));

        using var deflate = new DeflateStream(new MemoryStream(input), CompressionMode.Decompress);
        var result = new byte[historyLength + plain];
        var read = 0;
        while (read < result.Length)
        {
            int n;
            try { n = deflate.Read(result, read, result.Length - read); }
            catch (InvalidDataException) { break; }
            if (n == 0) break;
            read += n;
        }
        if (read != result.Length) throw new InvalidDataException("A compressed block is damaged.");
        return result[historyLength..];
    }

    private sealed class Reader(byte[] data)
    {
        private int _at;
        public void Seek(int at) { if (at < 0 || at > data.Length) throw new InvalidDataException("The cabinet is damaged."); _at = at; }
        public void Skip(int n) => Seek(_at + n);
        public byte[] Bytes(int n) { var at = _at; Skip(n); return data[at..(at + n)]; }
        public byte U8() => Bytes(1)[0];
        public ushort U16() => BitConverter.ToUInt16(Bytes(2));
        public uint U32() => BitConverter.ToUInt32(Bytes(4));
        public string Text()
        {
            var end = Array.IndexOf(data, (byte)0, _at);
            if (end < 0 || end - _at > 1024) throw new InvalidDataException("The cabinet is damaged.");
            var s = Encoding.UTF8.GetString(data, _at, end - _at);
            _at = end + 1;
            return s;
        }
    }
}
