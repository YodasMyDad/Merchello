import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import type { EmailPreviewDto } from "@email/types/email.types.js";
import type { EmailPreviewModalData, EmailPreviewModalValue } from "@email/modals/email-preview-modal.token.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { localizeTerm } from "@localization/utils/localize.js";

@customElement("merchello-email-preview-modal")
export class MerchelloEmailPreviewModalElement extends UmbModalBaseElement<
  EmailPreviewModalData,
  EmailPreviewModalValue
> {
  @state() private _preview: EmailPreviewDto | null = null;
  @state() private _isLoading = true;
  @state() private _errorMessage: string | null = null;
  @state() private _testRecipient = "";
  @state() private _isSendingTest = false;
  @state() private _viewport: "desktop" | "mobile" = "desktop";

  #notificationContext?: UmbNotificationContext;
  #permissions = new MerchelloPermissionsController(this);

  constructor() {
    super();
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (context) => {
      this.#notificationContext = context;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    void this._loadPreview();
  }

  private async _loadPreview(): Promise<void> {
    if (!this.data?.draft && !this.data?.configurationId) {
      this._errorMessage = localizeTerm(
        this,
        "merchelloEmail_noConfigOrDraftForPreview",
        "No email configuration or draft provided for preview.",
      );
      this._isLoading = false;
      return;
    }

    this._isLoading = true;
    this._errorMessage = null;

    const { data, error } = this.data.draft
      ? await MerchelloApi.previewEmailDraft(this.data.draft)
      : await MerchelloApi.previewEmail(this.data.configurationId!);

    if (!this.isConnected) return;

    if (error) {
      this._errorMessage = error.message;
      this._isLoading = false;
      return;
    }

    if (data) {
      this._preview = data;
      if (!data.success && data.errorMessage) {
        this._errorMessage = data.errorMessage;
      }
    }

    this._isLoading = false;
  }

  private async _handleSendTest(): Promise<void> {
    if (!this.data?.configurationId || !this._testRecipient.trim() || this._isSendingTest) return;

    this._isSendingTest = true;

    const { data, error } = await MerchelloApi.sendTestEmail(this.data.configurationId, {
      recipient: this._testRecipient.trim(),
    });

    if (!this.isConnected) return;
    this._isSendingTest = false;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloEmail_testFailedHeadline", "Test failed"),
          message: error.message,
        },
      });
      return;
    }

    if (data?.success) {
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloEmail_testSentHeadline", "Test sent"),
          message: localizeTerm(
            this,
            "merchelloEmail_testSentMessage",
            "Test email sent to %0%",
            data.recipient,
          ),
        },
      });
      this.value = { testSent: true };
      this._testRecipient = "";
    } else {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloEmail_testFailedHeadline", "Test failed"),
          message:
            data?.errorMessage ||
            localizeTerm(this, "merchelloEmail_unknownError", "Unknown error"),
        },
      });
    }
  }

  private _handleClose(): void {
    this.modalContext?.submit();
  }

  private _renderLoadingState(): unknown {
    return html`
      <div class="loading">
        <uui-loader></uui-loader>
        <span>${localizeTerm(this, "merchelloEmail_loadingPreview", "Loading preview...")}</span>
      </div>
    `;
  }

  private _renderErrorState(): unknown {
    return html`
      <div class="error-banner" role="alert">
        <uui-icon name="icon-alert"></uui-icon>
        <span>${this._errorMessage}</span>
      </div>
    `;
  }

  private _renderWarnings(): unknown {
    if (!this._preview?.warnings.length) return nothing;

    return html`
      <div class="warnings">
        <strong>${localizeTerm(this, "merchelloEmail_warningsLabel", "Warnings:")}</strong>
        <ul>
          ${this._preview.warnings.map((warning) => html`<li>${warning}</li>`)}
        </ul>
      </div>
    `;
  }

  private _renderEmailHeaders(): unknown {
    if (!this._preview) return nothing;

    return html`
      <div class="email-headers">
        <div class="header-row">
          <span class="header-label">${localizeTerm(this, "merchelloEmail_fromLabel", "From")}:</span>
          <span class="header-value">${this._preview.from || "—"}</span>
        </div>
        ${this._preview.replyTo
          ? html`
              <div class="header-row">
                <span class="header-label">${localizeTerm(this, "merchelloEmail_replyToLabel", "Reply-To")}:</span>
                <span class="header-value">${this._preview.replyTo}</span>
              </div>
            `
          : nothing}
        <div class="header-row">
          <span class="header-label">${localizeTerm(this, "merchelloEmail_toLabel", "To")}:</span>
          <span class="header-value">${this._preview.to || "—"}</span>
        </div>
        ${this._preview.cc
          ? html`
              <div class="header-row">
                <span class="header-label">${localizeTerm(this, "merchelloEmail_ccLabel", "CC")}:</span>
                <span class="header-value">${this._preview.cc}</span>
              </div>
            `
          : nothing}
        ${this._preview.bcc
          ? html`
              <div class="header-row">
                <span class="header-label">${localizeTerm(this, "merchelloEmail_bccLabel", "BCC")}:</span>
                <span class="header-value">${this._preview.bcc}</span>
              </div>
            `
          : nothing}
        <div class="header-row">
          <span class="header-label">${localizeTerm(this, "merchelloEmail_subjectLabel", "Subject")}:</span>
          <span class="header-value subject">${this._preview.subject || "—"}</span>
        </div>
      </div>
    `;
  }

  private _renderEmailBody(): unknown {
    if (!this._preview?.body) {
      return html`
        <div class="no-body">
          <p>${localizeTerm(this, "merchelloEmail_noBodyForPreview", "No email body available for preview.")}</p>
        </div>
      `;
    }

    return html`
      <div class="preview-toolbar">
        <span class="preview-toolbar-label">
          ${localizeTerm(this, "merchelloEmail_previewViewportLabel", "Preview Viewport")}
        </span>
        <div
          class="viewport-toggle"
          role="group"
          aria-label=${localizeTerm(this, "merchelloEmail_previewViewportAria", "Preview viewport size")}>
          <uui-button
            compact
            look=${this._viewport === "desktop" ? "primary" : "secondary"}
            label=${localizeTerm(this, "merchelloEmail_desktopPreviewAria", "Desktop preview")}
            @click=${() => { this._viewport = "desktop"; }}>
            ${localizeTerm(this, "merchelloEmail_desktopLabel", "Desktop")}
          </uui-button>
          <uui-button
            compact
            look=${this._viewport === "mobile" ? "primary" : "secondary"}
            label=${localizeTerm(this, "merchelloEmail_mobilePreviewAria", "Mobile preview")}
            @click=${() => { this._viewport = "mobile"; }}>
            ${localizeTerm(this, "merchelloEmail_mobileLabel", "Mobile (375px)")}
          </uui-button>
        </div>
      </div>
      <div class="email-body-container ${this._viewport}">
        <iframe
          sandbox=""
          .srcdoc=${this._preview.body}
          title=${localizeTerm(this, "merchelloEmail_emailPreviewIframeTitle", "Email Preview")}>
        </iframe>
      </div>
    `;
  }

  private _renderTestSection(): unknown {
    if (!this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite)) {
      return nothing;
    }

    if (!this.data?.configurationId) {
      return html`
        <div class="test-section">
          <span class="draft-hint">
            ${localizeTerm(
              this,
              "merchelloEmail_saveFirstToSendTest",
              "Save this email configuration first to send a live test email.",
            )}
          </span>
        </div>
      `;
    }

    return html`
      <div class="test-section">
        <h4>${localizeTerm(this, "merchelloEmail_sendTestEmailHeadline", "Send Test Email")}</h4>
        ${this.data?.draft
          ? html`<p class="draft-hint">${localizeTerm(
              this,
              "merchelloEmail_testUsesLastSavedNote",
              "Note: Test emails use the last saved configuration. Save your unsaved changes before sending a test.",
            )}</p>`
          : nothing}
        <div class="test-row">
          <uui-input
            type="email"
            .value=${this._testRecipient}
            @input=${(e: Event) => {
              this._testRecipient = (e.target as HTMLInputElement).value;
            }}
            placeholder=${localizeTerm(
              this,
              "merchelloEmail_enterRecipientPlaceholder",
              "Enter recipient email...",
            )}
            label=${localizeTerm(this, "merchelloEmail_testRecipientAria", "Test recipient")}>
          </uui-input>
          <uui-button
            look="secondary"
            label=${localizeTerm(this, "merchelloEmail_sendTestEmailAria", "Send test email")}
            ?disabled=${!this._testRecipient.trim() || this._isSendingTest}
            @click=${this._handleSendTest}>
            ${this._isSendingTest
              ? localizeTerm(this, "merchelloCommon_sending", "Sending...")
              : localizeTerm(this, "merchelloEmail_sendTest", "Send Test")}
          </uui-button>
        </div>
      </div>
    `;
  }

  private _renderContent(): unknown {
    if (this._isLoading) {
      return this._renderLoadingState();
    }

    return html`
      ${this._errorMessage ? this._renderErrorState() : nothing}
      ${this._renderWarnings()}
      ${this._renderEmailHeaders()}
      ${this._renderEmailBody()}
      ${this._renderTestSection()}
    `;
  }

  override render() {
    const closeLabel = localizeTerm(this, "merchelloCommon_close", "Close");
    return html`
      <umb-body-layout
        headline=${this.data?.draft
          ? localizeTerm(this, "merchelloEmail_draftPreviewHeadline", "Email Draft Preview")
          : localizeTerm(this, "merchelloEmail_previewHeadline", "Email Preview")}>
        <div id="main">
          ${this._renderContent()}
        </div>

        <div slot="actions">
          <uui-button look="secondary" label=${closeLabel} @click=${this._handleClose}>
            ${closeLabel}
          </uui-button>
        </div>
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    modalLayoutStyles,
    css`
      :host {
        display: block;
        height: 100%;
      }

      #main {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-4);
        height: 100%;
      }

      .loading {
        display: flex;
        flex-direction: column;
        align-items: center;
        justify-content: center;
        gap: var(--uui-size-space-3);
        padding: var(--uui-size-space-6);
        color: var(--uui-color-text-alt);
      }

      .error-banner {
        display: flex;
        gap: var(--uui-size-space-3);
        align-items: center;
        padding: var(--uui-size-space-4);
        background: var(--uui-color-danger-standalone);
        color: var(--uui-color-danger-contrast);
        border-radius: var(--uui-border-radius);
      }

      .warnings {
        padding: var(--uui-size-space-3);
        background: color-mix(in srgb, var(--uui-color-warning) 14%, var(--uui-color-surface));
        color: var(--uui-color-text);
        border: 1px solid var(--merchello-color-warning-status-background, #8a6500);
        border-inline-start: 4px solid var(--merchello-color-warning-status-background, #8a6500);
        border-radius: var(--uui-border-radius);
      }

      .warnings ul {
        margin: var(--uui-size-space-2) 0 0 0;
        padding-inline-start: var(--uui-size-space-5);
      }

      .email-headers {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-2);
        padding: var(--uui-size-space-4);
        background: var(--uui-color-surface-alt);
        border-radius: var(--uui-border-radius);
        border: 1px solid var(--uui-color-border);
      }

      .header-row {
        display: flex;
        gap: var(--uui-size-space-3);
      }

      .header-label {
        min-width: 72px;
        font-weight: 600;
        color: var(--uui-color-text-alt);
      }

      .header-value {
        word-break: break-all;
      }

      .header-value.subject {
        font-weight: 500;
      }

      .preview-toolbar {
        display: flex;
        align-items: center;
        justify-content: space-between;
        gap: var(--uui-size-space-3);
      }

      .preview-toolbar-label {
        font-size: var(--uui-type-small-size);
        font-weight: 600;
        color: var(--uui-color-text-alt);
        text-transform: uppercase;
        letter-spacing: 0.4px;
      }

      .viewport-toggle {
        display: flex;
        gap: var(--uui-size-space-1);
      }

      .email-body-container {
        flex: 1;
        min-height: 300px;
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        overflow: hidden;
        background: var(--uui-color-surface-alt);
        display: flex;
        justify-content: center;
      }

      .email-body-container iframe {
        width: 100%;
        height: 100%;
        min-height: 300px;
        border: none;
        background: white;
        transition: width 0.2s ease;
      }

      .email-body-container.mobile iframe {
        width: 375px;
        max-width: 100%;
        border-inline-start: 1px solid var(--uui-color-border);
        border-inline-end: 1px solid var(--uui-color-border);
      }

      .no-body {
        display: flex;
        align-items: center;
        justify-content: center;
        min-height: 200px;
        background: var(--uui-color-surface-alt);
        border-radius: var(--uui-border-radius);
        color: var(--uui-color-text-alt);
      }

      .test-section {
        padding: var(--uui-size-space-4);
        background: var(--uui-color-surface-alt);
        border-radius: var(--uui-border-radius);
        border: 1px solid var(--uui-color-border);
      }

      .test-section h4 {
        margin: 0 0 var(--uui-size-space-2) 0;
        font-size: var(--uui-type-default-size);
      }

      .draft-hint {
        margin: 0 0 var(--uui-size-space-2) 0;
        color: var(--uui-color-text-alt);
        font-size: var(--uui-type-small-size);
      }

      .test-row {
        display: flex;
        gap: var(--uui-size-space-3);
        align-items: center;
      }

      .test-row uui-input {
        flex: 1;
      }
    `,
  ];
}

export default MerchelloEmailPreviewModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-email-preview-modal": MerchelloEmailPreviewModalElement;
  }
}
