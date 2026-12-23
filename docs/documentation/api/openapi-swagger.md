---
description: Explore Merchello's merchello and merchello-storefront OpenAPI documents on Umbraco 17 (Swashbuckle) and Umbraco 18 & 19 (Microsoft.AspNetCore.OpenApi / OpenAPI 3.1) and generate TypeScript clients.
---

# OpenAPI / Swagger Documentation

Merchello registers two OpenAPI documents in Umbraco for interactive API exploration, Postman/Insomnia import, and strongly typed client SDK generation.

---

## Registered OpenAPI Documents

| Document ID | Title | Version | Base path(s) | Auth |
| --- | --- | --- | --- | --- |
| `merchello` | Merchello Backoffice API | `1.0` | `/umbraco/api/v1` | Scoped M2M Admin API Keys (`mk_live_*`), Umbraco backoffice OAuth Bearer tokens, or Umbraco 19 cookie auth (`Merchello.Section` + granular `Merchello.*` policies) |
| `merchello-storefront` | Merchello Storefront API | `1.0` | `/api/merchello/storefront`, `/api/merchello/checkout`, `/api/merchello/account`, `/api/merchello/downloads`, `/api/merchello/feeds` | Mostly anonymous (member / confirmation-token / optional catalog API key endpoints) |

### Umbraco 17 (`2.x`) vs Umbraco 18 & 19 (`3.x` / `4.x`) OpenAPI Stack

Because Umbraco 18 replaced Swashbuckle with native `Microsoft.AspNetCore.OpenApi` (carried forward onto `Microsoft.OpenApi 3.x` / OpenAPI `3.1.2` in Umbraco 19), the spec endpoints and customization hooks differ by major version:

