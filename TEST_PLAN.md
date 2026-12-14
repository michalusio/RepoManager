# Test Plan — RepoManager (RepoAgent + RepoIndexer)

Owner: TestManager. Implemented by TestMaker 1 (RepoAgent) and TestMaker 2 (RepoIndexer).
CI runs `dotnet test RepoManager.slnx`; any test project added to the slnx is picked up automatically.

## Conventions (both makers)

- xunit, C# with implicit usings + nullable enabled, `net10.0`, project name `<Project>.Tests`, `RootNamespace` matching.
- Unit tests only: no network, no live Ollama/OpenAI, no PostgreSQL, no Docker. If a class pulls in `HttpClient` or
  `IOptions`, construct them with fakes/stubs or test the pure parts.
- Tests must be OS-agnostic (CI runs ubuntu-latest; you develop on Windows). Where behavior is OS-dependent
  (path comparison), assert per `OperatingSystem.IsWindows()` or use `PathUtil.Comparer` semantics deliberately.
- Tests that need a git repo: create a throwaway repo in `Directory.CreateTempSubdirectory()` and run real `git`
  via `Process` (git is available in CI). Clean up in `Dispose`/`finally`. Mark `[Trait("Category", "Integration")]`
  if a test shells out.
- One test class per production class (or per logical group), names `<Class>Tests`, methods describe behavior
  (`SecondOwnerIsRefusedWhileHeld`, not `Test2`).
- Before finishing: run `dotnet test <your test project> -c Release` and make everything pass.
  Do NOT run `dotnet build RepoManager.slnx` (the agent app is running and locks its output; other makers are
  building too). Build/test only your own test project.
- Communicate with TestManager, don't message each other.

## Assignment split

