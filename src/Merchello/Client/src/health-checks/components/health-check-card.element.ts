import {
  LitElement,
  css,
  html,
  nothing,
  customElement,
  property,
} from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import type {
  HealthCheckMetadataDto,
  HealthCheckResultDto,
} from "@health-checks/types/health-check.types.js";
import { localizeTerm } from "@localization/utils/localize.js";

@customElement("merchello-health-check-card")
export class MerchelloHealthCheckCardElement extends UmbElementMixin(LitElement) {
  @property({ type: Object })
  metadata: HealthCheckMetadataDto | null = null;

  @property({ type: Object })
  result: HealthCheckResultDto | null = null;

  @property({ type: Boolean, attribute: "is-running" })
  isRunning = false;

  private _onClick(e: Event): void {
    if (!this.metadata || this.isRunning) return;
    if (e.composedPath().some((n) => n instanceof HTMLElement && n.tagName === "UUI-BUTTON")) return;
    this.dispatchEvent(new CustomEvent("check-detail", {
      detail: { alias: this.metadata.alias },
      bubbles: true,
      composed: true,
    }));
  }

  private _onKeydown(e: KeyboardEvent): void {
    if (e.key !== "Enter" && e.key !== " ") return;
    if (e.composedPath().some((n) => n instanceof HTMLElement && n.tagName === "UUI-BUTTON")) return;
    e.preventDefault();
    this._onClick(e);
  }

  private _onRerun(e: Event): void {
    e.stopPropagation();
    if (!this.metadata || this.isRunning) return;
    this.dispatchEvent(new CustomEvent("check-rerun", {
      detail: { alias: this.metadata.alias },
      bubbles: true,
      composed: true,
    }));
  }

  private _getStatusColor(): string {
    if (!this.result) return "var(--uui-color-border)";
    switch (this.result.status) {
      case "error": return "var(--uui-color-danger)";
      case "warning": return "var(--merchello-color-warning-status-background, #8a6500)";
      case "success": return "var(--uui-color-positive)";
      default: return "var(--uui-color-border)";
    }
  }

  private _getStatusIcon(): string {
    if (!this.result) return "icon-science";
    switch (this.result.status) {
      case "error": return "icon-alert";
      case "warning": return "icon-alert";
      case "success": return "icon-check";
      default: return "icon-science";
    }
  }

  private _getStatusLabel(): string {
    if (!this.result) {
      return localizeTerm(this, "merchelloHealthChecks_notChecked", "Not checked");
    }
    switch (this.result.status) {
      case "error":
        return localizeTerm(this, "merchelloStatus_error", "Error");
      case "warning":
        return localizeTerm(this, "merchelloStatus_warning", "Warning");
      case "success":
        return localizeTerm(this, "merchelloStatus_healthy", "Healthy");
      default:
        return localizeTerm(this, "merchelloCommon_unknown", "Unknown");
    }
  }

  override render() {
    if (!this.metadata) return nothing;

    const hasResult = this.result !== null;
    const statusColor = this._getStatusColor();
    const isInteractive = !hasResult || this.result!.affectedCount > 0;

    return html`
      <div
        role=${isInteractive ? "button" : "region"}
        tabindex=${isInteractive && !this.isRunning ? "0" : "-1"}
        aria-disabled=${this.isRunning ? "true" : "false"}
        class="card ${isInteractive ? "interactive" : "static"} ${this.isRunning ? "disabled" : ""}"
        style="--status-color: ${statusColor}"
        @click=${this._onClick}
        @keydown=${this._onKeydown}>

        <div class="card-header">
          <div class="card-icon">
            <umb-icon name=${this.metadata.icon}></umb-icon>
          </div>
          <div class="card-status">
            ${this.isRunning
              ? html`<uui-loader-circle></uui-loader-circle>`
              : hasResult
                ? html`
                    <div class="status-indicator">
                      <umb-icon name=${this._getStatusIcon()}></umb-icon>
                      <span class="status-label">${this._getStatusLabel()}</span>
                    </div>
                  `
                : html`<span class="status-idle">${localizeTerm(this, "merchelloHealthChecks_notChecked", "Not checked")}</span>`
            }
          </div>
        </div>

        <div class="card-body">
          <h3 class="card-title">${this.metadata.name}</h3>
          <p class="card-description">${this.metadata.description}</p>
        </div>

        ${hasResult && !this.isRunning
          ? html`
              <div class="card-footer">
                <span class="card-summary">${this.result!.summary}</span>
                <div class="card-footer-actions">
                  ${this.result!.affectedCount > 0
                    ? html`<span class="affected-count">${this.result!.affectedCount}</span>`
                    : nothing}
                  <uui-button
                    compact
                    look="secondary"
                    label=${localizeTerm(this, "merchelloHealthChecks_rerunCheck", "Re-run %0%", this.metadata.name)}
                    @click=${this._onRerun}>
                    <uui-icon name="icon-refresh"></uui-icon>
                  </uui-button>
                </div>
              </div>
            `
          : nothing
        }

      </div>
    `;
  }

  static override readonly styles = css`
    :host {
      display: block;
      height: 100%;
    }

    .card {
      all: unset;
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-space-5);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      border-inline-start: 4px solid var(--status-color, var(--uui-color-border));
      background: var(--uui-color-surface);
      cursor: default;
      transition: box-shadow 0.15s ease, border-color 0.15s ease;
      box-sizing: border-box;
      position: relative;
      text-align: start;
      width: 100%;
      height: 100%;
    }

    .card.interactive {
      cursor: pointer;
    }

    .card.interactive:hover:not(.disabled) {
      box-shadow: var(--uui-shadow-depth-1);
      border-color: var(--uui-color-border-emphasis);
    }

    .card:focus-visible {
      outline: 2px solid var(--uui-color-focus);
      outline-offset: 2px;
    }

    .card.disabled {
      cursor: default;
      opacity: 0.7;
    }

    .card-header {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: var(--uui-size-space-3);
    }

    .card-icon {
      display: flex;
      align-items: center;
      justify-content: center;
      width: 36px;
      height: 36px;
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface-alt);
      color: var(--uui-color-text-alt);
      font-size: 18px;
      flex-shrink: 0;
    }

    .card-status {
      display: flex;
      align-items: center;
    }

    .status-indicator {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-1);
      color: var(--status-color);
      font-size: var(--uui-type-small-size);
      font-weight: 600;
    }

    .status-idle {
      color: var(--uui-color-text-alt);
      font-size: var(--uui-type-small-size);
    }

    .card-body {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-1);
      flex: 1;
    }

    .card-title {
      margin: 0;
      font-size: var(--uui-type-default-size);
      font-weight: 600;
      color: var(--uui-color-text);
    }

    .card-description {
      margin: 0;
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text-alt);
      line-height: 1.4;
    }

    .card-footer {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: var(--uui-size-space-2);
      padding-top: var(--uui-size-space-2);
      border-top: 1px solid var(--uui-color-border);
    }

    .card-summary {
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text);
    }

    .card-footer-actions {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      flex-shrink: 0;
    }

    .affected-count {
      display: inline-flex;
      align-items: center;
      justify-content: center;
      min-width: 24px;
      height: 24px;
      padding: 0 var(--uui-size-space-2);
      border-radius: 12px;
      background: var(--status-color);
      color: #fff;
      font-size: var(--uui-type-small-size);
      font-weight: 600;
      flex-shrink: 0;
    }

    uui-loader-circle {
      font-size: 20px;
    }
  `;
}

export default MerchelloHealthCheckCardElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-health-check-card": MerchelloHealthCheckCardElement;
  }
}
