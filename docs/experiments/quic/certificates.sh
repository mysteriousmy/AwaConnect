#!/usr/bin/env bash
set -euo pipefail
umask 077
# Fail if a test directory already exists. Never import this CA into a trust store.
mkdir certs
cd certs
openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:prime256v1 -nodes \
  -keyout ca.key -out ca.pem -days 2 -sha256 -subj /CN=AwaLocalEphemeralRoot \
  -addext 'basicConstraints=critical,CA:TRUE' -addext 'keyUsage=critical,keyCertSign,cRLSign'
openssl x509 -in ca.pem -outform DER -out ca.der
for name in server client other_client other_server; do
  case "$name" in
    *server) role=serverAuth; host=localhost ;;
    *client) role=clientAuth; host=client.test ;;
  esac
  openssl req -new -newkey ec -pkeyopt ec_paramgen_curve:prime256v1 -nodes \
    -keyout "$name.key" -out "$name.req" -subj "/CN=$host"
  printf 'basicConstraints=critical,CA:FALSE\nkeyUsage=critical,digitalSignature\nextendedKeyUsage=%s\nsubjectAltName=DNS:%s\n' \
    "$role" "$host" >"$name.ext"
  openssl x509 -req -days 1 -in "$name.req" -CA ca.pem -CAkey ca.key -CAcreateserial \
    -sha256 -out "$name.pem" -extfile "$name.ext"
  openssl x509 -in "$name.pem" -outform DER -out "$name.der"
  openssl pkcs8 -in "$name.key" -topk8 -nocrypt -outform DER -out "$name.pk8"
done
openssl verify -CAfile ca.pem -purpose sslclient client.pem other_client.pem
openssl verify -CAfile ca.pem -purpose sslserver -verify_hostname localhost server.pem other_server.pem
