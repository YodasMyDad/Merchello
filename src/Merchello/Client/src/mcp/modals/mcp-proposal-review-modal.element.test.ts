import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

const getProposalMock = vi.fn();
const executeProposalMock = vi.fn();
const cancelProposalMock = vi.fn();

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
    getMcpProposal: (...args: unknown[]) => getProposalMock(...args),
    executeMcpProposal: (...args: unknown[]) => executeProposalMock(...args),
    cancelMcpProposal: (...args: unknown[]) => cancelProposalMock(...args),
  },
}));

import type { McpProposalDetailDto } from "@mcp/types/mcp.types.js";
import { MerchelloMcpProposalReviewModalElement } from "@mcp/modals/mcp-proposal-review-modal.element.js";

function createProposal(overrides: Partial<McpProposalDetailDto> = {}): McpProposalDetailDto {
  return {
    id: "prop-1",
    actionKind: "BulkCatalogUpdate",
    mode: "DirectExecute",
    status: "Pending",
    statusLabel: "Pending review",
    statusCssClass: "warning",
    title: "Bulk update 3 variants",
    summary: "Increase prices by 10% across 3 selected variants.",
    affectedCount: 3,
    requiresTypedConfirm: true,
    confirmationPhrase: "UPDATE 3 VARIANTS",
    reviewPath: "/umbraco/section/merchello/workspace/merchello-root/edit/root?tab=mcp&mcpProposal=prop-1",
    credentialKind: "oauth",
    createdByUserName: "admin",
    confirmedByUserName: null,
    expiresAtUtc: "2026-12-08T00:00:00Z",
    isExpired: false,
    dateCreatedUtc: "2026-12-07T22:00:00Z",
    dateUpdatedUtc: "2026-12-07T22:00:00Z",
    executedAtUtc: null,
    targetIds: ["v1", "v2", "v3"],
    requiredPermissions: ["Merchello.Catalog.Write"],
    preview: {
      affectedCount: 3,
      warnings: ["Prices will take effect immediately on storefront."],
      skipped: [],
      changes: [
        { entity: "Variant:v1", field: "Price", operation: "update", oldValue: "10.00", newValue: "11.00" },
      ],
    },
    ...overrides,
  };
}

async function flushRender(el: { updateComplete: Promise<boolean> }): Promise<void> {
  await new Promise((r) => setTimeout(r, 0));
  await el.updateComplete;
}

describe("mcp proposal review modal", () => {
  beforeEach(() => {
    vi.clearAllMocks();
  });

  afterEach(() => {
    document.body.innerHTML = "";
  });

  it("enforces exact typed confirmation phrase before enabling Apply Changes", async () => {
    getProposalMock.mockResolvedValue({ data: createProposal() });
    executeProposalMock.mockResolvedValue({
      data: createProposal({ status: "Executed", statusLabel: "Applied", statusCssClass: "positive" }),
    });

    const modal = new MerchelloMcpProposalReviewModalElement();
    modal.data = { proposalId: "prop-1" };
    document.body.appendChild(modal);
    await flushRender(modal);

    const getApplyBtn = () =>
      modal.shadowRoot?.querySelector<HTMLElement>('[data-testid="apply-proposal-button"]');
    const input = modal.shadowRoot?.querySelector<HTMLInputElement>("#proposal-typed-confirm");

    expect(input).not.toBeNull();
    expect(input?.hasAttribute("autofocus")).toBe(false);
    expect(getApplyBtn()?.hasAttribute("disabled")).toBe(true);

    input!.value = "WRONG PHRASE";
    input!.dispatchEvent(new Event("input"));
    await modal.updateComplete;
    expect(getApplyBtn()?.hasAttribute("disabled")).toBe(true);

    input!.value = "update 3 variants";
    input!.dispatchEvent(new Event("input"));
    await modal.updateComplete;
    expect(getApplyBtn()?.hasAttribute("disabled")).toBe(false);

    getApplyBtn()!.click();
    await flushRender(modal);
    expect(executeProposalMock).toHaveBeenCalledWith("prop-1", {
      typedConfirmation: "update 3 variants",
    });
  });

  it("renders stale snapshot warning when execution returns 409 proposal_stale", async () => {
    getProposalMock.mockResolvedValue({
      data: createProposal({ requiresTypedConfirm: false, confirmationPhrase: null }),
    });
    executeProposalMock.mockResolvedValue({
      error: new Error("Snapshot hash mismatch."),
      errorCode: "proposal_stale",
      statusCode: 409,
    });

    const modal = new MerchelloMcpProposalReviewModalElement();
    modal.data = { proposalId: "prop-1" };
    document.body.appendChild(modal);
    await flushRender(modal);

    const applyBtn = modal.shadowRoot?.querySelector<HTMLElement>('[data-testid="apply-proposal-button"]');
    applyBtn!.click();
    await flushRender(modal);

    expect(modal.shadowRoot?.querySelector('[data-testid="stale-proposal-banner"]')).not.toBeNull();
    expect(
      modal.shadowRoot?.querySelector<HTMLElement>('[data-testid="apply-proposal-button"]')?.hasAttribute("disabled"),
    ).toBe(true);
  });

  it("renders expired banner and hides Apply when proposal is expired", async () => {
    getProposalMock.mockResolvedValue({
      data: createProposal({
        status: "Expired",
        statusLabel: "Expired",
        statusCssClass: "default",
        isExpired: true,
      }),
    });

    const modal = new MerchelloMcpProposalReviewModalElement();
    modal.data = { proposalId: "prop-1" };
    document.body.appendChild(modal);
    await flushRender(modal);

    expect(modal.shadowRoot?.querySelector('[data-testid="expired-proposal-banner"]')).not.toBeNull();
    expect(modal.shadowRoot?.querySelector('[data-testid="apply-proposal-button"]')).toBeNull();
  });
});
