function readJsonScript(id, fallback) {
    const el = document.getElementById(id);
    if (!el) return fallback;
    try {
        return JSON.parse(el.textContent || "");
    } catch {
        return fallback;
    }
}

export function registerCategoryPage(Alpine) {
    Alpine.data("categoryPage", (configArg) => {
        const config = configArg && typeof configArg === "object" ? configArg : readJsonScript("category-page-config", {});
        return {
        selectedFilters: Array.isArray(config.selectedFilters) ? [...config.selectedFilters] : [],
        priceMin: Number(config.priceMin ?? config.rangeMin ?? 0),
        priceMax: Number(config.priceMax ?? config.rangeMax ?? 0),
        sortBy: Number(config.sortBy ?? 0),
        search: typeof config.search === "string" ? config.search : "",
        currentPage: Number(config.currentPage ?? 1),
        rangeMin: Number(config.rangeMin ?? 0),
        rangeMax: Number(config.rangeMax ?? 0),
        debounceTimer: null,
        deferApply: false,
        pendingChanges: false,
        _filterSnapshot: null,

        init() {
            const panel = document.getElementById("filterPanel");
            if (panel) {
                panel.addEventListener("show.bs.offcanvas", () => {
                    this.deferApply = true;
                    this.pendingChanges = false;
                    this._filterSnapshot = {
                        selectedFilters: [...this.selectedFilters],
                        priceMin: this.priceMin,
                        priceMax: this.priceMax
                    };
                });
                panel.addEventListener("hidden.bs.offcanvas", () => {
                    if (this.pendingChanges && this._filterSnapshot) {
                        this.selectedFilters = this._filterSnapshot.selectedFilters;
                        this.priceMin = this._filterSnapshot.priceMin;
                        this.priceMax = this._filterSnapshot.priceMax;
                    }
                    this.deferApply = false;
                    this.pendingChanges = false;
                    this._filterSnapshot = null;
                });
            }
        },

        toggleFilter(filterId) {
            const index = this.selectedFilters.indexOf(filterId);
            if (index > -1) {
                this.selectedFilters.splice(index, 1);
            } else {
                this.selectedFilters.push(filterId);
            }
            this.currentPage = 1;
            if (this.deferApply) {
                this.pendingChanges = true;
            } else {
                this.applyFilters();
            }
        },

        removeFilter(filterId) {
            this.selectedFilters = this.selectedFilters.filter((id) => id !== filterId);
            this.currentPage = 1;
            this.applyFilters();
        },

        clearFilters() {
            this.selectedFilters = [];
            this.priceMin = this.rangeMin;
            this.priceMax = this.rangeMax;
            this.currentPage = 1;
            if (this.deferApply) {
                this.pendingChanges = true;
            } else {
                this.applyFilters();
            }
        },

        clearPriceFilter() {
            this.priceMin = this.rangeMin;
            this.priceMax = this.rangeMax;
            this.currentPage = 1;
            this.applyFilters();
        },

        clearSearch() {
            this.search = "";
            this.currentPage = 1;
            this.applyFilters();
        },

        submitSearch() {
            this.search = (this.search || "").trim();
            this.currentPage = 1;
            this.applyFilters();
        },

        onMinPriceChange() {
            const clamped = Math.max(this.rangeMin, Math.min(Number(this.priceMin), this.priceMax));
            this.priceMin = Number.isFinite(clamped) ? clamped : this.rangeMin;
            this.schedulePriceApply();
        },

        onMaxPriceChange() {
            const clamped = Math.min(this.rangeMax, Math.max(Number(this.priceMax), this.priceMin));
            this.priceMax = Number.isFinite(clamped) ? clamped : this.rangeMax;
            this.schedulePriceApply();
        },

        onPriceChange() {
            if (this.priceMin > this.priceMax) {
                this.priceMin = this.priceMax;
            }
            this.schedulePriceApply();
        },

        setMinDisplayPrice(rawValue, displayMultiplier) {
            const parsed = Number.parseFloat(rawValue);
            const multiplier = Number(displayMultiplier) > 0 ? Number(displayMultiplier) : 1;
            if (!Number.isFinite(parsed)) {
                this.priceMin = this.rangeMin;
            } else {
                const storePrice = Math.floor(parsed / multiplier);
                this.priceMin = Math.max(this.rangeMin, Math.min(storePrice, this.priceMax));
            }
            this.schedulePriceApply(150);
        },

        setMaxDisplayPrice(rawValue, displayMultiplier) {
            const parsed = Number.parseFloat(rawValue);
            const multiplier = Number(displayMultiplier) > 0 ? Number(displayMultiplier) : 1;
            if (!Number.isFinite(parsed)) {
                this.priceMax = this.rangeMax;
            } else {
                const storePrice = Math.ceil(parsed / multiplier);
                this.priceMax = Math.min(this.rangeMax, Math.max(storePrice, this.priceMin));
            }
            this.schedulePriceApply(150);
        },

        schedulePriceApply(delayMs = 450) {
            this.currentPage = 1;
            if (this.deferApply) {
                this.pendingChanges = true;
            } else {
                this.debouncedApply(delayMs);
            }
        },

        debouncedApply(delayMs = 450) {
            clearTimeout(this.debounceTimer);
            this.debounceTimer = setTimeout(() => {
                this.applyFilters();
            }, delayMs);
        },

        goToPage(page) {
            this.currentPage = Math.max(1, Number(page) || 1);
            this.applyFilters();
        },

        clearAllFilters() {
            this.selectedFilters = [];
            this.priceMin = this.rangeMin;
            this.priceMax = this.rangeMax;
            this.search = "";
            this.currentPage = 1;
            if (this.deferApply) {
                this.pendingChanges = true;
            } else {
                this.applyFilters();
            }
        },

        applyAndClose() {
            const panel = document.getElementById("filterPanel");
            const offcanvas = panel && window.bootstrap ? window.bootstrap.Offcanvas.getInstance(panel) : null;
            this.pendingChanges = false;
            this._filterSnapshot = null;
            this.deferApply = false;
            if (offcanvas) {
                offcanvas.hide();
            }
            this.applyFilters();
        },

        hasPriceFilter() {
            return this.rangeMax > this.rangeMin && (this.priceMin > this.rangeMin || this.priceMax < this.rangeMax);
        },

        activeFilterCount() {
            let count = this.selectedFilters.length;
            if (this.hasPriceFilter()) {
                count += 1;
            }
            if ((this.search || "").trim().length > 0) {
                count += 1;
            }
            return count;
        },

        countSelectedInGroup(filterIds) {
            let parsed = filterIds;
            if (typeof filterIds === "string") {
                try {
                    parsed = JSON.parse(filterIds);
                } catch {
                    return 0;
                }
            }
            if (!Array.isArray(parsed)) return 0;
            return parsed.filter((id) => this.selectedFilters.includes(id)).length;
        },

        applyFilters() {
            clearTimeout(this.debounceTimer);
            const params = new URLSearchParams();

            this.selectedFilters.forEach((id) => {
                params.append("filterKeys", id);
            });

            if (this.rangeMax > this.rangeMin) {
                if (this.priceMin > this.rangeMin) {
                    params.set("minPrice", String(this.priceMin));
                }
                if (this.priceMax < this.rangeMax) {
                    params.set("maxPrice", String(this.priceMax));
                }
            }

            const trimmedSearch = (this.search || "").trim();
            if (trimmedSearch.length > 0) {
                params.set("search", trimmedSearch);
            }

            const numericSort = Number(this.sortBy);
            if (Number.isFinite(numericSort) && numericSort !== 0) {
                params.set("orderBy", String(numericSort));
            }

            if (this.currentPage > 1) {
                params.set("page", String(this.currentPage));
            }

            const queryString = params.toString();
            const newUrl = window.location.pathname + (queryString ? `?${queryString}` : "");
            window.location.href = newUrl;
        }
    };
    });
}
