using System.Text.Json;

namespace RepoAgent.Agent;

/// <summary>One chat tab. A chat with a <see cref="ParentId"/> is a subagent opened by that chat.</summary>
public sealed class ChatInfo(string id, string title, string? parentId)
{
    public string Id { get; } = id;
    public string Title { get; set; } = title;
    public string? ParentId { get; } = parentId;
    /// <summary>Task a subagent tab starts with (consumed by the tab when it first renders).</summary>
    public string? InitialPrompt { get; set; }
    /// <summary>Completed with the subagent's final answer once it is finished.</summary>
    public TaskCompletionSource<string>? Done { get; set; }
    public bool Busy { get; set; }
    /// <summary>Finished or needs the user while its tab was not in view; the tab flashes until opened.</summary>
    public bool Attention { get; set; }
    public Action? Stop { get; set; }
}

/// <summary>
/// Per-circuit state: the open chat tabs. Each top-level tab is one session (its own conversation, persisted under LocalAppData);
/// subagents are sub-tabs belonging to the session that spawned them.
/// </summary>
public sealed class ChatHost
{
    private static readonly string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RepoAgent");
    private static readonly string Dir = Path.Combine(Root, "chats");

    private sealed record ChatDto(string Id, string Title, string? ParentId);

    private readonly object _lock = new();
    private readonly List<ChatInfo> _chats = [];
    private bool _init;

    public event Action? Changed;
    /// <summary>Id of the tab in view ("MCP"/"Prompt" for the other tabs).</summary>
    public string ActiveId { get; set; } = "";
    public IReadOnlyList<ChatInfo> Chats { get { lock (_lock) return [.. _chats]; } }

    public void NotifyChanged() => Changed?.Invoke();

    public string ChatFile(string chatId) => Path.Combine(Dir, chatId + ".json");

    private static string NewId() => Guid.NewGuid().ToString("N")[..8];

    public void Init()
    {
        if (_init) return;
        _init = true;
        try
        {
            var index = Path.Combine(Dir, "index.json");
            var legacy = Path.Combine(Root, "session.json");
            if (!File.Exists(index) && File.Exists(legacy))
            {
                Directory.CreateDirectory(Dir);
                File.Copy(legacy, ChatFile("main"), overwrite: true);
                File.WriteAllText(index, JsonSerializer.Serialize(new List<ChatDto> { new("main", "Session 1", null) }));
            }
            if (File.Exists(index))
                lock (_lock)
                    _chats.AddRange((JsonSerializer.Deserialize<List<ChatDto>>(File.ReadAllText(index)) ?? [])
                        .Select(c => new ChatInfo(c.Id, c.Title, c.ParentId)));
        }
        catch { /* start fresh */ }
        if (_chats.Count == 0) AddChat();
    }

    /// <summary>Starts a new session (a new top-level tab).</summary>
    public ChatInfo AddChat()
    {
        ChatInfo info;
        lock (_lock)
        {
            info = new ChatInfo(NewId(), $"Session {_chats.Count(c => c.ParentId is null) + 1}", null);
            _chats.Add(info);
        }
        SaveIndex();
        Changed?.Invoke();
        return info;
    }

    /// <summary>Closes a session and its subagents, deleting their saved conversations.</summary>
    public void Close(string id)
    {
        List<ChatInfo> gone;
        lock (_lock)
        {
            gone = [.. _chats.Where(c => c.Id == id || c.ParentId == id)];
            foreach (var c in gone) _chats.Remove(c);
        }
        foreach (var c in gone)
        {
            c.Done?.TrySetResult("The subagent tab was closed by the user before it finished.");
            try { File.Delete(ChatFile(c.Id)); } catch { }
        }
        if (Chats.Count == 0) AddChat(); else { SaveIndex(); Changed?.Invoke(); }
    }

    /// <summary>Opens a subagent tab running <paramref name="task"/> and returns its final answer.</summary>
    public async Task<string> RunSubagentAsync(string parentId, string title, string task, CancellationToken ct)
    {
        var info = new ChatInfo(NewId(), title, parentId)
        {
            InitialPrompt = task,
            Done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        lock (_lock)
        {
            // Sub-tabs sit right after their parent (and its earlier sub-tabs).
            var at = _chats.FindLastIndex(c => c.ParentId == parentId);
            if (at < 0) at = _chats.FindIndex(c => c.Id == parentId);
            _chats.Insert(at < 0 ? _chats.Count : at + 1, info);
        }
        SaveIndex();
        Changed?.Invoke();
        using var reg = ct.Register(() => { info.Stop?.Invoke(); info.Done.TrySetCanceled(ct); });
        return await info.Done.Task;
    }

    public void SaveIndex()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(Path.Combine(Dir, "index.json"),
                JsonSerializer.Serialize(Chats.Select(c => new ChatDto(c.Id, c.Title, c.ParentId)).ToList()));
        }
        catch { /* best-effort */ }
    }
}
