#!/bin/sh
# Embedded by the agent and the Linux center. Only a fixed, validated port
# description crosses the privilege boundary. This never enables a firewall.
set -efu
umask 077
PATH=/usr/sbin:/usr/bin:/sbin:/bin
LC_ALL=C
export LC_ALL PATH
op=$1 key=$2 expected=$3 expected_zone=$4 scope=$5
shift 5
case "$key" in ''|*[!a-f0-9]*) exit 2 ;; esac
[ "${#key}" = 16 ] && [ "$#" -le 128 ] || exit 2
case "$op" in probe|allow|remove) ;; *) exit 2 ;; esac
case "$scope" in lan|public) ;; *) exit 2 ;; esac

# Only the UID-independent identifier and normalized port list are saved.
dir=/etc/awaconnect-firewall
state=$dir/$key
label=AwaConnect-$key
manager=off zone= active=0 owned=0 match=0
running() { command -v systemctl >/dev/null && systemctl -q is-active "$1" 2>/dev/null; }
if command -v firewall-cmd >/dev/null && { running firewalld || firewall-cmd --state 2>/dev/null | grep -qx running; }; then
    manager=firewalld
    # An unprivileged session may read the default zone but be unable to
    # query --state over D-Bus. The privileged step checks live state again.
    if ! zone=$(firewall-cmd --get-default-zone 2>/dev/null); then manager=unsupported; zone=; fi
    case "$zone" in ''|*[!A-Za-z0-9_.-]*) manager=unsupported; zone= ;; esac
    active=1
fi
if command -v ufw >/dev/null && grep -qi '^ENABLED=yes$' /etc/ufw/ufw.conf 2>/dev/null; then
    if [ "$active" = 1 ]; then manager=unsupported; else manager=ufw; fi
    active=1
fi
if running nftables; then
    if [ "$active" = 1 ] || ! command -v nft >/dev/null; then manager=unsupported
    else manager=nftables; fi
    active=1
fi
if [ "$active" = 0 ] && { running iptables || running ip6tables || running netfilter-persistent; }; then
    manager=unsupported active=1
fi
if [ -f "$state" ] && [ ! -L "$state" ]; then
    owned=1
    IFS='|' read -r old oldzone oldscope oldports <"$state"
    if [ "$manager" = off ]; then manager=$old zone=$oldzone; fi
    if [ "$old" = "$manager" ] && [ "$oldzone" = "$zone" ] && [ "$oldports" = "$*" ]; then
        if [ "$oldscope" = "$scope" ]; then match=1
        elif [ "$oldscope" = public ]; then match=2; fi
    fi
fi
if [ "$op" = probe ]; then
    printf '%s|%s|%s|%s|%s\n' "$manager" "$zone" "$active" "$owned" "$match"
    exit
fi
[ "$(id -u)" = 0 ] && [ "$manager" = "$expected" ] && [ "$zone" = "$expected_zone" ] || exit 1
case "$manager" in ufw|firewalld|nftables) ;; *) exit 1 ;; esac
[ ! -L "$dir" ] || exit 1
mkdir -p "$dir"
[ "$(stat -c %u "$dir")" = 0 ] || exit 1
chmod 755 "$dir"
exec 9>"$dir/.lock"
flock -n 9
[ ! -L "$state" ] || exit 1
if [ "$owned" = 1 ]; then
    [ "$old" = "$manager" ] && [ "$zone" = "$oldzone" ] || exit 1
    [ "$(head -n 1 "$state")" = "$old|$oldzone|$oldscope|$oldports" ] || exit 1
else
    [ ! -e "$state" ] && [ "$op" != remove ] || exit 1
fi
tmp=$(mktemp -d "$dir/.change.XXXXXXXX")
trap 'rm -r "$tmp"' EXIT
if [ "$manager" = ufw ] && [ "$active" = 1 ]; then
    ufw status | grep -q '^Status: active' || exit 1
