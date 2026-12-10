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
public sealed class NoExecutionContextSuppressFlowWithStoreContextAnalyzer : DiagnosticAnalyzer
{
    private static readonly ImmutableHashSet<string> BackgroundDispatchMethods = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "Run",
        "QueueUserWorkItem",
        "UnsafeQueueUserWorkItem");

    private static readonly ImmutableHashSet<string> StoreScopeBindingMethods = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "BeginScope",
        "BeginResolvedStoreScope",
        "BeginAllStoresScope");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics
        => [DiagnosticDescriptors.NoExecutionContextSuppressFlowWithStoreContext];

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

        if (context.OwningSymbol is not IMethodSymbol owningMethod ||
            owningMethod.ContainingType is not INamedTypeSymbol containingType)
        {
            return;
        }

        // Ignore methods explicitly marked [Obsolete] (legacy sync bridges)
        if (owningMethod.GetAttributes().Any(a => a.AttributeClass?.Name is "ObsoleteAttribute" or "Obsolete"))
        {
            return;
        }

        IInvocationOperation? suppressFlowCall = null;
        var hasBackgroundDispatch = false;
        var hasStoreScopeBinding = false;
        var methodReferencesStoreContext = TypeReferencesStoreContext(containingType) ||
            owningMethod.Parameters.Any(p => IsStoreContextType(p.Type));

        foreach (var root in context.OperationBlocks)
        {
            foreach (var op in root.DescendantsAndSelf())
            {
                if (op is IInvocationOperation invocation)
                {
                    var method = invocation.TargetMethod.ReducedFrom ?? invocation.TargetMethod;
                    if (method.Name == "SuppressFlow" &&
                        method.ContainingType?.Name == "ExecutionContext")
                    {
                        suppressFlowCall ??= invocation;
                    }

                    if (BackgroundDispatchMethods.Contains(method.Name) &&
                        method.ContainingType?.Name is "Task" or "ThreadPool")
                    {
                        hasBackgroundDispatch = true;
                    }

                    if (StoreScopeBindingMethods.Contains(method.Name))
                    {
                        hasStoreScopeBinding = true;
                    }

                    if (!methodReferencesStoreContext &&
                        (IsStoreContextType(method.ReturnType) ||
                         method.TypeArguments.Any(IsStoreContextType)))
                    {
                        methodReferencesStoreContext = true;
                    }
                }
                else if (!methodReferencesStoreContext &&
                         op is IVariableDeclaratorOperation declarator &&
                         IsStoreContextType(declarator.Symbol.Type))
                {
                    methodReferencesStoreContext = true;
                }
            }
        }

        if (suppressFlowCall is null || !hasBackgroundDispatch || !methodReferencesStoreContext || hasStoreScopeBinding)
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            DiagnosticDescriptors.NoExecutionContextSuppressFlowWithStoreContext,
            suppressFlowCall.Syntax.GetLocation(),
            $"{containingType.Name}.{owningMethod.Name}"));
    }

    private static bool TypeReferencesStoreContext(INamedTypeSymbol type)
    {
        foreach (var member in type.GetMembers())
        {
            switch (member)
            {
                case IFieldSymbol field when IsStoreContextType(field.Type):
                case IPropertySymbol prop when IsStoreContextType(prop.Type):
                    return true;
            }
        }

        foreach (var ctor in type.InstanceConstructors)
        {
            if (ctor.Parameters.Any(p => IsStoreContextType(p.Type)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsStoreContextType(ITypeSymbol? type)
    {
        if (type is null)
        {
            return false;
        }

        if (type.Name is "IStoreContext" or "StoreContext")
        {
            return true;
        }

        if (type is INamedTypeSymbol named)
        {
            foreach (var iface in named.AllInterfaces)
            {
                if (iface.Name == "IStoreContext")
                {
                    return true;
                }
            }
        }

        return false;
    }
}
