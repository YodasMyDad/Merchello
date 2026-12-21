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
public sealed class RequireStoreIdQueryFilterOrScopeAnalyzer : DiagnosticAnalyzer
{
    // A DbSet is store-scoped when its entity declares (or inherits) a `StoreId` property. These names additionally
    // cover entities scoped through a parent (e.g. Payments/Shipments/LineItems via Invoice/Order) that carry no StoreId of their own.
    private static readonly ImmutableHashSet<string> StoreScopedDbSetNames = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "Invoices",
        "Orders",
        "Payments",
        "Shipments",
        "LineItems",
        "ReturnLineItems",
        "GiftCardTransactions",
        "SubscriptionInvoices",
        "DiscountUsages",
        "OutboundDeliveries",
        "DownloadLinks",
        "Baskets",
        "AbandonedCheckouts",
        "Discounts",
        "UpsellRules",
        "Markets",
        "PriceLists",
        "EmailConfigurations",
        "WebhookSubscriptions",
        "DraftOrders",
        "GiftCards",
        "Subscriptions",
        "ProductFeeds",
        "McpActionProposals",
        "DataSyncSessions",
        "DataSyncRuns",
        "ProductSyncRuns",
        "ProtocolSessions");

    // EF Core materialisers / aggregates that execute the query.
    private static readonly ImmutableHashSet<string> TerminalQueryMethods = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "ToListAsync",
        "ToArrayAsync",
        "ToDictionaryAsync",
        "ToHashSetAsync",
        "AsAsyncEnumerable",
        "CountAsync",
        "LongCountAsync",
        "AnyAsync",
        "AllAsync",
        "FirstAsync",
        "FirstOrDefaultAsync",
        "SingleAsync",
        "SingleOrDefaultAsync",
        "LastAsync",
        "LastOrDefaultAsync",
        "SumAsync",
        "AverageAsync",
        "MinAsync",
        "MaxAsync");

    private static readonly string[] ListQueryMethodPrefixes =
    [
        "Query",
        "GetPaged",
        "GetAll",
        "Search",
        "List",
        "Fetch"
    ];

    private static readonly ImmutableHashSet<string> QueryChainStoreScopeMethods = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "ApplyStoreScope",
        "ApplyStoreScopeFilter");

    // System-wide maintenance / GDPR / migration / seed services that legitimately scan across all stores
    private static readonly ImmutableHashSet<string> ExemptSystemTypes = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "CustomerPrivacyService",
        "CustomerService",
        "UpgradeAssistantService",
        "MerchelloMultiStoreService",
        "SeedDataService",
        "McpOAuthService",
        "StoreConfigSyncService");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics
        => [DiagnosticDescriptors.RequireStoreIdQueryFilterOrScope];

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

        if (context.OwningSymbol is not IMethodSymbol owningMethod ||
            owningMethod.ContainingType is not INamedTypeSymbol containingType)
        {
            return;
        }

        if (ExemptSystemTypes.Contains(containingType.Name) ||
            containingType.Name.EndsWith("BackgroundService", StringComparison.Ordinal) ||
            containingType.Name.EndsWith("Job", StringComparison.Ordinal) ||
            containingType.Name.EndsWith("Handler", StringComparison.Ordinal))
        {
            return;
        }

        if (owningMethod.DeclaredAccessibility != Accessibility.Public ||
            !IsListQueryMethodName(owningMethod.Name))
        {
            return;
        }

        var injectsStoreContext = TypeInjectsStoreContext(containingType);
        var isCoreDomainService = !injectsStoreContext && IsCoreDomainService(containingType);
        if (!injectsStoreContext && !isCoreDomainService)
        {
            return;
        }

        // Track local IQueryable variables originating from store-scoped DbSets across multi-line query builds.
        // Both ApplyStoreScope* AND explicit x.StoreId predicates are tracked strictly PER IQueryable chain so
        // scoping one query in a method never exempts an unrelated unscoped query on the same or another DbSet.
        var localDbSetOrigins = BuildLocalDbSetOriginMap(context.OperationBlocks);

        // Track locals whose materialized results are immediately post-filtered in memory by StoreId / MatchesStoreScope.
        var postFilteredResultLocals = CollectPostFilteredResultLocals(context.OperationBlocks);

        foreach (var root in context.OperationBlocks)
        {
            foreach (var op in root.DescendantsAndSelf())
            {
                if (op is not IInvocationOperation invocation)
                {
                    continue;
                }

                var method = invocation.TargetMethod.ReducedFrom ?? invocation.TargetMethod;
                if (!TerminalQueryMethods.Contains(method.Name))
                {
                    continue;
                }

                var origin = FindSourceStoreScopedDbSet(invocation, localDbSetOrigins);
                if (origin is null || origin.Value.IsScoped)
                {
                    continue;
                }

                // For non-IStoreContext-injecting Core services, only flag entities that themselves carry StoreId
                // (avoids false positives on parent-ID-filtered child lookups in dedicated sub-services).
                if (isCoreDomainService && !HasStoreIdProperty(origin.Value.EntityType))
                {
                    continue;
                }

                // Check if the terminal invocation itself carries a StoreId predicate (e.g. AnyAsync(x => x.StoreId == ...))
                if (InvocationHasStoreFilterPredicate(invocation))
                {
                    continue;
                }

                // Check if the materialized local is immediately filtered by StoreId/MatchesStoreScope on that exact local
                var resultLocal = FindAssignedResultLocal(invocation);
                if (resultLocal is not null && postFilteredResultLocals.Contains(resultLocal))
                {
                    continue;
                }

                context.ReportDiagnostic(Diagnostic.Create(
                    DiagnosticDescriptors.RequireStoreIdQueryFilterOrScope,
                    invocation.Syntax.GetLocation(),
                    origin.Value.Name,
                    $"{containingType.Name}.{owningMethod.Name}"));
            }
        }
    }

    private static bool IsCoreDomainService(INamedTypeSymbol type)
    {
        if (type.TypeKind != TypeKind.Class || !type.Name.EndsWith("Service", StringComparison.Ordinal))
        {
            return false;
        }

        var ns = type.ContainingNamespace?.ToDisplayString() ?? string.Empty;
        return ns.StartsWith("Merchello.Core.", StringComparison.Ordinal) &&
               ns.Contains(".Services", StringComparison.Ordinal);
    }

    private static HashSet<ILocalSymbol> CollectPostFilteredResultLocals(ImmutableArray<IOperation> roots)
    {
        var filtered = new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default);
        foreach (var root in roots)
        {
            foreach (var op in root.DescendantsAndSelf())
            {
                if (op is not IInvocationOperation inv)
                {
                    continue;
                }

                var name = (inv.TargetMethod.ReducedFrom ?? inv.TargetMethod).Name;
                if (name is "Where" or "FindAll" or "RemoveAll" &&
                    InvocationHasStoreFilterPredicate(inv))
                {
                    var receiver = GetQueryReceiver(inv);
                    if (receiver is not null &&
                        AnalyzerUtilities.UnwrapConversions(receiver) is ILocalReferenceOperation localRef)
                    {
                        filtered.Add(localRef.Local);
                    }
                }
            }
        }

        return filtered;
    }

    private static ILocalSymbol? FindAssignedResultLocal(IInvocationOperation terminalInvocation)
    {
        var current = terminalInvocation.Parent;
        while (current is IConversionOperation or IParenthesizedOperation or IAwaitOperation)
        {
            current = current.Parent;
        }

        return current switch
        {
            IVariableInitializerOperation { Parent: IVariableDeclaratorOperation declarator } => declarator.Symbol,
            ISimpleAssignmentOperation { Target: ILocalReferenceOperation localRef } => localRef.Local,
            _ => null
        };
    }

    private static bool InvocationHasStoreFilterPredicate(IInvocationOperation invocation)
    {
        var methodName = (invocation.TargetMethod.ReducedFrom ?? invocation.TargetMethod).Name;
        if (methodName == "Select")
        {
            return false;
        }

        foreach (var arg in invocation.Arguments)
        {
            foreach (var op in arg.Value.DescendantsAndSelf())
            {
                if (op is IPropertyReferenceOperation { Property.Name: "StoreId" } propRef &&
                    IsUsedAsStoreFilter(propRef))
                {
                    return true;
                }

                if (op is IInvocationOperation nestedInv)
                {
                    var nestedName = (nestedInv.TargetMethod.ReducedFrom ?? nestedInv.TargetMethod).Name;
                    if (nestedName is "MatchesStoreScope" or "ApplyStoreScope" or "ApplyStoreScopeFilter" or "HasStoreAccess")
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static bool IsUsedAsStoreFilter(IPropertyReferenceOperation storeIdPropRef)
    {
        var current = storeIdPropRef.Parent;
        while (current is not null)
        {
            if (current is IBinaryOperation or IIsPatternOperation)
            {
                return true;
            }

            if (current is IInvocationOperation inv)
            {
                var name = (inv.TargetMethod.ReducedFrom ?? inv.TargetMethod).Name;
                if (name is "Contains" or "Equals" or "Where" or "ApplyStoreScope" or "MatchesStoreScope" or "ApplyStoreScopeFilter" or "HasStoreAccess")
                {
                    return true;
                }

                // Inside a Select projection -> NOT a store filter!
                if (name == "Select")
                {
                    return false;
                }
            }

            if (current is IAnonymousObjectCreationOperation or IObjectCreationOperation or IMemberInitializerOperation)
            {
                return false;
            }

            current = current.Parent;
        }

        return false;
    }

    private static Dictionary<ILocalSymbol, (string Name, ITypeSymbol EntityType, bool IsScoped)> BuildLocalDbSetOriginMap(ImmutableArray<IOperation> roots)
    {
        var map = new Dictionary<ILocalSymbol, (string Name, ITypeSymbol EntityType, bool IsScoped)>(SymbolEqualityComparer.Default);
        var changed = true;
        var passes = 0;

        while (changed && passes < 6)
        {
            changed = false;
            passes++;

            foreach (var root in roots)
            {
                foreach (var op in root.DescendantsAndSelf())
                {
                    if (op is IVariableDeclaratorOperation declarator &&
                        declarator.Initializer?.Value is { } initVal)
                    {
                        var origin = ResolveOperationDbSetOrigin(initVal, map);
                        if (origin is not null && MergeLocalOrigin(map, declarator.Symbol, origin.Value))
                        {
                            changed = true;
                        }
                    }
                    else if (op is ISimpleAssignmentOperation assignment &&
                             assignment.Target is ILocalReferenceOperation targetLocal)
                    {
                        var origin = ResolveOperationDbSetOrigin(assignment.Value, map);
                        if (origin is not null && MergeLocalOrigin(map, targetLocal.Local, origin.Value))
                        {
                            changed = true;
                        }
                    }
                }
            }
        }

        return map;
    }

    private static bool MergeLocalOrigin(
        Dictionary<ILocalSymbol, (string Name, ITypeSymbol EntityType, bool IsScoped)> map,
        ILocalSymbol local,
        (string Name, ITypeSymbol EntityType, bool IsScoped) incoming)
    {
        if (!map.TryGetValue(local, out var existing))
        {
            map[local] = incoming;
            return true;
        }

        if (!existing.IsScoped && incoming.IsScoped)
        {
            map[local] = (existing.Name, existing.EntityType, true);
            return true;
        }

        return false;
    }

    private static (string Name, ITypeSymbol EntityType, bool IsScoped)? FindSourceStoreScopedDbSet(
        IInvocationOperation terminalInvocation,
        Dictionary<ILocalSymbol, (string Name, ITypeSymbol EntityType, bool IsScoped)> localOrigins)
    {
        return ResolveOperationDbSetOrigin(GetQueryReceiver(terminalInvocation), localOrigins);
    }

    private static (string Name, ITypeSymbol EntityType, bool IsScoped)? ResolveOperationDbSetOrigin(
        IOperation? operation,
        Dictionary<ILocalSymbol, (string Name, ITypeSymbol EntityType, bool IsScoped)> localOrigins)
    {
        var current = operation;
        var visitedLocals = new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default);
        var sawStoreScopeOnChain = false;

        while (current is not null)
        {
            current = AnalyzerUtilities.UnwrapConversions(current);

            // `db.Invoices`
            if (current is IPropertyReferenceOperation propRef &&
                TryGetStoreScopedEntityType(propRef.Type, propRef.Property.Name, out var propertyEntityType))
            {
                return (propRef.Property.Name, propertyEntityType, sawStoreScopeOnChain);
            }

            // `db.Set<Invoice>()`
            if (current is IInvocationOperation { TargetMethod.Name: "Set" } setInvocation &&
                TryGetStoreScopedEntityType(setInvocation.Type, dbSetName: null, out var setEntityType))
            {
                return ($"Set<{setEntityType.Name}>()", setEntityType, sawStoreScopeOnChain);
            }

            if (current is ILocalReferenceOperation localRef)
            {
                if (visitedLocals.Add(localRef.Local) &&
                    localOrigins.TryGetValue(localRef.Local, out var mappedDbSet))
                {
                    return (mappedDbSet.Name, mappedDbSet.EntityType, mappedDbSet.IsScoped || sawStoreScopeOnChain);
                }

                break;
            }

            if (current is IInvocationOperation chained)
            {
                var methodName = (chained.TargetMethod.ReducedFrom ?? chained.TargetMethod).Name;
                if (QueryChainStoreScopeMethods.Contains(methodName) ||
                    InvocationHasStoreFilterPredicate(chained))
                {
                    sawStoreScopeOnChain = true;
                }

                current = GetQueryReceiver(chained);
                continue;
            }

            break;
        }

        return null;
    }

    private static bool TryGetStoreScopedEntityType(ITypeSymbol? type, string? dbSetName, out ITypeSymbol entityType)
    {
        entityType = null!;
        if (!IsDbSetType(type) ||
            type is not INamedTypeSymbol { TypeArguments.Length: 1 } dbSet)
        {
            return false;
        }

        entityType = dbSet.TypeArguments[0];
        return HasStoreIdProperty(entityType) ||
               (dbSetName is not null && StoreScopedDbSetNames.Contains(dbSetName));
    }

    private static bool HasStoreIdProperty(ITypeSymbol entityType)
    {
        for (var current = entityType; current is not null; current = current.BaseType)
        {
            if (current.GetMembers("StoreId").Any(member => member is IPropertySymbol))
            {
                return true;
            }
        }

        return false;
    }

    private static IOperation? GetQueryReceiver(IInvocationOperation invocation)
    {
        if (invocation.Instance is not null)
        {
            return invocation.Instance;
        }

        return invocation.Arguments.Length > 0 ? invocation.Arguments[0].Value : null;
    }

    private static bool IsDbSetType(ITypeSymbol? type)
        => type is INamedTypeSymbol named && named.Name == "DbSet";

    private static bool IsListQueryMethodName(string methodName)
    {
        foreach (var prefix in ListQueryMethodPrefixes)
        {
            if (methodName.StartsWith(prefix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TypeInjectsStoreContext(INamedTypeSymbol type)
    {
        foreach (var ctor in type.InstanceConstructors)
        {
            if (ctor.Parameters.Any(p => p.Type.Name is "IStoreContext" or "StoreContext"))
            {
                return true;
            }
        }

        return false;
    }
}
