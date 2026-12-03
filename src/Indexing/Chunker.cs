using Microsoft.Extensions.Options;
using RepoManager.Configuration;

namespace RepoManager.Indexing;

/// <param name="Symbol">Stored with the chunk and included in full-text search, e.g. "MyApp.Net.RetryPolicy.Execute".</param>
/// <param name="Context">Embedding-only hint (never stored/returned): tells the model what the chunk belongs to.</param>
public sealed record Chunk(int Ordinal, int StartLine, int EndLine, string Content, string? Symbol = null, string? Context = null);

public interface IChunker
{
    IReadOnlyList<Chunk> Chunk(string content, string? language);
}

/// <summary>Picks a structure-aware chunker (C#, Markdown) where one exists; everything else gets line windows.</summary>
public sealed class CompositeChunker(
    RoslynCSharpChunker csharp,
    MarkdownChunker markdown,
    LineWindowChunker lineWindows,
    ILogger<CompositeChunker> logger) : IChunker
{
    public IReadOnlyList<Chunk> Chunk(string content, string? language)
    {
        IChunker? specialised = language switch
        {
            "csharp" => csharp,
            "markdown" => markdown,
            _ => null,
        };

        if (specialised is not null)
        {
            try
            {
                var chunks = specialised.Chunk(content, language);
                if (chunks.Count > 0) return chunks;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "{Language} chunking failed; falling back to line windows", language);
            }
        }
        return lineWindows.Chunk(content, language);
    }
}

/// <summary>
/// Language-agnostic baseline: fixed line windows with overlap, capped by characters.
/// TODO: add syntax-aware chunkers for other languages (tree-sitter) the way <see cref="RoslynCSharpChunker"/> does for C#.
/// </summary>
public sealed class LineWindowChunker(IOptions<IndexerOptions> options) : IChunker
{
    private readonly ChunkingOptions _o = options.Value.Chunking;

    public IReadOnlyList<Chunk> Chunk(string content, string? language) =>
        Split(content, firstLine: 1).Select((w, i) => new Chunk(i, w.StartLine, w.EndLine, w.Text)).ToList();

    /// <summary>Windows over <paramref name="content"/>; line numbers are offset so they stay file-absolute.</summary>
    public IReadOnlyList<(int StartLine, int EndLine, string Text)> Split(string content, int firstLine)
    {
        var lines = content.Split('\n');
        var windows = new List<(int, int, string)>();
        var step = Math.Max(1, _o.MaxLines - _o.OverlapLines);

        for (var start = 0; start < lines.Length; start += step)
        {
            var end = Math.Min(lines.Length, start + _o.MaxLines);
            var text = string.Join('\n', lines[start..end]);

            // Never drop text: an over-long window (e.g. one huge line) is cut into several pieces that
            // share the window's line range.
            foreach (var piece in SplitLong(text, _o.MaxChars))
                if (!string.IsNullOrWhiteSpace(piece))
                    windows.Add((firstLine + start, firstLine + end - 1, piece));

            if (end == lines.Length) break;
        }
        return windows;
    }

    private static IEnumerable<string> SplitLong(string text, int max)
    {
        if (text.Length <= max)
        {
            yield return text;
            yield break;
        }

        // Even pieces (4009 chars -> 2 x ~2000, not 4000 + a 9-char tail), cut at whitespace where possible.
        var parts = (int)Math.Ceiling(text.Length / (double)max);
        while (parts > 1)
        {
            var target = text.Length / parts;
            var cut = text.LastIndexOfAny([' ', '\t', '\n'], target - 1, Math.Max(1, target / 2));
            if (cut <= 0) cut = target;
            yield return text[..cut].TrimEnd();
            text = text[cut..].TrimStart();
            parts--;
        }

        // Short cuts can leave the remainder over budget in rare cases; keep going rather than exceed it.
        foreach (var rest in SplitLong(text, max)) yield return rest;
    }
}
