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
