import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, property } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import type { UmbPropertyDatasetElement, UmbPropertyValueData } from "@umbraco-cms/backoffice/property";
import type { ProductVariantDto } from "@products/types/product.types.js";
import { localizeTerm } from "@localization/utils/localize.js";

/**
 * Shared component for editing variant shopping feed settings.
 * Used by both product-detail (single-variant mode) and variant-detail.
 *
 * @fires variant-change - Fired when any field changes, with updated form data in detail
 */
@customElement("merchello-variant-feed-settings")
export class MerchelloVariantFeedSettingsElement extends UmbElementMixin(LitElement) {
  @property({ type: Object }) formData: Partial<ProductVariantDto> = {};
  @property({ type: Boolean }) hideDefaultsOverrides = false;

  private _dispatchVariantChange(updated: Partial<ProductVariantDto>): void {
    this.dispatchEvent(new CustomEvent("variant-change", { detail: updated, bubbles: true, composed: true }));
  }

  private _toPropertyValueMap(values: UmbPropertyValueData[]): Record<string, unknown> {
    const map: Record<string, unknown> = {};
    for (const value of values) {
      map[value.alias] = value.value;
    }
    return map;
  }

  private _getStringFromPropertyValue(value: unknown): string {
    return typeof value === "string" ? value : "";
  }

  private _getBooleanFromPropertyValue(value: unknown, fallback: boolean): boolean {
    if (typeof value === "boolean") return value;
    if (typeof value === "string") {
      if (value.toLowerCase() === "true") return true;
      if (value.toLowerCase() === "false") return false;
    }
    return fallback;
  }

  private _getDatasetValue(): UmbPropertyValueData[] {
    return [
      { alias: "removeFromFeed", value: this.formData.removeFromFeed ?? false },
      { alias: "shoppingFeedTitle", value: this.formData.shoppingFeedTitle ?? "" },
      { alias: "shoppingFeedDescription", value: this.formData.shoppingFeedDescription ?? "" },
      { alias: "shoppingFeedColour", value: this.formData.shoppingFeedColour ?? "" },
      { alias: "shoppingFeedMaterial", value: this.formData.shoppingFeedMaterial ?? "" },
      { alias: "shoppingFeedSize", value: this.formData.shoppingFeedSize ?? "" },
      { alias: "shoppingFeedBrand", value: this.formData.shoppingFeedBrand ?? "" },
      { alias: "shoppingFeedCondition", value: this.formData.shoppingFeedCondition ?? "" },
      { alias: "shoppingFeedWidth", value: this.formData.shoppingFeedWidth ?? "" },
      { alias: "shoppingFeedHeight", value: this.formData.shoppingFeedHeight ?? "" },
    ];
  }

  private _handleDatasetChange(e: Event): void {
    const dataset = e.currentTarget as UmbPropertyDatasetElement;
    const values = this._toPropertyValueMap(dataset.value ?? []);

    const updated: Partial<ProductVariantDto> = {
      ...this.formData,
      removeFromFeed: this._getBooleanFromPropertyValue(values.removeFromFeed, false),
      shoppingFeedTitle: this._getStringFromPropertyValue(values.shoppingFeedTitle),
      shoppingFeedDescription: this._getStringFromPropertyValue(values.shoppingFeedDescription),
      shoppingFeedColour: this._getStringFromPropertyValue(values.shoppingFeedColour),
      shoppingFeedMaterial: this._getStringFromPropertyValue(values.shoppingFeedMaterial),
      shoppingFeedSize: this._getStringFromPropertyValue(values.shoppingFeedSize),
      shoppingFeedBrand: this._getStringFromPropertyValue(values.shoppingFeedBrand),
      shoppingFeedCondition: this._getStringFromPropertyValue(values.shoppingFeedCondition),
      shoppingFeedWidth: this._getStringFromPropertyValue(values.shoppingFeedWidth),
      shoppingFeedHeight: this._getStringFromPropertyValue(values.shoppingFeedHeight),
    };

    this._dispatchVariantChange(updated);
  }

