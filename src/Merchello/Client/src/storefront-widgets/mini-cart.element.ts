import { LitElement, html, css, nothing, type PropertyValues } from "lit";
import { property, state } from "lit/decorators.js";
import {
  MERCHELLO_EVENTS,
  booleanAttrConverter,
  buildRequestInit,
  createWidgetInstanceId,
  defineCustomElement,
  dispatchMerchelloEvent,
  fetchWidgetLocalization,
  formatCurrencyFallback,
  formatCustomPropertyKey,
  formatCustomPropertyValue,
  formatWidgetString,
  getMonogram,
  resolveBasketUrl,
  resolveCheckoutUrl,
  resolveSafeImageUrl,
  resolveStoreKey,
  resolveWidgetCulture,
  resolveWidgetDirection,
} from "./widget-utils.js";

export interface MiniCartSelectedOption {
  optionName?: string;
  valueName?: string;
}

export interface MiniCartItem {
  id: string;
  name: string;
  productRootName?: string | null;
  sku?: string | null;
  quantity: number;
  lineItemType?: string | null;
  selectedOptions?: MiniCartSelectedOption[];
  customProperties?: Record<string, string> | null;
  formattedDisplayLineTotal?: string | null;
  formattedDisplayLineTotalWithAddons?: string | null;
  formattedLineTotal?: string | null;
  imageUrl?: string | null;
  isAutoAdded?: boolean;
  autoAddedForProductName?: string | null;
  isBackorder?: boolean;
  isPreOrder?: boolean;
  expectedReleaseDateUtc?: string | null;
  isSubscription?: boolean;
  sellingPlanName?: string | null;
  isZeroUpfrontTrial?: boolean;
  subscriptionTrialDays?: number | null;
  formattedDisplayRecurringLineTotal?: string | null;
  renewalShipping?: string | null;
}

export interface MiniCartAppliedDiscount {
  id: string;
  name: string;
  code?: string | null;
  amount: number;
  formattedAmount?: string | null;
  isAutomatic?: boolean;
}

export interface MiniCartBasket {
  items: MiniCartItem[];
  appliedDiscounts?: MiniCartAppliedDiscount[];
  pendingDiscountCode?: string | null;
  itemCount: number;
  subTotal?: number;
  displaySubTotal?: number;
  taxInclusiveDisplaySubTotal?: number;
  displayDiscount?: number;
  taxInclusiveDisplayDiscount?: number;
  displayCurrencyCode?: string | null;
  displayCurrencySymbol?: string | null;
  exchangeRate?: number;
  displayPricesIncTax?: boolean;
  taxIncludedMessage?: string | null;
  formattedDisplaySubTotal?: string | null;
  formattedTaxInclusiveDisplaySubTotal?: string | null;
  formattedDisplayDiscount?: string | null;
  formattedTaxInclusiveDisplayDiscount?: string | null;
  formattedSubTotal?: string | null;
  formattedDisplayTotal?: string | null;
  formattedTotal?: string | null;
  isEmpty: boolean;
}

function isDisplayableCartItem(item: MiniCartItem): boolean {
  if (!item.lineItemType) return true;
  const type = item.lineItemType.toLowerCase();
  return type === "product" || type === "custom" || type === "giftcard";
}

export class MerchelloMiniCartElement extends LitElement {
  @property({ type: String, attribute: "api-base" })
  public apiBase = "/api/merchello/storefront";

  @property({ type: String, attribute: "checkout-url" })
  public checkoutUrl = "";

  @property({ type: String, attribute: "basket-url" })
  public basketUrl = "";

  @property({ type: String, attribute: "store-key" })
  public storeKey = "";

  @property({ type: Boolean, attribute: "show-trigger", converter: booleanAttrConverter })
  public showTrigger = true;

  @property({ type: String, attribute: "trigger-label" })
  public triggerLabel = "Cart";

  @property({ type: Boolean, attribute: "open-on-add", converter: booleanAttrConverter })
  public openOnAdd = false;

  @property({ type: Boolean, attribute: "show-promo-code", converter: booleanAttrConverter })
  public showPromoCode = true;

  @property({ type: Number, attribute: "free-shipping-threshold" })
  public freeShippingThreshold = 0;

  @property({ type: String })
  public credentials: RequestCredentials = "same-origin";

  @property({ type: String })
  public culture = "";

  @state() private _open = false;
  @state() private _loading = false;
  @state() private _busyItemId: string | null = null;
  @state() private _applyingDiscount = false;
  @state() private _removingDiscountId: string | null = null;
  @state() private _basket: MiniCartBasket = { items: [], appliedDiscounts: [], pendingDiscountCode: null, itemCount: 0, isEmpty: true };
  @state() private _dismissedPendingDiscountCode: string | null = null;
  @state() private _discountCode = "";
  @state() private _message = "";
  @state() private _messageType: "info" | "success" | "error" = "info";
  @state() private _loadError = "";
  @state() private _strings: Record<string, string> = {};
  @state() private _dir: "ltr" | "rtl" = "ltr";

  private _loadedLocalizationCulture: string | null = null;
  private _localizationPromise: Promise<void> | null = null;

  private readonly _originId = createWidgetInstanceId("mini-cart");
  private _refreshScheduled = false;
  private _scheduledRefreshToken = 0;
  private _refreshRequestId = 0;
  private _refreshAbortController: AbortController | null = null;
  private _previousFocus: HTMLElement | null = null;

  private _scheduleRefresh(): void {
    if (this._refreshScheduled) return;
    this._refreshScheduled = true;
    const token = ++this._scheduledRefreshToken;
    queueMicrotask(() => {
      if (token !== this._scheduledRefreshToken) return;
      this._refreshScheduled = false;
      if (this.isConnected) {
        void this.refresh();
      }
    });
  }

  private _syncOverlayPopover(open: boolean): void {
    const overlay = this.shadowRoot?.querySelector<HTMLElement>(".overlay");
    if (!overlay) return;
    if (open && typeof overlay.showPopover === "function") {
      try {
        if (!overlay.matches(":popover-open")) {
          overlay.showPopover();
        }
      } catch {
        // Ignore in environments where the top-layer Popover API is unavailable (e.g. jsdom)
      }
    } else if (!open && typeof overlay.hidePopover === "function") {
      try {
        if (overlay.matches(":popover-open")) {
          overlay.hidePopover();
        }
      } catch {
        // Ignore when already closed or unsupported
      }
    }
  }

  private _openDrawer(): void {
    if (!this._open) {
      this._previousFocus =
        (this.shadowRoot?.activeElement as HTMLElement | null) ??
        (document.activeElement as HTMLElement | null);
      this._open = true;
      void this.updateComplete.then(() => {
        if (!this._open) return;
        this._syncOverlayPopover(true);
        const closeBtn = this.shadowRoot?.querySelector<HTMLElement>(".close-btn");
        const drawer = this.shadowRoot?.querySelector<HTMLElement>(".drawer");
        (closeBtn ?? drawer)?.focus();
      });
    }
  }

