#!/usr/bin/env bash
# Bootstrapping from a pinned SDK archive works with or without a system SDK.
# Pass "wasm-tools android" to include both optional workloads.
set -euo pipefail
cd "$(dirname "$0")/.."
[[ $(uname -s)-$(uname -m) == Linux-x86_64 ]] || { echo "This installer is for Linux x64" >&2; exit 2; }
version=11.0.101
hash=295c0ef8402bc44557afca3ec502aae5cff0fd3b0311e3aa617b15b04d5346bec039012c109fc27f116ab4db2b96f3af0846d72b38dfc5fd7d1aa2c0fc2d6c06
export DOTNET_ROOT="$PWD/.dotnet" DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE=1
export DOTNET_GENERATE_ASPNET_CERTIFICATE=0
export PATH="$DOTNET_ROOT:$PATH"
for workload; do
    case $workload in android|wasm-tools) ;; *) echo 'Expected wasm-tools or android' >&2; exit 2 ;; esac
done
if [[ -L .dotnet ]]; then echo "Refusing a linked SDK directory" >&2;exit 1;fi
if [[ ! -e .dotnet ]]; then
    stage=$(mktemp -d "$PWD/.dotnet.stage.XXXXXXXX")
    trap 'rm -rf -- "$stage"' EXIT
    archive=${AWA_SDK_ARCHIVE:-"$stage/SDK.tar.gz"}
    if [[ -z ${AWA_SDK_ARCHIVE:-} ]]; then
        curl --fail --silent --show-error --location --proto '=https' --retry 2 --max-time 600 \
          "https://builds.dotnet.microsoft.com/dotnet/Sdk/$version/dotnet-sdk-$version-linux-x64.tar.gz" -o "$archive"
    fi
    [[ $(sha512sum < "$archive" | cut -d' ' -f1) == "$hash" ]] || { echo "Invalid SDK archive" >&2; exit 1; }
    mkdir "$stage/sdk"
    tar -xzf "$archive" --no-same-owner -C "$stage/sdk"
    mv -T "$stage/sdk" .dotnet
fi
if [[ ! -x .dotnet/dotnet || ! -d .dotnet/sdk/$version || $(.dotnet/dotnet --version) != "$version" ]];then
    echo 'Another SDK directory exists. Back it up before installing the pinned version.' >&2
    exit 1
fi
.dotnet/dotnet --version
if (( $# ));then
    .dotnet/dotnet workload install "$@" --version 11.0.101.2 --source "${AWA_WORKLOAD_FEED:-https://api.nuget.org/v3/index.json}"
    installed=$(.dotnet/dotnet workload list)
    echo "$installed"
    for workload; do
        grep -Eq "^[[:space:]]*${workload}[[:space:]]+" <<<"$installed" || {
            echo "Workload missing after installation: $workload" >&2
            exit 1
        }
    done
fi
