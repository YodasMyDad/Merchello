using System;
using System.Collections.Immutable;
using Merchello.ArchitectureAnalyzers.Diagnostics;
using Merchello.ArchitectureAnalyzers.Utilities;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Merchello.ArchitectureAnalyzers.Analyzers;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class NoUnboundedCompositeKeyAssignmentAnalyzer : DiagnosticAnalyzer
{
    private static readonly ImmutableHashSet<string> BoundedKeyPropertyNames = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "IdempotencyKey",
        "WebhookEventId",
        "MessageId");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics
        => [DiagnosticDescriptors.NoUnboundedCompositeKeyAssignment];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterOperationAction(AnalyzeSimpleAssignment, OperationKind.SimpleAssignment);
    }

    private static void AnalyzeSimpleAssignment(OperationAnalysisContext context)
    {
        if (AnalyzerUtilities.IsTestAssembly(context.Compilation))
        {
            return;
        }

        if (context.Operation is not ISimpleAssignmentOperation assignment ||
            assignment.Target is not IPropertyReferenceOperation targetProp ||
            !BoundedKeyPropertyNames.Contains(targetProp.Property.Name))
        {
            return;
        }

        var value = AnalyzerUtilities.UnwrapConversions(assignment.Value);
        if (!IsUnboundedCompositeString(value) && !IsLocalHoldingUnboundedCompositeString(value))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            DiagnosticDescriptors.NoUnboundedCompositeKeyAssignment,
            assignment.Syntax.GetLocation(),
            targetProp.Property.Name));
    }

    private static bool IsLocalHoldingUnboundedCompositeString(IOperation value)
    {
        if (value is not ILocalReferenceOperation localReference)
        {
            return false;
        }

        var root = (IOperation)localReference;
        while (root.Parent is not null)
        {
            root = root.Parent;
        }

        var local = localReference.Local;
        var hasUnboundedAssignment = false;
        foreach (var op in root.Descendants())
        {
            if (op is IVariableDeclaratorOperation { Initializer.Value: { } initValue } declarator &&
                SymbolEqualityComparer.Default.Equals(declarator.Symbol, local))
            {
                if (IsUnboundedCompositeString(AnalyzerUtilities.UnwrapConversions(initValue)))
                {
                    hasUnboundedAssignment = true;
                }
            }
            else if (op is ISimpleAssignmentOperation { Target: ILocalReferenceOperation target } localAssign &&
                     SymbolEqualityComparer.Default.Equals(target.Local, local))
            {
                if (IsUnboundedCompositeString(AnalyzerUtilities.UnwrapConversions(localAssign.Value)))
                {
                    hasUnboundedAssignment = true;
                }
                else
                {
                    // Reassigned to a normalized/bounded value before use
                    hasUnboundedAssignment = false;
                }
            }
        }

        return hasUnboundedAssignment;
    }

    private static bool IsUnboundedCompositeString(IOperation value)
    {
        if (value is IInterpolatedStringOperation interpolated)
        {
            var interpolationCount = 0;
            var hasStringInterpolation = false;

            foreach (var part in interpolated.Parts)
            {
                if (part is IInterpolationOperation interpolation)
                {
                    interpolationCount++;
                    var exprType = interpolation.Expression.Type;
                    if (exprType?.SpecialType == SpecialType.System_String)
                    {
                        hasStringInterpolation = true;
                    }
                }
            }

            // 3+ interpolations (e.g. 3 GUIDs = 108+ chars) OR 2+ interpolations where at least one is an arbitrary string
            return interpolationCount >= 3 || (interpolationCount >= 2 && hasStringInterpolation);
        }

        if (value is IInvocationOperation invocation &&
            invocation.TargetMethod.ContainingType?.SpecialType == SpecialType.System_String &&
            invocation.TargetMethod.Name is "Concat" or "Join")
        {
            return true;
        }

        return false;
    }
}
