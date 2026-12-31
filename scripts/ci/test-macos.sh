#!/usr/bin/env bash
# Run the actual slice on its native CPU, using an isolated local profile.
set -euo pipefail
agent=$1
desktop=$2
[[ $(uname -m) == "$3" ]]
"$agent" --version
"$desktop" --version
profile=$(mktemp -d "${TMPDIR:-/tmp}/awaconnect.XXXXXXXX")
client() {
    "$agent" --data "$profile" --json "$@" >/dev/null
}
cleanup() {
    if [[ -f "$profile/ipc.json" ]]; then client stop || true; fi
    rm -rf "$profile"
}
trap cleanup EXIT
client init --name Example
client start
client status
client stop
