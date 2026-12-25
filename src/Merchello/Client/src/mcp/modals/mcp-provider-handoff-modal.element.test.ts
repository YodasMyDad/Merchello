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

vi.mock("@umbraco-cms/backoffice/element-api", () => ({
  UmbElementMixin: <T>(base: T): T => base,
}));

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
      changes: [
        { entity: "Payment provider: Stripe", field: "publishableKey", operation: "create", oldValue: null, newValue: "pk_test_non_secret_123" },
        { entity: "Payment provider: Stripe", field: "captureMode", operation: "create", oldValue: null, newValue: "automatic" },
      ],
      metadata: {
        category: "payment",
        alias: "stripe",
        displayName: "Stripe",
        isNew: true,
        isTestMode: true,
        enableAfterSave: true,
        webhookUrl: "https://shop.example.com/umbraco/merchello/webhooks/payments/stripe",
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

  it("shows the whole list of changes, with warnings, before the credentials are saved", async () => {
    const proposal = createHandoffProposal();
    proposal.preview!.warnings = ["Another provider stops being active."];
    getProposalMock.mockResolvedValue({ data: proposal });

    const modal = new MerchelloMcpProviderHandoffModalElement();
    modal.data = { proposalId: "handoff-1" };
    document.body.appendChild(modal);
    await flushRender(modal);

    expect(modal.shadowRoot?.querySelector("merchello-mcp-proposal-changes")?.changes).toEqual(proposal.preview?.changes);
    const texts = Array.from(modal.shadowRoot!.querySelectorAll("merchello-mcp-long-text")).map((e) => e.value);
    expect(texts).toContain("Another provider stops being active.");
  });

  it("asks a store for a setting that is no secret in a readable field, and sends it", async () => {
    const proposal = createHandoffProposal();
    proposal.requiresTypedConfirm = false;
    proposal.preview!.metadata!.sensitiveFields = [
      { key: "publicKey", label: "Public Key", description: "Not a secret.", isRequired: true, isSensitive: false, fieldType: "Text" },
      { key: "privateKey", label: "Private Key", isRequired: true, isSensitive: true, fieldType: "Password" },
    ];
    getProposalMock.mockResolvedValue({ data: proposal });
    let sent: Record<string, string> = {};
    completeHandoffMock.mockImplementation(async (_id: string, request: { secretFields: Record<string, string> }) => {
      sent = { ...request.secretFields };
      return { data: { ...proposal, status: "Executed" } };
    });

    const modal = new MerchelloMcpProviderHandoffModalElement();
    modal.data = { proposalId: "handoff-1" };
    document.body.appendChild(modal);
    await flushRender(modal);
    const field = (key: string): HTMLInputElement => modal.shadowRoot!.querySelector<HTMLInputElement>(`uui-input[data-secret-field="${key}"]`)!;
    const save = modal.shadowRoot!.querySelector<HTMLElement>('[data-testid="save-provider-handoff-button"]')!;
    expect(field("publicKey").getAttribute("type")).toBe("text");
    expect(field("privateKey").getAttribute("type")).toBe("password");

    field("privateKey").value = "secret";
    field("privateKey").dispatchEvent(new Event("input"));
    await modal.updateComplete;
    expect(save.hasAttribute("disabled")).toBe(true);
    field("publicKey").value = "public";
    field("publicKey").dispatchEvent(new Event("input"));
    await modal.updateComplete;
    save.click();
    await flushRender(modal);

    expect(sent).toEqual({ publicKey: "public", privateKey: "secret" });
  });

  describe("warning that real payments stop", () => {
    async function open(metadata: Record<string, unknown>): Promise<MerchelloMcpProviderHandoffModalElement> {
      const proposal = createHandoffProposal();
      Object.assign(proposal.preview!.metadata!, metadata);
      getProposalMock.mockResolvedValue({ data: proposal });
      const modal = new MerchelloMcpProviderHandoffModalElement();
      modal.data = { proposalId: "handoff-1" };
      document.body.appendChild(modal);
      await flushRender(modal);
      return modal;
    }

    const warning = (modal: MerchelloMcpProviderHandoffModalElement): Element | null =>
      modal.shadowRoot!.querySelector('[data-testid="real-payments-stop-warning"]');

    async function turn(modal: MerchelloMcpProviderHandoffModalElement, label: string, isOn: boolean): Promise<void> {
      const toggle = modal.shadowRoot!.querySelector<HTMLInputElement>(`uui-toggle[label="${label}"]`)!;
      toggle.checked = isOn;
      toggle.dispatchEvent(new Event("change"));
      await modal.updateComplete;
    }

    it("is announced when a live set makes place for one in test mode, and follows the switch", async () => {
      const modal = await open({ takesRealPayments: true, isTestMode: true });

      expect(warning(modal)?.getAttribute("role")).toBe("alert");
      expect(warning(modal)?.querySelector("uui-icon")).not.toBeNull();
      expect(warning(modal)?.textContent?.replace(/\s+/g, " ").trim()).toBe(
        "This store takes real payments with Stripe now. After you save, it takes only test payments with it until you switch to Live Mode. Shoppers still see the payment methods, but no real card is charged.",
      );

      await turn(modal, "Test mode", false);
      expect(warning(modal)).toBeNull();
      await turn(modal, "Test mode", true);
      expect(warning(modal)).not.toBeNull();
    });

    it("is not shown when the provider is off after the save", async () => {
      const modal = await open({ takesRealPayments: true, isTestMode: true });
      await turn(modal, "Enable provider after save", false);
      expect(warning(modal)).toBeNull();
    });

    it("is shown when staff turn on test mode for a live set", async () => {
      const modal = await open({ takesRealPayments: true, isTestMode: false });
      expect(warning(modal)).toBeNull();
      await turn(modal, "Test mode", true);
      expect(warning(modal)).not.toBeNull();
    });

    it.each([
      ["the set in use is already in test mode", { takesRealPayments: false, isTestMode: true }],
      ["the provider has no test mode", { category: "shipping", takesRealPayments: false, isTestMode: null }],
    ])("is not shown when %s", async (_name, metadata) => {
      expect(warning(await open(metadata))).toBeNull();
    });
  });

  it("does not let a hand-off of an earlier version be saved", async () => {
    getProposalMock.mockResolvedValue({
      data: { ...createHandoffProposal(), requiresTypedConfirm: false, requiresRestaging: true },
    });

    const modal = new MerchelloMcpProviderHandoffModalElement();
    modal.data = { proposalId: "handoff-1" };
    document.body.appendChild(modal);
    await flushRender(modal);
    const secret = modal.shadowRoot?.querySelector<HTMLInputElement>('uui-input[data-secret-field="secretKey"]');
    secret!.value = "value";
    secret!.dispatchEvent(new Event("input"));
    await modal.updateComplete;

    expect(modal.shadowRoot?.querySelector('[data-testid="outdated-proposal-banner"]')).not.toBeNull();
    expect(
      modal.shadowRoot?.querySelector<HTMLElement>('[data-testid="save-provider-handoff-button"]')?.hasAttribute("disabled"),
    ).toBe(true);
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
