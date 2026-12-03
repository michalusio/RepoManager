using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using Microsoft.ML.Tokenizers;
using RepoManager.Configuration;

namespace RepoManager.Agent;

/// <summary>
/// Counts tokens with the chat model's real tokenizer:
/// OpenAI endpoint -> tiktoken encoding of the model (GPT-4o's o200k_base if unknown);
/// other endpoint with a Hugging Face style model id (<c>org/model</c>) -> that repo's tokenizer.json, downloaded once
/// into %LOCALAPPDATA%\RepoManager\tokenizers and loaded from there afterwards.
/// Until a tokenizer is ready (or if none can be found) it estimates ~4 characters per token.
/// </summary>
public sealed partial class TokenCounter
{
    private volatile Tokenizer? _tok;
    public string? Error { get; private set; }
    public bool IsExact => _tok is not null;
    public string Source { get; private set; } = "";

    public TokenCounter(IOptions<IndexerOptions> options)
    {
        var o = options.Value.Chat;
        if (o.Provider == "Ollama") { Error = "No tokenizer for Ollama models"; return; }
        if (Uri.TryCreate(o.Endpoint, UriKind.Absolute, out var u) && u.Host.EndsWith("openai.com", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                try { _tok = TiktokenTokenizer.CreateForModel(o.Model); }
                catch (NotSupportedException) { _tok = TiktokenTokenizer.CreateForModel("gpt-4o"); }
                Source = "OpenAI tiktoken";
            }
            catch (Exception ex) { Error = ex.Message; }
        }
        else if (HfModelId().IsMatch(o.Model))
            _ = Task.Run(() => LoadHuggingFaceAsync(o.Model));
        else Error = "Model id is not a Hugging Face id (org/model)";
    }

    [GeneratedRegex(@"^[\w.-]+/[\w.-]+$")]
    private static partial Regex HfModelId();

    private async Task LoadHuggingFaceAsync(string model)
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RepoManager", "tokenizers");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, model.Replace('/', '_') + ".json");
            if (!File.Exists(path))
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
                var bytes = await http.GetByteArrayAsync($"https://huggingface.co/{model}/resolve/main/tokenizer.json");
                var tmp = path + ".tmp";
                await File.WriteAllBytesAsync(tmp, bytes);
                File.Move(tmp, path, overwrite: true);
            }
            _tok = LoadTokenizerJson(path);
            Source = $"Hugging Face {model}";
        }
        catch (Exception ex) { Error = $"Tokenizer for {model}: {ex.Message}"; }
    }

    private static Tokenizer LoadTokenizerJson(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
        var root = doc.RootElement;
        var model = root.GetProperty("model");
        var vocab = new Dictionary<string, int>();
        foreach (var p in model.GetProperty("vocab").EnumerateObject()) vocab[p.Name] = p.Value.GetInt32();
        var merges = new List<string>();
        foreach (var m in model.GetProperty("merges").EnumerateArray())
            merges.Add(m.ValueKind == JsonValueKind.String ? m.GetString()! : $"{m[0].GetString()} {m[1].GetString()}");
        var special = new Dictionary<string, int>();
        foreach (var t in root.GetProperty("added_tokens").EnumerateArray())
            special[t.GetProperty("content").GetString()!] = t.GetProperty("id").GetInt32();

        var pattern = root.GetProperty("pre_tokenizer").GetProperty("pretokenizers")[0].GetProperty("pattern").GetProperty("Regex").GetString()!;
        return BpeTokenizer.Create(new BpeOptions(vocab)
        {
            Merges = merges,
            SpecialTokens = special,
            ByteLevel = true,
            PreTokenizer = new RegexPreTokenizer(new Regex(pattern, RegexOptions.Compiled), special),
        });
    }

    public int Count(string? s) =>
        string.IsNullOrEmpty(s) ? 0 : _tok?.CountTokens(s, considerPreTokenization: true, considerNormalization: false) ?? (s.Length + 3) / 4;
}
