# EventDrivenCircuitBreaker: concorrência

O circuito pode mudar de estado por três vias: uma chamada protegida, `CancelBackoff()` e a tarefa que espera pelo fim da pausa.

```mermaid
stateDiagram-v2
    [*] --> CLOSED
    CLOSED --> OPEN: demasiadas falhas (OnOpen)
    OPEN --> HALF_CLOSED: fim da pausa ou CancelBackoff (OnReset)
    HALF_CLOSED --> CLOSED: a chamada de teste teve sucesso
    HALF_CLOSED --> OPEN: a chamada de teste falhou (OnOpen)
```

Garantias:

- **Cada mudança de estado é atómica** e notifica os eventos uma só vez, mesmo com várias vias em simultâneo.
- **Os eventos são chamados fora do lock**, por isso podem usar o circuito, e até voltar a abri-lo.
- **Cada abertura tem a sua pausa.** A tarefa de uma abertura anterior não interrompe a pausa da seguinte.
- **Só uma chamada testa o recurso** em `HALF_CLOSED`. As outras chamadas assíncronas esperam pelo resultado.
- **Uma chamada iniciada antes da abertura é ignorada**, porque o seu resultado nada diz sobre o estado atual do recurso.
