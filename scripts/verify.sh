#!/usr/bin/env bash
# Operator-invoked checks only. No installation, signing or publishing.
set -euo pipefail
cd "$(dirname "$0")/.."
umask 077
ulimit -c 0
source scripts/build-environment.sh
if [[ $(uname -sm) != 'Linux x86_64' || $EUID == 0 ]]; then
    echo 'Use an ordinary Linux x64 account on a trusted source tree.' >&2
    exit 2
fi
export AWS_LC_SYS_USE_SYSTEM=0
isolate=(unshare --user --map-root-user --net --pid --fork --kill-child --mount-proc)
require_tools() {
    local tool
    for tool; do
        if ! command -v "$tool" >/dev/null; then
            echo "Missing command: $tool" >&2
            exit 2
        fi
    done
}
peers() {
    require_tools dotnet ip unshare flock
    scripts/lab --list >/dev/null
    export AWA_SERVER_EXE="$PWD/artifacts/linux-x64/server/awaconnect-server"
    export AWA_AGENT="$PWD/artifacts/linux-x64/agent/awaconnect"
    export AWA_RUST_AGENT="$PWD/target/release/awaconnect"
    for program in "$AWA_SERVER_EXE" "$AWA_AGENT" "$AWA_RUST_AGENT"; do
        if [[ ! -x $program ]]; then
            echo "Missing $program. Build the Linux release and Rust agent first (docs/build.md)." >&2
            exit 2
        fi
    done
}
isolated_run() {
    "${isolate[@]}" bash -ec 'ip link set lo up; exec "$@"' -- "$@" </dev/null
}
net_test() {
    printf 'Network check %s\n' "$*"
    isolated_run scripts/lab "$@"
}
network_checks() {
    local n=$1 mode
    peers
    require_tools nft tc nsenter mount
    for mode in public single dual stacked rewrite restart; do
        net_test topology "$mode" --count "$n" --cold "$n"
    done
    local fallback_limit=()
    if (( n >= 100 )); then fallback_limit=(--max-cold-p95-ms 900); fi
    for mode in dependent stacked-dependent blocked; do
        net_test topology "$mode" --count "$n" --cold "$n" "${fallback_limit[@]}"
    done
    # Verify two initial probe timeouts with actual packet loss. Check the
    # latency distribution only in the larger matrix, not on a single boot.
    if (( n >= 100 )); then
        net_test handshake --count "$n" --drop 3 --max-channel-ms 800
    else
        net_test handshake --count "$n" --drop 3
    fi
    net_test topology disabled
    net_test topology cut --count "$n"
    net_test topology dual --cold "$n" --count 3 --delay 8 --peer-delay 40 --max-cold-p95-ms 300
    net_test overlap --count "$n"
    net_test dualstack --attempts "$n"
    net_test retry
    net_test retry --fixed
    net_test udp_quality --loss 10 --count 256 --idle
    net_test outage blackout --count "$n" --spread
    net_test outage roam --count "$n" --spread
    net_test outage revoke
    net_test outage unplug --count "$n" --spread --max-recovery-ms 2000
    net_test outage unplug --count "$n" --spread --max-recovery-ms 2000 --rust
}
datagram_checks() {
    peers
    require_tools nft tc nsenter ethtool
    local seed path
    for seed in 101 307 503 709 907; do
        for path in direct relay; do
            local options=(--gateway --warm-delay --path "$path" --seed "$seed" --count 256)
            net_test udp_quality "${options[@]}" --delay 20 --loss 0
            net_test udp_quality "${options[@]}" --delay 50 --loss 0.5 --duplicate 3 --reorder 25
            net_test udp_quality "${options[@]}" --delay 50 --loss 10
        done
    done
}
latency_checks() {
    peers
    require_tools nft tc nsenter
    local delay mode
    for delay in 0 10 35; do
        for mode in direct relay; do
            net_test latency --path "$mode" --edge-ms "$delay" --count 100 --messages 100
        done
    done
    net_test latency --network blocked --path auto --edge-ms 10 --count 100 --messages 100
}
mixed_checks() {
    peers
    require_tools nft tc nsenter ethtool
    local i j mode
    local modes=(cubic bbr relay)
    for ((i=0; i<6; i++)); do
        for ((j=0; j<3; j++)); do
            mode=${modes[$(((i+j)%3))]}
            if [[ $mode == relay ]]; then
                net_test competing --path relay
            else
                net_test competing --path direct --congestion "$mode"
            fi
        done
    done
}
if (( $# > 1 )); then echo "Select one group at a time." >&2; exit 2; fi
case ${1:-unit} in
    unit)
        require_tools cargo rustc dotnet
        cargo fmt --all -- --check
        cargo clippy --workspace --locked --all-targets -- -D warnings
        cargo test --workspace --locked
        dotnet test tests/AwaConnect.Tests -c Release -p:RestoreLockedMode=true
        ;;
    integration)
        peers
        require_tools age age-keygen
        export AWA_AGE
        AWA_AGE=$(command -v age)
        # Keep each fixture in a fresh user, process and network namespace.
        mapfile -t suites < <(scripts/lab --list | grep '^test_')
        (( ${#suites[@]} > 0 ))
        for suite in "${suites[@]}"; do
            net_test "$suite"
        done
        net_test restarts
        scripts/demo.sh --check
        scripts/lab quickstart
        ;;
    mesh)
        peers
        require_tools nft nsenter ping
        net_test mesh
        net_test household
        net_test virtual_links
        net_test withdrawal
        ;;
    personal)
        peers
        require_tools nft nsenter
        net_test test_personal
        net_test connection_health
        net_test session_recovery
        net_test relay_catalog
        net_test peer_updates
        net_test console
        net_test carriers --quic
        net_test no_udp
        net_test assistant_node
        net_test ipv4_discovery
        net_test rediscovery
        for protocol in PCP NAT-PMP 'UPnP IGD'; do
            net_test gateway "$protocol"
        done
        ;;
    personal-soak)
        peers
        net_test personal_outage
        ;;
    network) network_checks 1 ;;
    traversal)
        peers
        require_tools nft tc nsenter
        for scenario in ordinary primary paired second restricted fixed relay; do net_test traversal "$scenario"; done
        net_test traversal cross --app
        net_test traversal cross --app --partial
        net_test traversal cooldown --app --retries 0
        net_test traversal cooldown --app --cancel
        net_test traversal paired --app --reconnect stale --retries 0
        net_test traversal paired --retry --reconnect stale --retries 2
        net_test traversal paired --app --reconnect cooling --retries 1
        net_test traversal paired --retry --reconnect cooling --retries 0
        net_test traversal second --retry
        net_test traversal restricted --retry
        net_test traversal second --app --misses 2
        net_test traversal restricted --app --retries 0
        net_test traversal restricted --app --retries 0 --random-home
        net_test traversal mobile --app --single-observer --both --random-home --sharing 2048 --measure
        net_test traversal mobile --app --single-observer --sharing 2048 --measure
        for layer in home carrier both; do
            net_test topology stacked-random --random-home --lease "$layer" --count 1 --parallel
        done
        net_test traversal restricted --app --cancel
        # Real independent pairing. No center, public observer or actual device.
        net_test pair_traversal plain source --qr --app --reopen --require quic
        net_test pair_traversal plain source --qr --app --fixed --qr-timeout-ms 1800 --require failed
        net_test pair_traversal auto paired --app --concurrent --reopen --revoke --require quic
        net_test pair_traversal auto paired --app --addresses --export-first --swap --require quic
        # Reuse existing listeners across an address refresh. Freeze new UDP
        # flows after the first echo and exercise all three media channels.
        net_test pair_traversal auto paired --app --addresses --existing-share --stream-seconds 3 --require quic
        net_test pair_traversal auto blocked --app --transport auto --tcp-observer --revoke --require tcp
        net_test pair_traversal auto blocked --app --transport auto --tcp-observer --one-sided --require failed
        net_test pair_traversal helper paired --interactive --cli --misses 1 --require quic
        net_test pair_traversal helper paired --interactive --misses 1 --retries 0 --require failed
        net_test pair_traversal helper restricted --app --transport auto --concurrent --reopen --revoke --require tcp
        net_test pair_traversal helper scrambled --app --transport auto --retries 0 --require failed
        for protocol in PCP NAT-PMP 'UPnP IGD'; do net_test gateway "$protocol" --upstream; done
        for mode in public-dependent one-dependent stacked stacked-rewrite dependent stacked-dependent \
                stacked-random stacked-v6 stacked-v6-filtered stacked-tcp stacked-no-udp stacked-random-tcp; do
            net_test topology "$mode" --count 1 --cold 5
        done
        for mode in stacked-v6 stacked-tcp stacked-no-udp; do
            net_test topology "$mode" --count 3 --parallel
        done
        ;;
    matrix) network_checks 100 ;;
    datagrams) datagram_checks ;;
    streaming)
        peers
        require_tools tc nft nsenter ethtool
        stream=(--feedback --ipv6 --limit 512 --key 240 --seconds 8 --loss 0.6)
        net_test stream_quality "${stream[@]}" --raw --min-percent 90
        net_test stream_quality "${stream[@]}" --reports --min-percent 90
        net_test stream_quality "${stream[@]}" --reports --initial-delay 9 --delay 17 --min-percent 90
        net_test stream_quality "${stream[@]}" --reports --delay 9 --delay-step 8 --min-percent 80
        net_test stream_quality "${stream[@]}" --reports --dip 6000 --min-percent 70
        ;;
    latency) latency_checks ;;
    mixed) mixed_checks ;;
    performance)
        peers
        require_tools tc nsenter ethtool
        net_test gigabit --cold 100 --count 100 --trials 5 --mib 128 --check
        ;;
    desktop)
        peers
        require_tools cc xvfb-run Xvfb xauth xdotool pgrep
        isolated_run tests/ui/desktop.sh --observe "${AWA_DESKTOP_TEST_SECONDS:-0}"
        ;;
    web)
        peers
        require_tools node
        export AWA_WEB_ROOT="$PWD/artifacts/web/wwwroot"
        export PLAYWRIGHT_BROWSERS_PATH="${PLAYWRIGHT_BROWSERS_PATH:-${XDG_CACHE_HOME:-$HOME/.cache}/ms-playwright}"
        tmp=$(mktemp -d)
        trap 'rm -rf -- "$tmp"' EXIT
        unset DISPLAY XAUTHORITY WAYLAND_DISPLAY WAYLAND_SOCKET NIRI_SOCKET XDG_ACTIVATION_TOKEN
        unset SESSION_MANAGER AT_SPI_BUS_ADDRESS XDG_CURRENT_DESKTOP DESKTOP_SESSION SWAYSOCK
        export HOME="$tmp" XDG_CONFIG_HOME="$tmp/config" XDG_CACHE_HOME="$tmp/cache"
        export XDG_RUNTIME_DIR="$tmp/runtime" XDG_DATA_HOME="$tmp/data" LIBGL_ALWAYS_SOFTWARE=1
        mkdir -m 700 "$XDG_RUNTIME_DIR"
        export DBUS_SESSION_BUS_ADDRESS=unix:path=/nonexistent
        isolated_run node tests/ui/center.mjs
        isolated_run node tests/ui/personal.mjs
        isolated_run node tests/ui/pairing.mjs
        isolated_run node tests/ui/pairing.mjs --mixed
        isolated_run node tests/ui/pairing.mjs --mixed --discovery
        isolated_run node tests/ui/pairing.mjs --appearance
        AWA_TEST_DEFAULT_START=1 isolated_run node tests/ui/setup.mjs
        isolated_run node tests/ui/console.mjs
        ;;
    release)
        require_tools dotnet minisign
        scripts/awa --help >/dev/null
        dotnet test tests/AwaConnect.Build.Tests -c Release -p:RestoreLockedMode=true
        ;;
    *)
        echo "Usage: $0 [unit|integration|mesh|personal|personal-soak|network|traversal|matrix|datagrams|streaming|latency|mixed|performance|desktop|web|release]" >&2
        exit 2
        ;;
esac
