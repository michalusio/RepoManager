using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Options;
using Npgsql;
using RepoManager.Configuration;

namespace RepoManager.Infrastructure;

/// <summary>
/// Makes "just run the project" work: before anything touches the database, make sure Postgres (and Ollama, if it
/// is the embedding provider) are up, starting them from docker-compose.yml when they aren't.
///
/// Only services on this machine are considered, and only the ones that don't already answer on their port, so a
/// native install is never fought with a container for the same port. The services are left running on shutdown
/// (data and downloaded models persist; stop them with `docker compose down`).
/// </summary>
public sealed class DockerComposeBootstrapper(
    IOptions<InfrastructureOptions> infrastructure,
    IOptions<IndexerOptions> indexer,
    IConfiguration configuration,
    IHostEnvironment environment,
    ILogger<DockerComposeBootstrapper> logger)
{
    private sealed record Dependency(string Service, string Host, int Port, bool Required);

    public async Task EnsureAsync(CancellationToken ct)
    {
        var options = infrastructure.Value;
        var dependencies = LocalDependencies();

        var down = new List<Dependency>();
        foreach (var d in dependencies)
            if (!await IsReachableAsync(d.Host, d.Port, ct)) down.Add(d);

        if (down.Count > 0)
        {
            if (options.AutoStartDockerCompose) await StartAsync(down.Select(d => d.Service).ToList(), options, ct);
            else logger.LogWarning("Not reachable: {Services}. Start them with `docker compose up -d` or set Infrastructure:AutoStartDockerCompose=true.",
                string.Join(", ", down.Select(d => $"{d.Service} ({d.Host}:{d.Port})")));
        }

        // Postgres is not optional: fail here with a clear message instead of a stack trace from the first query.
        foreach (var d in dependencies.Where(d => d.Required))
        {
            if (!await WaitReachableAsync(d.Host, d.Port, TimeSpan.FromSeconds(down.Contains(d) ? 30 : 0), ct))
                throw new InvalidOperationException(
                    $"Cannot reach {d.Service} at {d.Host}:{d.Port}. Start it (`docker compose up -d {d.Service}`) " +
                    "or set Infrastructure:AutoStartDockerCompose=true and make sure Docker is running.");
        }
    }

    /// <summary>Backing services that live on this machine and could therefore be started from the compose file.</summary>
    private List<Dependency> LocalDependencies()
    {
        var result = new List<Dependency>();

        var connectionString = configuration.GetConnectionString("Postgres");
        if (!string.IsNullOrWhiteSpace(connectionString))
        {
            var cs = new NpgsqlConnectionStringBuilder(connectionString);
            var host = cs.Host?.Split(',')[0].Trim();
            if (host is not null && IsLocal(host)) result.Add(new Dependency("postgres", host, cs.Port, Required: true));
        }

        var embedding = indexer.Value.Embedding;
        if (embedding.Provider == "Ollama" && Uri.TryCreate(embedding.Endpoint, UriKind.Absolute, out var uri) && IsLocal(uri.Host))
            result.Add(new Dependency("ollama", uri.Host, uri.Port, Required: false));

        return result;
    }

    private async Task StartAsync(IReadOnlyList<string> services, InfrastructureOptions options, CancellationToken ct)
    {
        var composeFile = Path.IsPathRooted(options.ComposeFile)
            ? options.ComposeFile
            : Path.Combine(environment.ContentRootPath, options.ComposeFile);

        if (!File.Exists(composeFile))
        {
            logger.LogError("Compose file not found: {File} (Infrastructure:ComposeFile)", composeFile);
            return;
        }

        logger.LogInformation("Starting {Services} via docker compose ({File}). The first run downloads images and can take a few minutes...",
            string.Join(", ", services), composeFile);

        var psi = new ProcessStartInfo("docker")
        {
            WorkingDirectory = Path.GetDirectoryName(composeFile)!,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in new[] { "compose", "-f", composeFile, "up", "-d", "--wait" }.Concat(services)) psi.ArgumentList.Add(a);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(10, options.StartTimeoutSeconds)));

        try
        {
            using var process = Process.Start(psi)!;
            void Log(string? line) { if (!string.IsNullOrWhiteSpace(line)) logger.LogInformation("docker: {Line}", line.Trim()); }
            process.OutputDataReceived += (_, e) => Log(e.Data);
            process.ErrorDataReceived += (_, e) => Log(e.Data);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
                if (ct.IsCancellationRequested) throw;
                logger.LogError("`docker compose up` did not finish within {Seconds}s; giving up.", options.StartTimeoutSeconds);
                return;
            }

            if (process.ExitCode != 0)
                logger.LogError("`docker compose up` failed with exit code {Code}. Is Docker running?", process.ExitCode);
            else
                logger.LogInformation("docker compose services are up: {Services}", string.Join(", ", services));
        }
        catch (Win32Exception ex)
        {
            logger.LogError("Could not run `docker`: {Reason} (is Docker installed and on PATH?)", ex.Message);
        }
    }

    private static bool IsLocal(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host is "127.0.0.1" or "::1" or "[::1]";

    private static async Task<bool> WaitReachableAsync(string host, int port, TimeSpan patience, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + patience;
        while (true)
        {
            if (await IsReachableAsync(host, port, ct)) return true;
            if (DateTime.UtcNow >= deadline) return false;
            await Task.Delay(500, ct);
        }
    }

    private static async Task<bool> IsReachableAsync(string host, int port, CancellationToken ct)
    {
        // Probe each resolved address on its own, IPv4 first: "localhost" resolves to ::1 first on Windows, a published
        // Docker port only listens on 127.0.0.1, and a single connect with one shared timeout would burn it all on ::1.
        IPAddress[] addresses;
        try { addresses = await Dns.GetHostAddressesAsync(host, ct); }
        catch (SocketException) { return false; }

        foreach (var address in addresses.OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1))
        {
            try
            {
                using var client = new TcpClient(address.AddressFamily);
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(1));
                await client.ConnectAsync(address, port, cts.Token);
                return true;
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException && !ct.IsCancellationRequested)
            {
                // try the next address
            }
        }
        return false;
    }
}
