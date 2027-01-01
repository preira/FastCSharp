#!/usr/bin/env bash
# Starts or stops a disposable RabbitMQ for the integration tests. Needs docker and openssl.
#   ./broker.sh start    ./broker.sh stop
set -euo pipefail
name=fastcsharp-integration-tests
keys="$(cd "$(dirname "$0")" && pwd)/.broker"

case "${1:-}" in
  start)
    mkdir -p "$keys"
    # Key pair to sign the OAuth 2 tokens used in the tests.
    openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:2048 -out "$keys/private.pem" 2>/dev/null
    openssl rsa -in "$keys/private.pem" -pubout -out "$keys/public.pem" 2>/dev/null
    # Certificate for localhost, signed by an authority that no machine trusts.
    openssl req -x509 -newkey rsa:2048 -nodes -days 2 -subj "/CN=FastCSharp tests" -keyout "$keys/ca-key.pem" -out "$keys/ca.pem" 2>/dev/null
    openssl req -newkey rsa:2048 -nodes -subj "/CN=localhost" -keyout "$keys/tls-key.pem" -out "$keys/tls.csr" 2>/dev/null
    printf 'subjectAltName=DNS:localhost\nextendedKeyUsage=serverAuth\n' > "$keys/tls.ext"
    openssl x509 -req -in "$keys/tls.csr" -CA "$keys/ca.pem" -CAkey "$keys/ca-key.pem" -CAcreateserial -days 2 -extfile "$keys/tls.ext" -out "$keys/tls.pem" 2>/dev/null
    cat > "$keys/rabbitmq.conf" <<'CONF'
loopback_users.guest = false
auth_backends.1 = internal
auth_backends.2 = oauth2
auth_oauth2.resource_server_id = rabbitmq
auth_oauth2.default_key = test
auth_oauth2.signing_keys.test = /etc/rabbitmq/test-key.pem
listeners.ssl.default = 5671
ssl_options.cacertfile = /etc/rabbitmq/ca.pem
ssl_options.certfile = /etc/rabbitmq/tls.pem
ssl_options.keyfile = /etc/rabbitmq/tls-key.pem
ssl_options.verify = verify_none
collect_statistics_interval = 1000
log.exchange = true
log.exchange.level = warning
CONF
    echo '[rabbitmq_management,rabbitmq_auth_backend_oauth2].' > "$keys/enabled_plugins"
    docker create --name "$name" -p 127.0.0.1:45672:5672 -p 127.0.0.1:45673:15672 -p 127.0.0.1:45671:5671 rabbitmq:4-management > /dev/null
    chmod 644 "$keys"/*
    docker cp "$keys/public.pem" "$name:/etc/rabbitmq/test-key.pem"
    for file in ca.pem tls.pem tls-key.pem; do docker cp "$keys/$file" "$name:/etc/rabbitmq/$file"; done
    docker cp "$keys/rabbitmq.conf" "$name:/etc/rabbitmq/conf.d/99-tests.conf"
    docker cp "$keys/enabled_plugins" "$name:/etc/rabbitmq/enabled_plugins"
    docker start "$name" > /dev/null
    for _ in $(seq 60); do
      if curl -sf --fail-early -u guest:guest "http://127.0.0.1:45673/api/health/checks/port-listener/{5671,5672}" > /dev/null; then echo "ready"; exit 0; fi
      [ "$(docker inspect -f '{{.State.Running}}' "$name")" = true ] || break
      sleep 1
    done
    docker logs --tail 30 "$name"; exit 1
    ;;
  stop) docker rm -f -v "$name" ;;
  *) echo "usage: $0 start|stop"; exit 1 ;;
esac
