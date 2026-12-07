using System.Text.Json;
using Microsoft.Extensions.AI;
using RepoAgent.Agent;
using Xunit;

namespace RepoAgent.Tests;

public class RedactingAIFunctionTests
{
    private const string Marker = RedactingAIFunction.Marker;

    // ------------------------------------------------- Authorization header forms

    [Theory]
    [InlineData("Authorization: Bearer abc123", "Authorization: Bearer <REDACTED>")]
    [InlineData("Authorization: bearer abc123", "Authorization: bearer <REDACTED>")]
    [InlineData("Authorization: token xyz789", "Authorization: token <REDACTED>")]
    [InlineData("Authorization: Basic dXNlcjpwYXNz", "Authorization: Basic <REDACTED>")]
    public void AuthHeaderKeepsSchemeAndRedactsCredential(string input, string expected)
    {
        Assert.Equal(expected, RedactingAIFunction.Redact(input));
    }

    [Fact]
    public void AuthHeaderSchemeMatchingIsCaseInsensitive()
    {
        Assert.Equal("bEaReR <REDACTED>", RedactingAIFunction.Redact("bEaReR abc123"));
        Assert.Equal("BASIC <REDACTED>", RedactingAIFunction.Redact("BASIC dXNlcjpwYXNz"));
    }

    // ------------------------------------------------- credential shapes (respecting the regex length floors)

    [Theory]
    [InlineData("ghp_a1B2c3D4e5F6g7H8i9J0")]
    [InlineData("gho_Zz0Yy1Xx2Ww3Vv4Uu5Tt")]
    [InlineData("github_pat_11ABCDEFGH_abcdefghij")]
    [InlineData("sk-AbCdEfGhIjKlMnOpQrSt")]
    [InlineData("sk-ant-Api0Key1Value2Test345")]
    [InlineData("AKIAABCDEFGHIJKLMNOP")]
    [InlineData("ASIAABCDEFGHIJKLMNOP")]
    [InlineData("xoxb-123456789012-abcdefghijklmn")]
    [InlineData("AIzaSyBcDeFgHiJkLmNoPqRsTuVwXyZ0123456789")]
    public void KnownCredentialShapeIsFullyRedacted(string secret)
    {
        var result = RedactingAIFunction.Redact($"key={secret} end");
        Assert.Equal($"key={Marker} end", result);
        Assert.DoesNotContain(secret, result);
    }

    [Theory]
    [InlineData("ghp_a1B2c3D4e5F6g7H8i9J")] // 19 chars, floor is 20
    [InlineData("sk-AbCdEfGhIjKlMnOpQrS")] // 19 chars
    [InlineData("AIzaSyBcDeFgHiJkLmNoPqRsTuVwXyZ")] // 27 chars, floor is 30
    [InlineData("AKIAABCDEFGHIJKLMNO")] // 15 chars, pattern is exactly 16
    public void CredentialBelowLengthFloorIsLeftUntouched(string shortId)
    {
        Assert.Equal($"key={shortId} end", RedactingAIFunction.Redact($"key={shortId} end"));
    }

    // ------------------------------------------------- private key blocks

    [Fact]
    public void PrivateKeyBlockIsReplacedWithCanonicalBlock()
    {
        var block = "-----BEGIN RSA PRIVATE KEY-----\nabc\ndef\n-----END RSA PRIVATE KEY-----";
        Assert.Equal("-----BEGIN PRIVATE KEY----- <REDACTED> -----END PRIVATE KEY-----", RedactingAIFunction.Redact(block));
    }

    [Fact]
    public void PrivateKeyBlockWithOpensshHeaderIsRedacted()
    {
        var block = "-----BEGIN OPENSSH PRIVATE KEY-----\nb3BlbnNzaC1rZXktdjE\n-----END OPENSSH PRIVATE KEY-----";
        Assert.Equal("-----BEGIN PRIVATE KEY----- <REDACTED> -----END PRIVATE KEY-----", RedactingAIFunction.Redact(block));
    }

