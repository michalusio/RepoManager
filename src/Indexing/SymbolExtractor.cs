using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace RepoManager.Indexing;

/// <param name="Name">Simple name, e.g. "Step3".</param>
/// <param name="QualifiedName">Namespace + containing types + name, e.g. "Acme.Net.Pipeline.Step3".</param>
/// <param name="Kind">class | struct | interface | record | record struct | enum | enum_member | delegate | method |
/// constructor | destructor | property | indexer | field | event | operator</param>
/// <param name="Signature">Declaration without body / attributes, whitespace collapsed.</param>
public sealed record SymbolRecord(string Name, string QualifiedName, string Kind, string? Signature, int StartLine, int EndLine);

/// <summary>
/// One row per declaration (types and their members), independent of how the file was chunked: a method inside a
/// type that is embedded as a single chunk is still individually findable, with its exact line range.
/// Syntax only, like <see cref="RoslynCSharpChunker"/>. Other languages: none yet (use search_code).
/// </summary>
public sealed partial class SymbolExtractor
{
    private const int MaxSignatureChars = 300;

    public IReadOnlyList<SymbolRecord> Extract(string content, string? language) =>
        language == "csharp" ? ExtractCSharp(content) : [];

    private static List<SymbolRecord> ExtractCSharp(string content)
    {
        var tree = CSharpSyntaxTree.ParseText(content);
        var text = tree.GetText();
        var symbols = new List<SymbolRecord>();

        // Only walk declarations, never into method bodies.
        var nodes = tree.GetRoot().DescendantNodes(n => n is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax or BaseTypeDeclarationSyntax);

        foreach (var node in nodes)
        {
            var scope = ScopeOf(node);
            var (startLine, endLine) = (LineOf(node.SpanStart), LineOf(Math.Max(node.SpanStart, node.Span.End - 1)));

            void Add(string name, string kind) =>
                symbols.Add(new SymbolRecord(name, scope.Length == 0 ? name : $"{scope}.{name}", kind, SignatureOf(node, content), startLine, endLine));

            switch (node)
            {
                case ClassDeclarationSyntax x: Add(x.Identifier.Text, "class"); break;
                case StructDeclarationSyntax x: Add(x.Identifier.Text, "struct"); break;
                case InterfaceDeclarationSyntax x: Add(x.Identifier.Text, "interface"); break;
                case RecordDeclarationSyntax x: Add(x.Identifier.Text, x.ClassOrStructKeyword.IsKind(SyntaxKind.StructKeyword) ? "record struct" : "record"); break;
                case EnumDeclarationSyntax x: Add(x.Identifier.Text, "enum"); break;
                case EnumMemberDeclarationSyntax x: Add(x.Identifier.Text, "enum_member"); break;
                case DelegateDeclarationSyntax x: Add(x.Identifier.Text, "delegate"); break;
                case MethodDeclarationSyntax x: Add(x.Identifier.Text, "method"); break;
                case ConstructorDeclarationSyntax x: Add(x.Identifier.Text, "constructor"); break;
                case DestructorDeclarationSyntax x: Add("~" + x.Identifier.Text, "destructor"); break;
                case PropertyDeclarationSyntax x: Add(x.Identifier.Text, "property"); break;
                case IndexerDeclarationSyntax: Add("this[]", "indexer"); break;
                case EventDeclarationSyntax x: Add(x.Identifier.Text, "event"); break;
                case OperatorDeclarationSyntax x: Add("operator " + x.OperatorToken.Text, "operator"); break;
                case ConversionOperatorDeclarationSyntax x: Add("operator " + x.Type, "operator"); break;
                case BaseFieldDeclarationSyntax x:
                    foreach (var v in x.Declaration.Variables)
                        Add(v.Identifier.Text, x is EventFieldDeclarationSyntax ? "event" : "field");
                    break;
            }
        }
        return symbols;

        int LineOf(int position) => text.Lines.GetLineFromPosition(position).LineNumber + 1;
    }

    /// <summary>"Ns.Outer.Inner" for the declarations enclosing <paramref name="node"/>.</summary>
    private static string ScopeOf(SyntaxNode node)
    {
        var segments = new List<string>();
        foreach (var ancestor in node.Ancestors())
        {
            switch (ancestor)
            {
                case BaseNamespaceDeclarationSyntax ns: segments.Add(ns.Name.ToString()); break;
                case BaseTypeDeclarationSyntax type: segments.Add(type.Identifier.Text); break;
            }
        }
        segments.Reverse();
        return string.Join('.', segments);
    }

    private static string? SignatureOf(SyntaxNode node, string content)
    {
        var attributes = node switch
        {
            MemberDeclarationSyntax m => m.AttributeLists.Count > 0 ? m.AttributeLists.Span.End : -1,
            _ => -1,
        };
        var start = attributes >= 0 ? attributes : node.SpanStart;

        var end = node switch
        {
            ConstructorDeclarationSyntax c => ((SyntaxNode?)c.Initializer ?? c.Body ?? (SyntaxNode?)c.ExpressionBody)?.SpanStart,
            BaseMethodDeclarationSyntax m => ((SyntaxNode?)m.Body ?? m.ExpressionBody)?.SpanStart,
            BaseTypeDeclarationSyntax t => t.OpenBraceToken.IsKind(SyntaxKind.None) ? null : t.OpenBraceToken.SpanStart,
            PropertyDeclarationSyntax p => ((SyntaxNode?)p.AccessorList ?? p.ExpressionBody)?.SpanStart,
            IndexerDeclarationSyntax i => ((SyntaxNode?)i.AccessorList ?? i.ExpressionBody)?.SpanStart,
            EventDeclarationSyntax e => e.AccessorList?.SpanStart,
            _ => null,
        } ?? node.Span.End;

        if (end <= start) return null;
        var signature = Whitespace().Replace(content[start..end], " ").Trim();
        if (signature.Length == 0) return null;
        return signature.Length <= MaxSignatureChars ? signature : signature[..MaxSignatureChars] + "…";
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
