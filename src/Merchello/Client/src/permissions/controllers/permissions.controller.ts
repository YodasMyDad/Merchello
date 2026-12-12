import type { ReactiveController, ReactiveControllerHost } from "@umbraco-cms/backoffice/external/lit";
import {
  arePermissionsLoaded,
  getCurrentUserPermissions,
  hasAllPermissions,
  hasAnyPermission,
  hasPermission,
  isCurrentUserAdmin,
  subscribePermissions,
} from "@permissions/services/permissions.store.js";

/**
 * Reactive Lit controller that keeps a host element synchronized with the current user's
 * granular Merchello RBAC permissions and triggers re-renders whenever permissions load or change.
 */
export class MerchelloPermissionsController implements ReactiveController {
  #host: ReactiveControllerHost;
  #unsubscribe?: () => void;

  constructor(host: ReactiveControllerHost) {
    this.#host = host;
    if (typeof host.addController === "function") {
      host.addController(this);
    }
  }

  hostConnected(): void {
    this.#unsubscribe = subscribePermissions(() => {
      this.#host.requestUpdate();
    });
    if (!arePermissionsLoaded()) {
      void getCurrentUserPermissions();
    }
  }

  hostDisconnected(): void {
    this.#unsubscribe?.();
    this.#unsubscribe = undefined;
  }

  has(verb: string): boolean {
    return hasPermission(verb);
  }

  hasAny(verbs: readonly string[]): boolean {
    return hasAnyPermission(verbs);
  }

  hasAll(verbs: readonly string[]): boolean {
    return hasAllPermissions(verbs);
  }

  isAdmin(): boolean {
    return isCurrentUserAdmin();
  }
}
