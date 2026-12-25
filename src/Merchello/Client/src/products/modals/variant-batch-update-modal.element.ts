import { html, css, nothing, live } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { MerchelloApi } from "@api/merchello-api.js";
import type { ProductVariantDto, UpdateVariantDto, UpdateWarehouseStockDto } from "@products/types/product.types.js";
import type { SelectOption } from "@shared/types/index.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { merchelloTableStyles } from "@shared/styles/table.styles.js";
import { formatCurrency } from "@shared/utils/formatting.js";
import { isSimpleMode } from "@api/store-settings.js";
import type {
  VariantBatchEditableField,
  VariantBatchUpdateModalData,
  VariantBatchUpdateModalValue,
} from "@products/modals/variant-batch-update-modal.token.js";
import {
  applyVariantBatchBulkValue,
  isVariantBatchBulkFieldSupported,
  parseVariantBatchBulkValue,
} from "@products/utils/variant-batch-bulk.js";
import { acceptLiveStock } from "@products/utils/product-save-requests.js";
import { localizeTerm } from "@localization/utils/localize.js";

interface BatchFieldOption {
  key: VariantBatchEditableField;
  label: string;
  description: string;
}

interface WarehouseOption {
  id: string;
  name: string;
}

interface VariantSaveResult {
  variant: ProductVariantDto;
  /** Undefined when the user edited nothing on this variant */
  request?: UpdateVariantDto;
  error?: Error;
}

const MAX_UPDATE_RETRY_ATTEMPTS = 3;
const UPDATE_RETRY_DELAY_MS = 120;
const MAX_PARALLEL_UPDATES = 3;

@customElement("merchello-variant-batch-update-modal")
export class MerchelloVariantBatchUpdateModalElement extends UmbModalBaseElement<
  VariantBatchUpdateModalData,
  VariantBatchUpdateModalValue
