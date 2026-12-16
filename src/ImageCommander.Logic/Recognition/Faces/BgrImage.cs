using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ImageCommander.Logic.Recognition.Faces;

/// <summary>8-bit BGR picture in memory, rows without padding (the channel order the detector expects).</summary>
public sealed class BgrImage
{
    public int Width { get; }
    public int Height { get; }
    public byte[] Pixels { get; }

    public BgrImage(int width, int height, byte[]? pixels = null)
    {
        Width = width;
        Height = height;
        Pixels = pixels ?? new byte[width * height * 3];
        if (Pixels.Length != width * height * 3) throw new ArgumentException("Pixel buffer does not match the size.");
    }

    /// <summary>Decodes a picture with Windows Imaging (JPEG, PNG, GIF, BMP, WebP/HEIC if the codecs are installed),
    /// scaled down so the long side is at most <paramref name="maxSide"/>, and turned upright by its EXIF orientation.</summary>
    public static BgrImage Decode(byte[] data, int maxSide)
    {
        int orientation = 1, width, height;
        using (var probe = new MemoryStream(data, writable: false))
        {
            var decoder = BitmapDecoder.Create(probe, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile,
                BitmapCacheOption.None);
            var frame = decoder.Frames[0];
            width = frame.PixelWidth;
            height = frame.PixelHeight;
            try
            {
                if (frame.Metadata is BitmapMetadata meta && meta.ContainsQuery("System.Photo.Orientation"))
                    orientation = Convert.ToInt32(meta.GetQuery("System.Photo.Orientation"));
            }
            catch (Exception) { /* no readable orientation: use as stored */ }
        }

        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.StreamSource = new MemoryStream(data, writable: false);
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        if (Math.Max(width, height) > maxSide)
        {
            // JPEG decoders scale while decoding, which makes this much faster than decoding the full picture.
            if (width >= height) bmp.DecodePixelWidth = maxSide;
            else bmp.DecodePixelHeight = maxSide;
        }
        bmp.EndInit();
        bmp.Freeze();

        BitmapSource source = bmp.Format == PixelFormats.Bgr24 ? bmp : new FormatConvertedBitmap(bmp, PixelFormats.Bgr24, null, 0);
        var image = new BgrImage(source.PixelWidth, source.PixelHeight);
        source.CopyPixels(image.Pixels, image.Width * 3, 0);
        return image.Oriented(orientation);
    }

    /// <summary>Applies an EXIF orientation (1–8) so the picture is upright.</summary>
    public BgrImage Oriented(int orientation)
    {
        if (orientation is < 2 or > 8) return this;
        bool swap = orientation >= 5;
        int w = Width, h = Height;
        var result = new BgrImage(swap ? h : w, swap ? w : h);
        for (int dy = 0; dy < result.Height; dy++)
        {
            for (int dx = 0; dx < result.Width; dx++)
            {
                var (sx, sy) = orientation switch
                {
                    2 => (w - 1 - dx, dy),
                    3 => (w - 1 - dx, h - 1 - dy),
                    4 => (dx, h - 1 - dy),
                    5 => (dy, dx),
                    6 => (dy, h - 1 - dx),         // rotate 90° clockwise
                    7 => (w - 1 - dy, h - 1 - dx),
                    _ => (w - 1 - dy, dx),         // 8: rotate 90° counter-clockwise
                };
                int s = (sy * w + sx) * 3, d = (dy * result.Width + dx) * 3;
                result.Pixels[d] = Pixels[s];
                result.Pixels[d + 1] = Pixels[s + 1];
                result.Pixels[d + 2] = Pixels[s + 2];
            }
        }
        return result;
    }

    /// <summary>Scaled copy; shrinking averages the covered source pixels, so small faces stay recognisable.</summary>
    public BgrImage Resized(int width, int height)
    {
        if (width == Width && height == Height) return this;
        var result = new BgrImage(width, height);
        double fx = (double)Width / width, fy = (double)Height / height;
        if (fx < 1 || fy < 1)
        {
            // enlarging: bilinear
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                    SampleBilinear((x + 0.5) * fx - 0.5, (y + 0.5) * fy - 0.5, result.Pixels, (y * width + x) * 3);
            return result;
        }

        for (int y = 0; y < height; y++)
        {
            int y0 = (int)(y * fy), y1 = Math.Max(y0 + 1, Math.Min(Height, (int)((y + 1) * fy)));
            for (int x = 0; x < width; x++)
            {
                int x0 = (int)(x * fx), x1 = Math.Max(x0 + 1, Math.Min(Width, (int)((x + 1) * fx)));
                int b = 0, g = 0, r = 0;
                for (int sy = y0; sy < y1; sy++)
                {
                    int row = sy * Width * 3;
                    for (int sx = x0; sx < x1; sx++)
                    {
                        int i = row + sx * 3;
                        b += Pixels[i]; g += Pixels[i + 1]; r += Pixels[i + 2];
                    }
                }
                int n = (y1 - y0) * (x1 - x0), d = (y * width + x) * 3;
                result.Pixels[d] = (byte)(b / n);
                result.Pixels[d + 1] = (byte)(g / n);
                result.Pixels[d + 2] = (byte)(r / n);
            }
        }
        return result;
    }

    /// <summary>Bilinear sample at (x, y); outside the picture counts as black.</summary>
    public void SampleBilinear(double x, double y, byte[] target, int offset)
    {
        int x0 = (int)Math.Floor(x), y0 = (int)Math.Floor(y);
        double ax = x - x0, ay = y - y0;
        for (int c = 0; c < 3; c++)
        {
            double v = (1 - ax) * (1 - ay) * At(x0, y0, c) + ax * (1 - ay) * At(x0 + 1, y0, c)
                     + (1 - ax) * ay * At(x0, y0 + 1, c) + ax * ay * At(x0 + 1, y0 + 1, c);
            target[offset + c] = (byte)Math.Clamp((int)Math.Round(v), 0, 255);
        }
    }

    private int At(int x, int y, int c) =>
        x < 0 || y < 0 || x >= Width || y >= Height ? 0 : Pixels[(y * Width + x) * 3 + c];

    /// <summary>Encodes as JPEG, e.g. for the face thumbnails kept in the index.</summary>
    public byte[] ToJpeg(int quality = 80)
    {
        var source = BitmapSource.Create(Width, Height, 96, 96, PixelFormats.Bgr24, null, Pixels, Width * 3);
        var encoder = new JpegBitmapEncoder { QualityLevel = quality };
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }
}
