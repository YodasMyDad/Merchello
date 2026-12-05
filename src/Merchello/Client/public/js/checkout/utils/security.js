// @ts-check
/**
 * Merchello Checkout Security Utilities
 *
 * Security-related helper functions for the checkout flow.
 */

/**
 * Validates that a redirect URL is safe to navigate to.
 * Only allows redirects to the same origin and within the checkout path,
 * unless allowExternal is true (for trusted payment provider redirects).
 *
 * @param {string|null|undefined} url - The URL to validate
 * @param {boolean|{allowExternal?: boolean}} [allowExternal=false] - Allow external origin redirects (for payment providers)
 * @returns {boolean} True if the URL is safe to redirect to
 */
export function isValidRedirectUrl(url, allowExternal = false) {
    if (!url || typeof url !== 'string') {
        return false;
    }

    const allowExt = typeof allowExternal === 'boolean'
        ? allowExternal
        : Boolean(allowExternal?.allowExternal);

    try {
        // Parse the URL relative to the current origin
        const parsed = new URL(url, window.location.origin);

        // Enforce safe protocols (HTTPS always, or HTTP only on same origin for local dev).
        // Blocks javascript:, data:, vbscript:, blob:, and insecure external http:// URLs.
        const isAllowedProtocol = parsed.protocol === 'https:' ||
            (parsed.protocol === 'http:' && parsed.origin === window.location.origin);
        if (!isAllowedProtocol) {
            console.warn('Blocked redirect with unsafe protocol:', parsed.protocol);
            return false;
        }

        // Check origin - allow external only when explicitly permitted (payment redirects)
        if (parsed.origin !== window.location.origin) {
            if (allowExt) {
                return true; // Trust backend-provided external HTTPS URLs for payments
            }
            console.warn('Blocked redirect to external origin:', parsed.origin);
            return false;
        }

        // Only allow redirects within checkout paths (enforce segment boundary)
        const isAllowedPath = parsed.pathname === '/checkout' ||
            parsed.pathname.startsWith('/checkout/');

        if (!isAllowedPath) {
            console.warn('Blocked redirect to non-checkout path:', parsed.pathname);
            return false;
        }

        return true;
    } catch (e) {
        console.warn('Invalid redirect URL:', url, e);
        return false;
    }
}

/**
 * Safely redirects to a URL after validation.
 * Falls back to the checkout page if the URL is invalid.
 *
 * Supports both safeRedirect(url, fallbackUrl, allowExternal) and
 * safeRedirect(url, { allowExternal, fallbackUrl }).
 *
 * @param {string|null|undefined} url - The URL to redirect to
 * @param {string|{allowExternal?: boolean, fallbackUrl?: string}} [fallbackOrOptions='/checkout'] - Fallback URL or options
 * @param {boolean|{allowExternal?: boolean}} [allowExternal=false] - Allow external origin redirects (for payment providers)
 * @returns {boolean} True if redirected to the requested URL, false if fell back
 */
export function safeRedirect(url, fallbackOrOptions = '/checkout', allowExternal = false) {
    let fallbackUrl = '/checkout';
    let allowExt = typeof allowExternal === 'boolean'
        ? allowExternal
        : Boolean(allowExternal?.allowExternal);

    if (typeof fallbackOrOptions === 'object' && fallbackOrOptions !== null) {
        fallbackUrl = fallbackOrOptions.fallbackUrl || '/checkout';
        allowExt = Boolean(fallbackOrOptions.allowExternal);
    } else if (typeof fallbackOrOptions === 'string') {
        fallbackUrl = fallbackOrOptions;
    }

    if (isValidRedirectUrl(url, allowExt)) {
        window.location.href = /** @type {string} */ (url);
        return true;
    }

    const safeFallback = isValidRedirectUrl(fallbackUrl, false) ? fallbackUrl : '/checkout';
    console.error('Unsafe redirect blocked. Using fallback:', safeFallback);
    window.location.href = safeFallback;
    return false;
}
