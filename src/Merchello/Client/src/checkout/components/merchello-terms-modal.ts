import { html, nothing, type TemplateResult } from "lit";
import { customElement, property } from "lit/decorators.js";
import { unsafeHTML } from "lit/directives/unsafe-html.js";
import type { CheckoutEngine } from "../engine/checkout-engine.js";
import { LightDomElement } from "./light-dom-element.js";

@customElement("merchello-terms-modal")
export class MerchelloTermsModalElement extends LightDomElement {
  @property({ attribute: false })
  public engine!: CheckoutEngine;

  private readonly _onKeyDown = (event: KeyboardEvent): void => {
    if (event.key === "Escape" && this.engine?.state.isTermsModalOpen) {
      this.engine.closeTermsModal();
    }
  };

  public override connectedCallback(): void {
    super.connectedCallback();
    window.addEventListener("keydown", this._onKeyDown);
  }

  public override disconnectedCallback(): void {
    super.disconnectedCallback();
    window.removeEventListener("keydown", this._onKeyDown);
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
        <div class="relative bg-white w-full max-w-lg h-full shadow-2xl flex flex-col">
          <div class="flex items-center justify-between px-5 py-4 border-b border-gray-200 flex-shrink-0">
            <h3 id="terms-modal-title" class="font-heading text-lg font-semibold text-gray-900">
              ${s.termsModalTitle}
            </h3>
            <button
              type="button"
              @click=${() => this.engine.closeTermsModal()}
              class="checkout-icon-button text-gray-500 hover:text-gray-900"
              aria-label="Close modal"
            >
              <svg class="w-5 h-5" fill="none" stroke="currentColor" viewBox="0 0 24 24">
                <path stroke-linecap="round" stroke-linejoin="round" stroke-width="2" d="M6 18L18 6M6 6l12 12"></path>
              </svg>
            </button>
          </div>

          <div class="flex-1 overflow-y-auto p-6">
            ${s.isTermsLoading
              ? html`
                  <div class="flex items-center justify-center py-12" role="status" aria-label="Loading content">
                    <svg class="animate-spin h-7 w-7 text-accent" viewBox="0 0 24 24">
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
