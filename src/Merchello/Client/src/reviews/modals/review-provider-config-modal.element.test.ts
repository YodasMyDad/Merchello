import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

const getReviewProviderFieldsMock = vi.fn();
const saveReviewProviderSettingsMock = vi.fn();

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
      consumeContext(): void {}
      observe(): void {}
      _submitModal(): void {
        this.modalContext?.submit();
      }
      _rejectModal(): void {
        this.modalContext?.reject();
      }
    },
    UmbModalToken: class {
      constructor(public alias: string) {}
    },
  };
});

vi.mock("@umbraco-cms/backoffice/notification", () => ({
  UMB_NOTIFICATION_CONTEXT: Symbol("UMB_NOTIFICATION_CONTEXT"),
}));

vi.mock("@api/merchello-api.js", () => ({
  MerchelloApi: {
    getReviewProviderFields: (...args: unknown[]) => getReviewProviderFieldsMock(...args),
    saveReviewProviderSettings: (...args: unknown[]) => saveReviewProviderSettingsMock(...args),
  },
}));

vi.mock("@localization/utils/localize.js", () => ({
  localizeTerm: (_host: unknown, _key: string, fallback: string) => fallback,
}));

import { MerchelloReviewProviderConfigModalElement } from "@reviews/modals/review-provider-config-modal.element.js";

describe("review-provider-config-modal (S13-01)", () => {
  beforeEach(() => {
    getReviewProviderFieldsMock.mockReset();
    saveReviewProviderSettingsMock.mockReset();
  });

  afterEach(() => {
    document.body.innerHTML = "";
  });

  it("strips MASKED_PROVIDER_SECRET into empty input without required block and submits clean new secrets", async () => {
    getReviewProviderFieldsMock.mockResolvedValue({
      data: [
        {
          key: "merchantId",
          label: "Merchant ID",
          fieldType: "Text",
          isRequired: true,
          isSensitive: false,
        },
        {
          key: "apiKey",
          label: "API Key",
          fieldType: "Password",
          isRequired: true,
          isSensitive: true,
        },
      ],
    });
    saveReviewProviderSettingsMock.mockResolvedValue({ data: true });

    const submitSpy = vi.fn();
    const el = new MerchelloReviewProviderConfigModalElement();
    el.data = {
      provider: {
        alias: "reviews-io",
        displayName: "REVIEWS.io",
        supportsNativeReviews: false,
        supportsProductReviews: true,
        supportsStoreReviews: true,
        supportsInvitations: true,
        supportsPhotoUploads: false,
        isActive: true,
        isConfigured: true,
        configuration: {
          merchantId: "m-1",
          apiKey: "********",
        },
      },
    };
    el.modalContext = { submit: submitSpy, reject: vi.fn() } as never;
    document.body.appendChild(el);
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    const apiKeyInput = el.shadowRoot?.querySelector<HTMLInputElement>("#field-apiKey");
    expect(apiKeyInput).toBeTruthy();
    // Must NEVER pre-populate literal "********"
    expect(apiKeyInput!.value).toBe("");
    // Saved secret must not block form validation with required=true
    expect(apiKeyInput!.hasAttribute("required")).toBe(false);
    expect(apiKeyInput!.getAttribute("placeholder")).toBe("Leave blank to keep existing secret");

    // 1. Submitting unchanged sends apiKey: "" (never "********")
    const form = el.shadowRoot?.querySelector<HTMLFormElement>("#review-provider-config-form");
    expect(form).not.toBeNull();
    form!.dispatchEvent(new Event("submit", { cancelable: true }));
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    expect(saveReviewProviderSettingsMock).toHaveBeenCalledWith("reviews-io", {
      configuration: {
        merchantId: "m-1",
        apiKey: "",
      },
    });
    expect(submitSpy).toHaveBeenCalledTimes(1);

    // 2. Typing a replacement secret submits ONLY the new secret (never "********new-secret-123")
    saveReviewProviderSettingsMock.mockClear();
    apiKeyInput!.value = "new-secret-123";
    apiKeyInput!.dispatchEvent(new Event("input", { bubbles: true }));
    await el.updateComplete;

    form!.dispatchEvent(new Event("submit", { cancelable: true }));
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    expect(saveReviewProviderSettingsMock).toHaveBeenCalledWith("reviews-io", {
      configuration: {
        merchantId: "m-1",
        apiKey: "new-secret-123",
      },
    });
  });
});
