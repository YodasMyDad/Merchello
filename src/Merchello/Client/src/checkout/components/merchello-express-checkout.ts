import { html, nothing, type TemplateResult } from "lit";
import { customElement, property, state } from "lit/decorators.js";
import type { CheckoutEngine } from "../engine/checkout-engine.js";
import type { ExpressCheckoutConfigDto, ExpressCheckoutMethodDto } from "../types/checkout.types.js";
import type { ExpressHostApi, IMerchelloExpressAdapter } from "../types/payment-adapter.types.js";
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
  private _error: string | null = null;

  private _expressHost: ExpressHostApi | null = null;
  private _renderRequestId = 0;
  private _lastAmount: number | null = null;
  private _lastCurrency: string | null = null;
  private _lastIsBlocked = false;
  private _reRenderTimer: number | null = null;
  private _unsubscribe: (() => void) | null = null;

  public override connectedCallback(): void {
    super.connectedCallback();
    window.MerchelloExpressConfig = window.MerchelloExpressConfig || {
      buttonHeight: 44,
      borderRadius: 8,
    };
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
    this._unsubscribe?.();
    this._unsubscribe = null;
    if (this._reRenderTimer !== null) {
      window.clearTimeout(this._reRenderTimer);
      this._reRenderTimer = null;
    }
    void this._teardownAdapters();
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
      (s.hasDigitalProducts && !s.isLoggedIn) ||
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
      if (!this._lastIsBlocked) {
        this._lastIsBlocked = true;
        this._hasRenderedButtons = false;
        this._isLoading = false;
        if (this._reRenderTimer !== null) {
          window.clearTimeout(this._reRenderTimer);
          this._reRenderTimer = null;
        }
        void this._teardownAdapters();
      }
      this.requestUpdate();
      return;
    }

    const becameUnblocked = this._lastIsBlocked;
    this._lastIsBlocked = false;

    const amountChanged = this._lastAmount !== null && config!.amount !== this._lastAmount;
    const currencyChanged = this._lastCurrency !== null && config!.currency !== this._lastCurrency;
    if (becameUnblocked || amountChanged || currencyChanged) {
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
    if (!this.engine) return;
    const s = this.engine.state;
    const config = s.expressConfig;

    // Digital products require customer account; subscriptions, zero-total/GC-covered orders, or unaccepted required terms block express wallets
    if (this._isBlockedByState() || !config) {
      this._lastIsBlocked = true;
      this._isLoading = false;
      this._hasRenderedButtons = false;
      await this._teardownAdapters();
      return;
    }

    this._lastIsBlocked = false;
    this._lastAmount = config.amount;
    this._lastCurrency = config.currency;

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
      await this._teardownAdapters();
      if (requestId !== this._renderRequestId) return;

      container.replaceChildren();

      const urlsToLoad = new Set<string>();
      for (const method of config.methods) {
        if (method.adapterUrl) urlsToLoad.add(method.adapterUrl);
        if (method.sdkUrl) urlsToLoad.add(method.sdkUrl);
      }
      if (urlsToLoad.size > 0) {
        await Promise.allSettled([...urlsToLoad].map((url) => loadScript(url)));
      }
      if (requestId !== this._renderRequestId) return;

      const host = this._expressHost ?? this.engine.createExpressHost();
      this._expressHost = host;

      let mountedAny = false;
      for (const method of config.methods) {
        if (requestId !== this._renderRequestId) return;
        const mounted = await this._mountMethod(method, config, container, host);
        if (mounted) mountedAny = true;
      }

      if (requestId === this._renderRequestId) {
        this._hasRenderedButtons = mountedAny;
        this._error = host.error;
      }
    } catch {
      if (requestId === this._renderRequestId) {
        this._error = this.engine.t("checkout.expressLoadError", "Unable to load express checkout buttons.");
      }
    } finally {
      if (requestId === this._renderRequestId) {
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
    container.appendChild(wrapper);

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
      return wrapper.style.display !== "none";
    } catch (error) {
      console.warn(`[MerchelloExpressCheckout] Failed to render ${method.methodAlias}:`, error);
      wrapper.style.display = "none";
      return false;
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
      this.engine.hasSubscriptionItems
    ) {
      return nothing;
    }

    if (s.hasDigitalProducts && !s.isLoggedIn) {
      return html`
        <div class="mb-6 rounded-lg border border-gray-200 bg-gray-50 px-4 py-3 text-xs text-gray-600">
          ${this.engine.t(
            "checkout.expressDigitalSignIn",
            "Express checkout is available after signing in, since digital downloads require an account.",
          )}
        </div>
      `;
    }

    if (s.orderTerms.showCheckbox && s.orderTerms.checkboxRequired && !s.acceptedTerms) {
      return html`
        <div class="mb-6 rounded-xl border border-gray-200 bg-gray-50 px-4 py-3 text-xs text-gray-700 flex items-start gap-2.5">
          <input
            type="checkbox"
            id="express-accept-terms"
            .checked=${s.acceptedTerms}
            @change=${(e: Event) => this.engine.setAcceptedTerms((e.target as HTMLInputElement).checked)}
            class="mt-0.5 w-4 h-4 rounded border-gray-300 text-accent focus:ring-accent flex-shrink-0"
          />
          <label for="express-accept-terms" class="cursor-pointer">
            ${this.engine.t(
              "checkout.expressAcceptTermsPrompt",
              "Accept the order terms and conditions to enable Express Checkout.",
            )}
          </label>
        </div>
      `;
    }

    const showSection = this._isLoading || this._hasRenderedButtons || Boolean(this._error);

    return html`
      <section class="mb-6 ${showSection ? "" : "hidden"}" aria-label=${this.engine.t("checkout.expressCheckout", "Express checkout")}>
        <div class="relative rounded-xl border border-gray-200 bg-white p-4 pt-5">
          <span
            class="absolute -top-2.5 left-1/2 -translate-x-1/2 bg-white px-3 text-xs font-medium uppercase tracking-wider text-gray-500"
          >
            ${this.engine.t("checkout.expressCheckout", "Express checkout")}
          </span>

          ${this._isLoading
            ? html`
                <div class="grid grid-cols-1 sm:grid-cols-2 gap-2.5">
                  <div class="h-11 checkout-skeleton rounded-lg"></div>
                  ${methods.length > 1 ? html`<div class="h-11 checkout-skeleton rounded-lg"></div>` : nothing}
                </div>
              `
            : nothing}

          <div
            id="express-buttons-container"
            class="grid grid-cols-1 sm:grid-cols-2 gap-2.5 ${this._isLoading ? "checkout-sdk-host--initializing" : ""}"
          ></div>

          ${this._error
            ? html`
                <p role="alert" class="mt-2.5 text-xs text-red-600 text-center">${this._error}</p>
              `
            : nothing}
        </div>

        <div class="relative flex items-center justify-center my-5">
          <div class="w-full border-t border-gray-200"></div>
          <span class="bg-white px-3 text-xs font-medium uppercase tracking-wider text-gray-400">${this.engine.t("checkout.or", "OR")}</span>
          <div class="w-full border-t border-gray-200"></div>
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
