using System.Collections.Immutable;
using Merchello.ArchitectureAnalyzers.Diagnostics;
using Merchello.ArchitectureAnalyzers.Utilities;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Merchello.ArchitectureAnalyzers.Analyzers;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class NoQueryableMinMaxProjectionAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics
        => [DiagnosticDescriptors.NoQueryableMinMaxProjection];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterOperationAction(AnalyzeInvocation, OperationKind.Invocation);
    }

    private static void AnalyzeInvocation(OperationAnalysisContext context)
    {
        if (context.Operation is not IInvocationOperation invocation)
        {
            return;
        }

        var method = invocation.TargetMethod.ReducedFrom ?? invocation.TargetMethod;
        if (method.Name is not ("Min" or "Max"))
        {
            return;
        }

        if (method.ContainingNamespace.ToDisplayString() != "System.Linq")
        {
            return;
        }

        // Walk all ancestor lambdas (including nested lambdas) and unwrap delegate/expression conversions
        for (IOperation? current = invocation.Parent; current is not null; current = current.Parent)
        {
            if (current is not IAnonymousFunctionOperation lambdaOperation)
            {
                continue;
            }

            var argument = AnalyzerUtilities.FindEnclosingArgument(lambdaOperation);
            if (argument?.Parent is not IInvocationOperation enclosingSelectInvocation)
            {
                continue;
            }

            var selectMethod = enclosingSelectInvocation.TargetMethod.ReducedFrom ?? enclosingSelectInvocation.TargetMethod;
            var isQueryableSelect = selectMethod.Name == "Select"
                                    && selectMethod.ContainingType.Name == "Queryable"
                                    && selectMethod.ContainingNamespace.ToDisplayString() == "System.Linq";
            if (!isQueryableSelect)
            {
                continue;
            }

            context.ReportDiagnostic(Diagnostic.Create(
                DiagnosticDescriptors.NoQueryableMinMaxProjection,
                invocation.Syntax.GetLocation(),
                method.Name));
            return;
        }
    }
}
