import {
  LitElement,
  css,
  html,
  nothing,
  customElement,
  state,
} from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { MerchelloApi } from "@api/merchello-api.js";
import {
  DEVELOPER_TOOLS,
  type DeveloperToolDefinition,
  type DeveloperToolKey,
} from "@developer/types/developer-tool.types.js";
import { MerchelloActiveStoreController } from "@stores/controllers/active-store.controller.js";
import { MERCHELLO_STORE_CHANGED_EVENT } from "@stores/services/active-store.store.js";
import { overviewHubStyles } from "@shared/styles/overview-hub.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";

interface DeveloperToolSummary {
  tags: Array<{ text: string; color?: "positive" | "warning" | "default" }>;
}

@customElement("merchello-developer-overview")
export class MerchelloDeveloperOverviewElement extends UmbElementMixin(LitElement) {
  @state()
  private _isLoading = true;

  @state()
  private _activeWebhooksCount: number | null = null;

  @state()
  private _totalWebhooksCount: number | null = null;

  @state()
  private _activeApiKeysCount: number | null = null;

  @state()
  private _auditEventsCount: number | null = null;

  @state()
  private _notificationHandlersCount: number | null = null;

  #storeController = new MerchelloActiveStoreController(this);
  #isConnected = false;
  #loadRequestId = 0;

