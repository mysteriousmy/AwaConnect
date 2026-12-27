#!/usr/bin/env bash
# Cache pinned 25.12.7 kernels, root filesystems and C toolchains.
set -euo pipefail
cd "$(dirname "$0")/../.."
sums="$PWD/docs/experiments/quic/router/SHA256SUMS"
base=$(realpath -m "${OPENWRT_ARCHIVES:-$PWD/artifacts/openwrt/cache}")
if (( $# == 0 )); then set -- malta/be malta/le x86/generic x86/64 armsr/armv7 armsr/armv8; fi
for target;do
  case "$target" in
    malta/be|malta/le|x86/generic|x86/64|armsr/armv7|armsr/armv8) ;;
    *) echo "Unsupported OpenWrt target" >&2;exit 2 ;;
  esac
  spec=${target/\//-}
  path="$base/$spec"
  mkdir -p "$path"
  count=0
  while read -r hash entry;do
    name=${entry#\*}
    [[ $name =~ ^openwrt-[A-Za-z0-9._+-]+$ && $hash =~ ^[0-9a-f]{64}$ ]] || exit 1
    if [[ ! -e "$path/$name" ]];then
      temp=$(mktemp "$path/.fetch.XXXXXXXX")
      trap 'rm -f -- "$temp"' EXIT
      curl --fail --silent --show-error --location --proto '=https' --max-time 300 --retry 2 \
        "https://downloads.openwrt.org/releases/25.12.7/targets/$target/$name" -o "$temp"
      [[ $(sha256sum < "$temp" | cut -d' ' -f1) == "$hash" ]] || exit 1
      mv "$temp" "$path/$name"
      trap - EXIT
    fi
    [[ ! -L "$path/$name" && $(sha256sum < "$path/$name" | cut -d' ' -f1) == "$hash" ]] ||
      { echo "Invalid $name in cache" >&2;exit 1; }
    ((count+=1))
  done < <(awk -v id="25.12.7-$spec" 'index($2,id "-") || index($2,id "_")' "$sums")
  [[ $count == 3 ]] || { echo "Missing digests for $target" >&2; exit 1; }
  echo "$target verified"
done
