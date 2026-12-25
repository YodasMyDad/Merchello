import { css, html, nothing, customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement, UMB_CONFIRM_MODAL, UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import { umbFocus } from "@umbraco-cms/backoffice/lit-element";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { UMB_MEDIA_PICKER_MODAL } from "@umbraco-cms/backoffice/media";
import "@umbraco-cms/backoffice/imaging";
import { MerchelloApi } from "@api/merchello-api.js";
import { MerchelloMissingChoicesController } from "@shared/controllers/missing-choices.controller.js";
import {
  DocumentEntityType,
  DocumentOutputFormat,
  DocumentTemplateType,
  PdfPageSize,
  type DocumentTemplatePdfSettingsDto,
  type DocumentTemplateTokenDto,
} from "@orders/types/order.types.js";
import type {
  DocumentTemplateModalData,
  DocumentTemplateModalTab,
  DocumentTemplateModalValue,
} from "@settings/modals/document-template-modal.token.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { tabBadgeStyles } from "@shared/styles/tab-badge.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";

const DEFAULT_CSV_EXPORT_COLUMNS = [
  "InvoiceNumber",
  "DateCreatedUtc",
  "CustomerName",
  "CustomerEmail",
  "CurrencyCode",
  "SubTotal",
  "Discount",
  "Shipping",
  "PaymentFee",
  "Tax",
  "Total",
  "PaymentStatus",
  "OrderStatus",
  "CustomOrderStatus",
  "ItemCount",
  "TrackingNumbers",
  "BillingCountry",
  "ShippingCountry",
  "PricesIncludeTax",
  "AdjustmentsAfterTax",
];

const CSV_PRESET_ACCOUNTING =
  "InvoiceNumber, DateCreatedUtc, CustomerName, CurrencyCode, SubTotal, Discount, Shipping, PaymentFee, Tax, Total, PaymentStatus";

const CSV_PRESET_FULFILMENT =
  "InvoiceNumber, OrderStatus, CustomOrderStatus, CustomerName, ShippingCountry, ItemCount, TrackingNumbers";

const PRINT_STARTER_PRESETS: Record<string, string> = {
  invoice: `<h2>Tax Invoice — {{invoice.invoiceNumber}}</h2>
<p><strong>Issued:</strong> {{invoice.dateCreated}} | <strong>Status:</strong> {{invoice.paymentStatus}}</p>
{{block:addresses}}
{{block:lineItems}}
{{block:totals}}
{{block:bankDetails}}
<p>Thank you for your business with {{store.name}}.</p>`,
  packingSlip: `<h2>Packing Slip — {{invoice.invoiceNumber}}</h2>
<p><strong>Order Date:</strong> {{invoice.dateCreated}} | <strong>Customer:</strong> {{customer.name}}</p>
{{block:addresses}}
{{block:lineItems}}
<p>Please inspect your items on delivery and contact {{store.email}} if anything is missing.</p>`,
  giftReceipt: `<h2>Gift Receipt</h2>
<p><strong>Order Reference:</strong> {{invoice.invoiceNumber}} | <strong>Date:</strong> {{invoice.dateCreated}}</p>
{{block:addresses}}
{{block:lineItems}}
<blockquote><p>Enjoy your gift from {{store.name}}! For exchanges or returns, quote order #{{invoice.invoiceNumber}}.</p></blockquote>`,
};

function createDefaultPdfSettings(alias?: string): DocumentTemplatePdfSettingsDto {
  const normalizedAlias = (alias ?? "").trim().toLowerCase();
  const isPackingOrPick =
    normalizedAlias === "packing-slip-pdf" || normalizedAlias === "pick-list-pdf";
  return {
    paperSize: PdfPageSize.A4,
    showLogo: true,
    logoMediaKey: null,
    documentTitle: null,
    customHeaderText: null,
    taxRegistrationNumber: null,
    showTaxRegistrationNumber: true,
    showStatusStamp: !isPackingOrPick,
    bankDetails: null,
    customFooterText: null,
    accentColorHex: null,
    showSkuColumn: true,
    showQuantityColumn: true,
    showUnitPriceColumn: !isPackingOrPick,
    showLineTotalColumn: !isPackingOrPick,
    showTaxColumn: false,
    showAddresses: true,
    showOrderMeta: true,
    showTotals: !isPackingOrPick,
  };
}

@customElement("merchello-document-template-modal")
export class MerchelloDocumentTemplateModalElement extends UmbModalBaseElement<
  DocumentTemplateModalData,
  DocumentTemplateModalValue
> {
  #modalManager?: UmbModalManagerContext;
  #notificationContext?: UmbNotificationContext;
  #isConnected = false;
  #missingChoices = new MerchelloMissingChoicesController(this);
  #previewRequestId = 0;

  @state() private _activeTab: DocumentTemplateModalTab = "settings";
  @state() private _alias = "";
  @state() private _name = "";
  @state() private _description = "";
  @state() private _templateType: DocumentTemplateType = DocumentTemplateType.Print;
  @state() private _entityType: DocumentEntityType = DocumentEntityType.Invoice;
  @state() private _outputFormat: DocumentOutputFormat = DocumentOutputFormat.Pdf;
  @state() private _viewPath = "";
  @state() private _templateContent = "";
  @state() private _isDefault = false;
  @state() private _isEnabled = true;
  @state() private _sortOrder = "50";
  @state() private _pdfSettings: DocumentTemplatePdfSettingsDto = createDefaultPdfSettings();
  @state() private _tokens: DocumentTemplateTokenDto[] = [];
  @state() private _csvColumns: string[] = [...DEFAULT_CSV_EXPORT_COLUMNS];
  @state() private _isDirty = false;
  @state() private _isSaving = false;
  @state() private _isResetting = false;
  @state() private _isLoadingPreview = false;
  @state() private _previewError: string | null = null;
  @state() private _previewObjectUrl: string | null = null;
  @state() private _previewHtml: string | null = null;
  @state() private _previewCsv: string | null = null;
  @state() private _previewContentType: string | null = null;
  @state() private _previewFilename = "Document-Preview.pdf";
  @state() private _previewHidePrices = false;

  constructor() {
    super();
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (ctx) => {
      this.#modalManager = ctx;
    });
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (ctx) => {
      this.#notificationContext = ctx;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;

    const tpl = this.data?.template;
    const defaults = createDefaultPdfSettings(tpl?.alias);
    this._alias = tpl?.alias ?? "";
    this._name = tpl?.name ?? "";
    this._description = tpl?.description ?? "";
    this._templateType = tpl?.templateType ?? DocumentTemplateType.Print;
    this._entityType = tpl?.entityType ?? DocumentEntityType.Invoice;
    this._outputFormat = tpl?.outputFormat ?? DocumentOutputFormat.Pdf;
    this._viewPath = tpl?.viewPath ?? "";
    this._templateContent = tpl?.templateContent ?? "";
    this._isDefault = tpl?.isDefault ?? false;
    this._isEnabled = tpl?.isEnabled ?? true;
    this._sortOrder = String(tpl?.sortOrder ?? 50);
    this._pdfSettings = tpl?.pdfSettings
      ? { ...defaults, ...tpl.pdfSettings }
      : defaults;
    this._previewHidePrices =
      (tpl?.alias ?? "").toLowerCase() === "packing-slip-pdf" ||
      (tpl?.alias ?? "").toLowerCase() === "pick-list-pdf";
    this._isDirty = false;
    const requestedTab = this.data?.initialTab ?? "settings";
    this._activeTab =
      (requestedTab === "content" && !this._supportsContentTab) ||
      (requestedTab === "preview" && !this._supportsPreviewTab)
        ? "settings"
        : requestedTab;

    void this._loadTokens();
    if (this._activeTab === "preview" && this._supportsPreviewTab) {
      void this._loadPreview();
    }
  }

  override disconnectedCallback(): void {
    this.#isConnected = false;
    this._revokePreviewObjectUrl();
    super.disconnectedCallback();
  }

  private get _isReadOnly(): boolean {
    return Boolean(this.data?.readOnly);
  }

  private get _isBuiltIn(): boolean {
    return Boolean(this.data?.template?.isBuiltIn);
  }

  private get _isEditing(): boolean {
    return Boolean(this.data?.template);
  }

  private get _isPrint(): boolean {
    return this._templateType === DocumentTemplateType.Print;
  }

  private get _isPdfPrint(): boolean {
    return (
      this._templateType === DocumentTemplateType.Print &&
      this._outputFormat === DocumentOutputFormat.Pdf
    );
  }

  private get _isHtmlPrint(): boolean {
    return (
      this._templateType === DocumentTemplateType.Print &&
      this._outputFormat === DocumentOutputFormat.Html
    );
  }

  private get _isCsvExport(): boolean {
    return (
      this._templateType === DocumentTemplateType.Export &&
      this._outputFormat === DocumentOutputFormat.Csv
    );
  }

  private get _supportsContentTab(): boolean {
    return this._isPrint || this._isCsvExport;
  }

  private get _supportsPreviewTab(): boolean {
    return this._isPrint || this._isCsvExport;
  }

  private _getSafeColorInputValue(hex: string | null | undefined, fallback: string): string {
    const trimmed = (hex ?? "").trim();
    if (/^#[0-9a-f]{6}$/i.test(trimmed)) {
      return trimmed;
    }
    const shortMatch = /^#([0-9a-f]{3})$/i.exec(trimmed);
    if (shortMatch) {
      const [r, g, b] = shortMatch[1];
      return `#${r}${r}${g}${g}${b}${b}`;
    }
    return fallback;
  }

  private _revokePreviewObjectUrl(): void {
    if (this._previewObjectUrl) {
      URL.revokeObjectURL(this._previewObjectUrl);
      this._previewObjectUrl = null;
    }
  }

  private _clearPreviewOutput(): void {
    this._revokePreviewObjectUrl();
    this._previewHtml = null;
    this._previewCsv = null;
  }

  private async _loadTokens(): Promise<void> {
    const [tokensResult, csvColumnsResult] = await Promise.all([
      MerchelloApi.getDocumentTemplateTokens(),
      typeof MerchelloApi.getDocumentTemplateCsvColumns === "function"
        ? MerchelloApi.getDocumentTemplateCsvColumns()
        : Promise.resolve({ data: undefined, error: undefined }),
    ]);
    if (!this.#isConnected) return;
    this.#missingChoices.report("tokens", tokensResult.error ?? csvColumnsResult.error, () => this._loadTokens());
    if (tokensResult.data) {
      this._tokens = tokensResult.data;
    }
    if (csvColumnsResult.data && csvColumnsResult.data.length > 0) {
      this._csvColumns = csvColumnsResult.data;
    }
  }

  private _updatePdfSettings(patch: Partial<DocumentTemplatePdfSettingsDto>): void {
    this._pdfSettings = { ...this._pdfSettings, ...patch };
    this._isDirty = true;
  }

  private async _confirmContentOverwrite(
    headline: string,
    content: string,
    confirmLabel: string,
  ): Promise<boolean> {
    if (!this._templateContent.trim()) {
      return true;
    }

    if (!this.#modalManager) {
      return true;
    }

    const confirmModal = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline,
        content,
        confirmLabel,
        color: "danger",
      },
    });

    try {
      await confirmModal.onSubmit();
      return this.#isConnected;
    } catch {
      return false;
    }
  }

  private async _applyTemplatePreset(
    value: string,
    headline: string,
    content: string,
    confirmLabel: string,
  ): Promise<void> {
    if (this._isReadOnly) return;
    const confirmed = await this._confirmContentOverwrite(headline, content, confirmLabel);
    if (!confirmed) return;
    this._templateContent = value;
    this._isDirty = true;
  }

  private async _handleClose(): Promise<void> {
    if (this._isDirty && !this._isReadOnly && this.#modalManager) {
      const confirmModal = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
        data: {
          headline: localizeTerm(
            this,
            "merchelloSettings_discardChangesHeadline",
            "Discard Unsaved Changes",
          ),
          content: localizeTerm(
            this,
            "merchelloSettings_discardDocTemplateChangesContent",
            "Closing this editor will permanently discard your unsaved template changes.",
          ),
          confirmLabel: localizeTerm(this, "merchelloSettings_discardChangesConfirm", "Discard Changes"),
          color: "danger",
        },
      });
      try {
        await confirmModal.onSubmit();
      } catch {
        return;
      }
    }
    this.modalContext?.reject();
  }

  private _handleTemplateTypeChange(nextType: DocumentTemplateType): void {
    this._templateType = nextType;
    this._isDirty = true;

    if (
      nextType === DocumentTemplateType.Print &&
      this._outputFormat !== DocumentOutputFormat.Pdf &&
      this._outputFormat !== DocumentOutputFormat.Html
    ) {
      this._outputFormat = DocumentOutputFormat.Pdf;
    } else if (
      nextType === DocumentTemplateType.Export &&
      this._outputFormat !== DocumentOutputFormat.Csv &&
      this._outputFormat !== DocumentOutputFormat.Xml &&
      this._outputFormat !== DocumentOutputFormat.Json
    ) {
      this._outputFormat = DocumentOutputFormat.Csv;
    }

    this._reconcileActiveTab();
  }

  private _handleOutputFormatChange(nextFormat: DocumentOutputFormat): void {
    this._outputFormat = nextFormat;
    this._isDirty = true;
    this._reconcileActiveTab();
  }

  private _reconcileActiveTab(): void {
    if (
      (this._activeTab === "content" && !this._supportsContentTab) ||
      (this._activeTab === "preview" && !this._supportsPreviewTab)
    ) {
      this._activeTab = "settings";
    }
  }

  private async _handlePickLogo(): Promise<void> {
    if (this._isReadOnly) return;
    const modalContext = this.#modalManager?.open(this, UMB_MEDIA_PICKER_MODAL, {
      data: { multiple: false },
      value: {
        selection: this._pdfSettings.logoMediaKey ? [this._pdfSettings.logoMediaKey] : [],
      },
    });
    try {
      const result = await modalContext?.onSubmit();
      if (!this.#isConnected) return;
      const selected = result?.selection?.[0] ?? null;
      this._updatePdfSettings({ logoMediaKey: selected });
    } catch {
      // User cancelled picker
    }
  }

  private _insertIntoContent(text: string): void {
    const textarea = this.shadowRoot?.querySelector<HTMLTextAreaElement>("#doc-template-content");
    const current = this._templateContent;
    if (!textarea) {
      this._templateContent = `${current}${text}`;
      this._isDirty = true;
      return;
    }

    const start = textarea.selectionStart ?? current.length;
    const end = textarea.selectionEnd ?? current.length;
    this._templateContent = `${current.slice(0, start)}${text}${current.slice(end)}`;
    this._isDirty = true;
    const caret = start + text.length;
    requestAnimationFrame(() => {
      textarea.focus();
      textarea.setSelectionRange(caret, caret);
    });
  }

  private _appendCsvColumn(column: string): void {
    const existing = this._templateContent
      .split(/[\r\n,;]+/)
      .map((c) => c.trim())
      .filter((c) => c.length > 0);
    if (existing.some((c) => c.toLowerCase() === column.toLowerCase())) {
      return;
    }
    this._templateContent = [...existing, column].join(", ");
    this._isDirty = true;
  }

  private async _loadPreview(): Promise<void> {
    if (!this._supportsPreviewTab) return;

    const requestId = ++this.#previewRequestId;
    this._isLoadingPreview = true;
    this._previewError = null;

    const { data, error } = await MerchelloApi.previewDocumentTemplate({
      alias: this._alias.trim() || "custom-preview",
      name: this._name.trim() || "Document Preview",
      templateType: this._templateType,
      entityType: this._entityType,
      outputFormat: this._outputFormat,
      viewPath: this._viewPath.trim() || null,
      templateContent: this._templateContent.trim() ? this._templateContent : null,
      pdfSettings: this._isPrint ? this._pdfSettings : null,
      hidePrices: this._isPrint ? this._previewHidePrices : false,
    });

    if (!this.#isConnected || requestId !== this.#previewRequestId) return;
    this._isLoadingPreview = false;

    if (error || !data) {
      this._clearPreviewOutput();
      this._previewError =
        error?.message ??
        localizeTerm(this, "merchelloSettings_docPreviewFailed", "Unable to render document preview.");
      return;
    }

    this._clearPreviewOutput();
    const defaultMime = this._isCsvExport ? "text/csv; charset=utf-8" : "application/pdf";
    const defaultFilename = this._isCsvExport ? "Export-Preview.csv" : "Document-Preview.pdf";
    this._previewContentType = data.blob.type || defaultMime;
    this._previewFilename = data.filename || defaultFilename;

    const normalizedType = this._previewContentType.toLowerCase();
    if (normalizedType.includes("text/html")) {
      this._previewHtml = await data.blob.text();
    } else if (normalizedType.includes("text/csv") || normalizedType.includes("text/plain")) {
      this._previewCsv = await data.blob.text();
    } else {
      this._previewObjectUrl = URL.createObjectURL(data.blob);
    }
  }

  private _handleSwitchTab(tab: DocumentTemplateModalTab): void {
    this._activeTab = tab;
    if (tab === "preview" && this._supportsPreviewTab) {
      void this._loadPreview();
    }
  }

  private _handleDownloadPreview(): void {
    if (!this._previewObjectUrl && !this._previewHtml && !this._previewCsv) return;
    let url = this._previewObjectUrl;
    let temporaryUrl: string | null = null;
    if (!url && this._previewHtml) {
      temporaryUrl = URL.createObjectURL(
        new Blob([this._previewHtml], { type: "text/html; charset=utf-8" }),
      );
      url = temporaryUrl;
    } else if (!url && this._previewCsv !== null) {
      temporaryUrl = URL.createObjectURL(
        new Blob([this._previewCsv], { type: "text/csv; charset=utf-8" }),
      );
      url = temporaryUrl;
    }
    if (!url) return;

    const anchor = document.createElement("a");
    anchor.href = url;
    anchor.download = this._previewFilename;
    anchor.setAttribute("data-router-slot", "disabled");
    anchor.click();
    if (temporaryUrl) {
      setTimeout(() => URL.revokeObjectURL(temporaryUrl!), 1000);
    }
  }

  private async _handleSave(): Promise<void> {
    if (this._isSaving || this._isReadOnly) return;

    const trimmedAlias = this._alias.trim().toLowerCase();
    const trimmedName = this._name.trim();
    if (!trimmedAlias || !trimmedName) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloSettings_validationHeadline", "Validation"),
          message: localizeTerm(
            this,
            "merchelloSettings_aliasAndNameRequired",
            "Both Alias and Name are required.",
          ),
        },
      });
      return;
    }

    this._isSaving = true;
    const payload = {
      alias: trimmedAlias,
      name: trimmedName,
      description: this._description.trim() || null,
      templateType: this._templateType,
      entityType: this._entityType,
      outputFormat: this._outputFormat,
      viewPath: this._viewPath.trim() || null,
      templateContent: this._supportsContentTab && this._templateContent.trim() ? this._templateContent : null,
      pdfSettings: this._isPrint ? this._pdfSettings : null,
      isDefault: this._isDefault,
      isEnabled: this._isEnabled,
      sortOrder: Number.parseInt(this._sortOrder, 10) || 0,
    };

    const existingId = this.data?.template?.id;
    const { error } = existingId
      ? await MerchelloApi.updateDocumentTemplate(existingId, payload)
      : await MerchelloApi.createDocumentTemplate(payload);

    if (!this.#isConnected) return;
    this._isSaving = false;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: { headline: localizeTerm(this, "merchelloStatus_error", "Error"), message: error.message },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloSettings_savedHeadline", "Saved"),
        message: existingId
          ? localizeTerm(this, "merchelloSettings_docTemplateUpdated", "Document template updated.")
          : localizeTerm(this, "merchelloSettings_docTemplateCreated", "Document template created."),
      },
    });
    this._isDirty = false;
    this.value = { isSaved: true };
    this.modalContext?.submit();
  }

  private async _handleResetBuiltIn(): Promise<void> {
    if (!this._isBuiltIn || !this.data?.template?.isCustomized || this._isReadOnly || this._isResetting) {
      return;
    }

    const confirmModal = this.#modalManager?.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(
          this,
          "merchelloSettings_resetDocTemplateHeadline",
          "Reset Built-in Template",
        ),
        content: localizeTerm(
          this,
          "merchelloSettings_resetDocTemplateContent",
          'Reset "%0%" back to default Merchello layout and branding settings?',
          this.data.template.name,
        ),
        confirmLabel: localizeTerm(this, "merchelloSettings_resetToDefault", "Reset to Default"),
        color: "danger",
      },
    });

    try {
      await confirmModal?.onSubmit();
    } catch {
      return;
    }

    this._isResetting = true;
    const { error } = await MerchelloApi.resetDocumentTemplate(this.data.template.alias);
    if (!this.#isConnected) return;
    this._isResetting = false;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: { headline: localizeTerm(this, "merchelloStatus_error", "Error"), message: error.message },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloSettings_resetDoneHeadline", "Template Reset"),
        message: localizeTerm(
          this,
          "merchelloSettings_docTemplateResetSuccess",
          "Restored built-in template defaults.",
        ),
      },
    });
    this._isDirty = false;
    this.value = { isSaved: true };
    this.modalContext?.submit();
  }

  private _renderSettingsTab(): unknown {
    const readOnly = this._isReadOnly;
    const builtInLocked = readOnly || this._isBuiltIn;

    const typeOptions = [
      {
        name: localizeTerm(this, "merchelloSettings_templateTypePrintDocument", "Print Document"),
        value: String(DocumentTemplateType.Print),
        selected: this._templateType === DocumentTemplateType.Print,
      },
      {
        name: localizeTerm(this, "merchelloSettings_templateTypeDataExport", "Data Export"),
        value: String(DocumentTemplateType.Export),
        selected: this._templateType === DocumentTemplateType.Export,
      },
    ];

    const entityOptions = [
      {
        name: localizeTerm(this, "merchelloSettings_docEntityInvoice", "Invoice"),
        value: String(DocumentEntityType.Invoice),
        selected: this._entityType === DocumentEntityType.Invoice,
      },
      {
        name: localizeTerm(this, "merchelloSettings_docEntityOrder", "Order"),
        value: String(DocumentEntityType.Order),
        selected: this._entityType === DocumentEntityType.Order,
      },
      {
        name: localizeTerm(this, "merchelloSettings_docEntityShipment", "Shipment"),
        value: String(DocumentEntityType.Shipment),
        selected: this._entityType === DocumentEntityType.Shipment,
      },
    ];

    const formatOptions = this._isPrint
      ? [
          { name: "PDF", value: String(DocumentOutputFormat.Pdf), selected: this._outputFormat === DocumentOutputFormat.Pdf },
          {
            name: localizeTerm(this, "merchelloSettings_formatHtmlDocument", "HTML Document"),
            value: String(DocumentOutputFormat.Html),
            selected: this._outputFormat === DocumentOutputFormat.Html,
          },
        ]
      : [
          { name: "CSV", value: String(DocumentOutputFormat.Csv), selected: this._outputFormat === DocumentOutputFormat.Csv },
          { name: "XML", value: String(DocumentOutputFormat.Xml), selected: this._outputFormat === DocumentOutputFormat.Xml },
          { name: "JSON", value: String(DocumentOutputFormat.Json), selected: this._outputFormat === DocumentOutputFormat.Json },
        ];

    const paperSizeOptions = [
      {
        name: localizeTerm(this, "merchelloSettings_paperSizeA4", "A4 (210 × 297 mm)"),
        value: String(PdfPageSize.A4),
        selected: this._pdfSettings.paperSize === PdfPageSize.A4,
      },
      {
        name: localizeTerm(this, "merchelloSettings_paperSizeLetter", "US Letter (8.5 × 11 in)"),
        value: String(PdfPageSize.Letter),
        selected: this._pdfSettings.paperSize === PdfPageSize.Letter,
      },
      {
        name: localizeTerm(this, "merchelloSettings_paperSizeLegal", "US Legal (8.5 × 14 in)"),
        value: String(PdfPageSize.Legal),
        selected: this._pdfSettings.paperSize === PdfPageSize.Legal,
      },
    ];

    return html`
      <uui-box headline=${localizeTerm(this, "merchelloSettings_docGeneralHeadline", "Template Details")}>
        <div class="form-grid">
          <uui-form-layout-item>
            <uui-label slot="label" required>${localizeTerm(this, "merchelloCommon_name", "Name")}</uui-label>
            <uui-input
              ${umbFocus()}
              label=${localizeTerm(this, "merchelloSettings_templateNameAria", "Template name")}
              .value=${this._name}
              ?disabled=${readOnly}
              placeholder=${localizeTerm(this, "merchelloSettings_templateNamePlaceholder", "ERP XML Export")}
              @input=${(e: Event) => {
                this._name = (e.target as HTMLInputElement).value;
                this._isDirty = true;
              }}></uui-input>
          </uui-form-layout-item>

          <uui-form-layout-item>
            <uui-label slot="label" required>${localizeTerm(this, "merchelloCommon_alias", "Alias")}</uui-label>
            <uui-input
              label=${localizeTerm(this, "merchelloSettings_templateAliasAria", "Template alias")}
              .value=${this._alias}
              ?disabled=${builtInLocked}
              placeholder="gift-receipt-pdf"
              @input=${(e: Event) => {
                this._alias = (e.target as HTMLInputElement).value;
                this._isDirty = true;
              }}></uui-input>
          </uui-form-layout-item>

          <uui-form-layout-item>
            <uui-label slot="label">${localizeTerm(this, "merchelloSettings_templateTypeLabel", "Template Type")}</uui-label>
            <uui-select
              label=${localizeTerm(this, "merchelloSettings_templateTypeLabel", "Template Type")}
              ?disabled=${builtInLocked}
              .options=${typeOptions}
              @change=${(e: Event) => {
                this._handleTemplateTypeChange(Number((e.target as HTMLSelectElement).value) as DocumentTemplateType);
              }}></uui-select>
          </uui-form-layout-item>

          <uui-form-layout-item>
            <uui-label slot="label">${localizeTerm(this, "merchelloSettings_docEntityTypeLabel", "Entity Type")}</uui-label>
            <uui-select
              label=${localizeTerm(this, "merchelloSettings_docEntityTypeLabel", "Entity Type")}
              ?disabled=${builtInLocked}
              .options=${entityOptions}
              @change=${(e: Event) => {
                this._entityType = Number((e.target as HTMLSelectElement).value) as DocumentEntityType;
                this._isDirty = true;
              }}></uui-select>
          </uui-form-layout-item>

          <uui-form-layout-item>
            <uui-label slot="label">${localizeTerm(this, "merchelloSettings_outputFormatLabel", "Output Format")}</uui-label>
            <uui-select
              label=${localizeTerm(this, "merchelloSettings_outputFormatLabel", "Output Format")}
              ?disabled=${builtInLocked}
              .options=${formatOptions}
              @change=${(e: Event) => {
                this._handleOutputFormatChange(Number((e.target as HTMLSelectElement).value) as DocumentOutputFormat);
              }}></uui-select>
          </uui-form-layout-item>

          <uui-form-layout-item>
            <uui-label slot="label">${localizeTerm(this, "merchelloSettings_optionalRazorViewPathLabel", "Optional Razor View Path")}</uui-label>
            <uui-input
              label=${localizeTerm(this, "merchelloSettings_razorViewPathAria", "Razor view path")}
              .value=${this._viewPath}
              ?disabled=${readOnly}
              placeholder="~/Views/Merchello/Print/CustomInvoice.cshtml"
              @input=${(e: Event) => {
                this._viewPath = (e.target as HTMLInputElement).value;
                this._isDirty = true;
              }}></uui-input>
          </uui-form-layout-item>

          <uui-form-layout-item class="full-span">
            <uui-label slot="label">${localizeTerm(this, "merchelloCommon_description", "Description")}</uui-label>
            <uui-input
              label=${localizeTerm(this, "merchelloSettings_templateDescriptionAria", "Template description")}
              .value=${this._description}
              ?disabled=${readOnly}
              placeholder=${localizeTerm(this, "merchelloSettings_optionalDescriptionPlaceholder", "Optional description")}
              @input=${(e: Event) => {
                this._description = (e.target as HTMLInputElement).value;
                this._isDirty = true;
              }}></uui-input>
          </uui-form-layout-item>
        </div>

        <div class="toggle-row">
          <uui-toggle
            label=${localizeTerm(this, "merchelloCommon_enabled", "Enabled")}
            ?disabled=${readOnly}
            .checked=${this._isEnabled}
            @change=${(e: Event) => {
              this._isEnabled = (e.target as HTMLInputElement).checked;
              this._isDirty = true;
            }}></uui-toggle>
          <uui-toggle
            label=${localizeTerm(this, "merchelloCommon_default", "Default")}
            ?disabled=${readOnly}
            .checked=${this._isDefault}
            @change=${(e: Event) => {
              this._isDefault = (e.target as HTMLInputElement).checked;
              this._isDirty = true;
            }}></uui-toggle>
        </div>
      </uui-box>

      ${this._isPdfPrint
        ? html`
            <uui-box headline=${localizeTerm(this, "merchelloSettings_pdfBrandingHeadline", "PDF Branding & Page Layout")}>
              <div class="form-grid">
                <uui-form-layout-item>
                  <uui-label slot="label">${localizeTerm(this, "merchelloSettings_pdfPaperSizeLabel", "Paper Size")}</uui-label>
                  <uui-select
                    label=${localizeTerm(this, "merchelloSettings_pdfPaperSizeLabel", "Paper Size")}
                    ?disabled=${readOnly}
                    .options=${paperSizeOptions}
                    @change=${(e: Event) =>
                      this._updatePdfSettings({
                        paperSize: Number((e.target as HTMLSelectElement).value) as PdfPageSize,
                      })}></uui-select>
                </uui-form-layout-item>

                <uui-form-layout-item>
                  <uui-label slot="label">${localizeTerm(this, "merchelloSettings_pdfDocumentTitleLabel", "Document Title Override")}</uui-label>
                  <uui-input
                    label=${localizeTerm(this, "merchelloSettings_pdfDocumentTitleLabel", "Document Title Override")}
                    .value=${this._pdfSettings.documentTitle ?? ""}
                    ?disabled=${readOnly}
                    placeholder=${localizeTerm(this, "merchelloSettings_pdfDocumentTitlePlaceholder", "e.g., TAX INVOICE, PROFORMA, PACKING SLIP")}
                    @input=${(e: Event) =>
                      this._updatePdfSettings({
                        documentTitle: (e.target as HTMLInputElement).value || null,
                      })}></uui-input>
                </uui-form-layout-item>

                <uui-form-layout-item>
                  <uui-label slot="label">${localizeTerm(this, "merchelloSettings_pdfAccentColorLabel", "Accent Colour")}</uui-label>
                  <div class="color-row">
                    <input
                      type="color"
                      class="color-swatch"
                      aria-label=${localizeTerm(this, "merchelloSettings_pdfAccentColorLabel", "Accent Colour")}
                      .value=${this._getSafeColorInputValue(this._pdfSettings.accentColorHex, "#1d4ed8")}
                      ?disabled=${readOnly}
                      @input=${(e: Event) =>
                        this._updatePdfSettings({
                          accentColorHex: (e.target as HTMLInputElement).value,
                        })} />
                    <uui-input
                      label=${localizeTerm(this, "merchelloSettings_pdfAccentColorLabel", "Accent Colour")}
                      .value=${this._pdfSettings.accentColorHex ?? ""}
                      ?disabled=${readOnly}
                      placeholder="#1D4ED8"
                      @input=${(e: Event) =>
                        this._updatePdfSettings({
                          accentColorHex: (e.target as HTMLInputElement).value || null,
                        })}></uui-input>
                    ${this._pdfSettings.accentColorHex && !readOnly
                      ? html`
                          <uui-button
                            compact
                            look="secondary"
                            label=${localizeTerm(this, "merchelloCommon_clear", "Clear")}
                            @click=${() => this._updatePdfSettings({ accentColorHex: null })}>
                            ${localizeTerm(this, "merchelloCommon_clear", "Clear")}
                          </uui-button>
                        `
                      : nothing}
                  </div>
                </uui-form-layout-item>

                <uui-form-layout-item>
                  <uui-label slot="label">${localizeTerm(this, "merchelloSettings_pdfTaxRegIdLabel", "Tax / VAT Registration ID Override")}</uui-label>
                  <uui-input
                    label=${localizeTerm(this, "merchelloSettings_pdfTaxRegIdLabel", "Tax / VAT Registration ID Override")}
                    .value=${this._pdfSettings.taxRegistrationNumber ?? ""}
                    ?disabled=${readOnly}
                    placeholder=${localizeTerm(this, "merchelloSettings_pdfTaxRegIdPlaceholder", "Leave empty to use Store Settings")}
                    @input=${(e: Event) =>
                      this._updatePdfSettings({
                        taxRegistrationNumber: (e.target as HTMLInputElement).value || null,
                      })}></uui-input>
                </uui-form-layout-item>

                <uui-form-layout-item class="full-span">
                  <uui-label slot="label">${localizeTerm(this, "merchelloSettings_pdfLogoOverrideLabel", "Logo Override")}</uui-label>
                  <div class="media-picker-row">
                    ${this._pdfSettings.logoMediaKey
                      ? html`
                          <div class="logo-thumb">
                            <umb-imaging-thumbnail
                              .unique=${this._pdfSettings.logoMediaKey}
                              .width=${48}
                              .height=${48}
                              icon="icon-picture"></umb-imaging-thumbnail>
                          </div>
                        `
                      : nothing}
                    <uui-button
                      look="secondary"
                      label=${localizeTerm(this, "merchelloSettings_chooseLogo", "Choose Logo")}
                      ?disabled=${readOnly}
                      @click=${this._handlePickLogo}>
                      <uui-icon name="icon-picture"></uui-icon>
                      ${this._pdfSettings.logoMediaKey
                        ? localizeTerm(this, "merchelloSettings_changeLogo", "Change Logo")
                        : localizeTerm(this, "merchelloSettings_chooseLogo", "Choose Logo")}
                    </uui-button>
                    ${this._pdfSettings.logoMediaKey && !readOnly
                      ? html`
                          <uui-button
                            look="secondary"
                            color="danger"
                            label=${localizeTerm(this, "merchelloCommon_remove", "Remove")}
                            @click=${() => this._updatePdfSettings({ logoMediaKey: null })}>
                            ${localizeTerm(this, "merchelloCommon_remove", "Remove")}
                          </uui-button>
                        `
                      : html`
                          <span class="field-hint">
                            ${localizeTerm(
                              this,
                              "merchelloSettings_pdfLogoFallbackHint",
                              "Falls back to Store Settings Logo when empty.",
                            )}
                          </span>
                        `}
                  </div>
                </uui-form-layout-item>

                <uui-form-layout-item class="full-span">
                  <uui-label slot="label">${localizeTerm(this, "merchelloSettings_pdfCustomHeaderLabel", "Custom Header Text")}</uui-label>
                  <uui-textarea
                    label=${localizeTerm(this, "merchelloSettings_pdfCustomHeaderLabel", "Custom Header Text")}
                    .value=${this._pdfSettings.customHeaderText ?? ""}
                    ?disabled=${readOnly}
                    placeholder=${localizeTerm(this, "merchelloSettings_pdfCustomHeaderPlaceholder", "Optional banner or legal notice printed below the header...")}
                    @input=${(e: Event) =>
                      this._updatePdfSettings({
                        customHeaderText: (e.target as HTMLTextAreaElement).value || null,
                      })}></uui-textarea>
                </uui-form-layout-item>

                <uui-form-layout-item class="full-span">
                  <uui-label slot="label">${localizeTerm(this, "merchelloSettings_pdfBankDetailsLabel", "Bank / Payment Details")}</uui-label>
                  <uui-textarea
                    label=${localizeTerm(this, "merchelloSettings_pdfBankDetailsLabel", "Bank / Payment Details")}
                    .value=${this._pdfSettings.bankDetails ?? ""}
                    ?disabled=${readOnly}
                    placeholder=${localizeTerm(this, "merchelloSettings_pdfBankDetailsPlaceholder", "Account Name, IBAN, Sort Code / Routing Number, SWIFT/BIC...")}
                    @input=${(e: Event) =>
                      this._updatePdfSettings({
                        bankDetails: (e.target as HTMLTextAreaElement).value || null,
                      })}></uui-textarea>
                </uui-form-layout-item>

                <uui-form-layout-item class="full-span">
                  <uui-label slot="label">${localizeTerm(this, "merchelloSettings_pdfCustomFooterLabel", "Custom Footer Text")}</uui-label>
                  <uui-textarea
                    label=${localizeTerm(this, "merchelloSettings_pdfCustomFooterLabel", "Custom Footer Text")}
                    .value=${this._pdfSettings.customFooterText ?? ""}
                    ?disabled=${readOnly}
                    placeholder=${localizeTerm(this, "merchelloSettings_pdfCustomFooterPlaceholder", "Registered company number, return policy, or payment terms...")}
                    @input=${(e: Event) =>
                      this._updatePdfSettings({
                        customFooterText: (e.target as HTMLTextAreaElement).value || null,
                      })}></uui-textarea>
                </uui-form-layout-item>
              </div>
            </uui-box>

            <uui-box headline=${localizeTerm(this, "merchelloSettings_pdfColumnsAndSectionsHeadline", "Columns & Sections")}>
              <div class="checkbox-grid">
                ${this._renderPdfToggle("showLogo", localizeTerm(this, "merchelloSettings_pdfShowLogo", "Show Logo"))}
                ${this._renderPdfToggle("showTaxRegistrationNumber", localizeTerm(this, "merchelloSettings_pdfShowTaxId", "Show Tax / VAT ID"))}
                ${this._renderPdfToggle("showStatusStamp", localizeTerm(this, "merchelloSettings_pdfShowStatusStamp", "Show Payment Status Stamp"))}
                ${this._renderPdfToggle("showAddresses", localizeTerm(this, "merchelloSettings_pdfShowAddresses", "Show Billing & Shipping Addresses"))}
                ${this._renderPdfToggle("showOrderMeta", localizeTerm(this, "merchelloSettings_pdfShowOrderMeta", "Show Order Metadata"))}
                ${this._renderPdfToggle("showTotals", localizeTerm(this, "merchelloSettings_pdfShowTotals", "Show Totals Summary"))}
                ${this._renderPdfToggle("showSkuColumn", localizeTerm(this, "merchelloSettings_pdfShowSkuCol", "SKU Column"))}
                ${this._renderPdfToggle("showQuantityColumn", localizeTerm(this, "merchelloSettings_pdfShowQtyCol", "Quantity Column"))}
                ${this._renderPdfToggle("showUnitPriceColumn", localizeTerm(this, "merchelloSettings_pdfShowUnitPriceCol", "Unit Price Column"))}
                ${this._renderPdfToggle("showTaxColumn", localizeTerm(this, "merchelloSettings_pdfShowTaxCol", "Tax % Column"))}
                ${this._renderPdfToggle("showLineTotalColumn", localizeTerm(this, "merchelloSettings_pdfShowLineTotalCol", "Line Total Column"))}
              </div>
            </uui-box>
          `
        : this._isHtmlPrint
          ? html`
              <uui-box headline=${localizeTerm(this, "merchelloSettings_htmlDocumentBlocksHeadline", "HTML Document Blocks & Details")}>
                <div class="form-grid">
                  <uui-form-layout-item class="full-span">
                    <uui-label slot="label">${localizeTerm(this, "merchelloSettings_pdfBankDetailsLabel", "Bank / Payment Details")}</uui-label>
                    <uui-textarea
                      label=${localizeTerm(this, "merchelloSettings_pdfBankDetailsLabel", "Bank / Payment Details")}
                      .value=${this._pdfSettings.bankDetails ?? ""}
                      ?disabled=${readOnly}
                      placeholder=${localizeTerm(this, "merchelloSettings_pdfBankDetailsPlaceholder", "Account Name, IBAN, Sort Code / Routing Number, SWIFT/BIC...")}
                      @input=${(e: Event) =>
                        this._updatePdfSettings({
                          bankDetails: (e.target as HTMLTextAreaElement).value || null,
                        })}></uui-textarea>
                  </uui-form-layout-item>
                </div>
              </uui-box>

              <uui-box headline=${localizeTerm(this, "merchelloSettings_pdfColumnsAndSectionsHeadline", "Columns & Sections")}>
                <div class="checkbox-grid">
                  ${this._renderPdfToggle("showAddresses", localizeTerm(this, "merchelloSettings_pdfShowAddresses", "Show Billing & Shipping Addresses"))}
                  ${this._renderPdfToggle("showOrderMeta", localizeTerm(this, "merchelloSettings_pdfShowOrderMeta", "Show Order Metadata"))}
                  ${this._renderPdfToggle("showTotals", localizeTerm(this, "merchelloSettings_pdfShowTotals", "Show Totals Summary"))}
                  ${this._renderPdfToggle("showSkuColumn", localizeTerm(this, "merchelloSettings_pdfShowSkuCol", "SKU Column"))}
                  ${this._renderPdfToggle("showQuantityColumn", localizeTerm(this, "merchelloSettings_pdfShowQtyCol", "Quantity Column"))}
                  ${this._renderPdfToggle("showUnitPriceColumn", localizeTerm(this, "merchelloSettings_pdfShowUnitPriceCol", "Unit Price Column"))}
                  ${this._renderPdfToggle("showTaxColumn", localizeTerm(this, "merchelloSettings_pdfShowTaxCol", "Tax % Column"))}
                  ${this._renderPdfToggle("showLineTotalColumn", localizeTerm(this, "merchelloSettings_pdfShowLineTotalCol", "Line Total Column"))}
                </div>
              </uui-box>
            `
          : nothing}
    `;
  }

  private _renderPdfToggle(
    key: keyof Pick<
      DocumentTemplatePdfSettingsDto,
      | "showLogo"
      | "showTaxRegistrationNumber"
      | "showStatusStamp"
      | "showAddresses"
      | "showOrderMeta"
      | "showTotals"
      | "showSkuColumn"
      | "showQuantityColumn"
      | "showUnitPriceColumn"
      | "showTaxColumn"
      | "showLineTotalColumn"
    >,
    label: string,
  ): unknown {
    return html`
      <uui-checkbox
        label=${label}
        ?disabled=${this._isReadOnly}
        .checked=${Boolean(this._pdfSettings[key])}
        @change=${(e: Event) =>
          this._updatePdfSettings({ [key]: (e.target as HTMLInputElement).checked })}>
        ${label}
      </uui-checkbox>
    `;
  }

  private _renderContentTab(): unknown {
    const readOnly = this._isReadOnly;

    if (!this._supportsContentTab) {
      return html`
        <uui-box headline=${localizeTerm(this, "merchelloSettings_docTabContent", "Template Content")}>
          <p class="intro-note">
            ${localizeTerm(
              this,
              "merchelloSettings_docStructuredExportNotice",
              "XML and JSON export templates use structured serialization or an optional Razor View path configured under Settings & Layout.",
            )}
          </p>
        </uui-box>
      `;
    }

    if (this._isCsvExport) {
      return html`
        <uui-box headline=${localizeTerm(this, "merchelloSettings_csvColumnsHeadline", "Custom CSV Columns")}>
          <p class="intro-note">
            ${localizeTerm(
              this,
              "merchelloSettings_csvColumnsIntro",
              "Specify comma-separated column names to control CSV export output. Leave empty to export all standard columns.",
            )}
          </p>
          ${!readOnly
            ? html`
                <div class="preset-bar">
                  <uui-button
                    compact
                    look="secondary"
                    label=${localizeTerm(this, "merchelloSettings_csvPresetAccounting", "Accounting Summary")}
                    @click=${() =>
                      void this._applyTemplatePreset(
                        CSV_PRESET_ACCOUNTING,
                        localizeTerm(this, "merchelloSettings_replaceTemplateContentHeadline", "Replace Template Content"),
                        localizeTerm(
                          this,
                          "merchelloSettings_replaceCsvColumnsContent",
                          "Applying this preset will replace your current CSV column list.",
                        ),
                        localizeTerm(this, "merchelloSettings_applyPresetConfirm", "Apply Preset"),
                      )}>
                    ${localizeTerm(this, "merchelloSettings_csvPresetAccounting", "Accounting Summary")}
                  </uui-button>
                  <uui-button
                    compact
                    look="secondary"
                    label=${localizeTerm(this, "merchelloSettings_csvPresetFulfilment", "Fulfilment Dispatch")}
                    @click=${() =>
                      void this._applyTemplatePreset(
                        CSV_PRESET_FULFILMENT,
                        localizeTerm(this, "merchelloSettings_replaceTemplateContentHeadline", "Replace Template Content"),
                        localizeTerm(
                          this,
                          "merchelloSettings_replaceCsvColumnsContent",
                          "Applying this preset will replace your current CSV column list.",
                        ),
                        localizeTerm(this, "merchelloSettings_applyPresetConfirm", "Apply Preset"),
                      )}>
                    ${localizeTerm(this, "merchelloSettings_csvPresetFulfilment", "Fulfilment Dispatch")}
                  </uui-button>
                  ${this._templateContent.trim()
                    ? html`
                        <uui-button
                          compact
                          look="secondary"
                          color="danger"
                          label=${localizeTerm(this, "merchelloCommon_clear", "Clear")}
                          @click=${() =>
                            void this._applyTemplatePreset(
                              "",
                              localizeTerm(this, "merchelloSettings_clearCsvColumnsHeadline", "Clear Custom CSV Columns"),
                              localizeTerm(
                                this,
                                "merchelloSettings_clearCsvColumnsContent",
                                "Clearing this field removes your custom column list and reverts to exporting all standard columns.",
                              ),
                              localizeTerm(this, "merchelloCommon_clear", "Clear"),
                            )}>
                          ${localizeTerm(this, "merchelloCommon_clear", "Clear")}
                        </uui-button>
                      `
                    : nothing}
                </div>
                <div class="token-chips">
                  ${this._csvColumns.map(
                    (col) => html`
                      <button
                        type="button"
                        class="token-chip"
                        @click=${() => this._appendCsvColumn(col)}>
                        <code>${col}</code>
                      </button>
                    `,
                  )}
                </div>
              `
            : nothing}
          <textarea
            id="doc-template-content"
            class="template-textarea"
            rows="6"
            aria-label=${localizeTerm(this, "merchelloSettings_csvColumnsTextareaAria", "Custom CSV columns")}
            ?disabled=${readOnly}
            .value=${this._templateContent}
            placeholder="InvoiceNumber, DateCreatedUtc, CustomerName, CurrencyCode, Total"
            @input=${(e: Event) => {
              this._templateContent = (e.target as HTMLTextAreaElement).value;
              this._isDirty = true;
            }}></textarea>
        </uui-box>
      `;
    }

    const blockTokens = this._tokens.filter((t) => t.isBlock);
    const scalarTokens = this._tokens.filter((t) => !t.isBlock);
    const contentHeadline = this._isHtmlPrint
      ? localizeTerm(this, "merchelloSettings_docTemplateContentHtmlHeadline", "Custom Template Content (HTML)")
      : localizeTerm(this, "merchelloSettings_docTemplateContentHeadline", "Custom Template Content (HTML → PDF)");
    const contentIntro = this._isHtmlPrint
      ? localizeTerm(
          this,
          "merchelloSettings_docTemplateContentHtmlIntro",
          "Add clean HTML with {{token}} and {{block:...}} placeholders to customize the printed HTML document layout, or leave empty to use the built-in layout or Razor view.",
        )
      : localizeTerm(
          this,
          "merchelloSettings_docTemplateContentIntro",
          "Leave empty to render the native structured PDF layout using your Settings & Layout options. Add clean HTML with {{token}} and {{block:...}} placeholders to fully customize the document layout (rendered directly to PDF).",
        );

    return html`
      <uui-box headline=${contentHeadline}>
        <p class="intro-note">${contentIntro}</p>

        ${!readOnly
          ? html`
              <div class="preset-bar">
                <uui-button
                  compact
                  look="secondary"
                  label=${localizeTerm(this, "merchelloSettings_docPresetInvoice", "Starter: Invoice")}
                  @click=${() =>
                    void this._applyTemplatePreset(
                      PRINT_STARTER_PRESETS.invoice,
                      localizeTerm(this, "merchelloSettings_replaceTemplateContentHeadline", "Replace Template Content"),
                      localizeTerm(
                        this,
                        "merchelloSettings_replaceTemplateContentMessage",
                        "Loading this starter layout will overwrite your current custom template HTML.",
                      ),
                      localizeTerm(this, "merchelloSettings_applyPresetConfirm", "Apply Preset"),
                    )}>
                  ${localizeTerm(this, "merchelloSettings_docPresetInvoice", "Starter: Invoice")}
                </uui-button>
                <uui-button
                  compact
                  look="secondary"
                  label=${localizeTerm(this, "merchelloSettings_docPresetPackingSlip", "Starter: Packing Slip")}
                  @click=${() =>
                    void this._applyTemplatePreset(
                      PRINT_STARTER_PRESETS.packingSlip,
                      localizeTerm(this, "merchelloSettings_replaceTemplateContentHeadline", "Replace Template Content"),
                      localizeTerm(
                        this,
                        "merchelloSettings_replaceTemplateContentMessage",
                        "Loading this starter layout will overwrite your current custom template HTML.",
                      ),
                      localizeTerm(this, "merchelloSettings_applyPresetConfirm", "Apply Preset"),
                    )}>
                  ${localizeTerm(this, "merchelloSettings_docPresetPackingSlip", "Starter: Packing Slip")}
                </uui-button>
                <uui-button
                  compact
                  look="secondary"
                  label=${localizeTerm(this, "merchelloSettings_docPresetGiftReceipt", "Starter: Gift Receipt")}
                  @click=${() =>
                    void this._applyTemplatePreset(
                      PRINT_STARTER_PRESETS.giftReceipt,
                      localizeTerm(this, "merchelloSettings_replaceTemplateContentHeadline", "Replace Template Content"),
                      localizeTerm(
                        this,
                        "merchelloSettings_replaceTemplateContentMessage",
                        "Loading this starter layout will overwrite your current custom template HTML.",
                      ),
                      localizeTerm(this, "merchelloSettings_applyPresetConfirm", "Apply Preset"),
                    )}>
                  ${localizeTerm(this, "merchelloSettings_docPresetGiftReceipt", "Starter: Gift Receipt")}
                </uui-button>
                ${this._templateContent.trim()
                  ? html`
                      <uui-button
                        compact
                        look="secondary"
                        color="danger"
                        label=${localizeTerm(this, "merchelloSettings_useStructuredDefault", "Use Native Layout")}
                        @click=${() =>
                          void this._applyTemplatePreset(
                            "",
                            localizeTerm(this, "merchelloSettings_useNativeLayoutHeadline", "Switch to Native Layout"),
                            localizeTerm(
                              this,
                              "merchelloSettings_useNativeLayoutContent",
                              "Switching to the native layout clears your custom template HTML.",
                            ),
                            localizeTerm(this, "merchelloSettings_useStructuredDefault", "Use Native Layout"),
                          )}>
                        ${localizeTerm(this, "merchelloSettings_useStructuredDefault", "Use Native Layout")}
                      </uui-button>
                    `
                  : nothing}
              </div>
            `
          : nothing}

        <textarea
          id="doc-template-content"
          class="template-textarea"
          rows="14"
          aria-label=${localizeTerm(this, "merchelloSettings_docTemplateContentTextareaAria", "Custom template HTML content")}
          ?disabled=${readOnly}
          .value=${this._templateContent}
          placeholder=${localizeTerm(
            this,
            "merchelloSettings_docTemplateContentPlaceholder",
            "Leave blank for native structured PDF, or enter HTML with {{invoice.invoiceNumber}} and {{block:lineItems}}...",
          )}
          @input=${(e: Event) => {
            this._templateContent = (e.target as HTMLTextAreaElement).value;
            this._isDirty = true;
          }}></textarea>

        ${blockTokens.length > 0
          ? html`
              <div class="token-group">
                <h5>${localizeTerm(this, "merchelloSettings_docBlocksGroup", "Structured Blocks")}</h5>
                <div class="token-chips">
                  ${blockTokens.map(
                    (token) => html`
                      <button
                        type="button"
                        class="token-chip block-chip"
                        title=${token.description}
                        ?disabled=${readOnly}
                        @click=${() => this._insertIntoContent(token.token)}>
                        <code>${token.token}</code>
                      </button>
                    `,
                  )}
                </div>
              </div>
            `
          : nothing}

        ${scalarTokens.length > 0
          ? html`
              <div class="token-group">
                <h5>${localizeTerm(this, "merchelloSettings_docTokensGroup", "Available Tokens")}</h5>
                <div class="token-chips">
                  ${scalarTokens.map(
                    (token) => html`
                      <button
                        type="button"
                        class="token-chip"
                        title=${`${token.label} — ${token.description}`}
                        ?disabled=${readOnly}
                        @click=${() => this._insertIntoContent(token.token)}>
                        <code>${token.token}</code>
                      </button>
                    `,
                  )}
                </div>
              </div>
            `
          : nothing}
      </uui-box>
    `;
  }

  private _renderPreviewTab(): unknown {
    return html`
      <uui-box headline=${localizeTerm(this, "merchelloSettings_docLivePreviewHeadline", "Live Sample Preview")}>
        <div class="preview-toolbar">
          ${this._isPrint
            ? html`
                <uui-checkbox
                  label=${localizeTerm(this, "merchelloSettings_docPreviewHidePrices", "Hide Prices (Gift / Packing Slip)")}
                  .checked=${this._previewHidePrices}
                  @change=${(e: Event) => {
                    this._previewHidePrices = (e.target as HTMLInputElement).checked;
                    void this._loadPreview();
                  }}>
                  ${localizeTerm(this, "merchelloSettings_docPreviewHidePrices", "Hide Prices (Gift / Packing Slip)")}
                </uui-checkbox>
              `
            : html`<span></span>`}
          <div class="preview-actions">
            <uui-button
              compact
              look="secondary"
              label=${localizeTerm(this, "merchelloCommon_refresh", "Refresh")}
              ?disabled=${this._isLoadingPreview}
              @click=${() => void this._loadPreview()}>
              <uui-icon name="icon-refresh"></uui-icon>
              ${localizeTerm(this, "merchelloCommon_refresh", "Refresh")}
            </uui-button>
            ${this._previewObjectUrl || this._previewHtml || this._previewCsv !== null
              ? html`
                  <uui-button
                    compact
                    look="secondary"
                    label=${localizeTerm(this, "merchelloSettings_downloadSample", "Download Sample")}
                    @click=${this._handleDownloadPreview}>
                    <uui-icon name="icon-download"></uui-icon>
                    ${localizeTerm(this, "merchelloSettings_downloadSample", "Download Sample")}
                  </uui-button>
                `
              : nothing}
          </div>
        </div>

        ${this._previewError
          ? html`
              <div class="preview-error" role="alert">
                <uui-icon name="icon-alert"></uui-icon>
                <span>${this._previewError}</span>
              </div>
            `
          : nothing}

        <div class="preview-shell">
          ${this._isLoadingPreview
            ? html`<div class="preview-loading"><uui-loader></uui-loader></div>`
            : nothing}
          ${this._previewObjectUrl
            ? html`
                <iframe
                  class="preview-frame"
                  title=${localizeTerm(this, "merchelloSettings_docLivePreviewHeadline", "Live Sample Preview")}
                  .src=${this._previewObjectUrl}></iframe>
              `
            : this._previewHtml
              ? html`
                  <iframe
                    class="preview-frame"
                    sandbox=""
                    title=${localizeTerm(this, "merchelloSettings_docLivePreviewHeadline", "Live Sample Preview")}
                    .srcdoc=${this._previewHtml}></iframe>
                `
              : this._previewCsv !== null
                ? html`<pre class="csv-preview-pre">${this._previewCsv}</pre>`
                : nothing}
        </div>
      </uui-box>
    `;
  }

  override render() {
    const headline = this._isBuiltIn
      ? localizeTerm(
          this,
          "merchelloSettings_customizeBuiltInTitle",
          "Customize %0%",
          this.data?.template?.name ?? "",
        )
      : this._isEditing
        ? localizeTerm(this, "merchelloSettings_editDocTemplateTitle", "Edit Document Template")
        : localizeTerm(this, "merchelloSettings_newDocTemplateTitle", "New Custom Document Template");

    return html`
      <umb-body-layout headline=${headline}>
        ${this.#missingChoices.render()}
        <div class="modal-tabs">
          <uui-tab-group>
            <uui-tab
              label=${localizeTerm(this, "merchelloSettings_docTabSettings", "Settings & Layout")}
              ?active=${this._activeTab === "settings"}
              @click=${() => this._handleSwitchTab("settings")}>
              ${localizeTerm(this, "merchelloSettings_docTabSettings", "Settings & Layout")}
            </uui-tab>
            ${this._supportsContentTab
              ? html`
                  <uui-tab
                    label=${localizeTerm(this, "merchelloSettings_docTabContent", "Template Content")}
                    ?active=${this._activeTab === "content"}
                    @click=${() => this._handleSwitchTab("content")}>
                    ${localizeTerm(this, "merchelloSettings_docTabContent", "Template Content")}
                    ${this._templateContent.trim()
                      ? html`<uui-badge slot="extra" color="positive">✓</uui-badge>`
                      : nothing}
                  </uui-tab>
                `
              : nothing}
            ${this._supportsPreviewTab
              ? html`
                  <uui-tab
                    label=${localizeTerm(this, "merchelloCommon_preview", "Preview")}
                    ?active=${this._activeTab === "preview"}
                    @click=${() => this._handleSwitchTab("preview")}>
                    ${localizeTerm(this, "merchelloCommon_preview", "Preview")}
                  </uui-tab>
                `
              : nothing}
          </uui-tab-group>
        </div>

        <div class="modal-body-content">
          ${this._activeTab === "settings"
            ? this._renderSettingsTab()
            : this._activeTab === "content"
              ? this._renderContentTab()
              : this._renderPreviewTab()}
        </div>

        <div slot="actions" class="modal-footer-actions">
          ${this._isBuiltIn && this.data?.template?.isCustomized && !this._isReadOnly
            ? html`
                <uui-button
                  look="secondary"
                  color="danger"
                  label=${localizeTerm(this, "merchelloSettings_resetToDefault", "Reset to Default")}
                  ?disabled=${this._isResetting || this._isSaving}
                  @click=${this._handleResetBuiltIn}>
                  ${localizeTerm(this, "merchelloSettings_resetToDefault", "Reset to Default")}
                </uui-button>
              `
            : nothing}
          <uui-button
            look="secondary"
            label=${localizeTerm(this, "merchelloCommon_close", "Close")}
            @click=${() => void this._handleClose()}>
            ${localizeTerm(this, "merchelloCommon_close", "Close")}
          </uui-button>
          ${!this._isReadOnly
            ? html`
                <uui-button
                  look="primary"
                  color="positive"
                  label=${localizeTerm(this, "merchelloSettings_saveTemplateAria", "Save Template")}
                  ?disabled=${this._isSaving || this._isResetting}
                  @click=${this._handleSave}>
                  ${this._isSaving
                    ? localizeTerm(this, "merchelloCommon_saving", "Saving...")
                    : localizeTerm(this, "merchelloCommon_save", "Save")}
                </uui-button>
              `
            : nothing}
        </div>
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    modalLayoutStyles,
    tabBadgeStyles,
    css`
      :host {
        display: block;
      }

      .modal-tabs {
        margin-bottom: var(--uui-size-space-4);
        border-bottom: 1px solid var(--uui-color-border);
      }

      .modal-body-content {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-4);
      }

      .form-grid {
        display: grid;
        grid-template-columns: repeat(2, minmax(0, 1fr));
        gap: var(--uui-size-space-4);
      }

      .form-grid .full-span {
        grid-column: 1 / -1;
      }

      .form-grid uui-input,
      .form-grid uui-select,
      .form-grid uui-textarea {
        width: 100%;
      }

      .toggle-row {
        display: flex;
        gap: var(--uui-size-space-5);
        flex-wrap: wrap;
        margin-top: var(--uui-size-space-4);
      }

      .color-row {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
      }

      .color-swatch {
        width: 36px;
        height: 36px;
        padding: 2px;
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        background: transparent;
        cursor: pointer;
        flex-shrink: 0;
      }

      .media-picker-row {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-3);
        flex-wrap: wrap;
      }

      .logo-thumb {
        width: 48px;
        height: 48px;
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        overflow: hidden;
        display: flex;
        align-items: center;
        justify-content: center;
        background: var(--uui-color-surface-alt);
      }

      .logo-thumb umb-imaging-thumbnail {
        width: 100%;
        height: 100%;
      }

      .field-hint,
      .intro-note {
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text-alt);
        margin: 0 0 var(--uui-size-space-3) 0;
      }

      .checkbox-grid {
        display: grid;
        grid-template-columns: repeat(auto-fit, minmax(210px, 1fr));
        gap: var(--uui-size-space-3);
      }

      .preset-bar {
        display: flex;
        flex-wrap: wrap;
        gap: var(--uui-size-space-2);
        margin-bottom: var(--uui-size-space-3);
      }

      .template-textarea {
        width: 100%;
        min-height: 220px;
        padding: var(--uui-size-space-3);
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-surface);
        color: var(--uui-color-text);
        font-family: ui-monospace, SFMono-Regular, Menlo, Monaco, Consolas, monospace;
        font-size: 0.85rem;
        line-height: 1.5;
        resize: vertical;
        box-sizing: border-box;
      }

      .token-group {
        margin-top: var(--uui-size-space-4);
      }

      .token-group h5 {
        margin: 0 0 var(--uui-size-space-2) 0;
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text-alt);
        text-transform: uppercase;
        letter-spacing: 0.03em;
      }

      .token-chips {
        display: flex;
        flex-wrap: wrap;
        gap: var(--uui-size-space-2);
        margin-bottom: var(--uui-size-space-3);
      }

      .token-chip {
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-surface-alt);
        color: var(--uui-color-text);
        padding: 4px 8px;
        font-size: 0.78rem;
        cursor: pointer;
      }

      .token-chip:hover:not(:disabled) {
        border-color: var(--uui-color-interactive);
        background: var(--uui-color-surface-emphasis);
      }

      .token-chip.block-chip {
        border-color: var(--uui-color-interactive);
      }

      .preview-toolbar {
        display: flex;
        align-items: center;
        justify-content: space-between;
        gap: var(--uui-size-space-3);
        flex-wrap: wrap;
        margin-bottom: var(--uui-size-space-3);
      }

      .preview-actions {
        display: flex;
        gap: var(--uui-size-space-2);
      }

      .preview-error {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        padding: var(--uui-size-space-3);
        margin-bottom: var(--uui-size-space-3);
        border-radius: var(--uui-border-radius);
        border: 1px solid var(--uui-color-danger);
        color: var(--uui-color-danger);
        font-size: var(--uui-type-small-size);
      }

      .preview-shell {
        position: relative;
        min-height: 600px;
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-surface-alt);
        overflow: hidden;
      }

      .preview-loading {
        position: absolute;
        inset: 0;
        display: flex;
        align-items: center;
        justify-content: center;
        background: color-mix(in srgb, var(--uui-color-surface) 75%, transparent);
        z-index: 2;
      }

      .preview-frame {
        width: 100%;
        height: 640px;
        border: none;
        background: #ffffff;
      }

      .csv-preview-pre {
        margin: 0;
        padding: var(--uui-size-space-4);
        min-height: 240px;
        max-height: 640px;
        overflow: auto;
        font-family: ui-monospace, SFMono-Regular, Menlo, Monaco, Consolas, monospace;
        font-size: 0.8125rem;
        line-height: 1.5;
        color: var(--uui-color-text);
        background: var(--uui-color-surface);
        white-space: pre;
      }

      .modal-footer-actions {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
      }

      @media (max-width: 767px) {
        .form-grid {
          grid-template-columns: 1fr;
        }
      }
    `,
  ];
}

export default MerchelloDocumentTemplateModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-document-template-modal": MerchelloDocumentTemplateModalElement;
  }
}
