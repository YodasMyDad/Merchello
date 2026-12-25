import {
  LitElement,
  css,
  html,
  nothing,
  customElement,
  property,
  state,
} from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { hasPermission } from "@permissions/services/permissions.store.js";
import { formatCurrency, formatNumber } from "@shared/utils/formatting.js";
import { getStoreSettingsHref } from "@shared/utils/navigation.js";
import { localizeTerm } from "@localization/utils/localize.js";
import {
  PERMISSION_PRESET_LOCALIZATION_KEYS,
  PERMISSION_PRESET_OPTIONS,
  UPGRADE_STEP_LOCALIZATION_KEYS,
  UPGRADE_WIZARD_STEPS,
  calculateReadinessPercent,
  getChecksForStep,
  getPermissionPresetDescription,
  getStepIssueSummary,
  getUpgradeActionHref,
  getUpgradeDocsUrl,
  type UpgradeWizardStep,
} from "@upgrade/utils/upgrade-helpers.js";
import type {
  GenerateDownloadSecretResultDto,
  ImportAppSettingsResultDto,
  PermissionPreset,
  ProbeSftpFingerprintResultDto,
  UpgradeAuditReportDto,
  UpgradeCheckItemDto,
} from "@upgrade/types/upgrade.types.js";

@customElement("merchello-upgrade-assistant")
export class MerchelloUpgradeAssistantElement extends UmbElementMixin(LitElement) {
  @property({ type: Boolean })
  allowClose = false;

  @state() private _step: UpgradeWizardStep = 1;
  @state() private _audit: UpgradeAuditReportDto | null = null;
  @state() private _isLoading = true;
  @state() private _isRefreshing = false;
  @state() private _errorMessage: string | null = null;

  // Step 1: User group migration state
  @state() private _selectedGroupKeys: string[] = [];
  @state() private _permissionPreset: PermissionPreset = "full";
  @state() private _isGrantingGroups = false;

  // Step 2: Settings, secrets & unpaid invoices state
  @state() private _overwriteSettings = false;
  @state() private _isImportingSettings = false;
  @state() private _lastImportResult: ImportAppSettingsResultDto | null = null;
  @state() private _isEncryptingSecrets = false;
  @state() private _isHandlingUnpaidInvoices = false;

  // Step 3: Security & providers state
  @state() private _generatedSecret: GenerateDownloadSecretResultDto | null = null;
  @state() private _isGeneratingSecret = false;
  @state() private _worldPaySecret = "";
  @state() private _isSavingWorldPay = false;
  @state() private _sftpFingerprints: Record<string, string> = {};
  @state() private _sftpProbes: Record<string, ProbeSftpFingerprintResultDto> = {};
  @state() private _probingSupplierId: string | null = null;
  @state() private _savingSupplierId: string | null = null;

  // Completion / defer state
  @state() private _isCompleting = false;
  @state() private _isDeferring = false;
  @state() private _copiedKey: string | null = null;

  #notificationContext?: UmbNotificationContext;
  #isConnected = false;
  #copiedTimer?: number;

  constructor() {
    super();
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (context) => {
      this.#notificationContext = context;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    void this._loadAudit(false);
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
    if (this.#copiedTimer !== undefined) {
      window.clearTimeout(this.#copiedTimer);
      this.#copiedTimer = undefined;
    }
  }

  private get _canWriteSettings(): boolean {
    return hasPermission(MERCHELLO_PERMISSIONS.settingsWrite);
  }

  private get _canManageProviders(): boolean {
    return hasPermission(MERCHELLO_PERMISSIONS.providersManage);
  }

  private async _loadAudit(isRefresh: boolean): Promise<void> {
    if (isRefresh) {
      this._isRefreshing = true;
    } else {
      this._isLoading = true;
    }
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.runUpgradeAudit();
    if (!this.#isConnected) return;

    this._isLoading = false;
    this._isRefreshing = false;

    if (error || !data) {
      this._errorMessage =
        error?.message ??
        localizeTerm(
          this,
          "merchelloUpgrade_failedToRunAudit",
          "Failed to run the v1-to-v2 upgrade audit.",
        );
      return;
    }

    this._audit = data;

    // Pre-select recommended user groups on initial load
    if (!isRefresh) {
      this._selectedGroupKeys = data.userGroups
        .filter((g) => g.recommendedForAccess)
        .map((g) => g.key);
    } else {
      const validKeys = new Set(data.userGroups.filter((g) => !g.isAdminGroup).map((g) => g.key));
      this._selectedGroupKeys = this._selectedGroupKeys.filter((k) => validKeys.has(k));
    }
  }

  private _notify(color: "positive" | "warning" | "danger" | "default", headline: string, message: string): void {
    this.#notificationContext?.peek(color, {
      data: { headline, message },
    });
  }

  private async _copyText(key: string, text: string): Promise<void> {
    try {
      await navigator.clipboard.writeText(text);
      this._copiedKey = key;
      if (this.#copiedTimer !== undefined) {
        window.clearTimeout(this.#copiedTimer);
      }
      this.#copiedTimer = window.setTimeout(() => {
        if (this.#isConnected) {
          this._copiedKey = null;
        }
      }, 2000);
      this._notify(
        "positive",
        localizeTerm(this, "merchelloCommon_copied", "Copied"),
        localizeTerm(this, "merchelloUpgrade_copiedToClipboard", "Copied to clipboard."),
      );
    } catch {
      this._notify(
        "warning",
        localizeTerm(this, "merchelloUpgrade_copyFailedHeadline", "Copy failed"),
        localizeTerm(this, "merchelloUpgrade_copyManuallyHint", "Select the text manually to copy it."),
      );
    }
  }

  private _toggleGroupSelection(groupKey: string, checked: boolean): void {
    if (checked) {
      if (!this._selectedGroupKeys.includes(groupKey)) {
        this._selectedGroupKeys = [...this._selectedGroupKeys, groupKey];
      }
    } else {
      this._selectedGroupKeys = this._selectedGroupKeys.filter((k) => k !== groupKey);
    }
  }