    [Fact]
    public void MultiplePrivateKeyBlocksAreEachRedacted()
    {
        var text = "one\n-----BEGIN PRIVATE KEY-----\nAAA\n-----END PRIVATE KEY-----\nmiddle\n-----BEGIN EC PRIVATE KEY-----\nBBB\n-----END EC PRIVATE KEY-----\ntwo";
        var result = RedactingAIFunction.Redact(text);
        Assert.Equal(2, result.Split("-----BEGIN PRIVATE KEY----- <REDACTED> -----END PRIVATE KEY-----").Length - 1);
        Assert.DoesNotContain("AAA", result);
        Assert.DoesNotContain("BBB", result);
        Assert.StartsWith("one\n", result);
        Assert.EndsWith("\ntwo", result);
    }

    [Fact]
    public void NewlinesInsidePrivateKeyBlockAreCovered()
    {
        var block = "-----BEGIN PRIVATE KEY-----\nline1\nline2\nline3\n-----END PRIVATE KEY-----";
        Assert.Equal("-----BEGIN PRIVATE KEY----- <REDACTED> -----END PRIVATE KEY-----", RedactingAIFunction.Redact(block));
    }

    // ------------------------------------------------- negative cases

    [Fact]
    public void OrdinaryProseIsLeftUntouched()
    {
        const string prose = "The cat sat on the mat, watching birds through the window.";
        Assert.Equal(prose, RedactingAIFunction.Redact(prose));
    }

    [Fact]
    public void PlainWordBearerWithoutCredentialIsLeftUntouched()
    {
        const string text = "He said bearer.";
        Assert.Equal(text, RedactingAIFunction.Redact(text));
    }

    [Fact]
    public void EmptyStringIsLeftUntouched()
    {
        Assert.Equal("", RedactingAIFunction.Redact(""));
    }

    // ------------------------------------------------- order / interaction

    [Fact]
    public void AuthHeaderAndEmbeddedCredentialAreBothRedacted()
    {
        var result = RedactingAIFunction.Redact("Authorization: Bearer eyJhbGciOi and key sk-AbCdEfGhIjKlMnOpQrSt here");
        Assert.Equal("Authorization: Bearer <REDACTED> and key <REDACTED> here", result);
    }

    // ------------------------------------------------- InvokeCoreAsync path

    private sealed class StubFunction(Func<object?> result) : AIFunction
    {
        public override string Name => "stub";
        public override string Description => "test stub";
        public override JsonElement JsonSchema { get; } = JsonSerializer.SerializeToElement(new { type = "object" });

        protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
            => new(result());
    }

    private static object? Invoke(RedactingAIFunction f) =>
        f.InvokeAsync(new AIFunctionArguments(), CancellationToken.None).AsTask().GetAwaiter().GetResult();

    [Fact]
    public void InvokeRedactsPlainStringResult()
    {
        var f = new RedactingAIFunction(new StubFunction(() => "Bearer abc123"));
        Assert.Equal("Bearer <REDACTED>", (string?)Invoke(f));
    }

    [Fact]
    public void InvokeRedactsJsonStringElementResult()
    {
        var secret = JsonDocument.Parse("\"sk-AbCdEfGhIjKlMnOpQrSt\"").RootElement.Clone();
        var f = new RedactingAIFunction(new StubFunction(() => secret));
        Assert.Equal(Marker, (string?)Invoke(f)); // AIFunctionFactory shapes string results as JSON strings
    }

    [Fact]
    public void InvokePassesNonStringResultThroughUnchanged()
    {
        var f = new RedactingAIFunction(new StubFunction(() => 42));
        Assert.Equal(42, (int?)Invoke(f));

        var number = JsonDocument.Parse("123").RootElement.Clone();
        var g = new RedactingAIFunction(new StubFunction(() => number));
        Assert.Equal(123, ((JsonElement)Invoke(g)!).GetInt32());
    }
}
