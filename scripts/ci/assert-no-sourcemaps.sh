#!/usr/bin/env bash
# Fails when a directory tree or a NuGet package (.nupkg / zip) contains any .js.map source map.
# Used by .github/workflows/ci.yml (frontend build output) and release.yml (packed Merchello nupkg).
#
# The file listing is captured into a variable before it is inspected. Never pipe it into
# `grep -q`: under `set -o pipefail` the early-exiting reader kills the producer with SIGPIPE (141),
# the pipeline reports failure, and an `if producer | grep -q ...` guard then takes the "no maps"
# branch in exactly the many-maps case it exists for.
#
# Usage: assert-no-sourcemaps.sh <directory-or-nupkg>
# Exit:  0 = no source maps, 1 = source maps found, 2 = usage error or the target could not be read.
set -euo pipefail

if [[ $# -ne 1 || -z "$1" ]]; then
  echo "Usage: assert-no-sourcemaps.sh <directory-or-nupkg>" >&2
  exit 2
fi

target="$1"

if [[ -d "${target}" ]]; then
  if ! entries="$(find "${target}" -type f -name '*.js.map')"; then
    echo "ERROR: Could not scan directory '${target}' for .js.map files." >&2
    exit 2
  fi
elif [[ -f "${target}" ]]; then
  if ! entries="$(unzip -Z1 "${target}")"; then
    echo "ERROR: Could not list the contents of package '${target}'." >&2
    exit 2
  fi
else
  echo "ERROR: '${target}' is neither a directory nor a package file; cannot verify source maps." >&2
  exit 2
fi

maps=()
while IFS= read -r entry; do
  entry="${entry%$'\r'}"
  if [[ "${entry}" == *.js.map ]]; then
    maps+=("${entry}")
  fi
done <<< "${entries}"

if (( ${#maps[@]} > 0 )); then
  echo "ERROR: ${target} unexpectedly contains ${#maps[@]} .js.map source map file(s), for example:" >&2
  printf '  %s\n' "${maps[@]:0:10}" >&2
  exit 1
fi

echo "OK: zero .js.map files in ${target}"
