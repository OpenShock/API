using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace OpenShock.API.IntegrationTests.Helpers;

/// <summary>Images to upload, made here so that no binary files sit in the repository.</summary>
public static class TestImages
{
    /// <summary>A valid PNG of one color.</summary>
    public static byte[] Png(int width, int height)
    {
        // Every row: filter type 0 (none), then an RGB triple per pixel.
        var row = new byte[1 + width * 3];
        for (var x = 0; x < width; x++)
        {
            row[1 + x * 3] = 0xE1;
            row[2 + x * 3] = 0x4D;
            row[3 + x * 3] = 0x2A;
        }

        using var pixels = new MemoryStream();
        using (var zlib = new ZLibStream(pixels, CompressionLevel.Fastest, leaveOpen: true))
        {
            for (var y = 0; y < height; y++) zlib.Write(row);
        }

        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(0), width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = 8; // bits per channel
        header[9] = 2; // color type: RGB

        using var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        WriteChunk(png, "IHDR", header);
        WriteChunk(png, "IDAT", pixels.ToArray());
        WriteChunk(png, "IEND", []);
        return png.ToArray();
    }

    /// <summary>A valid animated PNG of 2x2 pixels, whose frames alternate between two colors.</summary>
    public static byte[] AnimatedPng(int frames)
    {
        const int size = 2;

        static byte[] Pixels(int frame)
        {
            using var pixels = new MemoryStream();
            using (var zlib = new ZLibStream(pixels, CompressionLevel.Fastest, leaveOpen: true))
            {
                // Two rows: filter type 0 (none), then an RGB triple per pixel
                ReadOnlySpan<byte> row = frame % 2 == 0
                    ? [0x00, 0xE1, 0x4D, 0x2A, 0xE1, 0x4D, 0x2A]
                    : [0x00, 0x2A, 0x4D, 0xE1, 0x2A, 0x4D, 0xE1];
                for (var y = 0; y < size; y++) zlib.Write(row);
            }

            return pixels.ToArray();
        }

        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(0), size);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), size);
        header[8] = 8; // bits per channel
        header[9] = 2; // color type: RGB

        // How many frames there are, and that they repeat forever
        var animationControl = new byte[8];
        BinaryPrimitives.WriteInt32BigEndian(animationControl.AsSpan(0), frames);

        using var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        WriteChunk(png, "IHDR", header);
        WriteChunk(png, "acTL", animationControl);

        // Frame controls and the data of every frame but the first share one sequence
        var sequence = 0;
        for (var frame = 0; frame < frames; frame++)
        {
            var frameControl = new byte[26];
            BinaryPrimitives.WriteInt32BigEndian(frameControl.AsSpan(0), sequence++);
            BinaryPrimitives.WriteInt32BigEndian(frameControl.AsSpan(4), size);
            BinaryPrimitives.WriteInt32BigEndian(frameControl.AsSpan(8), size);
            // At 0,0, shown for 1/10 of a second, nothing disposed or blended
            BinaryPrimitives.WriteInt16BigEndian(frameControl.AsSpan(20), 1);
            BinaryPrimitives.WriteInt16BigEndian(frameControl.AsSpan(22), 10);
            WriteChunk(png, "fcTL", frameControl);

            if (frame == 0)
            {
                WriteChunk(png, "IDAT", Pixels(frame));
                continue;
            }

            var pixels = Pixels(frame);
            var frameData = new byte[4 + pixels.Length];
            BinaryPrimitives.WriteInt32BigEndian(frameData.AsSpan(0), sequence++);
            pixels.CopyTo(frameData, 4);
            WriteChunk(png, "fdAT", frameData);
        }

        WriteChunk(png, "IEND", []);
        return png.ToArray();
    }

    /// <summary>A valid GIF of 2x2 pixels, whose frames alternate between two colors.</summary>
    public static byte[] AnimatedGif(int frames)
    {
        using var gif = new MemoryStream();
        gif.Write("GIF89a"u8);
        // Logical screen: 2x2, a global color table of two colors, background color 0, no aspect ratio
        gif.Write([0x02, 0x00, 0x02, 0x00, 0x80, 0x00, 0x00]);
        gif.Write([0xE1, 0x4D, 0x2A, 0x2A, 0x4D, 0xE1]);

        for (var frame = 0; frame < frames; frame++)
        {
            // Graphic control extension: no disposal, a delay of 10 hundredths of a second, no transparency
            gif.Write([0x21, 0xF9, 0x04, 0x00, 0x0A, 0x00, 0x00, 0x00]);
            // Image descriptor: at 0,0, 2x2, no local color table
            gif.Write([0x2C, 0x00, 0x00, 0x00, 0x00, 0x02, 0x00, 0x02, 0x00, 0x00]);
            // The four pixels, LZW-compressed with a minimum code size of 2: the codes clear, color, color,
            // color (3 bits each), color, end (4 bits each), in one sub-block of 3 bytes.
            gif.Write(frame % 2 == 0
                ? [0x02, 0x03, 0x04, 0x00, 0x05, 0x00]
                : [0x02, 0x03, 0x4C, 0x12, 0x05, 0x00]);
        }

        gif.WriteByte(0x3B);
        return gif.ToArray();
    }

    private static void WriteChunk(Stream png, string type, byte[] data)
    {
        Span<byte> number = stackalloc byte[4];

        BinaryPrimitives.WriteInt32BigEndian(number, data.Length);
        png.Write(number);

        var typeBytes = Encoding.ASCII.GetBytes(type);
        png.Write(typeBytes);
        png.Write(data);

        BinaryPrimitives.WriteUInt32BigEndian(number, Crc32(typeBytes, data));
        png.Write(number);
    }

    private static uint Crc32(params byte[][] parts)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var part in parts)
        {
            foreach (var value in part)
            {
                crc ^= value;
                for (var bit = 0; bit < 8; bit++)
                {
                    crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
                }
            }
        }

        return ~crc;
    }
}
