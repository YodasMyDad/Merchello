import type {
  IMerchelloExpressAdapter,
  IMerchelloPaymentAdapter,
  MerchelloCheckoutPublicApi,
} from "../types/payment-adapter.types.js";

type EventHandler = (payload: Record<string, unknown>, eventName?: string) => void;
type WildcardHandler = (eventName: string, payload: Record<string, unknown>) => void;

export function ensureCheckoutPublicApi(): MerchelloCheckoutPublicApi {
  if (!window.MerchelloCheckout) {
    const listeners = new Map<string, Set<EventHandler>>();
    const wildcardListeners = new Set<WildcardHandler>();
    const emitted = new Set<string>();

    window.MerchelloCheckout = {
      on(eventName: string, handler: EventHandler): () => void {
        if (!listeners.has(eventName)) {
          listeners.set(eventName, new Set());
        }
        listeners.get(eventName)?.add(handler);
        return () => {
          listeners.get(eventName)?.delete(handler);
        };
      },
      onAny(handler: WildcardHandler): () => void {
        wildcardListeners.add(handler);
        return () => {
          wildcardListeners.delete(handler);
        };
      },
      off(eventName: string, handler?: EventHandler): void {
        if (!handler) {
          listeners.delete(eventName);
          return;
        }
        listeners.get(eventName)?.delete(handler);
      },
      emit(eventName: string, payload: Record<string, unknown> = {}): void {
        emitted.add(eventName);
        const enriched = {
          ...payload,
          timestamp: new Date().toISOString(),
        };
        listeners.get(eventName)?.forEach((handler) => {
          try {
            handler(enriched, eventName);
          } catch (error) {
            console.error(`[MerchelloCheckout] Error in '${eventName}' handler:`, error);
          }
        });
        wildcardListeners.forEach((handler) => {
          try {
            handler(eventName, enriched);
          } catch (error) {
            console.error(`[MerchelloCheckout] Error in wildcard handler for '${eventName}':`, error);
          }
        });
      },
      hasEmitted(eventName: string): boolean {
        return emitted.has(eventName);
      },
    };
  }

  window.MerchelloPaymentAdapters = window.MerchelloPaymentAdapters || {};
  window.MerchelloExpressAdapters = window.MerchelloExpressAdapters || {};

  window.MerchelloCheckout.registerAdapter = (key: string, adapter: IMerchelloPaymentAdapter): void => {
    window.MerchelloPaymentAdapters = window.MerchelloPaymentAdapters || {};
    window.MerchelloPaymentAdapters[key] = adapter;
  };

  window.MerchelloCheckout.registerExpressAdapter = (key: string, adapter: IMerchelloExpressAdapter): void => {
    window.MerchelloExpressAdapters = window.MerchelloExpressAdapters || {};
    window.MerchelloExpressAdapters[key] = adapter;
  };

  return window.MerchelloCheckout;
}

export function emitCheckoutEvent(eventName: string, payload: Record<string, unknown> = {}): void {
  const api = ensureCheckoutPublicApi();
  api.emit(eventName, payload);
}
