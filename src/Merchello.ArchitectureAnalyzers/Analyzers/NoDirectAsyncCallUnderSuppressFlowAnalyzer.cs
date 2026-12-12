using System;
using System.Collections.Immutable;
using Merchello.ArchitectureAnalyzers.Diagnostics;
using Merchello.ArchitectureAnalyzers.Utilities;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Merchello.ArchitectureAnalyzers.Analyzers;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class NoDirectAsyncCallUnderSuppressFlowAnalyzer : DiagnosticAnalyzer
{
    private static readonly ImmutableHashSet<string> AllowedTaskWrapperMethods = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "Run",
        "StartNew",
        "FromResult",
        "FromCanceled",
        "FromException");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics
        => [DiagnosticDescriptors.NoDirectAsyncCallUnderSuppressFlow];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterOperationAction(AnalyzeUsing, OperationKind.Using);
        context.RegisterOperationAction(AnalyzeBlock, OperationKind.Block);
    }

    private static void AnalyzeUsing(OperationAnalysisContext context)
    {
        if (AnalyzerUtilities.IsTestAssembly(context.Compilation))
        {
            return;
        }

        if (context.Operation is not IUsingOperation usingOp ||
            usingOp.Body is null ||
            !ContainsSuppressFlowCall(usingOp.Resources))
        {
            return;
        }

        ScanOperationOutsideDelegates(context, usingOp.Body);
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
            if (statements[i] is IVariableDeclarationGroupOperation declarationGroup &&
                TryGetSuppressFlowLocal(declarationGroup, out var flowControl))
            {
                ScanUntilFlowRestored(context, statements, i + 1, flowControl);
                return;
            }

            if (statements[i] is not IUsingDeclarationOperation usingDecl ||
                !ContainsSuppressFlowCall(usingDecl.DeclarationGroup))
            {
                continue;
            }

            // Everything after `using var _ = ExecutionContext.SuppressFlow();` in the same block runs under SuppressFlow
            for (var j = i + 1; j < statements.Length; j++)
            {
                ScanOperationOutsideDelegates(context, statements[j]);
            }

            return;
        }
    }

    // `var afc = ExecutionContext.SuppressFlow();` (an AsyncFlowControl local, restored manually with Undo/Dispose)
    private static bool TryGetSuppressFlowLocal(IVariableDeclarationGroupOperation declarationGroup, out ILocalSymbol flowControl)
    {
        foreach (var declaration in declarationGroup.Declarations)
        {
            foreach (var declarator in declaration.Declarators)
            {
                if (declarator.Initializer?.Value is { } value &&
                    AnalyzerUtilities.UnwrapConversions(value) is IInvocationOperation invocation &&
                    IsSuppressFlowInvocation(invocation))
                {
                    flowControl = declarator.Symbol;
                    return true;
                }
            }
        }

        flowControl = null!;
        return false;
    }

    // Statements after the AsyncFlowControl local run under SuppressFlow until `afc.Undo()`: either a top-level
    // `afc.Undo();` statement, or the `finally { afc.Undo(); }` of a try statement (whose try/catch bodies still run
    // suppressed).
    private static void ScanUntilFlowRestored(
        OperationAnalysisContext context,
        ImmutableArray<IOperation> statements,
        int startIndex,
        ILocalSymbol flowControl)
    {
        for (var j = startIndex; j < statements.Length; j++)
        {
            var statement = statements[j];
            if (statement is ITryOperation tryOperation &&
                tryOperation.Finally is { } finallyBlock &&
                RestoresFlow(finallyBlock, flowControl))
            {
                ScanOperationOutsideDelegates(context, tryOperation.Body);
                foreach (var catchClause in tryOperation.Catches)
                {
                    ScanOperationOutsideDelegates(context, catchClause.Handler);
                }

                return;
            }

            if (RestoresFlow(statement, flowControl))
            {
                return;
            }

            ScanOperationOutsideDelegates(context, statement);
        }
    }

    private static bool RestoresFlow(IOperation operation, ILocalSymbol flowControl)
    {
        foreach (var op in operation.DescendantsAndSelf())
        {
            if (op is IInvocationOperation { TargetMethod.Name: "Undo" or "Dispose", Instance: ILocalReferenceOperation local } &&
                SymbolEqualityComparer.Default.Equals(local.Local, flowControl))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsSuppressFlowInvocation(IInvocationOperation invocation)
        => invocation.TargetMethod.Name == "SuppressFlow" &&
           invocation.TargetMethod.ContainingType?.ToDisplayString() == "System.Threading.ExecutionContext";

    private static void ScanOperationOutsideDelegates(OperationAnalysisContext context, IOperation operation)
    {
        // Delegates passed to Task.Run / ThreadPool.QueueUserWorkItem / Timer are the sanctioned isolation boundary
        if (operation is IAnonymousFunctionOperation or ILocalFunctionOperation)
        {
            return;
        }

        if (operation is IInvocationOperation invocation &&
            invocation.Type is not null &&
            AnalyzerUtilities.IsTaskLike(invocation.Type) &&
            !IsAllowedWrapperInvocation(invocation))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                DiagnosticDescriptors.NoDirectAsyncCallUnderSuppressFlow,
                invocation.Syntax.GetLocation(),
                $"{invocation.TargetMethod.ContainingType?.Name}.{invocation.TargetMethod.Name}"));
            return;
        }

        foreach (var child in operation.ChildOperations)
        {
            ScanOperationOutsideDelegates(context, child);
        }
    }

    private static bool ContainsSuppressFlowCall(IOperation? root)
    {
        if (root is null)
        {
            return false;
        }

        foreach (var op in root.DescendantsAndSelf())
        {
            if (op is IInvocationOperation invocation &&
                invocation.TargetMethod.Name == "SuppressFlow" &&
                invocation.TargetMethod.ContainingType?.ToDisplayString() == "System.Threading.ExecutionContext")
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsAllowedWrapperInvocation(IInvocationOperation invocation)
    {
        var containingTypeName = invocation.TargetMethod.ContainingType?.ToDisplayString();
        if (containingTypeName is "System.Threading.Tasks.Task" or "System.Threading.Tasks.TaskFactory" or "System.Threading.Tasks.ValueTask")
        {
            return AllowedTaskWrapperMethods.Contains(invocation.TargetMethod.Name);
        }

        // Also allow Task/ValueTask chaining helpers like .ContinueWith / .ConfigureAwait
        if (invocation.TargetMethod.Name is "ContinueWith" or "ConfigureAwait" or "AsTask")
        {
            return true;
        }

        return false;
    }
}
