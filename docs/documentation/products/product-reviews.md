---
title: Product Reviews & Ratings
description: Collect, moderate, and display verified product and store reviews with photo uploads, merchant replies, automated post-purchase invitations, Schema.org JSON-LD rich snippets, pluggable providers (Native, Trustpilot, REVIEWS.io, Feefo), CSV migration, and GDPR parity.
---

# Product Reviews & Ratings

<p class="merch-lead">
  Build shopper trust with zero SaaS lock-in—or connect your existing third-party review platform. Merchello ships a full native reviews engine (verified buyer badges, customer photo uploads, helpfulness voting, merchant replies, automated post-purchase email invitations, and Schema.org rich snippets) alongside pluggable <strong>Trustpilot</strong>, <strong>REVIEWS.io</strong>, and <strong>Feefo</strong> providers with Global + Store Override isolation.
</p>

## End-to-End Review & Invitation Lifecycle

```mermaid
flowchart LR
    Order["Order Shipped, Delivered,<br/>or Paid"] --> Handler["ReviewInvitationTriggerHandler<br/>(Schedules ReviewInvitation)"]
    Handler --> Job["ReviewInvitationJob<br/>(Sends Signed Token Link +<br/>Optional Follow-Up Reminder)"]
    Job --> Submit["Shopper Submits Review<br/>(/reviews/submit/{token} or<br/>Storefront Widget + Photos)"]
    Submit --> Mod{"Auto-Approve or<br/>Moderation Queue?"}
    Mod -- Pending --> Queue["Backoffice Moderation<br/>(Approve / Reject / Spam / Reply)"]
    Mod -- Approved --> Live["Published Review<br/>Storefront Widgets + JSON-LD SEO +<br/>Search sortBy=rating"]
    Queue --> Live
```

## Merchant Setup (Backoffice First)

<div class="merch-gallery" markdown>
<figure class="merch-shot" markdown>
  <div class="merch-shot__chrome"><span class="merch-shot__dots"><span></span><span></span><span></span></span><span class="merch-shot__url">/umbraco/section/merchello/workspace/merchello-reviews</span><span class="merch-shot__zoom-hint">Click to zoom</span></div>

  ![Backoffice Product Reviews Moderation Workspace](../assets/screenshots/backoffice-reviews.png)

  <figcaption><strong>Backoffice Reviews Moderation</strong> — Store rating KPIs, status filters, search, and approval workflow under <strong>Catalog &amp; Marketing &rarr; Reviews</strong>.</figcaption>
</figure>
<figure class="merch-shot" markdown>
  <div class="merch-shot__chrome"><span class="merch-shot__dots"><span></span><span></span><span></span></span><span class="merch-shot__url">/umbraco/section/merchello/workspace/merchello-provider-reviews/edit/reviews</span><span class="merch-shot__zoom-hint">Click to zoom</span></div>

  ![Backoffice Review Providers Tab](../assets/screenshots/backoffice-providers-reviews.png)

  <figcaption><strong>Pluggable Review Providers</strong> — Built-in native reviews alongside Trustpilot, REVIEWS.io, and Feefo under <strong>Providers &rarr; Reviews</strong>.</figcaption>
</figure>
</div>

### 1. Configure Store Settings (`MerchelloStoreReviewsSettings`)

Open **Merchello → Configuration → Store Settings → Returns & Reviews → Product Reviews** to configure all 15 store-scoped settings (persisted in `MerchelloStore` and synced via Store Config Sync):

