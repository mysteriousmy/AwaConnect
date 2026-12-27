#!/usr/bin/env bash
# Make and inspect Arch packages offline from the corresponding release tarballs.
set -euo pipefail
cd "$(dirname "$0")/../.."
dir=$PWD/artifacts
mkdir -p "$dir/extra"
image=archlinux@sha256:77c25013573c376b92eb96021aa0e2920d7430c0cb81c44dcfe98838d4b05b4a
version=$(sed -n 's|.*<Version>\([0-9.]*\)</Version>.*|\1|p' Directory.Build.props)
base="AwaConnect-$version-linux"
sha(){ sha256sum "$dir/packages/$base-$1.tar.gz" | cut -d ' ' -f 1; }
sed -e "s/@VERSION@/$version/g" -e "s/@ARM64@/$(sha arm64)/g" -e "s/@X64@/$(sha x64)/g" \
    scripts/deploy/linux/PKGBUILD.in > "$dir/PKGBUILD"
docker run --rm -i --network none -v "$dir/PKGBUILD:/recipe:ro" \
    -v "$dir/packages:/downloads:ro" -v "$dir/extra:/result" \
    -e BASE="$base" -e BUILDER="$(id -u):$(id -g)" "$image" bash -se <<'BUILD'
for arch in x86_64 aarch64; do
    rid=x64
    if [[ $arch == aarch64 ]]; then rid=arm64; fi
    work=$(mktemp -d)
    cd "$work"
    cp /recipe PKGBUILD
    cp /downloads/"$BASE-$rid.tar.gz" .
    sed "s/^CARCH=.*/CARCH=$arch/" /etc/makepkg.conf > config
    chown -R nobody:nobody "$work"
    runuser -u nobody -- env HOME="$work" makepkg --config "$work/config" --nodeps --noconfirm --nosign --nocheck
    src=(awaconnect-bin-*-"$arch".pkg.tar.zst)
    bsdtar -xOf "${src[0]}" .PKGINFO | grep -Fx "arch = $arch"
    bsdtar -tf "${src[0]}" > names
    grep -Fx opt/awaconnect/client/agent/awaconnect names
    grep -Fx opt/awaconnect/client/desktop/AwaConnect names
    cp "${src[0]}" "/result/${src[0]}"
    chown "$BUILDER" "/result/${src[0]}"
done
BUILD
