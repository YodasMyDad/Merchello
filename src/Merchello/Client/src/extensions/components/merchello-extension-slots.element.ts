import { LitElement, css, html, nothing, customElement, property, state } from "@umbraco-cms/backoffice/external/lit";
import type { PropertyValues } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { umbExtensionsRegistry } from "@umbraco-cms/backoffice/extension-registry";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import type {
  ManifestMerchelloAnalyticsWidget,
  ManifestMerchelloBulkAction,
  ManifestMerchelloOrderLineAction,
  ManifestMerchelloOrderProperty,
  MerchelloAnalyticsTimeframe,
  MerchelloBulkActionTarget,
} from "@extensions/types/extension.types.js";
import {
  filterBulkActionsForTarget,
  isProtectedOrderProperty,
  sortExtensionManifests,
} from "@extensions/types/extension.types.js";
import { localizeTerm } from "@localization/utils/localize.js";

/**
 * Renders registered `merchelloAnalyticsWidget` extensions on the Analytics dashboard,
 * passing `storeId` and `timeframe` automatically.
 */
@customElement("merchello-analytics-widgets-slot")
export class MerchelloAnalyticsWidgetsSlotElement extends UmbElementMixin(LitElement) {
  @property({ type: String })
  storeId: string | null = null;

  @property({ attribute: false })
  timeframe: MerchelloAnalyticsTimeframe = { startDate: "", endDate: "" };

  @state()
  private _manifests: ManifestMerchelloAnalyticsWidget[] = [];

  #mountedWidgets = new Map<string, HTMLElement>();
  #loadingAliases = new Set<string>();

  override connectedCallback(): void {
    super.connectedCallback();
    this.observe(umbExtensionsRegistry.byType("merchelloAnalyticsWidget"), (manifests) => {
      const sorted = sortExtensionManifests(manifests as ManifestMerchelloAnalyticsWidget[]);
      const activeAliases = new Set(sorted.map((m) => m.alias));
      for (const alias of this.#mountedWidgets.keys()) {
        if (!activeAliases.has(alias)) {
          this.#mountedWidgets.delete(alias);
        }
      }
      this._manifests = sorted;
    });
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#mountedWidgets.clear();
    this.#loadingAliases.clear();
  }

  protected override updated(_changedProperties: PropertyValues): void {
    super.updated(_changedProperties);
    for (const manifest of this._manifests) {
      void this.#ensureWidgetMounted(manifest);
    }
    this.#syncWidgetProps();
  }