  private readonly _onExternalCartUpdated = (e: Event): void => {
    const customEvent = e as CustomEvent<{
      source?: string;
      originId?: string;
      action?: string;
      productId?: string;
      openCart?: boolean;
    }>;
    if (customEvent.detail?.originId && customEvent.detail.originId === this._originId) {
      return;
    }
    const detail = customEvent.detail;
    const isAddAction = detail?.action === "add" || Boolean(detail?.productId);
    const shouldOpen =
      detail?.openCart === true || (this.openOnAdd && isAddAction && detail?.openCart !== false);
    if (shouldOpen) {
      this._openDrawer();
    }
    this._scheduleRefresh();
  };

  private readonly _onOpenCart = (): void => {
    this.open();
  };

  private readonly _onLocaleChanged = (): void => {
    this._scheduleRefresh();
  };

  private readonly _onKeyDown = (e: KeyboardEvent): void => {
    if (!this._open) return;
    if (e.key === "Escape") {
      e.preventDefault();
      this.close();
      return;
    }
    if (e.key === "Tab") {
      const drawer = this.shadowRoot?.querySelector<HTMLElement>(".drawer");
      if (!drawer) return;
      const focusables = Array.from(
        drawer.querySelectorAll<HTMLElement>(
          'a[href], button:not([disabled]), input:not([disabled]), select:not([disabled]), textarea:not([disabled]), [tabindex]:not([tabindex="-1"])',
        ),
      ).filter((el) => !el.hasAttribute("hidden"));
      if (focusables.length === 0) {
        e.preventDefault();
        drawer.focus();
        return;
      }
      const first = focusables[0];
      const last = focusables[focusables.length - 1];
      const active = this.shadowRoot?.activeElement as HTMLElement | null;
      if (e.shiftKey) {
        if (!active || active === first || !drawer.contains(active)) {
          e.preventDefault();
          last.focus();
        }
      } else if (!active || active === last || !drawer.contains(active)) {
        e.preventDefault();
        first.focus();
      }
    }
  };

  private _requestInit(init: RequestInit = {}): RequestInit {
    return buildRequestInit(resolveStoreKey(this.storeKey), this.credentials, init);
  }

  private _checkoutApiUrl(path: string): string {
    const base = this.apiBase.replace(/\/+$/, "");
    if (/\/storefront$/i.test(base)) {
      return `${base.replace(/\/storefront$/i, "/checkout")}${path}`;
    }
    return `/api/merchello/checkout${path}`;
  }

  private _resolveCulture(): string {
    return resolveWidgetCulture(this.culture);
  }

  private _t(key: string, fallback: string, ...args: Array<string | number>): string {
    return formatWidgetString(this._strings, key, fallback, ...args);
  }

  private _formatUtcReleaseDate(iso?: string | null): string {
    if (!iso) return "";
    const parsed = new Date(iso);
    if (Number.isNaN(parsed.getTime())) return "";
    try {
      return parsed.toLocaleDateString(this._resolveCulture() || undefined, {
        year: "numeric",
        month: "short",
        day: "numeric",
        timeZone: "UTC",
      });
    } catch {
      return parsed.toISOString().slice(0, 10);
    }
  }

  private _getBackorderLabel(item: MiniCartItem): string {
    if (!item.isPreOrder && !item.isBackorder) return "";
    const formattedDate = this._formatUtcReleaseDate(item.expectedReleaseDateUtc);
    if (item.isPreOrder) {
      return formattedDate
        ? this._t("checkout.preOrderExpected", "Pre-Order — Expected {0}", formattedDate)
        : this._t("checkout.preOrder", "Pre-Order");
    }
    return formattedDate
      ? this._t("checkout.backorderExpected", "Backorder — Expected {0}", formattedDate)
      : this._t("checkout.availableOnBackorder", "Available on Backorder");
  }

  private async _ensureLocalizationLoaded(): Promise<void> {
    const targetCulture = this._resolveCulture();
    this._dir = resolveWidgetDirection(targetCulture);
    if (this._loadedLocalizationCulture === targetCulture) {
      if (this._localizationPromise) {
        await this._localizationPromise;
      }
      return;
    }

    this._loadedLocalizationCulture = targetCulture;

    const loadTask = (async () => {
      const result = await fetchWidgetLocalization(
        this.apiBase,
        this.culture,
        resolveStoreKey(this.storeKey),
        this.credentials,
      );
      if (result) {
        this._strings = result.strings;
        this._dir = result.direction;
      }
    })();

    this._localizationPromise = loadTask;
    await loadTask;
    if (this._localizationPromise === loadTask) {
      this._localizationPromise = null;
    }
  }

  override connectedCallback(): void {
    super.connectedCallback();
    window.addEventListener(MERCHELLO_EVENTS.CART_UPDATED, this._onExternalCartUpdated);
    window.addEventListener(MERCHELLO_EVENTS.OPEN_CART, this._onOpenCart);
    window.addEventListener(MERCHELLO_EVENTS.COUNTRY_CHANGED, this._onLocaleChanged);
    window.addEventListener(MERCHELLO_EVENTS.CURRENCY_CHANGED, this._onLocaleChanged);
    window.addEventListener("keydown", this._onKeyDown);
    void this.refresh();
  }

  protected override updated(changedProperties: PropertyValues): void {
    super.updated(changedProperties);
    if (changedProperties.has("culture")) {
      void this._ensureLocalizationLoaded();
    }
    if (this._open) {
      this._syncOverlayPopover(true);
    }
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this._syncOverlayPopover(false);
    window.removeEventListener(MERCHELLO_EVENTS.CART_UPDATED, this._onExternalCartUpdated);
    window.removeEventListener(MERCHELLO_EVENTS.OPEN_CART, this._onOpenCart);
    window.removeEventListener(MERCHELLO_EVENTS.COUNTRY_CHANGED, this._onLocaleChanged);
    window.removeEventListener(MERCHELLO_EVENTS.CURRENCY_CHANGED, this._onLocaleChanged);
    window.removeEventListener("keydown", this._onKeyDown);
    this._refreshScheduled = false;
    this._scheduledRefreshToken += 1;
    this._refreshAbortController?.abort();
    this._refreshAbortController = null;
  }

  public open(): void {
    this._openDrawer();
    this._scheduleRefresh();
  }

  public close(): void {
    if (!this._open) return;
    this._syncOverlayPopover(false);
    this._open = false;
    const trigger = this.shadowRoot?.querySelector<HTMLElement>(".trigger");
    const restoreTarget = this._previousFocus && this._previousFocus.isConnected ? this._previousFocus : trigger;
    this._previousFocus = null;
    void this.updateComplete.then(() => {
      restoreTarget?.focus();
    });
  }

  public toggle(): void {
    if (this._open) {
      this.close();
    } else {
      this.open();
    }
  }

