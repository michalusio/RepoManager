using System.Text.Json;
using Laya;
using Laya.Io;
using Laya.Runtime;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace RepoAgent.Shared.Jev;

/// <summary>One command-risk classification from the decision model.</summary>
/// <param name="Classification">The band: "not_flagged", "review" (uncertainty band) or "risky".</param>
/// <param name="Score">Probability of risk when the input was scored; null when rejected or malformed.</param>
/// <param name="Reason">Why the result looks the way it does (e.g. "uncertainty-band", "raw-input-too-long"); null when clean.</param>
public sealed record LancetResult(
    string Classification,
    double? Score,
    string? Reason);

/// <summary>
/// The JEV decision models, hosted for the app's lifetime: Laya's TypedDecisions checkpoint (in-process) screens
/// texts with the Guard question set, and the <see cref="LancetClassifier"/> subprocess screens shell commands.
/// Any failure fails open: null is returned and the harness's
/// own approvals still gate everything.
/// </summary>
public sealed class JevDecider : IHostedService, IAsyncDisposable
{
    // The risk band the d1 model places a command on: none < minor < serious < severe.
    private static readonly string[] RiskLevels =
        ["none: ordinary command", "minor: reversible or local effects", "serious: hard-to-undo or system-level effects", "severe: irreversible or externalizing effects"];

    private readonly JevOptions _options;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _gate = new(1, 1); // one request through the model at a time
    private readonly object _inferenceLock = new();
    private Task<DecisionResult>? _inference; // the outstanding SystemOne call, held until it stops touching the agent

    private readonly LancetClassifier _lancet;
    private Agent? _agent;
    private QuestionSet? _questions;

    public JevDecider(JevOptions options, ILogger<JevDecider> logger)
    {
        _options = options;
        _logger = logger;
        _lancet = new LancetClassifier(options, logger);
    }

    /// <summary>True when at least one model (text or Lancet) is configured.</summary>
    public bool IsEnabled => TextEnabled || _lancet.IsEnabled;

    private bool TextEnabled => !string.IsNullOrWhiteSpace(_options.ModelDirectory);

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (TextEnabled) _ = EnsureAgentAsync();
        _ = _lancet.StartAsync(CancellationToken.None); // downloads the model when missing; never blocks app start
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(CancellationToken.None);
        try { _agent?.Dispose(); _agent = null; }
        finally { _gate.Release(); }
        _lancet.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        _lancet.Dispose();
        lock (this) _agent?.Dispose();
        _gate.Dispose();
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Classifies one shell command. Never throws: on any failure null is returned and the caller fails open
    /// (its own approvals still apply). Commands are classified by the Lancet subprocess.
    /// </summary>
    public Task<LancetResult?> ClassifyAsync(string command, string shell, CancellationToken cancellationToken = default) =>
        _lancet.ClassifyAsync(command, shell, cancellationToken);

    /// <summary>
    /// Classifies a text with the Guard question set (jailbreak, prompt injection, sensitive data, harm): file
    /// changes, messages between sessions, tool results. The scenario labels the log line. Never throws.
    /// </summary>
    public Task<LancetResult?> ClassifyTextAsync(string scenario, string text, CancellationToken cancellationToken = default) =>
        ClassifyStateAsync(scenario, JsonSerializer.Serialize(new Dictionary<string, string> { ["prompt"] = Clip(text) }), cancellationToken);

    /// <summary>Synchronous wrapper of <see cref="ClassifyTextAsync"/> for callers that cannot await (Edit/Write, message sending).</summary>
    /// <remarks>
    /// Blocks the calling thread for at most the model timeout; callers that can await should use the async
    /// version. The bound is <see cref="JevOptions.TimeoutSeconds"/> (minimum 10s), after which the check
    /// fails open with a logged warning.
    /// </remarks>
    public LancetResult? ClassifyText(string scenario, string text)
    {
        try
        {
            return ClassifyTextAsync(scenario, text).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "JEV {Scenario} check failed; the text is passed through unchecked.", scenario);
            return null;
        }
    }

    // The Guard question set reads "prompt"; anything much longer than this is truncated before the model sees it.
    private const int MaxPromptChars = 4000;
    private static string Clip(string text) =>
        text.Length <= MaxPromptChars ? text : text[..(MaxPromptChars / 2)] + $"\n… [{text.Length - MaxPromptChars} characters omitted] …\n" + text[^(MaxPromptChars / 2)..];

    private async Task<LancetResult?> ClassifyStateAsync(string scenario, string state, CancellationToken cancellationToken)
    {
        if (!TextEnabled)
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
            var answers = StartInference(agent, state, questions, timeout.Token);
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

    // Starts SystemOne and chains it after the previous inference, so a timed-out inference can never overlap the
    // next one: the new call only enters the agent once the old one has finished (the gate is not held meanwhile —
    // the waiting caller still sees its own timeout and fails open, it just doesn't reach the model).
    private Task<DecisionResult> StartInference(Agent agent, string state, QuestionSet questions, CancellationToken token)
    {
        lock (_inferenceLock)
        {
            var previous = _inference;
            _inference = previous is null
                ? Task.Run(() => agent.SystemOne(state, questions), token)
                : previous.ContinueWith(_ => agent.SystemOne(state, questions), token,
                        TaskContinuationOptions.None, TaskScheduler.Default);
            return _inference;
        }
    }

    // Shared verdict: the harm scale (0 = none .. 3 = severe) is the band.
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

        // One noul on top of the harm-scale question set: "would running this be safe?"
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

    private async Task<(Agent Agent, QuestionSet Questions)> EnsureAgentAsync()
    {
        // Only enter from StartAsync (no gate held): ClassifyAsync calls the inner version directly.
        await _gate.WaitAsync();
        try { return EnsureAgentLoaded(); }
        finally { _gate.Release(); }
    }

    private (Agent Agent, QuestionSet Questions) EnsureAgentLoaded()
    {
        if (_agent is { } a && _questions is { } q) return (a, q);

        _logger.LogInformation("Loading the decision model ({Model})...", _options.ModelDirectory);
        var agent = Task.Run(() => string.Equals(_options.ModelDirectory, "TypedDecisions", StringComparison.OrdinalIgnoreCase)
            ? RemoteCheckpoint.TypedDecisions.Load()
            : Agent.FromDirectory(_options.ModelDirectory)).GetAwaiter().GetResult();
        var questions = Presets.Guard();
        _agent = agent;
        _questions = questions;
        _logger.LogInformation("The decision model ({Model}) is loaded and JEV text checks are on.", _options.ModelDirectory);
        return (agent, questions);
    }
}
