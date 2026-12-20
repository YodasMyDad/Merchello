#!/usr/bin/env bash
# Fails when Umbraco.Community.Merchello.*.nupkg is missing required built frontend assets
# or contains any 0-byte placeholder for them.
# Used by .github/workflows/release.yml before smoke-building and publishing to NuGet.
#
# Usage: assert-package-frontend-assets.sh <merchello-nupkg>
# Exit:  0 = all required assets exist and are non-empty,
#        1 = one or more required assets are missing or empty,
#        2 = usage error or the target package could not be read.
set -euo pipefail

if [[ $# -ne 1 || -z "$1" ]]; then
  echo "Usage: assert-package-frontend-assets.sh <merchello-nupkg>" >&2
  exit 2
fi

target="$1"

if [[ ! -f "${target}" ]]; then
  echo "ERROR: Package '${target}' does not exist or is not a regular file." >&2
  exit 2
fi

if ! listing="$(unzip -l "${target}")"; then
  echo "ERROR: Could not inspect contents of package '${target}'." >&2
  exit 2
fi

required_assets=(
  "staticwebassets/App_Plugins/Merchello/merchello.js"
  "staticwebassets/App_Plugins/Merchello/css/checkout.css"
  "staticwebassets/App_Plugins/Merchello/css/widgets.css"
  "staticwebassets/App_Plugins/Merchello/js/checkout/checkout-app.js"
  "staticwebassets/App_Plugins/Merchello/js/checkout/analytics.js"
  "staticwebassets/App_Plugins/Merchello/js/checkout/confirmation.js"
  "staticwebassets/App_Plugins/Merchello/js/checkout/post-purchase.js"
  "staticwebassets/App_Plugins/Merchello/js/checkout/adapters/braintree-express-adapter.js"
  "staticwebassets/App_Plugins/Merchello/js/checkout/adapters/braintree-local-payment-adapter.js"
  "staticwebassets/App_Plugins/Merchello/js/checkout/adapters/braintree-payment-adapter.js"
  "staticwebassets/App_Plugins/Merchello/js/checkout/adapters/opayo-payment-adapter.js"
  "staticwebassets/App_Plugins/Merchello/js/checkout/adapters/paypal-unified-adapter.js"
  "staticwebassets/App_Plugins/Merchello/js/checkout/adapters/shoppay-payment-adapter.js"
  "staticwebassets/App_Plugins/Merchello/js/checkout/adapters/stripe-card-elements-adapter.js"
  "staticwebassets/App_Plugins/Merchello/js/checkout/adapters/stripe-express-adapter.js"
  "staticwebassets/App_Plugins/Merchello/js/checkout/adapters/stripe-payment-adapter.js"
  "staticwebassets/App_Plugins/Merchello/js/checkout/adapters/worldpay-express-adapter.js"
  "staticwebassets/App_Plugins/Merchello/js/checkout/adapters/worldpay-payment-adapter.js"
  "staticwebassets/App_Plugins/Merchello/js/storefront/account-portal.js"
  "staticwebassets/App_Plugins/Merchello/js/storefront/add-to-cart.js"
  "staticwebassets/App_Plugins/Merchello/js/storefront/back-in-stock.js"
  "staticwebassets/App_Plugins/Merchello/js/storefront/country-switcher.js"
  "staticwebassets/App_Plugins/Merchello/js/storefront/gift-card-balance.js"
  "staticwebassets/App_Plugins/Merchello/js/storefront/mini-cart.js"
  "staticwebassets/App_Plugins/Merchello/js/storefront/product-availability.js"
  "staticwebassets/App_Plugins/Merchello/js/storefront/product-grid.js"
  "staticwebassets/App_Plugins/Merchello/js/storefront/product-reviews.js"
  "staticwebassets/App_Plugins/Merchello/js/storefront/product-search.js"
  "staticwebassets/App_Plugins/Merchello/js/storefront/reviews-carousel.js"
  "staticwebassets/App_Plugins/Merchello/js/storefront/star-rating.js"
  "staticwebassets/App_Plugins/Merchello/js/storefront/upsells.js"
  "staticwebassets/App_Plugins/Merchello/js/storefront/widgets.js"
)

declare -A entry_sizes=()
while IFS= read -r line; do
  line="${line%$'\r'}"
  if [[ "${line}" =~ ^[[:space:]]*([0-9]+)[[:space:]]+[^[:space:]]+[[:space:]]+[^[:space:]]+[[:space:]]+(.+)$ ]]; then
    size="${BASH_REMATCH[1]}"
    path="${BASH_REMATCH[2]}"
    entry_sizes["${path}"]="${size}"
  fi
done <<< "${listing}"

missing=()
empty=()
for asset in "${required_assets[@]}"; do
  if [[ -z "${entry_sizes[${asset}]+x}" ]]; then
    missing+=("${asset}")
  elif (( entry_sizes["${asset}"] <= 0 )); then
    empty+=("${asset}")
  fi
done

if (( ${#missing[@]} > 0 || ${#empty[@]} > 0 )); then
  if (( ${#missing[@]} > 0 )); then
    echo "ERROR: ${target} is missing ${#missing[@]} required built frontend asset(s):" >&2
    printf '  %s\n' "${missing[@]}" >&2
  fi
  if (( ${#empty[@]} > 0 )); then
    echo "ERROR: ${target} contains ${#empty[@]} empty (0-byte) required frontend asset(s):" >&2
    printf '  %s\n' "${empty[@]}" >&2
  fi
  exit 1
fi

echo "OK: all ${#required_assets[@]} required frontend assets are present and non-empty in ${target}"