  #syncWidgetProps(): void {
    for (const el of this.#mountedWidgets.values()) {
      const widget = el as HTMLElement & {
        storeId?: string | null;
        timeframe?: MerchelloAnalyticsTimeframe;
      };
      widget.storeId = this.storeId;
      widget.timeframe = this.timeframe;
    }
  }

  #findWidgetHost(alias: string): HTMLElement | undefined {
    return Array.from(this.renderRoot.querySelectorAll<HTMLElement>(".widget-host")).find(
      (el) => el.dataset.widgetAlias === alias,
    );
  }

  async #ensureWidgetMounted(manifest: ManifestMerchelloAnalyticsWidget): Promise<void> {
    const alias = manifest.alias;
    const host = this.#findWidgetHost(alias);
    if (!host) return;

    const existing = this.#mountedWidgets.get(alias);
    if (existing) {
      if (existing.parentElement !== host) {
        host.replaceChildren(existing);
      }
      return;
    }

    if (this.#loadingAliases.has(alias)) return;
    this.#loadingAliases.add(alias);

    try {
      let element: HTMLElement | null = null;
      const manifestAny = manifest as unknown as {
        element?: (() => Promise<unknown>) | (new () => HTMLElement);
        js?: (() => Promise<unknown>) | string;
        elementName?: string;
      };

      const loader =
        typeof manifestAny.element === "function" && !manifestAny.element.prototype?.connectedCallback
          ? (manifestAny.element as () => Promise<unknown>)
          : typeof manifestAny.js === "function"
            ? manifestAny.js
            : typeof manifestAny.js === "string" && manifestAny.js.trim().length > 0
              ? () => import(/* @vite-ignore */ manifestAny.js as string)
              : null;

      if (typeof manifestAny.element === "function" && manifestAny.element.prototype?.connectedCallback) {
        const Ctor = manifestAny.element as new () => HTMLElement;
        element = new Ctor();
      } else if (loader) {
        const mod = (await loader()) as { default?: new () => HTMLElement; element?: new () => HTMLElement } | null;
        const Ctor = mod?.default ?? mod?.element;
        if (typeof Ctor === "function") {
          element = new Ctor();
        }
      }

      if (!element && manifestAny.elementName) {
        element = document.createElement(manifestAny.elementName);
      }

      if (!element || !this.isConnected) return;

      const widget = element as HTMLElement & {
        storeId?: string | null;
        timeframe?: MerchelloAnalyticsTimeframe;
      };
      widget.storeId = this.storeId;
      widget.timeframe = this.timeframe;
      this.#mountedWidgets.set(alias, element);
      const currentHost = this.#findWidgetHost(alias);
      if (currentHost) {
        currentHost.replaceChildren(element);
      }
    } catch {
      // Isolate faulty third-party analytics widget extensions so the dashboard stays responsive
    } finally {
      this.#loadingAliases.delete(alias);
    }
  }

  override render() {
    if (this._manifests.length === 0) {
      return nothing;
    }

    return html`
      <div class="widgets-grid">
        ${this._manifests.map(
          (manifest) => html`
            <uui-box
              headline=${manifest.meta?.label ?? manifest.name}
              class=${manifest.meta?.columnSpan === 2 ? "span-2" : ""}
              data-extension-alias=${manifest.alias}>
              ${manifest.meta?.description ? html`<p class="widget-desc">${manifest.meta.description}</p>` : nothing}
              <div class="widget-host" data-widget-alias=${manifest.alias}></div>
              <slot name=${manifest.alias}></slot>
            </uui-box>
          `,
        )}
      </div>
    `;
  }

  static override styles = css`
    :host {
      display: block;
    }
    .widgets-grid {
      display: grid;
      grid-template-columns: repeat(auto-fit, minmax(280px, 1fr));
      gap: var(--uui-size-space-4);
    }
    .span-2 {
      grid-column: span 2;
    }
    .widget-desc {
      margin: 0 0 var(--uui-size-space-2);
      color: var(--uui-color-text-alt);
      font-size: var(--uui-type-small-size);
    }
  `;
}

/**
 * Renders registered `merchelloOrderLineAction` buttons inline on an order line item.
 */
@customElement("merchello-order-line-actions-slot")
export class MerchelloOrderLineActionsSlotElement extends UmbElementMixin(LitElement) {
  @property({ type: String })
  invoiceId = "";

  @property({ type: String })
  orderId = "";

  @property({ type: String })
  lineItemId = "";

  @property({ type: String })
  sku = "";

  @property({ type: String })
  name = "";

  @property({ type: Number })
  quantity = 1;

  @state()
  private _manifests: ManifestMerchelloOrderLineAction[] = [];

  #notificationContext?: UmbNotificationContext;

