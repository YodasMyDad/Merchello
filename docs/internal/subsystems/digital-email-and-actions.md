# Digital Products, Email System & Merchello Actions

Code-verified internal reference for digital products, transactional email, and backoffice actions.
See [architecture.md](../architecture.md), [services-and-apis.md](../services-and-apis.md) (routes), and [events-jobs-caching.md](../events-jobs-caching.md) (handler priorities & shared `OutboundDelivery` retry/bridge semantics).

## 1. Digital Products

**Code:** `src/Merchello.Core/DigitalProducts/`, `src/Merchello/Controllers/DownloadsController.cs`

- **Schema & `ProductRoot.ExtendedData` keys (`Constants.ExtendedDataKeys`, `ProductRootDigitalExtensions`):**
  - `merchelloDownloadLinks` (`DownloadLinkDbMapping`): unique `Token` (200), indexes on `InvoiceId`/`CustomerId`, CLR UTC `DateCreated`. Ignored computed props: `IsValid`, `DownloadUrl`, `RemainingDownloads`.
  - Store settings ONLY in 4 constant keys: `DigitalDeliveryMethod` (`InstantDownload=0` default | `EmailDelivered=1`), `DigitalFileIds` (JSON `List<string>` of Umbraco Media GUIDs), `DownloadLinkExpiryDays` (`30`; `0` = never), `MaxDownloadsPerLink` (`0` = unlimited). `ProductService.TryApplyDigitalProductSettings` clears all 4 when `IsDigitalProduct == false` and validates/deduplicates when `true`.
- **Configuration & Diagnostics:** `MerchelloSettings.DownloadTokenSecret` (≥32 chars), `DefaultDownloadLinkExpiryDays` (30), `DefaultMaxDownloadsPerLink` (0), DB-first `Store.WebsiteUrl`. Enforced lazily by `DigitalProductService.ValidateConfiguration()` and proactively flagged by `LogStoreConfigurationDiagnosticsHandler` + `StoreConfigurationHealthCheck` whenever digital products exist.
- **HMAC Tokens & Validation (`DownloadLinkFactory`, `IDigitalProductService`):**
  - Format: `{linkId:N}-{base64url(HMACSHA256("{linkId}:{customerId}:{mediaId}", DownloadTokenSecret))}`.
  - Validation splits on first `-` → loads `DownloadLink` → `CryptographicOperations.FixedTimeEquals` → enforces customer ownership (`link.CustomerId != Guid.Empty`, rejecting mismatched/anonymous with generic `"Invalid download token"`) → checks `ExpiresUtc` and `MaxDownloads`.
  - `CreateDownloadLinksAsync` is idempotent per `InvoiceId`. `RegenerateDownloadLinksAsync` deletes and recreates links (invalidating old tokens). `DownloadLinkFactory.ReSignToken()` re-signs tokens during `ICustomerMergeService` merges.
- **Checkout & Fulfilment:** Digital items require an authenticated customer account (no guest checkout) and disallow variant options (`IsVariant = false` add-ons only). `DigitalProductPaymentHandler` (`1500`, `PaymentCreatedNotification` / `PaymentCapturedNotification` when `Paid`) creates links, auto-completes digital-only invoices (`OrderStatus.Completed`), and publishes `DigitalProductDeliveredNotification` (`digital.delivered`) for **both** `InstantDownload` and `EmailDelivered`.
- **`DownloadsController` (`api/merchello/downloads`):** Intentionally omits `[Authorize]` so SPAs receive `401` JSON instead of HTML login redirects; resolves Umbraco member → linked `Customer`. `GET {token}` enforces `[EnableRateLimiting("downloads")]` (30/min, queue 5), `wwwroot` path-traversal check via `Path.GetRelativePath`, records download, and streams `PhysicalFile` (`403` limit reached, `404` invalid/expired, `400` other).

## 2. Email System

**Code:** `src/Merchello.Core/Email/`, `src/Merchello/Email/`, `src/Merchello/Controllers/Email*ApiController.cs`

