namespace RepoAgent.Shared.Jev;

/// <summary>
/// The harness-side uses of the JEV model: safety screening of shell commands, file changes, messages between
/// sessions and tool results. Failures return null (fail-open), and the user's approvals still gate every
/// action either way.
/// </summary>
public static class JevChecks
{
    /// <summary>
    /// Asks the Lancet model whether a shell command looks safe to run without a human's approval.
    /// Null = no answer (model off or failed): the caller fails open. "risky" or "review" means the command should
    /// not run free and needs the user's approval.
    /// </summary>
    public static Task<LancetResult?> ScreenCommandAsync(this JevDecider decider, string command, string shell, CancellationToken ct = default) =>
        decider.ClassifyAsync(command, shell, ct);

    /// <summary>
    /// Screens a file change before it is applied (Edit's replacement or Write's new content, with its path).
    /// Null = no answer: the change goes through the normal approvals. "risky" refuses the change, "review" sends
    /// it back to asking the user.
    /// </summary>
    public static LancetResult? ScreenFileChange(this JevDecider decider, string path, string change) =>
        decider.ClassifyText("file-change", $"File: {path}\n\n{change}");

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
