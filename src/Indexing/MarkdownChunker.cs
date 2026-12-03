using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using RepoManager.Configuration;

namespace RepoManager.Indexing;

/// <summary>
/// Splits Markdown by its heading structure:
///
/// - Every ATX heading (<c># ...</c> to <c>###### ...</c>) starts a section; headings inside fenced code blocks
///   are ignored, YAML front matter stays with the first section.
/// - A section that fits <c>Chunking:MaxChars</c> is one chunk. Tiny sections (a heading with a sentence) are merged
///   into their following neighbours so we don't embed 80-character fragments.
/// - An oversized section is split at paragraph boundaries; a fenced code block is never cut in the middle unless
///   it alone exceeds the budget (then it falls back to line windows).
/// - Every chunk carries its heading trail ("Install > Docker > Compose") as symbol and embedding context, so a
///   chunk from the middle of a long section still knows where it lives.
///
/// Setext headings (underlined with === / ---) are not recognised; they stay part of the surrounding text.
/// </summary>
public sealed partial class MarkdownChunker(IOptions<IndexerOptions> options, LineWindowChunker lineWindows) : IChunker
{
    private readonly int _budget = options.Value.Chunking.MaxChars;

    /// <summary>Line indices; <paramref name="End"/> is exclusive.</summary>
    private sealed record Section(int Start, int End, string Trail, string Title);

    public IReadOnlyList<Chunk> Chunk(string content, string? language)
    {
        var lines = content.Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
        var cumulative = new int[lines.Length + 1]; // characters before line i, newlines included
        for (var i = 0; i < lines.Length; i++) cumulative[i + 1] = cumulative[i] + lines[i].Length + 1;

        var chunks = new List<Chunk>();
        var sections = FindSections(lines);
        var minSectionChars = Math.Min(400, _budget / 4);

        for (var i = 0; i < sections.Count;)
        {
            var first = sections[i];
            var end = first.End;
            var j = i;
            while (cumulative[end] - cumulative[first.Start] < minSectionChars
                   && j + 1 < sections.Count
                   && cumulative[sections[j + 1].End] - cumulative[first.Start] <= _budget)
            {
                j++;
                end = sections[j].End;
            }

            // Name the chunk after the first real heading it contains (a leading preamble / front matter has none).
            var merged = sections.Skip(i).Take(j - i + 1).ToList();
            var named = merged.FirstOrDefault(s => s.Trail.Length > 0);
            var symbol = named?.Trail;
            var context = symbol is null ? null : $"Markdown section: {symbol}";
            if (context is not null && merged.Count > 1)
                context += $" (+ {string.Join(", ", merged.Where(s => s != named && s.Title.Length > 0).Select(s => s.Title))})";

            EmitSection(lines, cumulative, first.Start, end, symbol, context, chunks);
            i = j + 1;
        }
        return chunks;
    }

    private static List<Section> FindSections(string[] lines)
    {
        var sections = new List<Section>();
        var stack = new List<(int Level, string Title)>();
        string trail = "", title = "";
        var sectionStart = 0;
        var i = 0;
        char fence = '\0';
        var fenceLength = 0;

        // YAML front matter: skip it for heading detection (it belongs to the first section).
        if (lines.Length > 0 && lines[0].TrimEnd() == "---")
        {
            for (var k = 1; k < lines.Length; k++)
            {
                if (lines[k].TrimEnd() is "---" or "...") { i = k + 1; break; }
            }
        }

        for (; i < lines.Length; i++)
        {
            var fenceBefore = fence;
            UpdateFence(lines[i], ref fence, ref fenceLength);
            if (fenceBefore != '\0' || fence != '\0') continue;

            var m = Heading().Match(lines[i]);
            if (!m.Success) continue;

            if (i > sectionStart) sections.Add(new Section(sectionStart, i, trail, title));

            var level = m.Groups[1].Length;
            title = m.Groups[2].Value.Trim();
            stack.RemoveAll(h => h.Level >= level);
            stack.Add((level, title));
            trail = string.Join(" > ", stack.Select(h => h.Title));
            sectionStart = i;
        }

        sections.Add(new Section(sectionStart, lines.Length, trail, title));
        return sections;
    }

