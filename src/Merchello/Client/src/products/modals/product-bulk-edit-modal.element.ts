import { html, css, nothing, live } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import {
  UMB_CONFIRM_MODAL,
  UMB_MODAL_MANAGER_CONTEXT,
  UmbModalBaseElement,
} from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { MerchelloApi } from "@api/merchello-api.js";
import { MerchelloMissingChoicesController } from "@shared/controllers/missing-choices.controller.js";
import { getCurrencySymbol, isSimpleMode } from "@api/store-settings.js";
import { formatCurrency, formatNumber, getCurrencyStep } from "@shared/utils/formatting.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";
import type { SelectOption } from "@shared/types/index.js";
import type { TaxGroupDto } from "@orders/types/order.types.js";
import type { WarehouseListDto } from "@warehouses/types/warehouses.types.js";
import {
  BULK_COMPARE_AT_MODES,
  BULK_PRICE_ADJUSTMENT_MODES,
  type BulkCompareAtPriceMode,
  type BulkEditProductsDto,
  type BulkEditProductsResultDto,
  type BulkPriceAdjustmentMode,
  type ProductCollectionDto,
  type ProductStatus,
  type ProductTagDto,
} from "@products/types/product.types.js";
import type {
  BulkEditProductsModalData,
  BulkEditProductsModalValue,
} from "@products/modals/product-bulk-edit-modal.token.js";

const MAX_TAG_LENGTH = 100;

@customElement("merchello-product-bulk-edit-modal")
export class MerchelloProductBulkEditModalElement extends UmbModalBaseElement<
  BulkEditProductsModalData,
  BulkEditProductsModalValue
