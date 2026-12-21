using System;
using System.Collections.Concurrent;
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
public sealed class RequireGlobalResourceAuthOnGlobalMutationsAnalyzer : DiagnosticAnalyzer
{
    private static readonly ImmutableHashSet<string> GlobalResourceControllerNames = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "FiltersApiController",
        "TaxApiController",
        "SearchProvidersApiController",
        "UpgradeApiController");

    private static readonly ImmutableHashSet<string> MutatingHttpAttributeNames = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "HttpPostAttribute",
        "HttpPutAttribute",
        "HttpDeleteAttribute",
        "HttpPatchAttribute");

    private static readonly ImmutableHashSet<string> GlobalAuthHelperMethods = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "CanMutateGlobalResourceAsync",
        "IsAdministrator",
        "RequiresGlobalMutationAuthorization",
        "RequiresGlobalProviderAuthorization");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics
        => [DiagnosticDescriptors.RequireGlobalResourceAuthOnGlobalMutations];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(OnCompilationStart);
    }

    private static void OnCompilationStart(CompilationStartAnalysisContext context)
    {
        if (AnalyzerUtilities.IsTestAssembly(context.Compilation))
        {
            return;
        }

        var directAuthCallers = new ConcurrentDictionary<IMethodSymbol, byte>(SymbolEqualityComparer.Default);
        var sameTypeCallees = new ConcurrentDictionary<IMethodSymbol, ConcurrentBag<IMethodSymbol>>(SymbolEqualityComparer.Default);
        var candidateActions = new ConcurrentBag<(IMethodSymbol Method, Location Location)>();

        context.RegisterOperationBlockAction(blockContext =>
        {
            if (blockContext.OwningSymbol is not IMethodSymbol method ||
                method.ContainingType is not INamedTypeSymbol containingType ||
                !IsTargetGlobalResourceController(containingType))
            {
                return;
            }

            var originalMethod = method.OriginalDefinition;
            var callsHelperDirectly = false;
            ConcurrentBag<IMethodSymbol>? callees = null;

            foreach (var root in blockContext.OperationBlocks)
            {
                foreach (var op in root.DescendantsAndSelf())
                {
                    if (op is not IInvocationOperation invocation)
                    {
                        continue;
                    }

                    var target = invocation.TargetMethod.ReducedFrom ?? invocation.TargetMethod;
                    if (target.ContainingType?.Name == "GlobalResourceAuthorizationHelper" &&
                        GlobalAuthHelperMethods.Contains(target.Name))
                    {
                        callsHelperDirectly = true;
                    }
                    else if (SymbolEqualityComparer.Default.Equals(target.ContainingType, containingType))
                    {
                        callees ??= sameTypeCallees.GetOrAdd(originalMethod, static _ => []);
                        callees.Add(target.OriginalDefinition);
                    }
                }
            }

            if (callsHelperDirectly)
            {
                directAuthCallers.TryAdd(originalMethod, 0);
            }

            if (method.DeclaredAccessibility == Accessibility.Public &&
                HasMutatingHttpAttribute(method, out var routeTemplates) &&
                !IsExemptAction(method, routeTemplates))
            {
                candidateActions.Add((originalMethod, method.Locations.FirstOrDefault() ?? Location.None));
            }
        });

        context.RegisterCompilationEndAction(endContext =>
        {
            foreach (var (actionMethod, location) in candidateActions)
            {
                if (ReachesDirectAuthCall(actionMethod, directAuthCallers, sameTypeCallees))
                {
                    continue;
                }

                endContext.ReportDiagnostic(Diagnostic.Create(
                    DiagnosticDescriptors.RequireGlobalResourceAuthOnGlobalMutations,
                    location,
                    actionMethod.Name,
                    actionMethod.ContainingType?.Name ?? "Unknown"));
            }
        });
    }

    private static bool ReachesDirectAuthCall(
        IMethodSymbol start,
        ConcurrentDictionary<IMethodSymbol, byte> directAuthCallers,
        ConcurrentDictionary<IMethodSymbol, ConcurrentBag<IMethodSymbol>> sameTypeCallees)
    {
        if (directAuthCallers.ContainsKey(start))
        {
            return true;
        }

        var visited = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default) { start };
        var queue = new Queue<(IMethodSymbol Method, int Depth)>();
        queue.Enqueue((start, 0));

        while (queue.Count > 0)
        {
            var (current, depth) = queue.Dequeue();
            if (depth >= 4 || !sameTypeCallees.TryGetValue(current, out var nextSet))
            {
                continue;
            }

            foreach (var next in nextSet)
            {
                if (directAuthCallers.ContainsKey(next))
                {
                    return true;
                }

                if (visited.Add(next))
                {
                    queue.Enqueue((next, depth + 1));
                }
            }
        }

        return false;
    }

    private static bool IsTargetGlobalResourceController(INamedTypeSymbol type)
    {
        if (!InheritsFromMerchelloApiControllerBase(type))
        {
            return false;
        }

        return GlobalResourceControllerNames.Contains(type.Name) ||
               type.Name.EndsWith("ProvidersApiController", StringComparison.Ordinal);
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

    private static bool HasMutatingHttpAttribute(IMethodSymbol method, out List<string> routeTemplates)
    {
        routeTemplates = [];
        var hasMutating = false;

        foreach (var attr in method.GetAttributes())
        {
            var attrName = attr.AttributeClass?.Name;
            if (attrName is null || !MutatingHttpAttributeNames.Contains(attrName))
            {
                continue;
            }

            hasMutating = true;
            if (attr.ConstructorArguments.Length > 0 && attr.ConstructorArguments[0].Value is string template)
            {
                routeTemplates.Add(template);
            }
        }

        return hasMutating;
    }

    private static bool IsExemptAction(IMethodSymbol method, List<string> routeTemplates)
    {
        if (method.GetAttributes().Any(a => a.AttributeClass?.Name == "StoreScopedMutationAttribute"))
        {
            return true;
        }

        if (method.Name.StartsWith("Preview", StringComparison.Ordinal) ||
            method.Name.StartsWith("Validate", StringComparison.Ordinal))
        {
            return true;
        }

        foreach (var template in routeTemplates)
        {
            if (template.EndsWith("/test", StringComparison.OrdinalIgnoreCase) ||
                template.IndexOf("/test/", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }

            // Product-level filter assignment routes on FiltersApiController mutate an individual product (CatalogWrite), not global filter definitions.
            if (method.ContainingType?.Name == "FiltersApiController" &&
                template.StartsWith("products/", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
