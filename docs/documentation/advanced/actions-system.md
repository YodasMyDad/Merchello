---
description: Add custom server-side, file-download, or Lit sidebar actions to Merchello backoffice entity dropdowns via IMerchelloAction and ExtensionManager.
---

# Actions System

The actions system adds custom items to the backoffice **Actions** dropdown on invoices, orders, products, variants, customers, warehouses, and suppliers. When no actions match a page's category, the dropdown hides automatically.

!!! tip "Working Example"
    `src/Merchello.ActionExamples/` is a complete Razor Class Library (RCL) with 14 action classes (Sidebar + Download for all 7 categories) and a TypeScript/Vite build pipeline.

## How It Works

1. Implement `IMerchelloAction` in your project or NuGet package.
2. `ActionResolver` (singleton `IActionResolver`) discovers implementations via `ExtensionManager` using a dedicated DI scope (`ActivatorUtilities.CreateInstance`) and caches them. Duplicate `Key` values (case-insensitive) log a warning and keep only the first instance.
3. Actions appear in the matching category's dropdown sorted by `SortOrder` (ascending).

External plugin assemblies not yet loaded at startup must be passed to `AddMerchello(pluginAssemblies)`.

## Categories & Behaviors

### `ActionCategory`

| Category | Location | Populated IDs |
| --- | --- | --- |
| `Invoice` | Invoice detail header | `InvoiceId` |
| `Order` | Per-fulfilment order card | `InvoiceId`, `OrderId` |
| `ProductRoot` | Product detail header | `ProductRootId` |
| `Product` | Variant detail header | `ProductRootId`, `ProductId` |
| `Customer` | Customer edit modal | `CustomerId` |
| `Warehouse` | Warehouse detail header | `WarehouseId` |
| `Supplier` | Supplier edit modal | `SupplierId` |

### `ActionBehavior`

