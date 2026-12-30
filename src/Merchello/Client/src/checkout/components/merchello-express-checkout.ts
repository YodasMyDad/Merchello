import { html, nothing, type TemplateResult } from "lit";
import { customElement, property, state } from "lit/decorators.js";
import type { CheckoutEngine } from "../engine/checkout-engine.js";
import type {
  ExpressCheckoutConfigDto,
  ExpressCheckoutLayout,
  ExpressCheckoutMethodDto,
} from "../types/checkout.types.js";
import type { ExpressHostApi, IMerchelloExpressAdapter } from "../types/payment-adapter.types.js";
import {
  getEffectiveExpressWrapperCount,
  isExpressWrapperVisible,
  normalizeExpressCheckoutLayout,
  resolveExpressContainerUsesTwoColumns,
  shouldSpanOddLastExpressWrapper,
} from "../utils/express-layout.js";
import { withAssetVersion } from "../utils/asset-version.js";
import { loadScript } from "../utils/script-loader.js";
import { LightDomElement } from "./light-dom-element.js";

@customElement("merchello-express-checkout")
export class MerchelloExpressCheckoutElement extends LightDomElement {
  @property({ attribute: false })
  public engine!: CheckoutEngine;

  @state()
  private _isLoading = true;

  @state()
  private _hasRenderedButtons = false;

  @state()
  private _visibleWrapperCount = 0;

  @state()
  private _error: string | null = null;

  /**
   * The wallets became available (e.g. the shopper ticked the terms box beside the Pay button) while this
   * block was scrolled out of view above. Loading them now would change its height and move the Pay button
   * under the shopper's pointer, so the block keeps its current box until it is scrolled back into view.
   */
  @state()
  private _isDeferredOffscreen = false;

  private _visibilityObserver: IntersectionObserver | null = null;
  /** What this block was showing when a load was deferred; it keeps showing exactly that until seen again. */
  private _deferredPlaceholder: "terms" | "signIn" | "none" = "none";

  private _expressHost: ExpressHostApi | null = null;
  private _renderRequestId = 0;
  private _lastAmount: number | null = null;
  private _lastCurrency: string | null = null;
  private _lastLayout: ExpressCheckoutLayout | null = null;
  private _lastIsBlocked = false;
  private _reRenderTimer: number | null = null;
  private _unsubscribe: (() => void) | null = null;
  private _wrapperObserver: MutationObserver | null = null;
  private _isMounting = false;
  private _isSyncingLayout = false;

  public override connectedCallback(): void {
    super.connectedCallback();
    this._syncWindowExpressConfig(this._resolveExpressLayout());
    window.MerchelloExpressAdapters = window.MerchelloExpressAdapters || {};

    if (this.engine) {
      this._expressHost = this.engine.createExpressHost();
      this._unsubscribe = this.engine.subscribe(() => {
        this._handleStateUpdate();
      });
      void this._initializeButtons();
    }
  }

  public override disconnectedCallback(): void {
    super.disconnectedCallback();
    this._renderRequestId++;
    this._isMounting = false;
    this._unsubscribe?.();
    this._unsubscribe = null;
    if (this._reRenderTimer !== null) {
      window.clearTimeout(this._reRenderTimer);
      this._reRenderTimer = null;
    }
    this._cancelDeferredInit();
    this._disconnectWrapperObserver();
    void this._teardownAdapters();
  }

  private _resolveExpressLayout(): ExpressCheckoutLayout {
    const configured = this.engine?.state?.expressConfig?.layout;
    if (typeof configured === "string" && configured.trim().length > 0) {
      return normalizeExpressCheckoutLayout(configured);
    }
    return normalizeExpressCheckoutLayout(window.MerchelloExpressConfig?.layout);
  }

  private _syncWindowExpressConfig(layout: ExpressCheckoutLayout): void {
    window.MerchelloExpressConfig = {
      buttonHeight: 44,
      borderRadius: 8,
      ...window.MerchelloExpressConfig,
      layout,
    };
  }

  private _disconnectWrapperObserver(): void {
    this._wrapperObserver?.disconnect();
    this._wrapperObserver = null;
  }

