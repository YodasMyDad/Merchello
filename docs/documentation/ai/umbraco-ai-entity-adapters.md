---
title: Entity Adapters & Prompts
description: Reference for Merchello's 6 Umbraco.AI frontend and backend entity adapters, Product Type subtypes, TipTap AI toolbar support, and staged property editing.
---

# Umbraco.AI Entity Adapters & Prompts

Entity adapters bridge Merchello's Backoffice workspaces with Umbraco.AI's **Prompts** and **Contextual Copilot**, allowing an LLM to inspect the currently open Merchello record and—for editorial entities—stage structured property changes directly into the open editor form for review before clicking **Save**.

## Supported Entities Matrix

| Entity | Entity Type Alias | Backend Adapter | Contextual Read | Staged AI Edits & Save | Prompt Subtypes |
| --- | --- | --- | --- | --- | --- |
| **Products** | `merchello-products` | `MerchelloProductEntityAdapter` | Root metadata, TipTap description, SEO fields, options, variants, Element Type properties | Yes (`rootName`, `description`, `pageTitle`, `metaDescription`, `rootUrl`, `canonicalUrl`, shopping feed fields, plus custom Element Type properties) | **Yes** — scoped by **Merchello Product Type** |
| **Orders / Invoices** | `merchello-orders` | `MerchelloOrderEntityAdapter` | Invoice number, totals (presentment & store currency), payment status, fulfillment orders, line items *(zero payment secrets)* | Read-only (financial ledger protection) | — |
| **Customer Segments** | `merchello-customers` | `MerchelloCustomerEntityAdapter` | Segment name, type (`Manual`/`Automated`), criteria, match mode, member count | Read-only | — |
| **Discounts** | `merchello-discounts` | `MerchelloDiscountEntityAdapter` | Rules, method (`Code`/`Automatic`), schedule, usage limits, status | Yes (`name`, `description`, `code`, `value`, `feedAutoDiscountName`) | — |
| **Emails** | `merchello-emails` | `MerchelloEmailEntityAdapter` | Topic, template path, enabled state, delivery stats | Yes (`name`, `subjectExpression`, `description`) | — |
| **Upsells** | `merchello-upsells` | `MerchelloUpsellEntityAdapter` | Trigger rules, placement locations, status, analytics summary | Yes (`name`, `heading`, `message`, `description`) | — |

## How Frontend & Backend Adapters Pair Together

### 1. Zero-Dependency Frontend Manifests (`src/Merchello/Client/src/ai/`)

Core `Umbraco.Community.Merchello` registers six `uaiEntityAdapter` manifests in `src/ai/manifest.ts` using local TypeScript interface mirrors (`uai-entity-adapter.types.ts`) so Merchello's client bundle has zero npm dependency on `@umbraco-ai/*`:

- `Merchello.AI.EntityAdapter.Product`
- `Merchello.AI.EntityAdapter.Order`
- `Merchello.AI.EntityAdapter.Customer`
- `Merchello.AI.EntityAdapter.Discount`
- `Merchello.AI.EntityAdapter.Email`
- `Merchello.AI.EntityAdapter.Upsell`

Every routable Merchello workspace exposes a reactive RxJS `unique` observable (`id` on edit, `"new"` on create, `undefined` on list views) and synchronizes `UmbEntityContext.setUnique(...)` so Umbraco.AI's `UaiWorkspaceRegistryContext` tracks whichever entity the editor currently has open.

### 2. Product Workspace Content Surface (TipTap & Element Types)

`MerchelloProductsWorkspaceContext` implements Umbraco 17.8+'s content workspace surface (`IS_CONTENT_WORKSPACE_CONTEXT = true`, `structure` with `contentTypeAliases`, `getContentTypeProperties`, and `propertyStructureById`) and renders action-enabled business fields inside `<umb-property-dataset>` + `<umb-property>`.

As a result:

- **TipTap AI Toolbar:** Editors can rewrite, expand, translate, or summarize product descriptions inline inside the TipTap rich-text editor.
- **Property-Level Prompts:** Prompts configured in Umbraco.AI can target specific properties (such as `metaDescription`, `pageTitle`, or custom Element Type properties like `careInstructions`) and insert generated values directly into the form.
- **Product Type Subtypes:** `MerchelloProductEntityAdapter` exposes your Merchello **Product Types** as subtypes, letting you scope prompts differently for Apparel vs. Digital Downloads vs. Electronics.

## Recommended Prompt Recipes

| Prompt Name | Target Entity / Subtype | Suggested Instruction Pattern |
| --- | --- | --- |
| **Generate SEO Title & Meta Description** | `merchello-products` (All) | Read `rootName`, `description`, variant attributes, and `shoppingFeedBrand`; write a 50–60 char `pageTitle` and 140–160 char `metaDescription`. |
| **Draft Clean Product Copy** | `merchello-products` (Physical subtype) | Convert bullet specs and Element Type attributes into semantic HTML paragraphs and feature bullets for the TipTap `description` field. |
| **Write Abandoned Cart Subject Line** | `merchello-emails` | Draft a concise, high-converting `subjectExpression` preserving Merchello email merge tokens. |
| **Refine Upsell Headline & Pitch** | `merchello-upsells` | Craft short `heading` and `message` copy tailored to the configured upsell placement (Product Page, Checkout Bump, or Post-Purchase). |
| **Summarize Order Fulfilment State** | `merchello-orders` (Read-only Copilot) | Explain split-warehouse orders, payment balance, and outstanding shipments in plain language for customer support. |

## Security & Editing Guarantees

- **No Direct Database Writes from Entity Adapters:** Prompt edits stage values into the open Backoffice workspace form—nothing persists until the user reviews the diff and clicks **Save** (enforcing the user's normal Backoffice write permissions).
- **Financial & Secret Redaction:** `MerchelloOrderEntityAdapter` omits payment tokens, webhook secrets, and raw gateway payloads from serialized context.

## Related Guides

- [Umbraco.AI Overview & Installation](umbraco-ai.md)
- [Copilot Tools, Scopes & Knowledge Set](umbraco-ai-copilot-tools.md)
- [Element Type Properties on Products](../products/element-type-properties.md)
- [Backoffice UI Overview](../backoffice/backoffice-overview.md)
