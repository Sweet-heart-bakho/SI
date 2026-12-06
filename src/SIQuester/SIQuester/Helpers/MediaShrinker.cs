using SIPackages;
using SIQuester.Model;
using SIQuester.ViewModel.Helpers;
using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SIQuester.Helpers;

/// <summary>
/// Makes pictures fit the SIGame size limit (1 MB) with the built-in WPF (WIC) codecs. Audio and video are not compressed.
/// </summary>
internal static class MediaShrinker
{
    /// <summary>
    /// Frame the picture is fitted into. Pictures are shown in the game window, so pixels beyond Full HD
    /// (in either direction) only take bytes that could go to quality.
    /// </summary>
    private const int MaxWidth = 1920;

    private const int MaxHeight = 1080;

    /// <summary>
    /// The picture is never made smaller than this (long side). If it does not fit even then, the original
    /// file is kept, and the user decides what to do.
    /// </summary>
    private const int MinLongSide = 800;

    /// <summary>
    /// Downscale step when no encoding fits at the current size.
    /// </summary>
    private const double ScaleStep = 0.85;

    /// <summary>
    /// JPEG quality range for photos. Below the minimum, artifacts become visible, so the picture is downscaled instead.
    /// </summary>
    private const int MinPhotoJpegQuality = 70;

    /// <summary>
    /// Minimum JPEG quality for graphics (text, screenshots, diagrams): WPF always uses 4:2:0 chroma subsampling,
    /// so lower qualities blur colored text and thin lines.
    /// </summary>
    private const int MinGraphicsJpegQuality = 85;

    private const int MaxJpegQuality = 92;

    /// <summary>
    /// A picture with no more unique colors than this is treated as graphics, not a photo.
    /// </summary>
    private const int GraphicsColorLimit = 4096;

    /// <summary>
    /// Pictures whose every pixel has at least this alpha are treated as opaque (flattened onto black).
    /// </summary>
    private const byte NearlyOpaqueAlpha = 250;

    /// <summary>
    /// Maximum average color error (0…255 per channel) for a 256-color palette version to be accepted.
    /// </summary>
    private const double MaxPaletteColorError = 2.5;

    /// <summary>
    /// Returns a compressed copy that fits <paramref name="maxBytes" />, or null when it can't be done
    /// (or isn't needed): then the original file must be used.
    /// </summary>
    public static string? Shrink(string path, string collectionName, long maxBytes) => collectionName switch
    {
        CollectionNames.ImagesStorageName => ShrinkImage(path, maxBytes),
        _ => null
    };

    // ----- Pictures -----