  private _isScrolledAboveViewport(): boolean {
    const box = (this.firstElementChild ?? this).getBoundingClientRect();
    // jsdom / detached elements report an all-zero box: treat those as visible.
    return box.bottom < 0 || (box.height === 0 && box.top < 0);
  }

  private _deferInitUntilVisible(): boolean {
    if (typeof IntersectionObserver === "undefined") {
      return false;
    }
    this._deferredPlaceholder = this.querySelector("#express-accept-terms")
      ? "terms"
      : this.querySelector("[data-express-sign-in-notice]")
        ? "signIn"
        : "none";
    this._visibilityObserver?.disconnect();
    this._visibilityObserver = new IntersectionObserver((entries) => {
      if (entries.some((entry) => entry.isIntersecting)) {
        this._cancelDeferredInit();
        this._isLoading = true;
        void this._initializeButtons();
      }
    });
    // Observe the host: its children are swapped by render(), the host itself stays in place.
    this._visibilityObserver.observe(this);
    this._isDeferredOffscreen = true;
    return true;
  }

  private _cancelDeferredInit(): void {
    this._visibilityObserver?.disconnect();
    this._visibilityObserver = null;
    this._isDeferredOffscreen = false;
  }

  private _isBlockedByState(): boolean {
    const s = this.engine?.state;
    const config = s?.expressConfig;
    const requiresTermsAcceptance = Boolean(
      s?.orderTerms?.showCheckbox && s?.orderTerms?.checkboxRequired && !s?.acceptedTerms,
    );
    return (
      !s ||
      !config ||
      !config.methods ||
      config.methods.length === 0 ||
      config.amount <= 0 ||
      s.isFullyCoveredByGiftCards ||
      this.engine.hasSubscriptionItems ||
      this.engine.isLocalPickup ||
      (this.engine.isAccountRequired && !s.isLoggedIn) ||
      requiresTermsAcceptance
    );
  }

  private _handleStateUpdate(): void {
    if (this._expressHost) {
      this._error = this._expressHost.error;
    }
    const s = this.engine?.state;
    const config = s?.expressConfig;
    const isBlocked = this._isBlockedByState();

    if (isBlocked) {
      this._cancelDeferredInit();
      if (!this._lastIsBlocked) {
        this._renderRequestId++;
        this._isMounting = false;
        this._lastIsBlocked = true;
        this._hasRenderedButtons = false;
        this._visibleWrapperCount = 0;
        this._isLoading = false;
        if (this._reRenderTimer !== null) {
          window.clearTimeout(this._reRenderTimer);
          this._reRenderTimer = null;
        }
        this._disconnectWrapperObserver();
        void this._teardownAdapters();
      }
      this.requestUpdate();
      return;
    }

    const becameUnblocked = this._lastIsBlocked;
    this._lastIsBlocked = false;

    if (this._isDeferredOffscreen || (becameUnblocked && this._isScrolledAboveViewport() && this._deferInitUntilVisible())) {
      this.requestUpdate();
      return;
    }

    const nextLayout = this._resolveExpressLayout();
    const amountChanged = this._lastAmount !== null && config!.amount !== this._lastAmount;
    const currencyChanged = this._lastCurrency !== null && config!.currency !== this._lastCurrency;
    const layoutChanged = this._lastLayout !== null && nextLayout !== this._lastLayout;
    if (becameUnblocked || amountChanged || currencyChanged || layoutChanged) {
      if (this._reRenderTimer !== null) {
        window.clearTimeout(this._reRenderTimer);
      }
      this._reRenderTimer = window.setTimeout(() => {
        this._reRenderTimer = null;
        void this._initializeButtons();
      }, 300);
    }
    this.requestUpdate();
  }

