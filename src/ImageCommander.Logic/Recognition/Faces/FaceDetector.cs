using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace ImageCommander.Logic.Recognition.Faces;

public readonly record struct PointF(float X, float Y);

/// <summary>A face found by the detector, in pixels of the picture it was given.</summary>
public sealed record DetectedFace(float X, float Y, float Width, float Height, float Score, PointF[] Landmarks)
{
    // Landmarks: right eye, left eye (as seen by the person), nose tip, right and left mouth corner.
}

/// <summary>YuNet face detector (ONNX Runtime). Thread-safe: one instance can serve several threads.</summary>
public sealed class FaceDetector : IDisposable
{
    public const int InputSize = 640;
    private static readonly int[] Strides = [8, 16, 32];

    private readonly InferenceSession _session;

    public float ScoreThreshold { get; init; } = 0.9f;
    public float NmsThreshold { get; init; } = 0.3f;

    /// <summary>Faces smaller than this (in pixels of the 640 detector input) are ignored: too small to recognise.</summary>
    public float MinFaceSize { get; init; } = 16;

    public FaceDetector(string modelPath) => _session = new InferenceSession(modelPath, OnnxOptions.Create());

    public List<DetectedFace> Detect(BgrImage image)
    {
        // Letterbox: scale the long side to 640, top-left aligned, the rest stays black.
        float scale = (float)InputSize / Math.Max(image.Width, image.Height);
        int w = Math.Max(1, (int)Math.Round(image.Width * scale)), h = Math.Max(1, (int)Math.Round(image.Height * scale));
        var small = image.Resized(w, h);

        var input = new DenseTensor<float>([1, 3, InputSize, InputSize]);
        var buffer = input.Buffer.Span;
        int plane = InputSize * InputSize;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int s = (y * w + x) * 3, d = y * InputSize + x;
                buffer[d] = small.Pixels[s];                 // B
                buffer[plane + d] = small.Pixels[s + 1];     // G
                buffer[2 * plane + d] = small.Pixels[s + 2]; // R
            }
        }

        using var results = _session.Run([NamedOnnxValue.CreateFromTensor("input", input)]);
        var outputs = results.ToDictionary(r => r.Name, r => r.AsTensor<float>());

        var faces = new List<DetectedFace>();
        foreach (var stride in Strides)
        {
            var cls = outputs[$"cls_{stride}"];
            var obj = outputs[$"obj_{stride}"];
            var bbox = outputs[$"bbox_{stride}"];
            var kps = outputs[$"kps_{stride}"];
            int cols = InputSize / stride, rows = InputSize / stride;
            for (int r = 0; r < rows; r++)
            {
                for (int c = 0; c < cols; c++)
                {
                    int i = r * cols + c;
                    float score = MathF.Sqrt(Math.Clamp(cls[0, i, 0], 0, 1) * Math.Clamp(obj[0, i, 0], 0, 1));
                    if (score < ScoreThreshold) continue;

                    float cx = (c + bbox[0, i, 0]) * stride, cy = (r + bbox[0, i, 1]) * stride;
                    float bw = MathF.Exp(bbox[0, i, 2]) * stride, bh = MathF.Exp(bbox[0, i, 3]) * stride;
                    if (Math.Min(bw, bh) < MinFaceSize) continue;

                    var marks = new PointF[5];
                    for (int n = 0; n < 5; n++)
                        marks[n] = new PointF((kps[0, i, 2 * n] + c) * stride / scale, (kps[0, i, 2 * n + 1] + r) * stride / scale);
                    faces.Add(new DetectedFace((cx - bw / 2) / scale, (cy - bh / 2) / scale, bw / scale, bh / scale, score, marks));
                }
            }
        }
        return NonMaximumSuppression(faces, NmsThreshold);
    }

    /// <summary>Keeps the best of overlapping boxes.</summary>
    public static List<DetectedFace> NonMaximumSuppression(List<DetectedFace> faces, float iouThreshold)
    {
        var kept = new List<DetectedFace>();
        foreach (var f in faces.OrderByDescending(f => f.Score))
            if (kept.All(k => IoU(k, f) <= iouThreshold)) kept.Add(f);
        return kept;
    }

    public static float IoU(DetectedFace a, DetectedFace b)
    {
        float x1 = Math.Max(a.X, b.X), y1 = Math.Max(a.Y, b.Y);
        float x2 = Math.Min(a.X + a.Width, b.X + b.Width), y2 = Math.Min(a.Y + a.Height, b.Y + b.Height);
        float inter = Math.Max(0, x2 - x1) * Math.Max(0, y2 - y1);
        float union = a.Width * a.Height + b.Width * b.Height - inter;
        return union <= 0 ? 0 : inter / union;
    }

    public void Dispose() => _session.Dispose();
}

internal static class OnnxOptions
{
    /// <summary>One thread per inference: the indexer runs several pictures in parallel instead.</summary>
    public static SessionOptions Create() => new()
    {
        IntraOpNumThreads = 1,
        InterOpNumThreads = 1,
        GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
        LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR,
    };
}
