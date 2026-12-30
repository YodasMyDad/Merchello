import { html, css, nothing, repeat } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement, UMB_MODAL_MANAGER_CONTEXT, UMB_CONFIRM_MODAL } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import type {
  InvoiceForEditDto,
  LineItemForEditDto,
  OrderForEditDto,
  EditInvoiceDto,
  EditLineItemDto,
  AddCustomItemDto,
  CustomItemAddonDto,
  DiscountLineItemDto,
  LineItemDiscountDto,
  TaxGroupDto,
  RemoveLineItemDto,
  OrderShippingUpdateDto,
  PreviewEditResultDto,
} from "@orders/types/order.types.js";
import type { SelectedAddon } from "@shared/product-picker/product-picker.types.js";
import { DiscountValueType } from "@orders/types/order.types.js";
import type { EditOrderModalData, EditOrderModalValue } from "@orders/modals/edit-order-modal.token.js";
import { MERCHELLO_ADD_CUSTOM_ITEM_MODAL } from "@orders/modals/add-custom-item-modal.token.js";
import { MERCHELLO_ADD_DISCOUNT_MODAL } from "@orders/modals/add-discount-modal.token.js";
import { MERCHELLO_PRODUCT_PICKER_MODAL } from "@shared/product-picker/product-picker-modal.token.js";

// Import shared components
import "@shared/components/line-item-identity.element.js";
import {
  formatCurrency,
  formatNumber,
  getCurrencyDecimalPlaces,
  getCurrencyStep,
} from "@shared/utils/formatting.js";
import { getCurrencyCode, getCurrencySymbol } from "@api/store-settings.js";
import { getProductDisplayName } from "@shared/utils/product-display-name.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";
import { localizeFulfilmentStatusLabel } from "@orders/utils/order-localization.js";
import { getDiscountDisplay } from "@orders/utils/discount-preview.utils.js";
import type { DiscountDisplay } from "@orders/utils/discount-preview.utils.js";

interface EditableLineItem extends LineItemForEditDto {
  isRemoved: boolean;
  returnToStock: boolean; // For removals and quantity decreases
  newQuantity: number;
  quantityInput: string;
  discount: LineItemDiscountDto | null;
  /** Track if this item originally had a discount (for detecting removals) */
  hadOriginalDiscount: boolean;
  calculatedTotal: number;
  originalCalculatedTotal: number;
}

interface EditableOrder extends OrderForEditDto {
  newShippingCost: number;
  shippingCostInput: string;
}

interface PendingCustomItem extends AddCustomItemDto {
  tempId: string;
  /** Warehouse ID for physical items */
  warehouseId?: string | null;
  /** Warehouse name for display */
  warehouseName?: string;
  /** Shipping option ID for physical items */
  shippingOptionId?: string | null;
  /** Shipping option name for display */
  shippingOptionName?: string;
}

interface PendingOrderDiscount {
  displayName: string | null;
  type: DiscountValueType;
  value: number;
  reason: string | null;
  isVisibleToCustomer: boolean;
  tempId: string;
}

interface PendingOrderDiscountCode {
  code: string;
  name?: string | null;
  tempId: string;
}

interface PendingProduct {
  tempId: string;
  productId: string;
  productRootId: string;
  name: string;
  sku: string | null;
  price: number;
  quantity: number;
  quantityInput: string;
  imageUrl: string | null;
  warehouseId: string;
  warehouseName: string;
  /** Shipping option ID for this product */
  shippingOptionId: string;
  /** Shipping option name for display */
  shippingOptionName: string;
  /** Whether this is a digital product */
  isDigitalProduct?: boolean;
  /** Selected add-ons for this product */
  addons: SelectedAddon[];
}

@customElement("merchello-edit-order-modal")
export class MerchelloEditOrderModalElement extends UmbModalBaseElement<
  EditOrderModalData,
  EditOrderModalValue
