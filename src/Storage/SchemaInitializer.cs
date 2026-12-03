using Microsoft.Extensions.Options;
using Npgsql;
using RepoManager.Configuration;

namespace RepoManager.Storage;

/// <summary>
/// Applies db/schema.sql (idempotent). Good enough for a skeleton; switch to real migrations
/// (e.g. a versioned script table, DbUp, or EF migrations) once the schema starts evolving.
/// </summary>
public sealed class SchemaInitializer(NpgsqlDataSource dataSource, IOptions<IndexerOptions> options, ILogger<SchemaInitializer> logger)
{
    public async Task EnsureAsync(CancellationToken ct = default)
    {
        await ApplySchemaAsync(ct);

        // CREATE TABLE IF NOT EXISTS does not resize an existing chunks table. When Dimensions changes (usually a
        // different embedding model), the column keeps the old size and every insert of a new-size vector would fail —
        // and the stored vectors are meaningless in the new model's space anyway. So drop the derived data and
        // re-create the table at the new size; the next scan re-indexes everything from scratch.
        var wanted = options.Value.Embedding.Dimensions;
        var current = await GetEmbeddingDimensionAsync(ct);
        if (current is not null && current != wanted)
        {
            logger.LogWarning("Embedding dimensions changed from {Old} to {New}: clearing indexed content for a full re-index", current, wanted);
            await using var wipe = dataSource.CreateCommand("DROP TABLE chunks CASCADE; TRUNCATE blobs CASCADE;");
            await wipe.ExecuteNonQueryAsync(ct);
            await ApplySchemaAsync(ct);
        }

        // The vector type was possibly just created; make Npgsql pick it up on new connections.
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await conn.ReloadTypesAsync(ct);

        logger.LogInformation("Database schema ensured (embedding dimensions: {Dims})", wanted);
    }

    private async Task ApplySchemaAsync(CancellationToken ct)
    {
        await using var stream = typeof(SchemaInitializer).Assembly.GetManifestResourceStream("RepoManager.schema.sql")
            ?? throw new InvalidOperationException("Embedded schema.sql not found.");
        using var reader = new StreamReader(stream);
        var sql = (await reader.ReadToEndAsync(ct))
            .Replace("{{EMBEDDING_DIMENSIONS}}", options.Value.Embedding.Dimensions.ToString());

        await using var cmd = dataSource.CreateCommand(sql);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <returns>The vector size of chunks.embedding, e.g. 384 for "vector(384)"; null if it is not a sized vector.</returns>
    private async Task<int?> GetEmbeddingDimensionAsync(CancellationToken ct)
    {
        await using var cmd = dataSource.CreateCommand(
            """
            SELECT format_type(a.atttypid, a.atttypmod)
            FROM pg_attribute a
            WHERE a.attrelid = 'chunks'::regclass AND a.attname = 'embedding' AND a.attnum > 0
            """);
        var type = await cmd.ExecuteScalarAsync(ct) as string;
        return type is not null && type.StartsWith("vector(", StringComparison.Ordinal) && type.EndsWith(')')
            && int.TryParse(type["vector(".Length..^1], out var dims)
                ? dims
                : null;
    }
}
