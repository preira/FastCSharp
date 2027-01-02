# Revisão do FastCSharp

[English](REVIEW.md) | **Português**

Registo da revisão componente a componente, no branch `review`, a partir do `main` em `e94a5ca`.
Atualizado no fim de cada inspeção. Comparações com o NuGet (`e4a9e5b`) e com o `main` anterior ao PR 12 (`e94a5ca^1`).

As alterações ficam por commitar até serem revistas.

## Progresso
- [x] Parte 1: issues do SonarCloud sem impacto na lógica
- [x] 0. Visão geral
- [x] 1. Base: 1.1 Common, 1.2 Observability
- [x] 2. CircuitBreaker: 2.1 estados, 2.2 variantes, 2.3 estratégias, 2.4 configuração
- [x] 3. Pool: 3.1 contrato, 3.2 empréstimo, 3.3 devolução e fecho, 3.4 redução, 3.5 estatísticas
- [x] 4. RabbitCommon: 4.1 configuração, 4.2 ligação, 4.3 erros
- [x] 5. Publicação: 5.1 interface, 5.2 ligações, 5.3 canal, 5.4 publisher, 5.5 injeção
- [x] 6. Subscrição: 6.1 interface, 6.2 arranque e pausa, 6.3 ack e nack, 6.4 saúde, 6.5 injeção
- [x] 7. Testes de integração e balanço

