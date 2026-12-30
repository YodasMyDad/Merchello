import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement, UMB_CONFIRM_MODAL, UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import { umbFocus } from "@umbraco-cms/backoffice/lit-element";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import type {
  WebhookSubscriptionModalData,
  WebhookSubscriptionModalValue,
  WebhookTopicCategoryDto,
  CreateWebhookSubscriptionDto,
  UpdateWebhookSubscriptionDto,
} from "@webhooks/types/webhooks.types.js";
import { WebhookAuthType, getAuthTypeOptions } from "@webhooks/types/webhooks.types.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";

const WEBHOOK_SUBSCRIPTION_FORM_ID = "MerchelloWebhookSubscriptionForm";

/** What the server shows, and accepts, in place of a saved header value. */
const SAVED_HEADER_VALUE = "********";

interface HeaderEntry {
  key: string;
  value: string;
  /** The name under which the server has a value for this header. */
  savedKey?: string;
}

function keepsSavedValue(entry: HeaderEntry): boolean {
  return !entry.value && entry.savedKey?.toLowerCase() === entry.key.trim().toLowerCase();
}

@customElement("merchello-webhook-subscription-modal")
export class MerchelloWebhookSubscriptionModalElement extends UmbModalBaseElement<
  WebhookSubscriptionModalData,
  WebhookSubscriptionModalValue
