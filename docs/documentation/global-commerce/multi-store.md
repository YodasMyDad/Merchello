---
title: Multi-Store Guide
description: Run multiple regional brands, B2B/B2C storefronts, currencies, domains, and provider credentials from a single Umbraco installation with zero extra licensing fees.
---

# Multi-Store Guide

Scaling from one brand to regional storefronts (UK, EU, US) or separate B2C and B2B portals shouldn't mean maintaining separate Umbraco databases—or paying per-domain license fees.

Merchello's **Multi-Store architecture** lets you manage unlimited stores inside one Umbraco installation while staying completely invisible on single-store sites (the Backoffice Store Switcher only appears once you have 2 or more active stores).

## Request Resolution &amp; Isolation Flow

```mermaid
flowchart TD
    Req["Incoming HTTP Request / API Call / Background Job"] --> H1{"1. Explicit Header/Query?\nX-Merchello-Store or ?storeId="}
    H1 -- Yes --> Scoped["IStoreContext\nActive StoreId &amp; StoreKey"]
    H1 -- No --> H2{"2. Umbraco Root / Store Picker\nMerchello.PropertyEditorUi.StorePicker"}
    H2 -- Yes --> Scoped
    H2 -- No --> H3{"3. Domain + Path Prefix\nuk.brand.com or brand.com/de"}
    H3 -- Yes --> Scoped
    H3 -- No --> Def["4. Default Store (storeKey: 'default')"]
    Def --> Scoped
    Scoped --> Iso["Store-Isolated Services:\nSettings, Markets, Providers, Webhooks,\nCache Keys (merchello:s:{id}:...), RBAC"]
```

## Shared vs. Store-Scoped Mental Model

| Scope | What Belongs Here | Why |
| --- | --- | --- |
| **Shared (with optional Store restrictions)** | Products (`ProductRoot`/`Product`), Warehouses, Customers, Tax Groups | Share one master catalog and inventory pool across brands, or restrict specific stores to assigned products/warehouses (`RestrictCatalogToAssignedProducts`, `RestrictWarehousesToAssigned`). |
| **Store-Scoped** | Store Settings (currency, gross/net tax, branding, invoice prefix), Domains, Markets &amp; Price Lists, Baskets, Invoices, Orders, Draft Orders, Gift Cards, Subscriptions, Discounts, Upsells, Email Templates, Webhooks, Custom Order Statuses, Document Templates | Each brand/region keeps clean financial separation, its own numbering (`UK-0001` vs `US-0001`), its own emails, and isolated analytics. |
| **Global + Store Override** | Payment, Shipping, Tax, Fulfilment, and Exchange Rate Providers | Configure credentials once globally and share them across stores, or override any provider per store (for example, distinct Stripe accounts for UK Ltd vs. US Inc). |

## Merchant Setup (Backoffice First)

1. Open **Merchello &gt; Settings &gt; Stores** and click **Add Store**.
2. Enter a unique **Store Key** (e.g., `uk`, `eu`, `b2b`), **Display Name**, **Base Currency**, and **Default Shipping Country**—optionally cloning non-secret settings and templates from an existing store.
3. Bind **Hostnames / Path Prefixes** (e.g., `uk.example.com` or `example.com/uk`) or attach a **Merchello Store Picker** property (`Merchello.PropertyEditorUi.StorePicker`) to your Umbraco site root Document Type.
4. Once 2+ active stores exist, the **Store Switcher** appears pinned at the top of the Merchello sidebar so staff can switch context cleanly—or select **All Stores** when authorized. Workspaces with unsaved changes can intercept switches via the cancelable `merchello:before-store-change` window event, and Backoffice SignalR hubs (`MerchelloPresenceHub`, `MerchelloDataSyncHub`) automatically reconnect scoped with `?storeId=` when the active store changes.
5. Configure **Per-Store Staff Access** by assigning allowed **Umbraco User Groups** on each store (`AllowedUserGroupKeys`). Empty = all Merchello-authorized staff can access that store.

!!! warning "Store-Scoped Inbound Webhooks"
    When using a **Store Override** payment or fulfilment provider (e.g., a separate Stripe account for your EU store), register the store-scoped webhook URL with the gateway:
    `/umbraco/merchello/webhooks/payments/{providerAlias}/{storeKey}`
    so Merchello validates signatures against that exact store's isolated webhook secret.

## Developer Customization (C#)

### Scoping Background Work or Custom Services to a Store

```csharp
public class CustomStoreReportJob(
    IMerchelloMultiStoreService multiStoreService,
    IStoreContext storeContext,
    IMerchelloStoreSettingsService storeSettingsService)
{
    public async Task RunForAllStoresAsync(CancellationToken ct)
    {
        var stores = await multiStoreService.GetAllStoresAsync(includeInactive: false, ct);
        foreach (var store in stores)
        {
            using (storeContext.BeginScope(store.Id, store.StoreKey, store.IsDefault))
            {
                var settings = await storeSettingsService.GetRuntimeSettingsAsync(ct);
                // Runs completely isolated to `store` (settings, providers, cache keys)
            }
        }
    }
}
```

### Multi-Store AI &amp; Automation

- **`Umbraco.AI`:** Every Merchello Copilot tool accepts optional `storeKey` / `storeId` filtering and enforces per-store User Group access via `IMerchelloAIToolAuthorizer`.
- **`Umbraco.Automate`:** All 36 triggers expose `StoreId` &amp; `StoreKey` outputs with an optional `StoreId` trigger filter (leave blank to match all stores), `MerchelloAutomateAuthorizationMiddleware` enforces per-store User Group access across all 30 actions, and store-targeted actions (such as `Pause Subscription` and `Cancel Subscription`) accept an optional `StoreId` setting using the built-in **Store Picker**.

## Related Guides

- [Markets &amp; Fixed Price Lists](markets-and-price-lists.md)
- [Multi-Language &amp; Localization](multi-language.md)
- [Config Sync, uSync &amp; Deploy](../extending/config-sync-and-devops.md)
- [Permissions &amp; Roles (RBAC)](../store-configuration/permissions-and-rbac.md)
