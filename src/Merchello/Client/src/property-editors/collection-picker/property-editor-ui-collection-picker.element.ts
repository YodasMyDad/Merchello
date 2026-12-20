import {
  html,
  css,
  nothing,
  repeat,
  customElement,
  property,
  state,
} from "@umbraco-cms/backoffice/external/lit";
import { UmbLitElement } from "@umbraco-cms/backoffice/lit-element";
import {
  UMB_VALIDATION_EMPTY_LOCALIZATION_KEY,
  UmbFormControlMixin,
} from "@umbraco-cms/backoffice/validation";
import { UmbChangeEvent } from "@umbraco-cms/backoffice/event";
import { UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import { UmbSorterController } from "@umbraco-cms/backoffice/sorter";
import type {
  UmbPropertyEditorUiElement,
  UmbPropertyEditorConfigCollection,
} from "@umbraco-cms/backoffice/property-editor";
import { MERCHELLO_COLLECTION_PICKER_MODAL } from "@collections/modals/collection-picker-modal.token.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { getCollectionDetailHref } from "@shared/utils/navigation.js";
import { localizeTerm } from "@localization/utils/localize.js";
import type { ProductCollectionDto } from "@products/types/product.types.js";

interface SelectedCollection {
  id: string;
  name: string;
  productCount: number;
  notFound: boolean;
  isAutomated?: boolean;
}

@customElement("merchello-property-editor-ui-collection-picker")
export class MerchelloPropertyEditorUiCollectionPickerElement
  extends UmbFormControlMixin<string | undefined, typeof UmbLitElement, undefined>(
    UmbLitElement,
    undefined
  )
  implements UmbPropertyEditorUiElement
{
  @property({ type: Boolean, reflect: true })
  readonly = false;

  @property({ type: Boolean })
  mandatory = false;

  @property({ type: String })
  mandatoryMessage = UMB_VALIDATION_EMPTY_LOCALIZATION_KEY;

  @property({ type: String })
  name?: string;

  @state()
  private _selection: SelectedCollection[] = [];

  @state()
  private _maxItems = 1;

  @state()
  private _manualOnly = false;

  @state()
  private _isLoading = false;

  @state()
  private _allCollections: ProductCollectionDto[] = [];

  #modalManager?: typeof UMB_MODAL_MANAGER_CONTEXT.TYPE;
  private _isConnected = false;
  #loadingRequestId = 0; // Track request ID to handle race conditions

  // Sorter for multi-select drag-to-reorder
  #sorter = new UmbSorterController<SelectedCollection>(this, {
    getUniqueOfElement: (el) => el.getAttribute("data-id")!,
    getUniqueOfModel: (item) => item.id,
    identifier: "Merchello.CollectionPicker",
    itemSelector: ".collection-item",
    containerSelector: ".collection-list",
    onChange: ({ model }) => {
      if (this.readonly) return;
      this._selection = model;
      this.#updateValue();
    },
  });

  constructor() {
    super();
    this.addValidator(
      "valueMissing",
      () => this.mandatoryMessage,
      () => !this.readonly && Boolean(this.mandatory) && !(this.value ?? "").trim(),
    );
    this.#sorter.disable();
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (ctx) => {
      this.#modalManager = ctx;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this._isConnected = true;
    if (this.value) {
      void this.#loadSelectionFromValue(this.value);
    }
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this._isConnected = false;
    this._isLoading = false;
  }

  override updated(changedProperties: Map<string, unknown>): void {
    super.updated(changedProperties);
    if (changedProperties.has("readonly")) {
      this.#syncSorterState();
    }
  }

  get #canReorder(): boolean {
    return !this.readonly && this._maxItems !== 1 && !this._manualOnly && this._selection.length > 1;
  }

  #syncSorterState(): void {
    if (!this.#canReorder) {
      this.#sorter.disable();
      return;
    }

    this.#sorter.enable();
    this.#sorter.setModel(this._selection);
  }

  public set config(config: UmbPropertyEditorConfigCollection | undefined) {
    const maxItems = config?.getValueByAlias<number>("maxItems");
    this._maxItems = maxItems === 0 ? Infinity : maxItems ?? 1;
    this._manualOnly = Boolean(config?.getValueByAlias<boolean>("manualOnly"));
    this.#syncSorterState();
  }

  public override set value(val: string | undefined) {
    super.value = val;
    if (this._isConnected) {
      void this.#loadSelectionFromValue(val);
    } else if (!val) {
      this._selection = [];
      this._isLoading = false;
    }
  }

  public override get value(): string | undefined {
    return super.value;
  }

  async #loadSelectionFromValue(val: string | undefined): Promise<void> {
    // Increment request ID to track the latest request (handles race conditions)
    const requestId = ++this.#loadingRequestId;

    if (!val) {
      this._selection = [];
      this._isLoading = false;
      if (this._maxItems !== 1) {
        this.#sorter.setModel([]);
      }
      return;
    }

    const ids = val.split(",").filter((id) => id.trim());
    if (ids.length === 0) {
      this._selection = [];
      this._isLoading = false;
      if (this._maxItems !== 1) {
        this.#sorter.setModel([]);
      }
      return;
    }

    // Load all collections if not already loaded
    if (this._allCollections.length === 0) {
      this._isLoading = true;
      try {
        const { data } = await MerchelloApi.getProductCollections();

        // Check if this request is still the latest and component is still connected
        if (!this._isConnected || requestId !== this.#loadingRequestId) return;

        this._allCollections = data ?? [];
      } finally {
        if (this._isConnected && requestId === this.#loadingRequestId) {
          this._isLoading = false;
        }
      }
    } else {
      this._isLoading = false;
    }

    // Check again after async operation
    if (!this._isConnected || requestId !== this.#loadingRequestId) return;

    // Map IDs to full collection info, marking missing items as notFound
    const selection: SelectedCollection[] = [];
    for (const id of ids) {
      const collection = this._allCollections.find((c) => c.id === id);
      if (collection) {
        selection.push({
          id: collection.id,
          name: collection.name,
          productCount: collection.productCount,
          notFound: false,
          isAutomated: collection.collectionType === "Automated",
        });
      } else {
        // Collection was deleted - keep the ID but mark as not found
        selection.push({
          id,
          name: localizeTerm(this, "merchelloSettings_pickerCollectionNotFound", "Collection not found"),
          productCount: 0,
          notFound: true,
        });
      }
    }

    this._selection = selection;
    this.#syncSorterState();
  }

  #updateValue(): void {
    const newValue =
      this._selection.length > 0
        ? this._selection.map((s) => s.id).join(",")
        : undefined;

    super.value = newValue;
    this.dispatchEvent(new UmbChangeEvent());
  }

  async #openPicker(): Promise<void> {
    if (this.readonly || !this.#modalManager) return;

    // Load collections if needed
    if (this._allCollections.length === 0) {
      this._isLoading = true;
      try {
        const { data } = await MerchelloApi.getProductCollections();
        if (!this._isConnected) return;
        this._allCollections = data ?? [];
      } finally {
        if (this._isConnected) {
          this._isLoading = false;
        }
      }
    }

    const isMultiSelect = this._maxItems !== 1;
    const currentIds = this._selection.map((s) => s.id);

    const result = await this.#modalManager
      .open(this, MERCHELLO_COLLECTION_PICKER_MODAL, {
        data: {
          excludeIds: currentIds,
          multiSelect: isMultiSelect,
          manualOnly: this._manualOnly,
        },
      })
      .onSubmit()
      .catch(() => undefined);

    if (!this._isConnected || !result || result.selectedIds.length === 0) return;

    // Build new selection from result
    const newItems: SelectedCollection[] = result.selectedIds.map((id, index) => {
      const collection = this._allCollections.find((c) => c.id === id);
      return {
        id,
        name:
          result.selectedNames[index] ??
          collection?.name ??
          localizeTerm(this, "merchelloCommon_unknown", "Unknown"),
        productCount: result.selectedCounts?.[index] ?? collection?.productCount ?? 0,
        notFound: false,
        isAutomated: collection?.collectionType === "Automated",
      };
    });

    if (isMultiSelect) {
      // Multi-select: append to existing
      const combined = [...this._selection, ...newItems];
      // Respect max limit
      this._selection =
        this._maxItems === Infinity
          ? combined
          : combined.slice(0, this._maxItems);
    } else {
      // Single select: replace
      this._selection = newItems.slice(0, 1);
    }

    this.#syncSorterState();
    this.#updateValue();
  }

  #onMove(index: number, delta: -1 | 1): void {
    if (!this.#canReorder) return;
    const target = index + delta;
    if (target < 0 || target >= this._selection.length) return;
    const next = [...this._selection];
    const [moved] = next.splice(index, 1);
    next.splice(target, 0, moved);
    this._selection = next;
    this.#syncSorterState();
    this.#updateValue();
  }

  #onRemove(id: string): void {
    this._selection = this._selection.filter((s) => s.id !== id);
    this.#syncSorterState();
    this.#updateValue();
  }

  #onClear(): void {
    this._selection = [];
    this.#syncSorterState();
    this.#updateValue();
  }

  #renderSingleSelect(): unknown {
    const selected = this._selection[0];

    if (!selected) {
      return html`
        <uui-button
          look="placeholder"
          label=${localizeTerm(this, "merchelloSettings_pickerSelectCollectionAria", "Select collection")}
          @click=${this.#openPicker}
          ?disabled=${this.readonly || this._isLoading}>
          ${this._isLoading
            ? localizeTerm(this, "merchelloCommon_loading", "Loading...")
            : localizeTerm(this, "merchelloSettings_pickerSelectCollectionPlaceholder", "Select a collection...")}
        </uui-button>
      `;
    }

    if (selected.notFound) {
      return html`
        <div class="single-select-display not-found" title=${selected.id}>
          <div class="collection-info">
            <uui-icon name="icon-alert"></uui-icon>
            <span class="collection-name">${localizeTerm(this, "merchelloSettings_pickerCollectionNotFound", "Collection unavailable")}</span>
          </div>
          ${!this.readonly
            ? html`
                <div class="actions">
                  <uui-button
                    compact
                    look="secondary"
                    label=${localizeTerm(this, "merchelloSettings_pickerChange", "Change")}
                    @click=${this.#openPicker}>
                    <uui-icon name="icon-edit"></uui-icon>
                  </uui-button>
                  <uui-button
                    compact
                    look="secondary"
                    label=${localizeTerm(this, "merchelloCommon_clear", "Clear")}
                    @click=${this.#onClear}>
                    <uui-icon name="icon-trash"></uui-icon>
                  </uui-button>
                </div>
              `
            : nothing}
        </div>
      `;
    }

    return html`
      <div class="single-select-display">
        <div class="collection-info">
          <uui-icon name=${selected.isAutomated ? "icon-wand" : "icon-folder"}></uui-icon>
          <a class="collection-name collection-link" href=${getCollectionDetailHref(selected.id)}>${selected.name}</a>
          ${selected.isAutomated
            ? html`<uui-tag look="secondary" color="positive">${localizeTerm(this, "merchelloCollections_typeAutomatedShort", "Automated")}</uui-tag>`
            : nothing}
          <span class="product-count">${selected.productCount === 1
            ? localizeTerm(this, "merchelloSettings_pickerProductCountSingular", "(%0% product)", String(selected.productCount))
            : localizeTerm(this, "merchelloSettings_pickerProductCountPlural", "(%0% products)", String(selected.productCount))}</span>
        </div>
        ${!this.readonly
          ? html`
              <div class="actions">
                <uui-button
                  compact
                  look="secondary"
                  label=${localizeTerm(this, "merchelloSettings_pickerChange", "Change")}
                  @click=${this.#openPicker}>
                  <uui-icon name="icon-edit"></uui-icon>
                </uui-button>
                <uui-button
                  compact
                  look="secondary"
                  label=${localizeTerm(this, "merchelloCommon_clear", "Clear")}
                  @click=${this.#onClear}>
                  <uui-icon name="icon-trash"></uui-icon>
                </uui-button>
              </div>
            `
          : nothing}
      </div>
    `;
  }

  #renderMultiSelect(): unknown {
    const canAddMore =
      !this.readonly && this._selection.length < this._maxItems;
    const addCollectionLabel = localizeTerm(this, "merchelloSettings_pickerAddCollection", "Add collection");

    return html`
      <div class="collection-list">
        ${repeat(
          this._selection,
          (item) => item.id,
          (item, index) => this.#renderCollectionItem(item, index)
        )}
      </div>
      ${canAddMore
        ? html`
            <uui-button
              look="placeholder"
              label=${addCollectionLabel}
              @click=${this.#openPicker}
              ?disabled=${this._isLoading}>
              ${this._isLoading
                ? localizeTerm(this, "merchelloCommon_loading", "Loading...")
                : addCollectionLabel}
            </uui-button>
          `
        : nothing}
    `;
  }

  #renderCollectionItem(item: SelectedCollection, index: number): unknown {
    const canReorder = this.#canReorder;

    if (item.notFound) {
      return html`
        <div class="collection-item not-found" data-id=${item.id} title=${item.id}>
          ${canReorder ? html`<uui-icon name="icon-navigation" class="drag-handle"></uui-icon>` : nothing}
          <uui-icon name="icon-alert"></uui-icon>
          <span class="collection-name">${localizeTerm(this, "merchelloSettings_pickerCollectionNotFound", "Collection unavailable")}</span>
          ${!this.readonly
            ? html`
                <uui-button
                  compact
                  look="secondary"
                  label=${localizeTerm(this, "merchelloCommon_remove", "Remove")}
                  @click=${() => this.#onRemove(item.id)}>
                  <uui-icon name="icon-trash"></uui-icon>
                </uui-button>
              `
            : nothing}
        </div>
      `;
    }

    const canRemove = !this.readonly && !(this._manualOnly && item.isAutomated);
    return html`
      <div class="collection-item" data-id=${item.id}>
        ${canReorder ? html`<uui-icon name="icon-navigation" class="drag-handle"></uui-icon>` : nothing}
        <uui-icon name=${item.isAutomated ? "icon-wand" : "icon-folder"}></uui-icon>
        <a class="collection-name collection-link" href=${getCollectionDetailHref(item.id)}>${item.name}</a>
        ${item.isAutomated
          ? html`
              <uui-tag
                look="secondary"
                color="positive"
                title=${localizeTerm(
                  this,
                  "merchelloCollections_automatedReadonlyTooltip",
                  "Managed automatically by collection rules — edit the collection's rules to change membership.",
                )}>
                ${localizeTerm(this, "merchelloCollections_typeAutomatedShort", "Automated")}
              </uui-tag>
            `
          : nothing}
        <span class="product-count">${item.productCount === 1
          ? localizeTerm(this, "merchelloSettings_pickerProductCountSingular", "(%0% product)", String(item.productCount))
          : localizeTerm(this, "merchelloSettings_pickerProductCountPlural", "(%0% products)", String(item.productCount))}</span>
        ${canReorder
          ? html`
              <div class="actions">
                <uui-button
                  compact
                  look="secondary"
                  label=${localizeTerm(this, "merchelloCollections_moveProductUp", "Move %0% up", item.name)}
                  ?disabled=${index === 0}
                  @click=${() => this.#onMove(index, -1)}>
                  <uui-icon name="icon-arrow-up"></uui-icon>
                </uui-button>
                <uui-button
                  compact
                  look="secondary"
                  label=${localizeTerm(this, "merchelloCollections_moveProductDown", "Move %0% down", item.name)}
                  ?disabled=${index === this._selection.length - 1}
                  @click=${() => this.#onMove(index, 1)}>
                  <uui-icon name="icon-arrow-down"></uui-icon>
                </uui-button>
              </div>
            `
          : nothing}
        ${canRemove
          ? html`
              <uui-button
                compact
                look="secondary"
                label=${localizeTerm(this, "merchelloCommon_remove", "Remove")}
                @click=${() => this.#onRemove(item.id)}>
                <uui-icon name="icon-trash"></uui-icon>
              </uui-button>
            `
          : nothing}
      </div>
    `;
  }

  override render() {
    const isMultiSelect = this._maxItems !== 1;

    if (!isMultiSelect && this._isLoading && this._selection.length === 0) {
      return html`<uui-loader></uui-loader>`;
    }

    return isMultiSelect
      ? this.#renderMultiSelect()
      : this.#renderSingleSelect();
  }

  static override readonly styles = css`
    :host {
      display: block;
    }

    .single-select-display {
      display: flex;
      align-items: center;
      justify-content: space-between;
      padding: var(--uui-size-space-3);
      background: var(--uui-color-surface-alt);
      border-radius: var(--uui-border-radius);
    }

    .collection-info {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
    }

    .collection-name {
      font-weight: 500;
    }

    .collection-link {
      color: var(--uui-color-interactive);
      text-decoration: none;
    }

    .collection-link:hover {
      text-decoration: underline;
    }

    .collection-link:focus-visible {
      outline: 2px solid var(--uui-color-focus);
      outline-offset: 2px;
      border-radius: var(--uui-border-radius);
    }

    .product-count {
      color: var(--uui-color-text-alt);
      font-size: 0.9em;
    }

    .actions {
      display: flex;
      gap: var(--uui-size-space-1);
    }

    .collection-list {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-2);
      margin-bottom: var(--uui-size-space-2);
    }

    .collection-item {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-3);
      background: var(--uui-color-surface-alt);
      border-radius: var(--uui-border-radius);
    }

    .collection-item .collection-name {
      flex: 1;
    }

    .not-found {
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
    }

    .not-found .collection-id,
    .not-found .drag-handle {
      color: var(--uui-color-danger-contrast);
      opacity: 0.9;
    }

    .collection-id {
      color: var(--uui-color-text-alt);
      font-size: 0.75em;
      font-family: monospace;
    }

    .drag-handle {
      cursor: grab;
      color: var(--uui-color-text-alt);
    }

    .drag-handle:active {
      cursor: grabbing;
    }

    uui-button[look="placeholder"] {
      width: 100%;
    }
  `;
}

export default MerchelloPropertyEditorUiCollectionPickerElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-property-editor-ui-collection-picker": MerchelloPropertyEditorUiCollectionPickerElement;
  }
}
