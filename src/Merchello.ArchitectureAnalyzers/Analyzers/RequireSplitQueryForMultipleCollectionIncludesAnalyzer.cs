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
public sealed class RequireSplitQueryForMultipleCollectionIncludesAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics
        => [DiagnosticDescriptors.RequireSplitQueryForMultipleCollectionIncludes];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(startContext =>
        {
            if (AnalyzerUtilities.IsTestAssembly(startContext.Compilation))
            {
                return;
            }

            var iEnumerableType = startContext.Compilation.GetSpecialType(SpecialType.System_Collections_IEnumerable);
            startContext.RegisterOperationBlockAction(blockContext =>
                AnalyzeOperationBlock(blockContext, iEnumerableType));
        });
    }

    private static void AnalyzeOperationBlock(
        OperationBlockAnalysisContext context,
        INamedTypeSymbol? iEnumerableType)
    {
        if (iEnumerableType is null)
        {
            return;
        }

        // Track per-local IQueryable variable state across multi-statement query builders
        var localStates = new Dictionary<ILocalSymbol, QueryLocalState>(SymbolEqualityComparer.Default);
        var standaloneChains = new List<ChainSummary>();
        var visitedInvocations = new HashSet<IOperation>();

        foreach (var rootBlock in context.OperationBlocks)
        {
            CollectQueryInfo(rootBlock, iEnumerableType, localStates, standaloneChains, visitedInvocations);
        }

        // Report standalone fluent chains that were not saved to a local variable
        foreach (var chain in standaloneChains)
        {
            if (chain.CollectionIncludeCount >= 2 && !chain.HasAsSplitQuery && chain.ReportLocation is not null)
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    DiagnosticDescriptors.RequireSplitQueryForMultipleCollectionIncludes,
                    chain.ReportLocation,
                    chain.CollectionIncludeCount));
            }
        }

        // Report local IQueryable variables that accumulate >= 2 collection includes without AsSplitQuery
        foreach (var state in localStates.Values)
        {
            if (state.HasAsSplitQuery)
            {
                continue;
            }

            // If this local feeds another local that calls AsSplitQuery, treat it as split
            if (FeedsIntoSplitQuery(state, localStates, new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default)))
            {
                continue;
            }

            var totalCollectionIncludes = ComputeTotalCollectionIncludes(
                state,
                localStates,
                new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default));

            if (totalCollectionIncludes >= 2 && state.ReportLocation is not null)
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    DiagnosticDescriptors.RequireSplitQueryForMultipleCollectionIncludes,
                    state.ReportLocation,
                    totalCollectionIncludes));
            }
        }
    }

    private static void CollectQueryInfo(
        IOperation root,
        INamedTypeSymbol iEnumerableType,
        Dictionary<ILocalSymbol, QueryLocalState> localStates,
        List<ChainSummary> standaloneChains,
        HashSet<IOperation> visitedInvocations)
    {
        foreach (var operation in root.DescendantsAndSelf())
        {
            if (operation is IInvocationOperation invocation &&
                !visitedInvocations.Contains(invocation) &&
                IsOuterQueryChainInvocation(invocation))
            {
                var summary = InspectFluentChain(invocation, iEnumerableType, visitedInvocations);
                if (summary.CollectionIncludeCount == 0 && !summary.HasAsSplitQuery && summary.SourceLocal is null)
                {
                    continue;
                }

                var assignedLocal = TryGetAssignedLocal(invocation);
                if (assignedLocal is not null)
                {
                    var state = GetOrCreateState(localStates, assignedLocal);
                    if (summary.HasAsSplitQuery)
                    {
                        state.HasAsSplitQuery = true;
                    }

                    if (summary.SourceLocal is not null &&
                        !SymbolEqualityComparer.Default.Equals(summary.SourceLocal, assignedLocal))
                    {
                        state.ParentLocals.Add(summary.SourceLocal);
                        var sourceState = GetOrCreateState(localStates, summary.SourceLocal);
                        sourceState.ChildLocals.Add(assignedLocal);
                    }

                    state.OwnCollectionIncludeCount += summary.CollectionIncludeCount;
                    if (summary.ReportLocation is not null)
                    {
                        state.ReportLocation ??= summary.ReportLocation;
                    }
                }
                else if (summary.SourceLocal is not null)
                {
                    var sourceState = GetOrCreateState(localStates, summary.SourceLocal);
                    if (summary.HasAsSplitQuery)
                    {
                        sourceState.HasAsSplitQuery = true;
                    }
                    else if (summary.CollectionIncludeCount > 0)
                    {
                        // Terminal call added extra collection includes directly onto a local query without AsSplitQuery
                        var combined = summary.CollectionIncludeCount + ComputeTotalCollectionIncludes(
                            sourceState,
                            localStates,
                            new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default));
                        if (combined >= 2 && !sourceState.HasAsSplitQuery && !FeedsIntoSplitQuery(sourceState, localStates, new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default)))
                        {
                            standaloneChains.Add(new ChainSummary
                            {
                                CollectionIncludeCount = combined,
                                HasAsSplitQuery = false,
                                ReportLocation = summary.ReportLocation ?? invocation.Syntax.GetLocation()
                            });
                        }
                    }
                }
                else
                {
                    standaloneChains.Add(summary);
                }
            }
        }
    }

    private static bool IsOuterQueryChainInvocation(IInvocationOperation invocation)
    {
        if (!IsEfOrQueryableMethod(invocation))
        {
            return false;
        }

        // Check if this invocation is directly the receiver (argument 0 or instance) of an enclosing query chain invocation
        var parent = invocation.Parent;
        while (parent is IConversionOperation or IParenthesizedOperation)
        {
            parent = parent.Parent;
        }

        if (parent is IArgumentOperation arg &&
            arg.Parent is IInvocationOperation parentInvocation &&
            IsEfOrQueryableMethod(parentInvocation))
        {
            if (parentInvocation.Arguments.Length > 0 && ReferenceEquals(parentInvocation.Arguments[0], arg))
            {
                return false;
            }
        }

        if (parent is IInvocationOperation directParent &&
            ReferenceEquals(directParent.Instance, invocation) &&
            IsEfOrQueryableMethod(directParent))
        {
            return false;
        }

        return true;
    }

    private static ChainSummary InspectFluentChain(
        IInvocationOperation outerInvocation,
        INamedTypeSymbol iEnumerableType,
        HashSet<IOperation> visitedInvocations)
    {
        var summary = new ChainSummary();
        IOperation? current = outerInvocation;

        while (current is not null)
        {
            current = AnalyzerUtilities.UnwrapConversions(current);

            if (current is ILocalReferenceOperation localRef)
            {
                summary.SourceLocal = localRef.Local;
                break;
            }

            if (current is not IInvocationOperation inv)
            {
                break;
            }

            visitedInvocations.Add(inv);

            var method = inv.TargetMethod.ReducedFrom ?? inv.TargetMethod;
            var methodName = method.Name;

            if (methodName == "AsSplitQuery" && IsEfCoreExtensionMethod(method))
            {
                summary.HasAsSplitQuery = true;
            }
            else if (methodName is "Include" or "ThenInclude" && IsEfCoreExtensionMethod(method))
            {
                if (IsCollectionNavigationInclude(inv, iEnumerableType))
                {
                    summary.CollectionIncludeCount++;
                    summary.ReportLocation ??= inv.Syntax.GetLocation();
                }
            }

            current = GetReceiver(inv);
        }

        return summary;
    }

    private static bool IsCollectionNavigationInclude(
        IInvocationOperation includeInvocation,
        INamedTypeSymbol iEnumerableType)
    {
        // Find the navigation expression argument (lambda Expression<Func<T, TProperty>>)
        foreach (var arg in includeInvocation.Arguments)
        {
            if (arg.Parameter?.Ordinal == 0)
            {
                continue;
            }

            var value = AnalyzerUtilities.UnwrapConversions(arg.Value);
            if (value is IDelegateCreationOperation delegateCreation)
            {
                value = AnalyzerUtilities.UnwrapConversions(delegateCreation.Target);
            }

            if (value is IAnonymousFunctionOperation lambda)
            {
                var returnType = lambda.Symbol.ReturnType;
                return IsCollectionNavigationType(returnType, iEnumerableType);
            }
        }

        return false;
    }

    private static bool IsCollectionNavigationType(ITypeSymbol? type, INamedTypeSymbol iEnumerableType)
    {
        if (type is null)
        {
            return false;
        }

        if (type.SpecialType == SpecialType.System_String)
        {
            return false;
        }

        if (type is IArrayTypeSymbol arrayType && arrayType.ElementType.SpecialType == SpecialType.System_Byte)
        {
            return false;
        }

        return AnalyzerUtilities.InheritsFromOrEquals(type, iEnumerableType);
    }

    private static IOperation? GetReceiver(IInvocationOperation invocation)
    {
        if (invocation.Instance is not null)
        {
            return invocation.Instance;
        }

        if (invocation.TargetMethod.IsExtensionMethod && invocation.Arguments.Length > 0)
        {
            return invocation.Arguments[0].Value;
        }

        return null;
    }

    private static ILocalSymbol? TryGetAssignedLocal(IInvocationOperation invocation)
    {
        var parent = invocation.Parent;
        while (parent is IConversionOperation or IParenthesizedOperation)
        {
            parent = parent.Parent;
        }

        if (parent is IVariableInitializerOperation varInit &&
            varInit.Parent is IVariableDeclaratorOperation declarator)
        {
            return declarator.Symbol;
        }

        if (parent is ISimpleAssignmentOperation assignment &&
            assignment.Target is ILocalReferenceOperation localRef)
        {
            return localRef.Local;
        }

        return null;
    }

    private static bool IsEfOrQueryableMethod(IInvocationOperation invocation)
    {
        var method = invocation.TargetMethod.ReducedFrom ?? invocation.TargetMethod;
        var ns = method.ContainingNamespace?.ToDisplayString() ?? string.Empty;
        return ns == "Microsoft.EntityFrameworkCore" || ns == "System.Linq";
    }

    private static bool IsEfCoreExtensionMethod(IMethodSymbol method)
    {
        var ns = method.ContainingNamespace?.ToDisplayString() ?? string.Empty;
        return ns == "Microsoft.EntityFrameworkCore";
    }

    private static QueryLocalState GetOrCreateState(
        Dictionary<ILocalSymbol, QueryLocalState> states,
        ILocalSymbol local)
    {
        if (!states.TryGetValue(local, out var state))
        {
            state = new QueryLocalState();
            states[local] = state;
        }

        return state;
    }

    private static int ComputeTotalCollectionIncludes(
        QueryLocalState state,
        Dictionary<ILocalSymbol, QueryLocalState> states,
        HashSet<ILocalSymbol> visited)
    {
        var total = state.OwnCollectionIncludeCount;
        foreach (var parent in state.ParentLocals)
        {
            if (visited.Add(parent) && states.TryGetValue(parent, out var parentState))
            {
                total += ComputeTotalCollectionIncludes(parentState, states, visited);
            }
        }

        return total;
    }

    private static bool FeedsIntoSplitQuery(
        QueryLocalState state,
        Dictionary<ILocalSymbol, QueryLocalState> states,
        HashSet<ILocalSymbol> visited)
    {
        foreach (var child in state.ChildLocals)
        {
            if (visited.Add(child) && states.TryGetValue(child, out var childState))
            {
                if (childState.HasAsSplitQuery || FeedsIntoSplitQuery(childState, states, visited))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private sealed class ChainSummary
    {
        public int CollectionIncludeCount { get; set; }
        public bool HasAsSplitQuery { get; set; }
        public ILocalSymbol? SourceLocal { get; set; }
        public Location? ReportLocation { get; set; }
    }

    private sealed class QueryLocalState
    {
        public int OwnCollectionIncludeCount { get; set; }
        public bool HasAsSplitQuery { get; set; }
        public Location? ReportLocation { get; set; }
        public HashSet<ILocalSymbol> ParentLocals { get; } = new(SymbolEqualityComparer.Default);
        public HashSet<ILocalSymbol> ChildLocals { get; } = new(SymbolEqualityComparer.Default);
    }
}
