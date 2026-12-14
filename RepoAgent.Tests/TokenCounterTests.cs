using Microsoft.Extensions.Options;
using RepoAgent.Agent;
using RepoAgent.Configuration;
using Xunit;

namespace RepoAgent.Tests;

public class TokenCounterTests
{
    private static TokenCounter Counter(Action<ChatOptions> configure)
    {
        var o = new AgentOptions();
        configure(o.Chat);
        return new TokenCounter(Options.Create(o));
    }

    [Fact]
    public void CountOfNullOrEmptyIsZero()
    {
        var c = Counter(chat => chat.Provider = "Ollama");
        Assert.Equal(0, c.Count((string?)null));
        Assert.Equal(0, c.Count(""));
    }

    [Theory]
    [InlineData("a", 1)]
    [InlineData("ab", 1)]
    [InlineData("abc", 1)]
    [InlineData("abcd", 1)]
    [InlineData("abcde", 2)]
    [InlineData("abcdef", 2)]
    [InlineData("abcdefg", 2)]
    [InlineData("abcdefgh", 2)]
    public void EstimateFallbackIsRoundedUpQuarterOfLength(string text, int expected)
    {
        // Estimate applies while no tokenizer is ready (Hugging Face download in flight) or if none is found.
        Assert.Equal(expected, TokenCounter.Estimate(text));
    }

    [Fact]
    public void OllamaModelUsesCl100kEstimate()
    {
        var c = Counter(chat =>
        {
            chat.Provider = "Ollama";
            chat.Model = "llama3.2:latest";
        });
        Assert.True(c.IsExact); // cl100k_base approximation
        Assert.Equal("estimated (cl100k)", c.Source);
        Assert.Null(c.Error);
    }

    [Fact]
    public void OpenAiEndpointWithKnownModelIsExact()
    {
        var c = Counter(chat =>
        {
            chat.Endpoint = "https://api.openai.com/v1";
            chat.Model = "gpt-4o";
        });
        Assert.True(c.IsExact);
        Assert.Equal("OpenAI tiktoken", c.Source);
        Assert.Null(c.Error);

        var text = string.Concat(Enumerable.Repeat("The quick brown fox jumps over the lazy dog. ", 20));
        Assert.True(c.Count(text) > 0);
        Assert.NotEqual((text.Length + 3) / 4, c.Count(text)); // real tokenizer, not the estimate
    }

    [Fact]
    public void OpenAiEndpointWithUnknownModelFallsBackToGpt4o()
    {
        var c = Counter(chat =>
        {
            chat.Endpoint = "https://api.openai.com/v1";
            chat.Model = "totally-made-up-model-xyz";
        });
        Assert.True(c.IsExact);
        Assert.Equal("OpenAI tiktoken", c.Source);
        Assert.Null(c.Error);
    }

    [Theory]
    [InlineData("gpt-4o")]
    [InlineData("foo")]
    public void NonHuggingFaceModelUsesCl100kEstimate(string model)
    {
        var c = Counter(chat =>
        {
            chat.Endpoint = "https://llm.example.com/v1";
            chat.Model = model;
        });
        Assert.True(c.IsExact);
        Assert.Equal("estimated (cl100k)", c.Source);
        Assert.Null(c.Error);
    }
}
