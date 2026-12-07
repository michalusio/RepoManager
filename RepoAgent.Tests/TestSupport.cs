using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Client;
using RepoAgent.Agent;
using RepoAgent.Configuration;
using Xunit;

namespace RepoAgent.Tests;

/// <summary>Minimal <see cref="IHostEnvironment"/>: ContentRootPath is a throwaway dir (agent-settings.json lives there).</summary>
internal sealed class TestHostEnvironment(string contentRootPath) : IHostEnvironment
{
    public string ApplicationName { get; set; } = "RepoAgent.Tests";
    public string EnvironmentName { get; set; } = "Testing";
    public string ContentRootPath { get; set; } = contentRootPath;
    public IFileProvider ContentRootFileProvider { get; set; } = null!; // never used by AgentConfig
}

internal static class TestSupport
{
    public static IOptions<AgentOptions> Opts(string model = "default-model", List<string>? models = null, Action<ChatOptions>? configure = null)
    {
        var o = new AgentOptions();
        o.Chat.Model = model;
        o.Chat.Models = models ?? [];
        configure?.Invoke(o.Chat);
        return Options.Create(o);
    }
}

/// <summary>A throwaway directory that deletes itself.</summary>
internal sealed class TempDir : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("repoagent-tests-").FullName;

    public string WriteFile(string name, string content)
    {
        var file = System.IO.Path.Combine(Path, name);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file)!);
        File.WriteAllText(file, content);
        return file;
    }

    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); } catch { /* best effort */ }
    }
}

/// <summary>An <see cref="AgentConfig"/> with its own settings dir and working dir, plus its <see cref="BuiltInTools"/>.</summary>
internal sealed class ToolsFixture : IDisposable
{
    private readonly TempDir _content = new();
    private readonly TempDir _work = new();

    public AgentConfig Config { get; }
    public BuiltInTools Tools => Config.BuiltIn;
    public string WorkDir => _work.Path;

    public ToolsFixture()
    {
        Config = new AgentConfig(new TestHostEnvironment(_content.Path), TestSupport.Opts());
        Config.SetWorkingDirectoryAsync(_work.Path).GetAwaiter().GetResult();
    }

    public string WriteFile(string name, string content) => _work.WriteFile(name, content);

    public void Dispose()
    {
        Config.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _work.Dispose();
        _content.Dispose();
    }
}

/// <summary>
/// Test doubles for the MCP client stack: an <see cref="McpClient"/> whose JSON-RPC traffic is scripted in the test,
/// and helpers to build <see cref="McpClientTool"/> instances on top of it (McpClientTool itself is sealed).
/// </summary>
internal static class ToolStubs
{
    public static McpClientTool Simple(string name, bool readOnlyHint = false)
    {
        var protocolTool = new ModelContextProtocol.Protocol.Tool
        {
            Name = name,
            Description = "test tool",
            InputSchema = System.Text.Json.JsonSerializer.SerializeToElement(new { type = "object" }),
            Annotations = new ModelContextProtocol.Protocol.ToolAnnotations { ReadOnlyHint = readOnlyHint },
        };
        return new McpClientTool(new FakeMcpClient(), protocolTool);
    }
}

/// <summary>
/// A scriptable <see cref="McpClient"/>: no transport, no network. Tests decide what
/// <c>tools/call</c> returns and can inject progress notifications to the registered handlers.
/// </summary>
#pragma warning disable MCPEXP002, CS8764 // the McpClient base constructor is experimental; subclassing it is exactly what this fake needs. CS8764: Completion's nullability attributes need not be mirrored.
internal sealed class FakeMcpClient : McpClient
{
    private readonly List<(string Method, Func<ModelContextProtocol.Protocol.JsonRpcNotification, CancellationToken, ValueTask> Handler)> _notificationHandlers = [];

    /// <summary>Receives every JSON-RPC request the tool call sends.</summary>
    public Func<ModelContextProtocol.Protocol.JsonRpcRequest, CancellationToken, Task<ModelContextProtocol.Protocol.JsonRpcResponse>>? OnCall { get; set; }

