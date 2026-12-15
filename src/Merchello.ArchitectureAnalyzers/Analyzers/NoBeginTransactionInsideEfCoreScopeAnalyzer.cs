using System.Collections.Immutable;
using Merchello.ArchitectureAnalyzers.Diagnostics;
using Merchello.ArchitectureAnalyzers.Utilities;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Merchello.ArchitectureAnalyzers.Analyzers;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class NoBeginTransactionInsideEfCoreScopeAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics
        => [DiagnosticDescriptors.NoBeginTransactionInsideScope];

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

        var methodName = invocation.TargetMethod.Name;
        if (methodName is not ("BeginTransaction" or "BeginTransactionAsync"))
        {
            return;
        }

        // Walk all ancestor lambdas (including nested lambdas) and unwrap delegate/conversion wrappers
        for (IOperation? current = invocation.Parent; current is not null; current = current.Parent)
        {
            if (current is not IAnonymousFunctionOperation lambdaOperation)
            {
                continue;
            }

            var argument = AnalyzerUtilities.FindEnclosingArgument(lambdaOperation);
            if (argument?.Parent is not IInvocationOperation enclosingInvocation)
            {
                continue;
            }

            var enclosingMethod = enclosingInvocation.TargetMethod.ReducedFrom ?? enclosingInvocation.TargetMethod;
            if (enclosingMethod.Name is not ("ExecuteWithContextAsync" or "ExecuteWriteWithContextAsync"))
            {
                continue;
            }

            context.ReportDiagnostic(Diagnostic.Create(
                DiagnosticDescriptors.NoBeginTransactionInsideScope,
                invocation.Syntax.GetLocation(),
                invocation.TargetMethod.Name));
            return;
        }
    }
}