> {
  // Reference lookups
  @state() private _taxGroups: TaxGroupDto[] = [];
  @state() private _collections: ProductCollectionDto[] = [];
  @state() private _automatedCollectionCount = 0;
  @state() private _warehouses: WarehouseListDto[] = [];
  @state() private _knownVendors: string[] = [];
  @state() private _knownTags: ProductTagDto[] = [];
  @state() private _isLoadingLookups = true;
  @state() private _isSaving = false;
  @state() private _errorMessage: string | null = null;
  @state() private _pendingDestructiveConfirm: string | null = null;
  @state() private _resultSummary: BulkEditProductsResultDto | null = null;

  // Section enable flags
  @state() private _editStatus = false;
  @state() private _status: ProductStatus = 10;

  @state() private _editVendor = false;
  @state() private _vendorValue = "";
  @state() private _clearVendor = false;

  @state() private _editTaxGroup = false;
  @state() private _taxGroupId = "";

  @state() private _editPrice = false;
  @state() private _priceMode: BulkPriceAdjustmentMode = BULK_PRICE_ADJUSTMENT_MODES.increasePercent;
  @state() private _priceValue = "";

  @state() private _editCompareAt = false;
  @state() private _compareAtMode: BulkCompareAtPriceMode = BULK_COMPARE_AT_MODES.setFromCurrentPrice;
  @state() private _compareAtValue = "";
  @state() private _compareAtOnSale: "unchanged" | "true" | "false" = "unchanged";

  @state() private _editTags = false;
  @state() private _addTags: string[] = [];
  @state() private _addTagInput = "";
  @state() private _removeTags: string[] = [];
  @state() private _removeTagInput = "";

  @state() private _editCollections = false;
  @state() private _addCollectionIds: string[] = [];
  @state() private _removeCollectionIds: string[] = [];

  @state() private _editWarehouses = false;
  @state() private _addWarehouseIds: string[] = [];
  @state() private _removeWarehouseIds: string[] = [];

  private readonly _isSimple = isSimpleMode();
  #modalManager?: UmbModalManagerContext;
  #isConnected = false;
  #missingChoices = new MerchelloMissingChoicesController(this);

  constructor() {
    super();
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (context) => {
      this.#modalManager = context;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    void this._loadLookups();
  }

  override disconnectedCallback(): void {
    this.#isConnected = false;
    super.disconnectedCallback();
  }

  private async _loadLookups(): Promise<void> {
    this._isLoadingLookups = true;
    const [taxRes, colRes, whRes, vendorRes, tagRes] = await Promise.all([
      MerchelloApi.getTaxGroups(),
      MerchelloApi.getProductCollections(),
      this._isSimple ? Promise.resolve({ data: [] as WarehouseListDto[], error: undefined }) : MerchelloApi.getWarehousesList(),
      MerchelloApi.getProductVendors(undefined, 100),
      MerchelloApi.getProductTags(undefined, 100),
    ]);

    if (!this.#isConnected) return;
    this.#missingChoices.report(
      "lists",
      taxRes.error ?? colRes.error ?? whRes.error ?? vendorRes.error ?? tagRes.error,
      () => this._loadLookups(),
    );

    this._taxGroups = taxRes.data ?? [];
    const allCollections = colRes.data ?? [];
    this._collections = allCollections.filter((c) => c.collectionType !== "Automated");
    this._automatedCollectionCount = allCollections.length - this._collections.length;
    this._warehouses = whRes.data ?? [];
    this._knownVendors = vendorRes.data ?? [];
    this._knownTags = tagRes.data ?? [];
    if (this._taxGroups.length > 0 && !this._taxGroupId) {
      this._taxGroupId = this._taxGroups[0].id;
    }
    this._isLoadingLookups = false;

    await this.updateComplete;
    if (!this.#isConnected) return;
    const firstControl = this.shadowRoot?.querySelector<HTMLElement>("uui-checkbox");
    firstControl?.focus();
  }

  private _addTagChip(target: "add" | "remove"): void {
    const raw = (target === "add" ? this._addTagInput : this._removeTagInput).trim();
    if (!raw) return;
    const parts = raw
      .split(",")
      .map((s) => s.trim().slice(0, MAX_TAG_LENGTH))
      .filter((s) => s.length > 0);
    if (parts.length === 0) return;

    const current = target === "add" ? [...this._addTags] : [...this._removeTags];
    let opposite = target === "add" ? [...this._removeTags] : [...this._addTags];

    for (const tag of parts) {
      const lower = tag.toLowerCase();
      if (!current.some((t) => t.toLowerCase() === lower)) {
        current.push(tag);
      }
      // Prevent conflicting add + remove on the same tag
      opposite = opposite.filter((t) => t.toLowerCase() !== lower);
    }

    if (target === "add") {
      this._addTags = current;
      this._removeTags = opposite;
      this._addTagInput = "";
    } else {
      this._removeTags = current;
      this._addTags = opposite;
      this._removeTagInput = "";
    }
  }

  private _removeTagChip(target: "add" | "remove", tag: string): void {
    if (target === "add") {
      this._addTags = this._addTags.filter((t) => t !== tag);
    } else {
      this._removeTags = this._removeTags.filter((t) => t !== tag);
    }
  }

  private _handleTagInputKeydown(target: "add" | "remove", e: KeyboardEvent): void {
    if (e.key === "Enter" || e.key === ",") {
      e.preventDefault();
      this._addTagChip(target);
      return;
    }

    if (e.key === "Backspace") {
      const currentInput = target === "add" ? this._addTagInput : this._removeTagInput;
      if (currentInput === "") {
        if (target === "add" && this._addTags.length > 0) {
          this._addTags = this._addTags.slice(0, -1);
        } else if (target === "remove" && this._removeTags.length > 0) {
          this._removeTags = this._removeTags.slice(0, -1);
        }
      }
    }
  }

  private _toggleId(list: string[], id: string, checked: boolean): string[] {
    if (checked) {
      return list.includes(id) ? list : [...list, id];
    }
    return list.filter((item) => item !== id);
  }

  private _toggleCollection(target: "add" | "remove", id: string, checked: boolean): void {
    if (target === "add") {
      this._addCollectionIds = this._toggleId(this._addCollectionIds, id, checked);
      if (checked) {
        this._removeCollectionIds = this._removeCollectionIds.filter((item) => item !== id);
      }
    } else {
      this._removeCollectionIds = this._toggleId(this._removeCollectionIds, id, checked);
      if (checked) {
        this._addCollectionIds = this._addCollectionIds.filter((item) => item !== id);
      }
    }
  }

  private _toggleWarehouse(target: "add" | "remove", id: string, checked: boolean): void {
    if (target === "add") {
      this._addWarehouseIds = this._toggleId(this._addWarehouseIds, id, checked);
      if (checked) {
        this._removeWarehouseIds = this._removeWarehouseIds.filter((item) => item !== id);
      }
    } else {
      this._removeWarehouseIds = this._toggleId(this._removeWarehouseIds, id, checked);
      if (checked) {
        this._addWarehouseIds = this._addWarehouseIds.filter((item) => item !== id);
      }
    }
  }

  private _hasAnyChangeSelected(): boolean {
    return (
      this._editStatus ||
      this._editVendor ||
      (this._editTaxGroup && !!this._taxGroupId) ||
      this._editPrice ||
      this._editCompareAt ||
      (this._editTags && (this._addTags.length > 0 || this._removeTags.length > 0)) ||
      (this._editCollections && (this._addCollectionIds.length > 0 || this._removeCollectionIds.length > 0)) ||
      (!this._isSimple &&
        this._editWarehouses &&
        (this._addWarehouseIds.length > 0 || this._removeWarehouseIds.length > 0))
    );
  }

  private _isPricePercentMode(): boolean {
    return (
      this._priceMode === BULK_PRICE_ADJUSTMENT_MODES.increasePercent ||
      this._priceMode === BULK_PRICE_ADJUSTMENT_MODES.decreasePercent
    );
  }

  private _isCompareAtPercentMode(): boolean {
    return (
      this._compareAtMode === BULK_COMPARE_AT_MODES.increasePercent ||
      this._compareAtMode === BULK_COMPARE_AT_MODES.decreasePercent
    );
  }

  private _isCompareAtRelativeMode(): boolean {
    return (
      this._compareAtMode === BULK_COMPARE_AT_MODES.increaseAmount ||
      this._compareAtMode === BULK_COMPARE_AT_MODES.decreaseAmount ||
      this._compareAtMode === BULK_COMPARE_AT_MODES.increasePercent ||
      this._compareAtMode === BULK_COMPARE_AT_MODES.decreasePercent
    );
  }

  private _getSummaryItems(): string[] {
    const items: string[] = [];

    if (this._editStatus) {
      const statusName =
        this._status === 10
          ? localizeTerm(this, "merchelloStatus_active", "Active")
          : this._status === 0
            ? localizeTerm(this, "merchelloStatus_draft", "Draft")
            : localizeTerm(this, "merchelloStatus_archived", "Archived");
      items.push(localizeTerm(this, "merchelloProducts_bulkSummaryStatus", "Status → %0%", statusName));
    }

    if (this._editVendor) {
      if (this._clearVendor) {
        items.push(localizeTerm(this, "merchelloProducts_bulkSummaryClearVendor", "Vendor → Clear"));
      } else if (this._vendorValue.trim()) {
        items.push(
          localizeTerm(this, "merchelloProducts_bulkSummaryVendor", "Vendor → %0%", this._vendorValue.trim()),
        );
      }
    }

    if (this._editTaxGroup && this._taxGroupId) {
      const tg = this._taxGroups.find((x) => x.id === this._taxGroupId);
      if (tg) {
        items.push(localizeTerm(this, "merchelloProducts_bulkSummaryTaxGroup", "Tax Group → %0%", tg.name));
      }
    }

    if (this._editPrice && this._priceValue.trim() !== "") {
      const numeric = Number(this._priceValue.trim());
      if (Number.isFinite(numeric) && numeric >= 0) {
        const modeLabel =
          this._getPriceModeOptions().find((o) => Number(o.value) === this._priceMode)?.name ?? "";
        const valueText = this._isPricePercentMode()
          ? `${formatNumber(numeric, numeric % 1 === 0 ? 0 : 2)}%`
          : formatCurrency(numeric);
        items.push(
          localizeTerm(this, "merchelloProducts_bulkSummaryPrice", "Price → %0% (%1%)", modeLabel, valueText),
        );
      }
    }

    if (this._editCompareAt) {
      const modeLabel =
        this._getCompareAtModeOptions().find((o) => Number(o.value) === this._compareAtMode)?.name ?? "";
      const compareAtNeedsValue =
        this._compareAtMode !== BULK_COMPARE_AT_MODES.clear &&
        this._compareAtMode !== BULK_COMPARE_AT_MODES.setFromCurrentPrice;
      if (!compareAtNeedsValue) {
        items.push(localizeTerm(this, "merchelloProducts_bulkSummaryCompareAtSimple", "Compare-at price → %0%", modeLabel));
      } else if (this._compareAtValue.trim() !== "") {
        const numeric = Number(this._compareAtValue.trim());
        if (Number.isFinite(numeric) && numeric >= 0) {
          const valueText = this._isCompareAtPercentMode()
            ? `${formatNumber(numeric, numeric % 1 === 0 ? 0 : 2)}%`
            : formatCurrency(numeric);
          items.push(
            localizeTerm(
              this,
              "merchelloProducts_bulkSummaryCompareAt",
              "Compare-at price → %0% (%1%)",
              modeLabel,
              valueText,
            ),
          );
        }
      }
    }

    if (this._editTags && (this._addTags.length > 0 || this._removeTags.length > 0)) {
      const parts: string[] = [];
      if (this._addTags.length > 0) parts.push(`+${this._addTags.join(", +")}`);
      if (this._removeTags.length > 0) parts.push(`-${this._removeTags.join(", -")}`);
      items.push(localizeTerm(this, "merchelloProducts_bulkSummaryTags", "Tags → %0%", parts.join(" · ")));
    }

    if (this._editCollections && (this._addCollectionIds.length > 0 || this._removeCollectionIds.length > 0)) {
      items.push(
        localizeTerm(
          this,
          "merchelloProducts_bulkSummaryCollections",
          "Collections → +%0% / -%1%",
          this._addCollectionIds.length,
          this._removeCollectionIds.length,
        ),
      );
    }

    if (!this._isSimple && this._editWarehouses && (this._addWarehouseIds.length > 0 || this._removeWarehouseIds.length > 0)) {
      items.push(
        localizeTerm(
          this,
          "merchelloProducts_bulkSummaryWarehouses",
          "Warehouses → +%0% / -%1%",
          this._addWarehouseIds.length,
          this._removeWarehouseIds.length,
        ),
      );
    }

    return items;
  }

  private _handleFormSubmit(e: Event): void {
    e.preventDefault();
    void this._handleApply();
  }

  private async _handleApply(): Promise<void> {
    const rootIds = this.data?.productRootIds ?? [];
    if (rootIds.length === 0 || this._isSaving) return;

    // Commit any typed-but-unsubmitted tag inputs before building payload
    if (this._editTags) {
      this._addTagChip("add");
      this._addTagChip("remove");
    }

    if (!this._hasAnyChangeSelected()) {
      this._pendingDestructiveConfirm = null;
      this._errorMessage = localizeTerm(
        this,
        "merchelloProducts_bulkEditSelectAtLeastOne",
        "Select at least one change to apply.",
      );
      return;
    }

    const payload: BulkEditProductsDto = {
      productRootIds: rootIds,
    };

    if (this._editStatus) {
      payload.status = this._status;
    }

    if (this._editVendor) {
      if (this._clearVendor) {
        payload.clearVendor = true;
      } else {
        const trimmedVendor = this._vendorValue.trim();
        if (!trimmedVendor) {
          this._pendingDestructiveConfirm = null;
          this._errorMessage = localizeTerm(
            this,
            "merchelloProducts_bulkEditInvalidVendor",
            "Enter a vendor name or select Clear vendor.",
          );
          return;
        }
        payload.vendor = trimmedVendor;
      }
    }

    if (this._editTaxGroup && this._taxGroupId) {
      payload.taxGroupId = this._taxGroupId;
    }

    if (this._editPrice) {
      const trimmedPrice = this._priceValue.trim();
      const numeric = trimmedPrice === "" ? Number.NaN : Number(trimmedPrice);
      if (trimmedPrice === "" || !Number.isFinite(numeric) || numeric < 0) {
        this._pendingDestructiveConfirm = null;
        this._errorMessage = localizeTerm(
          this,
          "merchelloProducts_bulkEditInvalidPrice",
          "Enter a valid non-negative price adjustment value.",
        );
        return;
      }
      payload.priceAdjustment = {
        mode: this._priceMode,
        value: numeric,
      };
    }

    if (this._editCompareAt) {
      const needsValue =
        this._compareAtMode !== BULK_COMPARE_AT_MODES.clear &&
        this._compareAtMode !== BULK_COMPARE_AT_MODES.setFromCurrentPrice;
      const trimmedCompareAt = this._compareAtValue.trim();
      const numeric = needsValue
        ? trimmedCompareAt === ""
          ? Number.NaN
          : Number(trimmedCompareAt)
        : null;
      if (needsValue && (trimmedCompareAt === "" || numeric === null || !Number.isFinite(numeric) || numeric < 0)) {
        this._pendingDestructiveConfirm = null;
        this._errorMessage = localizeTerm(
          this,
          "merchelloProducts_bulkEditInvalidCompareAt",
          "Enter a valid non-negative compare-at price value.",
        );
        return;
      }

      payload.compareAtPriceAdjustment = {
        mode: this._compareAtMode,
        value: numeric,
        setOnSale:
          this._compareAtOnSale === "unchanged"
            ? null
            : this._compareAtOnSale === "true",
      };
    }

    if (this._editTags) {
      const addLower = new Set(this._addTags.map((t) => t.toLowerCase()));
      if (this._removeTags.some((t) => addLower.has(t.toLowerCase()))) {
        this._pendingDestructiveConfirm = null;
        this._errorMessage = localizeTerm(
          this,
          "merchelloProducts_bulkEditConflictError",
          "The same item cannot be both added and removed in one bulk edit.",
        );
        return;
      }
      if (this._addTags.length > 0) payload.addTags = this._addTags;
      if (this._removeTags.length > 0) payload.removeTags = this._removeTags;
    }

    if (this._editCollections) {
      const addColSet = new Set(this._addCollectionIds);
      if (this._removeCollectionIds.some((id) => addColSet.has(id))) {
        this._pendingDestructiveConfirm = null;
        this._errorMessage = localizeTerm(
          this,
          "merchelloProducts_bulkEditConflictError",
          "The same item cannot be both added and removed in one bulk edit.",
        );
        return;
      }
      if (this._addCollectionIds.length > 0) payload.addCollectionIds = this._addCollectionIds;
      if (this._removeCollectionIds.length > 0) payload.removeCollectionIds = this._removeCollectionIds;
    }

    if (!this._isSimple && this._editWarehouses) {
      const addWhSet = new Set(this._addWarehouseIds);
      if (this._removeWarehouseIds.some((id) => addWhSet.has(id))) {
        this._pendingDestructiveConfirm = null;
        this._errorMessage = localizeTerm(
          this,
          "merchelloProducts_bulkEditConflictError",
          "The same item cannot be both added and removed in one bulk edit.",
        );
        return;
      }
      if (this._addWarehouseIds.length > 0) payload.addWarehouseIds = this._addWarehouseIds;
      if (this._removeWarehouseIds.length > 0) payload.removeWarehouseIds = this._removeWarehouseIds;
    }

    // Explicit confirmation guard for destructive pricing changes ($0.00 fixed price or >= 50% decrease)
    const isZeroFixedPrice =
      payload.priceAdjustment?.mode === BULK_PRICE_ADJUSTMENT_MODES.setFixed &&
      payload.priceAdjustment.value === 0;
    const isSteepDecrease =
      payload.priceAdjustment?.mode === BULK_PRICE_ADJUSTMENT_MODES.decreasePercent &&
      payload.priceAdjustment.value >= 50;

    if (isZeroFixedPrice || isSteepDecrease) {
      const confirmContent = isZeroFixedPrice
        ? localizeTerm(
            this,
            "merchelloProducts_bulkEditConfirmZeroPrice",
            "This will set all variant prices on %0% selected product(s) to %1% (free) on the storefront.",
            rootIds.length,
            formatCurrency(0),
          )
        : localizeTerm(
            this,
            "merchelloProducts_bulkEditConfirmSteepDiscount",
            "This will decrease variant prices by %0%% across %1% selected product(s).",
            formatNumber(payload.priceAdjustment!.value),
            rootIds.length,
          );

      if (this.#modalManager) {
        const confirmModal = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
          data: {
            headline: localizeTerm(this, "merchelloProducts_bulkEditConfirmPriceHeadline", "Confirm Bulk Price Change"),
            content: confirmContent,
            confirmLabel: localizeTerm(this, "merchelloProducts_applyBulkEdit", "Apply Changes"),
            color: "danger",
          },
        });
        try {
          await confirmModal.onSubmit();
        } catch {
          return;
        }
        if (!this.#isConnected) return;
      } else if (this._pendingDestructiveConfirm !== confirmContent) {
        this._errorMessage = null;
        this._pendingDestructiveConfirm = confirmContent;
        return;
      }
    }

    this._pendingDestructiveConfirm = null;
    this._isSaving = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.bulkEditProducts(payload);
    if (!this.#isConnected) return;
    this._isSaving = false;

    if (error || !data) {
      this._errorMessage =
        error?.message ||
        localizeTerm(this, "merchelloProducts_bulkEditFailed", "Failed to apply bulk changes.");
      return;
    }

    if ((data.errors?.length ?? 0) > 0 || (data.skippedCount ?? 0) > 0) {
      this._resultSummary = data;
      return;
    }

    this.value = { isSaved: true, result: data };
    this.modalContext?.submit();
  }

  private _handleCompleteAfterResults(): void {
    if (!this._resultSummary) {
      this.modalContext?.reject();
      return;
    }
    this.value = { isSaved: true, result: this._resultSummary };
    this.modalContext?.submit();
  }

  private _handleCancel(): void {
    this.modalContext?.reject();
  }

  private _getStatusOptions(): SelectOption[] {
    return [
      { name: localizeTerm(this, "merchelloStatus_active", "Active"), value: "10", selected: this._status === 10 },
      { name: localizeTerm(this, "merchelloStatus_draft", "Draft"), value: "0", selected: this._status === 0 },
      { name: localizeTerm(this, "merchelloStatus_archived", "Archived"), value: "20", selected: this._status === 20 },
    ];
  }

  private _getPriceModeOptions(): SelectOption[] {
    return [
      {
        name: localizeTerm(this, "merchelloProducts_bulkPriceIncreasePct", "Increase by %"),
        value: String(BULK_PRICE_ADJUSTMENT_MODES.increasePercent),
        selected: this._priceMode === BULK_PRICE_ADJUSTMENT_MODES.increasePercent,
      },
      {
        name: localizeTerm(this, "merchelloProducts_bulkPriceDecreasePct", "Decrease by %"),
        value: String(BULK_PRICE_ADJUSTMENT_MODES.decreasePercent),
        selected: this._priceMode === BULK_PRICE_ADJUSTMENT_MODES.decreasePercent,
      },
      {
        name: localizeTerm(this, "merchelloProducts_bulkPriceIncreaseAmt", "Increase by amount"),
        value: String(BULK_PRICE_ADJUSTMENT_MODES.increaseAmount),
        selected: this._priceMode === BULK_PRICE_ADJUSTMENT_MODES.increaseAmount,
      },
      {
        name: localizeTerm(this, "merchelloProducts_bulkPriceDecreaseAmt", "Decrease by amount"),
        value: String(BULK_PRICE_ADJUSTMENT_MODES.decreaseAmount),
        selected: this._priceMode === BULK_PRICE_ADJUSTMENT_MODES.decreaseAmount,
      },
      {
        name: localizeTerm(this, "merchelloProducts_bulkPriceSetFixed", "Set exact price"),
        value: String(BULK_PRICE_ADJUSTMENT_MODES.setFixed),
        selected: this._priceMode === BULK_PRICE_ADJUSTMENT_MODES.setFixed,
      },
    ];
  }

  private _getCompareAtModeOptions(): SelectOption[] {
    return [
      {
        name: localizeTerm(this, "merchelloProducts_bulkCompareCopyCurrent", "Set from current price (before price edit)"),
        value: String(BULK_COMPARE_AT_MODES.setFromCurrentPrice),
        selected: this._compareAtMode === BULK_COMPARE_AT_MODES.setFromCurrentPrice,
      },
      {
        name: localizeTerm(this, "merchelloProducts_bulkCompareClear", "Clear compare-at price"),
        value: String(BULK_COMPARE_AT_MODES.clear),
        selected: this._compareAtMode === BULK_COMPARE_AT_MODES.clear,
      },
      {
        name: localizeTerm(this, "merchelloProducts_bulkPriceSetFixed", "Set exact price"),
        value: String(BULK_COMPARE_AT_MODES.setFixed),
        selected: this._compareAtMode === BULK_COMPARE_AT_MODES.setFixed,
      },
      {
        name: localizeTerm(this, "merchelloProducts_bulkPriceIncreaseAmt", "Increase by amount"),
        value: String(BULK_COMPARE_AT_MODES.increaseAmount),
        selected: this._compareAtMode === BULK_COMPARE_AT_MODES.increaseAmount,
      },
      {
        name: localizeTerm(this, "merchelloProducts_bulkPriceDecreaseAmt", "Decrease by amount"),
        value: String(BULK_COMPARE_AT_MODES.decreaseAmount),
        selected: this._compareAtMode === BULK_COMPARE_AT_MODES.decreaseAmount,
      },
      {
        name: localizeTerm(this, "merchelloProducts_bulkPriceIncreasePct", "Increase by %"),
        value: String(BULK_COMPARE_AT_MODES.increasePercent),
        selected: this._compareAtMode === BULK_COMPARE_AT_MODES.increasePercent,
      },
      {
        name: localizeTerm(this, "merchelloProducts_bulkPriceDecreasePct", "Decrease by %"),
        value: String(BULK_COMPARE_AT_MODES.decreasePercent),
        selected: this._compareAtMode === BULK_COMPARE_AT_MODES.decreasePercent,
      },
    ];
  }

  private _renderResultsView(summary: BulkEditProductsResultDto): unknown {
    return html`
      <umb-body-layout headline=${localizeTerm(this, "merchelloProducts_bulkEditResultsHeadline", "Bulk Edit Results")}>
        <div class="modal-body">
          <div class="warning-banner" role="status">
            <uui-icon name="icon-alert"></uui-icon>
            <div>
              <strong>
                ${localizeTerm(
                  this,
                  "merchelloProducts_bulkEditPartialHeadline",
                  "Bulk edit completed with warnings",
                )}
              </strong>
              <p class="banner-detail">
                ${localizeTerm(
                  this,
                  "merchelloProducts_bulkEditPartialSummary",
                  "Updated %0% product(s) (%1% variant(s)). Skipped %2% product(s).",
                  formatNumber(summary.processedRootCount),
                  formatNumber(summary.updatedVariantCount),
                  formatNumber(summary.skippedCount),
                )}
              </p>
            </div>
          </div>

          ${summary.errors.length > 0
            ? html`
                <div class="section-card">
                  <strong>
                    ${localizeTerm(
                      this,
                      "merchelloProducts_bulkEditErrorsHeading",
                      "Skipped or failed products (%0%)",
                      summary.errors.length,
                    )}
                  </strong>
                  <ul class="results-error-list">
                    ${summary.errors.map((err) => html`<li>${err}</li>`)}
                  </ul>
                </div>
              `
            : nothing}
        </div>

        <uui-button
          slot="actions"
          look="primary"
          color="positive"
          label=${localizeTerm(this, "merchelloCommon_done", "Done")}
          @click=${this._handleCompleteAfterResults}>
          ${localizeTerm(this, "merchelloCommon_done", "Done")}
        </uui-button>
      </umb-body-layout>
    `;
  }

  override render() {
    if (this._resultSummary) {
      return this._renderResultsView(this._resultSummary);
    }

    const count = this.data?.productRootIds?.length ?? 0;
    const compareAtNeedsValue =
      this._compareAtMode !== BULK_COMPARE_AT_MODES.clear &&
      this._compareAtMode !== BULK_COMPARE_AT_MODES.setFromCurrentPrice;
    const currencyStep = getCurrencyStep();
    const currencySymbol = getCurrencySymbol();
    const summaryItems = this._getSummaryItems();

    return html`
      <umb-body-layout headline=${localizeTerm(this, "merchelloProducts_bulkEditHeadline", "Bulk Edit Products")}>
        <uui-form>
          <form id="bulk-edit-form" class="modal-body" @submit=${this._handleFormSubmit}>
            <div class="selection-banner">
              <uui-icon name="icon-box"></uui-icon>
              <span>
                ${count === 1
                  ? localizeTerm(this, "merchelloProducts_bulkEditSummarySingle", "Applying changes to 1 selected product.")
                  : localizeTerm(
                      this,
                      "merchelloProducts_bulkEditSummaryPlural",
                      "Applying changes to %0% selected products. Only checked sections will be modified.",
                      count,
                    )}
              </span>
            </div>

            ${this.#missingChoices.render()}
            ${this._errorMessage
              ? html`<div class="error-banner" role="alert">${this._errorMessage}</div>`
              : nothing}

            ${this._pendingDestructiveConfirm
              ? html`
                  <div class="warning-banner" role="alert">
                    <uui-icon name="icon-alert"></uui-icon>
                    <div>
                      <strong>
                        ${localizeTerm(
                          this,
                          "merchelloProducts_bulkEditConfirmPriceHeadline",
                          "Confirm Bulk Price Change",
                        )}
                      </strong>
                      <p class="banner-detail">${this._pendingDestructiveConfirm}</p>
                    </div>
                  </div>
                `
              : nothing}

            ${this._isLoadingLookups
              ? html`<div class="loading"><uui-loader></uui-loader></div>`
              : html`
                  <!-- Status -->
                  <div class="section-card">
                    <uui-checkbox
                      ?checked=${this._editStatus}
                      label=${localizeTerm(this, "merchelloProducts_bulkEditStatus", "Change publishing status")}
                      @change=${(e: Event) => {
                        this._editStatus = (e.target as HTMLInputElement).checked;
                      }}>
                      <strong>${localizeTerm(this, "merchelloProducts_bulkEditStatus", "Change publishing status")}</strong>
                    </uui-checkbox>
                    ${this._editStatus
                      ? html`
                          <div class="section-fields">
                            <uui-select
                              label=${localizeTerm(this, "merchelloCommon_status", "Status")}
                              .options=${this._getStatusOptions()}
                              @change=${(e: Event) => {
                                this._status = Number((e.target as HTMLSelectElement).value) as ProductStatus;
                              }}>
                            </uui-select>
                          </div>
                        `
                      : nothing}
                  </div>

                  <!-- Vendor -->
                  <div class="section-card">
                    <uui-checkbox
                      ?checked=${this._editVendor}
                      label=${localizeTerm(this, "merchelloProducts_bulkEditVendor", "Update vendor")}
                      @change=${(e: Event) => {
                        this._editVendor = (e.target as HTMLInputElement).checked;
                      }}>
                      <strong>${localizeTerm(this, "merchelloProducts_bulkEditVendor", "Update vendor")}</strong>
                    </uui-checkbox>
                    ${this._editVendor
                      ? html`
                          <div class="section-fields">
                            <uui-checkbox
                              ?checked=${this._clearVendor}
                              label=${localizeTerm(this, "merchelloProducts_clearVendor", "Clear vendor")}
                              @change=${(e: Event) => {
                                this._clearVendor = (e.target as HTMLInputElement).checked;
                              }}>
                              ${localizeTerm(this, "merchelloProducts_clearVendor", "Clear vendor")}
                            </uui-checkbox>
                            ${!this._clearVendor
                              ? html`
                                  <div class="tag-group">
                                    <label for="bulk-vendor-input">
                                      ${localizeTerm(this, "merchelloProducts_vendor", "Vendor")}
                                    </label>
                                    <input
                                      id="bulk-vendor-input"
                                      type="text"
                                      class="native-input"
                                      maxlength="200"
                                      aria-label=${localizeTerm(this, "merchelloProducts_vendor", "Vendor")}
                                      list="bulk-vendor-datalist"
                                      .value=${this._vendorValue}
                                      placeholder=${localizeTerm(this, "merchelloProducts_vendorPlaceholder", "e.g., Acme Goods")}
                                      @input=${(e: Event) => {
                                        this._vendorValue = (e.target as HTMLInputElement).value;
                                      }} />
                                    <datalist id="bulk-vendor-datalist">
                                      ${this._knownVendors.map((v) => html`<option value=${v}></option>`)}
                                    </datalist>
                                  </div>
                                `
                              : nothing}
                          </div>
                        `
                      : nothing}
                  </div>

                  <!-- Tax Group -->
                  ${this._taxGroups.length > 0
                    ? html`
                        <div class="section-card">
                          <uui-checkbox
                            ?checked=${this._editTaxGroup}
                            label=${localizeTerm(this, "merchelloProducts_bulkEditTaxGroup", "Change tax group")}
                            @change=${(e: Event) => {
                              this._editTaxGroup = (e.target as HTMLInputElement).checked;
                            }}>
                            <strong>${localizeTerm(this, "merchelloProducts_bulkEditTaxGroup", "Change tax group")}</strong>
                          </uui-checkbox>
                          ${this._editTaxGroup
                            ? html`
                                <div class="section-fields">
                                  <uui-select
                                    label=${localizeTerm(this, "merchelloProducts_taxGroup", "Tax Group")}
                                    .options=${this._taxGroups.map((tg) => ({
                                      name: `${tg.name} (${tg.taxPercentage}%)`,
                                      value: tg.id,
                                      selected: tg.id === this._taxGroupId,
                                    }))}
                                    @change=${(e: Event) => {
                                      this._taxGroupId = (e.target as HTMLSelectElement).value;
                                    }}>
                                  </uui-select>
                                </div>
                              `
                            : nothing}
                        </div>
                      `
                    : nothing}

                  <!-- Price Adjustment -->
                  <div class="section-card">
                    <uui-checkbox
                      ?checked=${this._editPrice}
                      label=${localizeTerm(this, "merchelloProducts_bulkEditPrice", "Adjust variant prices")}
                      @change=${(e: Event) => {
                        this._editPrice = (e.target as HTMLInputElement).checked;
                        this._pendingDestructiveConfirm = null;
                      }}>
                      <strong>${localizeTerm(this, "merchelloProducts_bulkEditPrice", "Adjust variant prices")}</strong>
                    </uui-checkbox>
                    ${this._editPrice
                      ? html`
                          <div class="section-fields inline-row">
                            <uui-select
                              label=${localizeTerm(this, "merchelloProducts_bulkPriceMode", "Adjustment mode")}
                              .options=${this._getPriceModeOptions()}
                              @change=${(e: Event) => {
                                this._priceMode = Number((e.target as HTMLSelectElement).value) as BulkPriceAdjustmentMode;
                                this._pendingDestructiveConfirm = null;
                              }}>
                            </uui-select>
                            <uui-input
                              type="number"
                              min="0"
                              step=${this._isPricePercentMode() ? "0.01" : currencyStep}
                              .value=${this._priceValue}
                              placeholder=${this._isPricePercentMode() ? "10" : "0"}
                              label=${localizeTerm(this, "merchelloCommon_value", "Value")}
                              @input=${(e: Event) => {
                                this._priceValue = (e.target as HTMLInputElement).value;
                                this._pendingDestructiveConfirm = null;
                              }}>
                              ${!this._isPricePercentMode()
                                ? html`<span slot="prepend" class="input-adornment">${currencySymbol}</span>`
                                : html`<span slot="append" class="input-adornment">%</span>`}
                            </uui-input>
                          </div>
                        `
                      : nothing}
                  </div>

                  <!-- Compare-At Price -->
                  <div class="section-card">
                    <uui-checkbox
                      ?checked=${this._editCompareAt}
                      label=${localizeTerm(this, "merchelloProducts_bulkEditCompareAt", "Adjust compare-at (previous) price")}
                      @change=${(e: Event) => {
                        this._editCompareAt = (e.target as HTMLInputElement).checked;
                      }}>
                      <strong>
                        ${localizeTerm(this, "merchelloProducts_bulkEditCompareAt", "Adjust compare-at (previous) price")}
                      </strong>
                    </uui-checkbox>
                    ${this._editCompareAt
                      ? html`
                          <div class="section-fields">
                            <div class="inline-row">
                              <uui-select
                                label=${localizeTerm(this, "merchelloProducts_bulkPriceMode", "Adjustment mode")}
                                .options=${this._getCompareAtModeOptions()}
                                @change=${(e: Event) => {
                                  this._compareAtMode = Number((e.target as HTMLSelectElement).value) as BulkCompareAtPriceMode;
                                }}>
                              </uui-select>
                              ${compareAtNeedsValue
                                ? html`
                                    <uui-input
                                      type="number"
                                      min="0"
                                      step=${this._isCompareAtPercentMode() ? "0.01" : currencyStep}
                                      .value=${this._compareAtValue}
                                      placeholder=${this._isCompareAtPercentMode() ? "10" : "0"}
                                      label=${localizeTerm(this, "merchelloCommon_value", "Value")}
                                      @input=${(e: Event) => {
                                        this._compareAtValue = (e.target as HTMLInputElement).value;
                                      }}>
                                      ${!this._isCompareAtPercentMode()
                                        ? html`<span slot="prepend" class="input-adornment">${currencySymbol}</span>`
                                        : html`<span slot="append" class="input-adornment">%</span>`}
                                    </uui-input>
                                  `
                                : nothing}
                            </div>
                            ${this._isCompareAtRelativeMode()
                              ? html`
                                  <p class="helper-hint">
                                    ${localizeTerm(
                                      this,
                                      "merchelloProducts_bulkCompareRelativeHint",
                                      "Relative adjustments only apply to variants that already have a compare-at price.",
                                    )}
                                  </p>
                                `
                              : nothing}
                            <uui-select
                              label=${localizeTerm(this, "merchelloProducts_onSale", "On Sale")}
                              .options=${[
                                {
                                  name: localizeTerm(this, "merchelloProducts_onSaleUnchanged", "On Sale: leave unchanged"),
                                  value: "unchanged",
                                  selected: this._compareAtOnSale === "unchanged",
                                },
                                {
                                  name: localizeTerm(this, "merchelloProducts_onSaleEnable", "On Sale: mark as on sale"),
                                  value: "true",
                                  selected: this._compareAtOnSale === "true",
                                },
                                {
                                  name: localizeTerm(this, "merchelloProducts_onSaleDisable", "On Sale: remove sale flag"),
                                  value: "false",
                                  selected: this._compareAtOnSale === "false",
                                },
                              ]}
                              @change=${(e: Event) => {
                                this._compareAtOnSale = (e.target as HTMLSelectElement).value as "unchanged" | "true" | "false";
                              }}>
                            </uui-select>
                          </div>
                        `
                      : nothing}
                  </div>

                  <!-- Tags -->
                  <div class="section-card">
                    <uui-checkbox
                      ?checked=${this._editTags}
                      label=${localizeTerm(this, "merchelloProducts_bulkEditTags", "Add or remove tags")}
                      @change=${(e: Event) => {
                        this._editTags = (e.target as HTMLInputElement).checked;
                      }}>
                      <strong>${localizeTerm(this, "merchelloProducts_bulkEditTags", "Add or remove tags")}</strong>
                    </uui-checkbox>
                    ${this._editTags
                      ? html`
                          <div class="section-fields">
                            <datalist id="bulk-tags-datalist">
                              ${this._knownTags.map((t) => html`<option value=${t.name}></option>`)}
                            </datalist>

                            <div class="tag-group">
                              <label for="bulk-add-tags-input">
                                ${localizeTerm(this, "merchelloProducts_addTags", "Add tags")}
                              </label>
                              <div class="inline-row">
                                <input
                                  id="bulk-add-tags-input"
                                  type="text"
                                  class="native-input"
                                  maxlength=${MAX_TAG_LENGTH}
                                  aria-label=${localizeTerm(this, "merchelloProducts_addTags", "Add tags")}
                                  list="bulk-tags-datalist"
                                  .value=${this._addTagInput}
                                  placeholder=${localizeTerm(this, "merchelloProducts_tagInputPlaceholder", "Type a tag and press Enter")}
                                  @input=${(e: Event) => {
                                    this._addTagInput = (e.target as HTMLInputElement).value;
                                  }}
                                  @keydown=${(e: KeyboardEvent) => this._handleTagInputKeydown("add", e)} />
                                <uui-button
                                  type="button"
                                  look="secondary"
                                  compact
                                  label=${localizeTerm(this, "merchelloCommon_add", "Add")}
                                  @click=${() => this._addTagChip("add")}>
                                  ${localizeTerm(this, "merchelloCommon_add", "Add")}
                                </uui-button>
                              </div>
                              ${this._addTags.length > 0
                                ? html`
                                    <div class="tag-chips">
                                      ${this._addTags.map(
                                        (tag) => html`
                                          <span class="tag-chip tag-chip-add">
                                            +${tag}
                                            <button
                                              type="button"
                                              aria-label=${localizeTerm(this, "merchelloCommon_remove", "Remove")}
                                              @click=${() => this._removeTagChip("add", tag)}>
                                              ×
                                            </button>
                                          </span>
                                        `,
                                      )}
                                    </div>
                                  `
                                : nothing}
                            </div>

                            <div class="tag-group">
                              <label for="bulk-remove-tags-input">
                                ${localizeTerm(this, "merchelloProducts_removeTags", "Remove tags")}
                              </label>
                              <div class="inline-row">
                                <input
                                  id="bulk-remove-tags-input"
                                  type="text"
                                  class="native-input"
                                  maxlength=${MAX_TAG_LENGTH}
                                  aria-label=${localizeTerm(this, "merchelloProducts_removeTags", "Remove tags")}
                                  list="bulk-tags-datalist"
                                  .value=${this._removeTagInput}
                                  placeholder=${localizeTerm(this, "merchelloProducts_tagInputPlaceholder", "Type a tag and press Enter")}
                                  @input=${(e: Event) => {
                                    this._removeTagInput = (e.target as HTMLInputElement).value;
                                  }}
                                  @keydown=${(e: KeyboardEvent) => this._handleTagInputKeydown("remove", e)} />
                                <uui-button
                                  type="button"
                                  look="secondary"
                                  compact
                                  label=${localizeTerm(this, "merchelloProducts_queueForRemoval", "Queue for removal")}
                                  @click=${() => this._addTagChip("remove")}>
                                  ${localizeTerm(this, "merchelloProducts_queueForRemoval", "Queue for removal")}
                                </uui-button>
                              </div>
                              ${this._removeTags.length > 0
                                ? html`
                                    <div class="tag-chips">
                                      ${this._removeTags.map(
                                        (tag) => html`
                                          <span class="tag-chip tag-chip-remove">
                                            -${tag}
                                            <button
                                              type="button"
                                              aria-label=${localizeTerm(this, "merchelloCommon_remove", "Remove")}
                                              @click=${() => this._removeTagChip("remove", tag)}>
                                              ×
                                            </button>
                                          </span>
                                        `,
                                      )}
                                    </div>
                                  `
                                : nothing}
                            </div>
                          </div>
                        `
                      : nothing}
                  </div>

                  <!-- Collections -->
                  ${this._collections.length > 0 || this._automatedCollectionCount > 0
                    ? html`
                        <div class="section-card">
                          ${this._collections.length > 0
                            ? html`
                                <uui-checkbox
                                  .checked=${live(this._editCollections)}
                                  label=${localizeTerm(this, "merchelloProducts_bulkEditCollections", "Add or remove collections")}
                                  @change=${(e: Event) => {
                                    this._editCollections = (e.target as HTMLInputElement).checked;
                                  }}>
                                  <strong>
                                    ${localizeTerm(this, "merchelloProducts_bulkEditCollections", "Add or remove collections")}
                                  </strong>
                                </uui-checkbox>
                                ${this._editCollections
                                  ? html`
                                      <div class="section-fields two-col">
                                        <div>
                                          <span class="sub-label">
                                            ${localizeTerm(this, "merchelloProducts_addToCollections", "Add to collections")}
                                          </span>
                                          <div class="checkbox-list">
                                            ${this._collections.map(
                                              (col) => html`
                                                <uui-checkbox
                                                  .checked=${live(this._addCollectionIds.includes(col.id))}
                                                  label=${col.name}
                                                  @change=${(e: Event) =>
                                                    this._toggleCollection("add", col.id, (e.target as HTMLInputElement).checked)}>
                                                  ${col.name}
                                                </uui-checkbox>
                                              `,
                                            )}
                                          </div>
                                        </div>
                                        <div>
                                          <span class="sub-label">
                                            ${localizeTerm(this, "merchelloProducts_removeFromCollections", "Remove from collections")}
                                          </span>
                                          <div class="checkbox-list">
                                            ${this._collections.map(
                                              (col) => html`
                                                <uui-checkbox
                                                  .checked=${live(this._removeCollectionIds.includes(col.id))}
                                                  label=${col.name}
                                                  @change=${(e: Event) =>
                                                    this._toggleCollection("remove", col.id, (e.target as HTMLInputElement).checked)}>
                                                  ${col.name}
                                                </uui-checkbox>
                                              `,
                                            )}
                                          </div>
                                        </div>
                                      </div>
                                      ${this._automatedCollectionCount > 0
                                        ? html`
                                            <p class="helper-hint">
                                              ${localizeTerm(
                                                this,
                                                "merchelloProducts_bulkEditAutomatedCollectionsSkipped",
                                                "%0% automated collection(s) are managed by rules and cannot be assigned manually.",
                                                this._automatedCollectionCount,
                                              )}
                                            </p>
                                          `
                                        : nothing}
                                    `
                                  : nothing}
                              `
                            : html`
                                <p class="helper-hint">
                                  ${localizeTerm(
                                    this,
                                    "merchelloProducts_bulkEditAutomatedCollectionsSkipped",
                                    "%0% automated collection(s) are managed by rules and cannot be assigned manually.",
                                    this._automatedCollectionCount,
                                  )}
                                </p>
                              `}
                        </div>
                      `
                    : nothing}

                  <!-- Warehouses (Enterprise mode only) -->
                  ${!this._isSimple && this._warehouses.length > 0
                    ? html`
                        <div class="section-card">
                          <uui-checkbox
                            .checked=${live(this._editWarehouses)}
                            label=${localizeTerm(this, "merchelloProducts_bulkEditWarehouses", "Add or remove warehouses")}
                            @change=${(e: Event) => {
                              this._editWarehouses = (e.target as HTMLInputElement).checked;
                            }}>
                            <strong>
                              ${localizeTerm(this, "merchelloProducts_bulkEditWarehouses", "Add or remove warehouses")}
                            </strong>
                          </uui-checkbox>
                          ${this._editWarehouses
                            ? html`
                                <div class="section-fields two-col">
                                  <div>
                                    <span class="sub-label">
                                      ${localizeTerm(this, "merchelloProducts_addWarehouses", "Assign warehouses")}
                                    </span>
                                    <div class="checkbox-list">
                                      ${this._warehouses.map(
                                        (w) => html`
                                          <uui-checkbox
                                            .checked=${live(this._addWarehouseIds.includes(w.id))}
                                            label=${w.name || w.code || w.id}
                                            @change=${(e: Event) =>
                                              this._toggleWarehouse("add", w.id, (e.target as HTMLInputElement).checked)}>
                                            ${w.name || w.code || w.id}
                                          </uui-checkbox>
                                        `,
                                      )}
                                    </div>
                                  </div>
                                  <div>
                                    <span class="sub-label">
                                      ${localizeTerm(this, "merchelloProducts_removeWarehouses", "Unassign warehouses")}
                                    </span>
                                    <div class="checkbox-list">
                                      ${this._warehouses.map(
                                        (w) => html`
                                          <uui-checkbox
                                            .checked=${live(this._removeWarehouseIds.includes(w.id))}
                                            label=${w.name || w.code || w.id}
                                            @change=${(e: Event) =>
                                              this._toggleWarehouse("remove", w.id, (e.target as HTMLInputElement).checked)}>
                                            ${w.name || w.code || w.id}
                                          </uui-checkbox>
                                        `,
                                      )}
                                    </div>
                                  </div>
                                </div>
                              `
                            : nothing}
                        </div>
                      `
                    : nothing}

                  ${summaryItems.length > 0
                    ? html`
                        <div class="changes-summary" aria-live="polite">
                          <strong>
                            ${localizeTerm(this, "merchelloProducts_bulkChangesSummaryHeading", "Changes to be applied")}
                          </strong>
                          <ul>
                            ${summaryItems.map((item) => html`<li>${item}</li>`)}
                          </ul>
                        </div>
                      `
                    : nothing}
                `}
          </form>
        </uui-form>

        <uui-button
          slot="actions"
          look="secondary"
          label=${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
          @click=${this._handleCancel}
          ?disabled=${this._isSaving}>
          ${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
        </uui-button>
        <uui-button
          slot="actions"
          look="primary"
          color=${this._pendingDestructiveConfirm ? "danger" : "positive"}
          label=${this._pendingDestructiveConfirm
            ? localizeTerm(this, "merchelloProducts_confirmAndApply", "Confirm & Apply")
            : localizeTerm(this, "merchelloProducts_applyBulkEdit", "Apply Changes")}
          @click=${this._handleApply}
          ?disabled=${this._isSaving || this._isLoadingLookups}>
          ${this._isSaving
            ? localizeTerm(this, "merchelloCommon_saving", "Saving...")
            : this._pendingDestructiveConfirm
              ? localizeTerm(this, "merchelloProducts_confirmAndApply", "Confirm & Apply")
              : localizeTerm(this, "merchelloProducts_applyBulkEdit", "Apply Changes")}
        </uui-button>
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    modalLayoutStyles,
    css`
      .modal-body {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-4);
      }

      .selection-banner {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        padding: var(--uui-size-space-3) var(--uui-size-space-4);
        background: var(--uui-color-surface-alt);
        border-radius: var(--uui-border-radius);
        font-size: var(--uui-type-small-size);
      }

      .section-card {
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        padding: var(--uui-size-space-4);
        background: var(--uui-color-surface);
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-3);
      }

      .section-fields {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-3);
        padding-inline-start: var(--uui-size-space-5);
      }

      .inline-row {
        display: flex;
        flex-wrap: wrap;
        gap: var(--uui-size-space-2);
        align-items: center;
      }

      .inline-row uui-select,
      .inline-row uui-input,
      .inline-row .native-input {
        flex: 1;
        min-width: 150px;
      }

      .input-adornment {
        padding-inline: var(--uui-size-space-2);
        color: var(--uui-color-text-alt);
        font-size: var(--uui-type-small-size);
        font-weight: 600;
      }

      .helper-hint {
        margin: 0;
        font-size: 0.8125rem;
        color: var(--uui-color-text-alt);
      }

      .native-input {
        height: 36px;
        padding: 0 var(--uui-size-space-3);
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-surface);
        color: var(--uui-color-text);
        font: inherit;
        box-sizing: border-box;
      }

      .tag-group {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-2);
      }

      .tag-group label,
      .sub-label {
        font-size: 0.8125rem;
        font-weight: 600;
        color: var(--uui-color-text-alt);
      }

      .tag-chips {
        display: flex;
        flex-wrap: wrap;
        gap: var(--uui-size-space-2);
      }

      .tag-chip {
        display: inline-flex;
        align-items: center;
        gap: 6px;
        padding: 2px 8px;
        border-radius: 999px;
        font-size: 0.75rem;
        font-weight: 600;
      }

      .tag-chip-add {
        background: color-mix(in srgb, var(--uui-color-positive) 15%, var(--uui-color-surface));
        color: var(--uui-color-positive-standalone, #15803d);
      }

      .tag-chip-remove {
        background: color-mix(in srgb, var(--uui-color-danger) 15%, var(--uui-color-surface));
        color: var(--uui-color-danger-standalone, #b91c1c);
      }

      .tag-chip button {
        border: none;
        background: none;
        color: inherit;
        cursor: pointer;
        font-size: 1rem;
        line-height: 1;
        padding: 0;
      }

      .two-col {
        display: grid;
        grid-template-columns: repeat(auto-fit, minmax(180px, 1fr));
        gap: var(--uui-size-space-4);
      }

      .checkbox-list {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-1);
        max-height: 160px;
        overflow-y: auto;
        margin-top: var(--uui-size-space-1);
      }

      .changes-summary {
        padding: var(--uui-size-space-3) var(--uui-size-space-4);
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-surface-alt);
        font-size: var(--uui-type-small-size);
      }

      .changes-summary ul,
      .results-error-list {
        margin: var(--uui-size-space-2) 0 0;
        padding-inline-start: var(--uui-size-space-5);
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-1);
      }

      .loading {
        display: flex;
        justify-content: center;
        padding: var(--uui-size-space-5);
      }

      .error-banner {
        padding: var(--uui-size-space-3);
        background: var(--uui-color-danger-standalone);
        color: var(--uui-color-danger-contrast);
        border-radius: var(--uui-border-radius);
      }

      .warning-banner {
        display: flex;
        align-items: flex-start;
        gap: var(--uui-size-space-3);
        padding: var(--uui-size-space-3) var(--uui-size-space-4);
        background: var(--merchello-color-warning-status-background, #8a6500);
        color: #fff;
        border-radius: var(--uui-border-radius);
        font-size: var(--uui-type-small-size);
      }

      .banner-detail {
        margin: var(--uui-size-space-1) 0 0;
      }
    `,
  ];
}

export default MerchelloProductBulkEditModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-product-bulk-edit-modal": MerchelloProductBulkEditModalElement;
  }
}
