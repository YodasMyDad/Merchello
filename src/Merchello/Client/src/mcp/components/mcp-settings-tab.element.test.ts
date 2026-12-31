import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

const getMcpOverviewMock = vi.fn();
const getMcpGrantsMock = vi.fn();
const getMcpApiKeysMock = vi.fn();
const getMcpProposalsMock = vi.fn();
const runMcpSelfTestMock = vi.fn();
const revokeMcpGrantMock = vi.fn();
const createMcpApiKeyMock = vi.fn();
const revokeMcpApiKeyMock = vi.fn();

vi.mock("@umbraco-cms/backoffice/lit-element", () => ({ umbFocus: (): undefined => undefined }));
vi.mock("@umbraco-cms/backoffice/modal", async () => {
  const { LitElement } = await import("@umbraco-cms/backoffice/external/lit");
  return {
    UMB_CONFIRM_MODAL: Symbol("UMB_CONFIRM_MODAL"),
    UMB_MODAL_MANAGER_CONTEXT: Symbol("UMB_MODAL_MANAGER_CONTEXT"),
    UmbModalToken: class {
      constructor(public alias: string, public config?: unknown) {}
    },
    UmbModalBaseElement: class extends LitElement {
      data: unknown;
      value: unknown;
      modalContext?: { submit: () => void; reject: () => void };
    },
  };
});

vi.mock("@umbraco-cms/backoffice/notification", () => ({
  UMB_NOTIFICATION_CONTEXT: Symbol("UMB_NOTIFICATION_CONTEXT"),
}));

vi.mock("@umbraco-cms/backoffice/element-api", () => ({
  UmbElementMixin: <T extends CustomElementConstructor>(base: T) =>
    class extends base {
      consumeContext(): void {}
      observe(): void {}
    },
}));

vi.mock("@api/merchello-api.js", () => ({
  MerchelloApi: {
    getMcpOverview: (...args: unknown[]) => getMcpOverviewMock(...args),
    getMcpGrants: (...args: unknown[]) => getMcpGrantsMock(...args),
    getMcpApiKeys: (...args: unknown[]) => getMcpApiKeysMock(...args),
    getMcpProposals: (...args: unknown[]) => getMcpProposalsMock(...args),
    runMcpSelfTest: (...args: unknown[]) => runMcpSelfTestMock(...args),
    revokeMcpGrant: (...args: unknown[]) => revokeMcpGrantMock(...args),
    createMcpApiKey: (...args: unknown[]) => createMcpApiKeyMock(...args),
    revokeMcpApiKey: (...args: unknown[]) => revokeMcpApiKeyMock(...args),
  },
}));

import type { McpOverviewDto } from "@mcp/types/mcp.types.js";
import { MerchelloMcpSettingsTabElement } from "@mcp/components/mcp-settings-tab.element.js";
import { MerchelloMcpApiKeyModalElement } from "@mcp/modals/mcp-api-key-modal.element.js";

