import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, property } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { localizeTerm } from "@localization/utils/localize.js";

/**
 * Says that the data of an edit form could not be loaded, with a button to try again.
 * Show it instead of the form and keep Save disabled: saving a form that never loaded would overwrite stored values.
 *
 * @fires retry - The user asked to load the data again.
 */
@customElement("merchello-load-error")
export class MerchelloLoadErrorElement extends UmbElementMixin(LitElement) {
  /** The error returned by the server. */
  @property({ type: String })
  message = "";

  /** Set when only choices are missing (a list of countries, for example), so the form can still be saved. */
  @property({ type: Boolean, attribute: "can-save" })
  canSave = false;

  private _handleRetry(): void {
    this.dispatchEvent(new CustomEvent("retry", { bubbles: true, composed: true }));
  }

  override render(): unknown {
    const retryLabel = localizeTerm(this, "merchelloCommon_retry", "Retry");

    return html`
      <div class="load-error" role="alert">
        <uui-icon name="icon-alert"></uui-icon>
        <div class="text">
          <strong>
            ${this.canSave
              ? localizeTerm(this, "merchelloCommon_choicesLoadFailed", "Some choices could not be loaded.")
              : localizeTerm(
                  this,
                  "merchelloCommon_loadFailedCannotSave",
                  "This could not be loaded, so nothing can be saved yet.",
                )}
          </strong>
          ${this.message ? html`<p>${this.message}</p>` : nothing}
        </div>
        <uui-button look="outline" label=${retryLabel} @click=${this._handleRetry}>${retryLabel}</uui-button>
      </div>
    `;
  }

  static override readonly styles = css`
    :host {
      display: block;
      margin-bottom: var(--uui-size-space-4);
    }

    .load-error {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-space-4);
      border: 1px solid var(--uui-color-danger-standalone);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface);
      color: var(--uui-color-text);
    }

    .load-error > uui-icon {
      flex-shrink: 0;
      color: var(--uui-color-danger-standalone);
    }

    .text {
      flex: 1;
      min-width: 0;
      overflow-wrap: anywhere;
    }

    p {
      margin: var(--uui-size-space-1) 0 0;
      font-size: 0.875rem;
    }
  `;
}

export default MerchelloLoadErrorElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-load-error": MerchelloLoadErrorElement;
  }
}