  private async _initializeButtons(): Promise<void> {
    if (!this.engine || this._isDeferredOffscreen) return;
    const s = this.engine.state;
    const config = s.expressConfig;

    // Digital products require customer account; subscriptions, zero-total/GC-covered orders, or unaccepted required terms block express wallets
    if (this._isBlockedByState() || !config) {
      this._renderRequestId++;
      this._isMounting = false;
      this._lastIsBlocked = true;
      this._isLoading = false;
      this._hasRenderedButtons = false;
      this._visibleWrapperCount = 0;
      this._disconnectWrapperObserver();
      await this._teardownAdapters();
      return;
    }

    const resolvedLayout = this._resolveExpressLayout();
    this._lastIsBlocked = false;
    this._lastAmount = config.amount;
    this._lastCurrency = config.currency;
    this._lastLayout = resolvedLayout;
    this._syncWindowExpressConfig(resolvedLayout);

    if (!this._hasRenderedButtons) {
      this._isLoading = true;
    }

    const requestId = ++this._renderRequestId;
    await this.updateComplete;
    if (requestId !== this._renderRequestId) return;

    const container = this.querySelector<HTMLElement>("#express-buttons-container");
    if (!container) {
      this._isLoading = false;
      return;
    }

    const currentHeight = container.offsetHeight;
    if (currentHeight > 0) {
      container.style.minHeight = `${currentHeight}px`;
    }

    try {
      this._disconnectWrapperObserver();
      await this._teardownAdapters();
      if (requestId !== this._renderRequestId) return;

      this._isMounting = true;
      container.replaceChildren();

      if (typeof MutationObserver !== "undefined") {
        this._wrapperObserver = new MutationObserver(() => {
          if (this._isMounting || this._isSyncingLayout) {
            return;
          }
          this._syncVisibleLayout();
        });
        this._wrapperObserver.observe(container, { childList: true });
      }

      const urlsToLoad = new Set<string>();
      for (const method of config.methods) {
        if (method.adapterUrl) urlsToLoad.add(method.adapterUrl);
        if (method.sdkUrl) urlsToLoad.add(method.sdkUrl);
      }
      if (urlsToLoad.size > 0) {
        await Promise.allSettled([...urlsToLoad].map((url) => loadScript(withAssetVersion(url))));
      }
      if (requestId !== this._renderRequestId) return;

      const host = this._expressHost ?? this.engine.createExpressHost();
      this._expressHost = host;
      const effectiveConfig: ExpressCheckoutConfigDto = {
        ...config,
        layout: resolvedLayout,
      };

      for (const method of config.methods) {
        if (requestId !== this._renderRequestId) return;
        await this._mountMethod(method, effectiveConfig, container, host);
      }

      if (requestId === this._renderRequestId) {
        this._isMounting = false;
        this._syncVisibleLayout(container);
        this._error = host.error;
      }
    } catch {
      if (requestId === this._renderRequestId) {
        this._error = this.engine.t("checkout.expressLoadError", "Unable to load express checkout buttons.");
      }
    } finally {
      if (requestId === this._renderRequestId) {
        this._isMounting = false;
        container.style.minHeight = "";
        this._isLoading = false;
      }
    }
  }

  private async _mountMethod(
    method: ExpressCheckoutMethodDto,
    config: ExpressCheckoutConfigDto,
    container: HTMLElement,
    host: ExpressHostApi,
  ): Promise<boolean> {
    const adapter = this._resolveAdapter(method);
    if (!adapter) {
      return false;
    }

    const wrapper = document.createElement("div");
    wrapper.id = `express-${method.providerAlias}-${method.methodAlias}-container`;
    wrapper.className = "express-button-wrapper min-w-0";
    wrapper.dataset.providerAlias = method.providerAlias;
    wrapper.dataset.methodAlias = method.methodAlias;
    container.appendChild(wrapper);

    this._wrapperObserver?.observe(wrapper, {
      attributes: true,
      attributeFilter: ["style", "hidden", "class"],
    });

    try {
      if (adapter.config?.supportsStandard) {
        await adapter.render(wrapper, config, {
          isExpress: true,
          method,
          checkout: host,
          session: null,
        });
      } else {
        await adapter.render(wrapper, method, config, host);
      }
      return isExpressWrapperVisible(wrapper);
    } catch (error) {
      console.warn(`[MerchelloExpressCheckout] Failed to render ${method.methodAlias}:`, error);
      wrapper.style.display = "none";
      return false;
    }
  }

