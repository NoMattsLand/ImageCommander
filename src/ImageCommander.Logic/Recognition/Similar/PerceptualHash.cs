using System.Numerics;
using ImageCommander.Logic.Recognition.Faces;

namespace ImageCommander.Logic.Recognition.Similar;

/// <summary>Difference hash (dHash): 64 bits that stay (nearly) the same when a picture is scaled, recompressed
/// (WhatsApp), slightly brightened or cropped a little. The picture is shrunk to 9×8 grey values; each bit says
/// whether a pixel is brighter than its right neighbour. Few differing bits: almost the same picture.</summary>
public static class PerceptualHash
{
    public static ulong Compute(BgrImage image)
    {
        var small = image.Resized(9, 8);
        Span<float> gray = stackalloc float[9 * 8];
        var px = small.Pixels;
        for (int i = 0; i < gray.Length; i++)
            gray[i] = 0.114f * px[i * 3] + 0.587f * px[i * 3 + 1] + 0.299f * px[i * 3 + 2];

        ulong hash = 0;
        int bit = 0;
        for (int y = 0; y < 8; y++)
            for (int x = 0; x < 8; x++, bit++)
                if (gray[y * 9 + x] > gray[y * 9 + x + 1]) hash |= 1UL << bit;
        return hash;
    }

    /// <summary>Number of differing bits, 0 (same) to 64. Up to about 10: the same picture or a burst shot.</summary>
    public static int Distance(ulong a, ulong b) => BitOperations.PopCount(a ^ b);
}
