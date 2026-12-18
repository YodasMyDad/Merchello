import { LitElement, html, css, nothing } from "lit";
import { property, state } from "lit/decorators.js";
import {
  MERCHELLO_EVENTS,
  booleanAttrConverter,
  buildRequestInit,
  createWidgetInstanceId,
  defineCustomElement,
  dispatchMerchelloEvent,
  fetchWidgetLocalization,
  formatWidgetString,
  getMonogram,
  resolveProductUrl,
  resolveSafeImageUrl,
  resolveStoreKey,
  resolveWidgetCulture,
  resolveWidgetDirection,
  shouldFetchWidgetLocalization,
} from "./widget-utils.js";

export interface GridProductItem {
  id: string;
  defaultVariantId?: string | null;
  name: string;
  rootUrl?: string | null;
  sku?: string | null;
  imageUrl?: string | null;
  minPrice: number;
  maxPrice: number;
  formattedMinPrice?: string | null;
  formattedMaxPrice?: string | null;
  compareAtPrice?: number | null;
  formattedCompareAtPrice?: string | null;
  onSale?: boolean;
  discountPercentage?: number | null;
  pricesIncludeTax?: boolean;
  inStock: boolean;
  isDigitalProduct?: boolean;
  isSubscriptionProduct?: boolean;
  isBundle?: boolean;
  productTypeName?: string | null;
  variantCount?: number;
  hasRequiredOptions?: boolean;
}

export interface GridCollectionHeader {
  id: string;
  name: string;
  slug: string;
  description?: string | null;
  imageUrl?: string | null;
  productCount: number;
}

export class MerchelloProductGridElement extends LitElement {
  @property({ type: String, attribute: "api-base" })
  public apiBase = "/api/merchello/storefront/catalog";

  @property({ type: String, attribute: "storefront-api-base" })
  public storefrontApiBase = "/api/merchello/storefront";

  @property({ type: String, attribute: "collection-slug" })
  public collectionSlug = "";

  @property({ type: String, attribute: "collection-id" })
  public collectionId = "";

  @property({ type: String, attribute: "product-type" })
  public productType = "";

  @property({ type: String })
  public query = "";

  @property({ type: String, attribute: "sort-by" })
  public sortBy = "";

  @property({ type: Boolean, attribute: "show-collection-header", converter: booleanAttrConverter })
  public showCollectionHeader = false;

  @property({ type: Number, attribute: "page-size" })
  public pageSize = 8;

  @property({ type: Number })
  public page = 1;

  @property({ type: Boolean, attribute: "show-pagination", converter: booleanAttrConverter })
  public showPagination = true;

  @property({ type: Number })
  public columns = 4;

  @property({ type: Boolean, attribute: "in-stock-only", converter: booleanAttrConverter })
  public inStockOnly = false;

  @property({ type: Boolean, attribute: "show-add-to-cart", converter: booleanAttrConverter })
  public showAddToCart = true;

  @property({ type: Boolean, attribute: "open-cart-on-add", converter: booleanAttrConverter })
  public openCartOnAdd = true;

  @property({ type: String, attribute: "empty-message" })
  public emptyMessage = "No products available right now.";

  @property({ type: String, attribute: "store-key" })
  public storeKey = "";

  @property({ type: String, attribute: "store-prefix" })
  public storePrefix = "";

  @property({ type: String })
  public credentials: RequestCredentials = "same-origin";

  @property({ type: String })
  public culture = "";

  @state() private _loading = true;
  @state() private _errorMessage = "";
  @state() private _addError = "";
  @state() private _items: GridProductItem[] = [];
  @state() private _collectionHeader: GridCollectionHeader | null = null;
  @state() private _currentPage = 1;
  @state() private _totalPages = 1;
  @state() private _totalItems = 0;

  public get currentPage(): number {
    return this._currentPage;
  }

  public get totalPages(): number {
    return this._totalPages;
  }

  public get totalItems(): number {
    return this._totalItems;
  }
  @state() private _addingProductId: string | null = null;
  @state() private _addedProductId: string | null = null;
  @state() private _liveAnnouncement = "";
  @state() private _strings: Record<string, string> = {};
  @state() private _dir: "ltr" | "rtl" = "ltr";