  private _syncVisibleLayout(targetContainer?: HTMLElement | null): void {
    const container = targetContainer ?? this.querySelector<HTMLElement>("#express-buttons-container");
    if (!container || this._isSyncingLayout) {
      return;
    }

    this._isSyncingLayout = true;
    try {
      const wrappers = Array.from(container.children).filter(
        (child): child is HTMLElement =>
          child instanceof HTMLElement && child.classList.contains("express-button-wrapper"),
      );
      const visibleWrappers = wrappers.filter((wrapper) => isExpressWrapperVisible(wrapper));
      const visibleCount = visibleWrappers.length;
      const configuredLayout = this._resolveExpressLayout();
      const useTwoColumns = resolveExpressContainerUsesTwoColumns(configuredLayout, visibleCount);
      const spanOddLast = shouldSpanOddLastExpressWrapper(configuredLayout, visibleCount);
      const lastVisibleWrapper = spanOddLast ? visibleWrappers[visibleCount - 1] : null;

      container.classList.toggle("sm:grid-cols-2", useTwoColumns);
      container.dataset.expressLayout = configuredLayout;
      container.dataset.visibleCount = String(visibleCount);

      for (const wrapper of wrappers) {
        const shouldSpanFull = wrapper === lastVisibleWrapper;
        if (wrapper.classList.contains("sm:col-span-2") !== shouldSpanFull) {
          wrapper.classList.toggle("sm:col-span-2", shouldSpanFull);
        }
      }

      const visibleStripeWrapper = visibleWrappers.find(
        (wrapper) => (wrapper.dataset.providerAlias ?? "").toLowerCase() === "stripe",
      );
      if (visibleStripeWrapper) {
        const hasOtherVisibleProviders = visibleWrappers.some(
          (wrapper) => (wrapper.dataset.providerAlias ?? "").toLowerCase() !== "stripe",
        );
        const stripeAdapter =
          this._resolveAdapter({
            providerAlias: visibleStripeWrapper.dataset.providerAlias ?? "stripe",
            methodAlias: visibleStripeWrapper.dataset.methodAlias ?? "",
            displayName: "",
            methodType: "",
          }) ?? window.MerchelloExpressAdapters?.["stripe"];
        stripeAdapter?.updateLayout?.({
          layout: configuredLayout,
          hasOtherActiveProviders: hasOtherVisibleProviders,
        });
      }

      this._visibleWrapperCount = visibleCount;
      this._hasRenderedButtons = visibleCount > 0;
    } finally {
      this._wrapperObserver?.takeRecords();
      this._isSyncingLayout = false;
    }
  }

  private _resolveAdapter(method: ExpressCheckoutMethodDto): IMerchelloExpressAdapter | null {
    const adapters = window.MerchelloExpressAdapters ?? {};
    const byProviderMethod = `${method.providerAlias}:${method.methodAlias}`;
    return (
      adapters[byProviderMethod] ??
      (method.methodType ? adapters[method.methodType] : undefined) ??
      adapters[method.providerAlias] ??
      null
    );
  }

  private async _teardownAdapters(): Promise<void> {
    const adapters = window.MerchelloExpressAdapters ?? {};
    const seen = new Set<IMerchelloExpressAdapter>();
    for (const adapter of Object.values(adapters)) {
      if (adapter && !seen.has(adapter) && typeof adapter.teardownAll === "function") {
        seen.add(adapter);
        try {
          await adapter.teardownAll();
        } catch {
          // ignore
        }
      }
    }
  }

