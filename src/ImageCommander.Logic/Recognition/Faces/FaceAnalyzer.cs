namespace ImageCommander.Logic.Recognition.Faces;

/// <summary>One face of a picture: position relative to the upright picture (0–1), fingerprint and thumbnail.</summary>
public sealed record FaceResult(float X, float Y, float Width, float Height, float Score, float[] Embedding, byte[] Thumbnail);

public interface IFaceAnalyzer
{
    /// <summary>Faces of an encoded picture (file content). Throws if the picture cannot be decoded.</summary>
    List<FaceResult> Analyze(byte[] fileContent);
}

/// <summary>Finds the faces of one picture and computes their fingerprints. Thread-safe.</summary>
public sealed class FaceAnalyzer : IFaceAnalyzer, IDisposable
{
    /// <summary>Pictures are decoded at most this large: faces are cut from here, the detector gets a 640 copy.</summary>
    public const int DecodeSize = 1600;

    private readonly FaceDetector _detector;
    private readonly FaceEmbedder _embedder;

    public FaceAnalyzer(FaceDetector detector, FaceEmbedder embedder)
    {
        _detector = detector;
        _embedder = embedder;
    }

    public static FaceAnalyzer Load(string modelDirectory) => new(
        new FaceDetector(FaceModels.PathOf(modelDirectory, FaceModels.Detector)),
        new FaceEmbedder(FaceModels.PathOf(modelDirectory, FaceModels.Recognizer)));

    public List<FaceResult> Analyze(byte[] fileContent) => Analyze(BgrImage.Decode(fileContent, DecodeSize));

    public List<FaceResult> Analyze(BgrImage image)
    {
        var result = new List<FaceResult>();
        foreach (var face in _detector.Detect(image))
        {
            var embedding = _embedder.Embed(FaceAligner.Align(image, face.Landmarks));
            var thumb = FaceAligner.Thumbnail(image, face.Landmarks).ToJpeg();
            float x = Math.Max(0, face.X), y = Math.Max(0, face.Y);
            result.Add(new FaceResult(
                x / image.Width, y / image.Height,
                Math.Min(face.Width, image.Width - x) / image.Width, Math.Min(face.Height, image.Height - y) / image.Height,
                face.Score, embedding, thumb));
        }
        return result;
    }

    public void Dispose()
    {
        _detector.Dispose();
        _embedder.Dispose();
    }
}