| Behavior | Execution |
| --- | --- |
| `ServerSide` | Calls `ExecuteAsync` on the server and shows a backoffice success/error notification. Also callable directly from visual workflows via **`Merchello → Invoke Merchello Action`** when [`Umbraco.Community.Merchello.Automate`](../automation/extending-and-loops.md#calling-existing-imerchelloaction-plugins-from-automate) is installed. |
| `Download` | Calls `ExecuteAsync` and triggers a browser file download from the returned `FileBytes`. |
| `Sidebar` | Dynamically imports `SidebarJsModule` (if set) and mounts `SidebarElementTag` in an Umbraco sidebar modal. |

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
| `Key` | `string` | Yes | Unique key (e.g., `"my-company.export-csv"`) |
| `DisplayName` | `string` | Yes | Dropdown label |
| `Category` | `ActionCategory` | Yes | Target backoffice page |
| `Behavior` | `ActionBehavior` | Yes | `ServerSide`, `Download`, or `Sidebar` |
| `Icon` | `string?` | No | Umbraco icon class (e.g., `"icon-document"`) |
| `Description` | `string?` | No | Tooltip text |
| `SortOrder` | `int` | No | Dropdown order (default `1000`, lower = first) |
| `SidebarJsModule` | `string?` | No | ES module URL for `Sidebar` actions |
| `SidebarElementTag` | `string?` | No | Custom element tag for `Sidebar` actions |
| `SidebarSize` | `string` | No | Modal size: `"small"`, `"medium"` (default), `"large"` |
| `RequiredPermission` | `string?` | No | Optional granular `Merchello.*` permission verb (e.g., `MerchelloPermissions.Orders.Write`); when set, `ActionsApiController` filters and enforces it automatically (see [Permissions & Roles (RBAC)](../store-configuration/permissions-and-rbac.md)) |

### `ActionContext` & `ActionResult`

```csharp
public record ActionContext
{
    public ActionCategory Category { get; init; }
    public Guid? InvoiceId { get; init; }
    public Guid? OrderId { get; init; }
    public Guid? ProductRootId { get; init; }
    public Guid? ProductId { get; init; }
    public Guid? CustomerId { get; init; }
    public Guid? WarehouseId { get; init; }
    public Guid? SupplierId { get; init; }
    public Dictionary<string, object>? Data { get; init; }
}
```

Return `ActionResult.Ok("Done.")`, `ActionResult.Fail("Reason.")`, or `new ActionResult { Success = true, FileBytes = bytes, FileName = "export.csv", ContentType = "text/csv" }`.

## Examples

### Server-Side Action

Actions support standard constructor injection:

```csharp
public class MarkInvoiceReviewedAction(IInvoiceService invoiceService) : IMerchelloAction
{
    public ActionMetadata Metadata => new()
    {
        Key = "my-company.mark-reviewed",
        DisplayName = "Mark as Reviewed",
        Category = ActionCategory.Invoice,
        Behavior = ActionBehavior.ServerSide,
        Icon = "icon-check",
        SortOrder = 100
    };

    public async Task<ActionResult> ExecuteAsync(
        ActionContext context,
        CancellationToken cancellationToken = default)
    {
        if (context.InvoiceId is not { } invoiceId)
            return ActionResult.Fail("No invoice ID provided.");

        var result = await invoiceService.AddNoteAsync(new AddInvoiceNoteParameters
        {
            InvoiceId = invoiceId,
            Text = "Marked as reviewed",
            VisibleToCustomer = false
        }, cancellationToken);

        return result.Success
            ? ActionResult.Ok("Invoice marked as reviewed.")
            : ActionResult.Fail(result.Messages.FirstOrDefault()?.Message ?? "Failed to update invoice.");
    }
}
```

### Download Action

```csharp
public class ExportInvoiceCsvAction(IInvoiceService invoiceService) : IMerchelloAction
{
    public ActionMetadata Metadata => new()
    {
        Key = "my-company.export-csv",
        DisplayName = "Export CSV",
        Category = ActionCategory.Invoice,
        Behavior = ActionBehavior.Download,
        Icon = "icon-download-alt",
        SortOrder = 200
    };

    public async Task<ActionResult> ExecuteAsync(
        ActionContext context,
        CancellationToken cancellationToken = default)
    {
        if (context.InvoiceId is not { } invoiceId)
            return ActionResult.Fail("No invoice ID provided.");

        var invoice = await invoiceService.GetInvoiceAsync(invoiceId, cancellationToken);
        if (invoice == null)
            return ActionResult.Fail("Invoice not found.");

        var csv = new StringBuilder();
        csv.AppendLine("SKU,Name,Quantity,UnitPrice,LineTotal");
        foreach (var line in (invoice.Orders ?? []).SelectMany(o => o.LineItems ?? []))
            csv.AppendLine($"{line.Sku},{line.Name},{line.Quantity},{line.Amount},{line.Amount * line.Quantity}");

        return new ActionResult
        {
            Success = true,
            FileBytes = Encoding.UTF8.GetBytes(csv.ToString()),
            FileName = $"invoice-{invoice.InvoiceNumber}.csv",
            ContentType = "text/csv"
        };
    }
}
```

### Sidebar Action

**C# action class:**

```csharp
public class CustomerNotesAction : IMerchelloAction
{
    public ActionMetadata Metadata => new()
    {
        Key = "my-company.customer-notes",
        DisplayName = "Customer Notes",
        Category = ActionCategory.Invoice,
        Behavior = ActionBehavior.Sidebar,
        Icon = "icon-message",
        SidebarJsModule = "/_content/MyCompany.Merchello.Notes/customer-notes-panel.js",
        SidebarElementTag = "my-customer-notes-panel",
        SidebarSize = "medium"
    };

    public Task<ActionResult> ExecuteAsync(ActionContext context, CancellationToken ct = default)
        => Task.FromResult(ActionResult.Ok());
}
```

!!! important "RCL Static Asset Path & Auth Context"
    - Set `SidebarJsModule` to `/_content/{AssemblyName}/...` (not `/App_Plugins/...`) so dynamic `import()` resolves the RCL asset URL served by ASP.NET Core.
    - Extend `UmbElementMixin(LitElement)` and import from `@umbraco-cms/backoffice/external/lit` (not `"lit"` directly). Consume `UMB_AUTH_CONTEXT` to attach the Bearer token on API calls.

**TypeScript sidebar panel:**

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
    this.consumeContext(UMB_AUTH_CONTEXT, (authContext) => {
      if (!authContext) return;
      const config = authContext.getOpenApiConfiguration();
      this.#tokenFn = config.token;
      this.#baseUrl = config.base ?? "";
      this._loadNotes();
    });
  }

  private async _getHeaders(): Promise<Record<string, string>> {
    const headers: Record<string, string> = { "Content-Type": "application/json" };
    const token = await this.#tokenFn?.();
    if (token) headers["Authorization"] = `Bearer ${token}`;
    return headers;
  }

  private async _loadNotes(): Promise<void> {
    const res = await fetch(`${this.#baseUrl}/api/my-notes/${this.invoiceId}`, {
      credentials: "same-origin",
      headers: await this._getHeaders(),
    });
    if (res.ok) this._notes = await res.text();
    this._loading = false;
  }

  private async _handleSave(): Promise<void> {
    await fetch(`${this.#baseUrl}/api/my-notes/${this.invoiceId}`, {
      method: "POST",
      credentials: "same-origin",
      headers: await this._getHeaders(),
      body: JSON.stringify({ notes: this._notes }),
    });
    this.closeModal?.();
  }

  override render() {
    if (this._loading) return html`<uui-loader></uui-loader>`;
    return html`
      <uui-box headline="Customer Notes">
        <uui-textarea label="Notes" .value=${this._notes}
          @change=${(e: Event) => (this._notes = (e.target as HTMLTextAreaElement).value)}>
        </uui-textarea>
        <uui-button look="primary" label="Save" @click=${this._handleSave}>Save</uui-button>
      </uui-box>
    `;
  }
}
```

**Properties injected onto sidebar elements by `merchello-action-sidebar-modal`:**

`invoiceId`, `orderId`, `productRootId`, `productId`, `customerId`, `warehouseId`, `supplierId` (matching the category), plus `actionKey` (`string`) and `closeModal` (`() => void`).

## Project Setup & Working Example

- **ServerSide / Download only:** Create a .NET class library referencing `Umbraco.Community.Merchello.Core`, implement `IMerchelloAction`, and reference it from your Umbraco web project.
- **Sidebar actions:** Use a Razor Class Library (`Microsoft.NET.Sdk.Razor`) with Vite bundling TypeScript panels into `wwwroot/` (externalizing `/^@umbraco/`) and serving them from `/_content/{AssemblyName}/`.

`src/Merchello.ActionExamples/` ships 14 working actions (`{Category}DialogOpenAction` + `{Category}CsvDownloadAction` for `Invoice`, `Order`, `ProductRoot`, `Product`, `Customer`, `Supplier`, and `Warehouse`):

```bash
cd src/Merchello.ActionExamples/Client && npm ci && npm run build
cd .. && dotnet build
```

Bundle output: `/_content/Merchello.ActionExamples/merchello-action-examples.js` (with Umbraco manifest in `Client/public/App_Plugins/Merchello.ActionExamples/umbraco-package.json`).

## API Endpoints

Used internally by the backoffice dropdown (`ActionsApiController`):

| Method | Endpoint | Description |
| --- | --- | --- |
| `GET` | `/umbraco/api/v1/actions?category={category}` | List actions for a category |
| `POST` | `/umbraco/api/v1/actions/execute` | Execute a `ServerSide` action |
| `POST` | `/umbraco/api/v1/actions/download` | Execute a `Download` action and stream file bytes |

## Key Files

| File | Description |
| --- | --- |
| `src/Merchello.Core/Actions/Interfaces/IMerchelloAction.cs` | Action contract |
| `src/Merchello.Core/Actions/Models/ActionMetadata.cs` | Metadata record |
| `src/Merchello.Core/Actions/Models/ActionContext.cs` | Execution context |
| `src/Merchello.Core/Actions/Models/ActionResult.cs` | Result record + `Ok`/`Fail` helpers |
| `src/Merchello.Core/Actions/Models/ActionCategory.cs` / `ActionBehavior.cs` | Category and behavior enums |
| `src/Merchello.Core/Actions/ActionResolver.cs` | Discovery, deduplication, and caching |
| `src/Merchello/Controllers/ActionsApiController.cs` | Backoffice API endpoints |
| `src/Merchello/Client/src/shared/modals/action-sidebar-modal.element.ts` | Sidebar modal loader |

## Related Guides

- [Extension Manager](../extending/extension-manager.md)
- [Backoffice Overview](../backoffice/backoffice-overview.md)
- [Admin API Overview](../api/admin-api.md)