  public async refresh(): Promise<void> {
    this._refreshScheduled = false;
    this._scheduledRefreshToken += 1;
    const requestId = ++this._refreshRequestId;
    this._refreshAbortController?.abort();
    const controller = new AbortController();
    this._refreshAbortController = controller;

    this._loading = true;
    this._loadError = "";
    try {
      const [, res] = await Promise.all([
        this._ensureLocalizationLoaded(),
        fetch(
          `${this.apiBase.replace(/\/+$/, "")}/basket`,
          this._requestInit({ signal: controller.signal }),
        ),
      ]);
      if (requestId !== this._refreshRequestId || controller.signal.aborted) {
        return;
      }
      if (!res.ok) {
        this._loadError = this._t("cart.loadError", "Unable to load your basket right now.");
        return;
      }
      const data = (await res.json()) as {
        items?: MiniCartItem[];
        lineItems?: MiniCartItem[];
        appliedDiscounts?: MiniCartAppliedDiscount[];
        pendingDiscountCode?: string | null;
        itemCount?: number;
        subTotal?: number;
        displaySubTotal?: number;
        taxInclusiveDisplaySubTotal?: number;
        displayDiscount?: number;
        taxInclusiveDisplayDiscount?: number;
        displayCurrencyCode?: string;
        displayCurrencySymbol?: string;
        currencySymbol?: string;
        exchangeRate?: number;
        displayPricesIncTax?: boolean;
        taxIncludedMessage?: string | null;
        formattedDisplaySubTotal?: string;
        formattedTaxInclusiveDisplaySubTotal?: string;
        formattedDisplayDiscount?: string;
        formattedTaxInclusiveDisplayDiscount?: string;
        formattedSubTotal?: string;
        formattedDisplayTotal?: string;
        formattedTotal?: string;
        isEmpty?: boolean;
      };
      if (requestId !== this._refreshRequestId || controller.signal.aborted) {
        return;
      }
      const rawItems = data.items ?? data.lineItems ?? [];
      const items = rawItems.filter(isDisplayableCartItem);
      const appliedDiscounts = Array.isArray(data.appliedDiscounts) ? data.appliedDiscounts : [];
      const pendingDiscountCode =
        typeof data.pendingDiscountCode === "string" && data.pendingDiscountCode.trim().length > 0
          ? data.pendingDiscountCode.trim()
          : null;
      if (
        !pendingDiscountCode ||
        (this._dismissedPendingDiscountCode &&
          this._dismissedPendingDiscountCode.toLowerCase() !== pendingDiscountCode.toLowerCase())
      ) {
        this._dismissedPendingDiscountCode = null;
      }
      const itemCount = data.itemCount ?? items.reduce((sum, i) => sum + (i.quantity || 0), 0);
      this._basket = {
        items,
        appliedDiscounts,
        pendingDiscountCode,
        itemCount,
        subTotal: data.subTotal,
        displaySubTotal: data.displaySubTotal,
        taxInclusiveDisplaySubTotal: data.taxInclusiveDisplaySubTotal,
        displayDiscount: data.displayDiscount,
        taxInclusiveDisplayDiscount: data.taxInclusiveDisplayDiscount,
        displayCurrencyCode: data.displayCurrencyCode,
        displayCurrencySymbol: data.displayCurrencySymbol ?? data.currencySymbol,
        exchangeRate: data.exchangeRate,
        displayPricesIncTax: data.displayPricesIncTax,
        taxIncludedMessage: data.taxIncludedMessage,
        formattedDisplaySubTotal: data.formattedDisplaySubTotal ?? data.formattedSubTotal,
        formattedTaxInclusiveDisplaySubTotal: data.formattedTaxInclusiveDisplaySubTotal,
        formattedDisplayDiscount: data.formattedDisplayDiscount,
        formattedTaxInclusiveDisplayDiscount: data.formattedTaxInclusiveDisplayDiscount,
        formattedDisplayTotal: data.formattedDisplayTotal ?? data.formattedTotal,
        isEmpty: data.isEmpty ?? items.length === 0,
      };
      this._loadError = "";
    } catch (err) {
      if (err instanceof DOMException && err.name === "AbortError") {
        return;
      }
      if (requestId === this._refreshRequestId) {
        this._loadError = this._t("cart.loadNetworkError", "Network error loading your basket.");
      }
    } finally {
      if (requestId === this._refreshRequestId) {
        this._loading = false;
      }
    }
  }

  private async _updateQty(lineItemId: string, quantity: number): Promise<void> {
    if (quantity <= 0) {
      await this._removeItem(lineItemId);
      return;
    }
    this._message = "";
    this._messageType = "info";
    this._busyItemId = lineItemId;
    try {
      const res = await fetch(
        `${this.apiBase.replace(/\/+$/, "")}/basket/update`,
        this._requestInit({
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({ lineItemId, quantity }),
        }),
      );
      if (!res.ok) {
        const data = (await res.json().catch(() => ({}))) as { message?: string; errorMessage?: string };
        this._message = data.errorMessage || data.message || this._t("cart.updateQuantityError", "Unable to update quantity.");
        this._messageType = "error";
        return;
      }
      await this.refresh();
      dispatchMerchelloEvent(MERCHELLO_EVENTS.CART_UPDATED, {
        source: "mini-cart",
        originId: this._originId,
        action: "update",
        itemCount: this._basket.itemCount,
        formattedDisplayTotal: this._basket.formattedDisplayTotal || this._basket.formattedTotal || "",
      });
    } catch {
      this._message = this._t("cart.updateQuantityNetworkError", "Unable to update quantity right now.");
      this._messageType = "error";
    } finally {
      this._busyItemId = null;
    }
  }

  private async _removeItem(lineItemId: string): Promise<void> {
    this._message = "";
    this._messageType = "info";
    this._busyItemId = lineItemId;
    try {
      const res = await fetch(
        `${this.apiBase.replace(/\/+$/, "")}/basket/${encodeURIComponent(lineItemId)}`,
        this._requestInit({ method: "DELETE" }),
      );
      if (!res.ok) {
        const data = (await res.json().catch(() => ({}))) as { message?: string; errorMessage?: string };
        this._message = data.errorMessage || data.message || this._t("cart.removeItemError", "Unable to remove item.");
        this._messageType = "error";
        return;
      }
      await this.refresh();
      dispatchMerchelloEvent(MERCHELLO_EVENTS.CART_UPDATED, {
        source: "mini-cart",
        originId: this._originId,
        action: "remove",
        itemCount: this._basket.itemCount,
        formattedDisplayTotal: this._basket.formattedDisplayTotal || this._basket.formattedTotal || "",
      });
    } catch {
      this._message = this._t("cart.removeItemNetworkError", "Unable to remove item right now.");
      this._messageType = "error";
    } finally {
      this._busyItemId = null;
    }
  }

