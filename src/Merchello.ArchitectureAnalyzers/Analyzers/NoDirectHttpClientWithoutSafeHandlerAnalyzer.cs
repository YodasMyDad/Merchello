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
public sealed class NoDirectHttpClientWithoutSafeHandlerAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics
        => [DiagnosticDescriptors.NoDirectHttpClientWithoutSafeHandler];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterOperationAction(AnalyzeObjectCreation, OperationKind.ObjectCreation);
        context.RegisterOperationAction(AnalyzeInvocation, OperationKind.Invocation);
    }

    private static bool IsExempt(Compilation compilation)
        => AnalyzerUtilities.IsTestAssembly(compilation) ||
           string.Equals(compilation.AssemblyName, "Merchello.Testing", StringComparison.Ordinal);

    // Flag the default client of the factory. It has the standard handler, which no registration hardens.
    private static void AnalyzeInvocation(OperationAnalysisContext context)
    {
        if (context.Operation is not IInvocationOperation { TargetMethod.Name: "CreateClient" } invocation ||
            invocation.TargetMethod.ContainingType?.ToDisplayString() is not
                ("System.Net.Http.IHttpClientFactory" or "System.Net.Http.HttpClientFactoryExtensions") ||
            invocation.Arguments.Any(a => a.Parameter?.Name == "name" && !IsDefaultName(a.Value)) ||
            IsExempt(context.Compilation))
        {
            return;
        }

        Report(context, invocation.Syntax);
    }

    private static bool IsDefaultName(IOperation name)
        => AnalyzerUtilities.UnwrapConversions(name) switch
        {
            { ConstantValue: { HasValue: true, Value: var value } } => string.IsNullOrEmpty(value as string),
            IFieldReferenceOperation { Field: { Name: "DefaultName" or "Empty" } field }
                => field.ContainingType.ToDisplayString() is "Microsoft.Extensions.Options.Options" or "string",
            _ => false
        };

    private static void Report(OperationAnalysisContext context, SyntaxNode syntax)
    {
        var locationName = context.ContainingSymbol is IMethodSymbol method
            ? $"{method.ContainingType?.Name}.{method.Name}"
            : context.ContainingSymbol?.Name ?? "Unknown";

        context.ReportDiagnostic(Diagnostic.Create(
            DiagnosticDescriptors.NoDirectHttpClientWithoutSafeHandler,
            syntax.GetLocation(),
            locationName));
    }

    private static void AnalyzeObjectCreation(OperationAnalysisContext context)
    {
        if (IsExempt(context.Compilation))
        {
            return;
        }

        if (context.Operation is not IObjectCreationOperation creation ||
            creation.Type?.ToDisplayString() != "System.Net.Http.HttpClient")
        {
            return;
        }

        // Flag parameterless `new HttpClient()` and `new HttpClient(handler)` where the handler (including wrapped
        // DelegatingHandler inner handlers) is a directly constructed HttpClientHandler or an under-hardened
        // SocketsHttpHandler missing PooledConnectionLifetime, UseProxy = false, or AllowAutoRedirect = false.
        var isUnsafe = creation.Arguments.Length == 0 ||
                       IsUnsafeHandler(creation.Arguments[0].Value, new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default));
        if (isUnsafe)
        {
            Report(context, creation.Syntax);
        }
    }

    private static bool IsUnsafeHandler(IOperation arg, HashSet<ILocalSymbol> visitedLocals)
    {
        var unwrapped = AnalyzerUtilities.UnwrapConversions(arg);
        if (unwrapped is ILocalReferenceOperation localReference)
        {
            return LocalHoldsUnsafeHandler(localReference, visitedLocals);
        }

        return IsUnsafeHandlerCreation(
            unwrapped,
            hasPooledLifetimeLater: false,
            hasUseProxyFalseLater: false,
            hasAllowAutoRedirectFalseLater: false,
            visitedLocals);
    }

    private static bool IsUnsafeHandlerCreation(
        IOperation value,
        bool hasPooledLifetimeLater,
        bool hasUseProxyFalseLater,
        bool hasAllowAutoRedirectFalseLater,
        HashSet<ILocalSymbol> visitedLocals)
    {
        if (value is not IObjectCreationOperation handlerCreation)
        {
            return false;
        }

        var displayName = handlerCreation.Type?.ToDisplayString();
        if (displayName == "System.Net.Http.HttpClientHandler")
        {
            return true;
        }

        if (displayName == "System.Net.Http.SocketsHttpHandler")
        {
            var hasPooled = hasPooledLifetimeLater || InitializerSetsProperty(handlerCreation, "PooledConnectionLifetime");
            var hasUseProxyFalse = hasUseProxyFalseLater || InitializerSetsBoolPropertyFalse(handlerCreation, "UseProxy");
            var hasNoRedirects = hasAllowAutoRedirectFalseLater || InitializerSetsBoolPropertyFalse(handlerCreation, "AllowAutoRedirect");
            return !hasPooled || !hasUseProxyFalse || !hasNoRedirects;
        }

        // Unwrap DelegatingHandler subclasses (either via constructor argument or InnerHandler object initializer).
        if (DerivesFromDelegatingHandler(handlerCreation.Type))
        {
            if (handlerCreation.Initializer is not null)
            {
                foreach (var init in handlerCreation.Initializer.Initializers)
                {
                    if (init is ISimpleAssignmentOperation
                        {
                            Target: IPropertyReferenceOperation { Property.Name: "InnerHandler" },
                            Value: { } innerValue
                        } &&
                        IsUnsafeHandler(innerValue, visitedLocals))
                    {
                        return true;
                    }
                }
            }

            foreach (var ctorArg in handlerCreation.Arguments)
            {
                if (DerivesFromHttpMessageHandler(ctorArg.Value.Type) &&
                    IsUnsafeHandler(ctorArg.Value, visitedLocals))
                {
                    return true;
                }
            }
        }

        return false;
    }

    internal static bool InitializerSetsProperty(IObjectCreationOperation creation, string propertyName)
        => creation.Initializer?.Initializers.Any(op =>
            op is ISimpleAssignmentOperation { Target: IPropertyReferenceOperation { Property.Name: var name } } &&
            name == propertyName) == true;

    internal static bool InitializerSetsBoolPropertyFalse(IObjectCreationOperation creation, string propertyName)
        => creation.Initializer?.Initializers.Any(op =>
            op is ISimpleAssignmentOperation
            {
                Target: IPropertyReferenceOperation { Property.Name: var name },
                Value: { } assignedValue
            } &&
            name == propertyName &&
            AnalyzerUtilities.UnwrapConversions(assignedValue).ConstantValue is { HasValue: true, Value: false }) == true;

    private static bool DerivesFromDelegatingHandler(ITypeSymbol? type)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            if (current.ToDisplayString() == "System.Net.Http.DelegatingHandler")
            {
                return true;
            }
        }

        return false;
    }

    private static bool DerivesFromHttpMessageHandler(ITypeSymbol? type)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            if (current.ToDisplayString() == "System.Net.Http.HttpMessageHandler")
            {
                return true;
            }
        }

        return false;
    }

    private static bool LocalHoldsUnsafeHandler(ILocalReferenceOperation localReference, HashSet<ILocalSymbol> visitedLocals)
    {
        var local = localReference.Local;
        if (!visitedLocals.Add(local))
        {
            return false;
        }

        var root = (IOperation)localReference;
        while (root.Parent is not null)
        {
            root = root.Parent;
        }

        var assignedValues = new List<IOperation>();
        var innerHandlerValues = new List<IOperation>();
        var hasPooledLater = false;
        var hasUseProxyFalseLater = false;
        var hasNoRedirectsLater = false;

        foreach (var op in root.Descendants())
        {
            switch (op)
            {
                case IVariableDeclaratorOperation { Initializer.Value: { } initializerValue } declarator
                    when SymbolEqualityComparer.Default.Equals(declarator.Symbol, local):
                    assignedValues.Add(AnalyzerUtilities.UnwrapConversions(initializerValue));
                    break;
                case ISimpleAssignmentOperation { Target: ILocalReferenceOperation target } assignment
                    when SymbolEqualityComparer.Default.Equals(target.Local, local):
                    assignedValues.Add(AnalyzerUtilities.UnwrapConversions(assignment.Value));
                    break;
                case ISimpleAssignmentOperation
                    {
                        Target: IPropertyReferenceOperation { Property.Name: "PooledConnectionLifetime", Instance: ILocalReferenceOperation instance }
                    } when SymbolEqualityComparer.Default.Equals(instance.Local, local):
                    hasPooledLater = true;
                    break;
                case ISimpleAssignmentOperation
                    {
                        Target: IPropertyReferenceOperation { Property.Name: "UseProxy", Instance: ILocalReferenceOperation instance },
                        Value: { } assignedUseProxy
                    } when SymbolEqualityComparer.Default.Equals(instance.Local, local) &&
                           AnalyzerUtilities.UnwrapConversions(assignedUseProxy).ConstantValue is { HasValue: true, Value: false }:
                    hasUseProxyFalseLater = true;
                    break;
                case ISimpleAssignmentOperation
                    {
                        Target: IPropertyReferenceOperation { Property.Name: "AllowAutoRedirect", Instance: ILocalReferenceOperation instance },
                        Value: { } assignedRedirect
                    } when SymbolEqualityComparer.Default.Equals(instance.Local, local) &&
                           AnalyzerUtilities.UnwrapConversions(assignedRedirect).ConstantValue is { HasValue: true, Value: false }:
                    hasNoRedirectsLater = true;
                    break;
                case ISimpleAssignmentOperation
                    {
                        Target: IPropertyReferenceOperation { Property.Name: "InnerHandler", Instance: ILocalReferenceOperation instance },
                        Value: { } assignedInner
                    } when SymbolEqualityComparer.Default.Equals(instance.Local, local):
                    innerHandlerValues.Add(assignedInner);
                    break;
            }
        }

        if (innerHandlerValues.Any(inner => IsUnsafeHandler(inner, visitedLocals)))
        {
            return true;
        }

        return assignedValues.Any(value =>
            IsUnsafeHandlerCreation(value, hasPooledLater, hasUseProxyFalseLater, hasNoRedirectsLater, visitedLocals));
    }
}
