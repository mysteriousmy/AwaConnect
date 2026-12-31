#!/usr/bin/env bash
# Consolidate the checked, matching ARM64 and x86_64 builds on a macOS runner.
set -euo pipefail
cd "$(dirname "$0")/../.."
version=$(sed -n 's|.*<Version>\([0-9.]*\)</Version>.*|\1|p' Directory.Build.props)
base="AwaConnect-$version-osx"
out="$PWD/artifacts/extra"
mkdir -p "$out"
cd artifacts/packages
for arch in x64 arm64; do
    unzip -q "$base-$arch.zip"
done
app=AwaConnect.app
universal="$base-universal"
cp -R "$base-arm64" "$universal"
for file in Contents/MacOS/AwaConnect Contents/Helpers/awaconnect; do
    bin="$universal/$app/$file"
    lipo -create -output "$bin" "$base-x64/$app/$file" "$base-arm64/$app/$file"
    lipo "$bin" -verify_arch arm64 x86_64
    chmod 755 "$bin"
    codesign --force --timestamp=none --sign - "$bin"
done
codesign --force --timestamp=none --sign - "$universal/$app"
codesign --verify --deep --strict "$universal/$app"
bash ../../scripts/ci/test-macos.sh "$universal/$app/Contents/Helpers/awaconnect" \
    "$universal/$app/Contents/MacOS/AwaConnect" "$(uname -m)"
ditto -c -k --keepParent --norsrc "$universal" "$out/$universal.zip"
mkdir dmg-root
cp -R "$universal/$app" dmg-root/
cp "$universal"/{LICENSE,THIRD-PARTY-NOTICES.txt} dmg-root/
ln -s /Applications dmg-root/Applications
hdiutil create -quiet -volname AwaConnect -srcfolder dmg-root -format UDZO "$out/$universal.dmg"
hdiutil verify "$out/$universal.dmg"
