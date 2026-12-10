using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using Merchello.ArchitectureAnalyzers.Diagnostics;
using Merchello.ArchitectureAnalyzers.Utilities;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Merchello.ArchitectureAnalyzers.Analyzers;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class NoDirectInventoryMutationAnalyzer : DiagnosticAnalyzer
{
    private static readonly HashSet<string> ProtectedProperties = new(StringComparer.Ordinal)
    {
        "Stock",
        "ReservedStock"
    };

    // Services that legitimately mutate stock: order-flow (InventoryService),
    // warehouse CRUD (WarehouseService), product CRUD (ProductService),
    // and 3PL sync (FulfilmentSyncService). Qualified by Merchello.Core namespace.
    private static readonly HashSet<string> AllowedContainingFullNames = new(StringComparer.Ordinal)
    {
        "Merchello.Core.Products.Services.InventoryService",
        "Merchello.Core.Warehouses.Services.WarehouseService",
        "Merchello.Core.Products.Services.ProductService",
        "Merchello.Core.Fulfilment.Services.FulfilmentSyncService"
    };

    // Owner types that are domain entities with real stock fields (mutations are guarded)
    private static readonly HashSet<string> ProtectedOwnerTypes = new(StringComparer.Ordinal)
    {
        "ProductWarehouse"
    };

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics
        => [DiagnosticDescriptors.NoDirectInventoryMutation];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterOperationAction(AnalyzeSimpleAssignment, OperationKind.SimpleAssignment);
        context.RegisterOperationAction(AnalyzeCompoundAssignment, OperationKind.CompoundAssignment);
        context.RegisterOperationAction(AnalyzeIncrementOrDecrement, OperationKind.Increment);
        context.RegisterOperationAction(AnalyzeIncrementOrDecrement, OperationKind.Decrement);
        context.RegisterOperationAction(AnalyzeInvocation, OperationKind.Invocation);
    }

    private static void AnalyzeSimpleAssignment(OperationAnalysisContext context)
    {
        if (context.Operation is not ISimpleAssignmentOperation assignment)
        {
            return;
        }

        CheckTarget(context, assignment.Target, assignment.Syntax.GetLocation());
    }

    private static void AnalyzeCompoundAssignment(OperationAnalysisContext context)
    {
        if (context.Operation is not ICompoundAssignmentOperation assignment)
        {
            return;
        }

        CheckTarget(context, assignment.Target, assignment.Syntax.GetLocation());
    }

    private static void AnalyzeIncrementOrDecrement(OperationAnalysisContext context)
    {
        if (context.Operation is not IIncrementOrDecrementOperation incDec)
        {
            return;
        }

        CheckTarget(context, incDec.Target, incDec.Syntax.GetLocation());
    }

    private static void AnalyzeInvocation(OperationAnalysisContext context)
    {
        if (context.Operation is not IInvocationOperation invocation)
        {
            return;
        }

        // Catch EF Core ExecuteUpdate / ExecuteUpdateAsync SetProperty(pw => pw.Stock, ...)
        if (invocation.TargetMethod.Name != "SetProperty" || invocation.Arguments.Length == 0)
        {
            return;
        }

        var selectorArg = invocation.Arguments[0].Value;
        foreach (var op in selectorArg.DescendantsAndSelf())
        {
            if (op is IPropertyReferenceOperation propRef)
            {
                CheckTarget(context, propRef, invocation.Syntax.GetLocation());
                return;
            }
        }
    }

    private static void CheckTarget(OperationAnalysisContext context, IOperation target, Location reportLocation)
    {
        if (target is not IPropertyReferenceOperation propRef)
        {
            return;
        }

        if (!ProtectedProperties.Contains(propRef.Property.Name))
        {
            return;
        }

        // Only flag mutations on the actual domain entity (ProductWarehouse),
        // not on DTOs or other types that happen to have Stock/ReservedStock properties.
        var ownerType = propRef.Property.ContainingType;
        if (ownerType is null || !ProtectedOwnerTypes.Contains(ownerType.Name))
        {
            return;
        }

        if (context.ContainingSymbol?.ContainingType is not INamedTypeSymbol containingType)
        {
            return;
        }

        if (IsAllowedContainingType(containingType))
        {
            return;
        }

        if (AnalyzerUtilities.IsTestAssembly(context.Compilation))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            DiagnosticDescriptors.NoDirectInventoryMutation,
            reportLocation,
            $"{ownerType.Name}.{propRef.Property.Name}"));
    }

    private static bool IsAllowedContainingType(INamedTypeSymbol containingType)
    {
        var current = containingType;
        while (current is not null)
        {
            var fullName = current.ToDisplayString();
            if (AllowedContainingFullNames.Contains(fullName))
            {
                return true;
            }

            current = current.ContainingType;
        }

        return false;
    }
}
