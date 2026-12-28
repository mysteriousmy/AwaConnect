#!/bin/sh
# First installation only. The running service receives no bootstrap passwords.
set -eu
umask 077
cd "$(dirname "$0")"
die() { echo "$*" >&2; exit 1; }
host=${1:-}
port=${2:-7443}
admin=${3:-7450}
quic=${4:-7444}
case "$host" in
    ''|*[!a-zA-Z0-9.-]*|-*|.*|*..*|*.) die "Usage: sh start.sh DEVICE_DNS_OR_IPV4 [DEVICE_PORT [ADMIN_PORT [QUIC_PORT]]]" ;;
    0.0.0.0) die "Use the reachable device hostname or IP, not a wildcard" ;;
    127.*|localhost) bind=127.0.0.1 ;;
    *) bind=0.0.0.0 ;;
esac
[ "$#" -le 4 ] && [ "$port" != "$admin" ] || die "Use separate device and admin ports"
[ "$port" != "$quic" ] || die "Pass a separate QUIC UDP port as the fourth argument"
for number in "$port" "$admin" "$quic"; do
    case "$number" in ''|0*|*[!0-9]*) die "Invalid port" ;; esac
    [ "$number" -ge 1024 ] && [ "$number" -le 65535 ] || die "Expected a port from 1024 to 65535"
done
[ -x server/awaconnect-server ] || die "Run this from the extracted Linux server archive"
[ ! -e .env ] && [ ! -L .env ] && [ ! -e .secrets ] && [ ! -L .secrets ] ||
    die "Existing configuration detected. To start an installed center use docker compose up -d --wait"
# This shortcut owns a fresh default installation. Custom installations use .env.
if env | grep '^AWA_' | grep -qv '^AWA_IMAGE='; then
    die "Unset exported AWA_* settings or use compose.yaml with your own .env"
fi
docker compose version >/dev/null
if [ -n "$(docker compose -f compose.yaml ps -aq center)" ]; then
    die "This Compose project already has a center. Use the upgrade procedure or a different COMPOSE_PROJECT_NAME"
fi
docker compose -f compose.yaml build center
mkdir -m 700 .secrets
protect_passwords() {
    for name in .secrets/admin .secrets/personal; do
        if [ -f "$name" ]; then chmod 0600 "$name"; fi
    done
}
trap protect_passwords EXIT
# Single-file bind mounts must be readable by container UID 1654. Only the host
# user can traverse .secrets. Never print these values or pass them in argv.
for key in admin personal; do
    secret=$(od -An -N24 -tx1 /dev/urandom | tr -d ' \n')
    [ "${#secret}" = 48 ] || die "Unable to generate a password"
    printf '%s\n' "$secret" > ".secrets/$key"
    chmod 0444 ".secrets/$key"
done
unset secret
set -C
printf 'AWA_HOST=%s\nAWA_PORT=%s\nAWA_BIND=%s\nAWA_ADMIN_PORT=%s\nAWA_SETUP=false\n' "$host" "$port" "$bind" "$admin" > .env
set +C
if [ "$#" -eq 4 ]; then printf 'AWA_QUIC_PORT=%s\n' "$quic" >> .env; fi
docker compose -f compose.yaml -f secrets.yaml run --rm -T --no-deps center bootstrap
protect_passwords
trap - EXIT
docker compose -f compose.yaml up -d --no-build --wait --wait-timeout 90
printf '%s\n' "Admin: http://127.0.0.1:$admin/  (admin, .secrets/admin)" \
    "Devices: https://$host:$port  (devices, .secrets/personal)" \
    "QUIC relay: UDP $quic  (check firewall and cloud rules)" \
    'Move the two passwords to your password manager. They are not needed on restart.'
