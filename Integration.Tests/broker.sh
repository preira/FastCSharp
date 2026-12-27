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
    cat > "$keys/rabbitmq.conf" <<'CONF'
loopback_users.guest = false
auth_backends.1 = internal
auth_backends.2 = oauth2
auth_oauth2.resource_server_id = rabbitmq
auth_oauth2.default_key = test
auth_oauth2.signing_keys.test = /etc/rabbitmq/test-key.pem
collect_statistics_interval = 1000
log.exchange = true
log.exchange.level = warning
CONF
    echo '[rabbitmq_management,rabbitmq_auth_backend_oauth2].' > "$keys/enabled_plugins"
    docker create --name "$name" -p 127.0.0.1:45672:5672 -p 127.0.0.1:45673:15672 rabbitmq:4-management > /dev/null
    chmod 644 "$keys"/*
    docker cp "$keys/public.pem" "$name:/etc/rabbitmq/test-key.pem"
    docker cp "$keys/rabbitmq.conf" "$name:/etc/rabbitmq/conf.d/99-tests.conf"
    docker cp "$keys/enabled_plugins" "$name:/etc/rabbitmq/enabled_plugins"
    docker start "$name" > /dev/null
    for _ in $(seq 60); do
      if curl -sf -u guest:guest http://127.0.0.1:45673/api/health/checks/port-listener/5672 > /dev/null; then echo "ready"; exit 0; fi
      [ "$(docker inspect -f '{{.State.Running}}' "$name")" = true ] || break
      sleep 1
    done
    docker logs --tail 30 "$name"; exit 1
    ;;
  stop) docker rm -f -v "$name" ;;
  *) echo "usage: $0 start|stop"; exit 1 ;;
esac
