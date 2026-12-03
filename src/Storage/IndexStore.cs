using Npgsql;
using NpgsqlTypes;
using Pgvector;
using RepoManager.Git;
using RepoManager.Indexing;

namespace RepoManager.Storage;

public sealed record BlobRecord(string Sha, string? Language, long ByteSize, int LineCount, string? SkippedReason);

public sealed record WorktreeSummary(
    string Repository, string Path, string? Branch, string? HeadCommit, bool IsMain, DateTime? LastIndexedAt, long FileCount);

public sealed record FileEntry(string BlobSha, string? SkippedReason, string? Language);

/// <summary>All Postgres access. Plain Npgsql + SQL keeps vector/FTS queries explicit and tunable.</summary>
public sealed class IndexStore(NpgsqlDataSource db)
{
    public async Task<int> EnsureRepositoryAsync(string commonDir, string name, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand("""
            INSERT INTO repositories (common_dir, name) VALUES (@dir, @name)
            ON CONFLICT (common_dir) DO UPDATE SET name = EXCLUDED.name
            RETURNING id
            """);
        cmd.Parameters.AddWithValue("dir", commonDir);
        cmd.Parameters.AddWithValue("name", name);
        return (int)(await cmd.ExecuteScalarAsync(ct))!;
    }

    public async Task MarkAutoRegisteredAsync(string commonDir, string name, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand("""
            INSERT INTO repositories (common_dir, name, auto_registered) VALUES (@dir, @name, true)
            ON CONFLICT (common_dir) DO NOTHING
            """);
        cmd.Parameters.AddWithValue("dir", commonDir);
        cmd.Parameters.AddWithValue("name", name);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<IReadOnlyList<string>> GetAutoRegisteredRepositoriesAsync(CancellationToken ct)
    {
        var result = new List<string>();
        await using var cmd = db.CreateCommand("SELECT common_dir FROM repositories WHERE auto_registered");
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) result.Add(r.GetString(0));
        return result;
    }

    /// <summary>Deletes a repository with its worktrees and file mappings (blobs are collected separately).</summary>
    public async Task DeleteRepositoryAsync(string commonDir, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand("DELETE FROM repositories WHERE common_dir = @dir");
        cmd.Parameters.AddWithValue("dir", commonDir);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<int> UpsertWorktreeAsync(int repositoryId, WorktreeInfo wt, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand("""
            INSERT INTO worktrees (repository_id, path, branch, head_commit, is_main)
            VALUES (@repo, @path, @branch, @head, @main)
            ON CONFLICT (path) DO UPDATE SET
                repository_id = EXCLUDED.repository_id, branch = EXCLUDED.branch,
                head_commit = EXCLUDED.head_commit, is_main = EXCLUDED.is_main
            RETURNING id
            """);
        cmd.Parameters.AddWithValue("repo", repositoryId);
        cmd.Parameters.AddWithValue("path", wt.Path);
        cmd.Parameters.Add(new NpgsqlParameter("branch", NpgsqlDbType.Text) { Value = (object?)wt.Branch ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("head", NpgsqlDbType.Text) { Value = (object?)wt.HeadCommit ?? DBNull.Value });
        cmd.Parameters.AddWithValue("main", wt.IsMain);
        return (int)(await cmd.ExecuteScalarAsync(ct))!;
    }

    public async Task DeleteWorktreesExceptAsync(int repositoryId, int[] keepIds, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand("DELETE FROM worktrees WHERE repository_id = @repo AND NOT (id = ANY(@keep))");
        cmd.Parameters.AddWithValue("repo", repositoryId);
        cmd.Parameters.AddWithValue("keep", keepIds);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<Dictionary<string, string>> GetWorktreeFilesAsync(int worktreeId, CancellationToken ct)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        await using var cmd = db.CreateCommand("SELECT path, blob_sha FROM worktree_files WHERE worktree_id = @id");
        cmd.Parameters.AddWithValue("id", worktreeId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) result[r.GetString(0)] = r.GetString(1);
        return result;
    }

    public async Task<FileEntry?> GetFileAsync(int worktreeId, string path, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand("""
            SELECT b.sha, b.skipped_reason, b.language
            FROM worktree_files wf JOIN blobs b ON b.sha = wf.blob_sha
            WHERE wf.worktree_id = @id AND wf.path = @path
            """);
        cmd.Parameters.AddWithValue("id", worktreeId);
        cmd.Parameters.AddWithValue("path", path);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct)
            ? new FileEntry(r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2))
            : null;
    }

