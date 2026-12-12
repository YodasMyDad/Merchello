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
    // cover entities scoped through a parent (e.g. Payments via Invoice) that carry no StoreId of their own.
    private static readonly ImmutableHashSet<string> StoreScopedDbSetNames = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "Invoices",
        "Orders",
        "Payments",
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
        "List"
    ];

    private static readonly ImmutableHashSet<string> StoreScopeHelpers = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "ApplyStoreScope",
        "MatchesStoreScope",
        "ApplyStoreScopeFilter",
        "HasStoreAccess",
        "GetScopeFilter");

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

        // Only check store-aware public list/query methods on services/controllers that inject IStoreContext
        if (owningMethod.DeclaredAccessibility != Accessibility.Public ||
            !IsListQueryMethodName(owningMethod.Name) ||
            !TypeInjectsStoreContext(containingType))
        {
            return;
        }

        // The method is store-scoped when it calls a store-scope helper. Otherwise each query must be filtered on the
        // StoreId of the entity it reads: an unrelated `request.StoreId == null` elsewhere does not scope `db.Invoices`
        // (and reading StoreId inside a DTO Select projection never counts as a filter).
        var storeFilteredTypes = new List<ITypeSymbol>();
        foreach (var root in context.OperationBlocks)
        {
            foreach (var op in root.DescendantsAndSelf())
            {
                if (op is IInvocationOperation inv && StoreScopeHelpers.Contains(inv.TargetMethod.Name))
                {
                    return;
                }

                if (op is IPropertyReferenceOperation { Property.Name: "StoreId" } propRef &&
                    IsUsedAsStoreFilter(propRef))
                {
                    storeFilteredTypes.Add(propRef.Instance?.Type ?? propRef.Property.ContainingType);
                }
            }
        }

        // Track local IQueryable variables originating from store-scoped DbSets across multi-line query builds
        var localDbSetOrigins = BuildLocalDbSetOriginMap(context.OperationBlocks);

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
                if (origin is null ||
                    storeFilteredTypes.Any(filtered => AnalyzerUtilities.InheritsFromOrEquals(origin.Value.EntityType, filtered)))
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

    private static Dictionary<ILocalSymbol, (string Name, ITypeSymbol EntityType)> BuildLocalDbSetOriginMap(ImmutableArray<IOperation> roots)
    {
        var map = new Dictionary<ILocalSymbol, (string Name, ITypeSymbol EntityType)>(SymbolEqualityComparer.Default);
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
                        declarator.Initializer?.Value is { } initVal &&
                        !map.ContainsKey(declarator.Symbol))
                    {
                        var origin = ResolveOperationDbSetOrigin(initVal, map);
                        if (origin is not null)
                        {
                            map[declarator.Symbol] = origin.Value;
                            changed = true;
                        }
                    }
                    else if (op is ISimpleAssignmentOperation assignment &&
                             assignment.Target is ILocalReferenceOperation targetLocal &&
                             !map.ContainsKey(targetLocal.Local))
                    {
                        var origin = ResolveOperationDbSetOrigin(assignment.Value, map);
                        if (origin is not null)
                        {
                            map[targetLocal.Local] = origin.Value;
                            changed = true;
                        }
                    }
                }
            }
        }

        return map;
    }

    private static (string Name, ITypeSymbol EntityType)? FindSourceStoreScopedDbSet(
        IInvocationOperation terminalInvocation,
        Dictionary<ILocalSymbol, (string Name, ITypeSymbol EntityType)> localOrigins)
    {
        return ResolveOperationDbSetOrigin(GetQueryReceiver(terminalInvocation), localOrigins);
    }

    private static (string Name, ITypeSymbol EntityType)? ResolveOperationDbSetOrigin(
        IOperation? operation,
        Dictionary<ILocalSymbol, (string Name, ITypeSymbol EntityType)> localOrigins)
    {
        var current = operation;
        var visitedLocals = new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default);

        while (current is not null)
        {
            current = AnalyzerUtilities.UnwrapConversions(current);

            // `db.Invoices`
            if (current is IPropertyReferenceOperation propRef &&
                TryGetStoreScopedEntityType(propRef.Type, propRef.Property.Name, out var propertyEntityType))
            {
                return (propRef.Property.Name, propertyEntityType);
            }

            // `db.Set<Invoice>()`
            if (current is IInvocationOperation { TargetMethod.Name: "Set" } setInvocation &&
                TryGetStoreScopedEntityType(setInvocation.Type, dbSetName: null, out var setEntityType))
            {
                return ($"Set<{setEntityType.Name}>()", setEntityType);
            }

            if (current is ILocalReferenceOperation localRef)
            {
                if (visitedLocals.Add(localRef.Local) &&
                    localOrigins.TryGetValue(localRef.Local, out var mappedDbSet))
                {
                    return mappedDbSet;
                }

                break;
            }

            if (current is IInvocationOperation chained)
            {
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
