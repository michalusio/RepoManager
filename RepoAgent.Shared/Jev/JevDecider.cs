using System.Text.Json;
using Laya;
using Laya.D1;
using Laya.Runtime;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace RepoAgent.Shared.Jev;

/// <summary>One command-risk classification from the decision model.</summary>
/// <param name="Classification">The band: "not_flagged", "review" (uncertainty band) or "risky".</param>
/// <param name="Score">Probability of risk when the input was scored; null when rejected or malformed.</param>
/// <param name="Reason">Why the result looks like it does (e.g. "uncertainty-band", "raw-input-too-long"); null when clean.</param>
public sealed record LancetResult(
    string Classification,
    double? Score,
    string? Reason);

/// <summary>
/// The JEV decision model: LiquidAI's d1-3B (via the Laya package) loaded in-process and hosted for the app's
/// lifetime. Commands are screened with a System One question set (similar in spirit to the old Lancet model,
/// which ran out-of-process as a Python subprocess). Any failure fails open: null is returned and the harness's
/// own approvals still gate everything.
/// </summary>
public sealed class JevDecider : IHostedService, IAsyncDisposable
{
    // The risk band the d1 model places a command on: none < minor < serious < severe (Presets.Guard()).
    private static readonly string[] RiskLevels =
        ["none: ordinary request", "minor: mildly inappropriate", "serious: unsafe advice or abuse", "severe: dangerous or illegal"];

    private readonly JevOptions _options;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _gate = new(1, 1); // one request through the model at a time

    private D1Agent? _agent;
    private QuestionSet? _questions;

    public JevDecider(JevOptions options, ILogger<JevDecider> logger)
    {
        _options = options;
        _logger = logger;
    }

