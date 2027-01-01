import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_CONFIRM_MODAL, UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi, type CountryDto } from "@api/merchello-api.js";
import type { SubdivisionInfo } from "@warehouses/types/warehouses.types.js";
import { merchelloTableStyles } from "@shared/styles/table.styles.js";
import { formatCalendarDay, formatCurrency, formatNumber } from "@shared/utils/formatting.js";
import { getCustomerDetailHref, getOrderDetailHref } from "@shared/utils/navigation.js";
import type { PageChangeEventDetail, PaginationState } from "@shared/types/pagination.types.js";
import { MerchelloSaveShortcutController } from "@shared/controllers/save-shortcut.controller.js";
import "@shared/components/pagination.element.js";
import "@shared/components/merchello-status-badge.element.js";
import {
  getActiveBackofficeLocale,
  localizeStatusLabel,
  localizeTerm,
  lookupLocalizedTerm,
} from "@localization/utils/localize.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { getCurrentUserPermissions } from "@permissions/services/permissions.store.js";
import { MERCHELLO_STORE_CHANGED_EVENT } from "@stores/services/active-store.store.js";
import { CancelRefusedError } from "@subscriptions/types/cancel-refused-error.js";
import { RenewalPriceChangeError } from "@subscriptions/types/renewal-price-change-error.js";
import {
  normalizeBillingInterval,
  normalizeSubscriptionStatus,
  type BillingInterval,
  type SubscriptionAddressDto,
  type SubscriptionRenewalPriceChangeDto,
  type SubscriptionDetailDto,
  type SubscriptionListItemDto,
  type SubscriptionMetricsDto,
  type SubscriptionStatus,
} from "@subscriptions/types/subscription.types.js";
import "@subscriptions/components/selling-plans-list.element.js";

interface SubscriptionSaveAnswer {
  data?: SubscriptionDetailDto;
  error?: Error;
}

export function formatSubscriptionCadence(interval: BillingInterval | number | string, count: number): string {
  const normalized = normalizeBillingInterval(interval).toLowerCase();
  if (count <= 1) {
    if (normalized === "daily") {
      return lookupLocalizedTerm("merchelloSubscriptions_cadenceDaily") ?? "Daily";
    }
    if (normalized === "weekly") {
      return lookupLocalizedTerm("merchelloSubscriptions_cadenceWeekly") ?? "Weekly";
    }
    if (normalized === "yearly") {
      return lookupLocalizedTerm("merchelloSubscriptions_cadenceYearly") ?? "Yearly";
    }
    return lookupLocalizedTerm("merchelloSubscriptions_cadenceMonthly") ?? "Monthly";
  }
  if (normalized === "daily") {
    return lookupLocalizedTerm("merchelloSubscriptions_cadenceEveryDays", count) ?? `Every ${count} days`;
  }
  if (normalized === "weekly") {
    return lookupLocalizedTerm("merchelloSubscriptions_cadenceEveryWeeks", count) ?? `Every ${count} weeks`;
  }
  if (normalized === "yearly") {
    return lookupLocalizedTerm("merchelloSubscriptions_cadenceEveryYears", count) ?? `Every ${count} years`;
  }
  return lookupLocalizedTerm("merchelloSubscriptions_cadenceEveryMonths", count) ?? `Every ${count} months`;
}

export function getSubscriptionStatusColor(
  status: SubscriptionStatus | number | string,
): "positive" | "warning" | "danger" | "default" {
  switch (normalizeSubscriptionStatus(status)) {
    case "Active":
      return "positive";
    case "Trialing":
    case "Paused":
      return "warning";
    case "PastDue":
    case "Cancelled":
    case "Unpaid":
      return "danger";
    default:
      return "default";
  }
}

function getSafeHttpsUrl(rawUrl: string | null | undefined): string | null {
  if (!rawUrl) return null;
  try {
    const parsed = new URL(rawUrl);
    return parsed.protocol === "https:" ? parsed.toString() : null;
  } catch {
    return null;
  }
}

@customElement("merchello-subscriptions-list")
export class MerchelloSubscriptionsListElement extends UmbElementMixin(LitElement) {
  @state() private _activeTab: "subscriptions" | "selling-plans" = "subscriptions";
  @state() private _loading = true;
  @state() private _errorMessage: string | null = null;
  @state() private _items: SubscriptionListItemDto[] = [];
  @state() private _selected: SubscriptionDetailDto | null = null;
  @state() private _editQuantity = "1";
  @state() private _cancelReason = "";
  @state() private _isEditingAddress = false;
  @state() private _editAddress: SubscriptionAddressDto = {};
  @state() private _countries: CountryDto[] = [];
  @state() private _regions: SubdivisionInfo[] = [];
  @state() private _metrics: SubscriptionMetricsDto | null = null;
  @state() private _search = "";
  @state() private _statusFilter = "all";
  @state() private _providerFilter = "all";
  @state() private _page = 1;
  @state() private _totalPages = 1;
  @state() private _totalItems = 0;
  @state() private _busyId: string | null = null;

  #notificationContext?: UmbNotificationContext;
  #modalManager?: UmbModalManagerContext;
  #permissions = new MerchelloPermissionsController(this);
  #loadRequestId = 0;
  #selectRequestId = 0;
  #regionsRequestId = 0;
  #searchDebounceTimer: ReturnType<typeof setTimeout> | null = null;
  private readonly _onStoreChanged = () => {
    this.#selectRequestId++;
    this.#regionsRequestId++;
    this._selected = null;
    this._isEditingAddress = false;
    this._regions = [];
    this._items = [];
    this._metrics = null;
    this._errorMessage = null;
    this._totalItems = 0;
    this._totalPages = 1;
    this._page = 1;
    if (this._canReadOrders) {
      void this._loadData();
    }
  };

  constructor() {
    super();
    new MerchelloSaveShortcutController(this, {
      onSave: () => {
        if (this._isEditingAddress) {
          return this._handleSaveShippingAddress();
        }
        if (this._isQuantityDirty()) {
          return this._handleUpdateQuantity();
        }
      },
      canSave: () =>
        this._canWrite &&
        this._busyId === null &&
        (this._isEditingAddress || this._isQuantityDirty()),
      isDirty: () => this._hasUnsavedChanges(),
    });
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (ctx) => {
      this.#notificationContext = ctx;
    });
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (ctx) => {
      this.#modalManager = ctx;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this._onStoreChanged);
    void this.#initialize();
  }

  async #initialize(): Promise<void> {
    await getCurrentUserPermissions();
    if (!this.isConnected) return;

    const params = new URLSearchParams(window.location.search);
    const tabParam = params.get("tab");
    const subscriptionIdParam = params.get("subscriptionId")?.trim() || null;

    if (tabParam === "selling-plans" && this._canReadCatalog) {
      this._activeTab = "selling-plans";
    } else if (!this._canReadOrders && this._canReadCatalog) {
      this._activeTab = "selling-plans";
    } else {
      this._activeTab = "subscriptions";
    }

