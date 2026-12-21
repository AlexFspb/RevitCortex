using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace RevitCortex.Tools.CodeExecution;

internal static class ScriptTransactionGuard
{
    // Reject direct API construction before persistence. Not a sandbox for reflection or external libraries.
    internal static string[] Validate(CSharpCompilation compilation, SyntaxTree tree, string mode, int prefix)
    {
        var model = compilation.GetSemanticModel(tree);
        foreach (var creation in tree.GetRoot().DescendantNodes().OfType<BaseObjectCreationExpressionSyntax>())
        {
            var name = model.GetTypeInfo(creation).Type?.ToDisplayString();
            if (name is not ("Autodesk.Revit.DB.SubTransaction" or "Autodesk.Revit.DB.Transaction"
                or "Autodesk.Revit.DB.TransactionGroup")) continue;

            if (mode is "auto" or "preview")
                return Error(creation, prefix, "Cortex owns the transaction in auto/preview. Remove nested transactions.");
            if (name == "Autodesk.Revit.DB.SubTransaction" && !UsingScoped(creation))
                return Error(creation, prefix, "SubTransaction must be directly scoped by using for exception-safe cleanup.");
        }
        return System.Array.Empty<string>();
    }

    private static bool UsingScoped(BaseObjectCreationExpressionSyntax creation)
    {
        if (creation.Parent is UsingStatementSyntax statement && statement.Expression == creation) return true;
        if (creation.Parent is not EqualsValueClauseSyntax initializer) return false;
        var scope = initializer.Parent?.Parent?.Parent;
        return scope is UsingStatementSyntax ||
            scope is LocalDeclarationStatementSyntax local && local.UsingKeyword.IsKind(SyntaxKind.UsingKeyword);
    }

    private static string[] Error(SyntaxNode node, int prefix, string message) =>
        new[] { $"CORTEX_TRANSACTION: Line {node.GetLocation().GetLineSpan().StartLinePosition.Line + 1 - prefix}: {message}" };
}
