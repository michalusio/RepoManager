-- RepoIndexer schema. Idempotent; executed on startup by SchemaInitializer.
-- {{EMBEDDING_DIMENSIONS}} is substituted from configuration (Indexer:Embedding:Dimensions).
--
-- Core idea: content is addressed by git blob SHA. Worktrees of the same repo share most files, so a blob
-- is chunked + embedded once and merely *referenced* by every (worktree, path) that contains it.

CREATE EXTENSION IF NOT EXISTS vector;
CREATE EXTENSION IF NOT EXISTS pg_trgm;   -- fast substring matching for find_symbol

CREATE TABLE IF NOT EXISTS repositories (
    id          serial PRIMARY KEY,
    common_dir  text        NOT NULL UNIQUE,      -- absolute path of the shared .git directory
    name        text        NOT NULL,
    created_at  timestamptz NOT NULL DEFAULT now()
);

-- true = registered on first use by an agent (Indexer:AutoRegister), restored on startup; false = from configuration.
ALTER TABLE repositories ADD COLUMN IF NOT EXISTS auto_registered boolean NOT NULL DEFAULT false;

CREATE TABLE IF NOT EXISTS worktrees (
    id              serial PRIMARY KEY,
    repository_id   int         NOT NULL REFERENCES repositories(id) ON DELETE CASCADE,
    path            text        NOT NULL UNIQUE,
    branch          text,                          -- null when detached
    head_commit     text,
    is_main         boolean     NOT NULL DEFAULT false,
    last_indexed_at timestamptz
);

CREATE TABLE IF NOT EXISTS blobs (
    sha            text PRIMARY KEY,                -- git blob SHA (as `git hash-object` would produce)
    language       text,
    byte_size      bigint      NOT NULL,
    line_count     int         NOT NULL DEFAULT 0,
    skipped_reason text,                            -- 'binary' | 'too_large' | 'sensitive' | 'excluded' | null
    indexed_at     timestamptz NOT NULL DEFAULT now()
);

-- Which chunker/extractor generation produced this blob's rows (see IndexFormat.Version in code).
-- Older blobs are re-processed once. Default 0 also covers databases created before this column existed.
ALTER TABLE blobs ADD COLUMN IF NOT EXISTS index_version int NOT NULL DEFAULT 0;

CREATE TABLE IF NOT EXISTS chunks (
    id          bigserial PRIMARY KEY,
    blob_sha    text   NOT NULL REFERENCES blobs(sha) ON DELETE CASCADE,
    ordinal     int    NOT NULL,
    start_line  int    NOT NULL,                    -- 1-based, inclusive
    end_line    int    NOT NULL,                    -- 1-based, inclusive
    symbol      text,                               -- enclosing symbol, once a syntax-aware chunker exists
    content     text   NOT NULL,
    embedding   vector({{EMBEDDING_DIMENSIONS}}) NOT NULL,
    -- symbol is searchable too: a query for "RetryPolicy" also finds members whose text never repeats the type name.
    tsv         tsvector GENERATED ALWAYS AS (to_tsvector('simple', coalesce(symbol, '') || ' ' || content)) STORED,
    -- 'simple' doesn't split camelCase/snake_case identifiers, so "Step3" or "connection_retry" would not match.
    -- Split them in SQL: insert a space between lower/upper transitions and at '_' and '.', with the whole
    -- identifier kept as one token too (so an exact "Step3" still hits after prefixing).
    ident_tsv   tsvector GENERATED ALWAYS AS (
                    to_tsvector('simple',
                        regexp_replace(regexp_replace(coalesce(symbol, '') || ' ' || content,
                            '([a-z0-9])([A-Z])', '\1 \2', 'g'),
                            '[_.]', ' ', 'g'))) STORED,
    UNIQUE (blob_sha, ordinal)
);

-- CREATE TABLE IF NOT EXISTS leaves an existing chunks table untouched; older databases need the column added.
-- ADD COLUMN IF NOT EXISTS computes it for existing rows on the spot (Postgres rewrites the table), and the
-- GIN index is created after by the CREATE INDEX below.
ALTER TABLE chunks ADD COLUMN IF NOT EXISTS ident_tsv tsvector GENERATED ALWAYS AS (
    to_tsvector('simple',
        regexp_replace(regexp_replace(coalesce(symbol, '') || ' ' || content,
            '([a-z0-9])([A-Z])', '\1 \2', 'g'),
            '[_.]', ' ', 'g'))) STORED;

CREATE INDEX IF NOT EXISTS chunks_embedding_hnsw ON chunks USING hnsw (embedding vector_cosine_ops);
CREATE INDEX IF NOT EXISTS chunks_tsv_gin        ON chunks USING gin (tsv);
CREATE INDEX IF NOT EXISTS chunks_idents_gin    ON chunks USING gin (ident_tsv);CREATE INDEX IF NOT EXISTS chunks_blob_sha       ON chunks (blob_sha);

-- One row per declaration (C# today), independent of chunking. Powers find_symbol.
CREATE TABLE IF NOT EXISTS symbols (
    id             bigserial PRIMARY KEY,
    blob_sha       text NOT NULL REFERENCES blobs(sha) ON DELETE CASCADE,
    name           text NOT NULL,
    qualified_name text NOT NULL,
    kind           text NOT NULL,
    signature      text,
    start_line     int  NOT NULL,
    end_line       int  NOT NULL
);

CREATE INDEX IF NOT EXISTS symbols_blob_sha   ON symbols (blob_sha);
CREATE INDEX IF NOT EXISTS symbols_name_lower ON symbols (lower(name));
CREATE INDEX IF NOT EXISTS symbols_qname_trgm ON symbols USING gin (lower(qualified_name) gin_trgm_ops);

-- Which blob each path in each worktree currently points at (working tree state, including uncommitted edits).
CREATE TABLE IF NOT EXISTS worktree_files (
    worktree_id int  NOT NULL REFERENCES worktrees(id) ON DELETE CASCADE,
    path        text NOT NULL,                      -- repo-relative, forward slashes
    blob_sha    text NOT NULL REFERENCES blobs(sha),
    PRIMARY KEY (worktree_id, path)
);

CREATE INDEX IF NOT EXISTS worktree_files_blob_sha ON worktree_files (blob_sha);
