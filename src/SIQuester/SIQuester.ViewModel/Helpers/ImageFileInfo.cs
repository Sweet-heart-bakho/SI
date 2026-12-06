namespace SIQuester.ViewModel.Helpers;

/// <summary>
/// Defines an image container recognized by its content (magic bytes), not by the file extension.
/// </summary>
public enum ImageContainer
{
    Unknown,
    Jpeg,
    Png,
    Gif,
    WebP,
    Bmp,
    Tiff,
    Ico,

    /// <summary>
    /// HEIF family (AVIF, HEIC).
    /// </summary>
    IsoBmff,

    JpegXl,
}

/// <summary>
/// Describes an image file by its bytes: real container, animation and EXIF orientation.
/// </summary>
/// <remarks>
/// Packages often contain files with a wrong extension (a GIF saved as .jpg and so on),
/// so the extension can't be trusted when deciding whether a picture may be re-encoded.
/// </remarks>
/// <param name="Container">Real image container.</param>
/// <param name="IsAnimated">
/// The picture has (or may have) several frames: re-encoding its first frame would destroy the animation.
/// </param>
/// <param name="ExifOrientation">EXIF orientation (1 = as stored; 2…8 = mirrored and/or rotated).</param>
public sealed record ImageFileInfo(ImageContainer Container, bool IsAnimated, int ExifOrientation)
{
    private const int TagOrientation = 0x0112;

    /// <summary>
    /// Reads image file info from its content.
    /// </summary>
    public static ImageFileInfo Read(ReadOnlySpan<byte> data)
    {
        try
        {
            if (StartsWith(data, 0xFF, 0xD8, 0xFF))
            {
                return new ImageFileInfo(ImageContainer.Jpeg, false, ReadJpegOrientation(data));
            }

            if (StartsWith(data, 0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A))
            {
                return ReadPng(data);
            }

            if (StartsWith(data, (byte)'G', (byte)'I', (byte)'F', (byte)'8'))
            {
                return new ImageFileInfo(ImageContainer.Gif, CountGifFrames(data) > 1, 1);
            }

            if (data.Length >= 12 && Ascii(data, 0, "RIFF") && Ascii(data, 8, "WEBP"))
            {
                return ReadWebP(data);
            }

            if (data.Length >= 12 && Ascii(data, 4, "ftyp"))
            {
                // AVIF / HEIC: image sequences have their own brands
                return new ImageFileInfo(ImageContainer.IsoBmff, HasSequenceBrand(data), 1);
            }

            if (StartsWith(data, 0xFF, 0x0A) || StartsWith(data, 0, 0, 0, 0x0C, (byte)'J', (byte)'X', (byte)'L', (byte)' '))
            {
                // The animation flag is deep inside a bit-packed header: don't risk it
                return new ImageFileInfo(ImageContainer.JpegXl, true, 1);
            }

            if (StartsWith(data, (byte)'I', (byte)'I', 0x2A, 0) || StartsWith(data, (byte)'M', (byte)'M', 0, 0x2A))
            {
                return new ImageFileInfo(ImageContainer.Tiff, false, ReadTiffOrientation(data));
            }

            if (StartsWith(data, (byte)'B', (byte)'M'))
            {
                return new ImageFileInfo(ImageContainer.Bmp, false, 1);
            }

            if (StartsWith(data, 0, 0, 1, 0))
            {
                return new ImageFileInfo(ImageContainer.Ico, false, 1);
            }
        }
        catch (IndexOutOfRangeException)
        {
            // Broken file: nothing reliable is known
        }
        catch (ArgumentOutOfRangeException)
        {
        }

        return new ImageFileInfo(ImageContainer.Unknown, false, 1);
    }

    private static ImageFileInfo ReadPng(ReadOnlySpan<byte> data)
    {
        var isAnimated = false;
        var orientation = 1;
        var offset = 8;

        while (offset + 8 <= data.Length)
        {
            var length = (int)Math.Min(ReadUInt32BE(data, offset), int.MaxValue);
            var type = data.Slice(offset + 4, 4);
            var body = offset + 8;

            if (body + (long)length > data.Length)
            {
                break;
            }

            if (Ascii(type, 0, "acTL") && length >= 4)
            {
                // APNG: num_frames
                isAnimated = ReadUInt32BE(data, body) > 1;
            }
            else if (Ascii(type, 0, "eXIf"))
            {
                orientation = ReadTiffOrientation(data.Slice(body, length));
            }
            else if (Ascii(type, 0, "IEND"))
            {
                break;
            }

            offset = body + length + 4; // + CRC
        }

        return new ImageFileInfo(ImageContainer.Png, isAnimated, orientation);
    }

    private static ImageFileInfo ReadWebP(ReadOnlySpan<byte> data)
    {
        var isAnimated = false;
        var orientation = 1;
        var offset = 12;

        while (offset + 8 <= data.Length)
        {
            var type = data.Slice(offset, 4);
            var length = (int)Math.Min(ReadUInt32LE(data, offset + 4), int.MaxValue);
            var body = offset + 8;

            if (body + (long)length > data.Length)
            {
                break;
            }

            if (Ascii(type, 0, "VP8X") && length >= 1)
            {
                isAnimated |= (data[body] & 0x02) != 0; // animation flag
            }
            else if (Ascii(type, 0, "ANIM") || Ascii(type, 0, "ANMF"))
            {
                isAnimated = true;
            }
            else if (Ascii(type, 0, "EXIF"))
            {
                var exif = data.Slice(body, length);
                orientation = ReadTiffOrientation(SkipExifHeader(exif));
            }

            offset = body + length + (length & 1); // chunks are padded to an even size
        }

        return new ImageFileInfo(ImageContainer.WebP, isAnimated, orientation);
    }

