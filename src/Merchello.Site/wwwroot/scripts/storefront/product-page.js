function getApi() {
    return window.MerchelloApi;
}

const SAFE_COLOR_REGEX = /^(?:#(?:[0-9a-fA-F]{3}|[0-9a-fA-F]{4}|[0-9a-fA-F]{6}|[0-9a-fA-F]{8})|rgba?\(\s*\d{1,3}(?:%|\b)(?:\s*,\s*|\s+)\d{1,3}(?:%|\b)(?:\s*,\s*|\s+)\d{1,3}(?:%|\b)(?:\s*(?:,|\/)\s*(?:0|1|0?\.\d+|\d{1,3}%))?\s*\)|hsla?\(\s*\d{1,3}(?:deg|rad|grad|turn)?(?:\s*,\s*|\s+)\d{1,3}%(?:\s*,\s*|\s+)\d{1,3}%(?:\s*(?:,|\/)\s*(?:0|1|0?\.\d+|\d{1,3}%))?\s*\)|transparent|[a-zA-Z]{3,24})$/;
const ALLOWED_BORDER_STYLES = new Set(["none", "solid", "dashed", "dotted", "double"]);

function buildSanitizedUpsellStyle(surfaceStyle, elementKey) {
    const elStyle = surfaceStyle?.[elementKey];
    if (!elStyle || typeof elStyle !== "object") return "";
    const parts = [];
    if (typeof elStyle.textColor === "string" && SAFE_COLOR_REGEX.test(elStyle.textColor.trim())) {
        parts.push(`color: ${elStyle.textColor.trim()}`);
    }
    if (typeof elStyle.backgroundColor === "string" && SAFE_COLOR_REGEX.test(elStyle.backgroundColor.trim())) {
        parts.push(`background-color: ${elStyle.backgroundColor.trim()}`);
    }
    if (typeof elStyle.borderColor === "string" && SAFE_COLOR_REGEX.test(elStyle.borderColor.trim())) {
        parts.push(`border-color: ${elStyle.borderColor.trim()}`);
    }
    if (typeof elStyle.borderStyle === "string" && ALLOWED_BORDER_STYLES.has(elStyle.borderStyle.trim().toLowerCase())) {
        parts.push(`border-style: ${elStyle.borderStyle.trim().toLowerCase()}`);
    } else if (elStyle.borderColor || Number.isFinite(Number(elStyle.borderWidth))) {
        parts.push("border-style: solid");
    }
    if (elStyle.borderWidth != null && Number.isFinite(Number(elStyle.borderWidth))) {
        const width = Math.min(12, Math.max(0, Math.round(Number(elStyle.borderWidth))));
        parts.push(`border-width: ${width}px`);
    }
    if (elStyle.borderRadius != null && Number.isFinite(Number(elStyle.borderRadius))) {
        const radius = Math.min(64, Math.max(0, Math.round(Number(elStyle.borderRadius))));
        parts.push(`border-radius: ${radius}px`);
    }
    return parts.join("; ");
}

function isSafeProductUrl(url) {
    if (typeof url !== "string") return false;
    const trimmed = url.trim();
    if (!trimmed) return false;
    if (trimmed.startsWith("/") && !trimmed.startsWith("//")) return true;
    try {
        const parsed = new URL(trimmed, window.location.origin);
        return parsed.protocol === "https:" || parsed.protocol === "http:";
    } catch {
        return false;
    }
}

function parseOptionKeySet(variantOptionsKey) {
    if (!variantOptionsKey || typeof variantOptionsKey !== "string") {
        return new Set();
    }
    return new Set(
        variantOptionsKey
            .split(",")
            .map((id) => id.trim().toLowerCase())
            .filter((id) => id.length > 0)
    );
}

function readJsonScript(id, fallback) {
    const el = document.getElementById(id);
    if (!el) return fallback;
    try {
        return JSON.parse(el.textContent || "");
    } catch {
        return fallback;
    }
}

export function registerProductPage(Alpine) {
    Alpine.data("productPage", (configArg) => {
        const config = configArg && typeof configArg === "object" ? configArg : readJsonScript("product-page-config", {});
        return {
        selectedVariantId: config.selectedVariantId,
        selectedOptions: config.selectedOptions || {},
        selectedAddons: [],
        addonValidationErrors: {},
        quantity: 1,
        isLoading: false,
        productId: config.productId || null,
        upsellSuggestions: [],
        upsellsLoading: false,
        trackedUpsellKeys: new Set(),
        upsellRequestId: 0,
        activeSlideIndex: 0,
        statusAnnouncement: "",

        mainSwiper: null,
        thumbsSwiper: null,

        variants: config.variants || [],
        variantOptions: config.variantOptions || [],
        addonOptions: config.addonOptions || [],
        productUrl: config.productUrl,
        lowStockThreshold: config.lowStockThreshold ?? 5,
        includesTax: config.includesTax || false,
        taxRate: config.taxRate || 0,
        googleAutoDiscount: config.googleAutoDiscount || null,

        get hasGoogleAutoDiscount() {
            if (!this.googleAutoDiscount || !this.selectedVariantId) return false;
            const offerId = String(this.googleAutoDiscount.offerId || "").trim().toLowerCase();
            if (!offerId || offerId !== String(this.selectedVariantId).trim().toLowerCase()) {
                return false;
            }
            const pageExpiry = new Date(this.googleAutoDiscount.pageExpiryUtc);
            return !Number.isNaN(pageExpiry.getTime()) && pageExpiry > new Date();
        },

        get googleAutoDiscountLabel() {
            if (!this.hasGoogleAutoDiscount) return "";
            return `${this.googleAutoDiscount.discountPercentage}% off`;
        },

        get formattedOriginalPrice() {
            return this.currentVariant?.formattedDisplayPrice || "";
        },

        get currentVariant() {
            return this.variants.find((variant) => variant.id === this.selectedVariantId) || this.variants[0];
        },

        get price() {
            return this.currentVariant?.price || 0;
        },

        get previousPrice() {
            return this.currentVariant?.previousPrice;
        },

        get displayPrice() {
            return this.currentVariant?.displayPrice || 0;
        },

        get displayPreviousPrice() {
            return this.currentVariant?.displayPreviousPrice;
        },

        get formattedDisplayPrice() {
            return this.currentVariant?.formattedDisplayPrice || "";
        },

        get formattedDisplayPreviousPrice() {
            return this.currentVariant?.formattedDisplayPreviousPrice;
        },

        get onSale() {
            return this.currentVariant?.onSale || false;
        },

        get inStock() {
            return (this.currentVariant?.availableForPurchase || false) && this.canShipToLocation;
        },

        get trackStock() {
            return this.currentVariant?.trackStock || false;
        },

        get stockCount() {
            return this.currentVariant?.totalStock || 0;
        },

        get showStockLevels() {
            return this.currentVariant?.showStockLevels || false;
        },

        get canShipToLocation() {
            return this.currentVariant?.canShipToLocation ?? true;
        },

        get images() {
            const variantImages = this.currentVariant?.images || [];
            const selectedSwatchImage = this.getSelectedSwatchImage();
            if (!selectedSwatchImage) return variantImages;

            return [
                selectedSwatchImage,
                ...variantImages.filter((image) => image !== selectedSwatchImage)
            ];
        },

        get sku() {
            return this.currentVariant?.sku || "";
        },

        get totalPrice() {
            const base = this.price;
            const addonsTotal = this.selectedAddons.reduce((sum, addon) => sum + addon.price, 0);
            return base + addonsTotal;
        },

        get displayTotalPrice() {
            let base = this.displayPrice;
            if (this.hasGoogleAutoDiscount) {
                const activeCurrency = (Alpine.store("currency")?.code || "").toUpperCase();
                const gadCurrency = (this.googleAutoDiscount.currencyCode || "").toUpperCase();
                if (!activeCurrency || !gadCurrency || activeCurrency === gadCurrency) {
                    base = this.googleAutoDiscount.discountedPrice;
                } else {
                    base = this.displayPrice * (1 - (this.googleAutoDiscount.discountPercentage || 0) / 100);
                }
            }
            const addonsTotal = this.selectedAddons.reduce((sum, addon) => sum + (addon.displayPrice || 0), 0);
            return base + addonsTotal;
        },

        get formattedDisplayTotalPrice() {
            return Alpine.store("currency").formatDisplayPrice(this.displayTotalPrice);
        },

        get maxQuantity() {
            if (!this.trackStock) return 99;
            return Math.max(1, Math.min(this.stockCount, 99));
        },

        init() {
            this.syncSelectedOptionsFromVariant(this.currentVariant);
            this.clampQuantity();

            window.addEventListener("popstate", () => {
                const currentPath = window.location.pathname.toLowerCase();
                const matched = this.variants.find((v) => (v.url || this.productUrl || "").toLowerCase() === currentPath);
                if (matched && matched.id !== this.selectedVariantId) {
                    this.selectedVariantId = matched.id;
                    this.syncSelectedOptionsFromVariant(matched);
                    this.clampQuantity();
                    this.$nextTick(() => this.initGallerySwipers());
                    void this.loadProductUpsells();
                }
            });

            this.$nextTick(() => {
                this.initGallerySwipers();
                this.initOptionSwipers();
                this.loadProductUpsells();
            });
        },

        getSelectedOptionValue(optionAlias) {
            const option = this.variantOptions.find((item) => item.alias === optionAlias);
            const selectedValueId = this.selectedOptions[optionAlias];
            return option?.values?.find((value) => value.id === selectedValueId) || null;
        },

        getOptionLabel(optionAlias, optionName) {
            const selectedValue = this.getSelectedOptionValue(optionAlias);
            if (!selectedValue?.name) return optionName;

            return `${optionName}: ${selectedValue.name}`;
        },

        getSelectedSwatchImage() {
            for (const option of this.variantOptions) {
                if (option.uiType !== "image") continue;

                const selectedValueId = this.selectedOptions[option.alias];
                if (!selectedValueId) continue;

                const selectedValue = option.values?.find((value) => value.id === selectedValueId);
                if (selectedValue?.mediaUrl) return selectedValue.mediaUrl;
            }

            return null;
        },

        destroyGallerySwipers() {
            if (this.mainSwiper) {
                this.mainSwiper.destroy(true, true);
                this.mainSwiper = null;
            }

            if (this.thumbsSwiper) {
                this.thumbsSwiper.destroy(true, true);
                this.thumbsSwiper = null;
            }
        },

        initGallerySwipers() {
            this.destroyGallerySwipers();
            this.activeSlideIndex = 0;

            const thumbsEl = this.$refs.galleryThumbs;
            const mainEl = this.$refs.galleryMain;

            if (mainEl && typeof window.Swiper === "function") {
                if (thumbsEl) {
                    this.thumbsSwiper = new window.Swiper(thumbsEl, {
                        spaceBetween: 10,
                        slidesPerView: "auto",
                        freeMode: true,
                        watchSlidesProgress: true
                    });
                }

                this.mainSwiper = new window.Swiper(mainEl, {
                    spaceBetween: 10,
                    a11y: { enabled: true },
                    navigation: {
                        nextEl: mainEl.querySelector(".swiper-button-next"),
                        prevEl: mainEl.querySelector(".swiper-button-prev")
                    },
                    thumbs: this.thumbsSwiper ? { swiper: this.thumbsSwiper } : undefined,
                    on: {
                        slideChange: (swiper) => {
                            this.activeSlideIndex = swiper.activeIndex;
                        }
                    }
                });
            }
        },

        goToSlide(index) {
            if (this.mainSwiper) {
                this.mainSwiper.slideTo(index);
            }
            this.activeSlideIndex = index;
        },

        initOptionSwipers() {
            if (typeof window.Swiper !== "function") return;
            this.$el.querySelectorAll(".option-swiper").forEach((element) => {
                if (element.swiper) return;

                new window.Swiper(element, {
                    slidesPerView: "auto",
                    spaceBetween: 8,
                    freeMode: true,
                    navigation: {
                        nextEl: element.querySelector(".swiper-button-next"),
                        prevEl: element.querySelector(".swiper-button-prev")
                    }
                });
            });
        },

        selectOption(optionAlias, valueId) {
            this.selectedOptions = {
                ...this.selectedOptions,
                [optionAlias]: valueId
            };
            this.updateVariant();
        },

        toggleAddon(optionId, valueId, price, displayPrice, isChecked, isMultiSelect = true) {
            const nextAddon = { optionId, valueId, price, displayPrice };

            if (!isMultiSelect) {
                if (isChecked) {
                    this.selectedAddons = [
                        ...this.selectedAddons.filter((addon) => addon.optionId !== optionId),
                        nextAddon
                    ];
                } else {
                    this.selectedAddons = this.selectedAddons.filter(
                        (addon) => !(addon.optionId === optionId && addon.valueId === valueId)
                    );
                }

                if (this.getSelectedAddonsForOption(optionId).length > 0) {
                    this.clearAddonValidationError(optionId);
                }
                return;
            }

            if (isChecked) {
                if (!this.selectedAddons.find((addon) => addon.optionId === optionId && addon.valueId === valueId)) {
                    this.selectedAddons = [...this.selectedAddons, nextAddon];
                }
            } else {
                this.selectedAddons = this.selectedAddons.filter(
                    (addon) => !(addon.optionId === optionId && addon.valueId === valueId)
                );
            }

            if (this.getSelectedAddonsForOption(optionId).length > 0) {
                this.clearAddonValidationError(optionId);
            }
        },

        selectAddonRadio(optionId, valueId, price, displayPrice) {
            const remainingSelections = this.selectedAddons.filter((addon) => addon.optionId !== optionId);
            if (valueId) {
                this.selectedAddons = [...remainingSelections, { optionId, valueId, price, displayPrice }];
            } else {
                this.selectedAddons = remainingSelections;
            }

            if (this.getSelectedAddonsForOption(optionId).length > 0) {
                this.clearAddonValidationError(optionId);
            }
        },

        isAddonSelected(optionId, valueId) {
            return this.selectedAddons.some((addon) => addon.optionId === optionId && addon.valueId === valueId);
        },

        getSelectedAddonsForOption(optionId) {
            return this.selectedAddons.filter((addon) => addon.optionId === optionId);
        },

        validateRequiredAddons() {
            const validationErrors = {};
            const requiredOptions = this.addonOptions.filter((option) => option.isRequired === true);
            let firstInvalidOptionId = null;

            for (const option of requiredOptions) {
                const hasSelection = this.getSelectedAddonsForOption(option.id).length > 0;
                if (!hasSelection) {
                    const optionName = option.name || "required add-on";
                    validationErrors[option.id] = `Please select at least one value for ${optionName}.`;
                    firstInvalidOptionId ??= option.id;
                }
            }

            this.addonValidationErrors = validationErrors;

            if (firstInvalidOptionId) {
                this.$nextTick(() => {
                    const container = document.getElementById(`addon-group-${firstInvalidOptionId}`);
                    const focusable = container?.querySelector("input, select, button");
                    focusable?.focus();
                });
            }

            return Object.keys(validationErrors).length === 0;
        },

        getAddonValidationError(optionId) {
            return this.addonValidationErrors[optionId] || "";
        },

        clearAddonValidationError(optionId) {
            if (!this.addonValidationErrors[optionId]) return;

            const nextErrors = { ...this.addonValidationErrors };
            delete nextErrors[optionId];
            this.addonValidationErrors = nextErrors;
        },

        findMatchingVariant(selectedValueIds) {
            const normalizedSelected = new Set(selectedValueIds.map((id) => id.trim().toLowerCase()));
            return this.variants.find((item) => {
                const itemSet = parseOptionKeySet(item.variantOptionsKey);
                if (itemSet.size !== normalizedSelected.size) return false;
                for (const id of normalizedSelected) {
                    if (!itemSet.has(id)) return false;
                }
                return true;
            });
        },

        updateVariant() {
            const selectedValueIds = this.variantOptions
                .map((option) => this.selectedOptions[option.alias])
                .filter((id) => id);

            if (selectedValueIds.length !== this.variantOptions.length) return;

            const variant = this.findMatchingVariant(selectedValueIds);

            if (variant) {
                const variantChanged = this.selectedVariantId !== variant.id;
                this.selectedVariantId = variant.id;
                this.syncSelectedOptionsFromVariant(variant);
                this.clampQuantity();

                const newUrl = variant.url || this.productUrl;
                if (newUrl && window.location.pathname !== newUrl) {
                    window.history.pushState({}, "", newUrl);
                }

                const stockLabel = !this.canShipToLocation
                    ? "Not available in your location"
                    : this.inStock
                        ? "In stock"
                        : "Out of stock";
                this.statusAnnouncement = `${variant.name || "Variant"} selected, ${this.formattedDisplayTotalPrice}, ${stockLabel}`;

                this.$nextTick(() => {
                    setTimeout(() => this.initGallerySwipers(), 50);
                });

                if (variantChanged) {
                    void this.loadProductUpsells();
                }
            }
        },

        syncSelectedOptionsFromVariant(variant) {
            if (!variant?.variantOptionsKey) return;

            const variantValueIds = parseOptionKeySet(variant.variantOptionsKey);

            const nextSelectedOptions = { ...this.selectedOptions };
            this.variantOptions.forEach((option) => {
                const matchingValue = option.values?.find((value) => variantValueIds.has(value.id.toLowerCase()));
                if (matchingValue) {
                    nextSelectedOptions[option.alias] = matchingValue.id;
                }
            });

            this.selectedOptions = nextSelectedOptions;
        },

        clampQuantity() {
            const parsed = Number.parseInt(this.quantity, 10);
            if (!Number.isFinite(parsed) || parsed < 1) {
                this.quantity = 1;
            } else if (parsed > this.maxQuantity) {
                this.quantity = this.maxQuantity;
            } else {
                this.quantity = parsed;
            }
        },

        async addToCart() {
            if (!this.inStock || this.isLoading) return;

            this.clampQuantity();

            if (!this.validateRequiredAddons()) {
                Alpine.store("toast").show("Please select all required options before adding to basket.", "danger");
                return;
            }

            const api = getApi();
            if (!api) return;

            this.isLoading = true;

            try {
                const addPayload = {
                    productId: this.selectedVariantId,
                    quantity: this.quantity,
                    addons: this.selectedAddons.map((addon) => ({
                        optionId: addon.optionId,
                        valueId: addon.valueId
                    }))
                };

                const result = await api.basket.add(addPayload);

                if (result.success && result.data.success) {
                    Alpine.store("basket").update(
                        result.data.itemCount,
                        result.data.displayTotal ?? result.data.total,
                        result.data.formattedDisplayTotal || result.data.formattedTotal,
                        { action: "add", productId: this.selectedVariantId, openCart: false }
                    );
                    Alpine.store("toast").show(
                        "Added to basket",
                        "success",
                        4500,
                        { label: "View Basket", href: window.merchelloStore?.basketUrl || "/basket" }
                    );
                } else {
                    Alpine.store("toast").show(
                        result.data?.message || result.error || "Failed to add to basket",
                        "danger"
                    );
                }
            } catch (error) {
                console.error("Add to cart error:", error);
                Alpine.store("toast").show("An error occurred. Please try again.", "danger");
            } finally {
                this.isLoading = false;
            }
        },

        incrementQuantity() {
            if (this.quantity < this.maxQuantity) {
                this.quantity += 1;
            }
        },

        decrementQuantity() {
            if (this.quantity > 1) {
                this.quantity -= 1;
            }
        },

        isSafeProductUrl(url) {
            return isSafeProductUrl(url);
        },

        getUpsellStyle(suggestion, elementKey) {
            return buildSanitizedUpsellStyle(suggestion?.displayStyles?.productPage, elementKey);
        },

        async loadProductUpsells() {
            const targetId = this.selectedVariantId || this.productId;
            if (!targetId) return;

            const api = getApi();
            if (!api) return;

            const reqId = ++this.upsellRequestId;
            this.upsellsLoading = true;
            try {
                const result = await api.upsells.getProductSuggestions(targetId);
                if (reqId !== this.upsellRequestId) return;
                if (result.success) {
                    this.upsellSuggestions = (result.data || []).filter(
                        (s) => (s.products && s.products.length > 0) || Boolean(s.message && s.message.trim())
                    );
                    this.trackProductUpsellImpressions();
                }
            } catch (error) {
                console.error("Failed to load product upsells:", error);
            } finally {
                if (reqId === this.upsellRequestId) {
                    this.upsellsLoading = false;
                }
            }
        },

        trackProductUpsellImpressions() {
            const api = getApi();
            if (!api) return;

            const events = [];
            for (const suggestion of this.upsellSuggestions) {
                for (const product of suggestion.products || []) {
                    const key = `${suggestion.upsellRuleId}:${product.productId}`;
                    if (this.trackedUpsellKeys.has(key)) continue;
                    this.trackedUpsellKeys.add(key);
                    events.push({
                        upsellRuleId: suggestion.upsellRuleId,
                        eventType: "Impression",
                        productId: product.productId,
                        displayLocation: 4
                    });
                }
            }

            if (events.length > 0) {
                api.upsells.recordEvents(events);
            }
        },

        trackProductUpsellClick(upsellRuleId, productId) {
            const api = getApi();
            if (!api) return;

            api.upsells.recordEvents([{
                upsellRuleId,
                eventType: "Click",
                productId,
                displayLocation: 4
            }]);
        }
    };
    });
}
