namespace RepoAgent.Shared.Jev;

/// <summary>
/// Configuration of the JEV decision model (see <see cref="JevDecider"/>). Bound from "Agent:Jev".
/// </summary>
public sealed class JevOptions
{
    /// <summary>
    /// The d1 decision model to load via Laya: a local checkpoint directory (e.g. artifacts/models/d1-3B)
    /// or a Hugging Face repository id (e.g. "LiquidAI/d1-3B", downloaded on demand). Empty = JEV checks are off.
    /// </summary>
    public string ModelDirectory { get; set; } = "";

    /// <summary>Per-request timeout in seconds. A stuck call gives up and the check is skipped (fail-open: approvals still apply).</summary>
    public int TimeoutSeconds { get; set; } = 120;
}
