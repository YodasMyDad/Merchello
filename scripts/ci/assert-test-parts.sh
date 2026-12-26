#!/usr/bin/env bash
# Fails unless the parts of run-tests.sh together are every test of the suite, each exactly once. It lists the tests
# and runs none. The `release` run is compared because it leaves nothing out; self-test.sh proves that the other runs
# have the same parts. Expects a Release build.
#
# Usage: assert-test-parts.sh
set -euo pipefail

script_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
work_dir="$(mktemp -d)"
trap 'rm -rf "${work_dir}"' EXIT

# Prints the method of every test case, one line for each case. The arguments of a theory are cut off, because some
# are different in every process. A failed listing must not count as "no tests".
list_tests() {
  "$@" > "${work_dir}/listing.log" || { cat "${work_dir}/listing.log" >&2; return 1; }
  sed -n 's/\r$//; s/^    \([^ (]*\).*$/\1/p' "${work_dir}/listing.log"
}

list_tests dotnet test src/Merchello.Tests/Merchello.Tests.csproj -c Release --no-build --list-tests \
  -- RunConfiguration.TreatNoTestsAsError=true > "${work_dir}/all.txt"
if [[ ! -s "${work_dir}/all.txt" ]]; then
  echo "ERROR: the test project lists no tests." >&2
  exit 1
fi

: > "${work_dir}/parts.txt"
numbers="$(bash "${script_dir}/run-tests.sh" parts)"
for part in ${numbers//,/}; do
  list_tests bash "${script_dir}/run-tests.sh" release "${part}" --list-tests > "${work_dir}/part.txt"
  if [[ ! -s "${work_dir}/part.txt" ]]; then
    echo "ERROR: part ${part} has no tests." >&2
    exit 1
  fi
  echo "part ${part}: $(wc -l < "${work_dir}/part.txt") test cases"
  cat "${work_dir}/part.txt" >> "${work_dir}/parts.txt"
done

sort -o "${work_dir}/all.txt" "${work_dir}/all.txt"
sort -o "${work_dir}/parts.txt" "${work_dir}/parts.txt"
if ! diff "${work_dir}/all.txt" "${work_dir}/parts.txt" > "${work_dir}/diff.txt"; then
  echo "ERROR: the parts of run-tests.sh are not every test once ('<' is in no part, '>' is in more than one):" >&2
  head -n 20 "${work_dir}/diff.txt" >&2
  exit 1
fi
echo "✓ The parts are all $(wc -l < "${work_dir}/all.txt") test cases, each once."
