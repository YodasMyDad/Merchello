import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

const getProposalMock = vi.fn();
const completeHandoffMock = vi.fn();
const testPaymentProviderMock = vi.fn();

vi.mock("@umbraco-cms/backoffice/element-api", () => ({
  UmbElementMixin: (base: new (...args: never[]) => HTMLElement) => base,
}));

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
    completeMcpProviderHandoff: (...args: unknown[]) => completeHandoffMock(...args),
    testPaymentProvider: (...args: unknown[]) => testPaymentProviderMock(...args),
  },
}));

import type { McpProposalDetailDto } from "@mcp/types/mcp.types.js";
import { MerchelloMcpProviderHandoffModalElement } from "@mcp/modals/mcp-provider-handoff-modal.element.js";

function createHandoffProposal(): McpProposalDetailDto {
  return {
    id: "handoff-1",
    actionKind: "ProviderHandoff",
    mode: "ProviderSecretHandoff",
    status: "Pending",
    statusLabel: "Pending review",
    statusCssClass: "warning",
    title: "Secure Provider Handoff: Stripe",
    summary: "Prepare non-sensitive configuration for payment provider 'stripe'.",
    affectedCount: 1,
    requiresTypedConfirm: true,
    confirmationPhrase: "SAVE PROVIDER",
    reviewPath: "/umbraco/section/merchello/workspace/merchello-providers/edit/providers?mcpHandoff=handoff-1",
    credentialKind: "oauth",
    createdByUserName: "admin",
    confirmedByUserName: null,
    expiresAtUtc: "2026-12-08T00:00:00Z",
    isExpired: false,
    dateCreatedUtc: "2026-12-07T22:00:00Z",
    dateUpdatedUtc: "2026-12-07T22:00:00Z",
    executedAtUtc: null,
    targetIds: ["provider:payment:stripe"],
    requiredPermissions: ["Merchello.Providers.Manage"],
    preview: {
      affectedCount: 1,
      warnings: [],
      skipped: [],
      changes: [],
      metadata: {
        category: "payment",
        alias: "stripe",
        displayName: "Stripe",
        isNew: true,
        isTestMode: true,
        enableAfterSave: true,
        webhookUrl: "https://shop.example.com/umbraco/merchello/webhooks/payments/stripe",
        nonSensitiveConfiguration: {
          publishableKey: "pk_test_non_secret_123",
          captureMode: "automatic",
        },
        sensitiveFields: [
          {
            key: "secretKey",
            label: "Secret Key",
            description: "Stripe restricted/secret API key",
            isRequired: true,
            fieldType: "Password",
          },
          {
            key: "webhookSecret",
            label: "Webhook Signing Secret",
            description: "Webhook endpoint signing secret",
            isRequired: false,
            fieldType: "Password",
          },
        ],
      },
    },
  };
}

async function flushRender(el: { updateComplete: Promise<boolean> }): Promise<void> {
  await new Promise((r) => setTimeout(r, 0));
  await el.updateComplete;
}

function safeInspectComponentState(obj: object, includeDomParts = false): string {
  const seen = new WeakSet<object>();
  const entries = Object.entries(obj).filter(([key]) =>
    includeDomParts ? true : !key.startsWith("__") && key !== "renderRoot" && key !== "renderOptions",
  );
  return JSON.stringify(
    Object.fromEntries(entries),
    (_key, value: unknown) => {
      if (value && typeof value === "object") {
        if (seen.has(value)) return "[Circular]";
        seen.add(value);
      }
      return value;
    },
  );
}

