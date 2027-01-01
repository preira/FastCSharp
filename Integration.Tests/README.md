# Integration tests
Tests against a real RabbitMQ, running in a disposable container. They are skipped unless `RABBITMQ_INTEGRATION_TESTS` is set to `1`.

```Console
./broker.sh start
RABBITMQ_INTEGRATION_TESTS=1 dotnet test
./broker.sh stop
```
On Windows, run `broker.sh` in WSL and the tests in PowerShell:
```Console
wsl bash ./broker.sh start
$env:RABBITMQ_INTEGRATION_TESTS = "1"; dotnet test
wsl bash ./broker.sh stop
```
The broker listens only on localhost, on the ports 45672 (AMQP), 45671 (AMQP with TLS) and 45673 (management). Its certificate is new each time, is valid only for `localhost` and no machine trusts it.