  constructor() {
    super();
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (ctx) => {
      this.#notificationContext = ctx;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this.observe(umbExtensionsRegistry.byType("merchelloOrderLineAction"), (manifests) => {
      this._manifests = sortExtensionManifests(manifests as ManifestMerchelloOrderLineAction[]);
    });
  }

  private async _execute(manifest: ManifestMerchelloOrderLineAction): Promise<void> {
    const context = {
      invoiceId: this.invoiceId,
      orderId: this.orderId || undefined,
      lineItemId: this.lineItemId,
      sku: this.sku || null,
      name: this.name || null,
      quantity: this.quantity,
    };

    try {
      if (manifest.meta.onExecute) {
        await manifest.meta.onExecute(context);
      }

      this.dispatchEvent(
        new CustomEvent("merchello-order-line-action", {
          bubbles: true,
          composed: true,
          detail: { alias: manifest.alias, context },
        }),
      );
    } catch (err) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloCommon_extensionActionFailed", "%0% failed", manifest.meta.label),
          message:
            err instanceof Error
              ? err.message
              : localizeTerm(this, "merchelloCommon_extensionActionError", "Extension action threw an error."),
        },
      });
    }
  }

  override render() {
    if (this._manifests.length === 0) {
      return nothing;
    }

    return html`
      <div class="line-actions">
        ${this._manifests.map(
          (m) => html`
            <uui-button
              compact
              look=${m.meta.look ?? "secondary"}
              color=${m.meta.color ?? "default"}
              label=${m.meta.label}
              data-extension-alias=${m.alias}
              @click=${() => this._execute(m)}>
              ${m.meta.icon ? html`<uui-icon name=${m.meta.icon}></uui-icon>` : nothing}
              ${m.meta.label}
            </uui-button>
          `,
        )}
      </div>
    `;
  }

  static override styles = css`
    :host {
      display: inline-flex;
    }
    .line-actions {
      display: inline-flex;
      gap: var(--uui-size-space-2);
      flex-wrap: wrap;
    }
  `;
}

/**
 * Renders registered `merchelloOrderProperty` custom editors bound to Order `ExtendedData`,
 * enforcing read-only presentation for any `ProtectedExtendedData` key.
 */
@customElement("merchello-order-properties-slot")
export class MerchelloOrderPropertiesSlotElement extends UmbElementMixin(LitElement) {
  @property({ type: String })
  invoiceId = "";

  @property({ attribute: false })
  extendedData: Record<string, unknown> = {};

  @property({ attribute: false })
  protectedExtendedData: Record<string, unknown> = {};

  @property({ type: Boolean })
  readonly = false;

  @state()
  private _manifests: ManifestMerchelloOrderProperty[] = [];

  override connectedCallback(): void {
    super.connectedCallback();
    this.observe(umbExtensionsRegistry.byType("merchelloOrderProperty"), (manifests) => {
      this._manifests = sortExtensionManifests(manifests as ManifestMerchelloOrderProperty[]);
    });
  }

  private _handleChange(alias: string, value: string): void {
    this.dispatchEvent(
      new CustomEvent("merchello-order-property-change", {
        bubbles: true,
        composed: true,
        detail: { invoiceId: this.invoiceId, alias, value },
      }),
    );
  }

  override render() {
    if (this._manifests.length === 0) {
      return nothing;
    }

    return html`
      <uui-box
        headline=${localizeTerm(this, "merchelloOrders_customOrderProperties", "Custom Order Properties")}
        class="custom-properties-box">
        ${this._manifests.map((m) => {
          const isProtected = isProtectedOrderProperty(m, this.protectedExtendedData);
          const isReadOnly = this.readonly || isProtected;
          const rawValue = isProtected
            ? (this.protectedExtendedData?.[m.meta.alias] ?? this.extendedData?.[m.meta.alias] ?? "")
            : (this.extendedData?.[m.meta.alias] ?? "");
          const stringValue = typeof rawValue === "string" ? rawValue : JSON.stringify(rawValue ?? "");

          return html`
            <div class="prop-row" data-extension-alias=${m.alias}>
              <label class="prop-label">
                <span>${m.meta.label}</span>
                ${isProtected
                  ? html`<uui-tag look="secondary">${localizeTerm(this, "merchelloOrders_protectedReadOnly", "Protected (Read-Only)")}</uui-tag>`
                  : nothing}
              </label>
              ${m.meta.description ? html`<small class="prop-desc">${m.meta.description}</small>` : nothing}
              <uui-input
                label=${m.meta.label}
                .value=${stringValue}
                ?readonly=${isReadOnly}
                ?disabled=${isReadOnly}
                @change=${(e: Event) => {
                  if (!isReadOnly) {
                    this._handleChange(m.meta.alias, (e.target as HTMLInputElement).value);
                  }
                }}>
              </uui-input>
            </div>
          `;
        })}
      </uui-box>
    `;
  }

