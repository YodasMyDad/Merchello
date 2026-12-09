import { html, nothing, type PropertyValues, type TemplateResult } from "lit";
import { customElement, property } from "lit/decorators.js";
import { unsafeHTML } from "lit/directives/unsafe-html.js";
import type { CheckoutEngine } from "../engine/checkout-engine.js";
import { LightDomElement } from "./light-dom-element.js";

const FOCUSABLE_SELECTOR =
  'a[href], button:not([disabled]), input:not([disabled]), select:not([disabled]), textarea:not([disabled]), [tabindex]:not([tabindex="-1"])';

@customElement("merchello-terms-modal")
export class MerchelloTermsModalElement extends LightDomElement {
  @property({ attribute: false })
  public engine!: CheckoutEngine;

  private _wasOpen = false;
  private _previousFocus: HTMLElement | null = null;

  private readonly _onKeyDown = (event: KeyboardEvent): void => {
    if (!this.engine?.state.isTermsModalOpen) {
      return;
    }

    if (event.key === "Escape") {
      event.preventDefault();
      this.engine.closeTermsModal();
      return;
    }

    if (event.key === "Tab") {
      this._trapFocus(event);
    }
  };

  public override connectedCallback(): void {
    super.connectedCallback();
    window.addEventListener("keydown", this._onKeyDown);
  }

  public override disconnectedCallback(): void {
    super.disconnectedCallback();
    window.removeEventListener("keydown", this._onKeyDown);
    if (this._wasOpen) {
      document.body.style.overflow = "";
      this._wasOpen = false;
    }
  }

  protected override updated(_changed: PropertyValues): void {
    const isOpen = Boolean(this.engine?.state.isTermsModalOpen);
    if (isOpen && !this._wasOpen) {
      this._wasOpen = true;
      this._previousFocus =
        document.activeElement instanceof HTMLElement ? document.activeElement : null;
      document.body.style.overflow = "hidden";
      const dialog = this.querySelector<HTMLElement>('[role="dialog"]');
      const focusable = dialog?.querySelector<HTMLElement>(FOCUSABLE_SELECTOR);
      focusable?.focus();
    } else if (!isOpen && this._wasOpen) {
      this._wasOpen = false;
      document.body.style.overflow = "";
      if (this._previousFocus && this._previousFocus.isConnected) {
        this._previousFocus.focus();
      }
      this._previousFocus = null;
    }
  }

  private _trapFocus(event: KeyboardEvent): void {
    const dialog = this.querySelector<HTMLElement>('[role="dialog"]');
    if (!dialog) return;
    const focusables = Array.from(dialog.querySelectorAll<HTMLElement>(FOCUSABLE_SELECTOR)).filter(
      (el) => el.offsetParent !== null || el === document.activeElement,
    );
    if (focusables.length === 0) return;
    const first = focusables[0];
    const last = focusables[focusables.length - 1];
    if (event.shiftKey) {
      if (document.activeElement === first || !dialog.contains(document.activeElement)) {
        event.preventDefault();
        last.focus();
      }
    } else if (document.activeElement === last || !dialog.contains(document.activeElement)) {
      event.preventDefault();
      first.focus();
    }
  }

  protected override render(): TemplateResult | typeof nothing {
    if (!this.engine || !this.engine.state.isTermsModalOpen) {
      return nothing;
    }

    const s = this.engine.state;
    return html`
      <div
        class="fixed inset-0 z-50 flex justify-end bg-black/50 backdrop-blur-[1px]"
        role="dialog"
        aria-modal="true"
        aria-labelledby="terms-modal-title"
        @click=${(e: MouseEvent) => {
          if (e.target === e.currentTarget) {
            this.engine.closeTermsModal();
          }
        }}
      >
        <div
          class="relative w-full max-w-lg h-full shadow-2xl flex flex-col"
          style="background-color: var(--checkout-surface, #ffffff); color: var(--checkout-text, #111827);"
        >
          <div
            class="flex items-center justify-between px-5 py-4 border-b flex-shrink-0"
            style="border-color: var(--checkout-border, #e5e7eb);"
          >
            <h3 id="terms-modal-title" class="font-heading text-lg font-semibold">
              ${s.termsModalTitle}
            </h3>
            <button
              type="button"
              @click=${() => this.engine.closeTermsModal()}
              class="checkout-icon-button text-gray-500 hover:text-gray-900"
              aria-label=${this.engine.t("checkout.closeModal", "Close modal")}
            >
              <svg class="w-5 h-5" fill="none" stroke="currentColor" viewBox="0 0 24 24" aria-hidden="true">
                <path stroke-linecap="round" stroke-linejoin="round" stroke-width="2" d="M6 18L18 6M6 6l12 12"></path>
              </svg>
            </button>
          </div>

          <div class="flex-1 overflow-y-auto p-6">
            ${s.isTermsLoading
              ? html`
                  <div
                    class="flex items-center justify-center py-12"
                    role="status"
                    aria-label=${this.engine.t("checkout.loadingContent", "Loading content")}
                  >
                    <svg class="animate-spin h-7 w-7 text-accent" viewBox="0 0 24 24" aria-hidden="true">
                      <circle class="opacity-25" cx="12" cy="12" r="10" stroke="currentColor" stroke-width="4" fill="none"></circle>
                      <path class="opacity-75" fill="currentColor" d="M4 12a8 8 0 018-8V0C5.373 0 0 5.373 0 12h4z"></path>
                    </svg>
                  </div>
                `
              : html`<div class="checkout-prose">${unsafeHTML(s.termsModalHtml)}</div>`}
          </div>
        </div>
      </div>
    `;
  }
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-terms-modal": MerchelloTermsModalElement;
  }
}
