import { LitElement, css, html, nothing, customElement, property, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { umbExtensionsRegistry } from "@umbraco-cms/backoffice/extension-registry";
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

  override connectedCallback(): void {
    super.connectedCallback();
    this.observe(umbExtensionsRegistry.byType("merchelloAnalyticsWidget"), (manifests) => {
      this._manifests = sortExtensionManifests(manifests as ManifestMerchelloAnalyticsWidget[]);
    });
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
      <uui-box headline="Custom Order Properties" class="custom-properties-box">
        ${this._manifests.map((m) => {
          const isReadOnly = isProtectedOrderProperty(m, this.protectedExtendedData);
          const rawValue = isReadOnly
            ? (this.protectedExtendedData?.[m.meta.alias] ?? this.extendedData?.[m.meta.alias] ?? "")
            : (this.extendedData?.[m.meta.alias] ?? "");
          const stringValue = typeof rawValue === "string" ? rawValue : JSON.stringify(rawValue ?? "");

          return html`
            <div class="prop-row" data-extension-alias=${m.alias}>
              <label class="prop-label">
                <span>${m.meta.label}</span>
                ${isReadOnly ? html`<uui-tag look="secondary">Protected (Read-Only)</uui-tag>` : nothing}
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
