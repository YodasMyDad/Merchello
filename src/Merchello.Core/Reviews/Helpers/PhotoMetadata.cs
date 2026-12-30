using System.Buffers.Binary;
using System.Text;

namespace Merchello.Core.Reviews.Helpers;

/// <summary>
/// Takes the hidden data out of a photo: where and when it was taken, the camera, small copies of it, and everything else
/// that is not the picture. The picture itself stays as it is, so it loses no quality. Only its colour profile and how it has
/// to be turned are kept, because a browser needs them to show it correctly.
/// </summary>
internal static class PhotoMetadata
{
    private const ushort OrientationTag = 0x0112;

    private static readonly HashSet<string> PngPictureChunks =
    [
        "IHDR", "PLTE", "IDAT", "IEND", "tRNS", "acTL", "fcTL", "fdAT",
        "cHRM", "gAMA", "iCCP", "sBIT", "sRGB", "cICP", "mDCV", "cLLI", "bKGD", "pHYs"
    ];

    private static readonly HashSet<string> WebPPictureChunks = ["VP8 ", "VP8L", "VP8X", "ALPH", "ANIM", "ANMF", "ICCP"];

    /// <param name="photo">The file.</param>
    /// <param name="extension">What kind of file it is, for example <c>.jpg</c>.</param>
    /// <returns>The file without hidden data, or null when there is no picture in it.</returns>
    public static byte[]? Remove(byte[] photo, string extension) => extension.ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => RemoveFromJpeg(photo),
        ".png" => RemoveFromPng(photo),
        ".webp" => RemoveFromWebP(photo),
        _ => null
    };

    private static byte[]? RemoveFromJpeg(ReadOnlySpan<byte> photo)
    {
        if (photo.Length < 2)
        {
            return null;
        }

        using var clean = new MemoryStream(photo.Length);
        clean.Write(photo[..2]);
        var position = 2;
        var hasPicture = false;
        var orientation = 0;
        while (position + 4 <= photo.Length)
        {
            // Browsers skip what stands between two segments, and markers without content.
            var marker = photo[position + 1];
            if (photo[position] != 0xFF || marker == 0xFF)
            {
                position++;
                continue;
            }

            if (marker == 0xD9 || (marker == 0xD8 && hasPicture))
            {
                break;
            }

            if (marker is 0x00 or 0x01 or (>= 0xD0 and <= 0xD8))
            {
                position += 2;
                continue;
            }

            var length = 2 + BinaryPrimitives.ReadUInt16BigEndian(photo[(position + 2)..]);
            if (length < 4 || length > photo.Length - position)
            {
                break;
            }

            var segment = photo.Slice(position, length);
            position += length;
            if (marker == 0xDA)
            {
                // The picture follows, until a marker that is not a part of it.
                var end = position;
                while (end < photo.Length && !(photo[end] == 0xFF && end + 1 < photo.Length && photo[end + 1] is not (0x00 or 0xFF or (>= 0xD0 and <= 0xD7))))
                {
                    end++;
                }

                clean.Write(segment);
                clean.Write(photo[position..end]);
                position = end;
                hasPicture = true;
            }
            else if (marker == 0xE1 && orientation == 0 && segment[4..].StartsWith("Exif\0\0"u8))
            {
                orientation = ReadOrientation(segment[10..]);
                if (orientation > 1)
                {
                    clean.Write([0xFF, 0xE1, 0x00, 0x22, .. "Exif\0\0"u8, .. CreateExif(orientation)]);
                }
            }
            else if (marker == 0xE0 && length >= 16 && segment[4..].StartsWith("JFIF\0"u8))
            {
                // Without the small copy of the picture that can stand at its end.
                clean.Write([0xFF, 0xE0, 0x00, 0x10, .. segment[4..16], 0, 0]);
            }
            else if (IsPartOfJpeg(marker, segment[4..]))
            {
                clean.Write(segment);
            }
        }

        clean.Write([0xFF, 0xD9]);
        return hasPicture ? clean.ToArray() : null;
    }

    private static bool IsPartOfJpeg(byte marker, ReadOnlySpan<byte> content) => marker switch
    {
        >= 0xC0 and < 0xE0 => true,
        0xE2 => content.StartsWith("ICC_PROFILE\0"u8),
        0xEE => content.StartsWith("Adobe"u8),
        _ => false
    };

    private static byte[]? RemoveFromPng(ReadOnlySpan<byte> photo)
    {
        const int signatureLength = 8;
        const int chunkOverhead = 12;
        if (photo.Length < signatureLength)
        {
            return null;
        }

        using var clean = new MemoryStream(photo.Length);
        clean.Write(photo[..signatureLength]);
        var position = signatureLength;
        var hasPicture = false;
        while (position + chunkOverhead <= photo.Length)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(photo[position..]);
            if (length > photo.Length - position - chunkOverhead)
            {
                break;
            }

            var chunk = photo.Slice(position, (int)length + chunkOverhead);
            position += chunk.Length;
            var type = Encoding.ASCII.GetString(chunk.Slice(4, 4));
            if (type == "eXIf")
            {
                var orientation = ReadOrientation(chunk[8..^4]);
                if (orientation > 1)
                {
                    WritePngChunk(clean, [.. "eXIf"u8, .. CreateExif(orientation)]);
                }
            }
            else if (PngPictureChunks.Contains(type))
            {
                clean.Write(chunk);
            }

            hasPicture |= type == "IDAT";
            if (type == "IEND")
            {
                break;
            }
        }

        return hasPicture ? clean.ToArray() : null;
    }

    private static void WritePngChunk(MemoryStream clean, ReadOnlySpan<byte> typeAndContent)
    {
        var crc = uint.MaxValue;
        foreach (var value in typeAndContent)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) == 0 ? crc >> 1 : (crc >> 1) ^ 0xEDB88320;
            }
        }

        Span<byte> number = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(number, typeAndContent.Length - 4);
        clean.Write(number);
        clean.Write(typeAndContent);
        BinaryPrimitives.WriteUInt32BigEndian(number, ~crc);
        clean.Write(number);
    }

    private static byte[]? RemoveFromWebP(ReadOnlySpan<byte> photo)
    {
        const int headerLength = 12;
        const int chunkHeaderLength = 8;
        const byte exifAndXmpFlags = 0x0C;
        const byte exifFlag = 0x08;
        if (photo.Length < headerLength)
        {
            return null;
        }

        // Anything after the length that the file gives itself is not a part of the picture.
        photo = photo[..(int)Math.Clamp(chunkHeaderLength + (long)BinaryPrimitives.ReadUInt32LittleEndian(photo[4..]), headerLength, photo.Length)];

        using var clean = new MemoryStream(photo.Length);
        clean.Write(photo[..headerLength]);
        var position = headerLength;
        var hasPicture = false;
        var orientation = 0;
        int? flags = null;
        while (position + chunkHeaderLength <= photo.Length)
        {
            var length = BinaryPrimitives.ReadUInt32LittleEndian(photo[(position + 4)..]);
            if (length > photo.Length - position - chunkHeaderLength)
            {
                break;
            }

            var chunk = photo.Slice(position, (int)length + chunkHeaderLength);
            position += chunk.Length + (chunk.Length & 1);
            var type = Encoding.ASCII.GetString(chunk[..4]);
            if (type == "EXIF")
            {
                var exif = chunk[chunkHeaderLength..];
                orientation = ReadOrientation(exif.StartsWith("Exif\0\0"u8) ? exif[6..] : exif);
            }
            else if (WebPPictureChunks.Contains(type))
            {
                if (type == "VP8X" && length > 0)
                {
                    flags = (int)clean.Length + chunkHeaderLength;
                }

                clean.Write(chunk);
                if ((chunk.Length & 1) == 1)
                {
                    clean.WriteByte(0);
                }
            }

            hasPicture |= type is "VP8 " or "VP8L" or "ANMF";
        }

        if (!hasPicture)
        {
            return null;
        }

        var isTurned = orientation > 1 && flags.HasValue;
        if (isTurned)
        {
            var exif = CreateExif(orientation);
            clean.Write([.. "EXIF"u8, (byte)exif.Length, 0, 0, 0, .. exif]);
        }

        var result = clean.ToArray();
        if (flags is { } index)
        {
            result[index] = (byte)((result[index] & ~exifAndXmpFlags) | (isTurned ? exifFlag : 0));
        }

        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(4), result.Length - chunkHeaderLength);
        return result;
    }

    /// <returns>How the picture has to be turned (1 to 8, where 1 is not at all), or 0 when the data does not say it.</returns>
    private static int ReadOrientation(ReadOnlySpan<byte> exif)
    {
        const int entryLength = 12;
        if (exif.Length < 8)
        {
            return 0;
        }

        var isLittleEndian = exif[0] == (byte)'I';
        var start = isLittleEndian ? BinaryPrimitives.ReadUInt32LittleEndian(exif[4..]) : BinaryPrimitives.ReadUInt32BigEndian(exif[4..]);
        if (start > exif.Length - 2)
        {
            return 0;
        }

        var entries = exif[((int)start + 2)..];
        for (var remaining = ReadUInt16(exif[(int)start..], isLittleEndian); remaining > 0 && entries.Length >= entryLength; remaining--)
        {
            if (ReadUInt16(entries, isLittleEndian) == OrientationTag)
            {
                var orientation = ReadUInt16(entries[8..], isLittleEndian);
                return orientation is >= 1 and <= 8 ? orientation : 0;
            }

            entries = entries[entryLength..];
        }

        return 0;
    }

    private static ushort ReadUInt16(ReadOnlySpan<byte> data, bool isLittleEndian) =>
        isLittleEndian ? BinaryPrimitives.ReadUInt16LittleEndian(data) : BinaryPrimitives.ReadUInt16BigEndian(data);

    /// <summary>
    /// The smallest data that says how the picture has to be turned, and nothing else.
    /// </summary>
    private static byte[] CreateExif(int orientation) =>
    [
        (byte)'M', (byte)'M', 0, 42, 0, 0, 0, 8,
        0, 1,
        0x01, 0x12, 0, 3, 0, 0, 0, 1, 0, (byte)orientation, 0, 0,
        0, 0, 0, 0
    ];
}
