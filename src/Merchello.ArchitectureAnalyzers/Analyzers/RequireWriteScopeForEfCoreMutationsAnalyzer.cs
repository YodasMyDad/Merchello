using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Merchello.ArchitectureAnalyzers.Diagnostics;
using Merchello.ArchitectureAnalyzers.Utilities;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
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

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics
        => [DiagnosticDescriptors.RequireWriteScopeForEfCoreMutations];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterOperationAction(AnalyzeInvocation, OperationKind.Invocation);
    }

    private static void AnalyzeInvocation(OperationAnalysisContext context)
    {
        if (AnalyzerUtilities.IsTestAssembly(context.Compilation))
        {
            return;
        }

        if (context.ContainingSymbol.ContainingType?.Name == "MerchelloEfCoreScopeExtensions")
        {
            return;
        }

        if (context.Operation is not IInvocationOperation invocation)
        {
            return;
        }

        var targetMethod = invocation.TargetMethod.ReducedFrom ?? invocation.TargetMethod;
        if (targetMethod.Name is not ("ExecuteWithContextAsync" or "ExecuteWithContext"))
        {
            return;
        }

        var scopeType = invocation.Instance?.Type ?? targetMethod.ContainingType;
        if (!NoMultipleExecuteWithContextOnSameScopeAnalyzer.IsEfCoreScopeType(scopeType))
        {
            return;
        }

        var semanticModel = invocation.SemanticModel;
        var callbackBody = TryResolveCallbackBody(invocation, semanticModel, context.CancellationToken);
        if (callbackBody is null)
        {
            return;
        }

        var containingType = context.ContainingSymbol.ContainingType;
        var mutations = new List<IInvocationOperation>();
        var ensureCalls = new List<IInvocationOperation>();
        var dbReads = new List<IInvocationOperation>();

        CollectBodyOperations(
            callbackBody,
            containingType,
            semanticModel,
            mutations,
            ensureCalls,
            dbReads,
            context.CancellationToken);

        if (mutations.Count == 0)
        {
            return;
        }

        if (IsProperlyPromotedBeforeAllReadsAndMutations(mutations, ensureCalls, dbReads))
        {
            return;
        }

        var displayName = context.ContainingSymbol is IMethodSymbol methodSymbol && methodSymbol.ContainingType is not null
            ? $"{methodSymbol.ContainingType.Name}.{methodSymbol.Name}"
            : context.ContainingSymbol.Name;

        context.ReportDiagnostic(Diagnostic.Create(
            DiagnosticDescriptors.RequireWriteScopeForEfCoreMutations,
            invocation.Syntax.GetLocation(),
            displayName));
    }

    private static IOperation? TryResolveCallbackBody(
        IInvocationOperation invocation,
        SemanticModel? semanticModel,
        System.Threading.CancellationToken cancellationToken)
    {
        foreach (var argument in invocation.Arguments)
        {
            var value = AnalyzerUtilities.UnwrapConversions(argument.Value);
            if (value is IDelegateCreationOperation delegateCreation)
            {
                value = AnalyzerUtilities.UnwrapConversions(delegateCreation.Target);
            }

            if (value is IAnonymousFunctionOperation lambda)
            {
                return lambda.Body;
            }

            if (value is IMethodReferenceOperation methodRef)
            {
                return TryGetMethodBodyOperation(methodRef.Method, semanticModel, cancellationToken);
            }
        }

        return null;
    }

    private static void CollectBodyOperations(
        IOperation rootBody,
        INamedTypeSymbol? containingType,
        SemanticModel? semanticModel,
        List<IInvocationOperation> mutations,
        List<IInvocationOperation> ensureCalls,
        List<IInvocationOperation> dbReads,
        System.Threading.CancellationToken cancellationToken)
    {
        var visitedHelpers = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);

        foreach (var operation in rootBody.DescendantsAndSelf())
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

            // Follow local functions and private/internal helpers on the same type that receive a DbContext
            var target = inv.TargetMethod.ReducedFrom ?? inv.TargetMethod;
            if (IsInspectableHelperCall(inv, target, containingType))
            {
                var (helperMutates, helperReads, helperEnsuresFirst) = InspectHelperMethod(
                    target,
                    containingType,
                    semanticModel,
                    visitedHelpers,
                    cancellationToken);

                if (helperEnsuresFirst)
                {
                    ensureCalls.Add(inv);
                }

                if (helperMutates)
                {
                    mutations.Add(inv);
                }
                else if (helperReads)
                {
                    dbReads.Add(inv);
                }
            }
        }
    }

    private static (bool Mutates, bool Reads, bool EnsuresFirst) InspectHelperMethod(
        IMethodSymbol helperMethod,
        INamedTypeSymbol? containingType,
        SemanticModel? semanticModel,
        HashSet<IMethodSymbol> visitedHelpers,
        System.Threading.CancellationToken cancellationToken)
    {
        var original = helperMethod.OriginalDefinition;
        if (!visitedHelpers.Add(original))
        {
            return (false, false, false);
        }

        var helperBody = TryGetMethodBodyOperation(original, semanticModel, cancellationToken);
        if (helperBody is null)
        {
            return (false, false, false);
        }

        var helperMutations = new List<IInvocationOperation>();
        var helperEnsures = new List<IInvocationOperation>();
        var helperReads = new List<IInvocationOperation>();

        foreach (var operation in helperBody.DescendantsAndSelf())
        {
            if (operation is not IInvocationOperation inv)
            {
                continue;
            }

            if (IsEnsureSqliteWriteLockInvocation(inv))
            {
                helperEnsures.Add(inv);
                continue;
            }

            if (IsDirectMutationInvocation(inv))
            {
                helperMutations.Add(inv);
                continue;
            }

            if (IsDbReadInvocation(inv))
            {
                helperReads.Add(inv);
                continue;
            }

            var nestedTarget = inv.TargetMethod.ReducedFrom ?? inv.TargetMethod;
            if (IsInspectableHelperCall(inv, nestedTarget, containingType))
            {
                var nested = InspectHelperMethod(
                    nestedTarget,
                    containingType,
                    semanticModel,
                    visitedHelpers,
                    cancellationToken);
                if (nested.EnsuresFirst)
                {
                    helperEnsures.Add(inv);
                }

                if (nested.Mutates)
                {
                    helperMutations.Add(inv);
                }
                else if (nested.Reads)
                {
                    helperReads.Add(inv);
                }
            }
        }

        var ensuresFirst = helperEnsures.Count > 0 &&
                           IsProperlyPromotedBeforeAllReadsAndMutations(
                               helperMutations.Count > 0 ? helperMutations : helperEnsures,
                               helperEnsures,
                               helperReads);

        return (helperMutations.Count > 0, helperReads.Count > 0, ensuresFirst);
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
                    // Helper method that itself promotes before its own reads and mutations.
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
        // Walk from `earlier` up to the nearest enclosing block. Every control-flow branch/loop
        // that encloses `earlier` must also enclose `later`, otherwise `earlier` might be skipped
        // on a path that reaches `later`.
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

        // If we cannot inspect a string argument (for example a dynamic SQL variable), inspect whether
        // any non-DbFacade/non-CancellationToken argument exists and treat non-PRAGMA/SELECT ExecuteSql* conservatively.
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

        // Check receiver type for DbSet / IQueryable / DbContext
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
        INamedTypeSymbol? containingType)
    {
        if (target.MethodKind == MethodKind.LocalFunction)
        {
            return true;
        }

        if (containingType is null ||
            !SymbolEqualityComparer.Default.Equals(target.ContainingType, containingType))
        {
            return false;
        }

        return invocation.Arguments.Any(a => IsDbContextType(a.Value.Type));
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

    private static IOperation? TryGetMethodBodyOperation(
        IMethodSymbol method,
        SemanticModel? semanticModel,
        System.Threading.CancellationToken cancellationToken)
    {
        if (semanticModel is null)
        {
            return null;
        }

        foreach (var syntaxRef in method.DeclaringSyntaxReferences)
        {
            if (syntaxRef.SyntaxTree != semanticModel.SyntaxTree)
            {
                continue;
            }

            var syntax = syntaxRef.GetSyntax(cancellationToken);
            var op = semanticModel.GetOperation(syntax, cancellationToken);
            if (op is not null)
            {
                return op;
            }
        }

        return null;
    }
}
