#!/usr/bin/env bash
# Self-test for the release/CI guard scripts in this folder (run by .github/workflows/ci.yml).
# Each guard must pass the legitimate cases AND fail the cases it exists to stop; a guard that can
# no longer fail is worthless, so the "must fail" cases assert the exact exit code.
#
# Usage: self-test.sh
set -euo pipefail

script_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
work_dir="$(mktemp -d)"
trap 'rm -rf "${work_dir}"' EXIT

failures=0

pass() {
  echo "ok   - $1"
}

fail() {
  echo "FAIL - $1"
  failures=$((failures + 1))
}

# expect_exit <expected-exit-code> <description> <command...>
expect_exit() {
  local expected="$1" description="$2" actual=0
  shift 2
  "$@" > "${work_dir}/last.log" 2>&1 || actual=$?
  if [[ "${actual}" == "${expected}" ]]; then
    pass "${description} (exit ${actual})"
  else
    fail "${description}: expected exit ${expected}, got ${actual}"
    sed 's/^/       | /' "${work_dir}/last.log"
  fi
}

# expect_release_ref_allowed <ref> <version> <expected-dotnet-sdk-channel>
expect_release_ref_allowed() {
  local actual_sdk="" actual=0
  actual_sdk="$(bash "${script_dir}/validate-release-ref.sh" "$1" "$2" 2> "${work_dir}/last.log")" || actual=$?
  if [[ "${actual}" == "0" && "${actual_sdk}" == "$3" ]]; then
    pass "release ref '$1' may publish $2 with .NET SDK ${actual_sdk}"
  else
    fail "release ref '$1' + version $2: expected exit 0 and SDK '$3', got exit ${actual} and SDK '${actual_sdk}'"
    sed 's/^/       | /' "${work_dir}/last.log"
  fi
}

# make_package <source-directory> <package-path>: zips a directory the way a .nupkg is laid out.
make_package() {
  local python
  if command -v zip > /dev/null 2>&1; then
    (cd "$1" && zip -q -r "$2" .)
    return
  fi
  for python in python3 python; do
    if "${python}" -c 'import shutil, sys; shutil.make_archive(sys.argv[2], "zip", sys.argv[1])' "$1" "$2" 2> /dev/null \
        && mv "$2.zip" "$2"; then
      return
    fi
  done
  echo "Neither zip nor python is available to build the package fixture." >&2
  return 1
}

echo "validate-release-ref.sh"
expect_release_ref_allowed "v17/main" "2.0.5" "10.0.x"
expect_release_ref_allowed "main" "2.1.0" "10.0.x"
expect_release_ref_allowed "refs/heads/v17/main" "2.0.0-rc.1" "10.0.x"
expect_release_ref_allowed "v18/main" "3.0.0" "10.0.x"
expect_release_ref_allowed "v19/main" "4.0.0" "11.0.x"
expect_exit 1 "commit SHA 'deadbeef' is rejected" bash "${script_dir}/validate-release-ref.sh" "deadbeef" "2.0.5"
expect_exit 1 "full commit SHA is rejected" bash "${script_dir}/validate-release-ref.sh" "4f2a9c1e7b3d5a6f8091a2b3c4d5e6f708192a3b" "2.0.5"
expect_exit 1 "feature branch is rejected" bash "${script_dir}/validate-release-ref.sh" "feature/x" "2.0.0"
expect_exit 1 "tag is rejected" bash "${script_dir}/validate-release-ref.sh" "v2.0.5" "2.0.5"
expect_exit 1 "empty ref is rejected" bash "${script_dir}/validate-release-ref.sh" "" "2.0.5"
expect_exit 1 "v18/main cannot publish 2.x" bash "${script_dir}/validate-release-ref.sh" "v18/main" "2.0.0"
expect_exit 1 "v17/main cannot publish 3.x" bash "${script_dir}/validate-release-ref.sh" "v17/main" "3.0.0"
expect_exit 1 "main cannot publish 4.x" bash "${script_dir}/validate-release-ref.sh" "main" "4.0.0"
expect_exit 1 "v19/main cannot publish 3.x" bash "${script_dir}/validate-release-ref.sh" "v19/main" "3.0.0"
expect_exit 1 "non-semver version is rejected" bash "${script_dir}/validate-release-ref.sh" "v17/main" "2.0"
expect_exit 2 "missing version argument is a usage error" bash "${script_dir}/validate-release-ref.sh" "v17/main"

echo "assert-no-sourcemaps.sh"
many_maps_dir="${work_dir}/many-maps/staticwebassets/App_Plugins/Merchello/backoffice/assets"
clean_dir="${work_dir}/clean/staticwebassets/App_Plugins/Merchello/backoffice/assets"
empty_dir="${work_dir}/empty"
mkdir -p "${many_maps_dir}" "${clean_dir}" "${empty_dir}"
# 500 maps at a realistic depth list as more than 64 KiB, i.e. more than a pipe buffer holds. That is the
# case in which `find ... | grep -q .` / `unzip -l ... | grep -q` false-passed under `set -o pipefail`.
for i in $(seq 1 500); do
  : > "${many_maps_dir}/chunk-with-a-realistically-long-hashed-name-${i}.Dk3f9aQz.js.map"
