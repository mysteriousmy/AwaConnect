#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
source scripts/build-environment.sh
mkdir -p artifacts/web
stage=$(mktemp -d "$PWD/artifacts/web/.publish.XXXXXXXX")
trap 'rm -rf -- "$stage"' EXIT
lock=true
[[ ${AWA_REFRESH_LOCKS:-0} == 1 ]] && lock=false
dotnet publish src/Browser -c Release -p:RestoreLockedMode="$lock" -o "$stage"
scripts/awa pack-web "$stage/wwwroot" "$stage/wwwroot.zip"
if [[ -d artifacts/web/wwwroot ]]; then mv artifacts/web/wwwroot "$stage/previous"; fi
mv "$stage/wwwroot" "$stage/wwwroot.zip" artifacts/web/
