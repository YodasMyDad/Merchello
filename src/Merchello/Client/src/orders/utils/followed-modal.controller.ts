import type { ReactiveControllerHost } from "@umbraco-cms/backoffice/external/lit";
import { followModal, type FollowedModal } from "@orders/utils/follow-modal.js";

/**
 * Opens the dialogs of a page that take or return money, one at a time. After Escape the page still shows the amounts
 * from before the request, so the next dialog has to wait until the server has answered the last one. The page owns
 * the controller and shares it with its panels, because a panel is gone when staff open another tab of the page.
 */
export class MerchelloFollowedModalController {
  #host: ReactiveControllerHost & HTMLElement;
  #panels = new Set<ReactiveControllerHost>();
  #isOpen = false;

  constructor(host: ReactiveControllerHost & HTMLElement) {
    this.#host = host;
  }

  /** Whether the page is still open, so staff want to hear the answer. */
  get isPageOpen(): boolean {
    return this.#host.isConnected;
  }

  /** From now on the panel is updated too when a dialog opens or is answered. */
  join(panel: ReactiveControllerHost): void {
    this.#panels.add(panel);
  }

  leave(panel: ReactiveControllerHost): void {
    this.#panels.delete(panel);
  }

  /** Whether a dialog is open, or was closed while its request goes on. */
  get isOpen(): boolean {
    return this.#isOpen;
  }

  /** Nothing is opened, and nothing returned, while the last dialog is not answered. */
  async open<TValue, TResponse>(
    open: (onRequest: (request: Promise<TResponse>) => void) => Promise<TValue> | undefined,
  ): Promise<FollowedModal<TValue, TResponse> | undefined> {
    if (this.#isOpen) return undefined;
    this.#setOpen(true);
    try {
      return await followModal<TValue, TResponse>(open);
    } finally {
      this.#setOpen(false);
    }
  }

  #setOpen(isOpen: boolean): void {
    this.#isOpen = isOpen;
    this.#host.requestUpdate();
    for (const panel of this.#panels) panel.requestUpdate();
  }
}
