using System.Diagnostics;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using OllamaSharp;
using RepoManager.Configuration;

namespace RepoManager.Infrastructure;

/// <summary>
/// Makes sure the embedding model is usable before indexing starts:
/// - Ollama: waits for the server, and pulls the model if the server doesn't have it yet;
/// - any provider (hosted OpenAI-compatible APIs included): one warm-up request that verifies the endpoint, the
///   API key and that the model produces vectors of the configured size, which would otherwise only fail later, file by file.
/// Never throws for operational problems (server down, bad key, pull failed): indexing will log the real error per
/// file, and the MCP server stays usable for whatever is already indexed.
/// </summary>
public sealed class EmbeddingModelBootstrapper(
    IOptions<IndexerOptions> indexer,
    IOptions<InfrastructureOptions> infrastructure,
    IEmbeddingGenerator<string, Embedding<float>> embedder,
    ILogger<EmbeddingModelBootstrapper> logger)
{
    /// <summary>
    /// One embedding request now: verifies endpoint, API key and model name, and checks that the model produces
    /// vectors of the configured size, which would otherwise only fail later, file by file.
    /// </summary>
    private async Task WarmUpAsync(CancellationToken ct)
    {
        var embedding = indexer.Value.Embedding;
        try
        {
            var stopwatch = Stopwatch.StartNew();
            var result = await embedder.GenerateAsync(["warm-up"], cancellationToken: ct);
            var dimensions = result[0].Vector.Length;

            if (dimensions != embedding.Dimensions)
                logger.LogError(
                    "Model '{Model}' produces {Actual}-dimensional vectors but Indexer:Embedding:Dimensions is {Configured}. " +
                    "Indexing will fail until they match (a Dimensions change clears the index and re-builds it on startup).",
                    embedding.Model, dimensions, embedding.Dimensions);
            else
                logger.LogInformation("Embedding model is ready ({Ms} ms, {Dims} dims, provider {Provider}).",
                    stopwatch.ElapsedMilliseconds, dimensions, embedding.Provider);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Embedding warm-up failed: {Reason}", ex.Message);
        }
    }

    public async Task EnsureAsync(CancellationToken ct)
    {
        var embedding = indexer.Value.Embedding;
        if (embedding.Provider != "Ollama")
        {
            // Hosted providers have nothing to pull; still verify endpoint, key and dimensions once, up front.
            if (infrastructure.Value.AutoPullEmbeddingModel) await WarmUpAsync(ct);
            return;
        }
        if (!infrastructure.Value.AutoPullEmbeddingModel) return;

        var client = new OllamaApiClient(new Uri(embedding.Endpoint), embedding.Model);

        List<string>? installed = null;
        for (var attempt = 0; attempt < 30 && installed is null; attempt++)
        {
            try
            {
                installed = (await client.ListLocalModelsAsync(ct)).Select(m => m.Name).ToList();
            }
            catch (HttpRequestException) when (!ct.IsCancellationRequested)
            {
                if (attempt == 0) logger.LogInformation("Waiting for Ollama at {Endpoint}...", embedding.Endpoint);
                await Task.Delay(2000, ct);
            }
        }

        if (installed is null)
        {
            logger.LogError("Ollama is not reachable at {Endpoint}; embedding will fail until it is (model '{Model}' not checked).",
                embedding.Endpoint, embedding.Model);
            return;
        }

        // "nomic-embed-text" is stored as "nomic-embed-text:latest".
        var wanted = embedding.Model.Contains(':') ? embedding.Model : embedding.Model + ":latest";
        if (installed.Contains(wanted, StringComparer.OrdinalIgnoreCase) || installed.Contains(embedding.Model, StringComparer.OrdinalIgnoreCase))
        {
            logger.LogInformation("Ollama model '{Model}' is available.", embedding.Model);
            await WarmUpAsync(ct);
            return;
        }

        logger.LogInformation("Ollama model '{Model}' not found; pulling it (one-time download)...", embedding.Model);
        try
        {
            var lastStatus = "";
            var lastDecile = -1;
            await foreach (var progress in client.PullModelAsync(embedding.Model, ct))
            {
                if (progress is null) continue;

                // Log status changes and every 10% of a download, not every chunk.
                var decile = progress.Total > 0 ? (int)(progress.Completed * 10 / progress.Total) : -1;
                if (progress.Status != lastStatus || (decile != lastDecile && decile >= 0))
                {
                    logger.LogInformation("ollama pull {Model}: {Status}{Percent}", embedding.Model, progress.Status,
                        decile >= 0 ? $" {decile * 10}%" : "");
                    lastStatus = progress.Status ?? "";
                    lastDecile = decile;
                }
            }
            logger.LogInformation("Ollama model '{Model}' pulled.", embedding.Model);
            await WarmUpAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Pulling Ollama model '{Model}' failed; embedding will fail until it is available (`ollama pull {Model}`).",
                embedding.Model, embedding.Model);
        }
    }
}
