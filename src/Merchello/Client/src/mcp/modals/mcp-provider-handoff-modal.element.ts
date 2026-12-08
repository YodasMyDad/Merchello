import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { MerchelloApi } from "@api/merchello-api.js";
import type { TestPaymentProviderResultDto } from "@payment-providers/types/payment-providers.types.js";
import type {
  McpProposalDetailDto,
  McpProviderHandoffSensitiveFieldDto,
} from "@mcp/types/mcp.types.js";
import type {
  McpProviderHandoffModalData,
  McpProviderHandoffModalValue,
} from "@mcp/modals/mcp-provider-handoff-modal.token.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";

interface ParsedHandoffMetadata {
  category: string;
  alias: string;
  displayName: string;
  isNew: boolean;
  isTestMode: boolean | null;
  enableAfterSave: boolean;
  webhookUrl: string | null;
  sensitiveFields: McpProviderHandoffSensitiveFieldDto[];
  nonSensitiveConfiguration: Record<string, string>;
}

function parseHandoffMetadata(proposal: McpProposalDetailDto | null): ParsedHandoffMetadata {
  const meta = (proposal?.preview?.metadata ?? {}) as Record<string, unknown>;
  const rawSensitive = Array.isArray(meta.sensitiveFields) ? meta.sensitiveFields : [];
  const sensitiveFields: McpProviderHandoffSensitiveFieldDto[] = rawSensitive
    .filter((entry): entry is Record<string, unknown> => Boolean(entry && typeof entry === "object"))
    .map((entry) => ({
      key: typeof entry.key === "string" ? entry.key : "",
      label: typeof entry.label === "string" ? entry.label : String(entry.key ?? ""),
      description: typeof entry.description === "string" ? entry.description : null,
      isRequired: Boolean(entry.isRequired),
      fieldType: typeof entry.fieldType === "string" ? entry.fieldType : "Password",
    }))
    .filter((entry) => entry.key.length > 0);

  const nonSensitiveConfiguration: Record<string, string> = {};
  if (meta.nonSensitiveConfiguration && typeof meta.nonSensitiveConfiguration === "object" && !Array.isArray(meta.nonSensitiveConfiguration)) {
    for (const [key, value] of Object.entries(meta.nonSensitiveConfiguration as Record<string, unknown>)) {
      if (value !== null && value !== undefined) {
        nonSensitiveConfiguration[key] = String(value);
      }
    }
  }

  return {
    category: typeof meta.category === "string" ? meta.category : "",
    alias: typeof meta.alias === "string" ? meta.alias : "",
    displayName: typeof meta.displayName === "string" ? meta.displayName : proposal?.title ?? "Provider",
    isNew: Boolean(meta.isNew),
    isTestMode: typeof meta.isTestMode === "boolean" ? meta.isTestMode : null,
    enableAfterSave: typeof meta.enableAfterSave === "boolean" ? meta.enableAfterSave : true,
    webhookUrl: typeof meta.webhookUrl === "string" && meta.webhookUrl.trim() ? meta.webhookUrl.trim() : null,
    sensitiveFields,
    nonSensitiveConfiguration,
  };
}

function extractSavedSettingId(resultJson: string | null | undefined): string | null {
  if (!resultJson) return null;
  try {
    const parsed = JSON.parse(resultJson) as Record<string, unknown>;
    const candidate = parsed.settingId ?? parsed.configurationId ?? parsed.id;
    return typeof candidate === "string" && candidate.trim() ? candidate.trim() : null;
  } catch {
    return null;
  }
}

@customElement("merchello-mcp-provider-handoff-modal")
export class MerchelloMcpProviderHandoffModalElement extends UmbModalBaseElement<
  McpProviderHandoffModalData,
  McpProviderHandoffModalValue
