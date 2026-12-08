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
            if (statements[i] is not IUsingDeclarationOperation usingDecl)
            {
                continue;
            }

            foreach (var declaration in usingDecl.DeclarationGroup.Declarations)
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
                if (StatementCompletesScopeAndFallsThrough(statement, scopeSymbol))
                {
                    completedAndContinuing = true;
                }

                continue;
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

    private static bool StatementCompletesScopeAndFallsThrough(IOperation statement, ILocalSymbol scopeSymbol)
    {
        if (statement is IExpressionStatementOperation exprStmt &&
            exprStmt.Operation is IInvocationOperation invocation &&
            IsCompleteCallOnScope(invocation, scopeSymbol))
        {
            return true;
        }

        if (statement is IConditionalOperation conditional)
        {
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

        return false;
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
