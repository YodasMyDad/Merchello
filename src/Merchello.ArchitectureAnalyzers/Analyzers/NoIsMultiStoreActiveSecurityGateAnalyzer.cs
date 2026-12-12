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
public sealed class NoIsMultiStoreActiveSecurityGateAnalyzer : DiagnosticAnalyzer
{
    private static readonly ImmutableHashSet<string> ExemptContainingTypeNames = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "StoreContext",
        "StoreScopeFilterExtensions",
        "MerchelloStoreContextMiddleware",
        "StoreRoutingHelper",
        "StorefrontSiteHelper");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics
        => [DiagnosticDescriptors.NoIsMultiStoreActiveSecurityGate];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterOperationAction(AnalyzePropertyReference, OperationKind.PropertyReference);
        context.RegisterOperationAction(AnalyzePropertySubpattern, OperationKind.PropertySubpattern);
    }

    private static void AnalyzePropertyReference(OperationAnalysisContext context)
    {
        if (AnalyzerUtilities.IsTestAssembly(context.Compilation))
        {
            return;
        }

        if (context.Operation is not IPropertyReferenceOperation propRef ||
            propRef.Parent is IPropertySubpatternOperation ||
            propRef.Property.Name != "IsMultiStoreActive" ||
            propRef.Instance?.Type?.Name is not ("IStoreContext" or "StoreContext"))
        {
            return;
        }

        if (IsExemptType(context.ContainingSymbol?.ContainingType))
        {
            return;
        }

        if (!IsUsedAsGate(propRef, isCombined: false, followLocals: true))
        {
            return;
        }

        Report(context, propRef.Syntax.GetLocation());
    }

    private static void AnalyzePropertySubpattern(OperationAnalysisContext context)
    {
        if (AnalyzerUtilities.IsTestAssembly(context.Compilation))
        {
            return;
        }

        if (context.Operation is not IPropertySubpatternOperation subpattern ||
            subpattern.Member is not IPropertyReferenceOperation memberProp ||
            memberProp.Property.Name != "IsMultiStoreActive" ||
            memberProp.Property.ContainingType?.Name is not ("IStoreContext" or "StoreContext"))
        {
            return;
        }

        if (IsExemptType(context.ContainingSymbol?.ContainingType))
        {
            return;
        }

        // A property pattern on IsMultiStoreActive (`is { IsMultiStoreActive: false }`, a switch arm) is always a test.
        Report(context, subpattern.Syntax.GetLocation());
    }

    private static bool IsExemptType(INamedTypeSymbol? containingType)
    {
        return containingType is not null && ExemptContainingTypeNames.Contains(containingType.Name);
    }

    /// <summary>
    /// Walks from the IsMultiStoreActive value to its consumer. It is a gate when it decides control flow (an
    /// <c>if</c>/ternary condition, a <c>switch</c>/pattern input, a loop condition), or when it is returned after
    /// being combined through <c>!</c>, <c>||</c>, <c>&amp;&amp;</c>, <c>&amp;</c> or <c>|</c> (a predicate such as
    /// <c>e =&gt; !ctx.IsMultiStoreActive || e.StoreId == id</c>). A single-assignment local holding the value is
    /// followed to its reads. Pure propagation (an argument, an assignment, a plain return) is not a gate.
    /// </summary>
    private static bool IsUsedAsGate(IOperation operation, bool isCombined, bool followLocals)
    {
        var child = operation;
        var current = operation.Parent;
        while (current is not null)
        {
            if (IsControlFlowInput(current, child))
            {
                return true;
            }

            if (current is IUnaryOperation { OperatorKind: UnaryOperatorKind.Not } or
                IBinaryOperation
                {
                    OperatorKind: BinaryOperatorKind.ConditionalOr or BinaryOperatorKind.ConditionalAnd or
                    BinaryOperatorKind.Or or BinaryOperatorKind.And
                })
            {
                isCombined = true;
            }
            else if (current is IReturnOperation)
            {
                return isCombined;
            }
            else if (current is IVariableInitializerOperation { Parent: IVariableDeclaratorOperation declarator })
            {
                return followLocals && TrackedLocalIsUsedAsGate(declarator.Symbol, current, isCombined);
            }
            else if (current is IArgumentOperation or IVariableInitializerOperation or ISimpleAssignmentOperation or IBlockOperation)
            {
                // Propagation into BeginScope(...), a DTO/field assignment, or a statement boundary.
                return false;
            }

            child = current;
            current = current.Parent;
        }

        return false;
    }

    private static bool IsControlFlowInput(IOperation current, IOperation child)
        => current switch
        {
            IConditionalOperation conditional => ReferenceEquals(conditional.Condition, child),
            ISwitchOperation switchStatement => ReferenceEquals(switchStatement.Value, child),
            ISwitchExpressionOperation switchExpression => ReferenceEquals(switchExpression.Value, child),
            IIsPatternOperation isPattern => ReferenceEquals(isPattern.Value, child),
            IWhileLoopOperation whileLoop => ReferenceEquals(whileLoop.Condition, child),
            IForLoopOperation forLoop => ReferenceEquals(forLoop.Condition, child),
            _ => false
        };

    private static bool TrackedLocalIsUsedAsGate(ILocalSymbol local, IOperation initializer, bool isCombined)
    {
        var root = initializer;
        while (root.Parent is not null)
        {
            root = root.Parent;
        }

        var reads = new List<ILocalReferenceOperation>();
        foreach (var op in root.Descendants())
        {
            if (op is not ILocalReferenceOperation localReference ||
                !SymbolEqualityComparer.Default.Equals(localReference.Local, local))
            {
                continue;
            }

            // Only single-assignment locals are tracked: a reassigned local no longer holds the store-context value.
            if (IsWrite(localReference))
            {
                return false;
            }

            reads.Add(localReference);
        }

        return reads.Exists(read => IsUsedAsGate(read, isCombined, followLocals: false));
    }

    private static bool IsWrite(ILocalReferenceOperation localReference)
    {
        var parent = localReference.Parent;
        return parent switch
        {
            IAssignmentOperation assignment => ReferenceEquals(assignment.Target, localReference),
            IArgumentOperation argument => argument.Parameter?.RefKind is RefKind.Ref or RefKind.Out,
            ITupleOperation tuple => tuple.Parent is IDeconstructionAssignmentOperation deconstruction &&
                                     ReferenceEquals(deconstruction.Target, tuple),
            _ => false
        };
    }

    private static void Report(OperationAnalysisContext context, Location location)
    {
        var methodName = context.ContainingSymbol is IMethodSymbol method
            ? $"{method.ContainingType?.Name}.{method.Name}"
            : context.ContainingSymbol?.Name ?? "Unknown";

        context.ReportDiagnostic(Diagnostic.Create(
            DiagnosticDescriptors.NoIsMultiStoreActiveSecurityGate,
            location,
            methodName));
    }
}