  private async _applyDiscount(e: Event): Promise<void> {
    e.preventDefault();
    const code = this._discountCode.trim();
    if (!code || this._applyingDiscount || this._removingDiscountId) return;
    this._applyingDiscount = true;
    this._message = "";
    this._messageType = "info";
    try {
      const res = await fetch(
        this._checkoutApiUrl("/discount/apply"),
        this._requestInit({
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({ code }),
        }),
      );
      const data = (await res.json().catch(() => ({}))) as {
        success?: boolean;
        message?: string;
        errorMessage?: string;
        warnings?: string[] | null;
        basket?: { appliedDiscounts?: MiniCartAppliedDiscount[] | null } | null;
      };
      if (res.ok && data.success) {
        const warnings = Array.isArray(data.warnings)
          ? data.warnings.filter((w): w is string => typeof w === "string" && w.trim().length > 0)
          : [];
        const returnedDiscounts = Array.isArray(data.basket?.appliedDiscounts)
          ? data.basket.appliedDiscounts
          : null;
        const codeMatched =
          returnedDiscounts === null
            ? true
            : returnedDiscounts.some(
                (d) => typeof d.code === "string" && d.code.trim().toLowerCase() === code.toLowerCase(),
              );

        if (!codeMatched) {
          this._message =
            warnings[0] ||
            this._t(
              "checkout.discountCodeNotCombined",
              'Discount code "{0}" could not be applied with your current discounts.',
              code.toUpperCase(),
            );
          this._messageType = "error";
          await this.refresh();
        } else {
          this._message =
            warnings[0] || this._t("cart.discountApplied", "Applied {0}", code.toUpperCase());
          this._messageType = warnings.length > 0 ? "info" : "success";
          this._discountCode = "";
          await this.refresh();
          dispatchMerchelloEvent(MERCHELLO_EVENTS.CART_UPDATED, {
            source: "mini-cart",
            originId: this._originId,
            action: "discount",
            itemCount: this._basket.itemCount,
            formattedDisplayTotal: this._basket.formattedDisplayTotal || this._basket.formattedTotal || "",
          });
        }
      } else {
        this._message = data.errorMessage || data.message || this._t("cart.invalidCode", "Invalid code");
        this._messageType = "error";
      }
    } catch {
      this._message = this._t("cart.applyDiscountNetworkError", "Unable to apply discount code right now.");
      this._messageType = "error";
    } finally {
      this._applyingDiscount = false;
    }
  }

  private async _removeDiscount(discount: MiniCartAppliedDiscount): Promise<void> {
    if (!discount?.id || discount.isAutomatic || this._removingDiscountId || this._applyingDiscount) {
      return;
    }

    this._removingDiscountId = discount.id;
    this._message = "";
    this._messageType = "info";
    try {
      const res = await fetch(
        this._checkoutApiUrl(`/discount/${encodeURIComponent(discount.id)}`),
        this._requestInit({ method: "DELETE" }),
      );
      const data = (await res.json().catch(() => ({}))) as {
        success?: boolean;
        message?: string;
        errorMessage?: string;
      };
      if (!res.ok || data.success === false) {
        this._message =
          data.errorMessage ||
          data.message ||
          this._t("checkout.discountRemoveError", "Unable to remove discount.");
        this._messageType = "error";
        return;
      }

      this._message = this._t("checkout.discountRemoved", "Discount removed.");
      this._messageType = "success";
      await this.refresh();
      dispatchMerchelloEvent(MERCHELLO_EVENTS.CART_UPDATED, {
        source: "mini-cart",
        originId: this._originId,
        action: "discount-remove",
        itemCount: this._basket.itemCount,
        formattedDisplayTotal: this._basket.formattedDisplayTotal || this._basket.formattedTotal || "",
      });
    } catch {
      this._message = this._t("checkout.discountRemoveRetryError", "Unable to remove discount right now.");
      this._messageType = "error";
    } finally {
      this._removingDiscountId = null;
    }
  }

  private _renderFreeShippingProgress() {
    if (!this.freeShippingThreshold || this.freeShippingThreshold <= 0 || this._basket.isEmpty) {
      return nothing;
    }

    const rate =
      typeof this._basket.exchangeRate === "number" &&
      Number.isFinite(this._basket.exchangeRate) &&
      this._basket.exchangeRate > 0
        ? this._basket.exchangeRate
        : 1;
    const effectiveThreshold = this.freeShippingThreshold * rate;

    const currentAmount =
      this._basket.displayPricesIncTax && this._basket.taxInclusiveDisplaySubTotal != null
        ? this._basket.taxInclusiveDisplaySubTotal
        : (this._basket.displaySubTotal ?? this._basket.subTotal ?? 0);
    const remaining = Math.max(0, effectiveThreshold - currentAmount);
    const percent =
      effectiveThreshold > 0
        ? Math.min(100, Math.max(0, Math.round((currentAmount / effectiveThreshold) * 100)))
        : 100;
    const locale = this._resolveCulture() || undefined;
    const formattedRemaining = this._basket.displayCurrencyCode
      ? formatCurrencyFallback(remaining, this._basket.displayCurrencyCode, locale)
      : `${this._basket.displayCurrencySymbol || ""}${remaining.toLocaleString(locale, {
          minimumFractionDigits: 2,
          maximumFractionDigits: 2,
        })}`;

    return html`
      <div class="shipping-progress" part="shipping-progress">
        <div class="shipping-progress-text">
          ${remaining <= 0
            ? html`<strong>${this._t("cart.freeShippingUnlockedLabel", "Unlocked!")}</strong> ${this._t("cart.freeShippingUnlockedMessage", "You qualify for free shipping.")}`
            : this._t("cart.freeShippingRemaining", "Add {0} more for free shipping.", formattedRemaining)}
        </div>
        <div
          class="shipping-progress-track"
          role="progressbar"
          aria-valuemin="0"
          aria-valuemax="100"
          aria-valuenow=${percent}
          aria-label=${this._t("cart.freeShippingProgressAria", "Free shipping progress")}
        >
          <div class="shipping-progress-bar" style="width: ${percent}%"></div>
        </div>
      </div>
    `;
  }