  private async _handleGrantUserGroups(): Promise<void> {
    if (this._isGrantingGroups || this._selectedGroupKeys.length === 0) return;
    this._isGrantingGroups = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.grantUpgradeUserGroupsAccess({
      userGroupKeys: this._selectedGroupKeys,
      permissionPreset: this._permissionPreset,
    });
    if (!this.#isConnected) return;
    this._isGrantingGroups = false;

    if (error || !data) {
      this._errorMessage =
        error?.message ??
        localizeTerm(
          this,
          "merchelloUpgrade_failedToUpdateUserGroups",
          "Failed to update Umbraco user groups.",
        );
      return;
    }

    this._notify(
      "positive",
      localizeTerm(this, "merchelloUpgrade_userGroupsUpdatedHeadline", "User Groups Updated"),
      data.updatedCount > 0
        ? localizeTerm(
            this,
            "merchelloUpgrade_grantedAccessMessage",
            "Granted Merchello access to %0%.",
            data.updatedGroupNames.join(", "),
          )
        : localizeTerm(
            this,
            "merchelloUpgrade_groupsAlreadyHadPermissions",
            "Selected groups already had the requested Merchello permissions.",
          ),
    );
    this._selectedGroupKeys = [];
    await this._loadAudit(true);
  }

  private async _handleImportAppSettings(): Promise<void> {
    if (this._isImportingSettings) return;
    this._isImportingSettings = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.importUpgradeAppSettings({
      overwriteExisting: this._overwriteSettings,
    });
    if (!this.#isConnected) return;
    this._isImportingSettings = false;

    if (error || !data) {
      this._errorMessage =
        error?.message ??
        localizeTerm(
          this,
          "merchelloUpgrade_failedToImportAppSettings",
          "Failed to import appsettings.json store settings.",
        );
      return;
    }

    this._lastImportResult = data;
    this._notify(
      "positive",
      localizeTerm(this, "merchelloUpgrade_storeSettingsSavedHeadline", "Store Settings Saved"),
      data.message,
    );
    await this._loadAudit(true);
  }

  private async _handleEncryptSecrets(): Promise<void> {
    if (this._isEncryptingSecrets) return;
    this._isEncryptingSecrets = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.encryptUpgradeLegacySecrets();
    if (!this.#isConnected) return;
    this._isEncryptingSecrets = false;

    if (error || !data) {
      this._errorMessage =
        error?.message ??
        localizeTerm(
          this,
          "merchelloUpgrade_failedToEncryptSecrets",
          "Failed to encrypt legacy secrets.",
        );
      return;
    }

    this._notify(
      data.warnings.length > 0 ? "warning" : "positive",
      localizeTerm(this, "merchelloUpgrade_secretsEncryptedHeadline", "Secrets Encrypted"),
      localizeTerm(
        this,
        "merchelloUpgrade_secretsEncryptedMessage",
        "Protected %0% legacy secret record(s) with ASP.NET Core Data Protection.",
        String(data.totalEncrypted),
      ),
    );
    await this._loadAudit(true);
  }

  private async _handleUnpaidInvoices(action: "exempt" | "allow-expiration"): Promise<void> {
    if (this._isHandlingUnpaidInvoices) return;
    this._isHandlingUnpaidInvoices = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.handleUpgradeLegacyUnpaidInvoices({ action });
    if (!this.#isConnected) return;
    this._isHandlingUnpaidInvoices = false;

    if (error || !data) {
      this._errorMessage =
        error?.message ??
        localizeTerm(
          this,
          "merchelloUpgrade_failedToUpdateUnpaidInvoices",
          "Failed to update legacy unpaid invoice handling.",
        );
      return;
    }

    this._notify(
      "positive",
      localizeTerm(
        this,
        "merchelloUpgrade_unpaidInvoicePolicyAppliedHeadline",
        "Unpaid Invoice Policy Applied",
      ),
      data.message,
    );
    await this._loadAudit(true);
  }

  private async _handleGenerateDownloadSecret(): Promise<void> {
    if (this._isGeneratingSecret) return;
    this._isGeneratingSecret = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.generateUpgradeDownloadSecret();
    if (!this.#isConnected) return;
    this._isGeneratingSecret = false;

    if (error || !data) {
      this._errorMessage =
        error?.message ??
        localizeTerm(
          this,
          "merchelloUpgrade_failedToGenerateDownloadSecret",
          "Failed to generate DownloadTokenSecret.",
        );
      return;
    }

    this._generatedSecret = data;
  }

  private async _handleSaveWorldPaySecret(): Promise<void> {
    const trimmed = this._worldPaySecret.trim();
    if (this._isSavingWorldPay || !trimmed) return;
    this._isSavingWorldPay = true;
    this._errorMessage = null;

    const { error } = await MerchelloApi.fixUpgradeWorldPayWebhookSecret({
      webhookSecret: trimmed,
    });
    if (!this.#isConnected) return;
    this._isSavingWorldPay = false;

    if (error) {
      this._errorMessage = error.message;
      return;
    }

    this._worldPaySecret = "";
    this._notify(
      "positive",
      localizeTerm(this, "merchelloUpgrade_worldPaySecretSavedHeadline", "WorldPay Secret Saved"),
      localizeTerm(
        this,
        "merchelloUpgrade_worldPaySecretSavedMessage",
        "WorldPay webhookSecret has been encrypted and saved.",
      ),
    );
    await this._loadAudit(true);
  }

  private async _handleProbeSftp(supplierId: string): Promise<void> {
    if (this._probingSupplierId) return;
    this._probingSupplierId = supplierId;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.probeUpgradeSupplierSftpFingerprint({ supplierId });
    if (!this.#isConnected) return;
    this._probingSupplierId = null;

    if (error || !data) {
      this._errorMessage =
        error?.message ??
        localizeTerm(this, "merchelloUpgrade_failedToProbeSftp", "Failed to probe SFTP server host key.");
      return;
    }

    this._sftpProbes = { ...this._sftpProbes, [supplierId]: data };
    this._sftpFingerprints = { ...this._sftpFingerprints, [supplierId]: data.sha256Fingerprint };
    this._notify(
      "default",
      localizeTerm(this, "merchelloUpgrade_hostKeyRetrievedHeadline", "Host Key Retrieved"),
      localizeTerm(
        this,
        "merchelloUpgrade_hostKeyRetrievedMessage",
        "Observed %0% fingerprint for %1%:%2%. Verify with your supplier before pinning.",
        data.keyAlgorithm || "SSH",
        data.host,
        String(data.port),
      ),
    );
  }

  private async _handleSaveSftpFingerprint(supplierId: string): Promise<void> {
    const fingerprint = (this._sftpFingerprints[supplierId] ?? "").trim();
    if (this._savingSupplierId || !fingerprint) return;
    this._savingSupplierId = supplierId;
    this._errorMessage = null;

    const { error } = await MerchelloApi.fixUpgradeSupplierSftpHostFingerprint({
      supplierId,
      hostFingerprint: fingerprint,
    });
    if (!this.#isConnected) return;
    this._savingSupplierId = null;

    if (error) {
      this._errorMessage = error.message;
      return;
    }

    this._notify(
      "positive",
      localizeTerm(this, "merchelloUpgrade_sftpFingerprintPinnedHeadline", "SFTP Fingerprint Pinned"),
      localizeTerm(
        this,
        "merchelloUpgrade_sftpFingerprintPinnedMessage",
        "Supplier Direct SFTP host key fingerprint saved.",
      ),
    );
    await this._loadAudit(true);
  }

  private async _handleDefer(): Promise<void> {
    if (this._isDeferring) return;

    if (this.allowClose) {
      this.dispatchEvent(new CustomEvent("upgrade-closed", { bubbles: true, composed: true }));
      return;
    }

    this._isDeferring = true;
    const { error } = await MerchelloApi.setUpgradeDismissed(true);
    if (!this.#isConnected) return;
    this._isDeferring = false;

    if (error) {
      this._errorMessage = error.message;
      return;
    }

    this.dispatchEvent(new CustomEvent("upgrade-deferred", { bubbles: true, composed: true }));
  }

  private async _handleCompleteUpgrade(): Promise<void> {
    if (this._isCompleting) return;
    this._isCompleting = true;
    this._errorMessage = null;

    const { error } = await MerchelloApi.completeUpgrade();
    if (!this.#isConnected) return;
    this._isCompleting = false;

    if (error) {
      this._errorMessage = error.message;
      return;
    }

    this._notify(
      "positive",
      localizeTerm(this, "merchelloUpgrade_upgradeCompletedHeadline", "Upgrade Completed"),
      localizeTerm(this, "merchelloUpgrade_upgradeCompletedMessage", "Your store is ready on Merchello v2."),
    );
    this.dispatchEvent(new CustomEvent("upgrade-completed", { bubbles: true, composed: true }));
  }

  private _renderSeverityPill(check: UpgradeCheckItemDto) {
    if (check.status === "passed" && check.severity === "passed") {
      return html`<span class="status-pill passed"><uui-icon name="icon-check"></uui-icon> ${localizeTerm(this, "merchelloUpgrade_pillPassed", "Passed")}</span>`;
    }

    if (check.severity === "blocker") {
      return html`<span class="status-pill blocker"><uui-icon name="icon-alert"></uui-icon> ${localizeTerm(this, "merchelloUpgrade_pillBlocker", "Blocker")}</span>`;
    }

    if (check.severity === "warning") {
      return html`<span class="status-pill warning"><uui-icon name="icon-alert"></uui-icon> ${localizeTerm(this, "merchelloUpgrade_pillActionNeeded", "Action Needed")}</span>`;
    }

    return html`<span class="status-pill info">${localizeTerm(this, "merchelloUpgrade_pillInfo", "Info")}</span>`;
  }

  private _renderGenericCheckCard(check: UpgradeCheckItemDto) {
    const isPassed = check.status === "passed" && check.severity === "passed";
    return html`
      <uui-box class="check-box ${isPassed ? "is-passed" : ""}">
        <div slot="headline" class="check-headline">
          <span>${check.title}</span>
          ${this._renderSeverityPill(check)}
        </div>
        ${check.actionTarget || check.docAnchor
          ? html`
              <div slot="header-actions" class="check-header-actions">
                ${check.actionTarget && check.actionLabel
                  ? html`
                      <uui-button
                        look="secondary"
                        compact
                        label=${check.actionLabel}
                        href=${getUpgradeActionHref(check.actionTarget)}>
                        ${check.actionLabel}
                      </uui-button>
                    `
                  : nothing}
                ${check.docAnchor
                  ? html`
                      <uui-button
                        look="default"
                        compact
                        label=${localizeTerm(this, "merchelloUpgrade_upgradeDocsAria", "Upgrade Docs")}
                        href=${getUpgradeDocsUrl(check.docAnchor)}
                        target="_blank">
                        ${localizeTerm(this, "merchelloUpgrade_docsButton", "Docs")}
                      </uui-button>
                    `
                  : nothing}
              </div>
            `
          : nothing}

        <p class="check-description">${check.description}</p>

        ${check.affectedItems.length > 0
          ? html`
              <div class="affected-list">
                ${check.affectedItems.map(
                  (item) => html`
                    <div class="affected-row">
                      <div class="affected-main">
                        <div class="affected-title">
                          <strong>${item.filePath ?? item.name}</strong>
                          ${item.lineNumber
                            ? html`<span class="line-pill">${localizeTerm(this, "merchelloUpgrade_lineNumberPill", "Line %0%", String(item.lineNumber))}</span>`
                            : nothing}
                          ${item.matchedPattern ? html`<code class="pattern-pill">${item.matchedPattern}</code>` : nothing}
                        </div>
                        <div class="affected-detail">${item.detail}</div>
                      </div>
                      ${item.editPath
                        ? html`
                            <uui-button
                              look="secondary"
                              compact
                              label=${localizeTerm(this, "merchelloUpgrade_openNamedAria", "Open %0%", item.name)}
                              href=${item.editPath}>
                              ${localizeTerm(this, "merchelloUpgrade_openButton", "Open")}
                            </uui-button>
                          `
                        : nothing}
                    </div>
                  `,
                )}
              </div>
            `
          : nothing}

        ${!isPassed && check.guidanceSteps.length > 0
          ? html`
              <ol class="guidance-list">
                ${check.guidanceSteps.map((step) => html`<li>${step}</li>`)}
              </ol>
            `
          : nothing}

        ${check.codeSnippet
          ? html`
              <div class="snippet-block">
                <div class="snippet-header">
                  <span>${localizeTerm(this, "merchelloUpgrade_recommendedV2Pattern", "Recommended v2 pattern")}</span>
                  <uui-button
                    look="secondary"
                    compact
                    label=${localizeTerm(this, "merchelloUpgrade_copySnippetAria", "Copy snippet")}
                    @click=${() => void this._copyText(`snippet:${check.key}`, check.codeSnippet!)}>
                    ${this._copiedKey === `snippet:${check.key}`
                      ? localizeTerm(this, "merchelloCommon_copied", "Copied")
                      : localizeTerm(this, "merchelloCommon_copy", "Copy")}
                  </uui-button>
                </div>
                <pre><code>${check.codeSnippet}</code></pre>
              </div>
            `
          : nothing}
      </uui-box>
    `;
  }

  private _renderStep1Permissions() {
    const audit = this._audit!;
    const stepChecks = getChecksForStep(audit.checks, 1);
    const userGroupCheck = stepChecks.find((c) => c.key === "user-groups-access");
    const storeModeCheck = stepChecks.find((c) => c.key === "store-mode-review");
    const nonAdminGroups = audit.userGroups.filter((g) => !g.isAdminGroup);
    const presetLabel = localizeTerm(this, "merchelloUpgrade_permissionPresetLabel", "Permission preset");
    const selectedPresetKeys = PERMISSION_PRESET_LOCALIZATION_KEYS[this._permissionPreset];
    const selectedPresetFallback = getPermissionPresetDescription(this._permissionPreset);

    return html`
      <div class="step-stack">
        <uui-box>
          <div slot="headline" class="check-headline">
            <span>${localizeTerm(this, "merchelloUpgrade_sectionPermissionsHeadline", "Backoffice & SignalR Section Permissions")}</span>
            ${userGroupCheck ? this._renderSeverityPill(userGroupCheck) : nothing}
          </div>
          <p class="check-description">
            ${localizeTerm(this, "merchelloUpgrade_sectionPermissionsDescPart1", "Merchello v2 enforces a dedicated")}
            <code>SectionAccessMerchello</code>
            ${localizeTerm(this, "merchelloUpgrade_sectionPermissionsDescPart2", "policy instead of")}
            <code>SectionAccessContent</code>${localizeTerm(this, "merchelloUpgrade_sectionPermissionsDescPart3", ". The")}
            <strong>${localizeTerm(this, "merchelloUpgrade_sectionPermissionsDescAdminGroup", "Administrators")}</strong>
            ${localizeTerm(
              this,
              "merchelloUpgrade_sectionPermissionsDescPart4",
              "group is granted access automatically, but editors, store managers, and API service groups need explicit Merchello access below.",
            )}
          </p>

          ${nonAdminGroups.length === 0
            ? html`<p class="muted-note">${localizeTerm(
                this,
                "merchelloUpgrade_noNonAdminGroups",
                "No non-Administrator Umbraco user groups were found.",
              )}</p>`
            : html`
                <div class="group-list">
                  ${nonAdminGroups.map((group) => {
                    const isChecked = this._selectedGroupKeys.includes(group.key);
                    return html`
                      <label class="group-row ${group.recommendedForAccess ? "recommended" : ""}">
                        <uui-checkbox
                          aria-label=${localizeTerm(this, "merchelloUpgrade_selectUserGroupAria", "Select user group %0%", group.name)}
                          .checked=${isChecked}
                          ?disabled=${!audit.canManageUserGroups || this._isGrantingGroups}
                          @change=${(e: Event) =>
                            this._toggleGroupSelection(group.key, (e.target as HTMLInputElement).checked)}>
                        </uui-checkbox>
                        <div class="group-info">
                          <div class="group-title">
                            <strong>${group.name}</strong>
                            <code class="alias-pill">${group.alias}</code>
                            ${group.recommendedForAccess
                              ? html`<span class="status-pill warning">${localizeTerm(this, "merchelloUpgrade_needsV2Access", "Needs v2 Access")}</span>`
                              : nothing}
                          </div>
                          <div class="group-meta">
                            ${group.hasContentAccess
                              ? localizeTerm(this, "merchelloUpgrade_hasContentSection", "Has Content section")
                              : localizeTerm(this, "merchelloUpgrade_noContentSection", "No Content section")} ·
                            ${group.hasMerchelloAccess
                              ? group.merchelloPermissionCount === 1
                                ? localizeTerm(
                                    this,
                                    "merchelloUpgrade_hasMerchelloSingular",
                                    "Has Merchello (%0% granular permission)",
                                    String(group.merchelloPermissionCount),
                                  )
                                : localizeTerm(
                                    this,
                                    "merchelloUpgrade_hasMerchelloPlural",
                                    "Has Merchello (%0% granular permissions)",
                                    String(group.merchelloPermissionCount),
                                  )
                              : localizeTerm(this, "merchelloUpgrade_noMerchelloAccess", "No Merchello section access")}
                          </div>
                        </div>
                      </label>
                    `;
                  })}
                </div>

                ${audit.canManageUserGroups
                  ? html`
                      <div class="inline-action-bar">
                        <div class="preset-picker">
                          <uui-label for="upgrade-permission-preset">${presetLabel}</uui-label>
                          <uui-select
                            id="upgrade-permission-preset"
                            label=${presetLabel}
                            .options=${PERMISSION_PRESET_OPTIONS.map((p) => ({
                              name: localizeTerm(
                                this,
                                PERMISSION_PRESET_LOCALIZATION_KEYS[p.value].nameKey,
                                p.name,
                              ),
                              value: p.value,
                              selected: p.value === this._permissionPreset,
                            }))}
                            @change=${(e: Event) => {
                              this._permissionPreset = (e.target as HTMLSelectElement).value as PermissionPreset;
                            }}>
                          </uui-select>
                          <span class="preset-hint">
                            ${selectedPresetKeys
                              ? localizeTerm(this, selectedPresetKeys.descriptionKey, selectedPresetFallback)
                              : selectedPresetFallback}
                          </span>
                        </div>
                        <uui-button
                          look="primary"
                          color="positive"
                          label=${localizeTerm(this, "merchelloUpgrade_grantMerchelloAccessAria", "Grant Merchello Access")}
                          .state=${this._isGrantingGroups ? "waiting" : undefined}
                          ?disabled=${this._isGrantingGroups || this._selectedGroupKeys.length === 0}
                          @click=${this._handleGrantUserGroups}>
                          ${localizeTerm(
                            this,
                            "merchelloUpgrade_grantAccessCount",
                            "Grant Access (%0%)",
                            String(this._selectedGroupKeys.length),
                          )}
                        </uui-button>
                      </div>
                    `
                  : html`
                      <p class="muted-note">
                        ${localizeTerm(
                          this,
                          "merchelloUpgrade_signInAsAdminHint",
                          "Sign in as an Umbraco Administrator to grant Merchello section access directly from this wizard.",
                        )}
                      </p>
                    `}
              `}
        </uui-box>

        ${storeModeCheck ? this._renderGenericCheckCard(storeModeCheck) : nothing}
      </div>
    `;
  }

  private _renderStep2SettingsAndData() {
    const audit = this._audit!;
    const stepChecks = getChecksForStep(audit.checks, 2);
    const appSettingsCheck = stepChecks.find((c) => c.key === "appsettings-migration");
    const secretsCheck = stepChecks.find((c) => c.key === "plaintext-secrets");
    const unpaidCheck = stepChecks.find((c) => c.key === "legacy-unpaid-invoices");
    const sm = audit.settingsMigration;
    const ps = audit.plaintextSecrets;
    const ui = audit.legacyUnpaidInvoices;
    const importToBackofficeLabel = localizeTerm(
      this,
      "merchelloUpgrade_importToBackofficeSettings",
      "Import to Backoffice Settings",
    );

    return html`
      <div class="step-stack">
        <!-- 1. appsettings.json migration -->
        <uui-box class="check-box ${appSettingsCheck?.status === "passed" ? "is-passed" : ""}">
          <div slot="headline" class="check-headline">
            <span>${localizeTerm(this, "merchelloUpgrade_settingsOwnershipHeadline", "Store Settings Ownership (appsettings.json → Backoffice)")}</span>
            ${appSettingsCheck ? this._renderSeverityPill(appSettingsCheck) : nothing}
          </div>
          <div slot="header-actions">
            <uui-button
              look="secondary"
              compact
              label=${localizeTerm(this, "merchelloUpgrade_openStoreSettingsAria", "Open Store Settings")}
              href=${getStoreSettingsHref()}>
              ${localizeTerm(this, "merchello_storeSettings", "Store Settings")}
            </uui-button>
          </div>

          <p class="check-description">
            ${appSettingsCheck?.description ??
            localizeTerm(
              this,
              "merchelloUpgrade_settingsOwnershipFallbackDesc",
              "Merchant store settings now live in Backoffice (Merchello > Settings).",
            )}
          </p>

          ${sm.lingeringAppSettingsKeys.length > 0
            ? html`
                <div class="key-grid">
                  ${sm.lingeringAppSettingsKeys.map(
                    (key) => html`
                      <div class="key-row">
                        <code>${key}</code>
                        <span>${sm.previewValues[key] ?? localizeTerm(this, "merchelloUpgrade_configuredFallback", "Configured")}</span>
                      </div>
                    `,
                  )}
                </div>

                ${this._canWriteSettings
                  ? html`
                      <div class="inline-action-bar">
                        ${sm.hasPersistedStoreRow
                          ? html`
                              <uui-checkbox
                                label=${localizeTerm(
                                  this,
                                  "merchelloUpgrade_overwriteExistingSettingsAria",
                                  "Overwrite existing Backoffice settings with these appsettings.json values",
                                )}
                                .checked=${this._overwriteSettings}
                                @change=${(e: Event) => {
                                  this._overwriteSettings = (e.target as HTMLInputElement).checked;
                                }}>
                                ${localizeTerm(
                                  this,
                                  "merchelloUpgrade_overwriteExistingSettingsLabel",
                                  "Overwrite existing Backoffice settings",
                                )}
                              </uui-checkbox>
                            `
                          : nothing}
                        <div class="action-buttons">
                          ${!sm.hasPersistedStoreRow || this._overwriteSettings
                            ? html`
                                <uui-button
                                  look="primary"
                                  color="positive"
                                  label=${importToBackofficeLabel}
                                  .state=${this._isImportingSettings ? "waiting" : undefined}
                                  ?disabled=${this._isImportingSettings}
                                  @click=${this._handleImportAppSettings}>
                                  ${importToBackofficeLabel}
                                </uui-button>
                              `
                            : nothing}
                          <uui-button
                            look="secondary"
                            label=${localizeTerm(this, "merchelloUpgrade_copyKeysToRemoveAria", "Copy keys to remove")}
                            @click=${() =>
                              void this._copyText("appsettings-keys", sm.lingeringAppSettingsKeys.join("\n"))}>
                            ${this._copiedKey === "appsettings-keys"
                              ? localizeTerm(this, "merchelloUpgrade_copiedKeys", "Copied Keys")
                              : localizeTerm(this, "merchelloUpgrade_copyRemovableKeys", "Copy Removable Keys")}
                          </uui-button>
                        </div>
                      </div>
                    `
                  : nothing}
              `
            : nothing}

          ${this._lastImportResult?.importedToDatabase
            ? html`
                <div class="success-callout">
                  <uui-icon name="icon-check"></uui-icon>
                  <span>${this._lastImportResult.message}</span>
                </div>
              `
            : nothing}
        </uui-box>

        <!-- 2. Legacy plaintext secrets -->
        <uui-box class="check-box ${secretsCheck?.status === "passed" ? "is-passed" : ""}">
          <div slot="headline" class="check-headline">
            <span>${localizeTerm(this, "merchelloUpgrade_encryptSecretsHeadline", "Encrypt Legacy v1 Plaintext Secrets")}</span>
            ${secretsCheck ? this._renderSeverityPill(secretsCheck) : nothing}
          </div>
          <p class="check-description">${secretsCheck?.description}</p>

          ${ps.totalPlaintextCount > 0
            ? html`
                <div class="mini-stat-row">
                  <div class="mini-stat">
                    <strong>${formatNumber(ps.providerConfigCount)}</strong>
                    <span>${localizeTerm(this, "merchelloUpgrade_statProviderConfigs", "Provider Configs")}</span>
                  </div>
                  <div class="mini-stat">
                    <strong>${formatNumber(ps.webhookSubscriptionCount)}</strong>
                    <span>${localizeTerm(this, "merchello_webhooks", "Webhooks")}</span>
                  </div>
                  <div class="mini-stat">
                    <strong>${formatNumber(ps.supplierProfileCount)}</strong>
                    <span>${localizeTerm(this, "merchelloUpgrade_statSupplierFtpSftp", "Supplier FTP/SFTP")}</span>
                  </div>
                  <div class="mini-stat">
                    <strong>${formatNumber(ps.signingKeyCount)}</strong>
                    <span>${localizeTerm(this, "merchelloUpgrade_statUcpSigningKeys", "UCP Signing Keys")}</span>
                  </div>
                </div>

                ${this._canManageProviders
                  ? html`
                      <div class="inline-action-bar">
                        <span class="muted-note">
                          ${localizeTerm(
                            this,
                            "merchelloUpgrade_encryptInPlaceHintPrefix",
                            "Values are encrypted in-place using ASP.NET Core Data Protection (",
                          )}<code>dp::v1::</code>${localizeTerm(
                            this,
                            "merchelloUpgrade_encryptInPlaceHintSuffix",
                            ") without changing credentials.",
                          )}
                        </span>
                        <uui-button
                          look="primary"
                          color="positive"
                          label=${localizeTerm(this, "merchelloUpgrade_encryptAllSecretsAria", "Encrypt All Secrets Now")}
                          .state=${this._isEncryptingSecrets ? "waiting" : undefined}
                          ?disabled=${this._isEncryptingSecrets || !ps.dataProtectionAvailable}
                          @click=${this._handleEncryptSecrets}>
                          ${localizeTerm(
                            this,
                            "merchelloUpgrade_encryptCountSecretsNow",
                            "Encrypt %0% Secret(s) Now",
                            formatNumber(ps.totalPlaintextCount),
                          )}
                        </uui-button>
                      </div>
                    `
                  : html`
                      <p class="muted-note">
                        ${localizeTerm(this, "merchelloUpgrade_requiresProvidersManagePrefix", "Requires the")}
                        <code>Merchello.Providers.Manage</code>
                        ${localizeTerm(
                          this,
                          "merchelloUpgrade_requiresProvidersManageSuffix",
                          "permission to re-encrypt provider secrets.",
                        )}
                      </p>
                    `}
              `
            : nothing}
        </uui-box>

        <!-- 3. Legacy unpaid checkout invoices -->
        <uui-box class="check-box ${unpaidCheck?.status === "passed" ? "is-passed" : ""}">
          <div slot="headline" class="check-headline">
            <span>${localizeTerm(this, "merchelloUpgrade_legacyUnpaidHeadline", "Legacy Unpaid Checkout Invoices")}</span>
            ${unpaidCheck ? this._renderSeverityPill(unpaidCheck) : nothing}
          </div>
          <p class="check-description">${unpaidCheck?.description}</p>

          ${ui.count > 0 || ui.isJobPaused
            ? html`
                ${ui.count > 0
                  ? html`
                      <div class="mini-stat-row">
                        <div class="mini-stat">
                          <strong>${formatNumber(ui.count)}</strong>
                          <span>${localizeTerm(this, "merchelloUpgrade_statUnpaidCheckoutInvoices", "Unpaid Checkout Invoices")}</span>
                        </div>
                        <div class="mini-stat">
                          <strong>${formatCurrency(ui.totalAmount, ui.currencyCode, ui.currencySymbol)}</strong>
                          <span>${localizeTerm(this, "merchelloUpgrade_statCombinedValue", "Combined Value")}</span>
                        </div>
                        <div class="mini-stat">
                          <strong>${ui.oldestDateUtc ? new Date(ui.oldestDateUtc).toLocaleDateString() : "—"}</strong>
                          <span>${localizeTerm(this, "merchelloUpgrade_statOldestCreated", "Oldest Created")}</span>
                        </div>
                        <div class="mini-stat">
                          <strong>${ui.isJobPaused
                            ? localizeTerm(this, "merchelloStatus_paused", "Paused")
                            : localizeTerm(this, "merchelloUpgrade_hoursShort", "%0%h", String(ui.configuredExpirationHours))}</strong>
                          <span>${localizeTerm(this, "merchelloUpgrade_statExpirationJob", "Expiration Job")}</span>
                        </div>
                      </div>
                      ${ui.sampleInvoiceNumbers.length > 0
                        ? html`
                            <p class="muted-note">
                              ${ui.count > ui.sampleInvoiceNumbers.length
                                ? localizeTerm(
                                    this,
                                    "merchelloUpgrade_examplesMore",
                                    "Examples: %0% (+%1% more)",
                                    ui.sampleInvoiceNumbers.join(", "),
                                    String(ui.count - ui.sampleInvoiceNumbers.length),
                                  )
                                : localizeTerm(
                                    this,
                                    "merchelloUpgrade_examplesList",
                                    "Examples: %0%",
                                    ui.sampleInvoiceNumbers.join(", "),
                                  )}
                            </p>
                          `
                        : nothing}
                    `
                  : nothing}

                ${this._canWriteSettings
                  ? html`
                      <div class="inline-action-bar">
                        <uui-button
                          look="primary"
                          color="positive"
                          label=${localizeTerm(
                            this,
                            "merchelloUpgrade_protectInvoicesAria",
                            "Protect Legacy Invoices and Resume Job",
                          )}
                          .state=${this._isHandlingUnpaidInvoices ? "waiting" : undefined}
                          ?disabled=${this._isHandlingUnpaidInvoices}
                          @click=${() => void this._handleUnpaidInvoices("exempt")}>
                          ${ui.count > 0
                            ? localizeTerm(
                                this,
                                "merchelloUpgrade_protectInvoicesButton",
                                "Protect Legacy Invoices & Resume Job",
                              )
                            : localizeTerm(this, "merchelloUpgrade_resumeExpirationJob", "Resume Expiration Job")}
                        </uui-button>
                        ${ui.count > 0
                          ? html`
                              <uui-button
                                look="secondary"
                                label=${localizeTerm(
                                  this,
                                  "merchelloUpgrade_allowAutoExpirationAria",
                                  "Allow Auto-Expiration and Resume Job",
                                )}
                                ?disabled=${this._isHandlingUnpaidInvoices}
                                @click=${() => void this._handleUnpaidInvoices("allow-expiration")}>
                                ${localizeTerm(
                                  this,
                                  "merchelloUpgrade_allowAutoExpirationButton",
                                  "Allow Auto-Expiration & Resume",
                                )}
                              </uui-button>
                            `
                          : nothing}
                      </div>
                    `
                  : nothing}
              `
            : nothing}
        </uui-box>
      </div>
    `;
  }

  private _renderStep3SecurityAndProviders() {
    const audit = this._audit!;
    const stepChecks = getChecksForStep(audit.checks, 3);
    const downloadCheck = stepChecks.find((c) => c.key === "download-token-secret");
    const worldPayCheck = stepChecks.find((c) => c.key === "worldpay-webhook-secret");
    const sftpCheck = stepChecks.find((c) => c.key === "supplier-sftp-fingerprint");
    const remainingChecks = stepChecks.filter(
      (c) =>
        c.key !== "download-token-secret" &&
        c.key !== "worldpay-webhook-secret" &&
        c.key !== "supplier-sftp-fingerprint",
    );

    return html`
      <div class="step-stack">
        <!-- Digital Download Secret -->
        ${downloadCheck
          ? html`
              <uui-box class="check-box ${downloadCheck.status === "passed" ? "is-passed" : ""}">
                <div slot="headline" class="check-headline">
                  <span>${downloadCheck.title}</span>
                  ${this._renderSeverityPill(downloadCheck)}
                </div>
                <p class="check-description">${downloadCheck.description}</p>

                ${downloadCheck.status !== "passed" && this._canWriteSettings
                  ? html`
                      <div class="inline-action-bar">
                        <uui-button
                          look="primary"
                          color="positive"
                          label=${localizeTerm(this, "merchelloUpgrade_generateSecretAria", "Generate Secure 64-Character Secret")}
                          .state=${this._isGeneratingSecret ? "waiting" : undefined}
                          ?disabled=${this._isGeneratingSecret}
                          @click=${this._handleGenerateDownloadSecret}>
                          ${localizeTerm(this, "merchelloUpgrade_generateSecretButton", "Generate Secure 64-Char Secret")}
                        </uui-button>
                      </div>

                      ${this._generatedSecret
                        ? html`
                            <div class="snippet-block">
                              <div class="snippet-header">
                                <span>${localizeTerm(this, "merchelloUpgrade_envVarHeaderPrefix", "Environment Variable (")}<code>${this._generatedSecret.environmentVariableName}</code>)</span>
                                <uui-button
                                  look="secondary"
                                  compact
                                  label=${localizeTerm(this, "merchelloUpgrade_copySecretValueAria", "Copy secret value")}
                                  @click=${() => void this._copyText("dl-secret", this._generatedSecret!.secret)}>
                                  ${this._copiedKey === "dl-secret"
                                    ? localizeTerm(this, "merchelloCommon_copied", "Copied")
                                    : localizeTerm(this, "merchelloUpgrade_copySecretButton", "Copy Secret")}
                                </uui-button>
                              </div>
                              <pre><code>${this._generatedSecret.secret}</code></pre>
                              <div class="snippet-header">
                                <span>${localizeTerm(this, "merchelloUpgrade_localDevUserSecrets", "Local Development (dotnet user-secrets)")}</span>
                                <uui-button
                                  look="secondary"
                                  compact
                                  label=${localizeTerm(this, "merchelloUpgrade_copyUserSecretsAria", "Copy user-secrets command")}
                                  @click=${() =>
                                    void this._copyText("dl-user-secrets", this._generatedSecret!.userSecretsCommand)}>
                                  ${this._copiedKey === "dl-user-secrets"
                                    ? localizeTerm(this, "merchelloCommon_copied", "Copied")
                                    : localizeTerm(this, "merchelloUpgrade_copyCommandButton", "Copy Command")}
                                </uui-button>
                              </div>
                              <pre><code>${this._generatedSecret.userSecretsCommand}</code></pre>
                            </div>
                          `
                        : nothing}
                    `
                  : nothing}
              </uui-box>
            `
          : nothing}

        <!-- WorldPay inline fix -->
        ${worldPayCheck
          ? html`
              <uui-box class="check-box ${worldPayCheck.status === "passed" ? "is-passed" : ""}">
                <div slot="headline" class="check-headline">
                  <span>${worldPayCheck.title}</span>
                  ${this._renderSeverityPill(worldPayCheck)}
                </div>
                <p class="check-description">${worldPayCheck.description}</p>

                ${audit.providerFixes.worldPayMissingWebhookSecret && this._canManageProviders
                  ? html`
                      <div class="inline-form-row">
                        <uui-input
                          type="password"
                          label=${localizeTerm(this, "merchelloUpgrade_worldPaySecretAria", "WorldPay webhook secret")}
                          placeholder=${localizeTerm(this, "merchelloUpgrade_worldPaySecretPlaceholder", "Paste WorldPay webhookSecret...")}
                          .value=${this._worldPaySecret}
                          @input=${(e: Event) => {
                            this._worldPaySecret = (e.target as HTMLInputElement).value;
                          }}>
                        </uui-input>
                        <uui-button
                          look="primary"
                          color="positive"
                          label=${localizeTerm(this, "merchelloUpgrade_saveWorldPaySecretAria", "Save WorldPay Secret")}
                          .state=${this._isSavingWorldPay ? "waiting" : undefined}
                          ?disabled=${this._isSavingWorldPay || !this._worldPaySecret.trim()}
                          @click=${this._handleSaveWorldPaySecret}>
                          ${localizeTerm(this, "merchelloUpgrade_saveSecretButton", "Save Secret")}
                        </uui-button>
                      </div>
                    `
                  : nothing}
              </uui-box>
            `
          : nothing}

        <!-- Supplier Direct SFTP Fingerprints inline probe & pin -->
        ${sftpCheck
          ? html`
              <uui-box class="check-box ${sftpCheck.status === "passed" ? "is-passed" : ""}">
                <div slot="headline" class="check-headline">
                  <span>${sftpCheck.title}</span>
                  ${this._renderSeverityPill(sftpCheck)}
                </div>
                <p class="check-description">${sftpCheck.description}</p>

                ${audit.providerFixes.sftpSuppliersMissingFingerprint.length > 0
                  ? html`
                      <div class="sftp-list">
                        ${audit.providerFixes.sftpSuppliersMissingFingerprint.map((supplier) => {
                          const probe = this._sftpProbes[supplier.supplierId];
                          const fpValue = this._sftpFingerprints[supplier.supplierId] ?? "";
                          const isProbing = this._probingSupplierId === supplier.supplierId;
                          const isSaving = this._savingSupplierId === supplier.supplierId;

                          return html`
                            <div class="sftp-card">
                              <div class="sftp-card-header">
                                <div>
                                  <strong>${supplier.supplierName}</strong>
                                  <span class="muted-note"> · <code>${supplier.host}:${supplier.port}</code></span>
                                </div>
                                ${this._canManageProviders
                                  ? html`
                                      <uui-button
                                        look="secondary"
                                        compact
                                        label=${localizeTerm(
                                          this,
                                          "merchelloUpgrade_fetchSftpAria",
                                          "Fetch SFTP fingerprint for %0%",
                                          supplier.supplierName,
                                        )}
                                        .state=${isProbing ? "waiting" : undefined}
                                        ?disabled=${Boolean(this._probingSupplierId)}
                                        @click=${() => void this._handleProbeSftp(supplier.supplierId)}>
                                        ${isProbing
                                          ? localizeTerm(this, "merchelloUpgrade_probingLabel", "Probing...")
                                          : localizeTerm(this, "merchelloUpgrade_fetchFingerprintButton", "Fetch Fingerprint")}
                                      </uui-button>
                                    `
                                  : nothing}
                              </div>

                              ${probe
                                ? html`
                                    <div class="probe-result">
                                      <div><strong>${localizeTerm(this, "merchelloUpgrade_observedSha256Label", "Observed SHA-256:")}</strong> <code>${probe.sha256Fingerprint}</code></div>
                                      <div><strong>MD5:</strong> <code>${probe.md5Fingerprint}</code> (${probe.keyAlgorithm})</div>
                                    </div>
                                  `
                                : nothing}

                              ${this._canManageProviders
                                ? html`
                                    <div class="inline-form-row">
                                      <uui-input
                                        label=${localizeTerm(
                                          this,
                                          "merchelloUpgrade_hostFingerprintAria",
                                          "Host fingerprint for %0%",
                                          supplier.supplierName,
                                        )}
                                        placeholder=${localizeTerm(
                                          this,
                                          "merchelloUpgrade_hostFingerprintPlaceholder",
                                          "SHA256:... or MD5:aa:bb:...",
                                        )}
                                        .value=${fpValue}
                                        @input=${(e: Event) => {
                                          this._sftpFingerprints = {
                                            ...this._sftpFingerprints,
                                            [supplier.supplierId]: (e.target as HTMLInputElement).value,
                                          };
                                        }}>
                                      </uui-input>
                                      <uui-button
                                        look="primary"
                                        color="positive"
                                        label=${localizeTerm(
                                          this,
                                          "merchelloUpgrade_pinFingerprintAria",
                                          "Pin fingerprint for %0%",
                                          supplier.supplierName,
                                        )}
                                        .state=${isSaving ? "waiting" : undefined}
                                        ?disabled=${Boolean(this._savingSupplierId) || !fpValue.trim()}
                                        @click=${() => void this._handleSaveSftpFingerprint(supplier.supplierId)}>
                                        ${localizeTerm(this, "merchelloUpgrade_pinFingerprintButton", "Pin Fingerprint")}
                                      </uui-button>
                                    </div>
                                  `
                                : nothing}
                            </div>
                          `;
                        })}
                      </div>
                    `
                  : nothing}
              </uui-box>
            `
          : nothing}

        ${remainingChecks.map((check) => this._renderGenericCheckCard(check))}
      </div>
    `;
  }

  private _renderStep4ViewsAndFinish() {
    const audit = this._audit!;
    const stepChecks = getChecksForStep(audit.checks, 4);
    const cliCommand = ".\\scripts\\upgrade-v1-to-v2.ps1 -Path .";

    return html`
      <div class="step-stack">
        ${stepChecks.map((check) => this._renderGenericCheckCard(check))}

        <uui-box headline=${localizeTerm(this, "merchelloUpgrade_preflightHeadline", "Pre-Flight Source Code & C# API Check (Optional)")}>
          <p class="check-description">
            ${localizeTerm(
              this,
              "merchelloUpgrade_preflightDescPrefix",
              "If your solution contains custom C# providers, mocks, or Razor checkout overrides, you can also run Merchello's local pre-flight scanner against your repository to inspect",
            )}
            <code>.csproj</code>
            ${localizeTerm(
              this,
              "merchelloUpgrade_preflightDescSuffix",
              "dependencies, C# API signature changes, and checkout templates before deploying:",
            )}
          </p>
          <div class="snippet-block">
            <div class="snippet-header">
              <span>${localizeTerm(this, "merchelloUpgrade_preflightScannerTitle", "PowerShell Pre-Flight Upgrade Scanner")}</span>
              <uui-button
                look="secondary"
                compact
                label=${localizeTerm(this, "merchelloUpgrade_copyPreflightAria", "Copy pre-flight command")}
                @click=${() => void this._copyText("cli-cmd", cliCommand)}>
                ${this._copiedKey === "cli-cmd"
                  ? localizeTerm(this, "merchelloCommon_copied", "Copied")
                  : localizeTerm(this, "merchelloCommon_copy", "Copy")}
              </uui-button>
            </div>
            <pre><code>${cliCommand}</code></pre>
          </div>
        </uui-box>

        <uui-box headline=${localizeTerm(this, "merchelloUpgrade_readyToFinishHeadline", "Ready to Finish Upgrading?")}>
          ${audit.status.blockerCount > 0
            ? html`
                <div class="warning-callout">
                  <uui-icon name="icon-alert"></uui-icon>
                  <div>
                    <strong>${localizeTerm(
                      this,
                      "merchelloUpgrade_blockersRemainTitle",
                      "%0% blocker(s) remain unresolved.",
                      String(audit.status.blockerCount),
                    )}</strong>
                    ${localizeTerm(this, "merchelloUpgrade_blockersRemainBodyPart1", "You can resolve them above and click")}
                    <em>${localizeTerm(this, "merchelloUpgrade_rerunAudit", "Re-run Audit")}</em>${localizeTerm(
                      this,
                      "merchelloUpgrade_blockersRemainBodyPart2",
                      ", or complete the wizard now and revisit anytime from",
                    )}
                    <strong>${localizeTerm(this, "merchello_overview", "Overview")}</strong>
                    ${localizeTerm(this, "merchelloUpgrade_blockersRemainBodyOr", "or")}
                    <strong>${localizeTerm(this, "merchello_healthChecks", "Health Checks")}</strong>.
                  </div>
                </div>
              `
            : html`
                <div class="success-callout">
                  <uui-icon name="icon-check"></uui-icon>
                  <span>
                    ${localizeTerm(this, "merchelloUpgrade_zeroBlockersPart1", "Zero blockers remain! Clicking")}
                    <strong>${localizeTerm(this, "merchelloUpgrade_completeUpgrade", "Complete Upgrade")}</strong>
                    ${localizeTerm(
                      this,
                      "merchelloUpgrade_zeroBlockersPart2",
                      "will mark your v1 → v2 review complete and resume any paused upgrade guards.",
                    )}
                  </span>
                </div>
              `}
        </uui-box>
      </div>
    `;
  }

  private _renderStepper() {
    const checks = this._audit?.checks ?? [];

    return html`
      <nav class="stepper" aria-label=${localizeTerm(this, "merchelloUpgrade_upgradeStepsNavAria", "Upgrade steps")}>
        ${UPGRADE_WIZARD_STEPS.map((meta) => {
          const summary = getStepIssueSummary(checks, meta.step);
          const isCurrent = this._step === meta.step;
          const stepKeys = UPGRADE_STEP_LOCALIZATION_KEYS[meta.step];

          return html`
            <button
              type="button"
              class="step-item ${isCurrent ? "active" : ""} ${summary.allPassed ? "done" : ""}"
              aria-current=${isCurrent ? "step" : "false"}
              @click=${() => {
                this._step = meta.step;
              }}>
              <span class="step-badge ${summary.allPassed ? "passed" : summary.blockerCount > 0 ? "blocker" : summary.warningCount > 0 ? "warning" : ""}">
                ${summary.allPassed ? html`<uui-icon name="icon-check"></uui-icon>` : meta.step}
              </span>
              <span class="step-copy">
                <span class="step-title">${localizeTerm(this, stepKeys.titleKey, meta.title)}</span>
                <span class="step-meta">
                  ${summary.blockerCount > 0
                    ? summary.blockerCount === 1
                      ? localizeTerm(this, "merchelloUpgrade_blockerCountSingular", "%0% blocker", String(summary.blockerCount))
                      : localizeTerm(this, "merchelloUpgrade_blockerCountPlural", "%0% blockers", String(summary.blockerCount))
                    : summary.warningCount > 0
                      ? summary.warningCount === 1
                        ? localizeTerm(this, "merchelloUpgrade_warningCountSingular", "%0% warning", String(summary.warningCount))
                        : localizeTerm(this, "merchelloUpgrade_warningCountPlural", "%0% warnings", String(summary.warningCount))
                      : localizeTerm(this, "merchelloUpgrade_allChecksPassed", "All checks passed")}
                </span>
              </span>
            </button>
          `;
        })}
      </nav>
    `;
  }

  private _renderCurrentStep() {
    switch (this._step) {
      case 1:
        return this._renderStep1Permissions();
      case 2:
        return this._renderStep2SettingsAndData();
      case 3:
        return this._renderStep3SecurityAndProviders();
      case 4:
        return this._renderStep4ViewsAndFinish();
    }
  }

  override render() {
    if (this._isLoading) {
      return html`
        <umb-body-layout header-fit-height main-no-padding>
          <div class="wizard-shell">
            <div class="loading-center">
              <uui-loader></uui-loader>
              <p>${localizeTerm(this, "merchelloUpgrade_auditingMessage", "Auditing your store for v1 → v2 breaking changes...")}</p>
            </div>
          </div>
        </umb-body-layout>
      `;
    }

    const audit = this._audit;
    if (!audit) {
      const retryAuditLabel = localizeTerm(this, "merchelloUpgrade_retryAudit", "Retry Audit");
      return html`
        <umb-body-layout header-fit-height main-no-padding>
          <div class="wizard-shell">
            <div class="error-banner" role="alert">
              <uui-icon name="icon-alert"></uui-icon>
              <span>${this._errorMessage ?? localizeTerm(this, "merchelloUpgrade_unableToLoadAudit", "Unable to load upgrade audit.")}</span>
            </div>
            <div>
              <uui-button look="primary" label=${retryAuditLabel} @click=${() => void this._loadAudit(false)}>
                ${retryAuditLabel}
              </uui-button>
            </div>
          </div>
        </umb-body-layout>
      `;
    }

    const readinessPercent = calculateReadinessPercent(audit.status);
    const rerunAuditLabel = localizeTerm(this, "merchelloUpgrade_rerunAudit", "Re-run Audit");
    const deferLabel = this.allowClose
      ? localizeTerm(this, "merchelloUpgrade_backToDashboard", "Back to Dashboard")
      : localizeTerm(this, "merchelloUpgrade_remindMeLater", "Remind me later");
    const continueLabel = localizeTerm(this, "merchelloCommon_continue", "Continue");
    const completeUpgradeLabel = localizeTerm(this, "merchelloUpgrade_completeUpgrade", "Complete Upgrade");

    return html`
      <umb-body-layout header-fit-height main-no-padding>
        <div class="wizard-shell">
          <div class="wizard-header">
            <div class="wizard-brand">
              <div class="brand-icon">
                <umb-icon name="icon-wrench"></umb-icon>
              </div>
              <div>
                <div class="title-row">
                  <h1>${localizeTerm(this, "merchelloUpgrade_assistantTitle", "Merchello Upgrade Assistant")}</h1>
                  <uui-tag color="positive" look="secondary">
                    ${audit.status.sourceVersionLabel ?? "v1.x"} → v${audit.merchelloVersion}
                  </uui-tag>
                  <uui-tag look="outline">${localizeTerm(this, "merchelloUpgrade_umbracoVersionTag", "Umbraco %0%", audit.umbracoVersion)}</uui-tag>
                </div>
                <p>
                  ${localizeTerm(
                    this,
                    "merchelloUpgrade_assistantSubtitle",
                    "Your database migrations ran automatically. Walk through these site-specific checks to fix permissions, settings, secrets, and breaking changes safely.",
                  )}
                </p>
              </div>
            </div>
            <div class="header-actions">
              <uui-button
                look="secondary"
                label=${rerunAuditLabel}
                .state=${this._isRefreshing ? "waiting" : undefined}
                ?disabled=${this._isRefreshing}
                @click=${() => void this._loadAudit(true)}>
                ${rerunAuditLabel}
              </uui-button>
              <uui-button
                look="default"
                label=${deferLabel}
                ?disabled=${this._isDeferring || this._isCompleting}
                @click=${this._handleDefer}>
                ${deferLabel}
              </uui-button>
            </div>
          </div>

          <!-- Scoreboard strip -->
          <div class="scoreboard">
            <div class="score-progress">
              <div class="score-progress-top">
                <strong>${localizeTerm(this, "merchelloUpgrade_upgradeReadiness", "Upgrade Readiness")}</strong>
                <span>${localizeTerm(
                  this,
                  "merchelloUpgrade_checksPassedSummary",
                  "%0% of %1% checks passed (%2%%)",
                  String(audit.status.passedCount),
                  String(audit.status.totalChecks),
                  String(readinessPercent),
                )}</span>
              </div>
              <div class="progress-track" role="progressbar" aria-valuenow=${readinessPercent} aria-valuemin="0" aria-valuemax="100">
                <div class="progress-fill" style="width: ${readinessPercent}%"></div>
              </div>
            </div>
            <div class="score-metrics">
              <div class="score-chip ${audit.status.blockerCount > 0 ? "blocker" : "passed"}">
                <strong>${formatNumber(audit.status.blockerCount)}</strong>
                <span>${localizeTerm(this, "merchelloUpgrade_metricBlockers", "Blockers")}</span>
              </div>
              <div class="score-chip ${audit.status.warningCount > 0 ? "warning" : "passed"}">
                <strong>${formatNumber(audit.status.warningCount)}</strong>
                <span>${localizeTerm(this, "merchelloUpgrade_metricWarnings", "Warnings")}</span>
              </div>
              <div class="score-chip info">
                <strong>${formatNumber(audit.status.autoFixableCount)}</strong>
                <span>${localizeTerm(this, "merchelloUpgrade_metricOneClickFixes", "1-Click Fixes")}</span>
              </div>
            </div>
          </div>

          ${audit.status.legacyUnpaidInvoiceExpirationPaused
            ? html`
                <div class="pause-callout" role="status">
                  <uui-icon name="icon-lock"></uui-icon>
                  <span>
                    ${audit.status.isUpgradeStateUnreadable
                      ? html`
                          <strong>${localizeTerm(this, "merchelloUpgrade_statusUnreadableTitle", "Upgrade Status Cannot Be Read:")}</strong>
                          ${localizeTerm(
                            this,
                            "merchelloUpgrade_statusUnreadableMessage",
                            "Merchello could not read from the database whether this site was upgraded from v1. As a precaution, unpaid checkout invoices do not expire automatically for now. Nothing was changed or cancelled. Check the database, restart the site, and look at the log if this message stays.",
                          )}
                        `
                      : html`
                          <strong>${localizeTerm(this, "merchelloUpgrade_safetyGuardActive", "Safety Guard Active:")}</strong>
                          ${localizeTerm(
                            this,
                            "merchelloUpgrade_safetyGuardMessage",
                            "Automatic unpaid checkout invoice expiration is paused so pre-upgrade v1 invoices cannot be cancelled before you review Step 2.",
                          )}
                        `}
                  </span>
                </div>
              `
            : nothing}

          ${this._renderStepper()}

          ${this._errorMessage
            ? html`
                <div class="error-banner" role="alert">
                  <uui-icon name="icon-alert"></uui-icon>
                  <span>${this._errorMessage}</span>
                </div>
              `
            : nothing}

          <div class="wizard-body">
            ${this._renderCurrentStep()}
          </div>

          <div class="wizard-footer">
            <div>
              ${this._step > 1
                ? html`
                    <uui-button
                      look="secondary"
                      label=${localizeTerm(this, "merchelloUpgrade_previousStepAria", "Previous Step")}
                      @click=${() => {
                        this._step = (this._step - 1) as UpgradeWizardStep;
                      }}>
                      ${localizeTerm(this, "merchelloCommon_back", "Back")}
                    </uui-button>
                  `
                : nothing}
            </div>
            <div class="footer-right">
              ${this._step < 4
                ? html`
                    <uui-button
                      look="primary"
                      label=${continueLabel}
                      @click=${() => {
                        this._step = (this._step + 1) as UpgradeWizardStep;
                      }}>
                      ${continueLabel}
                    </uui-button>
                  `
                : html`
                    <uui-button
                      look="primary"
                      color="positive"
                      label=${completeUpgradeLabel}
                      .state=${this._isCompleting ? "waiting" : undefined}
                      ?disabled=${this._isCompleting || !this._canWriteSettings}
                      @click=${this._handleCompleteUpgrade}>
                      ${this._isCompleting
                        ? localizeTerm(this, "merchelloUpgrade_completingUpgrade", "Completing...")
                        : completeUpgradeLabel}
                    </uui-button>
                  `}
            </div>
          </div>
        </div>
      </umb-body-layout>
    `;
  }

  static override readonly styles = css`
    :host {
      display: block;
      height: 100%;
    }

    .wizard-shell {
      max-width: 1040px;
      margin: 0 auto;
      padding: var(--uui-size-layout-1);
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-5);
      box-sizing: border-box;
    }

    .loading-center {
      display: flex;
      flex-direction: column;
      align-items: center;
      justify-content: center;
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-layout-3);
      color: var(--uui-color-text-alt);
    }

    .wizard-header {
      display: flex;
      align-items: flex-start;
      justify-content: space-between;
      gap: var(--uui-size-space-4);
      flex-wrap: wrap;
    }

    .wizard-brand {
      display: flex;
      align-items: flex-start;
      gap: var(--uui-size-space-4);
      flex: 1 1 480px;
    }

    .brand-icon {
      width: 48px;
      height: 48px;
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-selected);
      color: var(--uui-color-selected-contrast);
      display: flex;
      align-items: center;
      justify-content: center;
      font-size: 1.4rem;
      flex-shrink: 0;
    }

    .title-row {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      flex-wrap: wrap;
      margin-bottom: var(--uui-size-space-1);
    }

    .wizard-brand h1 {
      margin: 0;
      font-size: var(--uui-type-h3-size);
      color: var(--uui-color-text);
    }

    .wizard-brand p {
      margin: 0;
      color: var(--uui-color-text-alt);
    }

    .header-actions {
      display: flex;
      gap: var(--uui-size-space-2);
      flex-wrap: wrap;
    }

    .scoreboard {
      display: grid;
      grid-template-columns: 1fr auto;
      gap: var(--uui-size-space-5);
      align-items: center;
      padding: var(--uui-size-space-4);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface);
    }

    .score-progress {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-2);
    }

    .score-progress-top {
      display: flex;
      justify-content: space-between;
      align-items: center;
      gap: var(--uui-size-space-2);
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text-alt);
    }

    .score-progress-top strong {
      color: var(--uui-color-text);
      font-size: var(--uui-type-default-size);
    }

    .progress-track {
      height: 8px;
      border-radius: 999px;
      background: var(--uui-color-surface-alt);
      overflow: hidden;
    }

    .progress-fill {
      height: 100%;
      border-radius: 999px;
      background: var(--uui-color-positive);
      transition: width 220ms ease;
    }

    .score-metrics {
      display: flex;
      gap: var(--uui-size-space-3);
      flex-wrap: wrap;
    }

    .score-chip {
      min-width: 84px;
      padding: var(--uui-size-space-2) var(--uui-size-space-3);
      border-radius: var(--uui-border-radius);
      border: 1px solid var(--uui-color-border);
      background: var(--uui-color-surface-alt);
      display: flex;
      flex-direction: column;
      align-items: center;
    }

    .score-chip strong {
      font-size: 1.25rem;
      line-height: 1.2;
      color: var(--uui-color-text);
    }

    .score-chip span {
      font-size: 0.75rem;
      color: var(--uui-color-text-alt);
    }

    .score-chip.blocker {
      border-color: var(--uui-color-danger);
    }

    .score-chip.blocker strong {
      color: var(--uui-color-danger);
    }

    .score-chip.warning {
      border-color: var(--merchello-color-warning-status-background, #8a6500);
    }

    .score-chip.warning strong {
      color: var(--merchello-color-warning-status-background, #8a6500);
    }

    .pause-callout,
    .warning-callout,
    .success-callout,
    .error-banner {
      display: flex;
      align-items: flex-start;
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-space-3) var(--uui-size-space-4);
      border-radius: var(--uui-border-radius);
      font-size: var(--uui-type-small-size);
    }

    .pause-callout,
    .warning-callout {
      background: var(--uui-color-warning-standalone, #fff8e6);
      border: 1px solid var(--merchello-color-warning-status-background, #8a6500);
      color: var(--uui-color-text);
    }

    .success-callout {
      background: var(--uui-color-surface-alt);
      border: 1px solid var(--uui-color-positive);
      color: var(--uui-color-text);
    }

    .error-banner {
      background: var(--uui-color-surface-alt);
      border: 1px solid var(--uui-color-danger);
      color: var(--uui-color-text);
    }

    .stepper {
      display: grid;
      grid-template-columns: repeat(4, minmax(0, 1fr));
      gap: var(--uui-size-space-2);
    }

    .step-item {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-space-3);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface);
      color: var(--uui-color-text);
      text-align: start;
      cursor: pointer;
      font: inherit;
    }

    .step-item.active {
      border-color: var(--uui-color-selected);
      box-shadow: 0 0 0 1px var(--uui-color-selected);
    }

    .step-badge {
      width: 28px;
      height: 28px;
      border-radius: 50%;
      background: var(--uui-color-surface-alt);
      color: var(--uui-color-text);
      display: inline-flex;
      align-items: center;
      justify-content: center;
      font-weight: 700;
      font-size: 0.8rem;
      flex-shrink: 0;
    }

    .step-badge.passed {
      background: var(--uui-color-positive);
      color: var(--uui-color-positive-contrast);
    }

    .step-badge.blocker {
      background: var(--uui-color-danger);
      color: var(--uui-color-danger-contrast);
    }

    .step-badge.warning {
      background: var(--merchello-color-warning-status-background, #8a6500);
      color: #fff;
    }

    .step-copy {
      display: flex;
      flex-direction: column;
      min-width: 0;
    }

    .step-title {
      font-weight: 600;
      font-size: var(--uui-type-small-size);
      white-space: nowrap;
      overflow: hidden;
      text-overflow: ellipsis;
    }

    .step-meta {
      font-size: 0.75rem;
      color: var(--uui-color-text-alt);
    }

    .step-stack {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-4);
    }

    .check-box.is-passed {
      opacity: 0.92;
    }

    .check-headline {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      flex-wrap: wrap;
    }

    .check-header-actions {
      display: flex;
      gap: var(--uui-size-space-2);
      align-items: center;
    }

    .status-pill {
      display: inline-flex;
      align-items: center;
      gap: 4px;
      padding: 2px 8px;
      border-radius: 999px;
      font-size: 0.75rem;
      font-weight: 600;
    }

    .status-pill.passed {
      background: var(--uui-color-positive);
      color: var(--uui-color-positive-contrast);
    }

    .status-pill.blocker {
      background: var(--uui-color-danger);
      color: var(--uui-color-danger-contrast);
    }

    .status-pill.warning {
      background: var(--merchello-color-warning-status-background, #8a6500);
      color: #fff;
    }

    .status-pill.info {
      background: var(--uui-color-surface-alt);
      color: var(--uui-color-text);
      border: 1px solid var(--uui-color-border);
    }

    .check-description {
      margin: 0 0 var(--uui-size-space-3);
      color: var(--uui-color-text-alt);
      line-height: 1.5;
    }

    .muted-note {
      margin: var(--uui-size-space-2) 0 0;
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text-alt);
    }

    .group-list,
    .affected-list,
    .sftp-list {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-2);
      margin-bottom: var(--uui-size-space-3);
    }

    .group-row,
    .affected-row,
    .sftp-card {
      padding: var(--uui-size-space-3);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface-alt);
    }

    .group-row {
      display: grid;
      grid-template-columns: auto 1fr;
      gap: var(--uui-size-space-3);
      align-items: center;
      cursor: pointer;
    }

    .group-row.recommended {
      border-color: var(--merchello-color-warning-status-background, #8a6500);
    }

    .group-title,
    .affected-title {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      flex-wrap: wrap;
    }

    .group-meta,
    .affected-detail {
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text-alt);
      margin-top: 2px;
    }

    .affected-row {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: var(--uui-size-space-3);
    }

    .alias-pill,
    .line-pill,
    .pattern-pill {
      font-size: 0.75rem;
      padding: 1px 6px;
      border-radius: 4px;
      background: var(--uui-color-surface);
      border: 1px solid var(--uui-color-border);
    }

    .inline-action-bar {
      display: flex;
      align-items: flex-end;
      justify-content: space-between;
      gap: var(--uui-size-space-3);
      flex-wrap: wrap;
      margin-top: var(--uui-size-space-3);
    }

    .preset-picker {
      display: flex;
      flex-direction: column;
      gap: 4px;
      min-width: 280px;
      flex: 1 1 280px;
    }

    .preset-hint {
      font-size: 0.75rem;
      color: var(--uui-color-text-alt);
    }

    .action-buttons {
      display: flex;
      gap: var(--uui-size-space-2);
      flex-wrap: wrap;
    }

    .key-grid {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-1);
      max-height: 220px;
      overflow-y: auto;
      padding: var(--uui-size-space-2);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface-alt);
      margin-bottom: var(--uui-size-space-3);
    }

    .key-row {
      display: flex;
      justify-content: space-between;
      gap: var(--uui-size-space-3);
      font-size: var(--uui-type-small-size);
      padding: 4px 6px;
      border-bottom: 1px solid var(--uui-color-divider);
    }

    .key-row:last-child {
      border-bottom: none;
    }

    .mini-stat-row {
      display: grid;
      grid-template-columns: repeat(4, minmax(0, 1fr));
      gap: var(--uui-size-space-2);
      margin-bottom: var(--uui-size-space-3);
    }

    .mini-stat {
      padding: var(--uui-size-space-3);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface-alt);
      display: flex;
      flex-direction: column;
    }

    .mini-stat strong {
      font-size: 1.15rem;
      color: var(--uui-color-text);
    }

    .mini-stat span {
      font-size: 0.75rem;
      color: var(--uui-color-text-alt);
    }

    .inline-form-row {
      display: flex;
      gap: var(--uui-size-space-2);
      align-items: center;
      margin-top: var(--uui-size-space-2);
    }

    .inline-form-row uui-input {
      flex: 1 1 auto;
    }

    .sftp-card {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-2);
    }

    .sftp-card-header {
      display: flex;
      justify-content: space-between;
      align-items: center;
      gap: var(--uui-size-space-2);
      flex-wrap: wrap;
    }

    .probe-result {
      padding: var(--uui-size-space-2) var(--uui-size-space-3);
      background: var(--uui-color-surface);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      font-size: var(--uui-type-small-size);
      display: flex;
      flex-direction: column;
      gap: 4px;
    }

    .guidance-list {
      margin: var(--uui-size-space-2) 0;
      padding-inline-start: var(--uui-size-space-5);
      color: var(--uui-color-text);
      font-size: var(--uui-type-small-size);
      display: flex;
      flex-direction: column;
      gap: 4px;
    }

    .snippet-block {
      margin-top: var(--uui-size-space-3);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      overflow: hidden;
      background: var(--uui-color-surface-alt);
    }

    .snippet-header {
      display: flex;
      justify-content: space-between;
      align-items: center;
      padding: var(--uui-size-space-2) var(--uui-size-space-3);
      border-bottom: 1px solid var(--uui-color-divider);
      font-size: 0.75rem;
      color: var(--uui-color-text-alt);
    }

    .snippet-block pre {
      margin: 0;
      padding: var(--uui-size-space-3);
      overflow-x: auto;
      font-size: 0.8rem;
      line-height: 1.45;
      color: var(--uui-color-text);
    }

    .wizard-footer {
      display: flex;
      justify-content: space-between;
      align-items: center;
      padding-top: var(--uui-size-space-3);
      border-top: 1px solid var(--uui-color-divider);
    }

    .footer-right {
      display: flex;
      gap: var(--uui-size-space-2);
    }

    @media (max-width: 900px) {
      .stepper,
      .mini-stat-row {
        grid-template-columns: repeat(2, minmax(0, 1fr));
      }

      .scoreboard {
        grid-template-columns: 1fr;
      }
    }

    @media (max-width: 600px) {
      .stepper,
      .mini-stat-row {
        grid-template-columns: 1fr;
      }
    }
  `;
}

export default MerchelloUpgradeAssistantElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-upgrade-assistant": MerchelloUpgradeAssistantElement;
  }
}
