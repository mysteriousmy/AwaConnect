#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/../src/Admin"
flags=(--frozen-lockfile --ignore-scripts)
if [[ -n ${AWA_PNPM_STORE:-} ]]; then
    # The isolated build verifies every tarball before streaming it to pnpm.
    # Avoid a second registry metadata request for foreign-platform packages.
    flags+=(--store-dir "$AWA_PNPM_STORE" --offline --trust-lockfile)
fi
pnpm install "${flags[@]}"
pnpm run build
