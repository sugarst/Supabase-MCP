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
            // read-v1 scalar rules run in the host process. Reject obvious unbounded work
            // before executing candidate tests. Deployment limits remain mandatory.
            start.RegisterSyntaxNodeAction(c =>
            {
                if (c.Node is InvocationExpressionSyntax invocation)
                {
                    var target = c.SemanticModel.GetSymbolInfo(invocation, c.CancellationToken).Symbol as IMethodSymbol;
                    var caller = c.SemanticModel.GetEnclosingSymbol(invocation.SpanStart, c.CancellationToken) as IMethodSymbol;
                    if (target is null || caller is null ||
                        !SymbolEqualityComparer.Default.Equals(target.OriginalDefinition, caller.OriginalDefinition)) return;
                }
                else
                {
                    var condition = c.Node switch
                    {
                        WhileStatementSyntax loop => loop.Condition,
                        DoStatementSyntax loop => loop.Condition,
                        ForStatementSyntax loop => loop.Condition,
                        _ => null
                    };
                    if (condition != null &&
                        c.SemanticModel.GetConstantValue(condition, c.CancellationToken) is not { HasValue: true, Value: true }) return;
                }
                c.ReportDiagnostic(Diagnostic.Create(Rule, c.Node.GetLocation(), "B15 unbounded loop or direct recursion"));
            }, SyntaxKind.ForStatement, SyntaxKind.WhileStatement, SyntaxKind.DoStatement, SyntaxKind.InvocationExpression);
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
