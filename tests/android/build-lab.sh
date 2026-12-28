#!/usr/bin/env bash
# Isolated build only. run-as is used by tests/AwaConnect.Lab/AndroidPeer.cs, and is
# intentionally unavailable in scripts/build-android.sh output.
set -euo pipefail
cd "$(dirname "$0")/../.."
source scripts/build-environment.sh
: "${ANDROID_HOME:?Set ANDROID_HOME}"
: "${JAVA_HOME:?Set JAVA_HOME}"
export PATH="$JAVA_HOME/bin:$PATH"
ndk=${ANDROID_NDK_HOME:-$ANDROID_HOME/ndk/28.2.13676358}
out=${1:?New output directory outside this checkout}
[[ ! -e $out && ! -L $out && $(realpath -m "$out") != "$PWD"/* ]] ||
  { echo 'Use a new directory outside this checkout' >&2; exit 2; }
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
tar --exclude=obj --exclude=bin -cf - Directory.Build.props global.json \
  src/Protocol/WireFormat.cs src/Android src/UI src/Browser/wwwroot/fonts src/Native \
  src/Agent/AgentRuntime.cs src/Core/src/mesh/exit-exclusions.txt artifacts/web/wwwroot.zip \
  artifacts/android/libs/x86_64/libawaconnect_core.so | tar -C "$work" -xf -
sed -i 's/<application android:label=/<application android:debuggable="true" android:label=/' \
  "$work/src/Android/Properties/AndroidManifest.xml"
(
  cd "$work"
  dotnet publish src/Android -c Release -p:RuntimeIdentifier=android-x64 \
    -p:RestoreLockedMode=true -p:BundleWebConsole=true -p:AndroidNdkDirectory="$ndk" \
    -p:AndroidSdkDirectory="$ANDROID_HOME" -p:JavaSdkDirectory="$JAVA_HOME" -o "$work/build"
)
apk="$work/build/org.awaconnect.mobile-Signed.apk"
details=$("$ANDROID_HOME/build-tools/${AWA_ANDROID_BUILD_TOOLS:-37.0.0}/aapt" dump badging "$apk")
[[ $details == *application-debuggable* && $details == *"native-code: 'x86_64'"* ]]
mkdir -m 700 "$out"
install -m 600 "$apk" "$out/awaconnect-lab.apk"
echo "Disposable emulator only. Built $out/awaconnect-lab.apk"