    private static bool HasSequenceBrand(ReadOnlySpan<byte> data)
    {
        var boxSize = (int)Math.Min(ReadUInt32BE(data, 0), data.Length);

        // major brand at 8, minor version at 12, compatible brands from 16
        for (var offset = 8; offset + 4 <= boxSize; offset += offset == 8 ? 8 : 4)
        {
            if (Ascii(data, offset, "avis") || Ascii(data, offset, "msf1") || Ascii(data, offset, "hevs"))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Counts GIF image descriptors (frames), stops at the second one.
    /// </summary>
    internal static int CountGifFrames(ReadOnlySpan<byte> data)
    {
        var offset = 13; // header + logical screen descriptor
        var flags = data[10];

        if ((flags & 0x80) != 0)
        {
            offset += 3 * (1 << ((flags & 0x07) + 1)); // global color table
        }

        var frames = 0;

        while (offset < data.Length)
        {
            switch (data[offset])
            {
                case 0x21: // extension
                    offset = SkipSubBlocks(data, offset + 2);
                    break;

                case 0x2C: // image descriptor
                    if (++frames > 1)
                    {
                        return frames;
                    }

                    var imageFlags = data[offset + 9];
                    offset += 10;

                    if ((imageFlags & 0x80) != 0)
                    {
                        offset += 3 * (1 << ((imageFlags & 0x07) + 1)); // local color table
                    }

                    offset = SkipSubBlocks(data, offset + 1); // LZW minimum code size, then data
                    break;

                default: // 0x3B trailer or garbage
                    return frames;
            }
        }

        return frames;
    }

    private static int SkipSubBlocks(ReadOnlySpan<byte> data, int offset)
    {
        while (offset < data.Length)
        {
            var size = data[offset];
            offset += 1 + size;

            if (size == 0)
            {
                break;
            }
        }

        return offset;
    }

    private static int ReadJpegOrientation(ReadOnlySpan<byte> data)
    {
        var offset = 2;

        while (offset + 4 <= data.Length)
        {
            if (data[offset] != 0xFF)
            {
                break;
            }

            var marker = data[offset + 1];

            if (marker == 0xFF)
            {
                offset++; // fill byte
                continue;
            }

            if (marker == 0xD9 || marker == 0xDA)
            {
                break; // end of image / start of scan: no more metadata
            }

            var length = (data[offset + 2] << 8) | data[offset + 3];

            if (length < 2 || offset + 2 + length > data.Length)
            {
                break;
            }

            if (marker == 0xE1)
            {
                var segment = data.Slice(offset + 4, length - 2);

                if (segment.Length > 6 && Ascii(segment, 0, "Exif"))
                {
                    return ReadTiffOrientation(segment[6..]);
                }
            }

            offset += 2 + length;
        }

        return 1;
    }

    private static ReadOnlySpan<byte> SkipExifHeader(ReadOnlySpan<byte> exif) =>
        exif.Length > 6 && Ascii(exif, 0, "Exif") ? exif[6..] : exif;

    /// <summary>
    /// Reads the orientation tag from the first IFD of TIFF-structured EXIF data.
    /// </summary>
    internal static int ReadTiffOrientation(ReadOnlySpan<byte> tiff)
    {
        if (tiff.Length < 8)
        {
            return 1;
        }

        bool bigEndian;

        if (tiff[0] == 'I' && tiff[1] == 'I')
        {
            bigEndian = false;
        }
        else if (tiff[0] == 'M' && tiff[1] == 'M')
        {
            bigEndian = true;
        }
        else
        {
            return 1;
        }

        var ifd = ReadUInt32(tiff, 4, bigEndian);

        if (ifd + 2 > tiff.Length)
        {
            return 1;
        }

        var count = ReadUInt16(tiff, (int)ifd, bigEndian);

        for (var i = 0; i < count; i++)
        {
            var entry = (int)ifd + 2 + i * 12;

            if (entry + 12 > tiff.Length)
            {
                break;
            }

            if (ReadUInt16(tiff, entry, bigEndian) == TagOrientation)
            {
                var value = ReadUInt16(tiff, entry + 8, bigEndian);
                return value is >= 1 and <= 8 ? value : 1;
            }
        }

        return 1;
    }

    private static bool StartsWith(ReadOnlySpan<byte> data, params byte[] prefix) => data.StartsWith(prefix);

    private static bool Ascii(ReadOnlySpan<byte> data, int offset, string text)
    {
        if (offset + text.Length > data.Length)
        {
            return false;
        }

        for (var i = 0; i < text.Length; i++)
        {
            if (data[offset + i] != text[i])
            {
                return false;
            }
        }

        return true;
    }

    private static uint ReadUInt32BE(ReadOnlySpan<byte> data, int offset) => ReadUInt32(data, offset, true);

    private static uint ReadUInt32LE(ReadOnlySpan<byte> data, int offset) => ReadUInt32(data, offset, false);

    private static uint ReadUInt32(ReadOnlySpan<byte> data, int offset, bool bigEndian) => bigEndian
        ? (uint)(data[offset] << 24 | data[offset + 1] << 16 | data[offset + 2] << 8 | data[offset + 3])
        : (uint)(data[offset + 3] << 24 | data[offset + 2] << 16 | data[offset + 1] << 8 | data[offset]);

    private static ushort ReadUInt16(ReadOnlySpan<byte> data, int offset, bool bigEndian) => bigEndian
        ? (ushort)(data[offset] << 8 | data[offset + 1])
        : (ushort)(data[offset + 1] << 8 | data[offset]);
}
