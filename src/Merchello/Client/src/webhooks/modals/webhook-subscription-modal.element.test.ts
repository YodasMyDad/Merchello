import { beforeEach, describe, expect, it, vi } from "vitest";

const { createWebhookSubscription, updateWebhookSubscription, pingWebhookUrl } = vi.hoisted(() => ({
  createWebhookSubscription: vi.fn(),
  updateWebhookSubscription: vi.fn(),
  pingWebhookUrl: vi.fn(),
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

vi.mock("@umbraco-cms/backoffice/modal", () => {
  class TestModalBaseElement extends HTMLElement {
    data: unknown;
    value: unknown;
    modalContext?: { submit: () => void; reject: () => void };
    consumeContext(): void {}
    connectedCallback(): void {}
    disconnectedCallback(): void {}
  }

  return {
    UmbModalBaseElement: TestModalBaseElement,
    UMB_CONFIRM_MODAL: Symbol("UMB_CONFIRM_MODAL"),
    UMB_MODAL_MANAGER_CONTEXT: Symbol("UMB_MODAL_MANAGER_CONTEXT"),
  };
});

vi.mock("@api/merchello-api.js", () => ({
  MerchelloApi: {
    createWebhookSubscription,
    updateWebhookSubscription,
    pingWebhookUrl,
    regenerateWebhookSecret: vi.fn(),
  },
}));

vi.mock("@shared/styles/modal-layout.styles.js", () => ({
  modalLayoutStyles: "",
}));

import { WebhookAuthType } from "@webhooks/types/webhooks.types.js";
import { MerchelloWebhookSubscriptionModalElement } from "@webhooks/modals/webhook-subscription-modal.element.js";

describe("webhook subscription modal element", () => {
  beforeEach(() => {
    vi.clearAllMocks();
  });

  it("shows one-time generated HMAC secret after creating a subscription instead of immediately closing", async () => {
    const submitSpy = vi.fn();
    createWebhookSubscription.mockResolvedValueOnce({
      data: {
        id: "sub-1",
        name: "Orders Hook",
        topic: "order.created",
        targetUrl: "https://example.com/webhook",
        secret: "one-time-base64-secret",
      },
    });

    const element = new MerchelloWebhookSubscriptionModalElement();
    document.body.appendChild(element);
    (element as any).modalContext = { submit: submitSpy, reject: vi.fn() };
    (element as any)._name = "Orders Hook";
    (element as any)._topic = "order.created";
    (element as any)._targetUrl = "https://example.com/webhook";
    (element as any)._authType = WebhookAuthType.HmacSha256;
    (element as any)._headers = [{ key: "X-Source", value: "storefront" }];

    await (element as any)._handleSave();

    expect(createWebhookSubscription).toHaveBeenCalledWith(
      expect.objectContaining({
        name: "Orders Hook",
        topic: "order.created",
        targetUrl: "https://example.com/webhook",
        authType: WebhookAuthType.HmacSha256,
        headers: { "X-Source": "storefront" },
      }),
    );
    expect((element as any)._createdSecret).toBe("one-time-base64-secret");
    expect((element as any).value).toEqual({ saved: true });
    expect(submitSpy).not.toHaveBeenCalled();

    (element as any)._handleDoneAfterCreate();
    expect(submitSpy).toHaveBeenCalledOnce();
    element.remove();
  });

  it("requires authHeaderValue in edit mode when switching from HMAC to BearerToken", () => {
    const element = new MerchelloWebhookSubscriptionModalElement();
    (element as any).data = {
      subscription: {
        id: "sub-1",
        name: "Existing Hook",
        topic: "order.created",
        targetUrl: "https://example.com/webhook",
        authType: WebhookAuthType.HmacSha256,
        hasAuthHeaderValue: false,
        timeoutSeconds: 30,
        isActive: true,
        headers: {},
      },
      topics: [],
    };
    element.connectedCallback();

    (element as any)._authType = WebhookAuthType.BearerToken;
    (element as any)._authHeaderValue = "";

    const isValid = (element as any)._validate();

    expect(isValid).toBe(false);
    expect((element as any)._errors.authHeaderValue).toBeTruthy();
  });

  it("rejects duplicate custom header names case-insensitively", () => {
    const element = new MerchelloWebhookSubscriptionModalElement();
    (element as any)._name = "Header Test";
    (element as any)._topic = "order.created";
    (element as any)._targetUrl = "https://example.com/webhook";
    (element as any)._headers = [
      { key: "X-Custom", value: "one" },
      { key: "x-custom", value: "two" },
    ];

    const isValid = (element as any)._validate();

    expect(isValid).toBe(false);
    expect((element as any)._errors.headers).toContain("Duplicate");
  });

  describe("a header with a saved value", () => {
    function openWithSavedHeaders(): MerchelloWebhookSubscriptionModalElement {
      const element = new MerchelloWebhookSubscriptionModalElement();
      (element as any).data = {
        subscription: {
          id: "sub-1",
          name: "ERP",
          topic: "order.created",
          targetUrl: "https://example.com/webhook",
          authType: WebhookAuthType.HmacSha256,
          hasAuthHeaderValue: false,
          timeoutSeconds: 30,
          isActive: true,
          headers: { "X-Api-Key": "********", "X-Source": "********" },
        },
        topics: [],
      };
      (element as any).modalContext = { submit: vi.fn(), reject: vi.fn() };
      document.body.appendChild(element);
      updateWebhookSubscription.mockResolvedValue({ data: {} });
      return element;
    }

    it("opens with an empty value and keeps the saved one", async () => {
      const element = openWithSavedHeaders();
      expect((element as any)._headers.map((h: { value: string }) => h.value)).toEqual(["", ""]);

      await (element as any)._handleSave();

      expect(updateWebhookSubscription.mock.calls[0][1].headers).toEqual({
        "X-Api-Key": "********",
        "X-Source": "********",
      });
      element.remove();
    });

    it("asks for the value when its name changes", async () => {
      const element = openWithSavedHeaders();
      (element as any)._handleHeaderChange(0, "key", "X-ERP-Key");

      await (element as any)._handleSave();

      expect(updateWebhookSubscription).not.toHaveBeenCalled();
      expect((element as any)._errors.headers).toBe("Enter the value of header X-ERP-Key again");

      (element as any)._handleHeaderChange(0, "value", "secret");
      await (element as any)._handleSave();

      expect(updateWebhookSubscription.mock.calls[0][1].headers).toEqual({
        "X-ERP-Key": "secret",
        "X-Source": "********",
      });
      element.remove();
    });

    it("does not drop the header when its name is cleared", async () => {
      const element = openWithSavedHeaders();
      (element as any)._handleHeaderChange(0, "key", "");

      await (element as any)._handleSave();

      expect(updateWebhookSubscription).not.toHaveBeenCalled();
      expect((element as any)._errors.headers).toBeTruthy();
      element.remove();
    });
  });
});
