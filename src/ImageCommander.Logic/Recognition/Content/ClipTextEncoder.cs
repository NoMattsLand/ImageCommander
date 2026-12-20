using ImageCommander.Logic.Recognition.Faces;
using ImageCommander.Logic.Recognition.Quality;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace ImageCommander.Logic.Recognition.Content;

/// <summary>Turns a text into a CLIP embedding (512 numbers, length 1) in the same space as the picture embeddings the
/// rating stores, so "a dog on the beach" points in the direction of pictures that show one. Thread-safe.</summary>
public sealed class ClipTextEncoder : IDisposable
{
    private readonly InferenceSession _session;
    private readonly ClipTokenizer _tokenizer;
    private readonly bool _hasAttentionMask;

    public ClipTextEncoder(string modelPath, ClipTokenizer tokenizer)
    {
        _tokenizer = tokenizer;
        _session = new InferenceSession(modelPath, OnnxOptions.Create());
        _hasAttentionMask = _session.InputMetadata.ContainsKey("attention_mask");
    }

    public static ClipTextEncoder Load(string modelDirectory) => new(
        QualityModels.PathOf(modelDirectory, ContentModels.TextEncoder),
        ClipTokenizer.Load(QualityModels.PathOf(modelDirectory, ContentModels.Vocab),
                           QualityModels.PathOf(modelDirectory, ContentModels.Merges)));

    /// <summary>Embedding of the text as is (no prompt added).</summary>
    public float[] Embed(string text)
    {
        var ids = _tokenizer.Encode(text);
        var input = new DenseTensor<long>([1, ids.Length]);
        var mask = new DenseTensor<long>([1, ids.Length]);
        for (int i = 0; i < ids.Length; i++) { input[0, i] = ids[i]; mask[0, i] = 1; }
        var inputs = new List<NamedOnnxValue> { NamedOnnxValue.CreateFromTensor("input_ids", input) };
        if (_hasAttentionMask) inputs.Add(NamedOnnxValue.CreateFromTensor("attention_mask", mask));
        using var results = _session.Run(inputs);
        var output = (results.FirstOrDefault(r => r.Name == "text_embeds") ?? results[0]).AsTensor<float>().ToArray();
        if (output.Length != AestheticScorer.Dimensions)
            throw new InvalidDataException($"CLIP-Text lieferte {output.Length} statt {AestheticScorer.Dimensions} Werte.");
        FaceEmbedder.Normalize(output);
        return output;
    }

    /// <summary>Embedding of a search: German words translated (CLIP only knows English) and put into the prompt
    /// "a photo of …", which matches photos better than the bare words. Several prompts are averaged.</summary>
    public float[] EmbedQuery(string query)
    {
        var english = SearchTranslation.ToEnglish(query);
        var sum = new float[AestheticScorer.Dimensions];
        foreach (var prompt in new[] { $"a photo of {english}.", $"a picture of {english}.", english })
        {
            var e = Embed(prompt);
            for (int i = 0; i < sum.Length; i++) sum[i] += e[i];
        }
        FaceEmbedder.Normalize(sum);
        return sum;
    }

    public void Dispose() => _session.Dispose();
}
