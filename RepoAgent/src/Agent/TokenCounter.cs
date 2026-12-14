using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using Microsoft.ML.Tokenizers;
using RepoAgent.Configuration;

namespace RepoAgent.Agent;

/// <summary>
/// Counts tokens with the chat model's real tokenizer:
/// OpenAI endpoint -> tiktoken encoding of the model (GPT-4o's o200k_base if unknown);
/// other endpoint with a Hugging Face style model id (<c>org/model</c>) -> that repo's tokenizer.json, downloaded once
/// into %LOCALAPPDATA%\RepoManager\tokenizers and loaded from there afterwards.
/// Other models (Ollama etc.) -> GPT-4o's cl100k_base as an approximation, and until a tokenizer is ready
/// (or if none can be found) it estimates ~4 characters per token.
/// </summary>
public sealed partial class TokenCounter
{
    // Per-message token <REDACTED>, cached so a long history isn't re-tokenized from scratch on every
    // run start / compaction check. Keyed weakly: history snapshots are copies, but the ChatMessage
    // instances themselves are shared and live as long as the history references them.
    private static readonly ConditionalWeakTable<Microsoft.Extensions.AI.ChatMessage, object> _cache = new();

    private readonly AgentConfig? _config;
    private readonly string? _provider, _endpoint; // captured from options so per-model counters re-resolve with the same endpoint
    private readonly ConcurrentDictionary<string, TokenCounter> _perModel = new(StringComparer.OrdinalIgnoreCase);

    private volatile Tokenizer? _tok;
    public string? Error { get; private set; }
    public bool IsExact => _tok is not null;
    public string Source { get; private set; } = "";

    /// <summary>The global default counter, resolved from the configured endpoint/model. Per-session counting goes through <see cref="For(AgentSession?)"/>.</summary>
    public TokenCounter(IOptions<AgentOptions> options, AgentConfig? config = null)
    {
        _config = config;
        var o = options.Value.Chat;
        _provider = o.Provider; _endpoint = o.Endpoint;
        Resolve(o.Provider, o.Endpoint, o.Model);
    }

    private TokenCounter() { }

    /// <summary>Test-only: a counter without a tokenizer, so counts use the deterministic ~4 chars/token estimate.</summary>
    internal TokenCounter(bool noTokenizer)
    {
        if (noTokenizer) Error = "no tokenizer (test)";
    }

    /// <summary>Resolves this counter's tokenizer for the endpoint/model. Shared by the global default and per-model counters.</summary>
    private void Resolve(string provider, string endpoint, string model)
    {
        try
        {
            if (Uri.TryCreate(endpoint, UriKind.Absolute, out var u) && u.Host.EndsWith("openai.com", StringComparison.OrdinalIgnoreCase))
            {
                try { _tok = TiktokenTokenizer.CreateForModel(model); }
                catch (NotSupportedException) { _tok = TiktokenTokenizer.CreateForModel("gpt-4o"); }
                Source = "OpenAI tiktoken";
            }
            else if (model is not null && HfModelId().IsMatch(model))
                _ = Task.Run(() => LoadHuggingFaceAsync(model));
            else
            {
                // Ollama-style names ("llama3.2:latest") and anything else: cl100k_base is a decent stand-in for llama/qwen/mistral-family models.
                _tok = TiktokenTokenizer.CreateForModel("gpt-4o");
                Source = "estimated (cl100k)";
            }
        }
        catch (Exception ex) { Error = ex.Message; }
    }

    /// <summary>The counter for the model a session actually uses (its profile's, else the configured default). Cached per model name.</summary>
    public TokenCounter For(AgentSession? session) => For(_config?.ActiveModelFor(session));

    /// <summary>The counter for a specific model (the endpoint stays global, only the model varies). Null/empty -> this (the default) counter.</summary>
    public TokenCounter For(string? model)
    {
        if (string.IsNullOrEmpty(model) || _provider is null) return this;
        return _perModel.GetOrAdd(model, m =>
        {
            var c = new TokenCounter();
            c.Resolve(_provider, _endpoint!, m);
            return c;
        });
    }

    [GeneratedRegex(@"^[\w.-]+/[\w.-]+$")]
    private static partial Regex HfModelId();

    private async Task LoadHuggingFaceAsync(string model)
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RepoAgent", "tokenizers");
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
        string.IsNullOrEmpty(s) ? 0 : _tok?.CountTokens(s, considerPreTokenization: true, considerNormalization: false) ?? Estimate(s);

    /// <summary>~4 characters per token, the fallback while no tokenizer is ready (Hugging Face download) or if none can be found.</summary>
    public static int Estimate(string s) => (s.Length + 3) / 4;

    /// <summary>Tokens of one history message, rough but consistent: text and reasoning count, tool calls/results by their serialized size. Cached per message instance.</summary>
    public int Count(Microsoft.Extensions.AI.ChatMessage m)
    {
        // Per-session model: delegate to the counter of the ambient session's model (history snapshots are per-session, so the cache stays consistent).
        if (_config is not null && SessionContext.Current is { } s && !ReferenceEquals(this, For(s)))
            return For(s).Count(m);

        if (_cache.TryGetValue(m, out var cached)) return (int)cached;
        var count = m.Contents.Count switch
        {
            0 => Count(m.Text),
            1 => One(m.Contents[0]),
            _ => m.Contents.Sum(One) + Count(m.Text),
        };
        _cache.Add(m, count);
        return count;
    }

    private int One(Microsoft.Extensions.AI.AIContent c) => c switch
    {
        Microsoft.Extensions.AI.TextContent t => Count(t.Text),
        Microsoft.Extensions.AI.TextReasoningContent r => Count(r.Text),
        Microsoft.Extensions.AI.FunctionCallContent f => Count(f.Name) + Count(Json(f.Arguments)),
        Microsoft.Extensions.AI.FunctionResultContent r => Count(AgentSession.ResultText(r.Result)),
        _ => Count(c.ToString()),
    };

    private static string Json(object? o) => o switch
    {
        null => "",
        System.Text.Json.JsonElement e => e.GetRawText(),
        _ => JsonSerializer.Serialize(o),
    };
}
