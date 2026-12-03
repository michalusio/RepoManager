using System.IO.Enumeration;
using Microsoft.Extensions.Options;
using RepoManager.Configuration;

namespace RepoManager.Indexing;

public enum SkipReason { None, Binary, TooLarge, Sensitive, Excluded, Lfs }

/// <summary>Decides what gets embedded. Anything that reaches the DB may end up in an LLM prompt - be conservative.</summary>
public sealed class FileClassifier(IOptions<IndexerOptions> options)
{
    private readonly IndexerOptions _o = options.Value;

    private static readonly Dictionary<string, string> Languages = new(StringComparer.OrdinalIgnoreCase)
    {
        [".cs"] = "csharp", [".fs"] = "fsharp", [".vb"] = "vb", [".ts"] = "typescript", [".tsx"] = "typescript",
        [".js"] = "javascript", [".jsx"] = "javascript", [".mjs"] = "javascript", [".py"] = "python", [".go"] = "go",
        [".rs"] = "rust", [".java"] = "java", [".kt"] = "kotlin", [".rb"] = "ruby", [".php"] = "php",
        [".c"] = "c", [".h"] = "c", [".cpp"] = "cpp", [".hpp"] = "cpp", [".swift"] = "swift", [".sql"] = "sql",
        [".md"] = "markdown", [".markdown"] = "markdown", [".json"] = "json", [".yml"] = "yaml", [".yaml"] = "yaml", [".xml"] = "xml",
        [".csproj"] = "xml", [".props"] = "xml", [".targets"] = "xml", [".html"] = "html", [".css"] = "css",
        [".scss"] = "scss", [".sh"] = "shell", [".ps1"] = "powershell", [".tf"] = "terraform", [".proto"] = "protobuf",
    };

    public string? DetectLanguage(string path) =>
        Languages.GetValueOrDefault(Path.GetExtension(path));

    /// <summary>True for file types that must never be indexed at all (see <see cref="IndexerOptions.BinaryPatterns"/>).</summary>
    public bool IsBinaryAsset(string repoRelativePath) =>
        Matches(Path.GetFileName(repoRelativePath), repoRelativePath, _o.BinaryPatterns);

    /// <summary>Cheap, path-only checks (before reading the file).</summary>
    public SkipReason ClassifyPath(string repoRelativePath, long size)
    {
        var name = Path.GetFileName(repoRelativePath);
        if (Matches(name, repoRelativePath, _o.SensitivePatterns)) return SkipReason.Sensitive;
        if (IsBinaryAsset(repoRelativePath)) return SkipReason.Binary;
        if (Matches(name, repoRelativePath, _o.ExcludePatterns)) return SkipReason.Excluded;
        if (size > _o.MaxFileBytes) return SkipReason.TooLarge;
        return SkipReason.None;
    }

    public static bool LooksBinary(ReadOnlySpan<byte> head) => head[..Math.Min(head.Length, 8000)].Contains((byte)0);

    private static bool Matches(string name, string path, IEnumerable<string> patterns) =>
        patterns.Any(p => FileSystemName.MatchesSimpleExpression(p, p.Contains('/') ? path : name, ignoreCase: true));
}