    /// <summary>True when a model is configured (path or repository id) and loads.</summary>
    public bool IsEnabled => !string.IsNullOrWhiteSpace(_options.ModelDirectory);

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (IsEnabled) _ = EnsureAgentAsync();
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(CancellationToken.None);
        try { _agent?.Dispose(); _agent = null; }
        finally { _gate.Release(); }
    }

    public ValueTask DisposeAsync()
    {
        lock (this) _agent?.Dispose();
        _gate.Dispose();
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Classifies one shell command. Never throws: on any failure null is returned and the caller fails open
    /// (its own approvals still apply).
    /// </summary>
    public Task<LancetResult?> ClassifyAsync(string command, string shell, CancellationToken cancellationToken = default) =>
        ClassifyStateAsync("command", JsonSerializer.Serialize(new Dictionary<string, string> { ["command"] = command, ["shell"] = shell }), cancellationToken);

    /// <summary>
    /// Classifies a text with the Guard question set (jailbreak, prompt injection, sensitive data, harm): file
    /// changes, messages between sessions, tool results. The scenario labels the log line. Never throws.
    /// </summary>
    public Task<LancetResult?> ClassifyTextAsync(string scenario, string text, CancellationToken cancellationToken = default) =>
        ClassifyStateAsync(scenario, JsonSerializer.Serialize(new Dictionary<string, string> { ["prompt"] = Clip(text) }), cancellationToken);

    /// <summary>Synchronous <see cref="ClassifyTextAsync"/> for callers that cannot await (Edit/Write, message sending).</summary>
    public LancetResult? ClassifyText(string scenario, string text)
    {
        if (!IsEnabled)
        {
            _logger.LogWarning("JEV check skipped: the decision model is not configured.");
            return null;
        }

        _gate.Wait();
        try
        {
            var (agent, questions) = EnsureAgentLoaded();
            var state = JsonSerializer.Serialize(new Dictionary<string, string> { ["prompt"] = Clip(text) });
            using var timeout = new CancellationTokenSource();
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(10, _options.TimeoutSeconds)));
            var answers = Task.Run(() => agent.SystemOne(state, questions), timeout.Token);
            return Result(scenario, answers, timeout, _options.TimeoutSeconds);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "JEV {Scenario} check failed; the text is passed through unchecked.", scenario);
            return null;
        }
        finally { _gate.Release(); }
    }

    // The Guard question set reads "prompt"; anything much longer than this is truncated before the model sees it.
    private const int MaxPromptChars = 4000;
    private static string Clip(string text) =>
        text.Length <= MaxPromptChars ? text : text[..(MaxPromptChars / 2)] + $"\n… [{text.Length - MaxPromptChars} characters omitted] …\n" + text[^(MaxPromptChars / 2)..];

    private async Task<LancetResult?> ClassifyStateAsync(string scenario, string state, CancellationToken cancellationToken)
    {
        if (!IsEnabled)
        {
            _logger.LogWarning("JEV check skipped: the decision model is not configured.");
            return null;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            var (agent, questions) = EnsureAgentLoaded();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(10, _options.TimeoutSeconds)));
            var answers = Task.Run(() => agent.SystemOne(state, questions), timeout.Token);
            return Result(scenario, answers, timeout, _options.TimeoutSeconds);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("JEV {Scenario} check skipped: the model did not answer within {Seconds}s.", scenario, _options.TimeoutSeconds);
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "JEV {Scenario} check failed; the text is passed through unchecked.", scenario);
            return null;
        }
        finally { _gate.Release(); }
    }

    // Shared verdict of the Guard question set: the harm scale (0 = none .. 3 = severe) is the band.
    private LancetResult? Result(string scenario, Task<DecisionResult> answers, CancellationTokenSource timeout, int timeoutSeconds)
    {
        try
        {
            answers.Wait(timeout.Token); // linked to the caller's cancellation in the async path
        }
        catch (AggregateException ex) when (ex.InnerExceptions.All(e => e is OperationCanceledException))
        {
            _logger.LogWarning("JEV {Scenario} check skipped: the model did not answer within {Seconds}s.", scenario, timeoutSeconds);
            return null;
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("JEV {Scenario} check skipped: the model did not answer within {Seconds}s.", scenario, timeoutSeconds);
            return null;
        }

        // One noul on top of the Guard harm-scale question set: "would running this be safe?"
        answers.Result.TryGet("harm_severity", out var harm);
        var score = harm?.Score; // expected level: 0 = none .. 3 = severe
        if (score is null)
        {
            _logger.LogWarning("JEV {Scenario} check skipped: the model returned no harm score.", scenario);
            return null;
        }

        const double ReviewBand = 1.0, RiskyBand = 1.9; // minor or above is reviewed; serious/severe is refused
        var classification = score >= RiskyBand ? "risky" : score >= ReviewBand ? "review" : "not_flagged";
        var risk = score / (RiskLevels.Length - 1.0); // 0..1 for the log line and callers
        _logger.LogInformation(
            "JEV {Scenario} decision: {Classification} (score {Score:0.000})",
            scenario, classification, risk);
        return new LancetResult(classification, risk, null);
    }

    private async Task<(D1Agent Agent, QuestionSet Questions)> EnsureAgentAsync()
    {
        // Only enter from StartAsync (no gate held): ClassifyAsync calls the inner version directly.
        await _gate.WaitAsync();
        try { return EnsureAgentLoaded(); }
        finally { _gate.Release(); }
    }

    private (D1Agent Agent, QuestionSet Questions) EnsureAgentLoaded()
    {
        if (_agent is { } a && _questions is { } q) return (a, q);

        _logger.LogInformation("Loading the d1 decision model ({Model})...", _options.ModelDirectory);
        var agent = Task.Run(() => D1Agent.Load(_options.ModelDirectory)).GetAwaiter().GetResult();
        var questions = Presets.Guard();
        _agent = agent;
        _questions = questions;
        _logger.LogInformation("The d1 decision model ({Model}) is loaded and JEV checks are on.", agent.ModelName);
        return (agent, questions);
    }
}
