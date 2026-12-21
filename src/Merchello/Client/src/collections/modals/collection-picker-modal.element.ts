import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { umbFocus } from "@umbraco-cms/backoffice/lit-element";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import type { CollectionPickerModalData, CollectionPickerModalValue } from "@collections/modals/collection-picker-modal.token.js";
import { MerchelloApi } from "@api/merchello-api.js";
import type { ProductCollectionDto } from "@products/types/product.types.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { merchelloTableStyles } from "@shared/styles/table.styles.js";
import { formatNumber } from "@shared/utils/formatting.js";
import { localizeTerm } from "@localization/utils/localize.js";
import "@shared/components/merchello-empty-state.element.js";

@customElement("merchello-collection-picker-modal")
export class MerchelloCollectionPickerModalElement extends UmbModalBaseElement<
  CollectionPickerModalData,
  CollectionPickerModalValue
> {
  @state() private _selectedIds: string[] = [];
  @state() private _collections: ProductCollectionDto[] = [];
  @state() private _isLoading = true;
  @state() private _errorMessage: string | null = null;
  @state() private _searchTerm = "";

  #isConnected = false;

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    void this._loadCollections();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
  }

  private async _loadCollections(): Promise<void> {
    this._isLoading = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.getProductCollections();

    if (!this.#isConnected) return;

    if (error) {
      this._errorMessage = error.message;
      this._isLoading = false;
      return;
    }

    const excludeIds = this.data?.excludeIds ?? [];
    const manualOnly = Boolean(this.data?.manualOnly);
    this._collections = (data ?? []).filter(
      (c) => !excludeIds.includes(c.id) && (!manualOnly || c.collectionType !== "Automated"),
    );
    this._isLoading = false;
  }

  private get _isMultiSelect(): boolean {
    return this.data?.multiSelect !== false;
  }

  private get _filteredCollections(): ProductCollectionDto[] {
    const sortedCollections = [...this._collections].sort((a, b) => a.name.localeCompare(b.name));
    if (!this._searchTerm.trim()) {
      return sortedCollections;
    }
    const term = this._searchTerm.toLowerCase().trim();
    return sortedCollections.filter(
      (collection) =>
        collection.name.toLowerCase().includes(term) ||
        (collection.slug ?? "").toLowerCase().includes(term),
    );
  }

  private _toggleCollection(id: string): void {
    if (!this._isMultiSelect) {
      this._selectedIds = this._selectedIds.includes(id) ? [] : [id];
      return;
    }

    if (this._selectedIds.includes(id)) {
      this._selectedIds = this._selectedIds.filter((selectedId) => selectedId !== id);
    } else {
      this._selectedIds = [...this._selectedIds, id];
    }
  }

  private _toggleSelectAllVisible(): void {
    if (!this._isMultiSelect) return;
    const visibleIds = this._filteredCollections.map((c) => c.id);
    const allSelected = visibleIds.length > 0 && visibleIds.every((id) => this._selectedIds.includes(id));
    if (allSelected) {
      const visibleSet = new Set(visibleIds);
      this._selectedIds = this._selectedIds.filter((id) => !visibleSet.has(id));
    } else {
      this._selectedIds = [...new Set([...this._selectedIds, ...visibleIds])];
    }
  }

  private _handleRowKeydown(event: KeyboardEvent, id: string): void {
    if (event.key !== "Enter" && event.key !== " ") return;
    event.preventDefault();
    this._toggleCollection(id);
  }

  private _handleSearchInput(event: Event): void {
    this._searchTerm = (event.target as HTMLInputElement).value;
  }

  private _handleSearchClear(): void {
    this._searchTerm = "";
  }

  private _handleSubmit(): void {
    const collectionById = new Map(this._collections.map((collection) => [collection.id, collection]));
    const selectedCollections = this._selectedIds
      .map((id) => collectionById.get(id))
      .filter((collection): collection is ProductCollectionDto => Boolean(collection));

    this.value = {
      selectedIds: selectedCollections.map((collection) => collection.id),
      selectedNames: selectedCollections.map((collection) => collection.name),
      selectedCounts: selectedCollections.map((collection) => collection.productCount),
    };
    this.modalContext?.submit();
  }

  private _handleCancel(): void {
    this.modalContext?.reject();
  }

  private _renderContent(): unknown {
    if (this._isLoading) {
      return html`<div class="loading"><uui-loader></uui-loader></div>`;
    }

    if (this._errorMessage) {
      return html`
        <div class="error-banner" role="alert">
          <uui-icon name="icon-alert"></uui-icon>
          <span>${this._errorMessage}</span>
          <uui-button
            look="secondary"
            label=${localizeTerm(this, "merchelloCommon_retry", "Retry")}
            @click=${() => void this._loadCollections()}>
            ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
          </uui-button>
        </div>
      `;
    }

    if (this._collections.length === 0) {
      return html`
        <merchello-empty-state
          icon="icon-tag"
          headline=${localizeTerm(this, "merchelloCollections_noneAvailable", "No collections available.")}
          message=${localizeTerm(
            this,
            "merchelloCollections_noneAvailableHint",
            "Create a collection in Catalog > Collections before selecting it here.",
          )}
        ></merchello-empty-state>
      `;
    }

    const filtered = this._filteredCollections;
    if (filtered.length === 0) {
      return html`
        <merchello-empty-state
          icon="icon-search"
          headline=${localizeTerm(this, "merchelloCollections_noneMatchSearch", "No collections match your search.")}
          message=${localizeTerm(
            this,
            "merchelloCollections_noMatchMessage",
            "Try a different search term or clear the current filter.",
          )}
        >
          <uui-button
            slot="actions"
            look="secondary"
            label=${localizeTerm(this, "merchelloCollections_clearSearch", "Clear search")}
            @click=${this._handleSearchClear}
          >
            ${localizeTerm(this, "merchelloCollections_clearSearch", "Clear search")}
          </uui-button>
        </merchello-empty-state>
      `;
    }

    const visibleIds = filtered.map((c) => c.id);
    const selectedVisibleCount = visibleIds.filter((id) => this._selectedIds.includes(id)).length;
    const allVisibleSelected = visibleIds.length > 0 && selectedVisibleCount === visibleIds.length;
    const someVisibleSelected = selectedVisibleCount > 0 && !allVisibleSelected;

    return html`
      <div class="table-container">
        <uui-table>
          <uui-table-head>
            <uui-table-head-cell class="select-col">
              ${this._isMultiSelect
                ? html`
                    <uui-checkbox
                      aria-label=${localizeTerm(this, "merchelloCommon_selectAll", "Select all")}
                      .checked=${allVisibleSelected}
                      .indeterminate=${someVisibleSelected}
                      @change=${this._toggleSelectAllVisible}
                    ></uui-checkbox>
                  `
                : nothing}
            </uui-table-head-cell>
            <uui-table-head-cell>
              ${localizeTerm(this, "merchelloCollections_columnCollection", "Collection")}
            </uui-table-head-cell>
            <uui-table-head-cell class="numeric-col">
              ${localizeTerm(this, "merchello_products", "Products")}
            </uui-table-head-cell>
          </uui-table-head>
          ${filtered.map((collection) => {
            const isSelected = this._selectedIds.includes(collection.id);
            const isAutomated = collection.collectionType === "Automated";
            return html`
              <uui-table-row
                class="clickable ${isSelected ? "selected" : ""}"
                tabindex="0"
                @click=${() => this._toggleCollection(collection.id)}
                @keydown=${(e: KeyboardEvent) => this._handleRowKeydown(e, collection.id)}
              >
                <uui-table-cell class="select-col" @click=${(e: Event) => e.stopPropagation()}>
                  ${this._isMultiSelect
                    ? html`
                        <uui-checkbox
                          aria-label=${collection.name}
                          .checked=${isSelected}
                          @change=${() => this._toggleCollection(collection.id)}
                        ></uui-checkbox>
                      `
                    : html`
                        <input
                          type="radio"
                          class="picker-radio"
                          name="merchello-collection-picker"
                          aria-label=${collection.name}
                          .checked=${isSelected}
                          @change=${() => this._toggleCollection(collection.id)}
                        />
                      `}
                </uui-table-cell>
                <uui-table-cell>
                  <div class="collection-row-info">
                    <uui-icon name=${isAutomated ? "icon-wand" : "icon-folder"}></uui-icon>
                    <div class="collection-row-text">
                      <div class="collection-name-line">
                        <span class="collection-name">${collection.name}</span>
                        ${isAutomated
                          ? html`
                              <uui-tag look="secondary" color="positive">
                                ${localizeTerm(this, "merchelloCollections_typeAutomatedShort", "Automated")}
                              </uui-tag>
                            `
                          : nothing}
                      </div>
                      ${collection.slug ? html`<span class="collection-slug">/${collection.slug}</span>` : nothing}
                    </div>
                  </div>
                </uui-table-cell>
                <uui-table-cell class="numeric-col">
                  ${formatNumber(collection.productCount, 0)}
                </uui-table-cell>
              </uui-table-row>
            `;
          })}
        </uui-table>
      </div>
    `;
  }

  override render() {
    const selectedCount = this._selectedIds.length;
    const headline = this._isMultiSelect
      ? localizeTerm(this, "merchelloCollections_selectHeadline", "Select collections")
      : localizeTerm(this, "merchelloSettings_pickerSelectCollectionAria", "Select collection");
    const submitLabel = this._isMultiSelect
      ? localizeTerm(this, "merchelloCollections_addSelectedCount", "Add selected (%0%)", selectedCount)
      : localizeTerm(this, "merchelloCommon_select", "Select");

    return html`
      <umb-body-layout headline=${headline}>
        <div id="main">
          <div class="toolbar">
            <uui-input
              ${umbFocus()}
              type="search"
              label=${localizeTerm(this, "merchelloCollections_searchPlaceholder", "Search collections")}
              placeholder=${localizeTerm(this, "merchelloCollections_searchPlaceholder", "Search collections")}
              .value=${this._searchTerm}
              @input=${this._handleSearchInput}>
              <uui-icon name="icon-search" slot="prepend"></uui-icon>
              ${this._searchTerm
                ? html`
                    <uui-button
                      slot="append"
                      compact
                      look="secondary"
                      label=${localizeTerm(this, "merchelloCollections_clearSearch", "Clear search")}
                      @click=${this._handleSearchClear}>
                      <uui-icon name="icon-wrong"></uui-icon>
                    </uui-button>
                  `
                : nothing}
            </uui-input>
          </div>
          <div class="results-container">${this._renderContent()}</div>
        </div>

        <uui-button
          slot="actions"
          label=${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
          look="secondary"
          @click=${this._handleCancel}>
          ${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
        </uui-button>
        <uui-button
          slot="actions"
          label=${submitLabel}
          look="primary"
          color="positive"
          ?disabled=${selectedCount === 0}
          @click=${this._handleSubmit}>
          ${submitLabel}
        </uui-button>
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    modalLayoutStyles,
    merchelloTableStyles,
    css`
      :host {
        display: block;
      }

      #main {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-4);
        height: 100%;
      }

      .toolbar uui-input {
        width: 100%;
      }

      .toolbar uui-icon[slot="prepend"] {
        margin-inline-start: 2px;
      }

      .results-container {
        flex: 1;
        overflow-y: auto;
        min-height: 300px;
      }

      .select-col {
        width: 44px;
      }

      .picker-radio {
        width: 16px;
        height: 16px;
        cursor: pointer;
        accent-color: var(--uui-color-selected);
      }

      uui-table-row.selected {
        background: color-mix(in srgb, var(--uui-color-selected) 8%, var(--uui-color-surface));
      }

      .collection-row-info {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
      }

      .collection-row-info uui-icon {
        flex-shrink: 0;
        color: var(--uui-color-text-alt);
      }

      .collection-row-text {
        display: flex;
        flex-direction: column;
        gap: 2px;
        min-width: 0;
      }

      .collection-name-line {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        flex-wrap: wrap;
      }

      .collection-name {
        font-weight: 600;
      }

      .collection-slug {
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text-alt);
      }

      .loading {
        display: flex;
        justify-content: center;
        padding: var(--uui-size-space-6);
      }

      .error-banner {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-3);
        flex-wrap: wrap;
        padding: var(--uui-size-space-4);
        background: var(--uui-color-danger-standalone);
        color: var(--uui-color-danger-contrast);
        border-radius: var(--uui-border-radius);
      }
    `,
  ];
}

export default MerchelloCollectionPickerModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-collection-picker-modal": MerchelloCollectionPickerModalElement;
  }
}

