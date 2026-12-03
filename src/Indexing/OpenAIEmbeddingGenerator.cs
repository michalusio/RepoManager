using System.ClientModel;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Embeddings;
using RepoManager.Configuration;

namespace RepoManager.Indexing;

/// <summary>
/// Embeddings through the official OpenAI .NET SDK (<see cref="EmbeddingClient"/>), pointed at any OpenAI-compatible
/// endpoint (OpenAI itself, runcrate.ai, vLLM, LM Studio...).
///
/// <see cref="EmbeddingOptions.Dimensions"/> is sent as the API's <c>dimensions</c> parameter (MRL truncation),
/// which models like Qwen3-Embedding support natively: their full size (4096 for the 8B) exceeds what pgvector's
/// HNSW index can handle, so a truncated size is what actually lands in the database.
/// </summary>
public sealed class OpenAIEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
{
    private readonly EmbeddingClient _client;
    private readonly int _dimensions;

    public OpenAIEmbeddingGenerator(EmbeddingOptions options)
    {
        var clientOptions = new OpenAIClientOptions
        {
            Endpoint = new Uri(options.Endpoint.TrimEnd('/') + "/"),
            // A batch can legitimately take long; the SDK default is 100 s.
            NetworkTimeout = TimeSpan.FromSeconds(Math.Max(10, options.RequestTimeoutSeconds)),
        };
        // The SDK requires a non-empty key; keyless local servers (vLLM, LM Studio) ignore it.
        var key = string.IsNullOrWhiteSpace(options.ApiKey) ? "not-needed" : options.ApiKey.Trim();
        _client = new EmbeddingClient(options.Model, new ApiKeyCredential(key), clientOptions);
        _dimensions = options.Dimensions;
    }

    public async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values, Microsoft.Extensions.AI.EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        var input = values.ToList();
        var result = new GeneratedEmbeddings<Embedding<float>>();
        if (input.Count == 0) return result;

        var response = await _client.GenerateEmbeddingsAsync(
            input, new OpenAI.Embeddings.EmbeddingGenerationOptions { Dimensions = _dimensions }, cancellationToken);
        var embeddings = response.Value;
        if (embeddings.Count != input.Count)
            throw new InvalidOperationException($"The embedding API returned {embeddings.Count} embeddings for {input.Count} inputs.");

        // Servers normally answer in input order; "index" is the authoritative mapping when they don't.
        foreach (var e in embeddings.OrderBy(e => e.Index)) result.Add(new Embedding<float>(e.ToFloats()));
        return result;
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose() { }
}
