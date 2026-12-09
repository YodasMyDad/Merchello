import { checkoutApi, fetchWithTimeout } from "../api/checkout-api.js";
import type {
  PaymentFormFieldDto,
  PaymentMethodDto,
  PaymentSessionResultDto,
  ProcessPaymentResultDto,
} from "../types/checkout.types.js";
import type {
  IMerchelloPaymentAdapter,
  PaymentCustomerContext,
  PaymentFlowOptions,
  PaymentHostApi,
  PaymentSubmitOptions,
  VaultSettings,
} from "../types/payment-adapter.types.js";
import { loadScript } from "../utils/script-loader.js";
import { escapeHtml, isValidRedirectUrl, safeRedirect, sanitizeCssColor, sanitizeIconHtml } from "../utils/security.js";
import { isValidEmail } from "../utils/validation.js";

export const IntegrationType = {
  Redirect: 0,
  HostedFields: 10,
  Widget: 20,
  DirectForm: 30,
} as const;

const DEFAULT_METHOD_ICONS: Record<string, string> = {
  cards: `<svg class="w-7 h-5 text-gray-700" viewBox="0 0 32 20" fill="none" stroke="currentColor" stroke-width="1.5"><rect x="1" y="1" width="30" height="18" rx="2.5"/><line x1="1" y1="6.5" x2="31" y2="6.5"/><line x1="5" y1="13" x2="12" y2="13"/></svg>`,
  applepay: `<svg class="w-6 h-6 text-gray-900" viewBox="0 0 24 24" fill="currentColor"><path d="M17.05 20.28c-.98.95-2.05.8-3.08.35-1.09-.46-2.09-.48-3.24 0-1.44.62-2.2.44-3.06-.35C2.79 15.25 3.51 7.59 9.05 7.31c1.35.07 2.29.74 3.08.8 1.18-.24 2.31-.93 3.57-.84 1.51.12 2.65.72 3.4 1.8-3.12 1.87-2.38 5.98.48 7.13-.57 1.5-1.31 2.99-2.54 4.09zM12.03 7.25c-.15-2.23 1.66-4.07 3.74-4.25.29 2.58-2.34 4.5-3.74 4.25z"/></svg>`,
  googlepay: `<svg class="w-6 h-6" viewBox="0 0 24 24" fill="currentColor"><path d="M22.56 12.25c0-.78-.07-1.53-.2-2.25H12v4.26h5.92c-.26 1.37-1.04 2.53-2.21 3.31v2.77h3.57c2.08-1.92 3.28-4.74 3.28-8.09z"/><path d="M12 23c2.97 0 5.46-.98 7.28-2.66l-3.57-2.77c-.98.66-2.23 1.06-3.71 1.06-2.86 0-5.29-1.93-6.16-4.53H2.18v2.84C3.99 20.53 7.7 23 12 23z"/></svg>`,
  bank: `<svg class="w-6 h-6 text-gray-700" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.5"><path stroke-linecap="round" stroke-linejoin="round" d="M3 10h18M4 10v8m4-8v8m4-8v8m4-8v8m4-8v8M2 18h20M12 3l9 5H3l9-5z"/></svg>`,
};

export interface PaymentHostCallbacks {
  getVaultSettings: () => VaultSettings;
  getCustomerContext: () => PaymentCustomerContext;
}

export class PaymentHost implements PaymentHostApi {
  public readonly IntegrationType = { ...IntegrationType };
  public apiBaseUrl?: string;
  public storeKey?: string | null;
  public checkoutBaseUrl?: string | null;
  public storeHomeUrl?: string | null;
  public currentSession: PaymentSessionResultDto | null = null;
  public currentAdapter: IMerchelloPaymentAdapter | null = null;
  public invoiceId: string | null = null;
  public isProcessing = false;
  public error: string | null = null;

  private _renderSequence = 0;
  private _callbacks: PaymentHostCallbacks;

  constructor(callbacks?: PaymentHostCallbacks) {
    this._callbacks = callbacks ?? {
      getVaultSettings: () => ({ savePaymentMethod: false, setAsDefaultMethod: false }),
      getCustomerContext: () => ({
        email: "",
        billingAddress: null,
        shippingAddress: null,
        currency: "USD",
        amount: 0,
        invoiceId: null,
        isDigitalOnly: false,
        storeName: "Store",
        billingPhoneRequired: false,
      }),
    };
  }

