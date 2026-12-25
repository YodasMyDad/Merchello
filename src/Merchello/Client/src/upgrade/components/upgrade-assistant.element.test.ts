import { describe, expect, it, vi, beforeEach, afterEach } from "vitest";
import { MerchelloApi } from "@api/merchello-api.js";
import type { UpgradeAuditReportDto } from "@upgrade/types/upgrade.types.js";
import "@upgrade/components/upgrade-assistant.element.js";
import type { MerchelloUpgradeAssistantElement } from "@upgrade/components/upgrade-assistant.element.js";

function createMockAudit(): UpgradeAuditReportDto {
  return {
    status: {
      isV1UpgradeDetected: true,
      sourceVersionLabel: "v1.0.x",
      targetVersionLabel: "2.3.0",
      detectedUtc: "2026-12-07T18:00:00Z",
      upgradeCompleted: false,
      completedUtc: null,
      upgradeDismissed: false,
      legacyUnpaidInvoiceExpirationPaused: true,
      blockerCount: 2,
      warningCount: 1,
      autoFixableCount: 2,
      passedCount: 13,
      totalChecks: 16,
      shouldShowUpgradeWizard: true,
      shouldShowUpgradeBanner: false,
    },
    auditedAtUtc: "2026-12-07T18:05:00Z",
    umbracoVersion: "17.8.2",
    merchelloVersion: "2.3.0",
    environmentName: "Development",
    storeMode: "advanced",
    warehouseCount: 2,
    supplierCount: 1,
    productCount: 42,
    hasDigitalProducts: true,
    canManageUserGroups: true,
    userGroups: [
      {
        key: "11111111-1111-1111-1111-111111111111",
        alias: "editor",
        name: "Editors",
        hasContentAccess: true,
        hasMerchelloAccess: false,
        merchelloPermissionCount: 0,
        isAdminGroup: false,
        recommendedForAccess: true,
      },
    ],
    settingsMigration: {
      hasPersistedStoreRow: false,
      lingeringAppSettingsKeys: ["Merchello:Store:Name"],
      previewValues: { "Merchello:Store:Name": "Legacy Shop" },
    },
    plaintextSecrets: {
      dataProtectionAvailable: true,
      totalPlaintextCount: 2,
      providerConfigCount: 1,
      webhookSubscriptionCount: 1,
      supplierProfileCount: 0,
      signingKeyCount: 0,
      providerNames: ["Stripe"],
      webhookNames: ["ERP Hook"],
      supplierNames: [],
    },
    legacyUnpaidInvoices: {
      count: 3,
      oldestDateUtc: "2026-11-01T00:00:00Z",
      totalAmount: 199.5,
      currencyCode: "GBP",
      currencySymbol: "£",
      isJobPaused: true,
      configuredExpirationHours: 24,
      sampleInvoiceNumbers: ["INV-001", "INV-002"],
    },
    providerFixes: {
      worldPayMissingWebhookSecret: false,
      testModeMismatchedProviders: [],
      braintreeNeedsCurrencyMapping: false,
      braintreeObservedCurrencies: [],
      sftpSuppliersMissingFingerprint: [],
    },
    checks: [
      {
        key: "user-groups-access",
        category: "permissions",
        title: "Non-Admin User Groups Need Merchello Section Access",
        description: "1 Content user group needs Merchello access.",
        severity: "warning",
        status: "action_required",
        canAutoFix: true,
        autoFixAction: "grant-user-groups",
        affectedCount: 1,
        affectedItems: [],
        guidanceSteps: [],
        codeSnippet: null,
        actionLabel: null,
        actionTarget: null,
        docAnchor: "#1-backoffice-signalr-authorization-policy",
      },
      {
        key: "custom-checkout-views",
        category: "views",
        title: "Checkout Frontend (Light-DOM Lit Upgrade)",
        description: "No custom overrides detected.",
        severity: "passed",
        status: "passed",
        canAutoFix: false,
        autoFixAction: null,
        affectedCount: 0,
        affectedItems: [],
        guidanceSteps: [],
        codeSnippet: null,
        actionLabel: null,
        actionTarget: null,
        docAnchor: null,
      },
    ],
  };
}

describe("merchello-upgrade-assistant", () => {
  const originalAttachInternals = HTMLElement.prototype.attachInternals;

  beforeEach(() => {
    HTMLElement.prototype.attachInternals = () =>
      ({
        setFormValue: vi.fn(),
        setValidity: vi.fn(),
        checkValidity: () => true,
        reportValidity: () => true,
        validity: {},
        validationMessage: "",
      }) as unknown as ElementInternals;

    vi.spyOn(MerchelloApi, "runUpgradeAudit").mockResolvedValue({
      data: createMockAudit(),
      error: undefined,
    });
  });

  afterEach(() => {
    HTMLElement.prototype.attachInternals = originalAttachInternals;
    vi.restoreAllMocks();
    document.body.innerHTML = "";
  });

  it("renders scoreboard, pause notice, 4 stepper items, and recommended user groups", async () => {
    const el = document.createElement("merchello-upgrade-assistant") as MerchelloUpgradeAssistantElement;
    document.body.appendChild(el);

    await new Promise((resolve) => setTimeout(resolve, 0));
    await el.updateComplete;

    const root = el.shadowRoot!;
    expect(root.textContent).toContain("Merchello Upgrade Assistant");
    expect(root.textContent).toContain("v1.0.x → v2.3.0");
    expect(root.textContent).toContain("Safety Guard Active");
    expect(root.textContent).toContain("Editors");
    expect(root.querySelectorAll(".step-item").length).toBe(4);
    expect(root.textContent).not.toContain("Upgrade Status Cannot Be Read");
  });

  it("says that the upgrade status cannot be read and what to do, without mentioning v1 invoices to review", async () => {
    const audit = createMockAudit();
    audit.status.isV1UpgradeDetected = false;
    audit.status.isUpgradeStateUnreadable = true;
    vi.spyOn(MerchelloApi, "runUpgradeAudit").mockResolvedValue({ data: audit, error: undefined });

    const el = document.createElement("merchello-upgrade-assistant") as MerchelloUpgradeAssistantElement;
    document.body.appendChild(el);
    await new Promise((resolve) => setTimeout(resolve, 0));
    await el.updateComplete;

    const callout = el.shadowRoot!.querySelector(".pause-callout")!;
    expect(callout.textContent).toContain("Upgrade Status Cannot Be Read:");
    expect(callout.textContent).toContain("Nothing was changed or cancelled.");
    expect(callout.textContent).toContain("Check the database, restart the site, and look at the log");
    expect(callout.textContent).not.toContain("Safety Guard Active");
  });
});
