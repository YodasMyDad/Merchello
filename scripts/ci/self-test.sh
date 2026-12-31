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
missing_adapter_pkg_dir="${work_dir}/pkg-missing-adapter/staticwebassets/App_Plugins/Merchello"
empty_asset_pkg_dir="${work_dir}/pkg-empty-asset/staticwebassets/App_Plugins/Merchello"
mkdir -p \
  "${complete_pkg_dir}/js/checkout/adapters" "${complete_pkg_dir}/css" "${complete_pkg_dir}/js/storefront" \
  "${missing_pkg_dir}/js/checkout/adapters" "${missing_pkg_dir}/css" "${missing_pkg_dir}/js/storefront" \
  "${missing_adapter_pkg_dir}/js/checkout/adapters" "${missing_adapter_pkg_dir}/css" "${missing_adapter_pkg_dir}/js/storefront" \
  "${empty_asset_pkg_dir}/js/checkout/adapters" "${empty_asset_pkg_dir}/css" "${empty_asset_pkg_dir}/js/storefront"

echo "export {};" > "${complete_pkg_dir}/merchello.js"
echo "body{margin:0}" > "${complete_pkg_dir}/css/checkout.css"
echo ".m-widget{display:block}" > "${complete_pkg_dir}/css/widgets.css"
for script in checkout-app analytics confirmation post-purchase; do
  echo "console.log('${script}');" > "${complete_pkg_dir}/js/checkout/${script}.js"
done
for adapter in \
  braintree-express-adapter braintree-local-payment-adapter braintree-payment-adapter \
  opayo-payment-adapter paypal-unified-adapter shoppay-payment-adapter \
  stripe-card-elements-adapter stripe-express-adapter stripe-payment-adapter \
  worldpay-express-adapter worldpay-payment-adapter; do
  echo "window.adapter='${adapter}';" > "${complete_pkg_dir}/js/checkout/adapters/${adapter}.js"
done
for widget in \
  account-portal add-to-cart back-in-stock country-switcher gift-card-balance \
  mini-cart product-availability product-grid product-reviews product-search \
  reviews-carousel star-rating upsells widgets; do
  echo "console.log('${widget}');" > "${complete_pkg_dir}/js/storefront/${widget}.js"
done

cp -r "${complete_pkg_dir}/." "${missing_pkg_dir}/"
rm -f "${missing_pkg_dir}/js/storefront/account-portal.js"

cp -r "${complete_pkg_dir}/." "${missing_adapter_pkg_dir}/"
rm -f "${missing_adapter_pkg_dir}/js/checkout/adapters/stripe-express-adapter.js"

cp -r "${complete_pkg_dir}/." "${empty_asset_pkg_dir}/"
: > "${empty_asset_pkg_dir}/css/checkout.css"

if make_package "${work_dir}/pkg-complete" "${work_dir}/Complete.1.0.0.nupkg" \
    && make_package "${work_dir}/pkg-missing" "${work_dir}/MissingAsset.1.0.0.nupkg" \
    && make_package "${work_dir}/pkg-missing-adapter" "${work_dir}/MissingAdapter.1.0.0.nupkg" \
    && make_package "${work_dir}/pkg-empty-asset" "${work_dir}/EmptyAsset.1.0.0.nupkg"; then
  expect_exit 0 "package with all required non-empty frontend assets passes" bash "${script_dir}/assert-package-frontend-assets.sh" "${work_dir}/Complete.1.0.0.nupkg"
  expect_exit 1 "package missing required storefront widget fails" bash "${script_dir}/assert-package-frontend-assets.sh" "${work_dir}/MissingAsset.1.0.0.nupkg"
  expect_exit 1 "package missing required checkout payment adapter fails" bash "${script_dir}/assert-package-frontend-assets.sh" "${work_dir}/MissingAdapter.1.0.0.nupkg"
  expect_exit 1 "package with 0-byte required frontend asset fails" bash "${script_dir}/assert-package-frontend-assets.sh" "${work_dir}/EmptyAsset.1.0.0.nupkg"