  public setCallbacks(callbacks: PaymentHostCallbacks): void {
    this._callbacks = callbacks;
  }

  public escapeHtml(str: string | null | undefined): string {
    return escapeHtml(str);
  }

  public isValidRedirectUrl(url: string, options?: { allowExternal?: boolean }): boolean {
    return isValidRedirectUrl(url, options);
  }

  public safeRedirect(url: string, options?: { fallback?: string; allowExternal?: boolean }): void {
    safeRedirect(url, options);
  }

  public getVaultSettings(): VaultSettings {
    return this._callbacks.getVaultSettings();
  }

  public getCustomerContext(): PaymentCustomerContext {
    return this._callbacks.getCustomerContext();
  }

  public fetchWithTimeout(url: string, options: RequestInit = {}, timeoutMs = 30000): Promise<Response> {
    return fetchWithTimeout(url, options, timeoutMs);
  }

  public loadScript(src: string): Promise<void> {
    return loadScript(src);
  }

  public async handlePaymentFlow(
    session: PaymentSessionResultDto,
    options: PaymentFlowOptions = {},
  ): Promise<void> {
    const renderSeq = ++this._renderSequence;
    await this.teardownCurrentAdapter(false);
    if (renderSeq !== this._renderSequence) {
      return;
    }

    this.currentSession = session;
    this.invoiceId = session.invoiceId ?? null;

    switch (session.integrationType) {
      case this.IntegrationType.Redirect:
        if (!session.redirectUrl) {
          throw new Error("No redirect URL provided by payment provider.");
        }
        this.safeRedirect(session.redirectUrl, { allowExternal: true });
        return;

      case this.IntegrationType.HostedFields:
      case this.IntegrationType.Widget:
        await this._handleAdapterFlow(session, options, renderSeq);
        return;

      case this.IntegrationType.DirectForm:
        await this._handleDirectFormFlow(session, options, renderSeq);
        return;

      default:
        throw new Error(`Unsupported payment integration type: ${session.integrationType}`);
    }
  }

  public async submitPayment(
    invoiceId: string,
    options: PaymentSubmitOptions = {},
  ): Promise<ProcessPaymentResultDto> {
    if (!this.currentAdapter) {
      throw new Error("No payment adapter is active. Select a payment method first.");
    }
    if (typeof this.currentAdapter.submit !== "function") {
      throw new Error("Active payment adapter does not implement submit().");
    }

    const customerContext = this.getCustomerContext();
    const vaultSettings = this.getVaultSettings();

    const mergedOptions: PaymentSubmitOptions = {
      invoiceId,
      email: options.email ?? customerContext.email,
      customerEmail: options.customerEmail ?? customerContext.email,
      customerName: options.customerName ?? customerContext.billingAddress?.name ?? customerContext.shippingAddress?.name ?? "",
      billingAddress: options.billingAddress ?? customerContext.billingAddress,
      shippingAddress: options.shippingAddress ?? customerContext.shippingAddress,
      shippingMethod: options.shippingMethod ?? (customerContext.isDigitalOnly ? "05" : "03"),
      productCode: options.productCode ?? (customerContext.isDigitalOnly ? "DIG" : "PHY"),
      savePaymentMethod: options.savePaymentMethod ?? vaultSettings.savePaymentMethod,
      setAsDefaultMethod: options.setAsDefaultMethod ?? vaultSettings.setAsDefaultMethod,
      returnUrl: options.returnUrl,
      idempotencyKey: options.idempotencyKey,
      acceptedTerms: options.acceptedTerms ?? customerContext.acceptedTerms,
      acceptedRecurringBilling: options.acceptedRecurringBilling ?? customerContext.acceptedRecurringBilling,
    };

    return this.currentAdapter.submit(invoiceId, mergedOptions);
  }

  public async teardownCurrentAdapter(invalidateSequence = true): Promise<void> {
    if (invalidateSequence) {
      this._renderSequence++;
    }

    const adapter = this.currentAdapter;
    this.currentAdapter = null;
    this.currentSession = null;

    if (adapter && typeof adapter.teardown === "function") {
      try {
        await adapter.teardown();
      } catch (error) {
        console.warn("[PaymentHost] Error tearing down payment adapter:", error);
      }
    }
  }