| Setting | C# Property | Default | Behavior |
| --- | --- | :---: | --- |
| **Enable product reviews** | `Enabled` | `true` | Master toggle for storefront widgets, submissions, and review invitations for the active store. |
| **Auto-approve verified reviews** | `AutoApproveVerified` | `true` | Automatically sets `ReviewStatus.Approved` (`1`) when verified against a paid order or invitation token. |
| **Auto-approve unverified reviews** | `AutoApproveUnverified` | `false` | When `false`, unverified submissions enter `ReviewStatus.Pending` (`0`) for moderation. |
| **Allow guest reviews** | `AllowGuestReviews` | `true` | Permits non-authenticated visitors to submit reviews from product pages (subject to verification rules). |
| **Require verified purchase** | `RequireVerifiedToReview` | `false` | Restricts new submissions (and photo uploads) to signed-in verified buyers or valid invitation links. |
| **Allow photo uploads** | `AllowPhotoUploads` | `true` | Enables customer photo attachments (JPG, PNG, WebP) on review submissions. |
| **Max photos per review** | `MaxPhotosPerReview` | `4` | Maximum photo attachments allowed on a single review. |
| **Max photo size (MB)** | `MaxPhotoSizeMb` | `5` | Maximum file size per uploaded photo in MB (server hard cap `20` MB). |
| **Enable review invitations** | `EnableReviewInvitations` | `false` | Opt-in post-purchase invitation scheduling via `ReviewInvitationTriggerHandler` and `ReviewInvitationJob`. |
| **Invitation trigger** | `InvitationTrigger` | `ShipmentCreated` (`0`) | Order event that schedules invitations: `ShipmentCreated` (`0`), `OrderDelivered` (`1`), or `OrderPaid` (`2`). |
| **Invitation delay (days)** | `InvitationDelayDays` | `7` | Number of days after the trigger event before dispatching the invitation (`0`–`90`). |
| **Send reminder email** | `SendReminderEmail` | `true` | Sends one follow-up reminder email for uncompleted native invitations. |
| **Reminder delay (days)** | `ReminderDelayDays` | `7` | Days after the initial invitation email before sending the reminder (`1`–`90`). The link of the first e-mail expires after `60` days; a later reminder makes it valid again. |
| **Require marketing consent** | `RequireMarketingConsent` | `false` | When `true`, skips scheduling review invitations unless `Customer.AcceptsMarketing == true`. |
| **Default sort order** | `DefaultSort` | `MostRecent` (`0`) | Initial storefront sort: `MostRecent` (`0`), `HighestRated` (`1`), `LowestRated` (`2`), or `MostHelpful` (`3`). |

### 2. Choose a Review Provider (`Providers → Reviews`)

Navigate to **Merchello → Configuration → Providers → Reviews** to view, configure, test, and activate one of the **4 built-in `IReviewProvider` implementations** (or any custom provider discovered by `ExtensionManager`):

| Provider | Alias | Native Storage | Photos | Invitations | Configuration Fields |
| --- | --- | :---: | :---: | :---: | --- |
| **Merchello Built-In Reviews** *(default)* | `merchello` | Yes | Yes | Yes (MJML email) | None required—active automatically on fresh installs. |
| **Trustpilot** | `trustpilot` | No | No | Yes (`Afs`, `Api`, or `Both`) | `businessUnitId`, `apiKey` *(encrypted)*, `apiSecret` *(encrypted)*, `afsEmail`, `invitationMode` (`Afs`), `templateId`, `locale` (`en-US`), `cacheTtlMinutes` (`30`). Supports zero-cost AFS email BCC + `<script type="application/json+trustpilot">` or Business API OAuth 2.0. |
| **REVIEWS.io** | `reviews-io` | No | No | Yes (`POST /invitation`) | `storeId`, `apiKey` *(encrypted)*, `region` (`uk` → `api.reviews.co.uk`, `us` → `api.reviews.io`), `cacheTtlMinutes` (`30`), `enableInvitations` (`true`). |
| **Feefo** | `feefo` | No | No | Yes (`entersaleremotely`) | `merchantIdentifier`, `apiKey` *(optional, encrypted)*, `feedbackDelayDays` (`7`), `salesTags`, `cacheTtlMinutes` (`30`). |

- **Global Defaults + Store Override Isolation:** Configure a review provider once globally to share across all stores, or switch to a specific store in the sidebar **Active Store** switcher to save store-specific credentials. `ReviewProviderManager` encrypts secrets with `IProviderSettingsProtector`, partitions provider caches by `storeId`, instantiates isolated provider instances per store override, and never copies a global secret into a store. A store uses either the complete global settings or a complete set of its own ([Multi-Store](../global-commerce/multi-store.md)).
- **Fail-Safe Provider Loading:** If a persisted active external provider fails decryption or configuration at load time, `ReviewProviderManager` logs a warning and falls back to the native `merchello` provider in memory without overwriting the persisted database setting.

### 3. Moderate Reviews & Post Merchant Replies

Open **Merchello → Catalog & Marketing → Reviews** to manage incoming reviews for the active store:

