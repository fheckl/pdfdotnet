namespace pdfdotnet;

using System.Buffers.Binary;
using System.IO.Compression;

internal static class PngImageDecoder
{
    private static readonly byte[] Signature = { 137, 80, 78, 71, 13, 10, 26, 10 };

    public static DecodedPng Decode(byte[] data)
    {
        if (data.Length < Signature.Length || !data.AsSpan(0, Signature.Length).SequenceEqual(Signature))
            throw new InvalidDataException("Invalid PNG signature.");

        var width = 0;
        var height = 0;
        byte bitDepth = 0;
        byte colorType = 0;
        byte interlaceMethod = 0;
        byte[]? palette = null;
        byte[]? transparency = null;
        using var compressedData = new MemoryStream();

        var offset = Signature.Length;
        var hasHeader = false;
        var hasEnd = false;
        while (offset <= data.Length - 12)
        {
            var chunkLengthValue = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset, 4));
            if (chunkLengthValue > int.MaxValue)
                throw new InvalidDataException("PNG chunk is too large.");

            var chunkLength = (int)chunkLengthValue;
            if (chunkLength > data.Length - offset - 12)
                throw new InvalidDataException("PNG chunk is truncated.");

            var chunkType = data.AsSpan(offset + 4, 4);
            var chunkData = data.AsSpan(offset + 8, chunkLength);
            if (chunkType.SequenceEqual("IHDR"u8))
            {
                if (hasHeader || chunkLength != 13)
                    throw new InvalidDataException("PNG header is invalid.");

                var widthValue = BinaryPrimitives.ReadUInt32BigEndian(chunkData);
                var heightValue = BinaryPrimitives.ReadUInt32BigEndian(chunkData[4..]);
                if (widthValue == 0 || heightValue == 0 || widthValue > int.MaxValue || heightValue > int.MaxValue)
                    throw new InvalidDataException("PNG dimensions are invalid.");

                width = (int)widthValue;
                height = (int)heightValue;
                bitDepth = chunkData[8];
                colorType = chunkData[9];
                if (chunkData[10] != 0 || chunkData[11] != 0)
                    throw new NotSupportedException("PNG compression and filter methods must use the standard method.");
                interlaceMethod = chunkData[12];
                hasHeader = true;
            }
            else if (!hasHeader)
            {
                throw new InvalidDataException("PNG header must be the first chunk.");
            }
            else if (chunkType.SequenceEqual("PLTE"u8))
            {
                palette = chunkData.ToArray();
            }
            else if (chunkType.SequenceEqual("tRNS"u8))
            {
                transparency = chunkData.ToArray();
            }
            else if (chunkType.SequenceEqual("IDAT"u8))
            {
                compressedData.Write(chunkData);
            }
            else if (chunkType.SequenceEqual("IEND"u8))
            {
                hasEnd = true;
                break;
            }

