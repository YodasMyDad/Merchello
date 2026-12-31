import type { ReactiveController, ReactiveControllerHost } from "@umbraco-cms/backoffice/external/lit";
import {
  areAccessibleStoresLoaded,
  getAccessibleStores,
  getActiveStoreState,
  setActiveStore,
  subscribeActiveStore,
  type ActiveStoreState,
} from "@stores/services/active-store.store.js";
import type { StoreSummaryDto } from "@stores/types/store.types.js";

/**
 * Reactive Lit controller that keeps Backoffice elements synchronized with the active store
 * and re-renders whenever the user switches stores or store availability updates.
 */
export class MerchelloActiveStoreController implements ReactiveController {
  #host: ReactiveControllerHost;
  #unsubscribe?: () => void;
  #onStoreChanged?: (state: ActiveStoreState) => void;
  #lastStoreId: string | undefined;

  constructor(host: ReactiveControllerHost, onStoreChanged?: (state: ActiveStoreState) => void) {
    this.#host = host;
    this.#onStoreChanged = onStoreChanged;
    this.#lastStoreId = getActiveStoreState().activeStoreId;
    if (typeof host.addController === "function") {
      host.addController(this);
    }
  }

  hostConnected(): void {
    this.#unsubscribe = subscribeActiveStore((state) => {
      const changed = state.activeStoreId !== this.#lastStoreId;
      this.#lastStoreId = state.activeStoreId;
      this.#host.requestUpdate();
      if (changed && this.#onStoreChanged) {
        this.#onStoreChanged(state);
      }
    });

    if (!areAccessibleStoresLoaded()) {
      void getAccessibleStores();
    }
  }

  hostDisconnected(): void {
    this.#unsubscribe?.();
    this.#unsubscribe = undefined;
  }

  get state(): ActiveStoreState {
    return getActiveStoreState();
  }

  get isMultiStore(): boolean {
    return this.state.isMultiStore;
  }

  get canSwitchStores(): boolean {
    return this.state.canSwitchStores;
  }

  get canViewAllStores(): boolean {
    return this.state.canViewAllStores;
  }

  get activeStoreId(): string | undefined {
    return this.state.activeStoreId;
  }

  get activeStore(): StoreSummaryDto | null {
    return this.state.activeStore;
  }

  get stores(): StoreSummaryDto[] {
    return this.state.stores;
  }

  async switchStore(storeId: string | undefined, leavePage?: () => void): Promise<ActiveStoreState> {
    return setActiveStore(storeId, leavePage);
  }
}
