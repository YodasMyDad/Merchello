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
        "IAddressLookupProviderManager",
        "ISearchProviderManager",
        "IReviewProviderManager");

    // Every read on a provider manager is resolved through its per-store cache partition, so every lookup
    // (`Get*`: GetProviderAsync, GetProviderSettingAsync, GetCheckoutPreviewAsync, GetShippingTaxConfigurationAsync, ...;
    // `Acquire*`: AcquireActiveProviderLeaseAsync) must run inside the loaded entity's store scope.
    private static readonly string[] ProviderLookupMethodPrefixes = ["Get", "Acquire"];

    private static readonly ImmutableHashSet<string> EntityTypeNames = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "Invoice",
        "Order",
        "Payment",
        "Shipment",
        "Subscription",
        "DraftOrder",
        "GiftCard",
        "ProductReview",
        "ReviewInvitation",
        "Return",
        "Basket",
        "AbandonedCheckout",
        "ProductFeed",
        "DataSyncRun",
        "ProtocolSession",
        "WebhookSubscription");

    // Only calls on an IStoreContext receiver bind a store (see AnalyzerUtilities.HasStoreContextReceiver):
    // `ILogger.BeginScope` does not, and `BeginAllStoresScope` widens the scope instead of binding the entity's store.
    private static readonly ImmutableHashSet<string> StoreScopeBindingMethods = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "BeginScope",
        "BeginResolvedStoreScope",
        "ExecuteInStoreScopeAsync",
        "RunInEntityStoreScopeAsync",
        "ForEachStoreAsync");

    // Services/types whose ambient HTTP IStoreContext IS the authoritative store scope (active storefront checkout,
    // provider management, or direct store-scoped configuration endpoints).
    private static readonly ImmutableHashSet<string> AmbientStoreScopedTypes = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "CheckoutService",
        "BasketCalculationService",
        "CheckoutDiscountService",
        "PresentmentTotalsService",
        "CheckoutPaymentsOrchestrationService",
        "CheckoutSavedPaymentService",
        "CheckoutExpressPaymentService",
        "CheckoutSessionService",
        "StorefrontContextService",
        "StorefrontCatalogService",
        "ShippingService",
        "ShippingQuoteService",
        "TaxOrchestrationService",
        "ExchangeRateCache",
        "ProductFeedService",
        "ProductFeedCatalogPipeline",
        "DataSyncService",
        "InvoiceService",
        "InvoiceEditService",
        "OrderOpsService",
        "DraftOrderService",
        "GiftCardService",
        "ReturnService",
        "UcpFlowTestService",
        "UcpCheckoutService",
        "UcpProtocolAdapter",
        "StoreSetupService",
        "HealthCheckService",
        "BackInStockService",
        "AbandonedCheckoutService");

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

        if (!ShouldInspectType(containingType))
        {
            return;
        }

        var hasEntityParameter = owningMethod.Parameters.Any(p => IsTrackedEntity(p.Type));
        var earliestEntityDeclarationPos = hasEntityParameter ? -1 : int.MaxValue;
        var scopeBindings = new List<IInvocationOperation>();
        var providerLookups = new List<(IInvocationOperation Invocation, string TargetName)>();
        var disposeCalls = new List<(ILocalSymbol Local, IInvocationOperation Invocation)>();

        foreach (var root in context.OperationBlocks)
        {
            foreach (var op in root.DescendantsAndSelf())
            {
                if (IntroducesTrackedEntity(op))
                {
                    var pos = op.Syntax.SpanStart;
                    if (pos < earliestEntityDeclarationPos)
                    {
                        earliestEntityDeclarationPos = pos;
                    }
                }
                else if (op is IInvocationOperation invocation)
                {
                    var method = invocation.TargetMethod.ReducedFrom ?? invocation.TargetMethod;
                    if (StoreScopeBindingMethods.Contains(method.Name) &&
                        AnalyzerUtilities.HasStoreContextReceiver(invocation) &&
                        !IsEmptyGuidStoreScopeBinding(invocation, method.Name))
                    {
                        scopeBindings.Add(invocation);
                    }

                    if (method.Name is "Dispose" or "DisposeAsync" &&
                        invocation.Instance is ILocalReferenceOperation disposedLocal)
                    {
                        disposeCalls.Add((disposedLocal.Local, invocation));
                    }

                    if (IsProviderLookupMethodName(method.Name) &&
                        IsProviderManagerType(method.ContainingType))
                    {
                        providerLookups.Add((invocation, $"{method.ContainingType.Name}.{method.Name}"));
                    }
                }
            }
        }

        if (earliestEntityDeclarationPos == int.MaxValue || providerLookups.Count == 0)
        {
            return;
        }

        foreach (var (invocation, targetName) in providerLookups)
        {
            // Only flag when a tracked entity is already in scope prior to resolving the provider
            if (invocation.Syntax.SpanStart < earliestEntityDeclarationPos)
            {
                continue;
            }

            if (IsCoveredByActiveStoreScopeBinding(invocation, scopeBindings, disposeCalls))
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

    private static bool ShouldInspectType(INamedTypeSymbol type)
    {
        if (IsProviderManagerType(type) ||
            type.Name.EndsWith("ProviderManager", StringComparison.Ordinal) ||
            type.Name.EndsWith("Controller", StringComparison.Ordinal) ||
            AmbientStoreScopedTypes.Contains(type.Name))
        {
            return false;
        }

        if (IsMerchelloNotificationHandler(type) || IsBackgroundService(type))
        {
            return true;
        }

        // Inspect any Merchello service/processor/helper that injects a *ProviderManager
        var ns = type.ContainingNamespace?.ToDisplayString() ?? string.Empty;
        if (!ns.StartsWith("Merchello.", StringComparison.Ordinal))
        {
            return false;
        }

        foreach (var ctor in type.InstanceConstructors)
        {
            if (ctor.Parameters.Any(p => p.Type is INamedTypeSymbol named && IsProviderManagerType(named)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsEmptyGuidStoreScopeBinding(IInvocationOperation invocation, string methodName)
    {
        if (methodName != "BeginScope" || invocation.Arguments.Length == 0)
        {
            return false;
        }

        var firstArg = AnalyzerUtilities.UnwrapConversions(invocation.Arguments[0].Value);
        if (firstArg is IFieldReferenceOperation { Field.Name: "Empty" } fieldRef &&
            fieldRef.Field.ContainingType?.ToDisplayString() == "System.Guid")
        {
            return true;
        }

        if (firstArg is IDefaultValueOperation defaultVal &&
            defaultVal.Type?.ToDisplayString() == "System.Guid")
        {
            return true;
        }

        return false;
    }

    private static bool IsCoveredByActiveStoreScopeBinding(
        IInvocationOperation providerLookup,
        List<IInvocationOperation> scopeBindings,
        List<(ILocalSymbol Local, IInvocationOperation Invocation)> disposeCalls)
    {
        var lookupPos = providerLookup.Syntax.SpanStart;

        foreach (var binding in scopeBindings)
        {
            // A binding executed AFTER the provider lookup cannot protect the lookup
            if (binding.Syntax.SpanStart >= lookupPos)
            {
                continue;
            }

            // Callback-style helper (ExecuteInStoreScopeAsync / ForEachStoreAsync) covers any lookup inside its span
            var methodName = (binding.TargetMethod.ReducedFrom ?? binding.TargetMethod).Name;
            if (methodName is "ExecuteInStoreScopeAsync" or "RunInEntityStoreScopeAsync" or "ForEachStoreAsync")
            {
                if (binding.Syntax.Span.Contains(providerLookup.Syntax.Span))
                {
                    return true;
                }

                continue;
            }

            // If the binding is assigned to a local that was explicitly disposed before the lookup, it no longer covers the lookup
            var boundLocal = FindAssignedLocal(binding);
            if (boundLocal is not null && IsDisposedBeforeLookup(boundLocal, binding.Syntax.SpanStart, providerLookup, disposeCalls))
            {
                continue;
            }

            // If the binding is the resource of a braced `using (...) { ... }` block, the lookup MUST be inside that block's span
            var enclosingUsing = FindEnclosingBracedUsingForResource(binding);
            if (enclosingUsing is not null)
            {
                if (enclosingUsing.Body.Syntax.Span.Contains(providerLookup.Syntax.Span))
                {
                    return true;
                }

                // Scope was already disposed before lookup!
                continue;
            }

            // For `using var scope = ...;` (IUsingDeclarationOperation) or `ResolveStoreScopeTargetAsync`,
            // verify the lookup resides within the same enclosing block
            var bindingBlock = FindEnclosingBlock(binding);
            if (bindingBlock is null || bindingBlock.Syntax.Span.Contains(providerLookup.Syntax.Span))
            {
                return true;
            }
        }

        return false;
    }

    private static ILocalSymbol? FindAssignedLocal(IInvocationOperation binding)
    {
        var current = binding.Parent;
        while (current is IConversionOperation or IParenthesizedOperation or IAwaitOperation)
        {
            current = current.Parent;
        }

        return current switch
        {
            IVariableInitializerOperation { Parent: IVariableDeclaratorOperation declarator } => declarator.Symbol,
            ISimpleAssignmentOperation { Target: ILocalReferenceOperation localRef } => localRef.Local,
            _ => null
        };
    }

    private static bool IsDisposedBeforeLookup(
        ILocalSymbol boundLocal,
        int bindingStart,
        IInvocationOperation providerLookup,
        List<(ILocalSymbol Local, IInvocationOperation Invocation)> disposeCalls)
    {
        var lookupStart = providerLookup.Syntax.SpanStart;
        foreach (var (local, disposeInv) in disposeCalls)
        {
            if (!SymbolEqualityComparer.Default.Equals(local, boundLocal))
            {
                continue;
            }

            var disposeStart = disposeInv.Syntax.SpanStart;
            if (disposeStart > bindingStart &&
                disposeStart < lookupStart &&
                !NoMultipleExecuteWithContextOnSameScopeAnalyzer.AreMutuallyExclusive(disposeInv, providerLookup))
            {
                return true;
            }
        }

        return false;
    }

    private static IUsingOperation? FindEnclosingBracedUsingForResource(IOperation op)
    {
        var current = op.Parent;
        while (current is not null)
        {
            if (current is IUsingOperation usingOp &&
                usingOp.Resources.Syntax.Span.Contains(op.Syntax.Span))
            {
                return usingOp;
            }

            if (current is IBlockOperation)
            {
                return null;
            }

            current = current.Parent;
        }

        return null;
    }

    private static IBlockOperation? FindEnclosingBlock(IOperation op)
    {
        var current = op.Parent;
        while (current is not null)
        {
            if (current is IBlockOperation block)
            {
                return block;
            }

            current = current.Parent;
        }

        return null;
    }

    private static bool IsBackgroundService(INamedTypeSymbol type)
    {
        for (var cur = type.BaseType; cur is not null; cur = cur.BaseType)
        {
            if (cur.Name == "BackgroundService")
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsMerchelloNotificationHandler(INamedTypeSymbol type)
    {
        return type.AllInterfaces.Any(i =>
            i.Name is "INotificationAsyncHandler" or "INotificationHandler" &&
            i.IsGenericType &&
            i.TypeArguments.Length == 1 &&
            (i.TypeArguments[0].ContainingNamespace?.ToDisplayString() ?? string.Empty).StartsWith("Merchello.", StringComparison.Ordinal));
    }

    // An entity enters the method through a local (`var invoice = ...`, `foreach (var order in ...)`), a pattern
    // (`if (o is Invoice invoice)`), or a member access that yields one (`notification.Invoice`).
    private static bool IntroducesTrackedEntity(IOperation op)
        => op switch
        {
            IVariableDeclaratorOperation declarator => IsTrackedEntity(declarator.Symbol.Type),
            IDeclarationPatternOperation { DeclaredSymbol: ILocalSymbol local } => IsTrackedEntity(local.Type),
            IRecursivePatternOperation { DeclaredSymbol: ILocalSymbol local } => IsTrackedEntity(local.Type),
            IPropertyReferenceOperation propertyReference => IsTrackedEntity(propertyReference.Property.Type),
            IFieldReferenceOperation fieldReference => IsTrackedEntity(fieldReference.Field.Type),
            _ => false
        };

    private static bool IsProviderLookupMethodName(string methodName)
    {
        foreach (var prefix in ProviderLookupMethodPrefixes)
        {
            if (methodName.StartsWith(prefix, StringComparison.Ordinal) &&
                methodName.Length > prefix.Length &&
                char.IsUpper(methodName[prefix.Length]))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsTrackedEntity(ITypeSymbol? type)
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
