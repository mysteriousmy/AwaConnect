#!/usr/bin/env bash
# Verify a Linux center package in an isolated, random project. The optional
# browser check also needs the local CLI, tests/ui dependencies and Chromium.
set -euo pipefail
umask 077
root=$(cd "$(dirname "$0")/../.." && pwd)
archive=$(realpath "${1:?Pass the packaged center .tar.gz or its extracted folder}")
project=awa-compose-test-$(openssl rand -hex 8)
tmp=$(mktemp -d)
guide=${AWA_GUIDE_DIR:-}
agent=${AWA_AGENT:-$root/artifacts/linux-x64/agent/awaconnect}
for key in "${!AWA_@}" "${!COMPOSE_@}"; do if [[ -n $key ]]; then unset "$key"; fi; done
export COMPOSE_PROJECT_NAME=$project AWA_IMAGE="$project:verify"
cleanup() {
    (cd "$tmp" && docker compose -f compose.yaml down --volumes --remove-orphans >/dev/null 2>&1) || :
    docker image rm "$project:verify" >/dev/null 2>&1 || :
    rm -rf -- "$tmp"
}
trap cleanup EXIT
cd "$tmp"
if [[ -d $archive ]]; then
    cp -a "$archive"/{Dockerfile,.dockerignore,*.yaml,example.env,start.sh,server} .
else
    tar --strip-components=1 -xzf "$archive"
fi
test -x start.sh
test -f example.env
for overlay in base admin headless no-stun no-quic quic stun-alt; do
    files=(-f compose.yaml)
    if [[ $overlay != base ]]; then files+=(-f "$overlay.yaml"); fi
    docker compose "${files[@]}" config --format json |
        jq -e --arg overlay "$overlay" '
            .services.center |
            ([.ports[] | select(.protocol=="udp" and .target==7444 and .published=="7444")] | length) as $ports |
            ([.ports[] | select(.protocol=="udp" and .target==7445 and .published=="7445")] | length) as $alt |
            (if $overlay=="stun-alt" then $alt==1 and .environment.AWA_STUN_ALT_PORT=="7445"
             else $alt==0 and .environment.AWA_STUN_ALT_PORT==null end) and
            (if $overlay=="no-quic" then $ports==0 and .environment.AWA_QUIC_PORT=="0"
            elif $overlay=="no-stun" then $ports==1 and .environment.AWA_STUN_PORT=="0" and
                ([.ports[] | select(.protocol=="udp" and .target==7443)] | length)==0
            elif $overlay=="quic" then $ports==1 and .environment.AWA_QUIC_PORT=="7444"
            else $ports==1 and .environment.AWA_QUIC_PORT==null end)' >/dev/null
done
port=$((16000 + RANDOM % 6000))
admin=$((23000 + RANDOM % 6000))
quic=$((30000 + RANDOM % 4000))
origin="http://127.0.0.1:$admin"
exe=/opt/awaconnect/awaconnect-server
center() { docker compose exec -T center "$exe" "$@"; }
sh start.sh 127.0.0.1 "$port" "$admin" "$quic" >install.log
if sh start.sh 127.0.0.1 "$port" "$admin" >/dev/null 2>&1; then exit 1; fi
[[ $(stat -c %a .secrets) == 700 && $(stat -c %a .secrets/admin) == 600 ]]
[[ $(wc -c < .secrets/admin) == 49 && $(wc -c < .secrets/personal) == 49 ]]
! cmp -s .secrets/admin .secrets/personal || exit 1
inspect() {
    local id
    id=$(docker compose ps -q center)
    docker inspect "$id" >inspect.json
    jq -e --arg port "$quic" '.[0].HostConfig.PortBindings[($port+"/udp")][0].HostPort==$port' inspect.json >/dev/null
    center info | jq -e --argjson port "$quic" '.config.quicPort==$port' >/dev/null
    jq -e '.[0] | .Config.User=="1654:1654" and .HostConfig.ReadonlyRootfs and
        .State.Health.Status=="healthy" and
        (.Mounts|all(.[]; (.Destination|startswith("/run/secrets/")|not))) and
        (.HostConfig.PortBindings|all(.[][]; .HostIp=="127.0.0.1"))' inspect.json >/dev/null
    docker compose logs center >center.log
    if grep -Fq -f .secrets/admin -f .secrets/personal inspect.json install.log center.log; then exit 1; fi
    curl --noproxy '*' -fsS -H 'X-Awa-Admin: 1' "$origin/api/site" |
        jq -e '.setup==false and .passwordEnabled==true' >/dev/null
    jq -nc --rawfile pw .secrets/admin '{account:"admin",password:($pw|rtrimstr("\n"))}' |
        curl --noproxy '*' -fsS -H "Origin: $origin" -H 'X-Awa-Admin: 1' -H 'Content-Type: application/json' \
            --data-binary @- "$origin/api/session" | jq -e '.token|length>10' >/dev/null
    curl --noproxy '*' -fsS -H 'X-Awa-Admin: 1' "$origin/api/connect" |
        jq -e --arg ep "https://127.0.0.1:$port" '.endpoint==$ep and (.root|length>0)' >/dev/null
    [[ $(curl --noproxy '*' -sS -o /dev/null -w '%{http_code}' -H 'Host: unexpected.invalid' "$origin/") == 403 ]]
    [[ $(center health) == ok ]]
}
inspect
before=$(center info | jq -er .fingerprint)
if [[ ${2:-} == --ui ]]; then
    AWA_AGENT="$agent" AWA_GUIDE_DIR="$guide" node "$root/tests/ui/docker.mjs" "$admin"
fi
# The data, owner, and personal account survive replacing the container even
# after removing the one-shot inputs and changing first-run environment values.
mv .secrets retained
AWA_SETUP=true AWA_ADMIN_PASSWORD_FILE=/absent AWA_TITLE=ignored \
    docker compose up --no-build -d --force-recreate --wait --wait-timeout 90
mv retained .secrets
[[ $(center info | jq -er .fingerprint) == "$before" ]]
inspect
if center bootstrap >/dev/null 2>&1; then exit 1; fi
[[ $(center info | jq -er .fingerprint) == "$before" ]]
echo 'OK fresh Docker install, administrator login, device card, log safety, host check and volume reuse'
