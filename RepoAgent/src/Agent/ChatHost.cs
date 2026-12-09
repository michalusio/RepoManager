using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

namespace RepoAgent.Agent;

using RepoAgent.Shared.Jev;

/// <summary>
/// App-wide owner of all sessions (top-level tabs) and their subagent sub-tabs, and the post office between sessions.
/// Singleton: sessions and their runs outlive any page/circuit. Everything persists under LocalAppData.
/// </summary>
public sealed class ChatHost(AgentConfig config, IChatClient client, IOptions<RepoAgent.Configuration.AgentOptions> options)
{
    private const int MaxHop = 10;               // depth of an unbroken agent-to-agent chain: any user message restarts the count
    private const int MaxMessageChars = 8000;
    private const int MaxWaitSeconds = 600;

    private readonly JevDecider? _jev = config.Jev;

    // JEV screening of messages between sessions, at the sender. Refusal (risky): the message is not delivered.
    // Caution (review): it is delivered, but the receiver is told to treat it with suspicion.
    // (null, null) = model off, no answer or a clean verdict.
    private (string? Refusal, string? Caution) ScreenPeer(string text)
    {
        if (_jev is not { IsEnabled: true }) return (null, null);
        var verdict = _jev.ScreenPeerMessage(text);
        if (verdict is not { } v) return (null, null);
        var note = $"[JEV: {v.Classification}" + (v.Score is { } s ? $", risk {s:0.000}" : "") + "]";
        return v.Classification switch
        {
            "risky" => ("Error: a safety check judged this message risky and it was not delivered. If that is wrong, " +
                        "say so and let the user decide how to pass the information on.\n" + note, null),
            "review" => (null, note),
            _ => (null, null),
        };
    }

    private static readonly string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RepoAgent");
    private static readonly string Dir = Path.Combine(Root, "chats");

    private sealed record ChatDto(string Id, string Title, string? ParentId, string? Group = null);

    private readonly object _lock = new();
    private readonly List<AgentSession> _chats = [];
    private bool _init;

    // Peer messaging
    private readonly ConcurrentDictionary<string, PeerMessage> _messages = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<string>> _waiters = new();
    private Dictionary<string, bool> _perm = []; // "fromId>toId" -> allowed (true) / blocked (false); absent = ask

    public event Action? Changed;
    /// <summary>Id of the tab in view ("MCP"/"Prompt" for the other tabs).</summary>
    public string ActiveId { get; set; } = "";
    public IReadOnlyList<AgentSession> Chats { get { lock (_lock) return [.. _chats]; } }

    public void NotifyChanged() => Changed?.Invoke();

    public string ChatFile(string chatId) => Path.Combine(Dir, chatId + ".json");

    private static string NewId() => Guid.NewGuid().ToString("N")[..8];

    private AgentSession Create(string id, string title, string? parentId, string? group = null) =>
        new(id, title, parentId, this, config, client, options) { Group = group };

