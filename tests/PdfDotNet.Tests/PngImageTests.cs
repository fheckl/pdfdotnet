using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using pdfdotnet;

namespace PdfDotNet.Tests;

public class PngImageTests
{
    [Test]
    public async Task FromBytes_DecodesRgbaPngToRgbPixels()
    {
        var image = PdfImage.FromBytes("rgba", CreateRgbaPng(32, 64, 96, 128));

        await Assert.That(image.Width).IsEqualTo(1);
        await Assert.That(image.Height).IsEqualTo(1);
        await Assert.That(image.ColorSpace).IsEqualTo("/DeviceRGB");
        await Assert.That(image.Filter).IsEqualTo("/FlateDecode");

        using var compressed = new MemoryStream(image.Data);
        using var zlib = new ZLibStream(compressed, CompressionMode.Decompress);
        using var decoded = new MemoryStream();
        zlib.CopyTo(decoded);
        var pixels = decoded.ToArray();

        await Assert.That(pixels.Length).IsEqualTo(3);
        await Assert.That(pixels[0]).IsEqualTo((byte)143);
        await Assert.That(pixels[1]).IsEqualTo((byte)159);
        await Assert.That(pixels[2]).IsEqualTo((byte)175);
    }

    private static byte[] CreateRgbaPng(byte red, byte green, byte blue, byte alpha)
    {
        using var png = new MemoryStream();
        png.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });

        var header = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(header, 1);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), 1);
        header[8] = 8;
        header[9] = 6;
        WriteChunk(png, "IHDR", header);

        using var imageData = new MemoryStream();
        using (var zlib = new ZLibStream(imageData, CompressionLevel.Optimal, leaveOpen: true))
            zlib.Write(new byte[] { 0, red, green, blue, alpha });
        WriteChunk(png, "IDAT", imageData.ToArray());
        WriteChunk(png, "IEND", Array.Empty<byte>());

        return png.ToArray();
    }

    private static void WriteChunk(Stream stream, string type, byte[] data)
    {
        var typeBytes = Encoding.ASCII.GetBytes(type);
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(length, (uint)data.Length);
        stream.Write(length);
        stream.Write(typeBytes);
        stream.Write(data);

        var crcData = new byte[typeBytes.Length + data.Length];
        typeBytes.CopyTo(crcData, 0);
        data.CopyTo(crcData, typeBytes.Length);
        Span<byte> crc = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crc, CalculateCrc32(crcData));
        stream.Write(crc);
    }

    private static uint CalculateCrc32(byte[] data)
    {
        var crc = uint.MaxValue;
        foreach (var value in data)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
        }

        return ~crc;
    }
}