> {
  @state() private _proposal: McpProposalDetailDto | null = null;
  @state() private _isLoading = true;
  @state() private _isSaving = false;
  @state() private _isTestingPayment = false;
  @state() private _errorMessage: string | null = null;
  @state() private _errorCode: string | null = null;
  @state() private _enableAfterSave = true;
  @state() private _isTestMode = true;
  @state() private _typedConfirmation = "";
  @state() private _webhookCopied = false;
  @state() private _savedSettingId: string | null = null;
  @state() private _completed = false;
  @state() private _paymentTestResult: TestPaymentProviderResultDto | null = null;
  @state() private _paymentTestError: string | null = null;
  @state() private _secretsVersion = 0;

  /**
   * Secret field values are intentionally kept in a private non-reactive Map (never rendered into DOM text,
   * never logged, and wiped immediately after submission or disconnect).
   */
  readonly #secretValues = new Map<string, string>();
  #isConnected = false;

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    void this._loadProposal();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
    this.#clearSecrets();
  }

  #clearSecrets(): void {
    this.#secretValues.clear();
    this._secretsVersion += 1;
    const inputs = this.shadowRoot?.querySelectorAll<HTMLInputElement>("uui-input[data-secret-field]");
    inputs?.forEach((input) => {
      input.value = "";
    });
  }

  private async _loadProposal(): Promise<void> {
    const proposalId = this.data?.proposalId;
    if (!proposalId) {
      this._errorMessage = "Provider handoff proposal ID is missing.";
      this._isLoading = false;
      return;
    }

    this._isLoading = true;
    this._errorMessage = null;
    this._errorCode = null;

    const { data, error } = await MerchelloApi.getMcpProposal(proposalId);
    if (!this.#isConnected) return;
    this._isLoading = false;

    if (error || !data) {
      this._errorMessage = error?.message || "Failed to load provider handoff proposal.";
      return;
    }

    this._proposal = data;
    const meta = parseHandoffMetadata(data);
    this._enableAfterSave = meta.enableAfterSave;
    this._isTestMode = meta.isTestMode ?? true;
    this._savedSettingId = extractSavedSettingId(data.resultJson);
  }

  private _handleSecretInput(fieldKey: string, value: string): void {
    if (value) {
      this.#secretValues.set(fieldKey, value);
    } else {
      this.#secretValues.delete(fieldKey);
    }
    this._secretsVersion += 1;
  }

  private get _isPending(): boolean {
    const proposal = this._proposal;
    return Boolean(proposal && proposal.status === "Pending" && !proposal.isExpired);
  }

  private get _areRequiredSecretsEntered(): boolean {
    // Reference _secretsVersion so Lit re-evaluates button enablement without storing secret values in @state.
    void this._secretsVersion;
    const meta = parseHandoffMetadata(this._proposal);
    for (const field of meta.sensitiveFields) {
      if (field.isRequired && !(this.#secretValues.get(field.key)?.trim())) {
        return false;
      }
    }
    return true;
  }

  private get _isTypedConfirmationSatisfied(): boolean {
    const proposal = this._proposal;
    if (!proposal || !proposal.requiresTypedConfirm || !proposal.confirmationPhrase) {
      return true;
    }
    return (
      this._typedConfirmation.trim().toLowerCase() ===
      proposal.confirmationPhrase.trim().toLowerCase()
    );
  }

  private get _canSave(): boolean {
    return (
      this._isPending &&
      !this._isSaving &&
      this._errorCode !== "proposal_stale" &&
      this._errorCode !== "proposal_expired" &&
      this._areRequiredSecretsEntered &&
      this._isTypedConfirmationSatisfied
    );
  }

  private async _handleCopyWebhook(url: string): Promise<void> {
    try {
      await navigator.clipboard?.writeText(url);
      this._webhookCopied = true;
    } catch {
      this._webhookCopied = false;
    }
  }

  private async _handleSaveProvider(): Promise<void> {
    if (!this._proposal || !this._canSave) return;

    this._isSaving = true;
    this._errorMessage = null;
    this._errorCode = null;

    const meta = parseHandoffMetadata(this._proposal);
    const secretPayload: Record<string, string> = {};
    for (const field of meta.sensitiveFields) {
      const value = this.#secretValues.get(field.key);
      if (value !== undefined && value.length > 0) {
        secretPayload[field.key] = value;
      }
    }

    try {
      const result = await MerchelloApi.completeMcpProviderHandoff(this._proposal.id, {
        secretFields: secretPayload,
        typedConfirmation: this._proposal.requiresTypedConfirm
          ? this._typedConfirmation.trim()
          : null,
        enableAfterSave: this._enableAfterSave,
        isTestMode: meta.category === "payment" ? this._isTestMode : null,
      });

      if (!this.#isConnected) return;

      if (result.proposal) {
        this._proposal = result.proposal;
      }

      if (result.error || !result.data) {
        this._errorCode = result.errorCode ?? null;
        this._errorMessage = result.error?.message || "Failed to save provider configuration.";
        return;
      }

      this._proposal = result.data;
      this._savedSettingId = extractSavedSettingId(result.data.resultJson);
      this._completed = true;
    } finally {
      for (const key of Object.keys(secretPayload)) {
        delete secretPayload[key];
      }
      this.#clearSecrets();
      if (this.#isConnected) {
        this._isSaving = false;
      }
    }
  }

  private async _handleRunTestPayment(): Promise<void> {
    if (!this._savedSettingId || this._isTestingPayment) return;

    this._isTestingPayment = true;
    this._paymentTestError = null;
    this._paymentTestResult = null;

    const { data, error } = await MerchelloApi.testPaymentProvider(this._savedSettingId, {
      amount: 10,
    });

    if (!this.#isConnected) return;
    this._isTestingPayment = false;

    if (error || !data) {
      this._paymentTestError = error?.message || "Payment provider test session failed.";
      return;
    }

    this._paymentTestResult = data;
  }

  private _handleClose(): void {
    this.#clearSecrets();
    if (this._completed) {
      this.value = { completed: true, proposal: this._proposal ?? undefined };
      this.modalContext?.submit();
      return;
    }
    this.modalContext?.reject();
  }

  override render() {
    const proposal = this._proposal;
    const meta = parseHandoffMetadata(proposal);
    const nonSensitiveEntries = Object.entries(meta.nonSensitiveConfiguration);

    return html`
      <umb-body-layout headline="Secure Provider Handoff">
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

          ${this._completed
            ? html`
                <div class="success-banner" role="status">
                  <uui-icon name="icon-check"></uui-icon>
                  <div>
                    <strong>${meta.displayName} saved securely</strong>
                    <div>
                      Your credentials were encrypted directly inside Umbraco Backoffice and were never sent to the AI assistant.
                    </div>
                  </div>
                </div>

                ${meta.category === "payment" && this._savedSettingId
                  ? html`
                      <uui-box headline="Verify Payment Session">
                        <p class="hint">
                          Run a quick test payment session to verify your gateway credentials and integration end-to-end.
                        </p>
                        <uui-button
                          look="secondary"
                          label="Run Test Payment Session"
                          .state=${this._isTestingPayment ? "waiting" : undefined}
                          ?disabled=${this._isTestingPayment}
                          @click=${this._handleRunTestPayment}>
                          Run Test Payment Session
                        </uui-button>

                        ${this._paymentTestError
                          ? html`<p class="test-error">${this._paymentTestError}</p>`
                          : nothing}

                        ${this._paymentTestResult
                          ? html`
                              <div class="test-result ${this._paymentTestResult.isSuccessful ? "ok" : "fail"}">
                                <strong>
                                  ${this._paymentTestResult.isSuccessful
                                    ? "Test payment session created successfully"
                                    : "Test payment session failed"}
                                </strong>
                                ${this._paymentTestResult.sessionId
                                  ? html`<div>Session ID: <code>${this._paymentTestResult.sessionId}</code></div>`
                                  : nothing}
                                ${this._paymentTestResult.errorMessage
                                  ? html`<div>${this._paymentTestResult.errorMessage}</div>`
                                  : nothing}
                              </div>
                            `
                          : nothing}
                      </uui-box>
                    `
                  : nothing}
              `
            : nothing}

          ${proposal && !this._completed
            ? html`
                <div class="security-callout">
                  <uui-icon name="icon-lock"></uui-icon>
                  <div>
                    <strong>Zero-Secret AI Handoff</strong>
                    <p>
                      Your AI assistant prepared the non-sensitive provider settings below.
                      Paste your secret keys directly into Umbraco Backoffice — they are encrypted at rest and never exposed to MCP or chat logs.
                    </p>
                  </div>
                </div>

                <uui-box headline="AI-Prepared Configuration">
                  <div class="provider-badges">
                    <strong>${meta.displayName}</strong>
                    <span class="meta-pill">${meta.category} · <code>${meta.alias}</code></span>
                    ${meta.isTestMode !== null
                      ? html`
                          <span class="mode-badge ${this._isTestMode ? "test-mode" : "live-mode"}">
                            ${this._isTestMode ? "Test Mode" : "Live Mode"}
                          </span>
                        `
                      : nothing}
                  </div>

                  ${nonSensitiveEntries.length > 0
                    ? html`
                        <uui-table>
                          <uui-table-head>
                            <uui-table-head-cell>Setting</uui-table-head-cell>
                            <uui-table-head-cell>Value</uui-table-head-cell>
                          </uui-table-head>
                          ${nonSensitiveEntries.map(
                            ([key, value]) => html`
                              <uui-table-row>
                                <uui-table-cell><code>${key}</code></uui-table-cell>
                                <uui-table-cell>${value}</uui-table-cell>
                              </uui-table-row>
                            `,
                          )}
                        </uui-table>
                      `
                    : html`<p class="hint">No additional non-sensitive settings were pre-filled.</p>`}
                </uui-box>

                ${meta.webhookUrl
                  ? html`
                      <uui-box headline="Webhook Setup">
                        <p class="hint">Register this webhook endpoint in your ${meta.displayName} dashboard:</p>
                        <div class="copy-row">
                          <code class="webhook-url">${meta.webhookUrl}</code>
                          <uui-button
                            look="secondary"
                            compact
                            label="Copy webhook URL"
                            @click=${() => void this._handleCopyWebhook(meta.webhookUrl!)}>
                            ${this._webhookCopied ? "Copied" : "Copy"}
                          </uui-button>
                        </div>
                      </uui-box>
                    `
                  : nothing}

                <uui-box headline="Enter Secret Credentials (Backoffice Only)">
                  ${meta.sensitiveFields.length === 0
                    ? html`<p class="hint">This provider does not require any secret credential fields.</p>`
                    : html`
                        <div class="secrets-form">
                          ${meta.sensitiveFields.map(
                            (field) => html`
                              <div class="form-row">
                                <uui-label for="secret-${field.key}" ?required=${field.isRequired}>
                                  ${field.label}
                                </uui-label>
                                <uui-input
                                  id="secret-${field.key}"
                                  data-secret-field=${field.key}
                                  type="password"
                                  autocomplete="new-password"
                                  label=${field.label}
                                  placeholder="Enter ${field.label}"
                                  @input=${(e: Event) =>
                                    this._handleSecretInput(field.key, (e.target as HTMLInputElement).value)}>
                                </uui-input>
                                ${field.description
                                  ? html`<span class="field-desc">${field.description}</span>`
                                  : nothing}
                              </div>
                            `,
                          )}
                        </div>
                      `}

                  <div class="toggles-section">
                    <umb-property-layout
                      label="Enable Provider After Save"
                      description="Activate this provider immediately after credentials are saved.">
                      <div slot="editor">
                        <uui-toggle
                          label="Enable provider after save"
                          .checked=${this._enableAfterSave}
                          @change=${(e: Event) => {
                            this._enableAfterSave = (e.target as HTMLInputElement).checked;
                          }}>
                          <uui-visually-hidden>Enable provider after save</uui-visually-hidden>
                        </uui-toggle>
                      </div>
                    </umb-property-layout>

                    ${meta.category === "payment"
                      ? html`
                          <umb-property-layout
                            label="Test / Sandbox Mode"
                            description="Keep enabled until you have verified test transactions.">
                            <div slot="editor">
                              <uui-toggle
                                label="Test mode"
                                .checked=${this._isTestMode}
                                @change=${(e: Event) => {
                                  this._isTestMode = (e.target as HTMLInputElement).checked;
                                }}>
                                <uui-visually-hidden>Test mode</uui-visually-hidden>
                              </uui-toggle>
                            </div>
                          </umb-property-layout>
                        `
                      : nothing}
                  </div>
                </uui-box>

                ${this._isPending && proposal.requiresTypedConfirm && proposal.confirmationPhrase
                  ? html`
                      <uui-box headline="Confirmation Required">
                        <div class="form-row">
                          <uui-label for="handoff-typed-confirm" required>
                            Type <code>${proposal.confirmationPhrase}</code> to confirm
                          </uui-label>
                          <uui-input
                            id="handoff-typed-confirm"
                            label="Typed confirmation phrase"
                            autocomplete="off"
                            placeholder=${proposal.confirmationPhrase}
                            .value=${this._typedConfirmation}
                            @input=${(e: Event) => {
                              this._typedConfirmation = (e.target as HTMLInputElement).value;
                            }}>
                          </uui-input>
                        </div>
                      </uui-box>
                    `
                  : nothing}
              `
            : nothing}
        </div>

        <div slot="actions">
          <uui-button
            look="secondary"
            label=${this._completed ? "Done" : "Cancel"}
            ?disabled=${this._isSaving}
            @click=${this._handleClose}>
            ${this._completed ? "Done" : "Cancel"}
          </uui-button>

          ${this._isPending && !this._completed
            ? html`
                <uui-button
                  look="primary"
                  color="positive"
                  label="Save Provider Securely"
                  data-testid="save-provider-handoff-button"
                  .state=${this._isSaving ? "waiting" : undefined}
                  ?disabled=${!this._canSave}
                  @click=${this._handleSaveProvider}>
                  Save Provider Securely
                </uui-button>
              `
            : nothing}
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

      .success-banner {
        display: flex;
        align-items: flex-start;
        gap: var(--uui-size-space-3);
        padding: var(--uui-size-space-3) var(--uui-size-space-4);
        border-radius: var(--uui-border-radius);
        border: 1px solid var(--uui-color-positive-standalone);
        background: color-mix(in srgb, var(--uui-color-positive-standalone) 12%, transparent);
      }

      .security-callout {
        display: flex;
        align-items: flex-start;
        gap: var(--uui-size-space-3);
        padding: var(--uui-size-space-3) var(--uui-size-space-4);
        border-radius: var(--uui-border-radius);
        border: 1px solid var(--uui-color-interactive);
        background: color-mix(in srgb, var(--uui-color-interactive) 8%, transparent);
      }

      .security-callout p {
        margin: var(--uui-size-space-1) 0 0;
        font-size: var(--uui-type-small-size);
      }

      .provider-badges {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        flex-wrap: wrap;
        margin-bottom: var(--uui-size-space-3);
      }

      .meta-pill {
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text-alt);
        padding: 2px 8px;
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-surface-alt);
      }

      .mode-badge {
        display: inline-flex;
        align-items: center;
        padding: 2px 10px;
        border-radius: 999px;
        font-size: var(--uui-type-small-size);
        font-weight: 600;
      }

      .mode-badge.test-mode {
        background: var(--merchello-color-warning-status-background, #8a6500);
        color: #fff;
      }

      .mode-badge.live-mode {
        background: var(--uui-color-positive-standalone);
        color: var(--uui-color-positive-contrast);
      }

      .copy-row {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-3);
        padding: var(--uui-size-space-2) var(--uui-size-space-3);
        background: var(--uui-color-surface-alt);
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
      }

      .webhook-url {
        flex: 1;
        word-break: break-all;
        font-family: var(--uui-font-monospace, monospace);
        font-size: var(--uui-type-small-size);
      }

      .secrets-form {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-3);
      }

      .field-desc,
      .hint {
        margin: 0 0 var(--uui-size-space-2);
        color: var(--uui-color-text-alt);
        font-size: var(--uui-type-small-size);
      }

      .toggles-section {
        margin-top: var(--uui-size-space-4);
      }

      .test-error {
        margin-top: var(--uui-size-space-2);
        color: var(--uui-color-danger-standalone);
      }

      .test-result {
        margin-top: var(--uui-size-space-3);
        padding: var(--uui-size-space-3);
        border-radius: var(--uui-border-radius);
        font-size: var(--uui-type-small-size);
      }

      .test-result.ok {
        border: 1px solid var(--uui-color-positive-standalone);
        background: color-mix(in srgb, var(--uui-color-positive-standalone) 10%, transparent);
      }

      .test-result.fail {
        border: 1px solid var(--uui-color-danger-standalone);
        background: color-mix(in srgb, var(--uui-color-danger-standalone) 10%, transparent);
      }
    `,
  ];
}

export default MerchelloMcpProviderHandoffModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-mcp-provider-handoff-modal": MerchelloMcpProviderHandoffModalElement;
  }
}
