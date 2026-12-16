namespace ImageCommander.Logic.Recognition.Faces;

/// <summary>Similarity transform (rotation, uniform scale, shift): target = [a -b; b a] · source + (tx, ty).</summary>
public readonly record struct Similarity(double A, double B, double Tx, double Ty)
{
    public PointF Apply(PointF p) => new((float)(A * p.X - B * p.Y + Tx), (float)(B * p.X + A * p.Y + Ty));

    public PointF Invert(PointF p)
    {
        double x = p.X - Tx, y = p.Y - Ty, d = A * A + B * B;
        return new PointF((float)((A * x + B * y) / d), (float)((-B * x + A * y) / d));
    }

    /// <summary>Least-squares similarity that maps <paramref name="from"/> onto <paramref name="to"/> (no mirroring).</summary>
    public static Similarity Estimate(IReadOnlyList<PointF> from, IReadOnlyList<PointF> to)
    {
        int n = from.Count;
        double fx = from.Average(p => p.X), fy = from.Average(p => p.Y);
        double tx = to.Average(p => p.X), ty = to.Average(p => p.Y);
        double num1 = 0, num2 = 0, den = 0;
        for (int i = 0; i < n; i++)
        {
            double px = from[i].X - fx, py = from[i].Y - fy, qx = to[i].X - tx, qy = to[i].Y - ty;
            num1 += px * qx + py * qy;
            num2 += px * qy - py * qx;
            den += px * px + py * py;
        }
        if (den == 0) return new Similarity(1, 0, tx - fx, ty - fy);
        double a = num1 / den, b = num2 / den;
        return new Similarity(a, b, tx - (a * fx - b * fy), ty - (b * fx + a * fy));
    }
}

/// <summary>Cuts a face out upright and at a fixed size, with eyes, nose and mouth where SFace expects them.</summary>
public static class FaceAligner
{
    public const int Size = 112;

    /// <summary>Landmark positions in the 112×112 SFace input (same template as OpenCV's FaceRecognizerSF).</summary>
    public static readonly PointF[] Template =
    [
        new(38.2946f, 51.6963f), new(73.5318f, 51.5014f), new(56.0252f, 71.7366f),
        new(41.5493f, 92.3655f), new(70.7299f, 92.2041f),
    ];

    /// <summary>The face for SFace: tight, 112×112.</summary>
    public static BgrImage Align(BgrImage image, IReadOnlyList<PointF> landmarks) => Warp(image, landmarks, Template, Size);

    /// <summary>A looser crop with hair and chin, for the thumbnails shown in the app.</summary>
    public static BgrImage Thumbnail(BgrImage image, IReadOnlyList<PointF> landmarks, int size = 96)
    {
        const float zoomOut = 0.6f;
        float f = size / (float)Size, c = size / 2f;
        var template = Template.Select(p => new PointF(c + (p.X * f - c) * zoomOut, c + (p.Y * f - c) * zoomOut)).ToArray();
        return Warp(image, landmarks, template, size);
    }

    private static BgrImage Warp(BgrImage image, IReadOnlyList<PointF> landmarks, IReadOnlyList<PointF> template, int size)
    {
        var t = Similarity.Estimate(landmarks, template);
        var result = new BgrImage(size, size);
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                var src = t.Invert(new PointF(x, y));
                image.SampleBilinear(src.X, src.Y, result.Pixels, (y * size + x) * 3);
            }
        }
        return result;
    }
}