> {
  @state() private _invoice: InvoiceForEditDto | null = null;
  @state() private _isLoading: boolean = true;
  @state() private _isSaving: boolean = false;
  @state() private _errorMessage: string | null = null;
  @state() private _editReason: string = "";

  // Editable state - grouped by order
  @state() private _orders: EditableOrder[] = [];
  @state() private _lineItems: EditableLineItem[] = [];
  @state() private _customItems: PendingCustomItem[] = [];
  @state() private _pendingProducts: PendingProduct[] = [];

  // Tax groups for custom items
  @state() private _taxGroups: TaxGroupDto[] = [];

  // Shipping and tax removal state
  @state() private _removedShippingOrders: Set<string> = new Set();
  @state() private _taxRemoved: boolean = false;

  // Order-level discounts (coupons, etc.)
  @state() private _removedOrderDiscounts: Set<string> = new Set();
  @state() private _pendingOrderDiscounts: PendingOrderDiscount[] = [];
  @state() private _pendingOrderDiscountCodes: PendingOrderDiscountCode[] = [];

  // Preview state - Single source of truth from backend
  @state() private _previewResult: PreviewEditResultDto | null = null;
  @state() private _previewLoading: boolean = false; // Used for UI loading indicator
  @state() private _previewPending: boolean = false; // True while debounced preview hasn't fired yet
  @state() private _previewError: string | null = null;
  private _previewDebounceTimer: ReturnType<typeof setTimeout> | undefined;
  private _previewRequestId = 0;

  #modalManager?: UmbModalManagerContext;
  #notificationContext?: UmbNotificationContext;
  #dialog?: Element | null;
  #modalRoot?: Node;
  #isClosing = false;
  #isAskingToDiscard = false;

  readonly #handleModalClose = (event: Event): void => {
    // Every open window has its dialog under the same root, so only this one's own dialog counts.
    if (event.target !== this.#dialog || this.#isClosing || !this._hasChanges()) return;
    event.preventDefault();
    event.stopImmediatePropagation();
    void this._handleCancel();
  };

  constructor() {
    super();
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (context) => {
      this.#modalManager = context;
    });
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (context) => {
      this.#notificationContext = context;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    // Escape closes the dialog itself, so it has to be caught before Umbraco's modal sees the close event.
    this.#dialog = this.closest("uui-modal-sidebar");
    this.#modalRoot = this.#dialog?.getRootNode();
    this.#modalRoot?.addEventListener("uui:modal-close", this.#handleModalClose, { capture: true });
    this._loadInvoice();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#modalRoot?.removeEventListener("uui:modal-close", this.#handleModalClose, { capture: true });
    this.#modalRoot = undefined;
    this.#dialog = undefined;
    // Clean up debounce timer to prevent memory leaks
    if (this._previewDebounceTimer) {
      clearTimeout(this._previewDebounceTimer);
      this._previewDebounceTimer = undefined;
    }
    this._previewPending = false;
  }

  private async _loadInvoice(): Promise<void> {
    this._isLoading = true;
    this._errorMessage = null;

    // Fetch invoice and tax groups in parallel
    const [invoiceResult, taxGroupsResult] = await Promise.all([
      MerchelloApi.getInvoiceForEdit(this.data!.invoiceId),
      MerchelloApi.getTaxGroups(),
    ]);

    if (!this.isConnected) return;

    if (invoiceResult.error) {
      this._errorMessage = invoiceResult.error.message;
      this._isLoading = false;
      return;
    }

    this._invoice = invoiceResult.data ?? null;
    this._taxGroups = taxGroupsResult.data ?? [];

    if (this._invoice) {
      this._taxRemoved = this._invoice.isTaxExempt === true;

      // Initialize editable orders with shipping
      this._orders = this._invoice.orders.map((order) => ({
        ...order,
        newShippingCost: order.shippingCost,
        shippingCostInput: order.shippingCost.toString(),
      }));

      // Initialize editable line items, loading any existing discounts
      this._lineItems = this._invoice.orders.flatMap((order) =>
        order.lineItems.map((li) => {
          // Convert backend DiscountLineItemDto to frontend LineItemDiscountDto
          const hasExistingDiscount = li.discounts.length > 0;
          const existingDiscount = hasExistingDiscount
            ? {
                displayName: li.discounts[0].name,
                type: li.discounts[0].type,
                value: li.discounts[0].value,
                reason: li.discounts[0].reason,
                isVisibleToCustomer: li.discounts[0].isVisibleToCustomer,
              }
            : null;
          const fallbackOriginalTotal = li.shownAmount * li.quantity;

          return {
            ...li,
            isRemoved: false,
            returnToStock: true, // Default: return to stock
            newQuantity: li.quantity,
            quantityInput: li.quantity.toString(),
            discount: existingDiscount,
            hadOriginalDiscount: hasExistingDiscount,
            calculatedTotal: fallbackOriginalTotal,
            originalCalculatedTotal: fallbackOriginalTotal,
          };
        })
      );
      // Trigger initial preview immediately (0ms delay) to get calculated values from backend
      this._refreshPreview(true);
    }

    this._isLoading = false;
  }

  private _handleQuantityInput(lineItemId: string, rawValue: string): void {
    const parsed = parseInt(rawValue, 10);
    let validChange = false;
    this._lineItems = this._lineItems.map((li) => {
      if (li.id === lineItemId) {
        if (li.canEdit === false) return li;
        const minQty = Math.max(1, li.minQuantity ?? 1);
        const isValid = Number.isFinite(parsed) && parsed >= minQty;
        if (isValid) validChange = true;
        return {
          ...li,
          quantityInput: rawValue,
          newQuantity: isValid ? parsed : li.newQuantity,
        };
      }
      return li;
    });
    if (validChange) {
      this._refreshPreview();
    }
  }

  private _handleQuantityBlur(lineItemId: string): void {
    let changed = false;
    this._lineItems = this._lineItems.map((li) => {
      if (li.id === lineItemId) {
        if (li.canEdit === false) return li;
        const minQty = Math.max(1, li.minQuantity ?? 1);
        const parsed = parseInt(li.quantityInput, 10);
        const clamped = Number.isFinite(parsed) && parsed >= minQty ? parsed : minQty;
        if (clamped !== li.newQuantity || li.quantityInput !== clamped.toString()) {
          changed = true;
        }
        return {
          ...li,
          newQuantity: clamped,
          quantityInput: clamped.toString(),
        };
      }
      return li;
    });
    if (changed) {
      this._refreshPreview();
    }
  }

  private _removeLineItem(lineItemId: string): void {
    this._lineItems = this._lineItems.map((li) => {
      if (li.id === lineItemId) {
        if (li.canRemove === false) return li;
        return { ...li, isRemoved: true, returnToStock: true };
      }
      return li;
    });
    this._refreshPreview();
  }

  private _restoreLineItem(lineItemId: string): void {
    this._lineItems = this._lineItems.map((li) => {
      if (li.id === lineItemId) {
        return { ...li, isRemoved: false };
      }
      return li;
    });
    this._refreshPreview();
  }

  private _toggleReturnToStock(lineItemId: string): void {
    this._lineItems = this._lineItems.map((li) => {
      if (li.id === lineItemId) {
        return { ...li, returnToStock: !li.returnToStock };
      }
      return li;
    });
  }

  private _handleOrderShippingInput(orderId: string, rawValue: string): void {
    const parsed = parseFloat(rawValue);
    this._orders = this._orders.map((order) => {
      if (order.id === orderId) {
        return {
          ...order,
          shippingCostInput: rawValue,
          newShippingCost: Number.isFinite(parsed) && parsed >= 0 ? parsed : order.newShippingCost,
        };
      }
      return order;
    });
    if (Number.isFinite(parsed) && parsed >= 0) {
      this._refreshPreview();
    }
  }

  private _handleOrderShippingBlur(orderId: string): void {
    let changed = false;
    this._orders = this._orders.map((order) => {
      if (order.id === orderId) {
        const parsed = parseFloat(order.shippingCostInput);
        const clamped = Number.isFinite(parsed) && parsed >= 0 ? parsed : 0;
        if (clamped !== order.newShippingCost || order.shippingCostInput !== clamped.toString()) {
          changed = true;
        }
        return {
          ...order,
          newShippingCost: clamped,
          shippingCostInput: clamped.toString(),
        };
      }
      return order;
    });
    if (changed) {
      this._refreshPreview();
    }
  }

  private _removeShipping(orderId: string): void {
    this._removedShippingOrders = new Set([...this._removedShippingOrders, orderId]);
    this._orders = this._orders.map((order) => {
      if (order.id === orderId) {
        return { ...order, newShippingCost: 0, shippingCostInput: "0" };
      }
      return order;
    });
    this._refreshPreview();
  }

  private _restoreShipping(orderId: string): void {
    const newSet = new Set(this._removedShippingOrders);
    newSet.delete(orderId);
    this._removedShippingOrders = newSet;
    // Restore original shipping cost
    const originalOrder = this._invoice?.orders.find((o) => o.id === orderId);
    if (originalOrder) {
      this._orders = this._orders.map((order) => {
        if (order.id === orderId) {
          return {
            ...order,
            newShippingCost: originalOrder.shippingCost,
            shippingCostInput: originalOrder.shippingCost.toString(),
          };
        }
        return order;
      });
    }
    this._refreshPreview();
  }

  private _removeTax(): void {
    this._taxRemoved = true;
    this._refreshPreview();
  }

  private _restoreTax(): void {
    this._taxRemoved = false;
    this._refreshPreview();
  }

  private _removeOrderDiscount(discountId: string): void {
    this._removedOrderDiscounts = new Set([...this._removedOrderDiscounts, discountId]);
    this._refreshPreview();
  }

  private _restoreOrderDiscount(discountId: string): void {
    const next = new Set(this._removedOrderDiscounts);
    next.delete(discountId);
    this._removedOrderDiscounts = next;
    this._refreshPreview();
  }

  private async _openLineItemDiscountModal(lineItemId: string): Promise<void> {
    if (!this.#modalManager || !this._invoice) return;

    const lineItem = this._lineItems.find((li) => li.id === lineItemId);
    if (!lineItem) return;

    const modal = this.#modalManager.open(this, MERCHELLO_ADD_DISCOUNT_MODAL, {
      data: {
        currencySymbol: this._invoice.currencySymbol,
        currencyCode: this._invoice.currencyCode,
        isOrderDiscount: false,
        lineItemName: lineItem.name ?? undefined,
        lineItemPrice: lineItem.amount,
        lineItemQuantity: lineItem.newQuantity,
        existingDiscount: lineItem.discount ?? undefined,
      },
    });

    const result = await modal.onSubmit().catch(() => undefined);
    if (result?.discount) {
      this._lineItems = this._lineItems.map((li) => {
        if (li.id === lineItemId) {
          return {
            ...li,
            discount: result.discount!,
            // calculatedTotal will be updated by preview API
          };
        }
        return li;
      });
      this._refreshPreview();
    }
  }

  private async _openAddDiscountModal(): Promise<void> {
    if (!this.#modalManager || !this._invoice) return;

    const modal = this.#modalManager.open(this, MERCHELLO_ADD_DISCOUNT_MODAL, {
      data: {
        currencySymbol: this._invoice.currencySymbol,
        currencyCode: this._invoice.currencyCode,
        isOrderDiscount: true,
      },
    });

    const result = await modal.onSubmit().catch(() => undefined);
    if (result?.discount) {
      this._pendingOrderDiscounts = [
        ...this._pendingOrderDiscounts,
        {
          displayName: result.discount.displayName,
          type: result.discount.type,
          value: result.discount.value,
          reason: result.discount.reason,
          isVisibleToCustomer: result.discount.isVisibleToCustomer,
          tempId: `discount-${Date.now()}`,
        },
      ];
      this._refreshPreview();
    }

    if (result?.discountCode) {
      const code = result.discountCode.trim();
      if (!code) return;

      const alreadyPending = this._pendingOrderDiscountCodes.some(
        (d) => d.code.toLowerCase() === code.toLowerCase()
      );
      if (alreadyPending) {
        this.#notificationContext?.peek("warning", {
          data: {
            headline: localizeTerm(this, "merchelloOrders_discountAlreadyAdded", "Discount Already Added"),
            message: localizeTerm(
              this,
              "merchelloOrders_discountCodeAlreadyPending",
              "Discount code '%0%' is already pending.",
              code,
            ),
          },
        });
        return;
      }

      this._pendingOrderDiscountCodes = [
        ...this._pendingOrderDiscountCodes,
        {
          code,
          name: result.discountName ?? null,
          tempId: `discount-code-${Date.now()}`,
        },
      ];
      this._refreshPreview();
    }
  }

  private _removeDiscount(lineItemId: string): void {
    this._lineItems = this._lineItems.map((li) => {
      if (li.id === lineItemId) {
        return {
          ...li,
          discount: null,
          // calculatedTotal will be updated by preview API
        };
      }
      return li;
    });
    this._refreshPreview();
  }

  /**
   * Get calculated total for a line item from the preview result.
   * Returns null if preview is not yet available (triggers loading state in UI).
   * Backend is the ONLY source of truth for all calculations.
   */
  private _getLineItemCalculatedTotal(lineItemId: string): number | null {
    if (!this._previewResult) return null;
    const preview = this._previewResult.lineItems.find(li => li.id === lineItemId);
    return preview?.shownTotal ?? null;
  }

  /**
   * Get discounted unit price from preview result.
   * Returns null if preview is not yet available (triggers loading state in UI).
   * Backend is the ONLY source of truth for all calculations.
   */
  private _getDiscountedUnitPriceFromPreview(lineItemId: string): number | null {
    if (!this._previewResult) return null;
    const preview = this._previewResult.lineItems.find(li => li.id === lineItemId);
    return preview?.shownDiscountedUnitPrice ?? null;
  }

  /** The unit price in the same terms as the subtotal. Taking tax off the order changes it. */
  private _getShownUnitPrice(lineItem: LineItemForEditDto): number {
    return this._previewResult?.lineItems.find((li) => li.id === lineItem.id)?.shownUnitPrice ?? lineItem.shownAmount;
  }

  private async _openAddCustomItemModal(): Promise<void> {
    if (!this.#modalManager || !this._invoice) return;

    const modal = this.#modalManager.open(this, MERCHELLO_ADD_CUSTOM_ITEM_MODAL, {
      data: {
        currencySymbol: this._invoice.currencySymbol,
        currencyCode: this._invoice.currencyCode,
        storeCurrencyCode: this._invoice.storeCurrencyCode,
        storeCurrencySymbol: this._invoice.storeCurrencySymbol,
        pricingExchangeRate: this._invoice.pricingExchangeRate,
        taxGroups: this._taxGroups,
        pricesIncludeTax: this._invoice.pricesIncludeTax,
        isTaxExempt: this._taxRemoved,
        shippingDestination: this._invoice.shippingCountryCode
          ? {
              countryCode: this._invoice.shippingCountryCode,
              regionCode: this._invoice.shippingRegion ?? undefined,
            }
          : null,
      },
    });

    const result = await modal.onSubmit().catch(() => undefined);
    if (result?.item) {
      this._customItems = [
        ...this._customItems,
        {
          ...result.item,
          tempId: `custom-${Date.now()}`,
          warehouseId: result.item.warehouseId,
          warehouseName: result.item.warehouseName,
          shippingOptionId: result.item.shippingOptionId,
          shippingOptionName: result.item.shippingOptionName,
        },
      ];
      this._refreshPreview();
    }
  }

  private _removeCustomItem(tempId: string): void {
    this._customItems = this._customItems.filter((item) => item.tempId !== tempId);
    this._refreshPreview();
  }

  private async _openProductPickerModal(): Promise<void> {
    if (!this.#modalManager || !this._invoice) return;

    // Get existing product IDs to exclude from picker
    const existingProductIds = this._lineItems
      .filter((li) => li.productId && !li.isRemoved)
      .map((li) => li.productId!);

    // Also exclude pending products
    const pendingProductIds = this._pendingProducts.map((p) => p.productId);
    const storeCode = this._invoice.storeCurrencyCode ?? getCurrencyCode();
    const pricingNote = this._isMultiCurrency()
      ? localizeTerm(
          this,
          "merchelloOrders_catalogueMultiCurrencyPricingNote",
          "Catalogue prices are shown in %0% and will be converted to %1% at the locked order rate.",
          storeCode,
          this._invoice.currencyCode,
        )
      : undefined;

    const modal = this.#modalManager.open(this, MERCHELLO_PRODUCT_PICKER_MODAL, {
      data: {
        config: {
          // Catalog product prices are stored in store currency
          currencySymbol: this._invoice.storeCurrencySymbol ?? getCurrencySymbol(),
          currencyCode: storeCode,
          pricingNote,
          shippingAddress: this._invoice.shippingCountryCode
            ? {
                countryCode: this._invoice.shippingCountryCode,
                regionCode: this._invoice.shippingRegion ?? undefined,
              }
            : null,
          excludeProductIds: [...existingProductIds, ...pendingProductIds],
        },
      },
    });

    const result = await modal.onSubmit().catch(() => undefined);
    if (result?.selections?.length) {
      const emptyGuid = "00000000-0000-0000-0000-000000000000";
      const newProducts: PendingProduct[] = result.selections.map((selection) => ({
        tempId: `product-${Date.now()}-${selection.productId}`,
        productId: selection.productId,
        productRootId: selection.productRootId,
        name: selection.name,
        sku: selection.sku,
        price: selection.price,
        quantity: 1,
        quantityInput: "1",
        imageUrl: selection.imageUrl,
        warehouseId: selection.warehouseId || emptyGuid,
        warehouseName:
          selection.warehouseName ||
          (selection.isDigitalProduct
            ? localizeTerm(this, "merchelloOrders_digitalDelivery", "Digital delivery")
            : localizeTerm(this, "merchelloOrders_defaultWarehouse", "Default warehouse")),
        shippingOptionId: selection.shippingOptionId || emptyGuid,
        shippingOptionName:
          selection.shippingOptionName ||
          (selection.isDigitalProduct
            ? localizeTerm(this, "merchelloOrders_digitalDelivery", "Digital delivery")
            : localizeTerm(this, "merchelloOrders_standard", "Standard")),
        isDigitalProduct: selection.isDigitalProduct,
        addons: selection.selectedAddons ?? [],
      }));

      this._pendingProducts = [...this._pendingProducts, ...newProducts];
      this._refreshPreview();
    }
  }

  private _removePendingProduct(tempId: string): void {
    this._pendingProducts = this._pendingProducts.filter((p) => p.tempId !== tempId);
    this._refreshPreview();
  }

  private _handlePendingProductQuantityInput(tempId: string, rawValue: string): void {
    const parsed = parseInt(rawValue, 10);
    this._pendingProducts = this._pendingProducts.map((p) =>
      p.tempId === tempId
        ? { ...p, quantityInput: rawValue, quantity: Number.isFinite(parsed) && parsed >= 1 ? parsed : p.quantity }
        : p
    );
    if (Number.isFinite(parsed) && parsed >= 1) {
      this._refreshPreview();
    }
  }

  private _handlePendingProductQuantityBlur(tempId: string): void {
    let changed = false;
    this._pendingProducts = this._pendingProducts.map((p) => {
      if (p.tempId !== tempId) return p;
      const parsed = parseInt(p.quantityInput, 10);
      const clamped = Number.isFinite(parsed) && parsed >= 1 ? parsed : 1;
      if (clamped !== p.quantity || p.quantityInput !== clamped.toString()) {
        changed = true;
      }
      return { ...p, quantity: clamped, quantityInput: clamped.toString() };
    });
    if (changed) {
      this._refreshPreview();
    }
  }

  private _removePendingOrderDiscount(tempId: string): void {
    this._pendingOrderDiscounts = this._pendingOrderDiscounts.filter((d) => d.tempId !== tempId);
    this._refreshPreview();
  }

  private _removePendingOrderDiscountCode(tempId: string): void {
    this._pendingOrderDiscountCodes = this._pendingOrderDiscountCodes.filter((d) => d.tempId !== tempId);
    this._refreshPreview();
  }

  private _isLineItemDiscountModified(li: EditableLineItem): boolean {
    if (!li.hadOriginalDiscount) {
      return li.discount !== null;
    }
    if (li.discount === null) {
      return false;
    }
    if (li.discounts.length === 0) {
      return true;
    }
    const original = li.discounts[0];
    return (
      li.discount.type !== original.type ||
      li.discount.value !== original.value ||
      (li.discount.displayName ?? "").trim() !== (original.name ?? "").trim() ||
      (li.discount.reason ?? "").trim() !== (original.reason ?? "").trim() ||
      li.discount.isVisibleToCustomer !== original.isVisibleToCustomer
    );
  }

  private _hasChanges(): boolean {
    if (!this._invoice) return false;

    // Check for removed items
    if (this._lineItems.some((li) => li.isRemoved)) return true;

    // Check for quantity changes
    if (this._lineItems.some((li) => li.newQuantity !== li.quantity)) return true;

    // Check for new or modified discounts
    if (this._lineItems.some((li) => this._isLineItemDiscountModified(li))) return true;

    // Check for removed discounts (item had one but now doesn't)
    if (this._lineItems.some((li) => li.hadOriginalDiscount && li.discount === null)) return true;

    // Check for custom items
    if (this._customItems.length > 0) return true;

    // Check for pending products
    if (this._pendingProducts.length > 0) return true;

    // Check for shipping changes per order
    if (this._orders.some((o) => o.newShippingCost !== o.shippingCost)) return true;

    // Check for tax exemption toggle
    if (this._taxRemoved !== (this._invoice.isTaxExempt === true)) return true;

    // Check for removed order-level discounts
    if (this._removedOrderDiscounts.size > 0) return true;

    // Check for pending order discounts
    if (this._pendingOrderDiscounts.length > 0) return true;

    // Check for pending order discount codes
    if (this._pendingOrderDiscountCodes.length > 0) return true;

    return false;
  }

  // ============================================
  // Preview API - Single Source of Truth
  // ============================================

  /**
   * Build the request object for preview/edit operations
   */
  private _buildPreviewRequest(): EditInvoiceDto {
    // Build line item updates (only send quantity/discount changes, preserving untouched existing discounts)
    const lineItemUpdates: EditLineItemDto[] = this._lineItems
      .filter((li) => {
        if (li.isRemoved) return false;
        const discountModified = this._isLineItemDiscountModified(li);
        const discountRemoved = li.hadOriginalDiscount && li.discount === null;
        return li.newQuantity !== li.quantity || discountModified || discountRemoved;
      })
      .map((li): EditLineItemDto => {
        const discountModified = this._isLineItemDiscountModified(li);
        const discountRemoved = li.hadOriginalDiscount && li.discount === null;
        return {
          id: li.id,
          quantity: li.newQuantity !== li.quantity ? li.newQuantity : null,
          shouldReturnToStock: li.returnToStock,
          discount: discountModified ? li.discount : null,
          shouldRemoveDiscount: discountRemoved,
        };
      });

    // Build removed items with return-to-stock flag
    const removedLineItems: RemoveLineItemDto[] = this._lineItems
      .filter((li) => li.isRemoved)
      .map((li): RemoveLineItemDto => ({
        id: li.id,
        shouldReturnToStock: li.returnToStock,
      }));

    // Build per-order shipping updates
    const orderShippingUpdates: OrderShippingUpdateDto[] = this._orders
      .filter((o) => o.newShippingCost !== o.shippingCost)
      .map((o): OrderShippingUpdateDto => ({
        orderId: o.id,
        shippingCost: o.newShippingCost,
      }));

    return {
      lineItems: lineItemUpdates,
      removedLineItems: removedLineItems,
      removedOrderDiscounts: Array.from(this._removedOrderDiscounts),
      customItems: this._customItems.map((item) => ({
        name: item.name,
        sku: item.sku,
        price: item.price,
        cost: item.cost,
        quantity: item.quantity,
        taxGroupId: item.taxGroupId,
        isPhysicalProduct: item.isPhysicalProduct,
        addons: (item.addons ?? []).map((addon) => ({
          key: addon.key,
          value: addon.value,
          priceAdjustment: addon.priceAdjustment,
          costAdjustment: addon.costAdjustment,
          skuSuffix: addon.skuSuffix,
        })),
        warehouseId: item.warehouseId ?? null,
        shippingOptionId: item.shippingOptionId ?? null,
      })),
      productsToAdd: this._pendingProducts.map((product) => ({
        productId: product.productId,
        quantity: product.quantity,
        warehouseId: product.warehouseId,
        shippingOptionId: product.shippingOptionId,
        addons: product.addons.map((addon) => ({
          optionId: addon.optionId,
          optionValueId: addon.valueId,
          name: `${addon.optionName}: ${addon.valueName}`,
          priceAdjustment: addon.priceAdjustment,
          costAdjustment: addon.costAdjustment ?? 0,
          skuSuffix: addon.skuSuffix,
          weightKg: addon.weightKg ?? undefined,
          lengthCm: addon.lengthCm ?? undefined,
          widthCm: addon.widthCm ?? undefined,
          heightCm: addon.heightCm ?? undefined,
        })),
      })),
      orderDiscounts: this._pendingOrderDiscounts.map((d) => ({
        displayName: d.displayName,
        type: d.type,
        value: d.value,
        reason: d.reason,
        isVisibleToCustomer: d.isVisibleToCustomer,
      })),
      orderDiscountCodes: this._pendingOrderDiscountCodes.map((d) => d.code),
      orderShippingUpdates: orderShippingUpdates,
      editReason: this._editReason || null,
      shouldRemoveTax: this._taxRemoved,
    };
  }

  /**
   * Refresh the preview from the backend (debounced).
   * This is the ONLY place calculations happen - single source of truth.
   */
  private _refreshPreview(immediate: boolean = false): void {
    if (!this._invoice) return;

    // Capture invoice ID before timeout to avoid race condition
    const invoiceId = this._invoice.id;
    const requestId = ++this._previewRequestId;

    // Clear existing debounce timer
    if (this._previewDebounceTimer) {
      clearTimeout(this._previewDebounceTimer);
      this._previewDebounceTimer = undefined;
    }
    this._previewPending = false;

    const executePreview = async () => {
      if (!this.isConnected || requestId !== this._previewRequestId) return;
      this._previewPending = false;
      this._previewLoading = true;
      this._previewError = null;

      const request = this._buildPreviewRequest();
      const { data, error } = await MerchelloApi.previewInvoiceEdit(invoiceId, request);

      if (!this.isConnected || requestId !== this._previewRequestId) return;

      this._previewLoading = false;

      if (error) {
        this._previewResult = null;
        this._previewError =
          error.message ||
          localizeTerm(
            this,
            "merchelloOrders_couldNotCalculateTotals",
            "Could not calculate totals. Please review your changes or retry.",
          );
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloOrders_previewFailed", "Preview Failed"),
            message: this._previewError,
          },
        });
        return;
      }

      if (data) {
        this._previewError = null;
        this._previewResult = data;
        // Update line item calculated totals from preview
        this._updateLineItemTotalsFromPreview(data);
      }
    };

    if (immediate) {
      this._previewPending = false;
      void executePreview();
    } else {
      // Debounce API calls (300ms delay)
      this._previewPending = true;
      this._previewDebounceTimer = setTimeout(() => {
        this._previewDebounceTimer = undefined;
        void executePreview();
      }, 300);
    }
  }

  /**
   * Update line item calculated totals from preview result
   */
  private _updateLineItemTotalsFromPreview(preview: PreviewEditResultDto): void {
    const isInitialPreview = !this._hasChanges();
    for (const lineItemPreview of preview.lineItems) {
      const lineItem = this._lineItems.find((li) => li.id === lineItemPreview.id);
      if (lineItem) {
        lineItem.calculatedTotal = lineItemPreview.shownTotal;
        if (isInitialPreview) {
          lineItem.originalCalculatedTotal = lineItemPreview.shownTotal;
        }
      }
    }
    // Trigger re-render
    this._lineItems = [...this._lineItems];
  }

  // Getters for calculated values - use preview result or fall back to original invoice values
  private get _subtotalBeforeDiscounts(): number {
    return this._previewResult?.shownSubTotal ?? this._invoice?.shownSubTotal ?? 0;
  }

  private get _discountTotal(): number {
    return this._previewResult?.shownDiscountTotal ?? this._invoice?.shownDiscountTotal ?? 0;
  }

  private get _adjustedSubtotal(): number {
    return this._previewResult?.shownAdjustedSubTotal ?? this._invoice?.shownAdjustedSubTotal ?? 0;
  }

  // Note: Shipping is displayed per-order inline, not as a total summary line
  // If needed, use: this._previewResult?.shippingTotal ?? this._invoice?.shippingTotal ?? 0

  private get _newTax(): number {
    return this._previewResult?.tax ?? this._invoice?.tax ?? 0;
  }

  private get _taxLabel(): string {
    return (this._previewResult?.pricesIncludeTax ?? this._invoice?.pricesIncludeTax)
      ? localizeTerm(this, "merchelloOrders_taxIncluded", "Tax (included)")
      : localizeTerm(this, "merchelloCommon_tax", "Tax");
  }

  private get _newTotal(): number {
    return this._previewResult?.total ?? this._invoice?.total ?? 0;
  }

  private _hasLineBelowMinQty(): boolean {
    return this._lineItems.some((li) => {
      if (li.isRemoved || li.canEdit === false) return false;
      const shippedQty = li.shippedQuantity ?? 0;
      if (shippedQty <= 0) return false;
      const minQty = Math.max(1, li.minQuantity ?? 1);
      const raw = li.quantityInput.trim();
      if (!raw) return true;
      const parsed = parseInt(raw, 10);
      return !Number.isFinite(parsed) || parsed < minQty;
    });
  }

  private async _handleSave(): Promise<void> {
    if (
      this._isSaving ||
      !this._invoice ||
      !this._hasChanges() ||
      this._previewLoading ||
      this._previewPending ||
      this._hasLineBelowMinQty()
    ) {
      return;
    }

    if (this._previewDebounceTimer) {
      clearTimeout(this._previewDebounceTimer);
      this._previewDebounceTimer = undefined;
    }
    this._previewPending = false;
    this._previewRequestId++;
    this._previewLoading = false;

    this._isSaving = true;
    this._errorMessage = null;

    // Reuse the same request builder used for preview
    const request = this._buildPreviewRequest();
    const { data, error } = await MerchelloApi.editInvoice(this._invoice.id, request);

    if (!this.isConnected) return;

    this._isSaving = false;

    if (error) {
      this._errorMessage = error.message;
      return;
    }

    if (data?.isSuccessful) {
      // Show any warnings about stock issues etc.
      if (data.warnings && data.warnings.length > 0) {
        for (const warning of data.warnings) {
          this.#notificationContext?.peek("warning", {
            data: {
              headline: localizeTerm(this, "merchelloOrders_stockWarning", "Stock Warning"),
              message: warning,
            },
          });
        }
      }

      // Show success notification
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloOrders_orderUpdated", "Order Updated"),
          message: localizeTerm(this, "merchelloOrders_orderUpdatedMessage", "The order has been successfully updated."),
        },
      });

      this.value = { isSaved: true };
      this.#isClosing = true;
      this.modalContext?.submit();
    } else {
      this._errorMessage =
        data?.errorMessage ?? localizeTerm(this, "merchelloCommon_failedToSave", "Failed to save changes");
    }
  }

  private async _handleCancel(): Promise<void> {
    // While it saves there is nothing to discard, and staff still have to see the answer
    if (this.#isAskingToDiscard || this._isSaving) return;
    if (this._hasChanges() && this.#modalManager) {
      this.#isAskingToDiscard = true;
      const confirmModal = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
        data: {
          headline: localizeTerm(this, "merchelloOrders_discardChangesHeadline", "Discard Changes"),
          content: localizeTerm(this, "merchelloOrders_discardChangesConfirm", "Discard your unsaved order changes?"),
          confirmLabel: localizeTerm(this, "merchelloOrders_discard", "Discard"),
          color: "danger",
        },
      });
      try {
        await confirmModal.onSubmit();
      } catch {
        return; // Keep editing
      } finally {
        this.#isAskingToDiscard = false;
      }
      if (!this.isConnected) return;
    }
    this.#isClosing = true;
    this.modalContext?.reject();
  }

  private _renderLoading() {
    return html`
      <div class="loading">
        <uui-loader></uui-loader>
        <span>${localizeTerm(this, "merchelloOrders_loadingOrder", "Loading order...")}</span>
      </div>
    `;
  }

  private _renderError() {
    const retryLabel = localizeTerm(this, "merchelloCommon_retry", "Retry");
    return html`
      <div class="error-state">
        <uui-icon name="icon-alert"></uui-icon>
        <span>${this._errorMessage}</span>
        <uui-button look="secondary" label=${retryLabel} @click=${this._loadInvoice}>${retryLabel}</uui-button>
      </div>
    `;
  }

  private _renderCannotEdit() {
    return html`
      <div class="cannot-edit">
        <uui-icon name="icon-lock"></uui-icon>
        <h3>${localizeTerm(this, "merchelloOrders_cannotEditOrderHeadline", "Cannot Edit This Order")}</h3>
        <p>
          ${this._invoice?.cannotEditReason ??
          localizeTerm(this, "merchelloOrders_cannotEditOrderDefault", "This order cannot be edited.")}
        </p>
      </div>
    `;
  }

  private _isMultiCurrency(): boolean {
    if (!this._invoice?.storeCurrencyCode || !this._invoice.currencyCode) {
      return false;
    }
    return this._invoice.currencyCode.toUpperCase() !== this._invoice.storeCurrencyCode.toUpperCase();
  }

  private _formatInvoiceAmount(amount: number): string {
    const code = this._invoice?.currencyCode ?? getCurrencyCode();
    const symbol = this._invoice?.currencySymbol ?? getCurrencySymbol();
    return formatCurrency(amount, code, symbol);
  }

  private _convertCatalogPriceToInvoice(storeAmount: number): number | null {
    const rate = this._invoice?.pricingExchangeRate;
    if (!this._isMultiCurrency() || !rate || rate <= 0) {
      return null;
    }
    const decimals = getCurrencyDecimalPlaces(this._invoice?.currencyCode);
    const factor = Math.pow(10, decimals);
    return Math.round((storeAmount / rate) * factor) / factor;
  }

  private _renderLineItem(lineItem: EditableLineItem) {
    if (lineItem.isRemoved) return nothing;

    // A discount that was already on the line follows the edit, unless staff typed another one
    const storedDiscount =
      lineItem.discount !== null && lineItem.discounts.length > 0 && !this._isLineItemDiscountModified(lineItem)
        ? this._getDiscountDisplay(lineItem.discounts[0])
        : null;
    const isDiscountRemovedOnSave = storedDiscount?.state === "removed";
    const hasDiscount = lineItem.discount !== null && !isDiscountRemovedOnSave;

    // Get backend-provided validation flags from preview result & line item DTO
    const previewLineItem = this._previewResult?.lineItems.find(li => li.id === lineItem.id);
    const hasInsufficientStock = previewLineItem?.hasInsufficientStock ?? false;
    const isLineEditable = lineItem.canEdit !== false;
    const canRemoveLine = isLineEditable && lineItem.canRemove !== false;
    const canModifyDiscount = isLineEditable && lineItem.canEditDiscount !== false && (previewLineItem?.canAddDiscount ?? true);
    const shippedQty = lineItem.shippedQuantity ?? 0;
    const minQty = Math.max(1, lineItem.minQuantity ?? 1);
    const parsedQtyInput = parseInt(lineItem.quantityInput, 10);
    const isBelowMinQty =
      isLineEditable &&
      shippedQty > 0 &&
      lineItem.quantityInput.trim().length > 0 &&
      (!Number.isFinite(parsedQtyInput) || parsedQtyInput < minQty);

    // Check if quantity was decreased (for return to stock option)
    const qtyDecreased = lineItem.newQuantity < lineItem.quantity;

    // Get child add-on line items from the DTO
    const childAddons = lineItem.childLineItems ?? [];

    const discountTriggerLabel = hasDiscount
      ? localizeTerm(this, "merchelloOrders_editDiscountHeadline", "Edit discount")
      : localizeTerm(this, "merchelloOrders_addDiscount", "Add discount");
    const discountLockedReason = localizeTerm(
      this,
      "merchelloOrders_shippedDiscountLockedTooltip",
      "Discounts cannot be modified once units have shipped",
    );
    const removeDiscountLabel = localizeTerm(this, "merchelloOrders_removeDiscount", "Remove discount");
    const removeItemLabel = localizeTerm(this, "merchelloOrders_removeItem", "Remove item");
    const returnToStockLabel = localizeTerm(this, "merchelloOrders_returnToStock", "Return to stock");
    const lockedTooltip = lineItem.lineItemType === "GiftCard"
      ? localizeTerm(this, "merchelloOrders_giftCardLockedTooltip", "Gift cards cannot be changed here")
      : !isLineEditable
      ? localizeTerm(
          this,
          "merchelloOrders_orderLockedItemTooltip",
          "This order is already fulfilled and locked",
        )
      : localizeTerm(
          this,
          "merchelloOrders_shippedItemCannotBeRemovedTooltip",
          "Shipped units cannot be removed",
        );

    return html`
      <div class="line-item ${hasInsufficientStock ? 'has-error' : ''} ${childAddons.length > 0 ? 'has-addons' : ''}">
        <div class="line-item-product">
          <merchello-line-item-identity
            .mediaKey=${lineItem.imageUrl ?? null}
            name=${lineItem.productRootName || lineItem.name || ""}
            .selectedOptions=${lineItem.selectedOptions ?? []}
            sku=${lineItem.sku || ""}
            size="medium">
          </merchello-line-item-identity>
          ${shippedQty > 0 ? html`
            <div class="shipped-qty-badge">
              <uui-icon name="icon-truck"></uui-icon>
              ${localizeTerm(this, "merchelloOrders_shippedQuantityBadge", "%0% shipped", shippedQty)}
            </div>
          ` : nothing}
          ${lineItem.isStockTracked && lineItem.availableStock !== null ? html`
            <div class="stock-info ${hasInsufficientStock ? 'error' : ''}">
              ${hasInsufficientStock
                ? html`<uui-icon name="icon-alert"></uui-icon>
                    ${localizeTerm(this, "merchelloOrders_onlyAvailableStock", "Only %0% available", lineItem.availableStock)}`
                : html`${localizeTerm(this, "merchelloOrders_inStockCount", "%0% in stock", lineItem.availableStock)}`}
            </div>
          ` : nothing}
        </div>

        <div class="line-item-price">
          <div class="price-display">
            ${hasDiscount ? (() => {
              const discountedPrice = this._getDiscountedUnitPriceFromPreview(lineItem.id);
              return discountedPrice !== null
                ? html`
                    <span class="original-price">${this._formatInvoiceAmount(this._getShownUnitPrice(lineItem))}</span>
                    <span class="discounted-price">${this._formatInvoiceAmount(discountedPrice)}</span>
                  `
                : html`
                    <span class="original-price">${this._formatInvoiceAmount(this._getShownUnitPrice(lineItem))}</span>
                    <span class="discounted-price calculating">...</span>
                  `;
            })() : html`
              <span class="price">${this._formatInvoiceAmount(this._getShownUnitPrice(lineItem))}</span>
            `}
            ${canModifyDiscount
              ? html`
                  <button
                    type="button"
                    class="discount-trigger ${hasDiscount ? "active" : ""}"
                    @click=${() => this._openLineItemDiscountModal(lineItem.id)}
                    title=${discountTriggerLabel}
                    aria-label=${discountTriggerLabel}
                  >
                    <uui-icon name="${hasDiscount ? "icon-sale" : "icon-add"}"></uui-icon>
                  </button>
                `
              : isLineEditable && shippedQty > 0
                ? html`
                    <button
                      type="button"
                      class="discount-trigger disabled"
                      disabled
                      title=${discountLockedReason}
                      aria-label=${discountLockedReason}
                    >
                      <uui-icon name="${hasDiscount ? "icon-sale" : "icon-add"}"></uui-icon>
                    </button>
                  `
                : nothing}
          </div>
          ${hasDiscount ? html`
            <div class="discount-text">
              <span>
                ${localizeTerm(
                  this,
                  "merchelloOrders_discountOff",
                  "-%0% off",
                  lineItem.discount!.type === DiscountValueType.Percentage
                    ? `${lineItem.discount!.value}%`
                    : storedDiscount
                      ? this._formatDiscountDisplay(storedDiscount, () => this._formatInvoiceAmount(storedDiscount.value))
                      : this._formatInvoiceAmount(lineItem.discount!.value),
                )}
              </span>
              ${canModifyDiscount
                ? html`
                    <button
                      type="button"
                      class="remove-discount-btn"
                      @click=${() => this._removeDiscount(lineItem.id)}
                      title=${removeDiscountLabel}
                      aria-label=${removeDiscountLabel}
                    >
                      <uui-icon name="icon-remove"></uui-icon>
                    </button>
                  `
                : nothing}
            </div>
          ` : nothing}
          ${isDiscountRemovedOnSave ? html`
            <div class="discount-text">
              <span class="removed-label">${lineItem.discounts[0].name}: ${this._discountRemovedOnSaveLabel}</span>
            </div>
          ` : nothing}
        </div>

        <div class="line-item-quantity">
          <uui-input
            type="number"
            label=${localizeTerm(this, "merchelloCommon_quantity", "Quantity")}
            .value=${lineItem.quantityInput}
            ?disabled=${!isLineEditable}
            @input=${(e: Event) =>
              this._handleQuantityInput(lineItem.id, (e.target as HTMLInputElement).value)}
            @blur=${() => this._handleQuantityBlur(lineItem.id)}
            min=${String(minQty)}
          ></uui-input>
          ${isBelowMinQty
            ? html`
                <div class="min-qty-helper" role="alert">
                  ${localizeTerm(
                    this,
                    "merchelloOrders_minShippedQuantityHelper",
                    "Min %0% (shipped)",
                    minQty,
                  )}
                </div>
              `
            : nothing}
        </div>

        <div class="line-item-total">
          ${(() => {
            const calculatedTotal = this._getLineItemCalculatedTotal(lineItem.id);
            return calculatedTotal !== null
              ? html`${this._formatInvoiceAmount(calculatedTotal)}`
              : html`<span class="calculating">...</span>`;
          })()}
        </div>

        <div class="line-item-actions">
          ${canRemoveLine
            ? html`
                <uui-button
                  look="secondary"
                  compact
                  label=${removeItemLabel}
                  @click=${() => this._removeLineItem(lineItem.id)}
                  title=${removeItemLabel}
                >
                  <uui-icon name="icon-delete"></uui-icon>
                </uui-button>
              `
            : html`
                <span class="locked-item-icon" title=${lockedTooltip} aria-label=${lockedTooltip}>
                  <uui-icon name="icon-lock"></uui-icon>
                </span>
              `}
        </div>
      </div>
      ${qtyDecreased && lineItem.productId && lineItem.isStockTracked ? html`
        <div class="return-to-stock-row">
          <uui-checkbox
            label=${returnToStockLabel}
            .checked=${lineItem.returnToStock}
            @change=${() => this._toggleReturnToStock(lineItem.id)}
          >
            ${localizeTerm(
              this,
              "merchelloOrders_returnQtyToStock",
              "Return %0% to stock",
              lineItem.quantity - lineItem.newQuantity,
            )}
          </uui-checkbox>
        </div>
      ` : nothing}
      ${childAddons.map((addon) => this._renderAddonLineItem(addon, lineItem.newQuantity))}
    `;
  }

  private _renderAddonLineItem(addon: LineItemForEditDto, parentQuantity: number) {
    // Get calculated total from preview (backend is source of truth)
    const addonTotal = this._getLineItemCalculatedTotal(addon.id);

    return html`
      <div class="line-item child-item addon-item">
        <div class="line-item-product">
          <div class="addon-indicator">
            <span class="addon-connector"></span>
            <span class="addon-badge">${localizeTerm(this, "merchelloOrders_addon", "Add-on")}</span>
          </div>
          <div class="line-item-details">
            <div class="line-item-name">${addon.name}</div>
            ${addon.sku ? html`<div class="line-item-sku">${addon.sku}</div>` : nothing}
          </div>
        </div>

        <div class="line-item-price">
          <span class="addon-price">+${this._formatInvoiceAmount(this._getShownUnitPrice(addon))}</span>
        </div>

        <div class="line-item-quantity addon-quantity">
          ${parentQuantity}
        </div>

        <div class="line-item-total">
          ${addonTotal !== null
            ? html`+${this._formatInvoiceAmount(addonTotal)}`
            : html`<span class="calculating">...</span>`}
        </div>

        <div class="line-item-actions">
          <!-- Add-ons follow parent - no direct actions -->
        </div>
      </div>
    `;
  }

  private _renderRemovedItem(lineItem: EditableLineItem) {
    const originalTotal = lineItem.originalCalculatedTotal;
    const returnToStockLabel = localizeTerm(this, "merchelloOrders_returnToStock", "Return to stock");
    const undoLabel = localizeTerm(this, "merchelloOrders_undo", "Undo");

    return html`
      <div class="removed-item">
        <div class="removed-item-info">
          <span class="removed-item-name">${getProductDisplayName(lineItem.productRootName, lineItem.name)}</span>
          <span class="removed-item-qty">× ${lineItem.quantity}</span>
          <span class="removed-item-price">${this._formatInvoiceAmount(originalTotal)}</span>
        </div>
        <div class="removed-item-options">
          ${lineItem.productId && lineItem.isStockTracked ? html`
            <uui-checkbox
              label=${returnToStockLabel}
              .checked=${lineItem.returnToStock}
              @change=${() => this._toggleReturnToStock(lineItem.id)}
            >
              ${returnToStockLabel}
            </uui-checkbox>
          ` : nothing}
          <uui-button look="secondary" compact label=${undoLabel} @click=${() => this._restoreLineItem(lineItem.id)}>
            ${undoLabel}
          </uui-button>
        </div>
      </div>
    `;
  }

  private _getDiscountDisplay(discount: DiscountLineItemDto): DiscountDisplay {
    return getDiscountDisplay({
      discount,
      preview: this._previewResult,
      isCalculating: this._previewPending || this._previewLoading,
      hasFailed: this._previewError !== null,
    });
  }

  private _formatDiscountDisplay(display: DiscountDisplay, format: () => string): string {
    if (display.state === "calculating") return "...";
    return display.state === "known" ? format() : "–";
  }

  private _renderExistingOrderDiscount(discount: DiscountLineItemDto, discountFallback: string, removeDiscountLabel: string) {
    const display = this._getDiscountDisplay(discount);
    const isRemoved = display.state === "removed";
    const isPercentage = discount.type === DiscountValueType.Percentage;

    return html`
      <div class="order-discount-row ${isRemoved ? "removed" : ""}">
        <div class="discount-info">
          <span class="discount-name">${discount.name || discount.reason || discountFallback}</span>
          ${isRemoved
            ? html`<span class="removed-label">${this._discountRemovedOnSaveLabel}</span>`
            : html`
                <span class="discount-value">
                  ${isPercentage
                    ? `${discount.value}%`
                    : this._formatDiscountDisplay(display, () => this._formatInvoiceAmount(display.value))}
                </span>
              `}
        </div>
        ${isRemoved
          ? nothing
          : html`
              <div class="discount-amount-cell">
                <span class="discount-amount">
                  ${this._formatDiscountDisplay(display, () => `-${this._formatInvoiceAmount(display.amount)}`)}
                </span>
                <uui-button
                  compact
                  look="secondary"
                  color="danger"
                  label=${removeDiscountLabel}
                  @click=${() => this._removeOrderDiscount(discount.id)}
                  title=${removeDiscountLabel}
                >
                  <uui-icon name="icon-delete"></uui-icon>
                </uui-button>
              </div>
            `}
      </div>
    `;
  }

  private get _discountRemovedOnSaveLabel(): string {
    return localizeTerm(this, "merchelloOrders_discountRemovedOnSave", "Removed when you save");
  }

  private _renderOrderDiscounts() {
    if (!this._invoice) return nothing;

    // Filter active and removed discounts so removed ones can be undone
    const activeDiscounts = this._invoice.orderDiscounts.filter(
      (d) => !this._removedOrderDiscounts.has(d.id)
    );
    const removedDiscounts = this._invoice.orderDiscounts.filter(
      (d) => this._removedOrderDiscounts.has(d.id)
    );

    const hasPendingDiscounts = this._pendingOrderDiscounts.length > 0 || this._pendingOrderDiscountCodes.length > 0;
    const hasActiveDiscounts = activeDiscounts.length > 0;
    const hasRemovedDiscounts = removedDiscounts.length > 0;

    if (!hasActiveDiscounts && !hasPendingDiscounts && !hasRemovedDiscounts) return nothing;

    const discountFallback = localizeTerm(this, "merchelloCommon_discount", "Discount");
    const removeDiscountLabel = localizeTerm(this, "merchelloOrders_removeDiscount", "Remove discount");
    const removeDiscountCodeLabel = localizeTerm(
      this,
      "merchelloOrders_removeDiscountCodeLabel",
      "Remove discount code",
    );

    return html`
      <div class="order-discounts-section">
        <h4>${localizeTerm(this, "merchelloOrders_orderDiscountsHeading", "Order Discounts")}</h4>
        ${activeDiscounts.map((discount) => this._renderExistingOrderDiscount(discount, discountFallback, removeDiscountLabel))}
        ${removedDiscounts.map(
          (discount) => html`
            <div class="order-discount-row removed">
              <div class="discount-info">
                <span class="discount-name">${discount.name || discount.reason || discountFallback}</span>
                <span class="removed-label">${localizeTerm(this, "merchelloOrders_removedLabel", "Removed")}</span>
              </div>
              <div class="discount-amount-cell">
                <uui-button
                  compact
                  look="secondary"
                  label=${localizeTerm(this, "merchelloOrders_undoRemoveDiscountLabel", "Undo remove discount")}
                  @click=${() => this._restoreOrderDiscount(discount.id)}
                >
                  ${localizeTerm(this, "merchelloOrders_undo", "Undo")}
                </uui-button>
              </div>
            </div>
          `
        )}
        ${this._pendingOrderDiscounts.map(
          (discount) => html`
            <div class="order-discount-row pending">
              <div class="discount-info">
                <span class="discount-name">
                  ${discount.displayName || discount.reason || localizeTerm(this, "merchelloOrders_newDiscount", "New Discount")}
                </span>
                <span class="discount-value">
                  ${discount.type === DiscountValueType.Percentage
                    ? `${discount.value}%`
                    : this._formatInvoiceAmount(discount.value)}
                </span>
                <span class="pending-badge">${localizeTerm(this, "merchelloOrders_newBadge", "New")}</span>
              </div>
              <div class="discount-amount-cell">
                <uui-button
                  compact
                  look="secondary"
                  color="danger"
                  label=${removeDiscountLabel}
                  @click=${() => this._removePendingOrderDiscount(discount.tempId)}
                  title=${removeDiscountLabel}
                >
                  <uui-icon name="icon-delete"></uui-icon>
                </uui-button>
              </div>
            </div>
          `
        )}
        ${this._pendingOrderDiscountCodes.map(
          (discount) => html`
            <div class="order-discount-row pending">
              <div class="discount-info">
                <span class="discount-name">
                  ${discount.name || localizeTerm(this, "merchelloOrders_discountCode", "Discount code")}
                </span>
                <span class="discount-value code">${discount.code}</span>
                <span class="pending-badge">${localizeTerm(this, "merchelloCommon_code", "Code")}</span>
              </div>
              <div class="discount-amount-cell">
                <uui-button
                  compact
                  look="secondary"
                  color="danger"
                  label=${removeDiscountCodeLabel}
                  @click=${() => this._removePendingOrderDiscountCode(discount.tempId)}
                  title=${removeDiscountCodeLabel}
                >
                  <uui-icon name="icon-delete"></uui-icon>
                </uui-button>
              </div>
            </div>
          `
        )}
      </div>
    `;
  }

  private _renderCustomItem(item: PendingCustomItem) {
    const taxGroup = item.taxGroupId
      ? this._taxGroups.find(tg => tg.id === item.taxGroupId)
      : null;
    const taxInfo = taxGroup
      ? `${taxGroup.name} (${taxGroup.taxPercentage}%)`
      : localizeTerm(this, "merchelloOrders_notTaxable", "Not taxable");
    const removeItemLabel = localizeTerm(this, "merchelloOrders_removeItem", "Remove item");

    return html`
      <div class="line-item custom-item">
        <div class="line-item-product">
          <div class="line-item-image">
            <div class="placeholder-image custom"><uui-icon name="icon-add"></uui-icon></div>
          </div>

          <div class="line-item-details">
            <div class="line-item-name">${item.name}</div>
            <div class="line-item-sku">
              ${item.sku ?? localizeTerm(this, "merchelloOrders_customItem", "Custom item")} · ${taxInfo}
            </div>
            ${item.isPhysicalProduct && item.warehouseName ? html`
              <div class="warehouse-info">
                <uui-icon name="icon-home"></uui-icon>
                ${item.warehouseName}
              </div>
              <div class="shipping-info">
                <uui-icon name="icon-truck"></uui-icon>
                ${item.shippingOptionName || localizeTerm(this, "merchelloOrders_noShipping", "No Shipping")}
              </div>
            ` : nothing}
          </div>
        </div>

        <div class="line-item-price">
          ${this._formatInvoiceAmount(item.price)}
        </div>

        <div class="line-item-quantity">
          ${item.quantity}
        </div>

        <div class="line-item-total">
          <!-- Pending items: total included in preview summary, no per-line calculation -->
          <span class="pending-total">${localizeTerm(this, "merchelloOrders_included", "Included")}</span>
        </div>

        <div class="line-item-actions">
          <uui-button
            look="secondary"
            compact
            label=${removeItemLabel}
            @click=${() => this._removeCustomItem(item.tempId)}
            title=${removeItemLabel}
          >
            <uui-icon name="icon-delete"></uui-icon>
          </uui-button>
        </div>
      </div>
      ${(item.addons ?? []).map((addon) =>
        this._renderPendingCustomItemAddon(addon, item.quantity))}
    `;
  }

  private _renderPendingCustomItemAddon(addon: CustomItemAddonDto, quantity: number) {
    return html`
      <div class="line-item child-item addon-item">
        <div class="line-item-product">
          <div class="addon-indicator">
            <span class="addon-connector"></span>
          </div>
          <div class="line-item-details">
            <div class="line-item-name">
              <span class="addon-badge">${localizeTerm(this, "merchelloOrders_addon", "Add-on")}</span>
              ${addon.key}: ${addon.value}
            </div>
          </div>
        </div>

        <div class="line-item-price">
          +${this._formatInvoiceAmount(addon.priceAdjustment)}
        </div>

        <div class="line-item-quantity">
          ${quantity}
        </div>

        <div class="line-item-total">
          <!-- Pending items: total included in preview summary -->
          <span class="pending-total">-</span>
        </div>

        <div class="line-item-actions">
          <!-- Add-ons follow parent quantity, no individual actions -->
        </div>
      </div>
    `;
  }

  private _renderPendingProduct(product: PendingProduct) {
    const storeCode = this._invoice?.storeCurrencyCode ?? getCurrencyCode();
    const storeSymbol = this._invoice?.storeCurrencySymbol ?? getCurrencySymbol();
    const convertedPrice = this._convertCatalogPriceToInvoice(product.price);
    const removeProductLabel = localizeTerm(this, "merchelloOrders_removeProduct", "Remove product");

    return html`
      <div class="line-item pending-product">
        <div class="line-item-product">
          <merchello-line-item-identity
            .mediaKey=${product.imageUrl ?? null}
            name=${product.name || ""}
            sku=${product.sku || ""}
            size="medium">
          </merchello-line-item-identity>
          <div class="pending-product-info">
            <div class="warehouse-info">
              <uui-icon name="icon-home"></uui-icon>
              ${product.warehouseName || localizeTerm(this, "merchelloOrders_defaultWarehouse", "Default warehouse")}
            </div>
            <div class="shipping-info">
              <uui-icon name="icon-truck"></uui-icon>
              ${product.shippingOptionName || localizeTerm(this, "merchelloOrders_standard", "Standard")}
            </div>
          </div>
        </div>

        <div class="line-item-price">
          ${convertedPrice !== null
            ? html`
                <span>${this._formatInvoiceAmount(convertedPrice)}</span>
                <small class="store-currency-equivalent">${formatCurrency(product.price, storeCode, storeSymbol)}</small>
              `
            : formatCurrency(product.price, storeCode, storeSymbol)}
        </div>

        <div class="line-item-quantity">
          <uui-input
            type="number"
            label=${localizeTerm(this, "merchelloCommon_quantity", "Quantity")}
            .value=${product.quantityInput}
            @input=${(e: Event) =>
              this._handlePendingProductQuantityInput(product.tempId, (e.target as HTMLInputElement).value)}
            @blur=${() => this._handlePendingProductQuantityBlur(product.tempId)}
            min="1"
          ></uui-input>
        </div>

        <div class="line-item-total">
          <!-- Pending items: total included in preview summary, no per-line calculation -->
          <span class="pending-total">${localizeTerm(this, "merchelloOrders_included", "Included")}</span>
        </div>

        <div class="line-item-actions">
          <uui-button
            look="secondary"
            compact
            label=${removeProductLabel}
            @click=${() => this._removePendingProduct(product.tempId)}
            title=${removeProductLabel}
          >
            <uui-icon name="icon-delete"></uui-icon>
          </uui-button>
        </div>
      </div>
      ${product.addons.map((addon) => this._renderPendingAddon(addon, product.quantity))}
    `;
  }

  /** Render a pending add-on as a child row */
  private _renderPendingAddon(addon: SelectedAddon, quantity: number) {
    const storeCode = this._invoice?.storeCurrencyCode ?? getCurrencyCode();
    const storeSymbol = this._invoice?.storeCurrencySymbol ?? getCurrencySymbol();
    const convertedAdj = this._convertCatalogPriceToInvoice(addon.priceAdjustment);

    return html`
      <div class="line-item child-item addon-item">
        <div class="line-item-product">
          <div class="addon-indicator">
            <span class="addon-connector"></span>
          </div>
          <div class="line-item-details">
            <div class="line-item-name">
              <span class="addon-badge">${localizeTerm(this, "merchelloOrders_addon", "Add-on")}</span>
              ${addon.optionName}: ${addon.valueName}
            </div>
          </div>
        </div>

        <div class="line-item-price">
          +${convertedAdj !== null
            ? this._formatInvoiceAmount(convertedAdj)
            : formatCurrency(addon.priceAdjustment, storeCode, storeSymbol)}
        </div>

        <div class="line-item-quantity">
          ${quantity}
        </div>

        <div class="line-item-total">
          <!-- Pending items: total included in preview summary -->
          <span class="pending-total">—</span>
        </div>

        <div class="line-item-actions">
          <!-- Add-ons follow parent quantity, no individual actions -->
        </div>
      </div>
    `;
  }

  override render() {
    const editOrderHeadline = localizeTerm(this, "merchelloOrders_editOrder", "Edit Order");
    const closeLabel = localizeTerm(this, "merchelloCommon_close", "Close");
    if (this._isLoading) {
      return html`
        <umb-body-layout headline=${editOrderHeadline}>
          ${this._renderLoading()}
          <div slot="actions">
            <uui-button look="secondary" label=${closeLabel} @click=${this._handleCancel}>${closeLabel}</uui-button>
          </div>
        </umb-body-layout>
      `;
    }

    if (this._errorMessage && !this._invoice) {
      return html`
        <umb-body-layout headline=${editOrderHeadline}>
          ${this._renderError()}
          <div slot="actions">
            <uui-button look="secondary" label=${closeLabel} @click=${this._handleCancel}>${closeLabel}</uui-button>
          </div>
        </umb-body-layout>
      `;
    }

    if (!this._invoice?.canEdit) {
      return html`
        <umb-body-layout headline=${editOrderHeadline}>
          ${this._renderCannotEdit()}
          <div slot="actions">
            <uui-button look="secondary" label=${closeLabel} @click=${this._handleCancel}>${closeLabel}</uui-button>
          </div>
        </umb-body-layout>
      `;
    }

    const currencySymbol = this._invoice.currencySymbol;
    const currencyCode = this._invoice.currencyCode;
    // Use backend-calculated preview values (single source of truth)
    const subtotalBeforeDiscounts = this._subtotalBeforeDiscounts;
    const discountTotal = this._discountTotal;
    const adjustedSubtotal = this._adjustedSubtotal;
    // Note: shippingTotal available via this._shippingTotal if needed for total display
    const newTax = this._newTax;
    const newTotal = this._newTotal;
    const hasChanges = this._hasChanges();
    const removedItems = this._lineItems.filter((li) => li.isRemoved);
    const hasDiscounts = discountTotal > 0;
    const previewWarnings = this._previewResult?.warnings ?? [];
    const hasInsufficientStock = this._previewResult?.lineItems.some((li) => li.hasInsufficientStock) ?? false;
    const existingOrdersShippingTotal = this._orders.reduce((sum, o) => sum + o.newShippingCost, 0);
    const previewShippingTotal = this._previewResult?.shippingTotal ?? existingOrdersShippingTotal;
    const newItemsShipping = Math.max(0, Math.round((previewShippingTotal - existingOrdersShippingTotal) * 1000) / 1000);
    const shownShippingTotal = this._previewResult?.shownShippingTotal ?? this._invoice.shownShippingTotal;
    // The shipping prices are edited as they are stored; this row holds the tax that is not in them, or counted twice
    const shippingTax =
      Math.round((shownShippingTotal - existingOrdersShippingTotal - newItemsShipping) * 1000) / 1000;
    const paymentFee = this._previewResult?.shownPaymentFee ?? this._invoice.shownPaymentFee;
    const adjustments = this._previewResult?.adjustmentsAfterTax ?? this._invoice.adjustmentsAfterTax;
    const amountPaid = this._previewResult?.amountPaid ?? this._invoice.amountPaid ?? 0;
    const projectedBalanceDue = this._previewResult?.balanceDue ?? this._invoice.balanceDue ?? 0;
    const projectedCreditDue = this._previewResult?.creditDue ?? this._invoice.creditDue ?? 0;
    const totalInStoreCurrency = this._previewResult?.totalInStoreCurrency ?? this._invoice.totalInStoreCurrency ?? null;
    const hasOrderItems =
      this._lineItems.some((li) => !li.isRemoved) ||
      this._pendingProducts.length > 0 ||
      this._customItems.length > 0;

    const addProductLabel = localizeTerm(this, "merchelloOrders_addProduct", "Add product");
    const addCustomItemLabel = localizeTerm(this, "merchelloOrders_addCustomItemHeadline", "Add custom item");
    const addDiscountLabel = localizeTerm(this, "merchelloOrders_addDiscount", "Add discount");
    const undoLabel = localizeTerm(this, "merchelloOrders_undo", "Undo");
    const removeShippingLabel = localizeTerm(this, "merchelloOrders_removeShippingLabel", "Remove shipping");
    const reasonForEditLabel = localizeTerm(this, "merchelloOrders_reasonForEdit", "Reason for edit");
    const cancelLabel = localizeTerm(this, "merchelloCommon_cancel", "Cancel");
    const updateOrderLabel = localizeTerm(this, "merchelloOrders_updateOrder", "Update order");

    return html`
      <umb-body-layout headline=${editOrderHeadline}>
        <div id="main">
          <!-- Fulfillment Status Badge -->
          <div class="status-section">
            <span class="fulfillment-badge ${this._invoice.fulfillmentStatusCssClass}">
              <uui-icon name="icon-box"></uui-icon>
              ${localizeFulfilmentStatusLabel(this, this._invoice.fulfillmentStatus)}
            </span>
          </div>

          ${this.data?.isRefundedInFull ? html`
            <div class="payment-impact-banner refunded" role="status">
              <uui-icon name="icon-alert"></uui-icon>
              <div class="payment-impact-content">
                <strong>${localizeTerm(this, "merchelloOrders_orderRefundedInFull", "This order was refunded in full")}</strong>
                <span>${localizeTerm(this, "merchelloOrders_refundedOrderAddedItems", "Items you add here cannot be charged on this order. Create a new order for them.")}</span>
              </div>
            </div>
          ` : nothing}

          <!-- Payment Impact Banner (shown when invoice already has payments) -->
          ${amountPaid > 0 ? html`
            <div class="payment-impact-banner ${projectedCreditDue > 0 ? "credit-due" : projectedBalanceDue > 0 ? "balance-due" : "balanced"}" role="status">
              <uui-icon name="${projectedCreditDue > 0 ? "icon-alert" : projectedBalanceDue > 0 ? "icon-info" : "icon-check"}"></uui-icon>
              <div class="payment-impact-content">
                <strong>
                  ${projectedCreditDue > 0
                    ? localizeTerm(
                        this,
                        "merchelloOrders_overpaymentAfterEdit",
                        "Overpayment after edit: %0% refund needed",
                        this._formatInvoiceAmount(projectedCreditDue),
                      )
                    : projectedBalanceDue > 0
                      ? localizeTerm(
                          this,
                          "merchelloOrders_additionalBalanceAfterEdit",
                          "Additional balance after edit: %0% due",
                          this._formatInvoiceAmount(projectedBalanceDue),
                        )
                      : localizeTerm(this, "merchelloOrders_orderTotalMatchesPaid", "Order total matches amount paid")}
                </strong>
                <span>
                  ${localizeTerm(
                    this,
                    "merchelloOrders_paidToDateSummary",
                    "Paid to date: %0% %1% · Projected total: %2% %1%",
                    this._formatInvoiceAmount(amountPaid),
                    currencyCode,
                    this._formatInvoiceAmount(newTotal),
                  )}
                </span>
              </div>
            </div>
          ` : nothing}

          <!-- Orders and Line Items -->
          ${this._orders.map((order) => this._renderOrderSection(order))}

          <!-- Custom Items Section (if any) -->
          ${this._customItems.length > 0 ? html`
            <div class="items-section custom-items-section">
              <div class="section-header">
                <h4>${localizeTerm(this, "merchelloOrders_customItemsNewOrderHeading", "Custom Items (New Order)")}</h4>
              </div>
              <div class="items-list">
                ${this._customItems.map((item) => this._renderCustomItem(item))}
              </div>
            </div>
          ` : nothing}

          <!-- Pending Products Section (if any) -->
          ${this._pendingProducts.length > 0 ? html`
            <div class="items-section pending-products-section">
              <div class="section-header">
                <h4>${localizeTerm(this, "merchelloOrders_productsToAddHeading", "Products to Add")}</h4>
              </div>
              <div class="items-scroll">
                <div class="items-header">
                  <div class="header-cell product">${localizeTerm(this, "merchelloOrders_colProduct", "Product")}</div>
                  <div class="header-cell price">${localizeTerm(this, "merchelloCommon_price", "Price")}</div>
                  <div class="header-cell quantity">${localizeTerm(this, "merchelloCommon_quantity", "Quantity")}</div>
                  <div class="header-cell total">${localizeTerm(this, "merchelloCommon_total", "Total")}</div>
                  <div class="header-cell actions"></div>
                </div>
                <div class="items-list">
                  ${repeat(this._pendingProducts, (product) => product.tempId, (product) => this._renderPendingProduct(product))}
                </div>
              </div>
            </div>
          ` : nothing}

          <!-- Add Items Actions -->
          <div class="add-items-section">
            <uui-button look="secondary" label=${addProductLabel} @click=${this._openProductPickerModal}>
              <uui-icon name="icon-add"></uui-icon>
              ${addProductLabel}
            </uui-button>
            <uui-button look="secondary" label=${addCustomItemLabel} @click=${this._openAddCustomItemModal}>
              <uui-icon name="icon-add"></uui-icon>
              ${addCustomItemLabel}
            </uui-button>
            <uui-button
              look="secondary"
              label=${addDiscountLabel}
              ?disabled=${!hasOrderItems}
              title=${!hasOrderItems
                ? localizeTerm(
                    this,
                    "merchelloOrders_addItemBeforeDiscountTooltip",
                    "Add at least one item before applying an order discount",
                  )
                : localizeTerm(this, "merchelloOrders_addOrderDiscountHeadline", "Add order discount")}
              @click=${this._openAddDiscountModal}
            >
              <uui-icon name="icon-add"></uui-icon>
              ${addDiscountLabel}
            </uui-button>
          </div>

          <!-- Removed Items Section -->
          ${removedItems.length > 0 ? html`
            <div class="removed-items-section">
              <h4>${localizeTerm(this, "merchelloOrders_removedItemsHeading", "Removed Items")}</h4>
              ${repeat(removedItems, (li) => li.id, (li) => this._renderRemovedItem(li))}
            </div>
          ` : nothing}

          <!-- Order Discounts Section (coupons, etc.) -->
          ${this._renderOrderDiscounts()}

          ${this._previewError ? html`
            <div class="error-message" role="alert">
              <uui-icon name="icon-alert"></uui-icon>
              <span>${this._previewError}</span>
              <uui-button
                look="secondary"
                compact
                label=${localizeTerm(this, "merchelloOrders_retryPreviewLabel", "Retry preview")}
                @click=${() => this._refreshPreview(true)}
              >
                ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
              </uui-button>
            </div>
          ` : nothing}

          ${previewWarnings.length > 0 ? html`
            <div class="preview-warnings">
              <h4>${localizeTerm(this, "merchelloOrders_previewWarningsHeading", "Preview Warnings")}</h4>
              <ul>
                ${previewWarnings.map((warning) => html`<li>${warning}</li>`)}
              </ul>
            </div>
          ` : nothing}

          <!-- Payment Summary -->
          <div class="payment-section">
            <h3>${localizeTerm(this, "merchelloOrders_orderSummaryHeading", "Order Summary")}</h3>

            ${this._isMultiCurrency() && this._invoice.storeCurrencyCode ? html`
              <div class="payment-row payment-row--meta">
                <span>
                  ${localizeTerm(
                    this,
                    "merchelloOrders_currencyArrowLabel",
                    "Currency (%0% → %1%)",
                    currencyCode,
                    this._invoice.storeCurrencyCode,
                  )}
                </span>
                <span>${this._invoice.pricingExchangeRate
                  ? localizeTerm(
                      this,
                      "merchelloOrders_lockedFxMeta",
                      "Locked FX: 1 %0% = %1% %2%",
                      currencyCode,
                      formatNumber(this._invoice.pricingExchangeRate, 4),
                      this._invoice.storeCurrencyCode,
                    )
                  : localizeTerm(this, "merchelloOrders_multiCurrencyInvoice", "Multi-currency invoice")}</span>
              </div>
            ` : nothing}

            <div class="payment-row">
              <span>${localizeTerm(this, "merchelloCommon_subtotal", "Subtotal")}</span>
              <span>${this._formatInvoiceAmount(subtotalBeforeDiscounts)} ${currencyCode}</span>
            </div>

            ${hasDiscounts ? html`
              <div class="payment-row discount">
                <span>${localizeTerm(this, "merchello_discounts", "Discounts")}</span>
                <span class="discount-amount">-${this._formatInvoiceAmount(discountTotal)} ${currencyCode}</span>
              </div>
              <div class="payment-row adjusted">
                <span>${localizeTerm(this, "merchelloOrders_adjustedSubtotal", "Adjusted Subtotal")}</span>
                <span>${this._formatInvoiceAmount(adjustedSubtotal)} ${currencyCode}</span>
              </div>
            ` : nothing}

            <!-- Shipping per order with edit/remove -->
            ${this._orders.map((order, index) => {
              const methodName = order.shippingMethodName ?? localizeTerm(this, "merchelloCommon_shipping", "Shipping");
              const isOrderEditable = order.canEdit !== false;
              return html`
              <div class="payment-row shipping-row ${this._removedShippingOrders.has(order.id) ? 'removed' : ''}">
                <span>
                  ${this._orders.length > 1
                    ? localizeTerm(this, "merchelloOrders_shippingOrderIndex", "%0% (Order %1%)", methodName, index + 1)
                    : methodName}
                </span>
                <div class="summary-edit-controls">
                  ${!isOrderEditable
                    ? html`<span>${this._formatInvoiceAmount(order.shippingCost)} ${currencyCode}</span>`
                    : this._removedShippingOrders.has(order.id) ? html`
                    <span class="removed-label">${localizeTerm(this, "merchelloOrders_removedLabel", "Removed")}</span>
                    <uui-button compact look="secondary" label=${undoLabel} @click=${() => this._restoreShipping(order.id)}>${undoLabel}</uui-button>
                  ` : html`
                    <div class="summary-input">
                      <span class="prefix">${currencySymbol}</span>
                      <uui-input
                        type="number"
                        label=${localizeTerm(this, "merchelloOrders_shippingCostLabel", "Shipping cost")}
                        .value=${order.shippingCostInput}
                        @input=${(e: Event) => this._handleOrderShippingInput(order.id, (e.target as HTMLInputElement).value)}
                        @blur=${() => this._handleOrderShippingBlur(order.id)}
                        min="0"
                        step=${getCurrencyStep(currencyCode)}
                      ></uui-input>
                    </div>
                    ${order.newShippingCost > 0 ? html`
                      <uui-button compact look="secondary" label=${removeShippingLabel} @click=${() => this._removeShipping(order.id)} title=${removeShippingLabel}>
                        <uui-icon name="icon-delete"></uui-icon>
                      </uui-button>
                    ` : nothing}
                  `}
                </div>
              </div>
            `;
            })}

            ${newItemsShipping > 0 ? html`
              <div class="payment-row">
                <span>${localizeTerm(this, "merchelloOrders_shippingNewItems", "Shipping (new items)")}</span>
                <span>${this._formatInvoiceAmount(newItemsShipping)} ${currencyCode}</span>
              </div>
            ` : nothing}

            ${shippingTax !== 0 ? html`
              <div class="payment-row shipping-tax-row">
                <span>${shippingTax > 0
                  ? localizeTerm(this, "merchelloOrders_taxOnShipping", "Tax on shipping")
                  : localizeTerm(this, "merchelloOrders_taxInShippingPrice", "Tax already in the shipping price")}</span>
                <span>${this._formatInvoiceAmount(shippingTax)} ${currencyCode}</span>
              </div>
            ` : nothing}

            ${paymentFee > 0 ? html`
              <div class="payment-row payment-fee-row">
                <span>${localizeTerm(this, "merchelloOrders_paymentFee", "Payment Fee")}</span>
                <span>${this._formatInvoiceAmount(paymentFee)} ${currencyCode}</span>
              </div>
            ` : nothing}

            <!-- Tax with remove option -->
            <div class="payment-row tax-row ${this._taxRemoved ? "removed" : ""}">
              <span>${this._taxLabel}</span>
              <div class="summary-edit-controls">
                ${this._taxRemoved ? html`
                  <span class="removed-label">
                    ${localizeTerm(this, "merchelloOrders_removedVatExemption", "Removed (VAT exemption)")}
                  </span>
                  <uui-button compact look="secondary" label=${undoLabel} @click=${() => this._restoreTax()}>${undoLabel}</uui-button>
                ` : html`
                  <span>${this._formatInvoiceAmount(newTax)} ${currencyCode}</span>
                  ${newTax > 0 && !this._orders.some((o) => o.hasShipments || o.canEdit === false) ? html`
                    <uui-button
                      compact
                      look="secondary"
                      label=${localizeTerm(this, "merchelloOrders_removeTaxLabel", "Remove tax")}
                      @click=${() => this._removeTax()}
                      title=${localizeTerm(this, "merchelloOrders_removeTaxTooltip", "Remove tax (VAT exemption)")}
                    >
                      <uui-icon name="icon-delete"></uui-icon>
                    </uui-button>
                  ` : nothing}
                `}
              </div>
            </div>

            ${adjustments ? html`
              <div class="payment-row adjustments-row">
                <span>${localizeTerm(this, "merchelloOrders_adjustments", "Adjustments")}</span>
                <span>${this._formatInvoiceAmount(adjustments)} ${currencyCode}</span>
              </div>
            ` : nothing}

            <div class="payment-row total ${this._previewLoading ? "loading" : ""}">
              <span>${localizeTerm(this, "merchelloCommon_total", "Total")}</span>
              <span>${this._formatInvoiceAmount(newTotal)} ${currencyCode}</span>
            </div>

            ${this._isMultiCurrency() && this._invoice.storeCurrencyCode && totalInStoreCurrency !== null ? html`
              <div class="payment-row payment-row--store-total">
                <span>
                  ${localizeTerm(this, "merchelloOrders_totalCurrencyLabel", "Total (%0%)", this._invoice.storeCurrencyCode)}
                </span>
                <span>${formatCurrency(totalInStoreCurrency, this._invoice.storeCurrencyCode, this._invoice.storeCurrencySymbol)}</span>
              </div>
            ` : nothing}

            <p class="tax-note">
              ${this._previewLoading
                ? localizeTerm(this, "merchelloOrders_calculating", "Calculating...")
                : localizeTerm(this, "merchelloOrders_totalsCalculatedByServer", "Totals calculated by server")}
            </p>
          </div>

          <!-- Reason for Edit -->
          <div class="reason-section">
            <h3>${reasonForEditLabel}</h3>
            <uui-textarea
              label=${reasonForEditLabel}
              .value=${this._editReason}
              @input=${(e: Event) => (this._editReason = (e.target as HTMLTextAreaElement).value)}
              placeholder=${localizeTerm(this, "merchelloOrders_reasonForEditPlaceholder", "Add a reason for this edit...")}
            ></uui-textarea>
            <p class="reason-note">${localizeTerm(this, "merchelloOrders_onlyVisibleToStaff", "Only visible to staff")}</p>
          </div>

          ${this._errorMessage ? html`
            <div class="error-message">
              <uui-icon name="icon-alert"></uui-icon>
              ${this._errorMessage}
            </div>
          ` : nothing}
        </div>

        <div slot="actions">
          <uui-button
            label=${cancelLabel}
            look="secondary"
            @click=${this._handleCancel}
            ?disabled=${this._isSaving}
          >
            ${cancelLabel}
          </uui-button>
          <uui-button
            label=${updateOrderLabel}
            look="primary"
            color="positive"
            @click=${this._handleSave}
            ?disabled=${this._isSaving || !hasChanges || this._previewLoading || this._previewPending || Boolean(this._previewError) || hasInsufficientStock || this._hasLineBelowMinQty()}
          >
            ${this._isSaving ? html`<uui-loader-circle></uui-loader-circle>` : updateOrderLabel}
          </uui-button>
        </div>

      </umb-body-layout>
    `;
  }

  private _renderOrderSection(order: EditableOrder) {
    // Filter to parent line items only (exclude add-ons - they're rendered as children)
    const orderLineItems = this._lineItems.filter(
      (li) => li.orderId === order.id && !li.isRemoved && !li.isAddon
    );
    const isLocked = order.canEdit === false;

    return html`
      <div class="items-section order-section ${isLocked ? "order-section--locked" : ""}">
        <div class="section-header">
          <h4>
            ${localizeTerm(
              this,
              "merchelloOrders_orderSectionHeading",
              "Order: %0%",
              order.shippingMethodName ?? localizeTerm(this, "merchelloOrders_standard", "Standard"),
            )}
          </h4>
          ${isLocked
            ? html`
                <span class="order-locked-pill">
                  <uui-icon name="icon-lock"></uui-icon>
                  ${order.cannotEditReason ?? localizeTerm(this, "merchelloOrders_orderLockedReadOnly", "Locked (already fulfilled)")}
                </span>
              `
            : order.hasShipments
              ? html`
                  <span class="order-partial-hint">
                    ${localizeTerm(
                      this,
                      "merchelloOrders_partiallyShippedEditHint",
                      "Partially shipped: unfulfilled quantities remain editable",
                    )}
                  </span>
                `
              : nothing}
        </div>

        <div class="items-scroll">
          <div class="items-header">
            <div class="header-cell product">${localizeTerm(this, "merchelloOrders_colProduct", "Product")}</div>
            <div class="header-cell price">${localizeTerm(this, "merchelloCommon_price", "Price")}</div>
            <div class="header-cell quantity">${localizeTerm(this, "merchelloCommon_quantity", "Quantity")}</div>
            <div class="header-cell total">${localizeTerm(this, "merchelloCommon_total", "Total")}</div>
            <div class="header-cell actions"></div>
          </div>

          <div class="items-list">
            ${repeat(orderLineItems, (li) => li.id, (li) => this._renderLineItem(li))}
          </div>
        </div>
      </div>
    `;
  }

  static override readonly styles = [
    modalLayoutStyles,
    css`
    :host {
      display: block;
    }

    #main {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-5);
    }

    .loading {
      display: flex;
      flex-direction: column;
      align-items: center;
      justify-content: center;
      padding: var(--uui-size-layout-2);
      gap: var(--uui-size-space-3);
      color: var(--uui-color-text-alt);
    }

    .order-section--locked {
      opacity: 0.85;
    }

    .order-locked-pill,
    .order-partial-hint {
      display: inline-flex;
      align-items: center;
      gap: 4px;
      font-size: 0.75rem;
      color: var(--uui-color-text-alt);
    }

    .shipped-qty-badge {
      display: inline-flex;
      align-items: center;
      gap: 4px;
      margin-top: 4px;
      padding: 1px 6px;
      border-radius: 999px;
      background: var(--uui-color-surface-alt);
      border: 1px solid var(--uui-color-border);
      font-size: 0.72rem;
      color: var(--uui-color-text-alt);
    }

    .locked-item-icon {
      display: inline-flex;
      align-items: center;
      justify-content: center;
      color: var(--uui-color-text-alt);
      padding: 4px;
    }

    .error-state,
    .cannot-edit {
      display: flex;
      flex-direction: column;
      align-items: center;
      justify-content: center;
      padding: var(--uui-size-layout-2);
      gap: var(--uui-size-space-3);
      text-align: center;
    }

    .error-state uui-icon,
    .cannot-edit uui-icon {
      font-size: 48px;
      color: var(--uui-color-danger);
    }

    .cannot-edit uui-icon {
      color: var(--merchello-color-warning-status-background, #8a6500);
    }

    .cannot-edit h3 {
      margin: 0;
    }

    .cannot-edit p {
      color: var(--uui-color-text-alt);
      margin: 0;
    }

    /* Status Section */
    .status-section {
      display: flex;
      gap: var(--uui-size-space-2);
    }

    .payment-impact-banner {
      display: flex;
      align-items: flex-start;
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-space-3) var(--uui-size-space-4);
      border-radius: var(--uui-border-radius);
      font-size: 0.875rem;
    }

    .payment-impact-banner.credit-due {
      background: var(--merchello-color-warning-status-background, #8a6500);
      color: #fff;
      --uui-icon-color: #fff;
    }

    .payment-impact-banner.refunded {
      background: color-mix(in srgb, var(--uui-color-warning) 14%, var(--uui-color-surface));
      color: var(--uui-color-text);
      border: 1px solid var(--merchello-color-warning-status-background, #8a6500);
      border-inline-start: 4px solid var(--merchello-color-warning-status-background, #8a6500);
      --uui-icon-color: var(--merchello-color-warning-status-background, #8a6500);
    }

    .payment-impact-banner.balance-due {
      background: var(--uui-color-surface-alt);
      border: 1px solid var(--uui-color-interactive);
      color: var(--uui-color-text);
    }

    .payment-impact-banner.balanced {
      background: var(--uui-color-surface-alt);
      border: 1px solid var(--uui-color-positive);
      color: var(--uui-color-text);
    }

    .payment-impact-banner uui-icon {
      flex-shrink: 0;
      margin-top: 2px;
    }

    .payment-impact-content {
      display: flex;
      flex-direction: column;
      gap: 2px;
    }

    .order-discount-row.removed .discount-name {
      text-decoration: line-through;
      color: var(--uui-color-text-alt);
    }

    .fulfillment-badge {
      display: inline-flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      padding: 4px 12px;
      border-radius: 12px;
      font-size: 0.875rem;
      font-weight: 500;
    }

    .fulfillment-badge.unfulfilled,
    .fulfillment-badge.processing,
    .fulfillment-badge.default,
    .fulfillment-badge.warning,
    .fulfillment-badge.partial {
      background: var(--merchello-color-warning-status-background, #8a6500);
      color: #fff;
    }

    .fulfillment-badge.fulfilled,
    .fulfillment-badge.positive {
      background: var(--uui-color-positive-standalone);
      color: var(--uui-color-positive-contrast);
    }

    /* Items Section */
    .items-section {
      background: var(--uui-color-surface);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      overflow: hidden;
    }

    .items-scroll {
      overflow-x: auto;
    }

    .items-header {
      display: grid;
      grid-template-columns: minmax(180px, 2fr) 140px 100px 100px 48px;
      min-width: 590px;
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-space-3) var(--uui-size-space-4);
      background: var(--uui-color-surface-alt);
      border-bottom: 1px solid var(--uui-color-border);
      font-size: 0.75rem;
      font-weight: 600;
      text-transform: uppercase;
      color: var(--uui-color-text-alt);
    }

    .header-cell.price,
    .header-cell.quantity,
    .header-cell.total {
      text-align: end;
    }

    .items-list {
      display: flex;
      flex-direction: column;
      min-width: 590px;
    }

    .line-item {
      display: grid;
      grid-template-columns: minmax(180px, 2fr) 140px 100px 100px 48px;
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-space-3) var(--uui-size-space-4);
      align-items: center;
      border-bottom: 1px solid var(--uui-color-border);
    }

    .store-currency-equivalent {
      display: block;
      font-size: 0.75rem;
      color: var(--uui-color-text-alt);
    }

    .min-qty-helper {
      margin-top: 2px;
      font-size: 0.7rem;
      color: var(--uui-color-danger);
      text-align: end;
    }

    .payment-row--meta {
      font-size: 0.8125rem;
      color: var(--uui-color-text-alt);
      margin-bottom: var(--uui-size-space-2);
    }

    .payment-row--store-total {
      font-size: 0.8125rem;
      color: var(--uui-color-text-alt);
    }

    .line-item:last-child {
      border-bottom: none;
    }

    .line-item-product {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-1);
      align-items: flex-start;
      min-width: 0;
    }

    .line-item.custom-item .line-item-product,
    .line-item.addon-item .line-item-product {
      flex-direction: row;
      gap: var(--uui-size-space-3);
      align-items: center;
    }

    .line-item-product merchello-line-item-identity {
      width: 100%;
      min-width: 0;
    }

    .pending-product-info {
      display: flex;
      flex-direction: column;
      gap: 2px;
    }

    .line-item-image {
      width: 40px;
      height: 40px;
      flex-shrink: 0;
    }

    .line-item-image img {
      width: 100%;
      height: 100%;
      object-fit: cover;
      border-radius: var(--uui-border-radius);
    }

    .placeholder-image {
      width: 100%;
      height: 100%;
      display: flex;
      align-items: center;
      justify-content: center;
      background: var(--uui-color-surface-alt);
      border-radius: var(--uui-border-radius);
      color: var(--uui-color-text-alt);
    }

    .placeholder-image.custom {
      background: var(--uui-color-positive-emphasis);
      color: white;
    }

    .line-item-details {
      display: flex;
      flex-direction: column;
      gap: 2px;
      min-width: 0;
    }

    .line-item-name {
      font-weight: 500;
      overflow: hidden;
      text-overflow: ellipsis;
      white-space: nowrap;
    }

    .line-item-sku {
      font-size: 0.75rem;
      color: var(--uui-color-text-alt);
    }

    .line-item-price {
      text-align: end;
      position: relative;
    }

    .price-display {
      display: flex;
      align-items: center;
      justify-content: flex-end;
      gap: var(--uui-size-space-2);
    }

    .price {
      font-weight: 500;
    }

    .original-price {
      text-decoration: line-through;
      color: var(--uui-color-text-alt);
      font-size: 0.875rem;
    }

    .discounted-price {
      font-weight: 600;
      color: var(--uui-color-interactive);
    }

    .discount-trigger {
      background: none;
      border: none;
      cursor: pointer;
      padding: 4px;
      border-radius: 50%;
      display: flex;
      align-items: center;
      justify-content: center;
      opacity: 0.75;
      color: var(--uui-color-text-alt);
      transition: opacity 0.2s, color 0.2s;
    }

    .line-item:hover .discount-trigger,
    .discount-trigger:focus-visible,
    .discount-trigger.active {
      opacity: 1;
      color: var(--uui-color-interactive);
    }

    .discount-trigger.disabled {
      opacity: 0.35;
      cursor: not-allowed;
      color: var(--uui-color-text-alt);
    }

    .discount-trigger:focus-visible,
    .remove-discount-btn:focus-visible {
      outline: 2px solid var(--uui-color-focus);
      outline-offset: 2px;
    }

    .discount-trigger.active {
      color: var(--uui-color-positive);
    }

    .discount-text {
      display: flex;
      align-items: center;
      justify-content: flex-end;
      gap: var(--uui-size-space-2);
      margin-top: 4px;
      font-size: 0.8125rem;
      color: var(--uui-color-positive);
    }

    .discount-text span {
      font-weight: 500;
    }

    .remove-discount-btn {
      background: none;
      border: none;
      color: var(--uui-color-positive);
      cursor: pointer;
      font-size: 1.125rem;
      line-height: 1;
      padding: 0;
      opacity: 0.7;
      transition: opacity 0.15s;
    }

    .remove-discount-btn:hover {
      opacity: 1;
    }

    .line-item-quantity {
      text-align: end;
    }

    .line-item-quantity uui-input {
      width: 60px;
      text-align: end;
    }

    .line-item-total {
      text-align: end;
      font-weight: 500;
    }

    .line-item-total .calculating,
    .discounted-price.calculating {
      opacity: 0.6;
      font-style: italic;
      color: var(--uui-color-text-alt);
    }

    .line-item-total .pending-total {
      opacity: 0.6;
      font-size: 0.875rem;
      color: var(--uui-color-text-alt);
    }

    .line-item-actions {
      display: flex;
      justify-content: flex-end;
    }

    .items-actions {
      display: flex;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-3) var(--uui-size-space-4);
      border-top: 1px solid var(--uui-color-border);
    }

    /* Order Section Header */
    .section-header {
      display: flex;
      justify-content: space-between;
      align-items: center;
      padding: var(--uui-size-space-3) var(--uui-size-space-4);
      background: var(--uui-color-surface-alt);
      border-bottom: 1px solid var(--uui-color-border);
    }

    .section-header h4 {
      margin: 0;
      font-size: 0.875rem;
      font-weight: 600;
    }

    .order-shipping {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
    }

    .shipping-label {
      font-size: 0.875rem;
      color: var(--uui-color-text-alt);
    }

    /* Stock Info */
    .stock-info {
      font-size: 0.75rem;
      color: var(--uui-color-text-alt);
    }

    .stock-info.error {
      color: var(--uui-color-danger);
      display: flex;
      align-items: center;
      gap: 4px;
    }

    .line-item.has-error {
      background: color-mix(in srgb, var(--uui-color-danger) 6%, transparent);
    }

    /* Child/Add-on Line Items */
    .line-item.child-item {
      background: var(--uui-color-surface-alt);
      padding-inline-start: calc(var(--uui-size-space-4) + 24px);
      border-inline-start: 2px solid var(--uui-color-positive);
    }

    .line-item.addon-item .line-item-product {
      padding-inline-start: 0;
    }

    .addon-indicator {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
    }

    .addon-connector {
      display: block;
      width: 12px;
      height: 2px;
      background: var(--uui-color-positive);
    }

    .addon-badge {
      font-size: 0.625rem;
      font-weight: 600;
      text-transform: uppercase;
      background: var(--uui-color-positive-emphasis);
      color: white;
      padding: 2px 6px;
      border-radius: var(--uui-border-radius);
    }

    .addon-price {
      color: var(--uui-color-positive);
      font-weight: 500;
    }

    .addon-quantity {
      color: var(--uui-color-text-alt);
      font-size: 0.875rem;
      text-align: center;
    }

    .line-item.child-item .line-item-total {
      color: var(--uui-color-positive);
    }

    /* Return to Stock Row - separate row below line item */
    .return-to-stock-row {
      padding: var(--uui-size-space-2) var(--uui-size-space-4);
      padding-inline-start: calc(var(--uui-size-space-4) + 40px + var(--uui-size-space-3)); /* Align with product details */
      background: var(--uui-color-surface-alt);
      border-bottom: 1px solid var(--uui-color-border);
    }

    .return-to-stock-row uui-checkbox {
      font-size: 0.75rem;
      color: var(--uui-color-text-alt);
    }

    /* Removed Items Section */
    .removed-items-section {
      background: var(--uui-color-surface);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      padding: var(--uui-size-space-4);
    }

    .removed-items-section h4 {
      margin: 0 0 var(--uui-size-space-3) 0;
      font-size: 0.875rem;
      font-weight: 600;
      color: var(--uui-color-danger);
    }

    .removed-item {
      display: flex;
      justify-content: space-between;
      align-items: center;
      padding: var(--uui-size-space-2) 0;
      border-bottom: 1px solid var(--uui-color-border);
    }

    .removed-item:last-child {
      border-bottom: none;
    }

    .removed-item-info {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-3);
      text-decoration: line-through;
      color: var(--uui-color-text-alt);
    }

    .removed-item-name {
      font-weight: 500;
    }

    .removed-item-options {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-3);
    }

    /* Add Items Section */
    .add-items-section {
      display: flex;
      gap: var(--uui-size-space-2);
    }

    /* Custom Items Section */
    .custom-items-section {
      border-color: var(--uui-color-positive);
    }

    .custom-items-section .section-header {
      background: color-mix(in srgb, var(--uui-color-positive) 10%, transparent);
    }

    .custom-items-section .section-header h4 {
      color: var(--uui-color-positive);
    }

    /* Pending Products Section */
    .pending-products-section {
      border-color: var(--uui-color-interactive);
    }

    .pending-products-section .section-header {
      background: color-mix(in srgb, var(--uui-color-interactive) 10%, transparent);
    }

    .pending-products-section .section-header h4 {
      color: var(--uui-color-interactive);
    }

    .placeholder-image.product {
      background: var(--uui-color-surface-alt);
      color: var(--uui-color-text-alt);
    }

    .warehouse-info,
    .shipping-info {
      display: flex;
      align-items: center;
      gap: 4px;
      font-size: 0.75rem;
      color: var(--uui-color-text-alt);
      margin-top: 2px;
    }

    .warehouse-info uui-icon,
    .shipping-info uui-icon {
      font-size: 0.75rem;
    }

    .shipping-info {
      color: var(--uui-color-interactive);
    }

    /* Payment Section */
    .payment-section {
      background: var(--uui-color-surface);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      padding: var(--uui-size-space-4);
    }

    .payment-section h3 {
      margin: 0 0 var(--uui-size-space-3) 0;
      font-size: 1rem;
      font-weight: 600;
    }

    .payment-row {
      display: flex;
      justify-content: space-between;
      align-items: center;
      padding: var(--uui-size-space-2) 0;
    }

    .payment-row.total {
      border-top: 1px solid var(--uui-color-border);
      margin-top: var(--uui-size-space-2);
      padding-top: var(--uui-size-space-3);
      font-weight: 600;
    }

    .payment-row.discount {
      color: var(--uui-color-positive);
    }

    .discount-amount {
      color: var(--uui-color-positive);
    }

    .payment-row.adjusted {
      font-weight: 500;
      border-bottom: 1px dashed var(--uui-color-border);
      padding-bottom: var(--uui-size-space-2);
      margin-bottom: var(--uui-size-space-2);
    }

    /* Summary edit controls for shipping and tax */
    .summary-edit-controls {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
    }

    .summary-input {
      display: flex;
      align-items: center;
    }

    .summary-input .prefix {
      background: var(--uui-color-surface-alt);
      border: 1px solid var(--uui-color-border);
      border-inline-end: none;
      padding: 0 var(--uui-size-space-2);
      height: 32px;
      display: flex;
      align-items: center;
      border-start-start-radius: var(--uui-border-radius);
      border-end-start-radius: var(--uui-border-radius);
      font-size: 0.875rem;
      color: var(--uui-color-text-alt);
    }

    .summary-input uui-input {
      width: 80px;
    }

    .payment-row.removed {
      color: var(--uui-color-text-alt);
    }

    .payment-row.removed span:first-child {
      text-decoration: line-through;
    }

    .removed-label {
      font-size: 0.875rem;
      color: var(--uui-color-text-alt);
      font-style: italic;
    }

    .shipping-cost-input {
      display: flex;
      align-items: center;
    }

    .shipping-cost-input .prefix {
      background: var(--uui-color-surface-alt);
      border: 1px solid var(--uui-color-border);
      border-inline-end: none;
      padding: 0 var(--uui-size-space-2);
      height: 32px;
      display: flex;
      align-items: center;
      border-start-start-radius: var(--uui-border-radius);
      border-end-start-radius: var(--uui-border-radius);
      font-size: 0.875rem;
    }

    .shipping-cost-input uui-input {
      width: 80px;
    }

    .tax-note {
      font-size: 0.75rem;
      color: var(--uui-color-text-alt);
      margin: var(--uui-size-space-2) 0 0 0;
    }

    /* Reason Section */
    .reason-section {
      background: var(--uui-color-surface);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      padding: var(--uui-size-space-4);
    }

    .reason-section h3 {
      margin: 0 0 var(--uui-size-space-3) 0;
      font-size: 1rem;
      font-weight: 600;
    }

    .reason-section uui-textarea {
      width: 100%;
    }

    .reason-note {
      font-size: 0.75rem;
      color: var(--uui-color-text-alt);
      margin: var(--uui-size-space-1) 0 0 0;
    }

    .error-message {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-3);
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
      border-radius: var(--uui-border-radius);
    }

    .preview-warnings {
      background: color-mix(in srgb, var(--uui-color-warning) 14%, var(--uui-color-surface));
      color: var(--uui-color-text);
      border: 1px solid var(--merchello-color-warning-status-background, #8a6500);
      border-inline-start: 4px solid var(--merchello-color-warning-status-background, #8a6500);
      border-radius: var(--uui-border-radius);
      padding: var(--uui-size-space-3) var(--uui-size-space-4);
    }

    .preview-warnings h4 {
      margin: 0 0 var(--uui-size-space-2) 0;
      font-size: 0.875rem;
      font-weight: 600;
    }

    .preview-warnings ul {
      margin: 0;
      padding-inline-start: var(--uui-size-space-4);
      display: grid;
      gap: var(--uui-size-space-1);
      font-size: 0.875rem;
    }

    [slot="actions"] {
      display: flex;
      gap: var(--uui-size-space-2);
      justify-content: flex-end;
    }

    /* Order Discounts Section */
    .order-discounts-section {
      background: var(--uui-color-surface);
      border: 1px solid var(--uui-color-positive);
      border-radius: var(--uui-border-radius);
      padding: var(--uui-size-space-4);
    }

    .order-discounts-section h4 {
      margin: 0 0 var(--uui-size-space-3) 0;
      font-size: 0.875rem;
      font-weight: 600;
      color: var(--uui-color-positive);
    }

    .order-discount-row {
      display: flex;
      justify-content: space-between;
      align-items: center;
      padding: var(--uui-size-space-2) 0;
      border-bottom: 1px solid var(--uui-color-border);
    }

    .order-discount-row:last-child {
      border-bottom: none;
    }

    .order-discount-row .discount-info {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-3);
    }

    .order-discount-row .discount-name {
      font-weight: 500;
    }

    .order-discount-row .discount-value {
      font-size: 0.875rem;
      color: var(--uui-color-text-alt);
      background: var(--uui-color-surface-alt);
      padding: 2px 8px;
      border-radius: 4px;
    }

    .order-discount-row .discount-value.code {
      font-family: var(--uui-font-family-monospace);
      letter-spacing: 0.02em;
    }

    .order-discount-row .discount-amount-cell {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
    }

    .order-discount-row .discount-amount {
      font-weight: 500;
      color: var(--uui-color-positive);
    }

    .order-discount-row.pending {
      background: color-mix(in srgb, var(--uui-color-positive) 6%, transparent);
      margin: 0 calc(-1 * var(--uui-size-space-4));
      padding-inline-start: var(--uui-size-space-4);
      padding-inline-end: var(--uui-size-space-4);
    }

    .pending-badge {
      font-size: 0.625rem;
      font-weight: 600;
      text-transform: uppercase;
      background: var(--uui-color-positive-emphasis);
      color: white;
      padding: 2px 6px;
      border-radius: 4px;
    }
  `,
  ];
}

export default MerchelloEditOrderModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-edit-order-modal": MerchelloEditOrderModalElement;
  }
}