  private readonly _originId = createWidgetInstanceId("product-grid");
  private _initialized = false;
  private _hasLoadedOnce = false;
  private _pendingPageChangeFeedback = false;
  private _refreshScheduled = false;
  private _scheduledRefreshToken = 0;
  private _refreshRequestId = 0;
  private _refreshAbortController: AbortController | null = null;
  private _addedTimer: ReturnType<typeof setTimeout> | null = null;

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

  private readonly _onLocaleChanged = (): void => {
    this._scheduleRefresh();
  };

  override connectedCallback(): void {
    super.connectedCallback();
    this._currentPage = Math.max(1, Math.floor(this.page || 1));
    window.addEventListener(MERCHELLO_EVENTS.COUNTRY_CHANGED, this._onLocaleChanged);
    window.addEventListener(MERCHELLO_EVENTS.CURRENCY_CHANGED, this._onLocaleChanged);
    void this._loadLocalization();
    void this.refresh();
  }

  private async _loadLocalization(): Promise<void> {
    this._dir = resolveWidgetDirection(this.culture);
    if (!shouldFetchWidgetLocalization(this.culture)) return;
    const res = await fetchWidgetLocalization(this.storefrontApiBase, this.culture, resolveStoreKey(this.storeKey), this.credentials);
    if (res) {
      this._strings = res.strings;
      this._dir = res.direction;
    }
  }

  private _t(key: string, fallback: string, ...args: Array<string | number>): string {
    return formatWidgetString(this._strings, key, fallback, ...args);
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    window.removeEventListener(MERCHELLO_EVENTS.COUNTRY_CHANGED, this._onLocaleChanged);
    window.removeEventListener(MERCHELLO_EVENTS.CURRENCY_CHANGED, this._onLocaleChanged);
    this._refreshScheduled = false;
    this._scheduledRefreshToken += 1;
    this._refreshAbortController?.abort();
    this._refreshAbortController = null;
    if (this._addedTimer) {
      clearTimeout(this._addedTimer);
      this._addedTimer = null;
    }
  }

  override updated(changed: Map<string, unknown>): void {
    if (!this._initialized) {
      this._initialized = true;
      return;
    }
    if (changed.has("culture")) {
      void this._loadLocalization();
    }
    const reloadProps = ["collectionSlug", "collectionId", "productType", "query", "sortBy", "pageSize", "inStockOnly", "storeKey", "culture", "showCollectionHeader"];
    if (reloadProps.some((p) => changed.has(p)) && this.isConnected) {
      this._currentPage = 1;
      this.page = 1;
      void this.refresh();
      return;
    }
    if (changed.has("page") && this.isConnected) {
      const target = Math.max(1, Math.floor(this.page || 1));
      if (target !== this._currentPage) {
        this._currentPage = target;
        void this.refresh();
      }
    }
  }

  public async goToPage(targetPage: number): Promise<void> {
    const normalized = Math.max(1, Math.floor(targetPage));
    if (!this._hasLoadedOnce) {
      this._currentPage = normalized;
      this.page = normalized;
      this._pendingPageChangeFeedback = true;
      await this.refresh();
      return;
    }

    const clamped = Math.min(Math.max(1, this._totalPages), normalized);
    if (clamped === this._currentPage || this._loading) {
      return;
    }

    this._currentPage = clamped;
    this.page = clamped;
    this._pendingPageChangeFeedback = true;
    await this.refresh();
  }

