using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ImageCommander.Logic.Recognition.Content;

/// <summary>OpenAI CLIP's byte-level BPE tokenizer (as in <c>simple_tokenizer.py</c> / Hugging Face CLIPTokenizer):
/// lower case, split into words, numbers and punctuation, each word turned into byte symbols and merged pairwise by
/// the learned merge ranks. Words end with "&lt;/w&gt;". The result is framed by start and end of text.</summary>
public sealed partial class ClipTokenizer
{
    public const int StartOfText = 49406;
    public const int EndOfText = 49407;
    public const int ContextLength = 77;

    private readonly Dictionary<string, int> _vocab;
    private readonly Dictionary<(string, string), int> _ranks;
    private readonly Dictionary<string, string[]> _cache = new();
    private static readonly string[] ByteToUnicode = BuildByteToUnicode();

    public ClipTokenizer(Dictionary<string, int> vocab, IEnumerable<(string, string)> merges)
    {
        _vocab = vocab;
        _ranks = new Dictionary<(string, string), int>();
        int rank = 0;
        foreach (var pair in merges) _ranks.TryAdd(pair, rank++);
    }

    /// <summary>Reads Hugging Face's vocab.json and merges.txt.</summary>
    public static ClipTokenizer Load(string vocabPath, string mergesPath)
    {
        var vocab = JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllText(vocabPath))
                    ?? throw new InvalidDataException("vocab.json ist leer.");
        return new ClipTokenizer(vocab, ReadMerges(File.ReadLines(mergesPath)));
    }

    public static IEnumerable<(string, string)> ReadMerges(IEnumerable<string> lines)
    {
        foreach (var line in lines)
        {
            if (line.StartsWith("#version", StringComparison.Ordinal) || line.Length == 0) continue;
            int space = line.IndexOf(' ');
            if (space <= 0) continue;
            yield return (line[..space], line[(space + 1)..]);
        }
    }

    [GeneratedRegex(@"<\|startoftext\|>|<\|endoftext\|>|'s|'t|'re|'ve|'m|'ll|'d|[\p{L}]+|[\p{N}]|[^\s\p{L}\p{N}]+", RegexOptions.IgnoreCase)]
    private static partial Regex WordPattern();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    /// <summary>Token ids with start and end of text, at most <see cref="ContextLength"/> (cut before the end token).</summary>
    public int[] Encode(string text)
    {
        var clean = Whitespace().Replace(WebUtility.HtmlDecode(text), " ").Trim().ToLowerInvariant();
        var ids = new List<int> { StartOfText };
        foreach (Match m in WordPattern().Matches(clean))
        {
            var symbols = new StringBuilder();
            foreach (var b in Encoding.UTF8.GetBytes(m.Value)) symbols.Append(ByteToUnicode[b]);
            foreach (var piece in Bpe(symbols.ToString()))
                if (_vocab.TryGetValue(piece, out int id)) ids.Add(id);
        }
        if (ids.Count > ContextLength - 1) ids.RemoveRange(ContextLength - 1, ids.Count - (ContextLength - 1));
        ids.Add(EndOfText);
        return ids.ToArray();
    }

    private string[] Bpe(string token)
    {
        if (_cache.TryGetValue(token, out var cached)) return cached;
        // symbols: one per character (surrogate pairs cannot occur: byte symbols are all in the BMP), the last with </w>
        var word = new List<string>(token.Length);
        for (int i = 0; i < token.Length; i++) word.Add(token[i].ToString());
        word[^1] += "</w>";

        while (word.Count > 1)
        {
            int best = int.MaxValue, at = -1;
            for (int i = 0; i < word.Count - 1; i++)
                if (_ranks.TryGetValue((word[i], word[i + 1]), out int r) && r < best) { best = r; at = i; }
            if (at < 0) break;
            var (first, second) = (word[at], word[at + 1]);
            var merged = new List<string>(word.Count);
            for (int i = 0; i < word.Count; i++)
            {
                if (i < word.Count - 1 && word[i] == first && word[i + 1] == second)
                {
                    merged.Add(first + second);
                    i++;
                }
                else merged.Add(word[i]);
            }
            word = merged;
        }
        var result = word.ToArray();
        lock (_cache) _cache[token] = result;
        return result;
    }

    /// <summary>GPT-2's mapping of the 256 byte values to printable characters (so no byte is whitespace or control).</summary>
    private static string[] BuildByteToUnicode()
    {
        var bytes = new List<int>();
        for (int b = '!'; b <= '~'; b++) bytes.Add(b);
        for (int b = '¡'; b <= '¬'; b++) bytes.Add(b);
        for (int b = '®'; b <= 'ÿ'; b++) bytes.Add(b);
        var chars = new List<int>(bytes);
        int n = 0;
        for (int b = 0; b < 256; b++)
        {
            if (bytes.Contains(b)) continue;
            bytes.Add(b);
            chars.Add(256 + n++);
        }
        var map = new string[256];
        for (int i = 0; i < bytes.Count; i++) map[bytes[i]] = ((char)chars[i]).ToString();
        return map;
    }
}
