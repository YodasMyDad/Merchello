using System;
using System.Collections.Immutable;
using System.Linq;
using Merchello.ArchitectureAnalyzers.Diagnostics;
using Merchello.ArchitectureAnalyzers.Utilities;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Merchello.ArchitectureAnalyzers.Analyzers;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class NoAsyncMethodReturningStoreScopeAnalyzer : DiagnosticAnalyzer
{
    private static readonly ImmutableHashSet<string> StoreScopeBindingMethods = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "BeginScope",
        "BeginAllStoresScope",
        "BeginResolvedStoreScope");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics
        => [DiagnosticDescriptors.NoAsyncMethodReturningStoreScope];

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

        var owner = context.OwningSymbol;

        // [Obsolete] members are kept only for API compatibility (e.g. MerchelloActionBase.EnterOptionalStoreScopeAsync,
        // a protected bridge third-party actions may still call); like MERCH030, they are not re-flagged.
        if (owner.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "System.ObsoleteAttribute"))
        {
            return;
        }

        var ownerName = $"{owner.ContainingType?.Name}.{owner.Name}";
        var ownerScopeName = owner is IMethodSymbol method && IsAsyncReturningTaskOfDisposable(method)
            ? ownerName
            : null;

        foreach (var block in context.OperationBlocks)
        {
            Scan(context, block, ownerName, ownerScopeName);
        }
    }

    /// <summary>
    /// Reports store-scope bindings made directly in an async function (method, lambda or local function) whose
    /// result is a Task/ValueTask of IDisposable (or of a tuple carrying one). <paramref name="scopeReturningFunction"/>
    /// names the innermost such function, or is null when the innermost function does not qualify.
    /// </summary>
    private static void Scan(
        OperationBlockAnalysisContext context,
        IOperation operation,
        string ownerName,
        string? scopeReturningFunction)
    {
        switch (operation)
        {
            case IAnonymousFunctionOperation lambda:
                ScanChildren(context, lambda, ownerName, IsAsyncReturningTaskOfDisposable(lambda.Symbol) ? $"{ownerName} (lambda)" : null);
                return;
            case ILocalFunctionOperation localFunction:
                ScanChildren(
                    context,
                    localFunction,
                    ownerName,
                    IsAsyncReturningTaskOfDisposable(localFunction.Symbol) ? $"{ownerName}.{localFunction.Symbol.Name}" : null);
                return;
            case IInvocationOperation invocation
                when scopeReturningFunction is not null &&
                     IsStoreScopeBindingCall(invocation) &&
                     !IsLocallyDisposedByUsing(invocation):
                context.ReportDiagnostic(Diagnostic.Create(
                    DiagnosticDescriptors.NoAsyncMethodReturningStoreScope,
                    invocation.Syntax.GetLocation(),
                    scopeReturningFunction,
                    invocation.TargetMethod.Name));
                return;
        }

        ScanChildren(context, operation, ownerName, scopeReturningFunction);
    }

    private static void ScanChildren(
        OperationBlockAnalysisContext context,
        IOperation operation,
        string ownerName,
        string? scopeReturningFunction)
    {
        foreach (var child in operation.ChildOperations)
        {
            Scan(context, child, ownerName, scopeReturningFunction);
        }
    }

    private static bool IsAsyncReturningTaskOfDisposable(IMethodSymbol function)
        => function.IsAsync && ReturnsTaskOfDisposable(function.ReturnType);

    private static bool ReturnsTaskOfDisposable(ITypeSymbol returnType)
    {
        if (returnType is not INamedTypeSymbol named ||
            !named.IsGenericType ||
            named.TypeArguments.Length != 1)
        {
            return false;
        }

        var constructed = named.ConstructedFrom.ToDisplayString();
        if (constructed is not ("System.Threading.Tasks.Task<TResult>" or "System.Threading.Tasks.ValueTask<TResult>"))
        {
            return false;
        }

        return IsOrCarriesDisposable(named.TypeArguments[0]);
    }

    // `IDisposable`, a type implementing it, or a tuple with such an element (`(IDisposable? StoreScope, ActionResult? Failure)`).
    private static bool IsOrCarriesDisposable(ITypeSymbol type)
    {
        if (type.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat).TrimEnd('?') == "System.IDisposable")
        {
            return true;
        }

        if (type is not INamedTypeSymbol named)
        {
            return false;
        }

        if (named.IsTupleType)
        {
            return named.TupleElements.Any(element => IsOrCarriesDisposable(element.Type));
        }

        return named.AllInterfaces.Any(iface => iface.ToDisplayString() == "System.IDisposable");
    }

    private static bool IsStoreScopeBindingCall(IInvocationOperation invocation)
    {
        if (!StoreScopeBindingMethods.Contains(invocation.TargetMethod.Name))
        {
            return false;
        }

        var containingType = invocation.TargetMethod.ContainingType;
        if (containingType is not null &&
            containingType.Name is "IStoreContext" or "StoreContext" or "StoreScopeFilterExtensions" or "StoreContextScopeHelper")
        {
            return true;
        }

        var instanceType = invocation.Instance?.Type;
        if (instanceType is not null &&
            instanceType.Name is "IStoreContext" or "StoreContext")
        {
            return true;
        }

        return false;
    }

    private static bool IsLocallyDisposedByUsing(IInvocationOperation invocation)
    {
        var current = invocation.Parent;
        while (current is not null)
        {
            if (current is IUsingDeclarationOperation or IUsingOperation)
            {
                return true;
            }

            if (current is IReturnOperation or IBlockOperation)
            {
                return false;
            }

            current = current.Parent;
        }

        return false;
    }
}
