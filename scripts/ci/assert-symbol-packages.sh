#!/usr/bin/env bash
# Asserts that every NuGet-packable project evaluates IncludeSymbols=true and SymbolPackageFormat=snupkg.
#
# release.yml refuses to publish unless each package has a matching .snupkg. Those two properties are
# conditioned on GeneratePackageOnBuild, so they must live in src/Directory.Build.targets (imported
# after the csproj body). In src/Directory.Build.props the condition is always false, no .snupkg is
# produced, and every release run fails at the gate - this check catches that on every CI run.
#
# Usage: assert-symbol-packages.sh   (requires the .NET SDK; run from anywhere inside the repository)
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"

# Keep in sync with the expected package list in .github/workflows/release.yml
# (the StarterSite template package ships no assemblies, so it has no symbol package).
projects=(
  "Merchello"
  "Merchello.Core"
  "Merchello.Core.Sqlite"
  "Merchello.Core.SqlServer"
  "Merchello.AI"
  "Merchello.Automate"
  "Merchello.uSync"
  "Merchello.Deploy"
  "Merchello.Search"
  "Merchello.Testing"
)

failures=0

# Fail closed if any new packable .csproj under src/ is omitted from projects above.
declare -A declared_projects=()
for project in "${projects[@]}"; do
  declared_projects["${project}"]=1
done

while IFS= read -r csproj; do
  [[ -z "${csproj}" ]] && continue
  proj_name="$(basename "${csproj}" .csproj)"
  if [[ "${proj_name}" == "Merchello.StarterSite.Template" ]]; then
    continue
  fi
  if [[ -z "${declared_projects[${proj_name}]+x}" ]]; then
    echo "ERROR: Packable project '${proj_name}' (${csproj}) is missing from scripts/ci/assert-symbol-packages.sh." >&2
    failures=$((failures + 1))
  fi
done < <(grep -rl "<GeneratePackageOnBuild>true</GeneratePackageOnBuild>" "${repo_root}/src" --include="*.csproj" || true)

for project in "${projects[@]}"; do
  project_file="${repo_root}/src/${project}/${project}.csproj"
  if ! evaluated="$(dotnet msbuild "${project_file}" -nologo -p:Configuration=Release \
      -getProperty:IncludeSymbols -getProperty:SymbolPackageFormat)"; then
    echo "ERROR: Could not evaluate ${project_file}." >&2
    failures=$((failures + 1))
    continue
  fi

  # Several -getProperty switches print a JSON object; strip whitespace so the comparison is layout-independent.
  evaluated=${evaluated//[$' \t\r\n']/}
  if [[ "${evaluated}" == *'"IncludeSymbols":"true"'* && "${evaluated}" == *'"SymbolPackageFormat":"snupkg"'* ]]; then
    echo "OK: ${project} packs a .snupkg symbol package"
  else
    echo "ERROR: ${project} must evaluate IncludeSymbols=true and SymbolPackageFormat=snupkg, got ${evaluated}" >&2
    failures=$((failures + 1))
  fi
done

if (( failures > 0 )); then
  echo "ERROR: ${failures} packable project(s) would not produce a .snupkg; see src/Directory.Build.targets." >&2
  exit 1
fi