else
  fail "could not build the frontend asset .nupkg fixtures"
fi
expect_exit 2 "missing package fails closed" bash "${script_dir}/assert-package-frontend-assets.sh" "${work_dir}/does-not-exist.nupkg"
expect_exit 2 "unreadable package fails closed" bash "${script_dir}/assert-package-frontend-assets.sh" "${work_dir}/Corrupt.1.0.0.nupkg"
expect_exit 2 "missing argument is a usage error" bash "${script_dir}/assert-package-frontend-assets.sh"

echo "assert-no-high-vulnerabilities.sh"
cat <<'EOF' > "${work_dir}/vuln-top-critical.json"
{
  "version": 1,
  "projects": [
    {
      "path": "src/Merchello.Core/Merchello.Core.csproj",
      "frameworks": [
        {
          "framework": "net10.0",
          "topLevelPackages": [
            {
              "id": "Stripe.net",
              "requestedVersion": "53.2.1",
              "resolvedVersion": "53.2.1",
              "vulnerabilities": [
                { "severity": "Critical", "advisoryurl": "https://github.com/advisories/GHSA-0001" }
              ]
            }
          ]
        }
      ]
    }
  ]
}
EOF

cat <<'EOF' > "${work_dir}/vuln-top-range-high.json"
{
  "version": 1,
  "projects": [
    {
      "path": "src/Merchello.Core/Merchello.Core.csproj",
      "frameworks": [
        {
          "framework": "net10.0",
          "topLevelPackages": [
            {
              "id": "Umbraco.Cms.Persistence.EFCore",
              "requestedVersion": "[17.4.0, 18.0.0)",
              "resolvedVersion": "17.4.0",
              "vulnerabilities": [
                { "severity": "High", "advisoryurl": "https://github.com/advisories/GHSA-0002" }
              ]
            }
          ]
        }
      ]
    }
  ]
}
EOF

cat <<'EOF' > "${work_dir}/vuln-transitive-high.json"
{
  "version": 1,
  "projects": [
    {
      "path": "src/Merchello.Core/Merchello.Core.csproj",
      "frameworks": [
        {
          "framework": "net10.0",
          "transitivePackages": [
            {
              "id": "AngleSharp",
              "resolvedVersion": "1.11.0",
              "vulnerabilities": [
                { "severity": "High", "advisoryurl": "https://github.com/advisories/GHSA-0003" }
              ]
            }
          ]
        }
      ]
    }
  ]
}
EOF

cat <<'EOF' > "${work_dir}/vuln-moderate-only.json"
{
  "version": 1,
  "projects": [
    {
      "path": "src/Merchello.Core/Merchello.Core.csproj",
      "frameworks": [
        {
          "framework": "net10.0",
          "topLevelPackages": [
            {
              "id": "Example.Pkg",
              "requestedVersion": "1.0.0",
              "resolvedVersion": "1.0.0",
              "vulnerabilities": [
                { "severity": "Moderate", "advisoryurl": "https://github.com/advisories/GHSA-0004" },
                { "severity": "Low", "advisoryurl": "https://github.com/advisories/GHSA-0005" }
              ]
            }
          ]
        }
      ]
    }
  ]
}
EOF

echo '{"version": 1, "projects": [{"path": "src/Merchello.Core/Merchello.Core.csproj"}]}' > "${work_dir}/vuln-clean.json"
echo 'not valid json' > "${work_dir}/vuln-invalid.json"

