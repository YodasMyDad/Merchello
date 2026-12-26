#!/usr/bin/env bash
# Runs one part of the test suite (used by .github/workflows/ci.yml and release.yml). Nearly all tests run one after the
# other, so one job for everything would need two hours or more. The parts together are every test, each once: every
# line of `parts` is one part, and the last part is everything that no line names, so a new test folder is always in it.
# assert-test-parts.sh proves this. Expects a Release build.
#
# When a part gets too slow, move a name to another line or add a line. A new line also needs a new number in both
# `part` lists of ci.yml; self-test.sh fails until they agree. release.yml asks this script for the numbers.
#
# Usage: run-tests.sh <sqlite|sqlserver|release> <part> [extra arguments for dotnet test]
#        run-tests.sh parts          prints the numbers of the parts: 1, 2, 3
#
#   sqlite     on SQLite, without the tests that need a SQL Server (they run in the sqlserver job)
#   sqlserver  on SQL Server, without the stress tests: they start hundreds of operations at once and block every
#              thread of the pool there. Needs MERCHELLO_TEST_SQLSERVER.
#   release    every test: on SQLite, and on SQL Server for the tests that need one. Needs MERCHELLO_TEST_SQLSERVER.
set -euo pipefail

# The start of the test names, after "Merchello.Tests.". "Data." is the folder Data, and "Checkout.S" is every class in
# the folder Checkout that starts with an S. No name may cover another one. The lines are balanced with measured times,
# so each part takes about the same number of minutes.
parts=(
  "Checkout.R Checkout.S GiftCards."
  "Payments."
  "DataSync. ProductSync. Shipping. Storefront."
  "Http. Protocols."
  "Accounting. DraftOrders. Fulfilment."
  "Analyzers. Data. Returns. SqlServer."
  "Automate. ConfigSync. Customers. Mcp. MilestoneP6. MultiStore. ProductFeeds. Products. Security. Settings. Subscriptions. Tax. Upsells."
)
part_count=$((${#parts[@]} + 1))

usage() {
  echo "Usage: $0 <sqlite|sqlserver|release> <1-${part_count}> [extra arguments for dotnet test]" >&2
  exit 64
}

run="${1:-}"
part="${2:-}"

if [[ "${run}" == "parts" ]]; then
  seq -s ', ' 1 "${part_count}"
  exit 0
fi

case "${run}" in
  sqlite) category="Category!=SqlServer&" ;;
  sqlserver) category="Category!=Stress&"; export MERCHELLO_TEST_DATABASE=sqlserver ;;
  release) category="" ;;
  *) usage ;;
esac

if [[ ! "${part}" =~ ^[1-9][0-9]*$ ]] || ((part > part_count)); then
  usage
fi

filter=""
if ((part < part_count)); then
  for name in ${parts[part - 1]}; do
    filter+="|FullyQualifiedName~Merchello.Tests.${name}"
  done
else
  for line in "${parts[@]}"; do
    for name in ${line}; do
      filter+="&FullyQualifiedName!~Merchello.Tests.${name}"
    done
  done
fi

# Without TreatNoTestsAsError, `dotnet test` passes when its filter matches nothing.
dotnet test src/Merchello.Tests/Merchello.Tests.csproj -c Release --no-build \
  --filter "${category}(${filter:1})" "${@:3}" -- RunConfiguration.TreatNoTestsAsError=true