- **Filter & search:** Filter by status (`ReviewStatus`: `Pending = 0`, `Approved = 1`, `Rejected = 2`, `Spam = 3`), star rating (`1`–`5`), verified buyers only, reviews with photos, or keyword search.
- **Single & bulk moderation:** Approve, reject, mark as spam, or delete individual reviews or bulk batches (`POST /reviews/bulk-status`, `POST /reviews/bulk-delete`).
- **Merchant replies:** Open any review to write or update a public merchant reply (`PUT /reviews/{id}/reply`, automatically stamping `MerchantReplyDateUtc` and defaulting `MerchantReplyAuthorName` to the signed-in backoffice user).
- **Photo moderation & cleanup:** Review customer-uploaded photos directly inside the review detail modal before approving. Unapproved photos are hidden from public shoppers (`404`) and visible only to authenticated backoffice staff (or to the uploader via a 30-minute `HttpOnly` preview cookie). Deleting a review automatically deletes its local photo files from disk.
- **Granular RBAC:** Viewing reviews requires **`Merchello.Reviews.Read`**; moderating status, replying, and deleting require **`Merchello.Reviews.Write`**. Configuring or testing providers requires **`ProvidersManage`** (`SettingsReadOrProvidersManage` for reads).

## Storefront Widgets & Schema.org Rich Snippets

Merchello ships **3 self-hosted Web Components** (part of `widgets.js`, auto-detecting `<meta name="merchello-store">` and `X-Merchello-Store`) plus matching **Razor TagHelpers / ViewComponents** and a dedicated **server-side JSON-LD TagHelper**:

| Widget | HTML / Razor Tag | Key Attributes |
| --- | --- | --- |
| **Star Rating Summary** | `<merchello-star-rating>` | `product-root-id`, `hide-if-empty`, `compact`, `scroll-to`, `store-key`, `culture`, `credentials`, `api-base` |
| **Product Reviews List & Form** | `<merchello-product-reviews>` | `product-root-id`, `product-id`, `page-size` (`10`), `sort`, `store-key`, `culture`, `credentials`, `api-base` |
| **Store Reviews Carousel** | `<merchello-reviews-carousel>` | `count` (`6`), `min-rating` (`4`), `store-key`, `store-prefix`, `culture`, `credentials`, `api-base` |
| **JSON-LD Rich Snippets** | `<merchello-review-schema />` | `product-root-id`, `product-name`, `product-url`, `sku`, `max-reviews` (`5`), `view-name` *(server-rendered Razor TagHelper, zero JS dependency)* |

```html
<!-- Product page rating badge + rich snippet JSON-LD -->
<merchello-star-rating product-root-id="@Model.ProductRoot.Id" scroll-to="#reviews"></merchello-star-rating>
<merchello-review-schema product-root-id="@Model.ProductRoot.Id"
                         product-name="@Model.ProductRoot.RootName"
                         sku="@Model.SelectedVariant.Sku"
                         max-reviews="5" />

<!-- Full filterable reviews section with photo gallery, helpful votes & submission form -->
<section id="reviews">
  <merchello-product-reviews product-root-id="@Model.ProductRoot.Id"
                             product-id="@Model.SelectedVariant.Id"
                             page-size="10"></merchello-product-reviews>
</section>

<!-- Homepage or landing-page store social proof carousel -->
<merchello-reviews-carousel count="6" min-rating="4"></merchello-reviews-carousel>
```

`<merchello-review-schema />` renders standards-compliant Schema.org `AggregateRating` and top `Review[]` JSON-LD directly in the initial HTML response for Google and AI crawlers without waiting for client-side JavaScript. See [Web Components Reference](../widgets/web-components.md) and [Razor Widgets & TagHelpers](../widgets/razor-widgets.md) for all attributes, CSS tokens, and view overrides.

## Invitations, Photo Storage, Rate Limits & Background Jobs

### Automated Post-Purchase Invitations

