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
public sealed class RequireStoreScopeOnProviderManagerCallForEntityAnalyzer : DiagnosticAnalyzer
{
    private static readonly ImmutableHashSet<string> ProviderManagerInterfaceNames = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "IPaymentProviderManager",
        "IFulfilmentProviderManager",
        "ITaxProviderManager",
        "IShippingProviderManager",
        "IExchangeRateProviderManager",
        "IAddressLookupProviderManager");

    private static readonly ImmutableHashSet<string> ProviderLookupMethods = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "GetProviderAsync",
        "GetConfiguredProviderAsync",
        "GetActiveProviderAsync");

    private static readonly ImmutableHashSet<string> EntityTypeNames = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "Invoice",
        "Order");

    private static readonly ImmutableHashSet<string> StoreScopeBindingMethods = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "BeginScope",
        "BeginResolvedStoreScope",
        "ResolveStoreScopeTargetAsync",
        "ExecuteInStoreScopeAsync");

    // Post-checkout / webhook / handler / background-job service types where ambient store context
    // may be AllStoresScope or null and must be bound to the loaded Invoice/Order StoreId.
    private static readonly ImmutableHashSet<string> TargetServiceNames = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "PaymentService",
        "PaymentLinkService",
        "FulfilmentService",
        "TaxTransactionLifecycleHandler",
        "SubscriptionCheckoutHandler",
        "UcpOrderWebhookHandler");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics
        => [DiagnosticDescriptors.RequireStoreScopeOnProviderManagerCallForEntity];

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

        if (!TargetServiceNames.Contains(containingType.Name) &&
            !IsMerchelloNotificationHandler(containingType))
        {
            return;
        }

        var hasEntityParameter = owningMethod.Parameters.Any(p => IsInvoiceOrOrder(p.Type));
        var earliestEntityDeclarationPos = hasEntityParameter ? -1 : int.MaxValue;
        var hasStoreScopeBinding = false;
        var providerLookups = new List<(IInvocationOperation Invocation, string TargetName)>();

        foreach (var root in context.OperationBlocks)
        {
            foreach (var op in root.DescendantsAndSelf())
            {
                if (op is IVariableDeclaratorOperation declarator && IsInvoiceOrOrder(declarator.Symbol.Type))
                {
                    var pos = declarator.Syntax.SpanStart;
                    if (pos < earliestEntityDeclarationPos)
                    {
                        earliestEntityDeclarationPos = pos;
                    }
                }
                else if (op is IInvocationOperation invocation)
                {
                    var method = invocation.TargetMethod.ReducedFrom ?? invocation.TargetMethod;
                    if (StoreScopeBindingMethods.Contains(method.Name))
                    {
                        hasStoreScopeBinding = true;
                    }

                    if (ProviderLookupMethods.Contains(method.Name) &&
                        IsProviderManagerType(method.ContainingType))
                    {
                        providerLookups.Add((invocation, $"{method.ContainingType.Name}.{method.Name}"));
                    }
                }
            }
        }

        if (earliestEntityDeclarationPos == int.MaxValue || hasStoreScopeBinding || providerLookups.Count == 0)
        {
            return;
        }

        foreach (var (invocation, targetName) in providerLookups)
        {
            // Only flag when an Invoice/Order is already in scope prior to resolving the provider
            if (invocation.Syntax.SpanStart < earliestEntityDeclarationPos)
            {
                continue;
            }

            context.ReportDiagnostic(Diagnostic.Create(
                DiagnosticDescriptors.RequireStoreScopeOnProviderManagerCallForEntity,
                invocation.Syntax.GetLocation(),
                $"{containingType.Name}.{owningMethod.Name}",
                targetName));
        }
    }

    private static bool IsMerchelloNotificationHandler(INamedTypeSymbol type)
    {
        return type.AllInterfaces.Any(i =>
            i.Name is "INotificationAsyncHandler" or "INotificationHandler" &&
            i.IsGenericType &&
            i.TypeArguments.Length == 1 &&
            (i.TypeArguments[0].ContainingNamespace?.ToDisplayString() ?? string.Empty).StartsWith("Merchello.", StringComparison.Ordinal));
    }

    private static bool IsInvoiceOrOrder(ITypeSymbol? type)
    {
        if (type is null)
        {
            return false;
        }

        if (EntityTypeNames.Contains(type.Name))
        {
            var ns = type.ContainingNamespace?.ToDisplayString() ?? string.Empty;
            return ns.IndexOf("Accounting.Models", StringComparison.Ordinal) >= 0 ||
                   ns.StartsWith("Merchello.", StringComparison.Ordinal);
        }

        return false;
    }

    private static bool IsProviderManagerType(INamedTypeSymbol? type)
    {
        if (type is null)
        {
            return false;
        }

        if (ProviderManagerInterfaceNames.Contains(type.Name))
        {
            return true;
        }

        foreach (var iface in type.AllInterfaces)
        {
            if (ProviderManagerInterfaceNames.Contains(iface.Name))
            {
                return true;
            }
        }

        return false;
    }
}
