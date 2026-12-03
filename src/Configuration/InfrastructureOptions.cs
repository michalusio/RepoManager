namespace RepoManager.Configuration;

/// <summary>Dev-time conveniences: bring up the backing services and the embedding model on startup.</summary>
public sealed class InfrastructureOptions
{
    /// <summary>
    /// On startup, run <c>docker compose up -d --wait</c> for the services that are needed but not already
    /// reachable (Postgres; Ollama when it is the embedding provider). Services that already answer on their port
    /// - e.g. a native Postgres or Ollama - are left alone. Turn off in containers / production.
    /// </summary>
    public bool AutoStartDockerCompose { get; set; } = false;

    /// <summary>Relative paths are resolved against the application's content root (the project folder).</summary>
    public string ComposeFile { get; set; } = "docker-compose.yml";

    /// <summary>Upper bound for `docker compose up --wait`, which includes image downloads on first run.</summary>
    public int StartTimeoutSeconds { get; set; } = 600;

    /// <summary>With the Ollama provider: pull <c>Indexer:Embedding:Model</c> on startup if the server doesn't have it.</summary>
    public bool AutoPullEmbeddingModel { get; set; } = true;
}
