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
public sealed class NoTaskWhenAllOverDbTouchingServicesAnalyzer : DiagnosticAnalyzer
{
    private static readonly ImmutableHashSet<string> NonDbMerchelloServiceNames = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "ICurrencyService",
        "CurrencyService",
        "ICacheService",
        "CacheService",
        "IRateLimitService",
        "RateLimitService",
        "IRichTextRenderer",
        "RichTextRenderer",
        "ISlugHelper",
        "ICustomLineItemFileService",
        "CustomLineItemFileService",
        "IMediaService",
        "ILocalizationService",
        "IWebhookDispatcher",
        "WebhookDispatcher");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics
        => [DiagnosticDescriptors.NoTaskWhenAllOverDbTouchingServices];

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

        if (context.OwningSymbol is not IMethodSymbol method)
        {
            return;
        }

        // Map task-holding locals (e.g. `var t1 = _invoiceService.GetInvoiceAsync(...)` or `var tasks = items.Select(...)`)
        // to the DB-touching call description if any.
        var dbTaskLocals = new Dictionary<ILocalSymbol, string>(SymbolEqualityComparer.Default);
        var whenAllCalls = new List<IInvocationOperation>();
        var startedDbTasks = new List<(ILocalSymbol Local, IVariableDeclaratorOperation Declarator)>();
        var dbInvocations = new List<IInvocationOperation>();

        foreach (var block in context.OperationBlocks)
        {
            foreach (var op in block.DescendantsAndSelf())
            {
                if (op is IInvocationOperation dbInvocation &&
                    IsDbTouchingInvocation(dbInvocation) &&
                    !IsInsideIsolatedWrapper(dbInvocation))
                {
                    dbInvocations.Add(dbInvocation);
                }

                if (op is IVariableDeclaratorOperation declarator &&
                    declarator.Initializer?.Value is { } initVal)
                {
                    var dbCall = FindDirectDbTouchingInvocationName(initVal, dbTaskLocals);
                    if (dbCall is not null)
                    {
                        dbTaskLocals[declarator.Symbol] = dbCall;
                    }

                    // `var t1 = invoiceService.GetInvoiceAsync(1);` starts a DB task that runs until it is awaited.
                    if (AnalyzerUtilities.UnwrapConversions(initVal) is IInvocationOperation started &&
                        IsDbTouchingInvocation(started) &&
                        !IsInsideIsolatedWrapper(started))
                    {
                        startedDbTasks.Add((declarator.Symbol, declarator));
                    }
                }
                else if (op is ISimpleAssignmentOperation assignment &&
                         assignment.Target is ILocalReferenceOperation targetLocal)
                {
                    var dbCall = FindDirectDbTouchingInvocationName(assignment.Value, dbTaskLocals);
                    if (dbCall is not null)
                    {
                        dbTaskLocals[targetLocal.Local] = dbCall;
                    }
                }
                else if (op is IInvocationOperation addInvocation &&
                         addInvocation.TargetMethod.Name == "Add" &&
                         addInvocation.Instance is ILocalReferenceOperation listLocal &&
                         addInvocation.Arguments.Length == 1)
                {
                    var dbCall = FindDirectDbTouchingInvocationName(addInvocation.Arguments[0].Value, dbTaskLocals);
                    if (dbCall is not null)
                    {
                        dbTaskLocals[listLocal.Local] = dbCall;
                    }
                }
                else if (op is IInvocationOperation invocation && IsFanOutInvocation(invocation))
                {
                    whenAllCalls.Add(invocation);
                }
            }
        }

        var methodName = $"{method.ContainingType?.Name}.{method.Name}";
        var reported = new HashSet<IOperation>();
        foreach (var whenAll in whenAllCalls)
        {
            foreach (var arg in whenAll.Arguments)
            {
                var dbCall = FindDirectDbTouchingInvocationName(arg.Value, dbTaskLocals);
                if (dbCall is not null)
                {
                    reported.Add(whenAll);
                    context.ReportDiagnostic(Diagnostic.Create(
                        DiagnosticDescriptors.NoTaskWhenAllOverDbTouchingServices,
                        whenAll.Syntax.GetLocation(),
                        methodName,
                        dbCall));
                    break;
                }
            }
        }

        ReportInterleavedDbTasks(context, methodName, startedDbTasks, dbInvocations, reported);
    }

    /// <summary>
    /// `var t1 = A(); var t2 = B(); await t1;` runs A and B concurrently on the same ambient EFCoreScope just like
    /// `Task.WhenAll`: report every DB-touching call that starts while an earlier DB task is still un-awaited.
    /// Tasks handed to a fan-out call are reported there instead.
    /// </summary>
    private static void ReportInterleavedDbTasks(
        OperationBlockAnalysisContext context,
        string methodName,
        List<(ILocalSymbol Local, IVariableDeclaratorOperation Declarator)> startedDbTasks,
        List<IInvocationOperation> dbInvocations,
        HashSet<IOperation> reported)
    {
        if (startedDbTasks.Count == 0 || dbInvocations.Count < 2)
        {
            return;
        }

        foreach (var (local, declarator) in startedDbTasks)
        {
            var pendingFrom = declarator.Syntax.Span.End;
            var pendingUntil = int.MaxValue;
            var handedToFanOut = false;

            foreach (var root in context.OperationBlocks)
            {
                foreach (var op in root.Descendants())
                {
                    if (op is not ILocalReferenceOperation reference ||
                        !SymbolEqualityComparer.Default.Equals(reference.Local, local) ||
                        reference.Syntax.SpanStart < pendingFrom)
                    {
                        continue;
                    }

                    var consumer = FindTaskConsumer(reference);
                    if (consumer is IInvocationOperation fanOut && IsFanOutInvocation(fanOut))
                    {
                        handedToFanOut = true;
                    }

                    if (consumer is not null && reference.Syntax.SpanStart < pendingUntil)
                    {
                        pendingUntil = reference.Syntax.SpanStart;
                    }
                }
            }

            if (handedToFanOut)
            {
                continue;
            }

            foreach (var dbInvocation in dbInvocations)
            {
                var start = dbInvocation.Syntax.SpanStart;
                if (start < pendingFrom || start >= pendingUntil || !reported.Add(dbInvocation))
                {
                    continue;
                }

                context.ReportDiagnostic(Diagnostic.Create(
                    DiagnosticDescriptors.NoTaskWhenAllOverDbTouchingServices,
                    dbInvocation.Syntax.GetLocation(),
                    methodName,
                    $"{dbInvocation.TargetMethod.ContainingType?.Name}.{dbInvocation.TargetMethod.Name}"));
            }
        }
    }

    // The operation that waits for (or hands off) a started task held in a local: `await t1`, `t1.Result`,
    // `t1.Wait()`, `t1.GetAwaiter()`, `return t1;`, or a fan-out call taking it.
    private static IOperation? FindTaskConsumer(ILocalReferenceOperation reference)
    {
        var current = reference.Parent;
        while (current is IConversionOperation or IParenthesizedOperation or IArgumentOperation or
               IArrayInitializerOperation or IArrayCreationOperation or ICollectionExpressionOperation)
        {
            current = current.Parent;
        }

        return current switch
        {
            IAwaitOperation => current,
            IReturnOperation => current,
            IPropertyReferenceOperation { Property.Name: "Result" } => current,
            IInvocationOperation { TargetMethod.Name: "Wait" or "GetAwaiter" or "ConfigureAwait", Instance: { } waitedTask }
                when ReferenceEquals(AnalyzerUtilities.UnwrapConversions(waitedTask), reference) => current,
            IInvocationOperation fanOut when IsFanOutInvocation(fanOut) => current,
            _ => null
        };
    }

    private static bool IsFanOutInvocation(IInvocationOperation invocation)
    {
        var containingType = invocation.TargetMethod.ContainingType?.ToDisplayString();
        return containingType switch
        {
            "System.Threading.Tasks.Task" => invocation.TargetMethod.Name is "WhenAll" or "WhenAny" or "WaitAll" or "WaitAny",
            "System.Threading.Tasks.Parallel" => true,
            _ => false
        };
    }

    private static string? FindDirectDbTouchingInvocationName(
        IOperation operation,
        Dictionary<ILocalSymbol, string> dbTaskLocals)
    {
        var unwrapped = AnalyzerUtilities.UnwrapConversions(operation);

        if (unwrapped is ILocalReferenceOperation localRef &&
            dbTaskLocals.TryGetValue(localRef.Local, out var localDbCall))
        {
            return localDbCall;
        }

        // Skip explicitly isolated Task.Run / RunIsolatedAsync wrappers
        if (unwrapped is IInvocationOperation outerInvocation)
        {
            if (IsExplicitlyIsolatedInvocation(outerInvocation))
            {
                return null;
            }

            if (IsDbTouchingInvocation(outerInvocation))
            {
                return $"{outerInvocation.TargetMethod.ContainingType?.Name}.{outerInvocation.TargetMethod.Name}";
            }

            // Follow LINQ `Select(x => ...)` / `ToList()` / `ToArray()`, and a bare `Task.Run(() => ...)` that is not
            // isolated: without SuppressFlow the ambient EFCoreScope flows into the worker.
            if (outerInvocation.TargetMethod.Name is "Select" or "ToList" or "ToArray" or "AsEnumerable" ||
                IsTaskRun(outerInvocation))
            {
                foreach (var arg in outerInvocation.Arguments)
                {
                    var found = FindDirectDbTouchingInvocationName(arg.Value, dbTaskLocals);
                    if (found is not null)
                    {
                        return found;
                    }
                }

                if (outerInvocation.Instance is not null)
                {
                    return FindDirectDbTouchingInvocationName(outerInvocation.Instance, dbTaskLocals);
                }
            }

            return null;
        }

        if (unwrapped is IArrayCreationOperation arrayCreation && arrayCreation.Initializer is not null)
        {
            foreach (var element in arrayCreation.Initializer.ElementValues)
            {
                var found = FindDirectDbTouchingInvocationName(element, dbTaskLocals);
                if (found is not null)
                {
                    return found;
                }
            }

            return null;
        }

        if (unwrapped is ICollectionExpressionOperation collectionExpr)
        {
            foreach (var element in collectionExpr.Elements)
            {
                var found = FindDirectDbTouchingInvocationName(element, dbTaskLocals);
                if (found is not null)
                {
                    return found;
                }
            }

            return null;
        }

        if (unwrapped is IDelegateCreationOperation delegateCreation)
        {
            return FindDirectDbTouchingInvocationName(delegateCreation.Target, dbTaskLocals);
        }

        if (unwrapped is IAnonymousFunctionOperation lambda)
        {
            // Check inside LINQ Select lambda (skipping nested Task.Run / RunIsolatedAsync)
            foreach (var child in lambda.Body.Operations)
            {
                var found = FindDbTouchingInLambdaSubtree(child);
                if (found is not null)
                {
                    return found;
                }
            }

            return null;
        }

        return null;
    }

    private static string? FindDbTouchingInLambdaSubtree(IOperation op)
    {
        if (op is IInvocationOperation inv)
        {
            if (IsExplicitlyIsolatedInvocation(inv))
            {
                return null;
            }

            if (IsDbTouchingInvocation(inv))
            {
                return $"{inv.TargetMethod.ContainingType?.Name}.{inv.TargetMethod.Name}";
            }
        }

        foreach (var child in op.ChildOperations)
        {
            var found = FindDbTouchingInLambdaSubtree(child);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private static bool IsExplicitlyIsolatedInvocation(IInvocationOperation invocation)
    {
        if (invocation.TargetMethod.Name == "RunIsolatedAsync")
        {
            return true;
        }

        // Task.Run only isolates the worker from the ambient (AsyncLocal) EFCoreScope when ExecutionContext flow
        // is suppressed around it, or when it already runs inside a RunIsolatedAsync delegate.
        return IsTaskRun(invocation) && IsInsideIsolatedWrapper(invocation);
    }

    private static bool IsTaskRun(IInvocationOperation invocation)
        => invocation.TargetMethod.Name == "Run" &&
           invocation.TargetMethod.ContainingType?.ToDisplayString() == "System.Threading.Tasks.Task";

    /// <summary>
    /// True when <paramref name="operation"/> is lexically inside <c>using (ExecutionContext.SuppressFlow()) { ... }</c>,
    /// after a <c>using var</c>/<c>AsyncFlowControl</c> local from <c>ExecutionContext.SuppressFlow()</c> in an
    /// enclosing block (and not undone before it), or inside a <c>RunIsolatedAsync</c> delegate.
    /// </summary>
    private static bool IsInsideIsolatedWrapper(IOperation operation)
    {
        var child = operation;
        for (var current = operation.Parent; current is not null; child = current, current = current.Parent)
        {
            switch (current)
            {
                case IUsingOperation usingOperation
                    when ReferenceEquals(usingOperation.Body, child) && ContainsSuppressFlowCall(usingOperation.Resources):
                    return true;
                case IBlockOperation block when BlockSuppressesFlowBefore(block, child):
                    return true;
                case IAnonymousFunctionOperation lambda
                    when AnalyzerUtilities.FindEnclosingArgument(lambda)?.Parent is IInvocationOperation
                    {
                        TargetMethod.Name: "RunIsolatedAsync"
                    }:
                    return true;
            }
        }

        return false;
    }

    private static bool BlockSuppressesFlowBefore(IBlockOperation block, IOperation statement)
    {
        var index = block.Operations.IndexOf(statement);
        for (var i = 0; i < index; i++)
        {
            switch (block.Operations[i])
            {
                case IUsingDeclarationOperation usingDeclaration when ContainsSuppressFlowCall(usingDeclaration.DeclarationGroup):
                    return true;
                case IVariableDeclarationGroupOperation declarationGroup:
                    foreach (var declarator in declarationGroup.Declarations.SelectMany(d => d.Declarators))
                    {
                        if (declarator.Initializer?.Value is { } value &&
                            IsSuppressFlowCall(value) &&
                            !IsFlowRestoredBetween(block, declarator.Symbol, i + 1, index))
                        {
                            return true;
                        }
                    }

                    break;
            }
        }

        return false;
    }

    // `afc.Undo()` / `afc.Dispose()` in a statement between the SuppressFlow local and the dispatch restores flow.
    private static bool IsFlowRestoredBetween(IBlockOperation block, ILocalSymbol flowControl, int fromIndex, int toIndex)
    {
        for (var i = fromIndex; i < toIndex; i++)
        {
            foreach (var op in block.Operations[i].DescendantsAndSelf())
            {
                if (op is IInvocationOperation { TargetMethod.Name: "Undo" or "Dispose", Instance: ILocalReferenceOperation local } &&
                    SymbolEqualityComparer.Default.Equals(local.Local, flowControl))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool ContainsSuppressFlowCall(IOperation operation)
        => operation.DescendantsAndSelf().Any(IsSuppressFlowCall);

    private static bool IsSuppressFlowCall(IOperation operation)
        => AnalyzerUtilities.UnwrapConversions(operation) is IInvocationOperation
           {
               TargetMethod.Name: "SuppressFlow"
           } invocation &&
           invocation.TargetMethod.ContainingType?.ToDisplayString() == "System.Threading.ExecutionContext";

    private static bool IsDbTouchingInvocation(IInvocationOperation invocation)
    {
        if (invocation.Type is null || !AnalyzerUtilities.IsTaskLike(invocation.Type))
        {
            return false;
        }

        var containingType = invocation.TargetMethod.ContainingType;
        if (containingType is null)
        {
            return false;
        }

        var typeName = containingType.Name;
        var ns = containingType.ContainingNamespace?.ToDisplayString() ?? string.Empty;

        // Direct EF Core scope / DbContext / EntityFrameworkQueryableExtensions async calls
        if (typeName is "IEfCoreScope" or "IEFCoreScope" or "IEFCoreScopeProvider" or "MerchelloDbContext" or "DbContext" or "EntityFrameworkQueryableExtensions")
        {
            return true;
        }

        if (invocation.TargetMethod.Name is "ExecuteWithContextAsync" or "ExecuteWriteWithContextAsync")
        {
            return true;
        }

        // Merchello data-access services, provider managers, engines, resolvers, evaluators, processors, and strategies
        // (excluding known non-DB helpers/caches/HTTP dispatchers and test assemblies)
        if (ns.StartsWith("Merchello.", StringComparison.Ordinal) &&
            !ns.StartsWith("Merchello.Tests.", StringComparison.Ordinal) &&
            (typeName.EndsWith("Service", StringComparison.Ordinal) ||
             typeName.EndsWith("ProviderManager", StringComparison.Ordinal) ||
             typeName.EndsWith("Engine", StringComparison.Ordinal) ||
             typeName.EndsWith("Resolver", StringComparison.Ordinal) ||
             typeName.EndsWith("Evaluator", StringComparison.Ordinal) ||
             typeName.EndsWith("Processor", StringComparison.Ordinal) ||
             typeName.EndsWith("Strategy", StringComparison.Ordinal)) &&
            !NonDbMerchelloServiceNames.Contains(typeName))
        {
            return true;
        }

        return false;
    }
}