  public createFormFields(fields: PaymentFormFieldDto[]): DocumentFragment {
    const fragment = document.createDocumentFragment();

    for (const field of fields) {
      const wrapper = document.createElement("div");
      wrapper.className = "mb-4";

      const label = document.createElement("label");
      label.className = "checkout-label-compact";
      label.htmlFor = field.key;
      label.textContent = field.label;

      if (field.isRequired) {
        const star = document.createElement("span");
        star.className = "text-red-500 ml-0.5";
        star.setAttribute("aria-hidden", "true");
        star.textContent = "*";
        label.appendChild(star);
      }

      wrapper.appendChild(label);

      let inputEl: HTMLInputElement | HTMLSelectElement | HTMLTextAreaElement;
      const normalizedType = (field.fieldType || "text").toLowerCase();

      if (normalizedType === "select" && Array.isArray(field.options)) {
        const select = document.createElement("select");
        select.className = "checkout-input-compact";
        for (const opt of field.options) {
          const option = document.createElement("option");
          option.value = opt.value;
          option.textContent = opt.label;
          if (field.defaultValue && opt.value === field.defaultValue) {
            option.selected = true;
          }
          select.appendChild(option);
        }
        inputEl = select;
      } else if (normalizedType === "textarea") {
        const textarea = document.createElement("textarea");
        textarea.rows = 3;
        textarea.className = "checkout-input-compact";
        textarea.value = field.defaultValue ?? "";
        if (field.placeholder) {
          textarea.placeholder = field.placeholder;
        }
        inputEl = textarea;
      } else {
        const input = document.createElement("input");
        if (normalizedType === "phone" || normalizedType === "tel") {
          input.type = "tel";
          input.inputMode = "tel";
        } else if (
          normalizedType === "date" ||
          normalizedType === "number" ||
          normalizedType === "email"
        ) {
          input.type = normalizedType;
        } else {
          input.type = "text";
        }
        input.className = "checkout-input-compact";
        input.value = field.defaultValue ?? "";
        if (field.placeholder) {
          input.placeholder = field.placeholder;
        }
        inputEl = input;
      }

      inputEl.id = field.key;
      inputEl.name = field.key;
      if (field.isRequired) {
        inputEl.required = true;
      }
      inputEl.addEventListener("input", () => {
        inputEl.classList.remove("checkout-input-error");
        inputEl.removeAttribute("aria-invalid");
        inputEl.removeAttribute("aria-describedby");
        const existingError = wrapper.querySelector(".field-error");
        existingError?.remove();
      });

      wrapper.appendChild(inputEl);

      if (field.description) {
        const desc = document.createElement("p");
        desc.className = "text-xs text-gray-500 mt-1";
        desc.textContent = field.description;
        wrapper.appendChild(desc);
      }

      fragment.appendChild(wrapper);
    }

    return fragment;
  }

  private _findFormFieldElement(
    key: string,
  ): HTMLInputElement | HTMLSelectElement | HTMLTextAreaElement | null {
    const scope =
      document.getElementById("direct-form-container") ??
      document.getElementById("payment-form-container");
    if (scope) {
      const candidates = scope.querySelectorAll<HTMLInputElement | HTMLSelectElement | HTMLTextAreaElement>(
        "input, select, textarea",
      );
      for (const el of candidates) {
        if (el.id === key || el.name === key) {
          return el;
        }
      }
    }
    return document.getElementById(key) as
      | HTMLInputElement
      | HTMLSelectElement
      | HTMLTextAreaElement
      | null;
  }

  public collectFormData(fields: PaymentFormFieldDto[]): Record<string, string> {
    const data: Record<string, string> = {};
    for (const field of fields) {
      const element = this._findFormFieldElement(field.key);
      if (element) {
        data[field.key] = element.value;
      }
    }
    return data;
  }

  public validateFormData(fields: PaymentFormFieldDto[]): {
    isValid: boolean;
    errors: Record<string, string>;
  } {
    const errors: Record<string, string> = {};
    let isValid = true;

    for (const field of fields) {
      const element = this._findFormFieldElement(field.key);
      if (!element) {
        continue;
      }

      const value = element.value.trim();
      if (field.isRequired && !value) {
        errors[field.key] = field.validationMessage || `${field.label} is required.`;
        isValid = false;
        continue;
      }

      if (value && (field.fieldType || "").toLowerCase() === "email" && !isValidEmail(value)) {
        errors[field.key] = field.validationMessage || `Please enter a valid ${field.label.toLowerCase()}.`;
        isValid = false;
        continue;
      }

      if (value && field.validationPattern) {
        try {
          const regex = new RegExp(field.validationPattern);
          if (!regex.test(value)) {
            errors[field.key] = field.validationMessage || `${field.label} is invalid.`;
            isValid = false;
          }
        } catch (regexError) {
          console.warn(`[PaymentHost] Invalid validation pattern for '${field.key}':`, regexError);
        }
      }
    }

    return { isValid, errors };
  }

