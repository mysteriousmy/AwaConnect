#!/usr/bin/env bash
# Use a local debug signature by default. CI exports an aligned unsigned APK only.
set -euo pipefail
cd "$(dirname "$0")/.."
source scripts/build-environment.sh
rid=${1:-android-arm64}
case "$rid" in
  android-arm64|android-x64) ;;
  *) echo 'Expected android-arm64 or android-x64' >&2; exit 2 ;;
esac
: "${ANDROID_HOME:?Set ANDROID_HOME first}"
: "${JAVA_HOME:?Set JAVA_HOME to a supported JDK}"
ndk=${ANDROID_NDK_HOME:-$ANDROID_HOME/ndk/28.2.13676358}
tools="$ANDROID_HOME/build-tools/${AWA_ANDROID_BUILD_TOOLS:-37.0.0}"
export PATH="$JAVA_HOME/bin:$PATH"
[[ -x "$tools/aapt" && -x "$tools/zipalign" && -x "$tools/apksigner" ]] || {
  echo "Missing Android build tools in $tools" >&2; exit 1;
}
release=false
case "${AWA_ANDROID_RELEASE:-0}" in
  1) release=true ;;
  0) ;;
  *) echo 'AWA_ANDROID_RELEASE must be 0 or 1' >&2; exit 2 ;;
esac
lock=true
bundle=true
[[ ${AWA_REFRESH_LOCKS:-0} == 1 ]] && lock=false
[[ ${AWA_WITH_WEB:-1} == 0 ]] && bundle=false
if [[ $bundle == true && ! -s artifacts/web/wwwroot.zip ]];then
  echo 'Run scripts/build-web.sh first, or use AWA_WITH_WEB=0' >&2; exit 2
fi
scripts/build-android-core.sh "$rid"
out="$PWD/artifacts/android/${rid#android-}"
package=mobile
[[ $release == true ]] && package=client
dotnet publish src/Android -p:AwaAndroidRelease="$release" -c Release -p:RuntimeIdentifier="$rid" \
    -p:BundleWebConsole="$bundle" -p:RestoreLockedMode="$lock" \
    -p:AndroidSdkDirectory="$ANDROID_HOME" -p:JavaSdkDirectory="$JAVA_HOME" \
    -p:AndroidNdkDirectory="$ndk" -o "$out/$package"
if [[ "$release" == true ]]; then
    apk="$out/awaconnect-$rid-unsigned.apk"
    "$tools/zipalign" -f -P 16 4 "$out/client/org.awaconnect.client.apk" "$apk"
    scripts/awa check-apk "$apk" "$rid" --web "$bundle" --mode unsigned
else
    apk="$out/mobile/org.awaconnect.mobile-Signed.apk"
    scripts/awa check-apk "$apk" "$rid" --web "$bundle"
    install -m 644 "$apk" "$out/org.awaconnect.mobile-Signed.apk"
fi