expect_exit 1 "top-level Critical vulnerability fails" bash "${script_dir}/assert-no-high-vulnerabilities.sh" --json-file "${work_dir}/vuln-top-critical.json"
expect_exit 1 "top-level High vulnerability with version range fails" bash "${script_dir}/assert-no-high-vulnerabilities.sh" --json-file "${work_dir}/vuln-top-range-high.json"
expect_exit 1 "transitive High vulnerability fails" bash "${script_dir}/assert-no-high-vulnerabilities.sh" --json-file "${work_dir}/vuln-transitive-high.json"
expect_exit 0 "Moderate/Low-only vulnerabilities pass" bash "${script_dir}/assert-no-high-vulnerabilities.sh" --json-file "${work_dir}/vuln-moderate-only.json"
expect_exit 0 "clean vulnerability JSON passes" bash "${script_dir}/assert-no-high-vulnerabilities.sh" --json-file "${work_dir}/vuln-clean.json"
expect_exit 2 "malformed vulnerability JSON fails closed" bash "${script_dir}/assert-no-high-vulnerabilities.sh" --json-file "${work_dir}/vuln-invalid.json"

echo "assert-marketplace-parity.sh"
expect_exit 0 "repository marketplace manifests and README pairs are in sync" bash "${script_dir}/assert-marketplace-parity.sh"

fake_repo="${work_dir}/fake-repo"
mkdir -p "${fake_repo}/src/Merchello" "${fake_repo}/src/Merchello.AI" "${fake_repo}/src/Merchello.Automate" "${fake_repo}/src/Merchello.Search"
echo "readme" > "${fake_repo}/src/Merchello/README.md"
cp "${fake_repo}/src/Merchello/README.md" "${fake_repo}/umbraco-marketplace-readme-umbraco.community.merchello.md"
echo "ai" > "${fake_repo}/src/Merchello.AI/README.md"
cp "${fake_repo}/src/Merchello.AI/README.md" "${fake_repo}/umbraco-marketplace-readme-umbraco.community.merchello.ai.md"
echo "automate" > "${fake_repo}/src/Merchello.Automate/README.md"
cp "${fake_repo}/src/Merchello.Automate/README.md" "${fake_repo}/umbraco-marketplace-readme-umbraco.community.merchello.automate.md"
echo "search" > "${fake_repo}/src/Merchello.Search/README.md"
cp "${fake_repo}/src/Merchello.Search/README.md" "${fake_repo}/umbraco-marketplace-readme-umbraco.community.merchello.search.md"
expect_exit 0 "clean fake repo passes marketplace parity" bash "${script_dir}/assert-marketplace-parity.sh" "${fake_repo}"

echo "drifted" > "${fake_repo}/src/Merchello.Search/README.md"
expect_exit 1 "drifted Merchello.Search README fails marketplace parity" bash "${script_dir}/assert-marketplace-parity.sh" "${fake_repo}"
echo "search" > "${fake_repo}/src/Merchello.Search/README.md"

echo "{}" > "${fake_repo}/umbraco-marketplace.json"
expect_exit 1 "root umbraco-marketplace.json fails marketplace parity" bash "${script_dir}/assert-marketplace-parity.sh" "${fake_repo}"
rm -f "${fake_repo}/umbraco-marketplace.json"

echo "run-tests.sh"
expect_exit 64 "a run that does not exist fails" bash "${script_dir}/run-tests.sh" mysql 1
expect_exit 64 "a missing part fails" bash "${script_dir}/run-tests.sh" sqlite
expect_exit 64 "part 0 fails" bash "${script_dir}/run-tests.sh" sqlite 0
expect_exit 64 "a part that does not exist fails" bash "${script_dir}/run-tests.sh" sqlite 99

