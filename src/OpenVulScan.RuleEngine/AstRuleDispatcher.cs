using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace OpenVulScan;

public sealed class AstRuleDispatcher
{
    private readonly IReadOnlyList<AstRule> _rules;
    private readonly Compilation _compilation;

    public AstRuleDispatcher(IEnumerable<AstRule> rules, Compilation compilation)
    {
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentNullException.ThrowIfNull(compilation);

        _rules = rules.ToList();
        _compilation = compilation;
    }

    public IReadOnlyList<Diagnostic> Run(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var diagnostics = new List<Diagnostic>();

        foreach (var tree in _compilation.SyntaxTrees)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (GeneratedCodeDetector.IsGenerated(tree))
            {
                continue;
            }

            var model = _compilation.GetSemanticModel(tree);
            var root = tree.GetRoot(cancellationToken);

            foreach (var node in root.DescendantNodesAndSelf())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var kind = node.Kind();
                var context = new SyntaxNodeContext(node, model, _compilation, cancellationToken);

                foreach (var rule in _rules)
                {
                    if (rule.SupportedSyntaxKinds.Contains(kind))
                    {
                        rule.Visit(node, context);
                    }
                }

                diagnostics.AddRange(context.Diagnostics);
            }
        }

        return diagnostics;
    }
}
