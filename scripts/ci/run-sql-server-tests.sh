#!/usr/bin/env bash
# Runs one part of the whole test suite on SQL Server (used by .github/workflows/ci.yml). The two parts together are
# every test: part 1 is the areas below, part 2 is everything else, so a new test folder is always in part 2. Both
# take about the same time. Expects a Release build and MERCHELLO_TEST_SQLSERVER.
#
# Usage: run-sql-server-tests.sh <1|2> [extra arguments for dotnet test]
set -euo pipefail

areas=(Accounting Checkout Data Payments Products Protocols Search Shipping)

part="${1:-}"
listed="" others=""
for area in "${areas[@]}"; do
  listed+="|FullyQualifiedName~Merchello.Tests.${area}."
  others+="&FullyQualifiedName!~Merchello.Tests.${area}."
done

case "${part}" in
  1) filter="(${listed#|})" ;;
  2) filter="${others#&}" ;;
  *) echo "Usage: $0 <1|2> [extra arguments for dotnet test]" >&2; exit 64 ;;
esac

# The stress tests start hundreds of operations at once and block every thread of the pool on SQL Server.
MERCHELLO_TEST_DATABASE=sqlserver dotnet test src/Merchello.Tests/Merchello.Tests.csproj -c Release --no-build \
  --filter "Category!=Stress&${filter}" "${@:2}" -- RunConfiguration.TreatNoTestsAsError=true
