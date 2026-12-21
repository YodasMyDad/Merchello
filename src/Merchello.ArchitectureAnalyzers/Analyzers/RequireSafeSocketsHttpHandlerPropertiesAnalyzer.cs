using System;
using System.Collections.Immutable;
using Merchello.ArchitectureAnalyzers.Diagnostics;
using Merchello.ArchitectureAnalyzers.Utilities;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Merchello.ArchitectureAnalyzers.Analyzers;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class RequireSafeSocketsHttpHandlerPropertiesAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics
        => [DiagnosticDescriptors.RequireSafeSocketsHttpHandlerProperties];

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
            creation.Type?.ToDisplayString() != "System.Net.Http.SocketsHttpHandler")
        {
            return;
        }

        var hasPooledLifetime = NoDirectHttpClientWithoutSafeHandlerAnalyzer.InitializerSetsProperty(creation, "PooledConnectionLifetime");
        var hasUseProxyFalse = NoDirectHttpClientWithoutSafeHandlerAnalyzer.InitializerSetsBoolPropertyFalse(creation, "UseProxy");
        var hasAllowAutoRedirectFalse = NoDirectHttpClientWithoutSafeHandlerAnalyzer.InitializerSetsBoolPropertyFalse(creation, "AllowAutoRedirect");

        // Also honor explicit property assignments made immediately on the assigned local variable
        // (for example `handler.PooledConnectionLifetime = ...;` in UrlSecurityValidator.CreateValidatedSocketsHttpHandler).
        var targetLocal = FindAssignedLocal(creation);
        if (targetLocal is not null)
        {
            var root = (IOperation)creation;
            while (root.Parent is not null)
            {
                root = root.Parent;
            }

            foreach (var op in root.Descendants())
            {
                if (op is not ISimpleAssignmentOperation
                    {
                        Target: IPropertyReferenceOperation
                        {
                            Instance: ILocalReferenceOperation instanceRef,
                            Property.Name: var propName
                        },
                        Value: { } assignedValue
                    } ||
                    !SymbolEqualityComparer.Default.Equals(instanceRef.Local, targetLocal))
                {
                    continue;
                }

                if (propName == "PooledConnectionLifetime")
                {
                    hasPooledLifetime = true;
                }
                else if (propName == "UseProxy" &&
                         AnalyzerUtilities.UnwrapConversions(assignedValue).ConstantValue is { HasValue: true, Value: false })
                {
                    hasUseProxyFalse = true;
                }
                else if (propName == "AllowAutoRedirect" &&
                         AnalyzerUtilities.UnwrapConversions(assignedValue).ConstantValue is { HasValue: true, Value: false })
                {
                    hasAllowAutoRedirectFalse = true;
                }
            }
        }

        string? missingProperty = null;
        if (!hasPooledLifetime)
        {
            missingProperty = "PooledConnectionLifetime";
        }
        else if (!hasUseProxyFalse)
        {
            missingProperty = "UseProxy = false";
        }
        else if (!hasAllowAutoRedirectFalse)
        {
            missingProperty = "AllowAutoRedirect = false";
        }

        if (missingProperty is null)
        {
            return;
        }

        var locationName = context.ContainingSymbol is IMethodSymbol method
            ? $"{method.ContainingType?.Name}.{method.Name}"
            : context.ContainingSymbol?.Name ?? "Unknown";

        context.ReportDiagnostic(Diagnostic.Create(
            DiagnosticDescriptors.RequireSafeSocketsHttpHandlerProperties,
            creation.Syntax.GetLocation(),
            locationName,
            missingProperty));
    }

    private static ILocalSymbol? FindAssignedLocal(IObjectCreationOperation creation)
    {
        var parent = creation.Parent;
        while (parent is IConversionOperation or IParenthesizedOperation)
        {
            parent = parent.Parent;
        }

        return parent switch
        {
            IVariableInitializerOperation { Parent: IVariableDeclaratorOperation declarator } => declarator.Symbol,
            ISimpleAssignmentOperation { Target: ILocalReferenceOperation localRef } => localRef.Local,
            _ => null
        };
    }
}
