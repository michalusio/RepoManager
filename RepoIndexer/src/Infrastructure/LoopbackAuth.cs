using System.Security.Cryptography;

namespace RepoIndexer.Infrastructure;/// <summary>
/// Shared protection for the loopback servers (RepoIndexer :5199, RepoAgent UI :5200): a Host header check
/// (blocks DNS rebinding, where a web page's own domain resolves to 127.0.0.1) plus a bearer token that
/// cross-origin pages cannot know or read (they can send requests, but not read responses without it).
///
/// The token is generated on first use and stored in a file under the user profile, so both apps — and any
/// launch script — obtain it the same way without manual setup:
///   Windows: %LOCALAPPDATA%\RepoManager\loopback-token.txt
///   Linux:   ~/.local/share/RepoManager/loopback-token.txt
/// </summary>
public static class LoopbackAuth
{
    /// <summary>Tests may redirect the token file (e.g. to a temp directory).</summary>
    internal static string? TokenPathOverride { get; set; }

    private static string TokenPath =>
        TokenPathOverride ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RepoManager", "loopback-token.txt");

    /// <summary>true for the only Host values the loopback servers accept: localhost, 127.0.0.1, [::1].</summary>
    public static bool IsLoopbackHost(string? host)
    {
        if (string.IsNullOrEmpty(host)) return false;
        return host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
               || host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase)
               || host.Equals("::1", StringComparison.Ordinal)
               || host.Equals("[::1]", StringComparison.Ordinal);
    }

    /// <summary>True when the request carries the token as "Authorization: Bearer &lt;token&gt;". Constant-time compare.</summary>
    public static bool HasValidToken(string? authorizationHeader, string token) =>
        authorizationHeader is not null
        && authorizationHeader.StartsWith("Bearer ", StringComparison.Ordinal)
        && FixedTimeEquals(authorizationHeader["Bearer ".Length..].Trim(), token);

    /// <summary>The shared token; created (and the file written) on first use. Safe to call from several processes.</summary>
    public static string GetOrCreateToken()
    {
        const int attempts = 10;
        for (var attempt = 0; ; attempt++)
        {
            var existing = TryReadToken();
            if (existing is not null) return existing;

            var candidate = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(TokenPath)!);
                using var stream = new FileStream(TokenPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                using var writer = new StreamWriter(stream);
                writer.Write(candidate);
                return candidate;
            }
            catch (IOException) when (attempt < attempts)
            {
                // Another process created (or is mid-writing) the file: retry reading it.
                Thread.Sleep(100);
            }
        }
    }

    /// <summary>The shared token if it already exists, null otherwise (does not create it).</summary>
    public static string? TryReadToken()
    {
        try
        {
            var token = File.Exists(TokenPath) ? File.ReadAllText(TokenPath).Trim() : null;
            return string.IsNullOrEmpty(token) ? null : token;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private static bool FixedTimeEquals(string a, string b)
    {
        var bytesA = System.Text.Encoding.UTF8.GetBytes(a);
        var bytesB = System.Text.Encoding.UTF8.GetBytes(b);
        return bytesA.Length == bytesB.Length && CryptographicOperations.FixedTimeEquals(bytesA, bytesB);
    }
}
