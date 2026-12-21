using System;
using System.Collections.Concurrent;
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
public sealed class RequireWriteScopeForEfCoreMutationsAnalyzer : DiagnosticAnalyzer
{
    private static readonly ImmutableHashSet<string> DirectMutationMethods = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "SaveChangesAsync",
        "SaveChangesAsyncLogged",
        "SaveChanges",
        "ExecuteUpdateAsync",
        "ExecuteUpdate",
        "ExecuteDeleteAsync",
        "ExecuteDelete");

    private static readonly ImmutableHashSet<string> RawSqlMutationMethods = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "ExecuteSqlRawAsync",
        "ExecuteSqlRaw",
        "ExecuteSqlInterpolatedAsync",
        "ExecuteSqlInterpolated",
        "ExecuteSqlAsync",
        "ExecuteSql");

    private static readonly ImmutableHashSet<string> DbReadTerminalMethods = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "FirstOrDefaultAsync",
        "FirstAsync",
        "SingleOrDefaultAsync",
        "SingleAsync",
        "LastOrDefaultAsync",
        "LastAsync",
        "ToListAsync",
        "ToArrayAsync",
        "ToDictionaryAsync",
        "ToHashSetAsync",
        "AnyAsync",
        "AllAsync",
        "CountAsync",
        "LongCountAsync",
        "FindAsync",
        "Find",
        "SumAsync",
        "AverageAsync",
        "MinAsync",
        "MaxAsync",
        "LoadAsync",
        "Load",
        "SqlQuery",
        "SqlQueryRaw",
        "FromSql",
        "FromSqlRaw",
        "FromSqlInterpolated",
        "FirstOrDefault",
        "First",
        "SingleOrDefault",
        "Single",
        "ToList",
        "ToArray",
        "ToDictionary",
        "Any",
        "All",
        "Count",
        "LongCount",
        "AsAsyncEnumerable");

    private sealed class MethodDbSummary
    {
        public bool DirectMutates { get; set; }
        public bool DirectReads { get; set; }
        public bool DirectEnsuresFirst { get; set; }
        public List<IMethodSymbol> CalledDbHelpers { get; } = [];
    }

    private sealed class ExecuteSiteRecord(
        Location location,
        string displayName,
        IInvocationOperation invocation,
        IOperation? inlineBody,
        IMethodSymbol? methodRefTarget)
    {
        public Location Location { get; } = location;
        public string DisplayName { get; } = displayName;
        public IInvocationOperation Invocation { get; } = invocation;
        public IOperation? InlineBody { get; } = inlineBody;
        public IMethodSymbol? MethodRefTarget { get; } = methodRefTarget;
    }

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics
        => [DiagnosticDescriptors.RequireWriteScopeForEfCoreMutations];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(OnCompilationStart);
    }

    private static void OnCompilationStart(CompilationStartAnalysisContext context)
    {
        if (AnalyzerUtilities.IsTestAssembly(context.Compilation))
        {
            return;
        }

        var compilationAssembly = context.Compilation.Assembly;
        var methodSummaries = new ConcurrentDictionary<IMethodSymbol, MethodDbSummary>(SymbolEqualityComparer.Default);
        var executeSites = new ConcurrentBag<ExecuteSiteRecord>();

        context.RegisterOperationBlockAction(blockContext =>
        {
            if (blockContext.OwningSymbol is not IMethodSymbol owningMethod)
            {
                return;
            }

            var originalOwning = owningMethod.OriginalDefinition;

            // Summarize any method (or local function) in this compilation that receives a DbContext so cross-file,
            // partial-class, and static/extension helper methods are resolved without Compilation.GetSemanticModel().
            if (owningMethod.Parameters.Any(p => IsDbContextType(p.Type)))
            {
                var summary = BuildBodySummary(blockContext.OperationBlocks, compilationAssembly);
                methodSummaries[originalOwning] = summary;
            }

            foreach (var root in blockContext.OperationBlocks)
            {
                foreach (var op in root.DescendantsAndSelf())
                {
                    if (op is ILocalFunctionOperation { Body: { } localBody } localFn)
                    {
                        var localSummary = BuildBodySummary([localBody], compilationAssembly);
                        if (localFn.Symbol.OriginalDefinition is IMethodSymbol localOriginal)
                        {
                            methodSummaries[localOriginal] = localSummary;
                        }
                    }
                    else if (op is IInvocationOperation invocation &&
                             owningMethod.ContainingType?.Name != "MerchelloEfCoreScopeExtensions" &&
                             IsEfCoreExecuteWithContextInvocation(invocation))
                    {
                        var (inlineBody, methodRefTarget) = TryResolveCallbackTarget(invocation);
                        if (inlineBody is null && methodRefTarget is null)
                        {
                            continue;
                        }

                        var displayName = owningMethod.ContainingType is not null
                            ? $"{owningMethod.ContainingType.Name}.{owningMethod.Name}"
                            : owningMethod.Name;

                        executeSites.Add(new ExecuteSiteRecord(
                            invocation.Syntax.GetLocation(),
                            displayName,
                            invocation,
                            inlineBody,
                            methodRefTarget?.OriginalDefinition));
                    }
                }
            }
        });

        context.RegisterCompilationEndAction(endContext =>
        {
            var resolvedCache = new Dictionary<IMethodSymbol, (bool Mutates, bool Reads, bool EnsuresFirst)>(SymbolEqualityComparer.Default);

            foreach (var site in executeSites)
            {
                if (site.MethodRefTarget is not null)
                {
                    var effects = ResolveMethodEffects(site.MethodRefTarget, methodSummaries, resolvedCache, []);
                    if (effects.Mutates && !effects.EnsuresFirst)
                    {
                        endContext.ReportDiagnostic(Diagnostic.Create(
                            DiagnosticDescriptors.RequireWriteScopeForEfCoreMutations,
                            site.Location,
                            site.DisplayName));
                    }

                    continue;
                }

                if (site.InlineBody is null)
                {
                    continue;
                }

                var mutations = new List<IInvocationOperation>();
                var ensureCalls = new List<IInvocationOperation>();
                var dbReads = new List<IInvocationOperation>();

                foreach (var operation in site.InlineBody.DescendantsAndSelf())
                {
                    if (operation is not IInvocationOperation inv)
                    {
                        continue;
                    }

                    if (IsEnsureSqliteWriteLockInvocation(inv))
                    {
                        ensureCalls.Add(inv);
                        continue;
                    }

                    if (IsDirectMutationInvocation(inv))
                    {
                        mutations.Add(inv);
                        continue;
                    }

                    if (IsDbReadInvocation(inv))
                    {
                        dbReads.Add(inv);
                        continue;
                    }

                    var target = (inv.TargetMethod.ReducedFrom ?? inv.TargetMethod).OriginalDefinition;
                    if (IsInspectableHelperCall(inv, target, compilationAssembly))
                    {
                        var helperEffects = ResolveMethodEffects(target, methodSummaries, resolvedCache, []);
                        if (helperEffects.EnsuresFirst)
                        {
                            ensureCalls.Add(inv);
                        }

                        if (helperEffects.Mutates)
                        {
                            mutations.Add(inv);
                        }
                        else if (helperEffects.Reads)
                        {
                            dbReads.Add(inv);
                        }
                    }
                }

                if (mutations.Count == 0)
                {
                    continue;
                }

                if (IsProperlyPromotedBeforeAllReadsAndMutations(mutations, ensureCalls, dbReads))
                {
                    continue;
                }

                endContext.ReportDiagnostic(Diagnostic.Create(
                    DiagnosticDescriptors.RequireWriteScopeForEfCoreMutations,
                    site.Location,
                    site.DisplayName));
            }
        });
    }

    private static (bool Mutates, bool Reads, bool EnsuresFirst) ResolveMethodEffects(
        IMethodSymbol method,
        ConcurrentDictionary<IMethodSymbol, MethodDbSummary> summaries,
        Dictionary<IMethodSymbol, (bool Mutates, bool Reads, bool EnsuresFirst)> cache,
        HashSet<IMethodSymbol> activeStack)
    {
        if (cache.TryGetValue(method, out var cached))
        {
            return cached;
        }

        if (!summaries.TryGetValue(method, out var summary) || !activeStack.Add(method))
        {
            return (false, false, false);
        }

        var mutates = summary.DirectMutates;
        var reads = summary.DirectReads;
        var ensuresFirst = summary.DirectEnsuresFirst;

        foreach (var callee in summary.CalledDbHelpers)
        {
            var sub = ResolveMethodEffects(callee, summaries, cache, activeStack);
            mutates |= sub.Mutates;
            reads |= sub.Reads;
            if (!summary.DirectReads && !summary.DirectMutates && sub.EnsuresFirst)
            {
                ensuresFirst = true;
            }
        }

        activeStack.Remove(method);
        var result = (mutates, reads, ensuresFirst);
        cache[method] = result;
        return result;
    }

    private static MethodDbSummary BuildBodySummary(IEnumerable<IOperation> roots, IAssemblySymbol compilationAssembly)
    {
        var summary = new MethodDbSummary();
        var mutations = new List<IInvocationOperation>();
        var ensureCalls = new List<IInvocationOperation>();
        var dbReads = new List<IInvocationOperation>();

        foreach (var root in roots)
        {
            foreach (var operation in root.DescendantsAndSelf())
            {
                if (operation is not IInvocationOperation inv)
                {
                    continue;
                }

                if (IsEnsureSqliteWriteLockInvocation(inv))
                {
                    ensureCalls.Add(inv);
                    continue;
                }

                if (IsDirectMutationInvocation(inv))
                {
                    mutations.Add(inv);
                    continue;
                }

                if (IsDbReadInvocation(inv))
                {
                    dbReads.Add(inv);
                    continue;
                }

                var target = (inv.TargetMethod.ReducedFrom ?? inv.TargetMethod).OriginalDefinition;
                if (IsInspectableHelperCall(inv, target, compilationAssembly))
                {
                    summary.CalledDbHelpers.Add(target);
                }
            }
        }

        summary.DirectMutates = mutations.Count > 0;
        summary.DirectReads = dbReads.Count > 0;
        summary.DirectEnsuresFirst = ensureCalls.Count > 0 &&
                                     IsProperlyPromotedBeforeAllReadsAndMutations(
                                         mutations.Count > 0 ? mutations : ensureCalls,
                                         ensureCalls,
                                         dbReads);
        return summary;
    }

    private static bool IsEfCoreExecuteWithContextInvocation(IInvocationOperation invocation)
    {
        var targetMethod = invocation.TargetMethod.ReducedFrom ?? invocation.TargetMethod;
        if (targetMethod.Name is not ("ExecuteWithContextAsync" or "ExecuteWithContext"))
        {
            return false;
        }

        var scopeType = invocation.Instance?.Type ?? targetMethod.ContainingType;
        return NoMultipleExecuteWithContextOnSameScopeAnalyzer.IsEfCoreScopeType(scopeType);
    }

    private static (IOperation? InlineBody, IMethodSymbol? MethodRef) TryResolveCallbackTarget(IInvocationOperation invocation)
    {
        foreach (var argument in invocation.Arguments)
        {
            var resolved = TryResolveDelegateOperation(argument.Value, invocation);
            if (resolved.InlineBody is not null || resolved.MethodRef is not null)
            {
                return resolved;
            }
        }

        return (null, null);
    }

    private static (IOperation? InlineBody, IMethodSymbol? MethodRef) TryResolveDelegateOperation(
        IOperation rawValue,
        IOperation contextOp)
    {
        var value = AnalyzerUtilities.UnwrapConversions(rawValue);
        if (value is IDelegateCreationOperation delegateCreation)
        {
            value = AnalyzerUtilities.UnwrapConversions(delegateCreation.Target);
        }

        if (value is IAnonymousFunctionOperation lambda)
        {
            return (lambda.Body, null);
        }

        if (value is IMethodReferenceOperation methodRef)
        {
            return (null, methodRef.Method);
        }

        if (value is ILocalReferenceOperation localRef)
        {
            var root = contextOp;
            while (root.Parent is not null)
            {
                root = root.Parent;
            }

            foreach (var op in root.Descendants())
            {
                if (op is IVariableDeclaratorOperation { Initializer.Value: { } initVal } declarator &&
                    SymbolEqualityComparer.Default.Equals(declarator.Symbol, localRef.Local))
                {
                    var found = TryResolveDelegateOperation(initVal, contextOp);
                    if (found.InlineBody is not null || found.MethodRef is not null)
                    {
                        return found;
                    }
                }
                else if (op is ISimpleAssignmentOperation { Target: ILocalReferenceOperation targetLocal } assignment &&
                         SymbolEqualityComparer.Default.Equals(targetLocal.Local, localRef.Local))
                {
                    var found = TryResolveDelegateOperation(assignment.Value, contextOp);
                    if (found.InlineBody is not null || found.MethodRef is not null)
                    {
                        return found;
                    }
                }
            }
        }

        return (null, null);
    }

    private static bool IsProperlyPromotedBeforeAllReadsAndMutations(
        List<IInvocationOperation> mutations,
        List<IInvocationOperation> ensureCalls,
        List<IInvocationOperation> dbReads)
    {
        if (ensureCalls.Count == 0)
        {
            return false;
        }

        foreach (var mutation in mutations)
        {
            var covered = false;
            foreach (var ensure in ensureCalls)
            {
                if (ReferenceEquals(ensure, mutation))
                {
                    if (!HasPriorNonExclusiveDbOperation(ensure, dbReads, mutations))
                    {
                        covered = true;
                        break;
                    }

                    continue;
                }

                if (ensure.Syntax.SpanStart > mutation.Syntax.SpanStart)
                {
                    continue;
                }

                if (NoMultipleExecuteWithContextOnSameScopeAnalyzer.AreMutuallyExclusive(ensure, mutation))
                {
                    continue;
                }

                if (!DominatesInSameOrEnclosingBlock(ensure, mutation))
                {
                    continue;
                }

                if (HasPriorNonExclusiveDbOperation(ensure, dbReads, mutations))
                {
                    continue;
                }

                covered = true;
                break;
            }

            if (!covered)
            {
                return false;
            }
        }

        return true;
    }

    private static bool HasPriorNonExclusiveDbOperation(
        IInvocationOperation ensure,
        List<IInvocationOperation> dbReads,
        List<IInvocationOperation> mutations)
    {
        var ensurePos = ensure.Syntax.SpanStart;
        foreach (var read in dbReads)
        {
            if (read.Syntax.SpanStart < ensurePos &&
                !NoMultipleExecuteWithContextOnSameScopeAnalyzer.AreMutuallyExclusive(read, ensure))
            {
                return true;
            }
        }

        foreach (var mutation in mutations)
        {
            if (!ReferenceEquals(mutation, ensure) &&
                mutation.Syntax.SpanStart < ensurePos &&
                !NoMultipleExecuteWithContextOnSameScopeAnalyzer.AreMutuallyExclusive(mutation, ensure))
            {
                return true;
            }
        }

        return false;
    }

    private static bool DominatesInSameOrEnclosingBlock(IOperation earlier, IOperation later)
    {
        var laterAncestors = new HashSet<IOperation>();
        for (var current = later; current is not null; current = current.Parent)
        {
            laterAncestors.Add(current);
        }

        for (var current = earlier.Parent; current is not null; current = current.Parent)
        {
            if (laterAncestors.Contains(current))
            {
                return true;
            }

            if (current is IConditionalOperation or ISwitchOperation or ILoopOperation or ICatchClauseOperation)
            {
                return false;
            }
        }

        return false;
    }

    private static bool IsEnsureSqliteWriteLockInvocation(IInvocationOperation invocation)
    {
        var method = invocation.TargetMethod.ReducedFrom ?? invocation.TargetMethod;
        return method.Name == "EnsureSqliteWriteLockAsync";
    }

    private static bool IsDirectMutationInvocation(IInvocationOperation invocation)
    {
        var method = invocation.TargetMethod.ReducedFrom ?? invocation.TargetMethod;
        if (DirectMutationMethods.Contains(method.Name))
        {
            return true;
        }

        if (RawSqlMutationMethods.Contains(method.Name))
        {
            return IsMutatingRawSqlInvocation(invocation);
        }

        return false;
    }

    private static bool IsMutatingRawSqlInvocation(IInvocationOperation invocation)
    {
        foreach (var arg in invocation.Arguments)
        {
            var sqlText = TryExtractSqlText(arg.Value);
            if (sqlText is null)
            {
                continue;
            }

            if (ContainsSqlDmlKeyword(sqlText))
            {
                return true;
            }

            var trimmed = sqlText.TrimStart();
            if (trimmed.StartsWith("PRAGMA", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return invocation.Arguments.Any(a =>
            a.Parameter?.Type.SpecialType == SpecialType.System_String ||
            a.Parameter?.Type.Name == "FormattableString");
    }

    private static string? TryExtractSqlText(IOperation operation)
    {
        var unwrapped = AnalyzerUtilities.UnwrapConversions(operation);
        if (unwrapped.ConstantValue.HasValue && unwrapped.ConstantValue.Value is string constantSql)
        {
            return constantSql;
        }

        if (unwrapped is IInterpolatedStringOperation interpolated)
        {
            return string.Concat(interpolated.Parts
                .OfType<IInterpolatedStringTextOperation>()
                .Select(p => p.Text.ConstantValue.Value as string ?? string.Empty));
        }

        if (unwrapped is IBinaryOperation { OperatorKind: BinaryOperatorKind.Add } concat)
        {
            var left = TryExtractSqlText(concat.LeftOperand);
            var right = TryExtractSqlText(concat.RightOperand);
            if (left is not null || right is not null)
            {
                return (left ?? string.Empty) + (right ?? string.Empty);
            }
        }

        return null;
    }

    private static bool ContainsSqlDmlKeyword(string sql)
        => ContainsKeyword(sql, "INSERT") ||
           ContainsKeyword(sql, "UPDATE") ||
           ContainsKeyword(sql, "DELETE");

    private static bool ContainsKeyword(string sql, string keyword)
    {
        var index = 0;
        while ((index = sql.IndexOf(keyword, index, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            var beforeOk = index == 0 || !char.IsLetterOrDigit(sql[index - 1]);
            var end = index + keyword.Length;
            var afterOk = end >= sql.Length || !char.IsLetterOrDigit(sql[end]);
            if (beforeOk && afterOk)
            {
                return true;
            }

            index = end;
        }

        return false;
    }

    private static bool IsDbReadInvocation(IInvocationOperation invocation)
    {
        var method = invocation.TargetMethod.ReducedFrom ?? invocation.TargetMethod;
        if (!DbReadTerminalMethods.Contains(method.Name))
        {
            return false;
        }

        var containingNs = method.ContainingNamespace?.ToDisplayString() ?? string.Empty;
        if (containingNs == "Microsoft.EntityFrameworkCore")
        {
            return true;
        }

        var receiverType = invocation.Instance?.Type;
        if (receiverType is null && method.IsExtensionMethod && invocation.Arguments.Length > 0)
        {
            receiverType = invocation.Arguments[0].Value.Type;
        }

        return IsDbContextOrQueryableType(receiverType);
    }

    private static bool IsDbContextOrQueryableType(ITypeSymbol? type)
    {
        if (type is null)
        {
            return false;
        }

        if (type.Name is "DbSet" or "IQueryable" or "IOrderedQueryable" or "DbContext" or "MerchelloDbContext")
        {
            return true;
        }

        for (var current = type.BaseType; current is not null; current = current.BaseType)
        {
            if (current.Name is "DbContext" or "DbSet")
            {
                return true;
            }
        }

        foreach (var iface in type.AllInterfaces)
        {
            if (iface.Name is "IQueryable" or "IOrderedQueryable")
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsInspectableHelperCall(
        IInvocationOperation invocation,
        IMethodSymbol target,
        IAssemblySymbol compilationAssembly)
    {
        if (target.MethodKind == MethodKind.LocalFunction)
        {
            return true;
        }

        if (!SymbolEqualityComparer.Default.Equals(target.ContainingAssembly, compilationAssembly))
        {
            return false;
        }

        return invocation.Arguments.Any(a => IsDbContextType(a.Value.Type)) ||
               (invocation.Instance is not null && IsDbContextType(invocation.Instance.Type));
    }

    private static bool IsDbContextType(ITypeSymbol? type)
    {
        if (type is null)
        {
            return false;
        }

        if (type.Name is "DbContext" or "MerchelloDbContext")
        {
            return true;
        }

        for (var current = type.BaseType; current is not null; current = current.BaseType)
        {
            if (current.Name == "DbContext")
            {
                return true;
            }
        }

        return false;
    }
}
