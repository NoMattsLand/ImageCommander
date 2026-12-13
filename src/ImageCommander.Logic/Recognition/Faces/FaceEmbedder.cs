using System.Numerics.Tensors;
using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace ImageCommander.Logic.Recognition.Faces;

/// <summary>SFace: turns an aligned 112×112 face into 128 numbers of length 1 (the face fingerprint).
/// The cosine similarity of two fingerprints (their dot product) is high for the same person. Thread-safe.</summary>
public sealed class FaceEmbedder : IDisposable
{
    public const int Dimensions = 128;

    private readonly InferenceSession _session;

    public FaceEmbedder(string modelPath) => _session = new InferenceSession(modelPath, OnnxOptions.Create());

    public float[] Embed(BgrImage aligned)
    {
        if (aligned.Width != FaceAligner.Size || aligned.Height != FaceAligner.Size)
            throw new ArgumentException("The face must be aligned to 112×112 first.");

        const int plane = FaceAligner.Size * FaceAligner.Size;
        var input = new DenseTensor<float>([1, 3, FaceAligner.Size, FaceAligner.Size]);
        var buffer = input.Buffer.Span;
        for (int i = 0; i < plane; i++)
        {
            // SFace expects RGB, values 0–255.
            buffer[i] = aligned.Pixels[i * 3 + 2];
            buffer[plane + i] = aligned.Pixels[i * 3 + 1];
            buffer[2 * plane + i] = aligned.Pixels[i * 3];
        }

        using var results = _session.Run([NamedOnnxValue.CreateFromTensor("data", input)]);
        var output = results[0].AsTensor<float>().ToArray();
        Normalize(output);
        return output;
    }

    public static void Normalize(float[] v)
    {
        float norm = TensorPrimitives.Norm<float>(v);
        if (norm > 0) TensorPrimitives.Divide(v, norm, v);
    }

    /// <summary>Cosine similarity of two normalised fingerprints: about 1 same picture, above ~0.4 likely the same person.</summary>
    public static float Similarity(ReadOnlySpan<float> a, ReadOnlySpan<float> b) => TensorPrimitives.Dot(a, b);

    public static byte[] ToBytes(float[] embedding) => MemoryMarshal.AsBytes(embedding.AsSpan()).ToArray();

    public static float[] FromBytes(byte[] bytes) => MemoryMarshal.Cast<byte, float>(bytes).ToArray();

    public void Dispose() => _session.Dispose();
}