1. **Triggering (`ReviewInvitationTriggerHandler`, priority `2175`):** Listens to `ShipmentCreatedNotification` (`ShipmentCreated`), `ShipmentStatusChangedNotification` (`Delivered`/`PickedUp`) and `OrderStatusChangedNotification` (`Completed`) (`OrderDelivered`), and `PaymentCreatedNotification` (`OrderPaid`). Automatically skips cancelled, soft-deleted, or historical imported orders (`Invoice.Source.Type == "import"`), anonymized customers, and customers without marketing consent when `RequireMarketingConsent` is enabled. Deduplicates one invitation per `(InvoiceId, ProviderAlias)`.
2. **Dispatch (`ReviewInvitationJob`):** Runs every **10 minutes** (`45s` startup delay, batch size `50`) across every active store via `MultiStoreBackgroundJobHelper`. Generates a fresh CSPRNG token in memory, persists only its SHA-256 `TokenHash` (`60`-day expiry), dispatches via the active `IReviewProvider`, and advances `ReviewInvitationStatus` (`Scheduled = 0`, `Sent = 1`, `Completed = 2`, `Cancelled = 3`, `Failed = 4`, `OptedOut = 5`). For native reviews, sends a single follow-up reminder after `ReminderDelayDays`.
   - **Checked just before sending:** nothing is sent when the order was deleted, cancelled, refunded in full, charged back or returned in full, when the customer was erased, or when consent is required and was withdrawn. The invitation is then `Cancelled`; for a reminder, only the reminder is dropped. An order on hold is looked at again a day later.
   - **Attempts:** an invitation is tried up to `3` times and is then `Failed`. A reminder that fails waits `1`, `6` and then `24` hours between attempts, and an invitation never uses more than `6` attempts in total, the first e-mail included. Several servers never send the same e-mail twice.
   - **The first link stays valid.** The reminder has its own link (`ReminderTokenHash`), so the link in the first e-mail goes on working, also when the reminder fails. A reminder that was sent extends both links to `60` days. When the first link has expired already, the reminder is still sent until `7` days after it was due; older invitations get none.
   - **No enabled e-mail for the reminder** (topic `review.reminder`): no reminder is sent, and it is not tried again for that order.
3. **Tokenized submission & RFC 8058 opt-out (`ReviewSubmissionController`):**
   - `GET /reviews/submit/{token}` *(and `/{storePrefix}/reviews/submit/{token}`)* renders a host-overridable multi-item review submission page (`Views/Reviews/Submit.cshtml`) with `Cache-Control: no-store`, `Referrer-Policy: no-referrer`, and `X-Robots-Tag: noindex, nofollow`.
   - `GET` / `POST /reviews/unsubscribe` *(and store-prefixed routes)* handles browser opt-outs and **RFC 8058** one-click email client unsubscribe (`List-Unsubscribe=One-Click`).

### Photo Uploads & Orphan Cleanup

- **Upload validation (`POST /api/merchello/storefront/reviews/photos`):** Enforces `StorefrontCsrfValidator`, magic-byte verification for `.jpg`/`.jpeg`, `.png`, and `.webp` (ignoring spoofed MIME headers), and the store's `MaxPhotoSizeMb` limit (`5 MB` default, `20 MB` server hard cap; multipart body limit `22,020,096` bytes). When guest reviews are disabled or verified-only is enabled, requires either an authenticated member or a valid `invitationToken` (query string, `X-Merchello-Review-Invitation-Token` header, or form field).
- **No hidden data in published photos:** Many phones store in a photo where and when it was taken. Merchello removes that data on upload, with the camera details, comments and preview images. The picture, its colour profile and its rotation stay as they are, and the picture is not compressed again. A photo stored by an earlier version is cleaned each time it is shown; the file in `App_Data` stays as it was. Photos that an import stores in the media library are cleaned as well, except GIF and AVIF files. Photos that a version before 2.17.0 imported are cleaned once, shortly after the update. Photos that stay at their address on another site are not changed. A file without a picture in it is refused.
- **Safe storage & serving:** Files write outside `wwwroot` under `App_Data/Merchello/ReviewPhotos` with opaque 32-hex tokens and stream through `GET /api/merchello/storefront/reviews/photos/{token}` with `X-Content-Type-Options: nosniff`.
- **Orphan cleanup (`ReviewPhotoCleanupJob`):** Runs every **6 hours** (`11m` startup delay, `500`-row keyset scans) on scheduling nodes to delete unreferenced photo uploads older than **24 hours**.

### Storefront Rate Limits & Spam Protection

| Surface | Endpoint | Per-IP Rate Limit | Additional Protections |
| --- | --- | --- | --- |
| **Submit Review** | `POST /api/merchello/storefront/reviews` | `3 / min` and `12 / hr` | Silent `website` honeypot field; HTML tag stripping |
| **Upload Photo** | `POST /api/merchello/storefront/reviews/photos` | `12 / min` and `60 / hr` | `StorefrontCsrfValidator`; magic-byte verification |
| **Helpful Vote** | `POST /api/merchello/storefront/reviews/{reviewId}/vote` | `60 / min` | Per-customer or per-IP voter deduplication |
| **Token Submit Page** | `GET /reviews/submit/{token}` | `30 / min` | SHA-256 token hashing; `no-store` / `no-referrer` / `noindex` |
| **Unsubscribe** | `POST /reviews/unsubscribe` | `20 / min` | Store-prefix verification; RFC 8058 support |