  public async refresh(): Promise<void> {
    this._refreshScheduled = false;
    this._scheduledRefreshToken += 1;
    const requestId = ++this._refreshRequestId;
    this._refreshAbortController?.abort();
    const controller = new AbortController();
    this._refreshAbortController = controller;

    this._loading = true;
    this._errorMessage = "";
    this._addError = "";

    const effectivePageSize = Math.min(48, Math.max(1, this.pageSize || 8));
    const requestedPage = Math.max(1, this._currentPage);
    const base = this.apiBase.replace(/\/+$/, "");
    const params = new URLSearchParams();
    params.set("page", String(requestedPage));
    params.set("pageSize", String(effectivePageSize));
    const slug = this.collectionSlug?.trim() || "";
    const collectionTarget = slug || this.collectionId?.trim() || "";
    const hasExplicitSort = Boolean(this.sortBy?.trim());
    if (hasExplicitSort) {
      params.set("sortBy", this.sortBy.trim());
    } else if (!collectionTarget) {
      params.set("sortBy", "name-asc");
    }
    if (this.query?.trim()) params.set("q", this.query.trim());
    if (this.inStockOnly) params.set("inStockOnly", "true");
    if (this.productType?.trim()) params.set("productTypeAlias", this.productType.trim());
    const culture = resolveWidgetCulture(this.culture);
    if (culture) params.set("culture", culture);

    const url = collectionTarget
      ? `${base}/collections/${encodeURIComponent(collectionTarget)}/products?${params.toString()}`
      : `${base}/products?${params.toString()}`;

    let headerPromise: Promise<GridCollectionHeader | null> = Promise.resolve(null);
    if (this.showCollectionHeader && collectionTarget) {
      const headerParams = new URLSearchParams();
      if (culture) headerParams.set("culture", culture);
      const headerUrl = `${base}/collections/${encodeURIComponent(collectionTarget)}${headerParams.toString() ? `?${headerParams.toString()}` : ""}`;
      headerPromise = fetch(
        headerUrl,
        buildRequestInit(resolveStoreKey(this.storeKey), this.credentials, { signal: controller.signal }),
      )
        .then((r) => (r.ok ? (r.json() as Promise<GridCollectionHeader>) : null))
        .catch(() => null);
    } else {
      this._collectionHeader = null;
    }

    try {
      const [res, headerData] = await Promise.all([
        fetch(
          url,
          buildRequestInit(resolveStoreKey(this.storeKey), this.credentials, { signal: controller.signal }),
        ),
        headerPromise,
      ]);
      if (requestId !== this._refreshRequestId || controller.signal.aborted) {
        return;
      }
      if (this.showCollectionHeader && collectionTarget) {
        this._collectionHeader = headerData;
      }
      if (!res.ok) {
        this._errorMessage =
          res.status === 404
            ? this._t("widget.collectionNotFound", "Collection not found.")
            : this._t("widget.unableToLoadProducts", "Unable to load products.");
        this._items = [];
        return;
      }
      const data = (await res.json()) as {
        items?: GridProductItem[];
        pageIndex?: number;
        page?: number;
        totalPages?: number;
        totalItems?: number;
        totalCount?: number;
      };
      if (requestId !== this._refreshRequestId || controller.signal.aborted) {
        return;
      }
      this._items = data.items ?? [];
      const resolvedTotalItems = data.totalItems ?? data.totalCount ?? this._items.length;
      const resolvedTotalPages =
        typeof data.totalPages === "number" && Number.isFinite(data.totalPages) && data.totalPages > 0
          ? Math.floor(data.totalPages)
          : resolvedTotalItems > 0
            ? Math.max(1, Math.ceil(resolvedTotalItems / effectivePageSize))
            : 1;
      const resolvedPage = data.pageIndex ?? data.page ?? requestedPage;
      this._totalItems = Math.max(0, resolvedTotalItems);
      this._totalPages = resolvedTotalPages;
      this._currentPage = Math.min(resolvedTotalPages, Math.max(1, Math.floor(resolvedPage || 1)));
      this.page = this._currentPage;
      this._hasLoadedOnce = true;

      if (this._pendingPageChangeFeedback) {
        this._pendingPageChangeFeedback = false;
        this._liveAnnouncement = this._t("widget.pageOf", "Page {0} of {1}", this._currentPage, this._totalPages);
        const activeInside = this.shadowRoot?.activeElement as HTMLElement | null;
        void this.updateComplete.then(() => {
          if (!this.isConnected) return;
          if (typeof this.getBoundingClientRect === "function" && typeof this.scrollIntoView === "function") {
            const rect = this.getBoundingClientRect();
            if (rect.top < 0) {
              this.scrollIntoView({ behavior: "smooth", block: "nearest" });
            }
          }
          if (activeInside && (!activeInside.isConnected || (activeInside as HTMLButtonElement).disabled)) {
            const currentBtn = this.shadowRoot?.querySelector<HTMLElement>(".page-btn.is-current");
            const firstLink = this.shadowRoot?.querySelector<HTMLElement>(".title a");
            (currentBtn ?? firstLink)?.focus();
          }
        });
      }
    } catch (err) {
      if (err instanceof DOMException && err.name === "AbortError") {
        return;
      }
      if (requestId === this._refreshRequestId) {
        this._pendingPageChangeFeedback = false;
        this._errorMessage = this._t("widget.networkErrorLoadProducts", "Network error loading products.");
        this._items = [];
      }
    } finally {
      if (requestId === this._refreshRequestId) {
        this._loading = false;
      }
    }
  }

