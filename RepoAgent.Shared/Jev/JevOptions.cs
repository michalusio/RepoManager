namespace RepoAgent.Shared.Jev;

/// <summary>
/// Configuration of the JEV decision model (see <see cref="JevDecider"/>). Bound from "Agent:Jev".
/// </summary>
public sealed class JevOptions
{
    /// <summary>
    /// The Laya model for text checks (file changes, messages, tool results): "TypedDecisions" (downloaded on
    /// demand) or a local checkpoint directory. Empty = text checks are off.
    /// </summary>
    public string ModelDirectory { get; set; } = "";

    /// <summary>Per-request timeout in seconds. A stuck call gives up and the check is skipped (fail-open: approvals still apply).</summary>
    /// <summary>Base Python (3.11+, e.g. "python") used once to create the app's own venv for the bundled Lancet classifier. Empty = Lancet is off.</summary>
    public string LancetPython { get; set; } = "";

    /// <summary>Where the Lancet encoder is downloaded from when it is missing from the application directory.</summary>
    public string LancetModelUrl { get; set; } = "https://huggingface.co/fingerthief/lancet-nano/resolve/main/bundle/model/encoder-int8.onnx";

    /// <summary>ONNX Runtime threads of the Lancet process.</summary>
    public int LancetThreads { get; set; } = 4;

    public int TimeoutSeconds { get; set; } = 120;
}
