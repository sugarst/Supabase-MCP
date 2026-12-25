using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace GenericMcp.Business.Analyzers;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class RuleAnalyzer : DiagnosticAnalyzer
{
    private static readonly DiagnosticDescriptor Rule = new("AI003", "Keep rules pure",
        "Business rule cannot use '{0}'", "Boundary", DiagnosticSeverity.Error, true);
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [Rule];

    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(start =>
        {
            if (start.Compilation.AssemblyName?.EndsWith(".Domain", StringComparison.Ordinal) != true) return;
            start.RegisterSyntaxNodeAction(c =>
            {
                if (c.Node is not SimpleNameSyntax name)
                {
                    c.ReportDiagnostic(Diagnostic.Create(Rule, c.Node.GetLocation(), c.Node.Kind().ToString()));
                    return;
                }
                var symbol = c.SemanticModel.GetSymbolInfo(name, c.CancellationToken).Symbol;
                if (symbol is null or INamespaceSymbol || symbol.Locations.Any(l => l.IsInSource)) return;
                var type = symbol as INamedTypeSymbol ?? symbol.ContainingType;
                if (type is null || type.SpecialType is >= SpecialType.System_Boolean and <= SpecialType.System_Decimal ||
                    type.SpecialType == SpecialType.System_String ||
                    type.ToDisplayString() is "System.Math" or "System.Guid" or "System.ArgumentException" or
                        "System.ArgumentOutOfRangeException" or "System.InvalidOperationException") return;
                c.ReportDiagnostic(Diagnostic.Create(Rule, name.GetLocation(), type.ToDisplayString()));
            }, SyntaxKind.IdentifierName, SyntaxKind.GenericName, SyntaxKind.UnsafeStatement,
               SyntaxKind.PointerType, SyntaxKind.FunctionPointerType, SyntaxKind.TypeOfExpression);
        });
    }
}
