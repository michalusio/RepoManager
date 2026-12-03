using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace RepoManager.Agent;

/// <summary>
/// Wraps a built-in tool and redacts secret-looking text from every string result before it reaches
/// the agent (and thus the model). Applies to all built-in tools, including Run output.
/// </summary>
public sealed partial class RedactingAIFunction(AIFunction inner) : DelegatingAIFunction(inner)
{
    private readonly AIFunction _inner = inner;

    protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        var result = await _inner.InvokeAsync(arguments, cancellationToken);
        return result switch
        {
            string s => Redact(s), // plain string result
            System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.String } j
                => Redact(j.GetString()!), // AIFunctionFactory serializes tool results to a JSON string element
            _ => result,
        };
    }

    // The marker makes it visible to the agent (and the user) that something was hidden, without leaking it.
    public const string Marker = "<REDACTED>";

    // "Bearer abc", "bearer abc", "token abc", "Basic dXNlcjpwYXNz" — common Authorization header forms.
    [GeneratedRegex("""\b(bearer|token|basic)\s+[A-Za-z0-9\-._~+/_]*={0,2}""", RegexOptions.IgnoreCase)]
    private static partial Regex AuthHeaderRegex();

    // Known credential shapes: GitHub tokens (ghp_/gho_/ghu_/ghs_/ghr_/github_pat_), OpenAI (sk-), AWS (AKIA/ASIA),
    // Slack (xoxb/xoxp), Google (AIza), Anthropic (sk-ant-), private-key blocks.
    [GeneratedRegex("""\b(gh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|sk-ant-[A-Za-z0-9\-_]{20,}|sk-[A-Za-z0-9\-_]{20,}|AKIA[0-9A-Z]{16}|ASIA[0-9A-Z]{16}|xox[bposa]-[A-Za-z0-9\-]+|AIza[0-9A-Za-z\-_]{30,})""")]
    private static partial Regex CredentialRegex();

    [GeneratedRegex("""-----BEGIN [A-Z ]*PRIVATE KEY-----.*?-----END [A-Z ]*PRIVATE KEY-----""", RegexOptions.Singleline)]
    private static partial Regex PrivateKeyRegex();

    public static string Redact(string text)
    {
        if (text.Length == 0) return text;
        text = AuthHeaderRegex().Replace(text, m => $"{m.Groups[1].Value} {Marker}");
        text = CredentialRegex().Replace(text, Marker);
        text = PrivateKeyRegex().Replace(text, $"-----BEGIN PRIVATE KEY----- {Marker} -----END PRIVATE KEY-----");
        return text;
    }
}
