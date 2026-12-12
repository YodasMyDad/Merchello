import { afterEach, describe, expect, it, vi } from "vitest";
import { triggerBlobDownload } from "@shared/utils/file-download.js";
import { triggerBlobDownload as dataSyncTriggerBlobDownload } from "@product-import-export/utils/data-sync-helpers.js";

describe("triggerBlobDownload (S13-02)", () => {
  afterEach(() => {
    vi.useRealTimers();
    vi.unstubAllGlobals();
    vi.restoreAllMocks();
  });

  it("sets data-router-slot='disabled', stops click bubbling to window, and defers URL.revokeObjectURL", () => {
    vi.useFakeTimers();

    const createObjectUrl = vi.fn().mockReturnValue("blob:https://shop.example.com/test-id");
    const revokeObjectUrl = vi.fn();
    vi.stubGlobal("URL", {
      createObjectURL: createObjectUrl,
      revokeObjectURL: revokeObjectUrl,
    });

    const windowClickListener = vi.fn();
    window.addEventListener("click", windowClickListener);

    let capturedAnchor: HTMLAnchorElement | null = null;
    const originalAppendChild = document.body.appendChild.bind(document.body);
    vi.spyOn(document.body, "appendChild").mockImplementation(<T extends Node>(node: T): T => {
      if (node instanceof HTMLAnchorElement) {
        capturedAnchor = node;
      }
      return originalAppendChild(node);
    });

    try {
      const blob = new Blob(["%PDF-1.7"], { type: "application/pdf" });
      triggerBlobDownload(blob, "invoice-1001.pdf");

      expect(createObjectUrl).toHaveBeenCalledWith(blob);
      expect(capturedAnchor).not.toBeNull();
      expect(capturedAnchor!.getAttribute("data-router-slot")).toBe("disabled");
      expect(capturedAnchor!.download).toBe("invoice-1001.pdf");
      expect(capturedAnchor!.style.display).toBe("none");
      expect(document.body.contains(capturedAnchor!)).toBe(false);

      // Must NEVER bubble to Umbraco's window anchor interceptor
      expect(windowClickListener).not.toHaveBeenCalled();

      // Must NOT revoke synchronously before async browser download readers consume the blob
      expect(revokeObjectUrl).not.toHaveBeenCalled();

      vi.advanceTimersByTime(1000);
      expect(revokeObjectUrl).toHaveBeenCalledTimes(1);
      expect(revokeObjectUrl).toHaveBeenCalledWith("blob:https://shop.example.com/test-id");
    } finally {
      window.removeEventListener("click", windowClickListener);
    }
  });

  it("re-exports the exact hardened triggerBlobDownload from data-sync-helpers", () => {
    expect(dataSyncTriggerBlobDownload).toBe(triggerBlobDownload);
  });
});
