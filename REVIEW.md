# Revisão do FastCSharp

Registo da revisão componente a componente, no branch `review`, a partir do `main` em `e94a5ca`.
Atualizado no fim de cada inspeção. Comparações com o NuGet (`e4a9e5b`) e com o `main` anterior ao PR 12 (`e94a5ca^1`).

## Progresso
- [x] Parte 1: issues do SonarCloud sem impacto na lógica
- [x] 0. Visão geral
- [ ] 1. Base: **1.1 Common (em curso)**, 1.2 Observability
- [ ] 2. CircuitBreaker: 2.1 estados, 2.2 variantes, 2.3 estratégias, 2.4 configuração
- [ ] 3. Pool: 3.1 contrato, 3.2 empréstimo, 3.3 devolução e fecho, 3.4 redução, 3.5 estatísticas
- [ ] 4. RabbitCommon: 4.1 configuração, 4.2 ligação, 4.3 erros
- [ ] 5. Publicação: 5.1 interface, 5.2 ligações, 5.3 canal, 5.4 publisher, 5.5 injeção
- [ ] 6. Subscrição: 6.1 interface, 6.2 arranque e pausa, 6.3 ack e nack, 6.4 saúde, 6.5 injeção
- [ ] 7. Testes de integração e balanço

## Decisões
| Tema | Decisão |
|---|---|
| Id da mensagem | Vive no envelope da aplicação, não nas propriedades AMQP. Os clientes não devem depender do broker: o objetivo é poder passar para Kafka, ou outro, mudando só a configuração. Está no README do publisher. |
| Destinos do publisher | Acrescentar um destino lógico, `To("NEW_ORDERS")`, e marcar `ForExchange`, `ForQueue` e `ForRouting` como obsoletos. A configuração muda também: cada destino diz o exchange e a routing key ou a fila. Desenho na 5.1. |
| Falha do ack | Distinguir a falha do ack, reject ou nack da falha do callback, no log e no tratamento. Implementar na 6.3. |
| S3415 em `RabbitConfig_UnitTest.cs` | Falso positivo: trocar os argumentos faz falhar os 5 casos. Falta marcá-lo no SonarCloud. |

## Por discutir
| Inspeção | Tema |
|---|---|
| 1.1 | S3925 e as restantes propostas do Common (ver abaixo) |
| 2.1 | Um circuito semiaberto aparece no relatório de saúde como `Healthy` e "Circuit is closed" |
| 2.1 | S3925 em `CircuitException` e `OpenCircuitException`: a mesma decisão da 1.1 |
| 2.2, 6.3 | Comportamento com o circuito aberto quando ninguém liga `OnOpen` e `OnReset`: a mensagem anda em ciclo até ao fim do backoff (mais de 600 entregas em 3 s). Proposta: a exceção diz quanto falta, e o subscriber para a escuta e retoma sozinho. Nunca pode anular uma pausa pedida pela aplicação. Esperar com a mensagem na mão foi rejeitado, porque prende todas as que já foram entregues. |
| 3.1 | S3971 e CA1816 em `Individual.cs` |
| 3.2 | S3776 (`BorrowAsync`) e S2139 em `AsyncPool.cs` |
| 3.3 | S3881 em `AsyncPool.cs` |
| 3.5 | CA1873 em `PoolStatsLog.cs`: o `Flush` não pode depender do nível do log |
| 5.1 | `PublishAsync` devolver um resultado com a razão, convertível para `bool`, que diga se a mensagem pode ter sido publicada |
| 5.2 | S2139 em `RabbitConnectionPool.cs` |
| 5.3 | TODO em `RabbitChannel.cs`: a verificação do destino, uma vez por ligação, deve ser configurável? |
| 6.2 | `PrefetchCount` sem limite por omissão: pode trazer a fila inteira para memória |
| 6.2 | S6966 em `RabbitSubscriberImpl.cs` (`Cancel` ou `CancelAsync`) |
| 6.3 | S6667 em `RabbitSubscriberImpl.cs`; `MessageId` sempre vazio nos logs |

### 1.1 Common: propostas
1. Tirar `[Serializable]` das cinco exceções (resolve o S3925).
2. `Rnd.GetRandomDouble`: dividir por `10^precision`, e não por `10^precision + 1`.
3. Depender de `Microsoft.Extensions.Logging.Abstractions`, em vez de `Microsoft.Extensions.Logging`.
4. `ProjectUrl` dos nove pacotes: os endereços não existem. README do Common desatualizado.
5. `DateTimeExtensions` sem utilizadores no repositório. `LogUtils`: rever quando chegarmos ao subscriber.

## Feito
| Commit | O quê |
|---|---|
| `8e7cd62`, `e609221`, `d72af83` | 14 issues do SonarCloud |
| `52d0476` | O fecho de um canal que substituiu outro passa a ser registado |
| `f32bb9c` | O relatório de saúde do circuito lê o estado uma só vez |
| `a677b4e` | README: porque o publisher não preenche o `message-id` |
