import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { EmailConfigurationDetailDto } from "@email/types/email.types.js";

const apiMocks = vi.hoisted(() => ({
  getEmailTopicsGrouped: vi.fn(),
  getEmailTemplates: vi.fn(),
  getTopicTokens: vi.fn(),
  getTopicAttachments: vi.fn(),
  getEmailTopicStarterCopy: vi.fn(),
  previewEmailDraft: vi.fn(),
  updateEmailConfiguration: vi.fn(),
  getEmailConfiguration: vi.fn(),
}));

vi.mock("@umbraco-cms/backoffice/element-api", () => ({
  UmbElementMixin: (base: typeof HTMLElement) =>
    class extends base {
      consumeContext(): void {}
      observe(): void {}
    },
}));

vi.mock("@umbraco-cms/backoffice/workspace", () => ({
  UMB_WORKSPACE_CONTEXT: Symbol("UMB_WORKSPACE_CONTEXT"),
}));

vi.mock("@umbraco-cms/backoffice/modal", () => ({
  UMB_MODAL_MANAGER_CONTEXT: Symbol("UMB_MODAL_MANAGER_CONTEXT"),
  UmbModalToken: class {},
}));

vi.mock("@umbraco-cms/backoffice/notification", () => ({
  UMB_NOTIFICATION_CONTEXT: Symbol("UMB_NOTIFICATION_CONTEXT"),
}));

vi.mock("@api/merchello-api.js", () => ({
  MerchelloApi: apiMocks,
}));

vi.mock("@permissions/services/permissions.store.js", () => ({
  arePermissionsLoaded: () => true,
  getCurrentUserPermissions: vi.fn(),
  subscribePermissions: () => () => {},
  hasPermission: () => true,
  hasAnyPermission: () => true,
  hasAllPermissions: () => true,
}));

vi.mock("@api/store-settings.js", () => ({
  isSimpleMode: () => false,
  subscribeStoreSettings: () => () => {},
}));

import { MerchelloEmailEditorElement } from "@email/components/email-editor.element.js";

describe("email editor no-code custom copy & live preview", () => {
  const sampleEmail: EmailConfigurationDetailDto = {
    id: "22222222-2222-2222-2222-222222222222",
    name: "Order Confirmation",
    topic: "order.created",
    topicDisplayName: "Order Created",
    topicCategory: "Orders",
    enabled: true,
    templatePath: "OrderConfirmation.cshtml",
    toExpression: "{{customer.email}}",
    subjectExpression: "Order #{{order.invoiceNumber}}",
    description: null,
    dateCreated: "2026-01-01T00:00:00Z",
    dateModified: "2026-01-01T00:00:00Z",
    totalSent: 0,
    totalFailed: 0,
    lastSentUtc: null,
    attachmentAliases: [],
    ccExpression: null,
    bccExpression: null,
    fromExpression: null,
    replyToExpression: null,
    useCustomCopy: false,
    headingExpression: null,
    bodyContent: null,
    ctaLabelExpression: null,
    ctaUrlExpression: null,
    footerCopyExpression: null,
    includeOrderSummary: true,
  };

  beforeEach(() => {
    vi.clearAllMocks();
    apiMocks.getEmailTopicsGrouped.mockResolvedValue({ data: [] });
    apiMocks.getEmailTemplates.mockResolvedValue({ data: [] });
    apiMocks.getTopicTokens.mockResolvedValue({ data: [] });
    apiMocks.getTopicAttachments.mockResolvedValue({ data: [] });
    apiMocks.getEmailTopicStarterCopy.mockResolvedValue({
      data: {
        topic: "order.created",
        headingExpression: "Thank you for your order!",
        bodyContent: "<p>Hi {{customer.firstName}},</p><p>Order received.</p>",
        ctaLabelExpression: "View Order",
        ctaUrlExpression: "{{store.websiteUrl}}",
        footerCopyExpression: "Need help? Reply to this email.",
        includeOrderSummary: true,
      },
    });
    apiMocks.previewEmailDraft.mockResolvedValue({
      data: {
        to: "buyer@example.com",
        cc: null,
        bcc: null,
        from: "store@example.com",
        subject: "Order #INV-1001",
        body: "<html><body><h1>Thank you for your order!</h1></body></html>",
        success: true,
        errorMessage: null,
        warnings: [],
      },
    });
    apiMocks.updateEmailConfiguration.mockResolvedValue({ data: { ...sampleEmail, useCustomCopy: true } });
    apiMocks.getEmailConfiguration.mockResolvedValue({ data: { ...sampleEmail, useCustomCopy: true } });
  });

  afterEach(() => {
    document.body.innerHTML = "";
  });

  it("loads starter copy when toggling custom copy on for an empty email and triggers live preview", async () => {
    const el = new MerchelloEmailEditorElement();
    document.body.appendChild(el);
    const internals = el as unknown as {
      _email: EmailConfigurationDetailDto;
      _isNew: boolean;
      _formData: Partial<EmailConfigurationDetailDto>;
      _activePath: string;
      _livePreview: { body: string } | null;
      _handleUseCustomCopyChange: (e: Event) => void;
      _handleSave: () => Promise<void>;
    };
    internals._email = sampleEmail;
    internals._isNew = false;
    internals._formData = { ...sampleEmail };
    internals._activePath = "tab/content";

    internals._handleUseCustomCopyChange({ target: { checked: true } } as unknown as Event);

    await vi.waitFor(() => {
      expect(apiMocks.getEmailTopicStarterCopy).toHaveBeenCalledWith("order.created");
      expect(internals._formData.headingExpression).toBe("Thank you for your order!");
      expect(apiMocks.previewEmailDraft).toHaveBeenCalled();
      expect(internals._livePreview?.body).toContain("Thank you for your order!");
    });

    await internals._handleSave();
    expect(apiMocks.updateEmailConfiguration).toHaveBeenCalledTimes(1);
    const [, updatePayload] = apiMocks.updateEmailConfiguration.mock.calls[0];
    expect(updatePayload.useCustomCopy).toBe(true);
    expect(updatePayload.headingExpression).toBe("Thank you for your order!");
    expect(updatePayload.bodyContent).toContain("{{customer.firstName}}");
    expect(updatePayload.ctaLabelExpression).toBe("View Order");
    expect(updatePayload.includeOrderSummary).toBe(true);
  });
});
