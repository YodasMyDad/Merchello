#!/usr/bin/env bash
# Fails when `dotnet list ... package --vulnerable --include-transitive --format json` reports any
# High or Critical vulnerability in either top-level or transitive packages.
#
# Parsing the structured JSON output avoids the text-table column mismatch where top-level packages
# include Requested + Resolved columns (and ranges with spaces like `[17.4.0, 18.0.0)`) while
# transitive packages omit Requested.
#
# Usage:
#   assert-no-high-vulnerabilities.sh [solution-or-project-path]
#   assert-no-high-vulnerabilities.sh --json-file <path-to-dotnet-list-json>
#
# Exit:
#   0 = zero High/Critical vulnerabilities found
#   1 = one or more High/Critical vulnerabilities found
#   2 = usage error, command failure, or invalid JSON payload
set -euo pipefail

mode="dotnet"
target="src/Merchello.sln"

if [[ $# -eq 0 ]]; then
  :
elif [[ $# -eq 1 ]]; then
  if [[ "$1" == "--json-file" ]]; then
    echo "Usage: assert-no-high-vulnerabilities.sh [--json-file <path> | <solution-or-project>]" >&2
    exit 2
  fi
  target="$1"
elif [[ $# -eq 2 && "$1" == "--json-file" ]]; then
  mode="file"
  target="$2"
else
  echo "Usage: assert-no-high-vulnerabilities.sh [--json-file <path> | <solution-or-project>]" >&2
  exit 2
fi

if [[ "${mode}" == "file" ]]; then
  if [[ ! -f "${target}" ]]; then
    echo "ERROR: JSON file '${target}' does not exist." >&2
    exit 2
  fi
  json_payload="$(cat "${target}")"
else
  if ! json_payload="$(dotnet list "${target}" package --vulnerable --include-transitive --format json)"; then
    echo "ERROR: 'dotnet list ${target} package --vulnerable --include-transitive --format json' failed." >&2
    exit 2
  fi
fi

parse_with_jq() {
  jq -er '
    if type != "object" or (.projects | type) != "array" then
      error("Invalid dotnet list JSON payload: missing top-level projects array")
    else
      [
        .projects[]
        | .path as $proj
        | (.frameworks // [])[]
        | (
            ((.topLevelPackages // []) | map(. + {scope: "top-level"}))
            + ((.transitivePackages // []) | map(. + {scope: "transitive"}))
          )[]
        | .id as $id
        | (.resolvedVersion // .requestedVersion // "unknown") as $ver
        | .scope as $scope
        | (.vulnerabilities // [])[]
        | ((.severity // "") | ascii_downcase) as $sev
        | select($sev == "high" or $sev == "critical")
        | "\($proj): \($id) \($ver) (\($scope)) [\(.severity)] \(.advisoryurl // .advisoryUrl // "")"
      ]
      | .[]
    end
  '
}

parse_with_python() {
  local py_cmd="$1"
  "${py_cmd}" -c '
import json, sys

try:
    data = json.load(sys.stdin)
except Exception as exc:
    sys.stderr.write(f"ERROR: Failed to parse NuGet audit JSON: {exc}\n")
    sys.exit(2)

if not isinstance(data, dict) or not isinstance(data.get("projects"), list):
    sys.stderr.write("ERROR: Invalid dotnet list JSON payload: missing top-level projects array.\n")
    sys.exit(2)

hits = []
for proj in data["projects"]:
    proj_path = proj.get("path", "<unknown>")
    for fw in proj.get("frameworks") or []:
        for scope, key in (("top-level", "topLevelPackages"), ("transitive", "transitivePackages")):
            for pkg in fw.get(key) or []:
                pkg_id = pkg.get("id", "<unknown>")
                ver = pkg.get("resolvedVersion") or pkg.get("requestedVersion") or "unknown"
                for vuln in pkg.get("vulnerabilities") or []:
                    sev = str(vuln.get("severity") or "")
                    if sev.lower() in ("high", "critical"):
                        url = vuln.get("advisoryurl") or vuln.get("advisoryUrl") or ""
                        hits.append(f"{proj_path}: {pkg_id} {ver} ({scope}) [{sev}] {url}".rstrip())

for hit in hits:
    print(hit)
'
}

hits=""
if command -v jq > /dev/null 2>&1; then
  if ! printf '%s' "${json_payload}" | jq -e 'type == "object" and (.projects | type) == "array"' > /dev/null 2>&1; then
    echo "ERROR: Invalid dotnet list JSON payload: missing top-level projects array." >&2
    exit 2
  fi
  hits="$(printf '%s' "${json_payload}" | parse_with_jq || true)"
else
  py_cmd=""
  for candidate in python3 python; do
    if command -v "${candidate}" > /dev/null 2>&1 && "${candidate}" --version > /dev/null 2>&1; then
      py_cmd="${candidate}"
      break
    fi
  done
  if [[ -z "${py_cmd}" ]]; then
    echo "ERROR: Neither jq nor python3/python is available to parse NuGet vulnerability JSON." >&2
    exit 2
  fi
  rc=0
  hits="$(printf '%s' "${json_payload}" | parse_with_python "${py_cmd}")" || rc=$?
  if [[ "${rc}" -ne 0 ]]; then
    exit "${rc}"
  fi
fi

if [[ -n "${hits}" ]]; then
  echo "ERROR: High or Critical vulnerable NuGet package(s) detected:" >&2
  echo "${hits}" >&2
  exit 1
fi

echo "OK: Zero High or Critical NuGet package vulnerabilities detected."
