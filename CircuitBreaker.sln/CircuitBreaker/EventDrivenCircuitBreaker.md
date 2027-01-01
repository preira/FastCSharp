# EventDrivenCircuitBreaker: concorrência

O circuito pode mudar de estado por três vias: uma chamada protegida, `CancelBackoff()` e a tarefa que espera pelo fim da pausa.

```mermaid
stateDiagram-v2
    [*] --> CLOSED
    CLOSED --> OPEN: demasiadas falhas (OnOpen)
    OPEN --> HALF_CLOSED: fim da pausa ou CancelBackoff (OnReset)
    HALF_CLOSED --> CLOSED: a chamada de teste teve sucesso (OnClose)
    HALF_CLOSED --> OPEN: a chamada de teste falhou (OnOpen, com IsReopening)
```

Garantias:

- **Cada mudança de estado é atómica** e notifica os eventos uma só vez, mesmo com várias vias em simultâneo.
- **O resultado de uma chamada é avaliado e aplicado com o lock**, por isso o circuito não pode abrir a meio e ser fechado por um sucesso anterior.
- **Os eventos são chamados fora do lock**, por isso podem usar o circuito, e até voltar a abri-lo.
- **Os eventos são chamados por ordem, sem esperar que terminem.** Um listener demorado, como um subscriber à espera da sua fila, não atrasa os outros, e o `OnReset` pode ser chamado antes de os do `OnOpen` terminarem. Um listener que falhe é registado no log e não afeta os outros, nem a recuperação.
- **O `OnClose` só é chamado depois de o circuito ter aberto**, e diz desde quando. O argumento de cada evento é criado com o lock, por isso descreve a mudança que o causou, mesmo que o circuito já tenha mudado outra vez.
- **Cada abertura tem a sua pausa.** A tarefa de uma abertura anterior não interrompe a pausa da seguinte.
- **Só uma chamada testa o recurso** em `HALF_CLOSED`. As outras chamadas assíncronas esperam pelo resultado. Se demorar mais do que a pausa, é substituída por outra e o seu resultado é ignorado.
- **Uma chamada iniciada antes da abertura é ignorada**, porque o seu resultado nada diz sobre o estado atual do recurso.