  public displayErrors(errors: Record<string, string>): void {
    this.clearErrors();
    for (const [key, message] of Object.entries(errors)) {
      const element = this._findFormFieldElement(key);
      if (!element || !element.parentElement) {
        continue;
      }
      const errorId = `${key}-error`;
      element.classList.add("checkout-input-error");
      element.setAttribute("aria-invalid", "true");
      element.setAttribute("aria-describedby", errorId);
      const errorEl = document.createElement("p");
      errorEl.id = errorId;
      errorEl.className = "field-error checkout-error text-xs mt-1";
      errorEl.setAttribute("role", "alert");
      errorEl.textContent = message;
      element.parentElement.appendChild(errorEl);
    }
  }

  public clearErrors(): void {
    const scope =
      document.getElementById("direct-form-container") ??
      document.getElementById("payment-form-container") ??
      document;
    scope.querySelectorAll(".field-error").forEach((el) => el.remove());
    scope.querySelectorAll(".checkout-input-error").forEach((el) => {
      el.classList.remove("checkout-input-error");
      el.removeAttribute("aria-invalid");
      el.removeAttribute("aria-describedby");
    });
  }

  public getMethodIcon(method: PaymentMethodDto): string {
    if (method.iconMediaUrl) {
      return sanitizeIconHtml(
        `<img src="${escapeHtml(method.iconMediaUrl)}" alt="${escapeHtml(method.displayName)}" class="h-6 w-auto object-contain" />`,
      );
    }
    if (method.checkoutIconHtml) {
      return sanitizeIconHtml(method.checkoutIconHtml);
    }
    if (method.iconHtml) {
      return sanitizeIconHtml(method.iconHtml);
    }
    if (method.icon && (method.icon.startsWith("http") || method.icon.startsWith("/"))) {
      return sanitizeIconHtml(
        `<img src="${escapeHtml(method.icon)}" alt="${escapeHtml(method.displayName)}" class="h-6 w-auto object-contain" />`,
      );
    }

    const typeKey = (method.methodType || method.methodAlias || "").toLowerCase();
    if (typeKey.includes("apple")) return DEFAULT_METHOD_ICONS.applepay;
    if (typeKey.includes("google")) return DEFAULT_METHOD_ICONS.googlepay;
    if (typeKey.includes("bank") || typeKey.includes("ideal") || typeKey.includes("sepa")) {
      return DEFAULT_METHOD_ICONS.bank;
    }
    return DEFAULT_METHOD_ICONS.cards;
  }

  public getMethodStyle(method: PaymentMethodDto, isSelected = false): string {
    const style = method.checkoutStyle;
    if (!style) {
      return "";
    }

    const parts: string[] = [];
    const bg = sanitizeCssColor(isSelected && style.selectedBackgroundColor ? style.selectedBackgroundColor : style.backgroundColor);
    const border = sanitizeCssColor(isSelected && style.selectedBorderColor ? style.selectedBorderColor : style.borderColor);
    const text = sanitizeCssColor(isSelected && style.selectedTextColor ? style.selectedTextColor : style.textColor);

    if (bg) parts.push(`background-color: ${bg}`);
    if (border) parts.push(`border-color: ${border}`);
    if (text) parts.push(`color: ${text}`);
    return parts.join("; ");
  }