fi
if [ "$op" = allow ]; then
    [ "$active" = 1 ] && [ "$#" -gt 0 ] || exit 1
    printf '%s|%s|%s|%s\n' "$manager" "$zone" "$scope" "$*" >"$tmp/state"
    # family, protocol, port, source, destination. Rules for intentional LAN
    # entry points remain restricted to their exact source in public mode.
    printf '%s\n' "$@" | awk -F: -v scope="$scope" '
        function private(ip,a,i) {
            if(split(ip,a,".")!=4)return 0
            for(i=1;i<=4;i++)if(a[i]!~/^[0-9]+$/ || a[i]>255)return 0
            return a[1]==10 || (a[1]==192 && a[2]==168) || (a[1]==172 && a[2]>=16 && a[2]<=31)
        }
        function emit(src) {print family,proto,port,src,dst}
        {
            if ($1 !~ /^(udp|tcp)[46]$/ || $2 !~ /^[1-9][0-9]+$/ || $2<1024 || $2>65535) exit 1
            family=substr($1,4);proto=substr($1,1,3);port=$2
            any=family==4?"0.0.0.0/0":"::/0";dst=any
            if (NF==4 && family==4 && private($3) && private($4)) {dst=$4;emit($3);next}
            if (NF==3 && $1=="udp4" && $2==44937 && $3=="discovery") dst="239.255.43.15"
            else if (NF==4 && $3=="to" && family==4 && $4~/^[0-9.]+$/ && length($4)<=15) dst=$4
            else if (NF==4 && $3=="to" && family==6 && $4~/^[0-9a-f_]+$/ && length($4)<=39) {dst=$4;gsub(/_/,":",dst)}
            else if (NF!=2) exit 1
            if (scope=="public" && (NF==2||$3=="to")) emit(any)
            else if (family==4) {emit("10.0.0.0/8");emit("172.16.0.0/12");emit("192.168.0.0/16")}
            else {emit("fc00::/7");emit("fe80::/10")}
        }
    ' >"$tmp/ports"
    [ -s "$tmp/ports" ] || exit 1
else
    : >"$tmp/ports"
    : >"$tmp/state"
fi
chmod 644 "$tmp/state"

ufw_clear() {
    # Only a full app comment is ours. Delete in descending order so earlier
    # rule numbers do not change. Existing unmarked rules remain untouched.
    ufw status numbered >"$tmp/numbered" || return 1
    awk -v tag="$1" '$NF==tag && $(NF-1)=="#" && /^\[/ {sub(/^\[ */,"");sub(/\].*/,"");if(/^[0-9]+$/) print}' \
        "$tmp/numbered" | sort -rn >"$tmp/numbers"
    while read -r number; do
        ufw --force delete "$number" >/dev/null || return 1
    done <"$tmp/numbers"
}
ufw_add() {
    while read -r family proto port src dst; do
        if [ "$family" = 6 ];then grep -qi '^IPV6=yes' /etc/default/ufw || continue;fi
        # UFW replaces existing rule comments on collision. Confirm a dry run
        # preserves every pre-existing tuple, including third-party comments.
        rules=/etc/ufw/user.rules
        if [ "$family" = 6 ]; then rules=/etc/ufw/user6.rules; fi
        ufw --dry-run allow in proto "$proto" from "$src" to "$dst" port "$port" comment "$label" >"$tmp/preview" || return 1
        awk '/^### tuple / {if (FILENAME==ARGV[1])old[$0]++;else old[$0]--}
             END{for(line in old)if(old[line]>0)exit 1}' "$rules" "$tmp/preview" || return 1
        ufw allow in proto "$proto" from "$src" to "$dst" port "$port" comment "$label" >/dev/null || return 1
    done <"$1"
}

rich() {
    # Never delete a rule we did not create. The saved receipt contains only
    # our own additions, separately for the live and persistent configurations.
    action=$1
    storage=$2
    rule=$3
    if [ "$storage" = permanent ]; then
        firewall-cmd --permanent --zone="$zone" "--$action-rich-rule=$rule" >/dev/null
    else
        firewall-cmd --zone="$zone" "--$action-rich-rule=$rule" >/dev/null
    fi
}
rich_update() {
    : >"$tmp/new"
    while read -r family proto port src dst; do
        rule="rule family=\"ipv$family\" source address=\"$src\" destination address=\"$dst\" port port=\"$port\" protocol=\"$proto\" accept"
        for storage in permanent runtime; do
            if rich query "$storage" "$rule"; then
                if [ "$owned" = 1 ] && grep -Fqx "$storage|$rule" "$state"; then
                    echo "$storage|$rule" >>"$tmp/state"
                fi
            else
                rich add "$storage" "$rule" || return 1
                echo "$storage|$rule" >>"$tmp/new"
                echo "$storage|$rule" >>"$tmp/state"
            fi
        done
    done <"$tmp/ports"
    if [ "$owned" = 1 ]; then
        while IFS='|' read -r storage rule; do
            case "$storage" in runtime|permanent) ;; *) continue ;; esac
            if ! grep -Fqx "$storage|$rule" "$tmp/state" && rich query "$storage" "$rule"; then
                rich remove "$storage" "$rule" || return 1
                echo "$storage|$rule" >>"$tmp/removed"
            fi
        done <"$state"
    fi
}

