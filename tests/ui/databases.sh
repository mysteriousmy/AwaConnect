#!/usr/bin/env bash
# Exercise the packaged center against disposable databases on loopback.
# No existing database, data directory or Docker volume is used.
set -euo pipefail
cd "$(dirname "$0")/../.."
: "${AWA_SERVER_EXE:=$PWD/artifacts/linux-x64/server/awaconnect-server}"
export AWA_SERVER_EXE
[[ -x $AWA_SERVER_EXE ]]
run_database() (
    set +x
    local driver=$1 image port container
    local -a options=()
    AWA_TEST_DB="awa$(openssl rand -hex 5)"
    AWA_TEST_DB_PASSWORD=$(openssl rand -hex 28)
    export AWA_TEST_DB AWA_TEST_DB_PASSWORD
    case "$driver" in
        PostgreSQL)
            image=postgres:18-alpine
            port=5432
            export POSTGRES_DB=$AWA_TEST_DB POSTGRES_USER=awa POSTGRES_PASSWORD=$AWA_TEST_DB_PASSWORD
            options=(--tmpfs /var/lib/postgresql:rw,size=512m -e POSTGRES_DB -e POSTGRES_USER -e POSTGRES_PASSWORD)
            ;;
        MariaDB|MySQL)
            if [[ $driver == MariaDB ]];then image=mariadb:11.4; else image=mysql:8.4; fi
            port=3306
            export MYSQL_USER=awa MYSQL_DATABASE=$AWA_TEST_DB MYSQL_PASSWORD=$AWA_TEST_DB_PASSWORD
            MYSQL_ROOT_PASSWORD=$(openssl rand -hex 28)
            export MYSQL_ROOT_PASSWORD
            options=(--tmpfs /var/lib/mysql:rw,size=768m -e MYSQL_USER -e MYSQL_DATABASE -e MYSQL_PASSWORD -e MYSQL_ROOT_PASSWORD)
            ;;
        *) echo 'Choose PostgreSQL / MariaDB / MySQL' >&2; exit 2 ;;
    esac
    container=$(docker run --rm -d -p "127.0.0.1::$port" "${options[@]}" "$image")
    trap 'docker rm -f "$container" >/dev/null' EXIT
    AWA_TEST_DB_PORT=$(docker port "$container" "$port/tcp" | sed -n 's/^127\.0\.0\.1://p')
    [[ $AWA_TEST_DB_PORT =~ ^[0-9]+$ ]]
    export AWA_TEST_DB_PORT
    # All three images start their bootstrap database with external TCP disabled.
    scripts/lab database_ready "$AWA_TEST_DB_PORT" "$driver"
    AWA_TEST_DRIVER=$driver node tests/ui/setup.mjs
)
if (( $# == 0 )); then set -- PostgreSQL MariaDB MySQL; fi
for driver in "$@"; do run_database "$driver"; done
