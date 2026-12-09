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

  #modalManager?: UmbModalManagerContext;
  #notificationContext?: UmbNotificationContext;
  #isConnected = false;

  #onStoreChanged = (): void => {
    if (!this.#isConnected) return;
    this._selfTestResult = null;
    this._selfTestError = null;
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

  public async refreshData(): Promise<void> {
    this._isLoading = true;
    this._loadError = null;

    const [overviewRes, grantsRes, keysRes, proposalsRes] = await Promise.all([
      MerchelloApi.getMcpOverview(),
      MerchelloApi.getMcpGrants(),
      MerchelloApi.getMcpApiKeys(),
      MerchelloApi.getMcpProposals({ page: 1, pageSize: 25 }),
    ]);

    if (!this.#isConnected) return;
    this._isLoading = false;

    if (overviewRes.error) {
      this._loadError = overviewRes.error.message || "Failed to load MCP server status.";
    } else if (overviewRes.data) {
      this._overview = overviewRes.data;
    }

    this._grants = grantsRes.data?.items ?? [];
    this._apiKeys = keysRes.data?.items ?? [];
    this._proposals = proposalsRes.data?.items ?? [];
  }

  private _emitConfigChange(patch: Partial<StoreConfigurationMcpDto>): void {
    const next: StoreConfigurationMcpDto = {
      ...(this.mcpConfig ?? DEFAULT_MCP_CONFIG),
      ...patch,
    };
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
      this._selfTestError = error?.message || "MCP self-test failed.";
      return;
    }

    this._selfTestResult = data;
  }

  private async _handleDisconnectGrant(grant: McpOAuthGrantDto): Promise<void> {
    if (!this.canWriteSettings) return;

    if (this.#modalManager) {
      const confirmModal = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
        data: {
          headline: `Disconnect ${grant.clientName}`,
          content: `Immediately revoke OAuth access and refresh tokens for "${grant.clientName}"? Any active AI session will receive 401 Unauthorized.`,
          confirmLabel: "Disconnect",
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
        data: { headline: "Disconnect failed", message: error.message },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: { headline: "App disconnected", message: `${grant.clientName} access has been revoked.` },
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
          headline: `Revoke API key "${apiKey.name}"`,
          content: `Immediately revoke key "${apiKey.keyPrefix}..."? Clients using this key will lose access immediately.`,
          confirmLabel: "Revoke Key",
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
        data: { headline: "Revoke failed", message: error.message },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: { headline: "API key revoked", message: `"${apiKey.name}" has been revoked.` },
    });
    await this.refreshData();
  }

  private async _handleReviewProposal(proposal: McpProposalListItemDto): Promise<void> {
    if (!this.#modalManager) return;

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
    if (this.#modalManager) {
      const confirmModal = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
        data: {
          headline: "Cancel AI proposal",
          content: `Cancel "${proposal.title}"? No store changes will be applied.`,
          confirmLabel: "Cancel Proposal",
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
        data: { headline: "Cancel failed", message: result.error.message },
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
            <li>Save your settings with <strong>Enable MCP Server</strong> turned on.</li>
            <li>In <strong>Claude.ai</strong> (Settings → Connectors → Add Custom Connector) or <strong>ChatGPT</strong> (Apps / Connectors → MCP Server), paste the MCP Server URL above.</li>
            <li>Click <strong>Connect</strong>. Your AI client automatically discovers Merchello's OAuth 2.1 + PKCE metadata and opens Umbraco Backoffice for you to approve exact scopes.</li>
            <li>Start with a prompt like <em>"Inspect my store and walk me through setting up Merchello"</em> or paste a product catalog to stage in DataSync.</li>
          </ol>
        </div>
      `;
    }

    if (this._quickConnectTab === "desktop") {
      return html`
        <div class="guide-panel">
          <p class="hint">
            Use OAuth via <code>mcp-remote</code> or create a scoped API key below for local desktop &amp; IDE MCP clients:
          </p>

          ${snippets?.claudeDesktopJson
            ? html`
                <div class="snippet-block">
                  <div class="snippet-header">
                    <strong>Claude Desktop (<code>claude_desktop_config.json</code>)</strong>
                    <uui-button
                      look="secondary"
                      compact
                      label="Copy Claude Desktop config"
                      @click=${() => void this._copyText("claude-desktop", snippets.claudeDesktopJson)}>
                      ${this._copiedTarget === "claude-desktop" ? "Copied" : "Copy"}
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
                      label="Copy Cursor config"
                      @click=${() => void this._copyText("cursor", snippets.cursorJson)}>
                      ${this._copiedTarget === "cursor" ? "Copied" : "Copy"}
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
                      label="Copy VS Code config"
                      @click=${() => void this._copyText("vscode", snippets.vsCodeJson!)}>
                      ${this._copiedTarget === "vscode" ? "Copied" : "Copy"}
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
                      label="Copy Claude Code command"
                      @click=${() => void this._copyText("claude-code", snippets.claudeCodeCommand)}>
                      ${this._copiedTarget === "claude-code" ? "Copied" : "Copy"}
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
      return html`
        <div class="guide-panel" data-testid="quick-connect-pairing-panel">
          <p class="hint">
            Pair Umbraco's Developer MCP (<code>@umbraco-cms/mcp-dev</code>) for CMS modeling with Merchello's built-in <code>/merchello/mcp</code> for guarded commerce workflows, and use modes/collections/slices to keep LLM token usage low:
          </p>

          ${snippets?.pairedUmbracoMcpJson
            ? html`
                <div class="snippet-block">
                  <div class="snippet-header">
                    <strong>Paired Umbraco MCP + Merchello MCP</strong>
                    <uui-button
                      look="secondary"
                      compact
                      label="Copy paired Umbraco + Merchello config"
                      @click=${() => void this._copyText("paired-umbraco", snippets.pairedUmbracoMcpJson!)}>
                      ${this._copiedTarget === "paired-umbraco" ? "Copied" : "Copy"}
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
                    <strong>Tool Filtering (Modes, Collections, Slices &amp; Multi-Store)</strong>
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
          Cloud clients (ChatGPT and Claude.ai) require a publicly reachable HTTPS URL. During local development, expose your local Umbraco site with a temporary HTTPS tunnel and set <strong>Public Base URL</strong> above:
        </p>
        <pre class="code-snippet"><code>${snippets?.localhostTunnelHint || "devtunnel host -p 44300 --allow-anonymous\n# or\ncloudflared tunnel --url https://localhost:44300"}</code></pre>
      </div>
    `;
  }

  private _renderProposalStatusBadge(proposal: McpProposalListItemDto): unknown {
    const cssClass = proposal.statusCssClass || "default";
    return html`<span class="status-badge status-${cssClass}">${proposal.statusLabel || proposal.status}</span>`;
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

    return html`
      ${this._loadError
        ? html`
            <div class="error-banner" role="alert">
              <uui-icon name="icon-alert"></uui-icon>
              <span>${this._loadError}</span>
              <uui-button look="secondary" compact label="Retry" @click=${() => void this.refreshData()}>
                Retry
              </uui-button>
            </div>
          `
        : nothing}

      ${hostLocked
        ? html`
            <div class="warning-callout" role="status" data-testid="host-locked-banner">
              <uui-icon name="icon-lock"></uui-icon>
              <div>
                <strong>MCP Server disabled by host configuration</strong>
                <p>
                  <code>Merchello:Mcp:AllowEnable</code> is set to <code>false</code> in <code>appsettings.json</code>.
                  Update your host deployment configuration to allow enabling the MCP server from Backoffice.
                </p>
              </div>
            </div>
          `
        : nothing}

      <uui-box headline="Built-In MCP Server">
        <umb-property-layout
          label="Enable MCP Server"
          description="Expose Merchello's OAuth 2.1 + Streamable HTTP MCP endpoint at /merchello/mcp for Claude, ChatGPT, and IDE assistants.">
          <div slot="editor">
            <uui-toggle
              data-testid="mcp-enabled-toggle"
              label="Enable MCP Server"
              .checked=${config.enabled}
              ?disabled=${hostLocked || !this.canWriteSettings}
              @change=${(e: Event) =>
                this._emitConfigChange({ enabled: (e.target as HTMLInputElement).checked })}>
              <uui-visually-hidden>Enable MCP Server</uui-visually-hidden>
            </uui-toggle>
          </div>
        </umb-property-layout>

        <umb-property-layout
          label="Allow AI Write Proposals"
          description="Allow connected AI assistants to stage guarded setup, catalog, and provider handoff proposals. Every proposal still requires explicit human approval inside Umbraco Backoffice.">
          <div slot="editor">
            <uui-toggle
              data-testid="mcp-allow-write-toggle"
              label="Allow AI Write Proposals"
              .checked=${config.allowWriteProposals}
              ?disabled=${hostLocked || !config.enabled || !this.canWriteSettings}
              @change=${(e: Event) =>
                this._emitConfigChange({ allowWriteProposals: (e.target as HTMLInputElement).checked })}>
              <uui-visually-hidden>Allow AI Write Proposals</uui-visually-hidden>
            </uui-toggle>
          </div>
        </umb-property-layout>

        <umb-property-layout
          label="Public Base URL"
          description="Optional HTTPS base URL override for OAuth metadata and Backoffice deep links (useful behind reverse proxies or localhost dev tunnels).">
          <div slot="editor">
            <uui-input
              label="MCP Public Base URL"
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
          label="Daily Tool Call Quota"
          description="Maximum total MCP tool calls permitted per day across connected AI apps and API keys.">
          <div slot="editor">
            <uui-input
              label="Daily tool call quota"
              type="number"
              min="10"
              max="100000"
              .value=${String(config.dailyToolCallQuota ?? 2000)}
              ?disabled=${!this.canWriteSettings}
              @input=${(e: Event) => {
                const parsed = Number.parseInt((e.target as HTMLInputElement).value, 10);
                if (Number.isFinite(parsed) && parsed > 0) {
                  this._emitConfigChange({ dailyToolCallQuota: parsed });
                }
              }}>
            </uui-input>
          </div>
        </umb-property-layout>

        <umb-property-layout
          label="Default Rate Limit (Requests / Min)"
          description="Default per-credential requests per minute limit for OAuth grants and newly minted API keys.">
          <div slot="editor">
            <uui-input
              label="Default rate limit per minute"
              type="number"
              min="1"
              max="600"
              .value=${String(config.defaultRateLimitPerMinute ?? 60)}
              ?disabled=${!this.canWriteSettings}
              @input=${(e: Event) => {
                const parsed = Number.parseInt((e.target as HTMLInputElement).value, 10);
                if (Number.isFinite(parsed) && parsed > 0) {
                  this._emitConfigChange({ defaultRateLimitPerMinute: parsed });
                }
              }}>
            </uui-input>
          </div>
        </umb-property-layout>

        ${!config.enabled && !hostLocked
          ? html`
              <div class="disabled-hint" data-testid="mcp-disabled-notice">
                MCP Server is currently off. Toggle <strong>Enable MCP Server</strong> on and click <strong>Save settings</strong> to start accepting AI connections.
              </div>
            `
          : nothing}
      </uui-box>

      <uui-box headline="Quick Connect &amp; Diagnostics">
        <div slot="header-actions">
          <uui-button
            look="secondary"
            compact
            label="Test MCP Connection"
            data-testid="run-self-test-button"
            .state=${this._isRunningSelfTest ? "waiting" : undefined}
            ?disabled=${this._isRunningSelfTest || hostLocked}
            @click=${this._handleRunSelfTest}>
            Test MCP Connection
          </uui-button>
        </div>

        <div class="endpoint-row">
          <span class="endpoint-label">MCP Server URL</span>
          <code class="endpoint-url">${serverUrl || "/merchello/mcp"}</code>
          <uui-button
            look="secondary"
            compact
            label="Copy MCP Server URL"
            ?disabled=${!serverUrl}
            @click=${() => void this._copyText("endpoint", serverUrl)}>
            ${this._copiedTarget === "endpoint" ? "Copied" : "Copy URL"}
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
                    ? `Connected · ${this._selfTestResult.serverName} ${this._selfTestResult.serverVersion}`
                    : "MCP self-test failed"}
                </strong>
                <div class="self-test-metrics">
                  <span>Protocol: <code>${this._selfTestResult.protocolVersion}</code></span>
                  <span>Tools: ${formatNumber(this._selfTestResult.toolCount, 0)}</span>
                  <span>Resources: ${formatNumber(this._selfTestResult.resourceCount, 0)}</span>
                  ${typeof this._selfTestResult.resourceTemplateCount === "number"
                    ? html`<span>Templates: ${formatNumber(this._selfTestResult.resourceTemplateCount, 0)}</span>`
                    : nothing}
                  <span>Prompts: ${formatNumber(this._selfTestResult.promptCount, 0)}</span>
                </div>
                ${this._selfTestResult.errorMessage
                  ? html`<div class="self-test-error">${this._selfTestResult.errorMessage}</div>`
                  : nothing}
              </div>
            `
          : nothing}

        <uui-tab-group class="inner-tabs">
          <uui-tab
            label="Claude.ai / ChatGPT"
            ?active=${this._quickConnectTab === "cloud"}
            @click=${() => (this._quickConnectTab = "cloud")}>
            Claude.ai / ChatGPT
          </uui-tab>
          <uui-tab
            label="Claude Desktop / Cursor / VS Code / Claude Code"
            ?active=${this._quickConnectTab === "desktop"}
            @click=${() => (this._quickConnectTab = "desktop")}>
            IDE &amp; Desktop Clients
          </uui-tab>
          <uui-tab
            label="Umbraco MCP Pairing &amp; Filters"
            data-testid="quick-connect-pairing-tab"
            ?active=${this._quickConnectTab === "pairing"}
            @click=${() => (this._quickConnectTab = "pairing")}>
            Umbraco MCP &amp; Filters
          </uui-tab>
          <uui-tab
            label="Localhost Dev Tunnel"
            ?active=${this._quickConnectTab === "tunnel"}
            @click=${() => (this._quickConnectTab = "tunnel")}>
            Localhost Dev Tunnel
          </uui-tab>
        </uui-tab-group>

        ${this._renderQuickConnectBody()}
      </uui-box>

      <uui-box headline="Connected AI Apps (${formatNumber(activeGrants.length, 0)})">
        ${activeGrants.length === 0
          ? html`<p class="empty-note">No OAuth AI apps connected yet. Paste your MCP Server URL into Claude.ai or ChatGPT to authorize a connection.</p>`
          : html`
              <uui-table>
                <uui-table-head>
                  <uui-table-head-cell>Application</uui-table-head-cell>
                  <uui-table-head-cell>Scopes</uui-table-head-cell>
                  <uui-table-head-cell>Authorized By</uui-table-head-cell>
                  <uui-table-head-cell>Last Used</uui-table-head-cell>
                  <uui-table-head-cell>Actions</uui-table-head-cell>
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
                      <uui-table-cell>${grant.lastUsedAtUtc ? formatDateTime(grant.lastUsedAtUtc) : "Never"}</uui-table-cell>
                      <uui-table-cell>
                        ${this.canWriteSettings
                          ? html`
                              <uui-button
                                look="secondary"
                                color="danger"
                                compact
                                label="Disconnect ${grant.clientName}"
                                data-testid="disconnect-grant-${grant.id}"
                                @click=${() => void this._handleDisconnectGrant(grant)}>
                                Disconnect
                              </uui-button>
                            `
                          : nothing}
                      </uui-table-cell>
                    </uui-table-row>
                  `,
                )}
              </uui-table>
            `}
      </uui-box>

      <uui-box headline="Scoped API Keys (${formatNumber(activeKeys.length, 0)})">
        ${this.canWriteSettings
          ? html`
              <div slot="header-actions">
                <uui-button
                  look="primary"
                  compact
                  label="Create API Key"
                  data-testid="create-api-key-button"
                  ?disabled=${hostLocked}
                  @click=${this._handleOpenCreateApiKey}>
                  Create API Key
                </uui-button>
              </div>
            `
          : nothing}

        ${activeKeys.length === 0
          ? html`<p class="empty-note">No active MCP API keys. Create a scoped key for local CLI, CI, or IDE integrations.</p>`
          : html`
              <uui-table>
                <uui-table-head>
                  <uui-table-head-cell>Name</uui-table-head-cell>
                  <uui-table-head-cell>Prefix</uui-table-head-cell>
                  <uui-table-head-cell>Scopes</uui-table-head-cell>
                  <uui-table-head-cell>Expires</uui-table-head-cell>
                  <uui-table-head-cell>Last Used</uui-table-head-cell>
                  <uui-table-head-cell>Actions</uui-table-head-cell>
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
                      <uui-table-cell>${key.expiresAtUtc ? formatDateTime(key.expiresAtUtc) : "No expiry"}</uui-table-cell>
                      <uui-table-cell>${key.lastUsedAtUtc ? formatDateTime(key.lastUsedAtUtc) : "Never"}</uui-table-cell>
                      <uui-table-cell>
                        ${this.canWriteSettings
                          ? html`
                              <uui-button
                                look="secondary"
                                color="danger"
                                compact
                                label="Revoke ${key.name}"
                                @click=${() => void this._handleRevokeApiKey(key)}>
                                Revoke
                              </uui-button>
                            `
                          : nothing}
                      </uui-table-cell>
                    </uui-table-row>
                  `,
                )}
              </uui-table>
            `}
      </uui-box>

      <uui-box headline="AI Action Proposals">
        <div slot="header-actions">
          <uui-button
            look="secondary"
            compact
            label="Refresh proposals"
            @click=${() => void this.refreshData()}>
            Refresh
          </uui-button>
        </div>

        ${this._proposals.length === 0
          ? html`<p class="empty-note">No staged AI proposals yet. When an AI assistant proposes store setup, settings, catalog, or provider changes, they appear here for review.</p>`
          : html`
              <uui-table>
                <uui-table-head>
                  <uui-table-head-cell>Proposal</uui-table-head-cell>
                  <uui-table-head-cell>Action</uui-table-head-cell>
                  <uui-table-head-cell>Status</uui-table-head-cell>
                  <uui-table-head-cell>Expires</uui-table-head-cell>
                  <uui-table-head-cell>Actions</uui-table-head-cell>
                </uui-table-head>
                ${this._proposals.map((proposal) => {
                  const isPending = proposal.status === "Pending" && !proposal.isExpired;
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
                            look=${isPending ? "primary" : "secondary"}
                            color=${isPending ? "positive" : "default"}
                            compact
                            label=${isPending ? `Review and apply ${proposal.title}` : `View ${proposal.title}`}
                            @click=${() => void this._handleReviewProposal(proposal)}>
                            ${isPending
                              ? proposal.mode === "ProviderSecretHandoff"
                                ? "Enter Keys & Save"
                                : "Review & Apply"
                              : "View"}
                          </uui-button>
                          ${isPending
                            ? html`
                                <uui-button
                                  look="secondary"
                                  color="danger"
                                  compact
                                  label="Cancel ${proposal.title}"
                                  @click=${() => void this._handleCancelProposal(proposal)}>
                                  Cancel
                                </uui-button>
                              `
                            : nothing}
                        </div>
                      </uui-table-cell>
                    </uui-table-row>
                  `;
                })}
              </uui-table>
            `}
      </uui-box>
    `;
  }

  static override readonly styles = css`
    :host {
      display: grid;
      gap: var(--uui-size-space-4);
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
      padding-left: var(--uui-size-space-5);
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
  `;
}

export default MerchelloMcpSettingsTabElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-mcp-settings-tab": MerchelloMcpSettingsTabElement;
  }
}
