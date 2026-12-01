using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;

namespace RepoIndexer.Agent;

public enum Effort { Default, None, Low, Medium, High, ExtraHigh }

public sealed class McpServerConfig
{
    public string Name { get; set; } = "";
    /// <summary>"Http" (Streamable HTTP; Target = URL) or "Stdio" (Target = command, Arguments space-separated).</summary>
    public string Transport { get; set; } = "Http";
    public string Target { get; set; } = "";
    public string? Arguments { get; set; }
}

public sealed class McpConnection
{
    public required McpServerConfig Config { get; init; }
    public McpClient? Client { get; set; }
    public IList<McpClientTool> Tools { get; set; } = [];
    public string? Instructions { get; set; }
    public string? Error { get; set; }
}

/// <summary>
/// Agent settings shared by the whole app (single-user tool): system prompt, effort and MCP servers, persisted to
/// agent-settings.json, plus the live MCP connections.
/// </summary>
public sealed class AgentConfig(IHostEnvironment env) : IAsyncDisposable
{
    private sealed record Persisted(string SystemPrompt, Effort Effort, List<McpServerConfig> Servers, string? WorkingDirectory = null);

    private readonly string _path = Path.Combine(env.ContentRootPath, "agent-settings.json");
    private readonly List<McpConnection> _connections = [];
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _loaded;

    public string SystemPrompt { get; set; } = "";
    public Effort Effort { get; set; } = Effort.Default;

    /// <summary>The directory the agent works in: stdio MCP servers are started there and the prompt says so.</summary>
    public string? WorkingDirectory { get; private set; }

    /// <summary>Validates and applies a directory; stdio MCP servers are restarted in it. Returns an error or null.</summary>
    public async Task<string?> SetWorkingDirectoryAsync(string? path)
    {
        string? dir = null;
        if (!string.IsNullOrWhiteSpace(path))
        {
            dir = Path.GetFullPath(path.Trim().Trim('"'));
            if (!Directory.Exists(dir)) return $"Directory not found: {dir}";
        }
        if (dir == WorkingDirectory) return null;
        WorkingDirectory = dir;
        for (var i = 0; i < _connections.Count; i++)
        {
            if (_connections[i].Config.Transport != "Stdio") continue;
            if (_connections[i].Client is { } old) await old.DisposeAsync();
            _connections[i] = await ConnectAsync(_connections[i].Config, dir);
        }
        Save();
        Changed?.Invoke();
        return null;
    }
    public IReadOnlyList<McpConnection> Connections => _connections;
    public event Action? Changed;

    /// <summary>Loads saved settings and connects the saved MCP servers; safe to call repeatedly.</summary>
    public async Task EnsureLoadedAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (_loaded) return;
            _loaded = true;
            if (File.Exists(_path) && JsonSerializer.Deserialize<Persisted>(File.ReadAllText(_path)) is { } p)
            {
                SystemPrompt = p.SystemPrompt;
                Effort = p.Effort;
                WorkingDirectory = p.WorkingDirectory is { } d && Directory.Exists(d) ? d : null;
                foreach (var s in p.Servers) _connections.Add(await ConnectAsync(s, WorkingDirectory));
            }
        }
        finally { _gate.Release(); }
        Changed?.Invoke();
    }

    public void Save() => File.WriteAllText(_path, JsonSerializer.Serialize(
        new Persisted(SystemPrompt, Effort, _connections.Select(c => c.Config).ToList(), WorkingDirectory),
        new JsonSerializerOptions { WriteIndented = true }));

    public async Task AddServerAsync(McpServerConfig config)
    {
        var conn = await ConnectAsync(config, WorkingDirectory);
        _connections.Add(conn);
        Save();
        Changed?.Invoke();
    }

    public async Task RemoveServerAsync(McpConnection conn)
    {
        _connections.Remove(conn);
        if (conn.Client is not null) await conn.Client.DisposeAsync();
        Save();
        Changed?.Invoke();
    }

    public IList<AITool> Tools => _connections.SelectMany(c => c.Tools).Cast<AITool>().ToList();

    /// <summary>Server instructions of every connected MCP server: what gets appended to the editable prompt.</summary>
    public string ToolInstructions => string.Join("\n\n", _connections
        .Where(c => !string.IsNullOrWhiteSpace(c.Instructions))
        .Select(c => $"# {c.Config.Name}\n{c.Instructions!.Trim()}"));

    public string FullSystemPrompt
    {
        get
        {
            var sb = new StringBuilder(SystemPrompt.Trim());
            var appended = Appended;
            if (appended.Length > 0) sb.Append(sb.Length > 0 ? "\n\n" : "").Append(appended);
            return sb.ToString();
        }
    }

    /// <summary>Everything added after the editable prompt: working directory, then MCP server instructions.</summary>
    public string Appended => string.Join("\n\n", new[]
    {
        WorkingDirectory is null ? "" : $"Working directory: {WorkingDirectory}",
        ToolInstructions,
    }.Where(x => x.Length > 0));

    private static async Task<McpConnection> ConnectAsync(McpServerConfig cfg, string? workingDirectory)
    {
        var conn = new McpConnection { Config = cfg };
        try
        {
            IClientTransport transport = cfg.Transport == "Stdio"
                ? new StdioClientTransport(new StdioClientTransportOptions
                {
                    Name = cfg.Name,
                    Command = cfg.Target,
                    WorkingDirectory = workingDirectory,
                    Arguments = (cfg.Arguments ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries),
                })
                : new HttpClientTransport(new HttpClientTransportOptions { Name = cfg.Name, Endpoint = new Uri(cfg.Target) });
            conn.Client = await McpClient.CreateAsync(transport);
            conn.Instructions = conn.Client.ServerInstructions;
            conn.Tools = await conn.Client.ListToolsAsync();
        }
        catch (Exception ex) { conn.Error = ex.Message; }
        return conn;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var c in _connections) if (c.Client is not null) await c.Client.DisposeAsync();
    }
}
