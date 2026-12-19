import { afterEach, describe, expect, it, vi } from "vitest";
import { checkoutApi } from "./api/checkout-api.js";
import "./components/merchello-account-activation.js";
import type { MerchelloAccountActivationElement } from "./components/merchello-account-activation.js";

describe("merchello-account-activation storefront component (Phase 20)", () => {
  afterEach(() => {
    vi.restoreAllMocks();
    vi.useRealTimers();
    document.body.innerHTML = "";
  });

  it("validates password, sends antiforgery header on POST, and renders success CTA", async () => {
    vi.useFakeTimers();

    const validateSpy = vi
      .spyOn(checkoutApi, "validatePassword")
      .mockResolvedValue({ success: true, isValid: true, errors: [] });

    const fetchMock = vi.fn().mockResolvedValue({
      ok: true,
      json: async () => ({
        success: true,
        status: "Activated",
        accountUrl: "/eu/account",
      }),
    });
    vi.stubGlobal("fetch", fetchMock);

    const el = document.createElement("merchello-account-activation") as MerchelloAccountActivationElement;
    el.setAttribute("token", "signed-claim-token");
    el.setAttribute("masked-email", "mi***@example.com");
    el.setAttribute("action-url", "/eu/account/activate");
    el.setAttribute("account-url", "/eu/account");
    el.setAttribute("store-home-url", "/eu");
    el.setAttribute("antiforgery-token", "xsrf-secret-value");
    el.setAttribute("antiforgery-header-name", "X-Custom-XSRF");
    document.body.appendChild(el);
    await el.updateComplete;

    const passwordInput = el.querySelector<HTMLInputElement>("#newPassword");
    const confirmInput = el.querySelector<HTMLInputElement>("#confirmPassword");
    const submitBtn = el.querySelector<HTMLButtonElement>("button[type='submit']");

    expect(passwordInput).not.toBeNull();
    expect(confirmInput).not.toBeNull();
    expect(submitBtn?.disabled).toBe(true);

    // Enter password -> debounce triggers validatePassword
    passwordInput!.value = "Strong!Pass2026";
    passwordInput!.dispatchEvent(new Event("input", { bubbles: true }));
    await vi.advanceTimersByTimeAsync(400);
    await el.updateComplete;
    expect(validateSpy).toHaveBeenCalledWith("Strong!Pass2026", expect.any(AbortSignal));

    // Mismatched confirm password keeps submit disabled and displays error
    confirmInput!.value = "Mismatch!Pass";
    confirmInput!.dispatchEvent(new Event("input", { bubbles: true }));
    await el.updateComplete;
    expect(submitBtn?.disabled).toBe(true);
    expect(el.textContent).toContain("Passwords do not match.");

    // Matching confirm password enables submit
    confirmInput!.value = "Strong!Pass2026";
    confirmInput!.dispatchEvent(new Event("input", { bubbles: true }));
    await el.updateComplete;
    expect(submitBtn?.disabled).toBe(false);

    // Toggle password visibility reveals both inputs
    const toggleBtn = el.querySelector<HTMLButtonElement>(".checkout-field-action");
    toggleBtn!.click();
    await el.updateComplete;
    expect(passwordInput!.type).toBe("text");
    expect(confirmInput!.type).toBe("text");

    // Submit form -> sends POST with exact antiforgery header and renders success view
    el.querySelector<HTMLFormElement>("form")!.dispatchEvent(new Event("submit", { bubbles: true, cancelable: true }));
    await vi.runAllTimersAsync();
    await el.updateComplete;

    expect(fetchMock).toHaveBeenCalledTimes(1);
    const [url, init] = fetchMock.mock.calls[0] as [string, RequestInit];
    expect(url).toBe("/eu/account/activate");
    expect(init.method).toBe("POST");
    expect((init.headers as Record<string, string>)["X-Custom-XSRF"]).toBe("xsrf-secret-value");
    expect((init.headers as Record<string, string>)["X-Requested-With"]).toBe("XMLHttpRequest");
    expect(JSON.parse(String(init.body))).toEqual({
      token: "signed-claim-token",
      newPassword: "Strong!Pass2026",
    });

    expect(el.textContent).toContain("Account activated");
    const accountLink = el.querySelector<HTMLAnchorElement>("a[href='/eu/account']");
    expect(accountLink).not.toBeNull();
  });

  it("displays server error message when activation token is rejected", async () => {
    vi.useFakeTimers();

    vi.spyOn(checkoutApi, "validatePassword").mockResolvedValue({ success: true, isValid: true, errors: [] });
    vi.stubGlobal(
      "fetch",
      vi.fn().mockResolvedValue({
        ok: false,
        status: 400,
        json: async () => ({
          success: false,
          status: "Superseded",
          errorMessage: "This activation link is no longer valid.",
        }),
      }),
    );

    const el = document.createElement("merchello-account-activation") as MerchelloAccountActivationElement;
    el.setAttribute("token", "expired-tok");
    document.body.appendChild(el);
    await el.updateComplete;

    const passwordInput = el.querySelector<HTMLInputElement>("#newPassword")!;
    const confirmInput = el.querySelector<HTMLInputElement>("#confirmPassword")!;
    passwordInput.value = "Strong!Pass2026";
    passwordInput.dispatchEvent(new Event("input", { bubbles: true }));
    await vi.advanceTimersByTimeAsync(400);
    await el.updateComplete;

    confirmInput.value = "Strong!Pass2026";
    confirmInput.dispatchEvent(new Event("input", { bubbles: true }));
    await el.updateComplete;

    el.querySelector<HTMLFormElement>("form")!.dispatchEvent(new Event("submit", { bubbles: true, cancelable: true }));
    await vi.runAllTimersAsync();
    await el.updateComplete;

    const alert = el.querySelector("[role='alert']");
    expect(alert?.textContent).toContain("This activation link is no longer valid.");
  });
});
