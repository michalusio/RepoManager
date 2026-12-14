# RepoManager

Two independent .NET apps in one solution (`RepoManager.slnx`). Neither references the other; they only meet over MCP.

| Project | What it is | Default URL | Run |
|---|---|---|---|
| [`RepoIndexer`](#repoindexer) | MCP server that indexes git repositories into Postgres/pgvector | http://127.0.0.1:5199 | `dotnet run --project RepoIndexer` |
| [`RepoAgent`](#repoagent) | Blazor agent harness for running custom models, with MCP servers and built-in tools | http://127.0.0.1:5200 | `dotnet run --project RepoAgent` |

To let the agent search code, add the indexer in RepoAgent's MCP tab as an HTTP server:
`http://127.0.0.1:5199/mcp?worktree=<path>`.

# RepoAgent

A chat UI (Blazor Server) that runs an agent loop against any OpenAI-compatible or Ollama chat model.

- **Model**: `Agent:Chat` in `RepoAgent/appsettings.json` (`Provider`, `Endpoint`, `Model`, timeouts, request cap per
  turn, context window for the usage bar). API key: `dotnet user-secrets set Agent:Chat:ApiKey <key>` (run in `RepoAgent/`).
- **Tools**: built-in `Read`, `Glob`, `Grep`, `Edit`, `Write` and `Run`, plus any MCP server (Streamable HTTP or stdio)
  added in the MCP tab. Each tool or server is `Enabled`, `Ask` (approve every call) or `Disabled`; idle/max timeouts
  are configurable, and secrets in tool output are redacted.
- **Settings**: system prompt, reasoning effort, MCP servers and working directory are saved to
  `RepoAgent/agent-settings.json` (git-ignored, API authorization headers are stored in plain text). The chat session
  is kept in `%LOCALAPPDATA%\RepoAgent\session.json`.

# RepoIndexer

Watches local git repositories (all worktrees), keeps a hybrid vector + full-text index of their working-tree
content in Postgres/pgvector, and exposes it to LLM agents as an MCP server.


### Run

Prerequisite: Docker (for Postgres and, optionally, Ollama). Then:

```bash
# set Indexer:Repositories in appsettings.json (or env: Indexer__Repositories__0=C:/path/to/repo)
dotnet run --project RepoIndexer
```

That's all. On startup RepoIndexer, in order:

1. **Starts what's missing** (`Infrastructure:AutoStartDockerCompose`, on by default): runs
   `docker compose up -d --wait` for Postgres, and for Ollama when it is the embedding provider, but only for
   services on this machine that don't already answer on their port. A native Postgres/Ollama is left alone.
   The first run downloads images (a few minutes). Containers keep running after the app exits; stop them with
   `docker compose down`.
2. **Checks the embedding model** (`Infrastructure:AutoPullEmbeddingModel`): with the Ollama provider, pulls
   `Indexer:Embedding:Model` if the server doesn't have it; with any provider, sends a warm-up request that
   verifies the endpoint, the API key and the model's vector size.
3. Creates / upgrades the schema, then starts indexing and serving MCP.

If Postgres can't be reached the app stops with a clear message instead of a stack trace. Set
`Infrastructure:AutoStartDockerCompose=false` where there is no Docker (the Dockerfile already does).
In Visual Studio pick the **RepoIndexer** launch profile, not "Container (Dockerfile)": the file watcher
must run on the host.

`Indexer:Embedding:Provider = "Hashing"` runs fully offline (deterministic, *not* semantic): no model server
needed, useful for testing.

#### Embeddings via an OpenAI-compatible API

`Indexer:Embedding:Provider = "OpenAI"` uses any server that speaks the OpenAI embeddings API
(`POST {Endpoint}/embeddings`) — OpenAI itself, hosted gateways such as runcrate.ai, vLLM, LM Studio...:

```json
"Embedding": {
  "Provider": "OpenAI",
  "Endpoint": "https://api.runcrate.ai/v1",
  "Model": "Qwen/Qwen3-Embedding-8B",
  "Dimensions": 1024
}
```

- **API key**: `dotnet user-secrets set Indexer:Embedding:ApiKey <key>` (or the `Indexer__Embedding__ApiKey`
  environment variable, or plain `Indexer:Embedding:ApiKey` in appsettings.json). Sent as a Bearer token.
- **Dimensions** is sent as the API's `dimensions` parameter (MRL truncation) and sizes the pgvector column.
  Qwen3-Embedding-8B natively returns 4096 — more than pgvector's HNSW index supports (2000 max) — so it is
  truncated to 1024. A `Dimensions` change clears the index and re-builds it on the next startup.
- A hosted API embeds several requests in parallel, so `Concurrency` can be raised (default 4), unlike a
  CPU-bound local Ollama.

#### Tuning Ollama (embeddings)

| Setting | Value | Why |
|---|---|---|
| Endpoint | `POST /api/embed` (batch) | many texts per request; chunks of **several files** are combined into one request (`Indexer:Embedding:BatchSize`, default 32), so 40 small files are 2 requests, not 40 |
| `keep_alive` | `24h`: sent with **every request** (`Indexer:Embedding:KeepAlive`) and set on the compose server (`OLLAMA_KEEP_ALIVE`) | Ollama's default unloads the model after 5 min of idle. Per-request means it also holds for a native/remote Ollama we don't configure |
| `OLLAMA_NUM_PARALLEL` | `1` in compose (override with the env var) | explicit instead of version-dependent "auto". Pair with `Indexer:Embedding:Concurrency` (default 1) |
| Request timeout | 600 s (`RequestTimeoutSeconds`) | a batch of large chunks is serial compute on a CPU; the 100 s HttpClient default is too tight |

At startup the model is loaded (warm-up request) and its vector size is checked against `Indexer:Embedding:Dimensions`.

**Measured on a 4-core laptop CPU** (`nomic-embed-text`, 2500-character chunks, about 940 tokens each):

- Throughput was **0.5 chunks/s however the work was sent**: 64 single requests, 2 x 32, 1 x 64, 4 concurrent requests, and with `NUM_PARALLEL` unset (it resolved to one slot) or 4. The work is compute-bound, so batching saves round trips but not time, and extra parallel slots do nothing on a CPU. About 2 s per chunk means a first index of 5000 chunks takes roughly 3 hours: a **GPU** is the lever that matters. Raise `OLLAMA_NUM_PARALLEL` and `Indexer:Embedding:Concurrency` together only once the server has one.
- Unloading cost only ~0.26 s per cold start for this small model, so keep-alive is cheap insurance, not a big win.
- The compose Ollama service has **no GPU access** (`docker run --gpus all` hung on the machine this was developed on, so GPU passthrough is untested and not enabled here).
- The default model is now `snowflake-arctic-embed:33m` (arctic-embed-s, 384 dims, 512-token context): **3.6 chunks/s** on 2500-character chunks and **4.65 chunks/s** on 1200-character chunks, against 0.72 and 1.10 for `nomic-embed-text` in the same container (so roughly 5x faster; the 0.5 above was measured earlier with nomic).
- Chunks of up to `Chunking:MaxChars` (1200) are about 450 tokens, under that 512-token context; denser code could exceed it, and Ollama then truncates silently. Switching models changes the vector size; the `chunks` table is then recreated and everything re-indexed automatically on the next startup.

#### Connect an agent

Tell the server which worktree the agent works in through the MCP URL (`?worktree=` takes the worktree root, any
folder inside it, or a unique branch name; a header `X-Worktree` works too). The session then sees **only that
worktree**, uncommitted changes included, and nothing from sibling worktrees.

**Nothing has to be configured on the server first.** If the folder belongs to a git repository the server doesn't
know yet, it registers the repository on that first request (`Indexer:AutoRegister`), discovers all its worktrees
and indexes them; the answer arrives when the worktree is searchable. Auto-registered repositories are remembered in
the database and re-indexed after restarts; if one is deleted from disk it is forgotten, with its data. A new worktree
of an already known repository is just as instant: git objects are shared, only files that differ get embedded.

**What gets indexed:** the checked-out worktrees, so `master` is indexed when it is checked out (the main checkout
counts), and a branch is addressable as `?worktree=<branch>` when it is checked out in exactly one indexed worktree.
Branches that are not checked out anywhere are **not** indexed (no ref-based indexing yet).

**Explicit registration:** the MCP tool `register_repository(path)` registers the repository containing a folder,
indexes its worktrees, and returns when they are searchable. It is idempotent and honours `AllowedRoots`. Agents
can also call it instead of connecting with `?worktree=` first.

Use a **native path**: `git rev-parse --show-toplevel` prints one on every platform. (On Windows, Git Bash's
`$(pwd)` gives MSYS paths like `/tmp/x` that the server cannot map; `/c/Users/...` style is converted.)

Interactive, one worktree (stored per project directory by Claude Code):

```bash
cd /path/to/my-worktree
claude mcp add --transport http repo-indexer "http://127.0.0.1:5199/mcp?worktree=$(git rev-parse --show-toplevel)"
```

**Scripts that create a worktree, run an agent in it and delete it: don't use `mcp add`.** Pass the MCP config
for that one run instead (`--mcp-config` + `--strict-mcp-config`); nothing is stored, nothing to clean up:

```bash
wt=$(mktemp -d)/run                      # or wherever your script puts worktrees
git worktree add --detach "$wt"          # --detach: no branch left behind after removal
wt=$(git -C "$wt" rev-parse --show-toplevel)
# (paths with spaces/special characters must be URL-encoded in the query string)

# optional warm-up: registers the repo if needed and returns when the worktree is searchable
curl -fsS -X POST -H "Authorization: Bearer $(cat "$LOCALAPPDATA/RepoManager/loopback-token.txt")" \
    "http://127.0.0.1:5199/sync?worktree=$wt&timeout=300"

cfg="{\"mcpServers\":{\"repo-indexer\":{\"type\":\"http\",\"url\":\"http://127.0.0.1:5199/mcp?worktree=$wt\"}}}"
(cd "$wt" && claude --strict-mcp-config --mcp-config "$cfg" -p "$PROMPT")

git worktree remove --force "$wt"        # the server notices on its own; no unregister call needed
```

(`--strict-mcp-config` ignores every other MCP server; drop it to keep your regular ones.) Other agent frameworks:
pass the same URL as the HTTP MCP server's address. Claude Code also expands `${VAR}` in `.mcp.json`, which
could replace the generated config if you export the path in an environment variable.

**Security:** the server listens on loopback only, but anything on the machine that can reach the port can ask it
to register and read (non-sensitive, non-binary) files of any repository the user account can read. Set
`Indexer:AutoRegister:AllowedRoots` to your source folders (or `Enabled=false` and list repositories in
`Indexer:Repositories`). `?worktree=` is a guard against agents mixing worktrees up, not authentication.

#### Read-your-writes

Every tool call first forces an immediate re-scan of the worktree and waits for it (typically ~0.2 s when
nothing big changed), so an edit made a moment ago is searchable in the very next call, regardless of the
file-watcher debounce. If indexing takes longer than `Indexer:QueryFreshnessTimeoutSeconds` (a big first index),
the response comes back anyway with `indexUpToDate: false` and a `warning`.

### How it works

```
FileSystemWatcher (each worktree + shared .git dir)
   └─ debounced IndexRequest ─▶ IndexQueue ─▶ IndexingWorker
                                               ├─ git worktree list        (discover worktrees)
                                               ├─ git ls-files / hash-object (path → blob SHA, incl. dirty files)
                                               ├─ diff vs worktree_files     (what changed?)
                                               ├─ chunk + embed only blobs never seen before
                                               └─ Postgres: blobs / chunks(vector, tsvector) / worktree_files
MCP (/mcp?worktree=...): list_worktrees · search_code (vector + FTS, RRF) · find_symbol · index_status
```

#### What is not indexed

| Never | How it is handled |
|---|---|
| Binary assets: `*.png *.jpg *.jpeg *.fbx *.blend *.dds *.ttf *.otf` (`Indexer:BinaryPatterns`) | dropped from the snapshot: not hashed, not read, no database row. (An explicit list because content sniffing can't catch text formats such as ASCII FBX.) |
| Files managed by **Git LFS** (`filter=lfs` in any `.gitattributes`, incl. nested ones and `info/attributes`) (`Indexer:SkipGitLfs`) | asked from git itself (`git check-attr`), then dropped from the snapshot like the assets above |
| LFS *pointer* files without a tracking rule (safety net) | detected by content; listed with reason `lfs`, not embedded |
| Secrets (`.env`, `*.pem`, `*.key`, ...) (`Indexer:SensitivePatterns`) | listed, never embedded |
| Lock files, minified/generated code (`Indexer:ExcludePatterns`), files over `MaxFileBytes`, real binaries | listed, not embedded |

Values you put in `appsettings.json` for these lists are **added to** the built-in defaults, not substituted for them.

LFS handling is done before anything touches file content: the indexer's own git commands run with the LFS filter
neutralised (`filter.lfs.*`), so scanning never spawns `git-lfs`, never reads a large LFS file, and never copies
anything into `.git/lfs/objects` (with the filter active, `git ls-files --modified` does exactly that for an edited
LFS file). Answers are cached per worktree; editing a `.gitattributes` re-evaluates everything on the next query, and
a repository without any attributes file pays nothing. Global attribute files (`core.attributesFile`) are not consulted.

#### Chunking

| Language | Chunker | Chunk symbol |
|---|---|---|
| C# | `RoslynCSharpChunker`: one chunk per type if it fits `Chunking:MaxChars`, otherwise per member with the type header attached; small neighbours packed together | `Acme.Net.Pipeline` |
| Markdown | `MarkdownChunker`: one chunk per heading section (fenced code and front matter aware), tiny sections merged, big ones split at paragraph boundaries | heading trail, `Install > Docker` |
| everything else | `LineWindowChunker`: fixed line windows with overlap (over-long lines are split, never truncated) | none |

Each chunk's symbol is stored, searchable, and sent to the embedding model as context (e.g. a method chunk knows
its class, a Markdown chunk knows its heading trail).

Parsing is per file and syntax-only: no project or solution loading, so multi-project solutions work the same as
single projects. The path tells you the project; the same type name in two projects gives two hits.

#### `find_symbol`

A `symbols` table has one row per C# declaration (types, methods, constructors, properties, fields, events,
indexers, operators, enum members) with qualified name, kind, signature and exact line range, independent of how
the file was chunked. `find_symbol("Pipeline.Step3")` ranks: exact simple name, qualified-name suffix, name prefix,
substring; types before members. Markdown headings are not symbols (use `search_code`).

#### Changing the chunkers

Bump `IndexFormat.Version` when chunking or symbol extraction changes. Blobs stored with an older version are
re-chunked and re-embedded once at the next scan (git hashes don't change when *we* change, so nothing else would
revisit them).

Content is keyed by **git blob SHA**, so a file identical across N worktrees is embedded once; switching
branches only embeds blobs that are genuinely new. Watcher events are only hints. The truth always comes
from git, and a periodic reconcile covers dropped events.

| Path | Purpose |
|---|---|
| `RepoIndexer/db/schema.sql` | Tables + HNSW / GIN indexes |
| `RepoIndexer/src/Git` | git CLI wrapper, worktree discovery, working-tree snapshot |
| `RepoIndexer/src/Watching` | File-system watchers → debounced requests |
| `RepoIndexer/src/Indexing` | Queue, worker, chunker, file classification, worktree registry |
| `RepoIndexer/src/Storage` | Npgsql data access |
| `RepoIndexer/src/Search` | Hybrid retrieval |
| `RepoIndexer/src/Mcp` | Agent-facing tools |
