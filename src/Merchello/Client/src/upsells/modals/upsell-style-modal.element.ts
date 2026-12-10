import { css, html, keyed } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement, UMB_MODAL_MANAGER_CONTEXT, UMB_CONFIRM_MODAL } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { getCurrencyCode, getCurrencySymbol, getStoreSettings, subscribeStoreSettings } from "@api/store-settings.js";
import { formatCurrency } from "@shared/utils/formatting.js";
import type {
  UpsellDisplayStylesDto,
  UpsellElementStyleDto,
  UpsellSurfaceStyleDto,
} from "@upsells/types/upsell.types.js";
import type {
  UpsellStyleModalData,
  UpsellStyleModalValue,
} from "@upsells/modals/upsell-style-modal.token.js";
import { localizeTerm } from "@localization/utils/localize.js";

type UpsellSurfaceKey = keyof UpsellDisplayStylesDto;
type UpsellElementKey = keyof UpsellSurfaceStyleDto;

interface SurfaceDefinition {
  key: UpsellSurfaceKey;
  label: string;
  description: string;
}

interface ElementDefinition {
  key: UpsellElementKey;
  label: string;
}

const SURFACE_KEYS: UpsellSurfaceKey[] = [
  "checkoutInline",
  "checkoutInterstitial",
  "orderBump",
  "postPurchase",
  "basket",
  "productPage",
  "confirmation",
  "email",
];

const ELEMENT_KEYS: UpsellElementKey[] = [
  "container",
  "heading",
  "message",
  "productCard",
  "productName",
  "productDescription",
  "productPrice",
  "badge",
  "button",
  "secondaryButton",
  "variantSelector",
  "statusText",
];

function getSurfaceDefinitions(host: object | undefined): SurfaceDefinition[] {
  return [
    {
      key: "checkoutInline",
      label: localizeTerm(host, "merchelloUpsells_surfaceCheckoutInline", "Checkout Inline"),
      description: localizeTerm(host, "merchelloUpsells_surfaceCheckoutInlineDescription", "Collapsed/expandable inline checkout offers."),
    },
    {
      key: "checkoutInterstitial",
      label: localizeTerm(host, "merchelloUpsells_surfaceCheckoutInterstitial", "Checkout Interstitial"),
      description: localizeTerm(host, "merchelloUpsells_surfaceCheckoutInterstitialDescription", "Interstitial offer step before checkout form."),
    },
    {
      key: "orderBump",
      label: localizeTerm(host, "merchelloUpsells_modeOrderBump", "Order Bump"),
      description: localizeTerm(host, "merchelloUpsells_surfaceOrderBumpDescription", "Compact toggleable order bump shown during checkout."),
    },
    {
      key: "postPurchase",
      label: localizeTerm(host, "merchelloUpsells_surfacePostPurchase", "Post-Purchase"),
      description: localizeTerm(host, "merchelloUpsells_surfacePostPurchaseDescription", "Offer page shown after payment before confirmation."),
    },
    {
      key: "basket",
      label: localizeTerm(host, "merchelloUpsells_locationBasket", "Basket"),
      description: localizeTerm(host, "merchelloUpsells_surfaceBasketDescription", "Basket/cart recommendation surfaces."),
    },
    {
      key: "productPage",
      label: localizeTerm(host, "merchelloUpsells_surfaceProductPage", "Product Page"),
      description: localizeTerm(host, "merchelloUpsells_surfaceProductPageDescription", "Recommendations shown on product detail pages."),
    },
    {
      key: "confirmation",
      label: localizeTerm(host, "merchelloUpsells_locationConfirmation", "Confirmation"),
      description: localizeTerm(host, "merchelloUpsells_surfaceConfirmationDescription", "Recommendations shown on order confirmation."),
    },
    {
      key: "email",
      label: localizeTerm(host, "merchelloCommon_email", "Email"),
      description: localizeTerm(host, "merchelloUpsells_surfaceEmailDescription", "Transactional email recommendation blocks."),
    },
  ];
}

