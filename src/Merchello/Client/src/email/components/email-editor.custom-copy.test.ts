import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { EmailConfigurationDetailDto } from "@email/types/email.types.js";

const apiMocks = vi.hoisted(() => ({
  getEmailTopicsGrouped: vi.fn(),
  getEmailTemplates: vi.fn(),
  getTopicTokens: vi.fn(),
  getTopicAttachments: vi.fn(),
  getEmailTopicStarterCopy: vi.fn(),
  previewEmailDraft: vi.fn(),
  createEmailConfiguration: vi.fn(),
  updateEmailConfiguration: vi.fn(),
  getEmailConfiguration: vi.fn(),
  getConfiguredLanguages: vi.fn(),
}));

const modalManagerMock = vi.hoisted(() => ({
  open: vi.fn(),
}));

const notificationMock = vi.hoisted(() => ({
  peek: vi.fn(),
}));

const UMB_MODAL_MANAGER_SYM = vi.hoisted(() => Symbol("UMB_MODAL_MANAGER_CONTEXT"));
const UMB_CONFIRM_MODAL_SYM = vi.hoisted(() => Symbol("UMB_CONFIRM_MODAL"));
const UMB_NOTIFICATION_SYM = vi.hoisted(() => Symbol("UMB_NOTIFICATION_CONTEXT"));

vi.mock("@umbraco-cms/backoffice/element-api", () => ({
  UmbElementMixin: (base: typeof HTMLElement) =>
    class extends base {
      consumeContext(token: unknown, callback: (ctx: unknown) => void): void {
        if (token === UMB_MODAL_MANAGER_SYM) {
          callback(modalManagerMock);
        } else if (token === UMB_NOTIFICATION_SYM) {
          callback(notificationMock);
        }
      }
      observe(): void {}
    },
}));

vi.mock("@umbraco-cms/backoffice/workspace", () => ({
  UMB_WORKSPACE_CONTEXT: Symbol("UMB_WORKSPACE_CONTEXT"),
}));

vi.mock("@umbraco-cms/backoffice/modal", () => ({
  UMB_CONFIRM_MODAL: UMB_CONFIRM_MODAL_SYM,
  UMB_DISCARD_CHANGES_MODAL: Symbol("UMB_DISCARD_CHANGES_MODAL"),
  UMB_MODAL_MANAGER_CONTEXT: UMB_MODAL_MANAGER_SYM,
  UmbModalToken: class {},
  umbOpenModal: vi.fn(),
}));

