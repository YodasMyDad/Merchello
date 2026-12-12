#!/usr/bin/env bash
# Fail-closed release guard used by .github/workflows/release.yml.
#
# NuGet versions are immutable, so a release may only be cut from a known release branch, and the
# version's major must match the Umbraco line that branch ships. Anything else (a commit SHA, a tag,
# a feature branch, an empty ref) is rejected instead of silently skipping the major-version check.
#
# Usage:  validate-release-ref.sh <ref> <version>
# Output: the .NET SDK channel for that release line on stdout (errors go to stderr).
# Exit:   0 = allowed, 1 = rejected, 2 = usage error.
set -euo pipefail

if [[ $# -ne 2 ]]; then
  echo "Usage: validate-release-ref.sh <ref> <version>" >&2
  exit 2
fi

ref_name="$1"
version="$2"

if ! [[ "${version}" =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$ ]]; then
  echo "ERROR: Version must be semver-like, for example 2.0.0 or 2.0.0-rc.1" >&2
  exit 1
fi

case "${ref_name}" in
  main|v17/main|refs/heads/main|refs/heads/v17/main)
    expected_major="2"
    release_line="Umbraco 17 LTS (2.x)"
    dotnet_version="10.0.x"
    ;;
  v18/main|refs/heads/v18/main)
    expected_major="3"
    release_line="Umbraco 18 (3.x)"
    dotnet_version="10.0.x"
    ;;
  v19/main|refs/heads/v19/main)
    expected_major="4"
    release_line="Umbraco 19 (4.x)"
    dotnet_version="11.0.x"
    ;;
  *)
    echo "ERROR: Ref '${ref_name}' is not a release branch. Release only from main, v17/main, v18/main, or v19/main." >&2
    exit 1
    ;;
esac

major="${version%%.*}"
if [[ "${major}" != "${expected_major}" ]]; then
  echo "ERROR: Branch '${ref_name}' ships ${release_line}, not '${version}'." >&2
  exit 1
fi

echo "${dotnet_version}"