function createOverview(overrides: Partial<McpOverviewDto> = {}): McpOverviewDto {
  return {
    hostAllowEnable: true,
    storeEnabled: false,
    effectiveEnabled: false,
    allowWriteProposals: false,
    mcpEndpointUrl: "https://shop.example.com/merchello/mcp",
    oauthIssuerUrl: "https://shop.example.com/merchello/oauth",
    protectedResourceMetadataUrl: "https://shop.example.com/.well-known/oauth-protected-resource/merchello/mcp",
    dailyToolCallQuota: 2000,
    defaultRateLimitPerMinute: 60,
    allowedScopes: [],
    connectedGrantsCount: 0,
    activeApiKeysCount: 0,
    pendingProposalsCount: 0,
    supportedScopes: [
      {
        name: "setup:read",
        description: "Read store configuration and diagnostics.",
        isWriteScope: false,
        requiredPermissions: ["Merchello.Settings.Read"],
        userCanGrant: true,
      },
      {
        name: "orders:read",
        description: "Read orders and fulfillment status.",
        isWriteScope: false,
        requiredPermissions: ["Merchello.Orders.Read"],
        userCanGrant: false,
      },
      {
        name: "catalog:stage",
        description: "Stage product and catalog proposals.",
        isWriteScope: true,
        requiredPermissions: ["Merchello.Catalog.Write"],
        userCanGrant: true,
      },
    ],
    quickConnectSnippets: {
      mcpServerUrl: "https://shop.example.com/merchello/mcp",
      claudeDesktopJson: '{"mcpServers":{"merchello":{"command":"npx","args":["mcp-remote","https://shop.example.com/merchello/mcp"]}}}',
      cursorJson: '{"mcpServers":{"merchello":{"url":"https://shop.example.com/merchello/mcp"}}}',
      vsCodeJson: '{"servers":{"merchello":{"type":"http","url":"https://shop.example.com/merchello/mcp"}}}',
      claudeCodeCommand: "claude mcp add --transport http merchello https://shop.example.com/merchello/mcp",
      pairedUmbracoMcpJson: '{"mcpServers":{"umbraco-dev":{"command":"npx"},"merchello":{"url":"https://shop.example.com/merchello/mcp?modes=onboarding,catalog"}}}',
      filteringHint: "?modes=catalog,localization | ?readonly=true | X-Merchello-Store",
      localhostTunnelHint: "devtunnel host -p 44300 --allow-anonymous",
    },
    ...overrides,
  };
}

async function flushRender(el: { updateComplete: Promise<boolean> }): Promise<void> {
  await new Promise((r) => setTimeout(r, 0));
  await el.updateComplete;
}

