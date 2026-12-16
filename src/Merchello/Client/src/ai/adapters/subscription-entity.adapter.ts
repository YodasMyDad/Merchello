import type { Observable } from "@umbraco-cms/backoffice/external/rxjs";
import { MERCHELLO_SUBSCRIPTIONS_ENTITY_TYPE } from "@tree/types/tree.types.js";
import type { SubscriptionDetailDto } from "@subscriptions/types/subscription.types.js";
import type {
  UaiEntityAdapterApi,
  UaiSerializedEntity,
} from "@ai/types/uai-entity-adapter.types.js";

interface SubscriptionWorkspaceContextLike {
  getEntityType?(): string;
  getUnique?(): string | undefined;
  getName?(): string;
  name?: Observable<string | undefined>;
  getSelectedSubscription?(): SubscriptionDetailDto | undefined;
  getData?(): SubscriptionDetailDto | undefined;
}

/**
 * Read-only Umbraco.AI entity adapter for Merchello recurring subscriptions.
 */
export class MerchelloSubscriptionAiEntityAdapter implements UaiEntityAdapterApi {
  readonly entityType = MERCHELLO_SUBSCRIPTIONS_ENTITY_TYPE;

  canHandle(workspaceContext: unknown): boolean {
    const ctx = workspaceContext as SubscriptionWorkspaceContextLike | undefined;
    return (
      typeof ctx?.getEntityType === "function" &&
      ctx.getEntityType() === MERCHELLO_SUBSCRIPTIONS_ENTITY_TYPE
    );
  }

  getName(workspaceContext: unknown): string {
    const ctx = workspaceContext as SubscriptionWorkspaceContextLike | undefined;
    const sub = ctx?.getSelectedSubscription?.() ?? ctx?.getData?.();
    return sub?.planName || ctx?.getName?.() || "Subscriptions";
  }

  getNameObservable(workspaceContext: unknown): Observable<string | undefined> | undefined {
    const ctx = workspaceContext as SubscriptionWorkspaceContextLike | undefined;
    return ctx?.name;
  }

  getIcon(_workspaceContext: unknown): string {
    return "icon-refresh";
  }

  async serializeForLlm(workspaceContext: unknown): Promise<UaiSerializedEntity> {
    const ctx = workspaceContext as SubscriptionWorkspaceContextLike;
    const sub = ctx.getSelectedSubscription?.() ?? ctx.getData?.();
    const unique = sub?.id || ctx.getUnique?.() || "subscriptions";
    const name = this.getName(ctx);

    if (!sub) {
      return {
        entityType: MERCHELLO_SUBSCRIPTIONS_ENTITY_TYPE,
        unique,
        name,
        culture: null,
        segment: null,
        data: { isLoaded: false },
      };
    }

    return {
      entityType: MERCHELLO_SUBSCRIPTIONS_ENTITY_TYPE,
      unique,
      name,
      culture: null,
      segment: null,
      data: {
        isLoaded: true,
        planName: sub.planName,
        status: sub.status,
        statusLabel: sub.statusLabel,
        paymentProviderAlias: sub.paymentProviderAlias,
        billingInterval: sub.billingInterval,
        billingIntervalCount: sub.billingIntervalCount,
        amount: sub.amount,
        currencyCode: sub.currencyCode,
        quantity: sub.quantity,
        isDigitalProduct: sub.isDigitalProduct ?? false,
        hasTrial: sub.hasTrial,
        trialEndsAt: sub.trialEndsAt ?? null,
        nextBillingDate: sub.nextBillingDate ?? null,
        cancelAtPeriodEnd: sub.cancelAtPeriodEnd,
        isPaused: sub.isPaused,
        paymentFailureCount: sub.paymentFailureCount ?? 0,
        lastPaymentFailureReason: sub.lastPaymentFailureReason ?? null,
        invoices: (sub.invoices ?? []).slice(0, 10).map((inv) => ({
          invoiceNumber: inv.invoiceNumber ?? null,
          total: inv.total ?? null,
          currencyCode: inv.currencyCode ?? null,
          periodStart: inv.periodStart ?? null,
          periodEnd: inv.periodEnd ?? null,
        })),
      },
    };
  }

  destroy(): void {
    // Stateless adapter
  }
}

export { MerchelloSubscriptionAiEntityAdapter as api };
export default MerchelloSubscriptionAiEntityAdapter;
