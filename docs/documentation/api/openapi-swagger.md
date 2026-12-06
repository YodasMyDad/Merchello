---
description: Explore Merchello's merchello and merchello-storefront OpenAPI documents on Umbraco 17 (Swashbuckle) and Umbraco 18 (Microsoft.AspNetCore.OpenApi) and generate TypeScript clients.
---

# OpenAPI / Swagger Documentation

Merchello registers two OpenAPI documents in Umbraco for interactive API exploration, Postman/Insomnia import, and strongly typed client SDK generation.

---

## Registered OpenAPI Documents

| Document ID | Title | Version | Base path(s) | Auth |
| --- | --- | --- | --- | --- |
| `merchello` | Merchello Backoffice API | `1.0` | `/umbraco/api/v1` | Umbraco backoffice OAuth (`Merchello.Section`) |
| `merchello-storefront` | Merchello Storefront API | `1.0` | `/api/merchello/storefront`, `/api/merchello/checkout`, `/api/merchello/feeds` | Mostly anonymous (some member endpoints) |

### Umbraco 17 (`2.x`) vs Umbraco 18 (`3.x`) OpenAPI Stack

Because Umbraco 18 replaced Swashbuckle with native `Microsoft.AspNetCore.OpenApi`, the spec endpoints and customization hooks differ by major version:

- **Umbraco 17 LTS (Merchello `2.x` — Swashbuckle):**
  - **Swagger UI:** `https://yourdomain.com/umbraco/swagger` (select **Merchello Backoffice API** or **Merchello Storefront API** from the top dropdown alongside Umbraco's core documents).
  - **OpenAPI JSON specs:**
    ```text
    https://yourdomain.com/umbraco/swagger/merchello/swagger.json
    https://yourdomain.com/umbraco/swagger/merchello-storefront/swagger.json
    ```
- **Umbraco 18 (Merchello `3.x` — native `Microsoft.AspNetCore.OpenApi`):**
  - Merchello registers both documents directly through Umbraco 18's native `AddBackOfficeOpenApiDocument(...)` pipeline (with `.WithBackOfficeAuthentication()` on `merchello`), exposing them through Umbraco 18's configured OpenAPI/Scalar UI and JSON routes without Swashbuckle.

---

## Controller Mapping & Coverage

Controllers map to OpenAPI documents via Umbraco's `[MapToApi]` and `[ApiExplorerSettings(GroupName)]` attributes:

- **Backoffice (`merchello`):** All admin controllers inherit `MerchelloApiControllerBase`, which applies `[BackOfficeRoute("api/v{version:apiVersion}")]`, `[Authorize(Policy = MerchelloAuthorizationPolicies.SectionAccessMerchello)]`, and `[MapToApi("merchello")]`. Each controller adds `[ApiVersion("1.0")]` and `[ApiExplorerSettings(GroupName = "Merchello")]`.
- **Storefront (`merchello-storefront`):** Mapped explicitly by three controllers:
  - `StorefrontApiController` (`/api/merchello/storefront`)
  - `CheckoutApiController` (`/api/merchello/checkout` — state, basket, addresses, lookup, shipping, discounts, accounts, recovery)
  - `ProductFeedsPublicController` (`/api/merchello/feeds`)

!!! note "Endpoints Not Included in `merchello-storefront` OpenAPI JSON"
    Several public controllers are intentionally **not** mapped to `merchello-storefront` and will not appear in its OpenAPI spec: `CheckoutPaymentsApiController` (`/api/merchello/checkout` payment & express routes), `CheckoutLogApiController` (`/api/merchello/checkout/log`), `PostPurchaseUpsellController` (`/api/merchello/checkout/post-purchase`), `StorefrontUpsellController` (`/api/merchello/storefront/upsells`), `StorefrontSavedPaymentMethodsController` (`/api/merchello/storefront/payment-methods`), `DownloadsController` (`/api/merchello/downloads`), inbound webhook controllers (`/umbraco/merchello/webhooks/*`), and UCP/well-known controllers. Refer to [Storefront API](storefront-api.md), [Checkout API Reference](checkout-api.md), [Downloads API](downloads-api.md), and [Webhook API](webhook-api.md) for those contracts.

---

## Generating a TypeScript Client

Generate typed clients from the OpenAPI JSON using [NSwag](https://github.com/RicoSuter/NSwag), [openapi-generator](https://openapi-generator.tech/), or [Kiota](https://learn.microsoft.com/en-us/openapi/kiota/) (pointing at your Umbraco 17 `/umbraco/swagger/.../swagger.json` or Umbraco 18 OpenAPI document URL):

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
- **Umbraco 18 (Merchello `3.x`):** Merchello registers both documents natively via `builder.AddBackOfficeOpenApiDocument("merchello", ...)` (with `.WithBackOfficeAuthentication()`) and `builder.AddBackOfficeOpenApiDocument("merchello-storefront", ...)`. Extend `OpenApiOptions` in your host app if needed:
  ```csharp
  builder.Services.Configure<OpenApiOptions>("merchello", opt =>
  {
      // Custom Microsoft.AspNetCore.OpenApi options (Umbraco 18)
  });
  ```

---

## Related Guides

- [Admin API Overview](admin-api.md)
- [Storefront API Reference](storefront-api.md)
- [Checkout API Reference](checkout-api.md)
- [Webhook API](webhook-api.md)
