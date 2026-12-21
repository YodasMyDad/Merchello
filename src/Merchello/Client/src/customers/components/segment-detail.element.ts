import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_WORKSPACE_CONTEXT } from "@umbraco-cms/backoffice/workspace";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import type { UmbRoute, UmbRouterSlotInitEvent, UmbRouterSlotChangeEvent } from "@umbraco-cms/backoffice/router";
import type {
  CustomerSegmentDetailDto,
  CustomerSegmentType,
  SegmentMatchMode,
  SegmentCriteriaDto,
  CreateCustomerSegmentDto,
  UpdateCustomerSegmentDto,
} from "@customers/types/segment.types.js";
import type { MerchelloCustomersWorkspaceContext } from "@customers/contexts/customers-workspace.context.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { getSegmentsListHref, replaceToSegmentDetail } from "@shared/utils/navigation.js";
import { triggerBlobDownload } from "@shared/utils/file-download.js";
import { MerchelloSaveShortcutController } from "@shared/controllers/save-shortcut.controller.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { MERCHELLO_STORE_CHANGED_EVENT } from "@stores/services/active-store.store.js";
import "@customers/components/segment-members-table.element.js";
import "@customers/components/segment-criteria-builder.element.js";
import "@customers/components/segment-preview.element.js";
import { localizeTerm } from "@localization/utils/localize.js";

// Stub component for router (actual content is rendered in tab methods)
function stubComponent(): HTMLElement {
  return document.createElement("div");
}

@customElement("merchello-segment-detail")
export class MerchelloSegmentDetailElement extends UmbElementMixin(LitElement) {
  @state() private _segment: CustomerSegmentDetailDto | undefined;
  @state() private _isLoading = false;
  @state() private _loadError: string | undefined;
  @state() private _formData: Partial<CustomerSegmentDetailDto> = {};
  @state() private _isSaving = false;
  @state() private _isExporting = false;
  @state() private _activePath = "tab/details";
  @state() private _routerPath = "";
  @state() private _fieldErrors: Record<string, string> = {};
  @state() private _isNew = true;

  #workspaceContext?: MerchelloCustomersWorkspaceContext;
  #notificationContext?: UmbNotificationContext;
  #permissions = new MerchelloPermissionsController(this);
  #saveShortcut?: MerchelloSaveShortcutController;
  #isConnected = false;
  #initialSnapshot = "";