done
# Near-miss names that must NOT count as source maps.
echo "console.log(1);" > "${clean_dir}/app.js"
echo "{}" > "${clean_dir}/app.js.map.json"
echo "{}" > "${clean_dir}/sitemap.js"

expect_exit 1 "directory with 500 .js.map files fails" bash "${script_dir}/assert-no-sourcemaps.sh" "${work_dir}/many-maps"
expect_exit 0 "empty directory passes" bash "${script_dir}/assert-no-sourcemaps.sh" "${empty_dir}"
expect_exit 0 "directory without .js.map files passes" bash "${script_dir}/assert-no-sourcemaps.sh" "${work_dir}/clean"
expect_exit 2 "missing target fails closed" bash "${script_dir}/assert-no-sourcemaps.sh" "${work_dir}/does-not-exist"
expect_exit 2 "empty target argument fails closed" bash "${script_dir}/assert-no-sourcemaps.sh" ""

if make_package "${work_dir}/many-maps" "${work_dir}/Many.Maps.1.0.0.nupkg" \
    && make_package "${work_dir}/clean" "${work_dir}/Clean.1.0.0.nupkg"; then
  expect_exit 1 "package with 500 .js.map files fails" bash "${script_dir}/assert-no-sourcemaps.sh" "${work_dir}/Many.Maps.1.0.0.nupkg"
  expect_exit 0 "package without .js.map files passes" bash "${script_dir}/assert-no-sourcemaps.sh" "${work_dir}/Clean.1.0.0.nupkg"
else
  fail "could not build the .nupkg fixtures"
fi
echo "not a zip archive" > "${work_dir}/Corrupt.1.0.0.nupkg"
expect_exit 2 "unreadable package fails closed" bash "${script_dir}/assert-no-sourcemaps.sh" "${work_dir}/Corrupt.1.0.0.nupkg"

echo "assert-package-frontend-assets.sh"
complete_pkg_dir="${work_dir}/pkg-complete/staticwebassets/App_Plugins/Merchello"
missing_pkg_dir="${work_dir}/pkg-missing/staticwebassets/App_Plugins/Merchello"
empty_asset_pkg_dir="${work_dir}/pkg-empty-asset/staticwebassets/App_Plugins/Merchello"
mkdir -p \
  "${complete_pkg_dir}/js/checkout" "${complete_pkg_dir}/css" "${complete_pkg_dir}/js/storefront" \
  "${missing_pkg_dir}/js/checkout" "${missing_pkg_dir}/css" "${missing_pkg_dir}/js/storefront" \
  "${empty_asset_pkg_dir}/js/checkout" "${empty_asset_pkg_dir}/css" "${empty_asset_pkg_dir}/js/storefront"

echo "export {};" > "${complete_pkg_dir}/merchello.js"
echo "console.log('checkout');" > "${complete_pkg_dir}/js/checkout/checkout-app.js"
echo "body{margin:0}" > "${complete_pkg_dir}/css/checkout.css"
echo "console.log('account');" > "${complete_pkg_dir}/js/storefront/account-portal.js"
echo "console.log('cart');" > "${complete_pkg_dir}/js/storefront/mini-cart.js"

cp -r "${complete_pkg_dir}/." "${missing_pkg_dir}/"
rm -f "${missing_pkg_dir}/js/storefront/account-portal.js"

cp -r "${complete_pkg_dir}/." "${empty_asset_pkg_dir}/"
: > "${empty_asset_pkg_dir}/css/checkout.css"

if make_package "${work_dir}/pkg-complete" "${work_dir}/Complete.1.0.0.nupkg" \
    && make_package "${work_dir}/pkg-missing" "${work_dir}/MissingAsset.1.0.0.nupkg" \
    && make_package "${work_dir}/pkg-empty-asset" "${work_dir}/EmptyAsset.1.0.0.nupkg"; then
  expect_exit 0 "package with all required non-empty frontend assets passes" bash "${script_dir}/assert-package-frontend-assets.sh" "${work_dir}/Complete.1.0.0.nupkg"
  expect_exit 1 "package missing required frontend asset fails" bash "${script_dir}/assert-package-frontend-assets.sh" "${work_dir}/MissingAsset.1.0.0.nupkg"
  expect_exit 1 "package with 0-byte required frontend asset fails" bash "${script_dir}/assert-package-frontend-assets.sh" "${work_dir}/EmptyAsset.1.0.0.nupkg"
else
  fail "could not build the frontend asset .nupkg fixtures"
fi
expect_exit 2 "missing package fails closed" bash "${script_dir}/assert-package-frontend-assets.sh" "${work_dir}/does-not-exist.nupkg"
expect_exit 2 "unreadable package fails closed" bash "${script_dir}/assert-package-frontend-assets.sh" "${work_dir}/Corrupt.1.0.0.nupkg"
expect_exit 2 "missing argument is a usage error" bash "${script_dir}/assert-package-frontend-assets.sh"

if (( failures > 0 )); then
  echo "${failures} self-test case(s) failed."
  exit 1
fi
echo "All CI guard self-tests passed."
