#!/bin/sh
# shellcheck shell=busybox
# PID 1 inside a disposable OpenWrt virtual machine only.
export PATH=/sbin:/bin:/usr/sbin:/usr/bin
[ "$$" -eq 1 ] && [ -f /etc/openwrt_release ] && [ -f /app/run.sh ] || exit 1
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
date -u -s "$(cat /app/time)"
for name in mii pcnet32 virtio virtio_ring virtio_pci virtio_net e1000; do
    ko="/lib/modules/$(uname -r)/$name.ko"
    [ ! -f "$ko" ] || insmod "$ko"
done
ip link set eth0 up
ip addr add 10.42.0.15/24 dev eth0
ip addr show dev eth0
root_free() {
    echo "FREE-$1=$(df -k / | awk 'END {print $4}')"
}
stage_packages() {
    mkdir -m 700 "/tmp/$1"
    printf '%s-core\n' "$1" | nc 10.42.0.1 18650 >"/tmp/$1/core.apk"
    if [ -f /app/with-luci ]; then
        printf '%s-luci\n' "$1" | nc 10.42.0.1 18650 >"/tmp/$1/luci.apk"
    fi
    if [ -f /app/with-web ]; then
        printf '%s-web\n' "$1" | nc 10.42.0.1 18650 >"/tmp/$1/web.apk"
    fi
}
# The guest has a single private TAP segment. Keep the Agent unprivileged.
# Only this VM's PID 1 may remove the test address. The second address has
# no route to the outside and must work without restarting the Agent.
test_new_address() {
    for _ in $(seq 1 15); do
        [ "$(awactl status | jsonfilter -e '@.data.phase')" = online ] && break
        sleep 1
    done
    [ "$(awactl status | jsonfilter -e '@.data.phase')" = online ]
    before=$(jsonfilter -i /etc/awaconnect/ipc.json -e '@.pid')
    [ "$(awk '/^Uid:/ {print $3}' "/proc/$before/status")" = "$(id -u awaconnect)" ]
    echo AWA-BEFORE-MOVE=online
    ip addr del 10.42.0.15/24 dev eth0
    for _ in $(seq 1 18); do
        [ "$(awactl status | jsonfilter -e '@.data.phase')" = center_unreachable ] && break
        sleep 1
    done
    [ "$(awactl status | jsonfilter -e '@.data.phase')" = center_unreachable ]
    # Allow several failed connection attempts, into the long backoff.
    sleep 10
    echo AWA-NEW-ADDRESS=1
    ip addr add 10.42.0.16/24 dev eth0
    for _ in $(seq 1 12); do
        [ "$(awactl status | jsonfilter -e '@.data.phase')" = online ] && break
        sleep 1
    done
    awactl status >/tmp/after-move
    [ "$(jsonfilter -i /tmp/after-move -e '@.data.phase')" = online ]
    jsonfilter -i /tmp/after-move -e '@.data.events[*].code' | grep -qx network_available
    [ "$(jsonfilter -i /etc/awaconnect/ipc.json -e '@.pid')" = "$before" ]
    echo AWA-AFTER-MOVE=online
}
gateway_test() {
    mkdir -p /dev/net
    [ -c /dev/net/tun ] || mknod -m 600 /dev/net/tun c 10 200
    echo AWA-LAN-TUN=1
    for name in tun libcrc32c nfnetlink nf_defrag_ipv4 nf_defrag_ipv6 nf_conntrack nf_nat nf_tables nft_ct nft_chain_nat nft_masq; do
        [ -e "/sys/module/$name" ] || insmod "/lib/modules/$(uname -r)/$name.ko"
    done
    echo AWA-LAN-FILTER=1
    echo 1 >/proc/sys/net/ipv4/ip_forward
    nft add table inet fw4
    nft 'add chain inet fw4 forward { type filter hook forward priority 0; policy drop; }'
    echo AWA-LAN-KERNEL=1
    request=$(printf '{"id":"%s","hash":"%s","boot":true}' "$share" "$digest")
    echo "$request" | "$rpc" call lan_start | jsonfilter -e '@.ok' | grep -q true
    echo AWA-LAN-RUNNING=1
    [ "$(cat "/etc/awaconnect-net.d/$share")" = "$digest" ]
    /etc/init.d/awaconnect-net enabled
    nft list chain inet fw4 forward | grep -q 'awaconnect-'
    echo AWA-LAN-READY=1
    [ "$(printf 'checked-lan\n' | nc 10.42.0.1 18650)" = ready ]
    echo "$arg" | "$rpc" call lan_stop | jsonfilter -e '@.ok' | grep -q true
    [ ! -e "/etc/awaconnect-net.d/$share" ]
    for _ in 1 2 3; do
        nft list chain inet fw4 forward | grep -q 'awaconnect-' || break
        sleep 1
    done
    if nft list chain inet fw4 forward | grep -q 'awaconnect-'; then return 1; fi
    nft delete table inet fw4
    echo APK-LAN-TRAFFIC=ok
}
package_test() {
    set -e
    mkdir -p /var/lock /var/run/ubus /app/empty
    # Mirror a download into /tmp. The initramfs root quota on ARM64
    # depends on how much RAM was already in use when the guest booted.
    stage_packages install
    root_free before
    if apk --keys-dir /app/empty --no-network verify /tmp/install/core.apk >/dev/null 2>&1; then
        echo UNTRUSTED-APK-ACCEPTED
        return 1
    fi
    if apk --keys-dir /app/empty --no-network --force-non-repository add /tmp/install/core.apk >/dev/null 2>&1; then
        echo UNTRUSTED-APK-INSTALLED
        return 1
    fi
    [ ! -e /usr/bin/awaconnect ]
    # initramfs has no persistent package cache. Keep normal signature checks.
    apk --keys-dir /app/keys --no-network --force-non-repository add /tmp/install/core.apk
    rm /tmp/install/core.apk
    root_free core
    [ ! -e /etc/awaconnect/profile.json ]
    [ "$(id -u awaconnect)" -gt 0 ]
    # BusyBox stat need not be installed. Only check the fixed directory's mode.
    # shellcheck disable=SC2012
    [ "$(ls -ld /etc/awaconnect | cut -c1-10)" = drwx------ ]
    chown awaconnect:awaconnect /app/invite
    chmod 600 /app/invite
    ubusd &
    # The bus socket is created asynchronously. wait_for only waits for
    # objects once the client can already connect to the daemon.
    for _ in $(seq 1 10); do ubus list >/dev/null 2>&1 && break; sleep 1; done
    procd -S &
    ubus -t 8 wait_for service
    if [ -f /tmp/install/luci.apk ]; then
        if apk --keys-dir /app/empty --no-network verify /tmp/install/luci.apk >/dev/null 2>&1; then
            return 1
        fi
        apk --keys-dir /app/keys --no-network --force-non-repository add /tmp/install/luci.apk
        rm /tmp/install/luci.apk
        rpc=/usr/libexec/rpcd/awaconnect
        [ -x "$rpc" ] && [ -s /www/luci-static/resources/view/awaconnect/overview.js ]
        [ -s /usr/share/rpcd/acl.d/luci-app-awaconnect.json ]
        [ -s /usr/share/luci/menu.d/luci-app-awaconnect.json ]
        "$rpc" list | jsonfilter -e '@.firewall_allow' | grep -q 'zone'
        "$rpc" list | jsonfilter -e '@.lan_share' | grep -q 'routes'
        [ "$(echo '{"id":"invalid"}' | "$rpc" call lan_start | jsonfilter -e '@.ok')" = false ]
        for action in enable disable enable; do
            [ "$(echo '{}' | "$rpc" call "$action" | jsonfilter -e '@.ok')" = true ]
            expected=true
            [ "$action" != disable ] || expected=false
            [ "$(echo '{}' | "$rpc" call status | jsonfilter -e '@.enabled')" = "$expected" ]
        done
        if "$rpc" call unknown; then return 1; fi
    else
        /etc/init.d/awaconnect enable
    fi
    /etc/init.d/awaconnect start
    for _ in $(seq 1 12); do [ -S /etc/awaconnect/control.sock ] && break; sleep 1; done
    awactl status >/tmp/state
    [ "$(jsonfilter -i /tmp/state -e '@.data.phase')" = unpaired ]
    id=$(jsonfilter -i /tmp/state -e '@.data.id')
    /etc/init.d/awaconnect stop
    sleep 1
    if [ -f /tmp/install/web.apk ]; then
        [ ! -e /usr/share/awaconnect/wwwroot/index.html ]
        if apk --keys-dir /app/empty --no-network verify /tmp/install/web.apk >/dev/null 2>&1; then
            return 1
        fi
        root_free initialized
        apk --keys-dir /app/keys --no-network --force-non-repository add /tmp/install/web.apk
        rm /tmp/install/web.apk
        root_free web
        [ -s /usr/share/awaconnect/wwwroot/index.html ]
        [ -s /usr/share/awaconnect/wwwroot/fonts/Names.otf.gz ]
        [ ! -e /usr/share/awaconnect/wwwroot/fonts/Names.otf ]
    fi
    /etc/init.d/awaconnect start
    for _ in $(seq 1 12); do [ -S /etc/awaconnect/control.sock ] && break; sleep 1; done
    [ "$(awactl status | jsonfilter -e '@.data.id')" = "$id" ]
    if [ -d /usr/share/awaconnect/wwwroot ]; then
        [ -z "$(awactl status | jsonfilter -e '@.data.web')" ]
        awactl web-enable --port 18562 >/dev/null
        wget -q -O /tmp/console http://127.0.0.1:18562/
        grep -q 'AwaConnect' /tmp/console
        if wget -q -T 2 -O /dev/null http://10.42.0.15:18562/; then return 1; fi
        awactl web-code >/dev/null
        awactl web-lock >/dev/null
        awactl web-disable >/dev/null
        if wget -q -T 2 -O /dev/null http://127.0.0.1:18562/; then return 1; fi
    fi
    start-stop-daemon -S -c awaconnect:awaconnect -d /app -x /app/run.sh
    if [ -d /app/update ]; then
        if [ -f /app/with-luci ]; then
            # Test the live packaged rpcd facade, dropped UID and privileged
            # digest check. The optional x86_64 fixture also starts the TUN.
            peer=$(cat /app/peer)
            ip route add 172.24.10.0/24 via 10.42.0.1
            echo '{}' | "$rpc" call lan_routes | jsonfilter -e '@.data.routes[*].range' | grep -q '172.24.10.0/24'
            share=$(printf '{"peer":"%s","name":"LAN","routes":"172.24.10.0/24,10.42.0.2","preserve":false,"inbound":false,"protocols":"standard","days":7}' "$peer" |
                "$rpc" call lan_share | jsonfilter -e '@.data.id')
            [ "${#share}" = 32 ]
            arg=$(printf '{"id":"%s"}' "$share")
            digest=$(echo "$arg" | "$rpc" call lan_plan | jsonfilter -e '@.data.hash')
            [ "${#digest}" = 64 ]
            if [ -f /app/with-gateway ]; then gateway_test; fi
            awa-network pin-lan "$share" "$digest"
            [ "$(cat "/etc/awaconnect-net.d/$share")" = "$digest" ]
            ip route replace 172.24.10.0/24 via 10.42.0.3
            if awa-network pin-lan "$share" "$digest" 2>/dev/null; then return 1; fi
            printf '{"id":"%s","revision":1,"routes":"10.42.0.2","preserve":true,"inbound":false,"protocols":"1,6,17,47"}' "$share" |
                "$rpc" call lan_edit | jsonfilter -e '@.ok' | grep -q true
            awa-network show "$share" | grep -q 'returnRoute='
            echo "$arg" | "$rpc" call unshare | jsonfilter -e '@.ok' | grep -q true
            [ ! -f "/etc/awaconnect-net.d/$share" ]
            ip route del 172.24.10.0/24
            echo APK-LAN-REVIEW=ok
        fi
        # Transfer signed local files over the isolated test link, then
        # verify both before stopping the installed revision.
        stage_packages update
        apk --keys-dir /app/keys --no-network verify /tmp/update/*.apk
        [ "$(printf 'staged\n' | nc 10.42.0.1 18650)" = ready ]
    fi
    /etc/init.d/awaconnect stop
    sleep 1
    [ ! -S /etc/awaconnect/control.sock ]
    if [ -d /app/update ]; then
        # Upgrade only the local packages. Their exact-version dependency
        # requires installing them in the same transaction.
        apk --no-network list --installed --manifest | grep -q '^awaconnect .*[-]r1$'
        root_free upgrade
        apk --keys-dir /app/keys --no-network --force-non-repository add /tmp/update/*.apk
        root_free updated
        apk --no-network list --installed --manifest | grep -q '^awaconnect .*[-]r2$'
        if [ -d /usr/share/awaconnect/wwwroot ]; then
            apk --no-network list --installed --manifest | grep -q '^awaconnect-web .*[-]r2$'
        fi
        if [ -f /app/with-luci ]; then
            apk --no-network list --installed --manifest | grep -q '^luci-app-awaconnect .*[-]r2$'
            [ "$(echo '{}' | "$rpc" call status | jsonfilter -e '@.enabled')" = true ]
        fi
        rm /tmp/update/*.apk
        [ -s /etc/awaconnect/profile.json ] && [ ! -S /etc/awaconnect/control.sock ]
        [ -L /etc/rc.d/S95awaconnect ]
        /etc/init.d/awaconnect start
        for _ in $(seq 1 12); do [ -S /etc/awaconnect/control.sock ] && break; sleep 1; done
        [ "$(awactl status | jsonfilter -e '@.data.id')" = "$id" ]
        if [ -f /app/unplug ]; then test_new_address; fi
        start-stop-daemon -S -c awaconnect:awaconnect -d /app -x /app/run.sh -- upgraded
        /etc/init.d/awaconnect stop
        sleep 1
        [ ! -S /etc/awaconnect/control.sock ]
    fi
    if [ -d /usr/share/awaconnect/wwwroot ]; then
        apk --keys-dir /app/keys --no-network del awaconnect-web
        [ ! -e /usr/share/awaconnect/wwwroot/index.html ]
        [ -x /usr/bin/awaconnect ]
        echo APK-WEB=ok
    fi
    if [ -f /app/with-luci ]; then
        apk --keys-dir /app/keys --no-network del luci-app-awaconnect
        [ ! -e "$rpc" ] && [ -x /usr/bin/awaconnect ]
        echo APK-LUCI=ok
    fi
    apk --keys-dir /app/keys --no-network del awaconnect
    [ ! -e /usr/bin/awaconnect ] && [ ! -e /etc/rc.d/S95awaconnect ]
    [ -s /etc/awaconnect/profile.json ]
    echo APK-LIFECYCLE=ok
}

# A private host umask can make the copied fixtures inaccessible to the
# guest's unprivileged test user. Keep the enrollment file private.
chmod 711 /app /app/site
chmod 644 /app/fingerprint /app/peer /app/site/sample.bin
chmod 755 /app/run.sh
if [ -d /app/keys ]; then
    (package_test)
    echo GUEST-RESULT=$?
    reboot -f
    exit
fi
chown 65534:65534 /app/invite
chmod 600 /app/invite
chmod 755 /app/awaconnect
start-stop-daemon -S -c nobody:nogroup -d /app -x /app/run.sh
echo GUEST-RESULT=$?
reboot -f
