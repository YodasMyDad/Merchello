using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Merchello.ArchitectureAnalyzers.Diagnostics;
using Merchello.ArchitectureAnalyzers.Utilities;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Merchello.ArchitectureAnalyzers.Analyzers;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class RequireProvidersManageOnProviderTestEndpointsAnalyzer : DiagnosticAnalyzer
{
    private static readonly ImmutableHashSet<string> HttpMethodAttributeNames = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "HttpGetAttribute",
        "HttpPostAttribute",
        "HttpPutAttribute",
        "HttpDeleteAttribute",
        "HttpPatchAttribute",
        "RouteAttribute");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics
        => [DiagnosticDescriptors.RequireProvidersManageOnProviderTestEndpoints];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterSymbolAction(AnalyzeMethod, SymbolKind.Method);
    }

    private static void AnalyzeMethod(SymbolAnalysisContext context)
    {
        if (AnalyzerUtilities.IsTestAssembly(context.Compilation))
        {
            return;
        }

        if (context.Symbol is not IMethodSymbol method ||
            method.DeclaredAccessibility != Accessibility.Public ||
            method.ContainingType is not INamedTypeSymbol containingType)
        {
            return;
        }

        if (!InheritsFromMerchelloApiControllerBase(containingType))
        {
            return;
        }

        var matchedTestRoute = FindProviderOrProtocolTestRoute(containingType, method);
        if (matchedTestRoute is null)
        {
            return;
        }

        if (HasProvidersManagePolicy(method) || HasProvidersManagePolicy(containingType))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            DiagnosticDescriptors.RequireProvidersManageOnProviderTestEndpoints,
            method.Locations.FirstOrDefault() ?? Location.None,
            $"{containingType.Name}.{method.Name}",
            matchedTestRoute));
    }

    private static bool InheritsFromMerchelloApiControllerBase(INamedTypeSymbol type)
    {
        for (var current = type.BaseType; current is not null; current = current.BaseType)
        {
            if (current.Name == "MerchelloApiControllerBase")
            {
                return true;
            }
        }

        return false;
    }

    private static string? FindProviderOrProtocolTestRoute(INamedTypeSymbol controllerType, IMethodSymbol method)
    {
        var isProviderController = controllerType.Name.EndsWith("ProvidersApiController", StringComparison.Ordinal);

        foreach (var attr in method.GetAttributes())
        {
            var attrName = attr.AttributeClass?.Name;
            if (attrName is null || !HttpMethodAttributeNames.Contains(attrName))
            {
                continue;
            }

            if (attr.ConstructorArguments.Length == 0 ||
                attr.ConstructorArguments[0].Value is not string template ||
                string.IsNullOrWhiteSpace(template))
            {
                continue;
            }

            if (template.IndexOf("/test/", StringComparison.OrdinalIgnoreCase) >= 0 ||
                template.IndexOf("-test/", StringComparison.OrdinalIgnoreCase) >= 0 ||
                (isProviderController && template.EndsWith("/test", StringComparison.OrdinalIgnoreCase)))
            {
                return template;
            }
        }

        return null;
    }

    private static bool HasProvidersManagePolicy(ISymbol symbol)
    {
        foreach (var attr in symbol.GetAttributes())
        {
            if (attr.AttributeClass?.Name != "AuthorizeAttribute")
            {
                continue;
            }

            // `[Authorize("ProvidersManage")]`
            if (attr.ConstructorArguments.Length == 1 &&
                attr.ConstructorArguments[0].Value is string ctorPolicy &&
                string.Equals(ctorPolicy, "ProvidersManage", StringComparison.Ordinal))
            {
                return true;
            }

            // `[Authorize(Policy = MerchelloAuthorizationPolicies.ProvidersManage)]`
            foreach (var namedArg in attr.NamedArguments)
            {
                if (namedArg.Key == "Policy" &&
                    namedArg.Value.Value is string namedPolicy &&
                    string.Equals(namedPolicy, "ProvidersManage", StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }
}
