namespace RepoAgent.Agent;

public enum PlanItemStatus { Pending, Active, Done }

/// <summary>One entry of a <see cref="WorkPlan"/> (an immutable view of the item).</summary>
public sealed record PlanItem(int Id, string Text, PlanItemStatus Status);

/// <summary>
/// A shared, thread-safe work plan: ordered items with id, text and status. One plan per broadcast group
/// (see <see cref="ChatHost.PlanFor"/>) that every member of the group sees and mutates through the Plan tool.
/// In-memory only.
/// </summary>
public sealed class WorkPlan
{
    private sealed class Item
    {
        public Item(int id, string text) { Id = id; Text = text; }
        public int Id { get; }
        public string Text { get; set; }
        public PlanItemStatus Status { get; set; } = PlanItemStatus.Pending;
    }

    private readonly object _lock = new();
    private readonly List<Item> _items = [];
    private int _nextId = 1;

    public event Action? Changed;

    public IReadOnlyList<PlanItem> Items
    {
        get { lock (_lock) return [.. _items.Select(i => new PlanItem(i.Id, i.Text, i.Status))]; }
    }

    /// <summary>Runs one Plan tool action ("list"/"add"/"start"/"finish"/"update"/"remove") and returns the result text.</summary>
    public string Run(string? action, string? text, int? id)
    {
        string result;
        var mutated = true;
        lock (_lock)
        {
            switch ((action ?? "").Trim().ToLowerInvariant())
            {
                case "list":
                    result = List();
                    mutated = false;
                    break;
                case "add":
                    if (string.IsNullOrWhiteSpace(text)) { result = "Error: add needs text."; break; }
                    var it = new Item(_nextId++, text.Trim());
                    _items.Add(it);
                    result = $"Added #{it.Id}: {it.Text}";
                    break;
                case "start":
                case "finish":
                case "update":
                case "remove":
                    if (id is not { } want) { result = $"Error: {action} needs id."; break; }
                    var at = _items.FindIndex(i => i.Id == want);
                    if (at < 0) { result = $"Error: no plan item #{want}. Use action \"list\" to see the current ids."; break; }
                    switch (action!.Trim().ToLowerInvariant())
                    {
                        case "start":
                            _items[at].Status = PlanItemStatus.Active;
                            result = $"Started #{want}: {_items[at].Text}";
                            break;
                        case "finish":
                            _items[at].Status = PlanItemStatus.Done;
                            result = $"Finished #{want}: {_items[at].Text}";
                            break;
                        case "update":
                            if (string.IsNullOrWhiteSpace(text)) { result = "Error: update needs text."; break; }
                            _items[at].Text = text!.Trim();
                            result = $"Updated #{want}: {_items[at].Text}";
                            break;
                        case "remove":
                            _items.RemoveAt(at);
                            result = $"Removed #{want}.";
                            break;
                        default:
                            result = "Error: unknown action.";
                            break;
                    }
                    break;
                default:
                    result = "Error: unknown action. Use one of: list, add(text), start(id), finish(id), update(id, text), remove(id).";
                    break;
            }
        }
        if (result.StartsWith("Error:", StringComparison.Ordinal)) return result;
        if (mutated) Changed?.Invoke();
        return result;
    }

    private string List() // call under _lock
    {
        if (_items.Count == 0) return "(the plan is empty)";
        return string.Join("\n", _items.Select(i => i.Status switch
        {
            PlanItemStatus.Done => $"[x] #{i.Id} {i.Text}",
            PlanItemStatus.Active => $"[>] #{i.Id} {i.Text} (active)",
            _ => $"[ ] #{i.Id} {i.Text}",
        }));
    }
}