  private async _quickAdd(item: GridProductItem): Promise<void> {
    const variantId = item.defaultVariantId;
    if (!variantId || this._addingProductId) return;

    this._addingProductId = variantId;
    this._addError = "";
    try {
      const res = await fetch(
        `${this.storefrontApiBase.replace(/\/+$/, "")}/basket/add`,
        buildRequestInit(resolveStoreKey(this.storeKey), this.credentials, {
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({ productId: variantId, quantity: 1 }),
        }),
      );
      const data = (await res.json().catch(() => ({}))) as {
        success?: boolean;
        message?: string;
        errorMessage?: string;
        itemCount?: number;
        total?: number;
        displayTotal?: number;
        formattedDisplayTotal?: string;
        formattedTotal?: string;
      };
      if (!res.ok || data.success === false) {
        this._addError = data.errorMessage || data.message || this._t("widget.unableToAddToCart", "Unable to add item to cart.");
        return;
      }

      this._addedProductId = variantId;
      this._liveAnnouncement = this._t("checkout.itemAddedAnnouncement", "{0} added to your order.", item.name);
      if (this._addedTimer) clearTimeout(this._addedTimer);
      this._addedTimer = setTimeout(() => {
        this._addedTimer = null;
        if (this._addedProductId === variantId) {
          this._addedProductId = null;
        }
      }, 1600);
      dispatchMerchelloEvent(MERCHELLO_EVENTS.CART_UPDATED, {
        source: "product-grid",
        originId: this._originId,
        action: "add",
        productId: variantId,
        itemCount: data.itemCount,
        total: data.displayTotal ?? data.total,
        formattedDisplayTotal: data.formattedDisplayTotal ?? data.formattedTotal,
        openCart: this.openCartOnAdd,
      });
      if (this.openCartOnAdd) {
        dispatchMerchelloEvent(MERCHELLO_EVENTS.OPEN_CART, {
          source: "product-grid",
          originId: this._originId,
        });
      }
    } catch {
      this._addError = this._t("widget.networkErrorAddToCart", "Network error adding item to cart.");
    } finally {
      this._addingProductId = null;
    }
  }

  private _renderPrice(item: GridProductItem): string {
    if (item.formattedMinPrice && item.minPrice !== item.maxPrice) {
      return this._t("widget.fromPrice", "From {0}", item.formattedMinPrice);
    }
    return item.formattedMinPrice || "";
  }

  private _getPaginationPages(): Array<number | "ellipsis"> {
    const total = this._totalPages;
    const current = this._currentPage;
    if (total <= 7) {
      return Array.from({ length: total }, (_, idx) => idx + 1);
    }

    const pages: Array<number | "ellipsis"> = [1];
    const start = Math.max(2, current - 1);
    const end = Math.min(total - 1, current + 1);

    if (start > 2) {
      pages.push("ellipsis");
    }
    for (let p = start; p <= end; p++) {
      pages.push(p);
    }
    if (end < total - 1) {
      pages.push("ellipsis");
    }
    pages.push(total);
    return pages;
  }

