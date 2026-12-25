import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { umbFocus } from "@umbraco-cms/backoffice/lit-element";
import { MerchelloApi } from "@api/merchello-api.js";
import type { CreateMcpApiKeyResultDto, McpScopeInfoDto } from "@mcp/types/mcp.types.js";
import type {
  McpApiKeyModalData,
  McpApiKeyModalValue,
} from "@mcp/modals/mcp-api-key-modal.token.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";

@customElement("merchello-mcp-api-key-modal")
export class MerchelloMcpApiKeyModalElement extends UmbModalBaseElement<
  McpApiKeyModalData,
  McpApiKeyModalValue
> {
  @state() private _name = "";
  @state() private _expiresInDays = "90";
  @state() private _rateLimitPerMinute = "60";
  @state() private _selectedScopes: string[] = [];
  @state() private _isSubmitting = false;
  @state() private _errorMessage: string | null = null;
  @state() private _createdResult: CreateMcpApiKeyResultDto | null = null;
  @state() private _copied = false;

  #isConnected = false;

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;

    const scopes = this.data?.supportedScopes ?? [];
    const defaultRate = this.data?.defaultRateLimitPerMinute ?? 60;
    this._rateLimitPerMinute = String(defaultRate > 0 ? defaultRate : 60);

    // Pre-select safe default read scopes the current user is permitted to grant.
    this._selectedScopes = scopes
      .filter((s) => !s.isWriteScope && s.userCanGrant && (s.name === "setup:read" || s.name === "catalog:read"))
      .map((s) => s.name);
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
    this._createdResult = null;
  }

  private _isScopeDisabled(scope: McpScopeInfoDto): boolean {
    if (!scope.userCanGrant) return true;
    if (scope.isWriteScope && !this.data?.allowWriteProposals) return true;
    return false;
  }

  private _getScopeDisabledReason(scope: McpScopeInfoDto): string | null {
    if (!scope.userCanGrant) {
      return localizeTerm(
        this,
        "merchelloMcp_scopeMissingPermission",
        "Your Umbraco user group lacks the required permissions for this scope.",
      );
    }
    if (scope.isWriteScope && !this.data?.allowWriteProposals) {
      return localizeTerm(
        this,
        "merchelloMcp_scopeEnableWriteProposals",
        "Enable AI write proposals in settings to grant staging scopes.",
      );
    }
    return null;
  }

  private _toggleScope(scopeName: string, checked: boolean): void {
    if (checked) {
      if (!this._selectedScopes.includes(scopeName)) {
        this._selectedScopes = [...this._selectedScopes, scopeName];
      }
    } else {
      this._selectedScopes = this._selectedScopes.filter((s) => s !== scopeName);
    }
  }

  private get _canCreate(): boolean {
    return (
      !this._isSubmitting &&
      this._name.trim().length > 0 &&
      this._selectedScopes.length > 0
    );
  }

  private async _handleCreate(): Promise<void> {
    if (!this._canCreate) return;

    const expiresParsed = this._expiresInDays.trim()
      ? Number.parseInt(this._expiresInDays.trim(), 10)
      : null;
    const rateParsed = this._rateLimitPerMinute.trim()
      ? Number.parseInt(this._rateLimitPerMinute.trim(), 10)
      : null;

    if (expiresParsed !== null && (!Number.isFinite(expiresParsed) || expiresParsed < 1 || expiresParsed > 365)) {
      this._errorMessage = localizeTerm(
        this,
        "merchelloMcp_expiryDaysRangeError",
        "Expiry days must be between 1 and 365 (or leave blank for no expiry).",
      );
      return;
    }

    if (rateParsed !== null && (!Number.isFinite(rateParsed) || rateParsed < 1 || rateParsed > 600)) {
      this._errorMessage = localizeTerm(
        this,
        "merchelloMcp_rateLimitRangeError",
        "Rate limit must be between 1 and 600 requests per minute.",
      );
      return;
    }

    this._isSubmitting = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.createMcpApiKey({
      name: this._name.trim(),
      scopes: [...this._selectedScopes],
      expiresInDays: expiresParsed,
      rateLimitPerMinute: rateParsed,
    });

    if (!this.#isConnected) return;
    this._isSubmitting = false;

    if (error || !data) {
      this._errorMessage =
        error?.message ||
        localizeTerm(this, "merchelloMcp_failedToCreateApiKey", "Failed to create API key.");
      return;
    }

    this._createdResult = data;
  }

  private async _handleCopyKey(): Promise<void> {
    const key = this._createdResult?.plaintextKey;
    if (!key) return;
    try {
      await navigator.clipboard?.writeText(key);
      this._copied = true;
    } catch {
      this._copied = false;
    }
  }

  private _handleDone(): void {
    const result = this._createdResult;
    this._createdResult = null;
    this.value = { created: true, result: result ?? undefined };
    this.modalContext?.submit();
  }

  private _handleCancel(): void {
    this._createdResult = null;
    this.modalContext?.reject();
  }

  private _renderCreatedKeyView(result: CreateMcpApiKeyResultDto): unknown {
    return html`
      <div class="warning-callout" role="status">
        <uui-icon name="icon-alert"></uui-icon>
        <div>
          <strong>${localizeTerm(this, "merchelloMcp_copyApiKeyNowTitle", "Copy your API key now")}</strong>
          <p>
            ${localizeTerm(this, "merchelloMcp_copyApiKeyNowPart1", "This plaintext key is shown")}
            <strong>${localizeTerm(this, "merchelloMcp_copyApiKeyNowOnce", "once")}</strong>
            ${localizeTerm(
              this,
              "merchelloMcp_copyApiKeyNowPart2",
              "and cannot be retrieved again after you close this dialog. Store it in your local MCP client config or secret manager.",
            )}
          </p>
        </div>
      </div>

      <uui-box headline=${localizeTerm(this, "merchelloMcp_oneTimeApiKeyHeadline", "One-Time API Key")}>
        <div class="key-display">
          <code class="plaintext-key" data-testid="plaintext-api-key">${result.plaintextKey}</code>
          <uui-button
            look="secondary"
            label=${localizeTerm(this, "merchelloMcp_copyApiKeyAria", "Copy API key")}
            @click=${this._handleCopyKey}>
            ${this._copied
              ? localizeTerm(this, "merchelloCommon_copied", "Copied")
              : localizeTerm(this, "merchelloMcp_copyKeyButton", "Copy Key")}
          </uui-button>
        </div>

        <div class="key-meta">
          <div><strong>${localizeTerm(this, "merchelloCommon_name", "Name")}:</strong> ${result.apiKey.name}</div>
          <div><strong>${localizeTerm(this, "merchelloMcp_colPrefix", "Prefix")}:</strong> <code>${result.apiKey.keyPrefix}</code></div>
          <div><strong>${localizeTerm(this, "merchelloMcp_colScopes", "Scopes")}:</strong> ${result.apiKey.scopes.join(", ")}</div>
        </div>
      </uui-box>
    `;
  }

  private _renderScopeGroup(title: string, scopes: McpScopeInfoDto[]): unknown {
    if (scopes.length === 0) return nothing;
    return html`
      <div class="scope-group">
        <h4>${title}</h4>
        <div class="scope-list">
          ${scopes.map((scope) => {
            const disabled = this._isScopeDisabled(scope);
            const reason = this._getScopeDisabledReason(scope);
            const checked = !disabled && this._selectedScopes.includes(scope.name);
            return html`
              <div class="scope-item ${disabled ? "disabled" : ""}">
                <uui-checkbox
                  label=${scope.name}
                  .checked=${checked}
                  ?disabled=${disabled}
                  @change=${(e: Event) =>
                    this._toggleScope(scope.name, (e.target as HTMLInputElement).checked)}>
                  <span class="scope-name">${scope.name}</span>
                </uui-checkbox>
                <div class="scope-description">${scope.description}</div>
                ${reason ? html`<div class="scope-reason">${reason}</div>` : nothing}
              </div>
            `;
          })}
        </div>
      </div>
    `;
  }

  override render() {
    const scopes = this.data?.supportedScopes ?? [];
    const readScopes = scopes.filter((s) => !s.isWriteScope);
    const writeScopes = scopes.filter((s) => s.isWriteScope);

    const doneLabel = localizeTerm(this, "merchelloCommon_done", "Done");
    const cancelLabel = localizeTerm(this, "merchelloCommon_cancel", "Cancel");
    const createApiKeyLabel = localizeTerm(this, "merchelloMcp_createApiKey", "Create API Key");

    return html`
      <umb-body-layout headline=${localizeTerm(this, "merchelloMcp_createScopedApiKeyHeadline", "Create Scoped MCP API Key")}>
        <div id="main">
          ${this._errorMessage
            ? html`
                <div class="error-banner" role="alert">
                  <uui-icon name="icon-alert"></uui-icon>
                  <span>${this._errorMessage}</span>
                </div>
              `
            : nothing}

          ${this._createdResult
            ? this._renderCreatedKeyView(this._createdResult)
            : html`
                <uui-box headline=${localizeTerm(this, "merchelloMcp_keyDetailsHeadline", "Key Details")}>
                  <div class="form-row">
                    <uui-label for="api-key-name" required>${localizeTerm(this, "merchelloMcp_keyNameLabel", "Key Name")}</uui-label>
                    <uui-input
                      ${umbFocus()}
                      id="api-key-name"
                      label=${localizeTerm(this, "merchelloMcp_keyNameAria", "API key name")}
                      placeholder=${localizeTerm(this, "merchelloMcp_keyNamePlaceholder", "e.g. Claude Desktop — Local Dev")}
                      .value=${this._name}
                      @input=${(e: Event) => {
                        this._name = (e.target as HTMLInputElement).value;
                      }}>
                    </uui-input>
                  </div>

                  <div class="form-row-group">
                    <div class="form-row">
                      <uui-label for="api-key-expiry">${localizeTerm(this, "merchelloMcp_expiresInDaysLabel", "Expires In (Days)")}</uui-label>
                      <uui-input
                        id="api-key-expiry"
                        label=${localizeTerm(this, "merchelloMcp_expiresInDaysAria", "Expires in days")}
                        type="number"
                        min="1"
                        max="365"
                        placeholder=${localizeTerm(this, "merchelloMcp_expiresInDaysPlaceholder", "Optional (e.g. 90)")}
                        .value=${this._expiresInDays}
                        @input=${(e: Event) => {
                          this._expiresInDays = (e.target as HTMLInputElement).value;
                        }}>
                      </uui-input>
                    </div>

                    <div class="form-row">
                      <uui-label for="api-key-rate-limit">${localizeTerm(this, "merchelloMcp_rateLimitLabel", "Rate Limit (Requests / Min)")}</uui-label>
                      <uui-input
                        id="api-key-rate-limit"
                        label=${localizeTerm(this, "merchelloMcp_rateLimitAria", "Rate limit per minute")}
                        type="number"
                        min="1"
                        max="600"
                        .value=${this._rateLimitPerMinute}
                        @input=${(e: Event) => {
                          this._rateLimitPerMinute = (e.target as HTMLInputElement).value;
                        }}>
                      </uui-input>
                    </div>
                  </div>
                </uui-box>

                <uui-box headline=${localizeTerm(this, "merchelloMcp_colScopes", "Scopes")}>
                  <p class="section-hint">
                    ${localizeTerm(
                      this,
                      "merchelloMcp_scopesHint",
                      "API keys are strictly bounded by the live intersection of selected scopes and your Umbraco permissions. You cannot mint scopes your user group does not hold.",
                    )}
                  </p>
                  ${this._renderScopeGroup(
                    localizeTerm(this, "merchelloMcp_readAndDiagnosticsGroup", "Read & Diagnostics"),
                    readScopes,
                  )}
                  ${this._renderScopeGroup(
                    localizeTerm(
                      this,
                      "merchelloMcp_guardedWriteStagingGroup",
                      "Guarded Write Staging (Requires Backoffice Approval)",
                    ),
                    writeScopes,
                  )}
                </uui-box>
              `}
        </div>

        <div slot="actions">
          ${this._createdResult
            ? html`
                <uui-button
                  look="primary"
                  color="positive"
                  label=${doneLabel}
                  @click=${this._handleDone}>
                  ${doneLabel}
                </uui-button>
              `
            : html`
                <uui-button
                  look="secondary"
                  label=${cancelLabel}
                  ?disabled=${this._isSubmitting}
                  @click=${this._handleCancel}>
                  ${cancelLabel}
                </uui-button>
                <uui-button
                  look="primary"
                  color="positive"
                  label=${createApiKeyLabel}
                  .state=${this._isSubmitting ? "waiting" : undefined}
                  ?disabled=${!this._canCreate}
                  @click=${this._handleCreate}>
                  ${createApiKeyLabel}
                </uui-button>
              `}
        </div>
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    modalLayoutStyles,
    css`
      .error-banner {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        padding: var(--uui-size-space-3);
        background: var(--uui-color-danger-standalone);
        color: var(--uui-color-danger-contrast);
        border-radius: var(--uui-border-radius);
      }

      .warning-callout {
        display: flex;
        align-items: flex-start;
        gap: var(--uui-size-space-3);
        padding: var(--uui-size-space-4);
        border-radius: var(--uui-border-radius);
        border: 1px solid var(--merchello-color-warning-status-background, #8a6500);
        background: color-mix(in srgb, var(--merchello-color-warning-status-background, #8a6500) 10%, transparent);
        color: var(--uui-color-text);
      }

      .warning-callout p {
        margin: var(--uui-size-space-1) 0 0;
        font-size: var(--uui-type-small-size);
      }

      .key-display {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-3);
        flex-wrap: wrap;
        padding: var(--uui-size-space-3);
        background: var(--uui-color-surface-alt);
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
      }

      .plaintext-key {
        flex: 1;
        word-break: break-all;
        font-family: var(--uui-font-monospace, monospace);
        font-size: var(--uui-type-small-size);
      }

      .key-meta {
        margin-top: var(--uui-size-space-3);
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-1);
        font-size: var(--uui-type-small-size);
      }

      .section-hint {
        margin: 0 0 var(--uui-size-space-3);
        color: var(--uui-color-text-alt);
        font-size: var(--uui-type-small-size);
      }

      .scope-group {
        margin-bottom: var(--uui-size-space-4);
      }

      .scope-group:last-child {
        margin-bottom: 0;
      }

      .scope-group h4 {
        margin: 0 0 var(--uui-size-space-2);
        font-size: var(--uui-type-default-size);
      }

      .scope-list {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-2);
      }

      .scope-item {
        padding: var(--uui-size-space-2) var(--uui-size-space-3);
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
      }

      .scope-item.disabled {
        opacity: 0.65;
        background: var(--uui-color-surface-alt);
      }

      .scope-name {
        font-family: var(--uui-font-monospace, monospace);
        font-weight: 600;
      }

      .scope-description {
        margin-inline-start: var(--uui-size-space-5);
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text-alt);
      }

      .scope-reason {
        margin-inline-start: var(--uui-size-space-5);
        margin-top: var(--uui-size-space-1);
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-danger-standalone);
      }
    `,
  ];
}

export default MerchelloMcpApiKeyModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-mcp-api-key-modal": MerchelloMcpApiKeyModalElement;
  }
}