> {
  @state() private _name = "";
  @state() private _topic = "";
  @state() private _targetUrl = "";
  @state() private _authType: WebhookAuthType = WebhookAuthType.HmacSha256;
  @state() private _authHeaderName = "";
  @state() private _authHeaderValue = "";
  @state() private _timeoutSeconds = 30;
  @state() private _isActive = true;
  @state() private _headers: HeaderEntry[] = [];
  @state() private _secret = "";
  @state() private _createdSecret: string | null = null;
  @state() private _showSecret = false;
  @state() private _secretCopied = false;
  @state() private _isRegenerating = false;
  @state() private _isSaving = false;
  @state() private _isPinging = false;
  @state() private _pingResult: { success: boolean; message: string } | null = null;
  @state() private _errors: Record<string, string> = {};

  #modalManager?: UmbModalManagerContext;

  private get _isEditMode(): boolean {
    return !!this.data?.subscription;
  }

  private get _topics(): WebhookTopicCategoryDto[] {
    return this.data?.topics ?? [];
  }

  private _needsAuthHeaderValue(): boolean {
    if (
      this._authType !== WebhookAuthType.ApiKey &&
      this._authType !== WebhookAuthType.BearerToken &&
      this._authType !== WebhookAuthType.BasicAuth
    ) {
      return false;
    }

    if (!this._isEditMode) {
      return true;
    }

    const existing = this.data?.subscription;
    if (!existing) {
      return true;
    }

    if (existing.authType !== this._authType) {
      return true;
    }

    return existing.hasAuthHeaderValue === false;
  }

  constructor() {
    super();
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (context) => {
      this.#modalManager = context;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    if (this.data?.subscription) {
      const sub = this.data.subscription;
      this._name = sub.name;
      this._topic = sub.topic;
      this._targetUrl = sub.targetUrl;
      this._authType = sub.authType;
      this._authHeaderName = sub.authHeaderName ?? "";
      this._timeoutSeconds = sub.timeoutSeconds;
      this._isActive = sub.isActive;
      this._secret = sub.secret ?? "";
      this._headers = Object.keys(sub.headers ?? {}).map((key) => ({
        key,
        value: "",
        savedKey: key,
      }));
    }
  }

  private _validate(): boolean {
    const form = this.shadowRoot?.querySelector<HTMLFormElement>(`#${WEBHOOK_SUBSCRIPTION_FORM_ID}`);
    if (form && !form.checkValidity()) {
      form.reportValidity();
      return false;
    }

    const errors: Record<string, string> = {};
    const trimmedName = this._name.trim();
    const trimmedUrl = this._targetUrl.trim();

    if (!trimmedName) {
      errors.name = localizeTerm(this, "merchelloWebhooks_nameRequired", "Name is required");
    } else if (trimmedName.length > 200) {
      errors.name = localizeTerm(
        this,
        "merchelloWebhooks_nameMaxLength",
        "Name must be 200 characters or fewer",
      );
    }

    if (!this._topic) {
      errors.topic = localizeTerm(this, "merchelloWebhooks_topicRequired", "Topic is required");
    }

    if (!trimmedUrl) {
      errors.targetUrl = localizeTerm(
        this,
        "merchelloWebhooks_targetUrlRequired",
        "Target URL is required",
      );
    } else {
      try {
        const parsed = new URL(trimmedUrl);
        if (parsed.protocol !== "http:" && parsed.protocol !== "https:") {
          errors.targetUrl = localizeTerm(
            this,
            "merchelloWebhooks_onlyHttpHttpsAllowed",
            "Only HTTP and HTTPS URLs are allowed",
          );
        }
      } catch {
        errors.targetUrl = localizeTerm(
          this,
          "merchelloWebhooks_invalidUrlFormat",
          "Invalid URL format",
        );
      }
    }

    const requiresCredential = this._needsAuthHeaderValue();

    if (this._authType === WebhookAuthType.ApiKey) {
      if (!this._authHeaderName.trim()) {
        errors.authHeaderName = localizeTerm(
          this,
          "merchelloWebhooks_headerNameRequired",
          "Header name is required for API Key auth",
        );
      }
      if (requiresCredential && !this._authHeaderValue.trim()) {
        errors.authHeaderValue = localizeTerm(
          this,
          "merchelloWebhooks_apiKeyRequired",
          "API key value is required",
        );
      }
    }

    if (this._authType === WebhookAuthType.BearerToken || this._authType === WebhookAuthType.BasicAuth) {
      if (requiresCredential && !this._authHeaderValue.trim()) {
        errors.authHeaderValue =
          this._authType === WebhookAuthType.BearerToken
            ? localizeTerm(
                this,
                "merchelloWebhooks_bearerTokenRequired",
                "Bearer token is required",
              )
            : localizeTerm(
                this,
                "merchelloWebhooks_basicAuthRequired",
                "Basic auth credentials are required",
              );
      }
    }

    if (Number.isNaN(this._timeoutSeconds) || this._timeoutSeconds < 1 || this._timeoutSeconds > 300) {
      errors.timeoutSeconds = localizeTerm(
        this,
        "merchelloWebhooks_timeoutRangeError",
        "Timeout must be between 1 and 300 seconds",
      );
    }

    const seenHeaders = new Set<string>();
    for (const entry of this._headers) {
      const key = entry.key.trim();
      const value = entry.value;
      if (!key && !value.trim() && !entry.savedKey) {
        continue;
      }
      if (!key) {
        errors.headers = localizeTerm(
          this,
          "merchelloWebhooks_headerNameRequiredWhenValue",
          "Header name is required when a header value is entered",
        );
        break;
      }
      const lowerKey = key.toLowerCase();
      if (seenHeaders.has(lowerKey)) {
        errors.headers = localizeTerm(
          this,
          "merchelloWebhooks_duplicateHeaderName",
          "Duplicate custom header name: %0%",
          key,
        );
        break;
      }
      seenHeaders.add(lowerKey);
      if (entry.savedKey && !value && !keepsSavedValue(entry)) {
        errors.headers = localizeTerm(
          this,
          "merchelloWebhooks_headerValueRequiredAfterRename",
          "Enter the value of header %0% again",
          key,
        );
        break;
      }
    }

    this._errors = errors;
    return Object.keys(errors).length === 0;
  }

  private _buildHeadersRecord(): Record<string, string> {
    const record: Record<string, string> = {};
    for (const entry of this._headers) {
      const key = entry.key.trim();
      if (key) {
        record[key] = keepsSavedValue(entry) ? SAVED_HEADER_VALUE : entry.value;
      }
    }
    return record;
  }

  private _handleAddHeader(): void {
    this._headers = [...this._headers, { key: "", value: "" }];
  }

  private _handleRemoveHeader(index: number): void {
    this._headers = this._headers.filter((_, i) => i !== index);
  }

  private _handleHeaderChange(index: number, field: "key" | "value", value: string): void {
    this._headers = this._headers.map((entry, i) =>
      i === index ? { ...entry, [field]: value } : entry,
    );
  }

  private async _handlePingUrl(): Promise<void> {
    if (this._errors.general) {
      const remaining = { ...this._errors };
      delete remaining.general;
      this._errors = remaining;
    }

    if (!this._targetUrl.trim()) {
      this._pingResult = {
        success: false,
        message: localizeTerm(this, "merchelloWebhooks_enterUrlFirst", "Enter a URL first"),
      };
      return;
    }

    this._isPinging = true;
    this._pingResult = null;

    const { data, error } = await MerchelloApi.pingWebhookUrl(this._targetUrl.trim());
    if (!this.isConnected) return;

    this._isPinging = false;

    if (error) {
      this._pingResult = { success: false, message: error.message };
      return;
    }

    if (data?.success) {
      this._pingResult = {
        success: true,
        message: localizeTerm(
          this,
          "merchelloWebhooks_connectedSuccessfully",
          "Connected successfully (%0%ms)",
          data.durationMs,
        ),
      };
    } else {
      const fallback = data?.statusCode
        ? localizeTerm(this, "merchelloWebhooks_httpStatusCode", "HTTP %0%", data.statusCode)
        : localizeTerm(this, "merchelloWebhooks_connectionFailed", "Connection failed");
      this._pingResult = { success: false, message: data?.errorMessage ?? fallback };
    }
  }

  private async _handleRegenerateSecret(): Promise<void> {
    if (this._isRegenerating || !this._isEditMode || !this.data?.subscription?.id) return;

    if (!this.#modalManager) {
      this._errors = {
        ...this._errors,
        general: localizeTerm(
          this,
          "merchelloWebhooks_regenerateUnavailableShort",
          "Secret regeneration confirmation is unavailable. Refresh and try again.",
        ),
      };
      return;
    }

    const modalContext = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(
          this,
          "merchelloWebhooks_regenerateSecretHeadline",
          "Regenerate secret",
        ),
        content: localizeTerm(
          this,
          "merchelloWebhooks_regenerateSecretContent",
          "Generate a new HMAC secret and invalidate the current one.",
        ),
        confirmLabel: localizeTerm(this, "merchelloWebhooks_regenerateButton", "Regenerate"),
        color: "warning",
      },
    });

    try {
      await modalContext.onSubmit();
    } catch {
      return;
    }
    if (!this.isConnected) return;

    this._isRegenerating = true;
    try {
      const { data, error } = await MerchelloApi.regenerateWebhookSecret(this.data.subscription.id);
      if (!this.isConnected) return;

      if (error) {
        this._errors = { ...this._errors, general: error.message };
        return;
      }

      if (data?.secret) {
        this._secret = data.secret;
        this._showSecret = true;
        this._secretCopied = false;
      }
    } finally {
      if (this.isConnected) {
        this._isRegenerating = false;
      }
    }
  }

  private async _handleCopySecret(): Promise<void> {
    const activeSecret = this._createdSecret ?? this._secret;
    if (!activeSecret) return;
    try {
      if (!navigator.clipboard?.writeText) {
        throw new Error("Clipboard unavailable");
      }
      await navigator.clipboard.writeText(activeSecret);
      this._secretCopied = true;
      if (this._errors.general) {
        const remaining = { ...this._errors };
        delete remaining.general;
        this._errors = remaining;
      }
    } catch {
      this._errors = {
        ...this._errors,
        general: localizeTerm(
          this,
          "merchelloWebhooks_couldNotCopySecret",
          "Could not copy secret to clipboard.",
        ),
      };
    }
  }

  private async _handleSave(event?: Event): Promise<void> {
    event?.preventDefault();
    if (this._isSaving) return;
    if (!this._validate()) return;

    this._isSaving = true;
    this._errors = {};

    const headers = this._buildHeadersRecord();

    if (this._isEditMode) {
      const subscriptionId = this.data?.subscription?.id;
      if (!subscriptionId) {
        this._errors = {
          general: localizeTerm(
            this,
            "merchelloWebhooks_subscriptionIdMissing",
            "Subscription ID is missing",
          ),
        };
        this._isSaving = false;
        return;
      }

      const updateData: UpdateWebhookSubscriptionDto = {
        name: this._name.trim(),
        targetUrl: this._targetUrl.trim(),
        isActive: this._isActive,
        authType: this._authType,
        timeoutSeconds: this._timeoutSeconds,
        headers,
      };

      if (this._authType === WebhookAuthType.ApiKey && this._authHeaderName.trim()) {
        updateData.authHeaderName = this._authHeaderName.trim();
      }
      if (this._authHeaderValue.trim()) {
        updateData.authHeaderValue = this._authHeaderValue.trim();
      }

      const { error } = await MerchelloApi.updateWebhookSubscription(subscriptionId, updateData);
      if (!this.isConnected) return;

      this._isSaving = false;

      if (error) {
        this._errors = { general: error.message };
        return;
      }

      this.value = { saved: true };
      this.modalContext?.submit();
      return;
    }

    const createData: CreateWebhookSubscriptionDto = {
      name: this._name.trim(),
      topic: this._topic,
      targetUrl: this._targetUrl.trim(),
      authType: this._authType,
      timeoutSeconds: this._timeoutSeconds,
      headers,
    };

    if (this._authType === WebhookAuthType.ApiKey && this._authHeaderName.trim()) {
      createData.authHeaderName = this._authHeaderName.trim();
    }
    if (this._authHeaderValue.trim()) {
      createData.authHeaderValue = this._authHeaderValue.trim();
    }

    const { data, error } = await MerchelloApi.createWebhookSubscription(createData);
    if (!this.isConnected) return;

    this._isSaving = false;

    if (error) {
      this._errors = { general: error.message };
      return;
    }

    this.value = { saved: true };

    const isHmac =
      this._authType === WebhookAuthType.HmacSha256 ||
      this._authType === WebhookAuthType.HmacSha512;

    if (isHmac && data?.secret) {
      this._createdSecret = data.secret;
      this._showSecret = true;
      this._secretCopied = false;
      return;
    }

    this.modalContext?.submit();
  }

  private _handleDoneAfterCreate(): void {
    this.value = { saved: true };
    this.modalContext?.submit();
  }

  private _handleCancel(): void {
    if (this._createdSecret) {
      this._handleDoneAfterCreate();
      return;
    }
    this.modalContext?.reject();
  }

  private _getTopicOptions(): Array<{ name: string; value: string; selected?: boolean }> {
    const options: Array<{ name: string; value: string; selected?: boolean }> = [
      {
        name: localizeTerm(this, "merchelloWebhooks_selectTopicOption", "Select a topic..."),
        value: "",
        selected: !this._topic,
      },
    ];

    for (const category of this._topics) {
      for (const topic of category.topics) {
        options.push({
          name: `${category.name}: ${topic.displayName}`,
          value: topic.key,
          selected: topic.key === this._topic,
        });
      }
    }

    return options;
  }

  private _getAuthTypeSelectOptions(): Array<{ name: string; value: string; selected?: boolean }> {
    return getAuthTypeOptions().map((opt) => ({
      ...opt,
      selected: opt.value === String(this._authType),
    }));
  }

  private _renderCreatedSecretView(): unknown {
    const doneLabel = localizeTerm(this, "merchelloCommon_done", "Done");
    return html`
      <umb-body-layout
        headline=${localizeTerm(
          this,
          "merchelloWebhooks_webhookCreatedHeadline",
          "Webhook Created",
        )}>
        <div id="main">
          ${this._errors.general
            ? html`
                <div class="error-banner" role="alert">
                  <uui-icon name="icon-alert"></uui-icon>
                  <span>${this._errors.general}</span>
                </div>
              `
            : nothing}

          <uui-box
            headline=${localizeTerm(
              this,
              "merchelloWebhooks_copySigningSecretHeadline",
              "Copy Your Signing Secret",
            )}>
            <div class="created-secret-content">
              <div class="success-banner" role="status">
                <uui-icon name="icon-check"></uui-icon>
                <span>
                  ${localizeTerm(
                    this,
                    "merchelloWebhooks_webhookCreatedBanner",
                    'Webhook subscription "%0%" was created.',
                    this._name.trim(),
                  )}
                </span>
              </div>

              <p class="secret-notice">
                ${localizeTerm(
                  this,
                  "merchelloWebhooks_secretNoticePart1",
                  "Store this signing secret securely in your webhook consumer now. For security, it will",
                )}
                <strong>${localizeTerm(this, "merchelloWebhooks_secretNoticeNot", "not")}</strong>
                ${localizeTerm(
                  this,
                  "merchelloWebhooks_secretNoticePart2",
                  "be shown again once you close this dialog (you can regenerate a new secret at any time).",
                )}
              </p>

              <uui-form-layout-item>
                <uui-label slot="label">
                  ${localizeTerm(
                    this,
                    "merchelloWebhooks_hmacSigningSecretLabel",
                    "HMAC Signing Secret",
                  )}
                </uui-label>
                <div class="inline-input-actions">
                  <uui-input
                    type=${this._showSecret ? "text" : "password"}
                    .value=${this._createdSecret ?? ""}
                    readonly
                    label=${localizeTerm(
                      this,
                      "merchelloWebhooks_generatedHmacSecretAria",
                      "Generated HMAC signing secret",
                    )}>
                  </uui-input>
                  <uui-button
                    type="button"
                    look="secondary"
                    compact
                    label=${this._showSecret
                      ? localizeTerm(this, "merchelloWebhooks_hideLabel", "Hide")
                      : localizeTerm(this, "merchelloWebhooks_showLabel", "Show")}
                    @click=${() => (this._showSecret = !this._showSecret)}>
                    <uui-icon name=${this._showSecret ? "icon-eye" : "icon-eye-slash"}></uui-icon>
                  </uui-button>
                  <uui-button
                    type="button"
                    look="primary"
                    color="positive"
                    compact
                    label=${localizeTerm(this, "merchelloWebhooks_copySecretAria", "Copy secret")}
                    @click=${this._handleCopySecret}>
                    <uui-icon name="icon-documents"></uui-icon>
                    ${this._secretCopied
                      ? localizeTerm(this, "merchelloCommon_copied", "Copied")
                      : localizeTerm(this, "merchelloCommon_copy", "Copy")}
                  </uui-button>
                </div>
                ${this._secretCopied
                  ? html`<span class="success-message" role="status">${localizeTerm(
                      this,
                      "merchelloWebhooks_signingSecretCopiedStatus",
                      "Signing secret copied to clipboard.",
                    )}</span>`
                  : nothing}
              </uui-form-layout-item>
            </div>
          </uui-box>
        </div>

        <uui-button
          slot="actions"
          type="button"
          label=${doneLabel}
          look="primary"
          color="positive"
          @click=${this._handleDoneAfterCreate}>
          ${doneLabel}
        </uui-button>
      </umb-body-layout>
    `;
  }

  private _renderAuthFields(): unknown {
    const hmacSecretLabel = localizeTerm(this, "merchelloWebhooks_hmacSecretLabel", "HMAC Secret");
    const leaveBlankPlaceholder = localizeTerm(
      this,
      "merchelloWebhooks_leaveBlankKeepExisting",
      "Leave blank to keep existing",
    );

    if (this._authType === WebhookAuthType.HmacSha256 || this._authType === WebhookAuthType.HmacSha512) {
      if (!this._isEditMode) {
        return html`
          <uui-form-layout-item>
            <uui-label slot="label">${hmacSecretLabel}</uui-label>
            <div class="info-box">
              <uui-icon name="icon-lock"></uui-icon>
              <span>
                ${localizeTerm(
                  this,
                  "merchelloWebhooks_hmacGeneratedAutomatically",
                  "An HMAC secret will be generated automatically and shown once when you save.",
                )}
              </span>
            </div>
            <span class="hint">
              ${localizeTerm(
                this,
                "merchelloWebhooks_hmacVerifyHint",
                "Use this secret to verify webhook signatures in your receiver.",
              )}
            </span>
          </uui-form-layout-item>
        `;
      }

      const hasSecret = this._secret.length > 0;
      return html`
        <uui-form-layout-item>
          <uui-label slot="label">${hmacSecretLabel}</uui-label>
          <div class="inline-input-actions">
            <uui-input
              type=${hasSecret && this._showSecret ? "text" : "password"}
              .value=${this._secret}
              placeholder=${localizeTerm(
                this,
                "merchelloWebhooks_secretHiddenPlaceholder",
                "Hidden — regenerate to reveal",
              )}
              readonly
              label=${hmacSecretLabel}>
            </uui-input>
            <uui-button
              type="button"
              look="secondary"
              compact
              label=${this._showSecret
                ? localizeTerm(this, "merchelloWebhooks_hideLabel", "Hide")
                : localizeTerm(this, "merchelloWebhooks_showLabel", "Show")}
              ?disabled=${!hasSecret}
              @click=${() => (this._showSecret = !this._showSecret)}>
              <uui-icon name=${this._showSecret ? "icon-eye" : "icon-eye-slash"}></uui-icon>
            </uui-button>
            <uui-button
              type="button"
              look="secondary"
              compact
              label=${localizeTerm(this, "merchelloCommon_copy", "Copy")}
              ?disabled=${!hasSecret}
              @click=${this._handleCopySecret}>
              <uui-icon name="icon-documents"></uui-icon>
            </uui-button>
            <uui-button
              type="button"
              look="secondary"
              compact
              label=${localizeTerm(this, "merchelloWebhooks_regenerateButton", "Regenerate")}
              ?disabled=${this._isRegenerating}
              @click=${this._handleRegenerateSecret}>
              <uui-icon name="icon-refresh"></uui-icon>
            </uui-button>
          </div>
          ${this._secretCopied
            ? html`<span class="success-message" role="status">${localizeTerm(
                this,
                "merchelloWebhooks_signingSecretCopiedStatus",
                "Signing secret copied to clipboard.",
              )}</span>`
            : nothing}
          <span class="hint">
            ${hasSecret
              ? localizeTerm(
                  this,
                  "merchelloWebhooks_secretCopyNowHint",
                  "Copy this secret now. It will not be shown again once you close this dialog.",
                )
              : localizeTerm(
                  this,
                  "merchelloWebhooks_secretExistingHiddenHint",
                  "Existing secrets are hidden for security. Regenerating immediately invalidates the current secret.",
                )}
          </span>
        </uui-form-layout-item>
      `;
    }

    const requiresCredential = this._needsAuthHeaderValue();

    if (this._authType === WebhookAuthType.ApiKey) {
      const headerNameLabel = localizeTerm(
        this,
        "merchelloWebhooks_headerNameLabel",
        "Header Name",
      );
      const apiKeyLabel = localizeTerm(this, "merchelloWebhooks_apiKeyLabel", "API Key");
      return html`
        <uui-form-layout-item>
          <uui-label slot="label" for="auth-header-name" required>${headerNameLabel}</uui-label>
          <uui-input
            id="auth-header-name"
            name="authHeaderName"
            .value=${this._authHeaderName}
            @input=${(e: Event) => (this._authHeaderName = (e.target as HTMLInputElement).value)}
            maxlength="100"
            placeholder=${localizeTerm(
              this,
              "merchelloWebhooks_headerNamePlaceholder",
              "e.g., X-API-Key",
            )}
            required
            label=${headerNameLabel}>
          </uui-input>
          ${this._errors.authHeaderName ? html`<span class="error" role="alert">${this._errors.authHeaderName}</span>` : nothing}
        </uui-form-layout-item>
        <uui-form-layout-item>
          <uui-label slot="label" for="auth-header-value" ?required=${requiresCredential}>${apiKeyLabel}</uui-label>
          <uui-input
            id="auth-header-value"
            name="authHeaderValue"
            type="password"
            .value=${this._authHeaderValue}
            @input=${(e: Event) => (this._authHeaderValue = (e.target as HTMLInputElement).value)}
            placeholder=${requiresCredential
              ? localizeTerm(this, "merchelloWebhooks_enterApiKeyPlaceholder", "Enter API key")
              : leaveBlankPlaceholder}
            ?required=${requiresCredential}
            label=${apiKeyLabel}>
          </uui-input>
          ${this._errors.authHeaderValue ? html`<span class="error" role="alert">${this._errors.authHeaderValue}</span>` : nothing}
        </uui-form-layout-item>
      `;
    }

    if (this._authType === WebhookAuthType.BearerToken) {
      const bearerTokenLabel = localizeTerm(
        this,
        "merchelloWebhooks_bearerTokenLabel",
        "Bearer Token",
      );
      return html`
        <uui-form-layout-item>
          <uui-label slot="label" for="auth-header-value" ?required=${requiresCredential}>${bearerTokenLabel}</uui-label>
          <uui-input
            id="auth-header-value"
            name="authHeaderValue"
            type="password"
            .value=${this._authHeaderValue}
            @input=${(e: Event) => (this._authHeaderValue = (e.target as HTMLInputElement).value)}
            placeholder=${requiresCredential
              ? localizeTerm(
                  this,
                  "merchelloWebhooks_enterBearerTokenPlaceholder",
                  "Enter bearer token",
                )
              : leaveBlankPlaceholder}
            ?required=${requiresCredential}
            label=${bearerTokenLabel}>
          </uui-input>
          <span class="hint">
            ${localizeTerm(
              this,
              "merchelloWebhooks_bearerTokenHint",
              "Requests include: Authorization: Bearer <token>.",
            )}
          </span>
          ${this._errors.authHeaderValue ? html`<span class="error" role="alert">${this._errors.authHeaderValue}</span>` : nothing}
        </uui-form-layout-item>
      `;
    }

    if (this._authType === WebhookAuthType.BasicAuth) {
      return html`
        <uui-form-layout-item>
          <uui-label slot="label" for="auth-header-value" ?required=${requiresCredential}>
            ${localizeTerm(this, "merchelloWebhooks_credentialsLabel", "Credentials")}
          </uui-label>
          <uui-input
            id="auth-header-value"
            name="authHeaderValue"
            type="password"
            .value=${this._authHeaderValue}
            @input=${(e: Event) => (this._authHeaderValue = (e.target as HTMLInputElement).value)}
            placeholder=${requiresCredential
              ? localizeTerm(this, "merchelloWebhooks_basicAuthPlaceholder", "username:password")
              : leaveBlankPlaceholder}
            ?required=${requiresCredential}
            label=${localizeTerm(
              this,
              "merchelloWebhooks_basicAuthAria",
              "Basic auth credentials",
            )}>
          </uui-input>
          <span class="hint">
            ${localizeTerm(
              this,
              "merchelloWebhooks_basicAuthHint",
              "Use username:password. Merchello sends the base64 encoded value.",
            )}
          </span>
          ${this._errors.authHeaderValue ? html`<span class="error" role="alert">${this._errors.authHeaderValue}</span>` : nothing}
        </uui-form-layout-item>
      `;
    }

    return nothing;
  }

  private _renderCustomHeaders(): unknown {
    const addHeaderLabel = localizeTerm(this, "merchelloWebhooks_addHeaderButton", "Add Header");
    return html`
      <uui-form-layout-item>
        <uui-label slot="label">
          ${localizeTerm(this, "merchelloWebhooks_customHeadersLabel", "Custom Headers")}
        </uui-label>
        <div class="headers-editor">
          ${this._headers.map(
            (entry, index) => html`
              <div class="header-row">
                <uui-input
                  placeholder=${localizeTerm(
                    this,
                    "merchelloWebhooks_customHeaderNamePlaceholder",
                    "Header name (e.g., X-Source)",
                  )}
                  .value=${entry.key}
                  @input=${(e: Event) =>
                    this._handleHeaderChange(index, "key", (e.target as HTMLInputElement).value)}
                  label=${localizeTerm(
                    this,
                    "merchelloWebhooks_customHeaderNameAria",
                    "Custom header %0% name",
                    index + 1,
                  )}>
                </uui-input>
                <uui-input
                  placeholder=${keepsSavedValue(entry)
                    ? localizeTerm(
                        this,
                        "merchelloWebhooks_leaveBlankKeepExisting",
                        "Leave blank to keep existing",
                      )
                    : localizeTerm(
                        this,
                        "merchelloWebhooks_customHeaderValuePlaceholder",
                        "Header value",
                      )}
                  .value=${entry.value}
                  @input=${(e: Event) =>
                    this._handleHeaderChange(index, "value", (e.target as HTMLInputElement).value)}
                  label=${localizeTerm(
                    this,
                    "merchelloWebhooks_customHeaderValueAria",
                    "Custom header %0% value",
                    index + 1,
                  )}>
                </uui-input>
                <uui-button
                  type="button"
                  look="secondary"
                  color="danger"
                  compact
                  label=${localizeTerm(
                    this,
                    "merchelloWebhooks_removeHeaderAria",
                    "Remove header %0%",
                    index + 1,
                  )}
                  @click=${() => this._handleRemoveHeader(index)}>
                  <uui-icon name="icon-trash"></uui-icon>
                </uui-button>
              </div>
            `,
          )}
          <div>
            <uui-button
              type="button"
              look="placeholder"
              compact
              label=${addHeaderLabel}
              @click=${this._handleAddHeader}>
              <uui-icon name="icon-add"></uui-icon>
              ${addHeaderLabel}
            </uui-button>
          </div>
        </div>
        <span class="hint">
          ${localizeTerm(
            this,
            "merchelloWebhooks_customHeadersHint",
            "Optional HTTP headers included with each delivery (values are encrypted at rest). Reserved X-Merchello-* headers cannot be overridden.",
          )}
        </span>
        ${this._errors.headers ? html`<span class="error" role="alert">${this._errors.headers}</span>` : nothing}
      </uui-form-layout-item>
    `;
  }

  override render() {
    if (this._createdSecret) {
      return this._renderCreatedSecretView();
    }

    const headline = this._isEditMode
      ? localizeTerm(this, "merchelloWebhooks_editWebhookHeadline", "Edit Webhook")
      : localizeTerm(this, "merchelloWebhooks_addWebhook", "Add Webhook");
    const saveLabel = this._isEditMode
      ? localizeTerm(this, "merchelloCommon_saveChanges", "Save changes")
      : localizeTerm(this, "merchelloWebhooks_createWebhookButton", "Create Webhook");
    const savingLabel = this._isEditMode
      ? localizeTerm(this, "merchelloCommon_saving", "Saving...")
      : localizeTerm(this, "merchelloCommon_creating", "Creating...");
    const cancelLabel = localizeTerm(this, "merchelloCommon_cancel", "Cancel");
    const targetUrlLabel = localizeTerm(this, "merchelloWebhooks_targetUrlLabel", "Target URL");

    return html`
      <umb-body-layout headline=${headline}>
        <div id="main">
          ${this._errors.general
            ? html`
                <div class="error-banner" role="alert">
                  <uui-icon name="icon-alert"></uui-icon>
                  <span>${this._errors.general}</span>
                </div>
              `
            : nothing}

          <uui-box>
            <uui-form>
              <form id=${WEBHOOK_SUBSCRIPTION_FORM_ID} @submit=${this._handleSave}>
                <uui-form-layout-item>
                  <uui-label slot="label" for="webhook-name" required>
                    ${localizeTerm(this, "merchelloCommon_name", "Name")}
                  </uui-label>
                  <uui-input
                    ${umbFocus()}
                    id="webhook-name"
                    name="webhookName"
                    .value=${this._name}
                    @input=${(e: Event) => (this._name = (e.target as HTMLInputElement).value)}
                    maxlength="200"
                    required
                    placeholder=${localizeTerm(
                      this,
                      "merchelloWebhooks_webhookNamePlaceholder",
                      "e.g., Order notifications",
                    )}
                    label=${localizeTerm(this, "merchelloWebhooks_webhookNameAria", "Webhook name")}>
                  </uui-input>
                  <span class="hint">
                    ${localizeTerm(
                      this,
                      "merchelloWebhooks_webhookNameHint",
                      "A friendly label to identify this webhook in backoffice.",
                    )}
                  </span>
                  ${this._errors.name ? html`<span class="error" role="alert">${this._errors.name}</span>` : nothing}
                </uui-form-layout-item>

                <uui-form-layout-item>
                  <uui-label slot="label" for="webhook-topic" required>
                    ${localizeTerm(this, "merchelloWebhooks_colTopic", "Topic")}
                  </uui-label>
                  <uui-select
                    id="webhook-topic"
                    .options=${this._getTopicOptions()}
                    ?disabled=${this._isEditMode}
                    @change=${(e: Event) => (this._topic = (e.target as HTMLSelectElement).value)}
                    label=${localizeTerm(
                      this,
                      "merchelloWebhooks_webhookTopicAria",
                      "Webhook topic",
                    )}>
                  </uui-select>
                  <span class="hint">
                    ${localizeTerm(
                      this,
                      "merchelloWebhooks_webhookTopicHint",
                      "The event that triggers delivery to your endpoint.",
                    )}
                  </span>
                  ${this._errors.topic ? html`<span class="error" role="alert">${this._errors.topic}</span>` : nothing}
                </uui-form-layout-item>

                <uui-form-layout-item>
                  <uui-label slot="label" for="webhook-url" required>${targetUrlLabel}</uui-label>
                  <div class="inline-input-actions">
                    <uui-input
                      id="webhook-url"
                      name="targetUrl"
                      type="url"
                      .value=${this._targetUrl}
                      @input=${(e: Event) => {
                        this._targetUrl = (e.target as HTMLInputElement).value;
                        this._pingResult = null;
                      }}
                      required
                      placeholder="https://example.com/webhook"
                      label=${targetUrlLabel}>
                    </uui-input>
                    <uui-button
                      type="button"
                      look="secondary"
                      compact
                      label=${localizeTerm(this, "merchelloWebhooks_testUrlAria", "Test URL")}
                      ?disabled=${this._isPinging}
                      @click=${this._handlePingUrl}>
                      ${this._isPinging
                        ? localizeTerm(this, "merchelloCommon_testing", "Testing...")
                        : localizeTerm(this, "merchelloCommon_test", "Test")}
                    </uui-button>
                  </div>
                  ${this._pingResult
                    ? html`
                        <span class=${this._pingResult.success ? "success-message" : "error"} role="status">
                          ${this._pingResult.message}
                        </span>
                      `
                    : nothing}
                  <span class="hint">
                    ${localizeTerm(
                      this,
                      "merchelloWebhooks_targetUrlHint",
                      "Use a public HTTPS endpoint that accepts JSON POST requests (redirects are not followed).",
                    )}
                  </span>
                  ${this._errors.targetUrl ? html`<span class="error" role="alert">${this._errors.targetUrl}</span>` : nothing}
                </uui-form-layout-item>

                <uui-form-layout-item>
                  <uui-label slot="label" for="auth-type">
                    ${localizeTerm(
                      this,
                      "merchelloWebhooks_authenticationLabel",
                      "Authentication",
                    )}
                  </uui-label>
                  <uui-select
                    id="auth-type"
                    .options=${this._getAuthTypeSelectOptions()}
                    @change=${(e: Event) => {
                      this._authType = Number((e.target as HTMLSelectElement).value);
                      this._authHeaderValue = "";
                    }}
                    label=${localizeTerm(
                      this,
                      "merchelloWebhooks_authTypeAria",
                      "Authentication type",
                    )}>
                  </uui-select>
                  <span class="hint">
                    ${localizeTerm(
                      this,
                      "merchelloWebhooks_authTypeHint",
                      "How Merchello authenticates requests sent to your endpoint.",
                    )}
                  </span>
                </uui-form-layout-item>

                ${this._renderAuthFields()}

                ${this._renderCustomHeaders()}

                <uui-form-layout-item>
                  <uui-label slot="label" for="timeout">
                    ${localizeTerm(
                      this,
                      "merchelloWebhooks_timeoutSecondsLabel",
                      "Timeout (seconds)",
                    )}
                  </uui-label>
                  <uui-input
                    id="timeout"
                    name="timeoutSeconds"
                    type="number"
                    .value=${String(this._timeoutSeconds)}
                    @input=${(e: Event) => (this._timeoutSeconds = Number((e.target as HTMLInputElement).value))}
                    min="1"
                    max="300"
                    required
                    label=${localizeTerm(
                      this,
                      "merchelloWebhooks_timeoutSecondsAria",
                      "Timeout seconds",
                    )}>
                  </uui-input>
                  <span class="hint">
                    ${localizeTerm(
                      this,
                      "merchelloWebhooks_timeoutSecondsHint",
                      "Maximum response wait time (1-300 seconds) before a delivery is treated as failed.",
                    )}
                  </span>
                  ${this._errors.timeoutSeconds
                    ? html`<span class="error" role="alert">${this._errors.timeoutSeconds}</span>`
                    : nothing}
                </uui-form-layout-item>

                ${this._isEditMode
                  ? html`
                      <uui-form-layout-item>
                        <uui-label slot="label" for="webhook-active">
                          ${localizeTerm(this, "merchelloCommon_status", "Status")}
                        </uui-label>
                        <uui-checkbox
                          id="webhook-active"
                          .checked=${this._isActive}
                          @change=${(e: Event) => (this._isActive = (e.target as HTMLInputElement).checked)}
                          label=${localizeTerm(
                            this,
                            "merchelloWebhooks_activeWebhookAria",
                            "Active webhook",
                          )}>
                          ${localizeTerm(this, "merchelloCommon_active", "Active")}
                        </uui-checkbox>
                        <span class="hint">
                          ${localizeTerm(
                            this,
                            "merchelloWebhooks_inactiveWebhookHint",
                            "Inactive webhooks do not receive events.",
                          )}
                        </span>
                      </uui-form-layout-item>
                    `
                  : nothing}
              </form>
            </uui-form>
          </uui-box>
        </div>

        <uui-button slot="actions" label=${cancelLabel} look="secondary" @click=${this._handleCancel}>
          ${cancelLabel}
        </uui-button>
        <uui-button
          slot="actions"
          type="submit"
          form=${WEBHOOK_SUBSCRIPTION_FORM_ID}
          label=${saveLabel}
          look="primary"
          color="positive"
          ?disabled=${this._isSaving}>
          ${this._isSaving ? savingLabel : saveLabel}
        </uui-button>
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    modalLayoutStyles,
    css`
    :host {
      --merchello-modal-min-width: 0;
      display: block;
      min-width: 0;
      width: 100%;
    }

    #main {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-4);
    }

    form {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-4);
    }

    uui-input,
    uui-select {
      width: 100%;
    }

    .inline-input-actions {
      display: flex;
      gap: var(--uui-size-space-2);
      align-items: flex-start;
    }

    .inline-input-actions uui-input {
      flex: 1;
    }

    .headers-editor {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-2);
    }

    .header-row {
      display: grid;
      grid-template-columns: 1fr 1fr auto;
      gap: var(--uui-size-space-2);
      align-items: center;
    }

    .created-secret-content {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-4);
    }

    .secret-notice {
      margin: 0;
      line-height: 1.5;
      color: var(--uui-color-text);
    }

    .success-banner {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-3);
      background: var(--uui-color-positive-standalone);
      color: var(--uui-color-positive-contrast);
      border-radius: var(--uui-border-radius);
    }

    .hint {
      display: block;
      margin-top: var(--uui-size-space-1);
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text-alt);
    }

    .info-box {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-3);
      background: var(--uui-color-surface-alt);
      border-radius: var(--uui-border-radius);
      color: var(--uui-color-text-alt);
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

    .error {
      display: block;
      margin-top: var(--uui-size-space-1);
      color: var(--uui-color-danger);
      font-size: var(--uui-type-small-size);
    }

    .success-message {
      display: block;
      margin-top: var(--uui-size-space-1);
      color: var(--uui-color-positive);
      font-size: var(--uui-type-small-size);
    }

    @media (max-width: 768px) {
      .inline-input-actions {
        flex-direction: column;
      }

      .inline-input-actions uui-button {
        width: 100%;
      }

      .header-row {
        grid-template-columns: 1fr;
      }
    }
  `,
  ];
}

export default MerchelloWebhookSubscriptionModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-webhook-subscription-modal": MerchelloWebhookSubscriptionModalElement;
  }
}
