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
        _ = CheckSequentialStatements(context, scopeSymbol, statements, startIndex);
    }

    private static bool CheckSequentialStatements(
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
                if (CheckNestedStatementsForInternalAwaitAfterComplete(context, scopeSymbol, statement))
                {
                    return true;
                }

                // Stop tracking if this statement unconditionally disposes the scope (or a try/finally disposes it)
                if (statement is ITryOperation)
                {
                    if (ContainsDisposeCallOnScope(statement, scopeSymbol))
                    {
                        return false;
                    }
                }
                else if (statement is not (IConditionalOperation or ISwitchOperation or ILoopOperation) &&
                         ContainsDisposeCallOnScope(statement, scopeSymbol))
                {
                    return false;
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
                return false;
            }

            var firstAwait = FindFirstAwaitOutsideNestedFunctions(statement);
            if (firstAwait is not null)
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    DiagnosticDescriptors.NoAwaitAfterEfCoreScopeComplete,
                    firstAwait.Syntax.GetLocation(),
                    scopeSymbol.Name));
                return true;
            }
        }

        return false;
    }

    private static bool CheckNestedStatementsForInternalAwaitAfterComplete(
        OperationAnalysisContext context,
        ILocalSymbol scopeSymbol,
        IOperation statement)
    {
        if (statement is IAnonymousFunctionOperation or ILocalFunctionOperation)
        {
            return false;
        }

        switch (statement)
        {
            case ITryOperation tryOp:
                return CheckTryOperationForInternalAwaitAfterComplete(context, scopeSymbol, tryOp);

            case IConditionalOperation conditional:
                if (conditional.WhenTrue is not null &&
                    CheckOperationBranchForInternalAwaitAfterComplete(context, scopeSymbol, conditional.WhenTrue))
                {
                    return true;
                }

                if (conditional.WhenFalse is not null &&
                    CheckOperationBranchForInternalAwaitAfterComplete(context, scopeSymbol, conditional.WhenFalse))
                {
                    return true;
                }

                return false;

            case ILoopOperation loop:
                return loop.Body is not null &&
                       CheckOperationBranchForInternalAwaitAfterComplete(context, scopeSymbol, loop.Body);

            case ISwitchOperation switchOp:
                foreach (var switchCase in switchOp.Cases)
                {
                    if (CheckSequentialStatements(context, scopeSymbol, switchCase.Body, 0))
                    {
                        return true;
                    }
                }

                return false;

            case IUsingOperation innerUsing:
                return innerUsing.Body is not null &&
                       CheckOperationBranchForInternalAwaitAfterComplete(context, scopeSymbol, innerUsing.Body);

            case IBlockOperation nestedBlock:
                return CheckSequentialStatements(context, scopeSymbol, nestedBlock.Operations, 0);

            default:
                return false;
        }
    }

    private static bool CheckOperationBranchForInternalAwaitAfterComplete(
        OperationAnalysisContext context,
        ILocalSymbol scopeSymbol,
        IOperation branch)
    {
        if (branch is IBlockOperation block)
        {
            return CheckSequentialStatements(context, scopeSymbol, block.Operations, 0);
        }

        return CheckNestedStatementsForInternalAwaitAfterComplete(context, scopeSymbol, branch);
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

        // First check sequential statements (and nested conditionals/loops/switches) inside try.Body
        if (CheckSequentialStatements(context, scopeSymbol, tryOp.Body.Operations, 0))
        {
            return true;
        }

        // Check catch clauses for internal await-after-complete as well
        foreach (var catchClause in tryOp.Catches)
        {
            if (catchClause.Handler is not null &&
                CheckSequentialStatements(context, scopeSymbol, catchClause.Handler.Operations, 0))
            {
                return true;
            }
        }

        // Next check try.Finally when try.Body completed the scope (even if try.Body returned!)
        if (ContainsCompleteCallOnScope(tryOp.Body, scopeSymbol) && tryOp.Finally is not null)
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
