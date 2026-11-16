# Especificação — Livro-caixa, saldo e estados da conta

Base para gerar o código do Módulo 0/2 (carteira) e os testes. Os testes de apuração do
saldo saem das tabelas no fim deste documento, escritos **antes** do código.

Regra de ouro: o **saldo nunca é um campo editável**. Ele é sempre a soma dos lançamentos do
livro-caixa. Correções entram como novos lançamentos, nunca como edição.

---

## 1. Conceito

O cliente não deposita na plataforma. Ele **compra crédito com o gerente** (1 real pago ao
gerente = 1 real de saldo fictício na plataforma). Esse crédito é o dinheiro dele dentro do
sistema: ele aposta com ele, ganha ou perde, e no fechamento de domingo a casa calcula quanto
ele deve pagar ou tem a receber. O acerto é por Pix, fora da plataforma.

---

## 2. Tipos de lançamento (livro-caixa)

Cada lançamento é imutável (append-only) e afeta o saldo pelo sinal.

| Tipo | Sinal | Quando acontece |
| --- | --- | --- |
| CreditoLiberado | + | O gerente libera crédito para o cliente |
| Aposta | − | Uma aposta é aceita (reserva o valor na hora) |
| Premio | + | Uma aposta ganha é liquidada |
| Estorno | + ou − | Reapuração ou correção de resultado (sempre novo lançamento) |
| AjusteGerente | + ou − | Correção manual registrada, com motivo |
| ZeragemFechamento | − | No fechamento, zera o saldo restante (ver seção 5) |

**Saldo do cliente = soma de todos os seus lançamentos.**

### Efeito de uma aposta
- Ao aceitar: entra `Aposta` de −V (o valor fica reservado; o saldo cai na hora).
- Se **ganha** (odd total O): entra `Premio` de +V×O (devolve a reserva e paga o lucro).
- Se **perde**: **não entra lançamento novo**. O −V da aposta já saiu e não volta.

---

## 3. Idempotência (não pagar em dobro)

Cada lançamento carrega uma **chave de idempotência única**. A mesma mensagem processada duas
vezes não gera dois lançamentos.

- Prêmio do bilhete X: chave `premio:X`. Reprocessar a liquidação de X não credita de novo.
- Aposta do bilhete X: chave `aposta:X`.
- Crédito liberado: chave `credito:<id-da-liberacao>`.

O banco garante isso com índice único na chave. Inserir uma chave repetida é rejeitado.

---

## 4. Estados da conta

Três estados. A conta transita entre eles conforme o fechamento e os pagamentos.

| Estado | Pode apostar? | Significado |
| --- | --- | --- |
| Ativa | Sim | Tudo normal |
| Pendente | Sim | Deve da semana anterior, mas dentro das 72h de regularização |
| Bloqueada | Não | Passou das 72h sem pagar, ou bloqueio manual do gerente |

Transições:
- Ativa → Pendente: no fechamento, se o cliente ficou devendo.
- Pendente → Ativa: o gerente registra o pagamento (Pix recebido) dentro das 72h.
- Pendente → Bloqueada: passou 72h sem regularizar.
- Bloqueada → Ativa: o gerente libera, após o acerto.
- Ativa/Pendente → Bloqueada: bloqueio manual do gerente, a qualquer momento.

---

## 5. Fechamento semanal (domingo 23:59, horário de Brasília)

Para cada cliente, com base nos lançamentos da semana:

**resultado da semana = Σ Prêmios − Σ Apostas** (das apostas liquidadas na semana)

- **resultado < 0 (cliente deve):**
  1. Cria uma **Pendência** no valor de |resultado| (o que ele perdeu de fato).
  2. **Zera o saldo** com um lançamento `ZeragemFechamento` (a carteira volta a zero; a dívida fica separada, na Pendência).
  3. Conta passa para **Pendente**, com prazo de **72 horas**.
