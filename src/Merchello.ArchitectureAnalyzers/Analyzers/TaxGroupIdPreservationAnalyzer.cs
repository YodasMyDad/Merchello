using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Merchello.ArchitectureAnalyzers.Diagnostics;
using Merchello.ArchitectureAnalyzers.Utilities;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Merchello.ArchitectureAnalyzers.Analyzers;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class TaxGroupIdPreservationAnalyzer : DiagnosticAnalyzer
{
    private static readonly ImmutableHashSet<string> LineItemCreationMethods = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "CreateFromProduct",
        "CreateForOrder",
        "CreateAddonForOrder",
        "CreateAddonForBasket",
        "CreateCustomLineItem",
        "CloneForBasketAdd",
        "CreateProductForOrderEdit",
        "CreateAddonForOrderEdit",
        "CreateSubscriptionRenewalLineItem",
        "CreateForImport",
        "CreatePaymentFee",
        "CreateVirtualForEditPreview");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics
        => [DiagnosticDescriptors.TaxGroupIdPreservation];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterOperationBlockAction(AnalyzeOperationBlock);
    }

    private static void AnalyzeOperationBlock(OperationBlockAnalysisContext context)
    {
        if (AnalyzerUtilities.IsTestAssembly(context.Compilation))
        {
            return;
        }

        if (context.OwningSymbol is not IMethodSymbol methodSymbol ||
            methodSymbol.ContainingType is not INamedTypeSymbol containingType)
        {
            return;
        }

        var isTrackedLineItemFactoryMethod =
            containingType.Name.Equals("LineItemFactory", StringComparison.Ordinal) &&
            LineItemCreationMethods.Contains(methodSymbol.Name);

        var assignedTaxGroupLocals = new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default);
        var targetCreations = new List<(IObjectCreationOperation Creation, ILocalSymbol? AssignedLocal)>();

        foreach (var root in context.OperationBlocks)
        {
            foreach (var op in root.DescendantsAndSelf())
            {
                if (op is ISimpleAssignmentOperation
                    {
                        Target: IPropertyReferenceOperation
                        {
                            Property.Name: "TaxGroupId",
                            Instance: ILocalReferenceOperation targetLocal
                        }
                    })
                {
                    assignedTaxGroupLocals.Add(targetLocal.Local);
                }
                else if (op is IObjectCreationOperation creation && creation.Type is INamedTypeSymbol createdType)
                {
                    var shouldCheck =
                        (isTrackedLineItemFactoryMethod && createdType.Name.Equals("LineItem", StringComparison.Ordinal)) ||
                        createdType.Name.Equals("TaxableLineItem", StringComparison.Ordinal);

                    if (shouldCheck)
                    {
                        targetCreations.Add((creation, FindTargetLocal(creation)));
                    }
                }
            }
        }

        foreach (var (creation, assignedLocal) in targetCreations)
        {
            if (InitializerAssignsTaxGroupId(creation))
            {
                continue;
            }

            if (assignedLocal is not null && assignedTaxGroupLocals.Contains(assignedLocal))
            {
                continue;
            }

            context.ReportDiagnostic(Diagnostic.Create(
                DiagnosticDescriptors.TaxGroupIdPreservation,
                creation.Syntax.GetLocation(),
                methodSymbol.ToDisplayString()));
        }
    }

    private static bool InitializerAssignsTaxGroupId(IObjectCreationOperation creation)
    {
        if (creation.Initializer is null)
        {
            return false;
        }

        foreach (var init in creation.Initializer.Initializers)
        {
            if (init is ISimpleAssignmentOperation { Target: IPropertyReferenceOperation { Property.Name: "TaxGroupId" } })
            {
                return true;
            }
        }

        return false;
    }

    private static ILocalSymbol? FindTargetLocal(IObjectCreationOperation creation)
    {
        var parent = creation.Parent;
        while (parent is IConversionOperation or IParenthesizedOperation)
        {
            parent = parent.Parent;
        }

        return parent switch
        {
            IVariableInitializerOperation { Parent: IVariableDeclaratorOperation declarator } => declarator.Symbol,
            ISimpleAssignmentOperation { Target: ILocalReferenceOperation localRef } => localRef.Local,
            _ => null
        };
    }
}