vi.mock("@umbraco-cms/backoffice/notification", () => ({
  UMB_NOTIFICATION_CONTEXT: UMB_NOTIFICATION_SYM,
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
    apiMocks.getTopicTokens.mockResolvedValue({
      data: [
        ...Array.from({ length: 24 }, (_, idx) => ({
          path: `store.prop${idx}`,
          displayName: `Store Prop ${idx}`,
          description: `Store property ${idx}`,
          dataType: "string",
        })),
        {
          path: "invoice.invoiceNumber",
          displayName: "Invoice Number",
          description: "Invoice reference",
          dataType: "string",
        },
        {
          path: "customer.email",
          displayName: "Customer Email",
          description: "Buyer email",
          dataType: "string",
        },
      ],
    });
    apiMocks.getTopicAttachments.mockResolvedValue({ data: [] });
    apiMocks.getEmailTopicStarterCopy.mockResolvedValue({
      data: {
        topic: "order.created",
        headingExpression: "Thank you for your order!",
        bodyContent: "<p>Hi {{invoice.billingAddress.name | there}},</p><p>Order received.</p>",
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
    apiMocks.createEmailConfiguration.mockResolvedValue({
      data: { ...sampleEmail, id: "33333333-3333-3333-3333-333333333333", templatePath: "", useCustomCopy: true },
    });
    apiMocks.updateEmailConfiguration.mockResolvedValue({ data: { ...sampleEmail, useCustomCopy: true } });
    apiMocks.getEmailConfiguration.mockResolvedValue({ data: { ...sampleEmail, useCustomCopy: true } });
    apiMocks.getConfiguredLanguages.mockResolvedValue({ data: null });
    modalManagerMock.open.mockReturnValue({
      onSubmit: () => Promise.resolve(),
    });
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
    expect(updatePayload.bodyContent).toContain("{{invoice.billingAddress.name | there}}");
    expect(updatePayload.ctaLabelExpression).toBe("View Order");
    expect(updatePayload.includeOrderSummary).toBe(true);
  });

  it("allows creating a new no-code email with empty templatePath and validates empty custom copy", async () => {
    const el = new MerchelloEmailEditorElement();
    document.body.appendChild(el);
    const internals = el as unknown as {
      _email: EmailConfigurationDetailDto;
      _isNew: boolean;
      _formData: Partial<EmailConfigurationDetailDto>;
      _fieldErrors: Record<string, string>;
      _handleSave: () => Promise<void>;
    };
    internals._email = { ...sampleEmail, id: "", templatePath: "", useCustomCopy: true };
    internals._isNew = true;
    internals._formData = {
      name: "No-Code Promo",
      topic: "order.created",
      templatePath: "",
      toExpression: "{{customer.email}}",
      subjectExpression: "Hello!",
      useCustomCopy: true,
      headingExpression: "",
      bodyContent: "",
      includeOrderSummary: false,
      enabled: true,
    };

    // Empty heading + empty body + includeOrderSummary=false must fail validation
    await internals._handleSave();
    expect(apiMocks.createEmailConfiguration).not.toHaveBeenCalled();
    expect(internals._fieldErrors.bodyContent).toBeTruthy();

    // Providing custom body allows saving with empty templatePath
    internals._formData = {
      ...internals._formData,
      bodyContent: "<p>Welcome to our store!</p>",
    };
    await internals._handleSave();
    expect(apiMocks.createEmailConfiguration).toHaveBeenCalledTimes(1);
    const [createPayload] = apiMocks.createEmailConfiguration.mock.calls[0];
    expect(createPayload.useCustomCopy).toBe(true);
    expect(createPayload.templatePath).toBe("");
    expect(createPayload.bodyContent).toBe("<p>Welcome to our store!</p>");
  });

  it("confirms via UMB_CONFIRM_MODAL before overwriting or clearing non-empty custom copy", async () => {
    const el = new MerchelloEmailEditorElement();
    document.body.appendChild(el);
    const internals = el as unknown as {
      _email: EmailConfigurationDetailDto;
      _isNew: boolean;
      _formData: Partial<EmailConfigurationDetailDto>;
      _handleLoadStarterCopy: () => Promise<void>;
      _handleClearCustomCopy: () => Promise<void>;
    };
    internals._email = sampleEmail;
    internals._isNew = false;
    internals._formData = {
      ...sampleEmail,
      useCustomCopy: true,
      headingExpression: "My Custom Heading",
      bodyContent: "<p>My Custom Body</p>",
    };

    // Reject confirm modal -> existing copy must remain untouched
    modalManagerMock.open.mockReturnValueOnce({
      onSubmit: () => Promise.reject(new Error("cancelled")),
    });
    await internals._handleLoadStarterCopy();
    expect(modalManagerMock.open).toHaveBeenCalledWith(
      el,
      UMB_CONFIRM_MODAL_SYM,
      expect.objectContaining({
        data: expect.objectContaining({ color: "danger" }),
      }),
    );
    expect(internals._formData.headingExpression).toBe("My Custom Heading");
    expect(apiMocks.getEmailTopicStarterCopy).not.toHaveBeenCalled();

    // Confirm Clear Copy -> empties custom copy fields
    modalManagerMock.open.mockReturnValueOnce({
      onSubmit: () => Promise.resolve(),
    });
    await internals._handleClearCustomCopy();
    expect(internals._formData.headingExpression).toBeNull();
    expect(internals._formData.bodyContent).toBeNull();
  });

  it("surfaces topic tokens before store tokens, supports search filtering, and inserts footer tokens", async () => {
    const el = new MerchelloEmailEditorElement();
    document.body.appendChild(el);
    const internals = el as unknown as {
      _email: EmailConfigurationDetailDto;
      _isNew: boolean;
      _workspaceIsLoading: boolean;
      _isLoadingMetadata: boolean;
      _formData: Partial<EmailConfigurationDetailDto>;
      _activePath: string;
      _availableTokens: Array<{ path: string; displayName: string; description: string; dataType: string }>;
      _bodyTokenSearch: string;
      _insertIntoFooterEditor: (text: string) => void;
    };
    internals._email = sampleEmail;
    internals._isNew = false;
    internals._workspaceIsLoading = false;
    internals._isLoadingMetadata = false;
    internals._formData = { ...sampleEmail, useCustomCopy: true, footerCopyExpression: "Questions? Email " };
    internals._activePath = "tab/content";
    internals._availableTokens = [
      ...Array.from({ length: 24 }, (_, idx) => ({
        path: `store.prop${idx}`,
        displayName: `Store Prop ${idx}`,
        description: `Store property ${idx}`,
        dataType: "string",
      })),
      {
        path: "invoice.invoiceNumber",
        displayName: "Invoice Number",
        description: "Invoice reference",
        dataType: "string",
      },
    ];
    await el.updateComplete;

    // Topic tokens are visible right away even when 24 store.* tokens exist
    const chips = Array.from(el.shadowRoot?.querySelectorAll(".token-chip") ?? []).map((b) => b.textContent?.trim());
    expect(chips).toContain("{{invoice.invoiceNumber}}");

    // Search filters accurately
    internals._bodyTokenSearch = "invoiceNumber";
    await el.updateComplete;
    const filtered = Array.from(el.shadowRoot?.querySelectorAll(".token-chip") ?? []).map((b) => b.textContent?.trim());
    expect(filtered).toEqual(["{{invoice.invoiceNumber}}"]);

    // Footer token helper inserts at cursor/end
    internals._insertIntoFooterEditor("{{store.email}}");
    expect(internals._formData.footerCopyExpression).toBe("Questions? Email {{store.email}}");
  });

  it("validates inline link URLs and clears stale preview when preview API returns an error", async () => {
    const el = new MerchelloEmailEditorElement();
    document.body.appendChild(el);
    const internals = el as unknown as {
      _email: EmailConfigurationDetailDto;
      _isNew: boolean;
      _workspaceIsLoading: boolean;
      _isLoadingMetadata: boolean;
      _formData: Partial<EmailConfigurationDetailDto>;
      _activePath: string;
      _livePreview: { body: string } | null;
      _livePreviewError: string | null;
      _linkPopoverUrl: string;
      _linkPopoverLabel: string;
      _linkPopoverError: string | null;
      _handleConfirmInsertLink: () => void;
      _refreshLivePreview: () => Promise<void>;
    };
    internals._email = sampleEmail;
    internals._isNew = false;
    internals._workspaceIsLoading = false;
    internals._isLoadingMetadata = false;
    internals._formData = { ...sampleEmail, useCustomCopy: true, bodyContent: "<p>Hello </p>" };
    internals._activePath = "tab/content";
    internals._livePreview = { body: "<html>stale</html>" };

    // Unsafe javascript: URL is rejected inline
    internals._linkPopoverUrl = "javascript:alert(1)";
    internals._linkPopoverLabel = "Click";
    internals._handleConfirmInsertLink();
    expect(internals._linkPopoverError).toBeTruthy();
    expect(internals._formData.bodyContent).toBe("<p>Hello </p>");

    // Safe mailto: URL is accepted and inserted
    internals._linkPopoverUrl = "mailto:support@example.com";
    internals._linkPopoverLabel = "Email Support";
    internals._handleConfirmInsertLink();
    expect(internals._linkPopoverError).toBeNull();
    expect(internals._formData.bodyContent).toContain('<a href="mailto:support@example.com">Email Support</a>');

    // Failed live preview clears stale preview HTML
    apiMocks.previewEmailDraft.mockResolvedValueOnce({
      error: { message: "MJML compilation error" },
    });
    await internals._refreshLivePreview();
    expect(internals._livePreview).toBeNull();
    expect(internals._livePreviewError).toBe("MJML compilation error");
  });
});
