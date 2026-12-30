import { afterEach, describe, expect, it, vi } from "vitest";
import type { ReactiveController, ReactiveControllerHost } from "@umbraco-cms/backoffice/external/lit";

vi.mock("@umbraco-cms/backoffice/modal", () => ({
  UMB_DISCARD_CHANGES_MODAL: Symbol("UMB_DISCARD_CHANGES_MODAL"),
  umbOpenModal: vi.fn().mockResolvedValue(undefined),
}));

import { umbOpenModal } from "@umbraco-cms/backoffice/modal";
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

  describe("switching stores", () => {
    const FINISHED = "merchello:store-switch-finished";

    function connect(): { setDirty: (isDirty: boolean) => void } {
      let dirty = false;
      const controller = new MerchelloSaveShortcutController(createMockHost(), {
        onSave: vi.fn(),
        isDirty: () => dirty,
      });
      activeControllers.push(controller);
      controller.hostConnected();
      return { setDirty: (isDirty) => (dirty = isDirty) };
    }

    const leaving = (): CustomEvent =>
      new CustomEvent("willchangestate", { cancelable: true, detail: { url: "/section/merchello/other" } });

    function dispatch<TEvent extends Event>(event: TEvent): TEvent {
      window.dispatchEvent(event);
      return event;
    }

    it("asks about edits made after the switch when the page stayed open", () => {
      const page = connect();
      dispatch(new CustomEvent("merchello:store-changed"));
      dispatch(new CustomEvent(FINISHED));
      page.setDirty(true);

      expect(dispatch(new Event("beforeunload", { cancelable: true })).defaultPrevented).toBe(true);
      const beforeSwitch = new CustomEvent("merchello:before-store-change", {
        cancelable: true,
        detail: { isDirty: false },
      });
      expect(dispatch(beforeSwitch).defaultPrevented).toBe(true);
      expect(beforeSwitch.detail.isDirty).toBe(true);
      expect(dispatch(leaving()).defaultPrevented).toBe(true);
      expect(umbOpenModal).toHaveBeenCalledTimes(1);
    });

    it("lets the switcher leave the page of the previous store without a second question", () => {
      const page = connect();
      page.setDirty(true);
      dispatch(new CustomEvent("merchello:store-changed"));

      expect(dispatch(leaving()).defaultPrevented).toBe(false);
      expect(dispatch(leaving()).defaultPrevented).toBe(false);
      dispatch(new CustomEvent(FINISHED));

      expect(umbOpenModal).not.toHaveBeenCalled();
    });
  });
});
