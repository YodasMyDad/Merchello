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
public sealed class RequireStorefrontCsrfOnMutatingActionAnalyzer : DiagnosticAnalyzer
{
    private static readonly ImmutableHashSet<string> MutatingHttpAttributeNames = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "HttpPostAttribute",
        "HttpPutAttribute",
        "HttpDeleteAttribute",
        "HttpPatchAttribute");

    private static readonly ImmutableHashSet<string> ExemptControllerNames = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "PaymentWebhookController",
        "FulfilmentWebhookController",
        "UcpCartController",
        "UcpCatalogController",
        "UcpCheckoutSessionsController",
        "UcpOrdersController",
        "McpEndpointController",
        "McpOAuthController",
        "BackInStockUnsubscribeController",
        "CheckoutRecoveryUnsubscribeController",
        "CustomerMarketingConsentController",
        "CheckoutLogApiController");

    private static readonly ImmutableHashSet<string> AllMutationsRequireCsrfControllers = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "CustomerAccountApiController",
        "StorefrontSavedPaymentMethodsController",
        "PostPurchaseUpsellController",
        "CustomerAccountActivationController",
        "OrderStatusController");

    private static readonly ImmutableHashSet<string> ExemptActionKeys = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "CheckoutPaymentsApiController.WorldPayThreeDsReturn",
        "CheckoutPaymentsApiController.OpayoThreeDsReturn",
        "DraftOrderCheckoutController.StartDraftCheckout");

    private static readonly ImmutableHashSet<string> CsrfAttributeNames = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "ValidateAntiForgeryTokenAttribute",
        "AutoValidateAntiforgeryTokenAttribute",
        "ValidateStorefrontCsrfAttribute",
        "IgnoreAntiforgeryTokenAttribute");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics
        => [DiagnosticDescriptors.RequireStorefrontCsrfOnMutatingAction];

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

        var controllerBaseType = AnalyzerUtilities.GetType(context.Compilation, "Microsoft.AspNetCore.Mvc.ControllerBase");
        var directCsrfCallers = new ConcurrentDictionary<IMethodSymbol, byte>(SymbolEqualityComparer.Default);
        var sameTypeCallees = new ConcurrentDictionary<IMethodSymbol, ConcurrentBag<IMethodSymbol>>(SymbolEqualityComparer.Default);
        var candidateActions = new ConcurrentBag<(IMethodSymbol Method, string ActionKey, Location Location)>();

        context.RegisterOperationBlockAction(blockContext =>
        {
            if (blockContext.OwningSymbol is not IMethodSymbol method ||
                method.ContainingType is not INamedTypeSymbol containingType)
            {
                return;
            }

            if (!AnalyzerUtilities.IsControllerType(containingType, controllerBaseType) ||
                InheritsFromMerchelloApiControllerBase(containingType) ||
                ExemptControllerNames.Contains(containingType.Name))
            {
                return;
            }

            var originalMethod = method.OriginalDefinition;
            var callsCsrfDirectly = false;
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
                    if ((target.ContainingType?.Name == "StorefrontCsrfValidator" && target.Name == "ValidateAsync") ||
                        (target.ContainingType?.Name == "IAntiforgery" && target.Name == "ValidateRequestAsync"))
                    {
                        callsCsrfDirectly = true;
                    }
                    else if (SymbolEqualityComparer.Default.Equals(target.ContainingType, containingType))
                    {
                        callees ??= sameTypeCallees.GetOrAdd(originalMethod, static _ => []);
                        callees.Add(target.OriginalDefinition);
                    }
                }
            }

            if (callsCsrfDirectly)
            {
                directCsrfCallers.TryAdd(originalMethod, 0);
            }

            if (method.DeclaredAccessibility != Accessibility.Public)
            {
                return;
            }

            var mutatingAttrs = GetMutatingHttpAttributeNames(method);
            if (mutatingAttrs.Count == 0)
            {
                return;
            }

            var actionKey = $"{containingType.Name}.{method.Name}";
            if (ExemptActionKeys.Contains(actionKey) ||
                HasCsrfAttribute(method) ||
                HasCsrfAttribute(containingType))
            {
                return;
            }

            var requiresCsrf = AllMutationsRequireCsrfControllers.Contains(containingType.Name) ||
                               IsSimpleRequestEligiblePost(containingType, method, mutatingAttrs);
            if (requiresCsrf)
            {
                candidateActions.Add((originalMethod, actionKey, method.Locations.FirstOrDefault() ?? Location.None));
            }
        });

        context.RegisterCompilationEndAction(endContext =>
        {
            foreach (var (actionMethod, actionKey, location) in candidateActions)
            {
                if (ReachesDirectCsrfCall(actionMethod, directCsrfCallers, sameTypeCallees))
                {
                    continue;
                }

                endContext.ReportDiagnostic(Diagnostic.Create(
                    DiagnosticDescriptors.RequireStorefrontCsrfOnMutatingAction,
                    location,
                    actionKey));
            }
        });
    }

    private static bool ReachesDirectCsrfCall(
        IMethodSymbol start,
        ConcurrentDictionary<IMethodSymbol, byte> directCsrfCallers,
        ConcurrentDictionary<IMethodSymbol, ConcurrentBag<IMethodSymbol>> sameTypeCallees)
    {
        if (directCsrfCallers.ContainsKey(start))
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
                if (directCsrfCallers.ContainsKey(next))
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

    private static List<string> GetMutatingHttpAttributeNames(IMethodSymbol method)
    {
        var result = new List<string>();
        foreach (var attr in method.GetAttributes())
        {
            var name = attr.AttributeClass?.Name;
            if (name is not null && MutatingHttpAttributeNames.Contains(name))
            {
                result.Add(name);
            }
        }

        return result;
    }

    private static bool HasCsrfAttribute(ISymbol symbol)
        => symbol.GetAttributes().Any(a => a.AttributeClass?.Name is { } name && CsrfAttributeNames.Contains(name));

    private static bool IsSimpleRequestEligiblePost(
        INamedTypeSymbol controllerType,
        IMethodSymbol method,
        List<string> mutatingAttrs)
    {
        if (!mutatingAttrs.Contains("HttpPostAttribute"))
        {
            return false;
        }

        var isApiController = controllerType.GetAttributes()
            .Any(a => a.AttributeClass?.Name == "ApiControllerAttribute");
        if (!isApiController)
        {
            return true;
        }

        var hasRequiredNonNullableJsonBody = false;
        foreach (var param in method.Parameters)
        {
            if (param.Type.Name is "IFormFile" or "IFormFileCollection")
            {
                return true;
            }

            if (param.GetAttributes().Any(a => a.AttributeClass?.Name == "FromFormAttribute"))
            {
                return true;
            }

            if (param.GetAttributes().Any(a => a.AttributeClass?.Name == "FromBodyAttribute"))
            {
                if (!param.HasExplicitDefaultValue && param.NullableAnnotation != NullableAnnotation.Annotated)
                {
                    hasRequiredNonNullableJsonBody = true;
                }
            }
        }

        return !hasRequiredNonNullableJsonBody;
    }
}
