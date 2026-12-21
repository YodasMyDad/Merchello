import {
  LitElement,
  css,
  html,
  nothing,
  customElement,
  state,
} from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import { MERCHELLO_STORE_CHANGED_EVENT } from "@stores/services/active-store.store.js";
import { MERCHELLO_HEALTH_CHECK_DETAIL_MODAL } from "@health-checks/modals/health-check-detail-modal.token.js";
import type {
  HealthCheckMetadataDto,
  HealthCheckResultDto,
} from "@health-checks/types/health-check.types.js";
import "@health-checks/components/health-check-card.element.js";
import { localizeTerm } from "@localization/utils/localize.js";

interface CheckState {
  metadata: HealthCheckMetadataDto;
  result: HealthCheckResultDto | null;
  isRunning: boolean;
}

const STATUS_ORDER: Record<string, number> = {
  error: 0,
  warning: 1,
  success: 2,
};

@customElement("merchello-health-checks-dashboard")
export class MerchelloHealthChecksDashboardElement extends UmbElementMixin(LitElement) {
  @state() private _checks: CheckState[] = [];
  @state() private _isLoadingChecks = true;
  @state() private _isRunningAll = false;
  @state() private _errorMessage: string | null = null;

  #modalManager: UmbModalManagerContext | undefined;
  #notificationContext?: UmbNotificationContext;
  #isConnected = false;
  #runTokens: Map<string, number> = new Map();
  #storeGeneration = 0;