  private _renderPagination() {
    if (!this.showPagination || this._totalPages <= 1) {
      return nothing;
    }

    const pages = this._getPaginationPages();
    return html`
      <nav
        class="pagination"
        part="pagination"
        dir=${this._dir}
        aria-label=${this._t("widget.paginationAria", "Product pagination")}
      >
        <button
          type="button"
          class="page-btn"
          part="page-button"
          ?disabled=${this._currentPage <= 1 || this._loading}
          @click=${() => void this.goToPage(this._currentPage - 1)}
        >
          ${this._t("widget.previousPage", "Previous")}
        </button>

        <div class="page-numbers">
          ${pages.map((entry) =>
            entry === "ellipsis"
              ? html`<span class="page-ellipsis" aria-hidden="true">…</span>`
              : html`
                  <button
                    type="button"
                    class="page-btn ${entry === this._currentPage ? "is-current" : ""}"
                    part="page-button"
                    aria-label=${this._t("widget.goToPage", "Go to page {0}", entry)}
                    aria-current=${entry === this._currentPage ? "page" : nothing}
                    ?disabled=${this._loading}
                    @click=${() => void this.goToPage(entry)}
                  >
                    ${entry}
                  </button>
                `,
          )}
        </div>

        <button
          type="button"
          class="page-btn"
          part="page-button"
          ?disabled=${this._currentPage >= this._totalPages || this._loading}
          @click=${() => void this.goToPage(this._currentPage + 1)}
        >
          ${this._t("widget.nextPage", "Next")}
        </button>

        <span class="page-summary">
          ${this._t("widget.pageOf", "Page {0} of {1}", this._currentPage, this._totalPages)}
        </span>
      </nav>
    `;
  }