## DataSync Migration, GDPR, Emails & Webhooks

- **CSV Migration (`ReviewsCsvSourceAdapter`, alias `reviews-csv`):** Import historical reviews under **Merchello → Catalog & Marketing → Import & Export** (Step 6 in Store Migration Studio) from **Judge.me** (2026 17-column and legacy schemas), **REVIEWS.io**, **Feefo**, **Trustpilot**, **Yotpo**, or Merchello Reviews CSV exports. Automatically cross-matches verified buyers against imported Customers and Invoices, deduplicates by `ExternalReviewId`, imports merchant replies and photos, and explicitly leaves IP address columns (`ip_address`, `reviewer_ip`, etc.) unmapped so raw IP PII is never stored. See [DataSync: Import, Export & Shopify Migration](./product-import-export.md#product-reviews-csv-migration).
- **GDPR DSAR & Right-to-Erasure:**
  - `ReviewsDsarExportContributor` includes both submitted `Reviews` and `ReviewInvitations` under the `"reviews"` section of customer DSAR export packages.
  - `ICustomerPrivacyService.EraseCustomerAsync` scrubs `ProductReviews` (`AuthorName = "Anonymous"`, clears `CustomerId`, `AuthorEmail`, and `ReviewerLocation`, redacts customer name/email tokens from `Title`, `Body`, and `MerchantReply`, deletes uploaded photo files from disk and imported photos from the media library, and sets `IsAnonymized = true`) while cancelling and anonymizing `ReviewInvitations`.
- **Transactional Emails (2 Topics):** `review.request` and `review.reminder` (with built-in MJML starter templates).
- **Outbound Webhooks (5 Topics):** `review.created`, `review.approved`, `review.status_changed`, `review.replied`, and `review.deleted`.
- **Search Index Sync:** Approving, changing status on, or deleting reviews automatically triggers `SearchIndexNotificationHandler` so storefront `sortBy=rating` stays up to date across Database, Lucene, Umbraco Search, and custom providers.

## REST API Reference

| Surface | Controller & Base Route | Endpoints |
| --- | --- | --- |
| **Backoffice Reviews** | `ReviewsApiController` (`/umbraco/api/v1/reviews`) | `GET ""`, `GET /summary`, `GET /{id:guid}` *(`Reviews.Read`)*; `PUT /{id:guid}/status`, `POST /bulk-status`, `PUT /{id:guid}/reply`, `DELETE /{id:guid}`, `POST /bulk-delete` *(`Reviews.Write`)* |
| **Backoffice Review Providers** | `ReviewProvidersApiController` (`/umbraco/api/v1/review-providers`) | `GET ""`, `GET /active`, `GET /{alias}/fields` *(`SettingsReadOrProvidersManage`)*; `PUT /{alias}/activate`, `PUT /{alias}/settings`, `POST /{alias}/test` *(`ProvidersManage`)* |
| **Storefront Reviews** | `StorefrontReviewsApiController` (`/api/merchello/storefront/reviews`) | `GET /products/{productRootId:guid}/summary`, `GET /products/{productRootId:guid}`, `GET /store`, `POST ""`, `POST /photos`, `GET /photos/{token}`, `POST /{reviewId:guid}/vote` |
| **Storefront Submission Pages** | `ReviewSubmissionController` | `GET /reviews/submit/{token}`, `GET /reviews/unsubscribe`, `POST /reviews/unsubscribe` *(plus store-prefixed `/{storePrefix}/reviews/...` routes)* |

## Related Guides

- [Creating Custom Review Providers](../extending/creating-review-providers.md)
- [Web Components Reference](../widgets/web-components.md) · [Razor Widgets & TagHelpers](../widgets/razor-widgets.md)
- [DataSync: Import, Export & Shopify Migration](./product-import-export.md) · [Headless Catalog API & Product Search](./product-search.md)
- [GDPR & Privacy](../customers/gdpr-and-privacy.md) · [Email System](../email/email-overview.md) · [Webhook API](../api/webhook-api.md)
