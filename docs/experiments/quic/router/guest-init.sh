#!/bin/sh
# shellcheck shell=busybox
# Runs as PID 1 only inside the disposable OpenWrt guest.
export PATH=/sbin:/bin:/usr/sbin:/usr/bin
[ "$$" -eq 1 ] && [ -f /etc/openwrt_release ] && [ -x /app/probe ] || exit 1
[ -e /dev/console ] || mknod -m 600 /dev/console c 5 1
[ -e /dev/null ] || mknod -m 666 /dev/null c 1 3
[ -e /dev/urandom ] || mknod -m 666 /dev/urandom c 1 9
[ -e /dev/random ] || mknod -m 666 /dev/random c 1 8
[ -e /dev/zero ] || mknod -m 666 /dev/zero c 1 5
exec </dev/console >/dev/console 2>&1
mount -t proc proc /proc
mount -t sysfs sysfs /sys
mount -t tmpfs tmpfs /tmp
ulimit -c 0
ip link set lo up
cat /etc/openwrt_release
date -u
grep -E 'cpu model|CPU architecture|model name|system type' /proc/cpuinfo | head -3
chown -R 65534:65534 /app/certs
chmod 700 /app/certs
set --
if [ -f /app/peer ]; then
    insmod /lib/modules/"$(uname -r)"/mii.ko
    insmod /lib/modules/"$(uname -r)"/pcnet32.ko
    ip link set eth0 up
    ip addr add 10.0.2.15/24 dev eth0
    set -- serve
fi
start-stop-daemon -S -c nobody:nogroup -d /app -x /app/probe -- "$@"
echo GUEST-RESULT=$?
reboot -f
