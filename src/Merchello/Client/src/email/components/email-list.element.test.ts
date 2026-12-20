import { beforeEach, describe, expect, it, vi } from "vitest";

const {
  getEmailConfigurations,
  getEmailTopicsGrouped,
  getEmailSmtpStatus,
  createStarterEmails,
  navigateToEmailDetail,
} = vi.hoisted(() => ({
  getEmailConfigurations: vi.fn(),
  getEmailTopicsGrouped: vi.fn(),
  getEmailSmtpStatus: vi.fn(),
  createStarterEmails: vi.fn(),
  navigateToEmailDetail: vi.fn(),
}));

vi.mock("@umbraco-cms/backoffice/external/lit", () => {
  class TestLitElement extends HTMLElement {
    connectedCallback(): void {}
    disconnectedCallback(): void {}
  }

  return {
    LitElement: TestLitElement,
    html: (..._args: unknown[]) => "",
    css: (..._args: unknown[]) => "",
    nothing: null,
    customElement: (tagName: string) => (target: CustomElementConstructor) => {
      if (!customElements.get(tagName)) {
        customElements.define(tagName, target);
      }
      return target;
    },
    state: () => (_proto: unknown, _key: string) => {},
  };
});

vi.mock("@umbraco-cms/backoffice/element-api", () => ({
  UmbElementMixin: (base: typeof HTMLElement) =>
    class extends base {
      consumeContext(): void {}
      observe(): void {}
    },
}));

vi.mock("@umbraco-cms/backoffice/notification", () => ({
  UMB_NOTIFICATION_CONTEXT: Symbol("UMB_NOTIFICATION_CONTEXT"),
}));

vi.mock("@umbraco-cms/backoffice/modal", () => ({
  UMB_MODAL_MANAGER_CONTEXT: Symbol("UMB_MODAL_MANAGER_CONTEXT"),
  UMB_CONFIRM_MODAL: Symbol("UMB_CONFIRM_MODAL"),
}));

vi.mock("@api/merchello-api.js", () => ({
  MerchelloApi: {
    getEmailConfigurations,
    getEmailTopicsGrouped,
    getEmailSmtpStatus,
    createStarterEmails,
    toggleEmailConfiguration: vi.fn().mockResolvedValue({}),
    deleteEmailConfiguration: vi.fn().mockResolvedValue({}),
  },
}));

vi.mock("@api/store-settings.js", () => ({
  getStoreSettings: vi.fn().mockResolvedValue({ defaultPaginationPageSize: 25 }),
  isSimpleMode: () => false,
  subscribeStoreSettings: () => () => {},
}));

vi.mock("@shared/utils/navigation.js", () => ({
  getStoreSettingsTabHref: () => "#/settings?tab=email",
  navigateToEmailCreate: vi.fn(),
  navigateToEmailDetail,
}));

vi.mock("@permissions/controllers/permissions.controller.js", () => ({
  MerchelloPermissionsController: class {
    has(): boolean {
      return true;
    }
  },
}));

vi.mock("@shared/components/pagination.element.js", () => ({}));
vi.mock("@shared/components/merchello-empty-state.element.js", () => ({}));

import { MerchelloEmailListElement } from "@email/components/email-list.element.js";
import type { EmailConfigurationDto } from "@email/types/email.types.js";

function createEmailConfig(): EmailConfigurationDto {
  return {
    id: "email-1",
    name: "Order Confirmation",
    topic: "invoice.created",
    topicDisplayName: "Order / Invoice Confirmed",
    topicCategory: "Invoices",
    enabled: true,
    templatePath: "OrderConfirmation.cshtml",
    toExpression: "{{invoice.billingAddress.email}}",
    subjectExpression: "Order #{{invoice.invoiceNumber}}",
    description: null,
    dateCreated: "2026-12-08T10:00:00Z",
    dateModified: "2026-12-08T10:00:00Z",
    totalSent: 10,
    totalFailed: 0,
    lastSentUtc: null,
    attachmentAliases: [],
  };
}

describe("merchello-email-list", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    getEmailConfigurations.mockResolvedValue({ data: { items: [], totalItems: 0, totalPages: 0 } });
    getEmailTopicsGrouped.mockResolvedValue({ data: [] });
    getEmailSmtpStatus.mockResolvedValue({ data: { isConfigured: false, message: "No SMTP host" } });
  });

  it("ignores Enter/Space row navigation when originating from interactive child controls", () => {
    const el = new MerchelloEmailListElement();
    const button = document.createElement("uui-button");
    const event = new KeyboardEvent("keydown", { key: "Enter" });
    Object.defineProperty(event, "composedPath", { value: () => [button] });

    (el as unknown as { _handleRowKeydown: (e: KeyboardEvent, email: EmailConfigurationDto, busy: boolean) => void })
      ._handleRowKeydown(event, createEmailConfig(), false);

    expect(navigateToEmailDetail).not.toHaveBeenCalled();
  });

  it("navigates to email detail on Enter when row itself has focus", () => {
    const el = new MerchelloEmailListElement();
    const row = document.createElement("div");
    const event = new KeyboardEvent("keydown", { key: "Enter" });
    Object.defineProperty(event, "composedPath", { value: () => [row] });

    (el as unknown as { _handleRowKeydown: (e: KeyboardEvent, email: EmailConfigurationDto, busy: boolean) => void })
      ._handleRowKeydown(event, createEmailConfig(), false);

    expect(navigateToEmailDetail).toHaveBeenCalledWith("email-1");
  });
});
