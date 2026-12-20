#!/usr/bin/env bash
# Verifies Umbraco Marketplace manifest hygiene and byte-for-byte README parity across all packages.
#
# Rules enforced (from AGENTS.md):
#   1. Never add a root umbraco-marketplace.json (overrides all package-specific manifests sharing repo URL).
#   2. Every umbraco-marketplace-readme-umbraco.community.merchello*.md at repo root must exist and match
#      its corresponding src/Merchello*/README.md byte-for-byte.
#
# Usage: assert-marketplace-parity.sh [repo-root]
set -euo pipefail

repo_root="${1:-$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)}"

if [[ ! -d "${repo_root}" ]]; then
  echo "ERROR: Repository root '${repo_root}' does not exist." >&2
  exit 2
fi

if [[ -f "${repo_root}/umbraco-marketplace.json" ]]; then
  echo "ERROR: Root umbraco-marketplace.json must not exist (overrides package-specific manifests)." >&2
  exit 1
fi

declare -A expected_pairs=(
  ["umbraco-marketplace-readme-umbraco.community.merchello.md"]="src/Merchello/README.md"
  ["umbraco-marketplace-readme-umbraco.community.merchello.ai.md"]="src/Merchello.AI/README.md"
  ["umbraco-marketplace-readme-umbraco.community.merchello.automate.md"]="src/Merchello.Automate/README.md"
  ["umbraco-marketplace-readme-umbraco.community.merchello.search.md"]="src/Merchello.Search/README.md"
)

failures=0

# Ensure every marketplace README in repo root is registered in expected_pairs.
shopt -s nullglob
for readme_path in "${repo_root}"/umbraco-marketplace-readme-*.md; do
  readme_name="$(basename "${readme_path}")"
  if [[ -z "${expected_pairs[${readme_name}]+x}" ]]; then
    echo "ERROR: Unmapped marketplace README '${readme_name}'. Add it to scripts/ci/assert-marketplace-parity.sh." >&2
    failures=$((failures + 1))
  fi
done
shopt -u nullglob

# Verify every expected pair exists and matches byte-for-byte.
checked=0
for marketplace_readme in "${!expected_pairs[@]}"; do
  package_readme="${expected_pairs[${marketplace_readme}]}"
  left="${repo_root}/${marketplace_readme}"
  right="${repo_root}/${package_readme}"

  if [[ ! -f "${left}" ]]; then
    echo "ERROR: Missing marketplace README '${marketplace_readme}'." >&2
    failures=$((failures + 1))
    continue
  fi
  if [[ ! -f "${right}" ]]; then
    echo "ERROR: Missing package README '${package_readme}'." >&2
    failures=$((failures + 1))
    continue
  fi

  if ! cmp -s "${left}" "${right}"; then
    echo "ERROR: README drift detected: '${marketplace_readme}' != '${package_readme}'." >&2
    failures=$((failures + 1))
  else
    checked=$((checked + 1))
  fi
done

if (( failures > 0 )); then
  exit 1
fi

echo "OK: Verified no root umbraco-marketplace.json and byte-for-byte README parity across all ${checked} pairs."
