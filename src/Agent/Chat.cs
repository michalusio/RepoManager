using System.ClientModel;
using Microsoft.Extensions.AI;
using OllamaSharp;
using OpenAI;
using CfgChatOptions = RepoIndexer.Configuration.ChatOptions;

namespace RepoIndexer.Agent;

public static class ChatClientFactory
{
    /// <summary>The provider client wrapped with automatic MCP/function tool invocation.</summary>
    public static IChatClient Create(CfgChatOptions o)
    {
        var timeout = TimeSpan.FromSeconds(Math.Max(10, o.RequestTimeoutSeconds));
        IChatClient raw;
        if (o.Provider == "Ollama")
            raw = new OllamaApiClient(new HttpClient { BaseAddress = new Uri(o.Endpoint), Timeout = timeout }, o.Model);
        else
        {
            var key = string.IsNullOrWhiteSpace(o.ApiKey) ? "not-needed" : o.ApiKey.Trim();
            var client = new OpenAIClient(new ApiKeyCredential(key),
                new OpenAIClientOptions { Endpoint = new Uri(o.Endpoint), NetworkTimeout = timeout });
            raw = client.GetChatClient(o.Model).AsIChatClient();
        }
        return new ChatClientBuilder(raw).UseFunctionInvocation().Build();
    }
}
