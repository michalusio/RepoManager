using System.Security.Cryptography;

namespace RepoAgent.Infrastructure;

/// <summary>
/// Shared protection for the loopback servers (RepoIndexer :5199, RepoAgent UI :5200). A Host header check
/// here blocks DNS rebinding (a web page's own domain resolving to 127.0.0.1 — the page could then read the
/// UI, which can run shell commands). The shared bearer token is the companion check in RepoIndexer.
///
/// The token lives in one file under the user profile, so both apps obtain it the same way:
///   Windows: %LOCALAPPDATA%\RepoManager\loopback-token.txt
///   Linux:   ~/.local/share/RepoManager/loopback-token.txt
/// </summary>
public static class LoopbackAuth
{
    /// <summary>Tests may redirect the token file (e.g. to a temp directory).</summary>
    internal static string? TokenPathOverride;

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

    /// <summary>true when the URL targets this machine's loopback interface (the token then applies).</summary>
    public static bool IsLoopbackUrl(string? url)
    {
        if (string.IsNullOrEmpty(url)) return false;
        return Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
               && (uri.IsLoopback || IsLoopbackHost(uri.Host));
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

    /// <summary>True when the request carries the token as "Authorization: Bearer &lt;token&gt;". Constant-time compare.</summary>
    public static bool HasValidToken(string? authorizationHeader, string token) =>
        authorizationHeader is not null
        && authorizationHeader.StartsWith("Bearer ", StringComparison.Ordinal)
        && FixedTimeEquals(authorizationHeader["Bearer ".Length..].Trim(), token);

    private static bool FixedTimeEquals(string a, string b)
    {
        var bytesA = System.Text.Encoding.UTF8.GetBytes(a);
        var bytesB = System.Text.Encoding.UTF8.GetBytes(b);
        return bytesA.Length == bytesB.Length && CryptographicOperations.FixedTimeEquals(bytesA, bytesB);
    }
}
