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

/// <summary>
/// A query that can hand rows of a store to its caller must be narrowed to a store. It applies to every method of a
/// Core service and of every class that takes an <c>IStoreContext</c>, whatever its name and visibility, and to every
/// entity that a store owns (see <see cref="EntityModel"/>).
/// <para>
/// What it does not check: a query on a key (<c>x.Id == id</c>). There the caller decides whether the key may be used,
/// which is the job of <c>MatchesStoreScope</c> in the controller. A public method with the name of a list query
/// (<c>Query*</c>, <c>GetAll*</c>) gets no exception at all: it needs a store filter. Mark a method that must read every
/// store with <c>[CrossStoreQuery("reason")]</c>. An empty reason does not count.
/// </para>
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class RequireStoreIdQueryFilterOrScopeAnalyzer : DiagnosticAnalyzer
{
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
        "FirstAsync",
        "FirstOrDefaultAsync",
        "SingleAsync",
        "SingleOrDefaultAsync",
        "LastAsync",
        "LastOrDefaultAsync",
        "SumAsync",
        "AverageAsync",
        "MinAsync",
        "MaxAsync",
        "AnyAsync",
        "AllAsync");

    private static readonly ImmutableHashSet<string> AggregateMethods = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "CountAsync",
        "LongCountAsync",
        "SumAsync",
        "AverageAsync",
        "MinAsync",
        "MaxAsync");

    private static readonly ImmutableHashSet<string> QueryChainStoreScopeMethods = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "ApplyStoreScope",
        "ApplyStoreScopeFilter");

    // These names promise a list, so nothing but a store filter is good enough. The names only make the rule stricter.
    private static readonly string[] ListQueryMethodPrefixes = ["Query", "GetPaged", "GetAll", "Search", "List", "Fetch"];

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
        context.RegisterCompilationStartAction(start =>
        {
            if (!AnalyzerUtilities.IsTestAssembly(start.Compilation))
            {
                var entities = EntityModel.Create(start.Compilation);
                start.RegisterOperationBlockAction(block => AnalyzeOperationBlock(block, entities));
            }
        });
    }

    private static void AnalyzeOperationBlock(OperationBlockAnalysisContext context, EntityModel entities)
    {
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

        if (AnalyzerUtilities.HasAttributeWithReason(owningMethod, "CrossStoreQueryAttribute"))
        {
            return;
        }

        var returned = GetReturnedData(owningMethod);
        var isListQuery = owningMethod.DeclaredAccessibility == Accessibility.Public &&
                          ListQueryMethodPrefixes.Any(x => owningMethod.Name.StartsWith(x, StringComparison.Ordinal));
        var injectsStoreContext = TypeInjectsStoreContext(containingType);
        var isCoreDomainService = !injectsStoreContext && IsCoreDomainService(containingType);
        if (!injectsStoreContext && !isCoreDomainService)
        {
            return;
        }

        // Track local IQueryable variables originating from store-scoped DbSets across multi-line query builds.
        // Both ApplyStoreScope* AND explicit x.StoreId predicates are tracked strictly PER IQueryable chain so
        // scoping one query in a method never exempts an unrelated unscoped query on the same or another DbSet.
        var localDbSetOrigins = BuildLocalDbSetOriginMap(context.OperationBlocks, entities, acceptKeys: !isListQuery);

        // Track locals whose materialized results are immediately post-filtered in memory by StoreId / MatchesStoreScope.
        var postFilteredResultLocals = CollectPostFilteredResultLocals(context.OperationBlocks, acceptLoops: !isListQuery);

        foreach (var root in context.OperationBlocks)
        {
            foreach (var op in root.DescendantsAndSelf())
            {
                if (op is not IInvocationOperation invocation)
                {
                    continue;
                }

                var method = invocation.TargetMethod.ReducedFrom ?? invocation.TargetMethod;
                if (!TerminalQueryMethods.Contains(method.Name) ||
                    !isListQuery && (!CanLeak(returned, method.Name, invocation) || IsInUnrestrictedAllStoresBranch(invocation)))
                {
                    continue;
                }

                var origin = FindSourceStoreScopedDbSet(invocation, localDbSetOrigins, entities, acceptKeys: !isListQuery);
                if (origin is null || origin.Value.IsScoped)
                {
                    continue;
                }

                // For non-IStoreContext-injecting Core services, only flag entities that themselves carry StoreId
                // (avoids false positives on parent-ID-filtered child lookups in dedicated sub-services).
                if (isCoreDomainService && !EntityModel.HasStoreId(origin.Value.EntityType))
                {
                    continue;
                }

                // Check if the terminal invocation itself carries a StoreId predicate (e.g. AnyAsync(x => x.StoreId == ...))
                if (InvocationHasStoreFilterPredicate(invocation) || !isListQuery && HasIdentityPredicate(invocation))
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

    private static HashSet<ILocalSymbol> CollectPostFilteredResultLocals(ImmutableArray<IOperation> roots, bool acceptLoops)
    {
        var filtered = new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default);
        foreach (var root in roots)
        {
            foreach (var op in root.DescendantsAndSelf())
            {
                // foreach (var row in rows) { if (row.StoreId.MatchesStoreScope(scope)) ... }
                if (acceptLoops && op is IForEachLoopOperation loop &&
                    AnalyzerUtilities.UnwrapConversions(loop.Collection) is ILocalReferenceOperation rows &&
                    loop.Body.Descendants().OfType<IInvocationOperation>().Any(x => (x.TargetMethod.ReducedFrom ?? x.TargetMethod).Name == "MatchesStoreScope"))
                {
                    filtered.Add(rows.Local);
                }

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

    /// <summary><c>db.Payments.Join(scopedInvoices, ...)</c></summary>
    private static bool JoinsScopedQuery(
        IInvocationOperation invocation,
        Dictionary<ILocalSymbol, (string Name, ITypeSymbol EntityType, bool IsScoped)> localOrigins) =>
        (invocation.TargetMethod.ReducedFrom ?? invocation.TargetMethod).Name == "Join" &&
        invocation.Descendants().OfType<ILocalReferenceOperation>().Any(x => localOrigins.TryGetValue(x.Local, out var origin) && origin.IsScoped);

    /// <summary>
    /// True for a filter on a key: <c>x => x.Id == id</c>, <c>x => ids.Contains(x.InvoiceId)</c>. The caller already holds
    /// the key, so whether it may use that row is a question for the caller and not for this query.
    /// </summary>
    private static bool HasIdentityPredicate(IInvocationOperation invocation)
    {
        var method = invocation.TargetMethod.ReducedFrom ?? invocation.TargetMethod;
        return (method.Name == "Where" || TerminalQueryMethods.Contains(method.Name)) &&
               method.Parameters.Any(x => x.Name == "predicate") &&
               invocation.Arguments
                   .Where(x => x.Parameter?.Name == "predicate")
                   .SelectMany(x => x.Value.DescendantsAndSelf().OfType<IAnonymousFunctionOperation>().Take(1))
                   .Any(x => NarrowsToKey(GetLambdaResult(x), invocation));
    }

    /// <summary>Whether a condition can only be true for rows with a key the caller holds.</summary>
    private static bool NarrowsToKey(IOperation? condition, IOperation query)
    {
        switch (condition is null ? null : AnalyzerUtilities.UnwrapConversions(condition))
        {
            case IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.And } and:
                return NarrowsToKey(and.LeftOperand, query) || NarrowsToKey(and.RightOperand, query);

            // `customerId == null || x.CustomerId == customerId` gives every row when there is no key.
            case IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalOr or BinaryOperatorKind.Or } or:
                return NarrowsToKey(or.LeftOperand, query) && NarrowsToKey(or.RightOperand, query);

            case IBinaryOperation { OperatorKind: BinaryOperatorKind.Equals } equals:
                return IsKey(equals.LeftOperand) && ComesFromCaller(equals.RightOperand, query) ||
                       IsKey(equals.RightOperand) && ComesFromCaller(equals.LeftOperand, query);

            // `ids.Contains(x.Id)`. Text is not a set of keys: `x.Email.Contains(term)` is a search and can match every row.
            case IInvocationOperation { TargetMethod: { Name: "Contains", ContainingType.SpecialType: not SpecialType.System_String } } contains:
                return contains.Arguments.Any(x => IsKey(x.Value)) &&
                       (contains.Instance ?? contains.Arguments[0].Value) is { } keys && ComesFromCaller(keys, query);

            // `x.Orders.Any(o => o.InvoiceId == id)`
            case IInvocationOperation { TargetMethod.Name: "Any" } any:
                return any.Arguments.SelectMany(x => x.Value.DescendantsAndSelf().OfType<IAnonymousFunctionOperation>().Take(1))
                    .Any(x => NarrowsToKey(GetLambdaResult(x), query));

            default:
                return false;
        }
    }

    /// <summary>A value from outside the query. Null, a constant, <c>Guid.Empty</c> and another column of the row are not.</summary>
    private static bool ComesFromCaller(IOperation value, IOperation query)
    {
        value = AnalyzerUtilities.UnwrapConversions(value);
        return !value.ConstantValue.HasValue &&
               value is not (IDefaultValueOperation or IFieldReferenceOperation { Field.IsStatic: true }) &&
               !value.DescendantsAndSelf().OfType<IParameterReferenceOperation>().Any(x => IsParameterOfQuery(x.Parameter, query));
    }

    private static bool IsParameterOfQuery(IParameterSymbol parameter, IOperation query) =>
        query.Descendants().OfType<IAnonymousFunctionOperation>()
            .Any(x => x.Symbol.Parameters.Contains(parameter, SymbolEqualityComparer.Default));

    private static IOperation? GetLambdaResult(IAnonymousFunctionOperation lambda) =>
        lambda.Body.Operations.OfType<IReturnOperation>().FirstOrDefault()?.ReturnedValue;

    /// <summary>A column that points at one row, or at one person: an id, a key, a hash or an e-mail address.</summary>
    private static bool IsKey(IOperation operand)
    {
        operand = AnalyzerUtilities.UnwrapConversions(operand);
        while (operand is IInvocationOperation { TargetMethod.Name: "ToLower" or "ToUpper" or "Trim", Instance: { } text })
        {
            operand = AnalyzerUtilities.UnwrapConversions(text);
        }

        if (operand is IPropertyReferenceOperation { Property.Name: "Value", Instance: { } nullable })
        {
            operand = AnalyzerUtilities.UnwrapConversions(nullable);
        }

        return operand is IPropertyReferenceOperation { Property: { } property } &&
               (property.Name.EndsWith("Id", StringComparison.Ordinal) ||
                property.Name.EndsWith("Hash", StringComparison.Ordinal) ||
                property.Name.Contains("Key", StringComparison.Ordinal) ||
                property.Name.Contains("Email", StringComparison.Ordinal));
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

    private static Dictionary<ILocalSymbol, (string Name, ITypeSymbol EntityType, bool IsScoped)> BuildLocalDbSetOriginMap(
        ImmutableArray<IOperation> roots,
        EntityModel entities,
        bool acceptKeys)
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
                        var origin = ResolveOperationDbSetOrigin(initVal, map, entities, acceptKeys);
                        if (origin is not null && MergeLocalOrigin(map, declarator.Symbol, origin.Value))
                        {
                            changed = true;
                        }
                    }
                    else if (op is ISimpleAssignmentOperation assignment &&
                             assignment.Target is ILocalReferenceOperation targetLocal)
                    {
                        // `if (id.HasValue) { query = query.Where(x => x.Id == id); }` gives every row when there is no key.
                        var origin = ResolveOperationDbSetOrigin(assignment.Value, map, entities, acceptKeys && !IsConditional(assignment, targetLocal.Local));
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

    /// <summary>Whether the assignment is in a branch that the declaration of the local is not in.</summary>
    private static bool IsConditional(IOperation assignment, ILocalSymbol local)
    {
        for (var parent = assignment.Parent; parent is not null; parent = parent.Parent)
        {
            if (parent.Descendants().OfType<IVariableDeclaratorOperation>().Any(x => SymbolEqualityComparer.Default.Equals(x.Symbol, local)))
            {
                return false;
            }

            if (parent is IConditionalOperation or ISwitchCaseOperation)
            {
                return true;
            }
        }

        return false;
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
        Dictionary<ILocalSymbol, (string Name, ITypeSymbol EntityType, bool IsScoped)> localOrigins,
        EntityModel entities,
        bool acceptKeys)
    {
        return ResolveOperationDbSetOrigin(GetQueryReceiver(terminalInvocation), localOrigins, entities, acceptKeys);
    }

    private static (string Name, ITypeSymbol EntityType, bool IsScoped)? ResolveOperationDbSetOrigin(
        IOperation? operation,
        Dictionary<ILocalSymbol, (string Name, ITypeSymbol EntityType, bool IsScoped)> localOrigins,
        EntityModel entities,
        bool acceptKeys)
    {
        var current = operation;
        var visitedLocals = new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default);
        var sawStoreScopeOnChain = false;

        while (current is not null)
        {
            current = AnalyzerUtilities.UnwrapConversions(current);

            // `db.Invoices`
            if (current is IPropertyReferenceOperation propRef &&
                TryGetStoreScopedEntityType(propRef.Type, entities, out var propertyEntityType))
            {
                return (propRef.Property.Name, propertyEntityType, sawStoreScopeOnChain);
            }

            // `db.Set<Invoice>()`
            if (current is IInvocationOperation { TargetMethod.Name: "Set" } setInvocation &&
                TryGetStoreScopedEntityType(setInvocation.Type, entities, out var setEntityType))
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
                    InvocationHasStoreFilterPredicate(chained) ||
                    acceptKeys && (HasIdentityPredicate(chained) || JoinsScopedQuery(chained, localOrigins)))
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

    private static bool TryGetStoreScopedEntityType(ITypeSymbol? type, EntityModel entities, out ITypeSymbol entityType)
    {
        entityType = null!;
        if (type is not INamedTypeSymbol { Name: "DbSet", TypeArguments.Length: 1 } dbSet)
        {
            return false;
        }

        entityType = dbSet.TypeArguments[0];
        return EntityModel.HasStoreId(entityType) || entities.IsOwnedByStore(entityType);
    }

    private static IOperation? GetQueryReceiver(IInvocationOperation invocation)
    {
        if (invocation.Instance is not null)
        {
            return invocation.Instance;
        }

        return invocation.Arguments.Length > 0 ? invocation.Arguments[0].Value : null;
    }

    private enum ReturnedData { None, YesNo, Number, Rows }

    private static ReturnedData GetReturnedData(IMethodSymbol method)
    {
        var type = method.ReturnType;
        if (type is INamedTypeSymbol { Name: "Task" or "ValueTask" } task)
        {
            if (task.TypeArguments.Length == 0)
            {
                return ReturnedData.None;
            }

            type = task.TypeArguments[0];
        }

        if (type is INamedTypeSymbol { Name: "CrudResult", TypeArguments.Length: 1 } result)
        {
            type = result.TypeArguments[0];
        }

        return type switch
        {
            { SpecialType: SpecialType.System_Void } => ReturnedData.None,
            { SpecialType: SpecialType.System_Boolean } or { TypeKind: TypeKind.Enum } => ReturnedData.YesNo,
            { SpecialType: SpecialType.System_Int32 or SpecialType.System_Int64 or SpecialType.System_Decimal } => ReturnedData.Number,
            _ => ReturnedData.Rows
        };
    }

    /// <summary>
    /// Whether rows of another store can reach the caller. A maintenance method returns nothing, or how many rows it
    /// handled. A yes-or-no answer about specific rows (<c>AnyAsync(x => x.Slug == slug)</c>) shows none of them, but
    /// "is there any row at all" is a question about one store.
    /// </summary>
    private static bool CanLeak(ReturnedData returned, string terminalMethod, IInvocationOperation terminal) => terminalMethod switch
    {
        "AnyAsync" or "AllAsync" => returned != ReturnedData.None && !HasAnyPredicate(terminal),
        _ when AggregateMethods.Contains(terminalMethod) => returned is ReturnedData.Number or ReturnedData.Rows,
        _ => returned == ReturnedData.Rows
    };

    private static bool HasAnyPredicate(IInvocationOperation terminal) =>
        terminal.DescendantsAndSelf().Any(x => x is IAnonymousFunctionOperation);

    /// <summary><c>if (scope.IsUnrestrictedAllStores) { ... }</c></summary>
    private static bool IsInUnrestrictedAllStoresBranch(IOperation operation)
    {
        for (var (child, parent) = (operation, operation.Parent); parent is not null; (child, parent) = (parent, parent.Parent))
        {
            if (parent is IConditionalOperation conditional && child == conditional.WhenTrue && RequiresUnrestrictedScope(conditional.Condition))
            {
                return true;
            }
        }

        return false;
    }

    private static bool RequiresUnrestrictedScope(IOperation condition) => AnalyzerUtilities.UnwrapConversions(condition) switch
    {
        IPropertyReferenceOperation { Property.Name: "IsUnrestrictedAllStores" } => true,
        IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalAnd } and => RequiresUnrestrictedScope(and.LeftOperand) || RequiresUnrestrictedScope(and.RightOperand),
        // `filter == null || filter.Value.IsUnrestrictedAllStores`: without a store context there is no store to filter on.
        IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalOr } or => IsNoStoreContext(or.LeftOperand) && RequiresUnrestrictedScope(or.RightOperand),
        _ => false
    };

    private static bool IsNoStoreContext(IOperation condition) =>
        AnalyzerUtilities.UnwrapConversions(condition) is IBinaryOperation { OperatorKind: BinaryOperatorKind.Equals } equals &&
        AnalyzerUtilities.UnwrapConversions(equals.RightOperand).ConstantValue is { HasValue: true, Value: null } &&
        AnalyzerUtilities.UnwrapConversions(equals.LeftOperand).Type is INamedTypeSymbol type &&
        (type.Name is "IStoreContext" or "StoreScopeFilter" || type.TypeArguments.Any(x => x.Name == "StoreScopeFilter"));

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
