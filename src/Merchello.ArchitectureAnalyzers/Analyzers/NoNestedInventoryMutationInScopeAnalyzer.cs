using System;
using System.Collections.Immutable;
using Merchello.ArchitectureAnalyzers.Diagnostics;
using Merchello.ArchitectureAnalyzers.Utilities;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Merchello.ArchitectureAnalyzers.Analyzers;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class NoNestedInventoryMutationInScopeAnalyzer : DiagnosticAnalyzer
{
    private static readonly ImmutableHashSet<string> MutationMethods = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "ReserveStockAsync",
        "ReserveStockWithReferenceAsync",
        "ReleaseReservationAsync",
        "ReverseAllocationAsync",
        "RestoreAllocationToReservationAsync",
        "AllocateStockAsync");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics
        => [DiagnosticDescriptors.NoNestedInventoryMutationInScope];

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
        if (!MutationMethods.Contains(method.Name))
        {
            return;
        }

        var containingType = method.ContainingType;
        if (containingType is null || !IsInventoryServiceType(containingType))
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
            if (enclosingMethod.Name is not ("ExecuteWithContextAsync" or "ExecuteWithContext" or "ExecuteWriteWithContextAsync"))
            {
                continue;
            }

            context.ReportDiagnostic(Diagnostic.Create(
                DiagnosticDescriptors.NoNestedInventoryMutationInScope,
                invocation.Syntax.GetLocation(),
                method.Name));
            return;
        }
    }

    private static bool IsInventoryServiceType(INamedTypeSymbol type)
    {
        if (type.Name is "IInventoryService" or "InventoryService")
        {
            return true;
        }

        foreach (var @interface in type.AllInterfaces)
        {
            if (@interface.Name == "IInventoryService")
            {
                return true;
            }
        }

        return false;
    }
}
