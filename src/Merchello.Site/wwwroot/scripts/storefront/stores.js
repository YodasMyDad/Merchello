function getApi() {
    return window.MerchelloApi;
}

export function registerStores(Alpine) {
    Alpine.store("basket", {
        count: 0,
        total: 0,
        formattedTotal: "",
        originId: "alpine-store-basket",
        _fetchScheduled: false,

        _scheduleFetchCount() {
            if (this._fetchScheduled) return;
            this._fetchScheduled = true;
            queueMicrotask(() => {
                this._fetchScheduled = false;
                void this.fetchCount();
            });
        },

        async init() {
            await this.fetchCount();
            window.addEventListener("merchello:cart-updated", (event) => {
                if (event?.detail?.originId === this.originId || event?.detail?.source === "alpine-store") {
                    return;
                }
                if (typeof event?.detail?.itemCount === "number") {
                    this.count = event.detail.itemCount;
                    if (event.detail.formattedDisplayTotal) {
                        this.formattedTotal = event.detail.formattedDisplayTotal;
                    }
                } else {
                    this._scheduleFetchCount();
                }
            });
        },

        async fetchCount() {
            const api = getApi();
            if (!api) return;

            const result = await api.basket.getCount();
            if (result.success && result.data) {
                this.count = result.data.itemCount ?? 0;
                this.total = result.data.displayTotal ?? result.data.total ?? 0;
                this.formattedTotal = result.data.formattedDisplayTotal || result.data.formattedTotal || "";
            }
        },

        update(count, total, formattedTotal, options = {}) {
            this.count = count ?? 0;
            this.total = total ?? 0;
            this.formattedTotal = formattedTotal || "";
            window.dispatchEvent(new CustomEvent("merchello:cart-updated", {
                detail: {
                    source: "alpine-store",
                    originId: this.originId,
                    action: options.action || "sync",
                    productId: options.productId || undefined,
                    openCart: options.openCart,
                    itemCount: this.count,
                    total: this.total,
                    formattedDisplayTotal: this.formattedTotal
                }
            }));
        }
    });

    Alpine.store("country", {
        code: "",
        name: "",
        regionCode: "",
        countries: [],
        isLoading: false,
        isInitialized: false,

        async init() {
            if (this.isInitialized) return;
            await this.fetch();
        },

        async fetch() {
            const api = getApi();
            if (!api) return;

            const result = await api.shipping.getCountries();
            if (result.success && result.data) {
                this.countries = result.data.countries || [];
                this.code = result.data.current?.code || "";
                this.name = result.data.current?.name || "";
                this.regionCode = result.data.currentRegionCode || "";
                this.isInitialized = true;
            }
        },

        async setCountry(code) {
            const api = getApi();
            if (!api || !code || code === this.code) return;

            this.isLoading = true;
            try {
                const result = await api.shipping.setCountry(code);
                if (result.success && result.data) {
                    this.code = result.data.countryCode;
                    this.name = result.data.countryName;
                    this.regionCode = "";
                    window.location.reload();
                } else {
                    Alpine.store("toast").show(
                        result.error || "Unable to update shipping country. Please try again.",
                        "danger"
                    );
                }
            } finally {
                this.isLoading = false;
            }
        }
    });

    Alpine.store("toast", {
        show(message, type = "success", duration = 4000, action = null) {
            window.dispatchEvent(new CustomEvent("show-toast", {
                detail: { message, type, duration, action }
            }));
        }
    });

    Alpine.store("currency", {
        code: window.merchelloCurrency?.code || "USD",
        symbol: window.merchelloCurrency?.symbol || "$",
        decimals: window.merchelloCurrency?.decimals ?? 2,
        rate: window.merchelloCurrency?.rate ?? 1.0,
        storeCode: window.merchelloCurrency?.storeCode || "USD",

        init() {
            // Values are seeded from window.merchelloCurrency.
        },

        formatDisplayPrice(displayPrice) {
            const numeric = Number(displayPrice);
            const safeValue = Number.isFinite(numeric) ? numeric : 0;
            const isNegative = safeValue < 0;
            const formattedNumber = new Intl.NumberFormat(undefined, {
                minimumFractionDigits: this.decimals,
                maximumFractionDigits: this.decimals
            }).format(Math.abs(safeValue));

            return `${isNegative ? "-" : ""}${this.symbol}${formattedNumber}`;
        }
    });
}
