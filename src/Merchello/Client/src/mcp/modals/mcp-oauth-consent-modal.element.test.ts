import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

const getAuthorizeRequestMock = vi.fn();
const approveAuthorizeRequestMock = vi.fn();
const denyAuthorizeRequestMock = vi.fn();

vi.mock("@umbraco-cms/backoffice/modal", async () => {
  const { LitElement } = await import("@umbraco-cms/backoffice/external/lit");
  return {
    UmbModalBaseElement: class extends LitElement {
      data: unknown;
      value: unknown;
      modalContext?: { submit: () => void; reject: () => void };
    },
  };
});

vi.mock("@api/merchello-api.js", () => ({
  MerchelloApi: {
    getMcpOAuthAuthorizeRequest: (...args: unknown[]) => getAuthorizeRequestMock(...args),
    approveMcpOAuthAuthorizeRequest: (...args: unknown[]) => approveAuthorizeRequestMock(...args),
    denyMcpOAuthAuthorizeRequest: (...args: unknown[]) => denyAuthorizeRequestMock(...args),
  },
}));

import type { McpOAuthConsentRequestDto } from "@mcp/types/mcp.types.js";
import { MerchelloMcpOAuthConsentModalElement } from "@mcp/modals/mcp-oauth-consent-modal.element.js";

function createConsentRequest(
  overrides: Partial<McpOAuthConsentRequestDto> = {},
): McpOAuthConsentRequestDto {
  return {
    requestId: "req-1",
    clientId: "claude-web",
    clientName: "Claude.ai",
    redirectUri: "https://claude.ai/api/mcp/auth_callback",
    redirectOrigin: "https://claude.ai",
    expiresAtUtc: "2026-12-07T23:00:00Z",
    allowWriteProposalsEnabled: true,
    includeWriteProposalsRequested: false,
    scopes: [
      {
        name: "setup:read",
        description: "Read store configuration.",
        isWriteScope: false,
        userCanGrant: true,
      },
      {
        name: "orders:read",
        description: "Read orders.",
        isWriteScope: false,
        userCanGrant: false,
        ineligibleReason: "Missing Merchello.Orders.Read",
      },
      {
        name: "catalog:stage",
        description: "Stage catalog changes.",
        isWriteScope: true,
        userCanGrant: true,
      },
    ],
    ...overrides,
  };
}

async function flushRender(el: { updateComplete: Promise<boolean> }): Promise<void> {
  await new Promise((r) => setTimeout(r, 0));
  await el.updateComplete;
}

describe("mcp oauth consent modal", () => {
  beforeEach(() => {
    vi.clearAllMocks();
  });

  afterEach(() => {
    document.body.innerHTML = "";
  });

  it("hides scopes the current user lacks and approves only eligible scopes", async () => {
    getAuthorizeRequestMock.mockResolvedValue({ data: createConsentRequest() });
    approveAuthorizeRequestMock.mockResolvedValue({
      data: {
        approved: true,
        redirectUrl: "https://claude.ai/api/mcp/auth_callback?code=abc&state=xyz",
      },
    });

    const redirectSpy = vi.fn();
    const submitSpy = vi.fn();
    const modal = new MerchelloMcpOAuthConsentModalElement();
    modal.data = { requestId: "req-1" };
    modal.modalContext = { submit: submitSpy, reject: vi.fn() } as never;
    modal.redirectHandler = redirectSpy;

    document.body.appendChild(modal);
    await flushRender(modal);

    // User lacks orders:read — must NOT appear as a selectable scope item
    expect(modal.shadowRoot?.querySelector('[data-scope="orders:read"]')).toBeNull();
    expect(modal.shadowRoot?.querySelector('[data-scope="setup:read"]')).not.toBeNull();
    expect(modal.shadowRoot?.textContent).toContain("1 requested scope was");

    const approveBtn = modal.shadowRoot?.querySelector<HTMLElement>('uui-button[label="Approve Access"]');
    expect(approveBtn).not.toBeNull();
    approveBtn!.click();
    await flushRender(modal);

    expect(approveAuthorizeRequestMock).toHaveBeenCalledWith("req-1", {
      approvedScopes: ["setup:read"],
    });
    expect(submitSpy).toHaveBeenCalledTimes(1);
    expect(redirectSpy).toHaveBeenCalledWith(
      "https://claude.ai/api/mcp/auth_callback?code=abc&state=xyz",
    );
  });

  it("handles deny and redirects to server-validated error callback", async () => {
    getAuthorizeRequestMock.mockResolvedValue({ data: createConsentRequest() });
    denyAuthorizeRequestMock.mockResolvedValue({
      data: {
        approved: false,
        redirectUrl: "https://claude.ai/api/mcp/auth_callback?error=access_denied&state=xyz",
      },
    });

    const redirectSpy = vi.fn();
    const submitSpy = vi.fn();
    const modal = new MerchelloMcpOAuthConsentModalElement();
    modal.data = { requestId: "req-1" };
    modal.modalContext = { submit: submitSpy, reject: vi.fn() } as never;
    modal.redirectHandler = redirectSpy;

    document.body.appendChild(modal);
    await flushRender(modal);

    const denyBtn = modal.shadowRoot?.querySelector<HTMLElement>('uui-button[label="Deny"]');
    expect(denyBtn).not.toBeNull();
    denyBtn!.click();
    await flushRender(modal);

    expect(denyAuthorizeRequestMock).toHaveBeenCalledWith("req-1");
    expect(submitSpy).toHaveBeenCalledTimes(1);
    expect(redirectSpy).toHaveBeenCalledWith(
      "https://claude.ai/api/mcp/auth_callback?error=access_denied&state=xyz",
    );
  });
});
