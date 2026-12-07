using Microsoft.Extensions.Logging.Abstractions;
using RepoIndexer.Git;

namespace RepoIndexer.Tests;

/// <summary>Throwaway git repository in a temp directory for integration tests.</summary>
public sealed class TestGitRepo : IAsyncDisposable
{
    public string Path { get; }
    public GitCli Git { get; } = new(NullLogger<GitCli>.Instance);

    private TestGitRepo(string path) => Path = path;

    public static async Task<TestGitRepo> CreateAsync(bool init = true)
    {
        var dir = Directory.CreateTempSubdirectory("rm-repo-");
        var repo = new TestGitRepo(dir.FullName);
        if (init)
        {
            await repo.Git.RunAsync(dir.FullName, CancellationToken.None, "init");
            await repo.Git.RunAsync(dir.FullName, CancellationToken.None, "config", "user.email", "test@example.com");
            await repo.Git.RunAsync(dir.FullName, CancellationToken.None, "config", "user.name", "Test");
            await repo.Git.RunAsync(dir.FullName, CancellationToken.None, "config", "commit.gpgsign", "false");
        }
        return repo;
    }

    public async Task WriteAsync(string relativePath, string content, bool commit = false, string message = "commit")
    {
        var full = System.IO.Path.Combine(Path, relativePath);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
        await File.WriteAllTextAsync(full, content);
        if (commit) await CommitAsync(relativePath, message);
    }

    public async Task CommitAsync(string addPath, string message)
    {
        await Git.RunAsync(Path, CancellationToken.None, "add", addPath);
        await Git.RunAsync(Path, CancellationToken.None, "commit", "-m", message);
    }

    public Task<string> RunAsync(params string[] args) => Git.RunAsync(Path, CancellationToken.None, args);

    public string FullPath(string relativePath) => System.IO.Path.Combine(Path, relativePath);

    public async ValueTask DisposeAsync()
    {
        for (var i = 0; i < 3; i++)
        {
            try
            {
                // Git stores its object files read-only; Directory.Delete cannot remove those on Windows.
                foreach (var dir in Directory.EnumerateDirectories(Path, "*", SearchOption.AllDirectories))
                    File.SetAttributes(dir, FileAttributes.Normal);
                foreach (var file in Directory.EnumerateFiles(Path, "*", SearchOption.AllDirectories))
                    File.SetAttributes(file, FileAttributes.Normal);

                Directory.Delete(Path, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && i < 2)
            {
                await Task.Delay(100);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return; // best effort: never fail a test over temp-dir cleanup
            }
        }
    }
}