- **resultado > 0 (casa deve ao cliente):** o crédito liberado expira, o saldo zera, e a casa paga **somente o lucro acima do crédito** por Pix (ex.: liberou R$ 500, terminou com R$ 800 → paga R$ 300). Registra-se o pagamento.
- **resultado = 0:** nada a fazer; o saldo zera.

**Crédito não usado expira.** No fechamento, o crédito liberado e não apostado (ex.: R$ 200 de R$ 500) não vira saldo na semana seguinte: o saldo sempre zera no corte. Para apostar de novo, o cliente compra crédito novo com o gerente. Toda semana recomeça do zero.

A Pendência é um registro separado do livro-caixa: `{cliente, valor, criadaEm, prazo, status}`,
com status Aberta → Quitada (pagou) ou Vencida (bloqueia a conta).

Durante as 72h (conta Pendente), o cliente **opera normal**: o saldo está zerado, então para
apostar ele compra crédito novo com o gerente. A dívida antiga segue contando o prazo à parte.

**Bilhete ainda não liquidado no corte:** entra na semana em que o resultado dele fica definido
(regra já adotada no projeto), não na semana do corte.

---

## 6. Casos de teste (escrever antes do código)

Formato: estado inicial + evento → saldo e estado esperados.

| # | Estado inicial | Evento | Saldo depois | Estado |
| --- | --- | --- | --- | --- |
| 1 | Conta recém-criada | — | R$ 0 | Ativa (não aposta: sem crédito) |
| 2 | Saldo R$ 0 | Gerente libera R$ 500 | R$ 500 | Ativa |
| 3 | Saldo R$ 500 | Aposta de R$ 100 aceita | R$ 400 | Ativa |
| 4 | Aposta de R$ 100 (odd 2.0) aberta | Aposta ganha | R$ 600 | Ativa |
| 5 | Aposta de R$ 100 aberta | Aposta perde | R$ 400 | Ativa |
| 6 | Prêmio do bilhete X já creditado | Processar o prêmio de X de novo | inalterado | — (idempotência) |
| 7 | Liberou R$ 500, perdeu R$ 300 (saldo R$ 200) | Fechamento de domingo | R$ 0 | Pendente (pendência R$ 300, 72h) |
| 8 | Conta Pendente, pendência R$ 300 | Gerente registra pagamento em 48h | R$ 0 | Ativa (pendência quitada) |
| 9 | Conta Pendente, pendência R$ 300 | Passam 72h sem pagar | R$ 0 | Bloqueada |
| 10 | Liberou R$ 500, ganhou líquido R$ 300 (saldo R$ 800) | Fechamento de domingo | R$ 0 | Ativa (casa paga R$ 300 por Pix) |
| 11 | Liberou R$ 500, apostou R$ 300, sobrou R$ 200 sem usar | Fechamento (resultado das apostas = 0) | R$ 0 | Ativa (os R$ 200 de crédito expiram) |

---

## 7. Regras do fechamento — DECIDIDAS

1. **Crédito não usado expira.** Ao zerar o saldo no fechamento, o crédito liberado e não
   apostado não vira saldo na semana seguinte. Toda semana recomeça do zero.
2. **Semana positiva:** o saldo zera e a casa paga por Pix apenas o lucro acima do crédito
   liberado.
3. **Bilhete não liquidado no corte** entra na semana em que o resultado fica definido (regra
   já adotada no projeto).

---

## 8. O que o código precisa entregar (Semana 2)

- Entidade `LedgerEntry` (já modelada no esqueleto) com os tipos da seção 2 e a chave de idempotência.
- Migração do EF criando a tabela `livro_caixa` com índice único na `IdempotencyKey`.
- `WalletService`: `SaldoDisponivel`, `TemCredito`, `ReservarAposta` (idempotente), `LiberarCredito`, `CreditarPremio`.
- Entidade `Conta`/estado com a máquina de estados da seção 4.
- Testes cobrindo a tabela da seção 6, escritos antes da implementação.
- O fechamento (seção 5) só depois de resolver a seção 7.