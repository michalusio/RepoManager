using System.Diagnostics;
using System.Text;

namespace RepoIndexer.Git;

/// <summary>
/// Thin wrapper over the git executable. Shelling out keeps behaviour identical to the user's git
/// (worktrees, sparse checkout, autocrlf, filters, .gitignore) at the cost of process overhead.
/// LibGit2Sharp is an alternative but lags behind git on worktree / index-format features.
/// </summary>
public sealed class GitCli(ILogger<GitCli> logger)
{
    public Task<string> RunAsync(string workingDirectory, CancellationToken ct, params string[] args) =>
        RunAsync(workingDirectory, stdin: null, ct, args);

    public async Task<string> RunAsync(string workingDirectory, string? stdin, CancellationToken ct, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = stdin is not null,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        // Paths with non-ASCII characters go in via stdin; (only allowed when stdin is redirected).
        if (stdin is not null) psi.StandardInputEncoding = new UTF8Encoding(false);
        // Never quote/escape non-ASCII paths; never prompt; never take optional locks (we're a background reader).
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("core.quotepath=off");
        psi.ArgumentList.Add("--no-optional-locks");

        // Never run the Git LFS filter on our behalf. With it active, `git ls-files --modified` spawns a
        // `git-lfs filter-process` on every scan, and for an LFS file whose stat info is dirty it runs the clean filter:
        // reads the entire (possibly huge) file and copies it into .git/lfs/objects. LFS files are dropped from the
        // snapshot anyway (see LfsDetector), so git comparing them as plain content is harmless.
        // `required=false` because `git lfs install` sets it to true, and git aborts when a required filter is absent.
        foreach (var setting in new[] { "filter.lfs.process=", "filter.lfs.clean=", "filter.lfs.smudge=", "filter.lfs.required=false" })
        {
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(setting);
        }
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start git.");

        var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = process.StandardError.ReadToEndAsync(ct);

        if (stdin is not null)
        {
            await process.StandardInput.WriteAsync(stdin.AsMemory(), ct);
            process.StandardInput.Close();
        }

        await process.WaitForExitAsync(ct);
        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        if (process.ExitCode != 0)
        {
            logger.LogDebug("git {Args} failed in {Dir}: {Err}", string.Join(' ', args), workingDirectory, stderr);
            throw new GitException($"git {string.Join(' ', args)} exited with {process.ExitCode}: {stderr.Trim()}");
        }

        return stdout;
    }

    public static string[] SplitNul(string output) =>
        output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
}

public sealed class GitException(string message) : Exception(message);