  override render() {
    return html`
      <umb-property-dataset
        .value=${this._getDatasetValue()}
        @input=${this._handleDatasetChange}
        @change=${this._handleDatasetChange}>
        <uui-box headline=${localizeTerm(this, "merchelloProducts_shoppingFeedSettings", "Shopping Feed Settings")}>
          <umb-property
            alias="removeFromFeed"
            label=${localizeTerm(this, "merchelloProducts_removeFromFeed", "Remove from Feed")}
            description=${localizeTerm(
              this,
              "merchelloProducts_removeFromFeedDescription",
              "Exclude this product from shopping feeds",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.Toggle">
          </umb-property>

          ${!(this.formData.removeFromFeed ?? false)
            ? html`
                <umb-property
                  alias="shoppingFeedTitle"
                  label=${localizeTerm(this, "merchelloProducts_feedTitle", "Feed Title")}
                  description=${localizeTerm(this, "merchelloProducts_feedTitleDescription", "Title for shopping feed")}
                  property-editor-ui-alias="Umb.PropertyEditorUi.TextBox"
                  .config=${[{ alias: "maxChars", value: 150 }]}>
                </umb-property>

                <umb-property
                  alias="shoppingFeedDescription"
                  label=${localizeTerm(this, "merchelloProducts_feedDescription", "Feed Description")}
                  description=${localizeTerm(
                    this,
                    "merchelloProducts_feedDescriptionDescription",
                    "Description for shopping feed",
                  )}
                  property-editor-ui-alias="Umb.PropertyEditorUi.TextArea"
                  .config=${[{ alias: "maxChars", value: 1000 }]}>
                </umb-property>

                <umb-property
                  alias="shoppingFeedColour"
                  label=${localizeTerm(this, "merchelloProducts_colour", "Colour")}
                  description=${localizeTerm(this, "merchelloProducts_colourDescription", "Product colour for feed")}
                  property-editor-ui-alias="Umb.PropertyEditorUi.TextBox"
                  .config=${[{ alias: "maxChars", value: 100 }]}>
                </umb-property>

                <umb-property
                  alias="shoppingFeedMaterial"
                  label=${localizeTerm(this, "merchelloProducts_material", "Material")}
                  description=${localizeTerm(this, "merchelloProducts_materialDescription", "Product material for feed")}
                  property-editor-ui-alias="Umb.PropertyEditorUi.TextBox"
                  .config=${[{ alias: "maxChars", value: 100 }]}>
                </umb-property>

                <umb-property
                  alias="shoppingFeedSize"
                  label=${localizeTerm(this, "merchelloProducts_size", "Size")}
                  description=${localizeTerm(this, "merchelloProducts_sizeDescription", "Product size for feed")}
                  property-editor-ui-alias="Umb.PropertyEditorUi.TextBox"
                  .config=${[{ alias: "maxChars", value: 100 }]}>
                </umb-property>

                ${!this.hideDefaultsOverrides
                  ? html`
                      <umb-property
                        alias="shoppingFeedBrand"
                        label=${localizeTerm(this, "merchelloProducts_brandOverride", "Brand Override")}
                        description=${localizeTerm(
                          this,
                          "merchelloProducts_brandOverrideDescription",
                          "Optional variant brand override. Leave blank to use product default.",
                        )}
                        property-editor-ui-alias="Umb.PropertyEditorUi.TextBox"
                        .config=${[{ alias: "maxChars", value: 150 }]}>
                      </umb-property>

                      <umb-property
                        alias="shoppingFeedCondition"
                        label=${localizeTerm(this, "merchelloProducts_conditionOverride", "Condition Override")}
                        description=${localizeTerm(
                          this,
                          "merchelloProducts_conditionOverrideDescription",
                          "Optional variant condition override. Leave blank to use product default.",
                        )}
                        property-editor-ui-alias="Umb.PropertyEditorUi.Dropdown.Single"
                        .config=${[{
                          alias: "items",
                          value: [
                            { name: localizeTerm(this, "merchelloProducts_useProductDefault", "Use product default"), value: "" },
                            { name: localizeTerm(this, "merchelloProducts_conditionNew", "New"), value: "new" },
                            { name: localizeTerm(this, "merchelloProducts_conditionUsed", "Used"), value: "used" },
                            { name: localizeTerm(this, "merchelloProducts_conditionRefurbished", "Refurbished"), value: "refurbished" },
                          ],
                        }]}>
                      </umb-property>
                    `
                  : nothing}

                <umb-property
                  alias="shoppingFeedWidth"
                  label=${localizeTerm(this, "merchelloProducts_width", "Width")}
                  description=${localizeTerm(
                    this,
                    "merchelloProducts_feedWidthDescription",
                    "Product width for feed (e.g. 10 cm)",
                  )}
                  property-editor-ui-alias="Umb.PropertyEditorUi.TextBox"
                  .config=${[{ alias: "maxChars", value: 100 }]}>
                </umb-property>

                <umb-property
                  alias="shoppingFeedHeight"
                  label=${localizeTerm(this, "merchelloProducts_height", "Height")}
                  description=${localizeTerm(
                    this,
                    "merchelloProducts_feedHeightDescription",
                    "Product height for feed (e.g. 15 cm)",
                  )}
                  property-editor-ui-alias="Umb.PropertyEditorUi.TextBox"
                  .config=${[{ alias: "maxChars", value: 100 }]}>
                </umb-property>
              `
            : nothing}
        </uui-box>
      </umb-property-dataset>
    `;
  }

  static override readonly styles = css`
    :host {
      display: contents;
    }

    uui-box {
      --uui-box-default-padding: var(--uui-size-space-5);
    }

    umb-property uui-input,
    umb-property uui-textarea {
      width: 100%;
    }
  `;
}

export default MerchelloVariantFeedSettingsElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-variant-feed-settings": MerchelloVariantFeedSettingsElement;
  }
}