- **Storage & Topics:** `merchelloEmailConfigurations` (`Topic`, `Enabled`, `{Topic, Enabled}`, `ReplyToExpression`, `AttachmentAliases` JSON, plus additive Phase 6 no-code copy fields `UseCustomCopy` default `false`, `HeadingExpression`, `BodyContent`, `CtaLabelExpression`, `CtaUrlExpression`, `FooterCopyExpression`, `IncludeOrderSummary` default `true`) + shared `merchelloOutboundDeliveries` (`DeliveryType = Email (1)`). Deleting a config abandons its `Pending`/`Retrying` rows and deletes temp attachment folders post-commit. Sent/failed counters update atomically via `ExecuteUpdateAsync`.
- **No-Code Email Copy & Branding (`IEmailContentSanitizer`, `ICustomEmailCopyRenderer`, `EmailStarterCopyProvider`):**
  - Store-level email branding persists in `MerchelloStore.EmailJson` (`MerchelloStoreEmailSettings`: `HeaderLogoMediaKey`, `HeaderBackgroundColor`, `LogoMaxWidth` 40–400 default 150, `DefaultFooterText`, `SocialLinks` up to 10 validated HTTP/HTTPS links) with zero schema migration and flows into both `MjmlHelper` (all built-in/host `.cshtml` templates) and `CustomEmailCopyRenderer`.
  - When `EmailConfiguration.UseCustomCopy == false` (default), `EmailService` delegates directly to `IEmailTemplateRenderer` so host `/Views/Emails/*.cshtml` overrides keep working unchanged. When `UseCustomCopy == true`, `CustomEmailCopyRenderer` resolves `{{token}}` expressions with HTML encoding, sanitizes rich body HTML through `EmailContentSanitizer` (`Ganss.Xss.HtmlSanitizer` strict email-safe allowlist, stripping raw `<mj-*>` tags first and validating `http`/`https`/`mailto` links), appends optional topic-aware Order/Shipment/AbandonedCart/Return/Upsell summaries (`IncludeOrderSummary`), validates CTA URLs (`http`/`https`/`mailto`), and compiles theme-aware MJML via `IMjmlCompiler` (failing closed on MJML errors).
  - Backoffice `Emails` editor adds the **Content & Preview** tab (`tab/content`) with `SiteOverride` advisory callout, starter copy loader (`GET emails/topics/{topic}/starter-copy`), formatting toolbar, clickable cursor token insertion, and debounced sandboxed `<iframe sandbox="" .srcdoc>` desktop/mobile live preview. Both email configurations and store `EmailBranding` round-trip through `IStoreConfigSyncService`.
- **`EmailNotificationHandler` (`2100`):** Handles **46** notifications across **51** topics in **13** categories (`EmailTopicRegistry.cs`), sets `State["EmailsQueued"]` + `State["LastEmailDeliveryId"]`, and attempts bounded 5s inline dispatch (`TryDeliverInlineAsync`). Categories: Orders/Invoices (incl. `order.custom_status_changed`), Payments, Shipping, Customers (incl. `customer.marketing_confirmation`), Inventory, Checkout/Abandoned, Digital, Fulfilment, **Gift Cards** (`gift_card.delivered`, `gift_card.expiring`), **Draft Orders** (`draft_order.payment_link`), **Reviews**, **Returns**, and **Subscriptions**.
- **Delivery & Security (`EmailService`):**
  - Sender resolution: `FromExpression` → `DefaultFromAddress`/`DefaultFromName` → `Store.Email` → `null`. Reply-To: `ReplyToExpression` → `DefaultReplyToAddress`.
  - Unresolved `{{tokens}}`, malformed addresses, or template/MJML errors fail fast at queue time (`Failed` + `IncrementFailedCountAsync`).
  - Abandoned-cart topics attach RFC 8058 `List-Unsubscribe` / `List-Unsubscribe-Post` headers.
  - `DeliverAsync` claims `Pending`/`Retrying` → `Sending`, sends via Umbraco `IEmailSender` (`emailType: "MerchelloEmail"`), **redacts `EmailBody`** post-send for sensitive topics (`customer.password_reset`, `digital.delivered`; `RetryDeliveryAsync` rejects redacted bodies), deletes temp attachments on `Succeeded` or permanent `Failed`, and recovers stale `Sending` (>10m) in `OutboundDeliveryJob`.
  - Diagnostics: `SendTestEmailAsync` (`"[TEST] "` prefix, omits CC/BCC, uses `ISampleNotificationFactory`), `PreviewAsync`/`PreviewDraftAsync`, `GetSmtpStatus()`.
