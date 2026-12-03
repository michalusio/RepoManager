using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.Options;
using RepoManager.Configuration;

namespace RepoManager.Indexing;

/// <summary>
/// Splits C# along its structure instead of at arbitrary lines:
///
/// - A type that fits in <c>Chunking:MaxChars</c> is one chunk, including its attributes and XML docs.
/// - A type that doesn't fit is split into its members (nested types recurse); the type's declaration line
///   stays attached to the first chunk, so each chunk is still self-explanatory.
/// - Adjacent small members/types are packed together up to the budget (no 3-line chunks for fields/properties).
/// - A single member bigger than the budget falls back to line windows.
///
/// Syntax only (no semantic model, no compilation): fast, tolerant of broken code, and needs no references.
/// Each chunk carries a fully qualified symbol ("Ns.Type.Member") that is stored, searchable, and fed to the
/// embedding model as context.
/// </summary>
public sealed class RoslynCSharpChunker(IOptions<IndexerOptions> options, LineWindowChunker lineWindows) : IChunker
{
    private readonly int _budget = options.Value.Chunking.MaxChars;

    public IReadOnlyList<Chunk> Chunk(string content, string? language)
    {
        var tree = CSharpSyntaxTree.ParseText(content);
        var run = new Run(content, tree.GetText(), _budget, lineWindows);
        run.Process(((CompilationUnitSyntax)tree.GetRoot()).Members, scope: "", group: []);
        return run.Chunks;
    }

    /// <summary>A member's trimmed source span (leading attributes/docs included) and its qualified name.</summary>
    private sealed record Piece(int Start, int End, string Symbol);

    private sealed class Run(string content, SourceText text, int budget, LineWindowChunker lineWindows)
    {
        public List<Chunk> Chunks { get; } = [];

        public void Process(SyntaxList<MemberDeclarationSyntax> members, string scope, List<Piece> group)
        {
            foreach (var member in members)
            {
                switch (member)
                {
                    case BaseNamespaceDeclarationSyntax ns:
                        Flush(group, scope);
                        Process(ns.Members, Qualify(scope, ns.Name.ToString()), []);
                        break;

                    case TypeDeclarationSyntax type when Size(type) > budget && HasBody(type):
                        Flush(group, scope);
                        Descend(type, scope);
                        break;

                    default:
                        group.Add(MakePiece(member, Qualify(scope, NameOf(member))));
                        break;
                }
            }
            Flush(group, scope);
        }

        /// <summary>Type too big for one chunk: its header travels with the first members.</summary>
        private void Descend(TypeDeclarationSyntax type, string scope)
        {
            var name = Qualify(scope, type.Identifier.Text);
            var (start, end) = Trim(type.FullSpan.Start, type.OpenBraceToken.SpanStart);
            Process(type.Members, name, [new Piece(start, end, name)]);
        }

        private void Flush(List<Piece> group, string scope)
        {
            for (var i = 0; i < group.Count;)
            {
                var start = group[i].Start;
                var j = i;
                while (j + 1 < group.Count && group[j + 1].End - start <= budget) j++;
                Emit(start, group[j].End, group.GetRange(i, j - i + 1), scope);
                i = j + 1;
            }
            group.Clear();
        }

        private void Emit(int start, int end, List<Piece> pieces, string scope)
        {
            string? symbol, context;
            if (pieces.Count == 1)
            {
                symbol = context = pieces[0].Symbol;
            }
            else
            {
                symbol = scope.Length > 0 ? scope : null;
                var names = pieces.Select(p => ShortName(p.Symbol, scope)).Where(n => n.Length > 0).Distinct().Take(12);
                context = $"{(scope.Length > 0 ? scope : "(file)")}: {string.Join(", ", names)}";
            }

            var slice = content[start..end];
            var firstLine = LineOf(start);

            if (slice.Length <= budget)
            {
                Chunks.Add(new Chunk(Chunks.Count, firstLine, LineOf(end - 1), slice, symbol, context));
                return;
            }

            // One member alone exceeds the budget (giant method / generated table): window it.
            foreach (var (startLine, endLine, windowText) in lineWindows.Split(slice, firstLine))
                Chunks.Add(new Chunk(Chunks.Count, startLine, endLine, windowText, symbol, context));
        }

        private int LineOf(int position) => text.Lines.GetLineFromPosition(position).LineNumber + 1;

        private int Size(SyntaxNode node)
        {
            var (s, e) = Trim(node.FullSpan.Start, node.FullSpan.End);
            return e - s;
        }

        private Piece MakePiece(SyntaxNode node, string symbol)
        {
            var (s, e) = Trim(node.FullSpan.Start, node.FullSpan.End);
            return new Piece(s, e, symbol);
        }

        private (int Start, int End) Trim(int start, int end)
        {
            while (start < end && char.IsWhiteSpace(content[start])) start++;
            while (end > start && char.IsWhiteSpace(content[end - 1])) end--;
            return (start, end);
        }

        private static bool HasBody(TypeDeclarationSyntax t) =>
            !t.OpenBraceToken.IsKind(SyntaxKind.None) && !t.OpenBraceToken.IsMissing; // positional `record R(int A);` has none

        private static string Qualify(string scope, string name) => scope.Length == 0 ? name : $"{scope}.{name}";

        private static string ShortName(string symbol, string scope) =>
            scope.Length > 0 && symbol.StartsWith(scope + ".", StringComparison.Ordinal) ? symbol[(scope.Length + 1)..]
            : symbol == scope ? "" : symbol;

        private static string NameOf(MemberDeclarationSyntax m) => m switch
        {
            BaseTypeDeclarationSyntax t => t.Identifier.Text,
            MethodDeclarationSyntax x => x.Identifier.Text,
            ConstructorDeclarationSyntax => ".ctor",
            DestructorDeclarationSyntax x => "~" + x.Identifier.Text,
            PropertyDeclarationSyntax x => x.Identifier.Text,
            IndexerDeclarationSyntax => "this[]",
            EventDeclarationSyntax x => x.Identifier.Text,
            EventFieldDeclarationSyntax x => string.Join(",", x.Declaration.Variables.Select(v => v.Identifier.Text)),
            FieldDeclarationSyntax x => string.Join(",", x.Declaration.Variables.Select(v => v.Identifier.Text)),
            OperatorDeclarationSyntax x => "operator " + x.OperatorToken.Text,
            ConversionOperatorDeclarationSyntax x => "operator " + x.Type,
            DelegateDeclarationSyntax x => x.Identifier.Text,
            GlobalStatementSyntax => "<top-level statements>",
            _ => m.Kind().ToString(),
        };
    }
}
