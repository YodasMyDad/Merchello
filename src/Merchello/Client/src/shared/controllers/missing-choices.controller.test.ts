import { describe, expect, it, vi } from "vitest";
import type { ReactiveControllerHost } from "@umbraco-cms/backoffice/external/lit";

vi.mock("@shared/components/load-error.element.js", () => ({}));

import { MerchelloMissingChoicesController } from "@shared/controllers/missing-choices.controller.js";

function create(): { controller: MerchelloMissingChoicesController; requestUpdate: ReturnType<typeof vi.fn> } {
  const requestUpdate = vi.fn();
  const controller = new MerchelloMissingChoicesController({ requestUpdate } as unknown as ReactiveControllerHost);
  return { controller, requestUpdate };
}

const values = (controller: MerchelloMissingChoicesController): unknown[] =>
  (controller.render() as { values: unknown[] }).values;

describe("MerchelloMissingChoicesController", () => {
  it("shows nothing while every load works", () => {
    const { controller, requestUpdate } = create();
    const empty = controller.render();
    controller.report("countries", undefined, vi.fn());

    expect(controller.render()).toBe(empty);
    expect(requestUpdate).not.toHaveBeenCalled();
  });

  it("shows each error once and loads again only what failed", () => {
    const { controller, requestUpdate } = create();
    const loadCountries = vi.fn();
    const loadTags = vi.fn();
    const loadLanguages = vi.fn();
    controller.report("countries", new Error("Server down"), loadCountries);
    controller.report("tags", new Error("Server down"), loadTags);
    controller.report("languages", undefined, loadLanguages);

    const [message, retry] = values(controller) as [string, () => void];
    expect(message).toBe("Server down");
    expect(requestUpdate).toHaveBeenCalledTimes(2);

    retry();
    expect(loadCountries).toHaveBeenCalledTimes(1);
    expect(loadTags).toHaveBeenCalledTimes(1);
    expect(loadLanguages).not.toHaveBeenCalled();
  });

  it("no longer offers to load the regions of a country that is not chosen any more", () => {
    const { controller } = create();
    const empty = controller.render();
    controller.report("regions", new Error("Server down"), vi.fn());
    controller.clear("regions");

    expect(controller.render()).toBe(empty);
  });

  it("goes away when the choices were loaded after all", () => {
    const { controller } = create();
    const empty = controller.render();
    controller.report("tags", new Error("Server down"), vi.fn());
    controller.report("tags", undefined, vi.fn());

    expect(controller.render()).toBe(empty);
  });
});
