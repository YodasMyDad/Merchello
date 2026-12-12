using System;
using System.Collections.Immutable;
using System.Linq;
using Merchello.ArchitectureAnalyzers.Diagnostics;
using Merchello.ArchitectureAnalyzers.Utilities;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Merchello.ArchitectureAnalyzers.Analyzers;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ShippingTaxSingleSourceOfTruthAnalyzer : DiagnosticAnalyzer
{
    private static readonly ImmutableHashSet<string> TargetClassNames = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "CheckoutService",
        "BasketCalculationService",
        "InvoiceService",
        "InvoiceEditService",
        "DraftOrderService",
        "LineItemService",
        "StorefrontContextService");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics
        => [DiagnosticDescriptors.ShippingTaxSingleSourceOfTruth];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(compilationContext =>
        {
            var controllerBaseType = AnalyzerUtilities.GetType(
                compilationContext.Compilation,
                "Microsoft.AspNetCore.Mvc.ControllerBase");

            compilationContext.RegisterOperationAction(
                operationContext => AnalyzeBinaryOperation(operationContext, controllerBaseType),
                OperationKind.Binary);
        });
    }

    private static void AnalyzeBinaryOperation(
        OperationAnalysisContext context,
        INamedTypeSymbol? controllerBaseType)
    {
        if (context.Operation is not IBinaryOperation binaryOperation)
        {
            return;
        }

        if (binaryOperation.OperatorKind is not (BinaryOperatorKind.Multiply or BinaryOperatorKind.Divide))
        {
            return;
        }

        if (context.ContainingSymbol is not IMethodSymbol containingMethod
            || containingMethod.ContainingType is not INamedTypeSymbol containingType)
        {
            return;
        }

        var isTargetClass = TargetClassNames.Contains(containingType.Name) ||
                            AnalyzerUtilities.IsControllerType(containingType, controllerBaseType);
        if (!isTargetClass)
        {
            return;
        }

        var methodSyntax = containingMethod.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() as MethodDeclarationSyntax;
        if (methodSyntax is null)
        {
            return;
        }

        var combinedContextText = GetExpressionWithAssignmentTargetText(binaryOperation);
        if (!ContainsShippingTaxIdentifier(combinedContextText))
        {
            return;
        }

        if (UsesShippingTaxSourceOfTruth(methodSyntax))
        {
            return;
        }

        if (!ContainsNonTrivialNumericLiteral(binaryOperation))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            DiagnosticDescriptors.ShippingTaxSingleSourceOfTruth,
            binaryOperation.Syntax.GetLocation(),
            containingMethod.ToDisplayString()));
    }

    private static string GetExpressionWithAssignmentTargetText(IBinaryOperation binaryOperation)
    {
        var expressionText = binaryOperation.Syntax.ToString();
        var parent = binaryOperation.Parent;
        for (var depth = 0; depth < 8 && parent is not null; depth++)
        {
            if (parent is ISimpleAssignmentOperation assignment)
            {
                return $"{assignment.Target.Syntax} {expressionText}";
            }

            if (parent is IVariableInitializerOperation && parent.Parent is IVariableDeclaratorOperation declarator)
            {
                return $"{declarator.Symbol.Name} {expressionText}";
            }

            if (parent is IReturnOperation or IExpressionStatementOperation)
            {
                break;
            }

            parent = parent.Parent;
        }

        return expressionText;
    }

    private static bool ContainsShippingTaxIdentifier(string expression)
    {
        var lower = expression.ToLowerInvariant();
        return lower.Contains("shipping") && lower.Contains("tax");
    }

    private static bool UsesShippingTaxSourceOfTruth(MethodDeclarationSyntax methodSyntax)
    {
        var invocations = methodSyntax.DescendantNodes().OfType<InvocationExpressionSyntax>();
        foreach (var invocation in invocations)
        {
            var text = invocation.Expression.ToString();
            if (text.IndexOf("GetShippingTaxConfigurationAsync", StringComparison.Ordinal) >= 0
                || text.IndexOf("CalculateAsync", StringComparison.Ordinal) >= 0
                || text.IndexOf("IsShippingTaxedForLocationAsync", StringComparison.Ordinal) >= 0
                || text.IndexOf("GetShippingTaxRateForLocationAsync", StringComparison.Ordinal) >= 0
                || text.IndexOf("CalculateProportionalShippingTax", StringComparison.Ordinal) >= 0)
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsNonTrivialNumericLiteral(IBinaryOperation binaryOperation)
    {
        var literals = binaryOperation.DescendantsAndSelf().OfType<ILiteralOperation>();
        foreach (var literal in literals)
        {
            if (literal.ConstantValue is not { HasValue: true, Value: { } value })
            {
                continue;
            }

            if (value is int intValue && intValue is not (0 or 1 or 100))
            {
                return true;
            }

            if (value is long longValue && longValue is not (0L or 1L or 100L))
            {
                return true;
            }

            if (value is double doubleValue && doubleValue is not (0d or 1d or 100d))
            {
                return true;
            }

            if (value is float floatValue && floatValue is not (0f or 1f or 100f))
            {
                return true;
            }

            if (value is decimal decimalValue && decimalValue is not (0m or 1m or 100m))
            {
                return true;
            }
        }

        return false;
    }
}