    public void Init()
    {
        lock (_lock)
        {
            if (_init) return;
            _init = true;
        }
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
            {
                var loaded = (JsonSerializer.Deserialize<List<ChatDto>>(File.ReadAllText(index)) ?? [])
                    .Select(c => Create(c.Id, c.Title, c.ParentId, c.Group)).ToList();
                foreach (var s in loaded) s.Load();
                lock (_lock) _chats.AddRange(loaded);
            }
            var peers = Path.Combine(Dir, "peers.json");
            if (File.Exists(peers)) _perm = JsonSerializer.Deserialize<Dictionary<string, bool>>(File.ReadAllText(peers)) ?? [];
        }
        catch { /* start fresh */ }
        if (Chats.Count == 0) AddChat();
    }

    /// <summary>Starts a new session (a new top-level tab).</summary>
    public AgentSession AddChat()
    {
        AgentSession s;
        lock (_lock)
        {
            s = Create(NewId(), UniqueName($"Session {_chats.Count(c => c.ParentId is null) + 1}", null), null);
            _chats.Add(s);
        }
        SaveIndex();
        Changed?.Invoke();
        return s;
    }

    // Names are how agents address each other, so top-level names are unique. Call under no lock; takes it.
    private string UniqueName(string name, string? exceptId)
    {
        lock (_lock)
        {
            var taken = _chats.Where(c => c.ParentId is null && c.Id != exceptId).Select(c => c.Title).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!taken.Contains(name)) return name;
            for (var i = 2; ; i++) if (!taken.Contains($"{name} ({i})")) return $"{name} ({i})";
        }
    }

    public void Rename(string id, string name)
    {
        name = name.Trim();
        if (name.Length > 40) name = name[..40];
        if (name.Length == 0) return;
        AgentSession? s;
        lock (_lock) s = _chats.FirstOrDefault(c => c.Id == id && c.ParentId is null);
        if (s is null) return;
        s.Title = UniqueName(name, id);
        SaveIndex();
        Changed?.Invoke();
    }

    /// <summary>Puts a session in a group (name is trimmed and truncated; empty = no group) so it can broadcast to its peers.</summary>
    public void SetGroup(string id, string? group)
    {
        group = group?.Trim();
        if (group?.Length > 40) group = group[..40];
        AgentSession? s;
        lock (_lock) s = _chats.FirstOrDefault(c => c.Id == id && c.ParentId is null);
        if (s is null) return;
        s.Group = string.IsNullOrEmpty(group) ? null : group;
        SaveIndex();
        Changed?.Invoke();
    }

    /// <summary>Closes a session and its subagents, deleting their saved conversations.</summary>
    public void Close(string id)
    {
        List<AgentSession> gone;
        lock (_lock)
        {
            gone = [.. _chats.Where(c => c.Id == id || c.ParentId == id)];
            foreach (var c in gone) _chats.Remove(c);
        }
        foreach (var c in gone)
        {
            config.BuiltIn.ForgetReads(c.Id);
            config.BuiltIn.Leases.Release(c.Id);
            c.Done?.TrySetResult("The subagent tab was closed by the user before it finished.");
            foreach (var m in _messages.Values.Where(m => m.ToId == c.Id))
                if (_waiters.TryRemove(m.Id, out var w)) w.TrySetResult($"Session \"{c.Title}\" was closed before it replied.");
            try { File.Delete(ChatFile(c.Id)); } catch { }
        }
        if (Chats.Count == 0) AddChat(); else { SaveIndex(); Changed?.Invoke(); }
    }

    /// <summary>Opens a subagent tab running <paramref name="task"/> and returns its final answer.</summary>
    public async Task<string> RunSubagentAsync(string parentId, string title, string task, CancellationToken ct)
    {
        var s = Create(NewId(), title, parentId);
        s.InitialPrompt = task;
        s.Done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock)
        {
            // Sub-tabs sit right after their parent (and its earlier sub-tabs).
            var at = _chats.FindLastIndex(c => c.ParentId == parentId);
            if (at < 0) at = _chats.FindIndex(c => c.Id == parentId);
            _chats.Insert(at < 0 ? _chats.Count : at + 1, s);
        }
        SaveIndex();
        Changed?.Invoke();
        using var reg = ct.Register(() => { s.Stop(); s.Done.TrySetCanceled(ct); });
        s.Begin();
        return await s.Done.Task;
    }

    public void SaveIndex()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(Path.Combine(Dir, "index.json"),
                JsonSerializer.Serialize(Chats.Select(c => new ChatDto(c.Id, c.Title, c.ParentId, c.Group)).ToList()));
        }
        catch { /* best-effort */ }
    }

    // ================================================================ messaging between sessions

    /// <summary>
    /// The functions behind a top-level session's own built-in tools (see <see cref="BuiltInTools.ForSession"/>).
    /// Broadcast is only present while the session has a group; the tool set is rebuilt when that changes.
    /// </summary>
    public IReadOnlyDictionary<string, AIFunction> SessionFunctions(AgentSession me)
    {
        var f = new Dictionary<string, AIFunction>
        {
            ["Subagent"] = AIFunctionFactory.Create(
                (string task, string? title = null, CancellationToken ct = default) =>
                    RunSubagentAsync(me.Id, string.IsNullOrWhiteSpace(title) ? "Subagent" : title.Trim(), task, ct),
                "Subagent",
                "Delegate a self-contained task to a subagent. It runs in its own chat tab with the same tools and a fresh context, " +
                "and this call returns its final answer. Give it all the context it needs in 'task'; 'title' is a short tab label."),
            ["ListSessions"] = AIFunctionFactory.Create(() => ListSessions(me), "ListSessions",
                "Lists the other sessions (separate agents with their own conversations) you can message: name, id, group, status and what they last said."),
            ["SendMessage"] = AIFunctionFactory.Create((string to, string text, int wait_seconds = 0, CancellationToken ct = default) => SendMessageAsync(me, to, text, wait_seconds, ct),
                "SendMessage",
                "Sends a message to another session (by name or id). It is delivered when that session is ready; an idle session is woken up. " +
                "With wait_seconds > 0 this call waits for its reply (max 600); otherwise any reply arrives later as a message in your conversation. " +
                "The user may have to approve the first message between two sessions."),
            ["Reply"] = AIFunctionFactory.Create((string message_id, string text) => Reply(me, message_id, text), "Reply",
                "Answers a message you received from another session. message_id is the id shown in the message header."),
            ["Plan"] = AIFunctionFactory.Create((string? action = null, string? text = null, int? id = null) => PlanFor(me).Run(action, text, id), "Plan",
                "Reads or updates this session's shared work plan: the same plan object is shared with your broadcast group peers (or is " +
                "your own private plan if you have no group), and every member sees the current state. Actions: list (also the default), " +
                "add(text), start(id), finish(id), update(id, text), remove(id). Items are Pending/Active/Done. " +
                "Keep the plan current as work progresses: add items when a task splits into steps, start the one you work on, " +
                "finish items when done, update or remove stale ones."),
        };
        if (me.Group is not null)
            f["Broadcast"] = AIFunctionFactory.Create((string text) => Broadcast(me, text), "Broadcast",
                $"Sends a message to every other session of your group \"{me.Group}\" at once. Receivers see it marked as a broadcast; " +
                "they can answer with SendMessage or Reply. Use it for announcements and coordination, not for one-to-one work. " +
                "The user may still have to approve first contact to individual sessions.");
        return f;
    }

    // One shared work plan per broadcast group; group-less sessions get their own private plan. In-memory only.
    private readonly ConcurrentDictionary<string, WorkPlan> _plans = new(StringComparer.OrdinalIgnoreCase);

    private string PlanKey(AgentSession s) => s.Group ?? "session:" + s.Id;

    /// <summary>The plan shared by every session of <paramref name="me"/>'s group (its own private plan without a group).</summary>
    public WorkPlan PlanFor(AgentSession me) =>
        _plans.GetOrAdd(PlanKey(me), key =>
        {
            var p = new WorkPlan();
            // A change from any member redraws every member's view of the same plan.
            p.Changed += () =>
            {
                foreach (var c in Chats.Where(c => c.ParentId is null && string.Equals(PlanKey(c), key, StringComparison.OrdinalIgnoreCase))) c.Touch();
                NotifyChanged();
            };
            return p;
        });

    public string? TitleOf(string id) { lock (_lock) return _chats.FirstOrDefault(c => c.Id == id)?.Title; }

    private AgentSession? Find(string? id) { lock (_lock) return _chats.FirstOrDefault(c => c.Id == id && c.ParentId is null); }

    private string ListSessions(AgentSession me)
    {
        var sb = new StringBuilder();
        foreach (var s in Chats.Where(c => c.ParentId is null))
        {
            var last = s.Snapshot().History.LastOrDefault(m => m.Role == ChatRole.Assistant && m.Text.Length > 0)?.Text ?? "";
            last = last.ReplaceLineEndings(" ");
            if (last.Length > 100) last = last[..100] + "…";
            sb.AppendLine($"- \"{s.Title}\" (id {s.Id}){(s.Group is { } g ? $" [group: {g}]" : "")}{(s == me ? " [you]" : "")}: {s.Status}" + (last.Length > 0 ? $"; last said: {last}" : ""));
        }
        return sb.Length == 0 ? "(no sessions)" : sb.ToString().TrimEnd();
    }

    /// <summary>Sends one message to every other session of the sender's group. First-contact approval applies per recipient, like SendMessage.</summary>
    private string Broadcast(AgentSession from, string text)
    {
        if (from.Group is not { } group) return "Error: your session has no group. Ask the user to assign one in the tab's group picker before broadcasting.";
        if (string.IsNullOrWhiteSpace(text)) return "Error: the message is empty.";
        if (text.Length > MaxMessageChars) return $"Error: the message is too long (max {MaxMessageChars} characters).";
        text = RedactingAIFunction.Redact(text); // secrets never travel between sessions
        var (peerRefusal, peerCaution) = ScreenPeer(text);
        if (peerRefusal is not null) return peerRefusal;
        var hop = from.CurrentHop + 1;
        if (hop > MaxHop) return "Error: this conversation between sessions has gone on long enough (depth limit). Stop messaging and report to the user.";

        List<AgentSession> targets;
        lock (_lock) targets = [.. _chats.Where(c => c.ParentId is null && c != from && string.Equals(c.Group, group, StringComparison.OrdinalIgnoreCase))];
        if (targets.Count == 0) return $"Error: no other session is in group \"{group}\". Use ListSessions to see who is there.";

        var delivered = new List<string>();
        var held = new List<string>();
        foreach (var target in targets)
        {
            var m = new PeerMessage(NewId(), from.Id, from.Title, target.Id, text, hop, null, DateTime.UtcNow) { Broadcast = true, Caution = peerCaution };
            _messages[m.Id] = m;
            if (Deliver(m, target)) held.Add(target.Title); else delivered.Add(target.Title);
        }
        var names = delivered.Count > 0 ? string.Join(", ", delivered.Select(t => $"\"{t}\"")) : "";
        var note = "";
        if (held.Count > 0)
            note = $"; the user must approve first contact before it reaches {string.Join(", ", held.Select(t => $"\"{t}\""))}";
        return $"Broadcast to group \"{group}\" delivered to {targets.Count} session(s)" +
               (names.Length > 0 ? $": {names}" : "") + note + ". Any answers arrive as messages in your conversation.";
    }

    private async Task<string> SendMessageAsync(AgentSession from, string to, string text, int wait, CancellationToken ct)
    {
        AgentSession? target;
        lock (_lock)
        {
            var hits = _chats.Where(c => c.ParentId is null && (c.Id == to || string.Equals(c.Title, to, StringComparison.OrdinalIgnoreCase))).ToList();
            if (hits.Count != 1) return hits.Count == 0 ? $"Error: no session named or with id \"{to}\". Use ListSessions." : $"Error: \"{to}\" is ambiguous; use the id.";
            target = hits[0];
        }
        if (target == from) return "Error: that is your own session.";
        if (string.IsNullOrWhiteSpace(text)) return "Error: the message is empty.";
        if (text.Length > MaxMessageChars) return $"Error: the message is too long (max {MaxMessageChars} characters).";
        text = RedactingAIFunction.Redact(text).Trim(); // secrets never travel between sessions; trailing newlines are UI noise
        var (peerRefusal, peerCaution) = ScreenPeer(text);
        if (peerRefusal is not null) return peerRefusal;
        var hop = from.CurrentHop + 1;
        if (hop > MaxHop) return "Error: this conversation between sessions has gone on long enough (depth limit). Stop messaging and report to the user.";
        if (Permission(from.Id, target.Id) == false) return $"Error: the user blocked messages from you to \"{target.Title}\".";
        wait = Math.Clamp(wait, 0, MaxWaitSeconds);
        if (wait > 0 && WouldDeadlock(from, target)) return $"Error: \"{target.Title}\" is (indirectly) waiting for a reply from you, so waiting for it would deadlock. Send without waiting.";

        var m = new PeerMessage(NewId(), from.Id, from.Title, target.Id, text, hop, null, DateTime.UtcNow) { Caution = peerCaution };
        _messages[m.Id] = m;
        TaskCompletionSource<string>? tcs = null;
        if (wait > 0)
        {
            tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters[m.Id] = tcs;
            from.WaitingOn = target.Title;
            from.WaitingOnId = target.Id;
            NotifyChanged();
        }
        var held = Deliver(m, target);
        if (tcs is null)
            return $"Message {m.Id} sent to \"{target.Title}\"" + (held ? " (the user must approve first contact before it is delivered)" : "") +
                   ". Any reply arrives as a message in your conversation.";
        try
        {
            return await tcs.Task.WaitAsync(TimeSpan.FromSeconds(wait), ct);
        }
        catch (TimeoutException)
        {
            return $"No reply from \"{target.Title}\" within {wait}s. The message stays queued; a reply, if any, will arrive later as a message.";
        }
        finally
        {
            _waiters.TryRemove(m.Id, out _);
            from.WaitingOn = null;
            from.WaitingOnId = null;
            NotifyChanged();
        }
    }

    private string Reply(AgentSession from, string messageId, string text)
    {
        if (!_messages.TryGetValue(messageId, out var orig) || orig.ToId != from.Id) return $"Error: no message {messageId} was sent to you.";
        if (Find(orig.FromId) is not { } sender) return "Error: that session no longer exists.";
        if (string.IsNullOrWhiteSpace(text)) return "Error: the reply is empty.";
        if (text.Length > MaxMessageChars) return $"Error: the reply is too long (max {MaxMessageChars} characters).";
        text = RedactingAIFunction.Redact(text).Trim(); // secrets never travel between sessions; trailing newlines are UI noise
        var (peerRefusal, peerCaution) = ScreenPeer(text);
        if (peerRefusal is not null) return peerRefusal;
        var hop = from.CurrentHop + 1;
        if (hop > MaxHop) return "Error: this conversation between sessions has gone on long enough (depth limit). Stop messaging and report to the user.";
        var m = new PeerMessage(NewId(), from.Id, from.Title, sender.Id, text, hop, messageId, DateTime.UtcNow) { Caution = peerCaution };
        _messages[m.Id] = m;
        if (_waiters.TryRemove(messageId, out var w)) w.TrySetResult($"Reply from \"{from.Title}\":\n{text}"); // the sender is blocked on exactly this
        else sender.ReceivePeer(m); // replies to a message you were sent need no new permission
        return "Reply sent.";
    }

    // First message between two sessions needs the user's OK (remembered per direction).
    private bool Deliver(PeerMessage m, AgentSession target)
    {
        if (Permission(m.FromId, m.ToId) == true) { target.ReceivePeer(m); return false; }
        target.AskPeer(m);
        return true;
    }

    /// <summary>The user answered a first-contact prompt in the recipient's tab.</summary>
    public void ResolvePeerRequest(PeerMessage m, PeerChoice choice)
    {
        if (choice != PeerChoice.Once) SetPermission(m.FromId, m.ToId, choice == PeerChoice.Always);
        if (choice == PeerChoice.Block)
        {
            if (_waiters.TryRemove(m.Id, out var w)) w.TrySetResult("The user blocked this message; it was not delivered.");
            return;
        }
        if (Find(m.ToId) is { } target) target.ReceivePeer(m);
    }

    private bool? Permission(string from, string to) { lock (_perm) return _perm.TryGetValue($"{from}>{to}", out var v) ? v : null; }

    private void SetPermission(string from, string to, bool allowed)
    {
        lock (_perm) _perm[$"{from}>{to}"] = allowed;
        try
        {
            Directory.CreateDirectory(Dir);
            string json;
            lock (_perm) json = JsonSerializer.Serialize(_perm);
            File.WriteAllText(Path.Combine(Dir, "peers.json"), json);
        }
        catch { /* best-effort */ }
    }

    // Following "is waiting for a reply from" edges from the target must not lead back to the sender.
    private bool WouldDeadlock(AgentSession from, AgentSession target)
    {
        var cur = target;
        for (var i = 0; i < 32 && cur is not null; i++)
        {
            if (cur == from) return true;
            cur = Find(cur.WaitingOnId);
        }
        return false;
    }
}