describe("mcp settings tab and api key modal", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    getMcpOverviewMock.mockResolvedValue({ data: createOverview() });
    getMcpGrantsMock.mockResolvedValue({ data: { items: [], totalCount: 0 } });
    getMcpApiKeysMock.mockResolvedValue({ data: { items: [], totalCount: 0 } });
    getMcpProposalsMock.mockResolvedValue({
      data: { items: [], page: 1, pageSize: 25, totalItems: 0, totalPages: 0 },
    });
    revokeMcpGrantMock.mockResolvedValue({});
  });

  afterEach(() => {
    document.body.innerHTML = "";
  });

  it("renders disabled notice when MCP server is off and host allows enabling", async () => {
    const el = new MerchelloMcpSettingsTabElement();
    el.canWriteSettings = true;
    el.mcpConfig = {
      enabled: false,
      allowWriteProposals: false,
      publicBaseUrl: null,
      dailyToolCallQuota: 2000,
      defaultRateLimitPerMinute: 60,
      allowedScopes: [],
    };
    document.body.appendChild(el);
    await flushRender(el);

    expect(el.shadowRoot?.querySelector('[data-testid="mcp-disabled-notice"]')).not.toBeNull();
    expect(el.shadowRoot?.querySelector('[data-testid="host-locked-banner"]')).toBeNull();
    expect(el.shadowRoot?.querySelector('[data-testid="mcp-enabled-toggle"]')?.hasAttribute("disabled")).toBe(false);
  });

  it("renders host-locked warning banner and disables toggles when hostAllowEnable is false", async () => {
    getMcpOverviewMock.mockResolvedValue({
      data: createOverview({ hostAllowEnable: false }),
    });

    const el = new MerchelloMcpSettingsTabElement();
    el.canWriteSettings = true;
    document.body.appendChild(el);
    await flushRender(el);

    expect(el.shadowRoot?.querySelector('[data-testid="host-locked-banner"]')).not.toBeNull();
    expect(el.shadowRoot?.querySelector('[data-testid="mcp-enabled-toggle"]')?.hasAttribute("disabled")).toBe(true);
    expect(el.shadowRoot?.querySelector('[data-testid="mcp-allow-write-toggle"]')?.hasAttribute("disabled")).toBe(true);
  });

  it("runs self-test and displays protocol version, tool count, and resource count", async () => {
    runMcpSelfTestMock.mockResolvedValue({
      data: {
        succeeded: true,
        protocolVersion: "2025-11-25",
        serverName: "Merchello",
        serverVersion: "2.0.0",
        toolCount: 65,
        resourceCount: 9,
        resourceTemplateCount: 5,
        promptCount: 11,
        steps: ["initialize", "tools/list", "resources/list", "resources/templates/list"],
      },
    });

    const el = new MerchelloMcpSettingsTabElement();
    el.canWriteSettings = true;
    document.body.appendChild(el);
    await flushRender(el);

    const btn = el.shadowRoot?.querySelector<HTMLElement>('[data-testid="run-self-test-button"]');
    expect(btn).not.toBeNull();
    btn!.click();
    await flushRender(el);

    const output = el.shadowRoot?.querySelector('[data-testid="self-test-output"]');
    expect(output).not.toBeNull();
    expect(output?.textContent).toContain("2025-11-25");
    expect(output?.textContent).toContain("Tools: 65");
    expect(output?.textContent).toContain("Resources: 9");
    expect(output?.textContent).toContain("Templates: 5");
  });

  it("renders paired Umbraco MCP snippet and filtering guide in the pairing tab", async () => {
    const el = new MerchelloMcpSettingsTabElement();
    el.canWriteSettings = true;
    document.body.appendChild(el);
    await flushRender(el);

    const pairingTab = el.shadowRoot?.querySelector<HTMLElement>('[data-testid="quick-connect-pairing-tab"]');
    expect(pairingTab).not.toBeNull();
    pairingTab!.click();
    await flushRender(el);

    const panel = el.shadowRoot?.querySelector('[data-testid="quick-connect-pairing-panel"]');
    expect(panel).not.toBeNull();
    expect(panel?.textContent).toContain("umbraco-dev");
    expect(panel?.textContent).toContain("?modes=catalog,localization");
  });

  it("disconnects a connected OAuth app grant", async () => {
    getMcpGrantsMock.mockResolvedValue({
      data: {
        totalCount: 1,
        items: [
          {
            id: "grant-1",
            clientId: "claude-web",
            clientName: "Claude.ai",
            userKey: "user-1",
            userName: "admin",
            scopes: ["setup:read", "catalog:read"],
            accessTokenPrefix: "mch_at_1",
            accessTokenExpiresAtUtc: "2026-12-08T00:00:00Z",
            refreshTokenExpiresAtUtc: "2027-01-01T00:00:00Z",
            rateLimitPerMinute: 60,
            lastUsedAtUtc: null,
            revokedAtUtc: null,
            revokedReason: null,
            isActive: true,
            dateCreatedUtc: "2026-12-07T00:00:00Z",
          },
        ],
      },
    });

    const el = new MerchelloMcpSettingsTabElement();
    el.canWriteSettings = true;
    document.body.appendChild(el);
    await flushRender(el);

    const disconnectBtn = el.shadowRoot?.querySelector<HTMLElement>('[data-testid="disconnect-grant-grant-1"]');
    expect(disconnectBtn).not.toBeNull();
    disconnectBtn!.click();
    await flushRender(el);

    expect(revokeMcpGrantMock).toHaveBeenCalledWith("grant-1");
  });

  it("disables unpermitted scopes in API key modal and shows one-time plaintext key after creation", async () => {
    createMcpApiKeyMock.mockResolvedValue({
      data: {
        plaintextKey: "mch_live_secret_once_9999",
        apiKey: {
          id: "key-1",
          name: "Cursor Local",
          keyPrefix: "mch_live_sec",
          userKey: "user-1",
          userName: "admin",
          scopes: ["setup:read"],
          rateLimitPerMinute: 60,
          expiresAtUtc: null,
          lastUsedAtUtc: null,
          revokedAtUtc: null,
          isActive: true,
          dateCreatedUtc: "2026-12-07T00:00:00Z",
        },
      },
    });

    const modal = new MerchelloMcpApiKeyModalElement();
    modal.data = {
      supportedScopes: createOverview().supportedScopes,
      allowWriteProposals: true,
      defaultRateLimitPerMinute: 60,
    };
    document.body.appendChild(modal);
    await flushRender(modal);

    const ordersCheckbox = modal.shadowRoot?.querySelector('uui-checkbox[label="orders:read"]');
    expect(ordersCheckbox).not.toBeNull();
    expect(ordersCheckbox?.hasAttribute("disabled")).toBe(true);

    const nameInput = modal.shadowRoot?.querySelector<HTMLInputElement>("#api-key-name");
    expect(nameInput).not.toBeNull();
    nameInput!.value = "Cursor Local";
    nameInput!.dispatchEvent(new Event("input"));
    await modal.updateComplete;

    const createBtn = modal.shadowRoot?.querySelector<HTMLElement>('uui-button[label="Create API Key"]');
    expect(createBtn).not.toBeNull();
    expect(createBtn?.hasAttribute("disabled")).toBe(false);
    createBtn!.click();
    await flushRender(modal);

    expect(createMcpApiKeyMock).toHaveBeenCalledTimes(1);
    const plaintextEl = modal.shadowRoot?.querySelector('[data-testid="plaintext-api-key"]');
    expect(plaintextEl?.textContent).toContain("mch_live_secret_once_9999");
  });

  it("disables pending proposal mutation buttons without settingsWrite and emits validation errors for invalid MCP numeric limits", async () => {
    getMcpProposalsMock.mockResolvedValue({
      data: {
        page: 1,
        pageSize: 25,
        totalItems: 1,
        totalPages: 1,
        items: [
          {
            id: "prop-1",
            title: "Update Store Name",
            summary: "Rename store",
            actionKind: "store.update",
            mode: "ReviewAndApply",
            status: "Pending",
            statusLabel: "Pending",
            statusCssClass: "warning",
            isExpired: false,
            expiresAtUtc: "2027-01-01T00:00:00Z",
          },
        ],
      },
    });

    const el = new MerchelloMcpSettingsTabElement();
    el.canWriteSettings = false;
    document.body.appendChild(el);
    await flushRender(el);

    const reviewBtn = el.shadowRoot?.querySelector<HTMLElement>(
      'uui-button[label="Review and apply Update Store Name"]',
    );
    const cancelBtn = el.shadowRoot?.querySelector<HTMLElement>(
      'uui-button[label="Cancel Update Store Name"]',
    );
    expect(reviewBtn?.hasAttribute("disabled")).toBe(true);
    expect(cancelBtn?.hasAttribute("disabled")).toBe(true);

    el.canWriteSettings = true;
    await el.updateComplete;

    const validationEvents: boolean[] = [];
    el.addEventListener("mcp-validation-change", (e: Event) => {
      validationEvents.push((e as CustomEvent<{ isValid: boolean }>).detail.isValid);
    });

    const quotaInput = el.shadowRoot?.querySelector<HTMLInputElement>(
      'uui-input[label="Daily tool call quota"]',
    );
    expect(quotaInput).not.toBeNull();
    quotaInput!.value = "5";
    quotaInput!.dispatchEvent(new Event("input", { bubbles: true }));
    await el.updateComplete;

    expect(el.hasValidationErrors).toBe(true);
    expect(validationEvents[validationEvents.length - 1]).toBe(false);
    expect(el.shadowRoot?.querySelector(".field-error")?.getAttribute("role")).toBe("alert");

    quotaInput!.value = "2500";
    quotaInput!.dispatchEvent(new Event("input", { bubbles: true }));
    await el.updateComplete;

    expect(el.hasValidationErrors).toBe(false);
    expect(validationEvents[validationEvents.length - 1]).toBe(true);
  });
});