function getElementDefinitions(host: object | undefined): ElementDefinition[] {
  return [
    { key: "container", label: localizeTerm(host, "merchelloUpsells_elementContainer", "Container") },
    { key: "heading", label: localizeTerm(host, "merchelloUpsells_heading", "Heading") },
    { key: "message", label: localizeTerm(host, "merchelloUpsells_message", "Message") },
    { key: "productCard", label: localizeTerm(host, "merchelloUpsells_elementProductCard", "Product Card") },
    { key: "productName", label: localizeTerm(host, "merchelloUpsells_elementProductName", "Product Name") },
    { key: "productDescription", label: localizeTerm(host, "merchelloUpsells_elementProductDescription", "Product Description") },
    { key: "productPrice", label: localizeTerm(host, "merchelloCommon_price", "Price") },
    { key: "badge", label: localizeTerm(host, "merchelloUpsells_elementBadge", "Badge") },
    { key: "button", label: localizeTerm(host, "merchelloUpsells_elementPrimaryButton", "Primary Button") },
    { key: "secondaryButton", label: localizeTerm(host, "merchelloUpsells_elementSecondaryButton", "Secondary Button") },
    { key: "variantSelector", label: localizeTerm(host, "merchelloUpsells_elementVariantSelector", "Variant Selector") },
    { key: "statusText", label: localizeTerm(host, "merchelloUpsells_elementStatusText", "Status Text") },
  ];
}

function getBorderStyleOptions(host: object | undefined): Array<{ value: string; label: string }> {
  return [
    { value: "", label: localizeTerm(host, "merchelloCommon_default", "Default") },
    { value: "none", label: localizeTerm(host, "merchelloCommon_none", "None") },
    { value: "solid", label: localizeTerm(host, "merchelloUpsells_borderSolid", "Solid") },
    { value: "dashed", label: localizeTerm(host, "merchelloUpsells_borderDashed", "Dashed") },
    { value: "dotted", label: localizeTerm(host, "merchelloUpsells_borderDotted", "Dotted") },
    { value: "double", label: localizeTerm(host, "merchelloUpsells_borderDouble", "Double") },
  ];
}

