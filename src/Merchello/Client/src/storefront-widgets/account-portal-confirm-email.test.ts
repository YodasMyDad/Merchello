import { afterEach, describe, expect, it, vi } from "vitest";
import "./account-portal.element.js";
import type { MerchelloAccountPortalElement } from "./account-portal.element.js";

const profile = {
  id: "c-1",
  email: "shopper@example.com",
  acceptsMarketing: false,
  dateCreated: "2026-01-01T00:00:00Z",
};

async function openPortal(
  answerProfile: () => Response,
  isEmailSent = true,
): Promise<{ root: ShadowRoot; requests: string[] }> {
  const requests: string[] = [];
  vi.spyOn(globalThis, "fetch").mockImplementation(async (input, init) => {
    const url = String(input);
    requests.push(`${init?.method ?? "GET"} ${url}`);
    if (url.endsWith("/profile")) return answerProfile();
    if (url.endsWith("/confirm-email")) return Response.json({ success: true, isEmailSent });
    return Response.json([]);
  });
  const portal = document.createElement("merchello-account-portal") as MerchelloAccountPortalElement;
  document.body.append(portal);
  await vi.waitFor(() => expect(portal.shadowRoot?.querySelector("h2")).toBeTruthy());
  await portal.updateComplete;
  return { root: portal.shadowRoot!, requests };
}

const confirmBanner = (root: ShadowRoot): Element | null => root.querySelector(".confirm-email");

describe("Account portal for a member whose address is not confirmed", () => {
  afterEach(() => {
    vi.restoreAllMocks();
    document.body.innerHTML = "";
  });

  it("shows an empty account, not the sign-in card, to a signed-in member without a customer", async () => {
    const { root, requests } = await openPortal(() => Response.json({ error: "x", code: "no_customer" }, { status: 404 }));

    expect(root.querySelector(".auth-card")).toBeNull();
    expect(root.textContent).toContain("There are no orders or details on this account yet.");
    expect(root.querySelector("[part='sign-out-button']")).toBeTruthy();
    expect(confirmBanner(root)).toBeTruthy();
    expect(requests.some((r) => r.includes("/orders"))).toBe(false);
  });

  it("still shows the sign-in card when nobody is signed in", async () => {
    const { root } = await openPortal(() => Response.json({ error: "x" }, { status: 401 }));

    expect(root.querySelector(".auth-card")).toBeTruthy();
    expect(confirmBanner(root)).toBeNull();
  });

  it("emails a link to a member with an unconfirmed address and then hides the offer", async () => {
    const { root, requests } = await openPortal(() => Response.json({ ...profile, isEmailConfirmed: false }));

    confirmBanner(root)!.querySelector("button")!.click();

    await vi.waitFor(() => expect(root.querySelector(".banner.ok")?.textContent).toContain("Check your inbox."));
    expect(requests.some((r) => r.startsWith("POST ") && r.endsWith("/account/confirm-email"))).toBe(true);
    expect(confirmBanner(root)).toBeNull();
  });

  it("does not say that a link was sent when the shop does not send that email", async () => {
    const { root } = await openPortal(() => Response.json({ ...profile, isEmailConfirmed: false }), false);

    confirmBanner(root)!.querySelector("button")!.click();

    await vi.waitFor(() => expect(root.querySelector(".banner.ok")?.textContent).toContain("Please contact us"));
    expect(root.textContent).not.toContain("Check your inbox.");
  });

  it("does not offer a link that cannot confirm the address of the customer", async () => {
    const { root } = await openPortal(() =>
      Response.json({ ...profile, isEmailConfirmed: false, canConfirmEmail: false }),
    );

    expect(confirmBanner(root)).toBeNull();
  });

  it("does not offer the link once the address is confirmed", async () => {
    const { root } = await openPortal(() => Response.json({ ...profile, isEmailConfirmed: true }));

    expect(confirmBanner(root)).toBeNull();
  });
});