  protected override render(): TemplateResult | typeof nothing {
    if (!this.engine) return nothing;
    const s = this.engine.state;
    const methods = s.expressConfig?.methods ?? [];

    if (
      methods.length === 0 ||
      !s.expressConfig ||
      s.expressConfig.amount <= 0 ||
      s.isFullyCoveredByGiftCards ||
      this.engine.hasSubscriptionItems ||
      this.engine.isLocalPickup ||
      (this.engine.isWaitingForBuyer && s.isLoggedIn) // A wallet would show a total that is not the member's yet
    ) {
      return nothing;
    }

    // While a load is deferred off-screen the block keeps showing what it showed before, so its height does
    // not change behind the shopper (that would move the Pay button under their pointer).
    const deferredPlaceholder = this._isDeferredOffscreen ? this._deferredPlaceholder : null;
    if (deferredPlaceholder === "none") {
      return nothing;
    }

    if ((this.engine.isAccountRequired && !s.isLoggedIn) || deferredPlaceholder === "signIn") {
      const signInMessage = s.hasDigitalProducts
        ? this.engine.t(
            "checkout.expressDigitalSignIn",
            "Express checkout is available after signing in, since digital downloads require an account.",
          )
        : this.engine.t(
            "checkout.expressAccountRequiredSignIn",
            "Express checkout is available after signing in, since this store requires an account to complete checkout.",
          );
      return html`
        <div class="mb-7 checkout-notice checkout-notice--neutral" data-express-sign-in-notice>
          <p>${signInMessage}</p>
        </div>
      `;
    }

    if ((s.orderTerms.showCheckbox && s.orderTerms.checkboxRequired && !s.acceptedTerms) || deferredPlaceholder === "terms") {
      return html`
        <div class="mb-7 checkout-panel">
          <label for="express-accept-terms" class="checkout-check">
            <input
              type="checkbox"
              autocomplete="off"
              id="express-accept-terms"
              .checked=${s.acceptedTerms}
              @change=${(e: Event) => this.engine.setAcceptedTerms((e.target as HTMLInputElement).checked)}
            />
            <span>
              ${this.engine.t(
                "checkout.expressAcceptTermsPrompt",
                "Accept the order terms and conditions to enable Express Checkout.",
              )}
            </span>
          </label>
        </div>
      `;
    }

    const configuredLayout = this._resolveExpressLayout();
    const expectedWrapperCount = getEffectiveExpressWrapperCount(methods);
    const skeletonUsesTwoColumns = resolveExpressContainerUsesTwoColumns(configuredLayout, expectedWrapperCount);
    const skeletonBarCount = Math.min(2, Math.max(1, expectedWrapperCount));
    const effectiveWrapperCount = this._isLoading ? expectedWrapperCount : this._visibleWrapperCount;
    const containerUsesTwoColumns = resolveExpressContainerUsesTwoColumns(configuredLayout, effectiveWrapperCount);
    const showSection = this._isLoading || this._hasRenderedButtons || Boolean(this._error);
    const isLocked = this.engine.isBusy;

    return html`
      <section class="mb-7 ${showSection ? "" : "hidden"}" aria-labelledby="checkout-express-heading">
        <h2 id="checkout-express-heading" class="sr-only">
          ${this.engine.t("checkout.expressCheckout", "Express checkout")}
        </h2>

        ${this._isLoading
          ? html`
              <div
                class="grid grid-cols-1 ${skeletonUsesTwoColumns ? "sm:grid-cols-2" : ""} gap-3"
                data-express-skeleton
                aria-hidden="true"
              >
                <div class="h-12 checkout-skeleton rounded-lg"></div>
                ${skeletonBarCount > 1 ? html`<div class="h-12 checkout-skeleton rounded-lg"></div>` : nothing}
              </div>
            `
          : nothing}

        <div class="relative">
          <div
            id="express-buttons-container"
            data-express-layout=${configuredLayout}
            data-visible-count=${String(this._visibleWrapperCount)}
            class="grid grid-cols-1 ${containerUsesTwoColumns ? "sm:grid-cols-2" : ""} gap-3 ${this._isLoading ? "checkout-sdk-host--initializing" : ""} ${isLocked ? "pointer-events-none opacity-50" : ""}"
            aria-disabled=${isLocked ? "true" : "false"}
            ?inert=${isLocked}
          ></div>
          ${isLocked
            ? html`<div class="absolute inset-0 z-10 cursor-not-allowed" aria-hidden="true"></div>`
            : nothing}
        </div>

        ${this._error
          ? html`<p role="alert" class="checkout-error text-center">${this._error}</p>`
          : nothing}

        <!-- Divider drawn with flex lines so it works on any themed background (no opaque label patch) -->
        <div class="mt-7 flex items-center gap-4" aria-hidden="true">
          <div class="h-px flex-1 bg-gray-200"></div>
          <span class="text-xs font-medium uppercase tracking-wider text-gray-500">${this.engine.t("checkout.or", "OR")}</span>
          <div class="h-px flex-1 bg-gray-200"></div>
        </div>
      </section>
    `;
  }
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-express-checkout": MerchelloExpressCheckoutElement;
  }
}
