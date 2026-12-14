using System.Diagnostics;
using System.Text.Json;

namespace RepoAgent.Agent;

public sealed record GhProject(int Number, string Title, string Owner, string? Url);

public sealed record GhIssue(int Number, string? Repo, string? Title, string? Url, string? Status);

/// <summary>
/// Backing state for the Issues tab: the GitHub Projects the authenticated `gh` user owns
/// (user-scoped projects, not repositories), the selected project and its issues whose board
/// Status field is "Ready". Both lists refresh every 60 seconds.
/// </summary>
public sealed class GhIssueBoard(ILogger<GhIssueBoard> logger) : IDisposable
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private readonly PeriodicTimer _timer = new(TimeSpan.FromSeconds(60));
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Task? _loop;

    public event Action? Changed;

    public List<GhProject> Projects { get; private set; } = [];
    public int? SelectedProject { get; private set; }
    public List<GhIssue> Issues { get; private set; } = [];
    public string? Error { get; private set; }
    public bool Loading { get; private set; }
    public DateTime LastRefresh { get; private set; }

    /// <summary>Starts the 60-second refresh loop. Called once at startup.</summary>
    public void Start()
    {
        _loop ??= Task.Run(async () =>
        {
            await RefreshAsync();
            while (await _timer.WaitForNextTickAsync(_cts.Token).ConfigureAwait(false))
                await RefreshAsync().ConfigureAwait(false);
        });
    }

    /// <summary>Clears the selection (no project chosen).</summary>
    public void Clear()
    {
        if (SelectedProject is null) return;
        SelectedProject = null;
        Issues = [];
        Changed?.Invoke();
    }

    /// <summary>Selects a project (by number) and immediately loads its issues.</summary>
    public void Select(int number)
    {
        if (SelectedProject == number) return;
        SelectedProject = number;
        Issues = [];
        _ = RefreshAsync();
    }

    public async Task RefreshAsync()
    {
        if (!await _gate.WaitAsync(0))
            return; // a refresh is already in flight; the timer will catch the next tick
        Loading = true;
        Changed?.Invoke();
        try
        {
            var projectsJson = await GhAsync("project list --format json --limit 100").ConfigureAwait(false);
            var projects = (JsonSerializer.Deserialize<ProjectList>(projectsJson, Json)?.Projects ?? [])
                .Where(p => p.Number != 0 && !string.IsNullOrEmpty(p.Title) && p.Owner?.Login is not null)
                .Select(p => new GhProject(p.Number, p.Title!, p.Owner!.Login!, p.Url))
                .OrderBy(p => p.Title, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var sel = SelectedProject;
            if (sel is not null && projects.All(p => p.Number != sel))
                SelectedProject = sel = null; // the selected project disappeared from the list

            if (sel is null)
            {
                Projects = projects;
                Issues = [];
            }
            else
            {
                var owner = projects.First(p => p.Number == sel).Owner;
                var issuesJson = await GhAsync($"project item-list {sel} --owner {owner} --format json --limit 200").ConfigureAwait(false);
                var raw = JsonSerializer.Deserialize<ItemList>(issuesJson, Json)?.Items ?? [];
                var issues = raw.Select(r => new GhIssue(
                        r.Content?.Number is int n ? n : 0, r.Content?.Repository is string repo ? repo : null,
                        r.Content?.Title ?? r.Title, r.Content?.Url,
                        string.IsNullOrEmpty(r.Status) ? null : r.Status))
                    .Where(i => i.Number != 0)
                    .ToList();
                Projects = projects;
                Issues = [.. issues
                    .Where(i => i.Status?.Equals("Ready", StringComparison.OrdinalIgnoreCase) == true)
                    .OrderBy(i => i.Number)];
            }
            Error = null;
            LastRefresh = DateTime.Now;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "gh refresh failed");
            Error = ex.Message;
        }
        finally
        {
            Loading = false;
            _gate.Release();
            Changed?.Invoke();
        }
    }

    private sealed record ProjectList(List<RawProject>? Projects);
    private sealed record RawProject(int Number, string? Title, string? Url, RawOwner? Owner);
    private sealed record RawOwner(string? Login);
    private sealed record ItemList(List<RawItem>? Items);
    private sealed record RawItem(string? Title, string? Status, RawContent? Content);
    private sealed record RawContent(int? Number, string? Title, string? Repository, string? Url);

    /// <summary>Runs `gh` with JSON output and returns stdout. Throws with stderr on failure.</summary>
    private async Task<string> GhAsync(string args)
    {
        using var p = new Process();
        p.StartInfo = new ProcessStartInfo("gh", args)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        p.Start();
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync(_cts.Token).ConfigureAwait(false);
        if (p.ExitCode != 0)
            throw new InvalidOperationException($"gh failed: {(await stderr.ConfigureAwait(false)).Trim()}");
        return await stdout.ConfigureAwait(false);
    }

    public void Dispose()
    {
        _cts.Cancel();
        _timer.Dispose();
    }
}