nft_update() {
    # Only manage a conventional, persistent inet filter input chain. Never
    # reload a machine's whole ruleset to change ports in a running system.
    conf=/etc/nftables.conf
    [ -f "$conf" ] && [ ! -L "$conf" ] && [ "$(stat -c %u "$conf")" = 0 ] || exit 1
    [ "$(stat -c %h "$conf")" = 1 ] || exit 1
    [ -z "$(find "$conf" -perm /022 -print)" ] || exit 1
    systemctl show -p ExecStart --value nftables | grep -Fq "/etc/nftables.conf" || exit 1
    cp -p "$conf" "$tmp/orig"
    grep -Eq '^[[:space:]]*flush[[:space:]]+ruleset[[:space:];]*(#.*)?$' "$tmp/orig" || exit 1
    nft -an list chain inet filter input >"$tmp/input"
    grep -q 'type filter hook input ' "$tmp/input" || exit 1
    cp -p "$tmp/orig" "$tmp/conf"
    : >"$tmp/old"
    awk -v tag="$label" -v prev="$tmp/old" -v saved="$owned" '
        $0=="# BEGIN "tag {if (started++) exit 1; block=1}
        block {print >prev}
        $0=="# END "tag {if (!block) exit 1;block=0;next}
        !block {if(index($0,tag))exit 1;print}
        END {if (block||started+0!=saved+0) exit 1}
    ' "$tmp/orig" >"$tmp/conf"
    if [ "$owned" = 1 ]; then
        tail -n +2 "$state" | cmp -s - "$tmp/old" || exit 1
    fi
    awk -v tag="comment \"$label\" # handle " '
        index($0,tag){if ($NF!~/^[0-9]+$/) exit 1;print "delete rule inet filter input handle "$NF}
    ' "$tmp/input" >"$tmp/transaction"
    [ "$owned" = 1 ] || [ ! -s "$tmp/transaction" ] || exit 1
    if [ "$op" = allow ]; then
        echo "# BEGIN $label" >"$tmp/block"
        while read -r family proto port src dst; do
            ip=ip
            if [ "$family" = 6 ]; then ip=ip6; fi
            line="insert rule inet filter input meta nfproto ipv$family"
            case "$src" in */0) ;; *) line="$line $ip saddr $src";; esac
            case "$dst" in */0) ;; *) line="$line $ip daddr $dst";; esac
            printf '%s %s dport %s accept comment "%s"\n' "$line" "$proto" "$port" "$label" >>"$tmp/block"
        done <"$tmp/ports"
        echo "# END $label" >>"$tmp/block"
        cat "$tmp/block" >>"$tmp/conf"
        cat "$tmp/block" >>"$tmp/transaction"
        cat "$tmp/block" >>"$tmp/state"
    fi
    nft -c -f "$tmp/conf"
    nft -c -f "$tmp/transaction"
    cmp -s "$conf" "$tmp/orig" || exit 1
    mv "$tmp/conf" "$conf"
    if ! nft -f "$tmp/transaction"; then
        mv "$tmp/orig" "$conf"
        exit 1
    fi
}

case "$manager" in
    ufw)
        [ "$active" = 1 ] || exit 1
        if [ "$owned" = 1 ]; then
            tail -n +2 "$state" >"$tmp/old"
        else
            : >"$tmp/old"
        fi
        cat "$tmp/ports" >>"$tmp/state"
        if ! ufw_clear "$label" || ! ufw_add "$tmp/ports"; then
            ufw_clear "$label" && ufw_add "$tmp/old" || :
            exit 1
        fi
        ;;
    firewalld)
        firewall-cmd --state | grep -qx running || exit 1
        : >"$tmp/removed"
        if ! rich_update; then
            while IFS='|' read -r storage rule; do rich remove "$storage" "$rule" || :; done <"$tmp/new"
            while IFS='|' read -r storage rule; do rich add "$storage" "$rule" || :; done <"$tmp/removed"
            exit 1
        fi
        ;;
    nftables) nft_update ;;
esac
if [ "$op" = allow ]; then mv "$tmp/state" "$state"; else rm "$state"; fi
printf 'ok\n'
