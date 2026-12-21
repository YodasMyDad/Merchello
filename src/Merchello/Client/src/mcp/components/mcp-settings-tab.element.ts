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
import { UMB_CONFIRM_MODAL, UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import { MERCHELLO_STORE_CHANGED_EVENT } from "@stores/services/active-store.store.js";
import { formatDateTime, formatNumber } from "@shared/utils/formatting.js";
import { getApiKeysListHref } from "@shared/utils/navigation.js";
import { merchelloTableStyles } from "@shared/styles/table.styles.js";
import { localizeStatusLabel, localizeTerm } from "@localization/utils/localize.js";
import { MERCHELLO_MCP_API_KEY_MODAL } from "@mcp/modals/mcp-api-key-modal.token.js";
import { MERCHELLO_MCP_PROPOSAL_REVIEW_MODAL } from "@mcp/modals/mcp-proposal-review-modal.token.js";
import { MERCHELLO_MCP_PROVIDER_HANDOFF_MODAL } from "@mcp/modals/mcp-provider-handoff-modal.token.js";
import type {
  McpApiKeyDto,
  McpOAuthGrantDto,
  McpOverviewDto,
  McpProposalListItemDto,
  McpSelfTestResultDto,
  StoreConfigurationMcpDto,
} from "@mcp/types/mcp.types.js";

type QuickConnectTab = "cloud" | "desktop" | "pairing" | "tunnel";

const DEFAULT_MCP_CONFIG: StoreConfigurationMcpDto = {
  enabled: false,
  allowWriteProposals: false,
  publicBaseUrl: null,
  dailyToolCallQuota: 2000,
  defaultRateLimitPerMinute: 60,
  allowedScopes: [],
};

@customElement("merchello-mcp-settings-tab")
export class MerchelloMcpSettingsTabElement extends UmbElementMixin(LitElement) {
  @property({ type: Object })
  mcpConfig: StoreConfigurationMcpDto = { ...DEFAULT_MCP_CONFIG };

  @property({ type: Boolean })
  canWriteSettings = false;

  @state() private _overview: McpOverviewDto | null = null;
  @state() private _grants: McpOAuthGrantDto[] = [];
  @state() private _apiKeys: McpApiKeyDto[] = [];
  @state() private _proposals: McpProposalListItemDto[] = [];
  @state() private _isLoading = true;
  @state() private _loadError: string | null = null;
  @state() private _quickConnectTab: QuickConnectTab = "cloud";
  @state() private _copiedTarget: string | null = null;
  @state() private _isRunningSelfTest = false;
  @state() private _selfTestResult: McpSelfTestResultDto | null = null;
  @state() private _selfTestError: string | null = null;
  @state() private _dailyQuotaDraft: string | null = null;
  @state() private _dailyQuotaError: string | null = null;
  @state() private _rateLimitDraft: string | null = null;
  @state() private _rateLimitError: string | null = null;

  #modalManager?: UmbModalManagerContext;
  #notificationContext?: UmbNotificationContext;
  #isConnected = false;
  #loadRequestId = 0;
  #lastConfigRef?: StoreConfigurationMcpDto;

  #onStoreChanged = (): void => {
    if (!this.#isConnected) return;
    this._selfTestResult = null;
    this._selfTestError = null;
    this.resetDraftValidation();
    void this.refreshData();
  };

  constructor() {
    super();
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (context) => {
      this.#modalManager = context;
    });
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (context) => {
      this.#notificationContext = context;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#onStoreChanged);
    void this.refreshData();
  }

  override disconnectedCallback(): void {
    window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#onStoreChanged);
    super.disconnectedCallback();
    this.#isConnected = false;
  }

  public get hasValidationErrors(): boolean {
    return Boolean(this._dailyQuotaError || this._rateLimitError);
  }

  public resetDraftValidation(): void {
    const hadErrors = this.hasValidationErrors;
    this._dailyQuotaDraft = null;
    this._dailyQuotaError = null;
    this._rateLimitDraft = null;
    this._rateLimitError = null;
    if (hadErrors) {
      this._emitValidationChange();
    }
  }

  protected override willUpdate(changedProperties: Map<string, unknown>): void {
    super.willUpdate(changedProperties);
    if (changedProperties.has("mcpConfig") && this.mcpConfig !== this.#lastConfigRef) {
      this.#lastConfigRef = this.mcpConfig;
      // Clear stale draft values when mcpConfig is externally reloaded/reset
      if (!this._dailyQuotaError) {
        this._dailyQuotaDraft = null;
      }
      if (!this._rateLimitError) {
        this._rateLimitDraft = null;
      }
    }
  }

  public async refreshData(): Promise<void> {
    const requestId = ++this.#loadRequestId;
    this._isLoading = true;
    this._loadError = null;

    const [overviewRes, grantsRes, keysRes, proposalsRes] = await Promise.all([
      MerchelloApi.getMcpOverview(),
      MerchelloApi.getMcpGrants(),
      MerchelloApi.getMcpApiKeys(),
      MerchelloApi.getMcpProposals({ page: 1, pageSize: 25 }),
    ]);

    if (!this.#isConnected || requestId !== this.#loadRequestId) return;
    this._isLoading = false;

    if (overviewRes.error) {
      this._loadError =
        overviewRes.error.message ||
        localizeTerm(this, "merchelloMcp_failedToLoadStatus", "Failed to load MCP server status.");
    } else if (overviewRes.data) {
      this._overview = overviewRes.data;
    }

    this._grants = grantsRes.data?.items ?? [];
    this._apiKeys = keysRes.data?.items ?? [];
    this._proposals = proposalsRes.data?.items ?? [];
  }

  private _emitValidationChange(): void {
    this.dispatchEvent(
      new CustomEvent<{ isValid: boolean }>("mcp-validation-change", {
        detail: { isValid: !this.hasValidationErrors },
        bubbles: true,
        composed: true,
      }),
    );
  }

  private _handleDailyQuotaInput(e: Event): void {
    const raw = (e.target as HTMLInputElement).value;
    this._dailyQuotaDraft = raw;
    const trimmed = raw.trim();
    if (!/^\d+$/.test(trimmed)) {
      this._dailyQuotaError = localizeTerm(
        this,
        "merchelloMcp_dailyQuotaRangeError",
        "Enter a whole number between 10 and 100,000.",
      );
      this._emitValidationChange();
      return;
    }

    const parsed = Number.parseInt(trimmed, 10);
    if (!Number.isFinite(parsed) || parsed < 10 || parsed > 100000) {
      this._dailyQuotaError = localizeTerm(
        this,
        "merchelloMcp_dailyQuotaRangeError",
        "Enter a whole number between 10 and 100,000.",
      );
      this._emitValidationChange();
      return;
    }

    this._dailyQuotaError = null;
    this._emitValidationChange();
    this._emitConfigChange({ dailyToolCallQuota: parsed });
  }

  private _handleRateLimitInput(e: Event): void {
    const raw = (e.target as HTMLInputElement).value;
    this._rateLimitDraft = raw;
    const trimmed = raw.trim();
    if (!/^\d+$/.test(trimmed)) {
      this._rateLimitError = localizeTerm(
        this,
        "merchelloMcp_rateLimitRangeError",
        "Enter a whole number between 1 and 600.",
      );
      this._emitValidationChange();
      return;
    }

    const parsed = Number.parseInt(trimmed, 10);
    if (!Number.isFinite(parsed) || parsed < 1 || parsed > 600) {
      this._rateLimitError = localizeTerm(
        this,
        "merchelloMcp_rateLimitRangeError",
        "Enter a whole number between 1 and 600.",
      );
      this._emitValidationChange();
      return;
    }

    this._rateLimitError = null;
    this._emitValidationChange();
    this._emitConfigChange({ defaultRateLimitPerMinute: parsed });
  }

  private _emitConfigChange(patch: Partial<StoreConfigurationMcpDto>): void {
    const next: StoreConfigurationMcpDto = {
      ...(this.mcpConfig ?? DEFAULT_MCP_CONFIG),
      ...patch,
    };
    this.#lastConfigRef = next;
    this.mcpConfig = next;
    this.dispatchEvent(
      new CustomEvent<StoreConfigurationMcpDto>("mcp-config-change", {
        detail: next,
        bubbles: true,
        composed: true,
      }),
    );
  }

  private async _copyText(targetKey: string, text: string): Promise<void> {
    if (!text) return;
    try {
      await navigator.clipboard?.writeText(text);
      this._copiedTarget = targetKey;
      setTimeout(() => {
        if (this.#isConnected && this._copiedTarget === targetKey) {
          this._copiedTarget = null;
        }
      }, 2000);
    } catch {
      this._copiedTarget = null;
    }
  }

  private async _handleRunSelfTest(): Promise<void> {
    if (this._isRunningSelfTest) return;

    this._isRunningSelfTest = true;
    this._selfTestResult = null;
    this._selfTestError = null;

    const { data, error } = await MerchelloApi.runMcpSelfTest();
    if (!this.#isConnected) return;
    this._isRunningSelfTest = false;

    if (error || !data) {
      this._selfTestError =
        error?.message ||
        localizeTerm(this, "merchelloMcp_selfTestFailed", "MCP self-test failed.");
      return;
    }

    this._selfTestResult = data;
  }

  private async _handleDisconnectGrant(grant: McpOAuthGrantDto): Promise<void> {
    if (!this.canWriteSettings) return;

    if (this.#modalManager) {
      const confirmModal = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
        data: {
          headline: localizeTerm(
            this,
            "merchelloMcp_disconnectGrantHeadline",
            "Disconnect %0%",
            grant.clientName,
          ),
          content: localizeTerm(
            this,
            "merchelloMcp_disconnectGrantContent",
            'Immediately revoke OAuth access and refresh tokens for "%0%"? Any active AI session will receive 401 Unauthorized.',
            grant.clientName,
          ),
          confirmLabel: localizeTerm(this, "merchelloMcp_disconnectButton", "Disconnect"),
          color: "danger",
        },
      });
      try {
        await confirmModal?.onSubmit();
      } catch {
        return;
      }
    }

    const { error } = await MerchelloApi.revokeMcpGrant(grant.id);
    if (!this.#isConnected) return;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloMcp_disconnectFailedHeadline", "Disconnect failed"),
          message: error.message,
        },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloMcp_appDisconnectedHeadline", "App disconnected"),
        message: localizeTerm(
          this,
          "merchelloMcp_appDisconnectedMessage",
          "%0% access has been revoked.",
          grant.clientName,
        ),
      },
    });
    await this.refreshData();
  }

  private async _handleOpenCreateApiKey(): Promise<void> {
    if (!this.canWriteSettings || !this.#modalManager) return;

    const modalContext = this.#modalManager.open(this, MERCHELLO_MCP_API_KEY_MODAL, {
      data: {
        supportedScopes: this._overview?.supportedScopes ?? [],
        allowWriteProposals: Boolean(this._overview?.allowWriteProposals || this.mcpConfig.allowWriteProposals),
        defaultRateLimitPerMinute: this.mcpConfig.defaultRateLimitPerMinute || 60,
      },
    });

    try {
      const result = await modalContext?.onSubmit();
      if (result?.created && this.#isConnected) {
        await this.refreshData();
      }
    } catch {
      // Cancelled
    }
  }

  private async _handleRevokeApiKey(apiKey: McpApiKeyDto): Promise<void> {
    if (!this.canWriteSettings) return;

    if (this.#modalManager) {
      const confirmModal = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
        data: {
          headline: localizeTerm(
            this,
            "merchelloMcp_revokeApiKeyHeadline",
            'Revoke API key "%0%"',
            apiKey.name,
          ),
          content: localizeTerm(
            this,
            "merchelloMcp_revokeApiKeyContent",
            'Immediately revoke key "%0%..."? Clients using this key will lose access immediately.',
            apiKey.keyPrefix,
          ),
          confirmLabel: localizeTerm(this, "merchelloMcp_revokeKeyButton", "Revoke Key"),
          color: "danger",
        },
      });
      try {
        await confirmModal?.onSubmit();
      } catch {
        return;
      }
    }

    const { error } = await MerchelloApi.revokeMcpApiKey(apiKey.id);
    if (!this.#isConnected) return;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloMcp_revokeFailedHeadline", "Revoke failed"),
          message: error.message,
        },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloMcp_apiKeyRevokedHeadline", "API key revoked"),
        message: localizeTerm(
          this,
          "merchelloMcp_apiKeyRevokedMessage",
          '"%0%" has been revoked.',
          apiKey.name,
        ),
      },
    });
    await this.refreshData();
  }

  private async _handleReviewProposal(proposal: McpProposalListItemDto): Promise<void> {
    const isPending = proposal.status === "Pending" && !proposal.isExpired;
    if (!this.#modalManager || (isPending && !this.canWriteSettings)) return;

    if (proposal.mode === "ProviderSecretHandoff") {
      const modalContext = this.#modalManager.open(this, MERCHELLO_MCP_PROVIDER_HANDOFF_MODAL, {
        data: { proposalId: proposal.id },
      });
      try {
        await modalContext?.onSubmit();
        if (this.#isConnected) {
          await this.refreshData();
        }
      } catch {
        // Cancelled
      }
      return;
    }

    const modalContext = this.#modalManager.open(this, MERCHELLO_MCP_PROPOSAL_REVIEW_MODAL, {
      data: { proposalId: proposal.id },
    });
    try {
      await modalContext?.onSubmit();
      if (this.#isConnected) {
        await this.refreshData();
      }
    } catch {
      // Cancelled
    }
  }

  private async _handleCancelProposal(proposal: McpProposalListItemDto): Promise<void> {
    if (!this.canWriteSettings) return;
    if (this.#modalManager) {
      const confirmModal = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
        data: {
          headline: localizeTerm(this, "merchelloMcp_cancelProposalHeadline", "Cancel AI proposal"),
          content: localizeTerm(
            this,
            "merchelloMcp_cancelProposalContent",
            'Cancel "%0%"? No store changes will be applied.',
            proposal.title,
          ),
          confirmLabel: localizeTerm(this, "merchelloMcp_cancelProposalButton", "Cancel Proposal"),
          color: "danger",
        },
      });
      try {
        await confirmModal?.onSubmit();
      } catch {
        return;
      }
    }

    const result = await MerchelloApi.cancelMcpProposal(proposal.id);
    if (!this.#isConnected) return;

    if (result.error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloMcp_cancelFailedHeadline", "Cancel failed"),
          message: result.error.message,
        },
      });
      return;
    }

    await this.refreshData();
  }

  private _renderQuickConnectBody(): unknown {
    const snippets = this._overview?.quickConnectSnippets;
    const serverUrl = snippets?.mcpServerUrl || this._overview?.mcpEndpointUrl || "";

    if (this._quickConnectTab === "cloud") {
      return html`
        <div class="guide-panel">
          <ol class="guide-steps">
            <li>
              ${localizeTerm(this, "merchelloMcp_guideCloudStep1Prefix", "Save your settings with")}
              <strong>${localizeTerm(this, "merchelloMcp_enableMcpServerLabel", "Enable MCP Server")}</strong>
              ${localizeTerm(this, "merchelloMcp_guideCloudStep1Suffix", "turned on.")}
            </li>
            <li>
              ${localizeTerm(this, "merchelloMcp_guideCloudStep2Part1", "In")}
              <strong>Claude.ai</strong>
              ${localizeTerm(this, "merchelloMcp_guideCloudStep2Part2", "(Settings → Connectors → Add Custom Connector) or")}
              <strong>ChatGPT</strong>
              ${localizeTerm(this, "merchelloMcp_guideCloudStep2Part3", "(Apps / Connectors → MCP Server), paste the MCP Server URL above.")}
            </li>
            <li>
              ${localizeTerm(this, "merchelloMcp_guideCloudStep3Prefix", "Click")}
              <strong>${localizeTerm(this, "merchelloMcp_guideCloudStep3Connect", "Connect")}</strong>${localizeTerm(
                this,
                "merchelloMcp_guideCloudStep3Suffix",
                ". Your AI client automatically discovers Merchello's OAuth 2.1 + PKCE metadata and opens Umbraco Backoffice for you to approve exact scopes.",
              )}
            </li>
            <li>
              ${localizeTerm(this, "merchelloMcp_guideCloudStep4Prefix", "Start with a prompt like")}
              <em>${localizeTerm(this, "merchelloMcp_guideCloudStep4Prompt", '"Inspect my store and walk me through setting up Merchello"')}</em>
              ${localizeTerm(this, "merchelloMcp_guideCloudStep4Suffix", "or paste a product catalogue to stage in DataSync.")}
            </li>
          </ol>
        </div>
      `;
    }

    if (this._quickConnectTab === "desktop") {
      const copiedText = localizeTerm(this, "merchelloCommon_copied", "Copied");
      const copyText = localizeTerm(this, "merchelloCommon_copy", "Copy");

      return html`
        <div class="guide-panel">
          <p class="hint">
            ${localizeTerm(this, "merchelloMcp_guideDesktopHintPrefix", "Use OAuth via")}
            <code>mcp-remote</code>
            ${localizeTerm(this, "merchelloMcp_guideDesktopHintSuffix", "or create a scoped API key below for local desktop & IDE MCP clients:")}
          </p>

          ${snippets?.claudeDesktopJson
            ? html`
                <div class="snippet-block">
                  <div class="snippet-header">
                    <strong>Claude Desktop (<code>claude_desktop_config.json</code>)</strong>
                    <uui-button
                      look="secondary"
                      compact
                      label=${localizeTerm(this, "merchelloMcp_copyClaudeDesktopAria", "Copy Claude Desktop config")}
                      @click=${() => void this._copyText("claude-desktop", snippets.claudeDesktopJson)}>
                      ${this._copiedTarget === "claude-desktop" ? copiedText : copyText}
                    </uui-button>
                  </div>
                  <pre class="code-snippet"><code>${snippets.claudeDesktopJson}</code></pre>
                </div>
              `
            : nothing}

          ${snippets?.cursorJson
            ? html`
                <div class="snippet-block">
                  <div class="snippet-header">
                    <strong>Cursor (<code>.cursor/mcp.json</code>)</strong>
                    <uui-button
                      look="secondary"
                      compact
                      label=${localizeTerm(this, "merchelloMcp_copyCursorAria", "Copy Cursor config")}
                      @click=${() => void this._copyText("cursor", snippets.cursorJson)}>
                      ${this._copiedTarget === "cursor" ? copiedText : copyText}
                    </uui-button>
                  </div>
                  <pre class="code-snippet"><code>${snippets.cursorJson}</code></pre>
                </div>
              `
            : nothing}

          ${snippets?.vsCodeJson
            ? html`
                <div class="snippet-block">
                  <div class="snippet-header">
                    <strong>VS Code / GitHub Copilot (<code>.vscode/mcp.json</code>)</strong>
                    <uui-button
                      look="secondary"
                      compact
                      label=${localizeTerm(this, "merchelloMcp_copyVsCodeAria", "Copy VS Code config")}
                      @click=${() => void this._copyText("vscode", snippets.vsCodeJson!)}>
                      ${this._copiedTarget === "vscode" ? copiedText : copyText}
                    </uui-button>
                  </div>
                  <pre class="code-snippet"><code>${snippets.vsCodeJson}</code></pre>
                </div>
              `
            : nothing}

          ${snippets?.claudeCodeCommand
            ? html`
                <div class="snippet-block">
                  <div class="snippet-header">
                    <strong>Claude Code CLI</strong>
                    <uui-button
                      look="secondary"
                      compact
                      label=${localizeTerm(this, "merchelloMcp_copyClaudeCodeAria", "Copy Claude Code command")}
                      @click=${() => void this._copyText("claude-code", snippets.claudeCodeCommand)}>
                      ${this._copiedTarget === "claude-code" ? copiedText : copyText}
                    </uui-button>
                  </div>
                  <pre class="code-snippet"><code>${snippets.claudeCodeCommand}</code></pre>
                </div>
              `
            : nothing}

          ${!snippets?.claudeDesktopJson && serverUrl
            ? html`<pre class="code-snippet"><code>${serverUrl}</code></pre>`
            : nothing}
        </div>
      `;
    }

    if (this._quickConnectTab === "pairing") {
      const copiedText = localizeTerm(this, "merchelloCommon_copied", "Copied");
      const copyText = localizeTerm(this, "merchelloCommon_copy", "Copy");

      return html`
        <div class="guide-panel" data-testid="quick-connect-pairing-panel">
          <p class="hint">
            ${localizeTerm(this, "merchelloMcp_guidePairingHintPart1", "Pair Umbraco's Developer MCP (")}<code>@umbraco-cms/mcp-dev</code>${localizeTerm(
              this,
              "merchelloMcp_guidePairingHintPart2",
              ") for CMS modelling with Merchello's built-in",
            )}
            <code>/merchello/mcp</code>
            ${localizeTerm(
              this,
              "merchelloMcp_guidePairingHintPart3",
              "for guarded commerce workflows, and use modes/collections/slices to keep LLM token usage low:",
            )}
          </p>

          ${snippets?.pairedUmbracoMcpJson
            ? html`
                <div class="snippet-block">
                  <div class="snippet-header">
                    <strong>${localizeTerm(this, "merchelloMcp_pairedUmbracoMcpHeadline", "Paired Umbraco MCP + Merchello MCP")}</strong>
                    <uui-button
                      look="secondary"
                      compact
                      label=${localizeTerm(this, "merchelloMcp_copyPairedUmbracoAria", "Copy paired Umbraco + Merchello config")}
                      @click=${() => void this._copyText("paired-umbraco", snippets.pairedUmbracoMcpJson!)}>
                      ${this._copiedTarget === "paired-umbraco" ? copiedText : copyText}
                    </uui-button>
                  </div>
                  <pre class="code-snippet"><code>${snippets.pairedUmbracoMcpJson}</code></pre>
                </div>
              `
            : nothing}

          ${snippets?.filteringHint
            ? html`
                <div class="snippet-block">
                  <div class="snippet-header">
                    <strong>${localizeTerm(this, "merchelloMcp_toolFilteringHeadline", "Tool Filtering (Modes, Collections, Slices & Multi-Store)")}</strong>
                  </div>
                  <pre class="code-snippet"><code>${snippets.filteringHint}</code></pre>
                </div>
              `
            : nothing}
        </div>
      `;
    }

    return html`
      <div class="guide-panel">
        <p class="hint">
          ${localizeTerm(
            this,
            "merchelloMcp_guideTunnelHintPrefix",
            "Cloud clients (ChatGPT and Claude.ai) require a publicly reachable HTTPS URL. During local development, expose your local Umbraco site with a temporary HTTPS tunnel and set",
          )}
          <strong>${localizeTerm(this, "merchelloMcp_publicBaseUrlLabel", "Public Base URL")}</strong>
          ${localizeTerm(this, "merchelloMcp_guideTunnelHintSuffix", "above:")}
        </p>
        <pre class="code-snippet"><code>${snippets?.localhostTunnelHint || "devtunnel host -p 44300 --allow-anonymous\n# or\ncloudflared tunnel --url https://localhost:44300"}</code></pre>
      </div>
    `;
  }

  private _renderProposalStatusBadge(proposal: McpProposalListItemDto): unknown {
    const cssClass = proposal.statusCssClass || "default";
    return html`<span class="status-badge status-${cssClass}">${localizeStatusLabel(this, proposal.statusLabel || proposal.status, proposal.statusCssClass)}</span>`;
  }

  override render() {
    if (this._isLoading) {
      return html`<div class="loading-center"><uui-loader></uui-loader></div>`;
    }

    const config = this.mcpConfig ?? DEFAULT_MCP_CONFIG;
    const hostLocked = this._overview?.hostAllowEnable === false;
    const serverUrl = this._overview?.mcpEndpointUrl || this._overview?.quickConnectSnippets?.mcpServerUrl || "";
    const activeGrants = this._grants.filter((g) => g.isActive);
    const activeKeys = this._apiKeys.filter((k) => k.isActive);
    const enableMcpServerLabel = localizeTerm(this, "merchelloMcp_enableMcpServerLabel", "Enable MCP Server");
    const allowWriteProposalsLabel = localizeTerm(this, "merchelloMcp_allowWriteProposalsLabel", "Allow AI Write Proposals");
    const testMcpConnectionLabel = localizeTerm(this, "merchelloMcp_testMcpConnection", "Test MCP Connection");
    const createApiKeyLabel = localizeTerm(this, "merchelloMcp_createApiKey", "Create API Key");
    const tabCloudLabel = localizeTerm(this, "merchelloMcp_tabCloud", "Claude.ai / ChatGPT");
    const tabDesktopAria = localizeTerm(
      this,
      "merchelloMcp_tabDesktopAria",
      "Claude Desktop / Cursor / VS Code / Claude Code",
    );
    const tabDesktopLabel = localizeTerm(this, "merchelloMcp_tabDesktop", "IDE & Desktop Clients");
    const tabPairingAria = localizeTerm(
      this,
      "merchelloMcp_tabPairingAria",
      "Umbraco MCP Pairing & Filters",
    );
    const tabPairingLabel = localizeTerm(this, "merchelloMcp_tabPairing", "Umbraco MCP & Filters");
    const tabTunnelLabel = localizeTerm(this, "merchelloMcp_tabTunnel", "Localhost Dev Tunnel");

    return html`
      ${this._loadError
        ? html`
            <div class="error-banner" role="alert">
              <uui-icon name="icon-alert"></uui-icon>
              <span>${this._loadError}</span>
              <uui-button
                look="secondary"
                compact
                label=${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                @click=${() => void this.refreshData()}>
                ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
              </uui-button>
            </div>
          `
        : nothing}

      ${hostLocked
        ? html`
            <div class="warning-callout" role="status" data-testid="host-locked-banner">
              <uui-icon name="icon-lock"></uui-icon>
              <div>
                <strong>${localizeTerm(this, "merchelloMcp_hostLockedTitle", "MCP Server disabled by host configuration")}</strong>
                <p>
                  <code>Merchello:Mcp:AllowEnable</code>
                  ${localizeTerm(this, "merchelloMcp_hostLockedBodyPart1", "is set to")}
                  <code>false</code>
                  ${localizeTerm(this, "merchelloMcp_hostLockedBodyPart2", "in")}
                  <code>appsettings.json</code>${localizeTerm(
                    this,
                    "merchelloMcp_hostLockedBodyPart3",
                    ". Update your host deployment configuration to allow enabling the MCP server from Backoffice.",
                  )}
                </p>
              </div>
            </div>
          `
        : nothing}

      <div class="info-callout" role="note">
        <uui-icon name="icon-info"></uui-icon>
        <div class="info-callout-body">
          <strong>${localizeTerm(this, "merchelloMcp_apiKeyDistinctionTitle", "MCP AI Agent Keys vs M2M Admin API Keys")}</strong>
          <p>
            ${localizeTerm(
              this,
              "merchelloMcp_apiKeyDistinctionBody",
              "Keys and OAuth grants managed here authorise AI assistants (Claude, ChatGPT, Cursor, VS Code) to read store context and stage reviewable proposals over /merchello/mcp. For server-to-server REST API automation (ERP, headless jobs, webhooks), manage M2M keys in",
            )}
            <a class="inline-nav-link" href=${getApiKeysListHref()}>
              ${localizeTerm(this, "merchelloMcp_m2mApiKeysLink", "Merchello > API Keys")}
            </a>.
          </p>
        </div>
      </div>

      <uui-box headline=${localizeTerm(this, "merchelloMcp_builtInMcpServerHeadline", "Built-In MCP Server")}>
        <umb-property-layout
          label=${enableMcpServerLabel}
          description=${localizeTerm(
            this,
            "merchelloMcp_enableMcpServerDesc",
            "Expose Merchello's OAuth 2.1 + Streamable HTTP MCP endpoint at /merchello/mcp for Claude, ChatGPT, and IDE assistants.",
          )}>
          <div slot="editor">
            <uui-toggle
              data-testid="mcp-enabled-toggle"
              label=${enableMcpServerLabel}
              .checked=${config.enabled}
              ?disabled=${hostLocked || !this.canWriteSettings}
              @change=${(e: Event) =>
                this._emitConfigChange({ enabled: (e.target as HTMLInputElement).checked })}>
              <uui-visually-hidden>${enableMcpServerLabel}</uui-visually-hidden>
            </uui-toggle>
          </div>
        </umb-property-layout>

        <umb-property-layout
          label=${allowWriteProposalsLabel}
          description=${localizeTerm(
            this,
            "merchelloMcp_allowWriteProposalsDesc",
            "Allow connected AI assistants to stage guarded setup, catalogue, and provider handoff proposals. Every proposal still requires explicit human approval inside Umbraco Backoffice.",
          )}>
          <div slot="editor">
            <uui-toggle
              data-testid="mcp-allow-write-toggle"
              label=${allowWriteProposalsLabel}
              .checked=${config.allowWriteProposals}
              ?disabled=${hostLocked || !config.enabled || !this.canWriteSettings}
              @change=${(e: Event) =>
                this._emitConfigChange({ allowWriteProposals: (e.target as HTMLInputElement).checked })}>
              <uui-visually-hidden>${allowWriteProposalsLabel}</uui-visually-hidden>
            </uui-toggle>
          </div>
        </umb-property-layout>

        <umb-property-layout
          label=${localizeTerm(this, "merchelloMcp_publicBaseUrlLabel", "Public Base URL")}
          description=${localizeTerm(
            this,
            "merchelloMcp_publicBaseUrlDesc",
            "Optional HTTPS base URL override for OAuth metadata and Backoffice deep links (useful behind reverse proxies or localhost dev tunnels).",
          )}>
          <div slot="editor">
            <uui-input
              label=${localizeTerm(this, "merchelloMcp_publicBaseUrlAria", "MCP Public Base URL")}
              placeholder="https://store.example.com"
              .value=${config.publicBaseUrl ?? ""}
              ?disabled=${!this.canWriteSettings}
              @input=${(e: Event) => {
                const val = (e.target as HTMLInputElement).value.trim();
                this._emitConfigChange({ publicBaseUrl: val || null });
              }}>
            </uui-input>
          </div>
        </umb-property-layout>

        <umb-property-layout
          label=${localizeTerm(this, "merchelloMcp_dailyQuotaLabel", "Daily Tool Call Quota")}
          description=${localizeTerm(
            this,
            "merchelloMcp_dailyQuotaDesc",
            "Maximum total MCP tool calls permitted per day across connected AI apps and API keys.",
          )}>
          <div slot="editor">
            <uui-input
              label=${localizeTerm(this, "merchelloMcp_dailyQuotaAria", "Daily tool call quota")}
              type="number"
              min="10"
              max="100000"
              .value=${this._dailyQuotaDraft ?? String(config.dailyToolCallQuota ?? 2000)}
              ?error=${Boolean(this._dailyQuotaError)}
              ?disabled=${!this.canWriteSettings}
              @input=${this._handleDailyQuotaInput}>
            </uui-input>
            ${this._dailyQuotaError
              ? html`<div class="field-error" role="alert">${this._dailyQuotaError}</div>`
              : nothing}
          </div>
        </umb-property-layout>

        <umb-property-layout
          label=${localizeTerm(this, "merchelloMcp_defaultRateLimitLabel", "Default Rate Limit (Requests / Min)")}
          description=${localizeTerm(
            this,
            "merchelloMcp_defaultRateLimitDesc",
            "Default per-credential requests per minute limit for OAuth grants and newly minted API keys.",
          )}>
          <div slot="editor">
            <uui-input
              label=${localizeTerm(this, "merchelloMcp_defaultRateLimitAria", "Default rate limit per minute")}
              type="number"
              min="1"
              max="600"
              .value=${this._rateLimitDraft ?? String(config.defaultRateLimitPerMinute ?? 60)}
              ?error=${Boolean(this._rateLimitError)}
              ?disabled=${!this.canWriteSettings}
              @input=${this._handleRateLimitInput}>
            </uui-input>
            ${this._rateLimitError
              ? html`<div class="field-error" role="alert">${this._rateLimitError}</div>`
              : nothing}
          </div>
        </umb-property-layout>

        ${!config.enabled && !hostLocked
          ? html`
              <div class="disabled-hint" data-testid="mcp-disabled-notice">
                ${localizeTerm(this, "merchelloMcp_disabledHintPart1", "MCP Server is currently off. Toggle")}
                <strong>${enableMcpServerLabel}</strong>
                ${localizeTerm(this, "merchelloMcp_disabledHintPart2", "on and click")}
                <strong>${localizeTerm(this, "merchelloSettings_saveSettings", "Save settings")}</strong>
                ${localizeTerm(this, "merchelloMcp_disabledHintPart3", "to start accepting AI connections.")}
              </div>
            `
          : nothing}
      </uui-box>

      <uui-box headline=${localizeTerm(this, "merchelloMcp_quickConnectHeadline", "Quick Connect & Diagnostics")}>
        <div slot="header-actions">
          <uui-button
            look="secondary"
            compact
            label=${testMcpConnectionLabel}
            data-testid="run-self-test-button"
            .state=${this._isRunningSelfTest ? "waiting" : undefined}
            ?disabled=${this._isRunningSelfTest || hostLocked}
            @click=${this._handleRunSelfTest}>
            ${testMcpConnectionLabel}
          </uui-button>
        </div>

        <div class="endpoint-row">
          <span class="endpoint-label">${localizeTerm(this, "merchelloMcp_mcpServerUrlLabel", "MCP Server URL")}</span>
          <code class="endpoint-url">${serverUrl || "/merchello/mcp"}</code>
          <uui-button
            look="secondary"
            compact
            label=${localizeTerm(this, "merchelloMcp_copyMcpServerUrlAria", "Copy MCP Server URL")}
            ?disabled=${!serverUrl}
            @click=${() => void this._copyText("endpoint", serverUrl)}>
            ${this._copiedTarget === "endpoint"
              ? localizeTerm(this, "merchelloCommon_copied", "Copied")
              : localizeTerm(this, "merchelloMcp_copyUrlButton", "Copy URL")}
          </uui-button>
        </div>

        ${this._selfTestError
          ? html`
              <div class="error-banner" role="alert">
                <uui-icon name="icon-alert"></uui-icon>
                <span>${this._selfTestError}</span>
              </div>
            `
          : nothing}

        ${this._selfTestResult
          ? html`
              <div
                class="self-test-result ${this._selfTestResult.succeeded ? "ok" : "fail"}"
                data-testid="self-test-output"
                role="status">
                <strong>
                  ${this._selfTestResult.succeeded
                    ? localizeTerm(
                        this,
                        "merchelloMcp_selfTestConnected",
                        "Connected · %0% %1%",
                        this._selfTestResult.serverName,
                        this._selfTestResult.serverVersion,
                      )
                    : localizeTerm(this, "merchelloMcp_selfTestFailedShort", "MCP self-test failed")}
                </strong>
                <div class="self-test-metrics">
                  <span>${localizeTerm(this, "merchelloMcp_selfTestProtocol", "Protocol:")} <code>${this._selfTestResult.protocolVersion}</code></span>
                  <span>${localizeTerm(this, "merchelloMcp_selfTestTools", "Tools: %0%", formatNumber(this._selfTestResult.toolCount, 0))}</span>
                  <span>${localizeTerm(this, "merchelloMcp_selfTestResources", "Resources: %0%", formatNumber(this._selfTestResult.resourceCount, 0))}</span>
                  ${typeof this._selfTestResult.resourceTemplateCount === "number"
                    ? html`<span>${localizeTerm(this, "merchelloMcp_selfTestTemplates", "Templates: %0%", formatNumber(this._selfTestResult.resourceTemplateCount, 0))}</span>`
                    : nothing}
                  <span>${localizeTerm(this, "merchelloMcp_selfTestPrompts", "Prompts: %0%", formatNumber(this._selfTestResult.promptCount, 0))}</span>
                </div>
                ${this._selfTestResult.errorMessage
                  ? html`<div class="self-test-error">${this._selfTestResult.errorMessage}</div>`
                  : nothing}
              </div>
            `
          : nothing}

        <uui-tab-group class="inner-tabs">
          <uui-tab
            label=${tabCloudLabel}
            ?active=${this._quickConnectTab === "cloud"}
            @click=${() => (this._quickConnectTab = "cloud")}>
            ${tabCloudLabel}
          </uui-tab>
          <uui-tab
            label=${tabDesktopAria}
            ?active=${this._quickConnectTab === "desktop"}
            @click=${() => (this._quickConnectTab = "desktop")}>
            ${tabDesktopLabel}
          </uui-tab>
          <uui-tab
            label=${tabPairingAria}
            data-testid="quick-connect-pairing-tab"
            ?active=${this._quickConnectTab === "pairing"}
            @click=${() => (this._quickConnectTab = "pairing")}>
            ${tabPairingLabel}
          </uui-tab>
          <uui-tab
            label=${tabTunnelLabel}
            ?active=${this._quickConnectTab === "tunnel"}
            @click=${() => (this._quickConnectTab = "tunnel")}>
            ${tabTunnelLabel}
          </uui-tab>
        </uui-tab-group>

        ${this._renderQuickConnectBody()}
      </uui-box>

      <uui-box
        headline=${localizeTerm(
          this,
          "merchelloMcp_connectedAppsHeadline",
          "Connected AI Apps (%0%)",
          formatNumber(activeGrants.length, 0),
        )}>
        ${activeGrants.length === 0
          ? html`<p class="empty-note">${localizeTerm(
              this,
              "merchelloMcp_noConnectedApps",
              "No OAuth AI apps connected yet. Paste your MCP Server URL into Claude.ai or ChatGPT to authorise a connection.",
            )}</p>`
          : html`
              <div class="table-container">
                <uui-table>
                  <uui-table-head>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloMcp_colApplication", "Application")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloMcp_colScopes", "Scopes")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloMcp_colAuthorisedBy", "Authorised By")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloMcp_colLastUsed", "Last Used")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_actions", "Actions")}</uui-table-head-cell>
                  </uui-table-head>
                  ${activeGrants.map(
                    (grant) => html`
                      <uui-table-row>
                        <uui-table-cell><strong>${grant.clientName}</strong></uui-table-cell>
                        <uui-table-cell>
                          <div class="scope-chips">
                            ${grant.scopes.map((s) => html`<span class="scope-chip">${s}</span>`)}
                          </div>
                        </uui-table-cell>
                        <uui-table-cell>${grant.userName}</uui-table-cell>
                        <uui-table-cell>${grant.lastUsedAtUtc ? formatDateTime(grant.lastUsedAtUtc) : localizeTerm(this, "merchelloCommon_never", "Never")}</uui-table-cell>
                        <uui-table-cell>
                          ${this.canWriteSettings
                            ? html`
                                <uui-button
                                  look="secondary"
                                  color="danger"
                                  compact
                                  label=${localizeTerm(this, "merchelloMcp_disconnectNamedAria", "Disconnect %0%", grant.clientName)}
                                  data-testid="disconnect-grant-${grant.id}"
                                  @click=${() => void this._handleDisconnectGrant(grant)}>
                                  ${localizeTerm(this, "merchelloMcp_disconnectButton", "Disconnect")}
                                </uui-button>
                              `
                            : nothing}
                        </uui-table-cell>
                      </uui-table-row>
                    `,
                  )}
                </uui-table>
              </div>
            `}
      </uui-box>

      <uui-box
        headline=${localizeTerm(
          this,
          "merchelloMcp_scopedApiKeysHeadline",
          "Scoped API Keys (%0%)",
          formatNumber(activeKeys.length, 0),
        )}>
        ${this.canWriteSettings
          ? html`
              <div slot="header-actions">
                <uui-button
                  look="primary"
                  compact
                  label=${createApiKeyLabel}
                  data-testid="create-api-key-button"
                  ?disabled=${hostLocked}
                  @click=${this._handleOpenCreateApiKey}>
                  ${createApiKeyLabel}
                </uui-button>
              </div>
            `
          : nothing}

        ${activeKeys.length === 0
          ? html`<p class="empty-note">${localizeTerm(
              this,
              "merchelloMcp_noActiveApiKeys",
              "No active MCP API keys. Create a scoped key for local CLI, CI, or IDE integrations.",
            )}</p>`
          : html`
              <div class="table-container">
                <uui-table>
                  <uui-table-head>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_name", "Name")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloMcp_colPrefix", "Prefix")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloMcp_colScopes", "Scopes")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_expires", "Expires")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloMcp_colLastUsed", "Last Used")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_actions", "Actions")}</uui-table-head-cell>
                  </uui-table-head>
                  ${activeKeys.map(
                    (key) => html`
                      <uui-table-row>
                        <uui-table-cell><strong>${key.name}</strong></uui-table-cell>
                        <uui-table-cell><code>${key.keyPrefix}...</code></uui-table-cell>
                        <uui-table-cell>
                          <div class="scope-chips">
                            ${key.scopes.map((s) => html`<span class="scope-chip">${s}</span>`)}
                          </div>
                        </uui-table-cell>
                        <uui-table-cell>${key.expiresAtUtc ? formatDateTime(key.expiresAtUtc) : localizeTerm(this, "merchelloMcp_noExpiry", "No expiry")}</uui-table-cell>
                        <uui-table-cell>${key.lastUsedAtUtc ? formatDateTime(key.lastUsedAtUtc) : localizeTerm(this, "merchelloCommon_never", "Never")}</uui-table-cell>
                        <uui-table-cell>
                          ${this.canWriteSettings
                            ? html`
                                <uui-button
                                  look="secondary"
                                  color="danger"
                                  compact
                                  label=${localizeTerm(this, "merchelloMcp_revokeNamedAria", "Revoke %0%", key.name)}
                                  @click=${() => void this._handleRevokeApiKey(key)}>
                                  ${localizeTerm(this, "merchelloMcp_revokeButton", "Revoke")}
                                </uui-button>
                              `
                            : nothing}
                        </uui-table-cell>
                      </uui-table-row>
                    `,
                  )}
                </uui-table>
              </div>
            `}
      </uui-box>

      <uui-box headline=${localizeTerm(this, "merchelloMcp_aiActionProposalsHeadline", "AI Action Proposals")}>
        <div slot="header-actions">
          <uui-button
            look="secondary"
            compact
            label=${localizeTerm(this, "merchelloMcp_refreshProposalsAria", "Refresh proposals")}
            @click=${() => void this.refreshData()}>
            ${localizeTerm(this, "merchelloCommon_refresh", "Refresh")}
          </uui-button>
        </div>

        ${this._proposals.length === 0
          ? html`<p class="empty-note">${localizeTerm(
              this,
              "merchelloMcp_noProposalsYet",
              "No staged AI proposals yet. When an AI assistant proposes store setup, settings, catalogue, or provider changes, they appear here for review.",
            )}</p>`
          : html`
              <div class="table-container">
                <uui-table>
                  <uui-table-head>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloMcp_colProposal", "Proposal")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloMcp_colAction", "Action")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_status", "Status")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_expires", "Expires")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_actions", "Actions")}</uui-table-head-cell>
                  </uui-table-head>
                  ${this._proposals.map((proposal) => {
                    const isPending = proposal.status === "Pending" && !proposal.isExpired;
                    const canMutatePending = isPending && this.canWriteSettings;
                    return html`
                      <uui-table-row>
                        <uui-table-cell>
                          <div class="proposal-title">${proposal.title}</div>
                          <div class="proposal-sub">${proposal.summary}</div>
                        </uui-table-cell>
                        <uui-table-cell><code>${proposal.actionKind}</code></uui-table-cell>
                        <uui-table-cell>${this._renderProposalStatusBadge(proposal)}</uui-table-cell>
                        <uui-table-cell>${formatDateTime(proposal.expiresAtUtc)}</uui-table-cell>
                        <uui-table-cell>
                          <div class="row-actions">
                            <uui-button
                              look=${canMutatePending ? "primary" : "secondary"}
                              color=${canMutatePending ? "positive" : "default"}
                              compact
                              ?disabled=${isPending && !this.canWriteSettings}
                              label=${isPending
                                ? localizeTerm(this, "merchelloMcp_reviewAndApplyNamedAria", "Review and apply %0%", proposal.title)
                                : localizeTerm(this, "merchelloMcp_viewNamedAria", "View %0%", proposal.title)}
                              @click=${() => void this._handleReviewProposal(proposal)}>
                              ${isPending
                                ? proposal.mode === "ProviderSecretHandoff"
                                  ? localizeTerm(this, "merchelloMcp_enterKeysAndSave", "Enter Keys & Save")
                                  : localizeTerm(this, "merchelloMcp_reviewAndApply", "Review & Apply")
                                : localizeTerm(this, "merchelloCommon_view", "View")}
                            </uui-button>
                            ${isPending
                              ? html`
                                  <uui-button
                                    look="secondary"
                                    color="danger"
                                    compact
                                    ?disabled=${!this.canWriteSettings}
                                    label=${localizeTerm(this, "merchelloMcp_cancelNamedAria", "Cancel %0%", proposal.title)}
                                    @click=${() => void this._handleCancelProposal(proposal)}>
                                    ${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
                                  </uui-button>
                                `
                              : nothing}
                          </div>
                        </uui-table-cell>
                      </uui-table-row>
                    `;
                  })}
                </uui-table>
              </div>
            `}
      </uui-box>
    `;
  }

  static override readonly styles = [
    merchelloTableStyles,
    css`
    :host {
      display: grid;
      gap: var(--uui-size-space-4);
    }

    .info-callout {
      display: flex;
      align-items: flex-start;
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-space-3) var(--uui-size-space-4);
      border-radius: var(--uui-border-radius);
      border: 1px solid var(--uui-color-border);
      background: var(--uui-color-surface-alt);
      font-size: var(--uui-type-small-size);
    }

    .info-callout uui-icon {
      flex-shrink: 0;
      margin-top: 2px;
      color: var(--uui-color-interactive);
    }

    .info-callout-body p {
      margin: var(--uui-size-space-1) 0 0;
      color: var(--uui-color-text-alt);
    }

    .inline-nav-link {
      color: var(--uui-color-interactive);
      font-weight: 600;
      text-decoration: underline;
    }

    .field-error {
      margin-top: var(--uui-size-space-1);
      color: var(--uui-color-danger-standalone);
      font-size: var(--uui-type-small-size);
    }

    .loading-center {
      display: flex;
      justify-content: center;
      padding: var(--uui-size-layout-2);
    }

    .error-banner {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-space-3) var(--uui-size-space-4);
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
      border-radius: var(--uui-border-radius);
    }

    .error-banner span {
      flex: 1;
    }

    .warning-callout {
      display: flex;
      align-items: flex-start;
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-space-3) var(--uui-size-space-4);
      border-radius: var(--uui-border-radius);
      border: 1px solid var(--merchello-color-warning-status-background, #8a6500);
      background: color-mix(in srgb, var(--merchello-color-warning-status-background, #8a6500) 10%, transparent);
    }

    .warning-callout p {
      margin: var(--uui-size-space-1) 0 0;
      font-size: var(--uui-type-small-size);
    }

    .disabled-hint {
      margin-top: var(--uui-size-space-3);
      padding: var(--uui-size-space-3);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface-alt);
      color: var(--uui-color-text-alt);
      font-size: var(--uui-type-small-size);
    }

    umb-property-layout uui-input {
      width: 100%;
    }

    .endpoint-row {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-3);
      flex-wrap: wrap;
      padding: var(--uui-size-space-3);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface-alt);
      border: 1px solid var(--uui-color-border);
      margin-bottom: var(--uui-size-space-3);
    }

    .endpoint-label {
      font-weight: 600;
      font-size: var(--uui-type-small-size);
    }

    .endpoint-url {
      flex: 1;
      word-break: break-all;
      font-family: var(--uui-font-monospace, monospace);
      font-size: var(--uui-type-small-size);
    }

    .self-test-result {
      padding: var(--uui-size-space-3);
      border-radius: var(--uui-border-radius);
      margin-bottom: var(--uui-size-space-3);
      font-size: var(--uui-type-small-size);
    }

    .self-test-result.ok {
      border: 1px solid var(--uui-color-positive-standalone);
      background: color-mix(in srgb, var(--uui-color-positive-standalone) 10%, transparent);
    }

    .self-test-result.fail {
      border: 1px solid var(--uui-color-danger-standalone);
      background: color-mix(in srgb, var(--uui-color-danger-standalone) 10%, transparent);
    }

    .self-test-metrics {
      display: flex;
      gap: var(--uui-size-space-4);
      flex-wrap: wrap;
      margin-top: var(--uui-size-space-1);
    }

    .self-test-error {
      margin-top: var(--uui-size-space-1);
      color: var(--uui-color-danger-standalone);
    }

    .inner-tabs {
      margin-bottom: var(--uui-size-space-3);
    }

    .guide-panel {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-3);
    }

    .guide-steps {
      margin: 0;
      padding-inline-start: var(--uui-size-space-5);
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-2);
    }

    .hint,
    .empty-note {
      margin: 0;
      color: var(--uui-color-text-alt);
      font-size: var(--uui-type-small-size);
    }

    .snippet-block {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-1);
    }

    .snippet-header {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: var(--uui-size-space-2);
    }

    .code-snippet {
      margin: 0;
      padding: var(--uui-size-space-3);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface-alt);
      border: 1px solid var(--uui-color-border);
      overflow-x: auto;
      font-family: var(--uui-font-monospace, monospace);
      font-size: var(--uui-type-small-size);
    }

    .scope-chips {
      display: flex;
      gap: var(--uui-size-space-1);
      flex-wrap: wrap;
    }

    .scope-chip {
      display: inline-flex;
      align-items: center;
      padding: 1px 8px;
      border-radius: 999px;
      font-family: var(--uui-font-monospace, monospace);
      font-size: var(--uui-type-small-size);
      background: var(--uui-color-surface-alt);
      border: 1px solid var(--uui-color-border);
    }

    .status-badge {
      display: inline-flex;
      align-items: center;
      padding: 2px 10px;
      border-radius: 999px;
      font-size: var(--uui-type-small-size);
      font-weight: 600;
    }

    .status-warning {
      background: var(--merchello-color-warning-status-background, #8a6500);
      color: #fff;
    }

    .status-positive {
      background: var(--uui-color-positive-standalone);
      color: var(--uui-color-positive-contrast);
    }

    .status-danger {
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
    }

    .status-default {
      background: var(--uui-color-surface-alt);
      color: var(--uui-color-text);
      border: 1px solid var(--uui-color-border);
    }

    .proposal-title {
      font-weight: 600;
    }

    .proposal-sub {
      color: var(--uui-color-text-alt);
      font-size: var(--uui-type-small-size);
    }

    .row-actions {
      display: flex;
      gap: var(--uui-size-space-2);
      flex-wrap: wrap;
    }
  `,
  ];
}

export default MerchelloMcpSettingsTabElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-mcp-settings-tab": MerchelloMcpSettingsTabElement;
  }
}
