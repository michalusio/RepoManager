using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace RepoAgent.Shared.Jev;

/// <summary>
/// The Lancet Nano command-risk classifier: the bundled <c>classify.py</c> run as a long-lived Python subprocess
/// (JSON lines on stdin/stdout, stderr forwarded to the logger). The 146 MB <c>encoder-int8.onnx</c> is not in the
/// repo: it is downloaded into the application directory when missing. Never throws: failures return null.
/// </summary>
public sealed class LancetClassifier : IDisposable
{
    private const string OnnxFile = "encoder-int8.onnx";

    private readonly JevOptions _options;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _modelDirectory = Path.Combine(AppContext.BaseDirectory, "Jev", "Lancet");
    private Process? _process;

    // The app's own venv (created on first start from requirements.txt), next to the model files.
    private string VenvDirectory => Path.Combine(_modelDirectory, ".venv");
    private string VenvPython => OperatingSystem.IsWindows()
        ? Path.Combine(VenvDirectory, "Scripts", "python.exe")
        : Path.Combine(VenvDirectory, "bin", "python");

    public LancetClassifier(JevOptions options, ILogger logger)
    {
        _options = options;
        _logger = logger;
    }

    public bool IsEnabled => !string.IsNullOrWhiteSpace(_options.LancetPython);

    /// <summary>Downloads the ONNX encoder when it is missing, then starts the subprocess so the first command doesn't pay for loading.</summary>
    public async Task StartAsync(CancellationToken ct)
    {
        if (!IsEnabled) return;
        await _gate.WaitAsync(ct);
        try
        {
            await EnsureVenvAsync(ct);
            await EnsureModelFileAsync(ct);
            EnsureProcess();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Lancet could not start; command screening falls back to the deterministic pre-check only.");
        }
        finally { _gate.Release(); }
    }

    /// <summary>Classifies one command. Null on any failure or timeout (fail-open).</summary>
    public async Task<LancetResult?> ClassifyAsync(string command, string shell, CancellationToken ct)
    {
        if (!IsEnabled) return null;
        await _gate.WaitAsync(ct);
        try
        {
            await EnsureVenvAsync(ct);
            await EnsureModelFileAsync(ct);
            var process = EnsureProcess();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(10, _options.TimeoutSeconds)));
            try
            {
                var request = JsonSerializer.Serialize(new { command, shell });
                await process.StandardInput.WriteLineAsync(request.AsMemory(), timeout.Token);
                await process.StandardInput.FlushAsync(timeout.Token);
                var line = await process.StandardOutput.ReadLineAsync(timeout.Token);
                if (line is null) throw new IOException("The Lancet process closed its output.");
                return Parse(line);
            }
            catch
            {
                Kill(); // a timed-out or broken process must not answer the next request's line
                throw;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("Lancet check skipped: no answer within {Seconds}s.", Math.Max(10, _options.TimeoutSeconds));
            return null;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Lancet check failed; the command is passed through unchecked.");
            return null;
        }
        finally { _gate.Release(); }
    }

    private LancetResult? Parse(string line)
    {
        using var doc = JsonDocument.Parse(line);
        var root = doc.RootElement;
        var classification = root.GetProperty("classification").GetString() ?? "review";
        double? score = root.TryGetProperty("score", out var s) && s.ValueKind == JsonValueKind.Number ? s.GetDouble() : null;
        var reason = root.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
        _logger.LogInformation("Lancet decision: {Classification} (score {Score})", classification, score?.ToString("0.000") ?? "n/a");
        return new LancetResult(classification, score, reason);
    }

    private Process EnsureProcess()
    {
        if (_process is { HasExited: false } alive) return alive;
        _process?.Dispose();

        var script = Path.Combine(_modelDirectory, "classify.py");
        var info = new ProcessStartInfo(VenvPython)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = _modelDirectory,
        };
        info.ArgumentList.Add("-I"); // isolated: no cwd/user-site imports
        info.ArgumentList.Add(script);
        info.ArgumentList.Add("--model");
        info.ArgumentList.Add(_modelDirectory);
        info.ArgumentList.Add("--threads");
        info.ArgumentList.Add(Math.Max(1, _options.LancetThreads).ToString());
        info.Environment["PYTHONIOENCODING"] = "utf-8";

        var process = new Process { StartInfo = info, EnableRaisingEvents = true };
        process.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data)) _logger.LogWarning("Lancet (python): {Line}", e.Data);
        };
        process.Exited += (_, _) => _logger.LogInformation("The Lancet process exited.");
        _logger.LogInformation("Starting Lancet: {Python} {Script}", VenvPython, script);
        process.Start();
        process.BeginErrorReadLine();
        _process = process;
        return process;
    }

    private void Kill()
    {
        try { _process?.Kill(entireProcessTree: true); } catch { /* already gone */ }
        _process?.Dispose();
        _process = null;
    }

    // Creates the venv with the configured base Python and installs requirements.txt into it when it is missing.
    private async Task EnsureVenvAsync(CancellationToken ct)
    {
        if (File.Exists(VenvPython)) return;

        _logger.LogInformation("Creating the Lancet Python environment in {Path} (first start only)...", VenvDirectory);
        try
        {
            await RunPythonAsync(_options.LancetPython, ["-m", "venv", VenvDirectory], ct);
            await RunPythonAsync(VenvPython, ["-m", "pip", "install", "--disable-pip-version-check", "-r", Path.Combine(_modelDirectory, "requirements.txt")], ct);
        }
        catch
        {
            // A half-built venv would pass the existence check next time.
            try { Directory.Delete(VenvDirectory, recursive: true); } catch { /* best effort */ }
            throw;
        }
        _logger.LogInformation("The Lancet Python environment is ready.");
    }

    private async Task RunPythonAsync(string python, string[] args, CancellationToken ct)
    {
        var info = new ProcessStartInfo(python)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = _modelDirectory,
        };
        foreach (var a in args) info.ArgumentList.Add(a);
        using var process = Process.Start(info) ?? throw new InvalidOperationException($"Could not start {python}.");
        process.OutputDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) _logger.LogInformation("Lancet setup: {Line}", e.Data); };
        process.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) _logger.LogWarning("Lancet setup: {Line}", e.Data); };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        await process.WaitForExitAsync(ct);
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"'{python} {string.Join(' ', args)}' exited with code {process.ExitCode}.");
    }

    // Downloads encoder-int8.onnx (to a .part file, then moved) when it is missing, and checks it against export.json.
    private async Task EnsureModelFileAsync(CancellationToken ct)
    {
        var target = Path.Combine(_modelDirectory, OnnxFile);
        if (File.Exists(target)) return;

        _logger.LogInformation("Downloading the Lancet model to {Path} (~146 MB)...", target);
        var part = target + ".part";
        using (var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan })
        using (var response = await http.GetAsync(_options.LancetModelUrl, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            response.EnsureSuccessStatusCode();
            await using var source = await response.Content.ReadAsStreamAsync(ct);
            await using var file = File.Create(part);
            await source.CopyToAsync(file, ct);
        }

        var expected = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(_modelDirectory, "export.json"), ct))
            .RootElement.GetProperty("sha256").GetProperty(OnnxFile).GetString();
        string actual;
        await using (var check = File.OpenRead(part))
            actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(check, ct));
        if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(part);
            throw new InvalidDataException($"The downloaded Lancet model does not match its expected SHA-256 ({actual}).");
        }
        File.Move(part, target, overwrite: true);
        _logger.LogInformation("The Lancet model is downloaded.");
    }

    public void Dispose()
    {
        Kill();
        _gate.Dispose();
    }
}
