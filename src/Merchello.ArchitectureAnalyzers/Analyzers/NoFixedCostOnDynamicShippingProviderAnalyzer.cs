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
public sealed class NoFixedCostOnDynamicShippingProviderAnalyzer : DiagnosticAnalyzer
{
    // Known dynamic provider keys that use live rates
    private static readonly HashSet<string> DynamicProviderKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "fedex",
        "ups",
        "usps",
        "dhl",
        "easypost",
        "shipmondo",
        "royalmail",
        "canadapost"
    };

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics
        => [DiagnosticDescriptors.NoFixedCostOnDynamicShippingProvider];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterOperationAction(AnalyzeObjectCreation, OperationKind.ObjectCreation);
    }

    private static void AnalyzeObjectCreation(OperationAnalysisContext context)
    {
        if (context.Operation is not IObjectCreationOperation objectCreation)
        {
            return;
        }

        if (AnalyzerUtilities.IsTestAssembly(context.Compilation))
        {
            return;
        }

        var typeName = objectCreation.Type?.Name;
        if (typeName is null)
        {
            return;
        }

        // Look for types that represent shipping option configuration
        if (typeName.IndexOf("ShippingOption", StringComparison.Ordinal) < 0)
        {
            return;
        }

        // Check if initializer sets both FixedCost/Cost and a dynamic ProviderKey
        if (objectCreation.Initializer is null)
        {
            return;
        }

        string? providerKey = null;
        var hasFixedCost = false;

        foreach (var initializer in objectCreation.Initializer.Initializers)
        {
            if (initializer is not ISimpleAssignmentOperation assignment
                || assignment.Target is not IPropertyReferenceOperation propRef)
            {
                continue;
            }

            var unwrappedValue = AnalyzerUtilities.UnwrapConversions(assignment.Value);

            if (propRef.Property.Name == "ProviderKey"
                && unwrappedValue.ConstantValue is { HasValue: true, Value: string key })
            {
                providerKey = key;
            }

            if (propRef.Property.Name is "FixedCost" or "Cost"
                && !IsNullOrDefaultValue(unwrappedValue))
            {
                hasFixedCost = true;
            }
        }

        if (hasFixedCost && providerKey != null && DynamicProviderKeys.Contains(providerKey))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                DiagnosticDescriptors.NoFixedCostOnDynamicShippingProvider,
                objectCreation.Syntax.GetLocation(),
                providerKey));
        }
    }

    private static bool IsNullOrDefaultValue(IOperation operation)
    {
        if (operation is IDefaultValueOperation)
        {
            return true;
        }

        return operation.ConstantValue is { HasValue: true, Value: null };
    }
}