## Decisões
| Tema | Decisão |
|---|---|
| Id da mensagem | Vive no envelope da aplicação, não nas propriedades AMQP. Os clientes não devem depender do broker: o objetivo é poder passar para Kafka, ou outro, mudando só a configuração. Está no README do publisher. |
| Destinos do publisher | `To("NEW_ORDERS")`: o código só sabe o nome, e `Destinations`, na configuração, diz o exchange e, se for preciso, a routing key ou a fila, mas não ambas. `ForExchange`, `ForQueue`, `ForRouting` e `Exchanges` ficam obsoletos, mas funcionam, e podem ter as mesmas chaves durante a migração. Os erros dizem o destino, o exchange e a fila. |
| S3925 | Tirar `[Serializable]` das cinco exceções, incluindo as duas do CircuitBreaker (fecha também o tema na 2.1). |
| `LogUtils` | Removido: medido, custava o mesmo que chamar o log, e escondia avisos do Sonar. Nunca foi publicado no NuGet. |
| Teste depois do backoff | Se falha, o circuito reabre sempre, mesmo abaixo do limiar. Fica no `AbstractBreaker`, para valer também nas estratégias da aplicação. |
| Saúde do circuito | Semiaberto passa a `Degraded`, "Circuit is half closed". |
| Cancelamentos no circuito | Não contam como falha nem como sucesso, exceto o timeout do `HttpClient`. Um timeout feito com `CancelAfter` tem de ser convertido em `CircuitException` pela aplicação. |
| `BlockingCircuitBreaker` | No `WrapAsync` espera sem prender a thread, e espera também pelo resultado do teste. O `Wrap` síncrono continua a bloquear. |
| Callback que devolve `false` | Continua a contar como sucesso para o circuito; fica documentado. No RabbitMQ é um `basic.reject` com requeue: conta para o limite de entregas e, esgotado o limite, vai para a dead letter ou perde-se. |
| Backoff incremental com `OpenImmediately` | As reaberturas abaixo do limiar repetem a duração. Aceite: no limite é mais uma tentativa de entrega. |
| Valores da configuração do circuito | Os negativos são rejeitados; zero é aceite. `"5"` são 5 dias: só se avisa no README. |
| `OpenImmediately` num subscriber | Uma mensagem defeituosa abre o circuito para todos, a cada entrega. Só se avisa no README, porque está desligado por omissão. |
| Erros na configuração do circuito | Definições desconhecidas, valores inválidos e tipos da aplicação com o nome de um da biblioteca lançam exceção, com uma mensagem que diz o que corrigir e que também vai para o log. Só se veem quando o circuito é pedido: o README mostra como o pedir no arranque. |
| Nome do circuito | A saúde e os logs dizem o nome da secção. |
| Exemplos do README do circuito | O das estratégias próprias está também em `Readme_UnitTest.cs`, que o compila, testa e compara com o README. |
| `DateTimeExtensions` | Removido: nenhum pacote o usa. |
| Posse no Pool | O dono é o objeto dado ao `BorrowAsync`, não a thread, e deixa de o ser ao devolver. Devolver outra vez mais tarde continua a tirar o objeto ao novo dono: só se avisa no README, porque resolvê-lo exigia um objeto novo por empréstimo. |
| Ordem dos pedidos no Pool | Por ordem de chegada. Antes, quem devolvia e voltava a pedir passava à frente: com 50 tarefas e 5 objetos, 5 a 28 pedidos em cerca de 1350 esgotavam 1 s, e agora nenhum, com 160 ms de espera máxima. |
| Criação presa no Pool | Os pedidos seguintes esperam por ela, em vez de começarem outra, para não sobrecarregar um recurso lento. A criação deve ter o seu próprio limite. Está no README. |
| Contexto no Pool | A criação e o temporizador da redução correm sem o contexto do pedido que os iniciou. |
| Fecho no Pool | Quem devolve um objeto avariado não espera que feche: fecha em segundo plano e só depois dá o lugar. O `DisposeAsync` espera por tudo o que está a fechar ou a ser criado, cada fase até ao `CloseTimeout`, e uma segunda chamada também espera. Os objetos em uso fecham quando forem devolvidos. |
| Destinos verificados no publisher | São esquecidos quando o canal é marcado como avariado, e não ao fechar, que agora é em segundo plano: o pedido seguinte volta a verificar se o exchange existe. |
| Objetos perdidos no Pool | O lugar de um objeto recolhido pelo GC só é dado depois de ele fechar. Antes, um timeout podia dá-lo mais cedo, e havia 6 abertos com máximo de 5. O mesmo para um objeto que se feche a si próprio e seja devolvido antes de acabar. |
| Redução do Pool | Fecha primeiro os que seriam emprestados em último, e para se a carga subir entretanto. Os avariados disponíveis só são procurados acima do `MinSize`, que é o limite da redução e não uma garantia: se todos avariarem, o pool pode ficar vazio até aos pedidos seguintes. Está no README. |
| Estatísticas do Pool | Com o nível do log desligado não se escreve nem se limpa: a linha seguinte traz tudo, o que também resolve o CA1873. Os perdidos contam-se um a um, e uma criação falhada acerta o tamanho. A saúde diz quantos estão em uso, livres, a ser criados e a fechar. |
| Parte pública do Pool | `ReturnAsync` e `PurgeInUse` deixam de ser públicos: com o primeiro, devolvia-se a um pool um objeto de outro. `AsyncPool` é `sealed`, o que resolve o S3881. |
| Memória e contexto no Pool | O temporizador das estatísticas também corre sem o contexto de quem criou o pool. `PoolLifetime_UnitTest.cs` verifica que tudo o que é criado é fechado, que o máximo nunca é passado e que não fica nada dos pedidos que terminaram. Um pool esquecido sem `Dispose` só é recolhido, e os seus objetos fechados, depois de reduzido ao mínimo; o temporizador das estatísticas dele fica em memória. Está no README. |
| S3776 e S2139 em `AsyncPool.cs` | `BorrowAsync` dividido em partes. O erro de criação é registado uma só vez, por quem o trata. |
| Pool de terceiros | Mantém-se o nosso. O da Microsoft não limita o número de objetos, e os outros com espera e limite são projetos pequenos. Nenhum junta o equilíbrio entre ligações e a redução que temos. |
| Partilha de canais | O RabbitMQ exige que só uma tarefa de cada vez publique num canal. O publisher garante-o, com um canal por chamada. O Pool não impede que um dono partilhe o seu: os padrões a seguir e a evitar estão nos README do Pool e do RabbitPublisher. |
| CA1816 em `Individual.cs` | Suprimido no código: `DisposeAsync` devolve o objeto ao pool, e sem finalizador não se dava por ele perdido. O S3971 resolveu-se tirando a chamada, que era só uma otimização. |
| S3415 em `RabbitConfig_UnitTest.cs` | Era um falso positivo. O teste passou a comparar a configuração antes e depois da alteração, e o aviso desaparece. |
| Configuração do RabbitMQ | Definições desconhecidas, valores inválidos e dados em falta lançam uma exceção que diz o que corrigir. Antes, um valor inválido apagava a entrada inteira, sem aviso. O conteúdo de `Options` é livre. |
| TLS | `Ssl` na ligação, com a porta 5671 e o nome do servidor por omissão. Antes, com `HostName`, era ignorado e a ligação não era cifrada. |
| `Type` do exchange | Obsoleto, mas aceite. Desde outubro de 2023 (`4d0dc2a`) que nenhum código o usa: o tipo é da topologia. |
| `PrefetchSize` | Removido. Existe no protocolo AMQP 0-9-1, e por isso no cliente, mas, que se saiba, o RabbitMQ nunca o suportou: recusa qualquer valor diferente de 0 com `NOT_IMPLEMENTED - prefetch_size!=0`. [Já era assim em 2010](https://lists.rabbitmq.com/pipermail/rabbitmq-discuss/2010-March/006757.html) e [continua a ser](https://www.rabbitmq.com/docs/specification). Estava na biblioteca desde abril de 2023 (`86e7188`) e só funcionava com 0. |
| `ChannelMax` e `MaxChannels` | Vale o menor dos dois, com um aviso no log, em vez de um erro: só se perde capacidade. O mesmo com o limite do broker, que só se sabe ao abrir a ligação: o que não couber vai para outra ligação e, com todas cheias, espera. |
| Renovação de tokens | O prazo conta desde que se começa a abrir a ligação. Antes contava depois de aberta: se demorasse mais de um terço da validade, o token expirava e a ligação caía. Era a causa do teste `TokensAreRenewedWhileTheConnectionIsOpen` falhar às vezes. Se falhar, repete várias vezes antes de o token expirar, e nunca espera mais de um dia. A ligação não guarda o contexto de quem a abriu. |
| `Heartbeat` e `NetworkRecoveryInterval` | Até 1 hora. O segundo tem de ser positivo. |
| Ligação que não consegue recuperar | Cada tentativa falhada fica no log, com a causa. No publisher, se o erro for permanente, a ligação é dada por perdida e a mensagem seguinte abre outra, que lança o erro certo. Antes, com a password mudada, devolvia `false` sem nunca dizer porquê. |
| Erros de TLS | Permanentes, se todos os hosts falharem por isso. Um erro igual vindo do fornecedor de credenciais é temporário. |
| Token recusado | Continua permanente, porque o broker responde o mesmo a uma password errada. O README diz que a mensagem seguinte volta a tentar. |
| Resultado do `PublishAsync` | `PublishResult`, que se usa como `bool` e tem quatro estados: `Published`, `Unavailable` (não foi enviada), `Refused` (o broker recusou-a) e `Unconfirmed` (o único em que repetir pode duplicar). Um lote só é `Refused` se todas forem recusadas. O objeto JSON que um endpoint passa a devolver sem avisar está na migração. |
| Cancelar a publicação | `CancellationToken` opcional no `PublishAsync`, no `GetChannelAsync` e no `BorrowAsync`. Lança `OperationCanceledException`; se a mensagem já tinha sido enviada, pode ter sido publicada. Uma criação já começada no Pool continua, para os pedidos seguintes. A espera pelo lock também é cancelável, exceto em `WaitForPulseAsync`, onde sair sem o lock dava `SemaphoreFullException`: o `CancellationToken.None` explícito resolve aí o S8949. |
| Pacote Publisher | Depende do Common em vez do Pool. O README explica a interface sem depender do broker. Os testes, que só testavam uma classe falsa, foram substituídos. |
| Partilha de ligações | Os destinos da mesma entrada de `Publishers` partilham ligações e canais; entradas diferentes nunca. Serve para escolher entre partilhar e isolar, por isso não há mais nenhuma opção. Está no README. |
| Saúde do publisher | Depende só da ligação, e não de haver canais livres: antes, um pico de carga dava `Unhealthy`. |
| Canal com mensagens por confirmar | Não volta a ser usado depois de um timeout ou de um cancelamento, e um que o broker tenha fechado é trocado. Antes, uma mensagem válida podia receber o erro permanente de outra. Custa um canal novo por cada timeout. |
| Verificação do destino | Uma vez por ligação, e outra quando ela recupera. Não é configurável: um exchange apagado é detetado ao publicar, e uma fila também, exceto se outra receber a mensagem. |
| `NextPublishSeqNoAsync` | Removido: ninguém o usa, e o `BasicPublishAsync` já espera pela confirmação. |
| `Timeout` num lote | É o tempo sem nenhuma confirmação, e não desde a última mensagem. Antes, um lote grande numa ligação lenta falhava sempre, mesmo a avançar. |
| Tipo da mensagem | Conta o tipo do publisher, como é normal no `System.Text.Json`: uma classe derivada perde as suas propriedades, exceto com `[JsonDerivedType]`. Está no README. |
| Lotes | `PublishBatchAsync` diz o que aconteceu a cada mensagem, para retomar (`NotPublished`) ou saltar a que falhou (`NotSent`). `Fast` envia até 1000 sem esperar; `OneByOne` confirma cada uma e para na primeira que falhar. Medido: cerca de 9000 e 120 mensagens por segundo. O modo escolhe-se no código, porque muda o que ele faz a seguir. Ao contrário do `PublishAsync`, o erro permanente e o cancelamento a meio vêm no resultado, para não se perder o que já foi publicado. |
| `Handler` do publisher | Registam-se como `Handler<T>`, e correm pela ordem de registo. `IList<Handler<T>>` continua a funcionar, depois desses. Antes, qualquer outra forma era ignorada sem aviso. |
| Registo do publisher | `Transient` em vez de `Scoped`: pode ser injetado num `BackgroundService`, e os `Handler` podem depender do âmbito. |
| Verificação no arranque | A aplicação não arranca com a configuração errada, em vez de falhar no primeiro uso. O broker não é verificado. Com `Initialize`, as ligações abrem no arranque. |
| Secção da configuração | Uma por aplicação. Registar com outra lança, porque era ignorada. |
| Broker sem memória ou disco | O aviso do broker passa a ser ouvido: dá logo `Unavailable`, sem enviar, e a saúde fica `Degraded`. A primeira mensagem de cada ligação dá `Unconfirmed`, porque o aviso só chega depois dela. |
| Logs de uma falha de ligação | Dois em vez de três: o do pool, com o nome dele, e o da mensagem. Resolve o S2139. |
| Handlers do subscriber | `MessageHandler<T>`, assíncrono, que se regista na injeção ou com `AddMsgHandler`. O `Handler<T>` síncrono fica obsoleto, mas funciona. São diferentes dos do publisher, porque um cifra e o outro decifra. Acrescentar um depois do `RegisterAsync` lança: antes, as mensagens já na fila chegavam ao callback sem passar por ele. |
| Cancelar o `RegisterAsync` | `CancellationToken` opcional, que desiste mesmo. Com `WaitAsync`, o subscriber continuava a tentar e recebia mensagens depois do cancelamento. O callback e os handlers também podem receber um token, cancelado no `Dispose` mas não na pausa. |
| Canal fechado ou consumidor cancelado | O subscriber volta a registar-se sozinho, a cada 5 s, como no arranque, exceto em pausa. Antes parava de vez: bastava uma mensagem passar do tempo de confirmação do broker, 30 minutos por omissão, ou a fila ser apagada e criada outra vez. Se for só a ligação a cair, continua a ser o cliente a recuperá-la. |
| Fechar o subscriber | Espera até 5 s pelo callback em curso e faz o ack; antes perdia-o, e a mensagem repetia-se. Se não acabar, a ligação fecha em segundo plano, sem esperar outra vez. As que não começaram voltam à fila com `basic.nack`. Tem `DisposeAsync`. Um callback cancelado pelo fecho também devolve com `basic.nack`. |
| Pausa do subscriber | As mensagens já entregues, mas por começar, voltam à fila com `basic.nack`. Antes ainda eram processadas: 49 com `PrefetchCount` 50. |
| `PrefetchCount` | Obrigatório. Os 10 por omissão da 6.2 abrandavam em silêncio os callbacks rápidos (565 em vez de 18959 mensagens por segundo), e sem limite o broker entrega 2000 a um só subscriber. |
| Comportamentos por omissão | Revistos na 7, com medições: o que prejudica em silêncio passa a escolha explícita, ou fica documentado com números e uma saída. Está em `docs/adr/0003`. |
| Nomes da saúde | `FastHealthReport` e `FastHealthStatus`, para não chocarem com os do ASP.NET Core. As interfaces mantêm o nome. |
| *Health checks* do .NET | Pacote novo e opcional, `FastCSharp.HealthChecks`. Os nossos relatórios mantêm-se, porque têm a árvore de dependências e o `Saturated`. A aplicação escolhe o que verificar e como responder. |
| `content-type` | O publisher indica `application/json`: quem serializa é a biblioteca. O subscriber assume JSON se não vier, ou se vier `text/plain`, que há bibliotecas que põem em qualquer texto, e rejeita de vez o que não for JSON, porque uma fila não controla quem publica. No Kafka será um cabeçalho com o mesmo nome. |
| Relógio do circuito | Os prazos usam um contador que só avança, e não a hora do dia: se o relógio da máquina recuasse uma hora, o circuito ficava aberto mais uma hora. |
| Circuito na configuração da fila | A fila diz o nome de um `ICircuitBreaker` registado, nosso ou de outra biblioteca; sem nome, não há. Também se pode continuar a embrulhar no código. O mesmo circuito aplicado duas vezes conta uma só vez, pela chamada interior; antes, o `CircuitBreaker` não voltava a fechar. |
| Ordem das mensagens | Não é garantida, nem faz parte do que a biblioteca oferece. Quem precisar dela tem de a assegurar na aplicação. |
| Versão do RabbitMQ | 4.3 ou posterior. Antes, cada pausa contava para o limite de entregas. Só está documentado: a biblioteca não verifica a versão. |
| Cancelamentos no circuito, opção | `CountCancellations`, desligada por omissão, para quem faz timeouts com `CancelAfter`. |
| Uma mensagem de cada vez | Cada subscriber processa uma de cada vez. Para mais, usam-se mais subscribers. Está no README. |
| Canal partilhado no subscriber | Medido: cerca de 150 pausas, retomas e verificações de saúde enquanto o callback fazia o ack, sem erros. O intervalo de 5 s entre tentativas continua fixo. |
| Falha do ack | Distingue-se da falha do callback: um aviso diz o resultado e que a mensagem vai ser entregue outra vez, sem tentar o `basic.reject`. |
| Pausa automática do subscriber | Só com `RetryAfter`, que vem do circuito (o que falta do backoff) ou da aplicação: para de consumir, devolve a mensagem com `basic.nack` e retoma sozinho. `UnSubscribeAsync` ganha sempre, `ResetAsync` retoma logo, e a saúde diz a razão. Sem ele não há pausa: a de 1 s que se experimentou era um circuito escondido, e com 10% de falhas intermitentes baixava de 981 para 8 mensagens por segundo. |
| Circuito no subscriber | Nenhum por omissão. Quem usa a biblioteca escolhe, com os seus dados. Razões em `docs/adr/0001`; os riscos de ter e de não ter estão no README do circuito e do subscriber. |
| Contagem para a dead letter | Uma `CircuitException` não conta, e por isso esconde o problema de quem o deteta na dead letter. Mantém-se, mas explícito no README, na migração e no `CHANGELOG.md`, com a alternativa: lançar outra exceção, que também abre o circuito. |
| Mensagem inválida no circuito | `InvalidMessageException` não conta como falha nem como sucesso. |
| Saúde do subscriber | O nome é a mensagem e a chave da fila, e a descrição diz a causa. `Degraded` enquanto espera por um recurso, e `Healthy` na pausa feita pela aplicação. O tempo da mensagem em curso e as falhas seguidas só são informados: um limite nosso seria um palpite. `IsHealthy` só é falso com `Unhealthy`, para que um vigia que chame o `ResetAsync` não acabe com a espera. |
| Saúde no arranque | O que responder a um monitor em cada fase é decisão da aplicação, e não da biblioteca, que só informa. Razões em `docs/adr/0002`. `Unhealthy` até consumir, com "Starting since" ou a indicação de que o `RegisterAsync` não foi chamado. Os README dizem para alertar e não reiniciar, para chamar o `RegisterAsync` no `ExecuteAsync` (no `StartAsync`, uma aplicação web não responde enquanto faltar o broker) e para perguntar à instância que consome, porque a injetada é outra. |
| `Summarize` | Inclui a descrição do que não está `Healthy`. Pode mostrar nomes de filas e erros, o que está na migração e no `CHANGELOG.md`. |
| Injeção do subscriber | Um novo por injeção, e não partilhado: dois workers da mesma fila processam em paralelo, e `GetRequiredKeyedService` substitui o `NewSubscriber` um para um. A migração tem o antes e depois de um worker, de vários subscribers e de uma consola. A chave não é verificada no arranque se ninguém a injetar; uma chave vazia é recusada logo, porque bloqueava a aplicação. |
| Eventos do circuito | Mantêm-se, como parte da interface: servem para a aplicação fazer alarmística, alternativas e o que mais precisar. A pausa automática do subscriber não os substitui. |
| Repetição do `OnOpen` | Continua a ser chamado em cada reabertura, porque quem pausa com ele precisa disso, mas o argumento diz se é um problema novo (`IsReopening`), desde quando, e o backoff. |
| `OnClose` | Chamado só depois de um teste com sucesso. O do `CircuitBreakerBuilder` antigo estava ligado ao `OnReset`, sem nada verificado: está na migração. |
| Log do circuito | Aviso ao abrir e em cada reabertura, e informação ao fechar, em todos os tipos. Antes não havia nada, embora o README dissesse que sim. |
| Distância para os exemplos antigos | Medida com os três programas do `FastCSharp.TestRabbitImpl`, portados para a versão nova e corridos contra o broker. O código muda pouco. Na configuração, as chaves repetidas em dois hosts virtuais têm de mudar. Um `catch` que devolve `false`, sem os eventos do circuito, perdeu 5 mensagens em 3 s: está na migração. |
| Serviços *scoped* no subscriber | Um âmbito por mensagem, criado pela aplicação no callback. Está no README, com exemplo. |
| Métodos de registo | Todos devolvem `IServiceCollection`, também no CircuitBreaker e no Pool. |
| Notas da versão | `CHANGELOG.md`, com o que pode quebrar ou surpreender, e a ligação para ele em todos os pacotes. |
| Callback cancelado | Só o cancelamento do próprio subscriber, ao fechar, devolve a mensagem sem contar. Os outros, como um timeout do `HttpClient`, contam como qualquer erro: com `basic.nack`, uma mensagem que desse sempre timeout repetia-se para sempre. Substitui o que se tinha decidido na 2.2. |
| Mensagens rejeitadas de vez | `UnauthorizedAccessException` é definitivo: o subscriber valida a autorização do pedido, e sem ela a mensagem nunca vai ser aceite sem uma correção. `InvalidMessageException`, no Common, é para uma mensagem imprópria por validação semântica ou de contexto. O README avisa que o .NET também lança a primeira ao aceder a ficheiros. |
| Logs do subscriber | Dizem sempre a fila, e avisam quando o callback devolve `false`. Sem o id da mensagem, que vive no envelope da aplicação e vinha sempre vazio. |
| Publicação no NuGet | Um workflow do GitHub, `publish.yml`, começado à mão no `main` e com aprovação. Só publica as versões que ainda não existem, e só de um commit que passou nos testes. Sem chave guardada: o NuGet confia no workflow (*Trusted Publishing*). As DLL deixam de levar o caminho da máquina onde foram compiladas. |
| Código novo no SonarCloud | No `main`, conta desde a versão anterior. A versão atual é o título no topo do `CHANGELOG.md`: a seguir a publicar, as alterações novas vão para um título novo, como "Unreleased". Antes não se indicava a versão, e contava tudo desde maio de 2025, pelo que o `main` podia reprovar com um PR aprovado. Num PR contam só as linhas alteradas. |

## Por discutir
Nada, de momento.

## Depois da revisão
| Tema | O quê |
|---|---|
| Métricas (`System.Diagnostics.Metrics`), para o OpenTelemetry | Num trabalho próprio, só a acrescentar, com nomes coerentes entre o Pool, o publisher e o subscriber, e que sirvam para o Kafka. No Pool: em uso, livres e máximo; pedidos à espera; tempos de espera, de criação e de uso; timeouts, erros de criação e perdidos. As estatísticas atuais mantêm-se. |
| Distribuir a carga pelas ligações do publisher | Hoje as mensagens só usam mais ligações quando as abertas estão cheias. A explorar: abrir e usar primeiro o mínimo (`MinSize`) e repartir por elas, para que perder uma afete menos mensagens. É complexo: tem de ser visto com as estratégias *eager* e *lazy* (`Initialize`) e com a redução (`Shrink`). |

## Feito
| Commit | O quê |
|---|---|
| `8e7cd62`, `e609221`, `d72af83` | 14 issues do SonarCloud |
| `52d0476` | O fecho de um canal que substituiu outro passa a ser registado |
| `f32bb9c` | O relatório de saúde do circuito lê o estado uma só vez |
| `a677b4e` | README: porque o publisher não preenche o `message-id` |
| `68eef00` | Exceções sem `[Serializable]` |
| `984fbba` | `GetRandomDouble` com a precisão pedida |
| `8b2eebf` | `LogUtils` removido; o Common deixa de ter dependências |
| `b781bd5` | `ProjectUrl` dos nove pacotes e README do Common |
| `890a55a` | Observability: JSON válido, `Summarize` vê a árvore toda, nomes repetidos aceites, nome do assembly corrigido |
| `561a0dc` | O circuito reabre quando o teste falha; semiaberto aparece como `Degraded` |
| `348658d` | O circuito ignora as chamadas canceladas; README sobre devolver `false` |
| `5792e1b` | `DateTimeExtensions` removido |
| `5db9a85` | O `WrapAsync` do `BlockingCircuitBreaker` não prende threads e espera pelo teste; diagramas do README corrigidos |
| `aa7d95f` | Configuração do circuito: negativos rejeitados; `RandomIncrementalBackoff` respeita o máximo; avisos e exemplo do README |
| `52b4483` | Teste de integração dos canais perdidos espera pela API de gestão |
| `00c56e5` | Configuração do circuito: erros com mensagens que dizem o que corrigir, também no log; nome da secção na saúde e nos logs; README das estratégias próprias testado |
| `aa57ed9` | Pool: quem devolve deixa de ser dono; nome na saúde; README com exemplo testado e com os padrões de partilha, também no do RabbitPublisher |
| `1925e95` | Autor dos pacotes |
| `a680237` | Pool: pedidos por ordem de chegada; arranque sem passar do máximo; criação sem o contexto do pedido; mensagem do timeout |
| `deff23e` | Pool: avariados fecham em segundo plano; `DisposeAsync` espera por tudo; lugares só dados depois de fechar; contexto das estatísticas. Publisher: destino verificado logo após uma avaria |
| `c944764` | Teste do circuito com mais tempo para máquinas carregadas |
| `fe355d8` | Pool: a redução fecha primeiro os que seriam emprestados em último e para se a carga subir; erros da estratégia dizem o que corrigir |
| `7ce4ddd` | Circuito: o erro de um tipo desconhecido diz os nomes válidos |
| `6c18633` | Pool: estatísticas guardadas com o log desligado, perdidos contados um a um, tamanho certo após uma criação falhada; saúde com o que está em uso, livre, a ser criado e a fechar |
| `db34c66` | RabbitMQ: TLS; a configuração errada é rejeitada com o que corrigir; `PrefetchSize` removido e `Type` obsoleto |
| `f152df9` | RabbitMQ: a renovação de tokens repete antes de expirarem; a ligação não guarda o contexto de quem a abriu; `Heartbeat` e `NetworkRecoveryInterval` validados; vale o menor entre `MaxChannels` e `ChannelMax`; S107 no `RabbitConnectionPool` |
| `cfaa51d` | Testes de integração: contexto da ligação, e log quando a renovação de tokens falha |
| `b2607c2` | RabbitMQ: o publisher diz porque uma ligação não recupera; erros de TLS e falta de permissão com nomes compridos passam a permanentes |
| `a1b7e27` | Pool: os pedidos podem ser cancelados |
| `4b2ecf2` | Publisher: `PublishResult` com a razão, `CancellationToken`, erros mais claros, sem depender do Pool; README e testes novos |
| `12277d5` | Testes de integração do resultado e do cancelamento |
| `873d4e5` | Publisher: `To` e `Destinations`; os métodos antigos e `Exchanges` ficam obsoletos; os erros dizem o destino, o exchange e a fila |
| `55bddc2` | Testes de integração com destinos |
| `5ac4873` | Publisher: respeita o limite de canais do broker e do `MaxSize`; broker bloqueado dá logo `Unavailable` e saúde `Degraded`; a saúde não precisa de um canal livre. Pool: espera pelo lock cancelável |
| `9d11879` | Teste de integração do limite de canais do broker |
| `fe4b100` | Publisher: uma mensagem nunca recebe o erro de outra; destinos verificados outra vez quando a ligação recupera; `NextPublishSeqNoAsync` removido; `IsStalled` documentado |
| `d306730` | Testes de integração do canal fechado pelo broker e da verificação depois da recuperação |
| `fb1e9d6` | Publisher: o `Timeout` de um lote recomeça a cada confirmação; saúde de todas as ligações ao mesmo tempo, com o tipo e o destino; nada é feito se já estiver cancelado; README sobre o JSON e os tipos derivados |
| `5ed8e43` | Publisher: `PublishBatchAsync`, com o resultado de cada mensagem e os modos `Fast` e `OneByOne` |
| `01ec3ef` | Teste de integração de um lote que continua depois da mensagem que falhou |
| `08541d1` | RabbitMQ: a renovação de tokens conta o prazo desde que a ligação começa a abrir |
| `6764517` | Publisher: configuração verificada no arranque; `Handler<T>` registados um a um; `Transient`; uma só secção; erros do pool de um destino |
| `b6e9d8a` | Subscriber: `MessageHandler<T>` assíncrono e injetável; `RegisterAsync` cancelável; token no callback; handlers só antes do `RegisterAsync`; README |
| `9603856` | RabbitSubscriber: recupera de um canal fechado; fecho e pausa por ordem; `PrefetchCount` 10 por omissão; código sem uso removido |
| `6695582` | RabbitSubscriber: espera enquanto o circuito está aberto; `InvalidMessageException`; falha do ack distinta; logs com a fila. ADR 0001 |
| `c4f5816` | `CHANGELOG.md` e ligação nas notas da versão dos pacotes |
| `8d9416d` | Observability: o `Summarize` diz a razão; README sobre a monitorização; S1994 |
| `f69abb5` | RabbitSubscriber: a saúde diz qual o subscriber, a fase e a causa; `Degraded` enquanto espera por um recurso; README sobre o arranque |
| `266795a` | ADR 0002: a aplicação decide o que responder a um sistema de monitorização |
| `bc6e668` | Circuito e Pool: os métodos de registo podem ser encadeados |
| `f3ffb21` | README do circuito: para que servem os eventos, e quando são chamados |
| `2513fae` | RabbitSubscriber: chave vazia recusada, erro com as chaves que existem; README com a migração da factory e os serviços *scoped* |
| `f9e2917` | Circuito: `OnOpen` com contexto, `OnClose` verificado, e as mudanças no log |
| `8ad454d` | Circuito: `CountCancellations`, para quem faz timeouts com `CancelAfter` |
| `1e266b3` | RabbitSubscriber: `PrefetchCount` obrigatório |
| `e0aa875` | Testes de integração com TLS |
| `b1a9dd9` | ADR 0003: os comportamentos por omissão, revistos por quem prejudicam; README principal com todos os pacotes |
| `8102a43` | RabbitSubscriber: `DefaultPrefetchCount` com nome, a 0 |
| `32356b9` | RabbitSubscriber: ao fechar, não espera duas vezes pelo mesmo callback |
| `09894b8` | RabbitMQ 4.3 obrigatório; documentadas a ordem, o fecho, a recuperação e as primeiras mensagens |
| `3ab9d10` | RabbitSubscriber: `PrefetchCount` lido uma só vez, sem `DefaultPrefetchCount` |
| `e247fc7`, `0cfbe49` | Observability: `FastHealthReport` e `FastHealthStatus` |
| `a9dee75` | Pacote novo `FastCSharp.HealthChecks`: os relatórios nos *health checks* do .NET |
| `7a4c96d` | Circuito: a espera não depende do relógio da máquina |
| `4bdae37` | Pool: `TODO` sem efeito removido |
| `967ac53` | `content-type`: o publisher indica `application/json`, e o subscriber rejeita outros formatos; testes de integração sem filas repetidas |
| `98c939e` | Circuito: o mesmo circuito aplicado duas vezes conta uma só; exemplo com o Polly |
| `6368b39` | Circuito escolhido na configuração da fila |
| `85a4314` | Circuito: mudar a duração de um backoff em curso já não perde o `OnReset`; dois testes que falhavam às vezes numa máquina lenta |
| `16b70d0` | Issues do SonarCloud, exceto as do código obsoleto (S1133); um teste do publisher que falhava às vezes numa máquina lenta |
| Depois do PR 13 | Data no `CHANGELOG.md` |