  override render() {
    const checkoutHref = resolveCheckoutUrl(this.checkoutUrl);
    const basketHref = resolveBasketUrl(this.basketUrl);
    const displaySubTotal =
      this._basket.displayPricesIncTax && this._basket.formattedTaxInclusiveDisplaySubTotal
        ? this._basket.formattedTaxInclusiveDisplaySubTotal
        : (this._basket.formattedDisplaySubTotal || this._basket.formattedSubTotal);
    const displayDiscount =
      this._basket.displayPricesIncTax && this._basket.formattedTaxInclusiveDisplayDiscount
        ? this._basket.formattedTaxInclusiveDisplayDiscount
        : (this._basket.formattedDisplayDiscount || "");
    const hasDiscount =
      (this._basket.displayPricesIncTax && (this._basket.taxInclusiveDisplayDiscount ?? 0) > 0) ||
      (this._basket.displayDiscount ?? 0) > 0;
    const rawPendingCode = this._basket.pendingDiscountCode?.trim() || "";
    const isPendingAlreadyApplied =
      rawPendingCode.length > 0 &&
      (this._basket.appliedDiscounts ?? []).some(
        (d) => typeof d.code === "string" && d.code.trim().toLowerCase() === rawPendingCode.toLowerCase(),
      );
    const visiblePendingDiscountCode =
      rawPendingCode.length > 0 &&
      !isPendingAlreadyApplied &&
      (!this._dismissedPendingDiscountCode ||
        this._dismissedPendingDiscountCode.toLowerCase() !== rawPendingCode.toLowerCase())
        ? rawPendingCode
        : null;

    const hasCustomTriggerLabel = this.hasAttribute("trigger-label") && this.triggerLabel.trim().length > 0;
    const localizedTrigger =
      !hasCustomTriggerLabel && typeof this._strings["cart.trigger"] === "string" && this._strings["cart.trigger"].trim()
        ? this._t("cart.trigger", "Cart ({0})", this._basket.itemCount)
        : null;

    return html`
      ${this.showTrigger
        ? html`
            <button
              type="button"
              class="trigger"
              part="trigger"
              dir=${this._dir}
              aria-label=${this._t("cart.openAriaLabelWithCount", "Open shopping cart ({0} items)", this._basket.itemCount)}
              aria-expanded=${this._open ? "true" : "false"}
              @click=${() => this.toggle()}
            >
              <svg class="trigger-icon" width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.9" aria-hidden="true">
                <path stroke-linecap="round" stroke-linejoin="round" d="M6 7h12l1 13H5L6 7Z" />
                <path stroke-linecap="round" stroke-linejoin="round" d="M9 7a3 3 0 0 1 6 0" />
              </svg>
              ${localizedTrigger
                ? html`<span class="trigger-label" part="badge">${localizedTrigger}</span>`
                : html`
                    <span class="trigger-label">${this.triggerLabel}</span>
                    <span class="trigger-badge ${this._basket.itemCount === 0 ? "is-zero" : ""}" part="badge">
                      (${this._basket.itemCount})
                    </span>
                  `}
            </button>
          `
        : nothing}

      ${this._open
        ? html`
            <div class="overlay" popover="manual" part="overlay">
              <div class="backdrop" part="backdrop" @click=${() => this.close()}></div>
              <aside class="drawer" part="drawer" dir=${this._dir} role="dialog" aria-modal="true" aria-label=${this._t("cart.drawerAriaLabel", "Shopping cart")} tabindex="-1">
              <header class="drawer-header" part="header">
                <h3>${this._t("cart.title", "Your Cart")} (${this._basket.itemCount})</h3>
                <button type="button" class="close-btn" part="close-button" aria-label=${this._t("cart.closeAriaLabel", "Close cart")} @click=${() => this.close()}>×</button>
              </header>

              ${this._renderFreeShippingProgress()}

              <div class="drawer-body" part="body">
                ${this._loading && this._basket.items.length === 0
                  ? html`<p class="muted">${this._t("cart.loading", "Loading cart...")}</p>`
                  : this._loadError && this._basket.items.length === 0
                    ? html`
                        <div class="load-error-state" role="alert">
                          <p class="feedback feedback-error">${this._loadError}</p>
                          <button type="button" class="retry-btn" part="retry-button" @click=${() => void this.refresh()}>
                            ${this._t("checkout.tryAgain", "Try again")}
                          </button>
                        </div>
                      `
                    : this._basket.isEmpty
                      ? html`<p class="muted empty-state">${this._t("cart.empty", "Your cart is empty.")}</p>`
                      : html`
                        ${this._loadError
                          ? html`
                              <div class="load-error-banner" role="alert">
                                <span class="feedback-error">${this._loadError}</span>
                                <button type="button" class="retry-btn" part="retry-button" @click=${() => void this.refresh()}>
                                  ${this._t("checkout.tryAgain", "Try again")}
                                </button>
                              </div>
                            `
                          : nothing}
                        <ul class="items" part="items">
                          ${this._basket.items.map((item) => {
                            const safeImg = resolveSafeImageUrl(item.imageUrl);
                            const title = item.productRootName || item.name;
                            const lineTotal =
                              item.formattedDisplayLineTotalWithAddons ||
                              item.formattedDisplayLineTotal ||
                              item.formattedLineTotal ||
                              "";
                            const isBusy = this._busyItemId === item.id;
                            const uploadedFallback = this._t("checkout.uploadedFile", "Uploaded file");
                            const customPropEntries =
                              item.customProperties && Object.keys(item.customProperties).length > 0
                                ? Object.entries(item.customProperties).map(([k, v]) => {
                                    const label = formatCustomPropertyKey(k);
                                    const fullValue = formatCustomPropertyValue(v, uploadedFallback);
                                    const truncated =
                                      fullValue.length > 140 ? `${fullValue.slice(0, 140).trimEnd()}…` : fullValue;
                                    return { label, displayValue: truncated, fullValue, isTruncated: fullValue.length > 140 };
                                  })
                                : [];
                            return html`
                              <li class="item" part="item">
                                <div class="item-row">
                                  <div class="item-thumb">
                                    ${safeImg
                                      ? html`<img src=${safeImg} alt=${title} loading="lazy" />`
                                      : html`<span class="item-monogram" aria-hidden="true">${getMonogram(title)}</span>`}
                                  </div>
                                  <div class="item-content">
                                    <div class="item-info">
                                      <div class="item-details">
                                        <strong>${title}</strong>
                                        ${item.isAutoAdded && item.autoAddedForProductName
                                          ? html`<div class="item-meta">${this._t("checkout.autoAddedWith", "1 added automatically with {0}", item.autoAddedForProductName)}</div>`
                                          : nothing}
                                        ${item.isSubscription
                                          ? html`
                                              <div class="item-meta">
                                                ${item.sellingPlanName || this._t("cart.subscriptionLabel", "Subscription")}
                                                ${item.subscriptionTrialDays && item.subscriptionTrialDays > 0
                                                  ? ` • ${this._t("checkout.freeTrialDays", "{0}-day free trial", item.subscriptionTrialDays)}`
                                                  : ""}
                                                ${item.isZeroUpfrontTrial && item.formattedDisplayRecurringLineTotal
                                                  ? ` • ${this._t("cart.thenRecurring", "then {0}", item.formattedDisplayRecurringLineTotal)}`
                                                  : ""}
                                                ${item.renewalShipping === "Free"
                                                  ? ` • ${this._t("checkout.renewalFreeShipping", "Free shipping on renewals")}`
                                                  : item.renewalShipping === "Charged"
                                                    ? ` • ${this._t("checkout.renewalPlusShipping", "Plus shipping on each renewal")}`
                                                    : ""}
                                              </div>
                                            `
                                          : nothing}
                                        ${(() => {
                                          const backorderLabel = this._getBackorderLabel(item);
                                          return backorderLabel
                                            ? html`<div class="item-backorder-badge" role="note">${backorderLabel}</div>`
                                            : nothing;
                                        })()}
                                        ${item.selectedOptions && item.selectedOptions.length > 0
                                          ? html`<div class="item-meta">${item.selectedOptions.map((o) => `${o.optionName ?? ""}: ${o.valueName ?? ""}`).join(" • ")}</div>`
                                          : nothing}
                                        ${customPropEntries.length > 0
                                          ? html`
                                              <div class="item-meta item-custom-props">
                                                ${customPropEntries.map(
                                                  (entry, idx) => html`
                                                    <span title=${entry.isTruncated ? entry.fullValue : nothing}>
                                                      ${entry.label}: ${entry.displayValue}${idx < customPropEntries.length - 1 ? " • " : ""}
                                                    </span>
                                                  `,
                                                )}
                                              </div>
                                            `
                                          : nothing}
                                      </div>
                                      <span class="item-price">${lineTotal}</span>
                                    </div>
                                    <div class="qty-row">
                                      <button type="button" ?disabled=${isBusy} aria-label=${this._t("cart.decreaseQuantityFor", "Decrease quantity for {0}", title)} @click=${() => void this._updateQty(item.id, item.quantity - 1)}>−</button>
                                      <span>${item.quantity}</span>
                                      <button type="button" ?disabled=${isBusy} aria-label=${this._t("cart.increaseQuantityFor", "Increase quantity for {0}", title)} @click=${() => void this._updateQty(item.id, item.quantity + 1)}>+</button>
                                      <button type="button" class="remove" ?disabled=${isBusy} @click=${() => void this._removeItem(item.id)}>${this._t("cart.remove", "Remove")}</button>
                                    </div>
                                  </div>
                                </div>
                              </li>
                            `;
                          })}
                        </ul>

                        ${this.showPromoCode
                          ? html`
                              <form class="promo-row" part="promo-form" @submit=${(e: Event) => void this._applyDiscount(e)}>
                                <input
                                  placeholder=${this._t("cart.discountCodePlaceholder", "Discount code")}
                                  aria-label=${this._t("cart.discountCodePlaceholder", "Discount code")}
                                  ?disabled=${this._applyingDiscount || Boolean(this._removingDiscountId)}
                                  .value=${this._discountCode}
                                  @input=${(e: Event) => (this._discountCode = (e.target as HTMLInputElement).value)}
                                />
                                <button type="submit" ?disabled=${this._applyingDiscount || Boolean(this._removingDiscountId)}>
                                  ${this._applyingDiscount
                                    ? this._t("checkout.applying", "Applying...")
                                    : this._t("cart.apply", "Apply")}
                                </button>
                              </form>
                            `
                          : nothing}
                        ${this._basket.appliedDiscounts && this._basket.appliedDiscounts.length > 0
                          ? html`
                              <div class="discount-chips" part="discounts">
                                ${this._basket.appliedDiscounts.map((discount) => {
                                  const label = discount.code || discount.name;
                                  const tooltip =
                                    discount.code && discount.name && discount.code !== discount.name
                                      ? discount.name
                                      : nothing;
                                  const isRemoving = this._removingDiscountId === discount.id;
                                  const isAnyDiscountBusy = Boolean(this._removingDiscountId) || this._applyingDiscount;
                                  return html`
                                    <span class="discount-chip" part="discount-chip">
                                      <svg class="discount-chip-icon" width="13" height="13" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" aria-hidden="true">
                                        <path stroke-linecap="round" stroke-linejoin="round" d="M7 7h.01M7 3h5c.512 0 1.024.195 1.414.586l7 7a2 2 0 0 1 0 2.828l-7 7a2 2 0 0 1-2.828 0l-7-7A1.994 1.994 0 0 1 3 12V7a4 4 0 0 1 4-4Z" />
                                      </svg>
                                      <span class="discount-chip-label" title=${tooltip}>${label}</span>
                                      ${discount.amount > 0 && discount.formattedAmount
                                        ? html`<span class="discount-chip-amount">-${discount.formattedAmount}</span>`
                                        : nothing}
                                      ${discount.isAutomatic
                                        ? html`<span class="discount-chip-auto">(${this._t("checkout.auto", "Auto")})</span>`
                                        : html`
                                            <button
                                              type="button"
                                              class="discount-chip-remove"
                                              part="discount-remove"
                                              ?disabled=${isAnyDiscountBusy}
                                              aria-busy=${isRemoving ? "true" : nothing}
                                              aria-label=${this._t("checkout.removeDiscountAria", "Remove discount {0}", label)}
                                              @click=${() => void this._removeDiscount(discount)}
                                            >${isRemoving ? "…" : "×"}</button>
                                          `}
                                    </span>
                                  `;
                                })}
                              </div>
                            `
                          : nothing}
                        ${visiblePendingDiscountCode
                          ? html`
                              <div class="pending-discount-banner" part="pending-discount" role="status">
                                <span>
                                  ${this._t(
                                    "checkout.pendingDiscountCodeNotice",
                                    'Discount code "{0}" will apply automatically once eligibility requirements are met.',
                                    visiblePendingDiscountCode,
                                  )}
                                </span>
                                <button
                                  type="button"
                                  class="pending-discount-dismiss"
                                  aria-label=${this._t("checkout.dismissPendingDiscountAria", "Dismiss discount code notice")}
                                  @click=${() => {
                                    this._dismissedPendingDiscountCode = visiblePendingDiscountCode;
                                  }}
                                >×</button>
                              </div>
                            `
                          : nothing}
                        ${this._message
                          ? html`
                              <p
                                class="feedback ${this._messageType === "error" ? "feedback-error" : this._messageType === "success" ? "feedback-success" : "muted"}"
                                role=${this._messageType === "error" ? "alert" : "status"}
                              >
                                ${visiblePendingDiscountCode
                          ? html`
                              <div class="pending-discount-banner" part="pending-discount" role="status">
                                <span>
                                  ${this._t(
                                    "checkout.pendingDiscountCodeNotice",
                                    'Discount code "{0}" will apply automatically once eligibility requirements are met.',
                                    visiblePendingDiscountCode,
                                  )}
                                </span>
                                <button
                                  type="button"
                                  class="pending-discount-dismiss"
                                  aria-label=${this._t("checkout.dismissPendingDiscountAria", "Dismiss discount code notice")}
                                  @click=${() => {
                                    this._dismissedPendingDiscountCode = visiblePendingDiscountCode;
                                  }}
                                >×</button>
                              </div>
                            `
                          : nothing}
                        ${this._message}
                              </p>
                            `
                          : nothing}
                      `}
              </div>

              ${!this._basket.isEmpty
                ? html`
                    <footer class="drawer-footer" part="footer">
                      ${displaySubTotal && hasDiscount
                        ? html`
                            <div class="summary-row">
                              <span>${this._t("cart.subtotal", "Subtotal")}</span>
                              <span>${displaySubTotal}</span>
                            </div>
                            <div class="summary-row discount">
                              <span>${this._t("cart.discount", "Discount")}</span>
                              <span>-${displayDiscount}</span>
                            </div>
                          `
                        : nothing}
                      <div class="total-row">
                        <span>${this._t("cart.total", "Total")}</span>
                        <strong>${this._basket.formattedDisplayTotal || this._basket.formattedTotal || ""}</strong>
                      </div>
                      ${this._basket.displayPricesIncTax && this._basket.taxIncludedMessage
                        ? html`<p class="tax-included-note">${this._basket.taxIncludedMessage}</p>`
                        : nothing}
                      <a class="checkout-btn" part="checkout-button" href=${checkoutHref}>${this._t("cart.checkout", "Proceed to Checkout")}</a>
                      ${basketHref
                        ? html`<a class="basket-link" part="basket-link" href=${basketHref}>${this._t("cart.viewFullBasket", "View Full Basket")}</a>`
                        : nothing}
                    </footer>
                  `
                : nothing}
              </aside>
            </div>
          `
        : nothing}
    `;
  }

