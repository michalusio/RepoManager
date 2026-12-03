using Microsoft.Extensions.AI;
using OllamaSharp;
using OllamaSharp.Models;
using RepoManager.Configuration;

namespace RepoManager.Indexing;

/// <summary>
/// Embeddings through Ollama's batch endpoint (<c>POST /api/embed</c>, many inputs per request), with what the
/// stock OllamaSharp adapter doesn't expose:
/// - <c>keep_alive</c> on every request, so the model stays loaded between indexing runs even when the Ollama server
///   runs with its 5-minute default (a native or remote Ollama we don't get to configure);
/// - a request timeout that fits a batch: on CPU, embedding is serial compute (about 2 s per 2500-character chunk on a
///   laptop), so a batch of 32 can legitimately take over a minute; HttpClient's 100 s default is too tight.
/// </summary>
public sealed class OllamaEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
{
    private readonly OllamaApiClient _client;
    private readonly string _model;
    private readonly string? _keepAlive;

    public OllamaEmbeddingGenerator(EmbeddingOptions options)
    {
        var http = new HttpClient
        {
            BaseAddress = new Uri(options.Endpoint),
            Timeout = TimeSpan.FromSeconds(Math.Max(10, options.RequestTimeoutSeconds)),
        };
        _client = new OllamaApiClient(http, options.Model);
        _model = options.Model;
        _keepAlive = string.IsNullOrWhiteSpace(options.KeepAlive) ? null : options.KeepAlive;
    }

    public async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        var input = values.ToList();
        var result = new GeneratedEmbeddings<Embedding<float>>();
        if (input.Count == 0) return result;

        var response = await _client.EmbedAsync(new EmbedRequest { Model = _model, Input = input, KeepAlive = _keepAlive }, cancellationToken);

        var embeddings = response.Embeddings.ToList();
        if (embeddings.Count != input.Count)
            throw new InvalidOperationException($"Ollama returned {embeddings.Count} embeddings for {input.Count} inputs.");

        foreach (var embedding in embeddings) result.Add(new Embedding<float>(embedding));
        return result;
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose() { }
}