    private void EmitSection(string[] lines, int[] cumulative, int start, int end, string? symbol, string? context, List<Chunk> chunks)
    {
        while (start < end && string.IsNullOrWhiteSpace(lines[start])) start++;
        while (end > start && string.IsNullOrWhiteSpace(lines[end - 1])) end--;
        if (start >= end) return;

        void Add(int s, int e) =>
            chunks.Add(new Chunk(chunks.Count, s + 1, e, string.Join('\n', lines[s..e]), symbol, context));

        if (cumulative[end] - cumulative[start] <= _budget)
        {
            Add(start, end);
            return;
        }

        // Too big: pack whole paragraphs / code fences up to the budget.
        var blocks = FindBlocks(lines, start, end);
        var tiny = Math.Min(400, _budget / 4);

        // A single paragraph / code block over the budget: line windows (long lines are cut, never dropped).
        void AddWindows(int s, int e)
        {
            foreach (var (startLine, endLine, text) in lineWindows.Split(string.Join('\n', lines[s..e]), s + 1))
                chunks.Add(new Chunk(chunks.Count, startLine, endLine, text, symbol, context));
        }

        int Len(int s, int e) => cumulative[e] - cumulative[s];

        for (var i = 0; i < blocks.Count;)
        {
            var (bs, be) = blocks[i];
            if (Len(bs, be) > _budget)
            {
                AddWindows(bs, be);
                i++;
                continue;
            }

            var j = i;
            while (j + 1 < blocks.Count && Len(bs, blocks[j + 1].End) <= _budget)
            {
                j++;
                be = blocks[j].End;
            }

            // A heading / short intro directly before an oversized block stays attached to it
            // instead of becoming a tiny chunk of its own.
            if (j + 1 < blocks.Count && Len(blocks[j + 1].Start, blocks[j + 1].End) > _budget && Len(bs, be) < tiny)
            {
                AddWindows(bs, blocks[j + 1].End);
                i = j + 2;
                continue;
            }

            Add(bs, be);
            i = j + 1;
        }
    }

    /// <summary>Runs of non-blank lines; blank lines inside a fenced code block do not split it.</summary>
    private static List<(int Start, int End)> FindBlocks(string[] lines, int start, int end)
    {
        var blocks = new List<(int, int)>();
        int? blockStart = null;
        char fence = '\0';
        var fenceLength = 0;

        for (var k = start; k < end; k++)
        {
            var fenceBefore = fence;
            UpdateFence(lines[k], ref fence, ref fenceLength);

            if (fenceBefore == '\0' && string.IsNullOrWhiteSpace(lines[k]))
            {
                if (blockStart is not null) { blocks.Add((blockStart.Value, k)); blockStart = null; }
                continue;
            }
            blockStart ??= k;
        }
        if (blockStart is not null) blocks.Add((blockStart.Value, end));
        return blocks;
    }

    /// <summary>Tracks ``` / ~~~ fences. After the call, <paramref name="fence"/> is non-zero while inside (or opening) one.</summary>
    private static void UpdateFence(string line, ref char fence, ref int fenceLength)
    {
        var t = line.TrimStart();
        if (t.Length < 3 || (t[0] != '`' && t[0] != '~')) return;

        var run = 0;
        while (run < t.Length && t[run] == t[0]) run++;
        if (run < 3) return;

        if (fence == '\0')
        {
            fence = t[0];
            fenceLength = run;
        }
        else if (t[0] == fence && run >= fenceLength && t[run..].Trim().Length == 0)
        {
            fence = '\0';
        }
    }

    [GeneratedRegex(@"^ {0,3}(#{1,6})[ \t]+(.*?)(?:[ \t]+#+)?[ \t]*$")]
    private static partial Regex Heading();
}