const ALLOWED_BORDER_STYLES = new Set(["none", "solid", "dashed", "dotted", "double"]);
const SAFE_COLOR_REGEX =
  /^(?:#(?:[0-9a-fA-F]{3}|[0-9a-fA-F]{4}|[0-9a-fA-F]{6}|[0-9a-fA-F]{8})|rgba?\(\s*\d{1,3}(?:%|\b)(?:\s*,\s*|\s+)\d{1,3}(?:%|\b)(?:\s*,\s*|\s+)\d{1,3}(?:%|\b)(?:\s*(?:,|\/)\s*(?:0|1|0?\.\d+|\d{1,3}%))?\s*\)|hsla?\(\s*\d{1,3}(?:deg|rad|grad|turn)?(?:\s*,\s*|\s+)\d{1,3}%(?:\s*,\s*|\s+)\d{1,3}%(?:\s*(?:,|\/)\s*(?:0|1|0?\.\d+|\d{1,3}%))?\s*\)|transparent|[a-zA-Z]{3,24})$/;

const MAX_BORDER_WIDTH = 12;
const MAX_BORDER_RADIUS = 64;

function clampNumber(value: number | undefined, min: number, max: number): number | undefined {
  if (value == null || !Number.isFinite(value)) return undefined;
  return Math.min(max, Math.max(min, Math.round(value)));
}

function sanitizeColor(value?: string): string | undefined {
  const trimmed = value?.trim();
  if (!trimmed) return undefined;
  return SAFE_COLOR_REGEX.test(trimmed) ? trimmed : undefined;
}

function sanitizeBorderStyle(value?: string): string | undefined {
  const trimmed = value?.trim().toLowerCase();
  if (!trimmed) return undefined;
  return ALLOWED_BORDER_STYLES.has(trimmed) ? trimmed : undefined;
}

@customElement("merchello-upsell-style-modal")
export class MerchelloUpsellStyleModalElement extends UmbModalBaseElement<
  UpsellStyleModalData,
  UpsellStyleModalValue
> {
  @state() private _styles: UpsellDisplayStylesDto = {};
  @state() private _activeSurface: UpsellSurfaceKey = "checkoutInline";
  @state() private _previewAddedState = false;
  @state() private _currencyCode = getCurrencyCode();
  @state() private _currencySymbol = getCurrencySymbol();

  #modalManager?: UmbModalManagerContext;
  #unsubscribeStoreSettings?: () => void;

  constructor() {
    super();
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (context) => {
      this.#modalManager = context;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this._styles = this._cloneStyles(this.data?.styles);
    this.#unsubscribeStoreSettings = subscribeStoreSettings((settings) => {
      this._currencyCode = settings.currencyCode;
      this._currencySymbol = settings.currencySymbol;
    });
    void getStoreSettings().then((settings) => {
      if (!this.isConnected) return;
      this._currencyCode = settings.currencyCode;
      this._currencySymbol = settings.currencySymbol;
    });
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#unsubscribeStoreSettings?.();
    this.#unsubscribeStoreSettings = undefined;
  }

  private _cloneStyles(styles?: UpsellDisplayStylesDto): UpsellDisplayStylesDto {
    if (!styles) return {};
    return JSON.parse(JSON.stringify(styles)) as UpsellDisplayStylesDto;
  }

  private _getSurfaceStyle(surfaceKey: UpsellSurfaceKey): UpsellSurfaceStyleDto {
    return (this._styles[surfaceKey] ?? {}) as UpsellSurfaceStyleDto;
  }

  private _getElementStyle(
    surfaceKey: UpsellSurfaceKey,
    elementKey: UpsellElementKey
  ): UpsellElementStyleDto {
    const surfaceStyle = this._getSurfaceStyle(surfaceKey);
    return (surfaceStyle[elementKey] ?? {}) as UpsellElementStyleDto;
  }

  private _setElementStyle(
    surfaceKey: UpsellSurfaceKey,
    elementKey: UpsellElementKey,
    updater: (style: UpsellElementStyleDto) => UpsellElementStyleDto
  ): void {
    const nextStyles = { ...this._styles };
    const currentSurface = { ...this._getSurfaceStyle(surfaceKey) };
    const currentElement = { ...this._getElementStyle(surfaceKey, elementKey) };
    const updatedElement = updater(currentElement);

    if (this._isElementStyleEmpty(updatedElement)) {
      delete currentSurface[elementKey];
    } else {
      currentSurface[elementKey] = updatedElement;
    }

    if (this._isSurfaceStyleEmpty(currentSurface)) {
      delete nextStyles[surfaceKey];
    } else {
      nextStyles[surfaceKey] = currentSurface;
    }

    this._styles = nextStyles;
  }

  private _handleColorChange(
    surfaceKey: UpsellSurfaceKey,
    elementKey: UpsellElementKey,
    field: "textColor" | "backgroundColor" | "borderColor",
    event: Event
  ): void {
    const target = event.target as HTMLInputElement;
    const value = target.value?.trim() ?? "";
    this._setElementStyle(surfaceKey, elementKey, (style) => ({
      ...style,
      [field]: value || undefined,
    }));
  }

  private _handleBorderStyleChange(
    surfaceKey: UpsellSurfaceKey,
    elementKey: UpsellElementKey,
    event: Event
  ): void {
    const target = event.target as HTMLSelectElement;
    const value = target.value?.trim() ?? "";
    this._setElementStyle(surfaceKey, elementKey, (style) => ({
      ...style,
      borderStyle: sanitizeBorderStyle(value),
    }));
  }

  private _handleNumberChange(
    surfaceKey: UpsellSurfaceKey,
    elementKey: UpsellElementKey,
    field: "borderWidth" | "borderRadius",
    event: Event
  ): void {
    const target = event.target as HTMLInputElement;
    const rawValue = target.value?.trim();
    if (!rawValue) {
      this._setElementStyle(surfaceKey, elementKey, (style) => ({
        ...style,
        [field]: undefined,
      }));
      return;
    }

    const parsedValue = Number(rawValue);
    if (!Number.isFinite(parsedValue)) {
      return;
    }

    const max = field === "borderWidth" ? MAX_BORDER_WIDTH : MAX_BORDER_RADIUS;
    const clamped = clampNumber(parsedValue, 0, max);

    this._setElementStyle(surfaceKey, elementKey, (style) => ({
      ...style,
      [field]: clamped,
    }));
  }

  private _clearElement(surfaceKey: UpsellSurfaceKey, elementKey: UpsellElementKey): void {
    this._setElementStyle(surfaceKey, elementKey, () => ({}));
  }

  private _clearSurface(surfaceKey: UpsellSurfaceKey): void {
    const nextStyles = { ...this._styles };
    delete nextStyles[surfaceKey];
    this._styles = nextStyles;
  }

  private async _resetAllStyles(): Promise<void> {
    if (this._isDisplayStylesEmpty(this._styles)) {
      return;
    }

    if (this.#modalManager) {
      const confirmModal = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
        data: {
          headline: localizeTerm(this, "merchelloUpsells_resetAllStylesHeadline", "Reset All Styles"),
          content: localizeTerm(
            this,
            "merchelloUpsells_resetAllStylesConfirm",
            "Reset style overrides across all surfaces back to storefront defaults?",
          ),
          confirmLabel: localizeTerm(this, "merchelloUpsells_resetAll", "Reset All"),
          color: "danger",
        },
      });
      try {
        await confirmModal.onSubmit();
      } catch {
        return;
      }
      if (!this.isConnected) return;
    }

    this._styles = {};
    this._previewAddedState = false;
  }

  private _handleCancel(): void {
    this._rejectModal();
  }

  private _handleSave(): void {
    const normalized = this._normalizeStyles(this._styles);
    this.value = {
      styles: normalized ?? undefined,
    };
    this._submitModal();
  }

  private _normalizeStyles(styles: UpsellDisplayStylesDto): UpsellDisplayStylesDto | undefined {
    const normalized: UpsellDisplayStylesDto = {};

    for (const surfaceKey of SURFACE_KEYS) {
      const sourceSurface = styles[surfaceKey] as UpsellSurfaceStyleDto | undefined;
      if (!sourceSurface) continue;

      const nextSurface: UpsellSurfaceStyleDto = {};
      for (const elementKey of ELEMENT_KEYS) {
        const sourceElement = sourceSurface[elementKey] as UpsellElementStyleDto | undefined;
        if (!sourceElement) continue;

        const nextElement: UpsellElementStyleDto = {
          textColor: sanitizeColor(sourceElement.textColor),
          backgroundColor: sanitizeColor(sourceElement.backgroundColor),
          borderColor: sanitizeColor(sourceElement.borderColor),
          borderStyle: sanitizeBorderStyle(sourceElement.borderStyle),
          borderWidth: clampNumber(sourceElement.borderWidth, 0, MAX_BORDER_WIDTH),
          borderRadius: clampNumber(sourceElement.borderRadius, 0, MAX_BORDER_RADIUS),
        };

        if (this._isElementStyleEmpty(nextElement)) continue;
        nextSurface[elementKey] = nextElement;
      }

      if (this._isSurfaceStyleEmpty(nextSurface)) continue;
      normalized[surfaceKey] = nextSurface;
    }

    return this._isDisplayStylesEmpty(normalized) ? undefined : normalized;
  }

  private _isElementStyleEmpty(style: UpsellElementStyleDto): boolean {
    return !style.textColor &&
      !style.backgroundColor &&
      !style.borderColor &&
      !style.borderStyle &&
      style.borderWidth == null &&
      style.borderRadius == null;
  }

  private _isSurfaceStyleEmpty(style: UpsellSurfaceStyleDto): boolean {
    return ELEMENT_KEYS.every((elementKey) => !style[elementKey]);
  }

  private _isDisplayStylesEmpty(styles: UpsellDisplayStylesDto): boolean {
    return SURFACE_KEYS.every((surfaceKey) => !styles[surfaceKey]);
  }

  private _toInlineStyle(style?: UpsellElementStyleDto): string {
    if (!style) return "";

    const styles: string[] = [];
    const textColor = sanitizeColor(style.textColor);
    const backgroundColor = sanitizeColor(style.backgroundColor);
    const borderColor = sanitizeColor(style.borderColor);
    const borderStyle = sanitizeBorderStyle(style.borderStyle);
    const borderWidth = clampNumber(style.borderWidth, 0, MAX_BORDER_WIDTH);
    const borderRadius = clampNumber(style.borderRadius, 0, MAX_BORDER_RADIUS);

    if (textColor) styles.push(`color: ${textColor}`);
    if (backgroundColor) styles.push(`background-color: ${backgroundColor}`);
    if (borderColor) styles.push(`border-color: ${borderColor}`);
    if (borderStyle) styles.push(`border-style: ${borderStyle}`);
    if (borderWidth != null) styles.push(`border-width: ${borderWidth}px`);
    if (borderRadius != null) styles.push(`border-radius: ${borderRadius}px`);
    return styles.join("; ");
  }

  private _renderColorPicker(
    surfaceKey: UpsellSurfaceKey,
    elementKey: UpsellElementKey,
    field: "textColor" | "backgroundColor" | "borderColor",
    label: string,
    value?: string
  ): unknown {
    return html`
      <div class="field-row">
        <label>${label}</label>
        ${keyed(
          `${surfaceKey}:${elementKey}:${field}`,
          html`
            <uui-color-picker
              format="hex"
              .noFormatToggle=${true}
              label=${label}
              .value=${value ?? ""}
              @change=${(e: Event) => this._handleColorChange(surfaceKey, elementKey, field, e)}
            ></uui-color-picker>
          `
        )}
      </div>
    `;
  }

  private _renderElementEditor(element: ElementDefinition): unknown {
    const surfaceKey = this._activeSurface;
    const style = this._getElementStyle(surfaceKey, element.key);
    const borderStyleOptions = getBorderStyleOptions(this);

    return html`
      <uui-box headline=${element.label}>
        <div class="element-editor">
          <div class="element-grid">
            ${this._renderColorPicker(surfaceKey, element.key, "textColor", localizeTerm(this, "merchelloUpsells_textColour", "Text colour"), style.textColor)}
            ${this._renderColorPicker(surfaceKey, element.key, "backgroundColor", localizeTerm(this, "merchelloUpsells_background", "Background"), style.backgroundColor)}
            ${this._renderColorPicker(surfaceKey, element.key, "borderColor", localizeTerm(this, "merchelloUpsells_borderColour", "Border colour"), style.borderColor)}
          </div>

          <div class="element-grid">
            <div class="field-row">
              <label>${localizeTerm(this, "merchelloUpsells_borderStyle", "Border style")}</label>
              <uui-select
                label=${localizeTerm(this, "merchelloUpsells_elementBorderStyle", "%0% border style", element.label)}
                .options=${borderStyleOptions.map((opt) => ({
                  name: opt.label,
                  value: opt.value,
                  selected: (style.borderStyle ?? "") === opt.value,
                }))}
                @change=${(e: Event) => this._handleBorderStyleChange(surfaceKey, element.key, e)}
              ></uui-select>
            </div>

            <div class="field-row">
              <label>${localizeTerm(this, "merchelloUpsells_borderWidthRange", "Border width (0-%0%px)", MAX_BORDER_WIDTH)}</label>
              <uui-input
                type="number"
                min="0"
                max=${String(MAX_BORDER_WIDTH)}
                label=${localizeTerm(this, "merchelloUpsells_elementBorderWidth", "%0% border width", element.label)}
                .value=${style.borderWidth != null ? String(style.borderWidth) : ""}
                @input=${(e: Event) => this._handleNumberChange(surfaceKey, element.key, "borderWidth", e)}
              ></uui-input>
            </div>

            <div class="field-row">
              <label>${localizeTerm(this, "merchelloUpsells_borderRadiusRange", "Border radius (0-%0%px)", MAX_BORDER_RADIUS)}</label>
              <uui-input
                type="number"
                min="0"
                max=${String(MAX_BORDER_RADIUS)}
                label=${localizeTerm(this, "merchelloUpsells_elementBorderRadius", "%0% border radius", element.label)}
                .value=${style.borderRadius != null ? String(style.borderRadius) : ""}
                @input=${(e: Event) => this._handleNumberChange(surfaceKey, element.key, "borderRadius", e)}
              ></uui-input>
            </div>
          </div>

          <div class="element-actions">
            <uui-button
              look="secondary"
              compact
              label=${localizeTerm(this, "merchelloUpsells_clearElement", "Clear %0%", element.label)}
              @click=${() => this._clearElement(surfaceKey, element.key)}
            >
              ${localizeTerm(this, "merchelloUpsells_clearElement", "Clear %0%", element.label)}
            </uui-button>
          </div>
        </div>
      </uui-box>
    `;
  }

  private _renderPreviewHeading(surfaceStyle: UpsellSurfaceStyleDto): unknown {
    const heading = this.data?.heading?.trim() || localizeTerm(this, "merchelloUpsells_previewDefaultHeading", "Complete your order");
    return html`
      <h3
        class="preview-heading"
        style=${this._toInlineStyle(surfaceStyle.heading)}
      >${heading}</h3>
    `;
  }

  private _renderPreviewMessage(surfaceStyle: UpsellSurfaceStyleDto): unknown {
    const message = this.data?.message?.trim() || localizeTerm(this, "merchelloUpsells_previewDefaultMessage", "Customers often add this item too.");
    return html`
      <p
        class="preview-message"
        style=${this._toInlineStyle(surfaceStyle.message)}
      >${message}</p>
    `;
  }

  private _renderPreviewProductCard(surfaceStyle: UpsellSurfaceStyleDto): unknown {
    const previewPrice = formatCurrency(29.99, this._currencyCode, this._currencySymbol);

    return html`
      <div class="preview-card" style=${this._toInlineStyle(surfaceStyle.productCard)}>
        <div class="preview-image"></div>
        <div class="preview-content">
          <div class="preview-product-name" style=${this._toInlineStyle(surfaceStyle.productName)}>${localizeTerm(this, "merchelloUpsells_previewProductName", "Premium Pillow Set")}</div>
          <div class="preview-product-description" style=${this._toInlineStyle(surfaceStyle.productDescription)}>
            ${localizeTerm(this, "merchelloUpsells_previewProductDescription", "Soft support with hotel-grade comfort.")}
          </div>
          <div class="preview-price-row">
            <span class="preview-price" style=${this._toInlineStyle(surfaceStyle.productPrice)}>${previewPrice}</span>
            <span class="preview-badge" style=${this._toInlineStyle(surfaceStyle.badge)}>${localizeTerm(this, "merchelloUpsells_previewBadge", "Top seller")}</span>
          </div>

          <div class="preview-variant-wrap">
            <select aria-label=${localizeTerm(this, "merchelloUpsells_previewVariantLabel", "Preview variant")} class="preview-select" style=${this._toInlineStyle(surfaceStyle.variantSelector)}>
              <option>${localizeTerm(this, "merchelloUpsells_previewVariantStandard", "Standard")}</option>
              <option>${localizeTerm(this, "merchelloUpsells_previewVariantKing", "King")}</option>
            </select>
          </div>

          <div class="preview-buttons">
            <button type="button" class="preview-primary" style=${this._toInlineStyle(surfaceStyle.button)}>
              ${this._previewAddedState
                ? localizeTerm(this, "merchelloUpsells_previewAdded", "Added")
                : localizeTerm(this, "merchelloUpsells_previewAddToOrder", "Add to Order")}
            </button>
            <button type="button" class="preview-secondary" style=${this._toInlineStyle(surfaceStyle.secondaryButton)}>
              ${localizeTerm(this, "merchelloUpsells_previewNoThanks", "No Thanks")}
            </button>
          </div>

          <p class="preview-status" style=${this._toInlineStyle(surfaceStyle.statusText)}>
            ${this._previewAddedState
              ? localizeTerm(this, "merchelloUpsells_previewAddedToBasket", "Added to basket")
              : localizeTerm(this, "merchelloUpsells_previewReadyToAdd", "Ready to add")}
          </p>
        </div>
      </div>
    `;
  }

  private _renderSurfacePreview(): unknown {
    const surfaceStyle = this._getSurfaceStyle(this._activeSurface);

    return html`
      <div class="preview-shell" style=${this._toInlineStyle(surfaceStyle.container)}>
        ${this._renderPreviewHeading(surfaceStyle)}
        ${this._renderPreviewMessage(surfaceStyle)}
        ${this._renderPreviewProductCard(surfaceStyle)}
      </div>
    `;
  }

  override render() {
    const surfaceDefinitions = getSurfaceDefinitions(this);
    const elementDefinitions = getElementDefinitions(this);
    const activeSurfaceDefinition = surfaceDefinitions.find((x) => x.key === this._activeSurface);
    const hasAnyStyles = !this._isDisplayStylesEmpty(this._styles);

    return html`
      <umb-body-layout headline=${localizeTerm(this, "merchelloUpsells_styleModalHeadline", "Upsell Style Customisation")}>
        <div id="main">
          <div class="surface-tabs">
            <uui-tab-group>
              ${surfaceDefinitions.map((surface) => html`
                <uui-tab
                  label=${surface.label}
                  ?active=${surface.key === this._activeSurface}
                  @click=${() => { this._activeSurface = surface.key; }}
                >${surface.label}</uui-tab>
              `)}
            </uui-tab-group>
            <p class="surface-description">${activeSurfaceDefinition?.description}</p>
          </div>

          <div class="layout">
            <div class="controls-column">
              <div class="control-actions">
                <uui-button
                  look="secondary"
                  color="danger"
                  label=${localizeTerm(this, "merchelloUpsells_clearActiveSurface", "Clear active surface")}
                  @click=${() => this._clearSurface(this._activeSurface)}
                >
                  ${localizeTerm(this, "merchelloUpsells_clearSurface", "Clear Surface")}
                </uui-button>
                <uui-button
                  look="secondary"
                  color="danger"
                  label=${localizeTerm(this, "merchelloUpsells_resetAllStyles", "Reset all styles")}
                  ?disabled=${!hasAnyStyles}
                  @click=${this._resetAllStyles}
                >
                  ${localizeTerm(this, "merchelloUpsells_resetAll", "Reset All")}
                </uui-button>
              </div>

              ${elementDefinitions.map((element) => this._renderElementEditor(element))}
            </div>

            <div class="preview-column">
              <uui-box headline=${localizeTerm(this, "merchelloUpsells_livePreview", "Live Preview")}>
                <div class="preview-wrapper">
                  ${this._renderSurfacePreview()}
                </div>
                <div class="preview-actions">
                  <uui-button
                    look="secondary"
                    compact
                    label=${this._previewAddedState
                      ? localizeTerm(this, "merchelloUpsells_showDefaultState", "Show Default State")
                      : localizeTerm(this, "merchelloUpsells_showAddedState", "Show Added State")}
                    @click=${() => { this._previewAddedState = !this._previewAddedState; }}
                  >
                    ${this._previewAddedState
                      ? localizeTerm(this, "merchelloUpsells_showDefaultState", "Show Default State")
                      : localizeTerm(this, "merchelloUpsells_showAddedState", "Show Added State")}
                  </uui-button>
                </div>
              </uui-box>
            </div>
          </div>
        </div>

        <uui-button slot="actions" look="secondary" label=${localizeTerm(this, "merchelloCommon_cancel", "Cancel")} @click=${this._handleCancel}>${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}</uui-button>
        <uui-button slot="actions" look="primary" color="positive" label=${localizeTerm(this, "merchelloUpsells_applyStyles", "Apply Styles")} @click=${this._handleSave}>${localizeTerm(this, "merchelloUpsells_applyStyles", "Apply Styles")}</uui-button>
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    modalLayoutStyles,
    css`
    :host {
      display: block;
      max-width: 100%;
    }

    #main {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-4);
      max-height: 82vh;
    }

    .surface-tabs {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-2);
    }

    .surface-description {
      margin: 0;
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text-alt);
    }

    .layout {
      display: grid;
      grid-template-columns: 1.35fr 1fr;
      gap: var(--uui-size-space-4);
      min-height: 0;
      overflow: hidden;
    }

    .controls-column {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-4);
      overflow: auto;
      padding-inline-end: var(--uui-size-space-2);
    }

    .preview-column {
      position: sticky;
      top: 0;
      align-self: start;
    }

    .control-actions {
      display: flex;
      justify-content: flex-end;
      gap: var(--uui-size-space-2);
    }

    .element-editor {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-3);
    }

    .element-grid {
      display: grid;
      grid-template-columns: repeat(3, minmax(0, 1fr));
      gap: var(--uui-size-space-3);
    }

    .field-row {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-1);
    }

    .field-row label {
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text-alt);
    }

    .element-actions {
      display: flex;
      justify-content: flex-end;
    }

    .preview-wrapper {
      background: linear-gradient(145deg, #f5f7fa, #eef2f8);
      border-radius: 12px;
      padding: var(--uui-size-space-4);
    }

    .preview-shell {
      border: 1px solid #d5dbe3;
      border-radius: 10px;
      background: white;
      padding: var(--uui-size-space-4);
      box-shadow: 0 10px 30px rgba(31, 42, 55, 0.08);
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-3);
    }

    .preview-heading {
      margin: 0;
      font-size: 1.1rem;
    }

    .preview-message {
      margin: 0;
      font-size: 0.9rem;
      color: #556070;
    }

    .preview-card {
      border: 1px solid #d9dde3;
      border-radius: 10px;
      padding: var(--uui-size-space-3);
      display: grid;
      grid-template-columns: 84px 1fr;
      gap: var(--uui-size-space-3);
      background: #ffffff;
    }

    .preview-image {
      width: 84px;
      height: 84px;
      border-radius: 8px;
      background: linear-gradient(45deg, #dbe6f8, #f3f7ff);
      border: 1px solid #d4deef;
    }

    .preview-content {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-2);
    }

    .preview-product-name {
      font-weight: 600;
      color: #1d2733;
    }

    .preview-product-description {
      font-size: 0.82rem;
      color: #647487;
    }

    .preview-price-row {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
    }

    .preview-price {
      font-weight: 700;
      color: #121923;
    }

    .preview-badge {
      font-size: 0.72rem;
      padding: 2px 8px;
      border-radius: 999px;
      background: #f0f4fa;
      color: #4d5f77;
      border: 1px solid #dae3ef;
    }

    .preview-variant-wrap {
      max-width: 180px;
    }

    .preview-select {
      width: 100%;
      border: 1px solid #cfd7e3;
      border-radius: 8px;
      padding: 6px 8px;
      font-size: 0.82rem;
    }

    .preview-buttons {
      display: flex;
      gap: var(--uui-size-space-2);
    }

    .preview-primary,
    .preview-secondary {
      border: 1px solid #cfd7e3;
      border-radius: 8px;
      padding: 6px 10px;
      font-size: 0.82rem;
      cursor: default;
    }

    .preview-primary {
      background: #111827;
      color: white;
      border-color: #111827;
    }

    .preview-secondary {
      background: white;
      color: #3d4b60;
    }

    .preview-status {
      margin: 0;
      font-size: 0.75rem;
      color: #5f7088;
    }

    .preview-actions {
      margin-top: var(--uui-size-space-3);
      display: flex;
      justify-content: flex-end;
    }

    @media (max-width: 1200px) {
      .layout {
        grid-template-columns: 1fr;
      }

      .preview-column {
        position: static;
      }
    }

    @media (max-width: 768px) {
      #main {
        max-height: 78vh;
      }

      .control-actions {
        justify-content: flex-start;
        flex-wrap: wrap;
      }

      .element-grid {
        grid-template-columns: 1fr;
      }

      .preview-buttons {
        flex-wrap: wrap;
      }

      .preview-card {
        grid-template-columns: 1fr;
      }

      .preview-image {
        width: 100%;
        max-width: 120px;
      }
    }
  `,
  ];
}

export default MerchelloUpsellStyleModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-upsell-style-modal": MerchelloUpsellStyleModalElement;
  }
}

