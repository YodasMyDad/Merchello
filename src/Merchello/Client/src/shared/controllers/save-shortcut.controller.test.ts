import { afterEach, describe, expect, it, vi } from "vitest";
import type { ReactiveController, ReactiveControllerHost } from "@umbraco-cms/backoffice/external/lit";

vi.mock("@umbraco-cms/backoffice/modal", () => ({
  UMB_DISCARD_CHANGES_MODAL: Symbol("UMB_DISCARD_CHANGES_MODAL"),
  umbOpenModal: vi.fn().mockResolvedValue(undefined),
}));

import { MerchelloSaveShortcutController } from "@shared/controllers/save-shortcut.controller.js";

function createMockHost(): ReactiveControllerHost {
  return {
    addController(_controller: ReactiveController): void {},
    removeController(_controller: ReactiveController): void {},
    requestUpdate(): void {},
    updateComplete: Promise.resolve(true),
  };
}

describe("MerchelloSaveShortcutController", () => {
  const activeControllers: MerchelloSaveShortcutController[] = [];

  afterEach(() => {
    while (activeControllers.length > 0) {
      activeControllers.pop()?.hostDisconnected();
    }
    vi.clearAllMocks();
  });

  it("invokes onSave on Ctrl+S / Cmd+S when canSave is true", () => {
    const onSave = vi.fn();
    const controller = new MerchelloSaveShortcutController(createMockHost(), {
      onSave,
      canSave: () => true,
    });
    activeControllers.push(controller);
    controller.hostConnected();

    const event = new KeyboardEvent("keydown", { key: "s", ctrlKey: true, cancelable: true });
    window.dispatchEvent(event);

    expect(event.defaultPrevented).toBe(true);
    expect(onSave).toHaveBeenCalledTimes(1);
  });

  it("does not invoke onSave when canSave returns false", () => {
    const onSave = vi.fn();
    const controller = new MerchelloSaveShortcutController(createMockHost(), {
      onSave,
      canSave: () => false,
    });
    activeControllers.push(controller);
    controller.hostConnected();

    const event = new KeyboardEvent("keydown", { key: "s", metaKey: true, cancelable: true });
    window.dispatchEvent(event);

    expect(event.defaultPrevented).toBe(true);
    expect(onSave).not.toHaveBeenCalled();
  });

  it("cleans up keydown listener on disconnect", () => {
    const onSave = vi.fn();
    const controller = new MerchelloSaveShortcutController(createMockHost(), { onSave });
    controller.hostConnected();
    controller.hostDisconnected();

    window.dispatchEvent(new KeyboardEvent("keydown", { key: "s", ctrlKey: true, cancelable: true }));
    expect(onSave).not.toHaveBeenCalled();
  });
});