  #handleStoreChanged = (): void => {
    if (!this._isNew && this._segment?.id) {
      void this.#workspaceContext?.reloadSegment();
    }
  };

  private _routes: UmbRoute[] = [
    { path: "tab/details", component: stubComponent },
    { path: "tab/preview", component: stubComponent },
    { path: "", redirectTo: "tab/details" },
    { path: "**", redirectTo: "tab/details" },
  ];

  constructor() {
    super();
    this.#saveShortcut = new MerchelloSaveShortcutController(this, {
      onSave: () => this._handleSave(),
      canSave: () => !this._isSaving && this._canWrite && (this._isNew || this._isDirty()),
      isDirty: () => this._canWrite && this._isDirty(),
      sameWorkspacePrefix: () =>
        this._segment?.id ? `edit/customers/segment/${this._segment.id}` : "edit/customers/segment/create",
    });

    this.consumeContext(UMB_WORKSPACE_CONTEXT, (context) => {
      this.#workspaceContext = context as MerchelloCustomersWorkspaceContext;
      if (!this.#workspaceContext) return;
      this._isNew = this.#workspaceContext.isNew;
      this.observe(
        this.#workspaceContext.segment,
        (segment) => {
          const previousId = this._segment?.id;
          this._segment = segment;
          // Update isNew state reactively when segment changes
          this._isNew = this.#workspaceContext?.isNew ?? true;
          if (segment) {
            // Preserve unsaved form edits if this was only a background reload (e.g. manual member added/removed)
            if (segment.id !== previousId || !this._isDirty()) {
              this._formData = { ...segment };
              this.#initialSnapshot = this._serializeFormSnapshot(this._formData);
            }
          }
        },
        "_segment",
      );
      this.observe(
        this.#workspaceContext.isLoading,
        (isLoading) => {
          this._isLoading = isLoading;
        },
        "_isLoading",
      );
      this.observe(
        this.#workspaceContext.loadError,
        (loadError) => {
          this._loadError = loadError;
        },
        "_loadError",
      );
    });
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (context) => {
      this.#notificationContext = context;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
    window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
  }

  private get _canWrite(): boolean {
    return this.#permissions.has(MERCHELLO_PERMISSIONS.customersWrite);
  }

  private _serializeFormSnapshot(data: Partial<CustomerSegmentDetailDto>): string {
    return JSON.stringify({
      name: data.name ?? "",
      description: data.description ?? null,
      segmentType: data.segmentType ?? "Manual",
      matchMode: data.matchMode ?? "All",
      isActive: data.isActive ?? true,
      criteria: (data.criteria ?? []).map(({ field, operator, value, value2 }) => ({
        field,
        operator,
        value: value ?? null,
        value2: value2 ?? null,
      })),
    });
  }

  private _isDirty(): boolean {
    if (!this._segment) return false;
    return this._serializeFormSnapshot(this._formData) !== this.#initialSnapshot;
  }

  private _handleDiscardChanges(): void {
    if (!this._segment) return;
    this._formData = { ...this._segment };
    this._fieldErrors = {};
    this.#initialSnapshot = this._serializeFormSnapshot(this._formData);
  }

  private _handleNameChange(e: Event): void {
    const input = e.target as HTMLInputElement;
    this._formData = { ...this._formData, name: input.value };
    this._clearFieldError("name");
  }

  private _handleDescriptionChange(e: Event): void {
    const textarea = e.target as HTMLTextAreaElement;
    this._formData = { ...this._formData, description: textarea.value || null };
  }

  private _handleTypeChange(e: Event): void {
    const select = e.target as HTMLSelectElement;
    const newType = select.value as CustomerSegmentType;
    this._formData = {
      ...this._formData,
      segmentType: newType,
      // Clear criteria if switching to manual
      criteria: newType === "Manual" ? null : this._formData.criteria ?? [],
    };
  }

  private _handleMatchModeChange(e: Event): void {
    const select = e.target as HTMLSelectElement;
    this._formData = { ...this._formData, matchMode: select.value as SegmentMatchMode };
  }

  private _handleActiveChange(e: Event): void {
    const toggle = e.target as HTMLInputElement;
    this._formData = { ...this._formData, isActive: toggle.checked };
  }

  private _handleCriteriaChanged(e: CustomEvent<{ criteria: SegmentCriteriaDto[] }>): void {
    this._formData = { ...this._formData, criteria: e.detail.criteria };
    this._clearFieldError("criteria");
  }

  private _onRouterInit(event: UmbRouterSlotInitEvent): void {
    this._routerPath = event.target.absoluteRouterPath ?? "";
  }

  private _onRouterChange(event: UmbRouterSlotChangeEvent): void {
    this._activePath = event.target.localActiveViewPath || "";
  }

  private _clearFieldError(field: string): void {
    if (this._fieldErrors[field]) {
      const { [field]: _, ...rest } = this._fieldErrors;
      this._fieldErrors = rest;
    }
  }

  private _validate(): boolean {
    const errors: Record<string, string> = {};

    if (!this._formData.name?.trim()) {
      errors.name = localizeTerm(this, "merchelloCustomers_segmentNameRequired", "Name is required");
    }

    if (this._formData.segmentType === "Automated") {
      if (!this._formData.criteria || this._formData.criteria.length === 0) {
        errors.criteria = localizeTerm(
          this,
          "merchelloCustomers_criterionRequired",
          "At least one criterion is required for automated segments",
        );
      }
    }

    this._fieldErrors = errors;
    return Object.keys(errors).length === 0;
  }

  private async _handleExportCsv(): Promise<void> {
    if (!this._segment?.id || this._isNew || this._isExporting || this._isDirty()) return;
    if (!this.#permissions.has(MERCHELLO_PERMISSIONS.customersExport)) return;

    this._isExporting = true;
    const { blob, filename, error } = await MerchelloApi.exportSegmentCsv(this._segment.id);
    if (!this.#isConnected) return;
    this._isExporting = false;

    if (error || !blob) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloCustomers_exportFailedHeadline", "Export failed"),
          message: error?.message ?? localizeTerm(this, "merchelloCustomers_exportSegmentFailedMessage", "Unable to export segment CSV."),
        },
      });
      return;
    }

    triggerBlobDownload(blob, filename ?? "merchello-segment.csv");
  }

  private async _handleSave(): Promise<void> {
    if (!this._validate()) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloCustomers_validationErrorHeadline", "Validation error"),
          message: localizeTerm(this, "merchelloCustomers_validationErrorMessage", "Please fix the errors before saving."),
        },
      });
      return;
    }

    this._isSaving = true;

    try {
      if (this._isNew) {
        const createDto: CreateCustomerSegmentDto = {
          name: this._formData.name!,
          description: this._formData.description,
          segmentType: this._formData.segmentType!,
          criteria: this._formData.criteria,
          matchMode: this._formData.matchMode,
        };

        const { data, error } = await MerchelloApi.createCustomerSegment(createDto);

        if (error) {
          this.#notificationContext?.peek("danger", {
            data: {
              headline: localizeTerm(this, "merchelloCustomers_createFailedHeadline", "Create failed"),
              message: error.message,
            },
          });
          return;
        }

        if (data) {
          this._formData = { ...data };
          this.#initialSnapshot = this._serializeFormSnapshot(this._formData);
          this.#workspaceContext?.updateSegment(data);
          this.#notificationContext?.peek("positive", {
            data: {
              headline: localizeTerm(this, "merchelloCustomers_segmentCreatedHeadline", "Segment created"),
              message: localizeTerm(
                this,
                "merchelloCustomers_segmentCreatedMessage",
                '"%0%" has been created.',
                data.name,
              ),
            },
          });
          // Replace create URL with edit URL so browser Back returns to segments list
          this.#saveShortcut?.allowNextNavigation();
          replaceToSegmentDetail(data.id);
        }
      } else {
        const updateDto: UpdateCustomerSegmentDto = {
          name: this._formData.name,
          description: this._formData.description,
          criteria: this._formData.criteria,
          matchMode: this._formData.matchMode,
          isActive: this._formData.isActive,
        };

        const { data, error } = await MerchelloApi.updateCustomerSegment(this._segment!.id, updateDto);

        if (error) {
          this.#notificationContext?.peek("danger", {
            data: {
              headline: localizeTerm(this, "merchelloCustomers_updateFailedHeadline", "Update failed"),
              message: error.message,
            },
          });
          return;
        }

        if (data) {
          this._formData = { ...data };
          this.#initialSnapshot = this._serializeFormSnapshot(this._formData);
          this.#workspaceContext?.updateSegment(data);
          this.#notificationContext?.peek("positive", {
            data: {
              headline: localizeTerm(this, "merchelloCustomers_segmentSavedHeadline", "Segment saved"),
              message: localizeTerm(this, "merchelloCustomers_changesSavedMessage", "Changes have been saved."),
            },
          });
        }
      }
    } finally {
      this._isSaving = false;
    }
  }

  private _hasDetailsErrors(): boolean {
    return !!this._fieldErrors.name || !!this._fieldErrors.criteria;
  }

  private _renderTabs() {
    const isAutomated = this._formData.segmentType === "Automated";

    return html`
      <uui-tab-group slot="header">
        <uui-tab
          label=${localizeTerm(this, "merchelloCustomers_detailsTab", "Details")}
          href="${this._routerPath}/tab/details"
          ?active=${!this._activePath || this._activePath.includes("tab/details")}>
          ${localizeTerm(this, "merchelloCustomers_detailsTab", "Details")}
          ${this._hasDetailsErrors() ? html`<uui-badge slot="extra" color="danger" attention>!</uui-badge>` : nothing}
        </uui-tab>
        ${isAutomated
          ? html`
              <uui-tab
                label=${localizeTerm(this, "merchelloCommon_preview", "Preview")}
                href="${this._routerPath}/tab/preview"
                ?active=${this._activePath.includes("tab/preview")}>
                ${localizeTerm(this, "merchelloCommon_preview", "Preview")}
              </uui-tab>
            `
          : nothing}
      </uui-tab-group>
    `;
  }

  private _renderActiveTabContent() {
    if (this._activePath.includes("tab/preview") && this._formData.segmentType === "Automated") {
      return this._renderPreviewTab();
    }
    return this._renderDetailsTab();
  }

  private _renderDetailsTab() {
    const isReadOnly = !this._canWrite;

    return html`
      <uui-box headline=${localizeTerm(this, "merchelloCustomers_basicInformation", "Basic information")}>
        ${this._fieldErrors.name
          ? html`<div class="error-message" role="alert">${this._fieldErrors.name}</div>`
          : nothing}
        <umb-property-layout
          label=${localizeTerm(this, "merchelloCommon_description", "Description")}
          description=${localizeTerm(this, "merchelloCustomers_segmentDescriptionHint", "Optional description for this segment")}>
          <uui-textarea
            slot="editor"
            label=${localizeTerm(this, "merchelloCommon_description", "Description")}
            .value=${this._formData.description || ""}
            ?readonly=${isReadOnly}
            ?disabled=${isReadOnly}
            @input=${this._handleDescriptionChange}
            placeholder=${localizeTerm(this, "merchelloCustomers_segmentDescriptionPlaceholder", "Describe the purpose of this segment...")}>
          </uui-textarea>
        </umb-property-layout>

        <umb-property-layout
          label=${localizeTerm(this, "merchelloCustomers_segmentType", "Segment type")}
          description=${localizeTerm(
            this,
            "merchelloCustomers_segmentTypeDescription",
            "Manual segments let you hand-pick specific customers (e.g., VIPs, beta testers). Automated segments automatically include customers based on criteria rules.",
          )}
          ?mandatory=${this._isNew}>
          <uui-select
            slot="editor"
            label=${localizeTerm(this, "merchelloCustomers_segmentType", "Segment type")}
            .options=${[
              {
                name: localizeTerm(this, "merchelloCustomers_segmentTypeManual", "Manual"),
                value: "Manual",
                selected: this._formData.segmentType === "Manual",
              },
              {
                name: localizeTerm(this, "merchelloCustomers_segmentTypeAutomated", "Automated"),
                value: "Automated",
                selected: this._formData.segmentType === "Automated",
              },
            ]}
            @change=${this._handleTypeChange}
            ?disabled=${!this._isNew || isReadOnly}>
          </uui-select>
        </umb-property-layout>

        ${this._formData.segmentType === "Manual" && this._isNew
          ? html`
              <div class="helper-text">
                ${localizeTerm(
                  this,
                  "merchelloCustomers_manualSegmentSaveHint",
                  "After saving, you'll be able to add customers to this segment below.",
                )}
              </div>
            `
          : nothing}

        ${this._formData.segmentType === "Automated"
          ? html`
              <umb-property-layout
                label=${localizeTerm(this, "merchelloCustomers_matchMode", "Match mode")}
                description=${localizeTerm(this, "merchelloCustomers_matchModeDescription", "How criteria rules are combined")}>
                <uui-select
                  slot="editor"
                  label=${localizeTerm(this, "merchelloCustomers_matchMode", "Match mode")}
                  ?disabled=${isReadOnly}
                  .options=${[
                    {
                      name: localizeTerm(this, "merchelloCustomers_matchModeAll", "All conditions (AND)"),
                      value: "All",
                      selected: this._formData.matchMode === "All",
                    },
                    {
                      name: localizeTerm(this, "merchelloCustomers_matchModeAny", "Any condition (OR)"),
                      value: "Any",
                      selected: this._formData.matchMode === "Any",
                    },
                  ]}
                  @change=${this._handleMatchModeChange}>
                </uui-select>
              </umb-property-layout>
            `
          : nothing}
      </uui-box>

      ${this._formData.segmentType === "Automated"
        ? html`
            <merchello-segment-criteria-builder
              .criteria=${this._formData.criteria || []}
              .matchMode=${this._formData.matchMode || "All"}
              .readonly=${isReadOnly}
              @criteria-changed=${this._handleCriteriaChanged}>
            </merchello-segment-criteria-builder>
            ${this._fieldErrors.criteria
              ? html`<div class="error-message" role="alert">${this._fieldErrors.criteria}</div>`
              : nothing}

            <merchello-segment-preview
              .liveMode=${true}
              .compact=${true}
              .fullPreviewHref=${this._routerPath ? `${this._routerPath}/tab/preview` : ""}
              .criteria=${this._formData.criteria || []}
              .matchMode=${this._formData.matchMode || "All"}>
            </merchello-segment-preview>
          `
        : nothing}

      ${this._formData.segmentType === "Manual" && !this._isNew && this._segment?.id
        ? html`
            <uui-box
              headline=${localizeTerm(
                this,
                "merchelloCustomers_membersCountHeadline",
                "Members (%0%)",
                this._segment?.memberCount ?? 0,
              )}>
              <merchello-segment-members-table
                .segmentId=${this._segment.id}
                .readonly=${isReadOnly}
                @members-changed=${() => this.#workspaceContext?.reloadSegment()}>
              </merchello-segment-members-table>
            </uui-box>
          `
        : nothing}

      <uui-box headline=${localizeTerm(this, "merchelloCommon_status", "Status")}>
        <umb-property-layout
          label=${localizeTerm(this, "merchelloCommon_active", "Active")}
          description=${localizeTerm(
            this,
            "merchelloCustomers_segmentActiveDescription",
            "Inactive segments are not evaluated for membership",
          )}>
          <uui-toggle
            slot="editor"
            label=${localizeTerm(this, "merchelloCommon_active", "Active")}
            .checked=${this._formData.isActive ?? true}
            ?disabled=${isReadOnly}
            @change=${this._handleActiveChange}>
            <uui-visually-hidden>${localizeTerm(this, "merchelloCommon_active", "Active")}</uui-visually-hidden>
          </uui-toggle>
        </umb-property-layout>
      </uui-box>

      ${this._segment?.isSystemSegment
        ? html`
            <uui-box headline=${localizeTerm(this, "merchelloCustomers_systemSegment", "System segment")}>
              <p class="system-info">
                ${localizeTerm(
                  this,
                  "merchelloCustomers_systemSegmentNotice",
                  "This is a system segment and cannot be deleted. Some settings may be restricted.",
                )}
              </p>
            </uui-box>
          `
        : nothing}
    `;
  }

  private _renderPreviewTab() {
    return html`
      <merchello-segment-preview
        .liveMode=${true}
        .criteria=${this._formData.criteria || []}
        .matchMode=${this._formData.matchMode || "All"}>
      </merchello-segment-preview>
    `;
  }

  override render() {
    if (this._loadError && !this._segment) {
      return html`
        <umb-body-layout header-fit-height>
          <uui-button
            slot="header"
            compact
            href=${getSegmentsListHref()}
            label=${localizeTerm(this, "merchelloCustomers_backToSegments", "Back to segments")}
            class="back-button">
            <uui-icon name="icon-arrow-left"></uui-icon>
          </uui-button>
          <div class="error-state" role="alert">
            <uui-icon name="icon-alert"></uui-icon>
            <h3>${localizeTerm(this, "merchelloCustomers_unableToLoadSegment", "Unable to load segment")}</h3>
            <p>${this._loadError}</p>
            <div class="error-actions">
              <uui-button
                look="secondary"
                href=${getSegmentsListHref()}
                label=${localizeTerm(this, "merchelloCustomers_backToSegments", "Back to segments")}>
                ${localizeTerm(this, "merchelloCustomers_backToSegments", "Back to segments")}
              </uui-button>
              <uui-button
                look="primary"
                label=${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                @click=${() => void this.#workspaceContext?.reloadSegment()}>
                ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
              </uui-button>
            </div>
          </div>
        </umb-body-layout>
      `;
    }

    if (this._isLoading || !this._segment) {
      return html`<div class="loading"><uui-loader></uui-loader></div>`;
    }

    const canWrite = this._canWrite;
    const canExport = !this._isNew && Boolean(this._segment.id) && this.#permissions.has(MERCHELLO_PERMISSIONS.customersExport);

    return html`
      <umb-body-layout header-fit-height main-no-padding>
        <!-- Back button -->
        <uui-button
          slot="header"
          compact
          href=${getSegmentsListHref()}
          label=${localizeTerm(this, "merchelloCustomers_backToSegments", "Back to segments")}
          class="back-button">
          <uui-icon name="icon-arrow-left"></uui-icon>
        </uui-button>

        <!-- Header: icon + name input + 1-click export -->
        <div id="header" slot="header">
          <umb-icon name="icon-filter"></umb-icon>
          <uui-input
            id="name-input"
            label=${localizeTerm(this, "merchelloCustomers_segmentName", "Segment name")}
            .value=${this._formData.name || ""}
            ?readonly=${!canWrite}
            ?disabled=${!canWrite}
            @input=${this._handleNameChange}
            placeholder=${localizeTerm(this, "merchelloCustomers_enterSegmentNamePlaceholder", "Enter segment name...")}
            ?invalid=${!!this._fieldErrors.name}>
          </uui-input>
          ${this._segment.isSystemSegment
            ? html`<uui-tag look="secondary">${localizeTerm(this, "merchelloCustomers_systemBadge", "System")}</uui-tag>`
            : nothing}
          ${canExport
            ? html`
                <div class="header-export">
                  ${this._isDirty()
                    ? html`
                        <span class="export-dirty-hint">
                          ${localizeTerm(
                            this,
                            "merchelloCustomers_saveBeforeExportingCsv",
                            "Save segment changes before exporting CSV",
                          )}
                        </span>
                      `
                    : nothing}
                  <uui-button
                    look="secondary"
                    label=${localizeTerm(this, "merchelloCustomers_exportCsv", "Export CSV")}
                    title=${this._isDirty()
                      ? localizeTerm(
                          this,
                          "merchelloCustomers_saveBeforeExportingCsv",
                          "Save segment changes before exporting CSV",
                        )
                      : localizeTerm(this, "merchelloCustomers_exportCsv", "Export CSV")}
                    ?disabled=${this._isExporting || this._isDirty()}
                    @click=${() => void this._handleExportCsv()}>
                    <uui-icon name="icon-download-alt"></uui-icon>
                    ${this._isExporting
                      ? localizeTerm(this, "merchelloCustomers_exporting", "Exporting...")
                      : localizeTerm(this, "merchelloCustomers_exportCsv", "Export CSV")}
                  </uui-button>
                </div>
              `
            : nothing}
        </div>

        <!-- Inner layout with tabs -->
        <umb-body-layout header-fit-height header-no-padding>
          ${this._renderTabs()}

          <!-- Router slot for URL tracking (hidden) -->
          <umb-router-slot
            .routes=${this._routes}
            @init=${this._onRouterInit}
            @change=${this._onRouterChange}>
          </umb-router-slot>

          <!-- Tab content -->
          <div class="tab-content">
            ${this._renderActiveTabContent()}
          </div>
        </umb-body-layout>

        <!-- Footer -->
        ${canWrite
          ? html`
              <umb-footer-layout slot="footer">
                ${!this._isNew && this._isDirty()
                  ? html`
                      <uui-button
                        slot="actions"
                        look="secondary"
                        label=${localizeTerm(this, "merchelloCommon_discard", "Discard")}
                        ?disabled=${this._isSaving}
                        @click=${this._handleDiscardChanges}>
                        ${localizeTerm(this, "merchelloCommon_discard", "Discard")}
                      </uui-button>
                    `
                  : nothing}
                <uui-button
                  slot="actions"
                  label=${this._isNew
                    ? localizeTerm(this, "merchelloCustomers_createSegment", "Create segment")
                    : localizeTerm(this, "merchelloCommon_saveChanges", "Save changes")}
                  look="primary"
                  color="positive"
                  @click=${this._handleSave}
                  ?disabled=${this._isSaving || (!this._isNew && !this._isDirty())}>
                  ${this._isSaving
                    ? localizeTerm(this, "merchelloCommon_saving", "Saving...")
                    : this._isNew
                      ? localizeTerm(this, "merchelloCustomers_createSegment", "Create segment")
                      : localizeTerm(this, "merchelloCommon_saveChanges", "Save changes")}
                </uui-button>
              </umb-footer-layout>
            `
          : nothing}
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    css`
      :host {
        display: block;
        height: 100%;
        --uui-tab-background: var(--uui-color-surface);
      }

      .error-state {
        display: flex;
        flex-direction: column;
        align-items: center;
        justify-content: center;
        text-align: center;
        gap: var(--uui-size-space-3);
        padding: var(--uui-size-layout-3);
      }

      .error-state uui-icon {
        font-size: 2rem;
        color: var(--uui-color-danger);
      }

      .error-actions {
        display: flex;
        gap: var(--uui-size-space-2);
      }

      .back-button {
        margin-inline-end: var(--uui-size-space-2);
      }

      #header {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-3);
        flex: 1;
        padding: var(--uui-size-space-4) 0;
      }

      #header umb-icon {
        font-size: 24px;
        color: var(--uui-color-text-alt);
      }

      .header-export {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        flex-shrink: 0;
      }

      .export-dirty-hint {
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text-alt);
        white-space: nowrap;
      }

      #name-input {
        flex: 1 1 auto;
        --uui-input-border-color: transparent;
        --uui-input-background-color: transparent;
        font-size: var(--uui-type-h5-size);
        font-weight: 700;
      }

      #name-input:hover,
      #name-input:focus-within {
        --uui-input-border-color: var(--uui-color-border);
        --uui-input-background-color: var(--uui-color-surface);
      }

      #name-input[invalid] {
        --uui-input-border-color: var(--uui-color-danger);
      }

      uui-tab-group {
        --uui-tab-divider: var(--uui-color-border);
        width: 100%;
      }

      uui-tab {
        overflow: visible;
      }

      uui-tab uui-badge {
        position: relative;
        top: -2px;
      }

      umb-router-slot {
        display: none;
      }

      .tab-content {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-5);
        padding: var(--uui-size-layout-1);
      }

      uui-box {
        --uui-box-default-padding: var(--uui-size-space-5);
      }

      umb-property-layout uui-select {
        width: 100%;
      }

      .helper-text {
        color: var(--uui-color-text-alt);
        font-size: var(--uui-type-small-size);
        margin-top: var(--uui-size-space-3);
        padding: var(--uui-size-space-3);
        background: var(--uui-color-surface-alt);
        border-radius: var(--uui-border-radius);
      }

      .system-info {
        color: var(--uui-color-text-alt);
        margin: 0;
      }

      .error-message {
        color: var(--uui-color-danger);
        font-size: var(--uui-type-small-size);
        margin-top: var(--uui-size-space-2);
      }

      .loading {
        display: flex;
        justify-content: center;
        align-items: center;
        height: 100%;
      }
    `,
  ];
}

export default MerchelloSegmentDetailElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-segment-detail": MerchelloSegmentDetailElement;
  }
}