  override render() {
    if (this._loading && this._items.length === 0) {
      return html`
        <div class="sr-only" role="status" aria-live="polite">${this._liveAnnouncement}</div>
        <p class="status" dir=${this._dir}>${this._t("widget.loadingProducts", "Loading products...")}</p>
      `;
    }

    if (this._errorMessage) {
      return html`
        <div class="sr-only" role="status" aria-live="polite">${this._liveAnnouncement}</div>
        <div class="status-block" dir=${this._dir}>
          <p class="status error" role="alert">${this._errorMessage}</p>
          <button type="button" class="retry-btn" part="retry-button" @click=${() => void this.refresh()}>
            ${this._t("checkout.tryAgain", "Try again")}
          </button>
        </div>
      `;
    }

    const headerImage = this._collectionHeader ? resolveSafeImageUrl(this._collectionHeader.imageUrl) : null;
    const collectionHeaderBlock =
      this.showCollectionHeader && this._collectionHeader
        ? html`
            <header class="collection-header" part="collection-header" dir=${this._dir}>
              ${headerImage
                ? html`<img class="collection-header-img" src=${headerImage} alt=${this._collectionHeader.name} loading="lazy" decoding="async" />`
                : nothing}
              <div class="collection-header-copy">
                <div class="collection-header-title-row">
                  <h2 class="collection-header-title">${this._collectionHeader.name}</h2>
                  ${typeof this._collectionHeader.productCount === "number"
                    ? html`<span class="collection-header-count">${this._collectionHeader.productCount}</span>`
                    : nothing}
                </div>
                ${this._collectionHeader.description
                  ? html`<p class="collection-header-desc">${this._collectionHeader.description}</p>`
                  : nothing}
              </div>
            </header>
          `
        : nothing;

    if (this._items.length === 0) {
      const emptyText = this.hasAttribute("empty-message")
        ? this.emptyMessage
        : this._t("widget.noProductsAvailable", this.emptyMessage);
      return html`
        <div class="sr-only" role="status" aria-live="polite">${this._liveAnnouncement}</div>
        ${collectionHeaderBlock}
        <p class="status" part="empty" dir=${this._dir}>${emptyText}</p>
      `;
    }

    const colCount = Math.min(6, Math.max(1, Math.floor(this.columns || 4)));

    return html`
      <div class="sr-only" role="status" aria-live="polite">${this._liveAnnouncement}</div>
      ${collectionHeaderBlock}
      ${this._addError ? html`<p class="status error" dir=${this._dir} role="alert">${this._addError}</p>` : nothing}
      <div
        class="grid ${this._loading ? "is-loading" : ""}"
        part="grid"
        dir=${this._dir}
        aria-busy=${this._loading ? "true" : "false"}
        style="--merchello-grid-columns: ${colCount}"
      >
        ${this._items.map((item) => {
          const href = resolveProductUrl(item.rootUrl, this.storePrefix);
          const img = resolveSafeImageUrl(item.imageUrl);
          const hasMultipleVariants = (item.variantCount ?? 1) > 1;
          const needsOptionsPage = hasMultipleVariants || Boolean(item.hasRequiredOptions);
          const canQuickAdd = this.showAddToCart && item.inStock && Boolean(item.defaultVariantId) && !needsOptionsPage;
          const isAdding = this._addingProductId === item.defaultVariantId;
          const isAdded = this._addedProductId === item.defaultVariantId;
          const hasCompareAt =
            Boolean(item.formattedCompareAtPrice) &&
            (item.compareAtPrice == null || item.compareAtPrice > item.minPrice);
          const isOnSale = Boolean(item.onSale || hasCompareAt);
          const discountPct =
            typeof item.discountPercentage === "number" && item.discountPercentage > 0
              ? Math.round(item.discountPercentage)
              : item.compareAtPrice != null && item.compareAtPrice > item.minPrice && item.compareAtPrice > 0
                ? Math.round((1 - item.minPrice / item.compareAtPrice) * 100)
                : null;

          return html`
            <article class="card" part="card">
              <div class="media" part="media">
                ${img
                  ? html`<img src=${img} alt=${item.name} loading="lazy" decoding="async" />`
                  : html`<div class="placeholder" aria-hidden="true"><span>${getMonogram(item.name)}</span></div>`}
                <div class="badges">
                  ${isOnSale
                    ? html`<span class="badge badge-sale" part="sale-badge">${discountPct && discountPct > 0 ? `-${discountPct}%` : this._t("widget.badgeSale", "Sale")}</span>`
                    : nothing}
                  ${item.isDigitalProduct ? html`<span class="badge">${this._t("widget.badgeDigital", "Digital")}</span>` : nothing}
                  ${item.isSubscriptionProduct ? html`<span class="badge">${this._t("widget.badgeSubscription", "Subscription")}</span>` : nothing}
                  ${item.isBundle ? html`<span class="badge">${this._t("widget.badgeBundle", "Bundle")}</span>` : nothing}
                  ${!item.inStock ? html`<span class="badge badge-muted">${this._t("widget.outOfStock", "Out of Stock")}</span>` : nothing}
                </div>
              </div>

              <div class="body" part="body">
                ${item.productTypeName ? html`<p class="eyebrow">${item.productTypeName}</p>` : nothing}
                <h3 class="title" part="title">
                  ${href ? html`<a href=${href}>${item.name}</a>` : item.name}
                </h3>
                <div class="price" part="price">
                  ${isOnSale && hasCompareAt
                    ? html`
                        <span class="price-current is-sale">
                          <span class="sr-only">${this._t("widget.salePriceSr", "Sale price: ")}</span>${this._renderPrice(item)}
                        </span>
                        <span class="price-compare">
                          <span class="sr-only">${this._t("widget.wasPriceSr", "Was: ")}</span>${item.formattedCompareAtPrice}
                        </span>
                      `
                    : html`<span class="price-current">${this._renderPrice(item)}</span>`}
                  ${item.pricesIncludeTax ? html`<span class="tax-note">${this._t("widget.incTax", "inc. tax")}</span>` : nothing}
                </div>

                ${this.showAddToCart
                  ? canQuickAdd
                    ? html`
                        <button
                          type="button"
                          class="action-btn ${isAdded ? "is-added" : ""}"
                          part="button"
                          ?disabled=${isAdding}
                          @click=${() => void this._quickAdd(item)}
                        >
                          ${isAdding
                            ? this._t("widget.adding", "Adding...")
                            : isAdded
                              ? this._t("widget.added", "Added!")
                              : this._t("widget.addToCart", "Add to Cart")}
                        </button>
                      `
                    : href
                      ? html`<a class="action-btn action-outline" part="button" href=${href}>${needsOptionsPage ? this._t("widget.selectOptions", "Select Options") : this._t("widget.viewProduct", "View Product")}</a>`
                      : nothing
                  : nothing}
              </div>
            </article>
          `;
        })}
      </div>
      ${this._renderPagination()}
    `;
  }

