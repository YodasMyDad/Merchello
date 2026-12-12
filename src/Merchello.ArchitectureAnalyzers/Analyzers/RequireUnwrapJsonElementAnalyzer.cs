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
public sealed class RequireUnwrapJsonElementAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics
        => [DiagnosticDescriptors.RequireUnwrapJsonElement];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterOperationBlockAction(AnalyzeOperationBlock);
    }

    private static void AnalyzeOperationBlock(OperationBlockAnalysisContext context)
    {
        if (context.OwningSymbol is IMethodSymbol owningMethod)
        {
            if (owningMethod.Name == "UnwrapJsonElement" ||
                owningMethod.ContainingType?.Name is "JsonElementExtensions" or "ExtendedDataExtensions")
            {
                return;
            }
        }

        var rawDictionaryLocals = new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default);
        var manuallyHandledJsonLocals = new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default);

        // Pass 1: Collect locals populated from Dictionary<string, object> without UnwrapJsonElement
        // and locals that are explicitly unwrapped or type-tested against JsonElement.
        foreach (var block in context.OperationBlocks)
        {
            foreach (var op in block.DescendantsAndSelf())
            {
                // Track `dict.TryGetValue(key, out var raw)`
                if (op is IInvocationOperation invocation &&
                    invocation.TargetMethod.Name == "TryGetValue" &&
                    invocation.Instance?.Type is INamedTypeSymbol receiverType &&
                    HasDictionaryObjectValueType(receiverType) &&
                    invocation.Arguments.Length >= 2)
                {
                    var outLocal = ExtractOutLocalSymbol(invocation.Arguments[1].Value);
                    if (outLocal is not null && outLocal.Type.SpecialType == SpecialType.System_Object)
                    {
                        rawDictionaryLocals.Add(outLocal);
                    }
                }

                // Track `var raw = dict["key"]`
                if (op is IVariableDeclaratorOperation declarator &&
                    declarator.Initializer?.Value is { } initValue &&
                    !ContainsUnwrapJsonElementCall(initValue) &&
                    IsDictionaryObjectIndexerAccess(initValue))
                {
                    rawDictionaryLocals.Add(declarator.Symbol);
                }

                // Track `raw = dict["key"]` or `raw = raw.UnwrapJsonElement()`
                if (op is ISimpleAssignmentOperation assignment &&
                    assignment.Target is ILocalReferenceOperation assignedLocal)
                {
                    if (ContainsUnwrapJsonElementCall(assignment.Value))
                    {
                        manuallyHandledJsonLocals.Add(assignedLocal.Local);
                    }
                    else if (IsDictionaryObjectIndexerAccess(assignment.Value))
                    {
                        rawDictionaryLocals.Add(assignedLocal.Local);
                    }
                }

                // Track explicit `raw is JsonElement` / `raw is not JsonElement` handling
                if (op is IIsTypeOperation isType &&
                    isType.TypeOperand.Name == "JsonElement" &&
                    AnalyzerUtilities.UnwrapConversions(isType.ValueOperand) is ILocalReferenceOperation isLocal)
                {
                    manuallyHandledJsonLocals.Add(isLocal.Local);
                }

                if (op is IIsPatternOperation isPattern &&
                    PatternMentionsJsonElement(isPattern.Pattern) &&
                    AnalyzerUtilities.UnwrapConversions(isPattern.Value) is ILocalReferenceOperation patternLocal)
                {
                    manuallyHandledJsonLocals.Add(patternLocal.Local);
                }
            }
        }

        rawDictionaryLocals.ExceptWith(manuallyHandledJsonLocals);

        // Pass 2: Flag unsafe Convert.To*(...) and explicit value-type unboxing casts. `.ToString()` on a raw value is not
        // flagged: JsonElement.ToString() yields the element's text, so it does not throw like Convert.To*/unboxing.
        foreach (var block in context.OperationBlocks)
        {
            foreach (var op in block.DescendantsAndSelf())
            {
                if (op is IInvocationOperation invocation)
                {
                    var targetMethod = invocation.TargetMethod.ReducedFrom ?? invocation.TargetMethod;

                    // Case 1: Convert.To*(dict["k"]) or Convert.To*(rawLocal)
                    if (targetMethod.ContainingType.ToDisplayString() == "System.Convert"
                        && targetMethod.Name.StartsWith("To", StringComparison.Ordinal)
                        && invocation.Arguments.Length > 0)
                    {
                        var argument = invocation.Arguments[0].Value;
                        if (!ContainsUnwrapJsonElementCall(argument) &&
                            IsRawDictionaryObjectValue(argument, rawDictionaryLocals))
                        {
                            context.ReportDiagnostic(Diagnostic.Create(
                                DiagnosticDescriptors.RequireUnwrapJsonElement,
                                invocation.Syntax.GetLocation(),
                                targetMethod.Name));
                        }
                    }

                    continue;
                }

                // Case 2: Explicit unboxing cast `(decimal)dict["k"]` or `(int)raw`
                if (op is IConversionOperation conversion &&
                    !conversion.IsImplicit &&
                    !conversion.Conversion.IsImplicit &&
                    conversion.Type is { IsValueType: true } targetType &&
                    targetType.Name != "JsonElement" &&
                    !ContainsUnwrapJsonElementCall(conversion.Operand) &&
                    IsRawDictionaryObjectValue(conversion.Operand, rawDictionaryLocals))
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        DiagnosticDescriptors.RequireUnwrapJsonElement,
                        conversion.Syntax.GetLocation(),
                        $"({targetType.Name})"));
                }
            }
        }
    }

    private static bool IsRawDictionaryObjectValue(
        IOperation operation,
        HashSet<ILocalSymbol> rawDictionaryLocals)
    {
        if (IsDictionaryObjectIndexerAccess(operation))
        {
            return true;
        }

        var unwrapped = AnalyzerUtilities.UnwrapConversions(operation);
        if (unwrapped is ILocalReferenceOperation localRef &&
            rawDictionaryLocals.Contains(localRef.Local))
        {
            return true;
        }

        return false;
    }

    private static ILocalSymbol? ExtractOutLocalSymbol(IOperation op)
    {
        return op switch
        {
            IDeclarationExpressionOperation declExpr when declExpr.Expression is ILocalReferenceOperation localRef => localRef.Local,
            ILocalReferenceOperation localRef => localRef.Local,
            _ => null
        };
    }

    private static bool PatternMentionsJsonElement(IPatternOperation pattern)
    {
        if (pattern is IDeclarationPatternOperation declPattern && declPattern.MatchedType?.Name == "JsonElement")
        {
            return true;
        }

        if (pattern is ITypePatternOperation typePattern && typePattern.MatchedType.Name == "JsonElement")
        {
            return true;
        }

        foreach (var child in pattern.ChildOperations)
        {
            if (child is IPatternOperation childPattern && PatternMentionsJsonElement(childPattern))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsUnwrapJsonElementCall(IOperation operation)
    {
        if (operation is IInvocationOperation invocation
            && invocation.TargetMethod.Name == "UnwrapJsonElement")
        {
            return true;
        }

        foreach (var descendant in operation.Descendants())
        {
            if (descendant is IInvocationOperation childInvocation
                && childInvocation.TargetMethod.Name == "UnwrapJsonElement")
            {
                return true;
            }
        }

        return false;
    }

    // A raw `object` value read from a Dictionary<string, object>: `dict["k"]` or `dict.GetValueOrDefault("k")`.
    private static bool IsDictionaryObjectIndexerAccess(IOperation operation)
    {
        var current = operation;
        while (current is IConversionOperation conversion)
        {
            current = conversion.Operand;
        }

        if (current is IInvocationOperation { TargetMethod.Name: "GetValueOrDefault" } getValueOrDefault)
        {
            var receiver = getValueOrDefault.Instance ??
                           (getValueOrDefault.Arguments.Length > 0 ? getValueOrDefault.Arguments[0].Value : null);
            return getValueOrDefault.Type?.SpecialType == SpecialType.System_Object &&
                   receiver is not null &&
                   AnalyzerUtilities.UnwrapConversions(receiver).Type is INamedTypeSymbol receiverType &&
                   HasDictionaryObjectValueType(receiverType);
        }

        if (current is not IPropertyReferenceOperation propertyReference || !propertyReference.Property.IsIndexer)
        {
            return false;
        }

        if (propertyReference.Instance?.Type is not INamedTypeSymbol instanceType)
        {
            return false;
        }

        return HasDictionaryObjectValueType(instanceType);
    }

    private static bool HasDictionaryObjectValueType(INamedTypeSymbol type)
    {
        if (IsObjectValueDictionary(type))
        {
            return true;
        }

        foreach (var @interface in type.AllInterfaces)
        {
            if (IsObjectValueDictionary(@interface))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsObjectValueDictionary(INamedTypeSymbol type)
    {
        if (!type.IsGenericType || type.TypeArguments.Length != 2)
        {
            return false;
        }

        var isKeyString = type.TypeArguments[0].SpecialType == SpecialType.System_String;
        var isValueObject = type.TypeArguments[1].SpecialType == SpecialType.System_Object;
        if (!isKeyString || !isValueObject)
        {
            return false;
        }

        var display = type.ConstructedFrom.ToDisplayString();
        return display is "System.Collections.Generic.IDictionary<TKey, TValue>"
            or "System.Collections.Generic.IReadOnlyDictionary<TKey, TValue>"
            or "System.Collections.Generic.Dictionary<TKey, TValue>";
    }
}
