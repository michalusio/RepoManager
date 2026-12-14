using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using RepoAgent.Agent;
using RepoAgent.Configuration;
using RepoAgent.Infrastructure;

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddUserSecrets<Program>(optional: false, reloadOnChange: false);
builder.WebHost.UseStaticWebAssets(); // framework files (blazor.web.js) also outside the Development environment

builder.Services.Configure<AgentOptions>(builder.Configuration.GetSection("Agent"));
builder.Services.AddMemoryCache();
builder.Services.AddRazorComponents().AddInteractiveServerComponents();
// The JEV decision models (TypedDecisions via Laya, Lancet subprocess), hosted for the app's lifetime.
// Null registration when no model is configured, so consumers see null (off) instead of an object that always declines.
var jevModelDirectory = builder.Configuration.GetSection("Agent:Jev:ModelDirectory").Get<string>();
var jevLancetPython = builder.Configuration.GetSection("Agent:Jev:LancetPython").Get<string>();
if (!string.IsNullOrWhiteSpace(jevModelDirectory) || !string.IsNullOrWhiteSpace(jevLancetPython))
{
    builder.Services.AddSingleton(sp => new RepoAgent.Shared.Jev.JevDecider(
        sp.GetRequiredService<IOptions<AgentOptions>>().Value.Jev,
        sp.GetRequiredService<ILogger<RepoAgent.Shared.Jev.JevDecider>>()));
    builder.Services.AddHostedService(sp => sp.GetRequiredService<RepoAgent.Shared.Jev.JevDecider>());
}
builder.Services.AddSingleton<AgentConfig>();
builder.Services.AddSingleton<TokenCounter>();
builder.Services.AddSingleton<ChatHost>();
builder.Services.AddSingleton<GhIssueBoard>();
builder.Services.AddHostedService<GhIssueBoardService>();
builder.Services.AddSingleton<IChatClient>(sp => ChatClientFactory.Create(
    sp.GetRequiredService<IOptions<AgentOptions>>().Value.Chat,
    sp.GetRequiredService<AgentConfig>(),
    sp.GetRequiredService<ILoggerFactory>()
));

var app = builder.Build();

// Loopback hardening: only local Host values are accepted, so a DNS-rebound domain (which a web page could
// use to read this UI — which can run shell commands) fails with 403. The check is on the Host only and so
// never blocks normal use or Blazor's own websockets/static assets.
app.Use((ctx, next) =>
{
    if (!LoopbackAuth.IsLoopbackHost(ctx.Request.Host.Host))
    {
        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
        return Task.CompletedTask;
    }
    return next();
});

app.UseStaticFiles();
app.MapStaticAssets();
app.UseAntiforgery();
app.MapRazorComponents<RepoAgent.Components.App>().AddInteractiveServerRenderMode();
app.Run();

/// <summary>Starts the gh-backed Issues tab refresh loop at startup.</summary>
sealed class GhIssueBoardService(GhIssueBoard board) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        board.Start();
        return Task.CompletedTask;
    }
}