  static override readonly styles = css`
    :host {
      display: inline-block;
      font-family: var(--merchello-font, system-ui, -apple-system, sans-serif);
      color: var(--merchello-ink, #111827);
    }
    .trigger {
      display: inline-flex;
      align-items: center;
      gap: 6px;
      padding: 8px 14px;
      border-radius: var(--merchello-radius-pill, 999px);
      border: 1px solid var(--merchello-border, #d1d5db);
      background: var(--merchello-bg, #ffffff);
      color: var(--merchello-ink, #111827);
      cursor: pointer;
      font: inherit;
      font-size: 0.9rem;
      font-weight: 600;
      line-height: 1.2;
      transition: background-color 150ms ease, border-color 150ms ease;
    }
    .trigger:hover {
      border-color: var(--merchello-accent, #111827);
    }
    .trigger-icon { flex-shrink: 0; }
    @media (max-width: 480px) {
      .trigger {
        padding: 7px 10px;
        gap: 4px;
        font-size: 0.85rem;
      }
      .trigger-label:not([part="badge"]) {
        position: absolute;
        width: 1px;
        height: 1px;
        padding: 0;
        margin: -1px;
        overflow: hidden;
        clip: rect(0, 0, 0, 0);
        white-space: nowrap;
        border: 0;
      }
    }
    .overlay {
      position: fixed;
      inset: 0;
      width: 100vw;
      height: 100vh;
      height: 100dvh;
      max-width: none;
      max-height: none;
      margin: 0;
      padding: 0;
      border: 0;
      background: transparent;
      overflow: visible;
      z-index: 9998;
    }
    .backdrop {
      position: fixed;
      inset: 0;
      background: rgba(0, 0, 0, 0.42);
      z-index: 9998;
    }
    .drawer {
      position: fixed;
      inset-block: 0;
      inset-inline-end: 0;
      width: min(420px, 94vw);
      background: var(--merchello-bg, #ffffff);
      color: var(--merchello-ink, #111827);
      z-index: 9999;
      display: flex;
      flex-direction: column;
      box-shadow: -8px 0 28px rgba(0, 0, 0, 0.16);
    }
    .drawer[dir="rtl"] {
      box-shadow: 8px 0 28px rgba(0, 0, 0, 0.16);
    }
    .drawer-header, .drawer-footer {
      padding: 16px 20px;
      border-bottom: 1px solid var(--merchello-border, #e5e7eb);
    }
    .drawer-header { display: flex; justify-content: space-between; align-items: center; }
    .drawer-header h3 { margin: 0; font-size: 1.05rem; }
    .close-btn {
      border: none;
      background: transparent;
      color: inherit;
      font-size: 1.5rem;
      line-height: 1;
      padding: 4px 8px;
      cursor: pointer;
    }
    .shipping-progress {
      padding: 10px 20px;
      background: var(--merchello-surface-subtle, #f9fafb);
      border-bottom: 1px solid var(--merchello-border, #e5e7eb);
      font-size: 0.84rem;
    }
    .shipping-progress-text { margin-bottom: 6px; }
    .shipping-progress-track {
      height: 6px;
      border-radius: 999px;
      background: var(--merchello-border, #e5e7eb);
      overflow: hidden;
    }
    .shipping-progress-bar {
      height: 100%;
      background: var(--merchello-success, #0f6d43);
      transition: width 220ms ease;
    }
    .drawer-body { flex: 1; overflow-y: auto; padding: 16px 20px; }
    .drawer-footer { border-bottom: none; border-top: 1px solid var(--merchello-border, #e5e7eb); }
    .items { list-style: none; padding: 0; margin: 0; display: grid; gap: 14px; }
    .item { border-bottom: 1px solid var(--merchello-border-subtle, #f3f4f6); padding-bottom: 14px; }
    .item-row { display: flex; gap: 12px; align-items: flex-start; }
    .item-thumb {
      width: 56px;
      height: 56px;
      border-radius: 8px;
      overflow: hidden;
      background: var(--merchello-surface-subtle, #f3f4f6);
      display: flex;
      align-items: center;
      justify-content: center;
      flex-shrink: 0;
    }
    .item-thumb img { width: 100%; height: 100%; object-fit: cover; display: block; }
    .item-monogram { font-size: 0.85rem; font-weight: 700; color: var(--merchello-muted, #6b7280); }
    .item-content { flex: 1; min-width: 0; }
    .item-details { min-width: 0; }
    .item-info { display: flex; justify-content: space-between; gap: 8px; align-items: flex-start; }
    .item-price { font-weight: 600; white-space: nowrap; }
    .item-meta {
      color: var(--merchello-muted, #6b7280);
      font-size: 0.8rem;
      margin-top: 2px;
      overflow-wrap: anywhere;
      word-break: break-word;
    }
    .item-backorder-badge {
      display: inline-flex;
      align-items: center;
      margin-top: 4px;
      padding: 2px 8px;
      border-radius: 999px;
      background: #8a6500;
      color: #ffffff;
      font-size: 0.72rem;
      font-weight: 600;
      line-height: 1.3;
    }
    .qty-row { display: flex; align-items: center; gap: 8px; margin-top: 8px; }
    .qty-row button {
      min-width: 36px;
      min-height: 36px;
      display: inline-flex;
      align-items: center;
      justify-content: center;
      padding: 4px 10px;
      border: 1px solid var(--merchello-border, #d1d5db);
      background: var(--merchello-bg, #ffffff);
      color: inherit;
      border-radius: 6px;
      cursor: pointer;
    }
    .qty-row button:disabled { opacity: 0.55; cursor: not-allowed; }
    .qty-row .remove {
      margin-inline-start: auto;
      color: var(--merchello-danger, #b91c1c);
      border-color: color-mix(in srgb, var(--merchello-danger, #b91c1c) 35%, var(--merchello-border, #e5e7eb));
      font-size: 0.82rem;
    }
    .promo-row { display: flex; gap: 8px; margin-top: 16px; }
    .promo-row input {
      flex: 1;
      min-width: 0;
      padding: 8px 10px;
      border: 1px solid var(--merchello-border, #d1d5db);
      border-radius: 6px;
      background: var(--merchello-bg, #ffffff);
      color: inherit;
      font: inherit;
    }
    .promo-row button {
      padding: 8px 14px;
      border: 1px solid var(--merchello-border, #d1d5db);
      border-radius: 6px;
      background: var(--merchello-surface-subtle, #f9fafb);
      color: inherit;
      cursor: pointer;
      font: inherit;
      font-weight: 600;
    }
    .promo-row button:disabled { opacity: 0.55; cursor: not-allowed; }
    .discount-chips {
      display: flex;
      flex-wrap: wrap;
      gap: 6px;
      margin-top: 10px;
    }
    .discount-chip {
      display: inline-flex;
      align-items: center;
      gap: 5px;
      padding: 4px 10px;
      border-radius: var(--merchello-radius-pill, 999px);
      background: var(--merchello-surface-subtle, #f3f4f6);
      border: 1px solid var(--merchello-border, #e5e7eb);
      font-size: 0.78rem;
      font-weight: 500;
      color: var(--merchello-ink, #111827);
    }
    .discount-chip-icon {
      color: var(--merchello-muted, #6b7280);
      flex-shrink: 0;
    }
    .discount-chip-amount {
      color: var(--merchello-success, #0f6d43);
      font-weight: 700;
    }
    .discount-chip-auto {
      font-size: 0.7rem;
      color: var(--merchello-muted, #6b7280);
      text-transform: uppercase;
      letter-spacing: 0.03em;
    }
    .discount-chip-remove {
      display: inline-flex;
      align-items: center;
      justify-content: center;
      min-width: 24px;
      min-height: 24px;
      margin-inline-start: 2px;
      padding: 0;
      border: none;
      background: transparent;
      color: var(--merchello-muted, #6b7280);
      font-size: 1rem;
      line-height: 1;
      cursor: pointer;
      border-radius: 999px;
    }
    .discount-chip-remove:hover:not(:disabled) {
      color: var(--merchello-danger, #b91c1c);
      background: color-mix(in srgb, var(--merchello-danger, #b91c1c) 10%, transparent);
    }
    .discount-chip-remove:disabled {
      opacity: 0.45;
      cursor: not-allowed;
    }
    .trigger:focus-visible,
    .close-btn:focus-visible,
    .qty-row button:focus-visible,
    .promo-row input:focus-visible,
    .promo-row button:focus-visible,
    .discount-chip-remove:focus-visible,
    .pending-discount-dismiss:focus-visible,
    .retry-btn:focus-visible,
    .checkout-btn:focus-visible,
    .basket-link:focus-visible {
      outline: 2px solid var(--merchello-accent, #111827);
      outline-offset: 2px;
    }
    .pending-discount-banner {
      display: flex;
      align-items: flex-start;
      justify-content: space-between;
      gap: 8px;
      margin-top: 10px;
      padding: 9px 11px;
      border-radius: var(--merchello-radius, 8px);
      border: 1px solid var(--merchello-border, #e5e7eb);
      background: var(--merchello-surface-subtle, #f9fafb);
      color: var(--merchello-ink, #111827);
      font-size: 0.82rem;
      line-height: 1.4;
    }
    .pending-discount-dismiss {
      flex-shrink: 0;
      display: inline-flex;
      align-items: center;
      justify-content: center;
      min-width: 24px;
      min-height: 24px;
      padding: 0;
      border: none;
      border-radius: 999px;
      background: transparent;
      color: var(--merchello-muted, #6b7280);
      font-size: 1rem;
      line-height: 1;
      cursor: pointer;
    }
    .pending-discount-dismiss:hover {
      color: var(--merchello-ink, #111827);
    }
    .load-error-state {
      text-align: center;
      padding: 24px 8px;
      display: flex;
      flex-direction: column;
      align-items: center;
      gap: 10px;
    }
    .load-error-banner {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: 10px;
      padding: 10px 12px;
      margin-bottom: 12px;
      border-radius: var(--merchello-radius, 8px);
      border: 1px solid color-mix(in srgb, var(--merchello-danger, #b91c1c) 30%, transparent);
      background: color-mix(in srgb, var(--merchello-danger, #b91c1c) 8%, transparent);
      font-size: 0.85rem;
    }
    .retry-btn {
      padding: 6px 14px;
      border: 1px solid var(--merchello-border, #d1d5db);
      border-radius: var(--merchello-radius, 6px);
      background: var(--merchello-bg, #ffffff);
      color: var(--merchello-ink, #111827);
      font: inherit;
      font-size: 0.84rem;
      font-weight: 600;
      cursor: pointer;
    }
    .retry-btn:hover {
      border-color: var(--merchello-accent, #111827);
    }
    .feedback { font-size: 0.88rem; margin: 10px 0 0; }
    .feedback-error { color: var(--merchello-danger, #b91c1c); font-weight: 500; }
    .feedback-success { color: var(--merchello-success, #0f6d43); font-weight: 500; }
    .summary-row {
      display: flex;
      justify-content: space-between;
      font-size: 0.9rem;
      color: var(--merchello-muted, #6b7280);
      margin-bottom: 6px;
    }
    .summary-row.discount { color: var(--merchello-success, #0f6d43); }
    .total-row { display: flex; justify-content: space-between; font-size: 1.05rem; margin-bottom: 12px; }
    .tax-included-note {
      margin: -6px 0 12px;
      font-size: 0.78rem;
      color: var(--merchello-muted, #6b7280);
      text-align: end;
    }
    .checkout-btn {
      display: block;
      text-align: center;
      padding: 12px;
      border-radius: var(--merchello-radius, 8px);
      background: var(--merchello-accent, #111827);
      color: var(--merchello-accent-contrast, #ffffff);
      text-decoration: none;
      font-weight: 600;
    }
    .basket-link {
      display: block;
      text-align: center;
      margin-top: 8px;
      padding: 8px;
      font-size: 0.88rem;
      color: var(--merchello-ink, #111827);
      text-decoration: underline;
    }
    .muted { color: var(--merchello-muted, #6b7280); font-size: 0.9rem; }
    .empty-state { text-align: center; padding: 28px 0; }
  `;
}

defineCustomElement("merchello-mini-cart", MerchelloMiniCartElement);

declare global {
  interface HTMLElementTagNameMap {
    "merchello-mini-cart": MerchelloMiniCartElement;
  }
}
