#!/usr/bin/env bash
set -euo pipefail

expected_api=15
ref=$(git ls-remote --exit-code https://github.com/goatcorp/dalamud-distrib.git refs/heads/main)
read -r revision _ <<< "$ref"
[[ $revision =~ ^[0-9a-f]{40}$ ]]
distribution="https://raw.githubusercontent.com/goatcorp/dalamud-distrib/$revision"
version=$(curl --fail --location --retry 3 "$distribution/version" |
  jq -er '.AssemblyVersion | select(type == "string" and test("^[0-9]+(\\.[0-9]+){3}$"))')
if [[ ${version%%.*} != "$expected_api" ]]; then
  printf 'Stable Dalamud is %s. This build requires API %s.\n' "$version" "$expected_api" >&2
  exit 1
fi

archive="$RUNNER_TEMP/dalamud.zip"
curl --fail --location --retry 3 "$distribution/latest.zip" -o "$archive"
unzip -q "$archive" -d "$RUNNER_TEMP/dalamud"
printf 'api-level=%s\n' "$expected_api" >> "$GITHUB_OUTPUT"
