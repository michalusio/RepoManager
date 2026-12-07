using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;
using RepoAgent.Agent;
using Xunit;

namespace RepoAgent.Tests;

public class TimeoutAIFunctionTests
{
    private static TimeoutAIFunction Wrap(FakeMcpClient client, TimeSpan idle, TimeSpan max)
    {
        var tool = new McpClientTool(client, new ModelContextProtocol.Protocol.Tool
        {
            Name = "slow",
            Description = "test tool",
            InputSchema = System.Text.Json.JsonSerializer.SerializeToElement(new { type = "object" }),
        });
        return new TimeoutAIFunction(tool, idle, max);
    }

    private static Task<object?> Invoke(TimeoutAIFunction f) =>
        f.InvokeAsync(new AIFunctionArguments(), CancellationToken.None).AsTask();

    [Fact]
    public async Task CompletionWithinLimitsReturnsTheInnerResult()
    {
        var client = new FakeMcpClient();
        client.OnCall = (request, _) => Task.FromResult(FakeMcpClient.TextResult(request, "done"));

        var result = await Invoke(Wrap(client, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60)));
        var text = Assert.IsType<TextContent>(result);
        Assert.Equal("done", text.Text);
    }

    [Fact]
    public async Task IdleTimeoutReturnsTheSilentMessage()
    {
        var client = new FakeMcpClient();
        client.OnCall = (_, _) => new TaskCompletionSource<ModelContextProtocol.Protocol.JsonRpcResponse>().Task; // never answers, never progresses

        var result = await Invoke(Wrap(client, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5)));

        var text = Assert.IsType<string>(result);
        Assert.StartsWith("Error: the tool call was silent for 1s (no result and no progress) and was cancelled.", text);
    }

    [Fact]
    public async Task MaxTimeoutReturnsTheRanLongerMessage()
    {
        var client = new FakeMcpClient();
        client.OnCall = async (request, token) =>
        {
            // runs forever but keeps reporting progress, so only the total limit can stop it
            var tokenValue = FakeMcpClient.ProgressTokenOf(request);
            while (true)
            {
                client.FireProgress(tokenValue);
                await Task.Delay(100, token);
            }
        };

        var result = await Invoke(Wrap(client, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(1)));

        var text = Assert.IsType<string>(result);
        Assert.StartsWith("Error: the tool call ran longer than the 1s total limit and was cancelled.", text);
    }

    [Fact]
    public async Task ProgressNotificationsResetTheIdleClock()
    {
        var client = new FakeMcpClient();
        client.OnCall = async (request, token) =>
        {
            // reports progress more often than every idle period, then completes: must NOT time out
            var tokenValue = FakeMcpClient.ProgressTokenOf(request);
            for (var i = 0; i < 10; i++)
            {
                await Task.Delay(600, token);
                client.FireProgress(tokenValue);
            }
            return FakeMcpClient.TextResult(request, "done");
        };

        var result = await Invoke(Wrap(client, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(60)));
        var text = Assert.IsType<TextContent>(result);
        Assert.Equal("done", text.Text);
    }

    [Fact]
    public async Task InfiniteLimitsNeverAbandonTheCall()
    {
        var client = new FakeMcpClient();
        client.OnCall = async (request, token) =>
        {
            await Task.Delay(300, token);
            return FakeMcpClient.TextResult(request, "late but fine");
        };

        var result = await Invoke(Wrap(client, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan));
        var text = Assert.IsType<TextContent>(result);
        Assert.Equal("late but fine", text.Text);
    }
}