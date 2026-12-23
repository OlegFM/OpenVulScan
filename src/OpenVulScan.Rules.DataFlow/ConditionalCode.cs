using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace OpenVulScan;

/// <summary>Detects <c>#if</c>: another build configuration may assign other values than the one analysed.</summary>
internal static class ConditionalCode
{
    /// <summary>Whether the body of the method that contains <paramref name="node"/> has an <c>#if</c>.</summary>
    public static bool IsInBodyOf(SyntaxNode node)
    {
        var method = node.FirstAncestorOrSelf<BaseMethodDeclarationSyntax>();
        SyntaxNode? body = method?.Body ?? (SyntaxNode?)method?.ExpressionBody;
        return body is { ContainsDirectives: true }
            && body.DescendantTrivia().Any(trivia => trivia.IsKind(SyntaxKind.IfDirectiveTrivia));
    }
}
