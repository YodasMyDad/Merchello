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
public sealed class NoMultipleExecuteWithContextOnSameScopeAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics
        => [DiagnosticDescriptors.NoMultipleExecuteWithContextOnSameScope];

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

        var invocationsByScope = new Dictionary<ISymbol, List<IInvocationOperation>>(SymbolEqualityComparer.Default);
        var declarationOperations = new Dictionary<ISymbol, IOperation>(SymbolEqualityComparer.Default);

        foreach (var root in context.OperationBlocks)
        {
            CollectScopeOperations(root, invocationsByScope, declarationOperations);
        }

        foreach (var kvp in invocationsByScope)
        {
            var scopeSymbol = kvp.Key;
            var invocations = kvp.Value;
            declarationOperations.TryGetValue(scopeSymbol, out var declOp);

            // Check for ExecuteWithContextAsync inside a loop when the scope was declared outside the loop
            var reported = new HashSet<IInvocationOperation>();
            foreach (var invocation in invocations)
            {
                if (IsInsideLoopOutsideDeclaration(invocation, declOp))
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        DiagnosticDescriptors.NoMultipleExecuteWithContextOnSameScope,
                        invocation.Syntax.GetLocation(),
                        scopeSymbol.Name));
                    reported.Add(invocation);
                }
            }

            if (invocations.Count < 2)
            {
                continue;
            }

            // Sort by source position so the second and subsequent non-mutually-exclusive calls are reported
            invocations.Sort((a, b) => a.Syntax.SpanStart.CompareTo(b.Syntax.SpanStart));

            var seen = new List<IInvocationOperation>();
            foreach (var invocation in invocations)
            {
                if (reported.Contains(invocation))
                {
                    seen.Add(invocation);
                    continue;
                }

                var hasNonExclusivePrior = false;
                foreach (var prior in seen)
                {
                    if (!AreMutuallyExclusive(prior, invocation))
                    {
                        hasNonExclusivePrior = true;
                        break;
                    }
                }

                if (hasNonExclusivePrior)
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        DiagnosticDescriptors.NoMultipleExecuteWithContextOnSameScope,
                        invocation.Syntax.GetLocation(),
                        scopeSymbol.Name));
                    reported.Add(invocation);
                }

                seen.Add(invocation);
            }
        }
    }

    private static void CollectScopeOperations(
        IOperation root,
        Dictionary<ISymbol, List<IInvocationOperation>> invocationsByScope,
        Dictionary<ISymbol, IOperation> declarationOperations)
    {
        foreach (var operation in root.DescendantsAndSelf())
        {
            if (operation is IVariableDeclaratorOperation declarator &&
                IsEfCoreScopeType(declarator.Symbol.Type))
            {
                declarationOperations[declarator.Symbol] = declarator;
            }
            else if (operation is IInvocationOperation invocation &&
                     IsExecuteWithContextInvocation(invocation))
            {
                var scopeSymbol = GetReceiverLocalOrParameter(invocation);
                if (scopeSymbol is null)
                {
                    continue;
                }

                if (!invocationsByScope.TryGetValue(scopeSymbol, out var list))
                {
                    list = [];
                    invocationsByScope[scopeSymbol] = list;
                }

                list.Add(invocation);
            }
        }
    }

    private static bool IsExecuteWithContextInvocation(IInvocationOperation invocation)
    {
        var method = invocation.TargetMethod.ReducedFrom ?? invocation.TargetMethod;
        if (method.Name is not ("ExecuteWithContextAsync" or "ExecuteWithContext" or "ExecuteWriteWithContextAsync"))
        {
            return false;
        }

        if (method.IsExtensionMethod && method.Parameters.Length > 0)
        {
            return IsEfCoreScopeType(method.Parameters[0].Type);
        }

        var instanceType = invocation.Instance?.Type ?? method.ContainingType;
        return IsEfCoreScopeType(instanceType);
    }

    private static ISymbol? GetReceiverLocalOrParameter(IInvocationOperation invocation)
    {
        IOperation? rawReceiver = invocation.Instance;
        if (rawReceiver is null)
        {
            var method = invocation.TargetMethod.ReducedFrom ?? invocation.TargetMethod;
            if (method.IsExtensionMethod && invocation.Arguments.Length > 0)
            {
                rawReceiver = invocation.Arguments[0].Value;
            }
        }

        if (rawReceiver is null)
        {
            return null;
        }

        var receiver = AnalyzerUtilities.UnwrapConversions(rawReceiver);
        return receiver switch
        {
            ILocalReferenceOperation localRef => localRef.Local,
            IParameterReferenceOperation paramRef => paramRef.Parameter,
            _ => null
        };
    }

    private static bool IsInsideLoopOutsideDeclaration(IInvocationOperation invocation, IOperation? declaration)
    {
        for (var current = invocation.Parent; current is not null; current = current.Parent)
        {
            if (current is ILoopOperation loop)
            {
                if (declaration is null || !IsDescendantOf(declaration, loop))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsDescendantOf(IOperation candidate, IOperation ancestor)
    {
        for (var current = candidate; current is not null; current = current.Parent)
        {
            if (ReferenceEquals(current, ancestor))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool AreMutuallyExclusive(IOperation first, IOperation second)
    {
        var firstAncestors = new HashSet<IOperation>();
        for (var current = first; current is not null; current = current.Parent)
        {
            firstAncestors.Add(current);
        }

        IOperation? commonAncestor = null;
        for (var current = second; current is not null; current = current.Parent)
        {
            if (firstAncestors.Contains(current))
            {
                commonAncestor = current;
                break;
            }
        }

        if (commonAncestor is IConditionalOperation conditional)
        {
            var firstInTrue = conditional.WhenTrue is not null && IsDescendantOf(first, conditional.WhenTrue);
            var secondInTrue = conditional.WhenTrue is not null && IsDescendantOf(second, conditional.WhenTrue);
            var firstInFalse = conditional.WhenFalse is not null && IsDescendantOf(first, conditional.WhenFalse);
            var secondInFalse = conditional.WhenFalse is not null && IsDescendantOf(second, conditional.WhenFalse);

            return (firstInTrue && secondInFalse) || (firstInFalse && secondInTrue);
        }

        if (commonAncestor is ISwitchOperation switchOp)
        {
            ISwitchCaseOperation? firstCase = null;
            ISwitchCaseOperation? secondCase = null;
            foreach (var switchCase in switchOp.Cases)
            {
                if (IsDescendantOf(first, switchCase))
                {
                    firstCase = switchCase;
                }

                if (IsDescendantOf(second, switchCase))
                {
                    secondCase = switchCase;
                }
            }

            return firstCase is not null && secondCase is not null && !ReferenceEquals(firstCase, secondCase);
        }

        // Check early-exit pattern: `if (cond) { await scope.ExecuteWithContextAsync(...); return; }`
        // followed sequentially by `await scope.ExecuteWithContextAsync(...);`
        if (commonAncestor is IBlockOperation commonBlock)
        {
            return IsEarlyExitExclusiveInBlock(first, second, commonBlock)
                || IsEarlyExitExclusiveInBlock(second, first, commonBlock);
        }

        return false;
    }

    private static bool IsEarlyExitExclusiveInBlock(IOperation earlier, IOperation later, IBlockOperation commonBlock)
    {
        var earlierStmtIndex = -1;
        var laterStmtIndex = -1;
        for (var i = 0; i < commonBlock.Operations.Length; i++)
        {
            var stmt = commonBlock.Operations[i];
            if (IsDescendantOf(earlier, stmt))
            {
                earlierStmtIndex = i;
            }

            if (IsDescendantOf(later, stmt))
            {
                laterStmtIndex = i;
            }
        }

        if (earlierStmtIndex < 0 || laterStmtIndex <= earlierStmtIndex)
        {
            return false;
        }

        // Walk from `earlier` up to `commonBlock.Operations[earlierStmtIndex]`.
        // If `earlier` lies inside a conditional branch that always terminates (return/throw/break/continue),
        // then execution cannot reach `later` after running `earlier`.
        var earlierRootStmt = commonBlock.Operations[earlierStmtIndex];
        for (var current = earlier.Parent; current is not null && !ReferenceEquals(current, commonBlock); current = current.Parent)
        {
            if (current is IConditionalOperation cond)
            {
                if (cond.WhenTrue is not null && IsDescendantOf(earlier, cond.WhenTrue) && AlwaysTerminates(cond.WhenTrue))
                {
                    return true;
                }

                if (cond.WhenFalse is not null && IsDescendantOf(earlier, cond.WhenFalse) && AlwaysTerminates(cond.WhenFalse))
                {
                    return true;
                }
            }

            if (ReferenceEquals(current, earlierRootStmt))
            {
                break;
            }
        }

        return false;
    }

    private static bool AlwaysTerminates(IOperation operation)
    {
        if (operation is IReturnOperation or IThrowOperation or IBranchOperation)
        {
            return true;
        }

        if (operation is IBlockOperation block)
        {
            foreach (var stmt in block.Operations)
            {
                if (AlwaysTerminates(stmt))
                {
                    return true;
                }
            }

            return false;
        }

        if (operation is IConditionalOperation cond)
        {
            return cond.WhenTrue is not null && cond.WhenFalse is not null
                && AlwaysTerminates(cond.WhenTrue) && AlwaysTerminates(cond.WhenFalse);
        }

        return false;
    }

    internal static bool IsEfCoreScopeType(ITypeSymbol? type)
    {
        if (type is null)
        {
            return false;
        }

        if (IsScopeTypeName(type.Name))
        {
            return true;
        }

        if (type is INamedTypeSymbol named)
        {
            foreach (var iface in named.AllInterfaces)
            {
                if (IsScopeTypeName(iface.Name))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsScopeTypeName(string name)
        => name is "IEfCoreScope" or "IEFCoreScope" or "EFCoreScope";
}
