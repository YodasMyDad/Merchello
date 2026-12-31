---
description: Add custom server-side, file-download, or Lit sidebar actions to Merchello backoffice entity dropdowns via IMerchelloAction and ExtensionManager.
---

# Actions System

The actions system adds custom items to the backoffice **Actions** dropdown on invoices, orders, products, variants, customers, warehouses, and suppliers. When no actions match a page's category, the dropdown hides automatically.

!!! tip "Working Example"
    `src/Merchello.ActionExamples/` is a complete Razor Class Library (RCL) with **15** action classes (Sidebar + Download for all 7 categories, plus `OrderServerSideAuditAction.cs`) and a TypeScript/Vite build pipeline.

## How It Works

1. Implement `IMerchelloAction` in your project or NuGet package.
2. `ActionResolver` (singleton `IActionResolver`) discovers implementations via `ExtensionManager` using a dedicated DI scope (`ActivatorUtilities.CreateInstance`) and caches them. Case-insensitive duplicate `Key` values log a warning and keep only the first instance.
3. Matching actions render in the category dropdown sorted by `SortOrder` (ascending). Pass external assemblies not loaded at startup to `AddMerchello(pluginAssemblies)`.

## Categories & Behaviors

| `ActionCategory` | Location | Populated `ActionContext` IDs |
| --- | --- | --- |
| `Invoice` | Invoice detail header | `InvoiceId` |
| `Order` | Per-fulfilment order card | `InvoiceId`, `OrderId` |
| `ProductRoot` | Product detail header | `ProductRootId` |
| `Product` | Variant detail header | `ProductRootId`, `ProductId` |
| `Customer` | Customer edit modal | `CustomerId` |
| `Warehouse` | Warehouse detail header | `WarehouseId` |
| `Supplier` | Supplier edit modal | `SupplierId` |