    /// <summary>Files of a worktree whose blob predates the current <see cref="IndexFormat.Version"/>.</summary>
    public async Task<HashSet<string>> GetOutdatedFilesAsync(int worktreeId, CancellationToken ct)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        await using var cmd = db.CreateCommand("""
            SELECT wf.path FROM worktree_files wf JOIN blobs b ON b.sha = wf.blob_sha
            WHERE wf.worktree_id = @id AND b.index_version < @version
            """);
        cmd.Parameters.AddWithValue("id", worktreeId);
        cmd.Parameters.AddWithValue("version", IndexFormat.Version);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) result.Add(r.GetString(0));
        return result;
    }

    /// <summary>Blobs that are already indexed *with the current chunker/extractor generation*.</summary>
    public async Task<HashSet<string>> GetExistingBlobsAsync(string[] shas, CancellationToken ct)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (shas.Length == 0) return result;
        await using var cmd = db.CreateCommand("SELECT sha FROM blobs WHERE sha = ANY(@shas) AND index_version >= @version");
        cmd.Parameters.AddWithValue("shas", shas);
        cmd.Parameters.AddWithValue("version", IndexFormat.Version);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) result.Add(r.GetString(0));
        return result;
    }

    /// <summary>Inserts a blob, or replaces the chunks/symbols of an out-of-date one. Idempotent.</summary>
    public async Task InsertBlobAsync(
        BlobRecord blob, IReadOnlyList<(Chunk Chunk, float[] Vector)> chunks, IReadOnlyList<SymbolRecord> symbols, CancellationToken ct)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        await using (var cmd = new NpgsqlCommand("""
            INSERT INTO blobs (sha, language, byte_size, line_count, skipped_reason, index_version)
            VALUES (@sha, @lang, @size, @lines, @skip, @version)
            ON CONFLICT (sha) DO UPDATE SET
                language = EXCLUDED.language, byte_size = EXCLUDED.byte_size, line_count = EXCLUDED.line_count,
                skipped_reason = EXCLUDED.skipped_reason, index_version = EXCLUDED.index_version, indexed_at = now();
            DELETE FROM chunks  WHERE blob_sha = @sha;
            DELETE FROM symbols WHERE blob_sha = @sha;
            """, conn, tx))
        {
            cmd.Parameters.AddWithValue("sha", blob.Sha);
            cmd.Parameters.Add(new NpgsqlParameter("lang", NpgsqlDbType.Text) { Value = (object?)blob.Language ?? DBNull.Value });
            cmd.Parameters.AddWithValue("size", blob.ByteSize);
            cmd.Parameters.AddWithValue("lines", blob.LineCount);
            cmd.Parameters.Add(new NpgsqlParameter("skip", NpgsqlDbType.Text) { Value = (object?)blob.SkippedReason ?? DBNull.Value });
            cmd.Parameters.AddWithValue("version", IndexFormat.Version);
            await cmd.ExecuteNonQueryAsync(ct);
        }

        // TODO: switch to binary COPY for large files / initial bulk index.
        var batch = new NpgsqlBatch(conn, tx);
        foreach (var (chunk, vector) in chunks)
        {
            var c = new NpgsqlBatchCommand("""
                INSERT INTO chunks (blob_sha, ordinal, start_line, end_line, symbol, content, embedding)
                VALUES (@sha, @ord, @start, @end, @sym, @content, @emb)
                """);
            c.Parameters.AddWithValue("sha", blob.Sha);
            c.Parameters.AddWithValue("ord", chunk.Ordinal);
            c.Parameters.AddWithValue("start", chunk.StartLine);
            c.Parameters.AddWithValue("end", chunk.EndLine);
            c.Parameters.Add(new NpgsqlParameter("sym", NpgsqlDbType.Text) { Value = (object?)chunk.Symbol ?? DBNull.Value });
            c.Parameters.AddWithValue("content", chunk.Content.Replace("\0", ""));
            c.Parameters.AddWithValue("emb", new Vector(vector));
            batch.BatchCommands.Add(c);
        }
        foreach (var s in symbols)
        {
            var c = new NpgsqlBatchCommand("""
                INSERT INTO symbols (blob_sha, name, qualified_name, kind, signature, start_line, end_line)
                VALUES (@sha, @name, @qname, @kind, @sig, @start, @end)
                """);
            c.Parameters.AddWithValue("sha", blob.Sha);
            c.Parameters.AddWithValue("name", s.Name);
            c.Parameters.AddWithValue("qname", s.QualifiedName);
            c.Parameters.AddWithValue("kind", s.Kind);
            c.Parameters.Add(new NpgsqlParameter("sig", NpgsqlDbType.Text) { Value = (object?)s.Signature ?? DBNull.Value });
            c.Parameters.AddWithValue("start", s.StartLine);
            c.Parameters.AddWithValue("end", s.EndLine);
            batch.BatchCommands.Add(c);
        }
        if (batch.BatchCommands.Count > 0) await batch.ExecuteNonQueryAsync(ct);

        await tx.CommitAsync(ct);
    }

    public async Task ApplyFileChangesAsync(
        int worktreeId, IReadOnlyList<KeyValuePair<string, string>> upserts, IReadOnlyList<string> removals, CancellationToken ct)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        if (removals.Count > 0)
        {
            await using var del = new NpgsqlCommand("DELETE FROM worktree_files WHERE worktree_id = @id AND path = ANY(@paths)", conn, tx);
            del.Parameters.AddWithValue("id", worktreeId);
            del.Parameters.AddWithValue("paths", removals.ToArray());
            await del.ExecuteNonQueryAsync(ct);
        }

        if (upserts.Count > 0)
        {
            await using var up = new NpgsqlCommand("""
                INSERT INTO worktree_files (worktree_id, path, blob_sha)
                SELECT @id, p, s FROM unnest(@paths, @shas) AS t(p, s)
                ON CONFLICT (worktree_id, path) DO UPDATE SET blob_sha = EXCLUDED.blob_sha
                """, conn, tx);
            up.Parameters.AddWithValue("id", worktreeId);
            up.Parameters.AddWithValue("paths", upserts.Select(u => u.Key).ToArray());
            up.Parameters.AddWithValue("shas", upserts.Select(u => u.Value).ToArray());
            await up.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
    }

    public async Task MarkWorktreeIndexedAsync(int worktreeId, string? head, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand("UPDATE worktrees SET last_indexed_at = now(), head_commit = COALESCE(@head, head_commit) WHERE id = @id");
        cmd.Parameters.AddWithValue("id", worktreeId);
        cmd.Parameters.Add(new NpgsqlParameter("head", NpgsqlDbType.Text) { Value = (object?)head ?? DBNull.Value });
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Deletes blobs (and their chunks, via cascade) no longer referenced by any worktree.</summary>
    public async Task<int> CollectGarbageAsync(CancellationToken ct)
    {
        await using var cmd = db.CreateCommand("""
            DELETE FROM blobs b
            WHERE NOT EXISTS (SELECT 1 FROM worktree_files wf WHERE wf.blob_sha = b.sha)
            """);
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<IReadOnlyList<WorktreeSummary>> ListWorktreesAsync(CancellationToken ct)
    {
        var result = new List<WorktreeSummary>();
        await using var cmd = db.CreateCommand("""
            SELECT r.name, w.path, w.branch, w.head_commit, w.is_main, w.last_indexed_at,
                   (SELECT count(*) FROM worktree_files f WHERE f.worktree_id = w.id)
            FROM worktrees w JOIN repositories r ON r.id = w.repository_id
            ORDER BY r.name, w.is_main DESC, w.path
            """);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            result.Add(new WorktreeSummary(
                r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3),
                r.GetBoolean(4), r.IsDBNull(5) ? null : r.GetDateTime(5), r.GetInt64(6)));
        }
        return result;
    }
}