    public override string? SessionId => "fake-session";
    public override string? NegotiatedProtocolVersion => "2025-03-26";
    public override ModelContextProtocol.Protocol.ServerCapabilities? ServerCapabilities => null;
    public override ModelContextProtocol.Protocol.Implementation? ServerInfo => null;
    public override string? ServerInstructions => null;
#pragma warning disable CS8609 // the base uses nullability attributes we don't need to mirror exactly
    public override Task<ModelContextProtocol.Client.ClientCompletionDetails?> Completion
        => new TaskCompletionSource<ModelContextProtocol.Client.ClientCompletionDetails?>().Task; // never completes; tests don't read it
#pragma warning restore CS8609

    public override ValueTask<IDictionary<string, ModelContextProtocol.Protocol.InputResponse>> ResolveInputRequestsAsync(
        IDictionary<string, ModelContextProtocol.Protocol.InputRequest> inputRequests, CancellationToken cancellationToken)
        => ValueTask.FromResult<IDictionary<string, ModelContextProtocol.Protocol.InputResponse>>(new Dictionary<string, ModelContextProtocol.Protocol.InputResponse>());

    public override Task<ModelContextProtocol.Protocol.JsonRpcResponse> SendRequestAsync(
        ModelContextProtocol.Protocol.JsonRpcRequest request, CancellationToken cancellationToken = default)
        => OnCall!(request, cancellationToken);

    public override Task SendMessageAsync(ModelContextProtocol.Protocol.JsonRpcMessage message, CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    public override IAsyncDisposable RegisterNotificationHandler(string method,
        Func<ModelContextProtocol.Protocol.JsonRpcNotification, CancellationToken, ValueTask> handler)
    {
        lock (_notificationHandlers) _notificationHandlers.Add((method, handler));
        return new Registration(() =>
        {
            lock (_notificationHandlers) _notificationHandlers.Remove((method, handler));
        });
    }

    public override ValueTask DisposeAsync() => default;

    /// <summary>The progress token the call carries in its <c>_meta</c> (the token the server must echo).</summary>
    public static string ProgressTokenOf(ModelContextProtocol.Protocol.JsonRpcRequest request)
    {
        var token = request.Params?["_meta"]?["progressToken"] ?? request.Params?["meta"]?["progressToken"];
        Assert.NotNull(token);
        return token!.ToJsonString().Trim('"');
    }

    /// <summary>Delivers a progress notification to handlers registered for <c>notifications/progress</c>.</summary>
    public void FireProgress(string token)
    {
        var note = new ModelContextProtocol.Protocol.JsonRpcNotification
        {
            Method = "notifications/progress",
            Params = new System.Text.Json.Nodes.JsonObject
            {
                ["progressToken"] = token,
                ["progress"] = 1,
                ["total"] = 10,
            },
        };
        List<(string Method, Func<ModelContextProtocol.Protocol.JsonRpcNotification, CancellationToken, ValueTask> Handler)> handlers;
        lock (_notificationHandlers) handlers = [.. _notificationHandlers.Where(h => h.Method == "notifications/progress")];
        foreach (var h in handlers) h.Handler(note, CancellationToken.None).AsTask().GetAwaiter().GetResult();
    }

    /// <summary>A successful <c>tools/call</c> response carrying one text block.</summary>
    public static ModelContextProtocol.Protocol.JsonRpcResponse TextResult(
        ModelContextProtocol.Protocol.JsonRpcRequest request, string text)
        => new()
        {
            Id = request.Id,
            Result = new System.Text.Json.Nodes.JsonObject
            {
                ["content"] = new System.Text.Json.Nodes.JsonArray(
                    new System.Text.Json.Nodes.JsonObject { ["type"] = "text", ["text"] = text }),
            },
        };

    private sealed class Registration(Action dispose) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() { dispose(); return default; }
    }
}