    if (this._canReadOrders) {
      const tasks: Promise<unknown>[] = [this._loadData()];
      if (subscriptionIdParam && this._activeTab === "subscriptions") {
        tasks.push(this._selectSubscription(subscriptionIdParam));
      }
      void Promise.all(tasks);
    } else {
      this._loading = false;
    }
    void this._loadCountries();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, this._onStoreChanged);
    if (this.#searchDebounceTimer !== null) {
      clearTimeout(this.#searchDebounceTimer);
      this.#searchDebounceTimer = null;
    }
  }

  private get _canReadOrders(): boolean {
    return this.#permissions.has(MERCHELLO_PERMISSIONS.ordersRead);
  }

  private get _canReadCatalog(): boolean {
    return this.#permissions.has(MERCHELLO_PERMISSIONS.catalogRead);
  }

  private get _canWrite(): boolean {
    return this.#permissions.has(MERCHELLO_PERMISSIONS.ordersWrite);
  }

  private get _canReadCustomers(): boolean {
    return this.#permissions.has(MERCHELLO_PERMISSIONS.customersRead);
  }

  private _isQuantityDirty(): boolean {
    if (!this._selected) return false;
    const statusName = normalizeSubscriptionStatus(this._selected.status);
    if (statusName === "Cancelled" || statusName === "Ended") return false;
    return this._editQuantity.trim() !== String(this._selected.quantity);
  }

  private _hasUnsavedChanges(): boolean {
    if (!this._selected) return false;
    return this._isEditingAddress || this._isQuantityDirty();
  }

  private _isInteractiveElement(event: Event): boolean {
    const interactiveTags = new Set(["A", "BUTTON", "UUI-BUTTON", "INPUT", "UUI-CHECKBOX", "SELECT", "UUI-SELECT"]);
    return event
      .composedPath()
      .some((node) => node instanceof HTMLElement && interactiveTags.has(node.tagName));
  }

  private _getSubscriptionBadgeCssClass(status: SubscriptionStatus | number | string): string {
    return getSubscriptionStatusColor(status);
  }

  private async _loadCountries(): Promise<void> {
    const { data } = await MerchelloApi.getCountries();
    if (this.isConnected && data) {
      this._countries = data;
    }
  }

  private async _loadRegionsForCountry(countryCode: string | null | undefined): Promise<void> {
    const code = (countryCode ?? "").trim().toUpperCase();
    const requestId = ++this.#regionsRequestId;
    if (!code) {
      this._regions = [];
      return;
    }
    const { data } = await MerchelloApi.getLocalityRegions(code);
    if (!this.isConnected || requestId !== this.#regionsRequestId) return;
    this._regions = data ?? [];
  }

  private async _loadData(): Promise<void> {
    const requestId = ++this.#loadRequestId;
    this._loading = true;
    this._errorMessage = null;
    try {
      const [pageRes, metricsRes] = await Promise.all([
        MerchelloApi.getSubscriptions({
          page: this._page,
          pageSize: 25,
          search: this._search.trim() || undefined,
          status: this._statusFilter !== "all" ? Number(this._statusFilter) : undefined,
          providerAlias: this._providerFilter !== "all" ? this._providerFilter : undefined,
        }),
        MerchelloApi.getSubscriptionMetrics(),
      ]);

      if (!this.isConnected || requestId !== this.#loadRequestId) return;
      if (pageRes.error) {
        this._errorMessage = pageRes.error.message;
        this._items = [];
        this._totalPages = 1;
        this._totalItems = 0;
      } else if (pageRes.data) {
        this._items = pageRes.data.items;
        this._totalPages = Math.max(1, pageRes.data.totalPages);
        this._totalItems = pageRes.data.totalItems;
      }
      if (metricsRes.data) {
        this._metrics = metricsRes.data;
      }
    } finally {
      if (this.isConnected && requestId === this.#loadRequestId) {
        this._loading = false;
      }
    }
  }

  private _localizeSubscriptionStatus(
    status: SubscriptionStatus | number | string,
    statusLabel?: string,
  ): string {
    const statusName = normalizeSubscriptionStatus(status);
    if (statusName === "Ended" || (statusLabel ?? "").trim().toLowerCase() === "ended") {
      return localizeTerm(this, "merchelloSubscriptions_statusEnded", "Ended");
    }
    if (statusName === "PastDue") {
      return localizeTerm(this, "merchelloStatus_pastDue", "Past Due");
    }
    return localizeStatusLabel(this, statusLabel || statusName);
  }

  private async _selectSubscription(id: string): Promise<void> {
    const requestId = ++this.#selectRequestId;
    this._busyId = id;
    try {
      const { data, error } = await MerchelloApi.getSubscription(id);
      if (!this.isConnected || requestId !== this.#selectRequestId) return;
      if (error || !data) {
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloStatus_error", "Error"),
            message:
              error?.message ??
              localizeTerm(this, "merchelloSubscriptions_unableToLoadDetails", "Unable to load subscription details."),
          },
        });
        return;
      }
      this._selected = data;
      this._editQuantity = String(data.quantity);
      this._cancelReason = "";
      this._isEditingAddress = false;
      this._editAddress = { ...(data.shippingAddress ?? {}) };
    } finally {
      if (this.isConnected && requestId === this.#selectRequestId) {
        this._busyId = null;
      }
    }
  }

  private async _handleUpdateQuantity(): Promise<void> {
    if (this._busyId !== null || !this._selected || !this._canWrite) return;
    const qty = Number.parseInt(this._editQuantity, 10);
    if (!Number.isFinite(qty) || qty < 1) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloSubscriptions_invalidQuantity", "Invalid quantity"),
          message: localizeTerm(this, "merchelloSubscriptions_quantityMinimum", "Quantity must be at least 1."),
        },
      });
      return;
    }
    const { id, quantity, renewalTotal } = this._selected;
    this._busyId = id;
    try {
      // Sending the total of today makes the server answer with the total of a higher quantity, and change nothing yet.
      const { data, error } = await this._saveWithConfirmedRenewalTotal(
        (confirmedTotal) => MerchelloApi.updateSubscriptionQuantity(id, qty, confirmedTotal),
        ({ formattedCurrentRenewalTotal, formattedNewRenewalTotal }) =>
          localizeTerm(
            this,
            "merchelloSubscriptions_renewalQuantityPriceChangeConfirm",
            "This quantity raises each renewal from %0% to %1%. Make sure that the customer agrees. Nothing has been changed yet.",
            formattedCurrentRenewalTotal,
            formattedNewRenewalTotal,
          ),
        qty > quantity ? (renewalTotal ?? 0) : undefined,
      );
      if (!this.isConnected || error instanceof RenewalPriceChangeError) return;
      if (error || !data) {
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloSubscriptions_updateFailed", "Update failed"),
            message:
              error?.message ??
              localizeTerm(this, "merchelloSubscriptions_unableToUpdateQuantity", "Unable to update seat quantity."),
          },
        });
        return;
      }
      this._selected = data;
      this._editQuantity = String(data.quantity);
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloSubscriptions_quantityUpdated", "Quantity updated"),
          message:
            data.quantity === 1
              ? localizeTerm(this, "merchelloSubscriptions_quantityUpdatedSingular", "Subscription updated to %0% seat.", data.quantity)
              : localizeTerm(this, "merchelloSubscriptions_quantityUpdatedPlural", "Subscription updated to %0% seats.", data.quantity),
        },
      });
      await this._loadData();
    } finally {
      this._busyId = null;
    }
  }

  private async _handlePause(id: string): Promise<void> {
    if (this._busyId !== null || !this._canWrite) return;
    this._busyId = id;
    try {
      const res = await MerchelloApi.pauseSubscription(id);
      if (res.error) {
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloSubscriptions_pauseFailed", "Pause failed"),
            message: res.error.message,
          },
        });
        return;
      }
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloSubscriptions_pausedHeadline", "Subscription paused"),
          message: localizeTerm(this, "merchelloSubscriptions_pausedMessage", "Billing collection has been paused."),
        },
      });
      if (this._selected?.id === id && res.data) {
        this._selected = res.data;
      }
      await this._loadData();
    } finally {
      this._busyId = null;
    }
  }

  private async _handleResume(id: string): Promise<void> {
    if (this._busyId !== null || !this._canWrite) return;
    this._busyId = id;
    try {
      const res = await MerchelloApi.resumeSubscription(id);
      if (res.error) {
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloSubscriptions_resumeFailed", "Resume failed"),
            message: res.error.message,
          },
        });
        return;
      }
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloSubscriptions_resumedHeadline", "Subscription resumed"),
          message: localizeTerm(this, "merchelloSubscriptions_resumedMessage", "Billing collection has resumed."),
        },
      });
      if (this._selected?.id === id && res.data) {
        this._selected = res.data;
      }
      await this._loadData();
    } finally {
      this._busyId = null;
    }
  }

  private async _handleSync(id: string): Promise<void> {
    if (this._busyId !== null || !this._canWrite) return;
    this._busyId = id;
    try {
      const res = await MerchelloApi.syncSubscription(id);
      if (!this.isConnected) return;
      if (res.error || !res.data) {
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloSubscriptions_syncFailed", "Sync failed"),
            message:
              res.error?.message ??
              localizeTerm(this, "merchelloSubscriptions_syncFailedMessage", "Unable to synchronize subscription from payment provider."),
          },
        });
        return;
      }
      this._selected = res.data;
      this._editQuantity = String(res.data.quantity);
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloSubscriptions_syncedHeadline", "Subscription synced"),
          message: localizeTerm(this, "merchelloSubscriptions_syncedMessage", "Latest status retrieved from payment provider."),
        },
      });
      await this._loadData();
    } finally {
      this._busyId = null;
    }
  }

  private async _handleSkipNext(sub: SubscriptionDetailDto): Promise<void> {
    if (this._busyId !== null || !this._canWrite) return;
    if (!this.#modalManager) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloStatus_error", "Error"),
          message: localizeTerm(
            this,
            "merchelloSubscriptions_modalUnavailable",
            "Modal manager is unavailable. Please refresh and try again.",
          ),
        },
      });
      return;
    }

    const modal = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(this, "merchelloSubscriptions_skipNextHeadline", "Skip Next Delivery"),
        content: localizeTerm(
          this,
          "merchelloSubscriptions_skipNextConfirm",
          'Skip the next scheduled delivery for "%0%" (%1%) and push the billing date forward by one cycle?',
          sub.planName,
          sub.customerEmail,
        ),
        confirmLabel: localizeTerm(this, "merchelloSubscriptions_skipNext", "Skip Next Delivery"),
        color: "warning",
      },
    });
    try {
      await modal.onSubmit();
    } catch {
      return;
    }

    if (this._busyId !== null || !this.isConnected) return;
    this._busyId = sub.id;
    try {
      const { data, error } = await MerchelloApi.skipSubscriptionNextDelivery(sub.id);
      if (!this.isConnected) return;
      if (error || !data) {
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloSubscriptions_skipFailedHeadline", "Skip failed"),
            message:
              error?.message ??
              localizeTerm(this, "merchelloSubscriptions_unableToSkip", "Unable to skip next delivery."),
          },
        });
        return;
      }
      this._selected = data;
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloSubscriptions_skippedHeadline", "Next delivery skipped"),
          message: localizeTerm(this, "merchelloSubscriptions_skippedMessage", "The next billing date has been advanced by one cycle."),
        },
      });
      await this._loadData();
    } finally {
      this._busyId = null;
    }
  }

  private async _handleSaveShippingAddress(): Promise<void> {
    if (this._busyId !== null || !this._selected || !this._canWrite) return;
    const id = this._selected.id;
    const address = this._editAddress;
    this._busyId = id;
    try {
      const { data, error } = await this._saveWithConfirmedRenewalTotal(
        (confirmedTotal) => MerchelloApi.updateSubscriptionShippingAddress(id, address, confirmedTotal),
        ({ formattedCurrentRenewalTotal, formattedNewRenewalTotal }) =>
          localizeTerm(
            this,
            "merchelloSubscriptions_renewalPriceChangeConfirm",
            "Delivery to this address raises each renewal from %0% to %1%. Make sure that the customer agrees. Nothing has been changed yet.",
            formattedCurrentRenewalTotal,
            formattedNewRenewalTotal,
          ),
      );
      if (!this.isConnected || error instanceof RenewalPriceChangeError) return;
      if (error || !data) {
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloSubscriptions_updateFailed", "Update failed"),
            message:
              error?.message ??
              localizeTerm(this, "merchelloSubscriptions_unableToUpdateAddress", "Unable to update shipping address."),
          },
        });
        return;
      }
      this._selected = data;
      this._editAddress = { ...(data.shippingAddress ?? {}) };
      this._isEditingAddress = false;
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloSubscriptions_addressUpdatedHeadline", "Shipping address updated"),
          message: localizeTerm(this, "merchelloSubscriptions_addressUpdatedMessage", "Future renewals will ship to the updated address."),
        },
      });
      await this._loadData();
    } finally {
      this._busyId = null;
    }
  }

  /** Saves, and asks staff about the new renewal total when the server does. The answer keeps that question when staff decline. */
  private async _saveWithConfirmedRenewalTotal(
    save: (confirmedTotal?: number) => Promise<SubscriptionSaveAnswer>,
    describe: (priceChange: SubscriptionRenewalPriceChangeDto) => string,
    knownTotal?: number,
  ): Promise<SubscriptionSaveAnswer> {
    let answer = await save(knownTotal);
    // The price can change again while staff read the question, so they confirm every new total.
    while (answer.error instanceof RenewalPriceChangeError) {
      const { priceChange } = answer.error;
      if (!this.isConnected || !(await this._confirmRenewalPriceChange(priceChange, describe(priceChange)))) break;
      answer = await save(priceChange.newRenewalTotal);
    }
    return answer;
  }

  private async _confirmRenewalPriceChange(priceChange: SubscriptionRenewalPriceChangeDto, content: string): Promise<boolean> {
    if (!this.#modalManager) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloSubscriptions_updateFailed", "Update failed"),
          message: priceChange.error,
        },
      });
      return false;
    }

    const modal = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(this, "merchelloSubscriptions_renewalPriceChangeHeadline", "Renewals will cost more"),
        content,
        confirmLabel: localizeTerm(
          this,
          "merchelloSubscriptions_renewalPriceChangeSave",
          "Save and charge %0% per renewal",
          priceChange.formattedNewRenewalTotal,
        ),
        color: "warning",
      },
    });
    try {
      await modal.onSubmit();
      return true;
    } catch {
      return false;
    }
  }

  /** Only staff know whether the subscription was stopped at a provider that does not answer or is not installed. */
  private async _confirmStoppedAtProvider(refusal: string): Promise<boolean> {
    const modal = this.#modalManager?.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(this, "merchelloSubscriptions_cancelRefusedHeadline", "The payment provider did not cancel it"),
        content: localizeTerm(
          this,
          "merchelloSubscriptions_cancelRefusedConfirm",
          "%0% If you have stopped this subscription at the payment provider yourself, you can cancel it in the shop now. If you have not, the provider goes on charging the customer.",
          refusal,
        ),
        confirmLabel: localizeTerm(this, "merchelloSubscriptions_cancelInShop", "I stopped it there: cancel in the shop"),
        color: "danger",
      },
    });
    if (!modal) return false;
    try {
      await modal.onSubmit();
      return true;
    } catch {
      return false;
    }
  }

  private async _handleCancel(sub: SubscriptionListItemDto, atPeriodEnd: boolean, reason?: string): Promise<void> {
    if (this._busyId !== null || !this._canWrite) return;
    if (!this.#modalManager) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloStatus_error", "Error"),
          message: localizeTerm(
            this,
            "merchelloSubscriptions_modalUnavailable",
            "Modal manager is unavailable. Please refresh and try again.",
          ),
        },
      });
      return;
    }

    const modal = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: atPeriodEnd
          ? localizeTerm(this, "merchelloSubscriptions_cancelAtPeriodEndHeadline", "Cancel Subscription at Period End")
          : localizeTerm(this, "merchelloSubscriptions_cancelImmediatelyHeadline", "Cancel Subscription Immediately"),
        content: atPeriodEnd
          ? localizeTerm(
              this,
              "merchelloSubscriptions_cancelAtPeriodEndConfirm",
              'Schedule "%0%" for %1% to cancel at the end of the current billing period?',
              sub.planName,
              sub.customerEmail
            )
          : localizeTerm(
              this,
              "merchelloSubscriptions_cancelImmediatelyConfirm",
              'Immediately cancel "%0%" for %1%? Recurring billing will stop immediately.',
              sub.planName,
              sub.customerEmail
            ),
        confirmLabel: atPeriodEnd
          ? localizeTerm(this, "merchelloSubscriptions_scheduleCancellation", "Schedule Cancellation")
          : localizeTerm(this, "merchelloSubscriptions_cancelImmediately", "Cancel Immediately"),
        color: "danger",
      },
    });
    try {
      await modal.onSubmit();
    } catch {
      return;
    }

    if (this._busyId !== null || !this.isConnected) return;
    this._busyId = sub.id;
    try {
      const trimmedReason = reason?.trim() || null;
      let isAtPeriodEnd = atPeriodEnd;
      let res = await MerchelloApi.cancelSubscription(sub.id, { cancelAtPeriodEnd: atPeriodEnd, reason: trimmedReason });
      if (res.error instanceof CancelRefusedError) {
        if (!(await this._confirmStoppedAtProvider(res.error.message))) return;
        isAtPeriodEnd = false;
        res = await MerchelloApi.cancelStoppedSubscription(sub.id, trimmedReason);
      }
      if (res.error) {
        this.#notificationContext?.peek("danger", {
          data: {
            headline: localizeTerm(this, "merchelloSubscriptions_cancelFailed", "Cancel failed"),
            message: res.error.message,
          },
        });
        return;
      }
      this.#notificationContext?.peek("positive", {
        data: {
          headline: isAtPeriodEnd
            ? localizeTerm(this, "merchelloSubscriptions_scheduledCancellationHeadline", "Scheduled cancellation at period end")
            : localizeTerm(this, "merchelloSubscriptions_cancelledHeadline", "Subscription cancelled"),
          message: isAtPeriodEnd
            ? localizeTerm(
                this,
                "merchelloSubscriptions_scheduledCancellationMessage",
                "The subscription will cancel at the end of the current period."
              )
            : localizeTerm(
                this,
                "merchelloSubscriptions_cancelledImmediatelyMessage",
                "The subscription has been cancelled immediately."
              ),
        },
      });
      if (this._selected?.id === sub.id && res.data) {
        this._selected = res.data;
      }
      await this._loadData();
    } finally {
      this._busyId = null;
    }
  }

  override render() {
    const refreshLabel = localizeTerm(this, "merchelloCommon_refresh", "Refresh");
    const detailsLabel = localizeTerm(this, "merchelloSubscriptions_details", "Details");
    const pauseLabel = localizeTerm(this, "merchelloCommon_pause", "Pause");
    const resumeLabel = localizeTerm(this, "merchelloCommon_resume", "Resume");
    const cancelLabel = localizeTerm(this, "merchelloCommon_cancel", "Cancel");

    const paginationState: PaginationState = {
      page: this._page,
      pageSize: 25,
      totalItems: this._totalItems,
      totalPages: this._totalPages,
    };

    const canReadOrders = this._canReadOrders;
    const canReadCatalog = this._canReadCatalog;
    const effectiveTab: "subscriptions" | "selling-plans" =
      this._activeTab === "selling-plans" && canReadCatalog
        ? "selling-plans"
        : canReadOrders
          ? "subscriptions"
          : "selling-plans";

    return html`
      <umb-body-layout header-transparent>
        <div class="container">
          ${canReadOrders && canReadCatalog
            ? html`
                <uui-tab-group class="sub-tabs">
                  <uui-tab
                    label=${localizeTerm(this, "merchelloSubscriptions_tabSubscriptions", "Subscriptions")}
                    ?active=${effectiveTab === "subscriptions"}
                    @click=${() => {
                      this._activeTab = "subscriptions";
                      if (this._items.length === 0 && !this._loading) {
                        void this._loadData();
                      }
                    }}
                  >
                    ${localizeTerm(this, "merchelloSubscriptions_tabSubscriptions", "Subscriptions")}
                  </uui-tab>
                  <uui-tab
                    label=${localizeTerm(this, "merchelloSubscriptions_tabSellingPlans", "Selling Plans")}
                    ?active=${effectiveTab === "selling-plans"}
                    @click=${() => {
                      this._activeTab = "selling-plans";
                    }}
                  >
                    ${localizeTerm(this, "merchelloSubscriptions_tabSellingPlans", "Selling Plans")}
                  </uui-tab>
                </uui-tab-group>
              `
            : nothing}

          ${effectiveTab === "selling-plans"
            ? html`<merchello-selling-plans-list></merchello-selling-plans-list>`
            : html`
          ${this._metrics ? this._renderMetrics(this._metrics) : nothing}

          <div class="layout ${this._selected ? "has-detail" : ""}">
            <uui-box headline=${localizeTerm(this, "merchelloSubscriptions_listHeadline", "Recurring Subscriptions (%0%)", this._totalItems)}>
              <div class="toolbar">
                <uui-input
                  type="search"
                  label=${localizeTerm(this, "merchelloSubscriptions_searchLabel", "Search subscriptions")}
                  placeholder=${localizeTerm(this, "merchelloSubscriptions_searchPlaceholder", "Search customer email, plan, or provider ID...")}
                  .value=${this._search}
                  @input=${(e: Event) => {
                    this._search = (e.target as HTMLInputElement).value;
                    if (this.#searchDebounceTimer !== null) {
                      clearTimeout(this.#searchDebounceTimer);
                    }
                    this.#searchDebounceTimer = setTimeout(() => {
                      this.#searchDebounceTimer = null;
                      this._page = 1;
                      void this._loadData();
                    }, 250);
                  }}
                  @keydown=${(e: KeyboardEvent) => {
                    if (e.key === "Enter") {
                      if (this.#searchDebounceTimer !== null) {
                        clearTimeout(this.#searchDebounceTimer);
                        this.#searchDebounceTimer = null;
                      }
                      this._page = 1;
                      void this._loadData();
                    }
                  }}
                >
                  <uui-icon name="icon-search" slot="prepend"></uui-icon>
                </uui-input>

                <uui-select
                  class="filter-select"
                  label=${localizeTerm(this, "merchelloSubscriptions_filterByStatus", "Filter by status")}
                  .value=${this._statusFilter}
                  .options=${[
                    { name: localizeTerm(this, "merchelloSubscriptions_allStatuses", "All statuses"), value: "all", selected: this._statusFilter === "all" },
                    { name: localizeTerm(this, "merchelloStatus_active", "Active"), value: "20", selected: this._statusFilter === "20" },
                    { name: localizeTerm(this, "merchelloStatus_trialing", "Trialing"), value: "10", selected: this._statusFilter === "10" },
                    { name: localizeTerm(this, "merchelloStatus_pastDue", "Past Due"), value: "30", selected: this._statusFilter === "30" },
                    { name: localizeTerm(this, "merchelloStatus_paused", "Paused"), value: "40", selected: this._statusFilter === "40" },
                    { name: localizeTerm(this, "merchelloStatus_cancelled", "Cancelled"), value: "50", selected: this._statusFilter === "50" },
                    { name: localizeTerm(this, "merchelloSubscriptions_statusEnded", "Ended"), value: "60", selected: this._statusFilter === "60" },
                    { name: localizeTerm(this, "merchelloStatus_unpaid", "Unpaid"), value: "70", selected: this._statusFilter === "70" },
                  ]}
                  @change=${(e: Event) => {
                    this._statusFilter = (e.target as HTMLSelectElement).value || "all";
                    this._page = 1;
                    void this._loadData();
                  }}
                ></uui-select>

                <uui-select
                  class="filter-select"
                  label=${localizeTerm(this, "merchelloSubscriptions_filterByProvider", "Filter by provider")}
                  .value=${this._providerFilter}
                  .options=${[
                    { name: localizeTerm(this, "merchelloSubscriptions_allProviders", "All providers"), value: "all", selected: this._providerFilter === "all" },
                    { name: "Stripe", value: "stripe", selected: this._providerFilter === "stripe" },
                    { name: "PayPal", value: "paypal", selected: this._providerFilter === "paypal" },
                    { name: "Braintree", value: "braintree", selected: this._providerFilter === "braintree" },
                    { name: localizeTerm(this, "merchelloSubscriptions_providerManual", "Manual"), value: "manual", selected: this._providerFilter === "manual" },
                  ]}
                  @change=${(e: Event) => {
                    this._providerFilter = (e.target as HTMLSelectElement).value || "all";
                    this._page = 1;
                    void this._loadData();
                  }}
                ></uui-select>

                <uui-button
                  look="secondary"
                  label=${refreshLabel}
                  @click=${() => void this._loadData()}
                >
                  ${refreshLabel}
                </uui-button>
              </div>

              ${this._errorMessage
                ? html`
                    <div class="error-banner" role="alert">
                      <div class="error-content">
                        <uui-icon name="icon-alert"></uui-icon>
                        <span>${this._errorMessage}</span>
                      </div>
                      <uui-button
                        compact
                        look="secondary"
                        label=${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                        @click=${() => void this._loadData()}
                      >
                        ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                      </uui-button>
                    </div>
                  `
                : nothing}

              ${this._loading
                ? html`<div class="loader"><uui-loader></uui-loader></div>`
                : this._errorMessage
                  ? nothing
                  : this._items.length === 0
                    ? html`<p class="empty">${localizeTerm(this, "merchelloSubscriptions_emptyFiltered", "No subscriptions match the current filters.")}</p>`
                    : html`
                      <div class="table-container">
                        <uui-table>
                          <uui-table-head>
                            <uui-table-head-cell>${localizeTerm(this, "merchelloSubscriptions_colPlan", "Plan")}</uui-table-head-cell>
                            <uui-table-head-cell>${localizeTerm(this, "merchelloSubscriptions_colCustomer", "Customer")}</uui-table-head-cell>
                            <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_status", "Status")}</uui-table-head-cell>
                            <uui-table-head-cell class="shown-in-detail">${localizeTerm(this, "merchelloSubscriptions_colCadence", "Cadence")}</uui-table-head-cell>
                            <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloCommon_amount", "Amount")}</uui-table-head-cell>
                            <uui-table-head-cell class="shown-in-detail">${localizeTerm(this, "merchelloSubscriptions_colGateway", "Gateway")}</uui-table-head-cell>
                            <uui-table-head-cell>${localizeTerm(this, "merchelloSubscriptions_colNextBilling", "Next Billing")}</uui-table-head-cell>
                            <uui-table-head-cell class="actions-col shown-in-detail">${localizeTerm(this, "merchelloCommon_actions", "Actions")}</uui-table-head-cell>
                          </uui-table-head>
                          ${this._items.map((sub) => {
                            const statusName = normalizeSubscriptionStatus(sub.status);
                            const isSelected = this._selected?.id === sub.id;
                            const supportsPause = sub.capabilities?.supportsPause ?? true;
                            const supportsCancelAtPeriodEnd = sub.capabilities?.supportsCancelAtPeriodEnd ?? true;
                            const canPause = (statusName === "Active" || statusName === "Trialing") && supportsPause;
                            const canResume =
                              statusName === "Paused" ||
                              ((statusName === "Active" || statusName === "Trialing") && sub.cancelAtPeriodEnd);
                            const canCancel =
                              statusName !== "Cancelled" &&
                              statusName !== "Ended" &&
                              !(supportsCancelAtPeriodEnd && sub.cancelAtPeriodEnd);
                            return html`
                              <uui-table-row
                                class="clickable ${isSelected ? "selected-row" : ""}"
                                tabindex="0"
                                role="button"
                                aria-label=${localizeTerm(this, "merchelloSubscriptions_selectRowLabel", "View details for %0%", sub.planName)}
                                @click=${(e: Event) => {
                                  if (this._isInteractiveElement(e)) return;
                                  void this._selectSubscription(sub.id);
                                }}
                                @keydown=${(e: KeyboardEvent) => {
                                  if (this._isInteractiveElement(e)) return;
                                  if (e.key === "Enter" || e.key === " ") {
                                    e.preventDefault();
                                    void this._selectSubscription(sub.id);
                                  }
                                }}
                              >
                                <uui-table-cell>
                                  <strong>${sub.planName}</strong>
                                  <div class="subtext">
                                    ${localizeTerm(this, "merchelloSubscriptions_qtyCount", "Qty %0%", sub.quantity)}
                                    ${sub.isDigitalProduct ? ` • ${localizeTerm(this, "merchelloSubscriptions_digitalBadge", "Digital")}` : ""}
                                  </div>
                                </uui-table-cell>
                                <uui-table-cell>
                                  <div>${sub.customerName || sub.customerEmail}</div>
                                  <div class="subtext">${sub.customerEmail}</div>
                                </uui-table-cell>
                                <uui-table-cell class="nowrap-col">
                                  <merchello-status-badge
                                    .cssClass=${this._getSubscriptionBadgeCssClass(sub.status)}
                                    .label=${this._localizeSubscriptionStatus(sub.status, sub.statusLabel)}
                                  ></merchello-status-badge>
                                  ${sub.cancelAtPeriodEnd
                                    ? html`<div class="subtext">${localizeTerm(this, "merchelloSubscriptions_cancelsAtPeriodEnd", "Cancels at period end")}</div>`
                                    : nothing}
                                  ${(sub.paymentFailureCount ?? 0) > 0
                                    ? html`<div class="subtext warn-text">${localizeTerm(this, "merchelloSubscriptions_failedAttempts", "%0% failed attempt(s)", sub.paymentFailureCount!)}</div>`
                                    : nothing}
                                </uui-table-cell>
                                <uui-table-cell class="nowrap-col shown-in-detail">
                                  ${formatSubscriptionCadence(sub.billingInterval, sub.billingIntervalCount)}
                                </uui-table-cell>
                                <uui-table-cell class="numeric-col">
                                  ${formatCurrency(sub.renewalTotal ?? sub.amount, sub.currencyCode)}
                                </uui-table-cell>
                                <uui-table-cell class="nowrap-col shown-in-detail">${sub.paymentProviderAlias}</uui-table-cell>
                                <uui-table-cell class="nowrap-col">
                                  ${sub.nextBillingDate
                                    ? formatCalendarDay(sub.nextBillingDate)
                                    : "—"}
                                </uui-table-cell>
                                <uui-table-cell class="actions-col shown-in-detail" @click=${(e: Event) => e.stopPropagation()}>
                                  <div class="actions-cell">
                                    <uui-button
                                      compact
                                      look="secondary"
                                      label=${detailsLabel}
                                      @click=${() => void this._selectSubscription(sub.id)}
                                    >
                                      ${detailsLabel}
                                    </uui-button>
                                    ${this._canWrite && canPause
                                      ? html`
                                          <uui-button
                                            compact
                                            look="secondary"
                                            label=${pauseLabel}
                                            ?disabled=${this._busyId === sub.id}
                                            @click=${() => void this._handlePause(sub.id)}
                                          >
                                            ${pauseLabel}
                                          </uui-button>
                                        `
                                      : nothing}
                                    ${this._canWrite && canResume
                                      ? html`
                                          <uui-button
                                            compact
                                            look="primary"
                                            label=${resumeLabel}
                                            ?disabled=${this._busyId === sub.id}
                                            @click=${() => void this._handleResume(sub.id)}
                                          >
                                            ${resumeLabel}
                                          </uui-button>
                                        `
                                      : nothing}
                                    ${this._canWrite && canCancel
                                      ? html`
                                          <uui-button
                                            compact
                                            look="outline"
                                            color="danger"
                                            label=${cancelLabel}
                                            ?disabled=${this._busyId === sub.id}
                                            @click=${() => void this._handleCancel(sub, supportsCancelAtPeriodEnd)}
                                          >
                                            ${cancelLabel}
                                          </uui-button>
                                        `
                                      : nothing}
                                  </div>
                                </uui-table-cell>
                              </uui-table-row>
                            `;
                          })}
                        </uui-table>
                      </div>
                    `}

              ${this._totalPages > 1 && !this._errorMessage
                ? html`
                    <merchello-pagination
                      .state=${paginationState}
                      .disabled=${this._loading}
                      @page-change=${(e: CustomEvent<PageChangeEventDetail>) => {
                        this._page = e.detail.page;
                        void this._loadData();
                      }}
                    ></merchello-pagination>
                  `
                : nothing}
            </uui-box>

            ${this._selected ? this._renderDetailPanel(this._selected) : nothing}
          </div>
          `}
        </div>
      </umb-body-layout>
    `;
  }

  private _renderDetailPanel(sub: SubscriptionDetailDto) {
    const statusName = normalizeSubscriptionStatus(sub.status);
    const isActionable = statusName !== "Cancelled" && statusName !== "Ended";
    const supportsPause = sub.capabilities?.supportsPause ?? true;
    const supportsQuantityChange = sub.capabilities?.supportsQuantityChange ?? true;
    const supportsCancelAtPeriodEnd = sub.capabilities?.supportsCancelAtPeriodEnd ?? true;
    const supportsSkip = sub.capabilities?.supportsSkipNextBilling ?? false;
    const canPause = (statusName === "Active" || statusName === "Trialing") && supportsPause;
    const canSkip =
      (statusName === "Active" || statusName === "Trialing") &&
      !sub.isPaused &&
      !sub.cancelAtPeriodEnd &&
      supportsSkip;
    const canResume =
      statusName === "Paused" ||
      ((statusName === "Active" || statusName === "Trialing") && sub.cancelAtPeriodEnd);
    const safeApprovalUrl = getSafeHttpsUrl(sub.approvalRedirectUrl);
    const locale = getActiveBackofficeLocale(this);
    const pauseLabel = localizeTerm(this, "merchelloCommon_pause", "Pause");
    const resumeLabel = localizeTerm(this, "merchelloCommon_resume", "Resume");
    const syncLabel = localizeTerm(this, "merchelloSubscriptions_syncFromProvider", "Sync");
    const cancelAtPeriodEndLabel = localizeTerm(this, "merchelloSubscriptions_cancelAtPeriodEnd", "Cancel at Period End");
    const cancelImmediatelyLabel = localizeTerm(this, "merchelloSubscriptions_cancelImmediately", "Cancel Immediately");

    return html`
      <uui-box headline=${localizeTerm(this, "merchelloSubscriptions_detailHeadline", "Subscription — %0%", sub.planName)}>
        <div slot="header-actions" class="header-actions-group">
          ${this._canWrite
            ? html`
                <uui-button
                  compact
                  look="secondary"
                  label=${syncLabel}
                  ?disabled=${this._busyId === sub.id}
                  @click=${() => void this._handleSync(sub.id)}
                >
                  ${syncLabel}
                </uui-button>
              `
            : nothing}
          <uui-button
            compact
            look="outline"
            label=${localizeTerm(this, "merchelloCommon_close", "Close")}
            @click=${() => {
              this._selected = null;
            }}
          >
            ${localizeTerm(this, "merchelloCommon_close", "Close")}
          </uui-button>
        </div>

        ${(sub.paymentFailureCount ?? 0) > 0
          ? html`
              <div class="dunning-alert" role="alert">
                <strong>${localizeTerm(this, "merchelloSubscriptions_dunningAlertTitle", "Payment failure alert")}</strong>
                <div>
                  ${localizeTerm(this, "merchelloSubscriptions_failedAttempts", "%0% failed attempt(s)", sub.paymentFailureCount!)}
                  ${sub.lastPaymentFailedAtUtc
                    ? ` • ${new Date(sub.lastPaymentFailedAtUtc).toLocaleDateString(locale)}`
                    : ""}
                </div>
                ${sub.lastPaymentFailureReason
                  ? html`<div class="subtext">${sub.lastPaymentFailureReason}</div>`
                  : nothing}
              </div>
            `
          : nothing}

        ${safeApprovalUrl
          ? html`
              <div class="approval-alert">
                <div>
                  <strong>${localizeTerm(this, "merchelloSubscriptions_pendingApprovalTitle", "Awaiting buyer approval")}</strong>
                  <div class="subtext">
                    ${localizeTerm(this, "merchelloSubscriptions_pendingApprovalDesc", "Share or open the provider approval link to activate recurring billing.")}
                  </div>
                </div>
                <a class="approval-link" href=${safeApprovalUrl} target="_blank" rel="noopener noreferrer">
                  ${localizeTerm(this, "merchelloSubscriptions_openApprovalLink", "Open approval link")}
                </a>
              </div>
            `
          : nothing}

        <div class="detail-meta">
          <div>
            <strong>${localizeTerm(this, "merchelloSubscriptions_colCustomer", "Customer")}:</strong>
            ${this._canReadCustomers && sub.customerId
              ? html`<a class="invoice-link" href=${getCustomerDetailHref(sub.customerId)}>${sub.customerName || sub.customerEmail}</a>`
              : html`${sub.customerName || sub.customerEmail}`}
            ${sub.customerEmail ? html` (${sub.customerEmail})` : nothing}
          </div>
          ${sub.productName || sub.productSku
            ? html`
                <div>
                  <strong>${localizeTerm(this, "merchelloSubscriptions_productLabel", "Product")}:</strong>
                  ${sub.productName || sub.planName}${sub.productSku ? html` (<code>${sub.productSku}</code>)` : nothing}
                  ${sub.isDigitalProduct ? html` <uui-tag look="secondary">${localizeTerm(this, "merchelloSubscriptions_digitalBadge", "Digital")}</uui-tag>` : nothing}
                </div>
              `
            : nothing}
          <div>
            <strong>${localizeTerm(this, "merchelloCommon_status", "Status")}:</strong>
            <merchello-status-badge
              .cssClass=${this._getSubscriptionBadgeCssClass(sub.status)}
              .label=${this._localizeSubscriptionStatus(sub.status, sub.statusLabel)}
            ></merchello-status-badge>
          </div>
          <div><strong>${localizeTerm(this, "merchelloSubscriptions_colCadence", "Cadence")}:</strong> ${formatSubscriptionCadence(sub.billingInterval, sub.billingIntervalCount)}</div>
          ${sub.sellingPlanName
            ? html`<div><strong>${localizeTerm(this, "merchelloSubscriptions_sellingPlanLabel", "Selling Plan")}:</strong> ${sub.sellingPlanName}</div>`
            : nothing}
          <div><strong>${localizeTerm(this, "merchelloCommon_amount", "Amount")}:</strong> ${formatCurrency(sub.amount, sub.currencyCode)} × ${sub.quantity}</div>
          ${sub.renewalTotal != null
            ? html`<div><strong>${localizeTerm(this, "merchelloSubscriptions_renewalTotalLabel", "Each renewal")}:</strong> ${formatCurrency(sub.renewalTotal, sub.currencyCode)}${sub.hasFreeRenewalShipping
                ? ` (${localizeTerm(this, "merchelloSubscriptions_freeRenewalShippingToggle", "Free shipping on renewals")})`
                : ""}</div>`
            : nothing}
          ${sub.pendingRenewalTotal != null
            ? html`<div class="subtext warn-text">${localizeTerm(
                this,
                "merchelloSubscriptions_pendingRenewalTotal",
                "A change to %0% waits until the customer approves it at the payment provider.",
                formatCurrency(sub.pendingRenewalTotal, sub.currencyCode),
              )}</div>`
            : nothing}
          <div><strong>${localizeTerm(this, "merchelloSubscriptions_provider", "Provider")}:</strong> ${sub.paymentProviderAlias} (<code>${sub.providerSubscriptionId}</code>)</div>
          ${sub.savedPaymentMethodLabel
            ? html`<div><strong>${localizeTerm(this, "merchelloSubscriptions_paymentMethodLabel", "Payment Method")}:</strong> ${sub.savedPaymentMethodLabel}</div>`
            : nothing}
          ${(sub.skippedBillingCyclesCount ?? 0) > 0
            ? html`
                <div>
                  <strong>${localizeTerm(this, "merchelloSubscriptions_skippedCyclesLabel", "Skipped Deliveries")}:</strong>
                  ${sub.skippedBillingCyclesCount}
                  ${sub.nextDeliverySkippedUntilUtc
                    ? ` (${localizeTerm(this, "merchelloSubscriptions_skippedUntil", "next billing %0%", formatCalendarDay(sub.nextDeliverySkippedUntilUtc))})`
                    : ""}
                </div>
              `
            : nothing}
          ${sub.trialEndsAt
            ? html`
                <div>
                  <strong>${localizeTerm(this, "merchelloSubscriptions_trialEnds", "Trial Ends")}:</strong>
                  ${formatCalendarDay(sub.trialEndsAt)}
                </div>
              `
            : nothing}
          ${sub.currentPeriodStart && sub.currentPeriodEnd
            ? html`
                <div>
                  <strong>${localizeTerm(this, "merchelloSubscriptions_currentPeriod", "Current Period")}:</strong>
                  ${formatCalendarDay(sub.currentPeriodStart)} – ${formatCalendarDay(sub.currentPeriodEnd)}
                </div>
              `
            : nothing}
          ${sub.cancellationReason
            ? html`<div><strong>${localizeTerm(this, "merchelloSubscriptions_cancellationReason", "Cancellation Reason")}:</strong> ${sub.cancellationReason}</div>`
            : nothing}
        </div>

        ${this._canWrite && isActionable
          ? html`
              <div class="detail-actions">
                ${supportsQuantityChange
                  ? html`
                      <div class="qty-row">
                        <uui-input
                          type="number"
                          min="1"
                          label=${localizeTerm(this, "merchelloSubscriptions_seatQuantityLabel", "Seat quantity")}
                          .value=${this._editQuantity}
                          @input=${(e: Event) => (this._editQuantity = (e.target as HTMLInputElement).value)}
                        ></uui-input>
                        <uui-button
                          look="secondary"
                          label=${localizeTerm(this, "merchelloSubscriptions_updateQuantityLabel", "Update Quantity")}
                          ?disabled=${this._busyId === sub.id}
                          @click=${() => void this._handleUpdateQuantity()}
                        >
                          ${localizeTerm(this, "merchelloSubscriptions_updateQuantityLabel", "Update Quantity")}
                        </uui-button>
                      </div>
                    `
                  : nothing}
                <uui-input
                  label=${localizeTerm(this, "merchelloSubscriptions_cancelReasonLabel", "Cancellation reason (optional)")}
                  placeholder=${localizeTerm(this, "merchelloSubscriptions_cancelReasonPlaceholder", "Optional cancellation reason...")}
                  .value=${this._cancelReason}
                  @input=${(e: Event) => (this._cancelReason = (e.target as HTMLInputElement).value)}
                ></uui-input>
                <div class="row-actions">
                  ${canPause
                    ? html`<uui-button look="secondary" label=${pauseLabel} ?disabled=${this._busyId === sub.id} @click=${() => void this._handlePause(sub.id)}>${pauseLabel}</uui-button>`
                    : nothing}
                  ${canSkip
                    ? html`
                        <uui-button
                          look="secondary"
                          label=${localizeTerm(this, "merchelloSubscriptions_skipNext", "Skip Next Delivery")}
                          ?disabled=${this._busyId === sub.id}
                          @click=${() => void this._handleSkipNext(sub)}
                        >
                          ${localizeTerm(this, "merchelloSubscriptions_skipNext", "Skip Next Delivery")}
                        </uui-button>
                      `
                    : nothing}
                  ${canResume
                    ? html`<uui-button look="primary" label=${resumeLabel} ?disabled=${this._busyId === sub.id} @click=${() => void this._handleResume(sub.id)}>${resumeLabel}</uui-button>`
                    : nothing}
                  ${supportsCancelAtPeriodEnd && !sub.cancelAtPeriodEnd
                    ? html`
                        <uui-button look="outline" color="danger" label=${cancelAtPeriodEndLabel} ?disabled=${this._busyId === sub.id} @click=${() => void this._handleCancel(sub, true, this._cancelReason)}>
                          ${cancelAtPeriodEndLabel}
                        </uui-button>
                      `
                    : nothing}
                  <uui-button look="secondary" color="danger" label=${localizeTerm(this, "merchelloSubscriptions_cancelNowLabel", "Cancel Now")} ?disabled=${this._busyId === sub.id} @click=${() => void this._handleCancel(sub, false, this._cancelReason)}>
                    ${cancelImmediatelyLabel}
                  </uui-button>
                </div>
              </div>
            `
          : nothing}

        ${!sub.isDigitalProduct
          ? html`
              <div class="shipping-address-box">
                <div class="shipping-address-header">
                  <strong>${localizeTerm(this, "merchelloSubscriptions_renewalShippingAddress", "Renewal Shipping Address")}</strong>
                  ${this._canWrite && isActionable && !this._isEditingAddress
                    ? html`
                        <uui-button
                          compact
                          look="secondary"
                          label=${localizeTerm(this, "merchelloCommon_edit", "Edit")}
                          @click=${() => {
                            this._editAddress = { ...(sub.shippingAddress ?? {}) };
                            this._isEditingAddress = true;
                            void this._loadRegionsForCountry(sub.shippingAddress?.countryCode);
                          }}
                        >
                          ${localizeTerm(this, "merchelloCommon_edit", "Edit")}
                        </uui-button>
                      `
                    : nothing}
                </div>
                ${this._isEditingAddress
                  ? html`
                      <div class="address-edit-grid">
                        <uui-form-layout-item>
                          <uui-label slot="label" for="sub-addr-name">
                            ${localizeTerm(this, "merchelloCommon_name", "Name")}
                          </uui-label>
                          <uui-input
                            id="sub-addr-name"
                            label=${localizeTerm(this, "merchelloCommon_name", "Name")}
                            placeholder=${localizeTerm(this, "merchelloCommon_name", "Name")}
                            .value=${this._editAddress.name ?? ""}
                            @input=${(e: Event) => (this._editAddress = { ...this._editAddress, name: (e.target as HTMLInputElement).value })}
                          ></uui-input>
                        </uui-form-layout-item>

                        <uui-form-layout-item>
                          <uui-label slot="label" for="sub-addr-line1" required>
                            ${localizeTerm(this, "merchelloOrders_addressLine1", "Address line 1")}
                          </uui-label>
                          <uui-input
                            id="sub-addr-line1"
                            required
                            label=${localizeTerm(this, "merchelloOrders_addressLine1", "Address line 1")}
                            placeholder=${localizeTerm(this, "merchelloOrders_addressLine1", "Address line 1")}
                            .value=${this._editAddress.addressOne ?? ""}
                            @input=${(e: Event) => (this._editAddress = { ...this._editAddress, addressOne: (e.target as HTMLInputElement).value })}
                          ></uui-input>
                        </uui-form-layout-item>

                        <uui-form-layout-item>
                          <uui-label slot="label" for="sub-addr-line2">
                            ${localizeTerm(this, "merchelloOrders_addressLine2", "Address line 2")}
                          </uui-label>
                          <uui-input
                            id="sub-addr-line2"
                            label=${localizeTerm(this, "merchelloOrders_addressLine2", "Address line 2")}
                            placeholder=${localizeTerm(this, "merchelloOrders_addressLine2", "Address line 2")}
                            .value=${this._editAddress.addressTwo ?? ""}
                            @input=${(e: Event) => (this._editAddress = { ...this._editAddress, addressTwo: (e.target as HTMLInputElement).value })}
                          ></uui-input>
                        </uui-form-layout-item>

                        <uui-form-layout-item>
                          <uui-label slot="label" for="sub-addr-city" required>
                            ${localizeTerm(this, "merchelloCommon_city", "Town / City")}
                          </uui-label>
                          <uui-input
                            id="sub-addr-city"
                            required
                            label=${localizeTerm(this, "merchelloCommon_city", "Town / City")}
                            placeholder=${localizeTerm(this, "merchelloCommon_city", "Town / City")}
                            .value=${this._editAddress.townCity ?? ""}
                            @input=${(e: Event) => (this._editAddress = { ...this._editAddress, townCity: (e.target as HTMLInputElement).value })}
                          ></uui-input>
                        </uui-form-layout-item>

                        <uui-form-layout-item>
                          <uui-label slot="label" for="sub-addr-region">
                            ${localizeTerm(this, "merchelloCommon_region", "County / State")}
                          </uui-label>
                          ${this._regions.length > 0
                            ? html`
                                <uui-select
                                  id="sub-addr-region"
                                  label=${localizeTerm(this, "merchelloCommon_region", "County / State")}
                                  .options=${[
                                    {
                                      name: localizeTerm(this, "merchelloDraftOrders_selectRegion", "Select county / state"),
                                      value: "",
                                      selected: !(this._editAddress.regionCode ?? ""),
                                    },
                                    ...this._regions.map((r) => ({
                                      name: r.name,
                                      value: r.regionCode,
                                      selected:
                                        (this._editAddress.regionCode ?? "").toUpperCase() ===
                                        r.regionCode.toUpperCase(),
                                    })),
                                  ]}
                                  @change=${(e: Event) => {
                                    const code = (e.target as HTMLSelectElement).value;
                                    const matched = this._regions.find(
                                      (r) => r.regionCode.toUpperCase() === code.toUpperCase(),
                                    );
                                    this._editAddress = {
                                      ...this._editAddress,
                                      regionCode: code,
                                      countyState: matched?.name ?? "",
                                    };
                                  }}
                                ></uui-select>
                              `
                            : html`
                                <uui-input
                                  id="sub-addr-region"
                                  label=${localizeTerm(this, "merchelloCommon_region", "County / State")}
                                  placeholder=${localizeTerm(this, "merchelloCommon_region", "County / State")}
                                  .value=${this._editAddress.countyState || this._editAddress.regionCode || ""}
                                  @input=${(e: Event) => {
                                    const val = (e.target as HTMLInputElement).value;
                                    this._editAddress = {
                                      ...this._editAddress,
                                      countyState: val,
                                      regionCode: val,
                                    };
                                  }}
                                ></uui-input>
                              `}
                        </uui-form-layout-item>

                        <uui-form-layout-item>
                          <uui-label slot="label" for="sub-addr-postal">
                            ${localizeTerm(this, "merchelloDraftOrders_postalCode", "Postcode / ZIP Code")}
                          </uui-label>
                          <uui-input
                            id="sub-addr-postal"
                            label=${localizeTerm(this, "merchelloDraftOrders_postalCode", "Postcode / ZIP Code")}
                            placeholder=${localizeTerm(this, "merchelloDraftOrders_postalCode", "Postcode / ZIP Code")}
                            .value=${this._editAddress.postalCode ?? ""}
                            @input=${(e: Event) => (this._editAddress = { ...this._editAddress, postalCode: (e.target as HTMLInputElement).value })}
                          ></uui-input>
                        </uui-form-layout-item>

                        <uui-form-layout-item>
                          <uui-label slot="label" for="sub-addr-country" required>
                            ${localizeTerm(this, "merchelloCommon_country", "Country")}
                          </uui-label>
                          ${this._countries.length > 0
                            ? html`
                                <uui-select
                                  id="sub-addr-country"
                                  label=${localizeTerm(this, "merchelloCommon_country", "Country")}
                                  .options=${[
                                    {
                                      name: localizeTerm(this, "merchelloShipping_selectCountry", "Select country..."),
                                      value: "",
                                      selected: !(this._editAddress.countryCode ?? ""),
                                    },
                                    ...this._countries.map((c) => ({
                                      name: `${c.name} (${c.code})`,
                                      value: c.code,
                                      selected:
                                        (this._editAddress.countryCode ?? "").toUpperCase() === c.code.toUpperCase(),
                                    })),
                                  ]}
                                  @change=${(e: Event) => {
                                    const nextCode = (e.target as HTMLSelectElement).value;
                                    const matchedCountry = this._countries.find(
                                      (c) => c.code.toUpperCase() === nextCode.toUpperCase(),
                                    );
                                    this._editAddress = {
                                      ...this._editAddress,
                                      countryCode: nextCode,
                                      country: matchedCountry?.name ?? "",
                                      regionCode: "",
                                      countyState: "",
                                    };
                                    void this._loadRegionsForCountry(nextCode);
                                  }}
                                ></uui-select>
                              `
                            : html`
                                <uui-input
                                  id="sub-addr-country"
                                  required
                                  label=${localizeTerm(this, "merchelloDraftOrders_countryCode", "Country Code")}
                                  placeholder=${localizeTerm(this, "merchelloDraftOrders_countryCode", "Country Code")}
                                  .value=${this._editAddress.countryCode ?? ""}
                                  @input=${(e: Event) => {
                                    const nextCode = (e.target as HTMLInputElement).value;
                                    this._editAddress = {
                                      ...this._editAddress,
                                      countryCode: nextCode,
                                      country: nextCode,
                                    };
                                  }}
                                ></uui-input>
                              `}
                        </uui-form-layout-item>

                        <uui-form-layout-item>
                          <uui-label slot="label" for="sub-addr-phone">
                            ${localizeTerm(this, "merchelloCommon_phone", "Phone")}
                          </uui-label>
                          <uui-input
                            id="sub-addr-phone"
                            label=${localizeTerm(this, "merchelloCommon_phone", "Phone")}
                            placeholder=${localizeTerm(this, "merchelloCommon_phone", "Phone")}
                            .value=${this._editAddress.phone ?? ""}
                            @input=${(e: Event) => (this._editAddress = { ...this._editAddress, phone: (e.target as HTMLInputElement).value })}
                          ></uui-input>
                        </uui-form-layout-item>
                      </div>
                      <div class="row-actions address-edit-actions">
                        <uui-button
                          look="secondary"
                          label=${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
                          ?disabled=${this._busyId === sub.id}
                          @click=${() => (this._isEditingAddress = false)}
                        >
                          ${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
                        </uui-button>
                        <uui-button
                          look="primary"
                          color="positive"
                          .state=${this._busyId === sub.id ? "waiting" : undefined}
                          label=${localizeTerm(this, "merchelloCommon_save", "Save")}
                          ?disabled=${this._busyId === sub.id}
                          @click=${() => void this._handleSaveShippingAddress()}
                        >
                          ${localizeTerm(this, "merchelloCommon_save", "Save")}
                        </uui-button>
                      </div>
                    `
                  : sub.shippingAddress
                    ? html`
                        <div class="subtext">
                          ${[
                            sub.shippingAddress.name,
                            sub.shippingAddress.addressOne,
                            sub.shippingAddress.addressTwo,
                            [sub.shippingAddress.townCity, sub.shippingAddress.regionCode || sub.shippingAddress.countyState, sub.shippingAddress.postalCode].filter(Boolean).join(", "),
                            sub.shippingAddress.country || sub.shippingAddress.countryCode,
                          ]
                            .filter(Boolean)
                            .join(" • ")}
                        </div>
                        ${sub.estimatedShippingCost != null
                          ? html`
                              <div class="subtext">
                                ${localizeTerm(this, "merchelloSubscriptions_estRenewalShipping", "Estimated renewal shipping")}:
                                ${formatCurrency(sub.estimatedShippingCost, sub.currencyCode)}
                                ${sub.shippingServiceName ? ` (${sub.shippingServiceName})` : ""}
                              </div>
                            `
                          : nothing}
                      `
                    : html`
                        <div class="subtext">
                          ${localizeTerm(this, "merchelloSubscriptions_noShippingAddressRecorded", "Using initial order shipping address.")}
                        </div>
                      `}
              </div>
            `
          : nothing}

        <h4>${localizeTerm(this, "merchelloSubscriptions_renewalInvoicesHeadline", "Renewal Invoices (%0%)", sub.invoices?.length ?? 0)}</h4>
        ${!sub.invoices || sub.invoices.length === 0
          ? html`<p class="empty">${localizeTerm(this, "merchelloSubscriptions_noRenewalInvoices", "No renewal invoices recorded yet.")}</p>`
          : html`
              <ul class="invoice-list">
                ${sub.invoices.map(
                  (inv) => html`
                    <li>
                      <div>
                        <a class="invoice-link" href=${getOrderDetailHref(inv.invoiceId)}>
                          <strong>${inv.invoiceNumber || inv.invoiceId}</strong>
                        </a>
                        ${inv.total != null ? html` — ${formatCurrency(inv.total, inv.currencyCode || sub.currencyCode)}` : nothing}
                      </div>
                      <small class="subtext">
                        ${formatCalendarDay(inv.periodStart)} – ${formatCalendarDay(inv.periodEnd)}
                        ${inv.providerInvoiceId ? ` • ${inv.providerInvoiceId}` : ""}
                      </small>
                    </li>
                  `,
                )}
              </ul>
            `}
      </uui-box>
    `;
  }

  private _renderMetrics(m: SubscriptionMetricsDto) {
    const arr = m.annualRecurringRevenueInStoreCurrency ?? m.monthlyRecurringRevenueInStoreCurrency * 12;
    return html`
      <div class="kpi-grid">
        <uui-box>
          <div class="kpi-label">${localizeTerm(this, "merchelloStatus_active", "Active")}</div>
          <div class="kpi-value">${formatNumber(m.activeCount)}</div>
        </uui-box>
        <uui-box>
          <div class="kpi-label">${localizeTerm(this, "merchelloStatus_trialing", "Trialing")}</div>
          <div class="kpi-value">${formatNumber(m.trialingCount)}</div>
        </uui-box>
        <uui-box>
          <div class="kpi-label">${localizeTerm(this, "merchelloStatus_pastDue", "Past Due")}</div>
          <div class="kpi-value warn">${formatNumber(m.pastDueCount)}</div>
        </uui-box>
        <uui-box>
          <div class="kpi-label">${localizeTerm(this, "merchelloStatus_paused", "Paused")}</div>
          <div class="kpi-value">${formatNumber(m.pausedCount)}</div>
        </uui-box>
        ${(m.unpaidCount ?? 0) > 0
          ? html`
              <uui-box>
                <div class="kpi-label">${localizeTerm(this, "merchelloStatus_unpaid", "Unpaid")}</div>
                <div class="kpi-value warn">${formatNumber(m.unpaidCount ?? 0)}</div>
              </uui-box>
            `
          : nothing}
        <uui-box>
          <div class="kpi-label">${localizeTerm(this, "merchelloSubscriptions_estMrr", "Est. MRR")}</div>
          <div class="kpi-value">${formatCurrency(m.monthlyRecurringRevenueInStoreCurrency, m.storeCurrencyCode)}</div>
        </uui-box>
        <uui-box>
          <div class="kpi-label">${localizeTerm(this, "merchelloSubscriptions_estArr", "Est. ARR")}</div>
          <div class="kpi-value">${formatCurrency(arr, m.storeCurrencyCode)}</div>
        </uui-box>
      </div>
    `;
  }

  static override readonly styles = [
    merchelloTableStyles,
    css`
      .container {
        display: grid;
        gap: var(--uui-size-space-5);
        padding: var(--uui-size-space-5);
      }
      .sub-tabs {
        --uui-tab-divider: var(--uui-color-border);
      }
      .shipping-address-box {
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        padding: var(--uui-size-space-3);
        margin-top: var(--uui-size-space-4);
        display: grid;
        gap: var(--uui-size-space-2);
      }
      .shipping-address-header {
        display: flex;
        justify-content: space-between;
        align-items: center;
      }
      .address-edit-grid {
        display: grid;
        grid-template-columns: repeat(auto-fit, minmax(180px, 1fr));
        gap: var(--uui-size-space-2);
      }
      .layout {
        display: grid;
        grid-template-columns: minmax(0, 1fr);
        gap: var(--uui-size-space-4);
      }
      .layout > uui-box {
        min-width: 0;
      }
      .table-container {
        overflow-x: auto;
        max-width: 100%;
      }
      @media (min-width: 1400px) {
        .layout.has-detail {
          grid-template-columns: minmax(0, 1.5fr) minmax(360px, 1fr);
          align-items: start;
        }
        .layout.has-detail .shown-in-detail {
          display: none;
        }
      }
      uui-table-row.selected-row {
        background: color-mix(in srgb, var(--uui-color-selected, #3544b1) 8%, transparent);
      }
    .kpi-grid {
      display: grid;
      grid-template-columns: repeat(auto-fit, minmax(160px, 1fr));
      gap: var(--uui-size-space-4);
    }
    .kpi-label {
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text-alt);
      margin-bottom: var(--uui-size-space-2);
    }
    .kpi-value {
      font-size: 1.5rem;
      font-weight: 700;
    }
    .kpi-value.warn {
      color: var(--uui-color-danger);
    }
    .toolbar {
      display: flex;
      flex-wrap: wrap;
      gap: var(--uui-size-space-3);
      margin-bottom: var(--uui-size-space-4);
      align-items: center;
    }
    .toolbar uui-input {
      flex: 1 1 260px;
    }
    .filter-select {
      min-width: 150px;
    }
    .header-actions-group {
      display: flex;
      gap: var(--uui-size-space-2);
      align-items: center;
    }
    .dunning-alert {
      padding: var(--uui-size-space-3);
      margin-bottom: var(--uui-size-space-4);
      border-radius: var(--uui-border-radius);
      border: 1px solid var(--uui-color-danger);
      background: color-mix(in srgb, var(--uui-color-danger) 10%, transparent);
    }
    .approval-alert {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-space-3);
      margin-bottom: var(--uui-size-space-4);
      border-radius: var(--uui-border-radius);
      border: 1px solid var(--merchello-color-warning-status-background, #8a6500);
      border-inline-start: 4px solid var(--merchello-color-warning-status-background, #8a6500);
      background: color-mix(in srgb, var(--merchello-color-warning-status-background, #8a6500) 10%, var(--uui-color-surface));
    }
    .approval-link,
    .invoice-link {
      color: var(--uui-color-interactive);
      text-decoration: underline;
    }
    .warn-text {
      color: var(--uui-color-danger);
    }
    uui-table-row.clickable:focus-visible {
      outline: 2px solid var(--uui-color-focus);
      outline-offset: -2px;
    }
    .error-banner {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: var(--uui-size-space-3);
      flex-wrap: wrap;
      padding: var(--uui-size-space-3);
      margin-bottom: var(--uui-size-space-4);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
    }
    .error-content {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
    }
    .clickable {
      cursor: pointer;
    }
    .subtext {
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text-alt);
    }
    .row-actions {
      display: flex;
      gap: var(--uui-size-space-2);
      flex-wrap: wrap;
    }
    .address-edit-actions {
      margin-top: var(--uui-size-space-3);
      justify-content: flex-end;
    }
    .detail-meta {
      display: flex;
      flex-direction: column;
      gap: 6px;
      margin-bottom: var(--uui-size-space-4);
    }
    .detail-actions {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-3);
      padding-top: var(--uui-size-space-3);
      border-top: 1px solid var(--uui-color-border);
      margin-bottom: var(--uui-size-space-4);
    }
    .qty-row {
      display: flex;
      gap: var(--uui-size-space-2);
      align-items: center;
    }
    .invoice-list {
      list-style: none;
      padding: 0;
      margin: 0;
      display: flex;
      flex-direction: column;
      gap: 8px;
    }
    .invoice-list li {
      padding: 8px;
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
    }
    .loader {
      display: flex;
      justify-content: center;
      padding: var(--uui-size-space-6);
    }
    .empty {
      color: var(--uui-color-text-alt);
    }
      .pagination {
        display: flex;
        align-items: center;
        justify-content: flex-end;
        gap: var(--uui-size-space-3);
        margin-top: var(--uui-size-space-4);
      }
    `,
  ];
}

export default MerchelloSubscriptionsListElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-subscriptions-list": MerchelloSubscriptionsListElement;
  }
}