  #onStoreChanged = (): void => {
    if (this.#isConnected) {
      void this._loadSummaries();
    }
  };

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#onStoreChanged);
    void this._loadSummaries();
  }

  override disconnectedCallback(): void {
    this.#isConnected = false;
    window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#onStoreChanged);
    super.disconnectedCallback();
  }

  private async _loadSummaries(): Promise<void> {
    const requestId = ++this.#loadRequestId;
    this._isLoading = true;

    const [webhooksRes, apiKeysRes, auditRes, notificationsRes] = await Promise.all([
      MerchelloApi.getWebhookSubscriptions({ page: 1, pageSize: 100 }).catch(() => ({
        data: undefined,
        error: undefined,
      })),
      MerchelloApi.getCommerceApiKeys().catch(() => ({ data: undefined, error: undefined })),
      MerchelloApi.queryAuditTrail({ page: 1, pageSize: 1 }).catch(() => ({
        data: undefined,
        error: undefined,
      })),
      MerchelloApi.getNotifications().catch(() => ({ data: undefined, error: undefined })),
    ]);

    if (!this.#isConnected || requestId !== this.#loadRequestId) return;

    if (webhooksRes.data) {
      const items = webhooksRes.data.items ?? [];
      this._totalWebhooksCount = webhooksRes.data.totalItems ?? items.length;
      this._activeWebhooksCount = items.filter((w) => w.isActive).length;
    } else {
      this._totalWebhooksCount = null;
      this._activeWebhooksCount = null;
    }

    if (apiKeysRes.data) {
      const keys = apiKeysRes.data.items ?? [];
      this._activeApiKeysCount = keys.filter((k) => k.isActive && !k.isRevoked).length;
    } else {
      this._activeApiKeysCount = null;
    }

    this._auditEventsCount = auditRes.data?.totalItems ?? null;
    this._notificationHandlersCount = notificationsRes.data?.totalHandlers ?? null;
    this._isLoading = false;
  }

  private _getSummaryForTool(key: DeveloperToolKey): DeveloperToolSummary | null {
    switch (key) {
      case "webhooks": {
        if (this._activeWebhooksCount === null) return null;
        if (this._activeWebhooksCount > 0) {
          return {
            tags: [
              {
                text: localizeTerm(
                  this,
                  "merchelloDeveloper_activeCount",
                  "%0% active",
                  this._activeWebhooksCount,
                ),
                color: "positive",
              },
            ],
          };
        }
        if ((this._totalWebhooksCount ?? 0) > 0) {
          return {
            tags: [
              {
                text: localizeTerm(
                  this,
                  "merchelloDeveloper_configuredCount",
                  "%0% configured",
                  this._totalWebhooksCount ?? 0,
                ),
              },
            ],
          };
        }
        return {
          tags: [
            {
              text: localizeTerm(this, "merchelloProviders_noneConfigured", "None configured"),
            },
          ],
        };
      }
      case "api-keys": {
        if (this._activeApiKeysCount === null) return null;
        return {
          tags: [
            this._activeApiKeysCount > 0
              ? {
                  text: localizeTerm(
                    this,
                    "merchelloDeveloper_activeCount",
                    "%0% active",
                    this._activeApiKeysCount,
                  ),
                  color: "positive",
                }
              : {
                  text: localizeTerm(this, "merchelloProviders_noneConfigured", "None configured"),
                },
          ],
        };
      }
      case "config-sync": {
        const isMultiStore =
          this.#storeController.isMultiStore && this.#storeController.stores.length > 1;
        const activeStore = this.#storeController.activeStore;
        const tags: DeveloperToolSummary["tags"] = [{ text: "JSON · uSync · Deploy" }];
        if (isMultiStore && activeStore) {
          tags.push({ text: activeStore.displayName });
        }
        return { tags };
      }
      case "audit-trail": {
        if (this._auditEventsCount === null) return null;
        return {
          tags: [
            {
              text:
                this._auditEventsCount === 1
                  ? localizeTerm(
                      this,
                      "merchelloDeveloper_auditEventSingular",
                      "%0% event",
                      this._auditEventsCount,
                    )
                  : localizeTerm(
                      this,
                      "merchelloDeveloper_auditEventPlural",
                      "%0% events",
                      this._auditEventsCount,
                    ),
            },
          ],
        };
      }
      case "notifications": {
        if (this._notificationHandlersCount === null) return null;
        return {
          tags: [
            {
              text:
                this._notificationHandlersCount === 1
                  ? localizeTerm(
                      this,
                      "merchelloDeveloper_handlerSingular",
                      "%0% handler",
                      this._notificationHandlersCount,
                    )
                  : localizeTerm(
                      this,
                      "merchelloDeveloper_handlerPlural",
                      "%0% handlers",
                      this._notificationHandlersCount,
                    ),
              color: this._notificationHandlersCount > 0 ? "positive" : "default",
            },
          ],
        };
      }
    }
  }

  private _renderToolCard(tool: DeveloperToolDefinition) {
    const title = localizeTerm(this, tool.labelKey, tool.fallbackLabel);
    const description = localizeTerm(this, tool.descriptionKey, tool.fallbackDescription);
    const summary = this._getSummaryForTool(tool.key);

    return html`
      <a class="hub-card" href=${tool.getHref()}>
        <div class="hub-card-header">
          <div class="hub-card-icon">
            <umb-icon name=${tool.icon}></umb-icon>
          </div>
          <div class="hub-card-title-group">
            <h3 class="hub-card-title">${title}</h3>
          </div>
          <uui-icon class="hub-card-arrow" name="icon-navigation-right"></uui-icon>
        </div>

        <p class="hub-card-description">${description}</p>

        <div class="hub-card-footer">
          ${this._isLoading && !summary
            ? html`
                <span class="hub-loading-dot">
                  ${localizeTerm(this, "merchelloCommon_loading", "Loading...")}
                </span>
              `
            : summary
              ? summary.tags.map(
                  (tag) => html`
                    <uui-tag look="secondary" color=${tag.color ?? "default"}>
                      ${tag.text}
                    </uui-tag>
                  `,
                )
              : nothing}
        </div>
      </a>
    `;
  }

  override render() {
    return html`
      <div class="hub-container">
        <uui-box
          headline=${localizeTerm(
            this,
            "merchelloDeveloper_overviewHeadline",
            "Developer Tools & Operations",
          )}>
          <p class="hub-intro">
            ${localizeTerm(
              this,
              "merchelloDeveloper_overviewIntro",
              "Select a developer tool below or expand Developer in the sidebar to manage webhooks, API keys, configuration sync, compliance audit logs, and notification handlers.",
            )}
          </p>

          <div class="hub-grid">
            ${DEVELOPER_TOOLS.map((tool) => this._renderToolCard(tool))}
          </div>
        </uui-box>
      </div>
    `;
  }

  static override readonly styles = [
    overviewHubStyles,
    css`
      uui-tag {
        font-size: 0.75rem;
      }
    `,
  ];
}

export default MerchelloDeveloperOverviewElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-developer-overview": MerchelloDeveloperOverviewElement;
  }
}
