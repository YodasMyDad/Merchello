import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, property } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import type { ProviderSettingsScopeDto } from "@shared/types/provider-settings-scope.types.js";
import { canUseGlobalProviderSettings } from "@shared/utils/provider-secret.js";
import { localizeTerm } from "@localization/utils/localize.js";

export interface ProviderSettingsSourceField {
  key: string;
  label: string;
  defaultValue?: string | null;
}

export interface ProviderSettingsSourceChangeDetail {
  useGlobalSettings: boolean;
}

/**
 * Lets a store choose between the global settings of a provider and its own, and shows which settings are filled in
 * globally. It never shows a global value: a store user may not see what every store shares.
 *
 * @fires settings-source-change - `ProviderSettingsSourceChangeDetail`
 */
@customElement("merchello-provider-settings-source")
export class MerchelloProviderSettingsSourceElement extends UmbElementMixin(LitElement) {
  @property({ attribute: false })
  scope?: ProviderSettingsScopeDto;

  @property({ attribute: false })
  fields: ProviderSettingsSourceField[] = [];

  @property({ type: Boolean, attribute: "use-global-settings" })
  useGlobalSettings = false;

  private _handleToggle(event: Event): void {
    this.dispatchEvent(
      new CustomEvent<ProviderSettingsSourceChangeDetail>("settings-source-change", {
        detail: { useGlobalSettings: (event.target as HTMLInputElement).checked },
      }),
    );
  }

  private _renderGlobalField(field: ProviderSettingsSourceField): unknown {
    const isFilledIn = (this.scope?.globalConfigurationKeys ?? []).some(
      (key) => key.toLowerCase() === field.key.toLowerCase(),
    );
    if (!isFilledIn && field.defaultValue) {
      return nothing;
    }

    return html`
      <li>
        <span>${field.label}</span>
        <uui-tag look="secondary" color=${isFilledIn ? "positive" : "default"}>
          ${isFilledIn
            ? localizeTerm(this, "merchelloProviders_fromGlobalSettings", "From global settings")
            : localizeTerm(this, "merchelloProviders_notSet", "Not set")}
        </uui-tag>
      </li>
    `;
  }

  private _renderWarning(name: string, text: string): unknown {
    return html`
      <div class="warning ${name}" role="alert">
        <uui-icon name="icon-alert"></uui-icon>
        <span>${text}</span>
      </div>
    `;
  }

  override render(): unknown {
    const missingFields = this.useGlobalSettings ? [] : (this.scope?.missingConfigurationFields ?? []);
    const toggleLabel = localizeTerm(this, "merchelloProviders_useGlobalSettings", "Use the global settings");

    return html`
      ${this.scope?.hasUnreadableConfiguration
        ? this._renderWarning(
            "unreadable",
            localizeTerm(
              this,
              "merchelloProviders_settingsUnreadable",
              "The saved settings cannot be read, so a provider that needs credentials does not run. Enter the settings again and check that the provider is switched on.",
            ),
          )
        : nothing}
      ${this.scope?.needsSettingsChoice
        ? this._renderWarning(
            "unclear",
            localizeTerm(
              this,
              "merchelloProviders_settingsChoiceNeeded",
              "This store does not use the global settings. It runs on the provider's default settings, which are different. To follow the global settings, turn on the option below and save. To keep the store's own settings, fill in every required field below and save.",
            ),
          )
        : nothing}
      ${canUseGlobalProviderSettings(this.scope, this.fields)
        ? html`
            <div class="source">
              <uui-toggle
                label=${toggleLabel}
                .checked=${this.useGlobalSettings}
                @change=${this._handleToggle}
              >
                ${toggleLabel}
              </uui-toggle>
              <p>
                ${this.useGlobalSettings
                  ? localizeTerm(
                      this,
                      "merchelloProviders_useGlobalSettingsDescription",
                      "This store uses the settings that all stores share, and follows them when they change. Turn this off to enter settings for this store only.",
                    )
                  : localizeTerm(
                      this,
                      "merchelloProviders_useOwnSettingsDescription",
                      "This store uses only the settings below. They are never mixed with the global settings, so fill in every required field.",
                    )}
              </p>
              ${this.useGlobalSettings
                ? html`<ul>${this.fields.map((field) => this._renderGlobalField(field))}</ul>`
                : nothing}
            </div>
          `
        : nothing}
      ${missingFields.length > 0
        ? this._renderWarning(
            "incomplete",
            localizeTerm(
              this,
              "merchelloProviders_storeSettingsIncomplete",
              "This store's own settings are not complete, so the provider cannot work in this store. Missing: %0%.",
              missingFields.join(", "),
            ),
          )
        : nothing}
    `;
  }

  static override readonly styles = css`
    :host {
      display: block;
    }

    .source,
    .warning {
      margin-bottom: var(--uui-size-space-4);
      padding: var(--uui-size-space-4);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface-alt);
      color: var(--uui-color-text);
    }

    .warning {
      display: flex;
      align-items: flex-start;
      gap: var(--uui-size-space-3);
      border-color: var(--uui-color-warning-standalone);
      background: var(--uui-color-surface);
    }

    .warning uui-icon {
      flex-shrink: 0;
      margin-top: 2px;
      color: var(--uui-color-warning-standalone);
    }

    p {
      margin: var(--uui-size-space-2) 0 0;
      font-size: 0.875rem;
      color: var(--uui-color-text-alt);
    }

    ul {
      list-style: none;
      margin: var(--uui-size-space-3) 0 0;
      padding: 0;
    }

    li {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-space-2) 0;
      border-top: 1px solid var(--uui-color-border);
    }
  `;
}

export default MerchelloProviderSettingsSourceElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-provider-settings-source": MerchelloProviderSettingsSourceElement;
  }
}