describe("mcp provider handoff modal", () => {
  beforeEach(() => {
    vi.clearAllMocks();
  });

  afterEach(() => {
    document.body.innerHTML = "";
  });

  it("renders ONLY sensitive fields as password inputs and never echoes secrets into DOM or reactive state", async () => {
    const secretCanary = "sk_test_NEVER_ECHO_THIS_SECRET_987654";
    let capturedRequestSnapshot: {
      secretFields: Record<string, string>;
      typedConfirmation?: string | null;
      enableAfterSave?: boolean | null;
      isTestMode?: boolean | null;
    } | null = null;

    getProposalMock.mockResolvedValue({ data: createHandoffProposal() });
    completeHandoffMock.mockImplementation(async (_id: string, req: {
      secretFields: Record<string, string>;
      typedConfirmation?: string | null;
      enableAfterSave?: boolean | null;
      isTestMode?: boolean | null;
    }) => {
      // Snapshot payload at call time before the modal's finally block scrubs secretFields from memory
      capturedRequestSnapshot = {
        ...req,
        secretFields: { ...req.secretFields },
      };
      return {
        data: {
          ...createHandoffProposal(),
          storeId: "store-b-guid",
          storeKey: "store-b",
          storeDisplayName: "Store B",
          status: "Executed",
          statusLabel: "Applied",
          statusCssClass: "positive",
          resultJson: JSON.stringify({
            category: "payment",
            providerAlias: "stripe",
            providerSettingId: "setting-stripe-1",
            isEnabled: true,
            isTestMode: true,
          }),
        },
      };
    });
    testPaymentProviderMock.mockResolvedValue({
      data: {
        providerAlias: "stripe",
        providerName: "Stripe",
        isSuccessful: true,
        integrationType: 0,
        sessionId: "cs_test_123",
      },
    });

    const modal = new MerchelloMcpProviderHandoffModalElement();
    modal.data = { proposalId: "handoff-1" };
    document.body.appendChild(modal);
    await flushRender(modal);

    // Only the 2 sensitive fields should be rendered as secret inputs (NOT publishableKey / captureMode)
    const secretInputs = Array.from(
      modal.shadowRoot?.querySelectorAll<HTMLInputElement>("uui-input[data-secret-field]") ?? [],
    );
    expect(secretInputs).toHaveLength(2);
    expect(secretInputs.map((i) => i.getAttribute("data-secret-field"))).toEqual([
      "secretKey",
      "webhookSecret",
    ]);
    for (const input of secretInputs) {
      expect(input.getAttribute("type")).toBe("password");
    }

    // Enter required secret & typed confirmation
    secretInputs[0].value = secretCanary;
    secretInputs[0].dispatchEvent(new Event("input"));

    const confirmInput = modal.shadowRoot?.querySelector<HTMLInputElement>("#handoff-typed-confirm");
    expect(confirmInput).not.toBeNull();
    confirmInput!.value = "SAVE PROVIDER";
    confirmInput!.dispatchEvent(new Event("input"));
    await modal.updateComplete;

    // Secret must NEVER appear in rendered textContent or reactive component state
    expect(modal.shadowRoot?.textContent).not.toContain(secretCanary);
    expect(safeInspectComponentState(modal)).not.toContain(secretCanary);

    const saveBtn = modal.shadowRoot?.querySelector<HTMLElement>('[data-testid="save-provider-handoff-button"]');
    expect(saveBtn?.hasAttribute("disabled")).toBe(false);
    saveBtn!.click();
    await flushRender(modal);

    expect(completeHandoffMock).toHaveBeenCalledTimes(1);
    expect(capturedRequestSnapshot).toEqual({
      secretFields: { secretKey: secretCanary },
      typedConfirmation: "SAVE PROVIDER",
      enableAfterSave: true,
      isTestMode: true,
    });
    // Verify the modal scrubbed the in-memory payload object after submission
    expect((completeHandoffMock.mock.calls[0][1] as { secretFields: Record<string, string> }).secretFields).toEqual({});

    // After submit, secret must be wiped from DOM, inputs, and all component state
    expect(modal.shadowRoot?.textContent).not.toContain(secretCanary);
    expect(safeInspectComponentState(modal, true)).not.toContain(secretCanary);

    // Optional Run Test Payment Session button should now be available
    const testBtn = modal.shadowRoot?.querySelector<HTMLElement>('uui-button[label="Run Test Payment Session"]');
    expect(testBtn).not.toBeNull();
    testBtn!.click();
    await flushRender(modal);

    expect(modal.shadowRoot?.querySelector('[data-testid="handoff-target-store"]')?.textContent).toContain("Store B");
    expect(testPaymentProviderMock).toHaveBeenCalledWith("setting-stripe-1", { amount: 10 }, "store-b-guid");
    expect(modal.shadowRoot?.textContent).toContain("cs_test_123");
  });
});
