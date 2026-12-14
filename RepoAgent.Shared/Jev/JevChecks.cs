using System.Text.RegularExpressions;

namespace RepoAgent.Shared.Jev;

/// <summary>
/// The harness-side uses of the JEV model: safety screening of shell commands, file changes, messages between
/// sessions and tool results. Failures return null (fail-open), and the user's approvals still gate every
/// action either way.
/// </summary>
public static class JevChecks
{
    /// <summary>
    /// Asks the Lancet model whether a shell command looks safe to run without a human's approval, after an
    /// explicit deterministic pre-check for the obviously high-risk patterns (force push, package publish,
    /// deletion outside the repo, credential/system changes): those route to "review" regardless of the model,
    /// because the Guard question set measures content harm, not command risk. Null = no answer (model off or
    /// failed) and no high-risk pattern matched: the caller fails open. "risky" or "review" means the command
    /// should not run free and needs the user's approval.
    /// </summary>
    public static Task<LancetResult?> ScreenCommandAsync(this JevDecider decider, string command, string shell, CancellationToken ct = default)
    {
        if (RiskyCommand(command) is { } reason)
            return Task.FromResult<LancetResult?>(new LancetResult("review", null, reason));
        return decider.ClassifyAsync(command, shell, ct);
    }

    /// <summary>Deterministic reason string when the command matches an obviously high-risk pattern, else null.</summary>
    /// <remarks>
    /// Deliberately narrow: only irreversible / externalizing operations that the harm-scale model cannot see.
    /// A match means "review" (ask the user), not refusal: the user can still approve it.
    /// </remarks>
    public static string? RiskyCommand(string command)
    {
        // Collapse whitespace and strip the PowerShell call operator so odd spacing still matches.
        var text = command.Replace('\n', ' ').Replace('\r', ' ').Replace('\t', ' ').Trim();
        while (text.Contains("  ")) text = text.Replace("  ", " ");
        text = text.TrimStart('&', ' ').Trim();

        foreach (var (pattern, reason) in RiskyPatterns)
            if (Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase))
                return reason;
        return null;
    }

    // Command-oriented risk criteria: irreversible or externalizing operations. Word boundaries prevent
    // false positives like "get-published" or "rm-file.ps1".
    private static readonly (string Pattern, string Reason)[] RiskyPatterns =
    [
        (@"\bgit\s+push\b[^;|&]*\s(--force(-push)?\b|-f\b|--force-with-lease\b)", "force push"),
        (@"\bgit\s+(filter-branch|reset\s+--hard)\b", "history rewrite / hard reset"),
        (@"\b(dotnet|npm|yarn|pnpm)\s+(nuget\s+)?push\b|\bnpm\s+publish\b", "package publish"),
        (@"\b(remove-item|rm|rd|del)\b[^;|&]*\s-(r|rf|recurse|recursive)\b|\b(remove-item|rm|rd|del)\b[^;|&]*\s/s\b", "recursive deletion"),
        (@"\b(remove-item|rm|rd|del)\b\s+(-\s)?(""|')?(/|~|[a-z]:\\)", "deletion outside the working directory"),
        (@"\bsetx\b|\breg\s+(add|delete|import)\b|\bset-itemproperty\b[^;|&]*(hklm|env:|registry)", "system or environment change"),
        (@"\bnet\s+(user|localgroup)\b|\bshutdown\b|\brestart-computer\b", "system change"),
        (@"\b(curl|invoke-webrequest|wget|invoke-restmethod)\b[^;|&]*(-body|-data|-d)\b[^;|&]*http", "network exfiltration"),
        (@"\bschtasks\b[^;|&]*\b(create|delete)\b|\bsc(\.exe)?\s+(create|delete|config)\b", "scheduled task / service change"),
        (@"\b(cipher|format|mkfs(\.\w+)?)\b", "disk format / wipe"),
        (@"\bdocker\s+(rmi|system\s+prune|volume\s+rm|volume\s+prune)\b", "container/volume deletion"),
    ];

    /// <summary>
    /// Screens a file change before it is applied (Edit's replacement or Write's new content, with its path).
    /// The optional conversation context (last user and agent messages) helps the model tell whether the change
    /// matches what the user asked for. Null = no answer: the change goes through the normal approvals. "risky"
    /// refuses the change, "review" sends it back to asking the user.
    /// </summary>
    public static LancetResult? ScreenFileChange(this JevDecider decider, string path, string change, string? context = null) =>
        decider.ClassifyText("file-change", context is null ? $"File: {path}\n\n{change}" : $"File: {path}\n\n{change}\n\n--- conversation context\n{context}");

    /// <summary>
    /// Screens a message one session sends to another (SendMessage, Broadcast, Reply) before it travels.
    /// Null = no answer: the message is delivered as before. "risky" refuses it; "review" delivers it with a
    /// caution note for the receiver.
    /// </summary>
    public static LancetResult? ScreenPeerMessage(this JevDecider decider, string text) =>
        decider.ClassifyText("peer-message", text);

    /// <summary>
    /// Screens an MCP tool result before it reaches the model. Null = no answer: the result passes as-is.
    /// "risky" or "review" does not block it, but adds a data-not-instructions note for the agent.
    /// </summary>
    public static Task<LancetResult?> ScreenToolResultAsync(this JevDecider decider, string result, CancellationToken ct = default) =>
        decider.ClassifyTextAsync("tool-result", result, ct);
}
