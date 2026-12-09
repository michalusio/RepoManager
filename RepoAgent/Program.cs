using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using RepoAgent.Agent;
using RepoAgent.Configuration;

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddUserSecrets<Program>(optional: false, reloadOnChange: false);
builder.WebHost.UseStaticWebAssets(); // framework files (blazor.web.js) also outside the Development environment

builder.Services.Configure<AgentOptions>(builder.Configuration.GetSection("Agent"));
builder.Services.AddMemoryCache();
builder.Services.AddRazorComponents().AddInteractiveServerComponents();
// The JEV decision model: LiquidAI d1-3B in-process via Laya, hosted for the app's lifetime.
// Null registration when no model is configured, so consumers see null (off) instead of an object that always declines.
var jevModelDirectory = builder.Configuration.GetSection("Agent:Jev:ModelDirectory").Get<string>();
if (!string.IsNullOrWhiteSpace(jevModelDirectory))
{
    builder.Services.AddSingleton(sp => new RepoAgent.Shared.Jev.JevDecider(
        sp.GetRequiredService<IOptions<AgentOptions>>().Value.Jev,
        sp.GetRequiredService<ILogger<RepoAgent.Shared.Jev.JevDecider>>()));
    builder.Services.AddHostedService(sp => sp.GetRequiredService<RepoAgent.Shared.Jev.JevDecider>());
}
builder.Services.AddSingleton<AgentConfig>();
builder.Services.AddSingleton<TokenCounter>();
builder.Services.AddSingleton<ChatHost>();
builder.Services.AddSingleton<IChatClient>(sp => ChatClientFactory.Create(
    sp.GetRequiredService<IOptions<AgentOptions>>().Value.Chat,
    sp.GetRequiredService<AgentConfig>(),
    sp.GetRequiredService<ILoggerFactory>()
));

var app = builder.Build();

app.UseStaticFiles();
app.MapStaticAssets();
app.UseAntiforgery();
app.MapRazorComponents<RepoAgent.Components.App>().AddInteractiveServerRenderMode();
app.Run();
