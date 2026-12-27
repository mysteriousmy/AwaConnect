#!/usr/bin/env bash
# Invoked in the temporary workspace by check.sh.
set -euo pipefail
target=$1
mode=$2
[[ -x root/app/probe && -x root/qi && -d root/app/certs ]]
case "$target" in
  malta/be)    sys=mips;    cpu=24Kc;       board=malta; tty=ttyS0 ;;
  malta/le)    sys=mipsel;  cpu=24Kc;       board=malta; tty=ttyS0 ;;
  x86/generic) sys=i386;    cpu=qemu32;     board=pc;    tty=ttyS0 ;;
  x86/64)      sys=x86_64;  cpu=max;        board=pc;    tty=ttyS0 ;;
  armsr/armv7) sys=arm;     cpu=cortex-a15; board=virt;  tty=ttyAMA0 ;;
  armsr/armv8) sys=aarch64; cpu=cortex-a53; board=virt;  tty=ttyAMA0 ;;
  *) exit 2 ;;
esac
if [[ "$board" == malta ]]; then
  ram=64
  kernel=(*-vmlinux.elf)
  truncate -s 42M guest.img
  mkfs.ext4 -F -q -m 0 -d root guest.img
  disk=(-drive "file=guest.img,if=ide,index=0,format=raw,snapshot=on")
  init="root=/dev/sda rootwait rootfstype=ext4 rw init=/qi"
else
  ram=128
  kernel=(*-generic-kernel.bin)
  (cd root && find . -print0 | cpio --null --quiet -o --format=newc --owner=0:0 > ../initramfs.cpio)
  disk=(-initrd initramfs.cpio)
  init=rdinit=/qi
fi
nic=none
if [[ "$mode" == peer ]]; then
  # Only touch interfaces in a new, unprivileged, loopback-only namespace.
  [[ $EUID -eq 0 && $(awk 'NR==1{print $2}' /proc/self/uid_map) != 0 ]]
  [[ $(ip -o link show | awk -F': ' '{print $2}') == lo ]]
  ip link set dev lo up
  ip tuntap add dev mipslab mode tap
  ip addr add 10.0.2.1/24 dev mipslab
  ip link set dev mipslab up
  nic=tap,model=pcnet,ifname=mipslab,script=no,downscript=no
fi
: >guest.log
timeout 70s "qemu-system-$sys" -machine "$board" -cpu "$cpu" -accel tcg -smp 1 -m "$ram" \
  -nodefaults -nic "$nic" -display none -serial stdio -monitor none -no-reboot \
  -kernel "${kernel[0]}" "${disk[@]}" -append "console=$tty,115200 $init panic=1" \
  < /dev/null > guest.log 2>&1 &
vm=$!
host_status=0
if [[ "$mode" == peer ]]; then
  for ((i = 0; i < 500; i++)); do
    if grep -q 'READY 10.0.2.15:41454' guest.log || ! kill -0 "$vm" 2>/dev/null; then break; fi
    sleep 0.05
  done
  if grep -q 'READY 10.0.2.15:41454' guest.log; then
    (cd host && timeout 35s ./QuicProbe 41454) || host_status=$?
  else
    host_status=1
  fi
fi
wait "$vm" || { tail -35 guest.log; exit 1; }
tr -d '\r' < guest.log > result.log
tail -26 result.log
grep -Fxq "DISTRIB_TARGET='$target'" result.log
grep -Fxq 'GUEST-RESULT=0' result.log
grep -Eq '^Uid:[[:space:]]+65534[[:space:]]+65534[[:space:]]' result.log
if [[ "$mode" == peer ]]; then
  [[ $host_status -eq 0 ]]
  grep -Fxq RUST_PEER_OK result.log
else
  [[ $(grep -c '^VERIFIED 0 ' result.log) -eq 3 ]]
  grep -Fxq 'VERIFIED 1 -1' result.log
  grep -Fxq 'VERIFIED 2 -2' result.log
  grep -Fxq RUST_ONLY_OK result.log
fi