    /// <summary>
    /// Re-encodes the picture so that it fits the limit with the best possible quality:
    /// lossless PNG or a 256-color palette PNG for graphics, JPEG with the highest fitting quality for photos;
    /// the picture is downscaled only when nothing fits at the current size.
    /// Animated pictures and pictures that already fit are left as is.
    /// </summary>
    private static string? ShrinkImage(string path, long maxBytes)
    {
        byte[] original;

        try
        {
            // FileStream-based reading: no Uri parsing of paths with '#', '%' and so on
            original = File.ReadAllBytes(path);
        }
        catch
        {
            return null;
        }

        if (original.LongLength <= maxBytes)
        {
            return null; // Fits already: re-encoding could only lose quality
        }

        // The real format, not the extension: GIF saved as .jpg, APNG, animated WebP etc.
        var info = ImageFileInfo.Read(original);

        if (info.IsAnimated)
        {
            return null; // Re-encoding one frame would destroy the animation
        }

        try
        {
            using var stream = new MemoryStream(original, false);

            // IgnoreColorProfile: pixels stay in the original color space, and its ICC profile is written
            // to the new file (see Encode), so no color conversion happens at all.
            // CacheOption.None: the picture is decoded on demand and scaled down on the fly,
            // so a full-size copy of a huge photo is never kept in memory
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);

            if (decoder.Frames.Count == 0 || decoder.Frames.Count > 1 && decoder is GifBitmapDecoder)
            {
                return null; // no picture / animation that the header check did not see
            }

            var frame = PickMainFrame(decoder.Frames);
            var colorContexts = GetColorContexts(frame);

            // Windows metadata has EXIF only for JPEG / TIFF; other decoders throw on the query
            var orientation = info.ExifOrientation != 1 || info.Container is not (ImageContainer.Jpeg or ImageContainer.Tiff)
                ? info.ExifOrientation
                : ReadExifOrientation(frame);
            var source = ApplyExifOrientation(frame, orientation);

            // A lossless original (screenshot, drawing) is worth trying as lossless PNG first
            var isLosslessSource = info.Container is ImageContainer.Png or ImageContainer.Bmp or ImageContainer.Gif or ImageContainer.Tiff;

            var result = Compress(source, maxBytes, isLosslessSource, colorContexts);

            if (result == null)
            {
                return null;
            }

            var output = CreateOutputPath(result.Value.Extension);
            File.WriteAllBytes(output, result.Value.Data);
            return output;
        }
        catch
        {
            return null; // format not supported by Windows codecs or a broken file
        }
    }

    private static (byte[] Data, string Extension)? Compress(
        BitmapSource source,
        long maxBytes,
        bool isLosslessSource,
        ReadOnlyCollection<ColorContext>? colorContexts)
    {
        var width = source.PixelWidth;
        var height = source.PixelHeight;

        // Fit into the screen frame (a vertical photo gets 1080 px in height, not 1920)
        var scale = Math.Min(1.0, Math.Min((double)MaxWidth / width, (double)MaxHeight / height));
        var minScale = Math.Min(scale, (double)MinLongSide / Math.Max(width, height));

        var image = Render(source, scale);

        // The picture is analyzed once, at screen size (not at its original size: less memory)
        var minAlpha = image.GetMinAlpha();

        // Almost opaque (alpha 250…254, e.g. a photo exported with an alpha channel): flatten it onto black.
        // The difference is invisible, there is no fringe, and the picture can be a full-size JPEG
        var flatten = minAlpha is >= NearlyOpaqueAlpha and < 255;
        var hasTransparency = minAlpha < NearlyOpaqueAlpha;

        if (flatten)
        {
            image.Flatten();
        }
        var colorCount = image.CountColors(GraphicsColorLimit + 1);
        var isGraphics = colorCount <= GraphicsColorLimit;

        while (true)
        {
            var data = hasTransparency
                ? EncodeWithTransparency(image, maxBytes, colorContexts)
                : EncodeOpaque(image, maxBytes, isGraphics, isLosslessSource, colorContexts);

            if (data != null)
            {
                return data;
            }

            if (scale <= minScale + 1e-6)
            {
                return null; // Would become too small: keep the original
            }

            scale = Math.Max(minScale, scale * ScaleStep);
            image = Render(source, scale);

            if (flatten)
            {
                image.Flatten();
            }
        }
    }

    /// <summary>
    /// PNG keeps the transparency: full color first, then a 256-color palette (several times smaller).
    /// </summary>
    private static (byte[], string)? EncodeWithTransparency(Pixels image, long maxBytes, ReadOnlyCollection<ColorContext>? colorContexts)
    {
        var png = Encode(() => new PngBitmapEncoder(), image.ToBitmap(), colorContexts);

        if (png.Length <= maxBytes)
        {
            return (png, ".png");
        }

        var palette = EncodePalettePng(image, colorContexts);

        return palette != null && palette.Length <= maxBytes ? (palette, ".png") : null;
    }

    /// <summary>
    /// Graphics and lossless originals: lossless PNG first. Graphics: then a 256-color palette PNG if it looks the same.
    /// Then JPEG.
    /// </summary>
    /// <remarks>
    /// Screenshots get tens of thousands of colors from antialiased text, so they are not "graphics" by the color count,
    /// but a PNG original still often fits as lossless PNG at screen size.
    /// </remarks>
    private static (byte[], string)? EncodeOpaque(
        Pixels image,
        long maxBytes,
        bool isGraphics,
        bool isLosslessSource,
        ReadOnlyCollection<ColorContext>? colorContexts)
    {
        var bitmap = image.ToBitmap();
        var opaque = new FormatConvertedBitmap(bitmap, PixelFormats.Bgr24, null, 0);

        if (isGraphics || isLosslessSource)
        {
            var png = Encode(() => new PngBitmapEncoder(), opaque, colorContexts);

            if (png.Length <= maxBytes)
            {
                return (png, ".png");
            }
        }

        if (isGraphics)
        {
            var palette = EncodePalettePng(image, colorContexts);

            if (palette != null && palette.Length <= maxBytes)
            {
                return (palette, ".png");
            }
        }

        var jpeg = EncodeBestJpeg(opaque, maxBytes, isGraphics ? MinGraphicsJpegQuality : MinPhotoJpegQuality, colorContexts);

        return jpeg != null ? (jpeg, ".jpg") : null;
    }

    /// <summary>
    /// Finds the highest JPEG quality at which the picture fits <paramref name="maxBytes" /> (binary search,
    /// about five encodings).
    /// </summary>
    /// <returns>Encoded picture or null when it does not fit even at <paramref name="minQuality" />.</returns>
    private static byte[]? EncodeBestJpeg(BitmapSource frame, long maxBytes, int minQuality, ReadOnlyCollection<ColorContext>? colorContexts)
    {
        // One encoding is enough to see that this size needs downscaling
        var best = EncodeJpeg(frame, minQuality, colorContexts);

        if (best.Length > maxBytes)
        {
            return null;
        }

        int low = minQuality, high = MaxJpegQuality; // low always fits

        while (low < high)
        {
            var quality = (low + high + 1) / 2;
            var data = EncodeJpeg(frame, quality, colorContexts);

            if (data.Length <= maxBytes)
            {
                low = quality;
                best = data;
            }
            else
            {
                high = quality - 1;
            }
        }

        return best;
    }

    private static byte[] EncodeJpeg(BitmapSource frame, int quality, ReadOnlyCollection<ColorContext>? colorContexts) =>
        Encode(() => new JpegBitmapEncoder { QualityLevel = quality }, frame, colorContexts);

    /// <summary>
    /// 8-bit palette PNG (up to 256 colors, with transparency). Exact when the picture has no more than 256 colors;
    /// otherwise WIC builds an adaptive palette, and the result is accepted only if it looks the same.
    /// </summary>
    /// <returns>Encoded picture or null when the palette version differs noticeably.</returns>
    private static byte[]? EncodePalettePng(Pixels image, ReadOnlyCollection<ColorContext>? colorContexts)
    {
        var bitmap = image.ToBitmap();
        var exactColors = image.GetColors(256);

        var palette = exactColors != null
            ? new BitmapPalette(exactColors)
            : new BitmapPalette(bitmap, 256);

        var indexed = new FormatConvertedBitmap(bitmap, PixelFormats.Indexed8, palette, 0);

        // Some WIC versions build an opaque palette or dither too much: compare with the original
        var check = Pixels.From(indexed);

        if (!image.LooksLike(check, MaxPaletteColorError))
        {
            return null;
        }

        return Encode(() => new PngBitmapEncoder(), indexed, colorContexts);
    }

    /// <summary>
    /// The largest frame: for .ico and multi-page .tiff the first frame may be a tiny icon.
    /// </summary>
    private static BitmapFrame PickMainFrame(ReadOnlyCollection<BitmapFrame> frames)
    {
        var best = frames[0];

        foreach (var frame in frames)
        {
            if ((long)frame.PixelWidth * frame.PixelHeight > (long)best.PixelWidth * best.PixelHeight)
            {
                best = frame;
            }
        }

        return best;
    }

    private static ReadOnlyCollection<ColorContext>? GetColorContexts(BitmapFrame frame)
    {
        // The new file is always RGB: a CMYK or gray profile would describe other pixels
        var format = frame.Format;

        if (format == PixelFormats.Cmyk32
            || format == PixelFormats.Gray2 || format == PixelFormats.Gray4 || format == PixelFormats.Gray8
            || format == PixelFormats.Gray16 || format == PixelFormats.Gray32Float || format == PixelFormats.BlackWhite)
        {
            return null;
        }

        try
        {
            return frame.ColorContexts is { Count: > 0 } contexts ? contexts : null;
        }
        catch
        {
            return null; // Broken profile: write the picture without it
        }
    }

    /// <summary>
    /// EXIF orientation through Windows metadata (fallback when the file bytes have none).
    /// </summary>
    private static int ReadExifOrientation(BitmapFrame frame)
    {
        try
        {
            if (frame.Metadata is BitmapMetadata metadata && metadata.GetQuery("System.Photo.Orientation") is ushort value)
            {
                return value;
            }
        }
        catch
        {
            // No readable metadata
        }

        return 1;
    }

    /// <summary>
    /// Turns the picture so that it looks the way the EXIF orientation says it should
    /// (the new file has no EXIF, so the pixels themselves are turned).
    /// </summary>
    private static BitmapSource ApplyExifOrientation(BitmapSource source, int orientation)
    {
        Transform? transform = orientation switch
        {
            2 => new ScaleTransform(-1, 1), // mirrored
            3 => new RotateTransform(180),
            4 => new ScaleTransform(1, -1), // mirrored upside down
            5 => new TransformGroup { Children = { new RotateTransform(90), new ScaleTransform(-1, 1) } },
            6 => new RotateTransform(90),
            7 => new TransformGroup { Children = { new RotateTransform(90), new ScaleTransform(1, -1) } },
            8 => new RotateTransform(270),
            _ => null,
        };

        return transform == null ? source : new TransformedBitmap(source, transform);
    }

    private static Pixels Render(BitmapSource source, double scale)
    {
        BitmapSource scaled = scale < 0.999
            ? new TransformedBitmap(source, new ScaleTransform(scale, scale))
            : source;

        return Pixels.From(scaled);
    }

    /// <summary>
    /// Encodes the picture and keeps its ICC color profile, so colors of P3 / Adobe RGB photos don't fade.
    /// </summary>
    private static byte[] Encode(Func<BitmapEncoder> createEncoder, BitmapSource frame, ReadOnlyCollection<ColorContext>? colorContexts)
    {
        if (colorContexts != null)
        {
            try
            {
                return EncodeFrame(createEncoder(), BitmapFrame.Create(frame, null, null, colorContexts));
            }
            catch
            {
                // The encoder can't store this profile: write without it
            }
        }

        return EncodeFrame(createEncoder(), BitmapFrame.Create(frame));
    }

    private static byte[] EncodeFrame(BitmapEncoder encoder, BitmapFrame frame)
    {
        encoder.Frames.Add(frame);
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    /// <summary>
    /// Creates a file in the SIQuester temporary media folder (deleted when SIQuester closes).
    /// The file can't be deleted earlier: the package keeps it open until it is saved, and undo needs it.
    /// </summary>
    private static string CreateOutputPath(string extension)
    {
        var dir = Path.Combine(Path.GetTempPath(), AppSettings.ProductName, AppSettings.MediaFolderName);
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, Guid.NewGuid().ToString("N") + extension);
    }

    /// <summary>
    /// BGRA pixels of a picture at screen size.
    /// </summary>
    private sealed class Pixels
    {
        private readonly int _width;
        private readonly int _height;
        private readonly byte[] _data;

        private Pixels(int width, int height, byte[] data)
        {
            _width = width;
            _height = height;
            _data = data;
        }

        public static Pixels From(BitmapSource source)
        {
            var bgra = source.Format == PixelFormats.Bgra32 ? source : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
            var stride = bgra.PixelWidth * 4;
            var data = new byte[stride * bgra.PixelHeight];
            bgra.CopyPixels(data, stride, 0);
            return new Pixels(bgra.PixelWidth, bgra.PixelHeight, data);
        }

        public BitmapSource ToBitmap()
        {
            var bitmap = BitmapSource.Create(_width, _height, 96, 96, PixelFormats.Bgra32, null, _data, _width * 4);
            bitmap.Freeze();
            return bitmap;
        }

        /// <summary>
        /// The lowest alpha of all pixels (255 = fully opaque picture).
        /// </summary>
        public byte GetMinAlpha()
        {
            byte min = 255;

            for (var i = 3; i < _data.Length && min > 0; i += 4)
            {
                if (_data[i] < min)
                {
                    min = _data[i];
                }
            }

            return min;
        }

        /// <summary>
        /// Composites the picture onto black and makes it fully opaque (no fringe, unlike dropping the alpha).
        /// </summary>
        public void Flatten()
        {
            for (var i = 0; i < _data.Length; i += 4)
            {
                var alpha = _data[i + 3];

                if (alpha == 255)
                {
                    continue;
                }

                _data[i] = (byte)(_data[i] * alpha / 255);
                _data[i + 1] = (byte)(_data[i + 1] * alpha / 255);
                _data[i + 2] = (byte)(_data[i + 2] * alpha / 255);
                _data[i + 3] = 255;
            }
        }

        /// <summary>
        /// Counts unique colors (with alpha), stopping at <paramref name="limit" />.
        /// </summary>
        public int CountColors(int limit)
        {
            var colors = new HashSet<int>();

            for (var i = 0; i < _data.Length && colors.Count < limit; i += 4)
            {
                colors.Add(BitConverter.ToInt32(_data, i));
            }

            return colors.Count;
        }

        /// <summary>
        /// All colors of the picture, or null when there are more than <paramref name="limit" />.
        /// </summary>
        public IList<Color>? GetColors(int limit)
        {
            var colors = new HashSet<int>();

            for (var i = 0; i < _data.Length; i += 4)
            {
                if (colors.Add(BitConverter.ToInt32(_data, i)) && colors.Count > limit)
                {
                    return null;
                }
            }

            return colors
                .Select(c => Color.FromArgb((byte)(c >> 24), (byte)(c >> 16), (byte)(c >> 8), (byte)c))
                .ToList();
        }

        /// <summary>
        /// Same size, no visible transparency changes and a small average color error.
        /// </summary>
        public bool LooksLike(Pixels other, double maxColorError)
        {
            if (other._width != _width || other._height != _height)
            {
                return false;
            }

            long colorError = 0;
            long alphaMismatches = 0;
            long pixelCount = _data.Length / 4;

            for (var i = 0; i < _data.Length; i += 4)
            {
                if (Math.Abs(_data[i + 3] - other._data[i + 3]) > 16)
                {
                    alphaMismatches++;
                }

                // The color of a fully transparent pixel is not visible
                colorError += (Math.Abs(_data[i] - other._data[i])
                    + Math.Abs(_data[i + 1] - other._data[i + 1])
                    + Math.Abs(_data[i + 2] - other._data[i + 2])) * _data[i + 3] / 255;
            }

            return alphaMismatches <= pixelCount / 1000
                && colorError <= maxColorError * 3 * pixelCount;
        }
    }
}
