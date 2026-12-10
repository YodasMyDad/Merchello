using System.Collections.Immutable;
using Merchello.ArchitectureAnalyzers.Diagnostics;
using Merchello.ArchitectureAnalyzers.Utilities;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Merchello.ArchitectureAnalyzers.Analyzers;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class NoAwaitAfterEfCoreScopeCompleteAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics
        => [DiagnosticDescriptors.NoAwaitAfterEfCoreScopeComplete];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterOperationAction(AnalyzeBlock, OperationKind.Block);
        context.RegisterOperationAction(AnalyzeUsing, OperationKind.Using);
    }

    private static void AnalyzeBlock(OperationAnalysisContext context)
    {
        if (AnalyzerUtilities.IsTestAssembly(context.Compilation))
        {
            return;
        }

        if (context.Operation is not IBlockOperation block)
        {
            return;
        }

        var statements = block.Operations;
        for (var i = 0; i < statements.Length; i++)
        {
            IVariableDeclarationGroupOperation? declGroup = statements[i] switch
            {
                IUsingDeclarationOperation usingDecl => usingDecl.DeclarationGroup,
                IVariableDeclarationGroupOperation varDeclGroup => varDeclGroup,
                _ => null
            };

            if (declGroup is null)
            {
                continue;
            }

            foreach (var declaration in declGroup.Declarations)
            {
                foreach (var declarator in declaration.Declarators)
                {
                    if (!NoMultipleExecuteWithContextOnSameScopeAnalyzer.IsEfCoreScopeType(declarator.Symbol.Type))
                    {
                        continue;
                    }

                    AnalyzeScopeStatements(context, declarator.Symbol, statements, i + 1);
                }
            }
        }
    }

    private static void AnalyzeUsing(OperationAnalysisContext context)
    {
        if (AnalyzerUtilities.IsTestAssembly(context.Compilation))
        {
            return;
        }

        if (context.Operation is not IUsingOperation usingOp || usingOp.Body is not IBlockOperation bodyBlock)
        {
            return;
        }

        if (usingOp.Resources is not IVariableDeclarationGroupOperation declGroup)
        {
            return;
        }

        foreach (var declaration in declGroup.Declarations)
        {
            foreach (var declarator in declaration.Declarators)
            {
                if (!NoMultipleExecuteWithContextOnSameScopeAnalyzer.IsEfCoreScopeType(declarator.Symbol.Type))
                {
                    continue;
                }

                AnalyzeScopeStatements(context, declarator.Symbol, bodyBlock.Operations, 0);
            }
        }
    }

    private static void AnalyzeScopeStatements(
        OperationAnalysisContext context,
        ILocalSymbol scopeSymbol,
        ImmutableArray<IOperation> statements,
        int startIndex)
    {
        var completedAndContinuing = false;

        for (var i = startIndex; i < statements.Length; i++)
        {
            var statement = statements[i];

            if (!completedAndContinuing)
            {
                // If this statement is a try/finally, check whether try.Body completes the scope
                // and either try.Body itself or try.Finally awaits before scope.Dispose()!
                if (statement is ITryOperation tryOp)
                {
                    if (CheckTryOperationForInternalAwaitAfterComplete(context, scopeSymbol, tryOp))
                    {
                        return;
                    }

                    if (ContainsDisposeCallOnScope(tryOp, scopeSymbol))
                    {
                        return;
                    }
                }
                else if (ContainsDisposeCallOnScope(statement, scopeSymbol))
                {
                    return;
                }

                if (StatementCompletesScopeAndFallsThrough(statement, scopeSymbol))
                {
                    completedAndContinuing = true;
                }

                continue;
            }

            // If this statement disposes the scope synchronously before any await, stop tracking
            if (StatementDisposesScopeBeforeAnyAwait(statement, scopeSymbol))
            {
                return;
            }

            var firstAwait = FindFirstAwaitOutsideNestedFunctions(statement);
            if (firstAwait is not null)
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    DiagnosticDescriptors.NoAwaitAfterEfCoreScopeComplete,
                    firstAwait.Syntax.GetLocation(),
                    scopeSymbol.Name));
                return;
            }
        }
    }

    private static bool CheckTryOperationForInternalAwaitAfterComplete(
        OperationAnalysisContext context,
        ILocalSymbol scopeSymbol,
        ITryOperation tryOp)
    {
        if (tryOp.Body is null)
        {
            return false;
        }

        // First check sequential statements inside try.Body (e.g. `try { scope.Complete(); await ...; } finally { scope.Dispose(); }`)
        var completedInTryBody = false;
        foreach (var bodyStmt in tryOp.Body.Operations)
        {
            if (!completedInTryBody)
            {
                if (ContainsCompleteCallOnScope(bodyStmt, scopeSymbol))
                {
                    completedInTryBody = true;
                }

                continue;
            }

            if (StatementDisposesScopeBeforeAnyAwait(bodyStmt, scopeSymbol))
            {
                return false;
            }

            var bodyAwait = FindFirstAwaitOutsideNestedFunctions(bodyStmt);
            if (bodyAwait is not null)
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    DiagnosticDescriptors.NoAwaitAfterEfCoreScopeComplete,
                    bodyAwait.Syntax.GetLocation(),
                    scopeSymbol.Name));
                return true;
            }
        }

        // Next check try.Finally when try.Body completed the scope (even if try.Body returned!)
        if (completedInTryBody && tryOp.Finally is not null)
        {
            foreach (var finallyStmt in tryOp.Finally.Operations)
            {
                if (StatementDisposesScopeBeforeAnyAwait(finallyStmt, scopeSymbol))
                {
                    return false;
                }

                var finallyAwait = FindFirstAwaitOutsideNestedFunctions(finallyStmt);
                if (finallyAwait is not null)
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        DiagnosticDescriptors.NoAwaitAfterEfCoreScopeComplete,
                        finallyAwait.Syntax.GetLocation(),
                        scopeSymbol.Name));
                    return true;
                }
            }
        }

        return false;
    }

    private static bool StatementCompletesScopeAndFallsThrough(IOperation statement, ILocalSymbol scopeSymbol)
    {
        if (statement is IConditionalOperation conditional)
        {
            if (ContainsCompleteCallOnScope(conditional.Condition, scopeSymbol))
            {
                return true;
            }

            var trueCompletes = conditional.WhenTrue is not null &&
                                BranchCompletesScopeAndFallsThrough(conditional.WhenTrue, scopeSymbol);
            var falseCompletes = conditional.WhenFalse is not null &&
                                 BranchCompletesScopeAndFallsThrough(conditional.WhenFalse, scopeSymbol);
            return trueCompletes || falseCompletes;
        }

        if (statement is IBlockOperation nestedBlock)
        {
            return BranchCompletesScopeAndFallsThrough(nestedBlock, scopeSymbol);
        }

        if (statement is ITryOperation tryOp && tryOp.Body is not null)
        {
            return BranchCompletesScopeAndFallsThrough(tryOp.Body, scopeSymbol);
        }

        if (statement is IReturnOperation or IThrowOperation or IBranchOperation)
        {
            return false;
        }

        // Matches `scope.Complete();`, `_ = scope.Complete();`, `var ok = scope.Complete();`, etc.
        return ContainsCompleteCallOnScope(statement, scopeSymbol);
    }

    private static bool BranchCompletesScopeAndFallsThrough(IOperation branch, ILocalSymbol scopeSymbol)
    {
        if (branch is IBlockOperation block)
        {
            var sawComplete = false;
            foreach (var op in block.Operations)
            {
                if (op is IReturnOperation or IThrowOperation or IBranchOperation)
                {
                    return false;
                }

                if (StatementCompletesScopeAndFallsThrough(op, scopeSymbol))
                {
                    sawComplete = true;
                }
            }

            return sawComplete;
        }

        return StatementCompletesScopeAndFallsThrough(branch, scopeSymbol);
    }

    private static bool ContainsCompleteCallOnScope(IOperation root, ILocalSymbol scopeSymbol)
    {
        if (root is IAnonymousFunctionOperation or ILocalFunctionOperation)
        {
            return false;
        }

        if (root is IInvocationOperation invocation && IsCompleteCallOnScope(invocation, scopeSymbol))
        {
            return true;
        }

        foreach (var child in root.ChildOperations)
        {
            if (ContainsCompleteCallOnScope(child, scopeSymbol))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsDisposeCallOnScope(IOperation root, ILocalSymbol scopeSymbol)
    {
        if (root is IAnonymousFunctionOperation or ILocalFunctionOperation)
        {
            return false;
        }

        if (root is IInvocationOperation invocation && IsDisposeCallOnScope(invocation, scopeSymbol))
        {
            return true;
        }

        foreach (var child in root.ChildOperations)
        {
            if (ContainsDisposeCallOnScope(child, scopeSymbol))
            {
                return true;
            }
        }

        return false;
    }

    private static bool StatementDisposesScopeBeforeAnyAwait(IOperation statement, ILocalSymbol scopeSymbol)
    {
        if (!ContainsDisposeCallOnScope(statement, scopeSymbol))
        {
            return false;
        }

        return FindFirstAwaitOutsideNestedFunctions(statement) is null;
    }

    private static bool IsCompleteCallOnScope(IInvocationOperation invocation, ILocalSymbol scopeSymbol)
    {
        if (invocation.TargetMethod.Name != "Complete" || invocation.Instance is null)
        {
            return false;
        }

        var receiver = AnalyzerUtilities.UnwrapConversions(invocation.Instance);
        return receiver is ILocalReferenceOperation localRef &&
               SymbolEqualityComparer.Default.Equals(localRef.Local, scopeSymbol);
    }

    private static bool IsDisposeCallOnScope(IInvocationOperation invocation, ILocalSymbol scopeSymbol)
    {
        if (invocation.TargetMethod.Name is not ("Dispose" or "DisposeAsync") || invocation.Instance is null)
        {
            return false;
        }

        var receiver = AnalyzerUtilities.UnwrapConversions(invocation.Instance);
        return receiver is ILocalReferenceOperation localRef &&
               SymbolEqualityComparer.Default.Equals(localRef.Local, scopeSymbol);
    }

    private static IAwaitOperation? FindFirstAwaitOutsideNestedFunctions(IOperation root)
    {
        if (root is IAnonymousFunctionOperation or ILocalFunctionOperation)
        {
            return null;
        }

        if (root is IAwaitOperation awaitOp)
        {
            return awaitOp;
        }

        foreach (var child in root.ChildOperations)
        {
            var found = FindFirstAwaitOutsideNestedFunctions(child);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }
}
