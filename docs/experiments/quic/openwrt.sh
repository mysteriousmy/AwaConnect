#!/usr/bin/env bash
# Called from the temporary directory created by check.sh.
set -euo pipefail
[[ -x app/QuicProbe && -f app/certs/ca.der ]]
case "$1" in
  linux-musl-x64)
    target=x86/64; cpu=max; board=pc; sys=x86_64; tty=ttyS0
    kernel_sha=e8d544aff217850dfefda7eb653ea2840660d89cccabf36bf7100dc6bb98a487
    root_sha=abfb7f4c6d9bd0be7da610ae4eff3918a64c8c4373e9128d653adc27535e8651 ;;
  linux-musl-arm64)
    target=armsr/armv8; cpu=cortex-a53; board=virt; sys=aarch64; tty=ttyAMA0
    kernel_sha=10380bc7e628ab16c5a946894b42739d8ed00eebdb41b963776e14e689ece711
    root_sha=ed4cf6fe00c0984c58f589e7f9588fcd91deff4dd354fb91610c19e962755472 ;;
  linux-musl-arm)
    target=armsr/armv7; cpu=cortex-a15; board=virt; sys=arm; tty=ttyAMA0
    kernel_sha=3f5fe9bdeba4a19679aa9cab5b31d7b1f762b3777ecb0166deb5ed3c0b412f1e
    root_sha=e934fa5941bf3c2e7c5bf45850e30d22af579b517d3d1c10d751ad227801a0d7 ;;
  *) exit 2 ;;
esac
mkdir vm
cd vm
base="https://downloads.openwrt.org/releases/25.12.7/targets/$target/openwrt-25.12.7-${target//\//-}"
curl -fsSL --retry 2 --max-time 90 "$base-generic-kernel.bin" -o kernel.bin
curl -fsSL --retry 2 --max-time 90 "$base-rootfs.tar.gz" -o rootfs.tar.gz
printf '%s  kernel.bin\n%s  rootfs.tar.gz\n' "$kernel_sha" "$root_sha" | sha256sum --check -
mkdir root
tar xzf rootfs.tar.gz --no-same-owner -C root
mkdir -p root/app/certs
cp ../app/QuicProbe root/app/
cp ../app/certs/*.{der,pk8} root/app/certs/
cat > root/qi <<'GUEST'
#!/bin/sh
export PATH='/sbin:/bin:/usr/sbin:/usr/bin'
[ "$$" -eq 1 ] && [ -f /etc/openwrt_release ] || exit 1
[ -e /dev/null ] || mknod -m 666 /dev/null c 1 3
[ -e /dev/urandom ] || mknod -m 666 /dev/urandom c 1 9
[ -e /dev/random ] || mknod -m 666 /dev/random c 1 8
[ -e /dev/zero ] || mknod -m 666 /dev/zero c 1 5
exec </dev/console >/dev/console 2>&1
mount -t proc proc /proc
mount -t sysfs sysfs /sys
mount -t tmpfs tmpfs /tmp
mkdir -p /tmp/run /tmp/home
export HOME=/tmp/home DOTNET_PROCESSOR_COUNT=2 DOTNET_EnableDiagnostics=0
ulimit -c 0
ip link set lo up
cat /etc/openwrt_release
cd /app || exit 1
./QuicProbe
echo GUEST-RESULT=$?
reboot -f
GUEST
chmod 700 root/qi
(cd root && find . -print0 | cpio --null --quiet -o --format=newc --owner=0:0 > ../initramfs.cpio)
timeout 90s "qemu-system-$sys" -machine "$board" -cpu "$cpu" -accel tcg -smp 2 -m 128 \
  -nodefaults -nic none -display none -serial stdio -monitor none -no-reboot \
  -kernel kernel.bin -initrd initramfs.cpio -append "console=$tty,115200 rdinit=/qi panic=1" \
  < /dev/null > guest.log 2>&1 || { tail -40 guest.log; exit 1; }
tr -d '\r' < guest.log > result.log
tail -26 result.log
grep -Fxq "DISTRIB_TARGET='$target'" result.log
grep -Fxq 'CS_ECHO_OK round=3' result.log
grep -Fxq 'SAME_CA_REJECTED UnpairedClient' result.log
grep -Fxq 'SAME_CA_REJECTED UnpairedServer' result.log
grep -Fxq 'PROBE_OK' result.log
grep -Fxq 'GUEST-RESULT=0' result.log
