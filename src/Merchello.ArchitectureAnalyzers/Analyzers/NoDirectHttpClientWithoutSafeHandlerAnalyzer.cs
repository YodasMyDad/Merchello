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
    }

    private static void AnalyzeObjectCreation(OperationAnalysisContext context)
    {
        if (AnalyzerUtilities.IsTestAssembly(context.Compilation))
        {
            return;
        }

        var assemblyName = context.Compilation.AssemblyName ?? string.Empty;
        if (assemblyName.Equals("Merchello.Testing", StringComparison.Ordinal))
        {
            return;
        }

        if (context.Operation is not IObjectCreationOperation creation ||
            creation.Type?.ToDisplayString() != "System.Net.Http.HttpClient")
        {
            return;
        }

        // Flag parameterless `new HttpClient()` and `new HttpClient(handler)` where the handler is (or a local holding)
        // a directly constructed default handler without pooling/SSRF configuration.
        var isUnsafe = creation.Arguments.Length == 0 || IsUnsafeHandler(creation.Arguments[0].Value);
        if (!isUnsafe)
        {
            return;
        }

        var locationName = context.ContainingSymbol is IMethodSymbol method
            ? $"{method.ContainingType?.Name}.{method.Name}"
            : context.ContainingSymbol?.Name ?? "Unknown";

        context.ReportDiagnostic(Diagnostic.Create(
            DiagnosticDescriptors.NoDirectHttpClientWithoutSafeHandler,
            creation.Syntax.GetLocation(),
            locationName));
    }

    /// <summary>
    /// A handler is unsafe when it is constructed in place (or held in a local whose assigned values are) as:
    /// any <c>HttpClientHandler</c> (follows redirects, no connect-time SSRF validation, no pooled-connection
    /// lifetime), or a <c>SocketsHttpHandler</c> whose <c>PooledConnectionLifetime</c> is never configured.
    /// Handlers from <c>UrlSecurityValidator.CreateSafeSocketsHttpHandler</c> /
    /// <c>CreateMetadataSafeSocketsHttpHandler</c>, and injected handlers (parameters, fields, other calls), are accepted.
    /// </summary>
    private static bool IsUnsafeHandler(IOperation arg)
    {
        var unwrapped = AnalyzerUtilities.UnwrapConversions(arg);
        if (unwrapped is ILocalReferenceOperation localReference)
        {
            return LocalHoldsUnsafeHandler(localReference);
        }

        return IsUnsafeHandlerCreation(unwrapped, configuredLater: false);
    }

    private static bool IsUnsafeHandlerCreation(IOperation value, bool configuredLater)
    {
        if (value is not IObjectCreationOperation handlerCreation)
        {
            return false;
        }

        return handlerCreation.Type?.ToDisplayString() switch
        {
            "System.Net.Http.HttpClientHandler" => true,
            "System.Net.Http.SocketsHttpHandler" => !configuredLater && !InitializerSetsPooledConnectionLifetime(handlerCreation),
            _ => false
        };
    }

    private static bool InitializerSetsPooledConnectionLifetime(IObjectCreationOperation creation)
        => creation.Initializer?.Initializers.Any(IsPooledConnectionLifetimeAssignment) == true;

    private static bool IsPooledConnectionLifetimeAssignment(IOperation operation)
        => operation is ISimpleAssignmentOperation { Target: IPropertyReferenceOperation { Property.Name: "PooledConnectionLifetime" } };

    private static bool LocalHoldsUnsafeHandler(ILocalReferenceOperation localReference)
    {
        var root = (IOperation)localReference;
        while (root.Parent is not null)
        {
            root = root.Parent;
        }

        var local = localReference.Local;
        var assignedValues = new List<IOperation>();
        var configuredLater = false;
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
                    // `handler.PooledConnectionLifetime = ...;` after construction configures pooling explicitly.
                    configuredLater = true;
                    break;
            }
        }

        return assignedValues.Any(value => IsUnsafeHandlerCreation(value, configuredLater));
    }
}
