import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { MerchelloApi } from "@api/merchello-api.js";
import { formatDateTime } from "@shared/utils/formatting.js";
import type {
  McpConsentScopeItemDto,
  McpOAuthConsentRequestDto,
} from "@mcp/types/mcp.types.js";
import type {
  McpOAuthConsentModalData,
  McpOAuthConsentModalValue,
} from "@mcp/modals/mcp-oauth-consent-modal.token.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";

@customElement("merchello-mcp-oauth-consent-modal")
export class MerchelloMcpOAuthConsentModalElement extends UmbModalBaseElement<
  McpOAuthConsentModalData,
  McpOAuthConsentModalValue
> {
  /** Overridable redirect handler for safe browser navigation & unit tests. */
  public redirectHandler: (url: string) => void = (url: string) => {
    window.location.assign(url);
  };

  @state() private _request: McpOAuthConsentRequestDto | null = null;
  @state() private _isLoading = true;
  @state() private _isSubmitting = false;
  @state() private _errorMessage: string | null = null;
  @state() private _selectedReadScopes: string[] = [];
  @state() private _allowWriteProposals = false;
  @state() private _selectedWriteScopes: string[] = [];

  #isConnected = false;

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    void this._loadRequest();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
  }

  private async _loadRequest(): Promise<void> {
    const requestId = this.data?.requestId;
    if (!requestId) {
      this._errorMessage = localizeTerm(
        this,
        "merchelloMcp_authRequestIdMissing",
        "Authorisation request ID is missing.",
      );
      this._isLoading = false;
      return;
    }

    this._isLoading = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.getMcpOAuthAuthorizeRequest(requestId);
    if (!this.#isConnected) return;
    this._isLoading = false;

    if (error || !data) {
      this._errorMessage =
        error?.message ||
        localizeTerm(
          this,
          "merchelloMcp_failedToLoadAuthRequest",
          "Failed to load authorisation request.",
        );
      return;
    }

    this._request = data;
    this._selectedReadScopes = data.scopes
      .filter((s) => !s.isWriteScope && s.userCanGrant)
      .map((s) => s.name);

    const eligibleWriteScopes = data.scopes
      .filter((s) => s.isWriteScope && s.userCanGrant)
      .map((s) => s.name);

    this._allowWriteProposals =
      data.allowWriteProposalsEnabled &&
      data.includeWriteProposalsRequested &&
      eligibleWriteScopes.length > 0;
    this._selectedWriteScopes = this._allowWriteProposals ? eligibleWriteScopes : [];
  }

  private get _eligibleReadScopes(): McpConsentScopeItemDto[] {
    return (this._request?.scopes ?? []).filter((s) => !s.isWriteScope && s.userCanGrant);
  }

  private get _eligibleWriteScopes(): McpConsentScopeItemDto[] {
    return (this._request?.scopes ?? []).filter((s) => s.isWriteScope && s.userCanGrant);
  }

  private get _excludedScopeCount(): number {
    return (this._request?.scopes ?? []).filter((s) => !s.userCanGrant).length;
  }

  private get _approvedScopes(): string[] {
    return this._allowWriteProposals
      ? [...this._selectedReadScopes, ...this._selectedWriteScopes]
      : [...this._selectedReadScopes];
  }

  private _toggleReadScope(scopeName: string, checked: boolean): void {
    if (checked) {
      if (!this._selectedReadScopes.includes(scopeName)) {
        this._selectedReadScopes = [...this._selectedReadScopes, scopeName];
      }
    } else {
      this._selectedReadScopes = this._selectedReadScopes.filter((s) => s !== scopeName);
    }
  }

  private _toggleWriteOptIn(checked: boolean): void {
    this._allowWriteProposals = checked;
    if (checked && this._selectedWriteScopes.length === 0) {
      this._selectedWriteScopes = this._eligibleWriteScopes.map((s) => s.name);
    } else if (!checked) {
      this._selectedWriteScopes = [];
    }
  }

  private _toggleWriteScope(scopeName: string, checked: boolean): void {
    if (checked) {
      if (!this._selectedWriteScopes.includes(scopeName)) {
        this._selectedWriteScopes = [...this._selectedWriteScopes, scopeName];
      }
    } else {
      this._selectedWriteScopes = this._selectedWriteScopes.filter((s) => s !== scopeName);
    }
  }

  private _isSafeRedirectUrl(url: string): boolean {
    try {
      const parsed = new URL(url);
      return parsed.protocol === "https:" || parsed.protocol === "http:";
    } catch {
      return false;
    }
  }

  private async _handleApprove(): Promise<void> {
    if (!this._request || this._isSubmitting || this._approvedScopes.length === 0) return;

    this._isSubmitting = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.approveMcpOAuthAuthorizeRequest(this._request.requestId, {
      approvedScopes: this._approvedScopes,
    });

    if (!this.#isConnected) return;
    this._isSubmitting = false;

    if (error || !data) {
      this._errorMessage =
        error?.message ||
        localizeTerm(
          this,
          "merchelloMcp_failedToApproveAuthRequest",
          "Failed to approve authorisation request.",
        );
      return;
    }

    this.value = { approved: true, redirectUrl: data.redirectUrl };
    this.modalContext?.submit();

    if (this._isSafeRedirectUrl(data.redirectUrl)) {
      this.redirectHandler(data.redirectUrl);
    }
  }

  private async _handleDeny(): Promise<void> {
    if (!this._request || this._isSubmitting) {
      this.modalContext?.reject();
      return;
    }

    this._isSubmitting = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.denyMcpOAuthAuthorizeRequest(this._request.requestId);
    if (!this.#isConnected) return;
    this._isSubmitting = false;

    if (error) {
      this._errorMessage =
        error.message ||
        localizeTerm(
          this,
          "merchelloMcp_failedToDenyAuthRequest",
          "Failed to deny authorisation request.",
        );
      return;
    }

    this.value = { approved: false, redirectUrl: data?.redirectUrl };
    this.modalContext?.submit();

    if (data?.redirectUrl && this._isSafeRedirectUrl(data.redirectUrl)) {
      this.redirectHandler(data.redirectUrl);
    }
  }

  override render() {
    const request = this._request;

    const denyLabel = localizeTerm(this, "merchelloMcp_denyButton", "Deny");
    const approveAccessLabel = localizeTerm(this, "merchelloMcp_approveAccessButton", "Approve Access");

    return html`
      <umb-body-layout headline=${localizeTerm(this, "merchelloMcp_authoriseAppHeadline", "Authorise AI Application")}>
        <div id="main">
          ${this._isLoading
            ? html`<div class="loading-center"><uui-loader></uui-loader></div>`
            : nothing}

          ${this._errorMessage
            ? html`
                <div class="error-banner" role="alert">
                  <uui-icon name="icon-alert"></uui-icon>
                  <span>${this._errorMessage}</span>
                </div>
              `
            : nothing}

          ${request
            ? html`
                <uui-box headline=${localizeTerm(this, "merchelloMcp_connectionRequestHeadline", "Connection Request")}>
                  <div class="app-summary">
                    <div class="summary-row">
                      <span class="summary-label">${localizeTerm(this, "merchelloMcp_colApplication", "Application")}</span>
                      <strong>${request.clientName}</strong>
                    </div>
                    <div class="summary-row">
                      <span class="summary-label">${localizeTerm(this, "merchelloMcp_redirectOriginLabel", "Redirect Origin")}</span>
                      <code>${request.redirectOrigin || request.redirectUri}</code>
                    </div>
                    <div class="summary-row">
                      <span class="summary-label">${localizeTerm(this, "merchelloCommon_expires", "Expires")}</span>
                      <span>${formatDateTime(request.expiresAtUtc)}</span>
                    </div>
                  </div>
                </uui-box>

                <uui-box headline=${localizeTerm(this, "merchelloMcp_readPermissionsHeadline", "Read & Diagnostic Permissions")}>
                  ${this._eligibleReadScopes.length === 0
                    ? html`<p class="muted-note">${localizeTerm(
                        this,
                        "merchelloMcp_noEligibleReadScopes",
                        "No eligible read scopes are requested for your user permissions.",
                      )}</p>`
                    : html`
                        <div class="scope-list">
                          ${this._eligibleReadScopes.map((scope) => html`
                            <div class="scope-item" data-scope=${scope.name}>
                              <uui-checkbox
                                label=${scope.name}
                                .checked=${this._selectedReadScopes.includes(scope.name)}
                                @change=${(e: Event) =>
                                  this._toggleReadScope(scope.name, (e.target as HTMLInputElement).checked)}>
                                <span class="scope-name">${scope.name}</span>
                              </uui-checkbox>
                              <div class="scope-desc">${scope.description}</div>
                            </div>
                          `)}
                        </div>
                      `}

                  ${this._excludedScopeCount > 0
                    ? html`
                        <p class="excluded-note">
                          ${this._excludedScopeCount === 1
                            ? localizeTerm(
                                this,
                                "merchelloMcp_excludedScopesSingular",
                                "%0% requested scope was hidden because your Umbraco user group does not hold the required permissions.",
                                String(this._excludedScopeCount),
                              )
                            : localizeTerm(
                                this,
                                "merchelloMcp_excludedScopesPlural",
                                "%0% requested scopes were hidden because your Umbraco user group does not hold the required permissions.",
                                String(this._excludedScopeCount),
                              )}
                        </p>
                      `
                    : nothing}
                </uui-box>

                ${request.allowWriteProposalsEnabled && this._eligibleWriteScopes.length > 0
                  ? html`
                      <uui-box headline=${localizeTerm(this, "merchelloMcp_guardedWriteProposalsHeadline", "Guarded Write Proposals (Optional)")}>
                        <div class="write-optin">
                          <uui-checkbox
                            id="oauth-write-optin"
                            label=${localizeTerm(
                              this,
                              "merchelloMcp_allowStagingWriteAria",
                              "Allow this AI app to stage guarded write proposals",
                            )}
                            .checked=${this._allowWriteProposals}
                            @change=${(e: Event) =>
                              this._toggleWriteOptIn((e.target as HTMLInputElement).checked)}>
                            ${localizeTerm(
                              this,
                              "merchelloMcp_allowStagingWriteLabel",
                              "Allow staging guarded write proposals (still requires your Backoffice confirmation before any data changes)",
                            )}
                          </uui-checkbox>
                        </div>

                        ${this._allowWriteProposals
                          ? html`
                              <div class="scope-list write-scopes">
                                ${this._eligibleWriteScopes.map((scope) => html`
                                  <div class="scope-item" data-scope=${scope.name}>
                                    <uui-checkbox
                                      label=${scope.name}
                                      .checked=${this._selectedWriteScopes.includes(scope.name)}
                                      @change=${(e: Event) =>
                                        this._toggleWriteScope(scope.name, (e.target as HTMLInputElement).checked)}>
                                      <span class="scope-name">${scope.name}</span>
                                    </uui-checkbox>
                                    <div class="scope-desc">${scope.description}</div>
                                  </div>
                                `)}
                              </div>
                            `
                          : nothing}
                      </uui-box>
                    `
                  : nothing}
              `
            : nothing}
        </div>

        <div slot="actions">
          <uui-button
            look="secondary"
            color="danger"
            label=${denyLabel}
            ?disabled=${this._isSubmitting}
            @click=${this._handleDeny}>
            ${denyLabel}
          </uui-button>
          <uui-button
            look="primary"
            color="positive"
            label=${approveAccessLabel}
            .state=${this._isSubmitting ? "waiting" : undefined}
            ?disabled=${this._isLoading || this._isSubmitting || !request || this._approvedScopes.length === 0}
            @click=${this._handleApprove}>
            ${approveAccessLabel}
          </uui-button>
        </div>
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    modalLayoutStyles,
    css`
      .loading-center {
        display: flex;
        justify-content: center;
        padding: var(--uui-size-layout-2);
      }

      .error-banner {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        padding: var(--uui-size-space-3);
        background: var(--uui-color-danger-standalone);
        color: var(--uui-color-danger-contrast);
        border-radius: var(--uui-border-radius);
      }

      .app-summary {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-2);
      }

      .summary-row {
        display: flex;
        justify-content: space-between;
        align-items: center;
        gap: var(--uui-size-space-3);
        flex-wrap: wrap;
      }

      .summary-label {
        color: var(--uui-color-text-alt);
        font-size: var(--uui-type-small-size);
      }

      .scope-list {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-2);
      }

      .write-scopes {
        margin-top: var(--uui-size-space-3);
      }

      .scope-item {
        padding: var(--uui-size-space-2) var(--uui-size-space-3);
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
      }

      .scope-name {
        font-family: var(--uui-font-monospace, monospace);
        font-weight: 600;
      }

      .scope-desc {
        margin-inline-start: var(--uui-size-space-5);
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text-alt);
      }

      .muted-note,
      .excluded-note {
        margin: var(--uui-size-space-3) 0 0;
        color: var(--uui-color-text-alt);
        font-size: var(--uui-type-small-size);
      }

      .write-optin {
        padding: var(--uui-size-space-2) 0;
      }
    `,
  ];
}

export default MerchelloMcpOAuthConsentModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-mcp-oauth-consent-modal": MerchelloMcpOAuthConsentModalElement;
  }
}
