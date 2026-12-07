---
description: How Merchello validates Google Shopping Auto Discount (?pv2) JWTs, persists encrypted discount cookies, and applies offers automatically at add-to-basket.
---

# Google Auto Discount Integration

Merchello integrates with Google Shopping's automatic discounts so discounted prices clicked through from Google (`?pv2=<jwt>`) are validated, persisted in an encrypted cookie, and applied when the shopper adds the matching product to their basket.

## How It Works

`MerchelloStartupFilter` automatically registers `GoogleAutoDiscountMiddleware` (`app.UseGoogleAutoDiscount()`) when `AddMerchello()` is called:

```text
1. Shopper clicks Google Shopping listing: https://yourstore.com/products/widget?pv2=eyJhbGci...
2. GoogleAutoDiscountMiddleware intercepts the GET request and reads enabled feed merchant IDs
3. GoogleAutoDiscountService verifies the ES256 JWT signature, merchant ID, and expiry
4. Middleware stores GoogleAutoDiscountActiveDto in HttpContext.Items and encrypted cookie (merchello_gad)
5. Middleware issues a 302 redirect to the same URL without pv2 (preserving other query parameters)
6. Subsequent requests restore the DTO from merchello_gad into HttpContext.Items
7. Adding the matching product (OfferId == ProductId) via StorefrontApiController applies the discount
```

## JWT Validation (`GoogleAutoDiscountService`)

`IGoogleAutoDiscountService.ValidateAndParseAsync(pv2Token, expectedMerchantId)` verifies:

- **Pre-signature checks:** 3-part JWT structure, `m` claim matches `expectedMerchantId`, and `exp` is in the future.
- **ES256 signature:** Fetches Google's public key (supports JWK `keys[0]` and PEM formats; verifies P1363 64-byte and DER signatures) from `Merchello:ProductFeeds:GoogleAutoDiscountPublicKeyUrl` (default: `https://www.gstatic.com/shopping/merchant/auto_discount/signing_key.json`) via named `HttpClient` `"GoogleAutoDiscount"`, cached 24 hours under `merchello:google-auto-discount:public-key` (tag `merchello:google-auto-discount`).
- **Claims parsed:** `p` (required `DiscountedPrice`), `dp` (`DiscountPercentage`), `dc` (`DiscountCode`), `c` (`CurrencyCode`), and `o` (`OfferId`).

## Cookie Security & Expiry Windows

The `merchello_gad` cookie is encrypted with ASP.NET Core Data Protection (`IDataProtectionProvider`, purpose `"MerchelloGoogleAutoDiscount"`):

| Option | Value |
| --- | --- |
| `HttpOnly` / `Secure` / `IsEssential` | `true` / `true` / `true` |
| `SameSite` | `Lax` by default (allows redirect from Google); respects `Merchello:Cookies` (`SameSite`, `Domain`, `Path`) via `StorefrontCookieHelper` (automatically enforces `Secure = true` when `SameSite = None`) |
| `Expires` | `CheckoutExpiryUtc` |

Both expiry windows are capped at the JWT's `exp` timestamp (`min(now + window, jwtExpiry)`):

| Window | Max Duration | Purpose |
| --- | --- | --- |
| `PageExpiryUtc` | 30 minutes | Display discounted price on product pages |
| `CheckoutExpiryUtc` | 48 hours | Honor discount during add-to-basket and checkout (cookie deleted once elapsed) |

## Configuration

1. Configure an enabled product feed in the Merchello backoffice with your Google Merchant Center merchant ID and auto-discount settings enabled.
2. `GoogleAutoDiscountMiddleware` queries merchant IDs automatically via `IProductFeedService.GetAutoDiscountMerchantIdsAsync()` — no separate merchant ID config is needed.

## Storefront, Checkout & Custom Code Usage

- **Add to basket (`POST /api/merchello/storefront/basket/add`):** `StorefrontApiController` checks `HttpContext.Items["MerchelloGoogleAutoDiscount"]`; when unexpired and `OfferId` matches `ProductId`, it invokes `ICheckoutDiscountService.ApplyGoogleAutoDiscountAsync(...)`.
- **Client-side / SPA API (`GET /api/merchello/feeds/auto-discount/active`):** Included in the `merchello-storefront` OpenAPI document. Call with `credentials: "include"` from SPAs or custom storefronts to receive `200 OK` with `GoogleAutoDiscountActiveDto` or `204 No Content`.
- **Server-side code:**

```csharp
if (httpContext.Items["MerchelloGoogleAutoDiscount"] is GoogleAutoDiscountActiveDto discount)
{
    var showOnPage = discount.PageExpiryUtc > DateTime.UtcNow;
    var validForCheckout = discount.CheckoutExpiryUtc > DateTime.UtcNow;
}
```

## Fault Tolerance

Any validation failure, key-fetch error, or cookie decryption error is logged (Warning/Debug) and swallowed so normal storefront traffic is never blocked. Corrupted or expired cookies are automatically deleted.

## Key Files

| File | Description |
| --- | --- |
| `src/Merchello/Middleware/GoogleAutoDiscountMiddleware.cs` | `pv2` interception, redirect, and cookie restoration |
| `src/Merchello.Core/ProductFeeds/Services/GoogleAutoDiscountService.cs` | ES256 JWT validation and 24h public key cache |
| `src/Merchello.Core/ProductFeeds/Dtos/GoogleAutoDiscountActiveDto.cs` | Active discount DTO |
| `src/Merchello.Core/ProductFeeds/ProductFeedSettings.cs` | `GoogleAutoDiscountPublicKeyUrl` setting |
| `src/Merchello/Controllers/ProductFeedsPublicController.cs` | `GET /api/merchello/feeds/auto-discount/active` |
| `src/Merchello/Controllers/StorefrontApiController.cs` | Applies active auto-discount on basket add |

## Related Guides

- [Google Shopping Feeds](../product-feeds/product-feeds-overview.md)
- [Storefront API Reference](../api/storefront-api.md)
- [Discount Engine](../discounts/discounts-overview.md)