- **Umbraco 17 LTS (Merchello `2.x`; Swashbuckle):**
  - **Swagger UI:** `https://yourdomain.com/umbraco/swagger` (select **Merchello Backoffice API** or **Merchello Storefront API** from the top dropdown alongside Umbraco's core documents).
  - **OpenAPI JSON specs:**
    ```text
    https://yourdomain.com/umbraco/swagger/merchello/swagger.json
    https://yourdomain.com/umbraco/swagger/merchello-storefront/swagger.json
    ```
- **Umbraco 18 & Umbraco 19 (Merchello `3.x` & `4.x`; native `Microsoft.AspNetCore.OpenApi`, OpenAPI 3.1):**
  - **OpenAPI UI (Development):** `https://yourdomain.com/umbraco/openapi` (both **Merchello Backoffice API** and **Merchello Storefront API** appear in the definition selector; OAuth2 **Authorize** uses Umbraco's OpenIddict bearer scheme, which Merchello `4.x` accepts alongside cookie authentication).
  - **OpenAPI JSON specs:**
    ```text
    https://yourdomain.com/umbraco/openapi/merchello.json
    https://yourdomain.com/umbraco/openapi/merchello-storefront.json
    ```
  - Merchello registers both documents directly through Umbraco's native `AddBackOfficeOpenApiDocument(...)` pipeline (with `.WithBackOfficeAuthentication()` on `merchello`) without Swashbuckle (`Microsoft.OpenApi 3.x` / OpenAPI `3.1.2` on Umbraco 19).

---

## Controller Mapping & Coverage

Controllers map to OpenAPI documents via Umbraco's `[MapToApi]` and `[ApiExplorerSettings(GroupName)]` attributes:

- **Backoffice (`merchello`):** All admin controllers inherit `MerchelloApiControllerBase`, which applies `[BackOfficeRoute("api/v{version:apiVersion}")]`, `[Authorize(Policy = MerchelloAuthorizationPolicies.SectionAccessMerchello)]`, and `[MapToApi("merchello")]`. Each controller adds `[ApiVersion("1.0")]` and `[ApiExplorerSettings(GroupName = "Merchello")]`.
- **Storefront (`merchello-storefront`):** Mapped across all **16** public SPA/storefront controllers so generated clients cover the entire shopper lifecycle:
  - `StorefrontApiController` (`/api/merchello/storefront`; context, localization, baskets, custom uploads, countries/regions, currency, availability)
  - `StorefrontCatalogApiController` (`/api/merchello/storefront/catalog`; headless catalog products, collections, product types, filters, search & autocomplete)
  - `StorefrontReviewsApiController` (`/api/merchello/storefront/reviews`; product/store review reads, verified submissions, photo upload/serving, helpfulness votes)
  - `StorefrontBackInStockApiController` (`/api/merchello/storefront/back-in-stock`; product waitlist status, subscribe, and token unsubscribe)
  - `StorefrontSavedPaymentMethodsController` (`/api/merchello/storefront/payment-methods`)
  - `StorefrontUpsellController` (`/api/merchello/storefront/upsells`)
  - `CustomerAccountApiController` (`/api/merchello/account`; self-service profile, orders/reorder/invoice PDF, addresses, gift cards, downloads, saved methods, subscriptions, returns/RMA)
  - `CheckoutApiController` (`/api/merchello/checkout`; state, order-status/lookup, basket, addresses, saved addresses, lookup, fulfillment mode, shipping, discounts, unified promo code, notes, accounts, recovery, confirmation)
  - `CheckoutGiftCardsApiController` (`/api/merchello/checkout/gift-cards`; check balance, apply/remove gift cards, 1-click store credit apply/remove)
  - `CheckoutPaymentsApiController` (`/api/merchello/checkout`; payment methods/options, pay, process, saved/direct/free-order/express payments, widget orders, returns; internal HTML bridges `worldpay/3ds-return` and `opayo/3ds-return` excluded)
  - `CheckoutPaymentSessionApiController` (`/api/merchello/checkout/payment-session/{check,hold,hold/release}`; check that a payment session still matches the checkout before charging it, and let a shopper pay another way when an earlier payment was never confirmed)
  - `CheckoutLogApiController` (`/api/merchello/checkout/log`)
  - `DraftOrderCheckoutController` (`/api/merchello/checkout/draft/{token}`; draft-order preview and checkout start; hosted HTML landing pages `GET`/`POST /checkout/draft/{token}` excluded)
  - `PostPurchaseUpsellController` (`/api/merchello/checkout/post-purchase`)
  - `DownloadsController` (`/api/merchello/downloads`)
  - `ProductFeedsPublicController` (`/api/merchello/feeds`)

!!! note "Endpoints Not Included in `merchello-storefront` OpenAPI JSON"
    Inbound provider webhooks (`/umbraco/merchello/webhooks/*`), UCP agent protocol controllers (`/api/v1/*`, `/.well-known/*`), public HTML/sitemap endpoints, and `IgnoreApi = true` routes — specifically the WorldPay and Opayo 3DS HTML iframe bridges (`/api/merchello/checkout/worldpay/3ds-return`, `/api/merchello/checkout/opayo/3ds-return`) and hosted draft-order landing pages (`GET`/`POST /checkout/draft/{token}`) — are intentionally excluded from `merchello-storefront`. Refer to [Webhook API](webhook-api.md) and [Universal Commerce Protocol](../ucp/ucp-overview.md) for those contracts.

---

## Generating a TypeScript Client

Generate typed clients from the OpenAPI JSON using [NSwag](https://github.com/RicoSuter/NSwag), [openapi-generator](https://openapi-generator.tech/), or [Kiota](https://learn.microsoft.com/en-us/openapi/kiota/) (pointing at `/umbraco/swagger/merchello-storefront/swagger.json` on Umbraco 17 or `/umbraco/openapi/merchello-storefront.json` on Umbraco 18 & 19):

```bash
# NSwag
npx nswag openapi2tsclient \
  /input:https://yourdomain.com/umbraco/swagger/merchello-storefront/swagger.json \
  /output:src/api/merchello-client.ts

# openapi-generator
npx @openapitools/openapi-generator-cli generate \
  -i https://yourdomain.com/umbraco/swagger/merchello-storefront/swagger.json \
  -g typescript-fetch \
  -o src/api/generated
```

!!! note "API Versioning"
    Only the Backoffice Admin API (`/umbraco/api/v1`) uses ASP.NET API versioning (`api/v{version:apiVersion}`). Storefront and checkout routes under `/api/merchello/*` are unversioned.

---

## Customizing OpenAPI / Swagger

- **Umbraco 17 (Merchello `2.x`):** Merchello configures Swashbuckle in [`MerchelloBuilderExtensions.Host.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/DependencyInjection/MerchelloBuilderExtensions.Host.cs), registers `MerchelloOperationSecurityFilter` (`BackOfficeSecurityRequirementsOperationFilterBase`) for backoffice OAuth in Swagger UI, and registers `CustomOperationHandler` (`IOperationIdHandler`, delegating to `UmbracoOperationId()`) for collision-free operation IDs. Extend `SwaggerGenOptions` in your host app if needed:
  ```csharp
  builder.Services.Configure<SwaggerGenOptions>(opt =>
  {
      // Custom Swashbuckle options (Umbraco 17)
  });
  ```
- **Umbraco 18 & 19 (Merchello `3.x` & `4.x`):** Merchello registers both documents natively via `builder.AddBackOfficeOpenApiDocument("merchello", ...)` (with `.WithBackOfficeAuthentication()`) and `builder.AddBackOfficeOpenApiDocument("merchello-storefront", ...)`. Extend `OpenApiOptions` in your host app if needed:
  ```csharp
  builder.Services.Configure<OpenApiOptions>("merchello", opt =>
  {
      // Custom Microsoft.AspNetCore.OpenApi options (Umbraco 18 & 19)
  });
  ```

---

## Related Guides

- [Admin API Overview](admin-api.md)
- [Storefront API Reference](storefront-api.md)
- [Checkout API Reference](checkout-api.md)
- [Webhook API](webhook-api.md)