            offset += chunkLength + 12;
        }

        if (!hasHeader || !hasEnd || compressedData.Length == 0)
            throw new InvalidDataException("PNG is incomplete.");
        if (interlaceMethod != 0)
            throw new NotSupportedException("Interlaced PNG images are not supported.");

        var channels = GetChannelCount(colorType, bitDepth);
        ValidateTransparency(colorType, transparency, palette);
        var bytesPerPixel = Math.Max(1, (channels * bitDepth + 7) / 8);
        int rowLength;
        int scanlineLength;
        int scanlinesLength;
        int rgbLength;
        try
        {
            rowLength = checked((width * channels * bitDepth + 7) / 8);
            scanlineLength = checked(rowLength + 1);
            scanlinesLength = checked(scanlineLength * height);
            rgbLength = checked(width * height * 3);
        }
        catch (OverflowException exception)
        {
            throw new InvalidDataException("PNG dimensions exceed supported limits.", exception);
        }

        var scanlines = new byte[scanlinesLength];
        compressedData.Position = 0;
        using (var zlib = new ZLibStream(compressedData, CompressionMode.Decompress, leaveOpen: true))
        {
            zlib.ReadExactly(scanlines);
            if (zlib.ReadByte() != -1)
                throw new InvalidDataException("PNG image data is longer than its dimensions.");
        }

        var pixels = Unfilter(scanlines, height, rowLength, scanlineLength, bytesPerPixel);
        var rgb = ConvertToRgb(pixels, width, height, rowLength, bitDepth, colorType, palette, transparency);
        if (rgb.Length != rgbLength)
            throw new InvalidDataException("PNG pixel data is invalid.");

        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true))
            zlib.Write(rgb);

        return new DecodedPng(width, height, output.ToArray());
    }

    private static int GetChannelCount(byte colorType, byte bitDepth)
    {
        var channels = colorType switch
        {
            0 => 1,
            2 => 3,
            3 => 1,
            4 => 2,
            6 => 4,
            _ => throw new NotSupportedException($"PNG color type {colorType} is not supported.")
        };

        var supportedBitDepth = colorType switch
        {
            0 => bitDepth is 1 or 2 or 4 or 8 or 16,
            2 => bitDepth is 8 or 16,
            3 => bitDepth is 1 or 2 or 4 or 8,
            4 => bitDepth is 8 or 16,
            6 => bitDepth is 8 or 16,
            _ => false
        };
        if (!supportedBitDepth)
            throw new NotSupportedException($"PNG bit depth {bitDepth} is not supported for color type {colorType}.");

        return channels;
    }

    private static void ValidateTransparency(byte colorType, byte[]? transparency, byte[]? palette)
    {
        if (colorType == 3 && (palette is null || palette.Length == 0 || palette.Length % 3 != 0))
            throw new InvalidDataException("Indexed PNG images require a valid palette.");
        if (palette is { Length: > 768 })
            throw new InvalidDataException("PNG palette is too large.");
        if (transparency is null)
            return;

        var validLength = colorType switch
        {
            0 => transparency.Length == 2,
            2 => transparency.Length == 6,
            3 => palette is not null && transparency.Length <= palette.Length / 3,
            _ => false
        };
        if (!validLength)
            throw new InvalidDataException("PNG transparency data is invalid.");
    }

    private static byte[] Unfilter(byte[] scanlines, int height, int rowLength, int scanlineLength,
        int bytesPerPixel)
    {
        var pixels = new byte[checked(rowLength * height)];
        for (var y = 0; y < height; y++)
        {
            var scanlineOffset = y * scanlineLength;
            var rowOffset = y * rowLength;
            var previousRowOffset = rowOffset - rowLength;
            var filter = scanlines[scanlineOffset];
            for (var x = 0; x < rowLength; x++)
            {
                var filteredByte = scanlines[scanlineOffset + x + 1];
                var left = x >= bytesPerPixel ? pixels[rowOffset + x - bytesPerPixel] : 0;
                var above = y > 0 ? pixels[previousRowOffset + x] : 0;
                var upperLeft = y > 0 && x >= bytesPerPixel
                    ? pixels[previousRowOffset + x - bytesPerPixel]
                    : 0;

                var predictor = filter switch
                {
                    0 => 0,
                    1 => left,
                    2 => above,
                    3 => (left + above) / 2,
                    4 => Paeth(left, above, upperLeft),
                    _ => throw new InvalidDataException($"PNG filter type {filter} is invalid.")
                };
                pixels[rowOffset + x] = unchecked((byte)(filteredByte + predictor));
            }
        }

        return pixels;
    }

    private static byte[] ConvertToRgb(byte[] pixels, int width, int height, int rowLength,
        byte bitDepth, byte colorType, byte[]? palette, byte[]? transparency)
    {
        var rgb = new byte[checked(width * height * 3)];
        ushort transparentGray = 0;
        ushort transparentRed = 0;
        ushort transparentGreen = 0;
        ushort transparentBlue = 0;
        if (colorType == 0 && transparency is not null)
            transparentGray = BinaryPrimitives.ReadUInt16BigEndian(transparency);
        else if (colorType == 2 && transparency is not null)
        {
            transparentRed = BinaryPrimitives.ReadUInt16BigEndian(transparency);
            transparentGreen = BinaryPrimitives.ReadUInt16BigEndian(transparency.AsSpan(2));
            transparentBlue = BinaryPrimitives.ReadUInt16BigEndian(transparency.AsSpan(4));
        }

        for (var y = 0; y < height; y++)
        {
            var rowOffset = y * rowLength;
            for (var x = 0; x < width; x++)
            {
                byte red;
                byte green;
                byte blue;
                var alpha = byte.MaxValue;
                switch (colorType)
                {
                    case 0:
                        {
                            var graySample = ReadSample(pixels, rowOffset, x, bitDepth);
                            red = green = blue = ScaleSample(graySample, bitDepth);
                            if (transparency is not null && graySample == transparentGray)
                                alpha = 0;
                            break;
                        }
                    case 2:
                        {
                            var sampleOffset = x * 3;
                            var redSample = ReadSample(pixels, rowOffset, sampleOffset, bitDepth);
                            var greenSample = ReadSample(pixels, rowOffset, sampleOffset + 1, bitDepth);
                            var blueSample = ReadSample(pixels, rowOffset, sampleOffset + 2, bitDepth);
                            red = ScaleSample(redSample, bitDepth);
                            green = ScaleSample(greenSample, bitDepth);
                            blue = ScaleSample(blueSample, bitDepth);
                            if (transparency is not null &&
                                redSample == transparentRed && greenSample == transparentGreen && blueSample == transparentBlue)
                                alpha = 0;
                            break;
                        }
                    case 3:
                        {
                            var paletteIndex = ReadSample(pixels, rowOffset, x, bitDepth);
                            var paletteOffset = paletteIndex * 3;
                            if (palette is null || paletteOffset + 2 >= palette.Length)
                                throw new InvalidDataException("PNG palette index is out of range.");
                            red = palette[paletteOffset];
                            green = palette[paletteOffset + 1];
                            blue = palette[paletteOffset + 2];
                            if (transparency is not null && paletteIndex < transparency.Length)
                                alpha = transparency[paletteIndex];
                            break;
                        }
                    case 4:
                        {
                            var sampleOffset = x * 2;
                            red = green = blue = ScaleSample(ReadSample(pixels, rowOffset, sampleOffset, bitDepth), bitDepth);
                            alpha = ScaleSample(ReadSample(pixels, rowOffset, sampleOffset + 1, bitDepth), bitDepth);
                            break;
                        }
                    case 6:
                        {
                            var sampleOffset = x * 4;
                            red = ScaleSample(ReadSample(pixels, rowOffset, sampleOffset, bitDepth), bitDepth);
                            green = ScaleSample(ReadSample(pixels, rowOffset, sampleOffset + 1, bitDepth), bitDepth);
                            blue = ScaleSample(ReadSample(pixels, rowOffset, sampleOffset + 2, bitDepth), bitDepth);
                            alpha = ScaleSample(ReadSample(pixels, rowOffset, sampleOffset + 3, bitDepth), bitDepth);
                            break;
                        }
                    default:
                        throw new InvalidDataException("PNG color type is invalid.");
                }

                var outputOffset = (y * width + x) * 3;
                rgb[outputOffset] = CompositeOnWhite(red, alpha);
                rgb[outputOffset + 1] = CompositeOnWhite(green, alpha);
                rgb[outputOffset + 2] = CompositeOnWhite(blue, alpha);
            }
        }

        return rgb;
    }

    private static ushort ReadSample(byte[] pixels, int rowOffset, int sampleIndex, byte bitDepth)
    {
        if (bitDepth == 16)
        {
            var byteOffset = rowOffset + sampleIndex * 2;
            return BinaryPrimitives.ReadUInt16BigEndian(pixels.AsSpan(byteOffset, 2));
        }
        if (bitDepth == 8)
            return pixels[rowOffset + sampleIndex];

        var bitOffset = sampleIndex * bitDepth;
        var shift = 8 - bitDepth - bitOffset % 8;
        return (ushort)((pixels[rowOffset + bitOffset / 8] >> shift) & ((1 << bitDepth) - 1));
    }

    private static byte ScaleSample(ushort sample, byte bitDepth)
    {
        var maximum = bitDepth == 16 ? ushort.MaxValue : (1 << bitDepth) - 1;
        return (byte)((sample * 255 + maximum / 2) / maximum);
    }

    private static byte CompositeOnWhite(byte color, byte alpha) =>
        (byte)((color * alpha + 255 * (byte.MaxValue - alpha) + 127) / 255);

    private static int Paeth(int left, int above, int upperLeft)
    {
        var estimate = left + above - upperLeft;
        var leftDistance = Math.Abs(estimate - left);
        var aboveDistance = Math.Abs(estimate - above);
        var upperLeftDistance = Math.Abs(estimate - upperLeft);
        if (leftDistance <= aboveDistance && leftDistance <= upperLeftDistance)
            return left;
        return aboveDistance <= upperLeftDistance ? above : upperLeft;
    }
}

internal sealed record DecodedPng(int Width, int Height, byte[] CompressedRgbData);
