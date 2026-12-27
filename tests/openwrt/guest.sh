#!/bin/sh
set -eu
cd /app
[ -f /etc/openwrt_release ] && [ "$(id -u)" -gt 0 ]
grep '^Uid:' /proc/self/status
umask 077
status() { agent status | jsonfilter -e '@.data.phase'; }
/usr/sbin/uhttpd -f -p 127.0.0.1:18641 -h /app/site &
service=$!
# One synthetic record, no system config, upstream resolver or DHCP.
/usr/sbin/dnsmasq --no-daemon --conf-file=/dev/null --no-resolv --no-hosts \
    --bind-interfaces --listen-address=127.0.0.1 --port=18642 --pid-file= \
    --local=/test/ --host-record=router.awa.test,192.0.2.20 &
dns=$!
if [ -d /app/keys ]; then
    agent() { awactl "$@"; }
    agent status >/tmp/current
    if [ "${1:-}" != upgraded ]; then cp /tmp/current /tmp/device; fi
    pid=$(jsonfilter -i /etc/awaconnect/ipc.json -e '@.pid')
    [ "$(awk '/^Uid:/ {print $3}' "/proc/$pid/status")" = "$(id -u)" ]
    trap 'kill "$service" "$dns" 2>/dev/null || true' EXIT
else
    agent() { /app/awaconnect --data /tmp/data "$@"; }
    agent init --name router >/tmp/device
    /app/awaconnect run --data /tmp/data &
    pid=$!
    trap 'kill "$pid" "$service" "$dns" 2>/dev/null || true' EXIT
    n=0
    while [ ! -S /tmp/data/control.sock ]; do
        sleep 1
        n=$((n+1))
        [ "$n" -lt 10 ] || exit 2
    done
fi
exercise_access() {
    for path in direct relay; do
        if [ "$path" = direct ]; then tcp=18643; udp=18644; else tcp=18645; udp=18646; fi
        nc 127.0.0.1 "$tcp" <site/sample.bin >/tmp/received
        cmp site/sample.bin /tmp/received
        rm /tmp/received
        nslookup -type=a desktop.awa.test "127.0.0.1:$udp" | grep -q '^Address: 192\.0\.2\.21$'
        echo "AWA-OUT-$1-$path=ok"
    done
}
first_registration() {
    agent join --file /app/invite --fingerprint "$(cat /app/fingerprint)" >/tmp/join
    echo AWA-ID="$(jsonfilter -i /tmp/device -e '@.data.id')"
    for n in $(seq 1 30); do
        [ "$(status)" = online ] && break
        sleep 1
    done
    [ "$(status)" = online ] || exit 3
    agent renew >/dev/null
    agent trust --id "$(cat /app/peer)" >/dev/null
    agent publish --name sample --protocol tcp --target 127.0.0.1:18641 --allow "$(cat /app/peer)" >/tmp/share
    echo AWA-SHARE="$(jsonfilter -i /tmp/share -e '@.data.code')"
    agent publish --name sample-dns --protocol udp --target 127.0.0.1:18642 --allow "$(cat /app/peer)" >/tmp/dns-share
    echo AWA-DNS="$(jsonfilter -i /tmp/dns-share -e '@.data.code')"
    # The isolated tap carries test coordination and two mapping codes.
    # Credentials and invitations are never sent over this channel.
    printf 'codes\n' | nc 10.42.0.1 18650 >/tmp/access
    tcp_code=$(sed -n 1p /tmp/access)
    udp_code=$(sed -n 2p /tmp/access)
    rm /tmp/access
    for path in direct relay; do
        if [ "$path" = direct ]; then tcp=18643; udp=18644; else tcp=18645; udp=18646; fi
        agent attach --code "$tcp_code" --listen "127.0.0.1:$tcp" --mode "$path" >/dev/null
        agent attach --code "$udp_code" --listen "127.0.0.1:$udp" --mode "$path" >/dev/null
    done
}
after_upgrade() {
    for _ in $(seq 1 30); do
        [ "$(status)" = online ] && break
        sleep 1
    done
    [ "$(status)" = online ]
    agent status >/tmp/current
    [ "$(jsonfilter -i /tmp/current -e '@.data.id')" = "$(jsonfilter -i /tmp/device -e '@.data.id')" ]
    [ -z "$(jsonfilter -i /tmp/current -e '@.data.web')" ]
    [ -z "$(jsonfilter -i /tmp/current -e '@.data.sessions[*].id')" ]
    echo AWA-UPGRADE=ok
    [ "$(printf 'repeat\n' | nc 10.42.0.1 18650)" = ready ]
    exercise_access 3
}
if [ "${1:-}" = upgraded ]; then
    after_upgrade
else
    first_registration
    exercise_access 1
    if [ -d /app/keys ]; then
        # Kill only the packaged test binary in this private virtual machine,
        # after both peers have observed all eight sessions.
        [ "$(printf 'restart\n' | nc 10.42.0.1 18650)" = ready ]
        if [ -d /usr/share/awaconnect/wwwroot ]; then
            agent web-enable --port 18562 >/dev/null
        fi
        old=$pid
        [ "$(readlink "/proc/$old/exe")" = /usr/bin/awaconnect ]
        [ "$(awk '/^Uid:/ {print $3}' "/proc/$old/status")" = "$(id -u)" ]
        grep '^VmHWM:' "/proc/$old/status"
        echo AWA-KILL=1
        kill -9 "$old"
        for _ in $(seq 1 30); do
            sleep 1
            [ -s /etc/awaconnect/ipc.json ] || continue
            pid=$(jsonfilter -i /etc/awaconnect/ipc.json -e '@.pid')
            [ "$pid" != "$old" ] || continue
            if agent status >/tmp/restarted 2>/dev/null &&
                [ "$(jsonfilter -i /tmp/restarted -e '@.data.phase')" = online ]; then break; fi
        done
        [ "$pid" != "$old" ]
        [ "$(status)" = online ]
        [ "$(jsonfilter -i /tmp/restarted -e '@.data.id')" = "$(jsonfilter -i /tmp/device -e '@.data.id')" ]
        [ "$(awk '/^Uid:/ {print $3}' "/proc/$pid/status")" = "$(id -u)" ]
        [ -z "$(jsonfilter -i /tmp/restarted -e '@.data.web')" ]
        [ -z "$(jsonfilter -i /tmp/restarted -e '@.data.sessions[*].id')" ]
        echo AWA-RESTART=ok
        [ "$(printf 'repeat\n' | nc 10.42.0.1 18650)" = ready ]
        # Reuse the persisted ports and permissions. No second join or attach.
        exercise_access 2
        if [ -d /app/update ]; then
            [ "$(printf 'upgrade\n' | nc 10.42.0.1 18650)" = ready ]
            exit 0
        fi
    fi
fi
for n in $(seq 1 60); do
    [ "$(status)" = revoked ] && break
    sleep 1
done
[ "$(status)" = revoked ] || exit 4
agent status >/tmp/stopped
[ "$(jsonfilter -i /tmp/stopped -e '@.data.totals.direct')" = 4 ]
[ "$(jsonfilter -i /tmp/stopped -e '@.data.totals.relay')" = 4 ]
[ -z "$(jsonfilter -i /tmp/stopped -e '@.data.sessions[*].id')" ]
grep -E '^(VmHWM|VmRSS|Threads|Uid):' "/proc/$pid/status"
agent diagnose
echo AWA-REVOKED=1
