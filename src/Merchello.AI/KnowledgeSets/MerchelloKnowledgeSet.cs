using Merchello.AI.Constants;
using Umbraco.AI.Core.Contexts.KnowledgeSets;

namespace Merchello.AI.KnowledgeSets;

/// <summary>
/// Built-in Umbraco.AI Knowledge Set describing Merchello's ecommerce domain model,
/// pricing and multi-currency conventions, orders, and content authoring guidelines.
/// Auto-discovered by Umbraco.AI and surfaced on demand to Prompts and Copilot.
/// </summary>
[AIKnowledgeSet(
    MerchelloAIConstants.KnowledgeSetId,
    "Merchello Commerce",
    Description = "Merchello ecommerce domain model: products, variants, add-on options, orders, multi-currency pricing, inventory, and promotional campaigns.",
    Icon = "icon-shopping-basket")]
public sealed class MerchelloKnowledgeSet : AIKnowledgeSetBase
{
    public override Task<IReadOnlyList<AIKnowledgeSetItem>> GetItemsAsync(
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<AIKnowledgeSetItem> items =
        [
            AIKnowledgeSetItem.FromContent(
                key: "catalog-and-variants",
                name: "Merchello Catalog, Products, Variants & Options",
                description: "How ProductRoot, Product variants, variant options vs add-on options, digital products, and Umbraco Element Type custom properties work in Merchello.",
                content: """
                    # Merchello Catalog Model

                    - **ProductRoot** is the parent product entity. It owns the shared product name (`rootName`), rich text `description` (TipTap/Umbraco RTE), SEO fields (`pageTitle`, `metaDescription`, `rootUrl`, `canonicalUrl`, `noIndex`), `taxGroupId`, `productTypeId`, `productOptions`, `rootImages`, shopping feed defaults (`shoppingFeedBrand`, `shoppingFeedCondition`, `googleShoppingFeedCategory`), and optional Umbraco **Element Type** custom properties.
                    - **Product (Variant)** represents each purchasable SKU under a `ProductRoot`. Single-variant products have one default `Product`; multi-variant products generate one `Product` per combination of variant options. Each variant owns `sku`, `price`, `costOfGoods`, `onSale`, `previousPrice`, `gtin`, `hsCode`, `availableForPurchase`, `canPurchase`, and per-warehouse inventory.
                    - **Product Options**:
                      - `IsVariant = true` (default): generates distinct SKU variants (e.g., Size, Color).
                      - `IsVariant = false`: creates add-on options (`priceAdjustment`, `costAdjustment`, `skuSuffix`) selected alongside a variant without exploding the SKU matrix (e.g., Gift Wrapping, Extended Warranty).
                    - **Digital Products**: Do not require shipping or warehouse stock and use add-on options (`IsVariant = false`) rather than physical variants.
                    - **Copywriting & SEO conventions**:
                      - Keep `pageTitle` concise (~50-60 characters) with the primary product name and key differentiator.
                      - Keep `metaDescription` compelling (~140-160 characters) highlighting value, material/use-case, and call to action without stuffing keywords.
                      - Format `description` in clean semantic HTML paragraphs and bullet lists suitable for TipTap rich text editors (no raw inline styles or scripts).
                    """),
            AIKnowledgeSetItem.FromContent(
                key: "orders-payments-fulfilment",
                name: "Merchello Orders, Invoices, Payments, Subscriptions & Fulfilment",
                description: "Relationship between Invoices, multi-warehouse Orders, Custom Order Sub-Statuses, Draft Orders, Subscriptions, LineItems, PaymentStatus, Shipments, and Fulfilment.",
                content: """
                    # Orders, Invoices, Subscriptions & Fulfilment

                    - **Invoice** is the financial record created from a customer checkout (or manual/draft order). It holds customer billing/shipping addresses, `invoiceNumber`, currency totals (`subTotal`, `discount`, `tax`, `total`), `payments`, and `source` (`web`, `ucp`, `api`, `pos`, `draft`, `mobile`, `import`, `other`).
                    - **Order** is a fulfillment unit under an `Invoice`. One `Invoice` can contain multiple `Order` records when items ship from different warehouses or vendor groups. Each `Order` tracks canonical `status` (`Pending`, `ReadyToFulfill`, `Processing`, `PartiallyShipped`, `Shipped`, `Completed`, `Cancelled`, `OnHold`), an optional merchant-defined **Custom Order Sub-Status** (`customOrderStatusAlias` / `customOrderStatusName`), shipping method, `lineItems`, and `shipments`.
                    - **Draft Orders (B2B Quotes)**: Pre-checkout quotes managed via `merchello_search_draft_orders` and `merchello_get_draft_order` with shareable payment links that convert into live invoices upon payment.
                    - **Subscriptions**: Recurring billing plans tracked via `merchello_search_subscriptions` (with statuses `Trialing`, `Active`, `PastDue`, `Paused`, `Cancelled`, `Ended`, `Unpaid` and store-currency MRR reporting).
                    - **Payment Status** (`Unpaid`, `AwaitingPayment`, `PartiallyPaid`, `Paid`, `PartiallyRefunded`, `Refunded`) is always computed from `Invoice.Payments` against `Invoice.Total` via `IPaymentService.CalculatePaymentStatus()`.
                    - **Inventory Lifecycle**: Reserve (`Reserved += qty`) at order creation → Allocate/Ship (`Stock -= qty`, `Reserved -= qty`) on shipment → Release (`Reserved -= qty`) on cancellation.
                    """),
            AIKnowledgeSetItem.FromContent(
                key: "pricing-currency-promotions",
                name: "Merchello Multi-Store, Markets, Pricing, Tax, Discounts & Gift Cards",
                description: "How Multi-Store scoping, Markets, fixed Price Lists, Gross Pricing/B2B VAT stripping, Discounts, Gift Cards, and Upsells work.",
                content: """
                    # Multi-Store, Markets, Pricing & Promotions

                    - **Multi-Store Scoping**: Use `merchello_list_stores` to discover accessible stores (`storeId`, `storeKey`, currency, domains). Every store-scoped Merchello AI tool accepts an optional `storeKey` (store key slug or store GUID) to query a specific store without changing the Backoffice active store.
                    - **Store Currency vs Presentment Currency & Markets**: Catalog prices and reporting are stored in the store's base currency (`StoreCurrencyCode`). Regional **Markets** and fixed **Price Lists** (`merchello_list_markets`) configure per-country currencies, rounding rules, percentage adjustments, and fixed presentment prices with zero FX rounding drift. At invoice creation `PricingExchangeRate` is locked and `*InStoreCurrency` reporting fields are recorded.
                    - **Gross Pricing & B2B VAT Stripping**: Under `PricesIncludeTax`, VAT is backed out via `net = Round(gross / (1 + rate))`, `tax = gross - net` after discounts; authenticated tax-exempt B2B customers have embedded home VAT stripped on both products and gross shipping.
                    - **Discounts & Gift Cards**: Discounts support `Code` and `Automatic` methods (`AmountOffProducts`, `AmountOffOrder`, `BuyXGetY`, `FreeShipping`) with lifecycle statuses (`Draft`, `Active`, `Scheduled`, `Expired`, `Disabled`). Gift cards (`merchello_search_gift_cards`, `merchello_get_gift_card`) track balances and redemptions while strictly masking raw codes and PINs.
                    - **Upsells & Email Configurations**: Rule-based product recommendations across product, basket, checkout, and post-purchase surfaces; event-driven transactional emails built with Razor + MJML templates.
                    """),
            AIKnowledgeSetItem.FromContent(
                key: "setup-datasync-and-mcp-handoff",
                name: "Merchello Guided Setup, DataSync Import Staging & Zero-Secret Provider Handoff",
                description: "Safe human-in-the-loop setup workflow, DataSync product import staging, and zero-secret payment/shipping/tax provider handoffs.",
                content: """
                    # Guided Setup, DataSync Staging & Zero-Secret Security

                    - **Never Ask For Secrets in Chat**: Payment API keys, webhook signing secrets, carrier tokens, and SMTP/SFTP passwords (`IsSensitive = true`) MUST NEVER be entered in AI chat. Always use `merchello_stage_provider_handoff` to stage non-sensitive settings and hand the merchant a secure Backoffice handoff link where secrets are entered directly and encrypted via `IProviderSettingsProtector`.
                    - **Human-in-the-Loop Proposals**: Setup mutations (`merchello_stage_store_setup`, `merchello_stage_provider_handoff`) create short-lived `Pending` proposals with deterministic before/after diff previews, typed confirmations, and optimistic concurrency (`SnapshotHash`). Live changes apply only when an authorized merchant reviews and confirms inside Umbraco Backoffice.
                    - **DataSync Product Imports**: Use `merchello_stage_product_import` to turn structured product lists or CSVs into validated, uncommitted `DataSyncSession`s. The merchant reviews the validation grid inside **Merchello > Import & Export** and clicks **Commit** (with built-in **Revert**).
                    - **Store Settings Single-Owner Model**: Merchant-facing settings (store identity, currency, tax display, low-stock threshold, policies, checkout branding, MCP toggles) live in Backoffice (`Merchello > Settings`), while infrastructure settings live in `appsettings.json`.
                    """)
        ];

        return Task.FromResult(items);
    }
}
