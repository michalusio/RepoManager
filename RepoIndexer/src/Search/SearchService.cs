using Microsoft.Extensions.AI;
using Npgsql;
using NpgsqlTypes;
using Pgvector;

namespace RepoIndexer.Search;

public sealed record SearchHit(
    double Score,
    string Language,
    int StartLine,
    int EndLine,
    string Content,
    string? Symbol,
    /// <summary>
    /// Where this exact content lives (identical content in several places -> one hit). Plain repo-relative paths
    /// when the search is scoped to one worktree, otherwise "worktree|path".
    /// </summary>
    IReadOnlyList<string> Locations);

/// <summary>
/// Hybrid retrieval: pgvector cosine KNN + Postgres full-text, fused with Reciprocal Rank Fusion.
/// Semantic search finds "where do we handle retries", FTS finds exact identifiers; RRF needs no score calibration.
/// </summary>
public sealed class SearchService(NpgsqlDataSource db, IEmbeddingGenerator<string, Embedding<float>> embedder)
{
    private const int CandidatesPerArm = 50;
    private const int RrfK = 60;

    public async Task<IReadOnlyList<SearchHit>> SearchAsync(
        string query, string? worktreePath, string? pathPrefix, int limit, CancellationToken ct)
    {
        var embedding = await embedder.GenerateVectorAsync(query, cancellationToken: ct);

        var hits = new List<SearchHit>();
        // One connection + transaction per search: `SET LOCAL hnsw.iterative_scan` scopes the setting (and its
        // runtime cost) to exactly this query and its two arms.
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        // Iterative scans make the HNSW index honour the WHERE worktree filter: pgvector keeps scanning past the
        // top-50 until enough rows match (strict_order: don't return anything less similar first). Without it,
        // the KNN top-50 is global across all worktrees and the filter afterwards shrinks it to a few (or zero)
        // hits for small worktrees in multi-repo setups. Needs pgvector >= 0.8.0.
        await using (var setup = new NpgsqlCommand("SET LOCAL hnsw.iterative_scan = strict_order", conn, tx))
            await setup.ExecuteNonQueryAsync(ct);

        await using var cmd = new NpgsqlCommand($$"""
            WITH scope AS (
                SELECT wf.blob_sha, wt.path AS worktree, wf.path
                FROM worktree_files wf
                JOIN worktrees wt ON wt.id = wf.worktree_id
                WHERE (@worktree::text IS NULL OR wt.path = @worktree)
                  AND (@prefix::text IS NULL OR starts_with(wf.path, @prefix))
            ),
            scope_blobs AS (SELECT DISTINCT blob_sha FROM scope),
            vec AS (
                SELECT c.id, row_number() OVER (ORDER BY c.embedding <=> @embedding) AS rank
                FROM chunks c
                WHERE c.blob_sha IN (SELECT blob_sha FROM scope_blobs)
                ORDER BY c.embedding <=> @embedding
                LIMIT {{CandidatesPerArm}}
            ),
            fts AS (
                -- ts_rank_cd over both arms of the OR: the body tsvector OR the camelCase-split ident tsvector,
                -- so symbol-name-only matches get a real (non-zero) rank and sort sensibly instead of 0.
                SELECT c.id, row_number() OVER (ORDER BY ts_rank_cd(c.tsv, q) DESC, ts_rank_cd(c.ident_tsv, q) DESC) AS rank
                FROM chunks c, websearch_to_tsquery('simple', @query) q
                WHERE (c.tsv @@ q OR c.ident_tsv @@ q) AND c.blob_sha IN (SELECT blob_sha FROM scope_blobs)
                ORDER BY ts_rank_cd(c.tsv, q) DESC, ts_rank_cd(c.ident_tsv, q) DESC
                LIMIT {{CandidatesPerArm}}
            ),
            fused AS (
                SELECT id, SUM(1.0 / ({{RrfK}} + rank)) AS score
                FROM (SELECT id, rank FROM vec UNION ALL SELECT id, rank FROM fts) ranked
                GROUP BY id
                ORDER BY score DESC
                LIMIT @limit
            )
            SELECT f.score, COALESCE(b.language, ''), c.start_line, c.end_line, c.content, c.symbol,
                   ARRAY(SELECT CASE WHEN @worktree::text IS NOT NULL THEN s.path ELSE s.worktree || '|' || s.path END
                         FROM scope s WHERE s.blob_sha = c.blob_sha ORDER BY 1)
            FROM fused f
            JOIN chunks c ON c.id = f.id
            JOIN blobs b ON b.sha = c.blob_sha
            ORDER BY f.score DESC
            """, conn, tx);
        cmd.Parameters.Add(new NpgsqlParameter("worktree", NpgsqlDbType.Text) { Value = (object?)worktreePath ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("prefix", NpgsqlDbType.Text) { Value = (object?)pathPrefix ?? DBNull.Value });
        cmd.Parameters.AddWithValue("embedding", new Vector(embedding));
        cmd.Parameters.AddWithValue("query", query);
        cmd.Parameters.AddWithValue("limit", Math.Clamp(limit, 1, 50));

        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            hits.Add(new SearchHit(
                Convert.ToDouble(r.GetValue(0)), r.GetString(1), r.GetInt32(2), r.GetInt32(3), r.GetString(4),
                r.IsDBNull(5) ? null : r.GetString(5), r.GetFieldValue<string[]>(6)));
        }
        return hits;
    }
}
