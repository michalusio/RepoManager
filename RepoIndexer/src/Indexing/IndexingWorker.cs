using System.Text;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using RepoIndexer.Configuration;
using RepoIndexer.Git;
using RepoIndexer.Storage;

namespace RepoIndexer.Indexing;

/// <summary>
/// Single consumer of <see cref="IndexQueue"/>. For each request it diffs the worktree's current
/// { path -> blob } snapshot against the DB and only chunks/embeds blobs the DB has never seen.
/// </summary>
public sealed class IndexingWorker(
    IndexQueue queue,
    WorktreeRegistry registry,
    RepositoryCatalog catalog,
    WorktreeDiscovery discovery,
    WorkingTreeSnapshotter snapshotter,
    FileClassifier classifier,
    GitCli git,
    IChunker chunker,
    SymbolExtractor symbolExtractor,
    IEmbeddingGenerator<string, Embedding<float>> embedder,
    IndexStore store,
    IOptions<IndexerOptions> options,
    ILogger<IndexingWorker> logger) : BackgroundService
{
    private readonly IndexerOptions _o = options.Value;

    // Worktrees already checked for out-of-date index format in this process (single worker thread, no locking).
    private readonly HashSet<int> _formatChecked = [];

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        _ = PeriodicReconcileAsync(ct);

        // This loop is the ONLY writer to blobs/chunks/worktree_files. That is what makes the garbage collection
        // in ReconcileRepositoryAsync safe (no half-inserted blob can be collected). Don't parallelize it
        // without reworking GC.
        await foreach (var item in queue.ReadAllAsync(ct))
        {
            var request = item.Request;
            try
            {
                if (request.WorktreePath is null) await ReconcileRepositoryAsync(request.RepoPath, ct);
                else await IndexWorktreeAsync(request.WorktreePath, ct);

                foreach (var waiter in item.Waiters) waiter.TrySetResult();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                foreach (var waiter in item.Waiters) waiter.TrySetCanceled(ct);
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Indexing failed for {Request}", request);
                foreach (var waiter in item.Waiters) waiter.TrySetException(ex);
            }
        }
    }

    private async Task PeriodicReconcileAsync(CancellationToken ct)
    {
        foreach (var repo in catalog.All) queue.Enqueue(new IndexRequest(repo, null));

        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(Math.Max(1, _o.ReconcileIntervalMinutes)));
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            foreach (var repo in catalog.All) queue.Enqueue(new IndexRequest(repo, null));
    }

    private async Task ReconcileRepositoryAsync(string repoPath, CancellationToken ct)
    {
        // An auto-registered repository that was deleted (temp clone, removed checkout) is forgotten with all its data.
        if (catalog.IsAutoRegistered(repoPath) && !Directory.Exists(repoPath))
        {
            logger.LogInformation("Repository {Path} no longer exists; forgetting it", repoPath);
            registry.ReplaceRepository(repoPath, []);
            await catalog.ForgetAsync(repoPath, ct);
            await store.CollectGarbageAsync(ct);
            return;
        }

        var repo = await discovery.DiscoverAsync(repoPath, ct);
        var repoId = await store.EnsureRepositoryAsync(repo.CommonDir, repo.Name, ct);

        var tracked = new List<TrackedWorktree>();
        foreach (var wt in repo.Worktrees.Where(w => Directory.Exists(w.Path)))
        {
            var id = await store.UpsertWorktreeAsync(repoId, wt, ct);
            tracked.Add(new TrackedWorktree(id, repoPath, repo.CommonDir, wt));
        }

        await store.DeleteWorktreesExceptAsync(repoId, tracked.Select(t => t.Id).ToArray(), ct);
        registry.ReplaceRepository(repo.CommonDir, tracked);

        // Don't index inline: a long initial index would block urgent, waited-on requests behind it.
        // Queue each worktree instead; queries that need one jump the line (see IndexQueue).
        foreach (var wt in tracked) queue.Enqueue(new IndexRequest(repoPath, wt.Info.Path));

        var collected = await store.CollectGarbageAsync(ct);
        if (collected > 0) logger.LogInformation("Garbage-collected {Count} unreferenced blobs", collected);
    }

    private async Task IndexWorktreeAsync(string worktreePath, CancellationToken ct)
    {
        var wt = registry.Resolve(worktreePath);
        if (wt is null)
        {
            logger.LogDebug("Ignoring request for unknown worktree {Path}", worktreePath);
            return;
        }

        var started = DateTime.UtcNow;
        var current = await snapshotter.CaptureAsync(wt.Info.Path, ct);
        var stored = await store.GetWorktreeFilesAsync(wt.Id, ct);

        // After an upgrade (IndexFormat.Version bump) unchanged files must be re-processed too, once per process.
        var outdated = _formatChecked.Contains(wt.Id) ? [] : await store.GetOutdatedFilesAsync(wt.Id, ct);
        var changed = current.Where(kv => !stored.TryGetValue(kv.Key, out var sha) || sha != kv.Value || outdated.Contains(kv.Key)).ToList();
        var removed = stored.Keys.Where(p => !current.ContainsKey(p)).ToList();

        if (changed.Count == 0 && removed.Count == 0)
        {
            _formatChecked.Add(wt.Id);
            await store.MarkWorktreeIndexedAsync(wt.Id, await snapshotter.GetHeadAsync(wt.Info.Path, ct), ct);
            return;
        }

        // Blobs the DB has not seen (first path wins when the same content appears under several paths).
        var known = await store.GetExistingBlobsAsync(changed.Select(c => c.Value).Distinct().ToArray(), ct);
        var todo = changed.Where(c => known.Add(c.Value)).ToList();
        var embedded = todo.Count;

        // Chunks of many files go into ONE embedding request: collect prepared files until a request is full,
        // embed them together, store each file. (One request per file means a repository of small files costs
        // one round trip per file, however big the batch size is.)
        // A flush holds BatchSize x Concurrency chunks, so that with Concurrency > 1 it really is that many
        // parallel requests (otherwise a repository of tiny files would never have more than one batch to send).
        var flushAt = Math.Max(1, _o.Embedding.BatchSize) * Math.Max(1, _o.Embedding.Concurrency);
        var pending = new List<PreparedBlob>();
        var pendingInputs = 0;
        var chunksEmbedded = 0;
        var lastProgress = DateTime.UtcNow;

        for (var i = 0; i < todo.Count; i++)
        {
            var (path, sha) = todo[i];
            var prepared = await PrepareBlobAsync(wt.Info.Path, path, sha, ct);
            if (prepared is null) continue; // skipped file, already stored

            pending.Add(prepared);
            pendingInputs += prepared.Inputs.Length;
            if (pendingInputs < flushAt) continue;

            chunksEmbedded += await FlushAsync(pending, ct);
            pendingInputs = 0;

            if (DateTime.UtcNow - lastProgress > TimeSpan.FromSeconds(10)) // a big first index can take a long time
            {
                lastProgress = DateTime.UtcNow;
                logger.LogInformation("Indexing {Worktree}: {Done}/{Total} files, {Chunks} chunks embedded ({Rate:0.0} chunks/s)",
                    wt.Info.Path, i + 1, todo.Count, chunksEmbedded, chunksEmbedded / Math.Max(1, (lastProgress - started).TotalSeconds));
            }
        }
        chunksEmbedded += await FlushAsync(pending, ct);

        await store.ApplyFileChangesAsync(wt.Id, changed, removed, ct);
        _formatChecked.Add(wt.Id);
        await store.MarkWorktreeIndexedAsync(wt.Id, await snapshotter.GetHeadAsync(wt.Info.Path, ct), ct);

        logger.LogInformation(
            "Indexed {Worktree}: {Changed} changed, {Removed} removed, {New} new blobs embedded in {Elapsed:0.0}s",
            wt.Info.Path, changed.Count, removed.Count, embedded, (DateTime.UtcNow - started).TotalSeconds);
    }

    /// <summary>A file that has been read and chunked and only waits for its vectors.</summary>
    private sealed record PreparedBlob(
        string Sha, string? Language, long ByteSize, int LineCount,
        IReadOnlyList<Chunk> Chunks, string[] Inputs, IReadOnlyList<SymbolRecord> Symbols);

    /// <summary>Reads and chunks one file. Files that are not to be embedded are stored right away and yield null.</summary>
    private async Task<PreparedBlob?> PrepareBlobAsync(string worktreeRoot, string path, string sha, CancellationToken ct)
    {
        var fullPath = Path.Combine(worktreeRoot, path);
        var info = new FileInfo(fullPath);
        var language = classifier.DetectLanguage(path);

        if (!info.Exists)
        {
            // Index-only entry (sparse checkout / skip-worktree): the blob exists in git even though the file
            // is not on disk. Read it from the object database so it is still searchable; if that fails too
            // (object missing), store it as missing like before.
            byte[]? blobBytes = null;
            try { blobBytes = await ReadBlobAsync(worktreeRoot, sha, ct); }
            catch (GitException ex) { logger.LogDebug(ex, "Could not read blob {Sha} of {Path} from the object database", sha, path); }

            if (blobBytes is null)
            {
                await store.InsertBlobAsync(new BlobRecord(sha, language, 0, 0, "missing"), [], [], ct);
                return null;
            }

            var skip2 = classifier.ClassifyPath(path, blobBytes.Length);
            if (skip2 != SkipReason.None)
            {
                await store.InsertBlobAsync(new BlobRecord(sha, language, blobBytes.Length, 0, skip2.ToString().ToLowerInvariant()), [], [], ct);
                return null;
            }

            return await PrepareBytesAsync(path, sha, language, blobBytes, ct);
        }

        var skip = classifier.ClassifyPath(path, info.Length);
        if (skip != SkipReason.None)
        {
            await store.InsertBlobAsync(new BlobRecord(sha, language, info.Length, 0, skip.ToString().ToLowerInvariant()), [], [], ct);
            return null;
        }

        // NOTE: there is a small race between hashing and reading. Content is keyed by the SHA computed earlier;
        // if the file changed in between, the next debounced event re-indexes it under its new SHA.
        // TODO: verify by re-hashing the bytes we read (needs the same clean filters git applies).
        var bytes = await File.ReadAllBytesAsync(fullPath, ct);

        return await PrepareBytesAsync(path, sha, language, bytes, ct);
    }

    /// <summary>Classifies, chunks and prepares a blob's raw bytes (read from disk or the git object database).</summary>
    private async Task<PreparedBlob?> PrepareBytesAsync(string path, string sha, string? language, byte[] bytes, CancellationToken ct)
    {
        if (FileClassifier.LooksBinary(bytes))
        {
            await store.InsertBlobAsync(new BlobRecord(sha, language, bytes.Length, 0, "binary"), [], [], ct);
            return null;
        }

        if (_o.SkipGitLfs && LfsPointer.IsPointer(bytes))
        {
            await store.InsertBlobAsync(new BlobRecord(sha, language, bytes.Length, 0, "lfs"), [], [], ct);
            return null;
        }

        var text = Encoding.UTF8.GetString(bytes).Replace("\r\n", "\n");
        var chunks = chunker.Chunk(text, language);

        // Embedding input includes the path: helps the model ("tests/..." vs "src/..."), cheap to add.
        // Trade-off: blobs are shared across paths, so the first path seen wins. Fine for a skeleton.
        // c.Context (e.g. "namespace X > class Y") tells the model what a member chunk belongs to.
        var inputs = chunks.Select(c => c.Context is null ? $"{path}\n\n{c.Content}" : $"{path}\n{c.Context}\n\n{c.Content}").ToArray();

        var lineCount = text.Count(c => c == '\n') + 1;
        return new PreparedBlob(sha, language, bytes.Length, lineCount, chunks, inputs, symbolExtractor.Extract(text, language));
    }

    /// <summary>
    /// Reads one blob straight out of the git object database with <c>cat-file</c>. Used for index-only
    /// entries (sparse checkout, skip-worktree) whose file is not in the working tree. Content arrives as
    /// stored (clean filters already applied), so it matches what other worktrees would hash.
    /// </summary>
    private async Task<byte[]?> ReadBlobAsync(string worktreePath, string sha, CancellationToken ct)
    {
        var output = await git.RunAsync(worktreePath, ct, "cat-file", "blob", sha);
        return Encoding.UTF8.GetBytes(output);
    }

    /// <summary>Embeds every pending file's chunks together (in requests of at most BatchSize), then stores the files.</summary>
    /// <returns>Number of chunks embedded.</returns>
    private async Task<int> FlushAsync(List<PreparedBlob> pending, CancellationToken ct)
    {
        if (pending.Count == 0) return 0;

        var inputs = pending.SelectMany(b => b.Inputs).ToArray();
        var vectors = await EmbedAllAsync(inputs, ct);

        var offset = 0;
        foreach (var blob in pending)
        {
            var mine = vectors[offset..(offset + blob.Inputs.Length)];
            offset += blob.Inputs.Length;
            await store.InsertBlobAsync(
                new BlobRecord(blob.Sha, blob.Language, blob.ByteSize, blob.LineCount, null),
                blob.Chunks.Zip(mine).ToList(), blob.Symbols, ct);
        }

        pending.Clear();
        return inputs.Length;
    }

    private async Task<float[][]> EmbedAllAsync(string[] inputs, CancellationToken ct)
    {
        var batches = inputs.Chunk(Math.Max(1, _o.Embedding.BatchSize)).ToArray();
        var results = new float[batches.Length][][];

        await Parallel.ForEachAsync(
            Enumerable.Range(0, batches.Length),
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, _o.Embedding.Concurrency), CancellationToken = ct },
            async (i, token) =>
            {
                var generated = await embedder.GenerateAsync(batches[i], cancellationToken: token);
                if (generated.Count != batches[i].Length)
                    throw new InvalidOperationException($"Embedding service returned {generated.Count} vectors for {batches[i].Length} inputs.");

                var vectors = new float[generated.Count][];
                for (var j = 0; j < generated.Count; j++)
                {
                    if (generated[j].Vector.Length != _o.Embedding.Dimensions)
                        throw new InvalidOperationException(
                            $"Embedding model returned {generated[j].Vector.Length} dims but Indexer:Embedding:Dimensions is {_o.Embedding.Dimensions}.");
                    vectors[j] = generated[j].Vector.ToArray();
                }
                results[i] = vectors;
            });

        return results.SelectMany(r => r).ToArray();
    }
}
