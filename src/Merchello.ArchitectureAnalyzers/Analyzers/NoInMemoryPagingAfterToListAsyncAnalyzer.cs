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
public sealed class NoInMemoryPagingAfterToListAsyncAnalyzer : DiagnosticAnalyzer
{
    private static readonly ImmutableHashSet<string> CoreEntitySets = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "Invoices",
        "Products",
        "RootProducts",
        "Customers",
        "Orders",
        "ProductReviews",
        "ReviewInvitations",
        "AuditTrailEntries",
        "AbandonedCheckouts",
        "GiftCards",
        "Subscriptions");

    private static readonly ImmutableHashSet<string> InMemoryTransformMethods = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "Where",
        "OrderBy",
        "OrderByDescending",
        "ThenBy",
        "ThenByDescending",
        "Select",
        "Distinct",
        "DistinctBy",
        "ToList",
        "ToArray",
        "AsEnumerable");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics
        => [DiagnosticDescriptors.NoInMemoryPagingAfterToListAsync];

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

            startContext.RegisterOperationBlockAction(AnalyzeOperationBlock);
        });
    }

    private static void AnalyzeOperationBlock(OperationBlockAnalysisContext context)
    {
        if (context.OwningSymbol is not IMethodSymbol owningMethod)
        {
            return;
        }

        // Inspect all Merchello production types (services, handlers, extensions, providers, controllers) by symbol
        var containingNamespace = owningMethod.ContainingType?.ContainingNamespace?.ToDisplayString() ?? string.Empty;
        if (!containingNamespace.StartsWith("Merchello", StringComparison.Ordinal))
        {
            return;
        }

        // Pass 1: Track IQueryable locals rooted in a core entity DbSet (and whether they already applied SQL Take)
        var queryableLocals = new Dictionary<ILocalSymbol, QuerySourceInfo>(SymbolEqualityComparer.Default);
        // Pass 2: Track materialized List/IEnumerable locals originating from an unbounded ToListAsync on a core entity set
        var materializedLocals = new Dictionary<ILocalSymbol, string>(SymbolEqualityComparer.Default);

        // Fixed-point loop (2 passes covers queryable -> materialized -> filtered -> paged cleanly)
        for (var pass = 0; pass < 3; pass++)
        {
            foreach (var block in context.OperationBlocks)
            {
                foreach (var op in block.DescendantsAndSelf())
                {
                    if (op is IVariableDeclaratorOperation declarator && declarator.Initializer is not null)
                    {
                        TrackAssignment(declarator.Symbol, declarator.Initializer.Value, queryableLocals, materializedLocals);
                    }
                    else if (op is ISimpleAssignmentOperation assignment &&
                             assignment.Target is ILocalReferenceOperation localRef)
                    {
                        TrackAssignment(localRef.Local, assignment.Value, queryableLocals, materializedLocals);
                    }
                }
            }
        }

        // Pass 3: Flag any in-memory Enumerable.Take preceded by Enumerable.Skip on a materialized core entity collection
        foreach (var block in context.OperationBlocks)
        {
            foreach (var op in block.DescendantsAndSelf())
            {
                if (op is not IInvocationOperation invocation)
                {
                    continue;
                }

                var method = invocation.TargetMethod.ReducedFrom ?? invocation.TargetMethod;
                if (method.Name != "Take" || !IsEnumerableMethod(method))
                {
                    continue;
                }

                if (TryFindInMemorySkipSourceEntitySet(invocation, queryableLocals, materializedLocals, out var entitySet))
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        DiagnosticDescriptors.NoInMemoryPagingAfterToListAsync,
                        invocation.Syntax.GetLocation(),
                        owningMethod.Name,
                        entitySet));
                }
            }
        }
    }

    private static void TrackAssignment(
        ILocalSymbol targetLocal,
        IOperation value,
        Dictionary<ILocalSymbol, QuerySourceInfo> queryableLocals,
        Dictionary<ILocalSymbol, string> materializedLocals)
    {
        var unwrapped = UnwrapAwaitAndConversions(value);

        // Check if value is a ToListAsync call over an unbounded core entity DbSet
        if (unwrapped is IInvocationOperation inv)
        {
            if (IsToListAsync(inv))
            {
                if (TryResolveCoreEntityQuerySource(GetReceiver(inv), queryableLocals, out var info) &&
                    !info.HasSqlTake)
                {
                    materializedLocals[targetLocal] = info.EntitySetName;
                }

                return;
            }

            // Also propagate across scope.ExecuteWithContextAsync / ExecuteWriteWithContextAsync(async db => ... return await db.Invoices.ToListAsync())
            var targetMethod = inv.TargetMethod.ReducedFrom ?? inv.TargetMethod;
            if (targetMethod.Name is ("ExecuteWithContextAsync" or "ExecuteWriteWithContextAsync") &&
                TryResolveEntitySetReturnedFromScopeLambda(inv, queryableLocals, materializedLocals, out var scopeEntitySet))
            {
                materializedLocals[targetLocal] = scopeEntitySet;
                return;
            }
        }

        // Check if value is an IQueryable chain rooted in a core entity DbSet
        if (IsQueryableType(targetLocal.Type) &&
            TryResolveCoreEntityQuerySource(unwrapped, queryableLocals, out var queryInfo))
        {
            if (queryableLocals.TryGetValue(targetLocal, out var existing))
            {
                queryableLocals[targetLocal] = new QuerySourceInfo(
                    existing.EntitySetName,
                    existing.HasSqlTake || queryInfo.HasSqlTake);
            }
            else
            {
                queryableLocals[targetLocal] = queryInfo;
            }

            return;
        }

        // Propagate materialized core-entity taint through in-memory LINQ transforms (Where/OrderBy/Select/ToList)
        if (TryResolveMaterializedCoreEntitySet(unwrapped, queryableLocals, materializedLocals, out var entitySet))
        {
            materializedLocals[targetLocal] = entitySet;
        }
    }

    private static bool TryFindInMemorySkipSourceEntitySet(
        IInvocationOperation takeInvocation,
        Dictionary<ILocalSymbol, QuerySourceInfo> queryableLocals,
        Dictionary<ILocalSymbol, string> materializedLocals,
        out string entitySet)
    {
        entitySet = string.Empty;
        var seenSkip = false;
        IOperation? current = GetReceiver(takeInvocation);

        while (current is not null)
        {
            current = UnwrapAwaitAndConversions(current);

            if (current is ILocalReferenceOperation localRef)
            {
                if (seenSkip && materializedLocals.TryGetValue(localRef.Local, out var foundSet))
                {
                    entitySet = foundSet;
                    return true;
                }

                return false;
            }

            if (current is not IInvocationOperation inv)
            {
                return false;
            }

            var method = inv.TargetMethod.ReducedFrom ?? inv.TargetMethod;

            if (IsToListAsync(inv))
            {
                if (seenSkip &&
                    TryResolveCoreEntityQuerySource(GetReceiver(inv), queryableLocals, out var info) &&
                    !info.HasSqlTake)
                {
                    entitySet = info.EntitySetName;
                    return true;
                }

                return false;
            }

            if (IsEnumerableMethod(method))
            {
                if (method.Name == "Skip")
                {
                    seenSkip = true;
                }
                else if (!InMemoryTransformMethods.Contains(method.Name))
                {
                    return false;
                }

                current = GetReceiver(inv);
                continue;
            }

            return false;
        }

        return false;
    }

    private static bool TryResolveMaterializedCoreEntitySet(
        IOperation? operation,
        Dictionary<ILocalSymbol, QuerySourceInfo> queryableLocals,
        Dictionary<ILocalSymbol, string> materializedLocals,
        out string entitySet)
    {
        entitySet = string.Empty;
        var current = operation;

        while (current is not null)
        {
            current = UnwrapAwaitAndConversions(current);

            if (current is ILocalReferenceOperation localRef)
            {
                return materializedLocals.TryGetValue(localRef.Local, out entitySet);
            }

            if (current is not IInvocationOperation inv)
            {
                return false;
            }

            if (IsToListAsync(inv))
            {
                if (TryResolveCoreEntityQuerySource(GetReceiver(inv), queryableLocals, out var info) &&
                    !info.HasSqlTake)
                {
                    entitySet = info.EntitySetName;
                    return true;
                }

                return false;
            }

            var method = inv.TargetMethod.ReducedFrom ?? inv.TargetMethod;
            if (IsEnumerableMethod(method) && InMemoryTransformMethods.Contains(method.Name))
            {
                current = GetReceiver(inv);
                continue;
            }

            return false;
        }

        return false;
    }

    private static bool TryResolveCoreEntityQuerySource(
        IOperation? operation,
        Dictionary<ILocalSymbol, QuerySourceInfo> queryableLocals,
        out QuerySourceInfo info)
    {
        info = default;
        var hasSqlTake = false;
        var current = operation;

        while (current is not null)
        {
            current = AnalyzerUtilities.UnwrapConversions(current);

            if (current is IPropertyReferenceOperation propRef)
            {
                var prop = propRef.Property;
                if (CoreEntitySets.Contains(prop.Name) && IsDbSetType(prop.Type))
                {
                    info = new QuerySourceInfo(prop.Name, hasSqlTake);
                    return true;
                }

                return false;
            }

            if (current is ILocalReferenceOperation localRef)
            {
                if (queryableLocals.TryGetValue(localRef.Local, out var existing))
                {
                    info = new QuerySourceInfo(existing.EntitySetName, existing.HasSqlTake || hasSqlTake);
                    return true;
                }

                return false;
            }

            if (current is IInvocationOperation inv)
            {
                var method = inv.TargetMethod.ReducedFrom ?? inv.TargetMethod;

                // Handle db.Set<Invoice>() etc.
                if (method.Name == "Set" && method.TypeArguments.Length == 1 && IsDbSetType(inv.Type))
                {
                    var entityName = method.TypeArguments[0].Name;
                    var mappedSet = MapEntityNameToSet(entityName);
                    if (mappedSet is not null)
                    {
                        info = new QuerySourceInfo(mappedSet, hasSqlTake);
                        return true;
                    }
                }

                if (method.Name == "Take" && IsQueryableMethod(method))
                {
                    hasSqlTake = true;
                }

                if (IsQueryableMethod(method) || IsEfCoreMethod(method))
                {
                    current = GetReceiver(inv);
                    continue;
                }

                return false;
            }

            return false;
        }

        return false;
    }

    private static bool TryResolveEntitySetReturnedFromScopeLambda(
        IInvocationOperation scopeInvocation,
        Dictionary<ILocalSymbol, QuerySourceInfo> queryableLocals,
        Dictionary<ILocalSymbol, string> materializedLocals,
        out string entitySet)
    {
        entitySet = string.Empty;
        foreach (var arg in scopeInvocation.Arguments)
        {
            var value = AnalyzerUtilities.UnwrapConversions(arg.Value);
            if (value is IDelegateCreationOperation delegateCreation)
            {
                value = AnalyzerUtilities.UnwrapConversions(delegateCreation.Target);
            }

            if (value is not IAnonymousFunctionOperation lambda)
            {
                continue;
            }

            foreach (var op in lambda.Body.DescendantsAndSelf())
            {
                if (op is IReturnOperation { ReturnedValue: not null } ret &&
                    TryResolveMaterializedCoreEntitySet(ret.ReturnedValue, queryableLocals, materializedLocals, out entitySet))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static string? MapEntityNameToSet(string entityName) => entityName switch
    {
        "Invoice" => "Invoices",
        "Product" => "Products",
        "ProductRoot" => "RootProducts",
        "Customer" => "Customers",
        "Order" => "Orders",
        "ProductReview" => "ProductReviews",
        "ReviewInvitation" => "ReviewInvitations",
        "AuditTrailEntry" => "AuditTrailEntries",
        "AbandonedCheckout" => "AbandonedCheckouts",
        "GiftCard" => "GiftCards",
        "Subscription" => "Subscriptions",
        _ => null
    };

    private static bool IsToListAsync(IInvocationOperation invocation)
    {
        var method = invocation.TargetMethod.ReducedFrom ?? invocation.TargetMethod;
        return method.Name == "ToListAsync" && IsEfCoreMethod(method);
    }

    private static bool IsEfCoreMethod(IMethodSymbol method)
    {
        var ns = method.ContainingNamespace?.ToDisplayString() ?? string.Empty;
        return ns == "Microsoft.EntityFrameworkCore";
    }

    private static bool IsQueryableMethod(IMethodSymbol method)
    {
        var ns = method.ContainingNamespace?.ToDisplayString() ?? string.Empty;
        return ns == "System.Linq" && method.ContainingType?.Name == "Queryable";
    }

    private static bool IsEnumerableMethod(IMethodSymbol method)
    {
        var ns = method.ContainingNamespace?.ToDisplayString() ?? string.Empty;
        return ns == "System.Linq" && method.ContainingType?.Name == "Enumerable";
    }

    private static bool IsQueryableType(ITypeSymbol? type)
    {
        if (type is null)
        {
            return false;
        }

        if (type.Name == "IQueryable")
        {
            return true;
        }

        foreach (var @interface in type.AllInterfaces)
        {
            if (@interface.Name == "IQueryable")
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsDbSetType(ITypeSymbol? type)
    {
        if (type is not INamedTypeSymbol named)
        {
            return false;
        }

        return named.Name == "DbSet" &&
               (named.ContainingNamespace?.ToDisplayString() ?? string.Empty) == "Microsoft.EntityFrameworkCore";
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

    private static IOperation UnwrapAwaitAndConversions(IOperation operation)
    {
        var current = operation;
        while (current is IAwaitOperation or IConversionOperation or IParenthesizedOperation)
        {
            current = current switch
            {
                IAwaitOperation awaitOp => awaitOp.Operation,
                IConversionOperation conversion => conversion.Operand,
                IParenthesizedOperation parenthesized => parenthesized.Operand,
                _ => current
            };
        }

        return current;
    }

    private readonly struct QuerySourceInfo(string entitySetName, bool hasSqlTake)
    {
        public string EntitySetName { get; } = entitySetName;
        public bool HasSqlTake { get; } = hasSqlTake;
    }
}