> {
  @state() private _step: "fields" | "edit" = "fields";
  @state() private _variants: ProductVariantDto[] = [];
  @state() private _selectedFields: VariantBatchEditableField[] = [];
  @state() private _warehouseOptions: WarehouseOption[] = [];
  @state() private _bulkFieldValues: Partial<Record<VariantBatchEditableField, string>> = {};
  @state() private _isSaving = false;
  @state() private _savedCount = 0;
  @state() private _errorMessage: string | null = null;
  @state() private _rowErrors: Record<string, string> = {};

  /** Values as loaded; an edited stock figure is sent together with the figure it replaces */
  #loadedVariants = new Map<string, ProductVariantDto>();
  /** Cells the user edited, directly or with "Apply to all". Nothing else is sent. */
  #editedCells = new Set<string>();
  #updatedVariantIds = new Set<string>();

  override connectedCallback(): void {
    super.connectedCallback();
    this._initializeData();
  }

  private _initializeData(): void {
    const sourceVariants = this.data?.variants ?? [];
    const warehouses = new Map<string, string>();

    for (const variant of sourceVariants) {
      for (const warehouseStock of variant.warehouseStock ?? []) {
        if (!warehouses.has(warehouseStock.warehouseId)) {
          warehouses.set(
            warehouseStock.warehouseId,
            warehouseStock.warehouseName ??
              localizeTerm(this, "merchelloProducts_unnamedWarehouse", "Unnamed Warehouse"),
          );
        }
      }
    }

    this._warehouseOptions = Array.from(warehouses.entries()).map(([id, name]) => ({ id, name }));

    this._variants = sourceVariants.map((variant) => ({
      ...variant,
      warehouseStock: this._warehouseOptions.map((warehouse) => {
        const existing = variant.warehouseStock.find(
          (warehouseStock) => warehouseStock.warehouseId === warehouse.id,
        );

        if (existing) {
          return {
            ...existing,
            warehouseName: existing.warehouseName ?? warehouse.name,
          };
        }

        return {
          warehouseId: warehouse.id,
          warehouseName: warehouse.name,
          stock: 0,
          reservedStock: 0,
          availableStock: 0,
          reorderPoint: null,
          reorderQuantity: null,
          trackStock: true,
          stockStatus: "OutOfStock",
          stockStatusLabel: "Out of Stock",
          stockStatusCssClass: "badge-danger",
        };
      }),
    }));
    this.#loadedVariants = new Map(this._variants.map((variant) => [variant.id, variant]));
    this.#editedCells.clear();
    this.#updatedVariantIds.clear();
  }

  private _cellKey(variantId: string, field: string, warehouseId = ""): string {
    return `${variantId}|${field}|${warehouseId}`;
  }

  private _getAllFieldOptions(): BatchFieldOption[] {
    return [
      {
        key: "sku",
        label: localizeTerm(this, "merchelloCommon_sku", "SKU"),
        description: localizeTerm(this, "merchelloProducts_batchFieldSkuDesc", "Stock keeping unit."),
      },
      {
        key: "gtin",
        label: localizeTerm(this, "merchelloProducts_gtinBarcode", "GTIN/Barcode"),
        description: localizeTerm(this, "merchelloProducts_batchFieldGtinDesc", "Global Trade Item Number."),
      },
      {
        key: "supplierSku",
        label: localizeTerm(this, "merchelloProducts_supplierSku", "Supplier SKU"),
        description: localizeTerm(this, "merchelloProducts_batchFieldSupplierSkuDesc", "Supplier reference code."),
      },
      {
        key: "hsCode",
        label: localizeTerm(this, "merchelloProducts_hsCode", "HS Code"),
        description: localizeTerm(this, "merchelloProducts_batchFieldHsCodeDesc", "Harmonised customs code."),
      },
      {
        key: "price",
        label: localizeTerm(this, "merchelloCommon_price", "Price"),
        description: localizeTerm(this, "merchelloProducts_batchFieldPriceDesc", "Customer-facing price."),
      },
      {
        key: "previousPrice",
        label: localizeTerm(this, "merchelloProducts_previousPrice", "Previous Price"),
        description: localizeTerm(
          this,
          "merchelloProducts_batchFieldPreviousPriceDesc",
          "Original price shown when on sale.",
        ),
      },
      {
        key: "onSale",
        label: localizeTerm(this, "merchelloProducts_onSale", "On Sale"),
        description: localizeTerm(this, "merchelloProducts_batchFieldOnSaleDesc", "Enable or disable sale status."),
      },
      {
        key: "costOfGoods",
        label: localizeTerm(this, "merchelloProducts_costOfGoods", "Cost of Goods"),
        description: localizeTerm(this, "merchelloProducts_batchFieldCostOfGoodsDesc", "Internal product cost."),
      },
      {
        key: "availableForPurchase",
        label: localizeTerm(this, "merchelloProducts_visibleOnWebsite", "Visible on Website"),
        description: localizeTerm(this, "merchelloProducts_batchFieldVisibleDesc", "Show product on storefront."),
      },
      {
        key: "canPurchase",
        label: localizeTerm(this, "merchelloProducts_allowPurchase", "Allow Purchase"),
        description: localizeTerm(
          this,
          "merchelloProducts_batchFieldAllowPurchaseDesc",
          "Allow checkout for this variant.",
        ),
      },
      {
        key: "trackStock",
        label: localizeTerm(this, "merchelloProducts_trackStock", "Track Stock"),
        description: localizeTerm(
          this,
          "merchelloProducts_batchFieldTrackStockDesc",
          "Toggle stock tracking per warehouse.",
        ),
      },
      {
        key: "stock",
        label: localizeTerm(this, "merchelloProducts_stockQuantity", "Stock Quantity"),
        description: localizeTerm(
          this,
          "merchelloProducts_batchFieldStockDesc",
          "Set on-hand stock level per warehouse.",
        ),
      },
      {
        key: "reorderPoint",
        label: localizeTerm(this, "merchelloProducts_reorderPoint", "Reorder Point"),
        description: localizeTerm(
          this,
          "merchelloProducts_batchFieldReorderPointDesc",
          "Low-stock alert threshold per warehouse.",
        ),
      },
    ];
  }

  private _getAvailableFieldOptions(): BatchFieldOption[] {
    const allOptions = this._getAllFieldOptions();
    if (!isSimpleMode()) {
      return allOptions;
    }

    return allOptions
      .filter((opt) => opt.key !== "supplierSku")
      .map((opt) =>
        opt.key === "trackStock"
          ? {
              ...opt,
              description: localizeTerm(
                this,
                "merchelloProducts_batchFieldTrackInventorySimpleDesc",
                "Toggle inventory tracking.",
              ),
            }
          : opt,
      );
  }

  private _toggleField(field: VariantBatchEditableField, checked: boolean): void {
    if (checked) {
      if (!this._selectedFields.includes(field)) {
        this._selectedFields = [...this._selectedFields, field];
      }
      return;
    }

    this._selectedFields = this._selectedFields.filter((selectedField) => selectedField !== field);
  }

  private _selectAllFields(): void {
    this._selectedFields = this._getAvailableFieldOptions().map((field) => field.key);
  }

  private _clearFields(): void {
    this._selectedFields = [];
  }

  private _continueToEditor(): void {
    if (this._selectedFields.length === 0) return;
    this._errorMessage = null;
    this._rowErrors = {};
    this._step = "edit";
  }

  private _goBackToFields(): void {
    if (this._isSaving) return;
    this._errorMessage = null;
    this._rowErrors = {};
    this._step = "fields";
  }

  private _handleCancel(): void {
    this.modalContext?.reject();
  }

  private _updateVariantField<K extends keyof ProductVariantDto>(
    variantId: string,
    field: K,
    value: ProductVariantDto[K],
  ): void {
    this.#editedCells.add(this._cellKey(variantId, field));
    this._variants = this._variants.map((variant) =>
      variant.id === variantId ? { ...variant, [field]: value } : variant,
    );

    if (this._rowErrors[variantId]) {
      const nextErrors = { ...this._rowErrors };
      delete nextErrors[variantId];
      this._rowErrors = nextErrors;
    }
  }

  private _updateWarehouseStockField(
    variantId: string,
    warehouseId: string,
    patch: Partial<{ trackStock: boolean; stock: number; reorderPoint: number | null }>,
  ): void {
    for (const field of Object.keys(patch)) {
      this.#editedCells.add(this._cellKey(variantId, field, warehouseId));
    }
    this._variants = this._variants.map((variant) => {
      if (variant.id !== variantId) return variant;

      return {
        ...variant,
        warehouseStock: variant.warehouseStock.map((warehouseStock) =>
          warehouseStock.warehouseId === warehouseId
            ? {
                ...warehouseStock,
                ...patch,
                ...(patch.stock !== undefined
                  ? { availableStock: Math.max(0, patch.stock - warehouseStock.reservedStock) }
                  : {}),
              }
            : warehouseStock,
        ),
      };
    });

    if (this._rowErrors[variantId]) {
      const nextErrors = { ...this._rowErrors };
      delete nextErrors[variantId];
      this._rowErrors = nextErrors;
    }
  }

  private _updateTrackStock(variantId: string, warehouseId: string, trackStock: boolean): void {
    this._updateWarehouseStockField(variantId, warehouseId, { trackStock });
  }

  private _parseNumber(value: string, fallback: number): number {
    const parsed = Number.parseFloat(value);
    return Number.isFinite(parsed) ? parsed : fallback;
  }

  private _getDefaultBulkFieldValue(field: VariantBatchEditableField): string {
    const firstVariant = this._variants[0];
    if (!firstVariant) {
      return "";
    }

    switch (field) {
      case "sku":
        return firstVariant.sku ?? "";
      case "gtin":
        return firstVariant.gtin ?? "";
      case "supplierSku":
        return firstVariant.supplierSku ?? "";
      case "hsCode":
        return firstVariant.hsCode ?? "";
      case "price":
        return String(firstVariant.price);
      case "previousPrice":
        return String(firstVariant.previousPrice ?? "");
      case "costOfGoods":
        return String(firstVariant.costOfGoods);
      case "onSale":
        return String(firstVariant.onSale);
      case "availableForPurchase":
        return String(firstVariant.availableForPurchase);
      case "canPurchase":
        return String(firstVariant.canPurchase);
      case "stock":
        return firstVariant.warehouseStock[0] ? String(firstVariant.warehouseStock[0].stock) : "0";
      case "reorderPoint":
        return firstVariant.warehouseStock[0]?.reorderPoint != null
          ? String(firstVariant.warehouseStock[0].reorderPoint)
          : "";
      case "trackStock":
        return "";
      default:
        return "";
    }
  }

  private _getBulkFieldValue(field: VariantBatchEditableField): string {
    return this._bulkFieldValues[field] ?? this._getDefaultBulkFieldValue(field);
  }

  private _updateBulkFieldValue(field: VariantBatchEditableField, value: string): void {
    this._bulkFieldValues = {
      ...this._bulkFieldValues,
      [field]: value,
    };
    this._errorMessage = null;
  }

  private _getBooleanBulkOptions(field: "onSale" | "availableForPurchase" | "canPurchase"): SelectOption[] {
    const selectedValue = this._getBulkFieldValue(field);
    return [
      {
        name: localizeTerm(this, "merchelloProducts_booleanTrue", "True"),
        value: "true",
        selected: selectedValue === "true",
      },
      {
        name: localizeTerm(this, "merchelloProducts_booleanFalse", "False"),
        value: "false",
        selected: selectedValue === "false",
      },
    ];
  }

  private _applyBulkFieldValue(field: VariantBatchEditableField): void {
    if (!isVariantBatchBulkFieldSupported(field)) {
      return;
    }

    const parseResult = parseVariantBatchBulkValue(field, this._getBulkFieldValue(field));
    if (parseResult.error || parseResult.value === undefined) {
      this._errorMessage =
        parseResult.error ??
        localizeTerm(
          this,
          "merchelloProducts_unableToApplyToAll",
          "Unable to apply %0% to all variants.",
          this._getFieldLabel(field),
        );
      return;
    }

    this._variants = applyVariantBatchBulkValue(this._variants, field, parseResult.value);
    for (const variant of this._variants) {
      if (field === "stock" || field === "reorderPoint") {
        for (const ws of variant.warehouseStock) {
          this.#editedCells.add(this._cellKey(variant.id, field, ws.warehouseId));
        }
      } else {
        this.#editedCells.add(this._cellKey(variant.id, field));
      }
    }
    this._rowErrors = {};
    this._errorMessage = null;
  }

  private _validateBeforeSave(): boolean {
    const rowErrors: Record<string, string> = {};

    for (const variant of this._variants) {
      const variantErrors: string[] = [];

      if (this._selectedFields.includes("sku") && !variant.sku?.trim()) {
        variantErrors.push(localizeTerm(this, "merchelloProducts_skuRequired", "SKU is required"));
      }

      if (this._selectedFields.includes("price") && variant.price < 0) {
        variantErrors.push(
          localizeTerm(
            this,
            "merchelloProducts_fieldMustBeNonNegative",
            "%0% must be 0 or greater.",
            localizeTerm(this, "merchelloCommon_price", "Price"),
          ),
        );
      }

      if (this._selectedFields.includes("costOfGoods") && variant.costOfGoods < 0) {
        variantErrors.push(
          localizeTerm(
            this,
            "merchelloProducts_fieldMustBeNonNegative",
            "%0% must be 0 or greater.",
            localizeTerm(this, "merchelloProducts_costOfGoods", "Cost of Goods"),
          ),
        );
      }

      if (
        this._selectedFields.includes("previousPrice") &&
        variant.previousPrice != null &&
        variant.previousPrice < 0
      ) {
        variantErrors.push(
          localizeTerm(
            this,
            "merchelloProducts_fieldMustBeNonNegative",
            "%0% must be 0 or greater.",
            localizeTerm(this, "merchelloProducts_previousPrice", "Previous Price"),
          ),
        );
      }

      if (this._selectedFields.includes("stock") && variant.warehouseStock.some((ws) => ws.stock < 0)) {
        variantErrors.push(
          localizeTerm(
            this,
            "merchelloProducts_fieldMustBeNonNegative",
            "%0% must be 0 or greater.",
            localizeTerm(this, "merchelloProducts_stock", "Stock"),
          ),
        );
      }

      if (
        this._selectedFields.includes("reorderPoint") &&
        variant.warehouseStock.some((ws) => ws.reorderPoint != null && ws.reorderPoint < 0)
      ) {
        variantErrors.push(
          localizeTerm(
            this,
            "merchelloProducts_fieldMustBeNonNegative",
            "%0% must be 0 or greater.",
            localizeTerm(this, "merchelloProducts_reorderPoint", "Reorder Point"),
          ),
        );
      }

      if (variantErrors.length > 0) {
        rowErrors[variant.id] = variantErrors.join(" ");
      }
    }

    this._rowErrors = rowErrors;
    if (Object.keys(rowErrors).length > 0) {
      this._errorMessage = localizeTerm(
        this,
        "merchelloProducts_fixHighlightedRows",
        "Please fix the highlighted rows before saving.",
      );
      return false;
    }

    return true;
  }

  /** Builds a request holding only the cells the user edited, or undefined when there are none. */
  private _buildUpdateRequest(variant: ProductVariantDto): UpdateVariantDto | undefined {
    const isEdited = (field: VariantBatchEditableField, warehouseId?: string): boolean =>
      this._selectedFields.includes(field) && this.#editedCells.has(this._cellKey(variant.id, field, warehouseId));
    const request: UpdateVariantDto = {};

    if (isEdited("sku")) request.sku = variant.sku ?? "";
    if (isEdited("gtin")) request.gtin = variant.gtin ?? "";
    if (isEdited("supplierSku")) request.supplierSku = variant.supplierSku ?? "";
    if (isEdited("hsCode")) request.hsCode = variant.hsCode ?? "";
    if (isEdited("price")) request.price = variant.price;
    if (isEdited("previousPrice")) {
      if (variant.previousPrice == null) {
        request.clearPreviousPrice = true;
      } else {
        request.previousPrice = variant.previousPrice;
      }
    }
    if (isEdited("onSale")) request.onSale = variant.onSale;
    if (isEdited("costOfGoods")) request.costOfGoods = variant.costOfGoods;
    if (isEdited("availableForPurchase")) request.availableForPurchase = variant.availableForPurchase;
    if (isEdited("canPurchase")) request.canPurchase = variant.canPurchase;

    const loadedStock = this.#loadedVariants.get(variant.id)?.warehouseStock ?? [];
    const warehouseStock = variant.warehouseStock.flatMap((ws): UpdateWarehouseStockDto[] => {
      const change: UpdateWarehouseStockDto = { warehouseId: ws.warehouseId };
      if (isEdited("stock", ws.warehouseId)) {
        change.stock = ws.stock;
        change.expectedStock = loadedStock.find((loaded) => loaded.warehouseId === ws.warehouseId)?.stock ?? 0;
      }
      if (isEdited("reorderPoint", ws.warehouseId)) change.reorderPoint = ws.reorderPoint;
      if (isEdited("trackStock", ws.warehouseId)) change.trackStock = ws.trackStock;
      return Object.keys(change).length > 1 ? [change] : [];
    });
    if (warehouseStock.length > 0) request.warehouseStock = warehouseStock;

    return Object.keys(request).length > 0 ? request : undefined;
  }

  /** After a partly failed save, saved variants have nothing left to send; the others keep the user's edits. */
  private _reconcileAfterSave(results: VariantSaveResult[]): void {
    for (const { variant, request, error } of results) {
      if (!request) continue;
      if (error) {
        // Saving again confirms the live stock figures that the error showed
        const loaded = this.#loadedVariants.get(variant.id);
        if (loaded) this.#loadedVariants.set(variant.id, acceptLiveStock(loaded, error));
        continue;
      }

      this.#loadedVariants.set(variant.id, variant);
      for (const key of [...this.#editedCells]) {
        if (key.startsWith(`${variant.id}|`)) this.#editedCells.delete(key);
      }
    }
  }

  private _isRetryableUpdateError(error: Error): boolean {
    const message = error.message.toLowerCase();
    return (
      message.includes("database table is locked") ||
      message.includes("database is locked") ||
      message.includes("sqlite error 5") ||
      message.includes("sqlite error 6") ||
      message.startsWith("http 500")
    );
  }

  private _delay(milliseconds: number): Promise<void> {
    return new Promise((resolve) => {
      window.setTimeout(resolve, milliseconds);
    });
  }

  private async _updateVariantWithRetry(
    productRootId: string,
    variantId: string,
    request: UpdateVariantDto,
  ): Promise<{ error?: Error }> {
    let lastError: Error | undefined;

    for (let attempt = 1; attempt <= MAX_UPDATE_RETRY_ATTEMPTS; attempt++) {
      const { error } = await MerchelloApi.updateVariant(productRootId, variantId, request);
      if (!error) {
        return {};
      }

      lastError = error;
      if (!this._isRetryableUpdateError(error) || attempt === MAX_UPDATE_RETRY_ATTEMPTS) {
        return { error };
      }

      await this._delay(UPDATE_RETRY_DELAY_MS * attempt);
    }

    return { error: lastError };
  }

  private async _saveVariantsWithLimitedConcurrency(
    productRootId: string,
  ): Promise<VariantSaveResult[]> {
    const results: VariantSaveResult[] = new Array(this._variants.length);
    let nextIndex = 0;

    const worker = async (): Promise<void> => {
      while (nextIndex < this._variants.length) {
        const index = nextIndex;
        nextIndex += 1;

        const variant = this._variants[index];
        const request = this._buildUpdateRequest(variant);
        const updateResult = request
          ? await this._updateVariantWithRetry(productRootId, variant.id, request)
          : {};
        results[index] = { variant, request, error: updateResult.error };
        if (request && !updateResult.error) this.#updatedVariantIds.add(variant.id);
        this._savedCount += 1;
      }
    };

    const workerCount = Math.min(MAX_PARALLEL_UPDATES, this._variants.length);
    await Promise.all(Array.from({ length: workerCount }, () => worker()));
    return results;
  }

  private async _handleSave(): Promise<void> {
    if (this._isSaving) return;
    if (!this.data?.productRootId || this._selectedFields.length === 0 || this._variants.length === 0) {
      return;
    }

    if (!this._validateBeforeSave()) {
      return;
    }

    this._isSaving = true;
    this._savedCount = 0;
    this._errorMessage = null;
    this._rowErrors = {};

    try {
      const results = await this._saveVariantsWithLimitedConcurrency(this.data!.productRootId);

      const failed = results.filter((result) => result.error);
      if (failed.length > 0) {
        const nextRowErrors: Record<string, string> = {};
        for (const failure of failed) {
          nextRowErrors[failure.variant.id] =
            failure.error?.message ??
            localizeTerm(this, "merchelloProducts_failedToUpdateVariant", "Failed to update variant.");
        }
        this._rowErrors = nextRowErrors;
        this._reconcileAfterSave(results);

        const successCount = results.filter((result) => result.request && !result.error).length;
        this._errorMessage =
          successCount > 0
            ? successCount === 1
              ? localizeTerm(
                  this,
                  "merchelloProducts_batchPartialSuccessSingle",
                  "1 variant updated. %0% failed.",
                  failed.length,
                )
              : localizeTerm(
                  this,
                  "merchelloProducts_batchPartialSuccessPlural",
                  "%0% variants updated. %1% failed.",
                  successCount,
                  failed.length,
                )
            : failed.length === 1
              ? localizeTerm(this, "merchelloProducts_batchFailedSingle", "Failed to update 1 variant.")
              : localizeTerm(
                  this,
                  "merchelloProducts_batchFailedPlural",
                  "Failed to update %0% variants.",
                  failed.length,
                );

        return;
      }

      if (this.#updatedVariantIds.size === 0) {
        this.modalContext?.reject();
        return;
      }

      this.value = {
        isSaved: true,
        updatedCount: this.#updatedVariantIds.size,
      };
      this.modalContext?.submit();
    } catch (error) {
      this._errorMessage =
        error instanceof Error
          ? error.message
          : localizeTerm(
              this,
              "merchelloProducts_unexpectedErrorSavingVariants",
              "An unexpected error occurred while saving variants.",
            );
    } finally {
      this._isSaving = false;
    }
  }

  private _renderError(): unknown {
    if (!this._errorMessage) return nothing;

    return html`
      <div class="error-message">
        <uui-icon name="icon-alert"></uui-icon>
        <span>${this._errorMessage}</span>
      </div>
    `;
  }

  private _renderFieldSelectionStep(): unknown {
    return html`
      <div class="intro">
        <strong>
          ${localizeTerm(this, "merchelloProducts_selectFieldsToBatchUpdate", "Select fields to batch update")}
        </strong>
        <p>
          ${localizeTerm(
            this,
            "merchelloProducts_selectFieldsDescription",
            "Choose one or more fields. Next, you will edit these values for all selected variants in a table.",
          )}
        </p>
      </div>

      <div class="field-actions">
        <uui-button
          look="secondary"
          label=${localizeTerm(this, "merchelloProducts_selectAllFields", "Select all fields")}
          @click=${this._selectAllFields}>
          ${localizeTerm(this, "merchelloCommon_selectAll", "Select all")}
        </uui-button>
        <uui-button
          look="secondary"
          label=${localizeTerm(this, "merchelloProducts_clearFields", "Clear fields")}
          @click=${this._clearFields}>
          ${localizeTerm(this, "merchelloCommon_clear", "Clear")}
        </uui-button>
      </div>

      <div class="field-grid">
        ${this._getAvailableFieldOptions().map((field) => {
          const isSelected = this._selectedFields.includes(field.key);
          return html`
            <div class="field-card ${isSelected ? "selected" : ""}">
              <uui-checkbox
                label=${field.label}
                .checked=${live(isSelected)}
                @change=${(event: Event) =>
                  this._toggleField(field.key, (event.target as HTMLInputElement).checked)}>
                ${field.label}
              </uui-checkbox>
              <p>${field.description}</p>
            </div>
          `;
        })}
      </div>
    `;
  }

  private _renderVariantName(variant: ProductVariantDto): unknown {
    const rowError = this._rowErrors[variant.id];

    return html`
      <div class="variant-name-cell">
        <strong>${variant.name || localizeTerm(this, "merchelloProducts_unnamedVariant", "Unnamed variant")}</strong>
        <span class="variant-subtext">
          ${variant.sku || localizeTerm(this, "merchelloProducts_noSku", "No SKU")} · ${formatCurrency(variant.price)}
        </span>
        ${rowError ? html`<span class="row-error">${rowError}</span>` : nothing}
      </div>
    `;
  }

  private _renderWarehouseNumberCell(
    variant: ProductVariantDto,
    field: "stock" | "reorderPoint",
  ): unknown {
    if (this._warehouseOptions.length === 0) {
      return html`<span class="no-warehouses">
        ${localizeTerm(this, "merchelloProducts_noWarehousesAssignedShort", "No warehouses assigned")}
      </span>`;
    }

    const isStock = field === "stock";
    const fieldLabel = isStock
      ? localizeTerm(this, "merchelloProducts_stock", "Stock")
      : localizeTerm(this, "merchelloProducts_reorderPoint", "Reorder Point");
    const variantLabel = variant.name || variant.sku || localizeTerm(this, "merchelloProducts_variant", "Variant");

    return html`
      <div class="track-stock-list">
        ${this._warehouseOptions.map((warehouse) => {
          const warehouseStock = variant.warehouseStock.find(
            (existingStock) => existingStock.warehouseId === warehouse.id,
          );
          const value = isStock
            ? String(warehouseStock?.stock ?? 0)
            : warehouseStock?.reorderPoint != null
              ? String(warehouseStock.reorderPoint)
              : "";
          return html`
            <div class="track-stock-item">
              <uui-input
                class="cell-input warehouse-num-input"
                type="number"
                min="0"
                step="1"
                label=${localizeTerm(
                  this,
                  "merchelloProducts_fieldForVariantWarehouse",
                  "%0% for %1% (%2%)",
                  fieldLabel,
                  variantLabel,
                  warehouse.name,
                )}
                placeholder=${isStock ? "0" : localizeTerm(this, "merchelloCommon_default", "Default")}
                .value=${value}
                @input=${(event: Event) => {
                  const raw = (event.target as HTMLInputElement).value.trim();
                  if (isStock) {
                    const parsed = Number.parseInt(raw, 10);
                    this._updateWarehouseStockField(variant.id, warehouse.id, {
                      stock: Number.isFinite(parsed) ? parsed : 0,
                    });
                  } else {
                    const parsed = raw === "" ? null : Number.parseInt(raw, 10);
                    this._updateWarehouseStockField(variant.id, warehouse.id, {
                      reorderPoint: parsed === null || Number.isFinite(parsed) ? parsed : null,
                    });
                  }
                }}>
              </uui-input>
              ${this._warehouseOptions.length > 1 ? html`<span>${warehouse.name}</span>` : nothing}
            </div>
          `;
        })}
      </div>
    `;
  }

  private _renderTrackStockCell(variant: ProductVariantDto): unknown {
    if (this._warehouseOptions.length === 0) {
      return html`<span class="no-warehouses">
        ${localizeTerm(this, "merchelloProducts_noWarehousesAssignedShort", "No warehouses assigned")}
      </span>`;
    }

    return html`
      <div class="track-stock-list">
        ${this._warehouseOptions.map((warehouse) => {
          const warehouseStock = variant.warehouseStock.find(
            (existingStock) => existingStock.warehouseId === warehouse.id,
          );
          return html`
            <label class="track-stock-item">
              <uui-toggle
                label=${warehouse.name}
                .checked=${warehouseStock?.trackStock ?? false}
                @change=${(event: Event) =>
                  this._updateTrackStock(
                    variant.id,
                    warehouse.id,
                    (event.target as HTMLInputElement).checked,
                  )}>
                <uui-visually-hidden>${warehouse.name}</uui-visually-hidden>
              </uui-toggle>
              <span>${warehouse.name}</span>
            </label>
          `;
        })}
      </div>
    `;
  }

  private _renderEditorCell(variant: ProductVariantDto, field: VariantBatchEditableField): unknown {
    const variantLabel = variant.name || variant.sku || localizeTerm(this, "merchelloProducts_variant", "Variant");
    switch (field) {
      case "sku":
        return html`
          <uui-input
            class="cell-input"
            label=${localizeTerm(
              this,
              "merchelloProducts_fieldForVariant",
              "%0% for %1%",
              localizeTerm(this, "merchelloCommon_sku", "SKU"),
              variantLabel,
            )}
            .value=${variant.sku ?? ""}
            @input=${(event: Event) =>
              this._updateVariantField(variant.id, "sku", (event.target as HTMLInputElement).value)}>
          </uui-input>
        `;
      case "gtin":
        return html`
          <uui-input
            class="cell-input"
            label=${localizeTerm(
              this,
              "merchelloProducts_fieldForVariant",
              "%0% for %1%",
              localizeTerm(this, "merchelloProducts_gtinBarcode", "GTIN/Barcode"),
              variantLabel,
            )}
            .value=${variant.gtin ?? ""}
            @input=${(event: Event) =>
              this._updateVariantField(variant.id, "gtin", (event.target as HTMLInputElement).value)}>
          </uui-input>
        `;
      case "supplierSku":
        return html`
          <uui-input
            class="cell-input"
            label=${localizeTerm(
              this,
              "merchelloProducts_fieldForVariant",
              "%0% for %1%",
              localizeTerm(this, "merchelloProducts_supplierSku", "Supplier SKU"),
              variantLabel,
            )}
            .value=${variant.supplierSku ?? ""}
            @input=${(event: Event) =>
              this._updateVariantField(variant.id, "supplierSku", (event.target as HTMLInputElement).value)}>
          </uui-input>
        `;
      case "hsCode":
        return html`
          <uui-input
            class="cell-input"
            label=${localizeTerm(
              this,
              "merchelloProducts_fieldForVariant",
              "%0% for %1%",
              localizeTerm(this, "merchelloProducts_hsCode", "HS Code"),
              variantLabel,
            )}
            .value=${variant.hsCode ?? ""}
            @input=${(event: Event) =>
              this._updateVariantField(variant.id, "hsCode", (event.target as HTMLInputElement).value)}>
          </uui-input>
        `;
      case "price":
        return html`
          <uui-input
            class="cell-input"
            label=${localizeTerm(
              this,
              "merchelloProducts_fieldForVariant",
              "%0% for %1%",
              localizeTerm(this, "merchelloCommon_price", "Price"),
              variantLabel,
            )}
            type="number"
            step="0.01"
            .value=${String(variant.price)}
            @input=${(event: Event) =>
              this._updateVariantField(
                variant.id,
                "price",
                this._parseNumber((event.target as HTMLInputElement).value, variant.price),
              )}>
          </uui-input>
        `;
      case "previousPrice":
        return html`
          <uui-input
            class="cell-input"
            label=${localizeTerm(
              this,
              "merchelloProducts_fieldForVariant",
              "%0% for %1%",
              localizeTerm(this, "merchelloProducts_previousPrice", "Previous Price"),
              variantLabel,
            )}
            type="number"
            step="0.01"
            .value=${variant.previousPrice != null ? String(variant.previousPrice) : ""}
            @input=${(event: Event) => {
              const raw = (event.target as HTMLInputElement).value;
              this._updateVariantField(
                variant.id,
                "previousPrice",
                raw === "" ? null : this._parseNumber(raw, variant.previousPrice ?? 0),
              );
            }}>
          </uui-input>
        `;
      case "costOfGoods":
        return html`
          <uui-input
            class="cell-input"
            label=${localizeTerm(
              this,
              "merchelloProducts_fieldForVariant",
              "%0% for %1%",
              localizeTerm(this, "merchelloProducts_costOfGoods", "Cost of Goods"),
              variantLabel,
            )}
            type="number"
            step="0.01"
            .value=${String(variant.costOfGoods)}
            @input=${(event: Event) =>
              this._updateVariantField(
                variant.id,
                "costOfGoods",
                this._parseNumber((event.target as HTMLInputElement).value, variant.costOfGoods),
              )}>
          </uui-input>
        `;
      case "stock":
        return this._renderWarehouseNumberCell(variant, "stock");
      case "reorderPoint":
        return this._renderWarehouseNumberCell(variant, "reorderPoint");
      case "onSale": {
        const onSaleLabel = localizeTerm(this, "merchelloProducts_onSale", "On Sale");
        return html`
          <uui-toggle
            label=${onSaleLabel}
            .checked=${variant.onSale}
            @change=${(event: Event) =>
              this._updateVariantField(variant.id, "onSale", (event.target as HTMLInputElement).checked)}>
            <uui-visually-hidden>${onSaleLabel}</uui-visually-hidden>
          </uui-toggle>
        `;
      }
      case "availableForPurchase": {
        const visibleOnWebsiteLabel = localizeTerm(this, "merchelloProducts_visibleOnWebsite", "Visible on Website");
        return html`
          <uui-toggle
            label=${visibleOnWebsiteLabel}
            .checked=${variant.availableForPurchase}
            @change=${(event: Event) =>
              this._updateVariantField(
                variant.id,
                "availableForPurchase",
                (event.target as HTMLInputElement).checked,
              )}>
            <uui-visually-hidden>${visibleOnWebsiteLabel}</uui-visually-hidden>
          </uui-toggle>
        `;
      }
      case "canPurchase": {
        const allowPurchaseLabel = localizeTerm(this, "merchelloProducts_allowPurchase", "Allow Purchase");
        return html`
          <uui-toggle
            label=${allowPurchaseLabel}
            .checked=${variant.canPurchase}
            @change=${(event: Event) =>
              this._updateVariantField(
                variant.id,
                "canPurchase",
                (event.target as HTMLInputElement).checked,
              )}>
            <uui-visually-hidden>${allowPurchaseLabel}</uui-visually-hidden>
          </uui-toggle>
        `;
      }
      case "trackStock":
        return this._renderTrackStockCell(variant);
      default:
        return nothing;
    }
  }

  private _getFieldLabel(field: VariantBatchEditableField): string {
    return this._getAllFieldOptions().find((option) => option.key === field)?.label ?? field;
  }

  private _renderBulkHeaderControl(field: VariantBatchEditableField): unknown {
    if (!isVariantBatchBulkFieldSupported(field)) {
      return html`<span class="bulk-hint">${localizeTerm(this, "merchelloProducts_perRowOnly", "Per-row only")}</span>`;
    }

    const setAllValuesLabel = localizeTerm(this, "merchelloProducts_setAllValues", "Set all values");
    const applyToAllLabel = localizeTerm(this, "merchelloProducts_applyToAll", "Apply to all");

    if (field === "onSale" || field === "availableForPurchase" || field === "canPurchase") {
      return html`
        <div class="bulk-control">
          <uui-select
            class="bulk-select"
            label=${setAllValuesLabel}
            .options=${this._getBooleanBulkOptions(field)}
            @change=${(event: Event) =>
              this._updateBulkFieldValue(field, (event.target as HTMLSelectElement).value)}
            ?disabled=${this._isSaving}>
          </uui-select>
          <uui-button
            look="secondary"
            compact
            label=${applyToAllLabel}
            @click=${() => this._applyBulkFieldValue(field)}
            ?disabled=${this._isSaving}>
            ${applyToAllLabel}
          </uui-button>
        </div>
      `;
    }

    if (field === "price" || field === "previousPrice" || field === "costOfGoods" || field === "stock" || field === "reorderPoint") {
      const isInteger = field === "stock" || field === "reorderPoint";
      return html`
        <div class="bulk-control">
          <uui-input
            class="bulk-input"
            type="number"
            min="0"
            step=${isInteger ? "1" : "0.01"}
            placeholder=${field === "reorderPoint" ? localizeTerm(this, "merchelloCommon_default", "Default") : ""}
            label=${setAllValuesLabel}
            .value=${this._getBulkFieldValue(field)}
            @input=${(event: Event) =>
              this._updateBulkFieldValue(field, (event.target as HTMLInputElement).value)}
            ?disabled=${this._isSaving}>
          </uui-input>
          <uui-button
            look="secondary"
            compact
            label=${applyToAllLabel}
            @click=${() => this._applyBulkFieldValue(field)}
            ?disabled=${this._isSaving}>
            ${applyToAllLabel}
          </uui-button>
        </div>
      `;
    }

    return html`
      <div class="bulk-control">
        <uui-input
          class="bulk-input"
          label=${setAllValuesLabel}
          .value=${this._getBulkFieldValue(field)}
          @input=${(event: Event) =>
            this._updateBulkFieldValue(field, (event.target as HTMLInputElement).value)}
          ?disabled=${this._isSaving}>
        </uui-input>
        <uui-button
          look="secondary"
          compact
          label=${applyToAllLabel}
          @click=${() => this._applyBulkFieldValue(field)}
          ?disabled=${this._isSaving}>
          ${applyToAllLabel}
        </uui-button>
      </div>
    `;
  }

  private _renderEditorHeaderCell(field: VariantBatchEditableField): unknown {
    return html`
      <uui-table-head-cell>
        <div class="bulk-header-cell">
          <span class="bulk-header-label">${this._getFieldLabel(field)}</span>
          ${this._renderBulkHeaderControl(field)}
        </div>
      </uui-table-head-cell>
    `;
  }

  private _renderEditorStep(): unknown {
    return html`
      <div class="intro">
        <strong>
          ${this._variants.length === 1
            ? localizeTerm(this, "merchelloProducts_editSelectedFieldsSingle", "Edit selected fields for 1 variant")
            : localizeTerm(
                this,
                "merchelloProducts_editSelectedFieldsPlural",
                "Edit selected fields for %0% variants",
                this._variants.length,
              )}
        </strong>
        <p>
          ${localizeTerm(
            this,
            "merchelloProducts_batchEditorInstructions",
            "Use each column header to apply values to all rows, then fine-tune individual variants if needed.",
          )}
        </p>
      </div>

      <div class="table-container">
        <uui-table class="editor-table">
          <uui-table-head>
            <uui-table-head-cell class="variant-column">
              ${localizeTerm(this, "merchelloProducts_variant", "Variant")}
            </uui-table-head-cell>
            ${this._selectedFields.map((field) => this._renderEditorHeaderCell(field))}
          </uui-table-head>
          ${this._variants.map(
            (variant) => html`
              <uui-table-row class=${this._rowErrors[variant.id] ? "row-has-error" : ""}>
                <uui-table-cell>${this._renderVariantName(variant)}</uui-table-cell>
                ${this._selectedFields.map(
                  (field) => html`<uui-table-cell>${this._renderEditorCell(variant, field)}</uui-table-cell>`,
                )}
              </uui-table-row>
            `,
          )}
        </uui-table>
      </div>
    `;
  }

  override render() {
    const headline =
      this._step === "fields"
        ? this._variants.length === 1
          ? localizeTerm(this, "merchelloProducts_batchUpdateHeadlineSingle", "Batch Update 1 Variant")
          : localizeTerm(
              this,
              "merchelloProducts_batchUpdateHeadlinePlural",
              "Batch Update %0% Variants",
              this._variants.length,
            )
        : this._variants.length === 1
          ? localizeTerm(this, "merchelloProducts_editVariantsHeadlineSingle", "Edit 1 Variant")
          : localizeTerm(
              this,
              "merchelloProducts_editVariantsHeadlinePlural",
              "Edit %0% Variants",
              this._variants.length,
            );

    return html`
      <umb-body-layout headline=${headline}>
        <div id="main">
          ${this._renderError()}
          ${this._step === "fields" ? this._renderFieldSelectionStep() : this._renderEditorStep()}
        </div>

        <div slot="actions">
          ${this._step === "edit"
            ? html`
                <uui-button
                  look="secondary"
                  label=${localizeTerm(this, "merchelloCommon_back", "Back")}
                  @click=${this._goBackToFields}
                  ?disabled=${this._isSaving}>
                  ${localizeTerm(this, "merchelloCommon_back", "Back")}
                </uui-button>
              `
            : nothing}

          <uui-button
            look="secondary"
            label=${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
            @click=${this._handleCancel}
            ?disabled=${this._isSaving}>
            ${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
          </uui-button>

          ${this._step === "fields"
            ? html`
                <uui-button
                  look="primary"
                  color="positive"
                  label=${localizeTerm(this, "merchelloCommon_continue", "Continue")}
                  @click=${this._continueToEditor}
                  ?disabled=${this._selectedFields.length === 0}>
                  ${localizeTerm(this, "merchelloCommon_continue", "Continue")}
                </uui-button>
              `
            : html`
                <uui-button
                  look="primary"
                  color="positive"
                  label=${localizeTerm(this, "merchelloProducts_saveBatchUpdates", "Save Batch Updates")}
                  @click=${this._handleSave}
                  ?disabled=${this._isSaving}
                  .state=${this._isSaving ? "waiting" : undefined}>
                  ${this._isSaving
                    ? localizeTerm(
                        this,
                        "merchelloProducts_savingProgress",
                        "Saving %0% of %1%...",
                        this._savedCount,
                        this._variants.length,
                      )
                    : localizeTerm(this, "merchelloProducts_saveBatchUpdates", "Save Batch Updates")}
                </uui-button>
              `}
        </div>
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
    }

    .intro strong {
      display: block;
      margin-bottom: var(--uui-size-space-1);
    }

    .intro p {
      margin: 0;
      color: var(--uui-color-text-alt);
    }

    .error-message {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-3);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
    }

    .field-actions {
      display: flex;
      gap: var(--uui-size-space-2);
      flex-wrap: wrap;
    }

    .field-grid {
      display: grid;
      gap: var(--uui-size-space-3);
      grid-template-columns: repeat(auto-fit, minmax(260px, 1fr));
    }

    .field-card {
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      padding: var(--uui-size-space-3);
      background: var(--uui-color-surface);
    }

    .field-card.selected {
      border-color: var(--uui-color-selected);
      background: var(--uui-color-selected-emphasis);
      color: var(--uui-color-selected-contrast, #fff);
    }

    .field-card.selected uui-checkbox,
    .field-card.selected p {
      color: var(--uui-color-selected-contrast, #fff);
    }

    .field-card p {
      margin: var(--uui-size-space-2) 0 0;
      color: var(--uui-color-text-alt);
      font-size: 0.875rem;
    }

    .table-container {
      overflow: auto;
      max-height: 62vh;
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
    }

    .editor-table {
      min-width: 1080px;
      width: 100%;
    }

    .editor-table .variant-column {
      min-width: 220px;
    }

    .bulk-header-cell {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-2);
      min-width: 190px;
    }

    .bulk-header-label {
      font-weight: 600;
    }

    .bulk-control {
      display: flex;
      align-items: flex-end;
      gap: var(--uui-size-space-2);
    }

    .bulk-input,
    .bulk-select {
      min-width: 120px;
      flex: 1;
    }

    .bulk-hint {
      font-size: 0.75rem;
      color: var(--uui-color-text-alt);
      font-style: italic;
    }

    .variant-name-cell {
      display: flex;
      flex-direction: column;
      gap: 2px;
    }

    .variant-subtext {
      color: var(--uui-color-text-alt);
      font-size: 0.75rem;
      font-family: ui-monospace, SFMono-Regular, Menlo, Monaco, Consolas, "Liberation Mono",
        "Courier New", monospace;
    }

    .row-error {
      color: var(--uui-color-danger);
      font-size: 0.75rem;
      font-weight: 600;
    }

    .row-has-error {
      background: color-mix(in srgb, var(--uui-color-danger) 10%, var(--uui-color-surface));
    }

    .cell-input {
      min-width: 140px;
      width: 100%;
    }

    .track-stock-list {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-2);
      min-width: 220px;
    }

    .track-stock-item {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      font-size: 0.875rem;
    }

    .no-warehouses {
      color: var(--uui-color-text-alt);
      font-style: italic;
    }

    [slot="actions"] {
      display: flex;
      gap: var(--uui-size-space-2);
      justify-content: flex-end;
    }

    @media (max-width: 960px) {
      .bulk-control {
        flex-direction: column;
        align-items: stretch;
      }
    }
  `,
  ];
}

export default MerchelloVariantBatchUpdateModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-variant-batch-update-modal": MerchelloVariantBatchUpdateModalElement;
  }
}

