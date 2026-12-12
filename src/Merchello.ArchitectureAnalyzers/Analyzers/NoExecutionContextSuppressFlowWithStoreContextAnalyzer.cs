using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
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

    // Only calls on an IStoreContext receiver count (AnalyzerUtilities.HasStoreContextReceiver): `ILogger.BeginScope`
    // or an unrelated method whose name merely contains "StoreScope" does not re-establish the store.
    private static readonly ImmutableHashSet<string> StoreScopeBindingMethods = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "BeginScope",
        "BeginResolvedStoreScope",
        "BeginAllStoresScope",
        "RunInEntityStoreScopeAsync");

    // How deep same-file helper methods are followed from the scheduled delegate (`Task.Run(WorkAsync)`,
    // `Task.Run(() => WorkForStoreAsync(id))`) when looking for the store-scope binding.
    private const int MaxFollowedMethodDepth = 3;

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
        var backgroundDispatchCalls = new System.Collections.Generic.List<IInvocationOperation>();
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
                        backgroundDispatchCalls.Add(invocation);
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

        if (suppressFlowCall is null || backgroundDispatchCalls.Count == 0 || !methodReferencesStoreContext)
        {
            return;
        }

        // Store scope MUST be re-established INSIDE the scheduled background delegate (not before SuppressFlow())
        var allDispatchesBindStoreScope = backgroundDispatchCalls.All(
            dispatchCall => DispatchDelegateBindsStoreScope(dispatchCall, context.CancellationToken));
        if (allDispatchesBindStoreScope)
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            DiagnosticDescriptors.NoExecutionContextSuppressFlowWithStoreContext,
            suppressFlowCall.Syntax.GetLocation(),
            $"{containingType.Name}.{owningMethod.Name}"));
    }

    private static bool DispatchDelegateBindsStoreScope(IInvocationOperation dispatchCall, CancellationToken cancellationToken)
    {
        var visited = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
        foreach (var arg in dispatchCall.Arguments)
        {
            if (OperationBindsStoreScope(arg.Value, dispatchCall.SemanticModel, visited, 0, cancellationToken))
            {
                return true;
            }
        }

        return false;
    }

    private static bool OperationBindsStoreScope(
        IOperation root,
        SemanticModel? semanticModel,
        HashSet<IMethodSymbol> visited,
        int depth,
        CancellationToken cancellationToken)
    {
        foreach (var op in root.DescendantsAndSelf())
        {
            IMethodSymbol? followed = null;
            if (op is IInvocationOperation inv)
            {
                var method = inv.TargetMethod.ReducedFrom ?? inv.TargetMethod;
                if (StoreScopeBindingMethods.Contains(method.Name) && AnalyzerUtilities.HasStoreContextReceiver(inv))
                {
                    return true;
                }

                followed = method;
            }
            else if (op is IMethodReferenceOperation methodReference)
            {
                followed = methodReference.Method;
            }

            if (followed is not null &&
                depth < MaxFollowedMethodDepth &&
                SameFileMethodBindsStoreScope(followed, semanticModel, visited, depth + 1, cancellationToken))
            {
                return true;
            }
        }

        return false;
    }

    // Follows a helper declared in the same file as the dispatch (`Task.Run(WorkAsync)` where `WorkAsync` binds the
    // scope). Methods in other files are not followed: the analyzer only holds the dispatching file's semantic model.
    private static bool SameFileMethodBindsStoreScope(
        IMethodSymbol method,
        SemanticModel? semanticModel,
        HashSet<IMethodSymbol> visited,
        int depth,
        CancellationToken cancellationToken)
    {
        if (semanticModel is null || !visited.Add(method.OriginalDefinition))
        {
            return false;
        }

        foreach (var syntaxReference in method.OriginalDefinition.DeclaringSyntaxReferences)
        {
            if (syntaxReference.SyntaxTree != semanticModel.SyntaxTree)
            {
                continue;
            }

            var body = semanticModel.GetOperation(syntaxReference.GetSyntax(cancellationToken), cancellationToken);
            if (body is not null &&
                OperationBindsStoreScope(body, semanticModel, visited, depth, cancellationToken))
            {
                return true;
            }
        }

        return false;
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