  static override readonly styles = css`
    :host {
      display: block;
      font-family: var(--merchello-font, system-ui, -apple-system, sans-serif);
      color: var(--merchello-ink, #111827);
    }
    .grid {
      display: grid;
      grid-template-columns: repeat(var(--merchello-grid-columns, 4), minmax(0, 1fr));
      gap: var(--merchello-grid-gap, 20px);
      transition: opacity 150ms ease;
    }
    .grid.is-loading {
      opacity: 0.55;
      pointer-events: none;
    }
    @media (max-width: 1024px) {
      .grid { grid-template-columns: repeat(min(var(--merchello-grid-columns, 4), 3), minmax(0, 1fr)); }
    }
    @media (max-width: 640px) {
      .grid { grid-template-columns: repeat(min(var(--merchello-grid-columns, 4), 2), minmax(0, 1fr)); gap: 12px; }
    }
    .card {
      display: flex;
      flex-direction: column;
      background: var(--merchello-bg, #ffffff);
      border: 1px solid var(--merchello-border, #e5e7eb);
      border-radius: var(--merchello-radius, 12px);
      overflow: hidden;
    }
    .media {
      position: relative;
      aspect-ratio: 1 / 1;
      background: var(--merchello-surface-subtle, #f3f4f6);
      overflow: hidden;
    }
    .media img { width: 100%; height: 100%; object-fit: cover; display: block; }
    .placeholder {
      width: 100%;
      height: 100%;
      display: flex;
      align-items: center;
      justify-content: center;
      font-size: 1.5rem;
      font-weight: 700;
      color: var(--merchello-muted, #6b7280);
    }
    .badges { position: absolute; inset-block-start: 10px; inset-inline-start: 10px; display: flex; flex-wrap: wrap; gap: 6px; }
    .badge {
      padding: 3px 8px;
      border-radius: 999px;
      font-size: 0.7rem;
      font-weight: 700;
      text-transform: uppercase;
      letter-spacing: 0.04em;
      background: var(--merchello-accent, #111827);
      color: var(--merchello-accent-contrast, #ffffff);
    }
    .badge-sale { background: var(--merchello-sale, #b93815); color: #ffffff; }
    .badge-muted { background: #6b7280; }
    .body {
      padding: 14px;
      display: flex;
      flex-direction: column;
      flex: 1;
      gap: 6px;
    }
    .eyebrow { margin: 0; font-size: 0.72rem; text-transform: uppercase; letter-spacing: 0.05em; color: var(--merchello-muted, #6b7280); }
    .title { margin: 0; font-size: 0.96rem; line-height: 1.35; }
    .title a { color: inherit; text-decoration: none; }
    .title a:hover { text-decoration: underline; }
    .price { display: flex; flex-wrap: wrap; align-items: baseline; gap: 6px; font-weight: 700; font-size: 0.95rem; margin-bottom: auto; }
    .price-current.is-sale { color: var(--merchello-sale, #b93815); }
    .price-compare { font-weight: 400; font-size: 0.84rem; color: var(--merchello-muted, #6b7280); text-decoration: line-through; }
    .sr-only {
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
    .tax-note { font-weight: 400; font-size: 0.75rem; color: var(--merchello-muted, #6b7280); }
    .pagination {
      display: flex;
      flex-wrap: wrap;
      align-items: center;
      justify-content: center;
      gap: 8px;
      margin-top: 24px;
    }
    .page-numbers {
      display: inline-flex;
      flex-wrap: wrap;
      align-items: center;
      gap: 6px;
    }
    .page-btn {
      min-width: 38px;
      min-height: 38px;
      padding: 6px 12px;
      border-radius: var(--merchello-radius, 8px);
      border: 1px solid var(--merchello-border, #d1d5db);
      background: var(--merchello-bg, #ffffff);
      color: var(--merchello-ink, #111827);
      font: inherit;
      font-size: 0.85rem;
      font-weight: 600;
      cursor: pointer;
    }
    .page-btn:hover:not(:disabled) {
      background: var(--merchello-surface-subtle, #f3f4f6);
      border-color: var(--merchello-accent, #111827);
    }
    .page-btn.is-current {
      background: var(--merchello-accent, #111827);
      border-color: var(--merchello-accent, #111827);
      color: var(--merchello-accent-contrast, #ffffff);
    }
    .page-btn:disabled {
      opacity: 0.45;
      cursor: not-allowed;
    }
    .page-ellipsis {
      padding: 0 4px;
      color: var(--merchello-muted, #6b7280);
    }
    .page-summary {
      width: 100%;
      text-align: center;
      font-size: 0.82rem;
      color: var(--merchello-muted, #6b7280);
      margin-top: 4px;
    }
    .action-btn {
      margin-top: 10px;
      display: block;
      width: 100%;
      box-sizing: border-box;
      text-align: center;
      padding: 9px 12px;
      border-radius: var(--merchello-radius, 8px);
      border: 1px solid var(--merchello-accent, #111827);
      background: var(--merchello-accent, #111827);
      color: var(--merchello-accent-contrast, #ffffff);
      font: inherit;
      font-size: 0.85rem;
      font-weight: 600;
      text-decoration: none;
      cursor: pointer;
    }
    .action-btn.is-added { background: var(--merchello-success, #0f6d43); border-color: var(--merchello-success, #0f6d43); }
    .action-btn.action-outline { background: transparent; color: var(--merchello-ink, #111827); }
    .action-btn:disabled { opacity: 0.55; cursor: not-allowed; }
    .title a:focus-visible,
    .page-btn:focus-visible,
    .action-btn:focus-visible,
    .retry-btn:focus-visible {
      outline: 2px solid var(--merchello-accent, #111827);
      outline-offset: 2px;
    }
    .status-block {
      display: flex;
      flex-direction: column;
      align-items: center;
      gap: 10px;
      padding: 24px 0;
    }
    .status-block .status {
      padding: 0;
      margin: 0;
    }
    .retry-btn {
      padding: 8px 16px;
      border-radius: var(--merchello-radius, 8px);
      border: 1px solid var(--merchello-border, #d1d5db);
      background: var(--merchello-bg, #ffffff);
      color: var(--merchello-ink, #111827);
      font: inherit;
      font-size: 0.85rem;
      font-weight: 600;
      cursor: pointer;
    }
    .retry-btn:hover {
      background: var(--merchello-surface-subtle, #f3f4f6);
      border-color: var(--merchello-accent, #111827);
    }
    .status { text-align: center; padding: 24px 0; color: var(--merchello-muted, #6b7280); }
    .status.error { color: var(--merchello-danger, #b91c1c); }
    .collection-header {
      display: flex;
      flex-wrap: wrap;
      align-items: center;
      gap: 18px;
      margin-bottom: 22px;
      padding: 18px;
      border-radius: var(--merchello-radius, 12px);
      background: var(--merchello-surface-subtle, #f3f4f6);
      border: 1px solid var(--merchello-border, #e5e7eb);
    }
    .collection-header-img {
      width: clamp(96px, 18vw, 180px);
      aspect-ratio: 4 / 3;
      height: auto;
      object-fit: cover;
      border-radius: var(--merchello-radius, 8px);
      flex-shrink: 0;
    }
    .collection-header-copy {
      flex: 1 1 240px;
    }
    .collection-header-title-row {
      display: flex;
      align-items: center;
      flex-wrap: wrap;
      gap: 8px;
    }
    .collection-header-count {
      display: inline-flex;
      align-items: center;
      padding: 2px 8px;
      border-radius: 999px;
      font-size: 0.78rem;
      font-weight: 600;
      background: var(--merchello-bg, #ffffff);
      border: 1px solid var(--merchello-border, #e5e7eb);
      color: var(--merchello-muted, #6b7280);
      font-variant-numeric: tabular-nums;
    }
    .collection-header-title {
      margin: 0 0 6px 0;
      font-size: 1.4rem;
      line-height: 1.25;
    }
    .collection-header-desc {
      margin: 0;
      font-size: 0.94rem;
      color: var(--merchello-muted, #4b5563);
      line-height: 1.5;
    }
  `;
}

defineCustomElement("merchello-product-grid", MerchelloProductGridElement);

declare global {
  interface HTMLElementTagNameMap {
    "merchello-product-grid": MerchelloProductGridElement;
  }
}