  static override styles = css`
    :host {
      display: block;
    }
    .prop-row {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-1);
      margin-bottom: var(--uui-size-space-3);
    }
    .prop-row:last-child {
      margin-bottom: 0;
    }
    .prop-label {
      display: flex;
      align-items: center;
      justify-content: space-between;
      font-weight: 600;
      font-size: var(--uui-type-small-size);
    }
    .prop-desc {
      color: var(--uui-color-text-alt);
    }
  `;
}

/**
 * Renders registered `merchelloBulkAction` buttons for a target list table
 * (`orders` | `products` | `customers` | `gift-cards`) when items are selected.
 */
@customElement("merchello-bulk-actions-slot")
export class MerchelloBulkActionsSlotElement extends UmbElementMixin(LitElement) {
  @property({ type: String })
  target: MerchelloBulkActionTarget = "orders";

  @property({ attribute: false })
  selectedIds: string[] = [];

  @property({ type: String })
  storeId: string | null = null;

  @state()
  private _manifests: ManifestMerchelloBulkAction[] = [];

  #notificationContext?: UmbNotificationContext;

  constructor() {
    super();
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (ctx) => {
      this.#notificationContext = ctx;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this.observe(umbExtensionsRegistry.byType("merchelloBulkAction"), (manifests) => {
      this._manifests = manifests as ManifestMerchelloBulkAction[];
    });
  }

  private async _execute(manifest: ManifestMerchelloBulkAction): Promise<void> {
    const context = {
      target: this.target,
      selectedIds: [...this.selectedIds],
      storeId: this.storeId,
    };

    try {
      if (manifest.meta.onExecute) {
        await manifest.meta.onExecute(context);
      }

      this.dispatchEvent(
        new CustomEvent("merchello-bulk-action", {
          bubbles: true,
          composed: true,
          detail: { alias: manifest.alias, context },
        }),
      );
    } catch (err) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloCommon_extensionActionFailed", "%0% failed", manifest.meta.label),
          message:
            err instanceof Error
              ? err.message
              : localizeTerm(this, "merchelloCommon_bulkExtensionActionError", "Bulk extension action threw an error."),
        },
      });
    }
  }

  override render() {
    const actions = filterBulkActionsForTarget(this._manifests, this.target);
    if (actions.length === 0 || this.selectedIds.length === 0) {
      return nothing;
    }

    return html`
      <div class="bulk-actions">
        ${actions.map(
          (a) => html`
            <uui-button
              compact
              look="secondary"
              color=${a.meta.color ?? "default"}
              label=${a.meta.label}
              data-extension-alias=${a.alias}
              @click=${() => this._execute(a)}>
              ${a.meta.icon ? html`<uui-icon name=${a.meta.icon}></uui-icon>` : nothing}
              ${a.meta.label} (${this.selectedIds.length})
            </uui-button>
          `,
        )}
      </div>
    `;
  }

  static override styles = css`
    :host {
      display: inline-flex;
    }
    .bulk-actions {
      display: inline-flex;
      gap: var(--uui-size-space-2);
      flex-wrap: wrap;
    }
  `;
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-analytics-widgets-slot": MerchelloAnalyticsWidgetsSlotElement;
    "merchello-order-line-actions-slot": MerchelloOrderLineActionsSlotElement;
    "merchello-order-properties-slot": MerchelloOrderPropertiesSlotElement;
    "merchello-bulk-actions-slot": MerchelloBulkActionsSlotElement;
  }
}