  #handleStoreChanged = (): void => {
    this.#storeGeneration += 1;
    for (const [alias, token] of this.#runTokens.entries()) {
      this.#runTokens.set(alias, token + 1);
    }
    this._isRunningAll = false;
    this._checks = this._checks.map((c) => ({ ...c, result: null, isRunning: false }));
    void this._loadAvailableChecks();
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
    this.#isConnected = true;
    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
    void this._loadAvailableChecks();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
    window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
  }

  private async _loadAvailableChecks(): Promise<void> {
    const generation = this.#storeGeneration;
    this._isLoadingChecks = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.getHealthChecks();
    if (!this.#isConnected || this.#storeGeneration !== generation) return;

    this._isLoadingChecks = false;

    if (error || !data) {
      this._errorMessage =
        error?.message ??
        localizeTerm(this, "merchelloHealthChecks_failedToLoad", "Failed to load health checks.");
      return;
    }

    this._checks = data
      .sort((a, b) => a.sortOrder - b.sortOrder || a.name.localeCompare(b.name))
      .map((metadata) => ({ metadata, result: null, isRunning: false }));
  }

  private async _runAllChecks(): Promise<void> {
    if (this._isRunningAll || this._isLoadingChecks) return;
    const generation = this.#storeGeneration;
    this._isRunningAll = true;

    // Mark all as running and assign per-check run tokens
    const checksSnapshot = this._checks.map((c) => {
      const nextToken = (this.#runTokens.get(c.metadata.alias) ?? 0) + 1;
      this.#runTokens.set(c.metadata.alias, nextToken);
      return { alias: c.metadata.alias, token: nextToken };
    });
    this._checks = this._checks.map((c) => ({ ...c, isRunning: true, result: null }));

    // Run all checks in parallel, update each card as it completes
    const promises = checksSnapshot.map(async ({ alias, token }) => {
      const { data, error } = await MerchelloApi.runHealthCheck(alias);
      if (!this.#isConnected || this.#storeGeneration !== generation || this.#runTokens.get(alias) !== token) return;

      if (error) {
        const checkName = this._checks.find((c) => c.metadata.alias === alias)?.metadata.name ?? alias;
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloHealthChecks_checkFailed", "%0% failed", checkName),
            message: error.message,
          },
        });
      }

      this._checks = this._checks.map((c) =>
        c.metadata.alias === alias
          ? { ...c, result: error ? null : (data ?? null), isRunning: false }
          : c,
      );

      // Re-sort after each completes
      this._sortChecks();
    });

    await Promise.allSettled(promises);
    if (this.#isConnected && this.#storeGeneration === generation) {
      this._isRunningAll = false;
    }
  }

  private async _runSingleCheck(alias: string): Promise<void> {
    const existing = this._checks.find((c) => c.metadata.alias === alias);
    if (!existing || existing.isRunning) return;

    const generation = this.#storeGeneration;
    const token = (this.#runTokens.get(alias) ?? 0) + 1;
    this.#runTokens.set(alias, token);

    this._checks = this._checks.map((c) =>
      c.metadata.alias === alias ? { ...c, isRunning: true } : c,
    );

    const { data, error } = await MerchelloApi.runHealthCheck(alias);
    if (!this.#isConnected || this.#storeGeneration !== generation || this.#runTokens.get(alias) !== token) return;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(
            this,
            "merchelloHealthChecks_checkFailed",
            "%0% failed",
            existing.metadata.name,
          ),
          message: error.message,
        },
      });
    }

    this._checks = this._checks.map((c) =>
      c.metadata.alias === alias
        ? { ...c, result: error ? null : (data ?? null), isRunning: false }
        : c,
    );

    this._sortChecks();
  }

  private _getCheckSortRank(check: CheckState): number {
    if (check.isRunning) return 3;
    const status = check.result?.status;
    if (!status) return 4;
    return STATUS_ORDER[status] ?? 2;
  }

  private _sortChecks(): void {
    // Strictly transitive comparator: error (0) < warning (1) < success (2) < running (3) < unrun (4)
    this._checks = [...this._checks].sort((a, b) => {
      const rankDiff = this._getCheckSortRank(a) - this._getCheckSortRank(b);
      if (rankDiff !== 0) return rankDiff;
      return a.metadata.sortOrder - b.metadata.sortOrder || a.metadata.name.localeCompare(b.metadata.name);
    });
  }

  private _handleCheckDetail(event: CustomEvent<{ alias: string }>): void {
    const alias = event.detail.alias;
    const check = this._checks.find((c) => c.metadata.alias === alias);
    if (!check || !this.#modalManager) return;

    // Only open detail if there are affected items
    if (!check.result || check.result.affectedCount === 0) {
      // Run the check if it hasn't been run yet
      if (!check.result) {
        void this._runSingleCheck(alias);
      }
      return;
    }

    this.#modalManager.open(this, MERCHELLO_HEALTH_CHECK_DETAIL_MODAL, {
      data: {
        alias: check.metadata.alias,
        name: check.metadata.name,
        description: check.metadata.description,
        icon: check.metadata.icon,
      },
    });
  }

  private _handleCheckRerun(event: CustomEvent<{ alias: string }>): void {
    void this._runSingleCheck(event.detail.alias);
  }

  private _renderHeader(): unknown {
    const anyRunning = this._checks.some((c) => c.isRunning);

    return html`
      <div class="header">
        <div class="header-text">
          <h2 class="header-title">${localizeTerm(this, "merchello_healthChecks", "Health Checks")}</h2>
          <p class="header-description">
            ${localizeTerm(
              this,
              "merchelloHealthChecks_description",
              "Monitor your store configuration and identify potential issues.",
            )}
          </p>
        </div>
        <uui-button
          look="primary"
          color="positive"
          label=${localizeTerm(this, "merchelloHealthChecks_runAllAria", "Run all health checks")}
          ?disabled=${anyRunning || this._isLoadingChecks}
          @click=${this._runAllChecks}>
          ${this._isRunningAll
            ? localizeTerm(this, "merchelloCommon_running", "Running...")
            : localizeTerm(this, "merchelloHealthChecks_runAllChecks", "Run All Checks")}
        </uui-button>
      </div>
    `;
  }

  private _renderChecks(): unknown {
    if (this._isLoadingChecks) {
      return html`<div class="loading"><uui-loader></uui-loader></div>`;
    }

    if (this._errorMessage) {
      const retryLabel = localizeTerm(this, "merchelloCommon_retry", "Retry");
      return html`
        <div class="error-banner" role="alert">
          <umb-icon name="icon-alert"></umb-icon>
          <span>${this._errorMessage}</span>
          <uui-button look="secondary" compact label=${retryLabel} @click=${this._loadAvailableChecks}>
            ${retryLabel}
          </uui-button>
        </div>
      `;
    }

    if (this._checks.length === 0) {
      return html`<p class="hint">${localizeTerm(this, "merchelloHealthChecks_noChecksRegistered", "No health checks are registered.")}</p>`;
    }

    return html`
      <div class="checks-grid">
        ${this._checks.map((check) => html`
          <merchello-health-check-card
            .metadata=${check.metadata}
            .result=${check.result}
            ?is-running=${check.isRunning}
            @check-detail=${this._handleCheckDetail}
            @check-rerun=${this._handleCheckRerun}>
          </merchello-health-check-card>
        `)}
      </div>
    `;
  }

  private _renderSummary(): unknown {
    const completed = this._checks.filter((c) => c.result !== null);
    if (completed.length === 0) return nothing;

    const errors = completed.filter((c) => c.result?.status === "error").length;
    const warnings = completed.filter((c) => c.result?.status === "warning").length;
    const success = completed.filter((c) => c.result?.status === "success").length;

    return html`
      <div class="summary-bar">
        ${errors > 0
          ? html`<span class="summary-badge summary-error">${errors === 1
              ? localizeTerm(this, "merchelloHealthChecks_errorCountSingular", "%0% error", errors)
              : localizeTerm(this, "merchelloHealthChecks_errorCountPlural", "%0% errors", errors)}</span>`
          : nothing}
        ${warnings > 0
          ? html`<span class="summary-badge summary-warning">${warnings === 1
              ? localizeTerm(this, "merchelloHealthChecks_warningCountSingular", "%0% warning", warnings)
              : localizeTerm(this, "merchelloHealthChecks_warningCountPlural", "%0% warnings", warnings)}</span>`
          : nothing}
        ${success > 0
          ? html`<span class="summary-badge summary-success">${localizeTerm(this, "merchelloHealthChecks_healthyCount", "%0% healthy", success)}</span>`
          : nothing}
      </div>
    `;
  }

  override render() {
    return html`
      <umb-body-layout header-fit-height main-no-padding>
        <div class="dashboard">
          ${this._renderHeader()}
          ${this._renderSummary()}
          ${this._renderChecks()}
        </div>
      </umb-body-layout>
    `;
  }

  static override readonly styles = css`
    :host {
      display: block;
      height: 100%;
    }

    .dashboard {
      padding: var(--uui-size-layout-1);
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-5);
    }

    .header {
      display: flex;
      align-items: flex-start;
      justify-content: space-between;
      gap: var(--uui-size-space-4);
      flex-wrap: wrap;
    }

    .header-text {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-1);
    }

    .header-title {
      margin: 0;
      font-size: var(--uui-type-h3-size);
      font-weight: 700;
      color: var(--uui-color-text);
    }

    .header-description {
      margin: 0;
      color: var(--uui-color-text-alt);
      font-size: var(--uui-type-default-size);
    }

    .summary-bar {
      display: flex;
      gap: var(--uui-size-space-2);
      flex-wrap: wrap;
    }

    .summary-badge {
      display: inline-flex;
      align-items: center;
      gap: var(--uui-size-space-1);
      padding: var(--uui-size-space-1) var(--uui-size-space-3);
      border-radius: var(--uui-border-radius);
      font-size: var(--uui-type-small-size);
      font-weight: 600;
    }

    .summary-error {
      background: color-mix(in srgb, var(--uui-color-danger) 12%, var(--uui-color-surface));
      color: var(--uui-color-danger);
    }

    .summary-warning {
      background: color-mix(in srgb, var(--uui-color-warning) 12%, var(--uui-color-surface));
      color: var(--merchello-color-warning-status-background, #8a6500);
    }

    .summary-success {
      background: color-mix(in srgb, var(--uui-color-positive) 12%, var(--uui-color-surface));
      color: var(--uui-color-positive);
    }

    .checks-grid {
      display: grid;
      grid-template-columns: repeat(auto-fill, minmax(320px, 1fr));
      gap: var(--uui-size-space-4);
      align-items: stretch;
    }

    .loading {
      display: flex;
      justify-content: center;
      padding: var(--uui-size-space-5);
    }

    .hint {
      margin: 0;
      color: var(--uui-color-text-alt);
      text-align: center;
      padding: var(--uui-size-space-5);
    }

    .error-banner {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-3);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
    }

    @media (max-width: 700px) {
      .dashboard {
        padding: var(--uui-size-space-4);
      }

      .checks-grid {
        grid-template-columns: 1fr;
      }
    }
  `;
}

export default MerchelloHealthChecksDashboardElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-health-checks-dashboard": MerchelloHealthChecksDashboardElement;
  }
}