# Without this setting `dotnet test` exits 0 when its filter matches no test. This stand-in for dotnet behaves the same.
# It also saves the filter it gets.
no_tests_setting="-- RunConfiguration.TreatNoTestsAsError=true"
mkdir -p "${work_dir}/bin"
cat <<EOF > "${work_dir}/bin/dotnet"
#!/usr/bin/env bash
while [[ \$# -gt 0 && "\$1" != "--filter" ]]; do shift; done
printf '%s' "\$2" > "${work_dir}/filter.txt"
[[ "\$*" != *" ${no_tests_setting}" ]]
EOF
chmod +x "${work_dir}/bin/dotnet"
part_numbers="$(bash "${script_dir}/run-tests.sh" parts)"
# The guard assert-test-parts.sh compares the release run with the whole suite. The other two runs must be the same
# parts, only without the tests of one category.
for part in ${part_numbers//,/}; do
  for run_and_category in "release|" "sqlite|Category!=SqlServer&" "sqlserver|Category!=Stress&"; do
    run="${run_and_category%%|*}"
    expect_exit 1 "${run} part ${part} fails when no test matches" \
      env "PATH=${work_dir}/bin:${PATH}" bash "${script_dir}/run-tests.sh" "${run}" "${part}" --logger trx
    filter="$(cat "${work_dir}/filter.txt")"
    [[ "${run}" == "release" ]] && release_filter="${filter}"
    if [[ "${release_filter}" == "(FullyQualifiedName"*")" && "${filter}" == "${run_and_category#*|}${release_filter}" ]]; then
      pass "${run} part ${part} has the right filter"
    else
      fail "${run} part ${part} has the wrong filter: ${filter}"
    fi
  done
done

# The last part names everything the other parts have, so its filter is the list of their folders.
tests_dir="${script_dir}/../../src/Merchello.Tests"
while read -r folder; do
  expect_exit 0 "${folder} is a folder of the tests" test -d "${tests_dir}/${folder}"
done < <(grep -oE 'Merchello\.Tests\.[A-Za-z0-9_]+' <<< "${release_filter}" | sed 's/.*\.//' | sort -u)

workflows_dir="${script_dir}/../../.github/workflows"
expect_exit 1 "the workflows run tests only through run-tests.sh" grep -rnE "dotnet (vs)?test " "${workflows_dir}"
expect_exit 0 "both test jobs of ci.yml run every part" \
  test "$(grep -cE "^ +part: \[${part_numbers}\]"$'\r?$' "${workflows_dir}/ci.yml")" == 2

echo "assert-test-parts.sh"
# This stand-in for dotnet prints 0.txt for the first listing (all tests) and N.txt for part N.
cat <<EOF > "${work_dir}/bin/dotnet"
#!/usr/bin/env bash
call="\$(cat "${work_dir}/listings/call")"
echo \$((call + 1)) > "${work_dir}/listings/call"
echo "The following Tests are available:"
cat "${work_dir}/listings/\${call}.txt"
EOF
reset_listings() {
  local part
  rm -rf "${work_dir}/listings"
  mkdir -p "${work_dir}/listings"
  echo 0 > "${work_dir}/listings/call"
  for part in ${part_numbers//,/}; do
    # A theory whose arguments are different in every process.
    printf '    Tests.Area%s.Fact\n    Tests.Area%s.Theory(id: %s)\n' "${part}" "${part}" "${RANDOM}" > "${work_dir}/listings/${part}.txt"
    printf '    Tests.Area%s.Fact\n    Tests.Area%s.Theory(id: %s)\n' "${part}" "${part}" "${RANDOM}" >> "${work_dir}/listings/0.txt"
  done
}
expect_parts() {
  expect_exit "$1" "$2" env "PATH=${work_dir}/bin:${PATH}" bash "${script_dir}/assert-test-parts.sh"
}
reset_listings
expect_parts 0 "parts that are every test once pass"
reset_listings
echo "    Tests.NewArea.Fact" >> "${work_dir}/listings/0.txt"
expect_parts 1 "a test in no part fails"
reset_listings
echo "    Tests.Area1.Fact" >> "${work_dir}/listings/2.txt"
expect_parts 1 "a test in two parts fails"
reset_listings
sed -i '$d' "${work_dir}/listings/1.txt"
echo "    Tests.Area2.Fact" >> "${work_dir}/listings/1.txt"
expect_parts 1 "one test missing and another one double fails"
reset_listings
: > "${work_dir}/listings/2.txt"
expect_parts 1 "a part without tests fails"
reset_listings
rm "${work_dir}/listings/2.txt"
expect_parts 1 "a listing that fails is not taken for an empty one"

if (( failures > 0 )); then
  echo "${failures} self-test case(s) failed."
  exit 1
fi
echo "All CI guard self-tests passed."