| `ActionBehavior` | Execution |
| --- | --- |
| `ServerSide` | Calls `ExecuteAsync` on the server and displays a backoffice notification. Also invokable from visual workflows via **`Merchello → Invoke Merchello Action`** when [`Umbraco.Community.Merchello.Automate`](../automation/extending-and-loops.md#calling-existing-imerchelloaction-plugins) is installed. |
| `Download` | Calls `ExecuteAsync` and triggers a browser download from `ActionResult.FileBytes` / `FileName` / `ContentType`. |
| `Sidebar` | Dynamically imports `SidebarJsModule` and mounts `SidebarElementTag` in an Umbraco sidebar modal. |

## Core Contracts

```csharp
public interface IMerchelloAction
{
    ActionMetadata Metadata { get; }
    Task<ActionResult> ExecuteAsync(ActionContext context, CancellationToken cancellationToken = default);
}
```

### `ActionMetadata`

| Property | Type | Required | Description |
| --- | --- | --- | --- |
| `Key` | `string` | Yes | Unique key (e.g. `"my-company.export-csv"`) |
| `DisplayName` | `string` | Yes | Dropdown label |
| `Category` | `ActionCategory` | Yes | Target backoffice page |
| `Behavior` | `ActionBehavior` | Yes | `ServerSide`, `Download`, or `Sidebar` |
| `Icon` | `string?` | No | Umbraco icon class (e.g. `"icon-document"`) |
| `Description` | `string?` | No | Tooltip text |
| `SortOrder` | `int` | No | Dropdown order (default `1000`, lower = first) |
| `SidebarJsModule` | `string?` | No | ES module URL for `Sidebar` actions |
| `SidebarElementTag` | `string?` | No | Custom element tag for `Sidebar` actions |
| `SidebarSize` | `string` | No | `"small"`, `"medium"` (default), `"large"` |
| `RequiredPermission` | `string?` | No | Optional granular `Merchello.*` verb (e.g. `MerchelloPermissions.Orders.Write`); enforced automatically by the Backoffice and by automations. When `null`, a safe default is derived from `Category` and `Behavior` (see below; [Permissions & Roles](../store-configuration/permissions-and-rbac.md)) |

**Default permission derivation when `RequiredPermission` is `null` (the same in the Backoffice and in an [automation](../automation/actions.md)):**

- `Customer`: `Download` → `Merchello.Customers.Export`, `Sidebar` → `Merchello.Customers.Read`, `ServerSide` → `Merchello.Customers.Write`
- `Order` / `Invoice`: `Download` or `Sidebar` → `Merchello.Orders.Read`, `ServerSide` → `Merchello.Orders.Write`
- `Product` / `ProductRoot`: `Download` or `Sidebar` → `Merchello.Catalog.Read`, `ServerSide` → `Merchello.Catalog.Write`
- `Warehouse` / `Supplier`: `Download` or `Sidebar` → `Merchello.Settings.Read`, `ServerSide` → `Merchello.Settings.Write`

### `ActionContext` & `ActionResult`

`ActionContext` carries `Category`, nullable entity IDs (`InvoiceId`, `OrderId`, `ProductRootId`, `ProductId`, `CustomerId`, `WarehouseId`, `SupplierId`), and optional `Dictionary<string, object>? Data`. Return `ActionResult.Ok("Done.")`, `ActionResult.Fail("Reason.")`, or `new ActionResult { Success = true, FileBytes = bytes, FileName = "export.csv", ContentType = "text/csv" }`.

## Examples

### Server-Side & Download Actions (Constructor Injection Supported)

```csharp
public class MarkInvoiceReviewedAction(IInvoiceService invoiceService) : IMerchelloAction
{
    public ActionMetadata Metadata => new()
    {
        Key = "my-company.mark-reviewed", DisplayName = "Mark as Reviewed",
        Category = ActionCategory.Invoice, Behavior = ActionBehavior.ServerSide,
        Icon = "icon-check", SortOrder = 100
    };

    public async Task<ActionResult> ExecuteAsync(ActionContext context, CancellationToken ct = default)
    {
        if (context.InvoiceId is not { } invoiceId) return ActionResult.Fail("No invoice ID provided.");
        var result = await invoiceService.AddNoteAsync(new AddInvoiceNoteParameters
        {
            InvoiceId = invoiceId, Text = "Marked as reviewed", VisibleToCustomer = false
        }, ct);
        return result.Success
            ? ActionResult.Ok("Invoice marked as reviewed.")
            : ActionResult.Fail(result.Messages.FirstOrDefault()?.Message ?? "Failed to update invoice.");
    }
}
```

For `ActionBehavior.Download`, return `new ActionResult { Success = true, FileBytes = Encoding.UTF8.GetBytes(csv), FileName = $"invoice-{invoice.InvoiceNumber}.csv", ContentType = "text/csv" }`.

### Sidebar Action

```csharp
public class CustomerNotesAction : IMerchelloAction
{
    public ActionMetadata Metadata => new()
    {
        Key = "my-company.customer-notes", DisplayName = "Customer Notes",
        Category = ActionCategory.Invoice, Behavior = ActionBehavior.Sidebar,
        Icon = "icon-message", SidebarSize = "medium",
        SidebarJsModule = "/_content/MyCompany.Merchello.Notes/customer-notes-panel.js",
        SidebarElementTag = "my-customer-notes-panel"
    };

    public Task<ActionResult> ExecuteAsync(ActionContext context, CancellationToken ct = default)
        => Task.FromResult(ActionResult.Ok());
}
```

!!! important "RCL Static Asset Path & Auth Context (Umbraco 17 / 18 / 19)"
    - Set `SidebarJsModule` to `/_content/{AssemblyName}/...` (not `/App_Plugins/...`) so dynamic `import()` resolves the RCL asset URL.
    - Extend `UmbElementMixin(LitElement)` and import from `@umbraco-cms/backoffice/external/lit` (not `"lit"` directly). Consume `UMB_AUTH_CONTEXT` to attach the Bearer token on Umbraco 17/18 **and** pass `credentials: "include"` on `fetch()` so **Umbraco 19's `httpOnly` cookie-based backoffice authentication** works seamlessly when `token()` returns `undefined`.

```typescript
import { LitElement, html, customElement, property, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_AUTH_CONTEXT } from "@umbraco-cms/backoffice/auth";

@customElement("my-customer-notes-panel")
export class MyCustomerNotesPanel extends UmbElementMixin(LitElement) {
  @property({ type: String }) invoiceId = "";
  @property({ type: String }) actionKey = "";
  @property({ attribute: false }) closeModal: (() => void) | null = null;
  @state() private _notes = "";
  @state() private _loading = true;
  #tokenFn?: () => Promise<string | undefined>;
  #baseUrl = "";

  constructor() {
    super();
    this.consumeContext(UMB_AUTH_CONTEXT, (ctx) => {
      if (!ctx) return;
      const cfg = ctx.getOpenApiConfiguration();
      this.#tokenFn = cfg.token;
      this.#baseUrl = cfg.base ?? "";
      this._loadNotes();
    });
  }

  private async _headers(): Promise<Record<string, string>> {
    const token = await this.#tokenFn?.();
    return { "Content-Type": "application/json", ...(token ? { Authorization: `Bearer ${token}` } : {}) };
  }

  private async _loadNotes(): Promise<void> {
    const res = await fetch(`${this.#baseUrl}/api/my-notes/${this.invoiceId}`, { credentials: "include", headers: await this._headers() });
    if (res.ok) this._notes = await res.text();
    this._loading = false;
  }

  override render() {
    if (this._loading) return html`<uui-loader></uui-loader>`;
    return html`<uui-box headline="Customer Notes">
      <uui-textarea label="Notes" .value=${this._notes} @change=${(e: Event) => (this._notes = (e.target as HTMLTextAreaElement).value)}></uui-textarea>
      <uui-button look="primary" label="Save" @click=${() => this.closeModal?.()}>Save</uui-button>
    </uui-box>`;
  }
}
```

**Properties injected onto sidebar elements by `merchello-action-sidebar-modal`:** matching category entity IDs (`invoiceId`, `orderId`, `productRootId`, `productId`, `customerId`, `warehouseId`, `supplierId`), plus `actionKey` (`string`) and `closeModal` (`() => void`).

## Project Setup, Working Example & Endpoints

- **ServerSide / Download only:** .NET class library referencing `Umbraco.Community.Merchello.Core`.
- **Sidebar actions:** Razor Class Library (`Microsoft.NET.Sdk.Razor`) with Vite bundling panels into `wwwroot/` (externalizing `/^@umbraco/`) served from `/_content/{AssemblyName}/`.
- **`src/Merchello.ActionExamples/`** ships **15** working actions (`{Category}DialogOpenAction` + `{Category}CsvDownloadAction` for all 7 categories, plus `OrderServerSideAuditAction.cs`). Build via `cd src/Merchello.ActionExamples/Client && npm ci && npm run build && cd .. && dotnet build` → `/_content/Merchello.ActionExamples/merchello-action-examples.js` (manifest in `Client/public/App_Plugins/Merchello.ActionExamples/umbraco-package.json`).

| Method | Endpoint (`ActionsApiController`) | Description |
| --- | --- | --- |
| `GET` | `/umbraco/api/v1/actions?category={category}` | List actions for a category |
| `POST` | `/umbraco/api/v1/actions/execute` | Execute a `ServerSide` action |
| `POST` | `/umbraco/api/v1/actions/download` | Execute a `Download` action and stream file bytes |

**Key files:** `src/Merchello.Core/Actions/{Interfaces/IMerchelloAction.cs,Models/Action*.cs,ActionResolver.cs}`, `src/Merchello/Controllers/ActionsApiController.cs`, `src/Merchello/Client/src/shared/modals/action-sidebar-modal.element.ts`.

## Related Guides

- [Extension Manager](../extending/extension-manager.md) | [Backoffice Overview](../backoffice/backoffice-overview.md) | [Admin API Overview](../api/admin-api.md)
