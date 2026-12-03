using Npgsql;
using NpgsqlTypes;

namespace RepoManager.Search;

public sealed record SymbolHit(
    string QualifiedName,
    string Kind,
    string? Signature,
    string Language,
    int StartLine,
    int EndLine,
    /// <summary>Paths declaring it (plain repo-relative when scoped to one worktree, otherwise "worktree|path").</summary>
    IReadOnlyList<string> Locations);

/// <summary>Declaration lookup over the <c>symbols</c> table: exact where possible, substring as a fallback.</summary>
public sealed class SymbolService(NpgsqlDataSource db)
{
    public async Task<IReadOnlyList<SymbolHit>> FindAsync(
        string name, string? kind, string? worktreePath, string? pathPrefix, int limit, CancellationToken ct)
    {
        var q = name.Trim().ToLowerInvariant();
        if (q.Length == 0) return [];

        // Escape LIKE wildcards in user input.
        var like = q.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

        // Rank: 0 exact simple name, 1 qualified name equals / ends with ".<query>" (e.g. "Pipeline.Step3"),
        // 2 simple name prefix, 3 any substring of the qualified name. Types before members within a rank.
        await using var cmd = db.CreateCommand("""
            WITH scope AS (
                SELECT wf.blob_sha, wt.path AS worktree, wf.path
                FROM worktree_files wf
                JOIN worktrees wt ON wt.id = wf.worktree_id
                WHERE (@worktree::text IS NULL OR wt.path = @worktree)
                  AND (@prefix::text IS NULL OR starts_with(wf.path, @prefix))
            )
            SELECT s.qualified_name, s.kind, s.signature, COALESCE(b.language, ''), s.start_line, s.end_line,
                   ARRAY(SELECT CASE WHEN @worktree::text IS NOT NULL THEN sc.path ELSE sc.worktree || '|' || sc.path END
                         FROM scope sc WHERE sc.blob_sha = s.blob_sha ORDER BY 1)
            FROM symbols s
            JOIN blobs b ON b.sha = s.blob_sha
            WHERE s.blob_sha IN (SELECT blob_sha FROM scope)
              AND (@kind::text IS NULL OR s.kind = @kind)
              AND lower(s.qualified_name) LIKE '%' || @like || '%' ESCAPE '\'
            ORDER BY
              CASE
                WHEN lower(s.name) = @q THEN 0
                WHEN lower(s.qualified_name) = @q OR lower(s.qualified_name) LIKE '%.' || @like ESCAPE '\' THEN 1
                WHEN lower(s.name) LIKE @like || '%' ESCAPE '\' THEN 2
                ELSE 3
              END,
              CASE WHEN s.kind IN ('class', 'struct', 'interface', 'record', 'record struct', 'enum', 'delegate') THEN 0 ELSE 1 END,
              length(s.qualified_name), s.qualified_name, s.start_line
            LIMIT @limit
            """);
        cmd.Parameters.AddWithValue("q", q);
        cmd.Parameters.AddWithValue("like", like);
        cmd.Parameters.Add(new NpgsqlParameter("kind", NpgsqlDbType.Text) { Value = (object?)kind?.Trim().ToLowerInvariant() ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("worktree", NpgsqlDbType.Text) { Value = (object?)worktreePath ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("prefix", NpgsqlDbType.Text) { Value = (object?)pathPrefix ?? DBNull.Value });
        cmd.Parameters.AddWithValue("limit", Math.Clamp(limit, 1, 100));

        var hits = new List<SymbolHit>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            hits.Add(new SymbolHit(
                r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetString(3),
                r.GetInt32(4), r.GetInt32(5), r.GetFieldValue<string[]>(6)));
        }
        return hits;
    }
}
