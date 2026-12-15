using System;
using System.Collections.Immutable;
using Merchello.ArchitectureAnalyzers.Diagnostics;
using Merchello.ArchitectureAnalyzers.Utilities;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Merchello.ArchitectureAnalyzers.Analyzers;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class NoSyncStoreSettingsInAsyncContextAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics
        => [DiagnosticDescriptors.NoSyncStoreSettingsInAsyncContext];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterOperationAction(AnalyzeInvocation, OperationKind.Invocation);
    }

    private static void AnalyzeInvocation(OperationAnalysisContext context)
    {
        if (AnalyzerUtilities.IsTestAssembly(context.Compilation))
        {
            return;
        }

        if (context.Operation is not IInvocationOperation invocation)
        {
            return;
        }

        var method = invocation.TargetMethod;
        if (method.Name is not ("GetRuntimeSettings" or "GetStoreConfiguration"))
        {
            return;
        }

        var containingType = method.ContainingType;
        if (containingType is null || !IsStoreSettingsServiceType(containingType))
        {
            return;
        }

        if (!IsInsideAsyncContextOrEfScope(invocation, context.ContainingSymbol))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            DiagnosticDescriptors.NoSyncStoreSettingsInAsyncContext,
            invocation.Syntax.GetLocation(),
            method.Name));
    }

    private static bool IsInsideAsyncContextOrEfScope(IInvocationOperation invocation, ISymbol containingSymbol)
    {
        // Check ancestor lambdas, local functions, and ExecuteWithContext[Async] invocations
        for (IOperation? current = invocation.Parent; current is not null; current = current.Parent)
        {
            if (current is IAnonymousFunctionOperation lambdaOperation)
            {
                if (lambdaOperation.Symbol.IsAsync || AnalyzerUtilities.IsTaskLike(lambdaOperation.Symbol.ReturnType))
                {
                    return true;
                }

                var argument = AnalyzerUtilities.FindEnclosingArgument(lambdaOperation);
                if (argument?.Parent is IInvocationOperation enclosingInvocation)
                {
                    var enclosingMethod = enclosingInvocation.TargetMethod.ReducedFrom ?? enclosingInvocation.TargetMethod;
                    if (enclosingMethod.Name is "ExecuteWithContextAsync" or "ExecuteWithContext" or "ExecuteWriteWithContextAsync")
                    {
                        return true;
                    }
                }
            }
            else if (current is ILocalFunctionOperation localFunction &&
                     (localFunction.Symbol.IsAsync || AnalyzerUtilities.IsTaskLike(localFunction.Symbol.ReturnType)))
            {
                return true;
            }
        }

        return containingSymbol is IMethodSymbol methodSymbol &&
               (methodSymbol.IsAsync || AnalyzerUtilities.IsTaskLike(methodSymbol.ReturnType));
    }

    private static bool IsStoreSettingsServiceType(INamedTypeSymbol type)
    {
        if (type.Name is "IMerchelloStoreSettingsService" or "MerchelloStoreSettingsService")
        {
            return true;
        }

        foreach (var @interface in type.AllInterfaces)
        {
            if (@interface.Name == "IMerchelloStoreSettingsService")
            {
                return true;
            }
        }

        return false;
    }
}