  private async _handleAdapterFlow(
    session: PaymentSessionResultDto,
    options: PaymentFlowOptions,
    renderSeq: number,
  ): Promise<void> {
    const { containerId, onReady, onError } = options;
    const defaultId =
      session.integrationType === this.IntegrationType.HostedFields
        ? "hosted-fields-container"
        : "widget-container";

    try {
      const container = document.getElementById(containerId ?? defaultId);
      if (!container) {
        throw new Error(`Payment container '${containerId ?? defaultId}' not found.`);
      }

      if (!session.adapterUrl) {
        throw new Error(
          `Payment method '${session.providerAlias ?? "unknown"}' requires an adapterUrl.`,
        );
      }

      if (session.javaScriptSdkUrl) {
        await this.loadScript(session.javaScriptSdkUrl);
        if (renderSeq !== this._renderSequence) return;
      }

      await this.loadScript(session.adapterUrl);
      if (renderSeq !== this._renderSequence) return;

      const adapters = window.MerchelloPaymentAdapters ?? {};
      const providerKey = session.providerAlias ?? "";
      const providerMethodKey = session.methodAlias ? `${providerKey}:${session.methodAlias}` : "";
      const adapter = (providerMethodKey ? adapters[providerMethodKey] : undefined) ?? adapters[providerKey];

      if (!adapter || typeof adapter.render !== "function") {
        throw new Error(`Payment adapter not registered for '${providerMethodKey || providerKey}'.`);
      }

      this.currentAdapter = adapter;
      await adapter.render(container, session, this);

      if (renderSeq !== this._renderSequence) {
        if (typeof adapter.teardown === "function") {
          try {
            await adapter.teardown();
          } catch (teardownError) {
            console.warn("[PaymentHost] Superseded adapter teardown failed:", teardownError);
          }
        }
        if (this.currentAdapter === adapter) {
          this.currentAdapter = null;
        }
        return;
      }

      onReady?.(session);
    } catch (error) {
      if (renderSeq !== this._renderSequence) {
        return;
      }
      await this.teardownCurrentAdapter(false);
      const err = error instanceof Error ? error : new Error(String(error));
      onError?.(err);
      throw err;
    }
  }

  private async _handleDirectFormFlow(
    session: PaymentSessionResultDto,
    options: PaymentFlowOptions,
    renderSeq: number,
  ): Promise<void> {
    const { containerId = "direct-form-container", onReady, onError } = options;

    try {
      if (renderSeq !== this._renderSequence) return;
      const container = document.getElementById(containerId);
      if (!container) {
        throw new Error(`Direct form container '${containerId}' not found.`);
      }

      container.replaceChildren();
      const fields = session.formFields ?? [];
      if (fields.length > 0) {
        container.appendChild(this.createFormFields(fields));
      }

      this.currentAdapter = {
        render: () => undefined,
        submit: async (invoiceId: string, submitOptions?: PaymentSubmitOptions) => {
          const validation = this.validateFormData(fields);
          if (!validation.isValid) {
            this.displayErrors(validation.errors);
            const firstError = Object.values(validation.errors)[0] ?? "Please complete required payment fields.";
            return { success: false, error: firstError, errorMessage: firstError, isFieldValidationError: true };
          }
          this.clearErrors();
          const formData = this.collectFormData(fields);
          const ctx = this.getCustomerContext();
          return checkoutApi.processDirectPayment({
            invoiceId: invoiceId || session.invoiceId || null,
            providerAlias: session.providerAlias ?? "",
            methodAlias: session.methodAlias ?? null,
            formData,
            idempotencyKey: submitOptions?.idempotencyKey,
            acceptedTerms: submitOptions?.acceptedTerms ?? ctx.acceptedTerms,
            acceptedRecurringBilling: submitOptions?.acceptedRecurringBilling ?? ctx.acceptedRecurringBilling,
          });
        },
        teardown: () => {
          container.replaceChildren();
        },
      };

      onReady?.(session);
    } catch (error) {
      if (renderSeq !== this._renderSequence) return;
      await this.teardownCurrentAdapter(false);
      const err = error instanceof Error ? error : new Error(String(error));
      onError?.(err);
      throw err;
    }
  }
}

export function installGlobalPaymentHost(host: PaymentHost): void {
  const existing = window.MerchelloPayment;
  if (existing && existing !== host) {
    if (!host.apiBaseUrl && existing.apiBaseUrl) host.apiBaseUrl = existing.apiBaseUrl;
    if (!host.storeKey && existing.storeKey) host.storeKey = existing.storeKey;
    if (!host.checkoutBaseUrl && existing.checkoutBaseUrl) host.checkoutBaseUrl = existing.checkoutBaseUrl;
    if (!host.storeHomeUrl && existing.storeHomeUrl) host.storeHomeUrl = existing.storeHomeUrl;
  }
  window.MerchelloPayment = host;
  window.MerchelloPaymentAdapters = window.MerchelloPaymentAdapters || {};
  window.MerchelloExpressAdapters = window.MerchelloExpressAdapters || {};
}