- **Built-In RCL Templates, Razor & MJML:**
  - **35** compiled MJML `.cshtml` templates ship in `src/Merchello/App_Plugins/Merchello/Views/Emails/` (`RazorCompiledEmailTemplateProvider` + `EmailTemplateDiscoveryService` classify `BuiltIn` / `SiteOverride` / `SiteCustom`). `EmailStarterPresetsService` (`POST emails/starter-configs` & `DbSeeder`) idempotently seeds all **36** starter configs **disabled by default**.
  - `EmailRazorViewRenderer` renders in an isolated `DefaultHttpContext` (never mutates live `RouteData`/`TempData`), searches host `/Views/Emails/{0}.cshtml` before RCL `/App_Plugins/Merchello/Views/Emails/{0}.cshtml` (enforcing containment), and **fails closed** on `Mjml.Net` compile errors (`MjmlCompiler`, `Beautify = false`) so raw `<mjml>` is never emailed.
  - `@Html.Mjml()` (`MjmlHelper`) reads `EmailThemeSettings`/currency/`WebsiteUrl` DB-first, sanitizes URLs (`http`/`https`/`mailto` only), and powers `Shared/{_EmailHeader,_EmailFooter,_OrderSummary,_UpsellSuggestions}.cshtml`.
  - `EmailTokenResolver`: supports `{{path}}` and `{{path | fallback}}` on `EmailModel<TNotification>` (`store`/`config`/`notification` prefixes or direct property fallthrough, recursion depth **4**, `HasUnresolvedTokens` guard; splits addresses on `,`/`;`).
- **Pluggable Attachments (`IEmailAttachment<TNotification>`):**
  - Discovered per scope via `ExtensionManager` (`Alias` regex `^[a-z][a-z0-9]*(-[a-z0-9]+)*$`, globally unique). Built-ins: `invoice-saved-pdf`, `order-invoice-pdf`, `order-line-items-csv`.
  - Sorted alphabetically; exceptions logged & skipped; caps: `MaxAttachmentSizeBytes` (10 MB), `MaxTotalAttachmentSizeBytes` (25 MB). Stored in `{AttachmentStoragePath}/{deliveryId}/{sanitizedName}` (`App_Data/Email_Attachments`, path-traversal guarded); `EmailAttachmentCleanupJob` (15m delay, 6h loop) purges folders >`AttachmentRetentionHours` (72h).

## 3. Merchello Actions

**Code:** `src/Merchello.Core/Actions/`, `src/Merchello/Controllers/ActionsApiController.cs`, `src/Merchello.ActionExamples/`

- **Contract (`IMerchelloAction`, `ActionResolver` Scoped):** Exposes `ActionMetadata` (`Key`, `DisplayName`, `Category`, `Behavior`, `Icon`, `Description`, `SortOrder = 1000`, `RequiredPermission?`, `SidebarJsModule`, `SidebarElementTag`, `SidebarSize = "medium"`) and `ExecuteAsync(ActionContext, ct)` → `ActionResult` (`Ok`, `Fail`, or `FileBytes`/`FileName`/`ContentType`). Case-insensitive `Key` dedup (first wins + warning), sorted by `SortOrder` asc.
- **`ActionCategory` → `ActionContext` IDs:** `Invoice` (`InvoiceId`), `Order` (`InvoiceId`, `OrderId`), `ProductRoot` (`ProductRootId`), `Product` (`ProductRootId`, `ProductId`), `Customer` (`CustomerId`), `Warehouse` (`WarehouseId`), `Supplier` (`SupplierId`), plus free-form `Data`.
- **Behaviors & API (`ActionsApiController`, dynamic per-action RBAC):**
  - `GET actions?category=...&behavior=...`: `Category` PascalCase, `Behavior` camelCase (`serverSide`, `download`, `sidebar`).
  - `POST actions/execute` (`ServerSide` only), `POST actions/download` (`Download` only).
  - `Sidebar`: `merchello-actions-dropdown` dynamically `import()`s `SidebarJsModule` and mounts `SidebarElementTag` inside `merchello-action-sidebar-modal` with entity IDs + `actionKey` + `closeModal`.
- **RCL & Frontend Gotchas (`src/Merchello.ActionExamples/`):**
  - `SidebarJsModule` MUST use `/_content/{AssemblyName}/...` (not `/App_Plugins/...`) so native JS `import()` resolves RCL static assets.
  - Sidebar panels extend `UmbElementMixin(LitElement)`, import Lit from `@umbraco-cms/backoffice/external/lit` (Vite external), and use `UMB_AUTH_CONTEXT` + `credentials: "same-origin"`.
  - `merchello-actions-dropdown` uses `popover="manual"` (escapes `overflow: hidden`) and triggers blob downloads via a hidden `<a>` inside `shadowRoot` with `e.stopImmediatePropagation()` so Umbraco's router doesn't hijack it.
  - `Merchello.ActionExamples` ships **15** reference actions (7 `Sidebar` + 7 `Download` + `OrderServerSideAuditAction` `ServerSide`) and **7** sidebar panels bundled to `/_content/Merchello.ActionExamples/merchello-action-examples.js`.