| Maker | Project | Modules |
|---|---|---|
| TestMaker 1 | RepoAgent.Tests (exists) | RepoAgent/src/Agent + AgentConfig helpers |
| TestMaker 2 | RepoIndexer.Tests (new; add to RepoManager.slnx — you alone edit the slnx) | RepoIndexer/src/** |

Divide each side into two PR-sized batches if it helps; commit nothing to remote, just leave the files in the tree.

---

# Part A — RepoAgent (TestMaker 1)

Existing: `FileLeasesTests` (keep as-is). Add:

### RedactingAIFunction (`Redact` is a static, pure — highest value)
- Authorization header form: `Bearer xyz`, `bearer xyz`, `token xyz`, `Basic abc==` → keeps the scheme word,
  replaces the credential with `RedactingAIFunction.Marker`, case-insensitive scheme.
- Credential shapes, one test each: `ghp_…`, `gho_…`, `github_pat_…`, `sk-…`, `sk-ant-…`, `AKIA…`, `ASIA…`,
  `xoxb-…`, `AIza…` (respect the length floors in the regex — build inputs that genuinely match).
- Private key block: `-----BEGIN … PRIVATE KEY----- … -----END … PRIVATE KEY-----` → replaced with the
  canonical redacted block; multiple blocks each redacted; Singleline so newlines inside are fine.
- Negative cases leave text untouched: ordinary prose, a plain word `bearer` with no token, short ids that don't
  meet the length floor, empty string.
- Order/interaction: a string with both an auth header and an embedded `sk-…` key ends up with both redacted.
- `InvokeCoreAsync` path (optional): wrap a stub `AIFunction` returning a string and one returning a
  `JsonElement` string, assert redaction reaches both; a non-string result passes through unchanged.

### TokenCounter
- `Count(null)` and `Count("")` == 0.
- Estimate fallback `Estimate(s)` ≈ `(len+3)/4`; check exact expected values for a few lengths (1..8 chars)
  — the formula is `(s.Length + 3) / 4`. (Used while an HF tokenizer.json is downloading or if none is found.)
- Ollama provider/model (`llama3.2:latest`): `IsExact` true via the cl100k_base approximation, `Source == "estimated (cl100k)"`, `Error` null.
- OpenAI endpoint (Endpoint host ends with openai.com) + known model: `IsExact` true, `Source == "OpenAI tiktoken"`,
  `Count` > 0 and different from the estimate for a long text. (Constructing TokenCounter against
  `TiktokenTokenizer.CreateForModel` needs no network.)
- OpenAI endpoint + unknown model: falls back to gpt-4o tokenizer without throwing.
- Non-OpenAI endpoint + non-HF model id (`gpt-4o`, `foo`): cl100k estimate as above (no error).
- Model id regex `HfModelId`: the HF load is a fire-and-forget Task — do NOT test the download; optionally test `LoadTokenizerJson` indirectly is
  out of scope.
- Test-only ctor `new TokenCounter(noTokenizer: true)` forces the estimate path (deterministic counts for compaction/session tests).

### BuiltInTools — pure/static helpers (test via reflection or, better, by invoking the public AIFunction tools
against a temp working directory; read the class first and pick whichever is cleaner)
- `SensitiveReason` behavior through the tools: blocked = `.env`, `.env.local`, `id_rsa`, `id_ed25519`,
  `.pem/.key/.pfx/.p12`, anything under `.git`, `agent-settings.json`; allowed = `.env.example`, `.env.sample`.
- Read/Edit/Write/Edit semantics: Edit fails when the file was never Read; Edit fails after the file changed
  since Read ("stale"); Read then Edit succeeds and Write of the same content is idempotent; Write to a new file
  succeeds without prior Read (check the code) but Write over existing unseen content fails.
- Read limits: binary file detection (NUL byte in first 8000 bytes) rejected or handled per the code;
  `MaxReadChars` truncation message present.
- Edit `old_string` behaviors: not found → error; not unique (appears twice) → error; expected count semantics.
- Path confinement: `../` escapes and absolute paths outside the working directory are refused.
  No working directory set → the `NoWorkingDirectory` error.
- `RequireFresh` per session: one session's Read must NOT let another session Edit (needs `SessionContext` —
  only if feasible without contortions; otherwise skip and note it).

### AgentConfig — pure logic (no MCP connections, no real files beyond temp dirs)
- `ProjectInstructions` assembly: only AGENTS.md → single block; AGENTS.md + CLAUDE.md → two sections;
  CLAUDE.md containing `@AGENTS.md` → only AGENTS.md content; AGENTS.md containing `@CLAUDE.md` → only CLAUDE.md;
  mutually importing → AGENTS.md wins; identical files → loaded once; missing/empty → "".
  (Set `WorkingDirectory` via a temp dir; the class wants `IHostEnvironment` — use `Microsoft.Extensions.Hosting`'s
  test helpers or a tiny stub of `IHostEnvironment` with a temp `ContentRootPath`.)
- `SplitArguments` quoting: `a b` → 2 args; `"c d" e` → 2 args, first keeps the space; `""` produces an empty
  argument; a lone `"` is literal; backslash/odd cases per code. (Private static — invoke via reflection.)
- `EffectiveMode`: Disabled beats Enabled, Ask beats Enabled, server mode vs tool mode combinations
  (the `Math.Max` rule). `DefaultMode(McpClientTool)` — constructing an `McpClientTool` may be hard; if so,
  test `EffectiveMode`/`OwnMode` with hand-built `McpServerConfig` + tools where possible and note what's untestable.
- `ModelChoices`/`ActiveModel`: null model → configured default; explicit model overrides; active model always
  present in choices; blank entries dropped; duplicates deduped.
- `FullSystemPromptFor` composition order: editable prompt, then harness instructions, workdir line, built-in
  instructions, MCP instructions, project instructions; empty parts skipped. Use a config with no MCP servers.
- `SetWorkingDirectoryAsync` validation: missing dir returns error and doesn't change state; normalizing
  quotes/whitespace.

### TimeoutAIFunction
Requires an `McpClientTool` inner — likely impractical. Alternative: skip the class OR (preferred) note in your
report that it needs a fake `AIFunction`; actually `DelegatingAIFunction` takes any `AIFunction`, so wrap a
stub `AIFunction` (via `AIFunctionFactory.Create` on a local method) if the class allows a non-Mcp inner at the
constructor's type level — check: the ctor takes `McpClientTool`, so if that blocks stubbing, report as
non-testable without a production change and STOP there (do not change production code).
If it is testable: idle timeout fires → returns the "was silent for" message; max timeout fires → "ran longer
than" message; completion within limits returns the inner result; progress notifications reset the idle clock.

---

# Part B — RepoIndexer (TestMaker 2)

Create `RepoIndexer.Tests` (mirror the csproj of `RepoAgent.Tests`, reference `RepoIndexer/RepoIndexer.csproj`),
add it to `RepoManager.slnx`. Suggested first batch (pure, quick):

### Git/PathUtil
- `Normalize`: trailing separator stripped, relative → absolute, forward slashes on Windows,
  MSYS drive form `/c/Users/me` → `C:/Users/me` (Windows-only assert), `/c` alone.
- `IsUnder`: nested dir true, the root itself true, sibling with common prefix (`/a/bc` vs `/a/b`) false,
  `..` escapes false, case sensitivity per OS via `Comparison`.
- `ToRepoRelative`: yields forward slashes on all OSes.

### Indexing/LfsPointer
- A real LFS pointer header (`version https://git-lfs.github.com/spec/v1` …) under 1024 bytes → true;
  just over 1024 bytes → false; different version prefix → false; empty → false; the header quoted in a long
  document (>1024) → false.

### Indexing/LfsDetector (read first; ~5KB)
- Pointer-ish content detection and attribute-driven decisions with fake inputs.

### Indexing/FileClassifier
- Classification of extensions/names per its rules (source vs doc vs binary vs generated — whatever it actually
  does; read the file and cover each branch).

### Indexing/Chunker, MarkdownChunker, RoslynCSharpChunker
- `Chunker` small-input edge cases: empty, exactly at threshold, over limit splitting.
- `MarkdownChunker`: chunks respect heading structure; a huge section splits; front matter/hierarchies per code.
- `RoslynCSharpChunker`: a small class with methods chunks per symbol ranges; multi-method class; syntax errors in
  input don't throw (parses anyway); comments/regions edges per the code.
- All chunkers: chunks are non-overlapping or overlapping exactly as designed; union covers the full text;
  chunk metadata offsets are correct (spot-check).

### Indexing/SymbolExtractor
- Extracts class/method/property names and spans from a small C# sample; empty file; duplicate names;
  partial classes; nested types.

### Indexing/IndexFormat, HashingEmbeddingGenerator
- HashingEmbeddingGenerator: deterministic (same input → same vector), different inputs differ, vector length
  constant, empty input behavior.
- IndexFormat: any serialization round-trip or constant/version checks it exposes.

### Search/SearchService + SymbolService (only the pure parts; DB calls out of scope)
- Query normalization/cleanup; result scoring/ordering helpers if any are separable.

### WorktreeDiscovery / WorktreeRegistry / IndexQueue / IndexSync
- Cover whatever logic is deterministic without a database; skip the rest.

### Integration (Category=Integration) — GitCli, WorkingTreeSnapshotter, RepositoryCatalog
- Temp git repo with 2 commits: snapshot reflects HEAD content; dirty working tree detected; `.gitattributes` LFS
  rule + pointer file goes through `LfsPointer`.

---

---

# Part C — Reasoning + peer messaging (scheduled second wave)

Split between both makers this time (TestMaker 1 knows ChatHost/AgentSession already, so it takes the larger half).

### C1 — Peer messaging & Broadcast (TestMaker 1): ChatHost + AgentSession, in RepoAgent.Tests

Construct `ChatHost` with the existing stub `IChatClient` + `AgentConfig` from `ToolsFixture`; create sessions via
its public API. Read `ChatHost.cs` (Broadcast/SendMessageAsync/Reply/Deliver/Permission/WouldDeadlock) and
`AgentSession.cs` (ReceivePeer/AskPeer/current hop) first.

- **Broadcast tool presence**: `SessionFunctions(me)` includes "Broadcast" only while `me.Group` is set;
  `BuiltInTools.ForSession` skips the Broadcast spec when the function is absent (cover if not already).
- **Broadcast errors**: no group → error text telling the agent to ask the user; empty/whitespace text; longer than
  8000 chars; hop depth > 6 → "gone on long enough" error.
- **Broadcast delivery**: reaches every *other* session of the group (not the sender, not sessions outside the
  group); each message has `Broadcast = true`, a fresh id, correct `FromId`; per-recipient first contact is held
  for user approval (Deliver returning held) while already-approved recipients get it immediately; result string
  names delivered/held sessions and the group.
- **Secret redaction in transit**: text containing e.g. `ghp_…` arrives redacted (`RedactingAIFunction.Redact`
  applied on send — assert on what the receiver sees).
- **SendMessage**: resolves target by name or id; errors for own session, empty text, >8000 chars, hop limit,
  user-blocked direction (`Permission == false`); `wait_seconds` clamp (0..600); deadlock refusal when the target
  (transitively) waits on the sender; `wait > 0` completes with the reply text when `Reply` answers; reply
  resolves exactly one waiter.
- **Reply**: unknown `message_id` → error; message not addressed to you → error; sender gone → error; empty/too
  long errors; successful reply sets `ReplyTo` and delivers back to the original sender; it also wakes a blocked
  waiter of the original message.
- **ReceivePeer rendering** (`AgentSession`): broadcast header text (`[Broadcast from session ...]` with message id
  and "sent to every session of your group"), direct message header, reply header (`[Reply from session ... to
  your message X]`); item kind "peer broadcast" vs "peer"; `AskPeer` wording for the approval prompt
  (broadcast vs direct); `PeerChoice` handling ("allowed once" etc.).
- **SetGroup**: trims/truncates names; empty/whitespace unsets the group and removes the Broadcast tool; changing
  the group rebuilds the tool set; persists via host chat index if that is observable.

### C2 — Reasoning (TestMaker 2): AgentSession run loop + AgentConfig.Effort, in RepoAgent.Tests

Use the same stub `IChatClient` style as C1 (read `TestSupport.cs` first — extend it only additively if needed;
coordinate through me if you need changes to files TestMaker 1 owns). Read `AgentSession.cs` around the run-loop
(`options.Reasoning`, `TextReasoningContent` handling) and `AgentConfig`'s `Effort` property.

- **Effort → ReasoningOptions mapping**: for each `Effort` except `Default`, the captured `ChatOptions` sent to
  the stub client carry `Reasoning.Effort = (ReasoningEffort)(effort - 1)` and `Output = ReasoningOutput.Summary`;
  `Effort.Default` sends no `Reasoning` at all. (Assert against the real `ReasoningEffort` values, not the
  arithmetic.)
- **Effort persistence**: `AgentConfig.Effort` round-trips through `Save`/`EnsureLoadedAsync`
  (temp `ContentRootPath`), default `Effort.Default`.
- **Thinking content**: a stub response containing `TextReasoningContent` becomes a "thinking" chat item with that
  text; empty/null reasoning text is skipped; consecutive reasoning chunks merge into ONE open bubble
  (CORRECTION to this plan's earlier wording: text does NOT break the thinking bubble — only tool calls and
  queued messages clear the open bubbles per kind, per the comment in AgentSession.cs; assert that documented
  behavior); reasoning is kept in the history and sent back to the model on the next turn.

  CHANGED: reasoning now passes through to the next turn. AgentSession no longer strips TextReasoningContent
  from the history (the NoReasoning helper is gone) — neither when folding a run into _history nor when
  restoring a saved session.
  (Effort persistence is unchanged: the setter saves + raises Changed, like Model, so a run that reloads the
  settings sees a change even without an explicit Save.)
- **Mixed streams**: reasoning then text then tool call ordering preserved in the session items.

Both: same conventions as before (xunit, no network, build/test only your own project, never the slnx —
the other maker is building too). TestMaker 2: add your new test files to RepoAgent.Tests, do NOT edit
TestMaker 1's existing files or RepoManager.slnx. Report to TestManager when done.

## Reporting

When done, each maker reports to TestManager: files created, tests added/passed, anything found untestable and
why. Do not fix production bugs you find; report them.